using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using AnyFS.Sources.Common;
using AnyFS.Sources.GitLab;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnyFS.Sources.Tests;

/// <summary>The lab's GitLab as the fake holds it (spec 7.8): the accounts, groups, projects and the app's repository the tests read.</summary>
internal static class GitLabSeed
{
    public const string Token = "glpat-tester-token";
    public const string OtherToken = "glpat-other-token";

    /// <summary>1 MiB and a bit of bytes, the same every time: the file in Git LFS.</summary>
    public static readonly byte[] Large = Enumerable.Range(0, (1 << 20) + 123).Select(i => (byte)(i * 7 % 251)).ToArray();

    public static FakeGitLab Lab(string origin = "https://gitlab.fake.test", string root = "") => Fill(new FakeGitLab(origin, root));

    /// <summary>The lab's accounts, groups and projects, into a fake made elsewhere (one listening on a port).</summary>
    public static FakeGitLab Fill(FakeGitLab fake)
    {
        var tester = fake.AddUser("tester", "Test Er", Token);
        fake.AddUser("other", "Someone Else", OtherToken);
        var anyfs = fake.AddGroup("anyfs", "AnyFS", null, tester);
        var tools = fake.AddGroup("tools", "Tools", anyfs);
        var docs = fake.AddProject(anyfs, "docs", "Docs");
        docs.Commit("main", new Dictionary<string, byte[]> { ["README.md"] = Bytes("# Docs\n") });
        Wiki(docs);
        Tickets(docs, tester);
        anyfs.WikiPages.Add(new FakeGitLab.WikiPage("handbook", "handbook", "markdown", "# Handbook\n\nThe group's own wiki.\n"));
        App(fake.AddProject(tools, "app", "App"));
        fake.AddProject(tools, "empty", "Empty");

        // a group the tester is not a member of, with one project the tester was invited to, and one it was not
        var elsewhere = fake.AddGroup("elsewhere", "Elsewhere");
        fake.AddProject(elsewhere, "shared", "Shared", tester).Commit("main", new Dictionary<string, byte[]> { ["shared.txt"] = Bytes("shared\n") });
        fake.AddProject(elsewhere, "private", "Private").Commit("main", new Dictionary<string, byte[]> { ["x.txt"] = Bytes("x\n") });
        var hidden = fake.AddGroup("hidden", "Hidden");
        fake.AddProject(hidden, "secret", "Secret").Commit("main", new Dictionary<string, byte[]> { ["secret.txt"] = Bytes("secret\n") });
        fake.AddPersonalProject(tester, "scratch", "Scratch").Commit("main", new Dictionary<string, byte[]> { ["notes.txt"] = Bytes("notes\n") });
        return fake;
    }

    /// <summary>
    /// What a server holds beyond the tester's memberships, as the Explore page lists it (the shapes the lab's probes
    /// measured, GITLAB-NOTES): public and internal projects, archived ones and one marked for deletion, a group's private
    /// subgroup the tester was invited into, projects that keep their features for their members, another's own projects.
    /// </summary>
    public static FakeGitLab WithOpenProjects(FakeGitLab fake)
    {
        var tester = fake.UserNamed("tester");
        var other = fake.UserNamed("other");
        FakeGitLab.Group Open(string path, FakeGitLab.Group? parent = null, string visibility = "public")
        {
            var group = fake.AddGroup(path, path, parent);
            group.Visibility = visibility;
            return group;
        }

        FakeGitLab.Project Add(FakeGitLab.Project project, string visibility = "public")
        {
            project.Visibility = visibility;
            project.Commit("main", new Dictionary<string, byte[]> { ["README.md"] = Bytes($"# {project.Path}\n") });
            return project;
        }

        var open = Open("open");
        Add(fake.AddProject(open, "live", "Live"));
        Add(fake.AddProject(open, "old", "Old")).Archived = true;
        Add(fake.AddProject(open, "going-deletion_scheduled-5", "Going")).MarkedForDeletion = true;
        Add(fake.AddProject(open, "inner", "Inner"), "internal");
        Add(fake.AddProject(open, "closed", "Closed"), "private");
        Add(fake.AddProject(open, "kept", "Kept")).MembersOnly = true;
        Add(fake.AddProject(open, "mine", "Mine", tester)).MembersOnly = true;
        var jobs = Add(fake.AddProject(open, "jobs", "Jobs"));
        jobs.PublicJobs = false;
        jobs.PipelineList.Add(new FakeGitLab.Pipeline(9, "main", "success", FirstCommit, FirstCommit));
        var bare = fake.AddProject(open, "bare", "Bare");
        bare.Visibility = "public";

        Add(fake.AddProject(Open("team", open, "internal"), "deep", "Deep"), "internal");
        var quiet = Open("quiet", open, "private");
        Add(fake.AddProject(quiet, "invited", "Invited", tester), "private");
        Add(fake.AddProject(quiet, "uninvited", "Uninvited"), "private");
        var guest = Add(fake.AddProject(quiet, "guest", "Guest"), "private");
        guest.Guests.Add(tester.Id);
        guest.PipelineList.Add(new FakeGitLab.Pipeline(8, "main", "success", FirstCommit, FirstCommit));
        guest.JobsOf[8] = [];

        Add(fake.AddProject(Open("dusty"), "relic", "Relic")).Archived = true;
        Open("barren");
        Add(fake.AddPersonalProject(other, "theirs", "Theirs"));
        Add(fake.AddPersonalProject(other, "hidden", "Hidden"), "private");
        return fake;
    }

    public static readonly DateTimeOffset FirstCommit = new(2026, 3, 1, 10, 0, 0, TimeSpan.Zero);

    /// <summary>The app's repository: names Windows refuses, twins in case, a file in LFS, a submodule, many files, branches and tags.</summary>
    private static void App(FakeGitLab.Project app)
    {
        var files = new Dictionary<string, byte[]>
        {
            ["README.md"] = Bytes("# App\n"),
            ["readme.md"] = Bytes("lower-case twin\n"),
            ["src/main.c"] = Bytes("int main(void) { return 0; }\n"),
            ["src/util/strings.c"] = Bytes("/* strings */\n"),
            ["bad:name?.txt"] = Bytes("a name Windows refuses\n"),
            ["trailing."] = Bytes("a name ending in a dot\n"),
            ["empty.txt"] = [],
            ["e2e/large.bin"] = Large,
        };
        for (var i = 0; i < 250; i++)
        {
            files[$"many/file{i:D3}.txt"] = Bytes($"file {i}\n");
        }

        var first = app.Commit("main", files, FirstCommit, lfs: ["e2e/large.bin"], submodules: ["vendor/lib"]);
        app.Tags["v1.0"] = first;
        var branch = new Dictionary<string, byte[]>(files) { ["feature.txt"] = Bytes("on feature/x\n") };
        app.Commit("feature/x", branch, FirstCommit.AddDays(2), lfs: ["e2e/large.bin"]);
        app.Commit("Feature", new Dictionary<string, byte[]> { ["capital.txt"] = Bytes("the branch named Feature\n") }, FirstCommit.AddDays(3));
        app.Tags["release/2.0"] = app.Branches["feature/x"];
        app.Branches["main"] = first;

        // a finished pipeline on main (build keeps artifacts, test none) and a running one on feature/x
        app.PipelineList.Add(new FakeGitLab.Pipeline(2, "main", "success", FirstCommit.AddHours(1), FirstCommit.AddHours(2)));
        app.PipelineList.Add(new FakeGitLab.Pipeline(3, "feature/x", "running", FirstCommit.AddDays(2), FirstCommit.AddDays(2)));
        var build = new FakeGitLab.Job(31, "build", "success") { Log = "$ mkdir -p out/sub\n$ seq 1 400000 > out/sub/numbers.txt\nJob succeeded\n" };
        build.Artifacts["out/hello.txt"] = Bytes("built from abc123\n");
        build.Artifacts["out/sub/numbers.txt"] = Numbers;
        app.JobsOf[2] = [build, new FakeGitLab.Job(32, "test", "success") { Log = "the tests passed\n" }];
        app.JobsOf[3] = [new FakeGitLab.Job(41, "build", "running") { Log = "$ mkdir -p out/sub\n" }];
        app.Uploads[$"{NotesSecret}/release-notes.txt"] = Bytes("What is new in v1.0.\n");
        app.ReleaseList.Add(new FakeGitLab.Release("v1.0", "Version 1.0", "The first release: the fixture tree.", FirstCommit.AddDays(1),
            [("release-notes.txt", $"https://gitlab.fake.test/-/project/{app.Id}/uploads/{NotesSecret}/release-notes.txt"), ("AnyFS on GitHub", "https://github.com/fiddyschmitt/AnyFS")]));
    }

    public const string NotesSecret = "12d86697a1756f24b87861d45eee5cf6";

    /// <summary>The build job's numbers.txt: seq 1 400000, as the lab's pipeline writes it.</summary>
    public static readonly byte[] Numbers = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(1, 400_000).Select(i => i + "\n")));

    public const string DiagramHash = "0123456789abcdef0123456789abcdef";
    public const string ShotHash = "fedcba9876543210fedcba9876543210";
    public static readonly byte[] Diagram = Enumerable.Range(0, 463).Select(i => (byte)i).ToArray();

    /// <summary>The docs project's wiki, as the lab's seed makes it: nested pages, another markup, a title in another script, two attachments.</summary>
    private static void Wiki(FakeGitLab.Project docs)
    {
        docs.WikiPages.Add(new FakeGitLab.WikiPage("home", "home", "markdown", $"# Welcome\n\nThe AnyFS lab's wiki. Start with [installing](guides/install).\n\n![A diagram](uploads/{DiagramHash}/diagram.png)\n"));
        docs.WikiPages.Add(new FakeGitLab.WikiPage("guides/install", "install", "markdown", "Download the build for your system.\n"));
        docs.WikiPages.Add(new FakeGitLab.WikiPage("guides/install/linux", "linux", "markdown", $"`chmod +x anyfs`, then run it.\n\n![The terminal](uploads/{ShotHash}/shot%201.png)\n"));
        docs.WikiPages.Add(new FakeGitLab.WikiPage("notes", "notes", "asciidoc", "= Notes\n\nSome *bold* text, in AsciiDoc.\n"));
        docs.WikiPages.Add(new FakeGitLab.WikiPage("Ünïcödé-résumé", "Ünïcödé résumé", "markdown", "A page whose title is not ASCII: 日本語.\n"));
        docs.WikiUploads[$"{DiagramHash}/diagram.png"] = Diagram;
        docs.WikiUploads[$"{ShotHash}/shot 1.png"] = Bytes("a screenshot");
    }

    public const string StepsSecret = "817b19e73071a0163e81cf960e6165fd";
    public const string DataSecret = "b24c363dbae7306cb60579b3bd7f7bd5";
    public static readonly byte[] Data = Enumerable.Range(0, 102_400).Select(i => (byte)(i * 13 % 256)).ToArray();
    public static readonly DateTimeOffset Opened = new(2026, 10, 1, 9, 30, 0, TimeSpan.Zero);

    /// <summary>The docs project's issues and merge request, as the lab's seed makes them.</summary>
    private static void Tickets(FakeGitLab.Project docs, FakeGitLab.User tester)
    {
        var first = new FakeGitLab.Ticket(1, "Install fails on Debian",
            $"The installer stops half way.\n\n[steps.txt](/uploads/{StepsSecret}/steps.txt)\n\n![diagram](/uploads/{DiagramHash}/diagram.png)\n\nThe log: [data.bin](/uploads/{DataSecret}/data.bin)", tester, Opened)
        {
            Milestone = "v1",
            Updated = Opened.AddHours(2),
        };
        first.Labels.AddRange(["bug", "install"]);
        first.Assignees.Add(tester);
        first.Notes.Add(new FakeGitLab.Note("assigned to @tester", tester, Opened.AddMinutes(1), System: true));
        first.Notes.Add(new FakeGitLab.Note("It works on Debian 12.", tester, Opened.AddHours(1)));
        first.Notes.Add(new FakeGitLab.Note("Fixed in the next build.", tester, Opened.AddHours(2)));
        docs.IssueList.Add(first);
        docs.IssueList.Add(new FakeGitLab.Ticket(2, "An old question", "Answered long ago.", tester, Opened.AddHours(3)) { State = "closed", Closed = Opened.AddHours(4), Updated = Opened.AddHours(4) });
        docs.IssueList.Add(new FakeGitLab.Ticket(3, "Ünïcödé — résumé ✓ 日本語", "A title that is not ASCII.", tester, Opened.AddHours(5)));
        docs.IssueList.Add(new FakeGitLab.Ticket(4, "Paths: a/b \\ c * ? \"q\" <x> |p|", "A title with every character Windows refuses in a name.", tester, Opened.AddHours(6)));
        docs.Uploads[$"{StepsSecret}/steps.txt"] = Bytes("Steps to reproduce, as text.\n");
        docs.Uploads[$"{DiagramHash}/diagram.png"] = Diagram;
        docs.Uploads[$"{DataSecret}/data.bin"] = Data;

        var mr = new FakeGitLab.Ticket(1, "Docs: say more", "Adds a page and changes the README.", tester, Opened.AddDays(1)) { SourceBranch = "feature/docs", TargetBranch = "main" };
        mr.Notes.Add(new FakeGitLab.Note("Looks good to me.", tester, Opened.AddDays(1).AddHours(1)));
        mr.Diffs.Add(new FakeGitLab.Diff("docs/more.md", "docs/more.md", "@@ -0,0 +1,3 @@\n+# More\n+\n+A page the merge request adds.\n", NewFile: true));
        mr.Diffs.Add(new FakeGitLab.Diff("README.md", "README.md", "@@ -1 +1,3 @@\n-# Docs\n+# Docs\n+\n+Changed on a branch.\n"));
        mr.Diffs.Add(new FakeGitLab.Diff("logo.png", "logo.png", "", TooLarge: true));
        docs.MergeRequestList.Add(mr);
    }

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    public static GitLabSettings Settings(string address, string token = Token) => new() { Address = address, AccessToken = token };
}

/// <summary>The names, addresses and settings of the GitLab source (spec 7.8).</summary>
[TestClass]
public class GitLabNamesTests
{
    [TestMethod]
    [DataRow("plain.txt", "plain.txt")]
    [DataRow("bad:name?.txt", "bad_name_.txt")]
    [DataRow("a<b>|c\"d", "a_b__c_d")]
    [DataRow("trailing.", "trailing._")]
    [DataRow("trailing ", "trailing _")]
    [DataRow("CON", "_CON")]
    [DataRow("nul.txt", "_nul.txt")]
    [DataRow("ünïcödé ✓ 日本語.txt", "ünïcödé ✓ 日本語.txt")]
    public void NamesWindowsRefusesAreMadeSafe(string raw, string safe) => Assert.AreEqual(safe, GitLabNames.Safe(raw));

    [TestMethod]
    public void TwinsInCaseAreNumberedAndCleanNamesKeepTheirs()
    {
        CollectionAssert.AreEqual(new[] { "README.md", "readme (2).md", "Makefile" }, GitLabNames.Unique(["README.md", "readme.md", "Makefile"]).ToArray());
        CollectionAssert.AreEqual(new[] { "a_b (2)", "a_b" }, GitLabNames.Unique(["a:b", "a_b"]).ToArray(), "the name that needs no change keeps it");
    }

    [TestMethod]
    public void IssuesAndMergeRequestsAreNamedByNumberAndTitle()
    {
        Assert.AreEqual("#12 Install fails on Debian", GitLabNames.Issue(12, "Install fails on Debian"));
        Assert.AreEqual("!7 Docs_ say more", GitLabNames.MergeRequest(7, "Docs: say more"));
        Assert.AreEqual("#4 Paths_ a_b _ c _ _ _q_ _x_ _p_", GitLabNames.Issue(4, "Paths: a/b \\ c * ? \"q\" <x> |p|"));
        var cut = GitLabNames.Issue(1, new string('a', 200));
        Assert.IsTrue(cut.Length <= GitLabNames.MaxTitle + 5 && cut.EndsWith('…'), cut);
    }

    [TestMethod]
    [DataRow("https://gitlab.example.com/", "https://gitlab.example.com/")]
    [DataRow(" https://gitlab.example.com/group/project.git ", "https://gitlab.example.com/group/project")]
    [DataRow("https://gitlab.example.com/group/project/-/tree/main/src?x=1#top", "https://gitlab.example.com/group/project")]
    [DataRow("http://host:8080/gitlab/a/b/", "http://host:8080/gitlab/a/b")]
    public void AnAddressIsTidied(string given, string tidy) => Assert.AreEqual(tidy, GitLabAddress.Tidy(given)!.AbsoluteUri);

    [TestMethod]
    [DataRow("ftp://host/x")]
    [DataRow("gitlab.example.com")]
    [DataRow("")]
    public void ANonWebAddressIsNone(string given) => Assert.IsNull(GitLabAddress.Tidy(given));

    [TestMethod]
    public void TheInstallationIsLookedForFromTheHostDown()
    {
        var candidates = GitLabAddress.Candidates(new Uri("https://example.com/gitlab/group/project")).ToList();
        CollectionAssert.AreEqual(new[] { "https://example.com/", "https://example.com/gitlab", "https://example.com/gitlab/group", "https://example.com/gitlab/group/project" }, candidates.Select(c => c.Server.AbsoluteUri).ToArray());
        CollectionAssert.AreEqual(new[] { "gitlab/group/project", "group/project", "project", "" }, candidates.Select(c => c.Path).ToArray());
        Assert.AreEqual("https://example.com/gitlab/api/v4/projects", new Uri(candidates[1].Api, "projects").AbsoluteUri);
    }

    [TestMethod]
    public void TheSuggestedNameIsTheHostOrTheLastNameAndTheHost()
    {
        var plugin = new GitLabPlugin();
        Assert.AreEqual("gitlab.example.com", plugin.SuggestName(new GitLabSettings { Address = "https://gitlab.example.com" }));
        Assert.AreEqual("app (gitlab.example.com)", plugin.SuggestName(new GitLabSettings { Address = "https://gitlab.example.com/group/tools/app/-/tree/main" }));
        Assert.IsNull(plugin.SuggestName(new GitLabSettings { Address = "not an address" }));
    }

    [TestMethod]
    public void TheAddressIsStoredTidy()
    {
        var s = new GitLabSettings { Address = "https://gitlab.example.com/group/app.git/" };
        new GitLabPlugin().NormaliseSettings(s);
        Assert.AreEqual("https://gitlab.example.com/group/app", s.Address);
    }

    [TestMethod]
    public void TheSettingsAreChecked()
    {
        var plugin = new GitLabPlugin();
        Assert.IsFalse(plugin.Validate(GitLabSeed.Settings("https://gitlab.example.com")).Any(m => m.IsError));
        Assert.IsTrue(plugin.Validate(new GitLabSettings { Address = "https://gitlab.example.com" }).Any(m => m.Property == nameof(GitLabSettings.AccessToken)), "a token is needed");
        Assert.IsTrue(plugin.Validate(GitLabSeed.Settings("gitlab")).Any(m => m.Property == nameof(GitLabSettings.Address)));
        Assert.IsTrue(plugin.Validate(new GitLabSettings { Address = "https://h", AccessToken = "t", RequestsPerProject = 0 }).Any(m => m.Property == nameof(GitLabSettings.RequestsPerProject)));
        Assert.IsTrue(plugin.IsVisible(new GitLabSettings(), nameof(GitLabSettings.AccessToken)));
        Assert.IsFalse(plugin.IsVisible(new GitLabSettings(), nameof(GitLabSettings.Username)));
    }

    [TestMethod]
    public void AnswersUsedForNoSecondsAreAllowedAsTheSettingsHintSays()
    {
        var plugin = new GitLabPlugin();
        var settings = GitLabSeed.Settings("https://gitlab.example.com");
        foreach (var seconds in new[] { 0, 1, 60, 86_400 })
        {
            settings.RefreshSeconds = seconds;
            Assert.IsFalse(plugin.Validate(settings).Any(m => m.Property == nameof(GitLabSettings.RefreshSeconds)), $"{seconds} s (0 asks every time)");
        }

        foreach (var seconds in new[] { -1, 86_401 })
        {
            settings.RefreshSeconds = seconds;
            Assert.IsTrue(plugin.Validate(settings).Any(m => m.IsError && m.Property == nameof(GitLabSettings.RefreshSeconds)), $"{seconds} s");
        }
    }
}

/// <summary>A GitLab source against <see cref="FakeGitLab"/>: what it shows and reads (spec 7.8).</summary>
[TestClass]
public class GitLabSourceTests
{
    private static async Task<(GitLabSource Source, TestSourceContext Context)> StartAsync(FakeGitLab fake, GitLabSettings settings, TestSourceContext? context = null)
    {
        var source = new GitLabSource(settings, fake.StandIn());
        context ??= new TestSourceContext();
        await source.InitialiseAsync(context, CancellationToken.None);
        return (source, context);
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

    private static async Task<byte[]> ReadAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        var read = await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        Assert.AreEqual(buffer.Length, read);
        return buffer;
    }

    private static string App(FakeGitLab fake) => fake.Server + "/anyfs/tools/app";

