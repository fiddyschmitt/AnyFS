using System.Net;
using System.Text;
using System.Text.Json;
using AnyFS.Sdk;
using AnyFS.Sources.Common;
using AnyFS.Sources.Microsoft365;
using AnyFS.Sources.Teams;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnyFS.Sources.Tests;

/// <summary>TeamsRest's send path against a fake service (spec 7.9): a refused token is handed back and the call tried once more with a fresh one.</summary>
[TestClass]
public class TeamsRestTests
{
    private const string Authz = """{"regionGtms":{"chatServiceAggregator":"https://agg.test","chatService":"https://chat.test","middleTier":"https://mt.test"}}""";
    private const string Teams = """{"teams":[{"id":"19:team","displayName":"Lab","channels":[{"id":"19:general","displayName":"General","isGeneral":true}]}],"chats":[]}""";

    private sealed class Service(Func<HttpRequestMessage, HttpStatusCode> aggregator) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = request.RequestUri!.AbsolutePath switch
            {
                "/api/authsvc/v1.0/authz" => (HttpStatusCode.OK, Authz),
                "/api/v3/teams/users/me" => aggregator(request) is var code && code == HttpStatusCode.OK ? (code, Teams) : (code, """{"errorCode":"Denied"}"""),
                _ => (HttpStatusCode.NotFound, "{}"),
            };
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [TestMethod]
    public async Task EveryRequestOfTheServerIsARowThatEnds()
    {
        var service = new Service(r => r.Headers.Authorization?.Parameter == "aggregator-2" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
        var watcher = new AnyFS.Sdk.Testing.RecordingUpstreamWatcher();
        var tokens = 0;
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (s, refused, _) => Task.FromResult(s == TeamsService.Aggregator ? $"aggregator-{++tokens}" : "other"), 4, NullLogger.Instance, service, watcher: watcher);
        var structure = await rest.StructureAsync(CancellationToken.None);
        Assert.AreEqual("Lab", structure.Teams.Single().DisplayName);

        var asked = watcher.Requests;
        Assert.AreEqual(0, watcher.Running.Count, string.Join("; ", watcher.Running));
        Assert.AreEqual(3, asked.Count, "the service's address, the refusal and the answer: " + string.Join("; ", asked));
        Assert.IsTrue(asked[1].Refused);
        StringAssert.StartsWith(asked[1].Answer, "401");
        Assert.IsFalse(asked[2].Refused);
        Assert.AreEqual(asked[1].Target, asked[2].Target, "the same request, a row for each go");
        Assert.IsTrue(asked[2].Bytes > 0);
    }

    [TestMethod]
    public async Task ARefusedTokenIsHandedBackAndTheCallTriedOnceWithAFreshOne()
    {
        var refusals = new List<(TeamsService Service, string Token)>();
        var service = new Service(r => r.Headers.Authorization?.Parameter == "aggregator-2" ? HttpStatusCode.OK : HttpStatusCode.Unauthorized);
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (s, refused, _) =>
        {
            if (refused is not null)
            {
                refusals.Add((s, refused));
            }

            return Task.FromResult(s == TeamsService.Aggregator ? (refused is null ? "aggregator-1" : "aggregator-2") : "middle-tier");
        }, concurrency: 2, NullLogger.Instance, service);

        var structure = await rest.StructureAsync(CancellationToken.None);

