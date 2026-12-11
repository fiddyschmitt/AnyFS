using System.Text;
using System.Text.Json.Nodes;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using AnyFS.Sources.Atlassian;
using AnyFS.Sources.Atlassian.Jira;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.Tests;

/// <summary>The lab's Jira as the fake holds it (spec 7.10): the accounts, projects, issues and attachments the tests read.</summary>
internal static class JiraSeed
{
    public const string Token = "jira-tester-token";
    public const string OtherToken = "jira-other-token";
    public const string Password = "tester-password";

    public static readonly DateTimeOffset Day = new(2026, 10, 20, 9, 30, 0, TimeSpan.Zero);

    /// <summary>A megabyte and a bit, the same every time: the large attachment.</summary>
    public static readonly byte[] Large = Enumerable.Range(0, (1 << 20) + 77).Select(i => (byte)(i * 13 % 251)).ToArray();

    public static FakeJira Lab(string root = "/jira")
    {
        var fake = new FakeJira(root: root);
        fake.AddAccount("tester", "Test Er", Token, Password);
        fake.AddAccount("other", "Someone Else", OtherToken);

        var anyfs = fake.AddProject("ANYFS", "AnyFS Lab");
        anyfs.Lead = "tester";
        anyfs.Description = "The lab's own project.";
        anyfs.Components.Add(("Core", "tester", "The core."));
        anyfs.Versions.Add(("1.0", true, "2026-09-01"));
        anyfs.Versions.Add(("1.1", false, null));

        var story = fake.AddIssue(anyfs, "List a project's issues", i =>
        {
            i.Type = "Story";
            i.Status = "In Progress";
            i.StatusCategory = "indeterminate";
            i.Priority = "High";
            i.Assignee = "tester";
            i.Created = Day;
            i.Updated = Day.AddHours(5);
            i.Labels.AddRange(["listing", "jira"]);
            i.Components.Add("Core");
            i.FixVersions.Add("1.1");
            i.Description = "h2. What happens\n\nThe mount *stops*.";
        });
        var diagram = fake.AddAttachment(story, "diagram.png", [137, 80, 78, 71, 1, 2, 3], Day.AddHours(1));
        story.DescriptionHtml = $"<h2>What happens</h2><p>The mount <b>stops</b> answering.</p><ol><li>Mount</li><li>Wait</li></ol>"
            + $"<table><tr><th>Setting</th><th>Value</th></tr><tr><td>Requests</td><td>8</td></tr></table>"
            + $"<pre>var x = 1;</pre><p>See <span class=\"image-wrap\"><img src=\"/jira/secure/attachment/{diagram.Id}/{diagram.Id}_diagram.png\" /></span> and <a href=\"https://example.com/docs\">the docs</a>.</p>";
        story.Custom["customfield_10100"] = ("Story Points", JsonValue.Create(5), null);
        story.Custom["customfield_10101"] = ("Team", new JsonObject { ["value"] = "Platform", ["child"] = new JsonObject { ["value"] = "Storage" } }, null);
        story.Custom["customfield_10102"] = ("Sprint", new JsonArray((JsonNode)"com.atlassian.greenhopper.service.sprint.Sprint@1a2b[id=1,rapidViewId=1,state=ACTIVE,name=Sprint 4,startDate=2026-10-19]"), null);
        story.Custom["customfield_10103"] = ("Acceptance criteria", JsonValue.Create("* lists\n* fast"), "<ul><li>lists</li><li>fast</li></ul>");
        story.Custom["customfield_10104"] = ("Empty field", null, null);
        fake.AddComment(story, "tester", "The first comment.", "<p>The first <b>comment</b>.</p>", Day.AddHours(2));
        fake.AddComment(story, "other", "A second comment.", "<p>A second comment.</p>", Day.AddHours(3));

        var bug = fake.AddIssue(anyfs, "Fix: path \"C:\\temp\\a*b?\" <fails> | sometimes", i => { i.Type = "Bug"; i.Created = Day; i.Updated = Day.AddHours(1); });
        bug.Links.Add(("Blocks", "blocks", "is blocked by", story, true));
        story.Links.Add(("Blocks", "blocks", "is blocked by", bug, false));

        var task = fake.AddIssue(anyfs, "Attachments with the same name", i => { i.Created = Day; i.Updated = Day.AddHours(2); });
        fake.AddAttachment(task, "notes.txt", Encoding.UTF8.GetBytes("first notes\n"), Day.AddHours(1));
        fake.AddAttachment(task, "notes.txt", Encoding.UTF8.GetBytes("second notes, newer\n"), Day.AddHours(2));
        fake.AddAttachment(task, "large.bin", Large, Day.AddHours(3));

        fake.AddIssue(anyfs, "A sub-task of the story", i => { i.Type = "Sub-task"; i.Parent = story; i.Created = Day; i.Updated = Day; });
        fake.AddIssue(anyfs, "An issue already done", i => { i.StatusCategory = "done"; i.Status = "Done"; i.Resolution = "Fixed"; i.Created = Day; i.Updated = Day; });

        var ops = fake.AddProject("OPS", "Operations");
        var many = fake.AddIssue(ops, "An issue with a hundred comments", i => { i.Created = Day; i.Updated = Day; });
        for (var n = 1; n <= 100; n++)
        {
            fake.AddComment(many, "tester", $"Comment number {n}.", $"<p>Comment number {n}.</p>", Day.AddMinutes(n));
        }

        fake.AddIssue(fake.AddProject("HIDDEN", "Hidden from the tester", "other"), "A secret issue");
        var bulk = fake.AddProject("BULK", "Bulk issues");
        for (var n = 1; n <= 250; n++)
        {
            fake.AddIssue(bulk, $"Bulk issue {n}", i => { i.Created = Day; i.Updated = Day; });
        }

        fake.Filters[10200] = ("Operations", "project = OPS ORDER BY key ASC");
        fake.Boards[7] = 10200;
        return fake;
    }

    public static JiraSettings Settings(FakeJira fake, string path = "", string token = Token) => new()
    {
        Address = fake.Server + path,
        AccessToken = token,
        RefreshSeconds = 60,
        Concurrency = 4,
    };
}

/// <summary>The Jira source against <see cref="FakeJira"/> (spec 7.10): the address, the sign-ins, the tree, the files and the walk.</summary>
[TestClass]
public class JiraTests
{
    private static async Task<JiraSource> StartAsync(FakeJira fake, JiraSettings settings, TestSourceContext? context = null, AtlassianStandIn? standIn = null)
    {
        var source = new JiraSource(settings, standIn ?? fake.StandIn());
        await source.InitialiseAsync(context ?? new TestSourceContext(), CancellationToken.None);
        return source;
    }

    private static async Task<List<string>> NamesAsync(ISource source, string path)
    {
        var names = new List<string>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            names.Add(e.Name);
        }