    [TestMethod]
    public async Task AProjectShowsItsFilesBranchesAndTags()
    {
        var fake = GitLabSeed.Lab();
        var (source, context) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _ = source;
        Assert.AreEqual(ScopeKind.Project, source.Scope);
        CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "issues", "merge requests", "pipelines", "releases" }, (await ListAsync(source, "")).Select(e => e.Name).ToArray());
        Assert.IsTrue(context.Progress.Any(p => p.Message.Contains("anyfs/tools/app", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task FilesIsTheDefaultBranchWithEachFilesSizeAndTheCommitsTime()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        var files = await ListAsync(source, "files");
        var names = files.Select(e => e.Name).ToList();
        CollectionAssert.IsSubsetOf(new[] { "src", "e2e", "many", "vendor", "README.md", "readme (2).md", "bad_name_.txt", "trailing._", "empty.txt" }, names);
        Assert.IsFalse(names.Contains("feature.txt"), "the default branch, not feature/x");
        Assert.AreEqual(6, files.Single(e => e.Name == "README.md").Length);
        Assert.IsTrue(files.Single(e => e.Name == "src").IsDirectory);
        Assert.AreEqual(GitLabSeed.FirstCommit, files.Single(e => e.Name == "README.md").Modified);
        var large = (await ListAsync(source, "files/e2e")).Single();
        Assert.AreEqual(GitLabSeed.Large.Length, large.Length, "a file in LFS shows its object's size, not its pointer's");
        CollectionAssert.AreEqual(Array.Empty<VfsEntry>(), await ListAsync(source, "files/vendor/lib"), "a submodule is an empty folder");
    }

    [TestMethod]
    public async Task FilesReadAsGitLabHoldsThemLfsIncluded()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        Assert.AreEqual("int main(void) { return 0; }\n", Encoding.UTF8.GetString(await ReadAsync(source, "files/src/main.c")));
        CollectionAssert.AreEqual(GitLabSeed.Large, await ReadAsync(source, "files/e2e/large.bin"));
        Assert.AreEqual(1, fake.Count("lfs=true"), "an LFS file is read as its object");
        Assert.AreEqual("a name Windows refuses\n", Encoding.UTF8.GetString(await ReadAsync(source, "files/bad_name_.txt")));
        Assert.AreEqual("lower-case twin\n", Encoding.UTF8.GetString(await ReadAsync(source, "files/readme (2).md")));
        Assert.AreEqual(0, (await ReadAsync(source, "files/empty.txt")).Length);
        Assert.AreEqual("/* strings */\n", Encoding.UTF8.GetString(await ReadAsync(source, "FILES/SRC/UTIL/strings.c")), "names are found in either case");
    }

    [TestMethod]
    public async Task BranchesAndTagsAreTheRepositoryAtEachAndASlashMakesAFolder()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        CollectionAssert.AreEqual(new[] { "Feature", "feature (2)", "main" }, (await ListAsync(source, "branches")).Select(e => e.Name).ToArray(),
            "the branch Feature and the folder of feature/x are told apart");
        Assert.AreEqual("on feature/x\n", Encoding.UTF8.GetString(await ReadAsync(source, "branches/feature (2)/x/feature.txt")));
        Assert.AreEqual("the branch named Feature\n", Encoding.UTF8.GetString(await ReadAsync(source, "branches/Feature/capital.txt")));
        CollectionAssert.AreEqual(new[] { "release", "v1.0" }, (await ListAsync(source, "tags")).Select(e => e.Name).ToArray());
        Assert.IsTrue((await ListAsync(source, "tags/release/2.0")).Any(e => e.Name == "feature.txt"));
        Assert.IsFalse((await ListAsync(source, "tags/v1.0")).Any(e => e.Name == "feature.txt"));
    }

    [TestMethod]
    public async Task AFolderOfManyFilesListsWholeWithTheirSizesInFewRequests()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        var many = await ListAsync(source, "files/many");
        Assert.AreEqual(250, many.Count);
        Assert.IsTrue(many.All(e => e.Length == $"file {e.Name[4..7].TrimStart('0').PadLeft(1, '0')}\n".Length));
        Assert.AreEqual(1 + 3, fake.Count("POST /api/graphql"), "sizes a hundred at a time (the root's five files, then the 250)");
        Assert.AreEqual(3, fake.Count("path=many"), "250 entries in pages of 100");
    }

    [TestMethod]
    public async Task PagesComeFromTheSourcesAddressWhateverHostGitLabsLinksName()
    {
        // GitLab writes its Link headers with its configured address; the lab's, reached by IP, named a host only its DNS knows
        var fake = GitLabSeed.Lab();
        fake.ExternalUrl = "http://gitlab.only-its-own-dns-knows.example";
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        Assert.AreEqual(250, (await ListAsync(source, "files/many")).Count);
        Assert.AreEqual(3, fake.Count("path=many"));
    }

    [TestMethod]
    public async Task WithoutGraphQlEachFilesSizeIsAskedFor()
    {
        var fake = GitLabSeed.Lab();
        fake.GraphQl = false;
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        var src = await ListAsync(source, "files/src");
        Assert.AreEqual(29, src.Single(e => e.Name == "main.c").Length);
        Assert.AreEqual(5 + 1, fake.Count("HEAD /api/v4/projects/"), "a HEAD per file: the root's five, then main.c");
    }

    [TestMethod]
    public async Task ASizeQueryThatFailsOnceCostsItsOwnFilesARequestEachAndNoOthers()
    {
        // until 22-Nov-2026 one size query GitLab could not answer (a time limit of its own, in an hour's walk) turned GraphQL
        // off for the run: every repository read after it cost a request a file, one after another, with LFS files as pointers
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        Assert.IsTrue((await ListAsync(source, "files")).Count > 0);
        Assert.AreEqual((1, 0), (fake.Count("POST /api/graphql"), fake.Count("HEAD /api/v4/projects/")), "the root's sizes in one query");

        fake.GraphQlFailsNext = 1;
        var src = await ListAsync(source, "files/src");
        Assert.AreEqual(29, src.Single(e => e.Name == "main.c").Length, "the files of the query that failed are asked for each");
        Assert.AreEqual((2, 1), (fake.Count("POST /api/graphql"), fake.Count("HEAD /api/v4/projects/")));

        Assert.AreEqual(250, (await ListAsync(source, "files/many")).Count);
        Assert.AreEqual((2 + 3, 1), (fake.Count("POST /api/graphql"), fake.Count("HEAD /api/v4/projects/")), "the next folder's a hundred at a time again");
    }

    [TestMethod]
    public async Task TheServerShowsWhatTheAccountCanSeeAndNoMore()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        Assert.AreEqual(ScopeKind.Server, source.Scope);
        CollectionAssert.AreEqual(new[] { "anyfs", "elsewhere", "tester" }, (await ListAsync(source, "")).Select(e => e.Name).ToArray(), "no hidden group");
        CollectionAssert.AreEqual(new[] { "shared" }, (await ListAsync(source, "elsewhere")).Select(e => e.Name).ToArray(), "only the project the account was invited to");
        CollectionAssert.AreEqual(new[] { "tools", "docs" }, (await ListAsync(source, "anyfs")).Select(e => e.Name).ToArray(), "a member group lists as GitLab lists it");
        CollectionAssert.AreEqual(new[] { "app", "empty" }, (await ListAsync(source, "anyfs/tools")).Select(e => e.Name).ToArray());
        Assert.AreEqual("notes\n", Encoding.UTF8.GetString(await ReadAsync(source, "tester/scratch/files/notes.txt")));
        CollectionAssert.AreEqual(Array.Empty<string>(), (await ListAsync(source, "anyfs/tools/empty/files")).Select(e => e.Name).ToArray(), "an empty repository's files are empty");
        Assert.IsNull(await source.StatAsync("hidden", CancellationToken.None));
    }

    /// <summary>How many listings of every project were being answered at once, each taking a moment; what it is told when one is asked.</summary>
    private sealed class ProjectListings(HttpMessageHandler inner, Action<string>? asked = null, Func<string, bool>? refuse = null) : DelegatingHandler(inner)
    {
        private int _now;
        private int _most;

        public int Most => Volatile.Read(ref _most);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/api/v4/projects", StringComparison.Ordinal))
            {
                return await base.SendAsync(request, cancellationToken);
            }

            if (refuse?.Invoke(request.RequestUri.Query) == true)
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { Content = new StringContent("""{"message":"403 Forbidden"}""") };
            }

            var now = Interlocked.Increment(ref _now);
            int most;
            while (now > (most = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, now, most) != most)
            {
            }

            try
            {
                await Task.Delay(10, cancellationToken);
                var response = await base.SendAsync(request, cancellationToken);
                asked?.Invoke(request.RequestUri.Query);
                return response;
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }
    }

    private static async Task<(GitLabSource Source, ProjectListings Listings)> StartCountingListingsAsync(FakeGitLab fake, GitLabSettings settings, Action<string>? asked = null, Func<string, bool>? refuse = null)
    {
        var listings = new ProjectListings(fake.Handler(), asked, refuse);
        var source = new GitLabSource(settings, new GitLabStandIn(() => listings));
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        return (source, listings);
    }

    private static List<long> ProjectsAdded(FakeGitLab fake, int count, int gapEvery = 0, int gap = 0)
    {
        var tester = fake.UserNamed("tester");
        var many = fake.AddGroup("many", "Many", null, tester);
        var ids = new List<long>();
        for (var i = 0; i < count; i++)
        {
            if (gapEvery > 0 && i % gapEvery == 0)
            {
                fake.SkipIds(gap);
            }

            ids.Add(fake.AddProject(many, $"p{i:0000}", $"Project {i}").Id);
        }

        return ids;
    }

    [TestMethod]
    public async Task ASmallServersProjectsAreOnePageAsTheyAlwaysWere()
    {
        var fake = GitLabSeed.Lab();
        var (source, listings) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        Assert.IsTrue((await source.ServerListingAsync(CancellationToken.None)).Projects.Count > 0);
        Assert.AreEqual(1, fake.Count("GET /api/v4/projects?"), "the one page it takes: " + string.Join("; ", fake.Requests.Where(r => r.Contains("/projects?", StringComparison.Ordinal))));
        Assert.AreEqual(1, listings.Most);
    }

    [TestMethod]
    public async Task ManyProjectsAreListedInRangesOfIdsSideBySide()
    {
        var fake = GitLabSeed.Lab();
        var added = ProjectsAdded(fake, 2_000);
        var settings = GitLabSeed.Settings(fake.Server);
        settings.ProjectsAtATime = 4;
        var (source, listings) = await StartCountingListingsAsync(fake, settings);
        await using var _s = source;
        var listed = (await source.ServerListingAsync(CancellationToken.None)).Projects.Select(p => p.Id).ToList();

        CollectionAssert.AreEqual(listed.OrderBy(id => id).ToList(), listed, "in the order of their ids, as a single listing gives them");
        Assert.AreEqual(listed.Count, listed.Distinct().Count(), "none twice");
        CollectionAssert.IsSubsetOf(added, listed, "none left out");
        Assert.IsTrue(listings.Most is > 1 and <= 4, $"side by side, as many at once as projects at a time: {listings.Most}");

        var asked = fake.Requests.Where(r => r.StartsWith("GET /api/v4/projects?", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(1, asked.Count(r => r.Contains("sort=desc", StringComparison.Ordinal)), "the highest id, asked for once");
        var ranges = asked.Where(r => !r.Contains("sort=desc", StringComparison.Ordinal) && r.Contains("id_after=", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(15, ranges.Select(r => r.Split('?', '&').FirstOrDefault(p => p.StartsWith("id_before=", StringComparison.Ordinal))).Where(b => b is not null).Distinct().Count(), "sixteen ranges, the last with no end");
        Assert.IsTrue(ranges.Any(r => !r.Contains("id_before=", StringComparison.Ordinal)), "the last is open at its end");
        Assert.IsTrue(asked.Count <= 2 + (listed.Count / 100) + 16, $"the first page, the highest id, then a page of a hundred and a part page for each range at most: {asked.Count}");
    }

    [TestMethod]
    public async Task ProjectsFarApartInTheirIdsAreAllListedOnce()
    {
        var fake = GitLabSeed.Lab();
        var added = ProjectsAdded(fake, 450, gapEvery: 50, gap: 100_000);
        var (source, _) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        var listed = (await source.ServerListingAsync(CancellationToken.None)).Projects.Select(p => p.Id).ToList();
        Assert.AreEqual(listed.Count, listed.Distinct().Count(), "none twice");
        CollectionAssert.IsSubsetOf(added, listed, "none left out");
        CollectionAssert.AreEqual(listed.OrderBy(id => id).ToList(), listed);
    }

    [TestMethod]
    public async Task ProjectsMostlyInOneCornerOfTheirIdsAreAllListedOnce()
    {
        var fake = GitLabSeed.Lab();
        var tester = fake.UserNamed("tester");
        var many = fake.AddGroup("many", "Many", null, tester);
        var added = new List<long>();
        for (var i = 0; i < 700; i++)
        {
            added.Add(fake.AddProject(many, $"p{i:0000}", $"Project {i}").Id);
        }

        fake.SkipIds(5_000_000);
        added.Add(fake.AddProject(many, "far-away", "Far away").Id);
        var (source, _) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        var listed = (await source.ServerListingAsync(CancellationToken.None)).Projects.Select(p => p.Id).ToList();
        Assert.AreEqual(listed.Count, listed.Distinct().Count(), "none twice");
        CollectionAssert.IsSubsetOf(added, listed, "none left out");
    }

    [TestMethod]
    public async Task ExactlyOnePageOfProjectsAsksForNoRanges()
    {
        var fake = GitLabSeed.Lab();
        var (first, _) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server));
        var already = (await first.ServerListingAsync(CancellationToken.None)).Projects.Count;
        await first.DisposeAsync();

        ProjectsAdded(fake, 100 - already);
        var (source, _) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        var before = fake.Requests.Count;
        Assert.AreEqual(100, (await source.ServerListingAsync(CancellationToken.None)).Projects.Count);
        var asked = fake.Requests.Skip(before).Where(r => r.StartsWith("GET /api/v4/projects?", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(0, asked.Count(r => r.Contains("id_before=", StringComparison.Ordinal) || r.Contains("id_after=", StringComparison.Ordinal)), string.Join("; ", asked));
    }

    [TestMethod]
    public async Task WithOnlyOneWalkerTheProjectsArePagedOneAfterAnother()
    {
        var fake = GitLabSeed.Lab();
        var added = ProjectsAdded(fake, 450);
        var settings = GitLabSeed.Settings(fake.Server);
        settings.ProjectsAtATime = 1;
        var (source, listings) = await StartCountingListingsAsync(fake, settings);
        await using var _s = source;
        var listed = (await source.ServerListingAsync(CancellationToken.None)).Projects.Select(p => p.Id).ToList();
        CollectionAssert.IsSubsetOf(added, listed);
        Assert.AreEqual(1, listings.Most);
        Assert.AreEqual(0, fake.Count("sort=desc"), "nothing to ask for the highest id for");
        Assert.AreEqual(0, fake.Count("id_before="));
    }

    [TestMethod]
    public async Task AServerThatDoesNotKeepToARangeIsListedAPageAtATimeWithNoneTwice()
    {
        var fake = GitLabSeed.Lab();
        fake.KeepsToIdBefore = false;
        var added = ProjectsAdded(fake, 2_000);
        var (source, _) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        var listed = (await source.ServerListingAsync(CancellationToken.None)).Projects.Select(p => p.Id).ToList();
        Assert.AreEqual(listed.Count, listed.Distinct().Count(), "none twice");
        CollectionAssert.IsSubsetOf(added, listed, "none left out");
        CollectionAssert.AreEqual(listed.OrderBy(id => id).ToList(), listed);
    }

    [TestMethod]
    public async Task AProjectMadeAsTheyAreListedPastTheHighestIsListedToo()
    {
        var fake = GitLabSeed.Lab();
        ProjectsAdded(fake, 450);
        var tester = fake.UserNamed("tester");
        var late = fake.AddGroup("late", "Late", null, tester);
        var made = 0L;
        var (source, _) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server), query =>
        {
            if (query.Contains("sort=desc", StringComparison.Ordinal))
            {
                made = fake.AddProject(late, "late", "Late").Id;
            }
        });
        await using var _s = source;
        var listed = (await source.ServerListingAsync(CancellationToken.None)).Projects.Select(p => p.Id).ToList();
        Assert.AreNotEqual(0, made);
        CollectionAssert.Contains(listed, made, "the last range is open at its end");
    }

    [TestMethod]
    public async Task ARefusedRangeFailsTheListingAndTheNextAskStartsAgain()
    {
        var fake = GitLabSeed.Lab();
        var added = ProjectsAdded(fake, 450);
        var refuse = true;
        var (source, _) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server), refuse: query => refuse && query.Contains("id_before=", StringComparison.Ordinal));
        await using var _s = source;
        await Assert.ThrowsExactlyAsync<VfsException>(() => source.ServerListingAsync(CancellationToken.None));
        refuse = false;
        CollectionAssert.IsSubsetOf(added, (await source.ServerListingAsync(CancellationToken.None)).Projects.Select(p => p.Id).ToList());
    }

    /// <summary>Lists every folder from <paramref name="path"/> down as someone opening each would: a folder shown that GitLab refuses throws.</summary>
    private static async Task OpenEveryFolderAsync(ISource source, string path)
    {
        foreach (var entry in await ListAsync(source, path))
        {
            if (entry.IsDirectory)
            {
                await OpenEveryFolderAsync(source, VfsPath.Join(path, entry.Name));
            }
        }
    }

    [TestMethod]
    public async Task TheServerShowsEveryProjectTheAccountCanSeeActiveOrNot()
    {
        var fake = GitLabSeed.WithOpenProjects(GitLabSeed.Lab());
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        async Task<string[]> Names(string path) => (await ListAsync(source, path)).Select(e => e.Name).ToArray();
        CollectionAssert.AreEqual(new[] { "anyfs", "barren", "dusty", "elsewhere", "open", "other", "tester" }, await Names(""), "no hidden group; a group with nothing in it shows as GitLab lists it");
        CollectionAssert.AreEqual(new[] { "quiet", "team", "bare", "going-deletion_scheduled-5", "inner", "jobs", "kept", "live", "mine", "old" }, await Names("open"));
        CollectionAssert.AreEqual(new[] { "deep" }, await Names("open/team"));
        CollectionAssert.AreEqual(new[] { "guest", "invited" }, await Names("open/quiet"), "a private subgroup shows what the account was invited to");
        CollectionAssert.AreEqual(new[] { "relic" }, await Names("dusty"));
        CollectionAssert.AreEqual(new[] { "theirs" }, await Names("other"), "another's own projects, those it can see");
        CollectionAssert.AreEqual(new[] { "shared" }, await Names("elsewhere"));
        CollectionAssert.AreEqual(new[] { "tools", "docs" }, await Names("anyfs"));

        foreach (var (path, content) in new[] { ("open/live", "live"), ("open/old", "old"), ("open/going-deletion_scheduled-5", "going-deletion_scheduled-5"), ("dusty/relic", "relic"), ("open/inner", "inner"), ("open/team/deep", "deep"), ("other/theirs", "theirs"), ("open/quiet/invited", "invited") })
        {
            Assert.AreEqual($"# {content}\n", Encoding.UTF8.GetString(await ReadAsync(source, path + "/files/README.md")), path);
        }

        Assert.IsNull(await source.StatAsync("hidden", CancellationToken.None));
        Assert.IsNull(await source.StatAsync("open/closed", CancellationToken.None));
        Assert.IsNull(await source.StatAsync("open/quiet/uninvited", CancellationToken.None));
        Assert.IsNull(await source.StatAsync("other/hidden", CancellationToken.None));

        // nothing shown is refused
        await OpenEveryFolderAsync(source, "");
    }

    [TestMethod]
    public async Task AProjectShowsOnlyTheFoldersTheAccountMayOpen()
    {
        var fake = GitLabSeed.WithOpenProjects(GitLabSeed.Lab());
        async Task<string[]> FoldersOf(string project)
        {
            var (source, _) = await StartAsync(fake, GitLabSeed.Settings($"{fake.Server}/{project}"));
            await using var _s = source;

            // nothing shown is refused
            await OpenEveryFolderAsync(source, "");
            return (await ListAsync(source, "")).Select(e => e.Name).ToArray();
        }

        var all = new[] { "files", "branches", "tags", "issues", "merge requests" };
        CollectionAssert.AreEqual(all, await FoldersOf("open/live"));
        CollectionAssert.AreEqual(all, await FoldersOf("open/bare"), "an empty repository's folders, which are empty");
        CollectionAssert.AreEqual(all, await FoldersOf("open/mine"), "a member of a project that keeps its features for its members has them");
        CollectionAssert.AreEqual(Array.Empty<string>(), await FoldersOf("open/kept"), "every feature kept for the project's members");
        CollectionAssert.AreEqual(all, await FoldersOf("open/jobs"), "no pipelines: they are kept from whoever is no member");
        CollectionAssert.AreEqual(new[] { "issues", "pipelines" }, await FoldersOf("open/quiet/guest"), "a guest of a private project is kept from its code");

        // and nothing is asked for where GitLab has said it is kept
        Assert.AreEqual(0, fake.Count($"/projects/{fake.ProjectAt("open/kept").Id}/repository"));
        Assert.AreEqual(0, fake.Count($"/projects/{fake.ProjectAt("open/quiet/guest").Id}/repository"));

        var kept = await GitLabPlugin.TestAsync(GitLabSeed.Settings(fake.Server + "/open/kept"), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        StringAssert.Contains(kept.Message, "its repository is kept from this account");
    }

    [TestMethod]
    public async Task WithEveryProjectOffTheServerShowsOnlyWhatTheAccountIsAMemberOf()
    {
        var fake = GitLabSeed.WithOpenProjects(GitLabSeed.Lab());
        var settings = GitLabSeed.Settings(fake.Server);
        settings.EveryProject = false;
        var (source, _) = await StartAsync(fake, settings);
        await using var _s = source;
        async Task<string[]> Names(string path) => (await ListAsync(source, path)).Select(e => e.Name).ToArray();
        CollectionAssert.AreEqual(new[] { "anyfs", "elsewhere", "open", "tester" }, await Names(""));
        CollectionAssert.AreEqual(new[] { "mine", "quiet" }, await Names("open"), "just the way to the projects it was invited to");
        CollectionAssert.AreEqual(new[] { "guest", "invited" }, await Names("open/quiet"));
        CollectionAssert.AreEqual(new[] { "tools", "docs" }, await Names("anyfs"), "a member group lists as GitLab lists it");
        Assert.AreEqual("# invited\n", Encoding.UTF8.GetString(await ReadAsync(source, "open/quiet/invited/files/README.md")));
        Assert.IsNull(await source.StatAsync("open/live", CancellationToken.None));
    }

    [TestMethod]
    [DataRow("https://gitlab.com")]
    [DataRow("https://staging.gitlab.com")]
    public async Task GitLabDotComShowsOnlyWhatTheAccountIsAMemberOf(string origin)
    {
        var fake = GitLabSeed.WithOpenProjects(GitLabSeed.Lab(origin));
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        CollectionAssert.AreEqual(new[] { "anyfs", "elsewhere", "open", "tester" }, (await ListAsync(source, "")).Select(e => e.Name).ToArray(), "its public projects are millions");
        Assert.AreEqual(0, fake.Count("projects?simple=true"), "they are never asked for");
        Assert.IsFalse(new GitLabPlugin().IsVisible(new GitLabSettings { Address = origin }, nameof(GitLabSettings.EveryProject)));
        Assert.IsTrue(new GitLabPlugin().IsVisible(new GitLabSettings { Address = "https://notgitlab.com" }, nameof(GitLabSettings.EveryProject)));
    }

    [TestMethod]
    public async Task ListingsSavedWithTheOtherSettingAreNotReadBack()
    {
        var fake = GitLabSeed.WithOpenProjects(GitLabSeed.Lab());
        using var context = new TestSourceContext();
        var members = GitLabSeed.Settings(fake.Server);
        members.EveryProject = false;
        var (first, _) = await StartAsync(fake, members, context);
        CollectionAssert.DoesNotContain((await ListAsync(first, "")).Select(e => e.Name).ToList(), "dusty");
        await first.DisposeAsync();

        var (second, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server), context);
        await using var _s = second;
        CollectionAssert.Contains((await ListAsync(second, "")).Select(e => e.Name).ToList(), "dusty", "the root of the last run would hide it until the next walk");
    }

    [TestMethod]
    public async Task AGroupShowsItsSubgroupsAndProjects()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"));
        await using var _s = source;
        Assert.AreEqual(ScopeKind.Group, source.Scope);
        CollectionAssert.AreEqual(new[] { "tools", "docs" }, (await ListAsync(source, "")).Select(e => e.Name).ToArray());
        Assert.AreEqual("# Docs\n", Encoding.UTF8.GetString(await ReadAsync(source, "docs/files/README.md")));
    }

    [TestMethod]
    public async Task AGroupOrProjectTheAccountCannotSeeFailsTheStart()
    {
        var fake = GitLabSeed.Lab();
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => StartAsync(fake, GitLabSeed.Settings(fake.Server + "/hidden/secret")));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "hidden/secret");
    }

    [TestMethod]
    public async Task ARefusedTokenFailsTheStartForGood()
    {
        var fake = GitLabSeed.Lab();
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => StartAsync(fake, GitLabSeed.Settings(App(fake), "glpat-wrong")));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "refused the access token");
    }

    [TestMethod]
    public async Task AnInstallationAtARelativeAddressIsFound()
    {
        var fake = GitLabSeed.Lab(root: "/gitlab");
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs/tools/app/-/blob/main/README.md"));
        await using var _s = source;
        Assert.AreEqual(fake.Server, source.Session.Address.Server.AbsoluteUri.TrimEnd('/'));
        Assert.AreEqual("anyfs/tools/app", source.Session.Address.Path);
        Assert.AreEqual("# App\n", Encoding.UTF8.GetString(await ReadAsync(source, "files/README.md")));
    }

    [TestMethod]
    public async Task ARepositorysFoldersAreKeptBetweenStarts()
    {
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (first, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)), context);
        Assert.AreEqual(250, (await ListAsync(first, "files/many")).Count);
        await first.DisposeAsync();

        var trees = fake.Count("repository/tree");
        var (second, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)), context);
        await using var _s = second;
        Assert.AreEqual(250, (await ListAsync(second, "files/many")).Count);
        Assert.AreEqual(trees, fake.Count("repository/tree"), "the commit's folders came from the listings kept in the state folder");
    }

    [TestMethod]
    public async Task AProjectWithActivityButNoNewCommitKeepsItsTreesAcrossARestart()
    {
        // an issue's comment moves the project's activity, and its folder is listed again at the next start; its repository's
        // folders, its branches' and its tags', stamped by their commits, are kept as they were (the repository store's file
        // did this until 6-Nov-2026)
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (first, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"), context);
        await first.CountFilesAsync(CancellationToken.None);
        await first.DisposeAsync();

        var app = fake.ProjectAt("anyfs/tools/app");
        app.LastActivity = app.LastActivity.AddDays(1);
        fake.Requests.Clear();
        var (second, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"), context);
        await using var _s = second;
        await second.CountFilesAsync(CancellationToken.None);
        Assert.IsTrue(fake.Count($"/projects/{app.Id}/repository/branches") > 0, "its folder listed again: " + string.Join("; ", fake.Requests.Take(10)));
        Assert.AreEqual(0, fake.Count("/repository/tree"), "no tree read again: " + string.Join("; ", fake.Requests.Where(r => r.Contains("/repository/tree", StringComparison.Ordinal)).Take(3)));
        Assert.AreEqual(250, (await ListAsync(second, "tools/app/files/many")).Count);
        Assert.IsTrue((await ListAsync(second, "tools/app/tags/release/2.0")).Count > 0);
    }

    [TestMethod]
    public async Task FilesOpenFromTheKeptListingsAfterARestartWithNoRepositoryFolderRead()
    {
        // a repository's entries carry what reading them takes (the blob id as the ETag; an LFS mark, a submodule's, git's name
        // where another shows), so the next start opens a file deep in a repository from the listings kept, asking GitLab for
        // no folder of it (until 16-Nov-2026 every folder on the way was read again, with its files' sizes: the source's own
        // copy of the repositories it had read lived for the run alone)
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (first, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)), context);
        await first.CountFilesAsync(CancellationToken.None);
        await first.DisposeAsync();

        fake.Requests.Clear();
        var (second, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)), context);
        await using var _s = second;
        Assert.AreEqual("/* strings */\n", Encoding.UTF8.GetString(await ReadAsync(second, "files/src/util/strings.c")));
        CollectionAssert.AreEqual(GitLabSeed.Large, await ReadAsync(second, "files/e2e/large.bin"), "a file in LFS, read as its object");
        Assert.AreEqual(1, fake.Count("lfs=true"));
        Assert.AreEqual("lower-case twin\n", Encoding.UTF8.GetString(await ReadAsync(second, "files/readme (2).md")), "a twin in case, read by git's name");
        Assert.AreEqual("a name Windows refuses\n", Encoding.UTF8.GetString(await ReadAsync(second, "files/bad_name_.txt")), "a name made safe, read by git's");
        Assert.AreEqual("on feature/x\n", Encoding.UTF8.GetString(await ReadAsync(second, "branches/feature (2)/x/feature.txt")), "a branch's repository too");
        CollectionAssert.AreEqual(Array.Empty<VfsEntry>(), await ListAsync(second, "files/vendor/lib"), "a submodule is an empty folder");
        Assert.IsTrue((await second.StatAsync("files/vendor/lib", CancellationToken.None))!.IsDirectory);
        Assert.AreEqual(0, fake.Count("/repository/tree"), "no repository folder read: " + string.Join("; ", fake.Requests.Where(r => r.Contains("/repository/tree", StringComparison.Ordinal)).Take(3)));
        Assert.AreEqual(0, fake.Count("POST /api/graphql"), "nor any file's size");
    }

    [TestMethod]
    public async Task ABranchMadeAtACommitKeptIsCopiedNotRead()
    {
        // a ref at a commit another folder of the project is kept at (a branch made from the default branch's head) takes that
        // folder's listings, whatever order the walk comes to them in: nothing of its repository is asked of GitLab
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (first, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)), context);
        await first.CountFilesAsync(CancellationToken.None);
        await first.DisposeAsync();

        var app = fake.ProjectAt("anyfs/tools/app");
        app.Branches["copy"] = app.Branches["main"];
        app.LastActivity = app.LastActivity.AddMinutes(1);
        fake.Requests.Clear();
        var (second, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)), context);
        await using var _s = second;
        await second.CountFilesAsync(CancellationToken.None);
        Assert.IsTrue(fake.Count($"/projects/{app.Id}/repository/branches") > 0, "the branches listed again");
        Assert.AreEqual(0, fake.Count("/repository/tree"), "the new branch copied from the folders kept at its commit: " + string.Join("; ", fake.Requests.Where(r => r.Contains("/repository/tree", StringComparison.Ordinal)).Take(3)));
        var asked = fake.Requests.Count;
        Assert.AreEqual(250, (await ListAsync(second, "branches/copy/many")).Count);
        CollectionAssert.AreEqual(GitLabSeed.Large, await ReadAsync(second, "branches/copy/e2e/large.bin"));
        Assert.AreEqual(asked + 1, fake.Requests.Count, "only the LFS object read: " + string.Join("; ", fake.Requests.Skip(asked)));
    }

    [TestMethod]
    public async Task AMovedDefaultBranchShowsOnceTheRefreshIntervalHasPassed()
    {
        var fake = GitLabSeed.Lab();
        var settings = GitLabSeed.Settings(fake.Server + "/anyfs/docs");
        settings.RefreshSeconds = 0;
        var (source, _) = await StartAsync(fake, settings);
        await using var _s = source;
        CollectionAssert.AreEqual(new[] { "README.md" }, (await ListAsync(source, "files")).Select(e => e.Name).ToArray());
        var docs = fake.ProjectAt("anyfs/docs");
        docs.Commit("main", new Dictionary<string, byte[]> { ["README.md"] = GitLabSeed.Bytes("# Docs\n"), ["new.md"] = GitLabSeed.Bytes("new\n") });
        CollectionAssert.AreEqual(new[] { "README.md", "new.md" }, (await ListAsync(source, "files")).Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
    }

    [TestMethod]
    public async Task AThrottledRequestWaitsAndIsTriedAgain()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        fake.ThrottleNext = 2;
        Assert.AreEqual("# App\n", Encoding.UTF8.GetString(await ReadAsync(source, "files/README.md")));
        Assert.AreEqual(0, fake.ThrottleNext);
    }

    [TestMethod]
    public async Task WritesAreRefused()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        Assert.IsFalse(source.Capabilities.CanWrite);
        var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync("files/README.md", VfsOpenMode.ReadWrite, CancellationToken.None));
        Assert.AreEqual(VfsError.NotSupported, ex.Error);
    }

    /// <summary>Holds a project's whole repository until told, as a big one takes its time.</summary>
    private sealed class HoldingTrees(HttpMessageHandler inner, TaskCompletionSource hold) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/repository/tree", StringComparison.Ordinal))
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    [TestMethod]
    public async Task TheCountSaysWhichFolderOfWhichProjectItIsIn()
    {
        var fake = GitLabSeed.Lab();
        var hold = new TaskCompletionSource();
        var source = new GitLabSource(GitLabSeed.Settings(fake.Server), new GitLabStandIn(() => new HoldingTrees(fake.Handler(), hold)));
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        await using var _s = source;
        Assert.IsNull(source.Counters.CurrentFolder, "no count yet");

        var counting = source.CountFilesAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (source.Counters.CurrentFolder is not { } at || !at.EndsWith("/files", StringComparison.Ordinal))
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, $"the count is in '{source.Counters.CurrentFolder}'");
            await Task.Delay(5);
        }

        // a project's files, while its repository is read
        var folder = source.Counters.CurrentFolder!;
        Assert.IsNotNull(await source.StatAsync(VfsPath.Parent(folder), CancellationToken.None), $"{folder} is a folder of the source");
        hold.SetResult();
        await counting;
        Assert.IsNull(source.Counters.CurrentFolder, "the count is over");
        Assert.IsTrue(source.Counters.FilesKnown > 0);
    }

    /// <summary>Every answer a little late, so a walk outlasts a short refresh interval, as a big server's outlasts the usual one.</summary>
    private sealed class LateAnswers(HttpMessageHandler inner, int ms) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(ms, cancellationToken);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Every answer a little late, and which projects have a request in flight, so a walk's projects at a time can be seen.</summary>
    private sealed class ProjectsInFlight(HttpMessageHandler inner, int ms) : DelegatingHandler(inner)
    {
        private readonly Dictionary<string, int> _inFlight = new(StringComparer.Ordinal);

        public int Most { get; private set; }

        /// <summary>Of each kind of request made of a project, how many of that project's were in flight with it at most: pipelines with the wiki and the releases, say.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<string, int> AlongsideByKind { get; } = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var match = System.Text.RegularExpressions.Regex.Match(request.RequestUri!.AbsolutePath, "/projects/([0-9]+)(?:/([a-z_]+))?");
            var project = match.Success ? match.Groups[1].Value : null;
            var kind = match.Success && match.Groups[2].Success ? match.Groups[2].Value : "project";
            if (project is not null)
            {
                lock (_inFlight)
                {
                    _inFlight[project] = _inFlight.GetValueOrDefault(project) + 1;
                    Most = Math.Max(Most, _inFlight.Count);
                    AlongsideByKind.AddOrUpdate($"{project}:{kind}", _inFlight[project] - 1, (_, n) => Math.Max(n, _inFlight[project] - 1));
                }
            }

            try
            {
                await Task.Delay(ms, cancellationToken);
                return await base.SendAsync(request, cancellationToken);
            }
            finally
            {
                if (project is not null)
                {
                    lock (_inFlight)
                    {
                        if (--_inFlight[project] == 0)
                        {
                            _inFlight.Remove(project);
                        }
                    }
                }
            }
        }
    }

    [TestMethod]
    public async Task AServersWalkGoesThroughAsManyProjectsAtATimeAsSet()
    {
        // the user, 5-Nov-2026: a server of 3,500 projects counting slowly however many requests at a time; the walkers took the
        // projects off one stack, so each stayed with a project's folders one after another
        var fake = GitLabSeed.Lab();
        var settings = GitLabSeed.Settings(fake.Server);
        settings.ProjectsAtATime = 2;
        settings.RequestsPerProject = 4;
        var watch = new ProjectsInFlight(fake.Handler(), 30);
        var source = new GitLabSource(settings, new GitLabStandIn(() => watch));
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        Assert.IsTrue(source.Counters.FilesKnown > 0);
        Assert.AreEqual(2, watch.Most, "two projects had requests in flight at once, no more and, with that many to go through, no fewer");

        // a project's sections go together: its wiki, pipelines and releases were asked for with another of them in flight
        var docs = fake.ProjectAt("anyfs/docs");
        var sections = new[] { "wikis", "pipelines", "releases" }.Select(kind => watch.AlongsideByKind.GetValueOrDefault($"{docs.Id}:{kind}")).ToList();
        Assert.IsTrue(sections.Max() >= 1, $"the sections of {docs.Id} were asked for together: {string.Join(", ", watch.AlongsideByKind.Where(p => p.Key.StartsWith($"{docs.Id}:", StringComparison.Ordinal)).Select(p => $"{p.Key}={p.Value}"))}");
    }

    [TestMethod]
    public void ProjectsAtATimeAndRequestsPerProjectAreValidated()
    {
        var plugin = new GitLabPlugin();
        var settings = GitLabSeed.Settings("https://gitlab.example.test/");
        settings.ProjectsAtATime = 0;
        Assert.IsTrue(plugin.Validate(settings).Any(m => m.Property == nameof(GitLabSettings.ProjectsAtATime)));
        settings.ProjectsAtATime = 65;
        Assert.IsTrue(plugin.Validate(settings).Any(m => m.Property == nameof(GitLabSettings.ProjectsAtATime)));
        settings.ProjectsAtATime = 8;
        Assert.IsFalse(plugin.Validate(settings).Any(m => m.Property == nameof(GitLabSettings.ProjectsAtATime)));
        settings.RequestsPerProject = 0;
        Assert.IsTrue(plugin.Validate(settings).Any(m => m.Property == nameof(GitLabSettings.RequestsPerProject)));
        settings.RequestsPerProject = 65;
        Assert.IsTrue(plugin.Validate(settings).Any(m => m.Property == nameof(GitLabSettings.RequestsPerProject)));
        settings.RequestsPerProject = 8;
        Assert.IsFalse(plugin.Validate(settings).Any(m => m.Property == nameof(GitLabSettings.RequestsPerProject)));
    }

    [TestMethod]
    public async Task AServerIsAskedAsFastAsTheSettingsAllowAndWaitedForOnlyWhenItAsks()
    {
        // 50 a second, the pace until 5-Nov-2026 whatever the settings said, held a server that answers in 50 ms to a few requests
        // in flight however many were allowed at a time (the user: no caps that are not in the settings)
        var holds = GitLabApi.HoldsFor("gitlab.example.test");
        Assert.AreSame(holds, GitLabApi.HoldsFor("gitlab.example.test"), "one for a server, shared");
        Assert.IsFalse(holds.IsPaced);
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 1000; i++)
        {
            await holds.WaitAsync(CancellationToken.None);
        }

        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(1), $"1,000 through at no pace took {clock.Elapsed}");

        // a 429 with Retry-After holds every request of the server for that long
        using var throttled = new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
        throttled.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(400));
        Assert.IsNotNull(holds.Hold(throttled));
        clock.Restart();
        await holds.WaitAsync(CancellationToken.None);
        Assert.IsTrue(clock.Elapsed >= TimeSpan.FromMilliseconds(300), $"held as asked: {clock.Elapsed}");
    }

    [TestMethod]
    public async Task AWalkAsksForAGroupOnceHoweverLongItTakes()
    {
        // each folder used to be found by asking for what is above it again once the refresh interval had passed: a group of
        // thousands of projects, its 35 pages, every minute, and a walk that hardly moved once those took longer than the minute
        var fake = GitLabSeed.Lab();
        var settings = GitLabSeed.Settings(fake.Server + "/anyfs");
        settings.RefreshSeconds = 1;
        settings.ProjectsAtATime = 1;
        settings.RequestsPerProject = 2;
        var source = new GitLabSource(settings, new GitLabStandIn(() => new LateAnswers(fake.Handler(), 60)));
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        await using var _s = source;
        var clock = Stopwatch.StartNew();
        await source.CountFilesAsync(CancellationToken.None);
        Assert.IsTrue(clock.Elapsed > TimeSpan.FromSeconds(1.5), $"the walk outlasted the interval: {clock.Elapsed}");
        var groups = fake.Requests.Where(r => r.Contains("/groups/", StringComparison.Ordinal) && r.Contains("/projects?", StringComparison.Ordinal) && r.Contains("include_subgroups=false", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(2, groups.Count, "anyfs and anyfs/tools, once each: " + string.Join("; ", groups.Take(8)));
        Assert.AreEqual(1, fake.Count("include_subgroups=true"), "and how many projects there are to go through, once");
    }

    [TestMethod]
    public async Task AWalkDoesNotAskForEachProjectAGroupListedWhole()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"));
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        var asked = fake.Requests.Where(r => System.Text.RegularExpressions.Regex.IsMatch(r, @"^GET /api/v4/projects/\d+(\?|$)")).ToList();
        Assert.AreEqual(0, asked.Count, "a group's listing tells all of them: " + string.Join("; ", asked.Take(5)));
        Assert.IsNotNull(await source.StatAsync("tools/app/files/README.md", CancellationToken.None));
    }

    [TestMethod]
    public async Task AWalkOfASourceOfOneProjectSeesItChange()
    {
        // nothing above the root lists it again: what its start was told of it would stand for good
        var fake = GitLabSeed.Lab();
        var team = fake.AddGroup("team", "Team", null, fake.UserNamed("tester"));
        var project = fake.AddProject(team, "later", "Later");
        var settings = GitLabSeed.Settings(fake.Server + "/team/later");
        settings.RefreshSeconds = 1;
        var (source, _) = await StartAsync(fake, settings);
        await using var _s = source;
        Assert.AreEqual(0, (await ListAsync(source, "files")).Count, "no commits yet");

        project.Commit("main", new Dictionary<string, byte[]> { ["a.txt"] = Encoding.UTF8.GetBytes("a") });
        await Task.Delay(1100);

        // as a walk goes: the root, then what is in it
        await source.Listings.RefreshAsync("", null, CancellationToken.None);
        Assert.AreEqual("a.txt", (await source.Listings.RefreshAsync("files", null, CancellationToken.None)).Single().Name);
    }

    [TestMethod]
    public async Task AFolderNamedSinceItsParentWasLastListedIsStillFound()
    {
        var fake = GitLabSeed.Lab();
        var team = fake.AddGroup("team", "Team", null, fake.UserNamed("tester"));
        fake.AddProject(team, "first", "First").Commit("main", new Dictionary<string, byte[]> { ["a.txt"] = Encoding.UTF8.GetBytes("a") });
        var settings = GitLabSeed.Settings(fake.Server + "/team");
        settings.RefreshSeconds = 1;
        var (source, _) = await StartAsync(fake, settings);
        await using var _s = source;
        Assert.AreEqual("first", (await ListAsync(source, "")).Single().Name);

        fake.AddProject(team, "newer", "Newer").Commit("main", new Dictionary<string, byte[]> { ["b.txt"] = Encoding.UTF8.GetBytes("bb") });
        await Task.Delay(1100);
        await using var file = await source.OpenAsync("newer/files/b.txt", VfsOpenMode.Read, CancellationToken.None);
        Assert.AreEqual(2, file.Length, "not in what the group last listed: it is asked for again");
    }

    [TestMethod]
    public async Task EveryRequestOfTheServerIsARowThatEnds()
    {
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"), context);
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        const string readme = "tools/app/files/README.md";
        byte[] bytes;
        await using (var file = await source.OpenAsync(readme, VfsOpenMode.Read, CancellationToken.None))
        {
            bytes = new byte[file.Length];
            Assert.AreEqual(bytes.Length, await file.ReadFullyAsync(0, bytes, CancellationToken.None));
        }

        await UpstreamRequestRows.AllEndAsync(context);
        Assert.AreEqual(fake.Requests.Count, context.UpstreamRequests.Requests.Count, "every one the server saw, and no more");
        CollectionAssert.AreEquivalent(
            fake.Requests.Select(r => r.Split(' ')[0]).ToList(),
            context.UpstreamRequests.Requests.Select(r => r.What.Split(' ')[0]).ToList(),
            "with what it was asked (the walk's marked so)");
        Assert.AreEqual(fake.Count("repository/tree"), UpstreamRequestRows.To(context, "repository/tree").Count);
        Assert.IsTrue(context.UpstreamRequests.Requests.All(r => r.Target.StartsWith(fake.Origin, StringComparison.Ordinal)), "each with its whole address");
        Assert.IsTrue(context.UpstreamRequests.Requests.All(r => r.Answer is not null), "and what the server answered");
        Assert.IsTrue(context.UpstreamRequests.Requests.Any(r => r.What.StartsWith("POST", StringComparison.Ordinal) && r.Target.EndsWith("/api/graphql", StringComparison.Ordinal) && r.Bytes > 0), "GraphQL's too");

        var raw = UpstreamRequestRows.To(context, "/raw").Single();
        Assert.AreEqual("200 OK", raw.Answer);
        Assert.IsTrue(raw.Bytes >= bytes.Length, $"the file went by on it: {raw.Bytes:N0} of {bytes.Length:N0}");
    }

    [TestMethod]
    public async Task ARefusalAndARetryAreRowsOfTheirOwn()
    {
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(App(fake)), context);
        await using var _s = source;
        var before = context.UpstreamRequests.Requests.Count;
        fake.ThrottleNext = 1;
        await foreach (var _ in source.ListAsync("files", CancellationToken.None))
        {
        }

        await UpstreamRequestRows.AllEndAsync(context);
        var asked = context.UpstreamRequests.Requests.Skip(before).ToList();
        var throttled = asked.Single(r => r.Refused);
        StringAssert.StartsWith(throttled.Answer, "429");
        Assert.IsTrue(asked.Count(r => r.Target == throttled.Target) >= 2, "the same request again, each go a row: " + string.Join("; ", asked));
        Assert.IsFalse(asked.Last(r => r.Target == throttled.Target).Refused);
    }

    [TestMethod]
    public async Task AServersQuotaIsKeptToOnItsOwnWordBeforeItNeedSay429()
    {
        // GitLab names the limit on every answer and says what is left of it: at none left, AnyFS waits for the reset itself,
        // and the server is never asked what it would refuse
        var fake = GitLabSeed.Lab();
        fake.Limit = new FakeGitLab.Quota("throttle_authenticated_api", 3, TimeSpan.FromSeconds(2));
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs/docs"));
        await using var _s = source;

        // a client's pass over the whole project, one folder at a time: many windows' worth of requests
        var folders = await ListEverything.OfAsync(source);
        Assert.IsTrue(folders > 5, folders.ToString());
        Assert.IsTrue(fake.Requests.Count > 9, "more than three windows' worth asked: " + fake.Requests.Count);
        Assert.AreEqual(0, fake.Throttled, "no 429: the holds come first");
    }

    [TestMethod]
    public async Task AHoldOnOneLimitLeavesRequestsUnderTheOthersFree()
    {
        // a limit on the repository alone: its requests wait for the reset, the rest of the tree goes on meanwhile
        var fake = GitLabSeed.Lab();
        fake.Limit = new FakeGitLab.Quota("throttle_authenticated_files_api", 1, TimeSpan.FromSeconds(3), path => path.Contains("/repository/", StringComparison.Ordinal));
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs/docs"));
        await using var _s = source;
        Assert.IsTrue((await ListAsync(source, "files")).Count > 0);
        Assert.IsTrue(fake.Requests.Count(r => r.Contains("/repository/", StringComparison.Ordinal)) >= 1);

        // the repository's quota is used up now: the issues and the wiki answer at once all the same
        var clock = Stopwatch.StartNew();
        Assert.IsTrue((await ListAsync(source, "issues")).Count > 0);
        Assert.IsTrue((await ListAsync(source, "wiki")).Count > 0);
        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(1), $"not held with the repository's requests: {clock.ElapsedMilliseconds} ms");
    }

    [TestMethod]
    public async Task AServersCountSaysItIsWaitingWhileGitLabAsksItTo()
    {
        var fake = GitLabSeed.Lab();
        fake.Limit = new FakeGitLab.Quota("throttle_authenticated_api", 12, TimeSpan.FromSeconds(2));
        var (source, context) = await StartAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        var said = ProjectProgress(context);
        var waiting = said.Where(s => s.Message.Contains("waiting", StringComparison.Ordinal)).ToList();
        Assert.IsTrue(waiting.Count > 0, "the tile says why it stands still: " + string.Join("; ", said.Select(s => s.Message)));
        StringAssert.Matches(waiting[0].Message, new System.Text.RegularExpressions.Regex(@"^Counting files: \d+ of \d+ projects, waiting \d+ s as GitLab asks \((429, throttle_authenticated_api|the quota of throttle_authenticated_api is used up): \d+ of 12 requests used\)$"), waiting[0].Message);
        // a wait that ends while the count goes on is said plainly again; one the count ends in is left to the count's end
        var total = (await source.ServerListingAsync(CancellationToken.None)).Projects.Count;
        StringAssert.StartsWith(said[^1].Message, $"Counting files: {total:N0} of {total:N0} projects", said[^1].Message);
        var plain = said.Select((s, i) => (s.Message, i)).Where(s => s.i > 0 && !s.Message.Contains("waiting", StringComparison.Ordinal) && said[s.i - 1].Message.Contains("waiting", StringComparison.Ordinal)).ToList();
        Assert.IsTrue(plain.Count > 0 || said[^1].Message.Contains("waiting", StringComparison.Ordinal), "said plainly again after a wait: " + string.Join("; ", said.Select(s => s.Message)));
    }

    [TestMethod]
    [DataRow("https://gitlab.example.com/api/v4/projects/123/repository/tree?ref=main&path=src", "GET projects/*/repository/tree")]
    [DataRow("https://gitlab.example.com/api/v4/projects/123/repository/files/src%2Fmain.py/raw?ref=main", "GET projects/*/repository/files/*/raw")]
    [DataRow("https://gitlab.example.com/api/v4/projects/123/uploads/12d86697a1756f24b87861d45eee5cf6/notes.txt", "GET projects/*/uploads/*/notes.txt")]
    [DataRow("https://gitlab.example.com/api/v4/projects?simple=true&per_page=100", "GET projects")]
    [DataRow("https://gitlab.example.com/api/graphql", "GET graphql")]
    [DataRow("https://gitlab.example.com/anyfs/docs/-/wikis/uploads/0123456789abcdef0123456789abcdef/diagram.png", "GET anyfs/docs/-/wikis/uploads/*/diagram.png")]
    public void ARequestsKindIsItsMethodAndTheShapeOfItsPath(string url, string kind)
        => Assert.AreEqual(kind, GitLabApi.Kind(new HttpRequestMessage(HttpMethod.Get, new Uri(url))));

    /// <summary>What a count said of the projects, in the order it said it: the number it had come to and the fraction behind it.</summary>
    private static List<(string Message, double? Fraction)> ProjectProgress(TestSourceContext context)
    {
        lock (context.Progress)
        {
            return context.Progress.Where(p => p.Message.StartsWith("Counting files", StringComparison.Ordinal)).ToList();
        }
    }

    [TestMethod]
    public async Task AfterTheCountAPassOverEverythingAsksTheServerNothing()
    {
        // a search over every file (FileLocator Pro's), once the first walk is done: answered from what the walk kept, the
        // branches' and tags' folders among it (until 6-Nov-2026 left out of the walk, so the pass asked the server for each)
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server), context);
        await using var _s = source;
        Assert.IsTrue((await ListAsync(source, "anyfs")).Count > 0);
        var clients = context.UpstreamRequests.Requests.Count;
        Assert.IsTrue(clients > 0);
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State, "nothing left out: the count is whole");
        await UpstreamRequestRows.AllEndAsync(context);
        var rows = context.UpstreamRequests.Requests;
        Assert.IsTrue(rows.Take(clients).All(r => !r.What.EndsWith("(walk)", StringComparison.Ordinal)), "a client's requests are its own: " + string.Join("; ", rows.Take(clients)));
        Assert.IsTrue(rows.Skip(clients).Count(r => r.What.EndsWith("(walk)", StringComparison.Ordinal)) > 20, "the walk's say so: " + string.Join("; ", rows.Skip(clients).Take(10)));

        var before = fake.Requests.Count;
        var folders = await ListEverything.OfAsync(source);
        Assert.IsTrue(folders > 30, folders.ToString());
        Assert.AreEqual(before, fake.Requests.Count, "asked for after the walk: " + ListEverything.Since(fake.Requests, before));
    }

    [TestMethod]
    public async Task AClientsListingIsAnsweredWhileTheWalkHoldsTheOnlySlot()
    {
        // one request at a time over a server that takes 40 ms to answer, the walk's requests queued for the slot: a client's
        // listing takes each next slot as it frees (PriorityGateTests has the order; here, that it is answered at all, and
        // soon, not after the walk)
        var fake = GitLabSeed.Lab();
        fake.AnswerDelay = TimeSpan.FromMilliseconds(40);
        var settings = GitLabSeed.Settings(fake.Server);
        settings.ProjectsAtATime = 1;
        settings.RequestsPerProject = 1;
        var (source, _) = await StartAsync(fake, settings);
        await using var _s = source;
        var count = source.CountFilesAsync(CancellationToken.None);
        await Task.Delay(300);

        var clock = Stopwatch.StartNew();
        Assert.IsTrue((await ListAsync(source, "anyfs/docs/issues")).Count > 0);
        var took = clock.Elapsed;
        Assert.IsFalse(count.IsCompleted, "the walk still under way");
        await count;
        Assert.IsTrue(took < TimeSpan.FromSeconds(3), $"{took.TotalMilliseconds:F0} ms; the walk took {clock.ElapsedMilliseconds:F0} ms in all");
    }

    [TestMethod]
    public async Task AServersCountSaysHowFarThroughItsProjectsItIs()
    {
        var fake = GitLabSeed.Lab();
        var (source, context) = await StartAsync(fake, GitLabSeed.Settings(fake.Server));
        await using var _s = source;
        Assert.AreEqual(0, ProjectProgress(context).Count, "nothing said before the count");
        await source.CountFilesAsync(CancellationToken.None);

        var total = (await source.ServerListingAsync(CancellationToken.None)).Projects.Count;
        Assert.IsTrue(total > 1);
        var said = ProjectProgress(context);
        Assert.AreEqual(("Counting files: listing the projects", (double?)null), said[0], "no list yet, and nothing to measure against");
        Assert.AreEqual(total + 1, said.Count, "each project said once: " + string.Join("; ", said.Select(s => s.Message)));
        Assert.AreEqual($"Counting files: 1 of {total:N0} projects", said[1].Message);
        Assert.AreEqual(0d, said[1].Fraction, "the one it has come to is not behind it yet");
        Assert.AreEqual($"Counting files: {total:N0} of {total:N0} projects", said[^1].Message);
        Assert.AreEqual((double)(total - 1) / total, said[^1].Fraction!.Value, 0.0001, "the bar is full only as the count ends");
        for (var i = 2; i < said.Count; i++)
        {
            Assert.IsTrue(said[i].Fraction >= said[i - 1].Fraction, "it only goes forward");
        }

        await ListAsync(source, "anyfs");
        await ListAsync(source, "anyfs/docs");
        Assert.AreEqual(said.Count, ProjectProgress(context).Count, "nothing more said once the count is over");
    }

    [TestMethod]
    public async Task AServersCountSaysItsProjectsInOrderWhileSeveralAreComeToAtOnce()
    {
        // projects come to at once report together, and a busy host takes reports made at once in no set order: each one
        // says one project more than the one before
        var fake = GitLabSeed.Lab();
        var tester = fake.UserNamed("tester");
        var many = fake.AddGroup("many", "Many", null, tester);
        for (var i = 0; i < 40; i++)
        {
            fake.AddProject(many, $"project{i:00}", $"Project {i}").Commit("main", new Dictionary<string, byte[]> { ["README.md"] = Encoding.UTF8.GetBytes($"project {i}\n") });
        }

        using var inner = new TestSourceContext();
        var context = new SlowReportsContext(inner);
        var settings = GitLabSeed.Settings(fake.Server);
        settings.ProjectsAtATime = 8;
        var source = new GitLabSource(settings, fake.StandIn());
        await source.InitialiseAsync(context, CancellationToken.None);
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);

        var said = context.Said("Counting files: ").Where(s => s.Fraction is not null).ToList();
        var total = (await source.ServerListingAsync(CancellationToken.None)).Projects.Count;
        Assert.AreEqual(total, said.Count, "each project said once: " + string.Join("; ", said.Select(s => s.Message)));
        for (var i = 1; i < said.Count; i++)
        {
            Assert.AreEqual($"Counting files: {i + 1:N0} of {total:N0} projects", said[i].Message, "in the order of the count: " + string.Join("; ", said.Select(s => s.Message)));
        }
    }

    [TestMethod]
    public async Task AServersCountOverWhatIsKeptStillGoesThroughItsProjects()
    {
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (first, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server), context);
        await first.CountFilesAsync(CancellationToken.None);
        await first.DisposeAsync();

        using var again = new TestSourceContext();
        foreach (var file in Directory.EnumerateFiles(context.StateDirectory))
        {
            File.Copy(file, Path.Combine(again.StateDirectory, Path.GetFileName(file)));
        }

        var (second, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server), again);
        await using var _s = second;
        await second.CountFilesAsync(CancellationToken.None);
        var total = (await second.ServerListingAsync(CancellationToken.None)).Projects.Count;
        Assert.AreEqual($"Counting files: {total:N0} of {total:N0} projects", ProjectProgress(again)[^1].Message, "a project kept as it was is one gone through");
    }

    [TestMethod]
    public async Task AGroupsCountSaysHowFarThroughItsProjectsItIs()
    {
        var fake = GitLabSeed.Lab();
        var (source, context) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"));
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        var said = ProjectProgress(context);
        var last = said[^1];
        StringAssert.EndsWith(last.Message, " projects");
        var parts = last.Message["Counting files: ".Length..].Split(' ');
        Assert.AreEqual(parts[0], parts[2], "every project of the group and its subgroups come to: " + last.Message);
        Assert.IsTrue(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture) >= 3, last.Message);
        Assert.IsNotNull(last.Fraction);
        Assert.IsTrue(fake.Requests.Any(r => r.Contains("include_subgroups=true&with_shared=false", StringComparison.Ordinal)), "shared projects show under their own groups, so they are not counted here");
    }

    [TestMethod]
    public async Task AGroupOfMoreThanGitLabCountsSaysHowManySoFar()
    {
        var fake = GitLabSeed.Lab();
        fake.TotalsUpTo = 1;
        var (source, context) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"));
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        var last = ProjectProgress(context)[^1];
        StringAssert.EndsWith(last.Message, " projects so far");
        Assert.IsNull(last.Fraction, "nothing to measure against: the bar goes on and on");
    }

    [TestMethod]
    public async Task AProjectsCountHasNoListOfProjectsToGoThrough()
    {
        var fake = GitLabSeed.Lab();
        var (source, context) = await StartAsync(fake, GitLabSeed.Settings(App(fake)));
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(0, ProjectProgress(context).Count, string.Join("; ", context.Progress.Select(p => p.Message)));
    }

    [TestMethod]
    public async Task ACountWhoseListOfProjectsFailsGoesOnWithoutOne()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartCountingListingsAsync(fake, GitLabSeed.Settings(fake.Server), refuse: _ => true);
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(0, source.Counters.FilesKnown, "it found nothing, as a walk does whose root does not list");
        Assert.AreEqual(EnumerationState.Unknown, source.Counters.State);
    }

    [TestMethod]
    public async Task TheCountShowsEachFolderItGoesThrough()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"));
        await using var _s = source;
        var watcher = new RecordingFolderWatcher();
        source.Counters.FolderWatcher = watcher;
        await source.CountFilesAsync(CancellationToken.None);
        var lines = watcher.Lines.ToList();
        var shown = string.Join("; ", lines.Take(40));
        foreach (var folder in new[] { "(root)", "docs", "docs/issues", "docs/wiki", "tools", "tools/app", "tools/app/files" })
        {
            CollectionAssert.Contains(lines, $"in {folder}", shown);
            CollectionAssert.Contains(lines, $"done {folder}", shown);
        }

        Assert.AreEqual(lines.Count(l => l.StartsWith("in ", StringComparison.Ordinal)), lines.Count(l => l.StartsWith("done ", StringComparison.Ordinal)), "every folder gone into is done");
        var whole = lines.Single(l => l.StartsWith("listed tools/app/files ", StringComparison.Ordinal));
        Assert.IsTrue(long.Parse(whole.Split(' ')[^1], System.Globalization.CultureInfo.InvariantCulture) > 258, $"the repository read at once, every folder of it: {whole}");
        Assert.AreEqual(0, lines.Count(l => l.StartsWith("in tools/app/files/", StringComparison.Ordinal)), "no row for each of its folders: they cost no request");
        Assert.AreEqual(0, lines.Count(l => l.StartsWith("failed ", StringComparison.Ordinal)), string.Join("; ", lines.Where(l => l.StartsWith("failed ", StringComparison.Ordinal))));
    }

    [TestMethod]
    public async Task TheCountWalksTheTreeAndKeepsWhatItFoundSoFoldersOpenAtOnce()
    {
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"));
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);

        // each repository whole, a hundred entries a request: the app's default branch (264 in three) and each of its branches
        // and tags at a commit of its own (feature/x 265 in three, Feature one in one; main and v1.0 share a commit, as do
        // feature/x and release/2.0, and a commit kept is not asked for again), the docs' one in one; the sizes a hundred at a
        // time, the same (until 6-Nov-2026 the branches and tags were left out, and listed folder by folder when opened)
        Assert.AreEqual(3 + 3 + 1 + 1, fake.Count("repository/tree"), "every repository at every commit, whole, once: " + string.Join("; ", fake.Requests.Where(r => r.Contains("repository/tree", StringComparison.Ordinal))));
        Assert.AreEqual(0, fake.Count("path=many"), "no repository folder listed alone");
        Assert.AreEqual(3 + 3 + 1 + 1, fake.Count("POST /api/graphql"));
        Assert.IsTrue(fake.Count("/notes") > 0, "the issues' and merge requests' notes: their folders are walked");
        Assert.IsTrue(fake.Count("/jobs") > 0, "the pipelines' jobs too");

        // docs: README.md and the wiki's five pages; app: 258 files on main (and its release's), as many again on each branch and tag
        Assert.IsTrue(source.Counters.FilesKnown >= 1 + 5 + 258 * 4, $"{source.Counters.FilesKnown:N0} files");
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State, "nothing left out: the count is whole");

        // every folder the walk went into answers from what it kept
        var asked = fake.Requests.Count;
        Assert.AreEqual(250, (await ListAsync(source, "tools/app/files/many")).Count);
        Assert.AreEqual("strings.c", (await ListAsync(source, "tools/app/files/src/util")).Single().Name);
        Assert.AreEqual(GitLabSeed.Large.Length, (await source.StatAsync("tools/app/files/e2e/large.bin", CancellationToken.None))!.Length, "the LFS object's size");
        CollectionAssert.AreEquivalent(new[] { "home.md", "guides", "notes.asciidoc", "Ünïcödé-résumé.md" }, (await ListAsync(source, "docs/wiki")).Select(e => e.Name).ToArray());
        Assert.AreEqual(4, (await ListAsync(source, "docs/issues")).Count);
        CollectionAssert.AreEqual(new[] { "#1.md", "attachments" }, (await ListAsync(source, "docs/issues/#1 Install fails on Debian")).Select(e => e.Name).ToArray());
        Assert.AreEqual(asked, fake.Requests.Count, "nothing asked");

        // a tag's repository too, walked with the rest (until 6-Nov-2026 left out, and listed when opened)
        Assert.IsTrue((await ListAsync(source, "tools/app/tags/release/2.0")).Count > 0);
        Assert.IsTrue((await ListAsync(source, "tools/app/branches/Feature")).Count > 0);
        Assert.AreEqual(asked, fake.Requests.Count, "nothing asked for a branch's or a tag's folder either");
    }

    [TestMethod]
    public async Task ACountOfAProjectOfManyBranchesAndTagsAsksTheStampOfFewOfThemNotOfEveryOtherAtEachOne()
    {
        // As the walk lists a branch's or a tag's folder it looks for another folder of the project kept at the same
        // commit, to copy from. It asked the stamp held of every other one to find it, at each: for 150 branches and 150
        // tags, each at a commit of its own, 300 stamps some 300 times over (the review of 21-Nov-2026, N21)
        const int Each = 150;
        var fake = GitLabSeed.Lab();
        var project = fake.AddProject(fake.AddGroup("many", "Many", null, fake.UserNamed("tester")), "refs", "Refs");
        project.Commit("main", new Dictionary<string, byte[]> { ["README.md"] = GitLabSeed.Bytes("# Refs\n") });
        for (var i = 0; i < Each; i++)
        {
            project.Commit($"branch-{i:000}", new Dictionary<string, byte[]> { ["a.txt"] = GitLabSeed.Bytes($"branch {i}\n") });
            project.Tags[$"tag-{i:000}"] = project.Commit("scratch", new Dictionary<string, byte[]> { ["a.txt"] = GitLabSeed.Bytes($"tag {i}\n") });
        }

        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/many/refs"));
        await using var _s = source;
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);
        var roots = 1 + project.Branches.Count + project.Tags.Count;
        Console.WriteLine($"{roots} roots (files, {project.Branches.Count} branches, {project.Tags.Count} tags): {source.RootStampsRead:N0} stamps read to find one kept at the same commit");
        Assert.IsTrue(source.RootStampsRead <= 4 * roots, $"{source.RootStampsRead:N0} stamps read for {roots} roots");

        // and what shares a commit is read once still: files and main, scratch and the last tag
        Assert.AreEqual(2 * Each + 1, fake.Count("repository/tree"), "each commit read whole, once");
        Assert.AreEqual(roots, source.RootsNoted);
    }

    [TestMethod]
    public async Task TheRootsNotedStartAgainPastANumberAndTheCountIsWholeAllTheSame()
    {
        // as many as the branches and tags of every project a walk has come to were noted for the run, a path and a
        // commit each (the review of 21-Nov-2026, P6)
        const int Each = 60;
        var fake = GitLabSeed.Lab();
        var project = fake.AddProject(fake.AddGroup("many", "Many", null, fake.UserNamed("tester")), "refs", "Refs");
        project.Commit("main", new Dictionary<string, byte[]> { ["README.md"] = GitLabSeed.Bytes("# Refs\n") });
        for (var i = 0; i < Each; i++)
        {
            project.Commit($"branch-{i:000}", new Dictionary<string, byte[]> { ["a.txt"] = GitLabSeed.Bytes($"branch {i}\n") });
            project.Tags[$"tag-{i:000}"] = project.Commit("scratch", new Dictionary<string, byte[]> { ["a.txt"] = GitLabSeed.Bytes($"tag {i}\n") });
        }

        var (source, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/many/refs"));
        await using var _s = source;
        source.MostRootsNoted = 25;
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);
        Assert.IsTrue(source.RootsNoted <= 25, $"{source.RootsNoted} roots noted");

        // every ref's file is there to be read, noted or not
        Assert.AreEqual(1, (await ListAsync(source, "branches/branch-059")).Count(e => e.Name == "a.txt"));
        Assert.AreEqual(1, (await ListAsync(source, "tags/tag-000")).Count(e => e.Name == "a.txt"));

        // and the count is what it is with every root noted
        var (whole, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/many/refs"));
        await using var _w = whole;
        await whole.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(1 + project.Branches.Count + project.Tags.Count, whole.RootsNoted);
        Assert.AreEqual(whole.Counters.FilesKnown, source.Counters.FilesKnown);
        Assert.IsTrue(source.Counters.FilesKnown >= 2 * Each, $"{source.Counters.FilesKnown} files");
    }

    [TestMethod]
    public async Task AProjectWhoseActivityHoldsIsKeptAcrossARestartAndAChangedOneListedAgain()
    {
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (first, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"), context);
        await first.CountFilesAsync(CancellationToken.None);
        var notes = fake.Count("/notes");
        Assert.IsTrue(notes > 0);
        var docs = fake.ProjectAt("anyfs/docs");
        StringAssert.StartsWith(first.Listings.StampHeld("docs"), $"{docs.LastActivity.UtcTicks}|", "kept by its activity and head");
        await first.DisposeAsync();

        // the next run: every project's activity and head hold, so nothing in them is asked again
        fake.Requests.Clear();
        var (second, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"), context);
        await second.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(0, fake.Count("/notes"), "no issue or merge request read again");
        foreach (var feature in new[] { "/wikis?", "/pipelines", "/releases", "/repository/branches?", "/repository/tags" })
        {
            Assert.AreEqual(0, fake.Count($"/projects/{docs.Id}{feature}"), $"nor {feature}: what was left out below a folder kept is remembered");
        }

        Assert.AreEqual(4, (await ListAsync(second, "docs/issues")).Count, "answered from what was kept");
        await second.DisposeAsync();
        fake.Requests.Clear();

        // an issue raised in docs, and its activity moved: its issues are listed again, the new one's notes read, the rest kept
        docs.IssueList.Add(new FakeGitLab.Ticket(5, "A new question", "Asked today.", fake.AddUser("asker", "Ask Er"), docs.LastActivity.AddDays(1)));
        docs.LastActivity = docs.LastActivity.AddDays(1);
        var (third, _) = await StartAsync(fake, GitLabSeed.Settings(fake.Server + "/anyfs"), context);
        await using var _t = third;
        await third.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(1, fake.Count("/notes"), "the new issue's notes alone");
        Assert.AreEqual(5, (await ListAsync(third, "docs/issues")).Count);
    }

    [TestMethod]
    public async Task AKeptListingAnswersAtOnceAndIsListedAfreshByAWalkAndNotBefore()
    {
        var fake = GitLabSeed.Lab();
        var settings = GitLabSeed.Settings(fake.Server + "/anyfs/docs");
        settings.RefreshSeconds = 1;
        var (source, _) = await StartAsync(fake, settings);
        await using var _s = source;
        async Task<string[]> FilesAsync() => (await ListAsync(source, "files")).Select(e => e.Name).Order(StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(new[] { "README.md" }, await FilesAsync());
        fake.ProjectAt("anyfs/docs").Commit("main", new Dictionary<string, byte[]> { ["README.md"] = GitLabSeed.Bytes("# Docs\n"), ["new.md"] = GitLabSeed.Bytes("new\n") });

        // older than any interval: answered at once from what was kept, with nothing asked
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        var asked = fake.Requests.Count;
        CollectionAssert.AreEqual(new[] { "README.md" }, await FilesAsync(), "what was kept");
        await Task.Delay(100);
        Assert.AreEqual(asked, fake.Requests.Count, "nothing asked");

        // what a walk does for each folder
        await source.Listings.RefreshAsync("files", CancellationToken.None);
        CollectionAssert.Contains(await FilesAsync(), "new.md");
    }

    [TestMethod]
    public async Task TheTestButtonSaysWhoAndWhat()
    {
        var fake = GitLabSeed.Lab();
        var result = await GitLabPlugin.TestAsync(GitLabSeed.Settings(App(fake)), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "as Test Er (tester) with an access token");
        StringAssert.Contains(result.Message, "the default branch main");
        var server = await GitLabPlugin.TestAsync(GitLabSeed.Settings(fake.Server), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        StringAssert.Contains(server.Message, "every group and project you can see (5 projects)");
        var refused = await GitLabPlugin.TestAsync(GitLabSeed.Settings(App(fake), "glpat-wrong"), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        Assert.IsFalse(refused.Success);
    }

    [TestMethod]
    public async Task TheTestButtonCountsWhatTheServerShows()
    {
        var fake = GitLabSeed.WithOpenProjects(GitLabSeed.Lab());
        async Task<string> Says(bool every)
        {
            var settings = GitLabSeed.Settings(fake.Server);
            settings.EveryProject = every;
            return (await GitLabPlugin.TestAsync(settings, new Progress<string>(), fake.StandIn(), CancellationToken.None)).Message;
        }

        StringAssert.Contains(await Says(true), "every group and project you can see (18 projects)");
        StringAssert.Contains(await Says(false), "the groups and projects you are a member of (8 projects)");

        // past 10,000 GitLab no longer says how many
        fake.TotalsUpTo = 16;
        StringAssert.Contains(await Says(true), "(over 10,000 projects)");
    }
}

/// <summary>A project's and a group's wiki (spec 7.8), with an access token: GitLab serves the attachments to no token.</summary>
[TestClass]
public class GitLabWikiTests
{
    private static async Task<GitLabSource> StartAsync(FakeGitLab fake, string path, Action<GitLabSettings>? change = null)
    {
        var settings = GitLabSeed.Settings(fake.Server + path);
        change?.Invoke(settings);
        var source = new GitLabSource(settings, fake.StandIn());
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        return source;
    }

    private static async Task<string[]> NamesAsync(ISource source, string path)
    {
        var names = new List<string>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            names.Add(e.Name);
        }

        return names.ToArray();
    }

    private static async Task<string> TextAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        return Encoding.UTF8.GetString(buffer);
    }

    [TestMethod]
    public async Task PagesAreFilesOfTheirMarkupNestedByTheirSlugs()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake, "/anyfs/docs");
        CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "wiki", "issues", "merge requests" }, await NamesAsync(source, ""));
        CollectionAssert.AreEqual(new[] { "guides", "home.md", "notes.asciidoc", "Ünïcödé-résumé.md" }, await NamesAsync(source, "wiki"), "no attachments folder with a token");
        CollectionAssert.AreEqual(new[] { "install.md", "install" }, await NamesAsync(source, "wiki/guides"), "a page beside the folder of the pages under it");
        CollectionAssert.AreEqual(new[] { "linux.md" }, await NamesAsync(source, "wiki/guides/install"));
    }

    [TestMethod]
    public async Task APageStartsWithItsAddressAndItsTitleUnlessItHasOne()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake, "/anyfs/docs");
        Assert.AreEqual($"{fake.Server}/anyfs/docs/-/wikis/guides/install\n\n# install\n\nDownload the build for your system.\n", await TextAsync(source, "wiki/guides/install.md"));
        var home = await TextAsync(source, "wiki/home.md");
        Assert.IsTrue(home.StartsWith($"{fake.Server}/anyfs/docs/-/wikis/home\n\n# Welcome\n", StringComparison.Ordinal), home);
        Assert.AreEqual($"// {fake.Server}/anyfs/docs/-/wikis/notes\n= Notes\n\nSome *bold* text, in AsciiDoc.\n", await TextAsync(source, "wiki/notes.asciidoc"));
        StringAssert.Contains(await TextAsync(source, "wiki/Ünïcödé-résumé.md"), "# Ünïcödé résumé");
    }

    [TestMethod]
    public async Task WithATokenTheEmbeddedFilesLinksPointAtGitLab()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake, "/anyfs/docs");
        StringAssert.Contains(await TextAsync(source, "wiki/home.md"), $"![A diagram]({fake.Server}/anyfs/docs/-/wikis/uploads/{GitLabSeed.DiagramHash}/diagram.png)");
        StringAssert.Contains(await TextAsync(source, "wiki/guides/install/linux.md"), $"({fake.Server}/anyfs/docs/-/wikis/uploads/{GitLabSeed.ShotHash}/shot%201.png)");
    }

    /// <summary>Every file under a folder with its length, each folder listed as a client lists it.</summary>
    private static async Task<List<(string Path, long Length)>> FilesAsync(ISource source, string folder)
    {
        var files = new List<(string Path, long Length)>();
        var pending = new Stack<string>([folder]);
        while (pending.TryPop(out var at))
        {
            await foreach (var e in source.ListAsync(at, CancellationToken.None))
            {
                if (e.IsDirectory)
                {
                    pending.Push(VfsPath.Join(at, e.Name));
                }
                else
                {
                    files.Add((VfsPath.Join(at, e.Name), e.Length));
                }
            }
        }

        return files;
    }

    [TestMethod]
    public async Task APagesOpenMakesItsOwnTextAndNoOther()
    {
        // to find a page's file each folder of the wiki on the way to it was listed, and a listing makes every page's
        // text for its length: a search that opened every page of a wiki of N pages in one folder made N texts N times
        // (the open items of 28-Nov-2026, row 26)
        var fake = GitLabSeed.Lab();
        var docs = fake.ProjectAt("anyfs/docs");

        // names that are not their slugs: twins in case (pages, and folders), names Windows refuses, one that is escaped
        foreach (var slug in new[] { "Twin", "twin", "CON", "a:b", "a_b", "guides/Install", "guides/install/windows", "guides/a%20b", "Guides/other", "deep/er/est/page" })
        {
            docs.WikiPages.Add(new FakeGitLab.WikiPage(slug, slug, "markdown", $"The page {slug}.\n"));
        }

        await using var source = await StartAsync(fake, "/anyfs/docs");
        var files = await FilesAsync(source, "wiki");
        Assert.AreEqual(docs.WikiPages.Count, files.Count);
        Assert.AreEqual(docs.WikiPages.Count, source.WikiTextsMade, "each page's text once, for its length in its folder's listing");

        var made = source.WikiTextsMade;
        var listed = source.ListingsToFind;
        var addresses = new List<string>();
        foreach (var (path, length) in files)
        {
            var text = await TextAsync(source, path);
            Assert.AreEqual(length, Encoding.UTF8.GetByteCount(text), path);
            addresses.Add(text.Split('\n')[0]);
        }

        Assert.AreEqual(made + files.Count, source.WikiTextsMade, "an open makes its own page's text, and no other's");
        Assert.AreEqual(listed, source.ListingsToFind, "and lists no folder of the wiki to find it in");
        CollectionAssert.AreEquivalent(
            docs.WikiPages.Select(p => (p.Format == "asciidoc" ? "// " : "") + new Uri($"{fake.Server}/anyfs/docs/-/wikis/{p.Slug}").AbsoluteUri).ToList(), addresses,
            "every page, each by the name its folder lists it with");

        // in either case, the one that has the name; its twin by the number it was given
        StringAssert.StartsWith(await TextAsync(source, "WIKI/TWIN.MD"), $"{fake.Server}/anyfs/docs/-/wikis/Twin\n");
        StringAssert.StartsWith(await TextAsync(source, "wiki/twin (2).md"), $"{fake.Server}/anyfs/docs/-/wikis/twin\n");
        StringAssert.StartsWith(await TextAsync(source, "wiki/guides (2)/install (2).md"), $"{fake.Server}/anyfs/docs/-/wikis/guides/install\n");
        StringAssert.StartsWith(await TextAsync(source, "wiki/guides (2)/install/linux.md"), $"{fake.Server}/anyfs/docs/-/wikis/guides/install/linux\n");
        StringAssert.StartsWith(await TextAsync(source, "wiki/_CON.md"), $"{fake.Server}/anyfs/docs/-/wikis/CON\n");
        StringAssert.StartsWith(await TextAsync(source, "wiki/a_b (2).md"), $"{fake.Server}/anyfs/docs/-/wikis/a:b\n");
        StringAssert.StartsWith(await TextAsync(source, "wiki/guides (2)/a b.md"), $"{fake.Server}/anyfs/docs/-/wikis/guides/a%20b\n");

        // what is no page's name finds nothing, and a folder is no file
        foreach (var none in new[] { "wiki/nothing.md", "wiki/home", "wiki/twin (3).md", "wiki/CON.md", "wiki/guides (2)/nothing/linux.md", "wiki/home.md/x", "wiki/attachments" })
        {
            var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync(none, VfsOpenMode.Read, CancellationToken.None), none);
            Assert.IsTrue(ex.Error is VfsError.NotFound or VfsError.NotADirectory, $"{none}: {ex.Error}");
        }

        var folder = await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync("wiki/guides (2)/install", VfsOpenMode.Read, CancellationToken.None));
        Assert.AreEqual(VfsError.IsADirectory, folder.Error);
    }

    [TestMethod]
    public async Task AWikisFoldersAreMadeOnceForEachReadOfIt()
    {
        // what a folder of a wiki shows was worked out from every page of the wiki, at each listing of one and at each
        // folder on the way to a page that was opened: to open each of N pages once, N pages gone through N times, and
        // three times that where they are three folders down (the open items of 28-Nov-2026, row 26)
        var fake = GitLabSeed.Lab();
        var docs = fake.ProjectAt("anyfs/docs");

        // nothing read again for the time that has passed, however slowly this runs
        await using var source = await StartAsync(fake, "/anyfs/docs", s => s.RefreshSeconds = 3600);
        var files = await FilesAsync(source, "wiki");
        Assert.AreEqual(docs.WikiPages.Count, files.Count);
        Assert.AreEqual(docs.WikiPages.Count, source.WikiPagesLookedAt, "the wiki's pages gone through once, for every folder of it");
        foreach (var (path, _) in files)
        {
            _ = await TextAsync(source, path);
        }

        _ = await NamesAsync(source, "wiki/guides/install");
        Assert.AreEqual(docs.WikiPages.Count, source.WikiPagesLookedAt, "and not again for an open, or a listing");

        // a wiki read again is gone through again: what an open finds is as fresh as the wiki the source holds, as before
        var install = docs.WikiPages.FindIndex(p => p.Slug == "guides/install");
        docs.WikiPages[install] = docs.WikiPages[install] with { Content = "Build it yourself.\n" };
        docs.WikiPages.Add(new FakeGitLab.WikiPage("guides/install/mac", "mac", "markdown", "On a Mac.\n"));
        StringAssert.Contains(await TextAsync(source, "wiki/guides/install.md"), "Download the build", "the wiki as it was read, until it is read again");
        source.Cache.Forget($"wiki:p{docs.Id}");
        StringAssert.Contains(await TextAsync(source, "wiki/guides/install.md"), "Build it yourself.");
        StringAssert.Contains(await TextAsync(source, "wiki/guides/install/mac.md"), "On a Mac.");
        Assert.AreEqual((2 * docs.WikiPages.Count) - 1, source.WikiPagesLookedAt, "once more, for the one more read");
    }

    [TestMethod]
    public async Task AGroupsWikiShowsWhereTheServerHasGroupWikis()
    {
        var fake = GitLabSeed.Lab();
        await using (var free = await StartAsync(fake, "/anyfs"))
        {
            CollectionAssert.AreEqual(new[] { "tools", "docs" }, await NamesAsync(free, ""), "a Free server has no group wikis");
        }

        fake.Premium = true;
        await using var premium = await StartAsync(fake, "/anyfs");
        CollectionAssert.AreEqual(new[] { "wiki", "tools", "docs" }, await NamesAsync(premium, ""));
        Assert.AreEqual($"{fake.Server}/groups/anyfs/-/wikis/handbook\n\n# Handbook\n\nThe group's own wiki.\n", await TextAsync(premium, "wiki/handbook.md"));
    }

    [TestMethod]
    public async Task AProjectWithoutPagesOrWithTheSettingOffShowsNoWiki()
    {
        var fake = GitLabSeed.Lab();
        await using (var app = await StartAsync(fake, "/anyfs/tools/app"))
        {
            CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "issues", "merge requests", "pipelines", "releases" }, await NamesAsync(app, ""), "a wiki with no pages");
        }

        await using var off = await StartAsync(fake, "/anyfs/docs", s => s.Wiki = false);
        CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "issues", "merge requests" }, await NamesAsync(off, ""));
    }
}