        Assert.AreEqual("Lab", structure.Teams.Single().DisplayName);
        CollectionAssert.AreEqual(new[] { (TeamsService.Aggregator, "aggregator-1") }, refusals);
    }

    // --- the loop the sources share (the review of 21-Nov-2026, R10) ---------------------------------------------------

    /// <summary>A service that answers what is asked after its address as a test says, try by try.</summary>
    private sealed class Scripted(Func<HttpRequestMessage, int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        /// <summary>What was asked after the service's address, in the order it came.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/authsvc/v1.0/authz")
            {
                return Task.FromResult(Json(HttpStatusCode.OK, Authz));
            }

            Asked.Enqueue(request.RequestUri.Host);
            return Task.FromResult(answer(request, Interlocked.Increment(ref _calls)));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static TeamsRest Over(HttpMessageHandler service, int concurrency = 2)
        => new(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency, NullLogger.Instance, service);

    [TestMethod]
    public async Task ARequestThatGetsNoAnswerIsTriedAgain()
    {
        // the call failed at the first drop, and with failures held until the next walk a blip cost a folder for a whole walk
        var service = new Scripted((_, call) => call == 1 ? throw new HttpRequestException("the connection was closed") : Json(HttpStatusCode.OK, Teams));
        await using var rest = Over(service);

        Assert.AreEqual("Lab", (await rest.StructureAsync(CancellationToken.None)).Teams.Single().DisplayName);
        Assert.AreEqual(2, service.Calls);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.InternalServerError)]
    [DataRow(HttpStatusCode.BadGateway)]
    public async Task AFailureOfTheServicesOwnIsTriedAgain(HttpStatusCode failure)
    {
        // only 429 and 503 were
        var service = new Scripted((_, call) => call == 1 ? Json(failure, "{}") : Json(HttpStatusCode.OK, Teams));
        await using var rest = Over(service);

        Assert.AreEqual("Lab", (await rest.StructureAsync(CancellationToken.None)).Teams.Single().DisplayName);
        Assert.AreEqual(2, service.Calls);
    }

    [TestMethod]
    public async Task ARequestToldToWaitGivesItsPlaceBackMeanwhile()
    {
        // one at a time. The aggregator says it is busy and names no time, so the request pauses before it goes again:
        // it kept its place through that pause, and the conversation asked for meanwhile waited for it
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Scripted((request, _) =>
        {
            if (request.RequestUri!.Host == "agg.test" && busy.TrySetResult())
            {
                return Json(HttpStatusCode.TooManyRequests, "{}");
            }

            return Json(HttpStatusCode.OK, request.RequestUri.Host == "agg.test" ? Teams : """{"messages":[],"_metadata":{}}""");
        });
        await using var rest = Over(service, concurrency: 1);
        var structure = rest.StructureAsync(CancellationToken.None);
        await busy.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await rest.MessagesAsync("19:chat", 50, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        await structure.WaitAsync(TimeSpan.FromSeconds(10));
        CollectionAssert.AreEqual(new[] { "agg.test", "chat.test", "agg.test" }, service.Asked.ToArray());
    }

    // --- SharePoint's and Graph's requests at Microsoft 365's pace (the review of 21-Nov-2026, R10's last part) ---------

    /// <summary>
    /// A file's bytes are SharePoint's, and go at the pace the SharePoint source keeps to for the tenant. Teams asked as
    /// fast as its walk made the requests, with no pace at all.
    /// </summary>
    [TestMethod]
    public async Task SharePointsRequestsGoAtTheTenantsPace()
    {
        // one at once, and one more each second: the third of three goes two seconds after the first
        const string Tenant = "r10pace.sharepoint.com";
        RequestPace.Use(Tenant, new RequestPace(burst: 1, perSecond: 1));
        var service = new Scripted((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        await using var rest = Over(service, concurrency: 8);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var files = await Task.WhenAll(Enumerable.Range(1, 3).Select(n => rest.ContentAsync($"https://{Tenant}/_layouts/15/download.aspx?UniqueId={n}&tempauth=SECRET", 0, CancellationToken.None)));
        var took = clock.Elapsed;
        foreach (var file in files)
        {
            file.Dispose();
        }

        Assert.AreEqual(3, service.Calls);
        Assert.IsTrue(took >= TimeSpan.FromSeconds(1.5), $"three requests of a tenant that takes one a second went in {took.TotalMilliseconds:N0} ms");
    }

    /// <summary>
    /// A wait SharePoint asks for holds SharePoint's requests, the SharePoint source's of the tenant with them, and none
    /// of Teams' own services: it held every call of the chat service too, and told the SharePoint source nothing.
    /// </summary>
    [TestMethod]
    public async Task AWaitSharePointAsksForIsSharePointsAndNotTeamsOwn()
    {
        const string Tenant = "r10hold.sharepoint.com";
        var service = new Scripted((request, _) =>
        {
            if (request.RequestUri!.Host != Tenant)
            {
                return Json(HttpStatusCode.OK, request.RequestUri.Host == "agg.test" ? Teams : """{"messages":[],"_metadata":{}}""");
            }

            var busy = Json(HttpStatusCode.TooManyRequests, "{}");
            busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return busy;
        });
        await using var rest = Over(service);
        using var given = new CancellationTokenSource();
        var file = rest.ContentAsync($"https://{Tenant}/_layouts/15/download.aspx?UniqueId=1&tempauth=SECRET", 0, given.Token);

        // the tenant's pace is the one the SharePoint source asks for by the host
        var tenant = MicrosoftPace.ForHost(Tenant)!;
        var until = DateTime.UtcNow.AddSeconds(20);
        while (tenant.HeldFor(null) == TimeSpan.Zero && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        Assert.IsTrue(tenant.HeldFor(null) > TimeSpan.FromSeconds(20), $"the tenant is held for {tenant.HeldFor(null).TotalSeconds:N0} s");
        Assert.AreEqual("Lab", (await rest.StructureAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20))).Teams.Single().DisplayName, "Teams' own services are asked meanwhile");
        Assert.AreEqual(1, service.Asked.Count(h => h == Tenant), "and SharePoint is not, until its time has passed");
        given.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => file);
    }

    /// <summary>Graph's requests go at the account's pace, and a wait Graph asks for is the account's.</summary>
    [TestMethod]
    public async Task GraphsRequestsGoAtTheAccountsPace()
    {
        const string Account = "r10@pace.test";
        var token = GraphToken();
        var service = new Scripted((_, _) =>
        {
            var busy = Json(HttpStatusCode.TooManyRequests, "{}");
            busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return busy;
        });
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (s, _, _) => Task.FromResult(s == TeamsService.Graph ? token : "core"), concurrency: 2, NullLogger.Instance, service,
            sharePointHost: () => null, inHand: s => s == TeamsService.Graph ? token : null);
        rest.Account = Account;
        using var given = new CancellationTokenSource();
        var folder = rest.ChannelFilesAsync(new TeamInfo("19:lab", "AnyFS Lab", "g-lab", []), new ChannelInfo("19:general@thread.tacv2", "General", true, false), null, given.Token);

        var account = MicrosoftPace.For(Account);
        var until = DateTime.UtcNow.AddSeconds(20);
        while (account.HeldFor(null) == TimeSpan.Zero && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        Assert.IsTrue(account.HeldFor(null) > TimeSpan.FromSeconds(20), $"the account is held for {account.HeldFor(null).TotalSeconds:N0} s");
        given.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => folder);
    }

    [TestMethod]
    public async Task AStatusIsTheErrorItIsInEverySource()
    {
        // busy at every try was the request's own failure (IoError), so the tile stayed Ready
        var service = new Scripted((_, _) =>
        {
            var busy = Json(HttpStatusCode.TooManyRequests, "{}");
            busy.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return busy;
        });
        await using var rest = Over(service);

        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => rest.StructureAsync(CancellationToken.None));
        Assert.AreEqual(VfsError.Unavailable, ex.Error);
    }

    [TestMethod]
    public async Task ADownloadThatGetsNoAnswerIsTriedAgain()
    {
        // a file's bytes went round the send path: no second try, and a request that timed out was thrown as it came
        var service = new Scripted((_, call) => call == 1 ? throw new HttpRequestException("the connection was reset") : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
        await using var rest = Over(service);

        using var response = await rest.ContentAsync("https://t.sharepoint.com/_layouts/15/download.aspx?UniqueId=1&tempauth=SECRET", 0, CancellationToken.None);
        Assert.AreEqual(3, (await response.Content.ReadAsByteArrayAsync()).Length);
        Assert.AreEqual(2, service.Calls);
    }

    [TestMethod]
    public async Task ADownloadThatTimesOutIsUnavailableNotACancellation()
    {
        var service = new Scripted((_, _) => throw new TaskCanceledException("the request timed out"));
        await using var rest = Over(service);

        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => rest.ContentAsync("https://t.sharepoint.com/_layouts/15/download.aspx?UniqueId=1&tempauth=SECRET", 0, CancellationToken.None));
        Assert.AreEqual(VfsError.Unavailable, ex.Error);
        Assert.AreEqual(3, service.Calls);
    }

    [TestMethod]
    public async Task ADownloadsAddressIsNotInItsError()
    {
        // the address carries what opens the file to whoever has it, and an error's words go to logs and to the tile
        foreach (var status in new[] { HttpStatusCode.NotFound, HttpStatusCode.Forbidden, HttpStatusCode.Conflict })
        {
            var service = new Scripted((_, _) => Json(status, "{}"));
            await using var rest = Over(service);

            var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => rest.ContentAsync("https://t.sharepoint.com/_layouts/15/download.aspx?UniqueId=1&tempauth=SECRET", 0, CancellationToken.None));
            Assert.IsFalse(ex.Message.Contains("SECRET", StringComparison.Ordinal) || ex.Message.Contains("tempauth", StringComparison.Ordinal), $"{(int)status}: {ex.Message}");
        }
    }

    [TestMethod]
    public void ASignInPagesAddressIsLoggedWithoutWhatNamesTheAccount()
    {
        // the line that says where the page stood when no token came (Teams' and Outlook's) had the whole address
        Assert.AreEqual("https://login.microsoftonline.com/common/oauth2/v2.0/authorize",
            AnyFS.Sources.Common.WebSignInTarget.Bare("https://login.microsoftonline.com/common/oauth2/v2.0/authorize?client_id=5e3ce6c0&login_hint=someone%40example.com&state=abc#frag"));
        Assert.AreEqual("https://teams.microsoft.com/v2/", AnyFS.Sources.Common.WebSignInTarget.Bare("https://user:secret@teams.microsoft.com/v2/"));
        Assert.AreEqual("no page", AnyFS.Sources.Common.WebSignInTarget.Bare(""));
        Assert.AreEqual("no page", AnyFS.Sources.Common.WebSignInTarget.Bare(null));
    }

    [TestMethod]
    public async Task ADownloadAskedPastItsEndIsAnAnswer()
    {
        var service = new Scripted((_, _) => new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
        await using var rest = Over(service);

        using var response = await rest.ContentAsync("https://t.sharepoint.com/_layouts/15/download.aspx?UniqueId=1", 10, CancellationToken.None);
        Assert.AreEqual(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
    }
    [TestMethod]
    public async Task AMessagesReactionsEditAndDeletionAreRead()
    {
        // the shapes the seeded sandbox stores (emotions an array; edittime, deletetime in ms), and emotions as a string
        const string Page = """
            {"messages":[
              {"id":"3","messagetype":"RichText/Html","content":"","from":"https://x/v1/users/ME/contacts/8:orgid:jane","composetime":"2026-10-29T10:03:00.000Z","properties":{"deletetime":"1793273722345"}},
              {"id":"2","messagetype":"RichText/Html","content":"<p>edited</p>","from":"https://x/v1/users/ME/contacts/8:orgid:john","composetime":"2026-10-29T10:02:00.000Z","properties":{"edittime":1793273720290,"emotions":"[{\"key\":\"laugh\",\"users\":[{\"mri\":\"8:orgid:jane\",\"time\":1}]}]"}},
              {"id":"1","messagetype":"RichText/Html","content":"<p>root</p>","from":"https://x/v1/users/ME/contacts/8:orgid:jane","composetime":"2026-10-29T10:01:00.000Z","properties":{"emotions":[{"key":"like","users":[{"mri":"8:orgid:john","time":1,"value":"1"},{"mri":"8:orgid:ann","time":2,"value":"2"}]},{"key":"heart","users":[]}]}}
            ],"_metadata":{}}
            """;
        var service = new PageService(Page);
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, service);

        var page = await rest.MessagesAsync("19:chat", 50, CancellationToken.None);
        var byId = page.Messages.ToDictionary(m => m.Id);

        Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(1793273722345), byId["3"].Deleted);
        Assert.IsNull(byId["3"].Html);
        Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(1793273720290), byId["2"].Edited);
        Assert.AreEqual("laugh", byId["2"].Reactions.Single().Key, "emotions given as a JSON string");
        var like = byId["1"].Reactions.Single();
        Assert.AreEqual("like", like.Key, "a reaction nobody holds any more (heart, no users) is left out");
        CollectionAssert.AreEqual(new[] { "8:orgid:john", "8:orgid:ann" }, like.Mris.ToArray());
        Assert.IsNull(byId["1"].Edited);
    }

    private sealed class PageService(string page) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.RequestUri!.AbsolutePath == "/api/authsvc/v1.0/authz" ? Authz : page;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [TestMethod]
    public async Task ANumberGivenAsNullReadsAsOneLeftOut()
    {
        // the aggregator's numbers of a team and a channel, each there with no value
        const string Nulls = """{"teams":[{"id":"19:team","displayName":"Lab","memberRole":null,"accessType":null,"membershipSummary":{"totalMemberCount":null,"adminRoleCount":null,"botCount":null},"channels":[{"id":"19:general","displayName":"General","isGeneral":true,"channelType":null}]}],"chats":[]}""";
        await using var aggregator = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new PageService(Nulls));
        var team = (await aggregator.StructureAsync(CancellationToken.None)).Teams.Single();
        Assert.AreEqual((false, 0, (int?)null, (int?)null, (int?)null), (team.Owner, team.AccessType, team.Members, team.Owners, team.Bots));
        Assert.IsFalse(team.Channels.Single().IsPrivate);

        // and a file's size in a library's listing
        await using var library = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance,
            new PageService("""{"value":[{"name":"plan.txt","file":{},"size":null},{"name":"notes.txt","file":{},"size":46}]}"""), sharePointHost: () => "t.sharepoint.com", inHand: _ => "token");
        var files = await library.FolderAsync("https://t.sharepoint.com/sites/lab", "General", CancellationToken.None);
        CollectionAssert.AreEqual(new[] { ("plan.txt", 0L), ("notes.txt", 46L) }, files.Select(f => (f.Name, f.Length)).ToArray());
    }

    private const string Search = """
        {"PrimaryQueryResult":{"RelevantResults":{"TotalRows":2,"Table":{"Rows":[
          {"Cells":[{"Key":"Title","Value":"Mark 8 Project Team"},{"Key":"Path","Value":"https://t.sharepoint.com/sites/Mark8ProjectTeam"},{"Key":"GroupId","Value":"g-mark8"},{"Key":"Description","Value":"The Mark 8"},{"Key":"Created","Value":"2026-07-28T17:19:47.0000000Z"}]},
          {"Cells":[{"Key":"Title","Value":"AnyFS Lab"},{"Key":"Path","Value":"https://t.sharepoint.com/sites/anyfslab"},{"Key":"GroupId","Value":"g-lab"}]}
        ]}}}}
        """;

    /// <summary>A tenant's SharePoint search, SharePoint's directory, and Microsoft Graph's groups (two pages, the second's next link off Graph).</summary>
    private sealed class Directory : HttpMessageHandler
    {
        public List<Uri> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            lock (Asked)
            {
                Asked.Add(uri);
            }

            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            var body = path switch
            {
                "/api/authsvc/v1.0/authz" => Authz,
                "/_api/search/query" => Search,
                "/_api/SP.Directory.DirectorySession/Group('g-mark8')" => """{"isPublic":true,"mail":"Mark8ProjectTeam@t.com","alias":"Mark8ProjectTeam","description":"Welcome to the Mark 8"}""",
                "/_api/SP.Directory.DirectorySession/Group('g-lab')" => """{"isPublic":false,"mail":"anyfslab@t.com","alias":"anyfslab"}""",
                "/v1.0/groups" when uri.Query.Contains("skiptoken", StringComparison.Ordinal) => """
                    {"value":[
                      {"id":"g-sales","displayName":"Sales staff","groupTypes":["DynamicMembership"],"mailEnabled":false,"securityEnabled":true,"membershipRule":"(user.department -eq \"Sales\")","onPremisesSyncEnabled":true},
                      {"id":"g-news","displayName":"All news","groupTypes":[],"mailEnabled":true,"securityEnabled":false,"mail":"news@t.com"},
                      {"id":"g-mesg","displayName":"Mail security","groupTypes":[],"mailEnabled":true,"securityEnabled":true}
                    ],"@odata.nextLink":"https://evil.example/v1.0/groups?$skiptoken=3"}
                    """,
                "/v1.0/groups" => """
                    {"value":[
                      {"id":"g-lab","displayName":"AnyFS Lab","groupTypes":["Unified"],"mailEnabled":true,"securityEnabled":false,"visibility":"Private","resourceProvisioningOptions":["Team"],"mail":"anyfslab@t.com","mailNickname":"anyfslab","createdDateTime":"2026-10-29T01:05:00Z","expirationDateTime":"2027-10-29T01:05:00Z"},
                      {"id":"g-secret","displayName":"Secret project","groupTypes":["Unified"],"mailEnabled":true,"securityEnabled":false,"visibility":"HiddenMembership","resourceProvisioningOptions":[]}
                    ],"@odata.nextLink":"https://graph.microsoft.us/v1.0/groups?$select=id&$skiptoken=2"}
                    """,
                "/v1.0/me/memberOf/microsoft.graph.group" => """
                    {"value":[
                      {"id":"g-lab","displayName":"AnyFS Lab","groupTypes":["Unified"],"mailEnabled":true,"securityEnabled":false,"visibility":"Private","resourceProvisioningOptions":["Team"]},
                      {"id":"g-sales","displayName":"Sales staff","groupTypes":["DynamicMembership"],"mailEnabled":false,"securityEnabled":true}
                    ]}
                    """,
                "/v1.0/me/ownedObjects/microsoft.graph.group" => """{"value":[{"id":"g-lab"}]}""",
                _ => null,
            };
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json") });
        }
    }

    private static string GraphToken() => $"{B64("{\"alg\":\"none\"}")}.{B64("{\"aud\":\"https://graph.microsoft.us\",\"exp\":9999999999}")}.";

    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static readonly TeamInfo[] Joined =
    [
        new("19:lab", "AnyFS Lab", "g-lab", []) { Owner = true, AccessType = 1, Members = 4 },
        new("19:msft", "MSFT", "g-msft", []) { AccessType = 3, Members = 21 },
    ];

    [TestMethod]
    public async Task WithAGraphTokenEveryGroupOfTheOrganisationIsListed()
    {
        var directory = new Directory();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, directory,
            sharePointHost: () => "t-my.sharepoint.com", inHand: s => s == TeamsService.Graph ? GraphToken() : "token");
        Assert.IsTrue(rest.GraphReady && rest.SharePointReady);

        var groups = (await rest.AllGroupsAsync(Joined, await rest.GroupSitesAsync(CancellationToken.None), CancellationToken.None))!;

        Assert.AreEqual(GroupsScope.Organisation, groups.Scope);
        Assert.AreEqual("Microsoft Graph", groups.From);
        var byId = groups.Groups.ToDictionary(g => g.Id);
        CollectionAssert.AreEquivalent(new[] { "g-lab", "g-secret", "g-sales", "g-news", "g-mesg" }, byId.Keys.ToArray(), "both pages; not the next link off Graph");
        Assert.IsFalse(directory.Asked.Any(u => u.Host == "evil.example"), "a next link off Graph's hosts is never followed (the token would go with it)");
        Assert.IsTrue(directory.Asked.Where(u => u.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal)).All(u => u.Host == "graph.microsoft.us"), "the token's own Graph");

        Assert.AreEqual(("Microsoft 365 group", "Private", (bool?)true), (byId["g-lab"].Kind, byId["g-lab"].Visibility, byId["g-lab"].Team));
        Assert.AreEqual("https://t.sharepoint.com/sites/anyfslab", byId["g-lab"].SiteUrl, "its site, from SharePoint search");
        Assert.AreEqual(4, byId["g-lab"].Members, "the aggregator's count for a team the account is in");
        Assert.IsNotNull(byId["g-lab"].Expires);
        Assert.AreEqual(("Hidden membership", (bool?)false), (byId["g-secret"].Visibility, byId["g-secret"].Team));
        Assert.AreEqual(("Security group", true, "(user.department -eq \"Sales\")", (bool?)true), (byId["g-sales"].Kind, byId["g-sales"].Dynamic, byId["g-sales"].MembershipRule, byId["g-sales"].OnPremisesSynced));
        Assert.AreEqual(("Distribution list", (string?)null, (bool?)null), (byId["g-news"].Kind, byId["g-news"].Visibility, byId["g-news"].Team));
        Assert.AreEqual("Mail-enabled security group", byId["g-mesg"].Kind);
        CollectionAssert.AreEquivalent(new[] { "g-lab", "g-sales" }, groups.Member.ToArray());
        CollectionAssert.AreEquivalent(new[] { "g-lab" }, groups.Owner.ToArray());

        // the account's own groups, of every kind, without listing every group
        var asked = directory.Asked.Count;
        var mine = await rest.MyGroupsAsync(Joined, CancellationToken.None);
        Assert.AreEqual(GroupsScope.Yours, mine.Scope);
        CollectionAssert.AreEquivalent(new[] { "g-lab", "g-sales" }, mine.Groups.Select(g => g.Id).ToArray());
        Assert.AreEqual(("Security group", true), (mine.Groups.Single(g => g.Id == "g-sales").Kind, mine.Member.Contains("g-sales")));
        CollectionAssert.AreEquivalent(new[] { "g-lab" }, mine.Owner.ToArray());
        Assert.IsFalse(directory.Asked.Skip(asked).Any(u => u.AbsolutePath == "/v1.0/groups"), "not the organisation's every group");
    }

    [TestMethod]
    public async Task WithoutAGraphTokenTheGroupsSharePointShowsAreListed()
    {
        var directory = new Directory();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, directory,
            sharePointHost: () => "t-my.sharepoint.com", inHand: s => s == TeamsService.SharePoint ? "token" : null);
        Assert.IsFalse(rest.GraphReady);

        var groups = (await rest.AllGroupsAsync(Joined, await rest.GroupSitesAsync(CancellationToken.None), CancellationToken.None))!;

        Assert.AreEqual(GroupsScope.Visible, groups.Scope);
        Assert.AreEqual("SharePoint", groups.From);
        var byId = groups.Groups.ToDictionary(g => g.Id);
        Assert.AreEqual(("Public", (bool?)null, "Mark8ProjectTeam@t.com"), (byId["g-mark8"].Visibility, byId["g-mark8"].Team, byId["g-mark8"].Mail), "SharePoint's directory: public; whether it has a team, unknown");
        Assert.AreEqual(("Private", (bool?)true, 4), (byId["g-lab"].Visibility, byId["g-lab"].Team, byId["g-lab"].Members));
        Assert.AreEqual(("Org-wide", (bool?)true, 21), (byId["g-msft"].Visibility, byId["g-msft"].Team, byId["g-msft"].Members), "a team with no site, from the aggregator");
        CollectionAssert.AreEquivalent(new[] { "g-lab", "g-msft" }, groups.Member.ToArray());
        CollectionAssert.AreEquivalent(new[] { "g-lab" }, groups.Owner.ToArray());
        Assert.IsFalse(directory.Asked.Any(u => u.AbsolutePath.StartsWith("/v1.0/", StringComparison.Ordinal)), "no Graph without its token");
    }

    [TestMethod]
    public async Task WithNeitherTokenTheTeamsOwnGroupsAreListedAndNothingIsAsked()
    {
        var directory = new Directory();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, directory,
            sharePointHost: () => null, inHand: _ => null);
        Assert.IsFalse(rest.SharePointReady || rest.GraphReady);

        Assert.IsNull(await rest.AllGroupsAsync(Joined, sites: null, CancellationToken.None), "no list of every group to give");
        var groups = await rest.MyGroupsAsync(Joined, CancellationToken.None);

        Assert.AreEqual(GroupsScope.Teams, groups.Scope);
        Assert.AreEqual(("Private", (bool?)true, 4), (groups.Groups.Single(g => g.Id == "g-lab").Visibility, groups.Groups.Single(g => g.Id == "g-lab").Team, groups.Groups.Single(g => g.Id == "g-lab").Members));
        Assert.AreEqual("Org-wide", groups.Groups.Single(g => g.Id == "g-msft").Visibility);
        CollectionAssert.AreEquivalent(new[] { "g-lab" }, groups.Owner.ToArray());
        Assert.AreEqual(0, directory.Asked.Count, "no SharePoint and no Graph: nothing to ask");
    }

    /// <summary>
    /// Microsoft Graph's file side, shaped as the sandbox answered it (30-Oct-2026): a channel's filesFolder (and one a team
    /// with no site has not), a drive by its site's path and by its group, a folder's children over two pages (a third page's
    /// link off Graph), an item by path, the shares API, the organisation's Microsoft 365 groups with the account's
    /// memberships (refused, 403, without Group.Read.All), and Microsoft Search's group sites, whose second page still says
    /// there are more (as it is reported to on large sets).
    /// </summary>
    private sealed class GraphFiles : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, string? Bearer, string? Body)> Asked { get; } = [];

        /// <summary>Whether Graph lists the groups (a token with Group.Read.All); else it refuses them, 403.</summary>
        public bool ListsGroups { get; init; } = true;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Asked)
            {
                Asked.Add((request.Method, uri, request.Headers.Authorization?.Parameter, body));
            }

            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (!ListsGroups && (path == "/v1.0/groups" || path.StartsWith("/v1.0/me/memberOf", StringComparison.Ordinal)))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":{"code":"Authorization_RequestDenied","message":"Insufficient privileges to complete the operation."}}""", Encoding.UTF8, "application/json") };
            }

            var json = path switch
            {
                "/v1.0/me/memberOf/microsoft.graph.group" => """{"value":[{"id":"g-lab"},{"id":"g-private-in"}]}""",
                "/v1.0/groups" when Uri.UnescapeDataString(uri.Query).Contains("groupTypes/any(c:c eq 'Unified')", StringComparison.Ordinal) => """
                    {"value":[
                      {"id":"g-lab","displayName":"AnyFS Lab","visibility":"Private","createdDateTime":"2026-10-29T01:05:00Z"},
                      {"id":"g-mark8","displayName":"Mark 8 Project Team","visibility":"Public","description":"The Mark 8"},
                      {"id":"g-private-in","displayName":"Board","visibility":"Private"},
                      {"id":"g-private-out","displayName":"Secret project","visibility":"Private"},
                      {"id":"g-hidden-out","displayName":"Hidden","visibility":"HiddenMembership"}
                    ]}
                    """,
                "/v1.0/teams/g-lab/channels/19:general@thread.tacv2/filesFolder" => """{"name":"General","webUrl":"https://t.sharepoint.com/sites/lab/Shared%20Documents/General","parentReference":{"driveId":"b!lab"}}""",
                "/v1.0/drives/b!lab/root:/General:/children" when !uri.Query.Contains("skiptoken", StringComparison.Ordinal) => """
                    {"value":[{"name":"Specs","folder":{"childCount":1},"size":57,"lastModifiedDateTime":"2026-10-29T11:39:11Z"},{"name":"plan.txt","file":{},"size":46}],
                     "@odata.nextLink":"https://graph.microsoft.us/v1.0/drives/b!lab/root:/General:/children?$skiptoken=2"}
                    """,
                "/v1.0/drives/b!lab/root:/General:/children" => """{"value":[{"name":"older.txt","file":{},"size":3}],"@odata.nextLink":"https://evil.example/v1.0/drives/b!lab/root:/General:/children?$skiptoken=3"}""",
                "/v1.0/drives/b!lab/root:/General/plan.txt" => """{"name":"plan.txt","file":{},"size":46,"@microsoft.graph.downloadUrl":"https://t.sharepoint.com/sites/lab/_layouts/15/download.aspx?UniqueId=1"}""",
                "/v1.0/sites/t.sharepoint.com:/sites/Mark8:/drive" => """{"id":"b!mark8"}""",
                "/v1.0/drives/b!mark8/root/children" => """{"value":[{"name":"Plan.docx","file":{},"size":8}]}""",
                "/v1.0/groups/g-lab/drive" => """{"id":"b!lab","webUrl":"https://t.sharepoint.com/sites/lab/Shared%20Documents","sharePointIds":{"siteUrl":"https://t.sharepoint.com/sites/lab"}}""",
                "/v1.0/search/query" when body?.Contains("\"from\":0", StringComparison.Ordinal) == true => """
                    {"value":[{"hitsContainers":[{"hits":[
                      {"resource":{"@odata.type":"#microsoft.graph.site","displayName":"AnyFS Lab","webUrl":"https://t.sharepoint.com/sites/lab","createdDateTime":"2026-10-29T11:28:31Z"}},
                      {"resource":{"@odata.type":"#microsoft.graph.site","displayName":"Mark 8 Project Team","webUrl":"https://t.sharepoint.com/sites/Mark8","description":"The Mark 8"}}
                    ],"total":3,"moreResultsAvailable":true}]}]}
                    """,
                "/v1.0/search/query" => """{"value":[{"hitsContainers":[{"hits":[{"resource":{"displayName":"Retail","webUrl":"https://t.sharepoint.com/sites/Retail"}},{"resource":{"displayName":"Elsewhere","webUrl":"https://evil.example/sites/x"}}],"total":3,"moreResultsAvailable":true}]}]}""",
                _ when path.StartsWith("/v1.0/shares/", StringComparison.Ordinal) => """{"name":"report.docx","file":{},"size":8,"@microsoft.graph.downloadUrl":"https://t.sharepoint.com/sites/lab/_layouts/15/download.aspx?UniqueId=2"}""",
                _ => null,
            };
            return new HttpResponseMessage(json is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(json ?? """{"error":{"code":"itemNotFound"}}""", Encoding.UTF8, "application/json") };
        }
    }

    [TestMethod]
    public async Task WithGraphsTokenAloneTheFilesAreReadThroughGraph()
    {
        var graph = new GraphFiles();
        var token = GraphToken();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (s, _, _) => Task.FromResult(s == TeamsService.Graph ? token : "core"), concurrency: 2, NullLogger.Instance, graph,
            sharePointHost: () => null, inHand: s => s == TeamsService.Graph ? token : null);
        Assert.IsTrue(rest.GraphReady && !rest.SharePointReady);
        var lab = new TeamInfo("19:lab", "AnyFS Lab", "g-lab", []);
        var none = CancellationToken.None;

        // a channel's folder, from filesFolder; a team with no site has none
        Assert.AreEqual(("https://t.sharepoint.com/sites/lab", "General"), await rest.ChannelFilesAsync(lab, new ChannelInfo("19:general@thread.tacv2", "General", true, false), null, none));
        Assert.IsNull(await rest.ChannelFilesAsync(lab with { GroupId = "g-nosite" }, new ChannelInfo("19:x@thread.tacv2", "General", true, false), null, none));

        // a shared channel's: the folder its thread names, in a site of its own, with nothing asked of Graph
        var asked = graph.Asked.Count;
        var shared = new ThreadDetails("https://t.sharepoint.com/sites/lab-Design", "/sites/lab-Design/Shared Documents/Design", 3, 1, 1, null);
        Assert.AreEqual(("https://t.sharepoint.com/sites/lab-Design", "Design"), await rest.ChannelFilesAsync(lab, new ChannelInfo("19:design@thread.tacv2", "Design", false, false) { Shared = true }, shared, none));
        Assert.AreEqual(asked, graph.Asked.Count);

        // its children, both pages on Graph and not the one off it; the drive filesFolder named, not looked up again
        var files = await rest.FolderAsync("https://t.sharepoint.com/sites/lab", "General", none);
        CollectionAssert.AreEqual(new[] { "Specs", "plan.txt", "older.txt" }, files.Select(f => f.Name).ToArray());
        Assert.IsTrue(files[0].IsFolder);
        Assert.IsFalse(graph.Asked.Any(a => a.Uri.AbsolutePath.Contains("/sites/", StringComparison.Ordinal) && a.Uri.AbsolutePath.Contains("lab", StringComparison.Ordinal)));

        // a file by its path, with Graph's download address; a shared one by its own address
        Assert.AreEqual("https://t.sharepoint.com/sites/lab/_layouts/15/download.aspx?UniqueId=1", (await rest.FileAsync("https://t.sharepoint.com/sites/lab", "General/plan.txt", null, none))!.DownloadUrl);
        const string Shared = "https://t.sharepoint.com/sites/lab/Shared Documents/General/report.docx";
        Assert.AreEqual("report.docx", (await rest.FileAsync("https://t.sharepoint.com/sites/lab", "General/report.docx", Shared, none))!.Name);
        Assert.IsTrue(graph.Asked.Any(a => a.Uri.AbsolutePath == $"/v1.0/shares/{TeamsFiles.ShareId(Shared)}/driveItem"));

        // another site's library: its drive found from its path, once
        await rest.FolderAsync("https://t.sharepoint.com/sites/Mark8", "", none);
        CollectionAssert.AreEqual(new[] { "Plan.docx" }, (await rest.FolderAsync("https://t.sharepoint.com/sites/Mark8", "", none)).Select(f => f.Name).ToArray());
        Assert.AreEqual(1, graph.Asked.Count(a => a.Uri.AbsolutePath.EndsWith("/sites/t.sharepoint.com:/sites/Mark8:/drive", StringComparison.Ordinal)));

        // the group sites: Graph's Microsoft 365 groups, the public ones and those the account is in, each without its site
        var sites = await rest.GroupSitesAsync(none);
        CollectionAssert.AreEquivalent(new[] { "g-lab", "g-mark8", "g-private-in" }, sites.Select(s => s.GroupId).ToArray(), "not a private or hidden group the account is not in");
        Assert.IsTrue(sites.All(s => s.SiteUrl is null));
        Assert.AreEqual("The Mark 8", sites.Single(s => s.GroupId == "g-mark8").Description);
        Assert.IsFalse(graph.Asked.Any(a => a.Uri.AbsolutePath == "/v1.0/search/query"), "no search where Graph lists the groups");

        // the account's groups given as ids alone (as Graph gives them to a token that may not read groups, the sandbox
        // showed): its teams' instead, not a list of ids
        var mine = await rest.MyGroupsAsync([lab], none);
        Assert.AreEqual((GroupsScope.Teams, "AnyFS Lab"), (mine.Scope, mine.Groups.Single().Name));

        // a group's own site, from its group's drive, looked up once
        Assert.AreEqual("https://t.sharepoint.com/sites/lab", await rest.SiteOfGroupAsync("g-lab", none));
        Assert.AreEqual("https://t.sharepoint.com/sites/lab", await rest.SiteOfGroupAsync("g-lab", none));
        Assert.AreEqual(1, graph.Asked.Count(a => a.Uri.AbsolutePath == "/v1.0/groups/g-lab/drive"));

        // Graph's token, to Graph's host alone
        Assert.IsTrue(graph.Asked.All(a => a.Uri.Host == "graph.microsoft.us" && a.Bearer == token), string.Join("\n", graph.Asked.Select(a => a.Uri)));
    }

    [TestMethod]
    public async Task WhereGraphRefusesItsGroupsTheSitesAreSearchedAsFarAsSearchReaches()
    {
        // a Graph token without Group.Read.All (the AnyFS app's in the sandbox): Microsoft Search, whose reach is 1,000 sites
        // and whose paging is reported to say there is more past the end, so it stops there
        var graph = new GraphFiles { ListsGroups = false };
        var token = GraphToken();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (s, _, _) => Task.FromResult(s == TeamsService.Graph ? token : "core"), concurrency: 2, NullLogger.Instance, graph,
            sharePointHost: () => null, inHand: s => s == TeamsService.Graph ? token : null);

        var sites = await rest.GroupSitesAsync(CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "AnyFS Lab", "Mark 8 Project Team", "Retail" }, sites.Select(s => s.Name).ToArray(), "both pages; none off SharePoint");
        Assert.IsTrue(sites.All(s => s.GroupId is null && s.SiteUrl is not null));
        var searches = graph.Asked.Where(a => a.Uri.AbsolutePath == "/v1.0/search/query").Select(a => a.Body!).ToList();
        Assert.AreEqual(2, searches.Count, "no page from 1,000 on, though the last still says there are more");
        StringAssert.Contains(searches[1], "\"from\":500");

        // nor is every group listed, nor the account's, without it
        Assert.IsNull(await rest.AllGroupsAsync([], sites, CancellationToken.None));
        Assert.AreEqual(GroupsScope.Teams, (await rest.MyGroupsAsync([], CancellationToken.None)).Scope);
    }

    [TestMethod]
    public void ATokenGoesToItsOwnServiceAlone()
    {
        Assert.IsTrue(TeamsRest.MayCarry(TeamsService.SharePoint, "https://t.sharepoint.com/sites/x/_api/v2.0/drive/root"));
        Assert.IsTrue(TeamsRest.MayCarry(TeamsService.SharePoint, "https://t-my.sharepoint.us/personal/x/_api/v2.0/drive/root"));
        Assert.IsFalse(TeamsRest.MayCarry(TeamsService.SharePoint, "https://graph.microsoft.com/v1.0/me"));
        Assert.IsFalse(TeamsRest.MayCarry(TeamsService.SharePoint, "http://t.sharepoint.com/sites/x"), "https only");
        Assert.IsTrue(TeamsRest.MayCarry(TeamsService.Graph, "https://graph.microsoft.us/v1.0/search/query"));
        Assert.IsTrue(TeamsRest.MayCarry(TeamsService.Graph, "https://dod-graph.microsoft.us/v1.0/me/drive"));
        Assert.IsFalse(TeamsRest.MayCarry(TeamsService.Graph, "https://t.sharepoint.com/_api/search/query"));
        Assert.IsFalse(TeamsRest.MayCarry(TeamsService.Graph, "https://graph.microsoft.com.evil.example/v1.0/me"));
        Assert.IsTrue(TeamsRest.MayCarry(TeamsService.ChatService, "https://apac.ng.msg.teams.microsoft.com/v1/users/ME/conversations"));
    }

    [TestMethod]
    public async Task ARefusalIsNotAskedAgainTwiceNorAfterA403()
    {
        // a service that refuses every token: one fresh one is asked for, then the refusal stands
        var refusals = 0;
        await using var always401 = new TeamsRest(new Uri("https://teams.test"), (_, refused, _) =>
        {
            refusals += refused is null ? 0 : 1;
            return Task.FromResult("token");
        }, concurrency: 2, NullLogger.Instance, new Service(_ => HttpStatusCode.Unauthorized));
        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => always401.StructureAsync(CancellationToken.None));
        Assert.AreEqual(VfsError.AccessDenied, ex.Error);
        Assert.AreEqual(1, refusals, "one fresh token, not a loop");

        // a 403 is the account's permission, not the token: no fresh one
        refusals = 0;
        await using var forbidden = new TeamsRest(new Uri("https://teams.test"), (_, refused, _) =>
        {
            refusals += refused is null ? 0 : 1;
            return Task.FromResult("token");
        }, concurrency: 2, NullLogger.Instance, new Service(_ => HttpStatusCode.Forbidden));
        ex = await Assert.ThrowsExactlyAsync<VfsException>(() => forbidden.StructureAsync(CancellationToken.None));
        Assert.AreEqual(VfsError.AccessDenied, ex.Error);
        Assert.AreEqual(0, refusals);
    }

    // the shapes a GCC High account's call history, activity feed and channel threads have (the work probe, 30-Oct-2026):
    // call-log and activity held as JSON strings (or objects), the feed repeating the mentions
    private const string CallsNewest = """
        {"messages":[
          {"id":"2","messagetype":"Event/Call","composetime":"2026-10-30T02:00:00.000Z","properties":{"call-log":"{\"startTime\":\"2026-10-30T01:00:00.000Z\",\"connectTime\":\"2026-10-30T01:00:05.000Z\",\"endTime\":\"2026-10-30T01:12:05.000Z\",\"callDirection\":\"outgoing\",\"callType\":\"twoParty\",\"callState\":\"accepted\",\"originatorParticipant\":{\"id\":\"8:orgid:me\",\"displayName\":\"Tester\"},\"targetParticipant\":{\"id\":\"8:orgid:jane\",\"displayName\":\"Jane Doe\"},\"participants\":[\"8:orgid:me\",\"8:orgid:jane\"]}"}},
          {"id":"1","messagetype":"Event/Call","composetime":"2026-10-29T02:00:00.000Z","properties":{"call-log":{"startTime":"2026-10-29T01:00:00.000Z","callDirection":"incoming","callType":"twoParty","callState":"missed","originatorParticipant":{"displayName":"John Roe"},"targetParticipant":{"displayName":"Tester"},"participantList":[{"id":"a"},{"id":"b"},{"id":"c"}]}}}
        ],"_metadata":{"backwardLink":"https://chat.test/v1/users/ME/conversations/48%3Acalllogs/messages?startTime=1&syncState=older"}}
        """;

    private const string CallsOlder = """
        {"messages":[
          {"id":"0","messagetype":"Event/Call","properties":{"call-log":"{\"startTime\":\"2026-10-28T01:00:00.000Z\",\"callDirection\":\"outgoing\",\"callType\":\"group\",\"callState\":\"accepted\"}"}},
          {"id":"x","messagetype":"Text","properties":{"call-log":"not json"}}
        ],"_metadata":{}}
        """;

    private const string Mentions = """
        {"messages":[
          {"id":"7","messagetype":"Text","composetime":"2026-10-30T03:00:00.000Z","properties":{"activity":"{\"activityType\":\"mentions\",\"activitySubtype\":\"mention\",\"activityTimestamp\":\"2026-10-30T03:00:00.000Z\",\"sourceThreadId\":\"19:general\",\"sourceMessageId\":\"1001\",\"sourceUserImDisplayName\":\"Jane Doe\",\"messagePreview\":\"@Tester look\"}"}}
        ],"_metadata":{}}
        """;

    private const string Notifications = """
        {"messages":[
          {"id":"6","messagetype":"Text","composetime":"2026-10-30T03:00:01.000Z","properties":{"activity":"{\"activityType\":\"mentions\",\"activitySubtype\":\"mention\",\"activityTimestamp\":\"2026-10-30T03:00:00.000Z\",\"sourceThreadId\":\"19:general\",\"sourceMessageId\":\"1001\",\"sourceUserImDisplayName\":\"Jane Doe\",\"messagePreview\":\"@Tester look\"}"}},
          {"id":"5","messagetype":"Text","composetime":"2026-10-30T02:30:00.000Z","imdisplayname":"John Roe","properties":{"activity":{"activityType":"reactionInChat","activitySubtype":"like","sourceThreadId":"19:chat","sourceMessageId":"1001"}}},
          {"id":"4","messagetype":"Text","composetime":"2026-10-30T02:00:00.000Z","properties":{"activity":"{\"activityType\":\"msGraph\",\"activitySubtype\":\"privateMeetingCreated\",\"activityTimestamp\":\"2026-10-30T01:59:00.000Z\"}"}}
        ],"_metadata":{}}
        """;

    // the saved messages as the sandbox keeps them (December 2026): newest change first; a channel's reply (its thread's
    // opening message named), a chat's message, one unsaved since (its entry stays, said so), one held as a JSON string
    private const string Saved = """
        {"messages":[
          {"id":"13","messagetype":"Text","content":"","composetime":"2026-12-14T11:21:57.153Z","properties":{"activity":{"activityType":"savedMessage","activityReason":"deleted","activitySubtype":"unSaved","activityTimestamp":"2026-12-14T11:21:55.612Z","sourceThreadId":"19:general","sourceMessageId":1003,"sourceReplyChainId":1001,"sourceUserImDisplayName":"Jane Doe","messagePreview":"No longer kept","sourceThreadTopic":"Lab","sourceThreadType":"space"},"isread":true}},
          {"id":"12","messagetype":"Text","content":"","composetime":"2026-12-14T11:21:58.658Z","properties":{"activity":{"activityType":"savedMessage","activityReason":"saved","activitySubtype":"saved","activityTimestamp":"2026-12-14T11:21:55.877Z","sourceThreadId":"19:chat","sourceMessageId":2001,"sourceReplyChainId":2001,"sourceUserId":"8:orgid:john","sourceUserImDisplayName":"John Roe","messagePreview":"The plan","sourceThreadTopic":"","sourceThreadType":"chat"}}},
          {"id":"11","messagetype":"Text","content":"","composetime":"2026-12-14T11:21:57.172Z","properties":{"activity":"{\"activityType\":\"savedMessage\",\"activityReason\":\"saved\",\"activitySubtype\":\"saved\",\"activityTimestamp\":\"2026-12-14T11:21:55.347Z\",\"sourceThreadId\":\"19:general\",\"sourceMessageId\":1002,\"sourceReplyChainId\":1001,\"sourceUserImDisplayName\":\"Jane Doe\",\"messagePreview\":\"A reply\",\"sourceThreadTopic\":\"Lab\"}"}},
          {"id":"10","messagetype":"Text","properties":{"activity":{"activityType":"somethingElse","sourceThreadId":"19:general","sourceMessageId":1}}}
        ],"_metadata":{}}
        """;

    private const string Thread = """
        {"id":"19:general","type":"Thread","properties":{"sharepointSiteUrl":"https://t.sharepoint.com/sites/anyfslab/","channelDocsFolderRelativeUrl":"/sites/anyfslab/Shared Documents/General"},
         "rosterSummary":{"memberCount":12,"botCount":1,"readerCount":0,"roleCounts":{"User":10,"Admin":2},"externalMemberCount":0,"explicitlyAddedCount":0,"blockedCount":0}}
        """;

    private const string Structure = """
        {"teams":[{"id":"19:team","displayName":"Lab","description":"The lab","smtpAddress":"lab@t.com","classification":"Internal","isFavorite":true,"isTeamLocked":true,"accessType":1,"memberRoleString":"Admin",
          "membershipSummary":{"totalMemberCount":12,"adminRoleCount":2,"botCount":1},
          "channels":[{"id":"19:general","displayName":"General","isGeneral":true,"description":"Everything","creationTime":"2026-10-01T00:00:00Z","creator":"8:orgid:jane","isShared":true,"isFavorite":true,
            "tabs":[{"name":"Wiki","tabType":"website","settings":{"subtype":"webpage","websiteUrl":"https://wiki.t.com/x"}},{"name":"Plan.docx","tabType":"files","settings":{"subtype":"pinnedFile"}},
                    {"name":"Planner","tabType":"extension","settings":{}},{"name":"","tabType":"website"},{"name":"Odd","tabType":"website","settings":{"websiteUrl":"javascript:alert(1)"}}]}]}],
         "chats":[{"id":"19:old","title":"Old","hidden":true,"createdAt":"2026-10-01T09:00:00.000Z","creator":"8:orgid:jane","isExternal":true,
                   "members":[{"mri":"8:orgid:me","objectId":"me","role":"Admin","isMuted":true},{"mri":"8:orgid:jane","objectId":"jane","role":"Admin","isMuted":false}],
                   "pinnedItems":[{"messageId":"1001"},"1002",{"other":"x"},{"itemType":0,"itemId":"1003"}]},
                  {"id":"19:new","title":"New","members":[{"mri":"8:orgid:me","isMuted":false},{"mri":"8:orgid:ann","isMuted":true}],"pinnedItems":"[{\"id\":\"2001\"}]",
                   "meetingInformation":{"subject":"Weekly sync","location":"Room 1","startTime":"2026-10-30T10:00:00Z","endTime":"2026-10-30T11:00:00Z","exchangeId":"x","iCalUid":"x",
                     "isCancelled":false,"meetingJoinUrl":"https://teams.microsoft.us/l/meetup-join/x","organizerId":"jane-oid","coOrganizerIds":[],"tenantId":"t",
                     "eventRecurrenceRange":{"startDate":"2026-10-01","endDate":"2026-12-31"},"eventRecurrencePattern":{"patternType":"weekly","weekly":{"interval":1,"daysOfTheWeek":["monday","thursday"]}},
                     "appointmentType":"occurrence","meetingType":"Recurring","scenario":"x"},
                   "userMeetingInfo":{"rsvpStatus":"accepted"}}]}
        """;

    /// <summary>The chat service's special conversations and threads, and the aggregator: an account with no 48:mentions where <paramref name="noMentions"/>.</summary>
    private sealed class Feeds(bool noMentions = false) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            lock (Asked)
            {
                Asked.Add(path + uri.Query);
            }

            var body = path switch
            {
                "/api/authsvc/v1.0/authz" => Authz,
                "/api/v3/teams/users/me" => Structure,
                "/v1/users/ME/conversations/48:calllogs/messages" when uri.Query.Contains("syncState", StringComparison.Ordinal) => CallsOlder,
                "/v1/users/ME/conversations/48:calllogs/messages" => CallsNewest,
                "/v1/users/ME/conversations/48:mentions/messages" when !noMentions => Mentions,
                "/v1/users/ME/conversations/48:notifications/messages" => Notifications,
                "/v1/users/ME/conversations/48:saved/messages" => Saved,
                "/v1/threads/19:general" => Thread,

                // a thread's roster as the sandbox's chat service pages it: a next link while there are more; the second page's
                // names a member again and links off the chat service
                "/v1/threads/19:general/members" when uri.Query.Contains("continuationToken=more", StringComparison.Ordinal) => """
                    {"totalMemberCount":12,"members":[{"id":"8:orgid:jane","type":"ThreadMember","role":"User"},{"id":"28:polly","type":"ThreadMember","role":"User"}],
                     "rosterVersion":1,"nextLink":"https://elsewhere.test/v1/threads/19:general/members?stolen=1","isDeleted":false}
                    """,
                "/v1/threads/19:general/members" => """
                    {"totalMemberCount":12,"members":[{"id":"8:orgid:me","type":"ThreadMember","role":"Admin","capabilities":["kickMember"]},{"id":"8:orgid:jane","type":"ThreadMember","role":"User"},{"id":"","role":"User"}],
                     "rosterVersion":1,"nextLink":"https://chat.test/v1/threads/19:general/members?pageSize=2&continuationToken=more","isDeleted":false}
                    """,
                "/v1/threads/19:odd" => """{"properties":{"sharepointSiteUrl":"https://evil.example/sites/x","channelDocsFolderRelativeUrl":"/sites/x/Shared Documents/Odd"},"rosterSummary":{"memberCount":"3"}}""",

                // the middle tier's people, as the sandbox's lookup answers (userType, type, tenantName)
                "/beta/users/fetchShortProfile" => """
                    [{"mri":"8:orgid:jane","displayName":"Jane Doe","userType":"Member","type":"ADUser","tenantName":"Contoso","email":"jane@contoso.com","userPrincipalName":"jdoe@contoso.com","jobTitle":"Engineer","department":"Platform"},
                     {"mri":"8:orgid:ann","displayName":"Ann Lee","userType":"Guest","type":"ADUser","tenantName":"Contoso","userPrincipalName":"ann@fabrikam.com","jobTitle":""},
                     {"mri":"28:polly","displayName":"Polly","type":"BOT","accountEnabled":true,"userPrincipalName":"28:polly"},
                     {"mri":"8:orgid:kim","displayName":"Kim Park","userType":"Member","type":"ADUser","tenantName":"Fabrikam"}]
                    """,
                _ => null,
            };
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json") });
        }
    }

    [TestMethod]
    public async Task TheCallHistoryIsReadNewestFirstAcrossPagesAndNoFurtherThanAsked()
    {
        var service = new Feeds();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, service);

        var calls = await rest.CallsAsync(10, CancellationToken.None);
        Assert.IsNotNull(calls);
        Assert.AreEqual(3, calls.Count, "both pages; a message whose call-log is not JSON is left out");
        var made = calls[0];
        Assert.AreEqual(DateTimeOffset.Parse("2026-10-30T01:00:00Z"), made.Start);
        Assert.AreEqual(DateTimeOffset.Parse("2026-10-30T01:12:05Z"), made.End);
        Assert.AreEqual(("outgoing", "twoParty", "accepted", "Jane Doe", 2), (made.Direction, made.Type, made.State, made.Target, made.Participants));
        Assert.AreEqual(("incoming", "missed", "John Roe", 3), (calls[1].Direction, calls[1].State, calls[1].Originator, calls[1].Participants), "a call-log given as an object; participantList counted");
        Assert.AreEqual("group", calls[2].Type);

        // no further back than asked: the first page held enough
        service.Asked.Clear();
        Assert.AreEqual(2, (await rest.CallsAsync(2, CancellationToken.None))!.Count);
        Assert.IsFalse(service.Asked.Any(a => a.Contains("syncState", StringComparison.Ordinal)), "the older page is not read");
    }

    [TestMethod]
    public async Task TheActivityFeedHasEachMentionOnceAndNoFeedsIsNoActivity()
    {
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new Feeds());
        var items = await rest.ActivityAsync(10, CancellationToken.None);
        Assert.IsNotNull(items);
        Assert.AreEqual(3, items.Count, "the feed's copy of the mention is left out");
        var mention = items[0];
        Assert.AreEqual((true, "mentions", "Jane Doe", "19:general", "@Tester look"), (mention.Mention, mention.Type, mention.From, mention.ThreadId, mention.Preview));
        Assert.AreEqual((false, "reactionInChat", "like", "John Roe"), (items[1].Mention, items[1].Type, items[1].Subtype, items[1].From), "the same message reacted to is not a mention; its sender's name from the message");
        Assert.AreEqual(("privateMeetingCreated", DateTimeOffset.Parse("2026-10-30T01:59:00Z")), (items[2].Subtype, items[2].When));

        // no 48:mentions: the feed's mentions are the mentions
        await using var feedOnly = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new Feeds(noMentions: true));
        var fromFeed = await feedOnly.ActivityAsync(10, CancellationToken.None);
        Assert.AreEqual(1, fromFeed!.Count(i => i.Mention));

        // an account with neither (the sandbox's has no call history either): nothing, not a failure
        await using var none = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new Service(_ => HttpStatusCode.OK));
        Assert.IsNull(await none.ActivityAsync(10, CancellationToken.None));
        Assert.IsNull(await none.CallsAsync(10, CancellationToken.None));
    }

    [TestMethod]
    public async Task TheSavedMessagesAreThoseStillSavedNewestFirstAndNeverSavingIsNone()
    {
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new Feeds());
        var saved = await rest.SavedAsync(CancellationToken.None);
        Assert.IsNotNull(saved);
        Assert.AreEqual(2, saved.Count, "one unsaved since keeps its entry and is left out; another kind of entry is none of them");
        Assert.AreEqual(new SavedMessage(DateTimeOffset.Parse("2026-12-14T11:21:55.877Z"), "19:chat", "2001", "2001", "John Roe", null, "The plan"), saved[0], "a chat's message: its own thread, no topic");
        Assert.AreEqual(new SavedMessage(DateTimeOffset.Parse("2026-12-14T11:21:55.347Z"), "19:general", "1002", "1001", "Jane Doe", "Lab", "A reply"), saved[1], "a reply, its activity held as a string: its thread's opening message named");

        // an account that never saved one: the chat service has no such conversation
        await using var none = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new Service(_ => HttpStatusCode.OK));
        Assert.IsNull(await none.SavedAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task AChannelsThreadTellsItsSiteFolderAndRoster()
    {
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new Feeds());
        var details = await rest.ThreadDetailsAsync("19:general", CancellationToken.None);
        Assert.AreEqual(new ThreadDetails("https://t.sharepoint.com/sites/anyfslab", "/sites/anyfslab/Shared Documents/General", 12, 2, 0, 1), details);

        // a site off SharePoint is not taken; a count given as a string is left out; a thread not answered for is none
        var odd = await rest.ThreadDetailsAsync("19:odd", CancellationToken.None);
        Assert.AreEqual(new ThreadDetails(null, "/sites/x/Shared Documents/Odd", null, null, null, null), odd);
        Assert.IsNull(await rest.ThreadDetailsAsync("19:gone", CancellationToken.None));
    }

    [TestMethod]
    public async Task TheStructureCarriesTheTeamsChannelsTabsAndHiddenChats()
    {
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new Feeds()) { Mri = "8:orgid:me" };
        var structure = await rest.StructureAsync(CancellationToken.None);

        var team = structure.Teams.Single();
        Assert.AreEqual(("The lab", "lab@t.com", "Internal", true, true, false, 1, true), (team.Description, team.Mail, team.Classification, team.Favourite, team.Locked, team.Archived, team.AccessType, team.Owner));
        Assert.AreEqual((12, 2, 1), (team.Members, team.Owners, team.Bots));

        var general = team.Channels.Single();
        Assert.AreEqual(("Everything", DateTimeOffset.Parse("2026-10-01T00:00:00Z"), "8:orgid:jane", true, true), (general.Description, general.Created, general.CreatorMri, general.Shared, general.Favourite));
        CollectionAssert.AreEqual(new[]
        {
            new TabInfo("Wiki", "Website", "https://wiki.t.com/x"),
            new TabInfo("Plan.docx", "Pinned file", null),
            new TabInfo("Planner", "App", null),
            new TabInfo("Odd", "Website", null),
        }, general.Tabs.ToArray(), "one with no name left out; a website's address only where it is a web address");

        CollectionAssert.AreEqual(new[] { "Old", "New" }, structure.Chats.Select(c => c.Title).ToArray(), "one hidden in Teams among the others");

        // a chat's start, its maker, other organisations, the account's own mute (not another member's), its pinned messages
        var old = structure.Chats[0];
        Assert.AreEqual((DateTimeOffset.Parse("2026-10-01T09:00:00Z"), "8:orgid:jane", true, true), (old.Created, old.CreatorMri, old.External, old.Muted));
        CollectionAssert.AreEqual(new[] { "1001", "1002", "1003" }, old.PinnedIds.ToArray(), "objects naming the message ({itemType, itemId} as at work) or ids; one naming none left out");
        Assert.IsNull(old.Meeting, "no meeting named");
        var fresh = structure.Chats[1];
        Assert.IsFalse(fresh.Muted, "another member muted it, not the account");
        CollectionAssert.AreEqual(new[] { "2001" }, fresh.PinnedIds.ToArray(), "pinnedItems held as a JSON string");

        // a meeting's chat's meeting, as a GCC High tenant's chats name it, with the account's answer
        Assert.AreEqual(new MeetingInfo("Weekly sync", "Room 1", DateTimeOffset.Parse("2026-10-30T10:00:00Z"), DateTimeOffset.Parse("2026-10-30T11:00:00Z"), false,
            "https://teams.microsoft.us/l/meetup-join/x", "jane-oid", "weekly, on monday, thursday, from 2026-10-01, to 2026-12-31", "Recurring", "accepted"), fresh.Meeting);
    }

    [TestMethod]
    public void AMessageIsPinnedWhereItsPinnedPropertySaysSo()
    {
        bool Pinned(string properties)
        {
            using var doc = JsonDocument.Parse(properties);
            return TeamsRest.PinnedOf(doc.RootElement);
        }

        Assert.IsTrue(Pinned("""{"pinned":true}"""));
        Assert.IsTrue(Pinned("""{"pinned":"true"}"""));
        Assert.IsTrue(Pinned("""{"pinned":1793273720290}"""), "a time");
        Assert.IsTrue(Pinned("""{"pinned":{"pinnedBy":"8:orgid:jane","pinnedTime":1793273720290}}"""));
        Assert.IsTrue(Pinned("""{"pinned":"{\"creatorId\":\"8:orgid:jane\",\"pinnedTime\":\"1793273720290\"}"}"""), "the shape seen at work");
        Assert.IsFalse(Pinned("""{"pinned":{"creatorId":"8:orgid:jane","pinnedTime":0}}"""), "no pin time");
        Assert.IsTrue(Pinned("""{"pinned":"{\"pinnedBy\":\"8:orgid:jane\"}"}"""), "the same held as a string");
        Assert.IsFalse(Pinned("""{"pinned":"false"}"""));
        Assert.IsFalse(Pinned("""{"pinned":{"isPinned":false,"pinnedBy":"8:orgid:jane"}}"""), "unpinned");
        Assert.IsFalse(Pinned("""{"pinned":""}"""));
        Assert.IsFalse(Pinned("""{"edittime":"1"}"""));
    }

    [TestMethod]
    public async Task ThePeopleLookupTellsGuestsBotsAndOrganisations()
    {
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, new Feeds());
        var people = (await rest.PeopleAsync(["8:orgid:jane", "8:orgid:ann", "28:polly", "8:orgid:kim"], CancellationToken.None)).ToDictionary(p => p.Mri);
        Assert.AreEqual((false, false, "Contoso"), (people["8:orgid:jane"].Guest, people["8:orgid:jane"].Bot, people["8:orgid:jane"].Organisation));
        Assert.IsTrue(people["8:orgid:ann"].Guest);
        Assert.AreEqual((true, null), (people["28:polly"].Bot, people["28:polly"].Organisation));
        Assert.AreEqual("Fabrikam", people["8:orgid:kim"].Organisation);

        // and what else it tells of each: an email (a sign-in name that is one will do; a bot's is its mri), a job title, a department
        Assert.AreEqual(("jane@contoso.com", "Engineer", "Platform"), (people["8:orgid:jane"].Email, people["8:orgid:jane"].JobTitle, people["8:orgid:jane"].Department));
        Assert.AreEqual(("ann@fabrikam.com", null, null), (people["8:orgid:ann"].Email, people["8:orgid:ann"].JobTitle, people["8:orgid:ann"].Department));
        Assert.IsNull(people["28:polly"].Email);
        Assert.IsNull(people["8:orgid:kim"].Email);
    }

    // messages as the sandbox's chat service keeps them (December 2026): a forward (its context an object, a second one
    // a JSON string), a subject and an importance, a card beside a message (a JSON string of the list), an announcement
    // (its banner a card), and a card message (its card base64 in its markup: put in by the test)
    private const string Fuller = """
        {"messages":[
          {"id":"5","messagetype":"RichText/Media_Card","composetime":"2026-12-14T11:05:00.000Z","content":"<URIObject type=\"SWIFT.1\"><Swift b64=\"SWIFT\"/></URIObject>","properties":{}},
          {"id":"4","messagetype":"RichText/Html","composetime":"2026-12-14T11:04:00.000Z","content":"<p>Come along</p>","properties":{"subject":" On Friday ","importance":"",
            "cards":[{"appId":"announcement-card","cardClientId":"a1","contentType":"application/vnd.microsoft.teams.messaging-announcementBanner","content":{"title":"Town hall","cardImageType":"colorTheme","cardImageDetails":{"colorTheme":"periwinkleBlue"}}}]}},
          {"id":"3","messagetype":"RichText/Html","composetime":"2026-12-14T11:03:00.000Z","content":"<p>A post with a card</p>","properties":{"cards":"[{\"appId\":\"anyfs-seed\",\"cardClientId\":\"c1\",\"content\":{\"type\":\"AdaptiveCard\",\"body\":[{\"size\":\"extraLarge\",\"text\":\"Seeded card\",\"weight\":\"bolder\",\"type\":\"TextBlock\"},{\"facts\":[{\"title\":\"Status\",\"value\":\"Green\"}],\"type\":\"FactSet\"}],\"actions\":[{\"url\":\"https://example.com/builds/42\",\"title\":\"Open the build\",\"type\":\"Action.OpenUrl\"}],\"version\":\"1.5\"},\"contentType\":\"application/vnd.microsoft.card.adaptive\"}]"}},
          {"id":"2","messagetype":"RichText/Html","composetime":"2026-12-14T11:02:00.000Z","content":"<p>An important post</p>","properties":{"subject":"A post with a subject","importance":"High"}},
          {"id":"1","messagetype":"RichText/Html","composetime":"2026-12-14T11:01:00.000Z","content":"<p>Forwarded</p>\n<blockquote itemtype=\"http://schema.skype.com/Forward\">\n<p>A reply, edited</p>\n</blockquote>",
            "properties":{"forwardTemplateId":"basic_forward_message_template","importance":"normal",
              "originalMessageContext":{"originalSender":"8:orgid:jane","originalSentTime":"2026-10-29T11:35:19.949Z","messageId":1793273719949,"originalThreadId":"19:general","threadType":"space","messageType":"RichText/Html"},
              "originalMessageContext1":"{\"originalSender\":\"8:orgid:john\",\"originalSentTime\":\"2026-10-30T00:00:00Z\"}"}}
        ],"_metadata":{}}
        """;

    [TestMethod]
    public async Task AMessagesSubjectImportanceForwardsAndCardsAreRead()
    {
        var swift = Convert.ToBase64String("""{"type":"message/card","attachments":[{"contentType":"application/vnd.microsoft.card.hero","content":{"title":"Hello","text":"<p>From a <b>bot</b></p>","buttons":[{"type":"openUrl","title":"Docs","value":"https://example.com/docs"}]}}]}"""u8.ToArray());
        await using var rest = Over(new Scripted((_, _) => Json(HttpStatusCode.OK, Fuller.Replace("SWIFT", swift, StringComparison.Ordinal))));
        var messages = (await rest.MessagesAsync("19:general", 50, CancellationToken.None)).Messages.ToDictionary(m => m.Id);

        CollectionAssert.AreEqual(new[] { new ForwardedFrom("8:orgid:jane", DateTimeOffset.Parse("2026-10-29T11:35:19.949Z")), new ForwardedFrom("8:orgid:john", DateTimeOffset.Parse("2026-10-30T00:00:00Z")) },
            messages["1"].Forwards.ToArray(), "each message forwarded: whose, and when");
        Assert.AreEqual((null, null, 0), (messages["1"].Subject, messages["1"].Importance, messages["1"].Cards.Count), "an ordinary importance is none");
        Assert.AreEqual(("A post with a subject", "high"), (messages["2"].Subject, messages["2"].Importance));
        CollectionAssert.AreEqual(new[] { "> *Card:*\n>\n> **Seeded card**\n>\n> - **Status**: Green\n>\n> [Open the build](<https://example.com/builds/42>)" }, messages["3"].Cards.ToArray());
        Assert.AreEqual(("Town hall", "On Friday", null, 0), (messages["4"].Banner, messages["4"].Subject, messages["4"].Importance, messages["4"].Cards.Count), "an announcement's banner is its headline, not a card");
        CollectionAssert.AreEqual(new[] { "> *Card:*\n>\n> **Hello**\n>\n> From a **bot**\n>\n> [Docs](<https://example.com/docs>)" }, messages["5"].Cards.ToArray(), "a card message's own card");
        Assert.AreEqual(0, messages["2"].Forwards.Count);
    }

    [TestMethod]
    public void AMeetingBegunOnTheSpotHasNoTimesOrKindOfItsOwn()
    {
        // as the sandbox's aggregator tells of a Meet-now meeting's chat (December 2026): both times the year 1, the kind a number
        using var doc = JsonDocument.Parse("""
            {"meetingInformation":{"subject":"AnyFS seed meeting","startTime":"0001-01-01T00:00:00Z","endTime":"0001-01-01T00:00:00Z","isCancelled":false,
              "meetingJoinUrl":"https://teams.microsoft.com/l/meetup-join/x","organizerId":"me-oid","meetingType":5,"appointmentType":0}}
            """);
        var meeting = TeamsRest.MeetingOf(doc.RootElement);
        Assert.IsNotNull(meeting);
        Assert.AreEqual(("AnyFS seed meeting", null, null, null, "https://teams.microsoft.com/l/meetup-join/x"), (meeting.Subject, meeting.Start, meeting.End, meeting.Kind, meeting.JoinUrl));
    }

    [TestMethod]
    public async Task ARecordingsFileAndItsTranscriptAreReadFromOneDriveWithSharePointsToken()
    {
        // as SharePoint answers for a video in OneDrive (the sandbox, December 2026): the file, its transcripts, one's entries;
        // a transcript Teams made names each entry's speaker, one put there as WebVTT keeps the speaker in the text
        const string Entries = """
            {"$schema":"http://stream.office.com/schemas/transcript.json","version":"1.0.0","type":"Transcript","entries":[
              {"id":"a","text":"Hello everyone.","speakerId":"u1","speakerDisplayName":"Jane Doe","confidence":0.9,"startOffset":"00:00:01.5000000","endOffset":"00:00:04.0000000","hasBeenEdited":false},
              {"id":"b","text":"  ","speakerDisplayName":"Jane Doe","startOffset":"00:00:05","endOffset":"00:00:06"},
              {"id":"c","text":"<v John Roe>Thanks &amp; hello</v>","confidence":0.0,"startOffset":"00:01:05","endOffset":"00:01:07"}]}
            """;
        var service = new Scripted((request, _) => Uri.UnescapeDataString(request.RequestUri!.AbsolutePath) switch
        {
            "/_api/v2.1/drives/b!drive/items/01ITEM" => Json(HttpStatusCode.OK, """{"id":"01ITEM","name":"rec.mp4","size":123456,"lastModifiedDateTime":"2026-12-14T11:00:00Z","file":{"mimeType":"video/mp4"},"@content.downloadUrl":"https://t-my.sharepoint.com/personal/x/_layouts/15/download.aspx?UniqueId=1&tempauth=x"}"""),
            "/_api/v2.1/drives/b!drive/items/01ITEM/media/transcripts" => Json(HttpStatusCode.OK, """
                {"value":[{"id":"t-old","isDefault":false,"isVisible":true,"createdDateTime":"2026-12-13T00:00:00Z"},{"id":"t-hidden","isDefault":true,"isVisible":false,"createdDateTime":"2026-12-15T00:00:00Z"},
                          {"id":"t-new","isDefault":false,"isVisible":true,"createdDateTime":"2026-12-14T00:00:00Z"}]}
                """),
            "/_api/v2.1/drives/b!drive/items/01ITEM/media/transcripts/t-1/streamContent" => Json(HttpStatusCode.OK, Entries),
            "/_api/v2.1/drives/b!drive/items/01ITEM/media/transcripts/t-new/streamContent" => Json(HttpStatusCode.OK, """{"entries":[{"text":"The newest","startOffset":"00:00:00","endOffset":"00:00:02"}]}"""),
            _ => Json(HttpStatusCode.NotFound, "{}"),
        });
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, service,
            sharePointHost: () => "t-my.sharepoint.com", inHand: s => s == TeamsService.SharePoint ? "token" : null);
        var item = new DriveItemRef("https://t-my.sharepoint.com", "b!drive", "01ITEM");

        var file = await rest.DriveItemAsync(item, CancellationToken.None);
        Assert.AreEqual(("rec.mp4", 123456L, true), (file!.Name, file.Length, file.DownloadUrl is not null));
        Assert.IsNull(await rest.DriveItemAsync(item with { ItemId = "gone" }, CancellationToken.None));

        // the one the recording names
        var named = await rest.TranscriptAsync(item, "t-1", CancellationToken.None);
        CollectionAssert.AreEqual(
            new[] { new TranscriptCue("Jane Doe", TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(4), "Hello everyone."), new TranscriptCue("John Roe", TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(67), "Thanks & hello") },
            named!.Cues.ToArray(), "an entry with nothing said is left out; a speaker kept as a voice tag is read from it");

        // none named, or the one named gone: the file's own, the newest of those shown (its default is hidden)
        Assert.AreEqual("The newest", (await rest.TranscriptAsync(item, null, CancellationToken.None))!.Cues.Single().Text);
        Assert.AreEqual("The newest", (await rest.TranscriptAsync(item, "t-gone", CancellationToken.None))!.Cues.Single().Text);
        Assert.IsNull(await rest.TranscriptAsync(item with { ItemId = "none" }, null, CancellationToken.None), "a file with no transcript");

        // SharePoint's token goes to SharePoint and OneDrive alone, whatever a message names
        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => rest.TranscriptAsync(new DriveItemRef("https://files.example.com", "d", "i"), null, CancellationToken.None));
        Assert.AreEqual(VfsError.AccessDenied, ex.Error);
        Assert.IsTrue(service.Asked.All(host => host == "t-my.sharepoint.com"), string.Join(", ", service.Asked.Distinct()));
    }

    [TestMethod]
    public async Task ARostersPagesAreFollowedOnTheChatServicesOwnHostAndNoFurther()
    {
        var service = new Feeds();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, service);
        var roster = await rest.RosterAsync("19:general", CancellationToken.None);
        Assert.IsNotNull(roster);
        Assert.AreEqual(12, roster.Total, "how many the service says there are");
        CollectionAssert.AreEqual(new[] { ("8:orgid:me", true), ("8:orgid:jane", false), ("28:polly", false) }, roster.Members.Select(m => (m.Mri, m.Owner)).ToArray(),
            "both pages, each member once; an owner is the thread's Admin");
        Assert.IsFalse(service.Asked.Any(a => a.Contains("stolen", StringComparison.Ordinal)), "a link to another host is not followed");

        // a thread the chat service does not answer for
        Assert.IsNull(await rest.RosterAsync("19:none", CancellationToken.None));
    }

    /// <summary>Teams' media service, named by the authz call with the skype token it hands out: a recording of 100 bytes, read in ranges.</summary>
    private sealed class Media : HttpMessageHandler
    {
        public List<(Uri Uri, string? Authorization, string? Range)> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            lock (Asked)
            {
                Asked.Add((uri, request.Headers.TryGetValues("Authorization", out var auth) ? auth.Single() : null, request.Headers.Range?.ToString()));
            }

            if (uri.AbsolutePath == "/api/authsvc/v1.0/authz")
            {
                const string Authz = """{"tokens":{"skypeToken":"skype-1","expiresIn":86400},"regionGtms":{"chatServiceAggregator":"https://agg.test","chatService":"https://chat.test","middleTier":"https://mt.test","amsV2":"https://ams.test"}}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Authz, Encoding.UTF8, "application/json") });
            }

            var bytes = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
            var from = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
            var to = (int)Math.Min(99, request.Headers.Range?.Ranges.Single().To ?? 99);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(bytes[from..(to + 1)]) };
            response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, 100);
            return Task.FromResult(response);
        }
    }

    [TestMethod]
    public async Task ARecordingIsMeasuredByItsFirstByte()
    {
        // 10-Nov-2026: the length came from a read from the start, whose answer is the whole video: HttpClient drops the
        // connection after such an answer's headers rather than read hundreds of megabytes to keep it
        var media = new Media();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, media);
        Assert.AreEqual(100L, await rest.MediaLengthAsync("https://ams.test/v1/objects/0-rec/views/video", CancellationToken.None));
        var asked = media.Asked.Single(a => a.Uri.Host == "ams.test");
        Assert.AreEqual(("skype_token skype-1", "bytes=0-0"), (asked.Authorization, asked.Range));

        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => rest.MediaLengthAsync("https://evil.example/v1/objects/0-rec/views/video", CancellationToken.None));
        Assert.AreEqual(VfsError.AccessDenied, ex.Error);
        Assert.IsFalse(media.Asked.Any(a => a.Uri.Host == "evil.example"), "nowhere but the media service");
    }

    [TestMethod]
    public async Task ARecordingIsReadInRangesWithTheSkypeTokenFromTheMediaServiceAlone()
    {
        var media = new Media();
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, media);
        using (var response = await rest.MediaAsync("https://ams.test/v1/objects/0-rec/views/video", 40, CancellationToken.None))
        {
            Assert.AreEqual(100L, response.Content.Headers.ContentRange?.Length);
            CollectionAssert.AreEqual(Enumerable.Range(40, 60).Select(i => (byte)i).ToArray(), await response.Content.ReadAsByteArrayAsync());
        }

        var asked = media.Asked.Single(a => a.Uri.Host == "ams.test");
        Assert.AreEqual(("skype_token skype-1", "bytes=40-"), (asked.Authorization, asked.Range));

        // nowhere else, whatever a message names
        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => rest.MediaAsync("https://evil.example/v1/objects/0-rec/views/video", 0, CancellationToken.None));
        Assert.AreEqual(VfsError.AccessDenied, ex.Error);
        Assert.IsFalse(media.Asked.Any(a => a.Uri.Host == "evil.example"));
    }

    /// <summary>How the media service fake answers a range: with the whole image (200), with the range and the whole's length, or with the range alone.</summary>
    public enum PictureRanges
    {
        Ignored,
        Kept,
        KeptOfUnknownWhole,
    }

    /// <summary>Teams' media service serving one inline image, with its length or without one, counting what the client reads of it.</summary>
    private sealed class Picture(byte[] image, bool withLength, PictureRanges ranges = PictureRanges.Ignored) : HttpMessageHandler
    {
        private long _read;

        public long Read => Interlocked.Read(ref _read);

        /// <summary>The Range header of each request for the image (null for none).</summary>
        public List<string?> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == "/api/authsvc/v1.0/authz")
            {
                const string Authz = """{"tokens":{"skypeToken":"skype-1","expiresIn":86400},"regionGtms":{"chatServiceAggregator":"https://agg.test","chatService":"https://chat.test","middleTier":"https://mt.test","amsV2":"https://ams.test"}}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Authz, Encoding.UTF8, "application/json") });
            }

            lock (Asked)
            {
                Asked.Add(request.Headers.Range?.ToString());
            }

            HttpResponseMessage response;
            if (request.Headers.Range?.Ranges.Single() is { From: { } from } range && ranges != PictureRanges.Ignored)
            {
                var to = Math.Min(image.Length - 1, range.To ?? image.Length - 1);
                var part = image[(int)from..(int)(to + 1)];
                response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(new Counted(part, n => Interlocked.Add(ref _read, n))) };
                response.Content.Headers.ContentRange = ranges == PictureRanges.Kept
                    ? new System.Net.Http.Headers.ContentRangeHeaderValue(from, to, image.Length)
                    : new System.Net.Http.Headers.ContentRangeHeaderValue(from, to);
                response.Content.Headers.ContentLength = part.Length;
            }
            else
            {
                response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Counted(image, n => Interlocked.Add(ref _read, n))) };
                if (withLength)
                {
                    response.Content.Headers.ContentLength = image.Length;
                }
            }

            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            return Task.FromResult(response);
        }

        /// <summary>The image as a stream that cannot seek (so it states no length of itself), counting what is read.</summary>
        private sealed class Counted(byte[] bytes, Action<int> read) : Stream
        {
            private int _at;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override long Position { get => _at; set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var n = Math.Min(count, bytes.Length - _at);
                Array.Copy(bytes, _at, buffer, offset, n);
                _at += n;
                read(n);
                return n;
            }

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [TestMethod]
    [DataRow(true, PictureRanges.Ignored)]
    [DataRow(false, PictureRanges.Ignored)]
    [DataRow(true, PictureRanges.Kept)]
    [DataRow(false, PictureRanges.Kept)]
    [DataRow(true, PictureRanges.KeptOfUnknownWhole)]
    [DataRow(false, PictureRanges.KeptOfUnknownWhole)]
    public async Task AnInlineImageIsMeasuredWithoutBeingKept(bool withLength, PictureRanges ranges)
    {
        // 9-Nov-2026: a listing read each image whole to learn its length and kept it; now its length is the answer's, its
        // type from its first bytes, and where no length comes it is counted as it comes. 10-Nov-2026: the first bytes alone
        // are asked for, so where the service keeps to ranges the rest of the image does not come (HttpClient reads what is
        // left of an unread answer of up to a megabyte, to use its connection again)
        var image = new byte[1 << 20];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10 }.CopyTo(image, 0);
        var service = new Picture(image, withLength, ranges);
        await using var rest = new TeamsRest(new Uri("https://teams.test"), (_, _, _) => Task.FromResult("token"), concurrency: 2, NullLogger.Instance, service);
        var measured = await rest.ImageSizeAsync("https://ams.test/v1/objects/0-pic/views/imgo", CancellationToken.None);
        Assert.AreEqual(((long)image.Length, ".png"), measured!.Value);
        var (read, asked) = ranges switch
        {
            PictureRanges.Kept => (12, new string?[] { "bytes=0-11" }),
            PictureRanges.KeptOfUnknownWhole => (withLength ? 24 : 12 + image.Length, new string?[] { "bytes=0-11", null }),
            _ => (withLength ? 12 : image.Length, new string?[] { "bytes=0-11" }),
        };
        Assert.AreEqual(read, service.Read, "the first bytes, for the type; the rest only where nothing gives the length");
        CollectionAssert.AreEqual(asked, service.Asked, "the first bytes asked for; the whole where a part came with no whole's length");
        Assert.IsNull(await rest.ImageSizeAsync("https://evil.example/v1/objects/0-pic/views/imgo", CancellationToken.None), "nowhere but the media service");
    }
}