        return names;
    }

    private static async Task<byte[]> ReadAsync(ISource source, string path, long offset = 0)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length - offset];
        var read = await file.ReadFullyAsync(offset, buffer, CancellationToken.None);
        return buffer[..read];
    }

    private static async Task<string> TextAsync(ISource source, string path) => Encoding.UTF8.GetString(await ReadAsync(source, path));

    // --- the address ---------------------------------------------------------------------------------------------------

    [TestMethod]
    [DataRow("", "Server", "")]
    [DataRow("projects/ABC", "Project", "ABC")]
    [DataRow("projects/abc/issues/ABC-12", "Project", "ABC")]
    [DataRow("browse/ABC", "Project", "ABC")]
    [DataRow("browse/ABC-123", "Project", "ABC")]
    [DataRow("plugins/servlet/project-config/OPS/summary", "Project", "OPS")]
    [DataRow("projects/ABC/issues/?filter=allopenissues", "Project", "ABC")]
    [DataRow("issues/?filter=10200", "Filter", "10200")]
    [DataRow("secure/RapidBoard.jspa?rapidView=12&projectKey=ABC", "Board", "12")]
    [DataRow("issues/?jql=project%20%3D%20ABC%20AND%20status%20%3D%20Open", "Jql", "project = ABC AND status = Open")]
    [DataRow("secure/Dashboard.jspa", "Server", "")]
    public void TheAddressNamesTheScope(string rest, string kind, string value)
    {
        var address = AtlassianAddress.Candidates(new Uri("https://jira.example.com/" + rest)).First();
        var scope = JiraScope.From(address, out var problem);
        Assert.IsNotNull(scope, problem);
        Assert.AreEqual(kind, scope.Kind.ToString());
        Assert.AreEqual(value, scope.Value);
    }

    [TestMethod]
    public void AnAddressThatNamesNothingSaysWhat()
    {
        var address = AtlassianAddress.Candidates(new Uri("https://jira.example.com/secure/admin/ViewApplicationProperties.jspa")).First();
        Assert.IsNull(JiraScope.From(address, out var problem));
        StringAssert.Contains(problem, "a project's");
        Assert.IsNull(JiraScope.From(AtlassianAddress.Candidates(new Uri("https://jira.example.com/issues/?filter=-1")).First(), out problem));
        StringAssert.Contains(problem, "save it as a filter");
        Assert.IsNull(JiraScope.From(AtlassianAddress.Candidates(new Uri("https://jira.example.com/issues/?filter=myopenissues")).First(), out problem));
        StringAssert.Contains(problem, "save it as a filter");
    }

    [TestMethod]
    public void FolderNamesGiveBackTheirKeys()
    {
        Assert.AreEqual("ABC-12", JiraScope.KeyOfFolder("ABC-12 Install fails"));
        Assert.AreEqual("ABC-12", JiraScope.KeyOfFolder("abc-12"));
        Assert.IsNull(JiraScope.KeyOfFolder("project.md"));
        Assert.AreEqual("ABC", JiraScope.KeyOfProjectFolder("Alpha (project) (ABC)"));
        Assert.IsNull(JiraScope.KeyOfProjectFolder("Alpha"));
        Assert.AreEqual("(project = OPS)", JiraScope.Condition("project = OPS ORDER BY key ASC"));
        Assert.AreEqual("", JiraScope.Condition("ORDER BY created DESC"));
    }

    [TestMethod]
    public async Task EveryRequestOfTheServerIsARowThatEnds()
    {
        var fake = JiraSeed.Lab();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake), context);
        await source.CountFilesAsync(CancellationToken.None);
        await UpstreamRequestRows.AllEndAsync(context);
        Assert.IsTrue(fake.Requests.Count > 0);
        Assert.AreEqual(fake.Requests.Count, context.UpstreamRequests.Requests.Count, "every one the server saw, and no more");
        Assert.IsTrue(context.UpstreamRequests.Requests.All(r => r.Answer is not null));
    }

    [TestMethod]
    public async Task AnInstallationAtAContextPathIsFoundBelowTheHost()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/ANYFS"));
        Assert.AreEqual("https://jira.fake.test/jira/", source.Session.Address.Base.AbsoluteUri);
        Assert.AreEqual("11.3.12", source.Session.Version);
        Assert.AreEqual(JiraScopeKind.Project, source.Scope.Kind);
    }

    [TestMethod]
    public async Task AConfluenceServerIsNamedForWhatItIs()
    {
        var confluence = new FakeConfluence("https://jira.fake.test", "/jira");
        confluence.AddAccount("tester", "Test Er", JiraSeed.Token);
        var source = new JiraSource(new JiraSettings { Address = confluence.Server, AccessToken = JiraSeed.Token }, confluence.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        StringAssert.Contains(ex.Message, "is Confluence, not Jira");
        await source.DisposeAsync();
    }

    // --- signing in ----------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task ARefusedTokenFailsForGood()
    {
        var fake = JiraSeed.Lab();
        var source = new JiraSource(JiraSeed.Settings(fake, token: "wrong"), fake.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "refused the personal access token");
        await source.DisposeAsync();
    }

    [TestMethod]
    public async Task APasswordSignsInThroughTheTwoStepLoginAndItsSessionIsUsed()
    {
        var fake = JiraSeed.Lab();
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = JiraSeed.Password };
        await using var source = await StartAsync(fake, settings);
        Assert.AreEqual("tester", source.Session.User?.Name);
        Assert.AreEqual(1, fake.Count("POST /jira/rest/tsv/latest/authenticate"));
        Assert.AreEqual(0, fake.Count("login.jsp"));
        CollectionAssert.Contains(await NamesAsync(source, ""), "AnyFS Lab (ANYFS)");
    }

    [TestMethod]
    public async Task AnOlderServerTakesThePasswordThroughSeraphsForm()
    {
        var fake = JiraSeed.Lab();
        fake.TwoStepLogin = false;
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = JiraSeed.Password };
        await using var source = await StartAsync(fake, settings);
        Assert.AreEqual("tester", source.Session.User?.Name);
        Assert.AreEqual(1, fake.Count("POST /jira/login.jsp"));
    }

    [TestMethod]
    public async Task WithoutALoginFormBasicAuthenticationIsTriedWhereAllowed()
    {
        var fake = JiraSeed.Lab();
        fake.TwoStepLogin = false;
        fake.LoginForm = false;
        fake.BasicAllowed = true;
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = JiraSeed.Password };
        await using var source = await StartAsync(fake, settings);
        StringAssert.Contains(source.Session.How, "Basic");
        CollectionAssert.Contains(await NamesAsync(source, ""), "AnyFS Lab (ANYFS)");

        fake.BasicAllowed = false;
        var refused = new JiraSource(settings, fake.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => refused.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        StringAssert.Contains(ex.Message, "single sign-on");
        StringAssert.Contains(ex.Message, "turned off");
        await refused.DisposeAsync();
    }

    [TestMethod]
    public async Task TwoSourcesOfOneServerEachSignInAsTheirOwnAccount()
    {
        // One signs in with a user name and password, the other with the web session of another account. Every sign-in
        // was also left where the dialog's Test leaves its own for the source it starts, under the server's name alone,
        // and the second source to start took the first's: it ran as that account, and kept its session as its own
        // (the review of 21-Nov-2026, R9c)
        var fake = JiraSeed.Lab();
        fake.AddAccount("colleague", "Col League");
        await using var first = await StartAsync(fake, new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = JiraSeed.Password });
        Assert.AreEqual("tester", first.Session.User?.Name);

        var asked = 0;
        var browser = fake.StandIn((_, _) => { asked++; return Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("colleague")]); });
        await using var second = await StartAsync(fake, new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.WebSession }, standIn: browser);
        Assert.AreEqual("colleague", second.Session.User?.Name);
        Assert.AreEqual(1, asked, "its own sign-in, in its own browser");
    }

    [TestMethod]
    public async Task TheTestTriesThePasswordAsTypedThoughASourceIsSignedIn()
    {
        // the Test took the session a running source had just left, and said a wrong password worked
        var fake = JiraSeed.Lab();
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = JiraSeed.Password };
        await using var running = await StartAsync(fake, settings);

        var typed = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = "wrong" };
        var result = await JiraPlugin.TestAsync(typed, new Progress<string>(), fake.StandIn(), CancellationToken.None);
        Assert.IsFalse(result.Success, result.Message);
    }

    [TestMethod]
    public async Task TheTestsSignInGoesToTheSourceStartedFromItAndToThatOneAlone()
    {
        var fake = JiraSeed.Lab();
        var asked = 0;
        var browser = fake.StandIn((_, _) => { asked++; return Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]); });
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.WebSession };
        var result = await JiraPlugin.TestAsync(settings, new Progress<string>(), browser, CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(1, asked);

        await using var started = await StartAsync(fake, settings, standIn: browser);
        Assert.AreEqual(1, asked, "the person is not asked again by the source the dialog starts");
        Assert.AreEqual("with the session kept from before", started.Session.How);

        // it was that source's from then on: another signs in for itself
        await using var another = await StartAsync(fake, settings, standIn: browser);
        Assert.AreEqual(2, asked);
    }
    [TestMethod]
    public async Task AWrongPasswordIsRefusedOnceAndNotGivenAgain()
    {
        var fake = JiraSeed.Lab();
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = "wrong" };
        var source = new JiraSource(settings, fake.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "refused the user name and password");
        Assert.IsTrue(fake.FailedLogins <= 2, $"{fake.FailedLogins} failed sign-ins: a server asks for a CAPTCHA after three");
        await source.DisposeAsync();
    }

    [TestMethod]
    public async Task AWebSessionTakesTheBrowsersCookiesAndRenewsThemWhenTheSessionEnds()
    {
        var fake = JiraSeed.Lab();
        var signIns = 0;
        var standIn = fake.StandIn((_, _) => { signIns++; return Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]); });
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.WebSession, RefreshSeconds = 0 };
        await using var source = await StartAsync(fake, settings, standIn: standIn);
        Assert.AreEqual(1, signIns);
        Assert.AreEqual("Test Er", source.Session.User?.DisplayName);

        fake.EndSessions();
        CollectionAssert.Contains(await NamesAsync(source, ""), "AnyFS Lab (ANYFS)");
        Assert.AreEqual(2, signIns, "the lapsed session was renewed through the browser once");
    }

    [TestMethod]
    public async Task AStartTheHostRetriesByItselfShowsNoSignInWindow()
    {
        var fake = JiraSeed.Lab(root: "/unattended");
        var asked = new List<bool>();
        var standIn = fake.StandIn((interactive, _) =>
        {
            asked.Add(interactive);
            return interactive
                ? Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")])
                : throw new SignInRequiredException("the browser sign-in for the server has lapsed; sign in again", permanent: false);
        });
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.WebSession };
        using var context = new TestSourceContext { Attended = false };
        var source = new JiraSource(settings, standIn);
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(context, CancellationToken.None));
        await source.DisposeAsync();
        CollectionAssert.AreEqual(new[] { false }, asked, "asked without a window");
        Assert.IsFalse(ex.Permanent);

        context.Attended = true;
        await using var retried = await StartAsync(fake, settings, context, standIn);
        CollectionAssert.AreEqual(new[] { false, true }, asked, "the person's Retry may show one");
    }

    [TestMethod]
    public async Task ASessionTheServerEndedIsSignedInAfreshAndTheLogSaysHowTheServerAnswered()
    {
        var fake = JiraSeed.Lab();
        var signIns = 0;
        var standIn = fake.StandIn((_, _) => { signIns++; return Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]); });
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.WebSession, RefreshSeconds = 0 };
        var log = new LineLogger();
        using var context = new TestSourceContext(logger: log);
        await (await StartAsync(fake, settings, context, standIn)).DisposeAsync();

        fake.EndSessions();
        await using var again = await StartAsync(fake, settings, context, standIn);
        Assert.AreEqual(2, signIns);
        Assert.AreEqual("with the browser", again.Session.How);
        Assert.IsTrue(log.Lines.Any(l => l.Contains("no longer takes the session kept from before (asked who is signed in, it answered 401)", StringComparison.Ordinal)), string.Join("\n", log.Lines));
    }

    [TestMethod]
    public async Task AStartThatCannotReachTheServerLeavesTheKeptSessionForTheRetry()
    {
        // at the host's root, as most installations are, where the failed start and the retry share the sign-in just made
        var fake = JiraSeed.Lab(root: "");
        var network = new Reachability();
        var signIns = 0;
        var standIn = new AtlassianStandIn(() => network.Around(fake.Handler()), (_, _) => { signIns++; return Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]); });
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.WebSession, RefreshSeconds = 0 };
        using var context = new TestSourceContext();
        await (await StartAsync(fake, settings, context, standIn)).DisposeAsync();

        network.Down = true;
        var failed = new JiraSource(settings, standIn);
        await Assert.ThrowsExactlyAsync<SourceFailedException>(() => failed.InitialiseAsync(context, CancellationToken.None));
        await failed.DisposeAsync();

        network.Down = false;
        await using var retried = await StartAsync(fake, settings, context, standIn);
        Assert.AreEqual(1, signIns, "no browser sign-in: the session the server still takes was kept");
        Assert.AreEqual("with the session kept from before", retried.Session.How);
    }

    [TestMethod]
    public async Task AStartStoppedBeforeItSignsInLeavesTheKeptSessionForTheNextStart()
    {
        var fake = JiraSeed.Lab(root: "");
        var network = new Reachability();
        var signIns = 0;
        var standIn = new AtlassianStandIn(() => network.Around(fake.Handler()), (_, _) => { signIns++; return Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]); });
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.WebSession, RefreshSeconds = 0 };
        using var context = new TestSourceContext();
        await (await StartAsync(fake, settings, context, standIn)).DisposeAsync();

        // AnyFS closed while the source starts, its first request not answered yet
        network.Holding = true;
        using var closing = new CancellationTokenSource();
        var stopped = new JiraSource(settings, standIn);
        var starting = stopped.InitialiseAsync(context, closing.Token);
        await network.Held.Task;
        await closing.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => starting);
        await stopped.DisposeAsync();

        network.Holding = false;
        await using var next = await StartAsync(fake, settings, context, standIn);
        Assert.AreEqual(1, signIns, "no browser sign-in: the session the server still takes was kept");
        Assert.AreEqual("with the session kept from before", next.Session.How);
    }

    [TestMethod]
    public async Task ASessionServedAsTheAnonymousUserIsRenewedNotBelieved()
    {
        var fake = JiraSeed.Lab();
        fake.Anonymous = true;
        var signIns = 0;
        var standIn = fake.StandIn((_, _) => { signIns++; return Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]); });
        var settings = new JiraSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.WebSession, RefreshSeconds = 0 };
        await using var source = await StartAsync(fake, settings, standIn: standIn);
        fake.EndSessions();
        CollectionAssert.Contains(await NamesAsync(source, ""), "AnyFS Lab (ANYFS)");
        Assert.AreEqual(2, signIns);
    }

    // --- the tree ------------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task TheServerShowsTheProjectsTheAccountCanBrowse()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake));
        CollectionAssert.AreEqual(new[] { "AnyFS Lab (ANYFS)", "Bulk issues (BULK)", "Operations (OPS)" }, await NamesAsync(source, ""));
    }

    [TestMethod]
    public async Task AProjectShowsItsProjectFileAndAFolderPerIssue()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake));
        var names = await NamesAsync(source, "AnyFS Lab (ANYFS)");
        CollectionAssert.AreEqual(new[]
        {
            "project.md", "ANYFS-1 List a project's issues", "ANYFS-2 Fix_ path _C__temp_a_b__ _fails_ _ sometimes", "ANYFS-3 Attachments with the same name",
            "ANYFS-4 A sub-task of the story", "ANYFS-5 An issue already done",
        }, names);

        var project = await TextAsync(source, "AnyFS Lab (ANYFS)/project.md");
        StringAssert.StartsWith(project, "# AnyFS Lab (ANYFS)\n");
        StringAssert.Contains(project, "**Lead:** Test Er (tester)");
        StringAssert.Contains(project, "- Core (lead Test Er (tester)): The core.");
        StringAssert.Contains(project, "- 1.0 (released 2026-09-01)");
        StringAssert.Contains(project, "- 1.1 (unreleased)");
    }

    [TestMethod]
    public async Task AnIssueIsOneMarkdownFileWithItsFieldsDescriptionAndComments()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/ANYFS"));
        CollectionAssert.AreEqual(new[] { "ANYFS-1.md", "attachments" }, await NamesAsync(source, "ANYFS-1 List a project's issues"));
        var md = await TextAsync(source, "ANYFS-1 List a project's issues/ANYFS-1.md");
        StringAssert.StartsWith(md, "# ANYFS-1 List a project's issues\n\n**Type:** Story  \n**Status:** In Progress  \n**Resolution:** Unresolved  \n**Priority:** High  \n");
        StringAssert.Contains(md, "**Assignee:** Test Er (tester)  \n");
        StringAssert.Contains(md, "**Labels:** listing, jira  \n");
        StringAssert.Contains(md, "**Components:** Core  \n");
        StringAssert.Contains(md, "**Fix versions:** 1.1  \n");
        StringAssert.Contains(md, "**Sub-tasks:** ANYFS-4 A sub-task of the story  \n");
        StringAssert.Contains(md, "**Links:** is blocked by ANYFS-2 Fix: path \"C:\\temp\\a*b?\" <fails> | sometimes  \n");
        StringAssert.Contains(md, "**Story Points:** 5  \n");
        StringAssert.Contains(md, "**Team:** Platform - Storage  \n");
        StringAssert.Contains(md, "**Sprint:** Sprint 4  \n");
        Assert.IsFalse(md.Contains("Rank", StringComparison.Ordinal), "Jira's own rank is left out");
        Assert.IsFalse(md.Contains("Empty field", StringComparison.Ordinal), "a field without a value is left out");
        StringAssert.Contains(md, "**Web:** https://jira.fake.test/jira/browse/ANYFS-1  \n\n---\n\n");
        StringAssert.Contains(md, "## What happens");
        StringAssert.Contains(md, "The mount **stops** answering.");
        StringAssert.Contains(md, "| Setting | Value |");
        StringAssert.Contains(md, "![](attachments/diagram.png)", "the image points at the attachment beside the file");
        StringAssert.Contains(md, "[the docs](https://example.com/docs)");
        StringAssert.Contains(md, "## Acceptance criteria\n\n- lists\n- fast");
        StringAssert.Contains(md, "## Comments\n\n### Test Er (tester), ");
        StringAssert.Contains(md, "The first **comment**.");
        StringAssert.Contains(md, "### Someone Else (other), ");
        Assert.IsTrue(md.IndexOf("The first", StringComparison.Ordinal) < md.IndexOf("A second", StringComparison.Ordinal), "oldest first");
        Assert.IsFalse(md.Contains('\r'), "\\n line ends");
        Assert.AreEqual((await source.StatAsync("ANYFS-1 List a project's issues/ANYFS-1.md", CancellationToken.None))!.Length, Encoding.UTF8.GetByteCount(md));
    }

    [TestMethod]
    public async Task WithoutCommentsTheIssueEndsAtItsDescription()
    {
        var fake = JiraSeed.Lab();
        var settings = JiraSeed.Settings(fake, "/projects/ANYFS");
        settings.Comments = false;
        settings.Attachments = false;
        await using var source = await StartAsync(fake, settings);
        CollectionAssert.AreEqual(new[] { "ANYFS-1.md" }, await NamesAsync(source, "ANYFS-1 List a project's issues"));
        var md = await TextAsync(source, "ANYFS-1 List a project's issues/ANYFS-1.md");
        Assert.IsFalse(md.Contains("## Comments", StringComparison.Ordinal));
        StringAssert.Contains(md, "/jira/secure/attachment/", "without the attachments folder the image points at Jira");
    }

    [TestMethod]
    public async Task AttachmentsKeepTheirNamesATwinNumberedByAge()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/ANYFS"));
        var folder = "ANYFS-3 Attachments with the same name/attachments";
        CollectionAssert.AreEqual(new[] { "notes.txt", "notes (2).txt", "large.bin" }, await NamesAsync(source, folder));
        Assert.AreEqual("first notes\n", await TextAsync(source, folder + "/notes.txt"));
        Assert.AreEqual("second notes, newer\n", await TextAsync(source, folder + "/notes (2).txt"));
        CollectionAssert.AreEqual(JiraSeed.Large, await ReadAsync(source, folder + "/large.bin"));
        CollectionAssert.AreEqual(JiraSeed.Large[1000..], await ReadAsync(source, folder + "/large.bin", 1000));
    }

    [TestMethod]
    public async Task AnIssueOpenedOnItsOwnIsReadAloneAndGoingThroughAProjectReadsThoseAroundIt()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/BULK"));
        var searches = fake.Count("/rest/api/2/search");
        StringAssert.StartsWith(await TextAsync(source, "BULK-101 Bulk issue 101/BULK-101.md"), "# BULK-101 Bulk issue 101\n");
        Assert.AreEqual(searches, fake.Count("/rest/api/2/search"), "one issue, no search");
        Assert.AreEqual(1, fake.Count("GET /jira/rest/api/2/issue/"), "read alone");

        // the next straight after: a client going through the files, and from the third the rest come behind them, more at a time
        // as the server answers quickly (a slow machine leaving a gap between two opens costs another two alone)
        for (var n = 102; n <= 150; n++)
        {
            StringAssert.StartsWith(await TextAsync(source, $"BULK-{n} Bulk issue {n}/BULK-{n}.md"), $"# BULK-{n} Bulk issue {n}\n");
        }

        Assert.IsTrue(fake.Count("/rest/api/2/search") - searches <= 10, "fifty issues, a few searches");
        Assert.IsTrue(fake.Count("GET /jira/rest/api/2/issue/") <= 15, "a few read alone");
    }

    [TestMethod]
    public async Task GoingThroughAProjectsFoldersReadsThoseAroundThem()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/BULK"));
        var searches = fake.Count("/rest/api/2/search");
        for (var n = 101; n <= 150; n++)
        {
            await NamesAsync(source, $"BULK-{n} Bulk issue {n}");
        }

        Assert.IsTrue(fake.Count("/rest/api/2/search") - searches <= 4, "fifty folders, a few searches");
        Assert.AreEqual(1, fake.Count("GET /jira/rest/api/2/issue/"), "the first alone");
    }

    [TestMethod]
    public async Task AnOpenInAProjectBeingGoneThroughIsReadAlone()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/BULK"));

        // a client going straight through the folders, reading those around them
        await NamesAsync(source, "BULK-101 Bulk issue 101");
        await NamesAsync(source, "BULK-102 Bulk issue 102");
        var searches = fake.Count("/rest/api/2/search");
        var alone = fake.Count("GET /jira/rest/api/2/issue/");

        // and someone waiting for one issue waits for no others
        StringAssert.StartsWith(await TextAsync(source, "BULK-190 Bulk issue 190/BULK-190.md"), "# BULK-190");
        Assert.AreEqual(searches, fake.Count("/rest/api/2/search"), "no read of several");
        Assert.AreEqual(alone + 1, fake.Count("GET /jira/rest/api/2/issue/"), "its own");

        // a stat that has to list the folder of its file, as a program does that opens a file by its path
        Assert.IsNotNull(await source.StatAsync("BULK-180 Bulk issue 180/BULK-180.md", CancellationToken.None));
        Assert.AreEqual(searches, fake.Count("/rest/api/2/search"), "no read of several");
        Assert.AreEqual(alone + 2, fake.Count("GET /jira/rest/api/2/issue/"), "its own");
    }

    [TestMethod]
    public async Task AnOpenBesideAClientGoingThroughTheFilesWaitsForNoOthers()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/BULK"));

        // a read of several that does not answer
        using var held = new ManualResetEventSlim();
        fake.Fault = r =>
        {
            if (r.Url.AbsolutePath.EndsWith("/search", StringComparison.Ordinal))
            {
                held.Wait(TimeSpan.FromSeconds(30));
            }

            return null;
        };

        try
        {
            // the third of a run brings those around it, and neither it nor someone opening an issue elsewhere waits for them
            for (var n = 101; n <= 103; n++)
            {
                StringAssert.StartsWith(await TextAsync(source, $"BULK-{n} Bulk issue {n}/BULK-{n}.md").WaitAsync(TimeSpan.FromSeconds(20)), $"# BULK-{n}");
            }

            StringAssert.StartsWith(await TextAsync(source, "BULK-190 Bulk issue 190/BULK-190.md").WaitAsync(TimeSpan.FromSeconds(20)), "# BULK-190");
        }
        finally
        {
            held.Set();
            fake.Fault = null;
        }
    }

    [TestMethod]
    public async Task WhatCannotBeReadTogetherIsReadAloneForAWhile()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/BULK"));
        await TextAsync(source, "BULK-101 Bulk issue 101/BULK-101.md");

        // a server too slow for several at once: a search that fails as one that does not answer does
        fake.Fault = r => r.Url.AbsolutePath.EndsWith("/search", StringComparison.Ordinal) ? FakeAtlassian.Response.Html("<html>busy</html>") : null;
        var before = fake.Count("/rest/api/2/search");
        for (var n = 102; n <= 108; n++)
        {
            StringAssert.StartsWith(await TextAsync(source, $"BULK-{n} Bulk issue {n}/BULK-{n}.md"), $"# BULK-{n}", "read alone instead");
        }

        var tries = fake.Count("/rest/api/2/search") - before;
        Assert.IsTrue(tries is >= 1 and <= 3, $"{tries} tries, as a client goes through the files; not one for every issue");
        fake.Fault = null;
        var searches = fake.Count("/rest/api/2/search");
        StringAssert.StartsWith(await TextAsync(source, "BULK-109 Bulk issue 109/BULK-109.md"), "# BULK-109");
        Assert.AreEqual(searches, fake.Count("/rest/api/2/search"), "alone for a while");
    }

    [TestMethod]
    public async Task AKeptFolderIsNotAskedForAgainUntilTheNextWalk()
    {
        var fake = JiraSeed.Lab();
        var settings = JiraSeed.Settings(fake, "/projects/ANYFS");
        settings.RefreshSeconds = 1;
        await using var source = await StartAsync(fake, settings);
        var issue = (await NamesAsync(source, "")).Single(n => n.StartsWith("ANYFS-1 ", StringComparison.Ordinal));
        await NamesAsync(source, issue);

        // changed, and older than any interval: answered from what is kept, however often, with nothing asked
        fake.AddIssue(fake.Projects.Single(p => p.Key == "ANYFS"), "Made since", i => i.Updated = DateTimeOffset.UtcNow);
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        fake.Requests.Clear();
        for (var i = 0; i < 3; i++)
        {
            CollectionAssert.DoesNotContain((await NamesAsync(source, "")).Select(n => n[(n.IndexOf(' ', StringComparison.Ordinal) + 1)..]).ToList(), "Made since");
            await NamesAsync(source, issue);
        }

        await Task.Delay(100);
        Assert.AreEqual(0, fake.Requests.Count, string.Join("; ", fake.Requests));

        await source.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        CollectionAssert.Contains((await NamesAsync(source, "")).Select(n => n[(n.IndexOf(' ', StringComparison.Ordinal) + 1)..]).ToList(), "Made since", "the walk shows it");
    }

    [TestMethod]
    public async Task AFolderWhoseListingFailedStaysSoUntilTheNextWalk()
    {
        var fake = JiraSeed.Lab();
        var settings = JiraSeed.Settings(fake, "/projects/ANYFS");
        await using var source = await StartAsync(fake, settings);
        var issue = (await NamesAsync(source, "")).Single(n => n.StartsWith("ANYFS-1 ", StringComparison.Ordinal));

        // a service that does not answer, not only a refusal
        var failing = true;
        var asked = 0;
        fake.Fault = r =>
        {
            if (failing && r.Url.AbsolutePath.Contains("/rest/api/2/issue/", StringComparison.Ordinal))
            {
                asked++;
                return FakeAtlassian.Response.Html("<html>busy</html>");
            }

            return null;
        };
        var first = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, issue));
        Assert.AreEqual(VfsError.Unavailable, first.Error);
        var times = asked;
        Assert.IsTrue(times > 0);
        failing = false;
        var again = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, issue));
        Assert.AreEqual(first.Message, again.Message, "answered at once as it failed");
        Assert.AreEqual(times, asked, "nothing asked");

        // the walk lists it again, and it comes back
        await source.WalkAsync(new SourceCounters(), full: true, CancellationToken.None);
        CollectionAssert.Contains(await NamesAsync(source, issue), "ANYFS-1.md");
    }

    [TestMethod]
    public async Task ASignInRenewedLetsGoOfTheFoldersThatFailed()
    {
        var fake = JiraSeed.Lab();
        var standIn = fake.StandIn((_, _) => Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]));
        var settings = new JiraSettings { Address = fake.Server + "/projects/ANYFS", SignInMethod = AtlassianSignInChoices.WebSession };
        await using var source = await StartAsync(fake, settings, standIn: standIn);
        var issue = (await NamesAsync(source, "")).Single(n => n.StartsWith("ANYFS-1 ", StringComparison.Ordinal));

        var failing = true;
        fake.Fault = r => failing && r.Url.AbsolutePath.Contains("/rest/api/2/issue/", StringComparison.Ordinal) ? FakeAtlassian.Response.Message(403, "Refused") : null;
        await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, issue));
        failing = false;
        await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, issue));

        // the session lapses, and the next request that finds out renews it
        var other = (await NamesAsync(source, "")).Single(n => n.StartsWith("ANYFS-2 ", StringComparison.Ordinal));
        fake.EndSessions();
        await NamesAsync(source, other);
        CollectionAssert.Contains(await NamesAsync(source, issue), "ANYFS-1.md", "listed again");
    }

    [TestMethod]
    public async Task AnIssueTheRangeCannotFindIsReadAlone()
    {
        var fake = JiraSeed.Lab();
        fake.Issues.RemoveAll(i => i.Key == "BULK-101");
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/BULK"));
        StringAssert.StartsWith(await TextAsync(source, "BULK-102 Bulk issue 102/BULK-102.md"), "# BULK-102");
    }

    [TestMethod]
    public async Task AnIssueIsFoundByItsKeySoAListingKeptSinceItsSummaryChangedStillOpens()
    {
        var fake = JiraSeed.Lab();
        var settings = JiraSeed.Settings(fake, "/projects/ANYFS");
        settings.RefreshSeconds = 1;
        await using var source = await StartAsync(fake, settings);
        var listed = (await NamesAsync(source, "")).Single(n => n.StartsWith("ANYFS-1 ", StringComparison.Ordinal));
        await TextAsync(source, $"{listed}/ANYFS-1.md");

        fake.IssueAt("ANYFS-1").Summary = "A new summary";
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        CollectionAssert.Contains(await NamesAsync(source, ""), listed, "the listing as it is kept until the next walk");
        StringAssert.StartsWith(await TextAsync(source, $"{listed}/ANYFS-1.md"), "# ANYFS-1 A new summary", "what the client was shown opens, as it is now");
        await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync("ANYFS-99 Nothing/ANYFS-99.md", VfsOpenMode.Read, CancellationToken.None));
    }

    /// <summary>
    /// An issue a search brought whole is kept among the source's answers, where it weighs what it is, and answers an
    /// asking for it alone, in either case of its key, with nothing asked of the server. Two thousand were kept in a map
    /// of their own, whatever their size (the review of 21-Nov-2026, P6).
    /// </summary>
    [TestMethod]
    public async Task AnIssueReadWithOthersIsKeptAmongTheAnswersAndWeighsWhatItIs()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake));
        var before = source.AnswersKept;
        using var doc = System.Text.Json.JsonDocument.Parse(new JsonObject { ["id"] = "77", ["key"] = "KEPT-1", ["fields"] = new JsonObject { ["summary"] = "Kept", ["description"] = new string('d', 10_000) } }.ToJsonString());
        var issue = JiraIssue.Parse(doc.RootElement);
        Assert.IsTrue(issue.Bytes is > 12_500 and < 13_000, $"{issue.Bytes:N0} B: its JSON and a quarter as much again");
        source.Remember(issue);
        Assert.AreEqual((before.Count + 1, before.Bytes + RequestCache.LeastWeight + issue.Bytes), source.AnswersKept);

        var asked = fake.Requests.Count;
        Assert.AreSame(issue, await source.IssueAsync("kept-1", CancellationToken.None));
        Assert.AreSame(issue, await source.IssueAsync("KEPT-1", CancellationToken.None));
        Assert.AreEqual(asked, fake.Requests.Count, "answered from what is kept");

        // read again with others, it takes the place of what was kept of it
        source.Remember(JiraIssue.Parse(doc.RootElement));
        Assert.AreEqual((before.Count + 1, before.Bytes + RequestCache.LeastWeight + issue.Bytes), source.AnswersKept);
    }

    /// <summary>A pass over more issues than the source's answers may weigh keeps to that weight, and reads every one of them right.</summary>
    [TestMethod]
    public async Task APassOverMoreIssuesThanMayBeKeptKeepsToWhatMayBeKept()
    {
        const int Issues = 300;
        const long MayWeigh = 1 << 20;
        var text = string.Join(" ", Enumerable.Range(0, 1_500).Select(i => "word" + (i % 97)));
        var fake = new FakeJira(root: "/jira");
        fake.AddAccount("tester", "Test Er", JiraSeed.Token, JiraSeed.Password);
        var project = fake.AddProject("BIG", "Big project");
        for (var i = 0; i < Issues; i++)
        {
            fake.AddIssue(project, $"Issue number {i}", issue =>
            {
                issue.Description = text;
                issue.DescriptionHtml = "<p>" + text + "</p>";
            });
        }

        var settings = JiraSeed.Settings(fake, "/projects/BIG");
        settings.RefreshSeconds = 3600;
        await using var source = await StartAsync(fake, settings, standIn: fake.StandIn() with { AnswersKept = MayWeigh });
        var heaviest = 0L;
        var read = 0;
        var folders = new List<string>();
        await foreach (var entry in source.ListAsync("", CancellationToken.None))
        {
            if (entry.IsDirectory)
            {
                folders.Add(entry.Name);
            }
        }

        foreach (var folder in folders)
        {
            foreach (var name in await NamesAsync(source, folder))
            {
                if (name.EndsWith(".md", StringComparison.Ordinal))
                {
                    StringAssert.Contains(await TextAsync(source, $"{folder}/{name}"), "word96");
                    read++;
                }
            }

            heaviest = Math.Max(heaviest, source.AnswersKept.Bytes);
        }

        Assert.AreEqual(Issues, read);
        Console.WriteLine($"{Issues} issues of {text.Length / 1024} KB read; the answers kept weighed {heaviest / 1024:N0} KB at most");
        Assert.IsTrue(heaviest <= MayWeigh + (MayWeigh / 4), $"{heaviest:N0} B kept at the most");
        Assert.IsTrue(source.AnswersKept.Bytes > MayWeigh / 2, "and what may be kept is");
    }

    [TestMethod]
    public async Task IssuesArePagedByIdAHundredAndAThousandAtATime()
    {
        var fake = JiraSeed.Lab();
        fake.MaxResults = 100;
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/BULK"));
        var names = await NamesAsync(source, "");
        Assert.AreEqual(251, names.Count, "project.md and 250 issues");
        var pages = fake.Searches.Where(q => q.EndsWith("ORDER BY id ASC", StringComparison.Ordinal)).ToList();
        CollectionAssert.AreEqual(
            new[] { "project = \"BULK\" ORDER BY id ASC", $"project = \"BULK\" AND id > {fake.IssueAt("BULK-100").Id} ORDER BY id ASC", $"project = \"BULK\" AND id > {fake.IssueAt("BULK-200").Id} ORDER BY id ASC" },
            pages, "three pages of a hundred by id, though a thousand were asked");
    }

    [TestMethod]
    public async Task CommentsBeyondWhatSearchCarriesAreAskedFor()
    {
        var fake = JiraSeed.Lab();
        fake.CommentsCarried = 20;
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/OPS"));
        var md = await TextAsync(source, "OPS-1 An issue with a hundred comments/OPS-1.md");
        StringAssert.Contains(md, "Comment number 1.");
        StringAssert.Contains(md, "Comment number 100.");
        Assert.AreEqual(100, md.Split("\n### ").Length - 1);
        Assert.IsTrue(fake.Count("/rest/api/2/issue/OPS-1/comment") >= 1);
    }

    [TestMethod]
    public async Task OpenOnlyLeavesDoneIssuesOut()
    {
        var fake = JiraSeed.Lab();
        var settings = JiraSeed.Settings(fake, "/projects/ANYFS");
        settings.OpenOnly = true;
        await using var source = await StartAsync(fake, settings);
        var names = await NamesAsync(source, "");
        Assert.IsFalse(names.Any(n => n.StartsWith("ANYFS-5", StringComparison.Ordinal)));
        Assert.AreEqual(5, names.Count);
    }

    [TestMethod]
    public async Task AFilterOrABoardShowsTheIssuesItFindsAtTheRoot()
    {
        var fake = JiraSeed.Lab();
        await using (var filter = await StartAsync(fake, JiraSeed.Settings(fake, "/issues/?filter=10200")))
        {
            CollectionAssert.AreEqual(new[] { "OPS-1 An issue with a hundred comments" }, await NamesAsync(filter, ""));
        }

        await using var board = await StartAsync(fake, JiraSeed.Settings(fake, "/secure/RapidBoard.jspa?rapidView=7"));
        CollectionAssert.AreEqual(new[] { "OPS-1 An issue with a hundred comments" }, await NamesAsync(board, ""));
    }

    [TestMethod]
    public async Task AQueryJiraCannotRunFailsTheStartInJirasWords()
    {
        var fake = JiraSeed.Lab();
        var source = new JiraSource(JiraSeed.Settings(fake, "/issues/?jql=" + Uri.EscapeDataString("nonsense ~ 1")), fake.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        StringAssert.Contains(ex.Message, "not one the fake knows");
        await source.DisposeAsync();
    }

    /// <summary>
    /// A saved filter's query, and a board's, are asked of Jira at the start as a query in the address is, so one Jira cannot
    /// run fails the start for good, in Jira's words. Theirs were first asked by a listing, with the source started and
    /// saying Ready while it could show nothing (the review of 21-Nov-2026, R16's rest).
    /// </summary>
    [TestMethod]
    [DataRow("/issues/?filter=10200", DisplayName = "a saved filter")]
    [DataRow("/secure/RapidBoard.jspa?rapidView=7", DisplayName = "a board")]
    public async Task AFiltersOrABoardsQueryJiraCannotRunFailsTheStartForGood(string path)
    {
        var fake = JiraSeed.Lab();
        fake.Filters[10200] = ("Operations", "nonsense ~ 1");
        var source = new JiraSource(JiraSeed.Settings(fake, path), fake.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        await source.DisposeAsync();
        Assert.IsTrue(ex.Permanent, ex.Message);
        StringAssert.Contains(ex.Message, "not one the fake knows");
    }

    [TestMethod]
    public async Task AQueryJiraRejectsFailsTheStartForGoodAndAnAnswerCutShortDoesNot()
    {
        // a 400 is Jira's verdict on the query, the same however often it is asked: the host is not to try that start again
        var fake = JiraSeed.Lab();
        var rejected = new JiraSource(JiraSeed.Settings(fake, "/issues/?jql=" + Uri.EscapeDataString("nonsense ~ 1")), fake.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => rejected.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        await rejected.DisposeAsync();
        Assert.IsTrue(ex.Permanent, ex.Message);
        StringAssert.Contains(ex.Message, "not one the fake knows");

        // the same query's answer cut short on its way is worth another try
        fake.Fault = r => r.Url.AbsolutePath.EndsWith("/search", StringComparison.Ordinal) ? new FakeAtlassian.Response(200, Encoding.UTF8.GetBytes("{\"issues\":[")) : null;
        var cut = new JiraSource(JiraSeed.Settings(fake, "/issues/?jql=" + Uri.EscapeDataString("project = OPS")), fake.StandIn());
        ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => cut.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        await cut.DisposeAsync();
        Assert.IsFalse(ex.Permanent, ex.Message);
    }

    [TestMethod]
    public async Task AThrottledRequestWaitsAndIsAskedAgain()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake));
        fake.ThrottleNext = 1;
        CollectionAssert.Contains(await NamesAsync(source, ""), "Operations (OPS)");
    }

    [TestMethod]
    public async Task TheSourceIsReadOnly()
    {
        var fake = JiraSeed.Lab();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/ANYFS"));
        await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync("ANYFS-1 List a project's issues/ANYFS-1.md", VfsOpenMode.ReadWrite, CancellationToken.None));
        Assert.IsFalse(source.Capabilities.CanWrite);
    }

    // --- the walk ------------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task AfterTheCountAPassOverEverythingAsksTheServerNothing()
    {
        var fake = JiraSeed.Lab();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake), context);
        await source.CountFilesAsync(CancellationToken.None);
        await UpstreamRequestRows.AllEndAsync(context);
        var before = fake.Requests.Count;
        var folders = await ListEverything.OfAsync(source);
        Assert.IsTrue(folders > 20, folders.ToString());
        Assert.AreEqual(before, fake.Requests.Count, "asked for after the walk: " + ListEverything.Since(fake.Requests, before));
    }

    [TestMethod]
    public async Task TheCountWalksEveryProjectWholeAndKeepsWhatItListed()
    {
        var fake = JiraSeed.Lab();
        var context = new TestSourceContext();
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake), context);
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);

        // 3 project.md, 5 + 1 + 250 issue files, 1 + 3 attachments
        Assert.AreEqual(3 + 256 + 4, source.Counters.FilesKnown);

        // and says how far it has got through the projects, as the other servers' counts do (the review of 21-Nov-2026, C3)
        List<string> said;
        lock (context.Progress)
        {
            said = context.Progress.Where(p => p.Message.StartsWith("Counting files", StringComparison.Ordinal)).Select(p => p.Message).ToList();
        }

        Assert.AreEqual("Counting files: listing the projects", said[0]);
        Assert.AreEqual("Counting files: 1 of 3 projects", said[1]);
        Assert.AreEqual("Counting files: 3 of 3 projects", said[^1]);
        Assert.AreEqual(4, said.Count, string.Join(" | ", said));
        var requests = fake.Requests.Count;
        var md = await NamesAsync(source, "AnyFS Lab (ANYFS)/ANYFS-3 Attachments with the same name/attachments");
        Assert.AreEqual(3, md.Count);
        Assert.AreEqual(requests, fake.Requests.Count, "listed from what the walk kept");
    }

    [TestMethod]
    public async Task AWalkOverAQuietServerAsksTheStampsAlone()
    {
        var fake = JiraSeed.Lab();
        var settings = JiraSeed.Settings(fake);
        await using var source = await StartAsync(fake, settings);
        await source.CountFilesAsync(CancellationToken.None);
        var stamp = await source.StampAsync("AnyFS Lab (ANYFS)", null, CancellationToken.None);
        Assert.AreEqual($"{fake.IssueAt("ANYFS-1").Updated.UtcTicks}|5", stamp);

        // an issue changes: the project's stamp moves with it; the issue's folder goes by the project's and asks nothing
        fake.IssueAt("ANYFS-2").Updated = JiraSeed.Day.AddDays(3);
        Assert.AreNotEqual(stamp, await source.StampAsync("AnyFS Lab (ANYFS)", stamp, CancellationToken.None));
        fake.Requests.Clear();
        Assert.IsNull(await source.StampAsync("AnyFS Lab (ANYFS)/ANYFS-2 Fix_ path _C__temp_a_b__ _fails_ _ sometimes", null, CancellationToken.None));
        Assert.AreEqual(0, fake.Requests.Count);
    }

    [TestMethod]
    public async Task AChangedProjectReadsOnlyWhatChangedSinceTheLastWalk()
    {
        var fake = JiraSeed.Lab();
        var now = DateTimeOffset.UtcNow;
        foreach (var issue in fake.Issues.Where(i => i.Project.Key == "BULK"))
        {
            issue.Updated = now.AddDays(-1);
        }

        fake.IssueAt("BULK-250").Updated = now.AddHours(-1);
        await using var source = await StartAsync(fake, JiraSeed.Settings(fake, "/projects/BULK"));
        await source.CountFilesAsync(CancellationToken.None);
        Assert.IsTrue(fake.Searches.Count(q => q.Contains(" AND id > ", StringComparison.Ordinal)) >= 2, "read whole the first time, page after page");

        var seven = fake.IssueAt("BULK-7");
        seven.Summary = "Bulk issue seven, renamed";
        seven.Updated = now;
        var before = fake.Searches.Count;
        await source.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        var asked = fake.Searches.Skip(before).ToList();
        Assert.IsTrue(asked.Any(q => q.Contains("updated >= -", StringComparison.Ordinal)), string.Join("\n", asked));
        Assert.IsFalse(asked.Any(q => q.Contains(" AND id > ", StringComparison.Ordinal)), "not read whole again: " + string.Join("\n", asked));
        var names = (await source.Listings.GetAsync("", CancellationToken.None)).Select(e => e.Name).ToList();
        CollectionAssert.Contains(names, "BULK-7 Bulk issue seven, renamed");
        CollectionAssert.DoesNotContain(names, "BULK-7 Bulk issue 7");
        Assert.AreEqual(251, names.Count);
        StringAssert.StartsWith(await TextAsync(source, "BULK-7 Bulk issue seven, renamed/BULK-7.md"), "# BULK-7 Bulk issue seven, renamed\n");

        // what is held of the other 249 issues stands where it is: it was all read back, the project made again whole
        // from it and the one change, and every listing of it compared with the one held (the review of 21-Nov-2026, P12)
        Assert.AreEqual(0, source.ListingsReadBack, "the listings held were read back to make the project again");
        Assert.IsNull(source.Listings.Held("BULK-7 Bulk issue 7"), "the folder under its old name is let go");
        Assert.IsNotNull(source.Listings.Held("BULK-8 Bulk issue 8"));
        var counted = new SourceCounters();
        await source.WalkAsync(counted, full: false, CancellationToken.None);
        var whole = new SourceCounters();
        await source.WalkAsync(whole, full: true, CancellationToken.None);
        Assert.AreEqual((whole.FilesKnown, whole.DirectoriesKnown), (counted.FilesKnown, counted.DirectoriesKnown), "counted as a walk of every folder counts it");

        // a deleted issue leaves nothing to find by its update: the count says so, and the project is read whole
        fake.Issues.Remove(fake.IssueAt("BULK-9"));
        await source.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        names = (await source.Listings.GetAsync("", CancellationToken.None)).Select(e => e.Name).ToList();
        Assert.AreEqual(250, names.Count);
        CollectionAssert.DoesNotContain(names, "BULK-9 Bulk issue 9");
    }

    [TestMethod]
    public async Task AfterARestartAChangedProjectReadsOnlyWhatChangedSinceTheLastRunsRead()
    {
        // When a folder of issues was last read was known for the run alone, so the first walk of each run read every
        // project that had changed whole: every issue with every field, a hundred a search (the review of
        // 21-Nov-2026, P12)
        var fake = JiraSeed.Lab();
        var now = DateTimeOffset.UtcNow;
        foreach (var issue in fake.Issues.Where(i => i.Project.Key == "BULK"))
        {
            issue.Updated = now.AddDays(-1);
        }

        using var context = new TestSourceContext();
        var settings = JiraSeed.Settings(fake, "/projects/BULK");
        await using (var first = await StartAsync(fake, settings, context))
        {
            await first.CountFilesAsync(CancellationToken.None);
            await UpstreamRequestRows.AllEndAsync(context);
        }

        var seven = fake.IssueAt("BULK-7");
        seven.Summary = "Bulk issue seven, renamed since";
        seven.Updated = DateTimeOffset.UtcNow;
        var before = fake.Searches.Count;
        await using (var second = await StartAsync(fake, settings, context))
        {
            await second.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
            var asked = fake.Searches.Skip(before).ToList();
            Assert.IsTrue(asked.Any(q => q.Contains("updated >= -", StringComparison.Ordinal)), string.Join("\n", asked));
            Assert.IsFalse(asked.Any(q => q.Contains(" AND id > ", StringComparison.Ordinal)), "read whole again: " + string.Join("\n", asked));
            var names = (await second.Listings.GetAsync("", CancellationToken.None)).Select(e => e.Name).ToList();
            CollectionAssert.Contains(names, "BULK-7 Bulk issue seven, renamed since");
            CollectionAssert.DoesNotContain(names, "BULK-7 Bulk issue 7");
            Assert.AreEqual(251, names.Count);
            StringAssert.StartsWith(await TextAsync(second, "BULK-7 Bulk issue seven, renamed since/BULK-7.md"), "# BULK-7 Bulk issue seven, renamed since\n");
        }

        // listings kept under other settings are not read back, and what was known of their reads goes with them
        settings.Attachments = !settings.Attachments;
        before = fake.Searches.Count;
        await using var third = await StartAsync(fake, settings, context);
        await third.CountFilesAsync(CancellationToken.None);
        Assert.IsTrue(fake.Searches.Skip(before).Any(q => q.Contains(" AND id > ", StringComparison.Ordinal)), "read whole, as nothing is held");
    }

    // --- the plugin ----------------------------------------------------------------------------------------------------

    [TestMethod]
    public void ThePluginNamesValidatesAndShowsTheSignInsFields()
    {
        var plugin = new JiraPlugin();
        Assert.AreEqual("jira.example.com", plugin.SuggestName(new JiraSettings { Address = "https://jira.example.com" }));
        Assert.AreEqual("ABC (jira.example.com)", plugin.SuggestName(new JiraSettings { Address = "https://jira.example.com/browse/ABC-1" }));
        Assert.AreEqual("filter 10200 (example.com)", plugin.SuggestName(new JiraSettings { Address = "https://example.com/jira/issues/?filter=10200" }));

        var s = new JiraSettings { Address = "https://jira.example.com/projects/ABC/", SignInMethod = AtlassianSignInChoices.Password };
        plugin.NormaliseSettings(s);
        Assert.AreEqual("https://jira.example.com/projects/ABC", s.Address);
        Assert.IsTrue(plugin.IsVisible(s, nameof(JiraSettings.Username)));
        Assert.IsFalse(plugin.IsVisible(s, nameof(JiraSettings.AccessToken)));
        Assert.IsTrue(plugin.Validate(s).Any(m => m.Property == nameof(JiraSettings.Username)));
        Assert.IsTrue(plugin.Validate(new JiraSettings { Address = "not an address" }).Any(m => m.Property == nameof(JiraSettings.Address)));
        Assert.IsFalse(plugin.Validate(new JiraSettings { Address = "https://jira.example.com", AccessToken = "t" }).Any(m => m.IsError));
    }

    [TestMethod]
    public async Task TheTestSaysWhoAndWhat()
    {
        var fake = JiraSeed.Lab();
        var result = await JiraPlugin.TestAsync(JiraSeed.Settings(fake, "/projects/ANYFS"), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "as Test Er (tester)");
        StringAssert.Contains(result.Message, "the project AnyFS Lab (ANYFS)");

        var hidden = await JiraPlugin.TestAsync(JiraSeed.Settings(fake, "/projects/HIDDEN"), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        Assert.IsFalse(hidden.Success);
    }

    [TestMethod]
    public async Task TheTestRunsAQuerysAFiltersAndABoardsQuerySoOneJiraCannotRunIsToldThere()
    {
        var fake = JiraSeed.Lab();
        Task<AnyFS.Sdk.TestResult> TestAsync(string path) => JiraPlugin.TestAsync(JiraSeed.Settings(fake, path), new Progress<string>(), fake.StandIn(), CancellationToken.None);

        var query = await TestAsync("/issues/?jql=" + Uri.EscapeDataString("project = OPS"));
        Assert.IsTrue(query.Success, query.Message);
        CollectionAssert.Contains(fake.Searches.ToList(), "project = OPS", "the query was run");

        var nonsense = await TestAsync("/issues/?jql=" + Uri.EscapeDataString("nonsense ~ 1"));
        Assert.IsFalse(nonsense.Success, nonsense.Message);
        StringAssert.Contains(nonsense.Message, "as Test Er (tester)");
        StringAssert.Contains(nonsense.Message, "not one the fake knows", "in Jira's words");

        // a saved filter's query is run (it was only looked up: the filter was there, its query never asked), and a board's
        // query is its filter's
        var filter = await TestAsync("/issues/?filter=10200");
        Assert.IsTrue(filter.Success, filter.Message);
        StringAssert.Contains(filter.Message, "the filter Operations");
        Assert.AreEqual("project = OPS ORDER BY key ASC", fake.Searches.Last(), "the filter's query was run");
        var board = await TestAsync("/secure/RapidBoard.jspa?rapidView=7");
        Assert.IsTrue(board.Success, board.Message);
        Assert.AreEqual("project = OPS ORDER BY key ASC", fake.Searches.Last());

        fake.Filters[10200] = ("Operations", "nonsense ~ 1");
        var brokenFilter = await TestAsync("/issues/?filter=10200");
        Assert.IsFalse(brokenFilter.Success, brokenFilter.Message);
        StringAssert.Contains(brokenFilter.Message, "not one the fake knows");
        var broken = await TestAsync("/secure/RapidBoard.jspa?rapidView=7");
        Assert.IsFalse(broken.Success, broken.Message);
        StringAssert.Contains(broken.Message, "not one the fake knows");

        var none = await TestAsync("/secure/RapidBoard.jspa?rapidView=99");
        Assert.IsFalse(none.Success, none.Message);
    }
}