/// <summary>A project's issues and merge requests (spec 7.8): a folder each, Markdown, comments, a patch, the attached files.</summary>
[TestClass]
public class GitLabTicketTests
{
    private static async Task<GitLabSource> StartAsync(FakeGitLab fake, Action<GitLabSettings>? change = null)
    {
        var settings = GitLabSeed.Settings(fake.Server + "/anyfs/docs");
        change?.Invoke(settings);
        var source = new GitLabSource(settings, fake.StandIn());
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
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

    private static async Task<byte[]> ReadAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        return buffer;
    }

    /// <summary>An issue's own file in its folder, named by the number the folder's name starts with: <c>#12.md</c>.</summary>
    private static string OwnFile(string ticketFolder) => ticketFolder[..ticketFolder.IndexOf(' ', StringComparison.Ordinal)] + ".md";

    [TestMethod]
    public async Task AnIssueRetitledSinceItsFolderWasListedStillOpensByItsNumber()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake, s => s.RefreshSeconds = 1);
        CollectionAssert.Contains((await ListAsync(source, "issues")).Select(e => e.Name).ToList(), "#1 Install fails on Debian");

        // a listing kept until the next walk gives the old title; what the client was shown opens
        var issue = fake.ProjectAt("anyfs/docs").IssueList[0];
        issue.Title = "A new title";
        issue.Updated = DateTimeOffset.UtcNow;
        await Task.Delay(TimeSpan.FromSeconds(1.2));
        CollectionAssert.Contains((await ListAsync(source, "issues")).Select(e => e.Name).ToList(), "#1 Install fails on Debian");
        StringAssert.StartsWith(System.Text.Encoding.UTF8.GetString(await ReadAsync(source, First + "/#1.md")), "# #1 A new title");
        await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync("issues/#99 Nothing/#99.md", VfsOpenMode.Read, CancellationToken.None));
    }

    [TestMethod]
    public async Task AWalkOfASourceOfOneProjectSeesWhatMovesNoBranch()
    {
        // the root of a source of one project is the project as it was read at the start, and nothing lists it again:
        // the walks took its last activity from that, so a comment, a new issue or a pipeline, which move no branch,
        // changed no stamp, and only the day's whole walk listed them
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake, s => s.RefreshSeconds = 1);
        await source.WalkAsync(new SourceCounters(), full: true, CancellationToken.None);
        var before = (await ListAsync(source, First)).Single(e => e.Name == "#1.md").Length;

        var docs = fake.ProjectAt("anyfs/docs");
        var now = DateTimeOffset.UtcNow;
        docs.IssueList[0].Notes.Add(new FakeGitLab.Note("One more comment.", fake.UserNamed("tester"), now));
        docs.IssueList[0].Updated = now;
        docs.LastActivity = now;
        await Task.Delay(TimeSpan.FromSeconds(1.2));

        await source.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        Assert.IsTrue((await ListAsync(source, First)).Single(e => e.Name == "#1.md").Length > before, "the walk listed the issue again, with its new comment");
    }

    [TestMethod]
    public async Task AnIssuesFileOpensWithoutTheProjectsOtherIssuesNamedAgain()
    {
        // to find one issue's folder the project's issues were all named again and a folder made for each, at every open:
        // a search that read every issue's file of a project of N issues named N issues N times (the review of
        // 21-Nov-2026, P5)
        var fake = GitLabSeed.Lab();
        var docs = fake.ProjectAt("anyfs/docs");
        var tester = fake.UserNamed("tester");
        var titles = new[] { "", "   ", "CON", "ends with a dot.", "a/b:c*?", new string('x', 200), "two\nlines", "Twin", "twin", "#7 not its number", "ünïcödé ✓" };
        foreach (var title in titles)
        {
            docs.IssueList.Add(new FakeGitLab.Ticket(docs.IssueList.Count + 1, title, "Text.", tester, GitLabSeed.Opened.AddDays(docs.IssueList.Count)));
        }

        await using var source = await StartAsync(fake);
        var names = (await ListAsync(source, "issues")).Select(e => e.Name).ToList();
        Assert.AreEqual(docs.IssueList.Count, names.Count);
        _ = await ReadAsync(source, $"issues/{names[0]}/{OwnFile(names[0])}");

        var before = source.ListingsToFind;
        foreach (var name in names)
        {
            // found by the name its folder was listed with, and the same one
            var found = (TicketFolder)await source.ResolveAsync($"issues/{name}", CancellationToken.None);
            Assert.AreEqual(name, found.Name);
            Assert.AreEqual(GitLabNames.Issue(found.Ticket.Iid, found.Ticket.Title), name);
        }

        Assert.AreEqual(before, source.ListingsToFind, "an issue's folder is found by its number, nothing listed");
        foreach (var name in names)
        {
            StringAssert.StartsWith(System.Text.Encoding.UTF8.GetString(await ReadAsync(source, $"issues/{name}/{OwnFile(name)}")), "# #");
        }

        Assert.AreEqual(before + names.Count, source.ListingsToFind, "each file's open lists its own issue's folder, and no other");

        // what is no issue's name finds nothing, as before
        foreach (var none in new[] { "#99 Nothing", "#1", "#1x Install", "1 Install fails on Debian", "!1 Docs_ say more", "# 1", "#-1 x", "#" })
        {
            var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => source.ResolveAsync($"issues/{none}", CancellationToken.None), none);
            Assert.AreEqual(VfsError.NotFound, ex.Error, none);
        }

        Assert.IsInstanceOfType<TicketFolder>(await source.ResolveAsync("merge requests/!1 a title it never had", CancellationToken.None));
        Assert.IsInstanceOfType<TicketFolder>(await source.ResolveAsync("ISSUES/#1 INSTALL FAILS ON DEBIAN", CancellationToken.None));
    }

    private const string First = "issues/#1 Install fails on Debian";

    [TestMethod]
    public async Task IssuesAndMergeRequestsAreFoldersByNumberAndTitle()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake);
        CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "wiki", "issues", "merge requests" }, (await ListAsync(source, "")).Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "#1 Install fails on Debian", "#2 An old question", "#3 Ünïcödé — résumé ✓ 日本語", "#4 Paths_ a_b _ c _ _ _q_ _x_ _p_" },
            (await ListAsync(source, "issues")).Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "!1 Docs_ say more" }, (await ListAsync(source, "merge requests")).Select(e => e.Name).ToArray());
        var issue = (await ListAsync(source, "issues")).First();
        Assert.AreEqual(GitLabSeed.Opened.AddHours(2), issue.Modified);
        Assert.AreEqual(GitLabSeed.Opened, issue.Created);
    }

    [TestMethod]
    public async Task AnIssueIsItsMarkdownWithItsCommentsAtTheEndAndItsAttachments()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake);
        CollectionAssert.AreEqual(new[] { "#1.md", "attachments" }, (await ListAsync(source, First)).Select(e => e.Name).ToArray(), "the comments in its own file, as Jira's are: no comments.md");
        var issue = Encoding.UTF8.GetString(await ReadAsync(source, First + "/#1.md"));
        StringAssert.StartsWith(issue, "# #1 Install fails on Debian\n\n**State:** open  \n**Author:** Test Er (@tester)  \n**Assignees:** Test Er (@tester)  \n**Labels:** bug, install  \n**Milestone:** v1  \n");
        StringAssert.Contains(issue, $"**Web:** {fake.Server}/anyfs/docs/-/issues/1");
        StringAssert.Contains(issue, "[steps.txt](attachments/steps.txt)");
        StringAssert.Contains(issue, "![diagram](attachments/diagram.png)");

        // the description, then the comments under their own heading, oldest first, each under its author and time
        StringAssert.EndsWith(issue,
            "The log: [data.bin](attachments/data.bin)\n\n## Comments\n\n"
            + $"### Test Er (@tester), {GitLabDocuments.Date(GitLabSeed.Opened.AddHours(1))}\n\nIt works on Debian 12.\n\n"
            + $"### Test Er (@tester), {GitLabDocuments.Date(GitLabSeed.Opened.AddHours(2))}\n\nFixed in the next build.\n");
        Assert.IsFalse(issue.Contains("assigned to", StringComparison.Ordinal), "GitLab's own notes are left out");
        Assert.AreEqual(Encoding.UTF8.GetByteCount(issue), (await source.StatAsync(First + "/#1.md", CancellationToken.None))!.Length, "the listing's size is the file's, comments and all");
        var attachments = await ListAsync(source, First + "/attachments");
        CollectionAssert.AreEqual(new[] { "steps.txt", "diagram.png", "data.bin" }, attachments.Select(e => e.Name).ToArray());
        Assert.AreEqual(GitLabSeed.Data.Length, attachments.Single(e => e.Name == "data.bin").Length);
        CollectionAssert.AreEqual(GitLabSeed.Data, await ReadAsync(source, First + "/attachments/data.bin"));
        Assert.AreEqual(0, fake.Count("GET /api/v4/projects/" + fake.ProjectAt("anyfs/docs").Id + "/uploads/" + GitLabSeed.StepsSecret), "sizes from HEAD requests");
    }

    [TestMethod]
    public async Task AnAttachmentInObjectStorageIsHadFromThereAndTheTokenStaysWithTheServer()
    {
        // GitLab that does not proxy its object storage sends a request for an upload on to a signed address there: 303 to the
        // HEAD that measures it (as Grape answers a HEAD), 302 to the GET that reads it; the token goes to GitLab alone, and the
        // store, which refuses any sign-in header, answers the signed address. Until 6-Nov-2026 the 303 was an error ("the
        // attachment could not be had: GitLab answered 303 to an attachment", the user's log) and the attachment was left out.
        var fake = GitLabSeed.Lab();
        fake.UploadsInObjectStore = true;
        var log = new LineLogger();
        using var context = new TestSourceContext("gitlab", log);
        var source = new GitLabSource(GitLabSeed.Settings(fake.Server + "/anyfs/docs"), fake.StandIn());
        await source.InitialiseAsync(context, CancellationToken.None);
        await using var _s = source;
        var attachments = await ListAsync(source, First + "/attachments");
        CollectionAssert.AreEqual(new[] { "steps.txt", "diagram.png", "data.bin" }, attachments.Select(e => e.Name).ToArray());
        Assert.AreEqual(GitLabSeed.Data.Length, attachments.Single(e => e.Name == "data.bin").Length, "measured where the store keeps it");
        CollectionAssert.AreEqual(GitLabSeed.Data, await ReadAsync(source, First + "/attachments/data.bin"));

        var store = fake.ObjectStoreRequests.ToList();
        Assert.IsTrue(store.Count >= 4, "the three measured and the one read: " + string.Join("; ", store));
        Assert.IsTrue(store.All(r => r.StartsWith("GET ", StringComparison.Ordinal)), "a HEAD sent on by a 303 goes as a GET, as the status says: " + string.Join("; ", store));
        Assert.IsFalse(log.Lines.Any(l => l.Contains("could not be had", StringComparison.Ordinal) || l.Contains("303", StringComparison.Ordinal)), log.ToString());
    }

    [TestMethod]
    public async Task AClosedIssueSaysSoAndAnIssueWithoutCommentsEndsWithItsDescription()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake);
        var issue = Encoding.UTF8.GetString(await ReadAsync(source, "issues/#2 An old question/#2.md"));
        StringAssert.Contains(issue, "**State:** closed ");
        StringAssert.EndsWith(issue, "\n---\n\nAnswered long ago.\n", "no comments, no section for them, as Jira's");
        CollectionAssert.AreEqual(new[] { "#2.md" }, (await ListAsync(source, "issues/#2 An old question")).Select(e => e.Name).ToArray(), "no attachments, no folder");
    }

    [TestMethod]
    public async Task AMergeRequestIsItsMarkdownWithItsCommentsAndItsChangesAsAPatch()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake);
        const string mr = "merge requests/!1 Docs_ say more";
        CollectionAssert.AreEqual(new[] { "!1.md", "changes.diff" }, (await ListAsync(source, mr)).Select(e => e.Name).ToArray());
        var request = Encoding.UTF8.GetString(await ReadAsync(source, mr + "/!1.md"));
        StringAssert.Contains(request, "**Branches:** feature/docs into main");
        StringAssert.EndsWith(request, $"Adds a page and changes the README.\n\n## Comments\n\n### Test Er (@tester), {GitLabDocuments.Date(GitLabSeed.Opened.AddDays(1).AddHours(1))}\n\nLooks good to me.\n");
        var patch = Encoding.UTF8.GetString(await ReadAsync(source, mr + "/changes.diff"));
        StringAssert.StartsWith(patch, "diff --git a/docs/more.md b/docs/more.md\nnew file mode 100644\n--- /dev/null\n+++ b/docs/more.md\n@@ -0,0 +1,3 @@\n+# More\n");
        StringAssert.Contains(patch, "diff --git a/README.md b/README.md\n--- a/README.md\n+++ b/README.md\n@@ -1 +1,3 @@\n");
        StringAssert.Contains(patch, "diff --git a/logo.png b/logo.png\n# GitLab does not show this file's changes");
    }

    [TestMethod]
    public async Task OpenOnlyLeavesTheClosedOut()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake, s => s.OpenOnly = true);
        CollectionAssert.AreEqual(new[] { "#1 Install fails on Debian", "#3 Ünïcödé — résumé ✓ 日本語", "#4 Paths_ a_b _ c _ _ _q_ _x_ _p_" },
            (await ListAsync(source, "issues")).Select(e => e.Name).ToArray());
    }

    [TestMethod]
    public async Task OnlyWhatChangedIsAskedForAgain()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake, s => s.RefreshSeconds = 0);
        Assert.AreEqual(4, (await ListAsync(source, "issues")).Count);
        var docs = fake.ProjectAt("anyfs/docs");
        docs.IssueList.Add(new FakeGitLab.Ticket(5, "A new one", "Just made.", docs.IssueList[0].Author, DateTimeOffset.UtcNow));
        docs.IssueList[2].Title = "Renamed";
        docs.IssueList[2].Updated = DateTimeOffset.UtcNow;
        var names = (await ListAsync(source, "issues")).Select(e => e.Name).ToArray();
        CollectionAssert.AreEqual(new[] { "#1 Install fails on Debian", "#2 An old question", "#3 Renamed", "#4 Paths_ a_b _ c _ _ _q_ _x_ _p_", "#5 A new one" }, names);
        Assert.IsTrue(fake.Requests.Count(r => r.Contains("/issues?", StringComparison.Ordinal) && r.Contains("updated_after=", StringComparison.Ordinal)) >= 1, "the second listing asked only for the changed");
    }

    [TestMethod]
    public async Task TicketsAreListedWithoutTheirTextAndReadWholeAsTheyAreComeTo()
    {
        // Every project's issues and merge requests, each with its description, were held in a map of their own for the
        // run, so that each could be asked again for what had changed, and held again by every folder that had listed
        // them: memory that grew with the server (the review of 21-Nov-2026, P6). A list is among the source's answers
        // now, without the descriptions, and the tickets whole by themselves, all within what the answers may weigh
        const long MayWeigh = 400 * 1024;
        var fake = new FakeGitLab();
        var tester = fake.AddUser("tester", "Test Er", GitLabSeed.Token);
        var group = fake.AddGroup("trio", "Trio", null, tester);
        var text = new string('d', 1000);
        var projects = new[] { ("a", 200), ("b", 200), ("few", 5) }.Select(p =>
        {
            var project = fake.AddProject(group, p.Item1, p.Item1.ToUpperInvariant());
            project.Commit("main", new Dictionary<string, byte[]> { ["README.md"] = GitLabSeed.Bytes("# " + p.Item1 + "\n") });
            for (var i = 1; i <= p.Item2; i++)
            {
                project.IssueList.Add(new FakeGitLab.Ticket(i, $"Issue {i} of {p.Item1}", text, tester, GitLabSeed.Opened.AddMinutes(i)));
            }

            return project;
        }).ToList();
        var settings = GitLabSeed.Settings(fake.Server + "/trio");
        settings.RefreshSeconds = 0;

        // room for the lists and for some of the issues' text: 200 issues with theirs weigh half a megabyte
        var source = new GitLabSource(settings, fake.StandIn() with { AnswersKept = MayWeigh });
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        await using var _ = source;
        int Listed(FakeGitLab.Project project, bool changedOnly) => fake.Requests.Count(r => r.Contains($"/projects/{project.Id}/issues?", StringComparison.Ordinal) && !r.Contains("iids", StringComparison.Ordinal) && r.Contains("updated_after=", StringComparison.Ordinal) == changedOnly);
        int Together(FakeGitLab.Project project) => fake.Requests.Count(r => r.Contains($"/projects/{project.Id}/issues?", StringComparison.Ordinal) && r.Contains("iids", StringComparison.Ordinal));
        int Alone(FakeGitLab.Project project) => fake.Requests.Count(r => r.Contains($"/projects/{project.Id}/issues/", StringComparison.Ordinal) && !r.Contains("/notes", StringComparison.Ordinal));
        async Task<string> IssueAsync(string project, int number)
        {
            await using var file = await source.OpenAsync($"{project}/issues/#{number} Issue {number} of {project}/#{number}.md", VfsOpenMode.Read, CancellationToken.None);
            var bytes = new byte[file.Length];
            await file.ReadFullyAsync(0, bytes, CancellationToken.None);
            return Encoding.UTF8.GetString(bytes);
        }

        // a long list: read whole, then for what changed since; none of its issues' text is kept for having been listed
        Assert.AreEqual(200, (await ListAsync(source, "a/issues")).Count);
        var whole = Listed(projects[0], changedOnly: false);
        Assert.IsTrue(whole > 0);
        Assert.IsTrue(source.Cache.Bytes < 150 * 1024, $"{source.Cache.Bytes:N0} B kept of a list of 200");
        Assert.AreEqual(200, (await ListAsync(source, "a/issues")).Count);
        Assert.AreEqual((whole, 1), (Listed(projects[0], changedOnly: false), Listed(projects[0], changedOnly: true)), "asked again, for what changed since alone");

        // one issue opened by someone: asked for by itself, once
        StringAssert.Contains(await IssueAsync("a", 7), text);
        StringAssert.Contains(await IssueAsync("a", 7), text);
        Assert.AreEqual((1, 0), (Alone(projects[0]), Together(projects[0])));

        // a client going straight through them: the first by itself, and the fifty its neighbours are among in one request
        for (var number = 51; number <= 150; number++)
        {
            Assert.AreEqual(1, (await ListAsync(source, $"a/issues/#{number} Issue {number} of a")).Count(e => e.Name == $"#{number}.md"));
        }

        Assert.AreEqual((2, 2), (Alone(projects[0]), Together(projects[0])), "numbers 51 to 100 and 101 to 150, a request each, after the one that was the first");
        StringAssert.Contains(await IssueAsync("a", 150), text);
        Assert.AreEqual((2, 2), (Alone(projects[0]), Together(projects[0])), "and kept, for the open that follows the listing");

        // more of them than may be kept: what was longest unasked for makes room
        for (var number = 1; number <= 200; number++)
        {
            await ListAsync(source, $"b/issues/#{number} Issue {number} of b");
            Assert.IsTrue(source.Cache.Bytes <= MayWeigh, $"{source.Cache.Bytes:N0} B kept at number {number}");
        }

        Assert.IsTrue(Together(projects[1]) is >= 4 and <= 5, $"{Together(projects[1])} requests for 200 issues, fifty at a time");
        Assert.IsTrue(Alone(projects[1]) <= 2, $"{Alone(projects[1])} asked for alone");

        // a short list came in one request, and its few are kept whole as they came: nothing more is asked for them
        Assert.AreEqual(5, (await ListAsync(source, "few/issues")).Count);
        StringAssert.Contains(await IssueAsync("few", 3), text);
        Assert.AreEqual((0, 0), (Alone(projects[2]), Together(projects[2])));

        // and the first project's list, let go meanwhile or not, answers as it did
        Assert.AreEqual(200, (await ListAsync(source, "a/issues")).Count);
        Assert.IsTrue(source.Cache.Bytes <= MayWeigh, $"{source.Cache.Bytes:N0} B kept");
    }

    [TestMethod]
    public async Task TheSettingOrAFeatureTurnedOffHidesTheFolders()
    {
        var fake = GitLabSeed.Lab();
        await using (var off = await StartAsync(fake, s => s.IssuesAndMergeRequests = false))
        {
            CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "wiki" }, (await ListAsync(off, "")).Select(e => e.Name).ToArray());
        }

        fake.ProjectAt("anyfs/docs").Issues = false;
        await using var noIssues = await StartAsync(fake);
        CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "wiki", "merge requests" }, (await ListAsync(noIssues, "")).Select(e => e.Name).ToArray());
    }
}

