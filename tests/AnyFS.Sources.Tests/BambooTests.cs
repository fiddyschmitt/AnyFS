using System.Text;
using System.Text.RegularExpressions;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using AnyFS.Sources.Atlassian;
using AnyFS.Sources.Atlassian.Bamboo;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.Tests;

/// <summary>A Bamboo server as the fake holds it (spec 7.12): the accounts, projects, plans, builds, logs and artifacts the tests read.</summary>
internal static class BambooSeed
{
    public const string Token = "bamboo-tester-token";
    public const string Password = "tester-password";

    public static readonly DateTimeOffset Day = new(2026, 10, 20, 9, 30, 0, TimeSpan.Zero);

    /// <summary>A megabyte and a bit, the same every time: the large artifact file.</summary>
    public static readonly byte[] Large = Enumerable.Range(0, (1 << 20) + 77).Select(i => (byte)(i * 13 % 251)).ToArray();

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>
    /// Two projects the tester sees (ANYFS with the plans Build the app and Docs, OPS with Deploy) and one hidden from them.
    /// Build the app: two jobs; build #1 successful with changes, a Jira issue, a folder artifact (one large file in it) and a
    /// one-file artifact; #2 failed; #3 still building; a branch feature-x with a build of its own. Docs is disabled and
    /// has never built.
    /// </summary>
    public static FakeBamboo Lab(string root = "/bamboo")
    {
        var fake = new FakeBamboo(root: root);
        fake.AddAccount("tester", "Test Er", Token, Password);
        fake.AddAccount("other", "Someone Else", "bamboo-other-token");

        var anyfs = fake.AddProject("ANYFS", "AnyFS Lab");
        anyfs.Description = "The lab's own project.";
        var build = fake.AddPlan(anyfs, "BUILD", "Build the app");
        build.Description = "Builds the app.";
        fake.AddJob(build, "JOB1", "Default Job", "Build");
        fake.AddJob(build, "TEST", "Test", "Test");

        var first = fake.AddBuild(build, "Successful", Day, Day.AddSeconds(42), b =>
        {
            b.Passed = 10;
            b.Skipped = 1;
            b.Changes.Add(new FakeBamboo.Change("Test Er", "a1b2c3d4e5f6a7b8c9d0", Day.AddHours(-1), "Add the guide\n\nWith *detail*.", ["docs/guide.md", "README.md"]));
            b.Issues.Add(("ANYFS-12", "https://jira.fake.test/jira/browse/ANYFS-12"));
        });
        var reports = fake.AddArtifact(first.JobRuns[0], "Reports");
        reports.Files["index.html"] = Bytes("<html><body><h1>Report</h1><a href=\"css/style.css\">style</a></body></html>\n");
        reports.Files["css/style.css"] = Bytes("body { color: black }\n");
        reports.Files["data/large.bin"] = Large;
        var binary = fake.AddArtifact(first.JobRuns[0], "Binary", singleFile: true);
        binary.Files["app.exe"] = [77, 90, 1, 2, 3];

        fake.AddBuild(build, "Failed", Day.AddDays(1), Day.AddDays(1).AddMinutes(3).AddSeconds(5), b =>
        {
            b.Passed = 8;
            b.Failed = 2;
            b.Reason = "Changes by <a href=\"" + fake.Server + "/browse/user/other\">Someone Else</a>";
        });
        fake.AddBuild(build, "Unknown", Day.AddDays(2), null, b => b.LifeCycle = "InProgress", "JOB1");

        var feature = fake.AddBranch(build, "feature-x", 12);
        fake.AddBuild(feature, "Successful", Day.AddDays(1), Day.AddDays(1).AddSeconds(30), jobs: "JOB1");

        var docs = fake.AddPlan(anyfs, "DOCS", "Docs");
        docs.Enabled = false;

        var ops = fake.AddProject("OPS", "Operations");
        var deploy = fake.AddPlan(ops, "DEPLOY", "Deploy");
        fake.AddJob(deploy, "JOB1", "Default Job");
        fake.AddBuild(deploy, "Successful", Day, Day.AddSeconds(10));

        var hidden = fake.AddProject("HIDDEN", "Hidden from the tester", "other");
        var secret = fake.AddPlan(hidden, "SECRET", "Secret");
        fake.AddJob(secret, "JOB1", "Default Job");
        fake.AddBuild(secret, "Successful", Day, Day.AddSeconds(10));
        return fake;
    }

    public static BambooSettings Settings(FakeBamboo fake, string path = "", string token = Token) => new()
    {
        Address = fake.Server + path,
        AccessToken = token,
        RefreshSeconds = 60,
        PlansAtATime = 2,
        RequestsPerPlan = 2,
    };
}

/// <summary>The Bamboo source against <see cref="FakeBamboo"/> (spec 7.12): the address, the sign-ins, the tree, the documents, the logs and artifacts, and the walk.</summary>
[TestClass]
public class BambooTests
{
    private const string Plan = "AnyFS Lab (ANYFS)/Build the app (ANYFS-BUILD)";

    private static async Task<BambooSource> StartAsync(FakeBamboo fake, BambooSettings settings, TestSourceContext? context = null, AtlassianStandIn? standIn = null)
    {
        var source = new BambooSource(settings, standIn ?? fake.StandIn());
        await source.InitialiseAsync(context ?? new TestSourceContext(), CancellationToken.None);
        return source;
    }

    private static async Task<List<string>> NamesAsync(ISource source, string path) => (await EntriesAsync(source, path)).Select(e => e.Name).ToList();

    private static async Task<List<VfsEntry>> EntriesAsync(ISource source, string path)
    {
        var entries = new List<VfsEntry>();
        await foreach (var e in source.ListAsync(path, CancellationToken.None))
        {
            entries.Add(e);
        }

        return entries;
    }

    private static async Task<byte[]> ReadAsync(ISource source, string path, long offset = 0)
    {
        await using var file = await source.OpenAsync(path, VfsOpenMode.Read, CancellationToken.None);
        var buffer = new byte[file.Length - offset];
        var read = await file.ReadFullyAsync(offset, buffer, CancellationToken.None);
        return buffer[..read];
    }

    private static async Task<string> TextAsync(ISource source, string path) => Encoding.UTF8.GetString(await ReadAsync(source, path));

    private static List<string> CountProgress(TestSourceContext context)
    {
        lock (context.Progress)
        {
            return context.Progress.Where(p => p.Message.StartsWith("Counting files", StringComparison.Ordinal)).Select(p => p.Message).ToList();
        }
    }

    // --- the address ---------------------------------------------------------------------------------------------------

    [TestMethod]
    [DataRow("", "Server", "")]
    [DataRow("allPlans.action", "Server", "")]
    [DataRow("browse", "Server", "")]
    [DataRow("browse/ANYFS", "Project", "ANYFS")]
    [DataRow("browse/anyfs-build", "Plan", "ANYFS-BUILD")]
    [DataRow("browse/ANYFS-BUILD/latest", "Plan", "ANYFS-BUILD")]
    [DataRow("browse/ANYFS-BUILD-12", "Plan", "ANYFS-BUILD")]
    [DataRow("browse/ANYFS-BUILD-JOB1", "Plan", "ANYFS-BUILD")]
    [DataRow("browse/ANYFS-BUILD-JOB1-12/log", "Plan", "ANYFS-BUILD")]
    [DataRow("browse/ANYFS-BUILD12", "Plan", "ANYFS-BUILD12")]
    [DataRow("chain/viewChain.action?planKey=ANYFS-BUILD", "Plan", "ANYFS-BUILD")]
    [DataRow("build/viewBuildResults.action?buildKey=ANYFS-BUILD&buildNumber=5", "Plan", "ANYFS-BUILD")]
    [DataRow("browse/project/ANYFS", "Project", "PROJECT")]
    public void TheAddressNamesTheScope(string rest, string kind, string value)
    {
        var address = AtlassianAddress.Candidates(new Uri("https://bamboo.example.com/" + rest)).First();
        var scope = BambooScope.From(address, out var problem);
        Assert.IsNotNull(scope, problem);
        Assert.AreEqual(kind, scope.Kind.ToString());
        Assert.AreEqual(value, scope.Value);
    }

    [TestMethod]
    public void AnAddressThatNamesNothingSaysWhat()
    {
        var address = AtlassianAddress.Candidates(new Uri("https://bamboo.example.com/admin/users")).First();
        Assert.IsNull(BambooScope.From(address, out var problem));
        StringAssert.Contains(problem, "a plan's");
        Assert.IsNull(BambooScope.From(AtlassianAddress.Candidates(new Uri("https://bamboo.example.com/browse/user/tester")).First(), out _), "a person's page");
    }

