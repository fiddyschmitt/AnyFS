using System.Text;
using AnyFS.Fixtures;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using AnyFS.Sources.Common;
using AnyFS.Sources.Microsoft365;
using AnyFS.Sources.Teams;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnyFS.Sources.Tests;

/// <summary>
/// The Teams source against a real Teams account (spec 7.9): the web session signs in through a browser profile and reads
/// Microsoft's Teams services. Skipped unless <c>ANYFS_TEST_TEAMS_ACCOUNT</c> (the account, which the profile is signed in
/// as) and <c>ANYFS_TEAMS_PROFILES</c> (the root holding <c>teams-browser\&lt;account&gt;</c>, a signed-in profile) are set.
/// </summary>
[TestClass]
public class TeamsLiveTests
{
    private static (string Account, string Profiles) Env()
    {
        var account = Environment.GetEnvironmentVariable("ANYFS_TEST_TEAMS_ACCOUNT");
        var profiles = Environment.GetEnvironmentVariable("ANYFS_TEAMS_PROFILES");
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(profiles))
        {
            Assert.Inconclusive("set ANYFS_TEST_TEAMS_ACCOUNT and ANYFS_TEAMS_PROFILES (a signed-in teams-browser profile) to run against real Teams");
        }

        return (account, profiles);
    }

    private static async Task<TeamsSource> StartAsync(string account, TestSourceContext? context = null)
    {
        var source = new TeamsSource(new TeamsSettings { Account = account });
        await source.InitialiseAsync(context ?? new TestSourceContext(), CancellationToken.None);
        return source;
    }

    private static async Task<List<VfsEntry>> ListAsync(ISource source, string path)
    {
        var entries = new List<VfsEntry>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            entries.Add(e);
        }

        return entries;
    }

    /// <summary>
    /// Waits, up to two minutes, until what SharePoint's token opens is served: the page mints that token as it gets round to
    /// it and nothing waits on it (it is asked for behind the listings); Other groups at the root shows it is in hand.
    /// </summary>
    private static async Task SharePointServedAsync(ISource source)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (!(await ListAsync(source, "")).Any(e => e.Name == "Other groups"))
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, "Teams on the web handed out no SharePoint token in two minutes");
            await Task.Delay(1000);
        }
    }

    /// <summary>The account's cloud, from what the identity platform publishes for its domain: the sandbox is in the global cloud (region AS, Singapore).</summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task TheAccountsCloudIsFoundFromItsDomain()
    {
        var (account, _) = Env();
        var realm = await MicrosoftRealm.LookupAsync(account, null, CancellationToken.None);
        Assert.IsNotNull(realm, "the identity platform names the sandbox's organisation");
        Assert.AreEqual(("microsoftonline.com", "AS", "graph.microsoft.com"), (realm.CloudInstance, realm.Region, realm.GraphHost));
        Assert.AreSame(TeamsCloud.Global, TeamsCloud.Of(realm));
    }

    [TestMethod]
    [Timeout(300_000)]
    public async Task TheAccountsTeamsChannelsAndChatsAreServed()
    {
        var (account, _) = Env();
        await using var source = await StartAsync(account);
        await SharePointServedAsync(source);

        var root = await ListAsync(source, "");
        Assert.IsTrue(root.Any(e => e.Name == "Chats"), "the root has a Chats folder");
        var teams = root.Where(e => e.IsDirectory && e.Name is not ("Chats" or "Other groups")).ToList();
        Assert.IsTrue(teams.Count > 0, "the account is in at least one team (the sandbox seed)");

        // a team lists its channels, a channel its posts folder
        var channels = (await ListAsync(source, teams[0].Name)).Where(e => e.IsDirectory).ToList();
        Assert.IsTrue(channels.Count > 0, $"{teams[0].Name} has channels");
        var posts = await ListAsync(source, $"{teams[0].Name}/{channels[0].Name}");
        CollectionAssert.AreEqual(new[] { "posts", "files", "channel.md" }, posts.Select(p => p.Name).ToArray());

        // the chats, each a chat.md
        var chats = await ChatFoldersAsync(source);
        Assert.IsTrue(chats.Count > 0, "the account has chats");
        var files = await ListAsync(source, chats[0]);
        CollectionAssert.Contains(files.Select(f => f.Name).ToArray(), "chat.md", "and its attachments where it has any");

        await using var chat = await source.OpenAsync($"{chats[0]}/chat.md", VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[chat.Length];
        await chat.ReadFullyAsync(0, buffer, CancellationToken.None);
        var text = Encoding.UTF8.GetString(buffer);
        StringAssert.StartsWith(text, "https://teams.microsoft.com/l/chat/", "chat.md opens with the address that opens it in Teams");
        StringAssert.Contains(text, "/conversations\n\n# ", "then a heading");
        StringAssert.Contains(text, "\n\n- Kind: ", "then what the chat is");
        StringAssert.Contains(text, "\n- Members (");
        StringAssert.Contains(text, "you", "the account among its members");
    }

    /// <summary>Every chat's folder, the hidden ones among them: the sandbox's seeded chat is hidden in Teams.</summary>
    private static async Task<List<string>> ChatFoldersAsync(ISource source)
        => (await ListAsync(source, "Chats")).Select(e => $"Chats/{e.Name}").ToList();

    /// <summary>
    /// The team's and the channel's details (team.md, channel.md: the General channel's thread names the team's site), and
    /// the activity feed (activity.md: the sandbox's has an entry). The sandbox has no call history (48:calllogs is 404), so
    /// no calls.md, unless it has one by now.
    /// </summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task TheTeamsDetailsAndTheActivityFeedAreServed()
    {
        var (account, _) = Env();
        await using var source = await StartAsync(account);

        var team = await TextAsync(source, "AnyFS Lab/team.md");
        StringAssert.StartsWith(team, "https://teams.microsoft.com/l/team/");
        StringAssert.Contains(team, "/conversations?groupId=");
        StringAssert.Contains(team, "\n\n# AnyFS Lab\n");
        StringAssert.Contains(team, "- You: owner\n");
        StringAssert.Contains(team, "- Site: https://");
        StringAssert.Contains(team, "| General | Standard (General) |");

        // who is in it, from the chat service's roster of the team's thread and the people lookup: the tester its owner, its bots
        StringAssert.Contains(team, "\n## Members\n\n| Name | Role | Email | Job title | Department |\n|---|---|---|---|---|\n");
        Assert.IsTrue(team.Contains($"| AnyFS tester (you) | Owner | {account} |", StringComparison.OrdinalIgnoreCase), team);
        StringAssert.Contains(team, " | Bot |  |  |  |\n");

        var channel = await TextAsync(source, "AnyFS Lab/General/channel.md");
        StringAssert.StartsWith(channel, "https://teams.microsoft.com/l/channel/");
        StringAssert.Contains(channel, "/General?groupId=");
        StringAssert.Contains(channel, "\n\n# General\n\nA channel of AnyFS Lab.\n");
        StringAssert.Contains(channel, "- Kind: Standard (General)\n");
        StringAssert.Contains(channel, "- Files: <https://");

        // built behind the listings: shown once built
        var root = (await ListAsync(source, "")).Select(e => e.Name).ToList();
        for (var deadline = DateTime.UtcNow.AddMinutes(1); !root.Contains("activity.md") && DateTime.UtcNow < deadline; root = (await ListAsync(source, "")).Select(e => e.Name).ToList())
        {
            await Task.Delay(500);
        }

        CollectionAssert.Contains(root, "activity.md");
        StringAssert.StartsWith(await TextAsync(source, "activity.md"), "# Activity\n\nThe account's activity feed as Teams keeps it: ");
        if (root.Contains("calls.md"))
        {
            StringAssert.StartsWith(await TextAsync(source, "calls.md"), "# Calls\n\nThe account's call history as Teams keeps it: ");
        }
    }

    private static async Task<string> TextAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        return Encoding.UTF8.GetString(buffer);
    }

    /// <summary>
    /// The seeded sandbox's saved messages (saved.md): the channel thread's opening message and its reply by their team and
    /// channel, the chat's message by its chat, each with the address that opens it in Teams.
    /// </summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task TheSavedMessagesAreServed()
    {
        var (account, _) = Env();
        await using var source = await StartAsync(account);
        if (!(await ListAsync(source, "")).Any(e => e.Name == "saved.md"))
        {
            Assert.Inconclusive("the sandbox has no saved messages (run TeamsSandboxSeed with ANYFS_SEED_TEAMS=1)");
        }

        var saved = await TextAsync(source, "saved.md");
        StringAssert.StartsWith(saved, "# Saved messages\n\nThe messages the account saved in Teams: ");
        StringAssert.Contains(saved, " | AnyFS Lab / General | AnyFS Tester | A thread with replies, reactions and files [anyfs-seed v1] | [open](<https://teams.microsoft.com/l/message/19%3A");
        StringAssert.Contains(saved, " | AnyFS Lab / General | AnyFS Tester | A reply, edited | [open](<https://teams.microsoft.com/l/message/19%3A");
        StringAssert.Contains(saved, "&parentMessageId=", "a channel's message is opened with its thread's opening message");
        StringAssert.Contains(saved, " | AnyFS Tester | A chat message with a reaction [anyfs-seed v1] | [open](<https://teams.microsoft.com/l/message/19%3A");
        StringAssert.Contains(saved, "| Chat: ", "a chat's message by its chat's folder");
        StringAssert.Contains(saved, "?context=%7B%22contextType%22%3A%22chat%22%7D>) |");
    }

    /// <summary>
    /// The seeded sandbox's fuller messages: a post headed and named by its subject and sent as important, a post with an
    /// Adaptive Card, and in the chat a quotation and a forwarded message, each under whose it was.
    /// </summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task TheSeededSubjectCardQuotationAndForwardedMessageShow()
    {
        var (account, _) = Env();
        await using var source = await StartAsync(account);
        var posts = await ListAsync(source, "AnyFS Lab/General/posts");
        var titled = posts.FirstOrDefault(p => p.Name.EndsWith(" A post with a subject", StringComparison.Ordinal))
            ?? throw new AssertInconclusiveException("the sandbox is not seeded with them (run TeamsSandboxSeed with ANYFS_SEED_TEAMS=1)");
        var subject = await TextAsync(source, $"AnyFS Lab/General/posts/{titled.Name}/post.md");
        StringAssert.Contains(subject, "\n\n# A post with a subject\n\n**");
        StringAssert.Contains(subject, "  ·  important\n\nAn important post [anyfs-seed v2 subject]\n");

        var carded = posts.First(p => p.Name.Contains("A post with a card", StringComparison.Ordinal));
        StringAssert.Contains(await TextAsync(source, $"AnyFS Lab/General/posts/{carded.Name}/post.md"),
            "A post with a card [anyfs-seed v2 card]\n\n> *Card:*\n>\n> **Seeded card**\n>\n> A card as an app posts one.\n>\n> - **Status**: Green\n> - **Build**: 42\n>\n> [Open the build](<https://example.com/builds/42>)\n");

        string? chatMd = null;
        foreach (var chat in await ChatFoldersAsync(source))
        {
            var text = await TextAsync(source, $"{chat}/chat.md");
            if (text.Contains("[anyfs-seed v2 quote]", StringComparison.Ordinal))
            {
                chatMd = text;
                break;
            }
        }

        Assert.IsNotNull(chatMd, "the seeded chat");
        Assert.IsTrue(chatMd.Contains("\n\n> **AnyFS tester**, ", StringComparison.OrdinalIgnoreCase), "a quotation names whose it is and when");
        StringAssert.Contains(chatMd, ":\n>\n> A chat message, edited\n\nA reply that quotes [anyfs-seed v2 quote]\n");
        Assert.IsTrue(chatMd.Contains("Forwarded for the seed [anyfs-seed v2 forward]\n\n> *Forwarded message from AnyFS tester, sent ", StringComparison.OrdinalIgnoreCase), "a forwarded message under whose it was");
        StringAssert.Contains(chatMd, ":*\n>\n> A reply, edited\n");
    }

    /// <summary>The seeded sandbox (TeamsSandboxSeed): its thread's and chat's reactions, edit and deletion, as Markdown.</summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task TheSeededReactionsEditsAndDeletionsShow()
    {
        var (account, _) = Env();
        await using var source = await StartAsync(account);
        var posts = await ListAsync(source, "AnyFS Lab/General/posts");
        var thread = posts.FirstOrDefault(p => p.Name.Contains("A thread with replies", StringComparison.Ordinal))
            ?? throw new AssertInconclusiveException("the sandbox is not seeded (run TeamsSandboxSeed with ANYFS_SEED_TEAMS=1)");
        var md = await TextAsync(source, $"AnyFS Lab/General/posts/{thread.Name}/post.md");
        StringAssert.Contains(md, "👍 ");
        StringAssert.Contains(md, "❤️ ");
        StringAssert.Contains(md, "edited\n\nA reply, edited");
        StringAssert.Contains(md, "*This message was deleted.*");
        Assert.IsFalse(md.Contains("will be deleted", StringComparison.Ordinal));

        string? chatMd = null;
        foreach (var chat in await ChatFoldersAsync(source))
        {
            var text = await TextAsync(source, $"{chat}/chat.md");
            if (text.Contains("A chat message with a reaction", StringComparison.Ordinal))
            {
                chatMd = text;
                break;
            }
        }

        Assert.IsNotNull(chatMd, "the seeded chat");
        StringAssert.Contains(chatMd, "😆 ");
        StringAssert.Contains(chatMd, "edited\n\nA chat message, edited");
        StringAssert.Contains(chatMd, "*This message was deleted.*");
    }

    /// <summary>The sandbox's groups: the sample groups the tester has not joined, with their files, all-groups.md (from SharePoint: Microsoft 365's client gives no Graph token) and groups.md (the tester's teams').</summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task TheOtherGroupsAndGroupsMdShowTheSandboxsGroups()
    {
        var (account, _) = Env();
        await using var source = await StartAsync(account);
        await SharePointServedAsync(source);

        var others = (await ListAsync(source, "Other groups")).Select(e => e.Name).ToList();
        CollectionAssert.Contains(others, "Mark 8 Project Team", "a public sample group the tester has not joined");
        CollectionAssert.DoesNotContain(others, "AnyFS Lab", "its team is at the root");
        Assert.IsTrue((await ListAsync(source, "Other groups/Mark 8 Project Team")).Count > 0, "its library, readable without joining");

        // all-groups.md is read behind the listings: the file says so until its reading with SharePoint's token lands
        var md = await TextAsync(source, "all-groups.md");
        for (var deadline = DateTime.UtcNow.AddMinutes(1); !md.Contains("from SharePoint", StringComparison.Ordinal) && DateTime.UtcNow < deadline; md = await TextAsync(source, "all-groups.md"))
        {
            await Task.Delay(500);
        }

        StringAssert.Contains(md, $"The groups {account} can see, from SharePoint");
        StringAssert.Contains(md, "| Mark 8 Project Team | Microsoft 365 group | Public |");
        StringAssert.Contains(md, "| AnyFS Lab | Microsoft 365 group | Private | yes | owner |");
        StringAssert.Contains(md, "| MSFT | Microsoft 365 group | Org-wide | yes | member |");

        // groups.md: the tester's own, its teams' (Microsoft 365's client gives no Graph token to list its other groups)
        var mine = await TextAsync(source, "groups.md");
        StringAssert.Contains(mine, $"The groups of {account}'s own teams");
        StringAssert.Contains(mine, "| AnyFS Lab | Microsoft 365 group | Private | yes | owner |");
        Assert.IsFalse(mine.Contains("Mark 8 Project Team", StringComparison.Ordinal), "not a group it is not in");
    }

    /// <summary>
    /// The libraries through Microsoft Graph alone, as at work when the page hands out Graph's token and not SharePoint's.
    /// The sandbox's Teams client mints no Graph token, so the AnyFS app's stands in (Files.ReadWrite.All, Sites.ReadWrite.All,
    /// no Group.Read.All), from a tests/fixtures/SharePointSignIn sign-in as the tester (ANYFS_TEST_GRAPH_CACHE names its file,
    /// else the default); SharePoint's token is withheld.
    /// </summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task TheLibrariesAreReadThroughGraphWithoutSharePointsToken()
    {
        var (account, _) = Env();
        var cache = Environment.GetEnvironmentVariable("ANYFS_TEST_GRAPH_CACHE") ?? SignInCacheFile.DefaultPath;
        if (SignInCacheFile.Read(cache) is not { } saved)
        {
            Assert.Inconclusive($"no sign-in at {cache}: run tests/fixtures/SharePointSignIn --account {account}");
            return;
        }

        var entra = new EntraSignIn(new SignInOptions(new Microsoft365Service("Teams (test)", "teams", "the libraries"), EntraSignIn.DefaultClientId, account.Split('@')[1], account,
            SignInMethod.DeviceCode, ["Files.ReadWrite.All", "Sites.ReadWrite.All"], _ => { }, null, () => saved, _ => { }), NullLogger.Instance);
        using (var signIn = new CancellationTokenSource(TimeSpan.FromMinutes(1)))
        {
            try
            {
                await entra.SignInAsync(signIn.Token);
            }
            catch (Exception ex) when (ex is SignInRequiredException or OperationCanceledException)
            {
                Assert.Inconclusive($"the saved sign-in for {account} has lapsed: run tests/fixtures/SharePointSignIn --account {account} ({ex.Message})");
            }
        }

        var graph = await entra.GetAccessTokenAsync(CancellationToken.None);
        var browser = BrowserLocator.Find(null, "ANYFS_TEAMS_BROWSER") ?? throw new AssertInconclusiveException("no browser for the web session");
        var session = new TeamsWebSession(new Uri(TeamsCloud.Global.TeamsHost), browser, WebSignInTarget.ProfileFor("teams-browser", account, "ANYFS_TEAMS_PROFILES"), account, NullLogger.Instance);
        await session.TokenAsync(TeamsService.Aggregator, interactive: false, _ => { }, CancellationToken.None);
        var rest = new TeamsRest(new Uri(TeamsCloud.Global.ApiHost), (s, _, c) => s switch
        {
            TeamsService.Graph => Task.FromResult(graph),
            TeamsService.SharePoint => throw TokenNotHandedOutException.Refusal(s),
            _ => session.TokenAsync(s, interactive: false, _ => { }, c),
        }, 4, NullLogger.Instance, inHand: s => s == TeamsService.Graph ? graph : null)
        {
            Account = session.Account ?? account,
            Mri = session.Mri,
        };
        await using var source = new TeamsSource(new TeamsSettings { Account = account }, new TeamsStandIn(rest));
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);

        // Other groups from Microsoft Search, the tester's own team told by its site; a group's library
        var others = (await ListAsync(source, "Other groups")).Select(e => e.Name).ToList();
        CollectionAssert.Contains(others, "Mark 8 Project Team");
        CollectionAssert.DoesNotContain(others, "AnyFS Lab", "its team is at the root, though Search names no site's group");
        Assert.IsTrue((await ListAsync(source, "Other groups/Mark 8 Project Team")).Count > 0, "its library through Graph");

        // the channel's folder from filesFolder, and a file read through Graph's download address
        var files = (await ListAsync(source, "AnyFS Lab/General/files")).Select(e => e.Name).ToList();
        if (!files.Contains("anyfs-seed.txt"))
        {
            Assert.Inconclusive("the sandbox is not seeded (run TeamsSandboxSeed with ANYFS_SEED_TEAMS=1)");
        }

        CollectionAssert.Contains(files, "Specs");
        StringAssert.StartsWith(await TextAsync(source, "AnyFS Lab/General/files/anyfs-seed.txt"), "Seeded by AnyFS");

        // a thread's and a chat's shared files, opened by their own addresses (the shares API)
        var thread = (await ListAsync(source, "AnyFS Lab/General/posts")).First(p => p.Name.Contains("A thread with replies", StringComparison.Ordinal)).Name;
        CollectionAssert.Contains((await ListAsync(source, $"AnyFS Lab/General/posts/{thread}/attachments")).Select(e => e.Name).ToArray(), "anyfs-seed.txt");
        StringAssert.StartsWith(await TextAsync(source, $"AnyFS Lab/General/posts/{thread}/attachments/anyfs-seed.txt"), "Seeded by AnyFS");
        var chatFile = false;
        foreach (var chat in await ChatFoldersAsync(source))
        {
            if ((await ListAsync(source, chat)).Any(e => e.Name == "attachments"))
            {
                CollectionAssert.Contains((await ListAsync(source, $"{chat}/attachments")).Select(e => e.Name).ToArray(), "anyfs-chat-seed.txt");
                StringAssert.StartsWith(await TextAsync(source, $"{chat}/attachments/anyfs-chat-seed.txt"), "Shared in a chat");
                chatFile = true;
                break;
            }
        }

        Assert.IsTrue(chatFile, "no chat has the seeded attachments");

        // groups.md: this Graph token cannot list every group (no Group.Read.All, unlike GCC High's), nor is SharePoint's in
        // hand, so it holds the teams' own
        var md = await TextAsync(source, "groups.md");
        for (var deadline = DateTime.UtcNow.AddSeconds(30); md.Contains("being read", StringComparison.Ordinal) && DateTime.UtcNow < deadline; md = await TextAsync(source, "groups.md"))
        {
            await Task.Delay(250);
        }

        StringAssert.Contains(md, $"The groups of {session.Account ?? account}'s own teams");
    }

    /// <summary>
    /// A conversation's history, read back through the chat service's own older-page links: a newest read of two messages,
    /// two to a page, gives the sandbox's few posts a history, read behind the listings; the posts folder then shows every
    /// post, once, as a source reading them all at once has them.
    /// </summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task EarlierMessagesAreReadBackThroughTheChatServicesOwnLinks()
    {
        var (account, _) = Env();
        var browser = BrowserLocator.Find(null, "ANYFS_TEAMS_BROWSER") ?? throw new AssertInconclusiveException("no browser for the web session");
        var session = new TeamsWebSession(new Uri(TeamsCloud.Global.TeamsHost), browser, WebSignInTarget.ProfileFor("teams-browser", account, "ANYFS_TEAMS_PROFILES"), account, NullLogger.Instance);
        await session.TokenAsync(TeamsService.Aggregator, interactive: false, _ => { }, CancellationToken.None);
        var rest = new TeamsRest(new Uri(TeamsCloud.Global.ApiHost), (s, _, c) => session.TokenAsync(s, interactive: false, _ => { }, c), 4, NullLogger.Instance)
        {
            Account = session.Account ?? account,
            Mri = session.Mri,
        };
        await using var whole = new TeamsSource(new TeamsSettings { Account = account }, new TeamsStandIn(rest));
        await whole.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        await using var small = new TeamsSource(new TeamsSettings { Account = account }, new TeamsStandIn(rest, NewestMessages: 2, PageSize: 2));
        await small.InitialiseAsync(new TestSourceContext(), CancellationToken.None);

        const string Posts = "AnyFS Lab/General/posts";
        var all = (await ListAsync(whole, Posts)).Select(e => e.Name).Order(StringComparer.Ordinal).ToList();
        Assert.IsTrue(all.Count > 1, "the seeded sandbox has posts");

        // the posts folder listed afresh as the history lands
        List<string> seen;
        for (var deadline = DateTime.UtcNow.AddMinutes(1); ; await Task.Delay(1000))
        {
            seen = (await ListAsync(small, Posts)).Select(e => e.Name).Order(StringComparer.Ordinal).ToList();
            if (seen.SequenceEqual(all) || DateTime.UtcNow > deadline)
            {
                break;
            }
        }

        CollectionAssert.AreEqual(all, seen, "every post once, in the posts folder");
    }

    /// <summary>
    /// The background token load by a team's SharePoint site (its address from the General channel's thread): in Microsoft
    /// 365 Teams' page never hands out Graph's token (spike 18), the site's own page does, as SharePoint's at a GCC High
    /// tenant where Teams' page handed out neither.
    /// </summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task ATeamsSharePointSiteHandsOutTheTokensTeamsPageDoesNot()
    {
        var (account, _) = Env();
        var browser = BrowserLocator.Find(null, "ANYFS_TEAMS_BROWSER") ?? throw new AssertInconclusiveException("no browser for the web session");
        var session = new TeamsWebSession(new Uri(TeamsCloud.Global.TeamsHost), browser, WebSignInTarget.ProfileFor("teams-browser", account, "ANYFS_TEAMS_PROFILES"), account, NullLogger.Instance);
        await session.TokenAsync(TeamsService.Aggregator, interactive: false, _ => { }, CancellationToken.None);
        if (session.InHand(TeamsService.Graph) is not null)
        {
            Assert.Inconclusive("Teams' page handed out Graph's token itself this time");
        }

        await using var rest = new TeamsRest(new Uri(TeamsCloud.Global.ApiHost), (s, _, c) => session.TokenAsync(s, interactive: false, _ => { }, c), 4, NullLogger.Instance)
        {
            Account = session.Account ?? account,
            Mri = session.Mri,
        };
        var general = (await rest.StructureAsync(CancellationToken.None)).Teams.First(t => t.DisplayName == "AnyFS Lab").Channels.First(c => c.IsGeneral);
        var site = (await rest.ThreadDetailsAsync(general.Id, CancellationToken.None))?.SiteUrl;
        Assert.IsNotNull(site, "the General channel's thread names its team's site");

        Assert.IsTrue(await session.SeekAsync([TeamsService.Graph], CancellationToken.None, site), "a token came with the site's page");
        Assert.IsNotNull(session.InHand(TeamsService.Graph));
    }

    /// <summary>
    /// The seeded file in the tester's OneDrive where a recording would be, and its transcript, read as the source reads
    /// a recording's by the drive and the id its message names: the file with a download address, the transcript's two
    /// things said, each with its speaker. (The sandbox has no recorded meeting: the chat service takes a recording's
    /// message from no client, so what a real one's message leads to is read here, and its message by the fake.)
    /// </summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task ARecordingsFileAndItsTranscriptAreReadFromOneDrive()
    {
        var (account, _) = Env();
        var browser = BrowserLocator.Find(null, "ANYFS_TEAMS_BROWSER") ?? throw new AssertInconclusiveException("no browser for the web session");
        var session = new TeamsWebSession(new Uri(TeamsCloud.Global.TeamsHost), browser, WebSignInTarget.ProfileFor("teams-browser", account, "ANYFS_TEAMS_PROFILES"), account, NullLogger.Instance);
        await session.TokenAsync(TeamsService.Aggregator, interactive: false, _ => { }, CancellationToken.None);
        var sharePoint = await session.TokenAsync(TeamsService.SharePoint, interactive: false, _ => { }, CancellationToken.None);
        await using var rest = new TeamsRest(new Uri(TeamsCloud.Global.ApiHost), (s, _, c) => session.TokenAsync(s, interactive: false, _ => { }, c), 4, NullLogger.Instance,
            sharePointHost: () => session.SharePointHost, inHand: session.InHand);

        // the file's drive and its id there, as a recording's message names them
        var host = $"https://{account.Split('@')[1].Split('.')[0]}-my.sharepoint.com";
        using var http = new HttpClient();
        using var ask = new HttpRequestMessage(HttpMethod.Get, $"{host}/personal/{account.Replace('@', '_').Replace('.', '_')}/_api/v2.0/drive/root:/{TeamsSandboxSeed.RecordingPath}?$select=id,parentReference");
        ask.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", sharePoint);
        using var answer = await http.SendAsync(ask);
        if (answer.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            Assert.Inconclusive("the sandbox has no seeded recording file (run TeamsSandboxSeed with ANYFS_SEED_TEAMS=1)");
        }

        var named = System.Text.Json.Nodes.JsonNode.Parse(await answer.Content.ReadAsStringAsync())!;
        var item = new DriveItemRef(host, named["parentReference"]!["driveId"]!.GetValue<string>(), named["id"]!.GetValue<string>());

        var file = await rest.DriveItemAsync(item, CancellationToken.None);
        Assert.IsNotNull(file);
        Assert.AreEqual(("anyfs-seed-recording.mp4", true, true), (file.Name, file.Length > 0, file.DownloadUrl is not null));

        var transcript = await rest.TranscriptAsync(item, null, CancellationToken.None);
        Assert.IsNotNull(transcript, "the file's own transcript, none being named");
        CollectionAssert.AreEqual(
            new[]
            {
                new TranscriptCue("AnyFS Tester", TimeSpan.Zero, TimeSpan.FromSeconds(2), "Hello from the AnyFS seed."),
                new TranscriptCue("AnyFS Tester", TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "This is the second line."),
            },
            transcript.Cues.ToArray());
        Assert.AreEqual(TeamsSandboxSeed.TranscriptVtt, Encoding.UTF8.GetString(TeamsText.TranscriptVtt(transcript)), "as captions, it is the WebVTT that was put there");
        Assert.IsNull(await rest.TranscriptAsync(item with { ItemId = "01AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" }, null, CancellationToken.None), "a file that is not there has none");
    }

    /// <summary>
    /// The sandbox's recorded meeting: "AnyFS seed meeting", held once by the tester alone with a spoken recording as its
    /// microphone, recorded and transcribed (14-Dec-2026, by a rig that drives Teams on the web in a headless browser: no
    /// call of a service records a meeting, so <see cref="TeamsSandboxSeed"/> cannot make one). Its chat's meeting.md,
    /// its recording played from Teams' media service, and its transcript, as Teams made it, beside the recording as
    /// captions and as Markdown. Inconclusive once the recording is gone (Teams deletes one after the tenant's days).
    /// </summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task ARecordedMeetingHasItsRecordingAndItsTranscript()
    {
        var (account, _) = Env();
        await using var source = await StartAsync(account);
        await SharePointServedAsync(source);
        string? chat = null;
        foreach (var folder in (await ChatFoldersAsync(source)).Where(c => c.StartsWith("Chats/AnyFS seed meeting", StringComparison.Ordinal)))
        {
            if ((await ListAsync(source, folder)).Any(e => e.Name == "recordings"))
            {
                chat = folder;
                break;
            }
        }

        if (chat is null)
        {
            Assert.Inconclusive("the sandbox has no recorded meeting (any more): hold one named 'AnyFS seed meeting', recorded and transcribed");
        }

        // the recording by the name Teams gave it, and its transcript of that name twice
        var files = await ListAsync(source, $"{chat}/recordings");
        var video = files.Single(f => f.Name.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase));
        var stem = video.Name[..^4];
        CollectionAssert.AreEquivalent(new[] { video.Name, stem + ".vtt", stem + ".md" }, files.Select(f => f.Name).ToArray());
        Assert.IsTrue(video.Length > 100_000, $"a recording of a minute and a half: {video.Length} bytes");
        await using (var file = await source.OpenAsync($"{chat}/recordings/{video.Name}", VfsOpenMode.Read, CancellationToken.None))
        {
            var head = new byte[12];
            await file.ReadFullyAsync(0, head, CancellationToken.None);
            Assert.AreEqual("ftyp", Encoding.ASCII.GetString(head, 4, 4), "an MP4");
            var tail = new byte[64];
            Assert.AreEqual(64, await file.ReadFullyAsync(file.Length - 64, tail, CancellationToken.None), "read at its end, in ranges");
        }

        var vtt = await TextAsync(source, $"{chat}/recordings/{stem}.vtt");
        StringAssert.StartsWith(vtt, "WEBVTT\n\n00:00:");
        Assert.IsTrue(vtt.Contains("<v AnyFS tester>", StringComparison.OrdinalIgnoreCase), "each cue's voice is who Teams heard");
        var said = await TextAsync(source, $"{chat}/recordings/{stem}.md");
        StringAssert.StartsWith(said, "# Transcript: AnyFS seed meeting\n\n- Recorded: ");
        Assert.IsTrue(said.Contains("- Speakers (1): AnyFS tester\n\n**AnyFS tester**  ·  0:00:", StringComparison.OrdinalIgnoreCase), said);
        Assert.IsTrue(said.Contains("weather", StringComparison.OrdinalIgnoreCase), "what was said, as Teams heard it");

        // meeting.md: the times it was held as a Microsoft 365 tenant's messages give them, who came (the recorder is no
        // attendee), and the recording with its transcript; a meeting begun on the spot has no schedule or kind of its own
        var meeting = await TextAsync(source, $"{chat}/meeting.md");
        StringAssert.Contains(meeting, "\n- Kind: Meet now\n- Attended (1): AnyFS tester (");
        StringAssert.Contains(meeting, $", [{video.Name}](<recordings/{video.Name}>), transcript [{stem}.md](<recordings/{stem}.md>)\n");
        Assert.IsFalse(meeting.Contains("0001-", StringComparison.Ordinal) || meeting.Contains("- Kind: 5", StringComparison.Ordinal) || meeting.Contains("28:", StringComparison.Ordinal), meeting);

        // chat.md: the finished recording's line alone, of the six messages the recording and its transcript left
        var text = await TextAsync(source, $"{chat}/chat.md");
        Assert.AreEqual((1, 0), (text.Split("🎥").Length - 1, text.Split("📝").Length - 1), text);
        StringAssert.Contains(text, $" — [{video.Name}](<recordings/{video.Name}>) — transcript [{stem}.md](<recordings/{stem}.md>)");
    }

    /// <summary>The seeded sandbox's files: the channel's folder of its team's library, a thread's and a chat's attachments.</summary>
    [TestMethod]
    [Timeout(300_000)]
    public async Task TheSeededFilesAndImagesAreServed()
    {
        var (account, _) = Env();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(account, context);
        await SharePointServedAsync(source);

        // the channel's files: its folder of the team's library, a subfolder too
        var files = (await ListAsync(source, "AnyFS Lab/General/files")).Select(e => e.Name).ToList();
        if (!files.Contains("anyfs-seed.txt"))
        {
            Assert.Inconclusive("the sandbox is not seeded (run TeamsSandboxSeed with ANYFS_SEED_TEAMS=1)");
        }

        CollectionAssert.Contains(files, "Specs");
        StringAssert.StartsWith(await TextAsync(source, "AnyFS Lab/General/files/anyfs-seed.txt"), "Seeded by AnyFS");
        StringAssert.StartsWith(await TextAsync(source, "AnyFS Lab/General/files/Specs/design.md"), "# Design");

        // the thread's attachments: the file a reply shares and the inline image, which its post.md links
        var thread = (await ListAsync(source, "AnyFS Lab/General/posts")).First(p => p.Name.Contains("A thread with replies", StringComparison.Ordinal)).Name;
        var listed = await ListAsync(source, $"AnyFS Lab/General/posts/{thread}/attachments");
        var attachments = listed.Select(e => e.Name).ToList();
        CollectionAssert.Contains(attachments, "anyfs-seed.txt");

        // the media service serves its imgo view as JPEG, whatever was pasted; its length, measured by asking for its first
        // bytes alone (10-Nov-2026), is the length of what an open reads
        var image = attachments.Single(a => a.Contains("_image-1.", StringComparison.Ordinal));
        StringAssert.EndsWith(image, ".jpg");
        var measured = context.UpstreamRequests.Requests.FirstOrDefault(r => r.Target.Contains("imgo", StringComparison.Ordinal));
        Console.WriteLine($"the image measured: {measured?.What} {measured?.Target}, answered {measured?.Answer}, {measured?.Bytes:N0} bytes read of it");
        await using (var jpeg = await source.OpenAsync($"AnyFS Lab/General/posts/{thread}/attachments/{image}", VfsOpenMode.Read, CancellationToken.None))
        {
            var head = new byte[3];
            await jpeg.ReadFullyAsync(0, head, CancellationToken.None);
            CollectionAssert.AreEqual(new byte[] { 0xFF, 0xD8, 0xFF }, head, "the image's bytes, from Teams' media service");
            var whole = new byte[jpeg.Length + 1];
            Assert.AreEqual(listed.Single(e => e.Name == image).Length, await jpeg.ReadFullyAsync(0, whole, CancellationToken.None), "the listed length is what the image comes to");
        }

        var md = await TextAsync(source, $"AnyFS Lab/General/posts/{thread}/post.md");
        StringAssert.Contains(md, "[anyfs-seed.txt](<attachments/anyfs-seed.txt>)");
        StringAssert.Contains(md, $"attachments/{image}");

        // the chat's: the file from the tester's OneDrive, and its image
        foreach (var chat in await ChatFoldersAsync(source))
        {
            var names = (await ListAsync(source, chat)).Select(e => e.Name).ToList();
            if (names.Contains("attachments"))
            {
                var chatFiles = (await ListAsync(source, $"{chat}/attachments")).Select(e => e.Name).ToList();
                CollectionAssert.Contains(chatFiles, "anyfs-chat-seed.txt");
                Assert.IsTrue(chatFiles.Any(f => f.Contains("_image-1.", StringComparison.Ordinal)));
                StringAssert.StartsWith(await TextAsync(source, $"{chat}/attachments/anyfs-chat-seed.txt"), "Shared in a chat");
                return;
            }
        }

        Assert.Fail("no chat has the seeded attachments");
    }
}