/// <summary>A project's pipelines (jobs, logs, artifacts) and releases (spec 7.8).</summary>
[TestClass]
public class GitLabPipelineTests
{
    private static async Task<GitLabSource> StartAsync(FakeGitLab fake, string path = "/anyfs/tools/app", Action<GitLabSettings>? change = null, TestSourceContext? context = null)
    {
        var settings = GitLabSeed.Settings(fake.Server + path);
        change?.Invoke(settings);
        var source = new GitLabSource(settings, fake.StandIn());
        await source.InitialiseAsync(context ?? new TestSourceContext(), CancellationToken.None);
        return source;
    }

    private static FakeGitLab.Job JobOf(FakeGitLab fake, long id) => fake.ProjectAt("anyfs/tools/app").JobsOf.Values.SelectMany(j => j).Single(j => j.Id == id);

    private static bool LogsKept(TestSourceContext context) => Directory.Exists(Path.Combine(context.CacheDirectory, "logs"));

    private static async Task<List<VfsEntry>> ListAsync(ISource source, string path)
    {
        var entries = new List<VfsEntry>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            entries.Add(e);
        }

        return entries;
    }

    private static async Task<byte[]> ReadAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        return buffer;
    }

    /// <summary>What stands in front of a GitLab that is down: every request answered 502 while it is.</summary>
    private sealed class Gateway(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public bool Down { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Down
                ? Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway) { Content = new StringContent("<html><body>502 Bad Gateway</body></html>", Encoding.UTF8, "text/html"), RequestMessage = request })
                : base.SendAsync(request, cancellationToken);
    }

    /// <summary>A GitLab that fails one kind of call: answered as the test says where the address is one of them.</summary>
    private sealed class Failing(HttpMessageHandler inner, Func<Uri, bool> which, System.Net.HttpStatusCode status) : DelegatingHandler(inner)
    {
        private int _asked;

        public bool On { get; set; } = true;

        public int Asked => Volatile.Read(ref _asked);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!On || !which(request.RequestUri!))
            {
                return base.SendAsync(request, cancellationToken);
            }

            Interlocked.Increment(ref _asked);
            var answer = new HttpResponseMessage(status) { Content = new StringContent("""{"message":"the pipelines of this project cannot be read"}""", Encoding.UTF8, "application/json"), RequestMessage = request };
            if (status == System.Net.HttpStatusCode.TooManyRequests)
            {
                // busy, and no time to wait named: tried at once until the tries are over, then the server's failure
                answer.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            }

            return Task.FromResult(answer);
        }
    }

    private static async Task<(GitLabSource Source, Failing Failing)> StartFailingAsync(FakeGitLab fake, Func<Uri, bool> which,
        System.Net.HttpStatusCode status = System.Net.HttpStatusCode.UnprocessableEntity, TestSourceContext? context = null, bool on = true)
    {
        Failing? failing = null;
        var standIn = fake.StandIn();
        var source = new GitLabSource(GitLabSeed.Settings(fake.Server + "/anyfs/tools/app"), standIn with { Handler = () => failing = new Failing(standIn.Handler(), which, status) { On = on } });
        await source.InitialiseAsync(context ?? new TestSourceContext(), CancellationToken.None);
        return (source, failing!);
    }

    [TestMethod]
    public async Task AFileKeptHereOpenedWhileGitLabIsDownDoesNotTurnTheTileReady()
    {
        // The tile followed the calls made of the source, not the requests made of GitLab: a call that succeeded marked
        // it Ready whether or not anything had been asked. With GitLab down, opening a file already kept here turned the
        // tile Ready (the review of 21-Nov-2026, R8)
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (source, failing) = await StartFailingAsync(fake, _ => true, System.Net.HttpStatusCode.TooManyRequests, context, on: false);
        await using (source)
        {
            var file = "files/" + (await ListAsync(source, "files")).First(e => !e.IsDirectory).Name;
            var whole = await ReadAsync(source, file);

            failing.On = true;
            var ex = await Assert.ThrowsExactlyAsync<VfsException>(async () => await ListAsync(source, "branches"));
            Assert.AreEqual(VfsError.Unavailable, ex.Error);
            Assert.AreEqual(ComponentHealth.Degraded, context.LastHealth);

            CollectionAssert.AreEqual(whole, await ReadAsync(source, file), "read from what is kept");
            Assert.AreEqual(ComponentHealth.Degraded, context.LastHealth, "nothing was asked of GitLab: it is as far out of reach as it was");

            failing.On = false;
            Assert.IsTrue((await ListAsync(source, "tags")).Count >= 0);
            Assert.AreEqual(ComponentHealth.Ready, context.LastHealth, "an answer from GitLab is what says it is back");
        }
    }

    [TestMethod]
    public async Task ADownloadGitLabDoesNotAnswerTurnsTheTile()
    {
        // an open hands back a file whose bytes come as they are read: the open had succeeded, and the download that then
        // failed told the tile nothing
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        var (source, failing) = await StartFailingAsync(fake, u => u.AbsolutePath.Contains("/repository/blobs/", StringComparison.Ordinal) || u.AbsolutePath.EndsWith("/raw", StringComparison.Ordinal),
            System.Net.HttpStatusCode.TooManyRequests, context);
        await using (source)
        {
            var file = "files/" + (await ListAsync(source, "files")).First(e => !e.IsDirectory && e.Length > 0).Name;
            Assert.AreNotEqual(ComponentHealth.Degraded, context.LastHealth);
            await Assert.ThrowsAsync<Exception>(() => ReadAsync(source, file));
            Assert.IsTrue(failing.Asked > 0, "the bytes were asked for");
            Assert.AreEqual(ComponentHealth.Degraded, context.LastHealth);
        }
    }

    private static bool IsPipelines(Uri address) => address.AbsolutePath.EndsWith("/pipelines", StringComparison.Ordinal);

    [TestMethod]
    public async Task AProjectWhosePipelinesCannotBeAskedStillShowsItsFilesAndIssues()
    {
        // A project's folder asks whether it has a wiki, pipelines and releases, all three together, and took only "not
        // found" and "not allowed" for none. Any other failure of one of them (a 500 on the pipelines of one project) was
        // the folder's: no files, no issues, and no path below it (the review of 21-Nov-2026, R12). The same error
        // here after a 500's three tries; a 422 gets there at once.
        var fake = GitLabSeed.Lab();
        var (source, _) = await StartFailingAsync(fake, IsPipelines);
        await using (source)
        {
            CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "issues", "merge requests", "pipelines", "releases" }, (await ListAsync(source, "")).Select(e => e.Name).ToArray(),
                "the part that could not be asked shows, and says why when it is opened");
            Assert.IsNotNull(await ListAsync(source, "issues"), "the folders beside it list as ever");
            Assert.IsTrue((await ListAsync(source, "files")).Count > 0);

            var ex = await Assert.ThrowsExactlyAsync<VfsException>(async () => await ListAsync(source, "pipelines"));
            Assert.AreEqual(VfsError.IoError, ex.Error);
            StringAssert.Contains(ex.Message, "the pipelines of this project cannot be read");
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("/anyfs")]
    [DataRow("/anyfs/docs")]
    [DataRow("/anyfs/tools/app")]
    public async Task AWalkListsNoFolderToFindAnother(string scope)
    {
        // a walk comes to each folder several times (its stamp, its tree, its listing, its parts), and each time found
        // it from the root by listing every folder on the way again: an issue's folder by naming every issue of the
        // project, a wiki's by making every page's text (the review of 21-Nov-2026, P5)
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake, scope);
        var before = source.ListingsToFind;
        var counters = new SourceCounters();
        Assert.IsTrue(await source.WalkAsync(counters, full: true, CancellationToken.None), "the walk went into every folder");
        Assert.IsTrue(counters.DirectoriesKnown > 10, "a tree with folders in it");
        Assert.AreEqual(before, source.ListingsToFind, $"listings made only to find a folder, in a walk of {counters.DirectoriesKnown} folders");

        // and the walk after it, which keeps what has not changed
        Assert.IsTrue(await source.WalkAsync(new SourceCounters(), full: false, CancellationToken.None));
        Assert.AreEqual(before, source.ListingsToFind);
    }

    [TestMethod]
    public async Task AFolderWhoseListingFailedStaysSoUntilTheNextWalk()
    {
        // GitLab's listings kept no failure, as the other sources' do: a folder that failed was asked again, with its
        // tries and their waits, at every visit and every pass of a search
        var fake = GitLabSeed.Lab();
        var (source, failing) = await StartFailingAsync(fake, IsPipelines);
        await using (source)
        {
            var first = await Assert.ThrowsExactlyAsync<VfsException>(async () => await ListAsync(source, "pipelines"));
            var asked = failing.Asked;
            Assert.IsTrue(asked > 0);

            failing.On = false;
            var again = await Assert.ThrowsExactlyAsync<VfsException>(async () => await ListAsync(source, "pipelines"));
            Assert.AreEqual(first.Message, again.Message, "answered at once as it failed");
            Assert.AreEqual(asked, failing.Asked, "nothing asked");

            await source.WalkAsync(new SourceCounters(), full: true, CancellationToken.None);
            Assert.IsTrue((await ListAsync(source, "pipelines")).Count > 0, "the walk asked again, and it answered");
        }
    }

    [TestMethod]
    public async Task AGitLabItsGatewayCannotReachIsUnavailableAndTheTileSaysSo()
    {
        // 502 at every try. In GitLab's own table of errors that was the request's failure (IoError), so the tile stayed
        // Ready while nothing could be read; with the one table every client shares it is the server's (the review of
        // 21-Nov-2026, R8)
        var fake = GitLabSeed.Lab();
        Gateway? gateway = null;
        var standIn = fake.StandIn();
        using var context = new TestSourceContext();
        await using var source = new GitLabSource(GitLabSeed.Settings(fake.Server + "/anyfs/tools/app"), standIn with { Handler = () => gateway = new Gateway(standIn.Handler()) });
        await source.InitialiseAsync(context, CancellationToken.None);
        Assert.AreNotEqual(ComponentHealth.Degraded, context.LastHealth);

        gateway!.Down = true;
        var ex = await Assert.ThrowsExactlyAsync<VfsException>(async () => await ListAsync(source, "issues"));
        Assert.AreEqual(VfsError.Unavailable, ex.Error);
        StringAssert.Contains(ex.Message, "is not answering (502)");
        Assert.AreEqual(ComponentHealth.Degraded, context.LastHealth);

        // and Ready again with the first thing it answers
        gateway.Down = false;
        Assert.IsTrue((await ListAsync(source, "pipelines")).Count > 0);
        Assert.AreEqual(ComponentHealth.Ready, context.LastHealth);
    }
    [TestMethod]
    public async Task PipelinesAndReleasesShowWhereTheProjectHasThem()
    {
        var fake = GitLabSeed.Lab();
        await using (var app = await StartAsync(fake))
        {
            CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "issues", "merge requests", "pipelines", "releases" }, (await ListAsync(app, "")).Select(e => e.Name).ToArray());
        }

        await using var docs = await StartAsync(fake, "/anyfs/docs");
        CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "wiki", "issues", "merge requests" }, (await ListAsync(docs, "")).Select(e => e.Name).ToArray());
    }

    [TestMethod]
    public async Task APipelineHasItsDocumentAndAFolderPerJob()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake);
        CollectionAssert.AreEqual(new[] { "3 feature_x", "2 main" }, (await ListAsync(source, "pipelines")).Select(e => e.Name).ToArray(), "newest first");
        CollectionAssert.AreEqual(new[] { "pipeline.md", "build", "test" }, (await ListAsync(source, "pipelines/2 main")).Select(e => e.Name).ToArray());
        var doc = Encoding.UTF8.GetString(await ReadAsync(source, "pipelines/2 main/pipeline.md"));
        StringAssert.StartsWith(doc, "# Pipeline 2 on main\n\n**Status:** success  \n");
        StringAssert.Contains(doc, "| build | test | success |");
    }

    [TestMethod]
    public async Task AJobHasItsLogAndItsArtifactsListedFromTheArchivesEnd()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake);
        const string build = "pipelines/2 main/build";
        CollectionAssert.AreEqual(new[] { "job.log", "artifacts" }, (await ListAsync(source, build)).Select(e => e.Name).ToArray());
        StringAssert.Contains(Encoding.UTF8.GetString(await ReadAsync(source, build + "/job.log")), "Job succeeded");
        CollectionAssert.AreEqual(new[] { "out" }, (await ListAsync(source, build + "/artifacts")).Select(e => e.Name).ToArray());
        var files = await ListAsync(source, build + "/artifacts/out");
        CollectionAssert.AreEqual(new[] { "hello.txt", "sub" }, files.Select(e => e.Name).ToArray());
        Assert.AreEqual(GitLabSeed.Numbers.Length, (await ListAsync(source, build + "/artifacts/out/sub")).Single().Length);
        CollectionAssert.AreEqual(GitLabSeed.Numbers, await ReadAsync(source, build + "/artifacts/out/sub/numbers.txt"));
        Assert.IsTrue(fake.RangeRequests >= 1, "the archive's end, by range");
        Assert.AreEqual(0, fake.Count("/jobs/31/artifacts?"), "never the archive whole");
        CollectionAssert.AreEqual(new[] { "job.log" }, (await ListAsync(source, "pipelines/2 main/test")).Select(e => e.Name).ToArray(), "no artifacts, no folder");
    }

    [TestMethod]
    public async Task AnArchivesEntriesAreGoneThroughOnceHoweverManyOfItsFilesAreOpened()
    {
        // each folder of a job's artifacts was made by going through every entry of the archive, and to find a file each
        // folder on the way to it was listed: a search that opened every file of an archive of N entries went through
        // the N entries once for each level of each file (the open items of 28-Nov-2026, row 26)
        var fake = GitLabSeed.Lab();
        var job = JobOf(fake, 31);

        // names that are not the archive's own: twins in case (files, and folders), names Windows refuses; and levels
        var added = new[] { "top.txt", "out/Hello.txt", "out/Sub/other.txt", "out/sub/deep/er/a.txt", "out/sub/deep/er/b.txt", "bad:name?/x.txt", "bad_name_/x.txt", "CON/y.txt" };
        foreach (var path in added)
        {
            job.Artifacts[path] = GitLabSeed.Bytes(path);
        }

        await using var source = await StartAsync(fake);
        const string artifacts = "pipelines/2 main/build/artifacts";
        CollectionAssert.AreEqual(new[] { "_CON", "bad_name_ (2)", "bad_name_", "out", "top.txt" }, (await ListAsync(source, artifacts)).Select(e => e.Name).ToArray());
        var looked = source.ArtifactEntriesLookedAt;
        Assert.IsTrue(looked >= job.Artifacts.Count, "the archive's entries, to make its folders");

        var files = new List<string>();
        var pending = new Stack<string>([artifacts]);
        while (pending.TryPop(out var at))
        {
            foreach (var e in await ListAsync(source, at))
            {
                (e.IsDirectory ? (Action<string>)pending.Push : files.Add)(VfsPath.Join(at, e.Name));
            }
        }

        Assert.AreEqual(job.Artifacts.Count, files.Count);
        Assert.AreEqual(looked, source.ArtifactEntriesLookedAt, "every folder of the archive from the one pass over its entries");

        // finding the archive's own folder lists the folders above it; finding a file in the archive lists no more
        var before = source.ListingsToFind;
        Assert.IsInstanceOfType<ArtifactsFolder>(await source.ResolveAsync(artifacts, CancellationToken.None));
        var above = source.ListingsToFind - before;
        var read = new List<string>();
        foreach (var path in files)
        {
            before = source.ListingsToFind;
            var bytes = await ReadAsync(source, path);
            Assert.AreEqual(above, source.ListingsToFind - before, path);
            read.Add(bytes.Length < 100 ? Encoding.UTF8.GetString(bytes) : "");
        }

        Assert.AreEqual(looked, source.ArtifactEntriesLookedAt, "and no entry of the archive is gone through again");
        CollectionAssert.IsSubsetOf(added, read, "each file's own bytes, by the name its folder lists it with");

        // in either case, the one that has the name; its twin by the number it was given
        Assert.AreEqual("out/Hello.txt", Encoding.UTF8.GetString(await ReadAsync(source, artifacts + "/OUT/HELLO.TXT")));
        Assert.AreEqual("built from abc123\n", Encoding.UTF8.GetString(await ReadAsync(source, artifacts + "/out/hello (2).txt")));
        Assert.AreEqual("out/Sub/other.txt", Encoding.UTF8.GetString(await ReadAsync(source, artifacts + "/out/sub/other.txt")));
        Assert.AreEqual("out/sub/deep/er/b.txt", Encoding.UTF8.GetString(await ReadAsync(source, artifacts + "/out/sub (2)/deep/er/b.txt")));
        Assert.AreEqual("bad:name?/x.txt", Encoding.UTF8.GetString(await ReadAsync(source, artifacts + "/bad_name_ (2)/x.txt")));
        Assert.AreEqual("CON/y.txt", Encoding.UTF8.GetString(await ReadAsync(source, artifacts + "/_con/y.txt")));

        // what is no file's name finds nothing, and a folder is no file
        foreach (var none in new[] { "/nothing.txt", "/out/nothing/a.txt", "/out/hello (3).txt", "/CON/y.txt", "/top.txt/x", "/out/sub/deep/er/c.txt" })
        {
            var ex = await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync(artifacts + none, VfsOpenMode.Read, CancellationToken.None), none);
            Assert.IsTrue(ex.Error is VfsError.NotFound or VfsError.NotADirectory, $"{none}: {ex.Error}");
        }

        var folder = await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync(artifacts + "/out/sub (2)/deep", VfsOpenMode.Read, CancellationToken.None));
        Assert.AreEqual(VfsError.IsADirectory, folder.Error);
        Assert.AreEqual(looked, source.ArtifactEntriesLookedAt);
    }

    [TestMethod]
    public async Task AnArchiveEntryNamedFromTheRootIsUnderAFolderOfNoNameAndNotTheArchiveAgain()
    {
        // an entry whose name begins with a slash is under a folder of no name, shown as "_". That folder was made as the
        // archive's top again, which holds it: a tree without end, and a walk that went down it without end
        var fake = GitLabSeed.Lab();
        JobOf(fake, 31).Artifacts["/abs/x.txt"] = GitLabSeed.Bytes("x");
        await using var source = await StartAsync(fake);
        const string artifacts = "pipelines/2 main/build/artifacts";
        CollectionAssert.AreEqual(new[] { "_", "out" }, (await ListAsync(source, artifacts)).Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "abs" }, (await ListAsync(source, artifacts + "/_")).Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "x.txt" }, (await ListAsync(source, artifacts + "/_/abs")).Select(e => e.Name).ToArray());
        Assert.IsInstanceOfType<ArtifactFile>(await source.ResolveAsync(artifacts + "/_/abs/x.txt", CancellationToken.None));
    }

    [TestMethod]
    public async Task AServerThatIgnoresRangesSendsTheArchiveOnce()
    {
        var fake = GitLabSeed.Lab();
        fake.HonoursRanges = false;
        await using var source = await StartAsync(fake);
        var files = await ListAsync(source, "pipelines/2 main/build/artifacts/out");
        CollectionAssert.AreEqual(new[] { "hello.txt", "sub" }, files.Select(e => e.Name).ToArray());
        Assert.AreEqual(1, fake.RangeRequests, "the whole archive came with the first answer");
    }

    [TestMethod]
    public async Task AnArchiveSentWholeIsReadAsItComesAndOnlyItsEndKept()
    {
        // The whole answer was taken into memory to read the directory at its end: 574 MB for an archive of 257 MB, and
        // one past 2 GB could not be listed at all (the review of 21-Nov-2026, P11)
        var fake = GitLabSeed.Lab();
        fake.HonoursRanges = false;
        var big = new byte[8 << 20];
        new Random(7).NextBytes(big);
        var job = JobOf(fake, 31);
        job.Artifacts["out/big.bin"] = big;
        Assert.IsTrue(job.Archive.Length > big.Length, "what cannot be packed");
        await using var source = await StartAsync(fake);
        var files = await ListAsync(source, "pipelines/2 main/build/artifacts/out");
        CollectionAssert.AreEqual(new[] { "big.bin", "hello.txt", "sub" }, files.Select(e => e.Name).ToArray());
        Assert.AreEqual(big.Length, files.Single(e => e.Name == "big.bin").Length);
        Assert.AreEqual(1, fake.RangeRequests, "the end record and the directory from the one answer");
        Assert.AreEqual(4 << 20, source.WholeArchiveBytesKept, "its end, and not the archive");
    }

    [TestMethod]
    public async Task AnArchiveSentWholeWhoseDirectoryIsLongerThanWhatWasKeptIsSentOnceMore()
    {
        var fake = GitLabSeed.Lab();
        fake.HonoursRanges = false;
        var job = JobOf(fake, 31);
        var name = new string('n', 200);
        for (var n = 0; n < 20_000; n++)
        {
            job.Artifacts[$"many/{name}-{n:D5}.txt"] = [];
        }

        await using var source = await StartAsync(fake);
        var files = await ListAsync(source, "pipelines/2 main/build/artifacts/many");
        Assert.AreEqual(20_000, files.Count);
        Assert.AreEqual($"{name}-00000.txt", files[0].Name);
        Assert.AreEqual($"{name}-19999.txt", files[^1].Name);
        Assert.AreEqual(2, fake.RangeRequests, "the directory begins before the end that was kept: sent once more, and kept from there");
        Assert.IsTrue(source.WholeArchiveBytesKept < job.Archive.Length, $"{source.WholeArchiveBytesKept:N0} of {job.Archive.Length:N0}: the directory twice over at most, never the files before it");
        CollectionAssert.AreEqual(new[] { "hello.txt", "sub" }, (await ListAsync(source, "pipelines/2 main/build/artifacts/out")).Select(e => e.Name).ToArray());
        Assert.AreEqual(2, fake.RangeRequests, "listed once, for good");
    }

    [TestMethod]
    public async Task AnArchiveWhoseAnswerBreaksOffIsAskedForAgain()
    {
        var fake = GitLabSeed.Lab();
        fake.HonoursRanges = false;
        fake.ArchiveBreaks = 1;
        await using var source = await StartAsync(fake);
        var files = await ListAsync(source, "pipelines/2 main/build/artifacts/out");
        CollectionAssert.AreEqual(new[] { "hello.txt", "sub" }, files.Select(e => e.Name).ToArray());
        Assert.AreEqual(2, fake.RangeRequests, "the one that broke off, and the one after it");
        Assert.AreEqual(0, fake.ArchiveBreaks);
    }

    [TestMethod]
    [DataRow(0, true)]
    [DataRow(1, true)]
    [DataRow(70_000, true)]
    [DataRow(70_000, false)]
    [DataRow(199_999, true)]
    [DataRow(200_000, false)]
    [DataRow(250_000, true)]
    public async Task ABodysEndIsKeptFromAPlaceAndWhatComesBeforeItLetGo(int from, bool lengthGiven)
    {
        var whole = Enumerable.Range(0, 200_000).Select(i => (byte)(i * 31 % 251)).ToArray();

        // in pieces of no even size, as a network gives them
        using var body = new Pieces(whole, 7_001);
        var kept = await AnyFS.Sources.Common.ResponseLength.FromAsync(body, from, lengthGiven ? whole.Length : null, CancellationToken.None);
        CollectionAssert.AreEqual(whole.Skip(from).ToArray(), kept);
    }

    private sealed class Pieces(byte[] bytes, int most) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(buffer.Length, most)], cancellationToken);
    }

    [TestMethod]
    public async Task AJobsLogIsListedFromTheJobListAndAskedForOnlyWhenRead()
    {
        // 9-Nov-2026, the user: thousands of logs in the cache folder; every job's log was downloaded and kept to learn its
        // length, so a walk fetched them all
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, context: context);
        const string build = "pipelines/2 main/build";
        var log = (await ListAsync(source, build)).Single(e => e.Name == "job.log");
        Assert.AreEqual(Encoding.UTF8.GetByteCount(JobOf(fake, 31).Log), log.Length, "the length GitLab lists with the job");
        Assert.AreEqual(0, fake.Count("/trace"), "no log asked for to list it");
        Assert.AreEqual(JobOf(fake, 31).Log, Encoding.UTF8.GetString(await ReadAsync(source, build + "/job.log")));
        Assert.AreEqual(1, fake.Count("/jobs/31/trace"), "asked for when read");
        Assert.IsFalse(LogsKept(context), "no log kept in the cache folder");
    }

    [TestMethod]
    public async Task AWalkAsksOnlyForTheLengthsOfLogsGitLabHasNotArchived()
    {
        var fake = GitLabSeed.Lab();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, context: context);
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);
        Assert.AreEqual(1, fake.Count("/trace"), "the running job's alone: " + string.Join("; ", fake.Requests.Where(r => r.Contains("/trace", StringComparison.Ordinal))));
        Assert.AreEqual(1, fake.Count("/jobs/41/trace"));
        Assert.IsFalse(LogsKept(context));
    }

    [TestMethod]
    public async Task ARunningJobsLogReadsAsLongAsItWasListed()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake);
        const string running = "pipelines/3 feature_x/build";
        var listed = JobOf(fake, 41).Log;
        Assert.AreEqual(listed.Length, (await ListAsync(source, running)).Single(e => e.Name == "job.log").Length, "asked of GitLab: a running job's log is not archived");
        JobOf(fake, 41).Log += "$ seq 1 400000 > out/sub/numbers.txt\n";
        Assert.AreEqual(listed, Encoding.UTF8.GetString(await ReadAsync(source, running + "/job.log")), "what was listed, not what came since");
    }

    [TestMethod]
    public async Task ALogNotArchivedYetIsMeasuredAsItComesWithoutALength()
    {
        // nginx gzips text/plain; .NET unpacks it and the length goes
        var fake = GitLabSeed.Lab();
        fake.LogsCompressed = true;
        JobOf(fake, 32).LogArchived = false;
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, context: context);
        const string test = "pipelines/2 main/test";
        Assert.AreEqual(Encoding.UTF8.GetByteCount(JobOf(fake, 32).Log), (await ListAsync(source, test)).Single(e => e.Name == "job.log").Length);
        Assert.AreEqual(1, fake.Count("/jobs/32/trace"));
        Assert.AreEqual(JobOf(fake, 32).Log, Encoding.UTF8.GetString(await ReadAsync(source, test + "/job.log")));
        Assert.IsFalse(LogsKept(context));
    }

    [TestMethod]
    public async Task AJobThatNeverRanHasAnEmptyLogAndAsksNothing()
    {
        var fake = GitLabSeed.Lab();
        fake.ProjectAt("anyfs/tools/app").JobsOf[2].Add(new FakeGitLab.Job(33, "deploy", "manual") { Started = null });
        await using var source = await StartAsync(fake);
        var log = (await ListAsync(source, "pipelines/2 main/deploy")).Single();
        Assert.AreEqual(("job.log", 0L), (log.Name, log.Length));
        Assert.AreEqual(0, (await ReadAsync(source, "pipelines/2 main/deploy/job.log")).Length);
        Assert.AreEqual(0, fake.Count("/trace"));
    }

    [TestMethod]
    public async Task AReleaseHasItsNotesItsFilesAndItsLinks()
    {
        var fake = GitLabSeed.Lab();
        await using var source = await StartAsync(fake);
        CollectionAssert.AreEqual(new[] { "v1.0" }, (await ListAsync(source, "releases")).Select(e => e.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "release.md", "assets" }, (await ListAsync(source, "releases/v1.0")).Select(e => e.Name).ToArray());
        var notes = Encoding.UTF8.GetString(await ReadAsync(source, "releases/v1.0/release.md"));
        StringAssert.StartsWith(notes, "# Version 1.0\n\n**Tag:** v1.0  \n");
        StringAssert.Contains(notes, "The first release: the fixture tree.");
        CollectionAssert.AreEqual(new[] { "release-notes.txt", "AnyFS on GitHub.url" }, (await ListAsync(source, "releases/v1.0/assets")).Select(e => e.Name).ToArray());
        Assert.AreEqual("What is new in v1.0.\n", Encoding.UTF8.GetString(await ReadAsync(source, "releases/v1.0/assets/release-notes.txt")));
        Assert.AreEqual("[InternetShortcut]\r\nURL=https://github.com/fiddyschmitt/AnyFS\r\n", Encoding.UTF8.GetString(await ReadAsync(source, "releases/v1.0/assets/AnyFS on GitHub.url")));
    }

    [TestMethod]
    public async Task OnlyTheNewestPipelinesAreKeptAndTheSettingsHideTheFolders()
    {
        var fake = GitLabSeed.Lab();
        await using (var one = await StartAsync(fake, change: s => s.PipelinesKept = 1))
        {
            CollectionAssert.AreEqual(new[] { "3 feature_x" }, (await ListAsync(one, "pipelines")).Select(e => e.Name).ToArray());
        }

        await using var off = await StartAsync(fake, change: s => (s.Pipelines, s.Releases) = (false, false));
        CollectionAssert.AreEqual(new[] { "files", "branches", "tags", "issues", "merge requests" }, (await ListAsync(off, "")).Select(e => e.Name).ToArray());
    }
}