    [TestMethod]
    public async Task AnInstallationAtAContextPathIsFoundBelowTheHost()
    {
        var fake = BambooSeed.Lab();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD-2"));
        Assert.AreEqual("https://bamboo.fake.test/bamboo/", source.Session.Address.Base.AbsoluteUri);
        Assert.AreEqual("9.6.5", source.Session.Version);
        Assert.AreEqual(BambooScopeKind.Plan, source.Scope.Kind);
        Assert.AreEqual("ANYFS-BUILD", source.Scope.Value);
        Assert.AreEqual("tester", source.Session.User?.Name);
        Assert.AreEqual("Test Er", source.Session.User?.DisplayName);
    }

    [TestMethod]
    public async Task AConfluenceServerIsNamedForWhatItIs()
    {
        var confluence = new FakeConfluence("https://bamboo.fake.test", "/bamboo");
        confluence.AddAccount("tester", "Test Er", BambooSeed.Token);
        var source = new BambooSource(new BambooSettings { Address = confluence.Server, AccessToken = BambooSeed.Token }, confluence.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        StringAssert.Contains(ex.Message, "is Confluence, not Bamboo");
        await source.DisposeAsync();
    }

    // --- signing in ----------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task ARefusedTokenFailsForGood()
    {
        var fake = BambooSeed.Lab();
        var source = new BambooSource(BambooSeed.Settings(fake, token: "wrong"), fake.StandIn());
        var ex = await Assert.ThrowsExactlyAsync<SourceFailedException>(() => source.InitialiseAsync(new TestSourceContext(), CancellationToken.None));
        Assert.IsTrue(ex.Permanent);
        StringAssert.Contains(ex.Message, "refused the personal access token");
        await source.DisposeAsync();
    }

    [TestMethod]
    public async Task APasswordSignsInThroughBamboosOwnForm()
    {
        var fake = BambooSeed.Lab();
        fake.TwoStepLogin = false;
        var settings = new BambooSettings { Address = fake.Server, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = BambooSeed.Password };
        await using var source = await StartAsync(fake, settings);
        Assert.AreEqual("tester", source.Session.User?.Name);
        Assert.AreEqual(1, fake.Count("POST /bamboo/userlogin!doDefault.action"), string.Join("; ", fake.Requests));
        CollectionAssert.Contains(await NamesAsync(source, ""), "AnyFS Lab (ANYFS)");
    }

    [TestMethod]
    public async Task AWebSessionsCookiesSignIn()
    {
        var fake = BambooSeed.Lab();
        var settings = new BambooSettings { Address = fake.Server + "/browse/OPS", SignInMethod = AtlassianSignInChoices.WebSession };
        var standIn = fake.StandIn((_, _) => Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]));
        await using var source = await StartAsync(fake, settings, standIn: standIn);
        Assert.AreEqual("tester", source.Session.User?.Name);
        CollectionAssert.AreEqual(new[] { "Deploy (OPS-DEPLOY)" }, await NamesAsync(source, ""));
    }

    // --- the tree ------------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task TheServerShowsTheProjectsTheAccountCanSeeAndAPlanItsBuilds()
    {
        var fake = BambooSeed.Lab();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake));
        CollectionAssert.AreEqual(new[] { "AnyFS Lab (ANYFS)", "Operations (OPS)" }, await NamesAsync(source, ""), "the hidden project left out");
        CollectionAssert.AreEqual(new[] { "Build the app (ANYFS-BUILD)", "Docs (ANYFS-DOCS)" }, await NamesAsync(source, "AnyFS Lab (ANYFS)"));
        CollectionAssert.AreEqual(new[] { "plan.md", "#3 In progress", "#2 Failed", "#1 Successful", "branches" }, await NamesAsync(source, Plan), "newest build first");
        CollectionAssert.AreEqual(new[] { "plan.md", "branches" }, await NamesAsync(source, "AnyFS Lab (ANYFS)/Docs (ANYFS-DOCS)"), "a plan that never built");
        CollectionAssert.AreEqual(new[] { "feature-x (ANYFS-BUILD12)" }, await NamesAsync(source, Plan + "/branches"));
        CollectionAssert.AreEqual(new[] { "plan.md", "#1 Successful" }, await NamesAsync(source, Plan + "/branches/feature-x (ANYFS-BUILD12)"), "a branch has no branches of its own");
        var build = (await EntriesAsync(source, Plan)).Single(e => e.Name == "#1 Successful");
        Assert.IsTrue(build.IsDirectory);
        Assert.AreEqual(BambooSeed.Day.AddSeconds(42), build.Modified, "when it completed");
        Assert.AreEqual(BambooSeed.Day, build.Created, "when it started");
    }

    [TestMethod]
    public async Task APlanIsItsMarkdown()
    {
        var fake = BambooSeed.Lab();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake));
        Assert.AreEqual("# Build the app (ANYFS-BUILD)\n\n**Project:** AnyFS Lab (ANYFS)  \n**Kind:** Plan  \n**Enabled:** yes  \n**Web:** https://bamboo.fake.test/bamboo/browse/ANYFS-BUILD  \n\n---\n\nBuilds the app.\n",
            await TextAsync(source, Plan + "/plan.md"));
        StringAssert.Contains(await TextAsync(source, "AnyFS Lab (ANYFS)/Docs (ANYFS-DOCS)/plan.md"), "**Enabled:** no  \n");
        StringAssert.StartsWith(await TextAsync(source, Plan + "/branches/feature-x (ANYFS-BUILD12)/plan.md"), "# feature-x (ANYFS-BUILD12)\n\n**Project:** AnyFS Lab (ANYFS)  \n**Kind:** Plan branch  \n");
    }

    [TestMethod]
    public async Task ABuildIsItsMarkdownAndAFolderPerJob()
    {
        var fake = BambooSeed.Lab();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        CollectionAssert.AreEqual(new[] { "build.md", "Default Job", "Test" }, await NamesAsync(source, "#1 Successful"));

        var md = await TextAsync(source, "#1 Successful/build.md");
        StringAssert.StartsWith(md, "# #1 Build the app\n\n**Key:** ANYFS-BUILD-1  \n**State:** Successful  \n**Reason:** Manual run by [Test Er](https://bamboo.fake.test/bamboo/browse/user/tester)  \n**Started:** ");
        StringAssert.Contains(md, "**Took:** 42 s  \n**Tests:** 10 passed, 1 skipped  \n**Web:** https://bamboo.fake.test/bamboo/browse/ANYFS-BUILD-1  \n\n---\n\n## Jobs\n\n| Job | State | Started | Took | Artifacts |\n|---|---|---|---|---|\n| Default Job | Successful | ");
        StringAssert.Contains(md, " | 42 s | Reports, Binary |\n| Test | Successful | ");
        StringAssert.Contains(md, "\n## Changes\n\n### Test Er, ");
        StringAssert.Contains(md, " (a1b2c3d4e5f)\n\nAdd the guide\n\nWith *detail*.\n\n- docs/guide.md\n- README.md\n\n## Jira issues\n\n- [ANYFS-12](https://jira.fake.test/jira/browse/ANYFS-12)\n");

        var failed = await TextAsync(source, "#2 Failed/build.md");
        StringAssert.Contains(failed, "**State:** Failed  \n**Reason:** Changes by [Someone Else](https://bamboo.fake.test/bamboo/browse/user/other)  \n");
        StringAssert.Contains(failed, "**Took:** 3 min 5 s  \n**Tests:** 8 passed, 2 failed  \n");

        var building = await TextAsync(source, "#3 In progress/build.md");
        StringAssert.Contains(building, "**State:** In progress  \n");
        Assert.IsFalse(building.Contains("**Took:**", StringComparison.Ordinal), "not done yet");
        CollectionAssert.AreEqual(new[] { "build.md", "Default Job" }, await NamesAsync(source, "#3 In progress"), "the job that has run");
    }

    [TestMethod]
    public async Task AJobHoldsItsLogAndTheArtifactsItKept()
    {
        var fake = BambooSeed.Lab();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        CollectionAssert.AreEqual(new[] { "ANYFS-BUILD-JOB1-1.log", "artifacts" }, await NamesAsync(source, "#1 Successful/Default Job"));
        CollectionAssert.AreEqual(new[] { "ANYFS-BUILD-TEST-1.log" }, await NamesAsync(source, "#1 Successful/Test"), "no artifacts folder where the job kept none");
        var log = await TextAsync(source, "#1 Successful/Default Job/ANYFS-BUILD-JOB1-1.log");
        StringAssert.Contains(log, "Build AnyFS Lab - Build the app #1 (ANYFS-BUILD-JOB1-1) started building");
        StringAssert.Contains(log, "Finished building ANYFS-BUILD-JOB1-1. Successful.");
        Assert.AreEqual(Encoding.UTF8.GetByteCount(log), (await source.StatAsync("#1 Successful/Default Job/ANYFS-BUILD-JOB1-1.log", CancellationToken.None))!.Length, "sized by HEAD");

        CollectionAssert.AreEqual(new[] { "Reports", "app.exe" }, await NamesAsync(source, "#1 Successful/Default Job/artifacts"), "a folder of files, and a one-file artifact as its file");
        CollectionAssert.AreEqual(new[] { "css", "data", "index.html" }, await NamesAsync(source, "#1 Successful/Default Job/artifacts/Reports"), "folders first, from the page's links");
        CollectionAssert.AreEqual(new[] { "style.css" }, await NamesAsync(source, "#1 Successful/Default Job/artifacts/Reports/css"));
        Assert.AreEqual("body { color: black }\n", await TextAsync(source, "#1 Successful/Default Job/artifacts/Reports/css/style.css"));
        CollectionAssert.AreEqual(new byte[] { 77, 90, 1, 2, 3 }, await ReadAsync(source, "#1 Successful/Default Job/artifacts/app.exe"));
        Assert.AreEqual(BambooSeed.Large.Length, (await source.StatAsync("#1 Successful/Default Job/artifacts/Reports/data/large.bin", CancellationToken.None))!.Length);
        CollectionAssert.AreEqual(BambooSeed.Large, await ReadAsync(source, "#1 Successful/Default Job/artifacts/Reports/data/large.bin"));
        CollectionAssert.AreEqual(BambooSeed.Large[700_000..], await ReadAsync(source, "#1 Successful/Default Job/artifacts/Reports/data/large.bin", 700_000));
    }

    [TestMethod]
    public async Task AfterARestartAFileBambooServesIsOpenedFromTheKeptListingWithNothingElseAskedFor()
    {
        // The listings kept from the last run say where each file is and how long, but a file was opened by going
        // down from the root: the build asked for again, each folder of the artifact, and a HEAD for every file beside
        // the one wanted, once more in every run (the review of 21-Nov-2026, P12)
        var fake = BambooSeed.Lab();
        using var context = new TestSourceContext();
        var settings = BambooSeed.Settings(fake, "/browse/ANYFS-BUILD");
        await using (var first = await StartAsync(fake, settings, context))
        {
            await first.CountFilesAsync(CancellationToken.None);
            await UpstreamRequestRows.AllEndAsync(context);
        }

        var before = fake.Requests.Count;
        await using var second = await StartAsync(fake, settings, context);
        Assert.AreEqual("body { color: black }\n", await TextAsync(second, "#1 Successful/Default Job/artifacts/Reports/css/style.css"));
        CollectionAssert.AreEqual(BambooSeed.Large[700_000..], await ReadAsync(second, "#1 Successful/Default Job/artifacts/Reports/data/large.bin", 700_000));
        StringAssert.Contains(await TextAsync(second, "#1 Successful/Default Job/ANYFS-BUILD-JOB1-1.log"), "Finished building ANYFS-BUILD-JOB1-1. Successful.");
        CollectionAssert.AreEqual(new byte[] { 77, 90, 1, 2, 3 }, await ReadAsync(second, "#1 Successful/Default Job/artifacts/app.exe"));
        var asked = fake.Requests.Skip(before).ToList();
        Assert.AreEqual(0, asked.Count(r => r.StartsWith("HEAD ", StringComparison.Ordinal)), "sizes asked for: " + string.Join("; ", asked.Where(r => r.StartsWith("HEAD ", StringComparison.Ordinal))));
        var pages = asked.Where(r => r.Contains("/artifact/", StringComparison.Ordinal) && !r.EndsWith("style.css", StringComparison.Ordinal) && !r.EndsWith("large.bin", StringComparison.Ordinal) && !r.EndsWith("app.exe", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(0, pages.Count, "an artifact's folders asked for: " + string.Join("; ", pages));

        // what the listing does not name is looked for as before, and a file made from Bamboo's data is made as before
        await Assert.ThrowsExactlyAsync<VfsException>(() => ReadAsync(second, "#1 Successful/Default Job/artifacts/Reports/css/none.css"));
        StringAssert.Contains(await TextAsync(second, "#1 Successful/build.md"), "Successful");
    }

    [TestMethod]
    public async Task AFileWhoseLengthBambooDoesNotSayIsMeasuredAndNotShownEmpty()
    {
        // A file's size was what a HEAD said, and 0 where it said none: a server or a proxy that compresses as it sends
        // gives no length, a log is the first thing it compresses, and the log was then listed and read as empty (the
        // review of 21-Nov-2026, P12)
        var fake = BambooSeed.Lab();
        fake.SaysNoLength = url => url.AbsolutePath.EndsWith(".log", StringComparison.Ordinal) || url.AbsolutePath.EndsWith("/style.css", StringComparison.Ordinal);
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        const string log = "#1 Successful/Default Job/ANYFS-BUILD-JOB1-1.log";
        var listed = (await EntriesAsync(source, "#1 Successful/Default Job")).Single(e => e.Name == "ANYFS-BUILD-JOB1-1.log");
        Assert.IsTrue(listed.Length > 100, $"{listed.Length} bytes listed");
        var text = await TextAsync(source, log);
        StringAssert.Contains(text, "Finished building ANYFS-BUILD-JOB1-1. Successful.");
        Assert.AreEqual(Encoding.UTF8.GetByteCount(text), listed.Length, "the length it was measured to have");
        Assert.AreEqual(1, fake.Requests.Count(r => r.StartsWith("HEAD ", StringComparison.Ordinal) && r.EndsWith("ANYFS-BUILD-JOB1-1.log", StringComparison.Ordinal)), "asked by HEAD first, once");

        // an artifact's file the same; one whose length is said is not fetched to learn it
        Assert.AreEqual("body { color: black }\n".Length, (await source.StatAsync("#1 Successful/Default Job/artifacts/Reports/css/style.css", CancellationToken.None))!.Length);
        Assert.AreEqual("body { color: black }\n", await TextAsync(source, "#1 Successful/Default Job/artifacts/Reports/css/style.css"));
        var before = fake.Requests.Count;
        Assert.AreEqual(BambooSeed.Large.Length, (await source.StatAsync("#1 Successful/Default Job/artifacts/Reports/data/large.bin", CancellationToken.None))!.Length);
        Assert.AreEqual(0, fake.Requests.Skip(before).Count(r => r.StartsWith("GET ", StringComparison.Ordinal) && r.EndsWith("large.bin", StringComparison.Ordinal)), "its length came by HEAD");
    }

    // --- an artifact's kind, by its first byte --------------------------------------------------------------------------

    private const string Job = "#1 Successful/Default Job";
    private const string Artifacts = Job + "/artifacts";
    private const string OtherArtifacts = "#1 Successful/Test/artifacts";

    /// <summary>What the fake names a request for an artifact of the first build's first job: as <see cref="FakeAtlassian.Requests"/> has it.</summary>
    private static string AskFor(string artifact) => "GET /bamboo/browse/ANYFS-BUILD-JOB1-1/artifact/JOB1/" + artifact;

    /// <summary>
    /// The lab with a one-file artifact of a megabyte and a bit beside the two its first job kept (Installer: setup.bin),
    /// and two more one-file artifacts in the folder of its other job, Test, for a listing made later.
    /// </summary>
    private static FakeBamboo LabWithLargeFiles()
    {
        var fake = BambooSeed.Lab();
        var build = fake.BuildAt("ANYFS-BUILD", 1);
        fake.AddArtifact(build.JobRuns[0], "Installer", singleFile: true).Files["setup.bin"] = BambooSeed.Large;
        fake.AddArtifact(build.JobRuns[1], "Coverage", singleFile: true).Files["coverage.xml"] = BambooSeed.Bytes("<coverage/>\n");
        fake.AddArtifact(build.JobRuns[1], "Symbols", singleFile: true).Files["app.pdb"] = BambooSeed.Large;
        return fake;
    }

    /// <summary>The artifacts of the lab's two jobs as a listing shows them: a folder by its name and a slash, a file by its name and length.</summary>
    private static readonly string[] FirstJobs = ["Reports/", "app.exe 5", $"setup.bin {BambooSeed.Large.Length}"];

    private static readonly string[] OtherJobs = ["coverage.xml 12", $"app.pdb {BambooSeed.Large.Length}"];

    private static async Task<string[]> ShownAsync(ISource source, string path) => (await EntriesAsync(source, path)).Select(e => e.IsDirectory ? e.Name + "/" : $"{e.Name} {e.Length}").ToArray();

    [TestMethod]
    public async Task AnArtifactsKindIsAskedForByItsFirstByteAndAFileIsNotSentToLearnIt()
    {
        // Whether an artifact's address serves a page of files or a file is known once it answers, and it was asked for
        // whole to learn it: a file's bytes were sent and dropped unread, a megabyte of each at the most and the
        // connection for a longer one (the review of 21-Nov-2026, P12)
        var fake = LabWithLargeFiles();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        await NamesAsync(source, Job);
        var (asked, sent) = (fake.Requests.Count, fake.BodyBytes);
        var entries = await EntriesAsync(source, Artifacts);
        CollectionAssert.AreEqual(FirstJobs, await ShownAsync(source, Artifacts));

        var asks = fake.Requests.Skip(asked).ToList();
        Assert.IsTrue(fake.BodyBytes - sent < 2_000, $"{fake.BodyBytes - sent:N0} bytes sent to learn three artifacts' kinds, where the folder's page and a byte of each file do");
        Assert.AreEqual(3, asks.Count, "one request an artifact: " + string.Join("; ", asks));
        CollectionAssert.AreEquivalent(asks, fake.Ranged.ToList(), "each for its first byte");

        // the files are what they were: at the same addresses, read whole, and a folder's page read for its links
        Assert.AreEqual($"{fake.Server}/browse/ANYFS-BUILD-JOB1-1/artifact/JOB1/Installer/setup.bin", entries[2].Key);
        CollectionAssert.AreEqual(BambooSeed.Large, await ReadAsync(source, Artifacts + "/setup.bin"));
        CollectionAssert.AreEqual(new byte[] { 77, 90, 1, 2, 3 }, await ReadAsync(source, Artifacts + "/app.exe"));
        CollectionAssert.AreEqual(new[] { "css", "data", "index.html" }, await NamesAsync(source, Artifacts + "/Reports"));
    }

    [TestMethod]
    public async Task AFileWhoseSizeTheBuildDoesNotSayIsAsLongAsItsFirstBytesAnswerSays()
    {
        // The answer to a request for a file's first byte says how long the whole is. Where the build's result named no
        // size for an artifact, the file that had been dropped unread was asked about once more, by HEAD
        var fake = LabWithLargeFiles();
        fake.ArtifactSizesSaid = false;
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        await NamesAsync(source, Job);
        var asked = fake.Requests.Count;
        CollectionAssert.AreEqual(FirstJobs, await ShownAsync(source, Artifacts));
        var asks = fake.Requests.Skip(asked).ToList();
        Assert.AreEqual(3, asks.Count, "one request an artifact, and none by HEAD: " + string.Join("; ", asks));
        CollectionAssert.AreEqual(BambooSeed.Large, await ReadAsync(source, Artifacts + "/setup.bin"));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "the build says its artifacts' sizes")]
    [DataRow(false, DisplayName = "the build says no sizes")]
    public async Task AServerThatSendsTheWholeForAFirstByteIsTakenAsItWasBefore(bool sizesSaid)
    {
        // A server may keep to no range and send the whole (200). That is the answer that was asked for before, and it
        // is taken the same: the kind it names, a page read, a file dropped, a size the build did not say asked by
        // HEAD. Nothing is asked a second time, and the next artifact is asked for by its first byte again, which
        // costs such a server nothing more
        var fake = LabWithLargeFiles();
        fake.HonoursRanges = false;
        fake.ArtifactSizesSaid = sizesSaid;
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        await NamesAsync(source, Job);
        var (asked, sent) = (fake.Requests.Count, fake.BodyBytes);
        CollectionAssert.AreEqual(FirstJobs, await ShownAsync(source, Artifacts));

        var asks = fake.Requests.Skip(asked).ToList();
        CollectionAssert.AreEquivalent(asks.Where(r => r.StartsWith("GET ", StringComparison.Ordinal)).ToList(), fake.Ranged.ToList(), "each asked for by its first byte");
        Assert.AreEqual(3, asks.Count(r => r.StartsWith("GET ", StringComparison.Ordinal)), "one request an artifact, as before: " + string.Join("; ", asks));
        Assert.AreEqual(sizesSaid ? 0 : 2, asks.Count(r => r.StartsWith("HEAD ", StringComparison.Ordinal)), "and a file's size by HEAD where the build did not say it, as before: " + string.Join("; ", asks));
        Assert.IsTrue(fake.BodyBytes - sent > BambooSeed.Large.Length, "the files came whole, as they did");

        CollectionAssert.AreEqual(OtherJobs, await ShownAsync(source, OtherArtifacts));
        Assert.AreEqual(5, fake.Ranged.Count, "the next are asked for the same way");
        CollectionAssert.AreEqual(new byte[] { 77, 90, 1, 2, 3 }, await ReadAsync(source, Artifacts + "/app.exe"));
    }

    [TestMethod]
    public async Task APageSentInPartsIsAskedForWhole()
    {
        // A server may keep to ranges on the pages it shows too: the first byte of a folder's page says it is HTML, and
        // the page is what is wanted, so it is asked for whole, as it was. A file is still learnt from its first byte,
        // and a folder that a page links is a page for sure: asked for whole at once
        var fake = LabWithLargeFiles();
        fake.RangesOnPages = true;
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        await NamesAsync(source, Job);
        var (asked, sent) = (fake.Requests.Count, fake.BodyBytes);
        CollectionAssert.AreEqual(FirstJobs, await ShownAsync(source, Artifacts));

        var asks = fake.Requests.Skip(asked).ToList();
        Assert.AreEqual(2, asks.Count(r => r == AskFor("Reports")), "the page's first byte, then the page: " + string.Join("; ", asks));
        Assert.AreEqual(4, asks.Count, "and one request a file: " + string.Join("; ", asks));
        Assert.AreEqual(3, fake.Ranged.Count, "each artifact by its first byte");
        Assert.IsTrue(fake.BodyBytes - sent < 2_000, $"{fake.BodyBytes - sent:N0} bytes sent");

        CollectionAssert.AreEqual(new[] { "css", "data", "index.html" }, await NamesAsync(source, Artifacts + "/Reports"));
        CollectionAssert.AreEqual(new[] { "style.css" }, await NamesAsync(source, Artifacts + "/Reports/css"));
        Assert.AreEqual(3, fake.Ranged.Count, "a folder a page links is asked for whole: " + string.Join("; ", fake.Ranged));
        CollectionAssert.AreEqual(OtherJobs, await ShownAsync(source, OtherArtifacts));
        Assert.AreEqual(5, fake.Ranged.Count, "the next files by their first byte");
    }

    [TestMethod]
    public async Task AnArtifactThatIsAFileOfHtmlIsAskedForWholeAndShownAsItWas()
    {
        // The first byte of a file of HTML says HTML, as a page's does. It is asked for whole and read for its links,
        // which is what was done with it before: it shows as a folder of what it links below itself
        var fake = BambooSeed.Lab();
        fake.AddArtifact(fake.BuildAt("ANYFS-BUILD", 1).JobRuns[0], "Summary", singleFile: true).Files["summary.html"] = BambooSeed.Bytes("<html><body><a href=\"https://elsewhere.test/\">away</a></body></html>\n");
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        await NamesAsync(source, Job);
        var asked = fake.Requests.Count;
        CollectionAssert.AreEqual(new[] { "Reports/", "app.exe 5", "Summary/" }, await ShownAsync(source, Artifacts));
        var asks = fake.Requests.Skip(asked).ToList();
        Assert.AreEqual(2, asks.Count(r => r == AskFor("Summary/summary.html")), "its first byte, then the whole: " + string.Join("; ", asks));
        Assert.AreEqual(3, fake.Ranged.Count, "each artifact by its first byte");
        Assert.AreEqual(0, (await NamesAsync(source, Artifacts + "/Summary")).Count);
    }

    [TestMethod]
    [DataRow(302, DisplayName = "sent on elsewhere (302)")]
    [DataRow(307, DisplayName = "sent on to another host, as to a sign-in (307)")]
    [DataRow(400, DisplayName = "400")]
    [DataRow(401, DisplayName = "401, as to a sign-in that is not taken")]
    [DataRow(403, DisplayName = "403")]
    [DataRow(404, DisplayName = "404")]
    [DataRow(405, DisplayName = "405")]
    [DataRow(416, DisplayName = "416, of files that are not empty")]
    [DataRow(501, DisplayName = "501")]
    public async Task AServerThatRefusesAFirstByteIsAskedForTheWholeAndNotThatWayAgain(int status)
    {
        // What a Bamboo, or what stands in front of one, answers to a request with a Range is not known. One that
        // refuses it and gives the whole is asked for the whole, as it was before, and by no first byte again until
        // the source starts again. The first such request of a host goes alone, so the rest wait for what it finds, and
        // it is asked for whole whatever it came to: also where the refusal reads as a server that cannot be had (a
        // sign-in that is not taken, a request sent on to another host's sign-in)
        var fake = LabWithLargeFiles();
        fake.Fault = r => !r.Headers.ContainsKey("Range") ? null : status switch
        {
            302 => FakeAtlassian.Response.Redirect(fake.Server + "/browse/ANYFS-BUILD-1"),
            307 => new FakeAtlassian.Response(307, [], null, new Dictionary<string, string> { ["Location"] = "https://idp.fake.test/saml" }),
            401 => FakeAtlassian.Response.Message(401, "Client must be authenticated to access this resource."),
            _ => new FakeAtlassian.Response(status, "<html>No</html>"u8.ToArray(), "text/html"),
        };
        var log = new LineLogger();
        using var context = new TestSourceContext(logger: log);
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"), context);
        await NamesAsync(source, Job);
        var asked = fake.Requests.Count;
        CollectionAssert.AreEqual(FirstJobs, await ShownAsync(source, Artifacts));

        var asks = fake.Requests.Skip(asked).ToList();
        Assert.AreEqual(1, fake.Ranged.Count, "one request found it out, and the rest waited for it: " + string.Join("; ", fake.Ranged));
        Assert.AreEqual(4, asks.Count, "that one, and each artifact whole: " + string.Join("; ", asks));
        CollectionAssert.AreEqual(OtherJobs, await ShownAsync(source, OtherArtifacts));
        Assert.AreEqual(1, fake.Ranged.Count, "nothing more by a first byte: " + string.Join("; ", fake.Ranged));
        CollectionAssert.AreEqual(BambooSeed.Large, await ReadAsync(source, Artifacts + "/setup.bin"));
        Assert.AreEqual(1, log.Lines.Count(l => l.Contains("bamboo.fake.test refused a request for an artifact's first byte and gave the whole", StringComparison.Ordinal) && l.Contains("asked for whole from now on", StringComparison.Ordinal)), "said in the log, once: " + log);
    }

    [TestMethod]
    [DataRow("whole", DisplayName = "the whole file, called a part")]
    [DataRow("unnamed", DisplayName = "a byte, and no word of which")]
    [DataRow("unknown", DisplayName = "the first byte of a whole of unknown length")]
    [DataRow("second", DisplayName = "another byte than the first")]
    [DataRow("nothing", DisplayName = "a part with nothing in it")]
    [DataRow("unmeasured", DisplayName = "a part whose own length is not said, as one compressed on its way")]
    [DataRow("other", DisplayName = "the first byte of a whole of another length than the build says")]
    public async Task APartThatIsNotTheFirstByteOfAWholeOfKnownLengthIsNotTrusted(string part)
    {
        // A part is taken for the file's kind and length only where it is the one asked for: byte 0 to 0 of a whole
        // whose length it says, one byte long, and of a whole as long as the build says its artifact is, where it
        // says. Any other part is a server's own idea of ranges, or of another thing than the file: the address is
        // asked for whole, as it was before, and the server by no first byte again until the source starts again
        var fake = LabWithLargeFiles();
        fake.SaysNoLength = url => part == "unmeasured" && url.AbsolutePath.Contains("/artifact/", StringComparison.Ordinal);
        fake.Fault = r => !r.Headers.ContainsKey("Range") ? null : part switch
        {
            "whole" => new FakeAtlassian.Response(206, new byte[3000], "application/octet-stream", new Dictionary<string, string> { ["Content-Range"] = "bytes 0-2999/3000" }),
            "unnamed" => new FakeAtlassian.Response(206, new byte[1], "application/octet-stream"),
            "unknown" => new FakeAtlassian.Response(206, new byte[1], "application/octet-stream", new Dictionary<string, string> { ["Content-Range"] = "bytes 0-0/*" }),
            "second" => new FakeAtlassian.Response(206, new byte[1], "application/octet-stream", new Dictionary<string, string> { ["Content-Range"] = "bytes 1-1/3000" }),
            "nothing" => new FakeAtlassian.Response(206, [], "application/octet-stream", new Dictionary<string, string> { ["Content-Range"] = "bytes 0-0/3000" }),
            _ => new FakeAtlassian.Response(206, new byte[1], "application/octet-stream", new Dictionary<string, string> { ["Content-Range"] = "bytes 0-0/3000" }),
        };
        var log = new LineLogger();
        using var context = new TestSourceContext(logger: log);
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"), context);
        await NamesAsync(source, Job);
        var asked = fake.Requests.Count;
        CollectionAssert.AreEqual(FirstJobs, await ShownAsync(source, Artifacts), "as the whole answers say, not the parts");

        var asks = fake.Requests.Skip(asked).ToList();
        Assert.AreEqual(1, fake.Ranged.Count, "one request found it out, and the rest waited for it: " + string.Join("; ", fake.Ranged));
        Assert.AreEqual(4, asks.Count, "that one, and each artifact whole: " + string.Join("; ", asks));
        CollectionAssert.AreEqual(OtherJobs, await ShownAsync(source, OtherArtifacts));
        Assert.AreEqual(1, fake.Ranged.Count, "nothing more by a first byte: " + string.Join("; ", fake.Ranged));
        Assert.AreEqual(1, log.Lines.Count(l => l.Contains("bamboo.fake.test answered a request for an artifact's first byte with", StringComparison.Ordinal) && l.Contains("asked for whole from now on", StringComparison.Ordinal)), "said in the log, once: " + log);
    }

    [TestMethod]
    public async Task AnEmptyFileHasNoFirstByteAndIsAskedForWhole()
    {
        // A server that keeps to ranges answers 416 for the first byte of a file of none. The file's kind is on the
        // whole answer alone, so that is asked for, as it was; and the server answered rightly, so the next artifact is
        // asked for by its first byte still
        var fake = LabWithLargeFiles();
        fake.AddArtifact(fake.BuildAt("ANYFS-BUILD", 1).JobRuns[0], "Marker", singleFile: true).Files["done.flag"] = [];
        var log = new LineLogger();
        using var context = new TestSourceContext(logger: log);
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"), context);
        await NamesAsync(source, Job);
        var asked = fake.Requests.Count;
        CollectionAssert.AreEqual(FirstJobs.Append("done.flag 0").ToArray(), await ShownAsync(source, Artifacts));

        var asks = fake.Requests.Skip(asked).ToList();
        Assert.AreEqual(2, asks.Count(r => r == AskFor("Marker/done.flag")), "its first byte, which it has none of, then the whole: " + string.Join("; ", asks));
        Assert.AreEqual(4, fake.Ranged.Count, "each artifact by its first byte");
        CollectionAssert.AreEqual(OtherJobs, await ShownAsync(source, OtherArtifacts));
        Assert.AreEqual(6, fake.Ranged.Count, "and the next ones too: " + string.Join("; ", fake.Ranged));
        Assert.AreEqual(0, (await ReadAsync(source, Artifacts + "/done.flag")).Length);
        Assert.IsFalse(log.Lines.Any(l => l.Contains("asked for whole from now on", StringComparison.Ordinal)), "nothing is said against the server: " + log);
    }

    [TestMethod]
    [DataRow(403, DisplayName = "403")]
    [DataRow(404, DisplayName = "404")]
    public async Task AnAddressRefusedEitherWayFailsAsItDidAndSaysNothingOfTheServer(int status)
    {
        // An artifact that is not there, or not to this account, refuses its first byte and the whole alike. The
        // listing fails as it did, and that is no word on what the server makes of a range: the next artifacts are
        // asked for by their first byte still
        var fake = LabWithLargeFiles();
        fake.Fault = r => r.Url.AbsolutePath.EndsWith("/Installer/setup.bin", StringComparison.Ordinal) ? new FakeAtlassian.Response(status, "<html>No</html>"u8.ToArray(), "text/html") : null;
        var log = new LineLogger();
        using var context = new TestSourceContext(logger: log);
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"), context);
        await NamesAsync(source, Job);
        var failed = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, Artifacts));
        Assert.AreEqual(status == 404 ? VfsError.NotFound : VfsError.AccessDenied, failed.Error);
        Assert.AreEqual(2, fake.Requests.Count(r => r == AskFor("Installer/setup.bin")), "by its first byte, then whole");
        Assert.AreEqual(3, fake.Ranged.Count, "each artifact by its first byte: " + string.Join("; ", fake.Ranged));
        CollectionAssert.AreEqual(OtherJobs, await ShownAsync(source, OtherArtifacts));
        Assert.AreEqual(5, fake.Ranged.Count, "and the next ones too: " + string.Join("; ", fake.Ranged));
        Assert.IsFalse(log.Lines.Any(l => l.Contains("asked for whole from now on", StringComparison.Ordinal)), "nothing is said against the server: " + log);
    }

    [TestMethod]
    public async Task APageServedInPlaceOfAnArtifactIsTakenAsItWasBefore()
    {
        // Where a sign-in proxy stands in front of the server, a session that lapsed is answered with the proxy's
        // page, at 200, for the first byte as for the whole. It was read as the artifact's page before, an artifact
        // with nothing in it, and is still: one request, and no word on what the server makes of a range
        var fake = LabWithLargeFiles();
        fake.Fault = r => r.Url.AbsolutePath.EndsWith("/Installer/setup.bin", StringComparison.Ordinal) ? FakeAtlassian.Response.Html("<html><body><form action=\"/sso/login\">Sign in</form></body></html>") : null;
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        await NamesAsync(source, Job);
        var asked = fake.Requests.Count;
        CollectionAssert.AreEqual(new[] { "Reports/", "app.exe 5", "Installer/" }, await ShownAsync(source, Artifacts));
        var asks = fake.Requests.Skip(asked).ToList();
        Assert.AreEqual(3, asks.Count, "one request an artifact: " + string.Join("; ", asks));
        Assert.AreEqual(3, fake.Ranged.Count, "each by its first byte");
        CollectionAssert.AreEqual(OtherJobs, await ShownAsync(source, OtherArtifacts));
        Assert.AreEqual(5, fake.Ranged.Count, "and the next ones too");
    }

    [TestMethod]
    public async Task AServerThatDoesNotTakeTheSignInIsNotAskedForTheWholeAsWell()
    {
        // A sign-in the server no longer takes is refused for the whole as for the first byte, and a server that is not
        // there answers neither: the address is asked for once, as it was, and the listing fails as it did. (Once the
        // host's first request has been answered: that one is asked for whole whatever it came to, below)
        var fake = LabWithLargeFiles();
        fake.Fault = r => r.Url.AbsolutePath.EndsWith("/Installer/setup.bin", StringComparison.Ordinal) ? FakeAtlassian.Response.Message(401, "Client must be authenticated to access this resource.") : null;
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        CollectionAssert.AreEqual(OtherJobs, await ShownAsync(source, OtherArtifacts));
        await NamesAsync(source, Job);
        var failed = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, Artifacts));
        Assert.AreEqual(VfsError.Unavailable, failed.Error);
        Assert.AreEqual(1, fake.Ranged.Count(r => r == AskFor("Installer/setup.bin")), "asked for by its first byte");
        Assert.AreEqual(1, fake.Requests.Count(r => r == AskFor("Installer/setup.bin")), "and not a second time");
    }

    [TestMethod]
    public async Task AHostsFirstRequestIsAskedForWholeEvenWhereTheServerCannotBeHad()
    {
        // What reads as a server that cannot be had may be a host's answer to the Range alone, so the first request of
        // a host is asked for whole after it too, once. Where the whole fares the same, the listing fails as it did,
        // the requests after it are asked once each, and nothing is held against the host
        var fake = LabWithLargeFiles();
        var refusing = true;
        fake.Fault = r => refusing && r.Url.AbsolutePath.Contains("/artifact/TEST/", StringComparison.Ordinal) ? FakeAtlassian.Response.Message(401, "Client must be authenticated to access this resource.") : null;
        var log = new LineLogger();
        using var context = new TestSourceContext(logger: log);
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"), context);
        var failed = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, OtherArtifacts));
        Assert.AreEqual(VfsError.Unavailable, failed.Error);
        var asks = fake.Requests.Where(r => r.Contains("/artifact/TEST/", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(2, fake.Ranged.Count, "each of the two artifacts by its first byte: " + string.Join("; ", fake.Ranged));
        Assert.AreEqual(3, asks.Count, "and the first of them whole as well: " + string.Join("; ", asks));

        refusing = false;
        CollectionAssert.AreEqual(FirstJobs, await ShownAsync(source, Artifacts));
        Assert.AreEqual(5, fake.Ranged.Count, "the next are asked for by their first byte: " + string.Join("; ", fake.Ranged));
        Assert.IsFalse(log.Lines.Any(l => l.Contains("asked for whole from now on", StringComparison.Ordinal)), "nothing is said against the server: " + log);
    }

    [TestMethod]
    [DataRow("token", DisplayName = "a personal access token")]
    [DataRow("basic", DisplayName = "Basic authentication")]
    [DataRow("session", DisplayName = "a web session")]
    public async Task ArtifactsLinkedAtAnotherHostAreReadThereAndTheSignInStaysWithTheServer(string signIn)
    {
        // Bamboo names an artifact by a whole address, which need not be the server's own (a store of its own). The
        // request goes where the link says, and the sign-in stays with the server the source was given: the
        // token and the Basic credentials went on every request, whatever host it was for (the review of 21-Nov-2026,
        // R16). A session's cookie did not go there: the jar sends a cookie where the cookie says it is for, which
        // here is the server's host.
        var fake = BambooSeed.Lab();
        fake.ArtifactsElsewhere = true;
        var settings = BambooSeed.Settings(fake, "/browse/ANYFS-BUILD");
        AtlassianStandIn? standIn = null;
        if (signIn == "basic")
        {
            // no login form to post to, and Basic taken: the user name and password go as a header on every request
            fake.TwoStepLogin = false;
            fake.LoginForm = false;
            fake.BasicAllowed = true;
            settings = new BambooSettings { Address = settings.Address, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = BambooSeed.Password };
        }
        else if (signIn == "session")
        {
            settings = new BambooSettings { Address = settings.Address, SignInMethod = AtlassianSignInChoices.WebSession };
            standIn = fake.StandIn((_, _) => Task.FromResult<IReadOnlyList<SessionCookie>>([fake.SessionFor("tester")]));
        }

        await using var source = await StartAsync(fake, settings, standIn: standIn);
        const string artifacts = "#1 Successful/Default Job/artifacts";
        CollectionAssert.AreEqual(new[] { "Reports", "app.exe" }, await NamesAsync(source, artifacts));
        CollectionAssert.AreEqual(new[] { "css", "data", "index.html" }, await NamesAsync(source, artifacts + "/Reports"));
        Assert.AreEqual("body { color: black }\n", await TextAsync(source, artifacts + "/Reports/css/style.css"));
        CollectionAssert.AreEqual(new byte[] { 77, 90, 1, 2, 3 }, await ReadAsync(source, artifacts + "/app.exe"));

        var store = fake.ArtifactStoreRequests.ToList();
        Assert.IsTrue(store.Count >= 4, "the pages and the files, asked where they are linked: " + string.Join("; ", store));
        Assert.IsFalse(store.Any(r => r.EndsWith(']')), "a sign-in header went with a request to another host: " + string.Join("; ", store));
    }

    [TestMethod]
    [DataRow("token", DisplayName = "a personal access token")]
    [DataRow("basic", DisplayName = "Basic authentication")]
    public async Task LinksThatNameTheServerByAnotherNameAreAskedAtTheAddressItWasOpenedBy(string signIn)
    {
        // Bamboo writes its links from its base URL, which its administrator set and which may name the server otherwise
        // than the address typed here (another host name, a port behind a proxy). The sign-in goes to the address typed
        // and to no other host, so such a link left as given would be asked with no sign-in, of a name that may not
        // even answer from here. A log or an artifact of the server's own is asked at the address it was opened by.
        var fake = BambooSeed.Lab();
        fake.LinksByAnotherName = true;
        var settings = BambooSeed.Settings(fake, "/browse/ANYFS-BUILD");
        if (signIn == "basic")
        {
            fake.TwoStepLogin = false;
            fake.LoginForm = false;
            fake.BasicAllowed = true;
            settings = new BambooSettings { Address = settings.Address, SignInMethod = AtlassianSignInChoices.Password, Username = "tester", Password = BambooSeed.Password };
        }

        await using var source = await StartAsync(fake, settings);
        const string job = "#1 Successful/Default Job";
        CollectionAssert.AreEqual(new[] { "Reports", "app.exe" }, await NamesAsync(source, job + "/artifacts"));
        Assert.AreEqual("body { color: black }\n", await TextAsync(source, job + "/artifacts/Reports/css/style.css"));
        CollectionAssert.AreEqual(new byte[] { 77, 90, 1, 2, 3 }, await ReadAsync(source, job + "/artifacts/app.exe"));
        var log = (await NamesAsync(source, job)).Single(n => n.EndsWith(".log", StringComparison.Ordinal));
        Assert.IsTrue((await TextAsync(source, job + "/" + log)).Length > 0, "the job's log is read");
        Assert.AreEqual(0, fake.ArtifactStoreRequests.Count, "nothing is asked of the other name: " + string.Join("; ", fake.ArtifactStoreRequests));
    }

    [TestMethod]
    public void APagesLinksBelowItAreItsFilesAndFolders()
    {
        var page = new Uri("https://bamboo.example.com/bamboo/browse/A-B-JOB1-1/artifact/JOB1/Reports/");
        var html = "<html><body><a href=\"../\">Parent</a> <a href=\"css/\">css/</a> <a href=\"index.html\">index.html</a> <a href=\"data/large.bin\">deep</a> <a href=\"https://elsewhere.test/x\">away</a>"
            + " <a href=\"#top\">top</a> <a href=\"?C=M\">sort</a> <a href=\"/bamboo/browse/A-B-JOB1-1/artifact/JOB1/Reports/notes%20v2.txt\">absolute</a> <a href=\"INDEX.HTML\">again</a></body></html>";
        var entries = BambooSource.Linked(html, page).OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        CollectionAssert.AreEqual(new[] { "css", "data", "index.html", "notes v2.txt" }, entries.Select(e => e.Name).ToArray());
        Assert.IsTrue(entries[0].IsDirectory);
        Assert.IsTrue(entries[1].IsDirectory, "a link going deeper names a folder");
        Assert.IsFalse(entries[2].IsDirectory);
        Assert.AreEqual("https://bamboo.example.com/bamboo/browse/A-B-JOB1-1/artifact/JOB1/Reports/data/", entries[1].Url.AbsoluteUri);
        Assert.AreEqual("https://bamboo.example.com/bamboo/browse/A-B-JOB1-1/artifact/JOB1/Reports/notes%20v2.txt", entries[3].Url.AbsoluteUri);
    }

    [TestMethod]
    public async Task AnArtifactsPageTakesTheRoomOfThePageNotOfTheLongestOneRead()
    {
        // The page Bamboo shows for an artifact's folder is read for its links, four million characters of it at most. A
        // buffer of that size was made for every page, 8 MB however short the page, and a job's artifacts are read at
        // once (the review of 21-Nov-2026, N18)
        const int Artifacts = 16;
        var fake = BambooSeed.Lab();
        var run = fake.BuildAt("ANYFS-BUILD", 1).JobRuns[0];
        for (var n = 1; n <= Artifacts; n++)
        {
            var pack = fake.AddArtifact(run, $"Pack {n:00}");
            pack.Files["a.txt"] = BambooSeed.Bytes("a\n");
            pack.Files["b.txt"] = BambooSeed.Bytes("b\n");
        }

        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));

        // the job's folder and one page's links first: what any reading takes once is not what is measured
        await NamesAsync(source, "#1 Successful/Default Job");
        BambooSource.Linked("<html><body><a href=\"x.txt\">x</a></body></html>", new Uri("https://bamboo.example.com/a/"));

        var before = GC.GetTotalAllocatedBytes(precise: true);
        var names = await NamesAsync(source, "#1 Successful/Default Job/artifacts");
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Console.WriteLine($"{allocated / 1024:N0} KB allocated to read {Artifacts + 1} pages of links");
        Assert.AreEqual(Artifacts + 2, names.Count, "the sixteen, and the seed's two");
        Assert.IsTrue(allocated < 16L << 20, $"{allocated / (1 << 20):N0} MB allocated to read {Artifacts + 1} pages of links");
    }

    [TestMethod]
    public async Task APageIsReadWholeOrAsFarAsTheMostThatIsReadOfOne()
    {
        // longer than one filling of the room it is read through, and with a character of more than one byte (e acute)
        var e = (char)0xE9;
        var html = "<html><body>" + string.Concat(Enumerable.Range(0, 5_000).Select(n => $"<a href=\"caf{e}-{n}.txt\">caf{e} {n}</a>")) + "</body></html>";
        using var whole = new MemoryStream(Encoding.UTF8.GetBytes(html));
        Assert.AreEqual(html, await BambooSource.PageTextAsync(whole, 4 << 20, CancellationToken.None));

        // a page that is a file of its own (a report of hundreds of megabytes) is not read to its end for its links
        using var cut = new MemoryStream(Encoding.UTF8.GetBytes(html));
        Assert.AreEqual(html[..20_000], await BambooSource.PageTextAsync(cut, 20_000, CancellationToken.None));
        using var empty = new MemoryStream();
        Assert.AreEqual("", await BambooSource.PageTextAsync(empty, 20_000, CancellationToken.None));
    }

    [TestMethod]
    public async Task TheSettingsTurnOffLogsArtifactsAndBranches()
    {
        var fake = BambooSeed.Lab();
        var settings = BambooSeed.Settings(fake, "/browse/ANYFS-BUILD");
        settings.Logs = false;
        settings.PlanBranches = false;
        await using var source = await StartAsync(fake, settings);
        CollectionAssert.AreEqual(new[] { "plan.md", "#3 In progress", "#2 Failed", "#1 Successful" }, await NamesAsync(source, ""));
        CollectionAssert.AreEqual(new[] { "artifacts" }, await NamesAsync(source, "#1 Successful/Default Job"));
        Assert.IsNull(await source.StatAsync("branches", CancellationToken.None));

        var neither = BambooSeed.Settings(fake, "/browse/ANYFS-BUILD");
        neither.Logs = false;
        neither.Artifacts = false;
        await using var bare = await StartAsync(fake, neither);
        CollectionAssert.AreEqual(new[] { "build.md" }, await NamesAsync(bare, "#1 Successful"));
    }

    [TestMethod]
    public async Task BuildsKeptLimitsABusyPlanToItsNewest()
    {
        var fake = BambooSeed.Lab();
        var settings = BambooSeed.Settings(fake, "/browse/ANYFS-BUILD");
        settings.BuildsKept = 2;
        await using var source = await StartAsync(fake, settings);
        CollectionAssert.AreEqual(new[] { "plan.md", "#3 In progress", "#2 Failed", "branches" }, await NamesAsync(source, ""));
        Assert.IsTrue(fake.Requests.Any(r => r.Contains("/result/ANYFS-BUILD?", StringComparison.Ordinal) && r.Contains("max-results=2", StringComparison.Ordinal)), "asked for two");
        StringAssert.StartsWith(await TextAsync(source, "#1 Successful/build.md"), "# #1 Build the app\n", "an older build opens by its number all the same");
    }

    [TestMethod]
    public async Task ABuildIsFoundByItsNumberWhateverItsNameBecame()
    {
        var fake = BambooSeed.Lab();
        var settings = BambooSeed.Settings(fake, "/browse/ANYFS-BUILD");
        settings.RefreshSeconds = 1;
        await using var source = await StartAsync(fake, settings);
        CollectionAssert.Contains(await NamesAsync(source, ""), "#3 In progress");

        // the build finishes; the listing is kept as it was, and the name it gives opens the build as it is now
        var third = fake.BuildAt("ANYFS-BUILD", 3);
        third.State = "Successful";
        third.LifeCycle = "Finished";
        third.Completed = BambooSeed.Day.AddDays(2).AddSeconds(50);
        await Task.Delay(1200);
        CollectionAssert.Contains(await NamesAsync(source, ""), "#3 In progress");
        StringAssert.Contains(await TextAsync(source, "#3 In progress/build.md"), "**State:** Successful  \n");
        Assert.IsNull(await source.StatAsync("#7 Nothing", CancellationToken.None));

        // the walk renames it
        await source.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        var names = await NamesAsync(source, "");
        CollectionAssert.Contains(names, "#3 Successful");
        CollectionAssert.DoesNotContain(names, "#3 In progress");
    }

    // --- the walk ------------------------------------------------------------------------------------------------------

    [TestMethod]
    public async Task TheCountWalksEveryPlanWholeAndSaysHowFarItHasGot()
    {
        var fake = BambooSeed.Lab();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake), context);
        await source.CountFilesAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Complete, source.Counters.State);

        // Build the app: plan.md; #1 build.md, two logs, three files of Reports, app.exe; #2 build.md and two logs; #3 build.md and
        // a log; the branch's plan.md, build.md and log. Docs: plan.md. Deploy: plan.md, build.md and a log.
        Assert.AreEqual(1 + 7 + 3 + 2 + 3 + 1 + 3, source.Counters.FilesKnown);
        var said = CountProgress(context);
        Assert.AreEqual("Counting files: listing the plans", said[0]);
        Assert.AreEqual("Counting files: 1 of 3 plans", said[1]);
        Assert.AreEqual("Counting files: 3 of 3 plans", said[^1]);

        // every folder the walk went into answers from what it kept: a file's bytes are the one thing asked for
        var asked = fake.Requests.Count;
        StringAssert.Contains(await TextAsync(source, Plan + "/#2 Failed/Test/ANYFS-BUILD-TEST-2.log"), "Finished building ANYFS-BUILD-TEST-2. Failed.");
        CollectionAssert.AreEqual(new[] { "css", "data", "index.html" }, await NamesAsync(source, Plan + "/#1 Successful/Default Job/artifacts/Reports"));
        Assert.AreEqual(asked + 1, fake.Requests.Count, ListEverything.Since(fake.Requests, asked));
    }

    [TestMethod]
    public async Task AfterTheCountAPassOverEverythingAsksTheServerNothing()
    {
        var fake = BambooSeed.Lab();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake), context);
        await source.CountFilesAsync(CancellationToken.None);
        await UpstreamRequestRows.AllEndAsync(context);
        var before = fake.Requests.Count;
        var folders = await ListEverything.OfAsync(source);
        Assert.IsTrue(folders > 15, folders.ToString());
        Assert.AreEqual(before, fake.Requests.Count, "asked for after the walk: " + ListEverything.Since(fake.Requests, before));
    }

    [TestMethod]
    public async Task AWalkOverAQuietServerAsksTheListingsAloneAndANewBuildShowsAfterTheNextWalk()
    {
        var fake = BambooSeed.Lab();
        var settings = BambooSeed.Settings(fake);
        settings.RefreshSeconds = 1;
        await using var source = await StartAsync(fake, settings);
        await source.CountFilesAsync(CancellationToken.None);
        await Task.Delay(1200);

        // the projects, their plans, each plan's and branch's builds, each plan's branches: no build read again, no file asked for
        var before = fake.Requests.Count;
        await source.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        var walk = fake.Requests.Skip(before).ToList();
        var listings = new Regex(@"/rest/api/latest/(project\?|project/[^/?]+\?expand=plans|result/[A-Z0-9-]+\?expand=results|plan/[^/?]+/branch\?)");
        Assert.IsTrue(walk.All(r => listings.IsMatch(r)), "not a listing: " + string.Join("; ", walk.Where(r => !listings.IsMatch(r))));
        Assert.AreEqual(1 + 2 + 4 + 3, walk.Distinct().Count(), string.Join("; ", walk));

        // a new build: the next walk reads it, and it alone
        var plan = fake.PlanAt("ANYFS-BUILD");
        fake.AddBuild(plan, "Successful", BambooSeed.Day.AddDays(3), BambooSeed.Day.AddDays(3).AddSeconds(20), jobs: "JOB1");
        await Task.Delay(1200);
        CollectionAssert.DoesNotContain(await NamesAsync(source, Plan), "#4 Successful", "kept as it was until the walk");
        before = fake.Requests.Count;
        await source.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        CollectionAssert.Contains(await NamesAsync(source, Plan), "#4 Successful");
        CollectionAssert.AreEqual(new[] { "build.md", "Default Job" }, await NamesAsync(source, Plan + "/#4 Successful"));
        var builds = fake.Requests.Skip(before).Where(r => Regex.IsMatch(r, @"/result/[A-Z0-9-]+-\d+\?")).ToList();
        Assert.AreEqual(1, builds.Count, string.Join("; ", builds));
        StringAssert.Contains(builds[0], "/result/ANYFS-BUILD-4?");
    }

    [TestMethod]
    public async Task AListingPastAPageFollowsTheStartIndex()
    {
        var fake = BambooSeed.Lab();
        fake.PageLimit = 2;
        for (var i = 0; i < 5; i++)
        {
            fake.AddProject($"P{i}", $"Project {i}");
        }

        await using var source = await StartAsync(fake, BambooSeed.Settings(fake));
        Assert.AreEqual(7, (await NamesAsync(source, "")).Count);
        Assert.AreEqual(4, fake.Count("/rest/api/latest/project?"), "four pages of two");
    }

    [TestMethod]
    public async Task EveryRequestOfTheServerIsARowThatEnds()
    {
        var fake = BambooSeed.Lab();
        using var context = new TestSourceContext();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake), context);
        await source.CountFilesAsync(CancellationToken.None);
        await UpstreamRequestRows.AllEndAsync(context);
        Assert.IsTrue(fake.Requests.Count > 0);
        Assert.AreEqual(fake.Requests.Count, context.UpstreamRequests.Requests.Count, "every one the server saw, and no more");
        Assert.IsTrue(context.UpstreamRequests.Requests.All(r => r.Answer is not null));
    }

    [TestMethod]
    public async Task AThrottledAnswerIsWaitedForAndTheRequestMadeAgain()
    {
        var fake = BambooSeed.Lab();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        fake.ThrottleNext = 1;
        CollectionAssert.Contains(await NamesAsync(source, ""), "#1 Successful");
        Assert.IsTrue(fake.Count("/result/ANYFS-BUILD?") >= 2, "the refused request made again: " + string.Join("; ", fake.Requests));
    }

    [TestMethod]
    public async Task AFolderWhoseListingFailedStaysSoUntilTheNextWalk()
    {
        var fake = BambooSeed.Lab();
        await using var source = await StartAsync(fake, BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"));
        var failing = true;
        var asked = 0;
        fake.Fault = r =>
        {
            if (failing && r.Url.AbsolutePath.EndsWith("/result/ANYFS-BUILD-1", StringComparison.Ordinal))
            {
                asked++;
                return FakeAtlassian.Response.Html("<html>busy</html>");
            }

            return null;
        };
        var first = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, "#1 Successful"));
        Assert.AreEqual(VfsError.Unavailable, first.Error);
        var times = asked;
        Assert.IsTrue(times > 0);
        failing = false;
        var again = await Assert.ThrowsExactlyAsync<VfsException>(async () => await NamesAsync(source, "#1 Successful"));
        Assert.AreEqual(first.Message, again.Message, "answered at once as it failed");
        Assert.AreEqual(times, asked, "nothing asked");

        await source.WalkAsync(new SourceCounters(), full: true, CancellationToken.None);
        CollectionAssert.Contains(await NamesAsync(source, "#1 Successful"), "build.md");
    }

    // --- the settings and the Test button -------------------------------------------------------------------------------

    [TestMethod]
    public void ThePluginNamesValidatesAndShowsTheSignInsFields()
    {
        var plugin = new BambooPlugin();
        var settings = new BambooSettings { Address = "not an address", AccessToken = "t", BuildsKept = 0, PlansAtATime = 65, RequestsPerPlan = 0, RefreshSeconds = -1 };
        CollectionAssert.AreEquivalent(new[] { "Address", "BuildsKept", "PlansAtATime", "RequestsPerPlan", "RefreshSeconds" }, plugin.Validate(settings).Select(p => p.Property).ToList());
        Assert.IsFalse(plugin.Validate(new BambooSettings { Address = "https://bamboo.example.com/browse/ABC-DEF", AccessToken = "t" }).Any(m => m.IsError));
        Assert.AreEqual("ABC-DEF (bamboo.example.com)", plugin.SuggestName(new BambooSettings { Address = "https://bamboo.example.com/browse/ABC-DEF-12" }));
        Assert.AreEqual("ABC (bamboo.example.com)", plugin.SuggestName(new BambooSettings { Address = "https://bamboo.example.com/browse/ABC" }));
        Assert.AreEqual("bamboo.example.com", plugin.SuggestName(new BambooSettings { Address = "https://bamboo.example.com/allPlans.action" }));

        var s = new BambooSettings { Address = "https://bamboo.example.com/browse/ABC/", SignInMethod = AtlassianSignInChoices.Password };
        plugin.NormaliseSettings(s);
        Assert.AreEqual("https://bamboo.example.com/browse/ABC", s.Address);
        Assert.IsTrue(plugin.IsVisible(s, nameof(BambooSettings.Username)));
        Assert.IsFalse(plugin.IsVisible(s, nameof(BambooSettings.AccessToken)));
        using var icon = plugin.OpenIcon();
        Assert.IsNotNull(icon);
        Assert.AreEqual("3 min 5 s", BambooDocuments.Took(185));
        Assert.AreEqual("2 h 10 min", BambooDocuments.Took(7_830));
    }

    [TestMethod]
    public async Task TheTestSaysWhoAndWhat()
    {
        var fake = BambooSeed.Lab();
        var result = await BambooPlugin.TestAsync(BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "(Bamboo 9.6.5) as Test Er (tester) with a personal access token");
        StringAssert.Contains(result.Message, "the plan Build the app (ANYFS-BUILD) of AnyFS Lab");

        result = await BambooPlugin.TestAsync(BambooSeed.Settings(fake), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        Assert.IsTrue(result.Success, result.Message);
        StringAssert.Contains(result.Message, "the 2 projects you can see");

        result = await BambooPlugin.TestAsync(BambooSeed.Settings(fake, "/browse/NOPE"), new Progress<string>(), fake.StandIn(), CancellationToken.None);
        Assert.IsFalse(result.Success);
        StringAssert.Contains(result.Message, "no project NOPE");
    }
}

/// <summary>The SDK's contract for a read-only source, against the fake server.</summary>
[TestClass]
public class BambooContractTests : SourceContractTests
{
    protected override async Task<SourceContractSetup> SetUpAsync()
    {
        var fake = BambooSeed.Lab();
        var source = new BambooSource(BambooSeed.Settings(fake, "/browse/ANYFS-BUILD"), fake.StandIn());
        await source.InitialiseAsync(new TestSourceContext(), CancellationToken.None);
        return new SourceContractSetup(source, "#1 Successful/Default Job/artifacts/Reports/data", "#1 Successful/Default Job/artifacts/Reports/data/large.bin", BambooSeed.Large);
    }
}