/// <summary>A zip archive's list read from its end (spec 7.8): the entries, their sizes and folders, Zip64 too.</summary>
[TestClass]
public class ZipDirectoryTests
{
    [TestMethod]
    public async Task TheEntriesComeFromTheCentralDirectoryAlone()
    {
        var job = new FakeGitLab.Job(1, "build", "success");
        job.Artifacts["a.txt"] = GitLabSeed.Bytes("aaa");
        job.Artifacts["dir/ünï cödé.txt"] = GitLabSeed.Bytes("unicode");
        job.Artifacts["dir/deep/big.bin"] = GitLabSeed.Numbers;
        var archive = job.Archive;
        var reads = new List<(long, int)>();
        var entries = await ZipDirectory.ReadAsync(archive.Length, (offset, length, _) =>
        {
            reads.Add((offset, length));
            return Task.FromResult(archive.AsSpan((int)offset, length).ToArray());
        }, CancellationToken.None);
        CollectionAssert.AreEquivalent(new[] { "dir", "dir/deep", "a.txt", "dir/ünï cödé.txt", "dir/deep/big.bin" }, entries.Select(e => e.Path).ToArray());
        Assert.AreEqual(GitLabSeed.Numbers.Length, entries.Single(e => e.Path == "dir/deep/big.bin").Size);
        Assert.IsTrue(entries.Single(e => e.Path == "dir").IsDirectory);
        Assert.IsTrue(reads.Sum(r => r.Item2) < archive.Length, "less than the archive was read");
    }

    [TestMethod]
    public async Task SomethingThatIsNoZipSaysSo()
    {
        var bytes = new byte[1000];
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ZipDirectory.ReadAsync(bytes.Length, (o, l, _) => Task.FromResult(bytes.AsSpan((int)o, l).ToArray()), CancellationToken.None));
    }
}

/// <summary>
/// The web session (spec 7.8): a browser's cookies, which GitLab's API takes as it takes a token (spike A), kept between
/// starts and renewed without a window. The browser is a stand-in that signs in to the fake; each test has a host of its own
/// (a sign-in just made is shared by every source of its server in the process).
/// </summary>
[TestClass]
public class GitLabWebSessionTests
{
    private static int _hosts;

    private sealed class Browser(FakeGitLab fake)
    {
        public List<bool> Calls { get; } = [];

        public bool NeedsAPerson { get; set; }

        /// <summary>What a sign-in without a window waits for before it ends: a browser that takes its time.</summary>
        public TaskCompletionSource? Hold { get; set; }

        public async Task<IReadOnlyList<SessionCookie>> SignInAsync(bool interactive, CancellationToken ct)
        {
            Calls.Add(interactive);
            if (NeedsAPerson && !interactive)
            {
                throw new SignInRequiredException("the browser sign-in for the server has lapsed; sign in again", permanent: false);
            }

            if (!interactive && Hold is { } hold)
            {
                await hold.Task.WaitAsync(ct);
            }

            return fake.SignInBrowser(fake.UserNamed("tester"));
        }
    }

    private static FakeGitLab Lab() => GitLabSeed.Lab(origin: $"https://gitlab-ws{Interlocked.Increment(ref _hosts)}.fake.test");

    private static async Task<GitLabSource> StartAsync(FakeGitLab fake, Browser browser, TestSourceContext context, string path = "/anyfs/docs", Reachability? network = null)
    {
        var source = Source(fake, browser, path, network);
        await source.InitialiseAsync(context, CancellationToken.None);
        return source;
    }

    private static GitLabSource Source(FakeGitLab fake, Browser browser, string path = "/anyfs/docs", Reachability? network = null)
    {
        var settings = new GitLabSettings { Address = fake.Server + path, SignInMethod = GitLabSettings.WebSession };
        return new GitLabSource(settings, new GitLabStandIn(network is null ? fake.Handler : () => network.Around(fake.Handler()), browser.SignInAsync));
    }

    private static async Task<string[]> NamesAsync(ISource source, string path)
    {
        var names = new List<string>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            names.Add(e.Name);
        }

        return names.ToArray();
    }

    private static async Task<byte[]> ReadAsync(ISource source, string path)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length];
        await file.ReadFullyAsync(0, buffer, CancellationToken.None);
        return buffer;
    }

    [TestMethod]
    public async Task TheBrowsersSessionSignsInAndIsKept()
    {
        var fake = Lab();
        var browser = new Browser(fake);
        using var context = new TestSourceContext();
        await using (var source = await StartAsync(fake, browser, context))
        {
            Assert.AreEqual("tester", source.Session.User?.Username);
            StringAssert.Contains(source.Session.How, "with the browser");
            CollectionAssert.Contains(await NamesAsync(source, ""), "issues");
            CollectionAssert.AreEqual(new[] { true }, browser.Calls, "the start may show a window");
        }

        Assert.IsNotNull(context.Secrets.Get(GitLabSession.CookiesSecret), "the session is kept for the next start");
    }

    [TestMethod]
    public async Task TheNextStartUsesTheKeptSessionWithoutTheBrowser()
    {
        var fake = Lab();
        var browser = new Browser(fake);
        using var context = new TestSourceContext();
        await (await StartAsync(fake, browser, context)).DisposeAsync();
        await using var again = await StartAsync(fake, browser, context);
        Assert.AreEqual(1, browser.Calls.Count, "no second browser sign-in");
        Assert.AreEqual("with the session kept from before", again.Session.How);
    }

    [TestMethod]
    public async Task AStartTheHostRetriesByItselfShowsNoSignInWindow()
    {
        // until 22-Nov-2026 every start could open the browser's window: the host's retry of a failed start, minutes or
        // hours on, as much as the one a person asked for
        var fake = Lab();
        var browser = new Browser(fake) { NeedsAPerson = true };
        using var context = new TestSourceContext { Attended = false };
        var source = Source(fake, browser);
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(context, CancellationToken.None));
        await source.DisposeAsync();
        CollectionAssert.AreEqual(new[] { false }, browser.Calls, "asked without a window");
        Assert.IsFalse(ex.Permanent, "the next retry may find the browser signed in again; the person's Retry signs in with a window");
        StringAssert.Contains(ex.Message, "sign in again");

        context.Attended = true;
        await using var retried = await StartAsync(fake, browser, context);
        CollectionAssert.AreEqual(new[] { false, true }, browser.Calls, "the person's Retry may show one");
    }

    [TestMethod]
    public async Task AStartThatCannotReachGitLabLeavesTheKeptSessionForTheRetry()
    {
        var fake = Lab();
        var browser = new Browser(fake);
        var network = new Reachability();
        using var context = new TestSourceContext();
        await (await StartAsync(fake, browser, context, network: network)).DisposeAsync();

        network.Down = true;
        var failed = Source(fake, browser, network: network);
        await Assert.ThrowsExactlyAsync<SourceFailedException>(() => failed.InitialiseAsync(context, CancellationToken.None));
        await failed.DisposeAsync();

        network.Down = false;
        await using var retried = await StartAsync(fake, browser, context, network: network);
        Assert.AreEqual(1, browser.Calls.Count, "no second browser sign-in: the session GitLab still takes was kept");
        Assert.AreEqual("with the session kept from before", retried.Session.How);
    }

    [TestMethod]
    public async Task ALapsedSessionIsRenewedWithoutAWindow()
    {
        var fake = Lab();
        var browser = new Browser(fake);
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, browser, context);
        fake.EndSessions();
        CollectionAssert.Contains(await NamesAsync(source, "issues"), "#1 Install fails on Debian");
        CollectionAssert.AreEqual(new[] { true, false }, browser.Calls, "renewed headless");
        Assert.AreEqual(1, source.Session.Generation);
    }

    [TestMethod]
    public async Task ARenewalOutlivesTheRequestThatBeganIt()
    {
        // The session lapses. The first request refused begins the sign-in again and is given up while the browser is
        // still at it (a search stopped, a count cancelled, a call the host no longer waits for). The renewal was that
        // request's own: it stopped with it, and for the next half minute every other request was told the session had
        // been "refused again just after it was renewed" (the review of 21-Nov-2026, R9b)
        var fake = Lab();
        var browser = new Browser(fake);
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, browser, context);
        fake.EndSessions();
        browser.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var givenUp = new CancellationTokenSource();
        var first = source.Session.RenewAsync(source.Session.Generation, givenUp.Token);
        for (var waited = 0; browser.Calls.Count < 2 && waited < 500; waited++)
        {
            await Task.Delay(10);
        }

        Assert.AreEqual(2, browser.Calls.Count, "the sign-in again has begun");
        var second = source.Session.RenewAsync(source.Session.Generation, CancellationToken.None);
        givenUp.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);

        browser.Hold.SetResult();
        await second.WaitAsync(TimeSpan.FromSeconds(30));
        CollectionAssert.AreEqual(new[] { true, false }, browser.Calls, "one sign-in again, for both");
        Assert.AreEqual(1, source.Session.Generation);
        CollectionAssert.Contains(await NamesAsync(source, "issues"), "#1 Install fails on Debian");
    }
    [TestMethod]
    public async Task ARenewalThatFailedIsToldAsItFailedAndNotTriedAgainAtOnce()
    {
        // the time of a renewal was written down before it ran, so one that failed counted as made: the request after it
        // was told the session had been renewed and refused again, and to Retry, whatever had really happened
        var fake = Lab();
        var browser = new Browser(fake);
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, browser, context);
        fake.EndSessions();
        browser.NeedsAPerson = true;
        var first = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, "issues"));
        StringAssert.Contains(first.Message, "could not sign in again without you");

        var second = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, "merge requests"));
        Assert.AreEqual(first.Message, second.Message, "told what the first was told");
        Assert.AreEqual(2, browser.Calls.Count, "and no browser started for it: " + string.Join(", ", browser.Calls));
    }

    [TestMethod]
    public async Task ARenewalThatNeedsAPersonLeavesTheSourceDegraded()
    {
        var fake = Lab();
        var browser = new Browser(fake);
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, browser, context);
        fake.EndSessions();
        browser.NeedsAPerson = true;
        var ex = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, "issues"));
        Assert.AreEqual(VfsError.Unavailable, ex.Error);
        StringAssert.Contains(ex.Message, "Retry the source");
        Assert.AreEqual(ComponentHealth.Degraded, context.LastHealth);
    }

    [TestMethod]
    public async Task WithASessionAWikisEmbeddedFilesAreFilesTheLinksPointAt()
    {
        var fake = Lab();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, new Browser(fake), context);
        CollectionAssert.AreEqual(new[] { "guides", "home.md", "notes.asciidoc", "Ünïcödé-résumé.md", "attachments" }, await NamesAsync(source, "wiki"));
        CollectionAssert.AreEqual(new[] { GitLabSeed.DiagramHash, GitLabSeed.ShotHash }, await NamesAsync(source, "wiki/attachments"));
        CollectionAssert.AreEqual(GitLabSeed.Diagram, await ReadAsync(source, $"wiki/attachments/{GitLabSeed.DiagramHash}/diagram.png"));
        Assert.AreEqual("a screenshot", Encoding.UTF8.GetString(await ReadAsync(source, $"wiki/attachments/{GitLabSeed.ShotHash}/shot 1.png")));
        StringAssert.Contains(Encoding.UTF8.GetString(await ReadAsync(source, "wiki/home.md")), $"(attachments/{GitLabSeed.DiagramHash}/diagram.png)");
        StringAssert.Contains(Encoding.UTF8.GetString(await ReadAsync(source, "wiki/guides/install/linux.md")), $"(../../attachments/{GitLabSeed.ShotHash}/shot%201.png)");
    }

    [TestMethod]
    public async Task AnEmbeddedFileIsFoundByItsHashAndNoOtherHashsFolderIsMade()
    {
        // to find one embedded file, attachments made a folder for every hash, and for each of them went through every
        // embedded file: U times U files gone through to find one of U, at every open of one (the open items of
        // 28-Nov-2026, row 26: 163 ms to find one of a wiki's 4,000)
        var fake = Lab();
        var docs = fake.ProjectAt("anyfs/docs");
        var hashes = Enumerable.Range(0, 12).Select(i => $"{i:x32}").ToList();

        // a hash with two files, and a file two pages embed
        docs.WikiPages.Add(new FakeGitLab.WikiPage("shots", "shots", "markdown", string.Concat(hashes.Select(h => $"![A shot](uploads/{h}/shot.png)\n")) + $"[The log](uploads/{hashes[0]}/build.log)\n"));
        docs.WikiPages.Add(new FakeGitLab.WikiPage("shots-again", "shots again", "markdown", $"![A shot](uploads/{hashes[3]}/shot.png)\n"));
        foreach (var hash in hashes)
        {
            docs.WikiUploads[$"{hash}/shot.png"] = GitLabSeed.Bytes("shot " + hash);
        }

        docs.WikiUploads[$"{hashes[0]}/build.log"] = GitLabSeed.Bytes("a log");
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, new Browser(fake), context);
        CollectionAssert.AreEqual(
            hashes.Append(GitLabSeed.DiagramHash).Append(GitLabSeed.ShotHash).Order(StringComparer.Ordinal).ToArray(), await NamesAsync(source, "wiki/attachments"),
            "a folder for each hash, in their order");
        CollectionAssert.AreEqual(new[] { "shot.png", "build.log" }, await NamesAsync(source, $"wiki/attachments/{hashes[0]}"), "a hash's files, as the pages embed them");
        CollectionAssert.AreEqual(new[] { "shot.png" }, await NamesAsync(source, $"wiki/attachments/{hashes[3]}"), "a file two pages embed, once");

        // the file's own folder is listed to find it in, and no other: attachments finds a hash's folder by the hash
        var before = source.ListingsToFind;
        foreach (var hash in hashes)
        {
            Assert.IsInstanceOfType<WikiUploadFile>(await source.ResolveAsync($"wiki/attachments/{hash}/shot.png", CancellationToken.None));
        }

        Assert.AreEqual(before + hashes.Count, source.ListingsToFind, "one folder listed for each file found: its hash's");
        Assert.AreEqual("shot " + hashes[11], Encoding.UTF8.GetString(await ReadAsync(source, $"WIKI/ATTACHMENTS/{hashes[11].ToUpperInvariant()}/SHOT.PNG")), "in either case");
        Assert.AreEqual("a log", Encoding.UTF8.GetString(await ReadAsync(source, $"wiki/attachments/{hashes[0]}/build.log")));
        var none = await Assert.ThrowsExactlyAsync<VfsException>(() => source.OpenAsync($"wiki/attachments/{new string('f', 32)}/shot.png", VfsOpenMode.Read, CancellationToken.None));
        Assert.AreEqual(VfsError.NotFound, none.Error);
    }

    [TestMethod]
    public async Task WithASessionAWikisEmbeddedFilesInObjectStorageAreHadFromThere()
    {
        // the wiki's page route sends the browser session on to the store too; the session's cookies stay with GitLab
        var fake = Lab();
        fake.UploadsInObjectStore = true;
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, new Browser(fake), context);
        CollectionAssert.AreEqual(new[] { GitLabSeed.DiagramHash, GitLabSeed.ShotHash }, await NamesAsync(source, "wiki/attachments"));
        CollectionAssert.AreEqual(GitLabSeed.Diagram, await ReadAsync(source, $"wiki/attachments/{GitLabSeed.DiagramHash}/diagram.png"));
        Assert.AreEqual("a screenshot", Encoding.UTF8.GetString(await ReadAsync(source, $"wiki/attachments/{GitLabSeed.ShotHash}/shot 1.png")));
        Assert.IsTrue(fake.ObjectStoreRequests.Count >= 2, string.Join("; ", fake.ObjectStoreRequests));
    }

    [TestMethod]
    public async Task TheTestButtonsSignInIsHandedToTheSource()
    {
        var fake = Lab();
        var browser = new Browser(fake);
        var settings = new GitLabSettings { Address = fake.Server + "/anyfs/docs", SignInMethod = GitLabSettings.WebSession };
        var result = await GitLabPlugin.TestAsync(settings, new Progress<string>(), new GitLabStandIn(fake.Handler, browser.SignInAsync), CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "with the browser");
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, browser, context);
        Assert.AreEqual(1, browser.Calls.Count, "the source took the Test's sign-in");
    }
}

/// <summary>
/// The Windows sign-ins (spec 7.8, spike B): GitLab's Kerberos sign-in, then a user name and password's LDAP form and GitLab's
/// own. In-process the fake's Negotiate page has no ticket to take; listening on 127.0.0.1 it takes Windows' own sign-in
/// (Windows only), which stands in for a Kerberos ticket at the HTTP level.
/// </summary>
[TestClass]
public class GitLabWindowsTests
{
    private static async Task<GitLabSource> StartAsync(FakeGitLab fake, GitLabSettings settings, bool inProcess = true)
    {
        var source = new GitLabSource(settings, inProcess ? fake.StandIn() : null);
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        return source;
    }

    private static GitLabSettings Named(FakeGitLab fake, string password) => new()
    {
        Address = fake.Server + "/anyfs/docs",
        SignInMethod = GitLabSettings.Windows,
        Username = @"ANYFS\tester",
        Password = password,
    };

    private static async Task<string[]> NamesAsync(ISource source, string path)
    {
        var names = new List<string>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            names.Add(e.Name);
        }

        return names.ToArray();
    }

    [TestMethod]
    public async Task WithoutATicketANameAndPasswordGoesThroughLdap()
    {
        var fake = GitLabSeed.Lab(origin: "https://gitlab-win1.fake.test");
        fake.SetPassword("tester", "right");
        await using var source = await StartAsync(fake, Named(fake, "right"));
        CollectionAssert.AreEqual(new[] { "kerberos", "ldap tester" }, fake.SignIns, "Kerberos first, then the LDAP form with the name alone");
        StringAssert.Contains(source.Session.How, "through LDAP");
        CollectionAssert.Contains(await NamesAsync(source, ""), "issues");
    }

    [TestMethod]
    public async Task WithoutLdapGitLabsOwnPasswordFormIsTried()
    {
        var fake = GitLabSeed.Lab(origin: "https://gitlab-win2.fake.test");
        fake.SetPassword("tester", "right");
        fake.KerberosSignIn = false;
        fake.LdapSignIn = false;
        await using var source = await StartAsync(fake, Named(fake, "right"));
        CollectionAssert.AreEqual(new[] { "password tester" }, fake.SignIns);
        StringAssert.Contains(source.Session.How, "through GitLab's own sign-in");
    }

    [TestMethod]
    public async Task ARefusedPasswordFailsTheStartForGood()
    {
        var fake = GitLabSeed.Lab(origin: "https://gitlab-win3.fake.test");
        fake.SetPassword("tester", "right");
        fake.KerberosSignIn = false;
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => StartAsync(fake, Named(fake, "wrong")));
        Assert.IsTrue(ex.Permanent, "a wrong password is not tried again by itself");
        StringAssert.Contains(ex.Message, "refused the user name and password");
        CollectionAssert.AreEqual(new[] { "ldap tester", "password tester" }, fake.SignIns);
    }

    [TestMethod]
    public async Task AsYourselfNeedsAServerThatOffersKerberos()
    {
        var fake = GitLabSeed.Lab(origin: "https://gitlab-win4.fake.test");
        fake.KerberosSignIn = false;
        var settings = new GitLabSettings { Address = fake.Server + "/anyfs/docs", SignInMethod = GitLabSettings.WindowsCurrent };
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => StartAsync(fake, settings));
        StringAssert.Contains(ex.Message, OperatingSystem.IsWindows() ? "the server offers no Kerberos sign-in" : "works on Windows only");
    }

    [TestMethod]
    public void TheSettingsSayWhatAWindowsSignInNeeds()
    {
        var plugin = new GitLabPlugin();
        var named = new GitLabSettings { Address = "http://192.168.0.85", SignInMethod = GitLabSettings.Windows, Username = "a b", Password = "x" };
        Assert.IsTrue(plugin.Validate(named).Any(m => m.Property == nameof(GitLabSettings.Username)), "a user name with a space");
        Assert.IsTrue(plugin.Validate(named).Any(m => m.Property == nameof(GitLabSettings.Address) && !m.IsError), "Kerberos needs the name");
        Assert.IsTrue(plugin.IsVisible(named, nameof(GitLabSettings.Password)));
        Assert.IsFalse(plugin.IsVisible(new GitLabSettings { SignInMethod = GitLabSettings.WindowsCurrent }, nameof(GitLabSettings.Username)));
    }

    [TestMethod]
    [Timeout(120_000)]
    public async Task AsYourselfSignsInThroughTheNegotiatePageAndRenews()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows' own sign-in over loopback is Windows-only");
        }

        var fake = GitLabSeed.Fill(FakeGitLab.Listen());
        try
        {
            fake.WindowsUserAs = "tester";
            var settings = new GitLabSettings { Address = fake.Server + "/anyfs/docs", SignInMethod = GitLabSettings.WindowsCurrent };
            await using var source = await StartAsync(fake, settings, inProcess: false);
            StringAssert.Contains(source.Session.How, "through Kerberos");
            Assert.AreEqual("tester", source.Session.User?.Username);
            CollectionAssert.Contains(await NamesAsync(source, ""), "issues");
            fake.EndSessions();
            CollectionAssert.Contains(await NamesAsync(source, "issues"), "#1 Install fails on Debian");
            Assert.AreEqual(1, source.Session.Generation, "signed in again by itself");
            CollectionAssert.AreEqual(new[] { "kerberos", "kerberos" }, fake.SignIns);
        }
        finally
        {
            fake.Stop();
        }
    }

    /// <summary>
    /// The Windows account is for the server alone. A request GitLab sends on elsewhere is followed (an upload's address
    /// in object storage), and the client went there with the account's credentials in hand for whoever asked: a host
    /// that answered 401 was given the name and password, in clear where it asked for Basic (the review of 21-Nov-2026,
    /// R16). Two servers on this computer, each asking who is there before it answers. Basic stands here for Negotiate
    /// and NTLM, which a test can offer on Windows alone: the client asks the one set of credentials for each of them.
    /// </summary>
    [TestMethod]
    [Timeout(60_000)]
    public async Task AWindowsAccountAnswersTheServerItIsForAndNoOtherThatAsks()
    {
        using var server = Challenger.Start();
        using var other = Challenger.Start();
        var settings = new GitLabSettings { Address = server.Address, SignInMethod = GitLabSettings.Windows, Username = @"ANYFS\tester", Password = "tester-password" };
        using var session = new GitLabSession(settings, NullLogger.Instance);

        using (var elsewhere = await session.Http.GetAsync(other.Address + "/uploads/data.bin"))
        {
            Assert.AreEqual(0, other.Answered, "the account's name and password went to a server that is not the source's");
            Assert.AreEqual(HttpStatusCode.Unauthorized, elsewhere.StatusCode, "its question is the request's answer");
        }

        using var own = await session.Http.GetAsync(server.Address + "/users/auth/kerberos/negotiate");
        Assert.AreEqual(HttpStatusCode.OK, own.StatusCode, "the server's own question is answered, as before");
        Assert.AreEqual(1, server.Answered);
    }

    /// <summary>The same as yourself, with Windows' own sign-in: the person is signed in to the source's server, and to no other that asks.</summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task AsYourselfIsOfferedToTheServerItIsForAndToNoOther()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows' own sign-in over loopback is Windows-only");
        }

        // two servers on this computer, each with a page that takes Windows' own sign-in: the source's, and another
        var fake = GitLabSeed.Fill(FakeGitLab.Listen());
        var other = GitLabSeed.Fill(FakeGitLab.Listen());
        try
        {
            fake.WindowsUserAs = other.WindowsUserAs = "tester";
            using var session = new GitLabSession(new GitLabSettings { Address = fake.Server, SignInMethod = GitLabSettings.WindowsCurrent }, NullLogger.Instance);
            const string page = "/users/auth/kerberos/negotiate";
            using (var elsewhere = await session.Http.GetAsync(other.Server + page))
            {
                Assert.AreEqual(0, other.Count(page), "the person was signed in to a server that is not the source's");
                Assert.AreEqual(HttpStatusCode.Unauthorized, elsewhere.StatusCode, "its question is the request's answer");
            }

            using var own = await session.Http.GetAsync(fake.Server + page);
            Assert.AreEqual(HttpStatusCode.Found, own.StatusCode, "signed in to its own server, which sends the request on to its callback");
        }
        finally
        {
            fake.Stop();
            other.Stop();
        }
    }

    /// <summary>A server on a free port of 127.0.0.1 that asks every request who is there (401, Basic), and answers one that says.</summary>
    private sealed class Challenger : IDisposable
    {
        private readonly HttpListener _listener = new();
        private int _answered;

        private Challenger(int port)
        {
            Address = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = ServeAsync();
        }

        public string Address { get; }

        /// <summary>How many requests came with an answer to its question.</summary>
        public int Answered => Volatile.Read(ref _answered);

        public static Challenger Start()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return new Challenger(port);
        }

        public void Dispose() => _listener.Close();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                try
                {
                    var context = await _listener.GetContextAsync().ConfigureAwait(false);
                    if (context.Request.Headers["Authorization"] is null)
                    {
                        context.Response.StatusCode = 401;
                        context.Response.AddHeader("WWW-Authenticate", "Basic realm=\"test\"");
                    }
                    else
                    {
                        Interlocked.Increment(ref _answered);
                    }

                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException or InvalidOperationException)
                {
                    // the listener was closed, or a client hung up
                }
            }
        }
    }
}

/// <summary>The SDK's read-only contract on a GitLab project.</summary>
[TestClass]
public class GitLabContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var fake = GitLabSeed.Lab();
        var source = new GitLabSource(GitLabSeed.Settings(fake.Server + "/anyfs/tools/app"), fake.StandIn());
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        return new SourceContractSetup(source, "files/e2e", "files/e2e/large.bin", GitLabSeed.Large);
    }
}
