using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnyFS.Sdk;
using AnyFS.Sources.Common;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.Atlassian.Jira;

/// <summary>
/// A Jira server, project, saved filter, board or query (type <c>jira</c>, spec 7.10), read-only: a folder per project, a
/// folder per issue with its own file named by its key, <c>ABC-123.md</c> (fields, description and comments as Markdown),
/// and its attachments. Names are compared in either case, as Windows does. Folder listings are kept (the SDK's
/// <see cref="KeptListings"/>), and a change shows when a walk comes to it: the walks go through the folders opened, or
/// with "Count files on start" through the whole tree, a project's issues in bulk; a project whose newest change and issue
/// count have not moved is kept as it was. A folder whose listing failed stays so until the next walk.
/// </summary>
public sealed class JiraSource : SourceBase, ICountable
{
    // the tile follows the requests made of the server, which the client tells of as they go, not the calls made of the
    // source: one of those may ask nothing, and may hand back a file whose bytes are asked for only later
    protected override bool HealthFollowsCalls => false;

    // whole issues a search request carries at most (rendered text and comments make a hundred a few megabytes at most)
    private const int IssuesPerRequest = 100;

    // issue heads (key, summary, times) a request carries: Jira's own cap, jira.search.views.default.max
    private const int HeadsPerRequest = 1000;

    private static readonly string[] AllFields = ["*all"];
    private static readonly string[] HeadFields = ["summary", "created", "updated"];

    private readonly JiraSettings _settings;
    private readonly AtlassianStandIn? _standIn;
    private readonly CancellationTokenSource _stopping = new();

    // whole issues asked for at once: as many as this server answers in a few seconds
    private readonly RequestSizer _wholeIssues = new(smallest: 1, start: 10, largest: IssuesPerRequest);
    private AtlassianSession? _session;
    private AtlassianApi? _api;
    private RequestCache? _cache;
    private KeptListings? _kept;
    private SpoolCache? _spool;
    private JiFolder? _root;

    public JiraSource(JiraSettings settings)
        : this(settings, standIn: null)
    {
    }

    internal JiraSource(JiraSettings settings, AtlassianStandIn? standIn)
    {
        _settings = settings;
        _standIn = standIn;
    }

    public override SourceCapabilities Capabilities => new(CanWrite: false, CaseInsensitive: true);

    internal JiraSettings Settings => _settings;

    internal AtlassianApi Api => _api ?? throw VfsException.Unavailable("Jira is not signed in to yet");

    internal AtlassianSession Session => _session ?? throw new InvalidOperationException("the source has not started");

    /// <summary>What the address names, once started.</summary>
    internal JiraScope Scope { get; private set; } = JiraScope.Server;

    private RequestCache Cache => _cache ?? throw VfsException.Unavailable("Jira is not signed in to yet");

    private KeptListings Kept => _kept ?? throw VfsException.Unavailable("Jira is not signed in to yet");

    private SpoolCache Spool => _spool ?? throw VfsException.Unavailable("Jira is not signed in to yet");

    private TimeSpan Refresh => _settings.Refresh > TimeSpan.Zero ? _settings.Refresh : TimeSpan.FromSeconds(2);

    /// <summary>The installation's address (its base, with a slash at the end), for the documents' links.</summary>
    internal Uri Installation => Session.Address.Base;

    protected override async Task OnInitialiseAsync(CancellationToken ct)
    {
        _session = new AtlassianSession(AtlassianProduct.Jira, _settings, Logger, _standIn, Context.Secrets, Context.UpstreamWatcher);
        await _session.SignInAsync(interactive: Context.Attended, message => Context.ReportProgress(message), ct).ConfigureAwait(false);

        // "Requests at a time" is 1 to 64 (the client itself takes more: Bitbucket's and Bamboo's two settings multiplied)
        _api = new AtlassianApi(_session, Math.Clamp(_settings.Concurrency, 1, 64), Logger);
        _api.TellHealth(MarkHealthy, MarkDegraded);
        _cache = new RequestCache(_stopping.Token, _standIn?.AnswersKept ?? RequestCache.DefaultMaxBytes);
        _spool = new SpoolCache(Path.Combine(Context.CacheDirectory, "spool"), logger: Logger);

        Scope = JiraScope.From(_session.Address, out var problem) ?? throw new SourceFailedException(problem!, permanent: true);
        Context.ReportProgress(Scope.Kind == JiraScopeKind.Server ? $"Opening {_session.Address.Base.Host}" : $"Opening the {Scope.Kind.ToString().ToLowerInvariant()} {Scope.Value}");
        try
        {
            _root = await RootAsync(Scope, ct).ConfigureAwait(false);
        }
        catch (VfsException ex)
        {
            // a query Jira will not run (400) is as final as an address it refuses: the host is not to sign in again and again for it
            throw new SourceFailedException($"Opening the {Scope.Kind.ToString().ToLowerInvariant()} {Scope.Value}: {ex.Message}", permanent: ex.Error is VfsError.AccessDenied or VfsError.NotFound || AtlassianApi.IsRejected(ex), ex);
        }

        // the walk may have all of "Requests at a time" in flight (until 5-Nov-2026 half, the rest kept back for browsing, which
        // the API's gate shares out anyway)
        var walking = Math.Clamp(_settings.Concurrency, 1, 64);

        // for the same installation, account and scope, the same settings that shape the tree, and the same documents
        // (a file's size is a fact about how it is written)
        _keptKey = $"{_session.Address.Server}|{_session.User?.Name}|{Scope.Kind}:{Scope.Value}|{_settings.Shape}|md{JiraDocuments.Format}";
        _kept = new KeptListings(ListFolderAsync, Counters, Logger, new KeptListingsOptions
        {
            Keep = _settings.Keeps,
            Unsaved = why =>
            {
                Volatile.Write(ref _listingsUnkept, why is not null);
                HoldDegraded("listings", why);
            },
            UnkeptFor = TimeSpan.Zero,
            WalkEvery = _settings.WalkEvery,
            Parallelism = walking,
            MaxInFlight = walking,
            ListTree = ListTreeAsync,
            ChangesOf = ChangesOfAsync,
            StampOf = StampAsync,
            KeepFailures = true,
            Name = "jira",

            // the listings last run saw open at once at the next start
            SaveTo = Path.Combine(Context.StateDirectory, "listings.json.gz"),
            SaveKey = _keptKey,
        });

        // and when each folder of issues was last read, so what changed since is all the first walk asks for
        if (_settings.Keeps && JiraTreeReads.Load(TreeReadsFile, _keptKey) is { } reads)
        {
            foreach (var (folder, read) in reads)
            {
                _treeReads[folder] = read;
            }
        }

        _session.Renewed += _kept.Cache.ForgetFailures;
        _kept.StartWalksOfHeld();
        Logger.LogInformation("jira: serving {Scope} {Value} on {Server} as {User}", Scope.Kind.ToString().ToLowerInvariant(), Scope.Value, _session.Address.Server, _session.User?.Name);
    }

    /// <summary>The folder the scope is: the server's projects, a project, or the issues a filter, board or query finds.</summary>
    private async Task<JiFolder> RootAsync(JiraScope scope, CancellationToken ct)
    {
        switch (scope.Kind)
        {
            case JiraScopeKind.Project:
                using (var project = await Api.FindAsync($"project/{Uri.EscapeDataString(scope.Value)}", ct).ConfigureAwait(false)
                    ?? throw new VfsException(VfsError.NotFound, $"Jira has no project {scope.Value} that {Session.User?.Name} can browse"))
                {
                    return new JiraProjectFolder(JiraProject.Parse(project.RootElement), "");
                }

            case JiraScopeKind.Filter:
                return new JiraQueryRoot(await AskedAsync(await FilterJqlAsync(Api, scope.Value, ct).ConfigureAwait(false), ct).ConfigureAwait(false));

            case JiraScopeKind.Board:
                return new JiraQueryRoot(await AskedAsync(await BoardJqlAsync(Api, scope.Value, ct).ConfigureAwait(false), ct).ConfigureAwait(false));

            case JiraScopeKind.Jql:
                return new JiraQueryRoot(await AskedAsync(scope.Value, ct).ConfigureAwait(false));

            default:
                return new JiraServerRoot();
        }
    }

    /// <summary>
    /// A query asked of Jira once, so one it cannot run fails the start here in Jira's own words: a saved filter's and a
    /// board's as well as one in the address. Theirs were first asked by a listing, with the source started and saying
    /// Ready (the review of 21-Nov-2026, R16's rest).
    /// </summary>
    private async Task<string> AskedAsync(string jql, CancellationToken ct)
    {
        using (await SearchPageAsync(jql, [], 0, null, validate: true, ct).ConfigureAwait(false))
        {
            return jql;
        }
    }

    /// <summary>A board's query, which is its filter's (asked through <paramref name="api"/>: the settings' Test asks before there is a source).</summary>
    internal static async Task<string> BoardJqlAsync(AtlassianApi api, string id, CancellationToken ct)
    {
        using var board = await api.GetAsync(new Uri(api.Address.Base, $"rest/agile/1.0/board/{id}/configuration"), $"the board {id}", ct).ConfigureAwait(false);
        var filter = board.RootElement.Obj("filter").Str("id") ?? throw new VfsException(VfsError.NotFound, $"the board {id} names no filter");
        return await FilterJqlAsync(api, filter, ct).ConfigureAwait(false);
    }

    private static async Task<string> FilterJqlAsync(AtlassianApi api, string id, CancellationToken ct)
    {
        using var filter = await api.GetAsync($"filter/{id}", ct).ConfigureAwait(false);
        return filter.RootElement.Str("jql") ?? throw new VfsException(VfsError.NotFound, $"the filter {id} has no query");
    }

    /// <summary>A condition narrowed by the settings: done issues left out with "Open issues only".</summary>
    internal string Narrowed(string condition)
        => !_settings.OpenOnly ? condition : condition.Length == 0 ? "statusCategory != Done" : $"{condition} AND statusCategory != Done";

    // --- the VFS -------------------------------------------------------------------------------------------------------

    public override async IAsyncEnumerable<VfsEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var entry in await Kept.Cache.GetAsync(VfsPath.Normalize(path), ct).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    /// <summary>A file or folder from its folder's listing (kept, or asked for), the root as it is.</summary>
    public override async Task<VfsEntry?> StatAsync(string path, CancellationToken ct)
    {
        var normalized = VfsPath.Normalize(path);
        if (normalized.Length == 0)
        {
            return (_root ?? throw VfsException.Unavailable("Jira is not signed in to yet")).Entry;
        }

        using var opening = _readAhead.ForOneThing();
        return await Kept.Cache.StatAsync(normalized, ct, StringComparison.OrdinalIgnoreCase).ConfigureAwait(false);
    }

    /// <summary>A folder's listing from Jira, through the caches below (what <see cref="KeptListings"/> keeps).</summary>
    private async IAsyncEnumerable<VfsEntry> ListFolderAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        var node = await ResolveAsync(path, ct).ConfigureAwait(false);
        if (node is not JiFolder folder)
        {
            throw VfsException.NotADirectory(path);
        }

        foreach (var child in await Guard(() => folder.ListAsync(this, ct)).ConfigureAwait(false))
        {
            yield return child.Entry;
        }
    }

    public override async Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct)
    {
        if (mode.IsWrite())
        {
            throw VfsException.NotSupported("writing to Jira");
        }

        using var opening = _readAhead.ForOneThing();
        var node = await ResolveAsync(path, ct).ConfigureAwait(false);
        return node is JiFile file ? await Guard(() => file.OpenAsync(this, ct)).ConfigureAwait(false) : throw VfsException.IsADirectory(path);
    }

    /// <summary>The node at <paramref name="path"/>, found a folder at a time from the root (an issue by its key, not by listing its project).</summary>
    private async Task<JiNode> ResolveAsync(string path, CancellationToken ct)
    {
        JiNode node = _root ?? throw VfsException.Unavailable("Jira is not signed in to yet");
        var normalized = VfsPath.Normalize(path);
        if (normalized.Length == 0)
        {
            return node;
        }

        foreach (var segment in VfsPath.Split(normalized))
        {
            if (node is not JiFolder folder)
            {
                throw VfsException.NotADirectory(path);
            }

            node = await Guard(() => folder.FindAsync(this, segment, ct)).ConfigureAwait(false) ?? throw VfsException.NotFound(path);
        }

        return node;
    }

    // --- what the folders ask for --------------------------------------------------------------------------------------

    /// <summary>Every project the account can browse, by name (archived ones left out, as Jira lists them).</summary>
    internal Task<List<JiraProject>> ProjectsAsync(CancellationToken ct)
        => Cache.GetAsync("projects", Refresh, async c =>
        {
            using var doc = await Api.GetAsync("project", c).ConfigureAwait(false);
            var projects = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().Select(JiraProject.Parse).Where(p => p.Key.Length > 0).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key, StringComparer.Ordinal).ToList()
                : [];
            Logger.LogInformation("jira: {User} can browse {Count:N0} projects", Session.User?.Name, projects.Count);
            return projects;
        }, ct);

    /// <summary>A project's <c>project.md</c> (its components and versions: the project call, once a refresh interval).</summary>
    internal async Task<JiNode> ProjectFileAsync(string key, CancellationToken ct)
    {
        var (bytes, modified) = await Cache.GetAsync($"project:{key}", Refresh, async c =>
        {
            using var doc = await Api.GetAsync($"project/{Uri.EscapeDataString(key)}", c).ConfigureAwait(false);
            return new Tuple<byte[], DateTimeOffset?>(JiraDocuments.Project(doc.RootElement, Installation), null);
        }, ct).ConfigureAwait(false);
        return new JiText(JiraDocuments.ProjectFile, bytes, modified);
    }

    /// <summary>The keys, summaries and times of the issues a condition finds, by number: a thousand a request, by id.</summary>
    internal Task<List<JiraIssueHead>> IssueHeadsAsync(string condition, CancellationToken ct)
        => Cache.GetAsync($"heads:{condition}", Refresh, async c =>
        {
            var heads = new List<JiraIssueHead>();
            await foreach (var (issue, _) in SearchAsync(condition, HeadFields, full: false, HeadsPerRequest, c).ConfigureAwait(false))
            {
                heads.Add(JiraIssueHead.Parse(issue));
            }

            return heads;
        }, ct);

    /// <summary>
    /// An issue whole (every field, Jira's rendering of its text, the fields' names), kept a refresh interval: read alone,
    /// unless a client is going straight through a project's folders (<see cref="ReadAhead"/>), when the issues numbered around
    /// it come with it in one search, as many as the server answers in a few seconds (<see cref="_wholeIssues"/>). Null for an
    /// issue that is not there (or not to this account).
    /// </summary>
    internal async Task<JiraIssue?> IssueAsync(string key, CancellationToken ct)
    {
        if (Fresh(key) is { } kept)
        {
            return kept;
        }

        if (JiraScope.IssueKey().Match(key) is { Success: true } match && long.TryParse(match.Groups["number"].Value, out var number))
        {
            var project = match.Groups["project"].Value.ToUpperInvariant();
            if (_readAhead.Wanted(project))
            {
                var size = _wholeIssues.Size;
                var first = (number - 1) / size * size + 1;
                await _readAhead.ReadAsync($"{project}:{first}:{size}", () => ReadAroundAsync(project, first, first + size - 1), ct).ConfigureAwait(false);
                if (Fresh(key) is { } around)
                {
                    return around;
                }
            }
        }

        return await Cache.GetAsync(IssueKey(key), Refresh, async c =>
        {
            using var doc = await Api.FindAsync($"issue/{Uri.EscapeDataString(key)}?expand=renderedFields,names&fields=*all", c).ConfigureAwait(false);
            return new Box<JiraIssue?>(doc is null ? null : JiraIssue.Parse(doc.RootElement));
        }, ct).ConfigureAwait(false) is { Value: { } read } ? read : null;
    }

    /// <summary>The issues numbered <paramref name="first"/> to <paramref name="last"/> in a project, read whole in one search and kept.</summary>
    private async Task ReadAroundAsync(string project, long first, long last)
    {
        try
        {
            var jql = $"project = {JiraScope.Quote(project)} AND issuekey >= {project}-{first} AND issuekey <= {project}-{last}";
            await foreach (var (issue, names) in SearchWholeAsync(jql, _stopping.Token, validate: false).ConfigureAwait(false))
            {
                Remember(JiraIssue.Parse(issue, names));
            }
        }
        catch (VfsException ex)
        {
            _readAhead.Failed();
            Logger.LogDebug("jira: {Project} {First} to {Last} could not be read together ({Error}); reading issues alone for a while", project, first, last, ex.Message);
        }
    }

    private readonly ReadAhead _readAhead = new();

    /// <summary>An issue read whole not long ago, alone or with those a search brought beside it; null for none.</summary>
    private JiraIssue? Fresh(string key) => _cache?.Peek<Box<JiraIssue?>>(IssueKey(key))?.Value;

    /// <summary>
    /// Keeps an issue a search brought whole, for the listings and opens that follow: among the answers kept
    /// (<see cref="RequestCache.Put{T}"/>), where it weighs what it is and is found by the key an asking for it alone
    /// uses. Two thousand were kept in a map of their own whatever their size: 130 MB where an issue is 65 KB (the review
    /// of 21-Nov-2026, P6).
    /// </summary>
    internal void Remember(JiraIssue issue) => _cache?.Put(IssueKey(issue.Key), new Box<JiraIssue?>(issue), Refresh, issue.Bytes);

    /// <summary>How many answers the source keeps and what they weigh together, for tests.</summary>
    internal (int Count, long Bytes) AnswersKept => _cache is { } cache ? (cache.Count, cache.Bytes) : (0, 0);

    /// <summary>What an issue is kept under: its key in capitals, as a path may give it in either case.</summary>
    private static string IssueKey(string key) => "issue:" + key.ToUpperInvariant();

    /// <summary>An issue folder's children: its own file, <c>ABC-123.md</c>, and, where it has attachments and they are shown, its <c>attachments</c>.</summary>
    internal async Task<IReadOnlyList<JiNode>> IssueChildrenAsync(JiraIssue issue, CancellationToken ct)
    {
        var comments = _settings.Comments ? await CommentsAsync(issue, ct).ConfigureAwait(false) : null;
        var showAttachments = _settings.Attachments && issue.Attachments.Count > 0;
        var names = showAttachments ? JiraDocuments.AttachmentNames(issue) : null;
        var markdown = JiraDocuments.Issue(issue, comments, names, Installation);
        var children = new List<JiNode> { new JiText(JiraDocuments.IssueFileName(issue.Key), markdown, issue.Updated, issue.Created) };
        if (showAttachments)
        {
            children.Add(new JiraAttachmentsFolder(issue));
        }

        return children;
    }

    /// <summary>
    /// An issue's comments, oldest first: those its response carried, with Jira's rendering of each; where Jira carried
    /// fewer than the issue has, all of them from the comment call, a page at a time.
    /// </summary>
    private async Task<IReadOnlyList<JiraComment>> CommentsAsync(JiraIssue issue, CancellationToken ct)
    {
        var (carried, total) = issue.CarriedComments;
        if (total <= carried.Count)
        {
            var rendered = issue.Rendered.Obj("comment").Arr("comments").Where(c => c.Str("id") is not null).ToDictionary(c => c.Str("id")!, c => c.Str("body"), StringComparer.Ordinal);
            return carried.Select(c => JiraComment.Parse(c, rendered.GetValueOrDefault(c.Str("id") ?? ""))).OrderBy(c => c.Created ?? DateTimeOffset.MinValue).ToList();
        }

        return await Cache.GetAsync($"comments:{issue.Key}@{issue.Updated?.UtcTicks}", Refresh, async c =>
        {
            var all = new List<JiraComment>();
            for (var start = 0; ; start += 1000)
            {
                using var page = await Api.GetAsync($"issue/{Uri.EscapeDataString(issue.Key)}/comment?startAt={start}&maxResults=1000&orderBy=created&expand=renderedBody", c).ConfigureAwait(false);
                var comments = page.RootElement.Arr("comments").ToList();
                all.AddRange(comments.Select(e => JiraComment.Parse(e, null)));
                if (comments.Count == 0 || start + comments.Count >= page.RootElement.Long("total"))
                {
                    break;
                }
            }

            return all.OrderBy(x => x.Created ?? DateTimeOffset.MinValue).ToList();
        }, ct).ConfigureAwait(false);
    }

    /// <summary>An attachment's bytes, spooled from Jira as they arrive and kept by its id (an attachment never changes).</summary>
    internal Task<IVfsFile> OpenAttachmentAsync(JiraAttachment attachment, CancellationToken ct)
    {
        // the address at the source's own installation: Jira writes its configured base URL into the attachment's
        var url = Session.Address.Page($"secure/attachment/{attachment.Id}/{Uri.EscapeDataString(attachment.FileName)}");
        return Spool.OpenAsync($"jira:{Installation.Authority}{Installation.AbsolutePath}:attachment:{attachment.Id}", attachment.Size,
            async c => await ResponseStream.OpenAsync(await Api.OpenAsync(url, "an attachment", c).ConfigureAwait(false), c).ConfigureAwait(false), ct);
    }

    // --- searching -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Every issue a condition finds, a page at a time, ordered by id and paged by it (<c>id &gt; the last</c>): a search
    /// past Jira's result window (10,000 where it is set) fails with startAt, never so. Each issue's element lives while
    /// the caller handles it (its page's document goes when the next issue is asked for): a caller that keeps one clones
    /// it, as <see cref="JiraIssue.Parse"/> does.
    /// </summary>
    internal async IAsyncEnumerable<(JsonElement Issue, IReadOnlyDictionary<string, string> Names)> SearchAsync(
        string condition, string[] fields, bool full, int pageSize, [EnumeratorCancellation] CancellationToken ct, bool validate = true, RequestSizer? sizer = null)
    {
        string? last = null;
        while (true)
        {
            var where = string.Join(" AND ", new[] { condition, last is null ? "" : $"id > {last}" }.Where(s => s.Length > 0));
            var size = sizer?.Size ?? pageSize;
            var started = Stopwatch.GetTimestamp();
            JsonDocument page;
            try
            {
                page = await SearchPageAsync((where.Length == 0 ? "" : where + " ") + "ORDER BY id ASC", fields, size, full ? ["renderedFields", "names"] : null, validate, ct).ConfigureAwait(false);
            }
            catch (VfsException)
            {
                sizer?.Failed(size);
                throw;
            }

            sizer?.Took(Stopwatch.GetElapsedTime(started), size);
            using var doc = page;
            var names = full ? JiraIssue.NamesOf(doc.RootElement) : new Dictionary<string, string>(StringComparer.Ordinal);
            var issues = doc.RootElement.Arr("issues").ToList();
            foreach (var issue in issues)
            {
                yield return (issue, names);
            }

            var total = doc.RootElement.Long("total");
            if (issues.Count == 0 || issues.Count >= total)
            {
                yield break;
            }

            last = issues[^1].Str("id");
        }
    }

    /// <summary>Every issue a condition finds, whole, in as many at once as the server answers in a few seconds.</summary>
    private IAsyncEnumerable<(JsonElement Issue, IReadOnlyDictionary<string, string> Names)> SearchWholeAsync(string condition, CancellationToken ct, bool validate = true)
        => SearchAsync(condition, AllFields, full: true, IssuesPerRequest, ct, validate, _wholeIssues);

    /// <summary>One search request (POSTed: a query of a hundred keys does not fit an address).</summary>
    private Task<JsonDocument> SearchPageAsync(string jql, string[] fields, int maxResults, string[]? expand, bool validate, CancellationToken ct)
        => SearchPageAsync(Api, jql, fields, maxResults, expand, validate, ct);

    /// <summary>The same through <paramref name="api"/>: the settings' Test runs a query before there is a source.</summary>
    internal static Task<JsonDocument> SearchPageAsync(AtlassianApi api, string jql, string[] fields, int maxResults, string[]? expand, bool validate, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["jql"] = jql,
            ["startAt"] = 0,
            ["maxResults"] = maxResults,
            ["fields"] = new JsonArray(fields.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()),
            ["validateQuery"] = validate,
        };
        if (expand is not null)
        {
            body["expand"] = new JsonArray(expand.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray());
        }

        return api.PostAsync("search", body.ToJsonString(), ct);
    }

    // --- counting and walking ------------------------------------------------------------------------------------------

    /// <summary>
    /// "Count files on start": the first walk of the tree (<see cref="KeptListings"/>), which lists every folder and keeps
    /// the listings, so they open at once afterwards: each project's issues whole, in bulk (<see cref="ListTreeAsync"/>);
    /// with listings kept, a walk again every "Walk every folder every" minutes. A server's count says how far it has
    /// got through its projects.
    /// </summary>
    public async Task CountFilesAsync(CancellationToken ct)
    {
        if (Scope.Kind == JiraScopeKind.Server)
        {
            Context.ReportProgress("Counting files: listing the projects");
            long? total = null;
            try
            {
                total = (await ProjectsAsync(ct).ConfigureAwait(false)).Count;
            }
            catch (VfsException ex)
            {
                Logger.LogDebug("jira: how many projects there are to count is not known: {Error}", ex.Message);
            }

            Volatile.Write(ref _counted, new PartsCounted(Context, total, "projects"));
        }

        try
        {
            await Kept.CountAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Exchange(ref _counted, null)?.Over();
        }
    }

    // how far a server's count has got through its projects, while one runs
    private PartsCounted? _counted;

    /// <summary>The listings as kept, for tests.</summary>
    internal ListingCache Listings => Kept.Cache;

    /// <summary>One walk now (a test's: the walks after the count come by the clock), stamps kept unless <paramref name="full"/>.</summary>
    internal Task<bool> WalkAsync(SourceCounters counters, bool full, CancellationToken ct) => Kept.WalkAsync(counters, full, ct);

    /// <summary>
    /// A folder's stamp for the walks (<see cref="KeptListingsOptions.StampOf"/>): a folder of issues (a project, the
    /// scope's root) has its newest update and its issue count, one search with one result, so a project nothing changed
    /// in (no issue edited, commented, added, moved or deleted) is kept whole. Any other folder none: the server's projects
    /// are a request to list, and what is below a project goes by the project's.
    /// </summary>
    internal async ValueTask<string?> StampAsync(string path, string? held, CancellationToken ct)
    {
        var segments = VfsPath.Split(VfsPath.Normalize(path)).ToList();
        var issuesDepth = Scope.Kind == JiraScopeKind.Server ? 1 : 0;
        if (segments.Count == issuesDepth)
        {
            if (await ResolveAsync(path, ct).ConfigureAwait(false) is not JiraIssuesFolder folder)
            {
                return null;
            }

            if (folder is JiraProjectFolder reached)
            {
                Volatile.Read(ref _counted)?.Reached(reached.Project.Key);
            }

            using var doc = await SearchPageAsync((folder.Condition(this) is { Length: > 0 } c ? c + " " : "") + "ORDER BY updated DESC", ["updated"], 1, null, validate: true, ct).ConfigureAwait(false);
            var newest = doc.RootElement.Arr("issues").FirstOrDefault().Obj("fields").Date("updated");
            return $"{newest?.UtcTicks ?? 0}|{doc.RootElement.Long("total")}";
        }

        return null;
    }

    /// <summary>
    /// For a walk: a folder of issues (a project, the scope's root) and everything below it. Read whole (every issue with
    /// every field, a hundred a search) the first time, and again once a day (<see cref="ReadWholeEvery"/>); between, only
    /// the issues changed since the last read (<c>updated &gt;= -Nm</c>, Jira's relative time, which needs no time zone),
    /// the others' listings kept as they were, unless the issue count says one went or came unseen. Null for any other
    /// folder, which the walk lists alone.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?> ListTreeAsync(string path, CancellationToken ct)
    {
        if (await ResolveAsync(path, ct).ConfigureAwait(false) is not JiraIssuesFolder folder)
        {
            return null;
        }

        return await Guard(async () =>
        {
            if (_treeReads.TryGetValue(path, out var read) && DateTimeOffset.UtcNow - read.Whole < ReadWholeEvery
                && await ChangedTreeAsync(path, folder, read, ct).ConfigureAwait(false) is { } changed)
            {
                return changed;
            }

            return await WholeTreeAsync(path, folder, ct).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <summary>How many listings held were read back to make a folder of issues again whole from them and what changed (for tests): none in a walk that is told the changes alone.</summary>
    internal long ListingsReadBack => Interlocked.Read(ref _listingsReadBack);

    private long _listingsReadBack;

    // by path; kept between runs with the listings (JiraTreeReads)
    private readonly ConcurrentDictionary<string, JiraTreeRead> _treeReads = new(StringComparer.Ordinal);

    // what the listings are kept under, and whether they cannot be kept just now
    private string _keptKey = "";
    private bool _listingsUnkept;

    private string TreeReadsFile => Path.Combine(Context.StateDirectory, "tree-reads.json.gz");

    /// <summary>
    /// Keeps when each folder was last read for the next run, the listings having been saved; where they could not
    /// be, nothing is left that speaks of a read the next run will not have.
    /// </summary>
    private void SaveTreeReads()
    {
        if (!_settings.Keeps || _keptKey.Length == 0)
        {
            return;
        }

        try
        {
            if (Volatile.Read(ref _listingsUnkept))
            {
                File.Delete(TreeReadsFile);
            }
            else
            {
                JiraTreeReads.Save(TreeReadsFile, _keptKey, new Dictionary<string, JiraTreeRead>(_treeReads, StringComparer.Ordinal));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.LogDebug("jira: when the folders were last read could not be kept ({Error}); the next run reads what changed whole", ex.Message);
        }
    }

    private static readonly TimeSpan ReadWholeEvery = TimeSpan.FromDays(1);

    /// <summary>A folder of issues read whole: its listing, and every issue folder's and attachments folder's below it.</summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>> WholeTreeAsync(string path, JiraIssuesFolder folder, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var listings = new Dictionary<string, IReadOnlyList<VfsEntry>>(StringComparer.Ordinal);
        var entries = new List<VfsEntry>();
        if (folder is JiraProjectFolder project)
        {
            entries.Add((await ProjectFileAsync(project.Project.Key, ct).ConfigureAwait(false)).Entry);
        }

        var count = 0;
        await foreach (var (json, names) in SearchWholeAsync(folder.Condition(this), ct).ConfigureAwait(false))
        {
            entries.Add(await ListIssueAsync(path, JiraIssue.Parse(json, names), listings, ct).ConfigureAwait(false));
            count++;
        }

        listings[path] = entries;
        _treeReads[path] = new JiraTreeRead(started, started);
        Logger.LogDebug("jira: read {Folder} whole: {Count:N0} issues", path.Length == 0 ? "the scope" : path, count);
        return listings;
    }

    /// <summary>An issue's folder and the listings below it, into <paramref name="listings"/>; its entry in its parent's listing.</summary>
    private async Task<VfsEntry> ListIssueAsync(string parent, JiraIssue issue, Dictionary<string, IReadOnlyList<VfsEntry>> listings, CancellationToken ct)
    {
        var issueFolder = new JiraIssueFolder(issue);
        var issuePath = VfsPath.Join(parent, issueFolder.Name);
        var children = await IssueChildrenAsync(issue, ct).ConfigureAwait(false);
        listings[issuePath] = children.Select(c => c.Entry).ToList();
        if (children.OfType<JiraAttachmentsFolder>().FirstOrDefault() is { } attachments)
        {
            listings[VfsPath.Join(issuePath, attachments.Name)] = (await attachments.ListAsync(this, ct).ConfigureAwait(false)).Select(c => c.Entry).ToList();
        }

        return issueFolder.Entry;
    }

    /// <summary>
    /// A folder of issues from what is held of it and the issues changed since its last read (<paramref name="read"/>):
    /// null where that cannot be trusted (nothing held, a last read too long ago, an issue count that does not add up),
    /// and the folder is read whole. The window starts from the last read.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?> ChangedTreeAsync(string path, JiraIssuesFolder folder, JiraTreeRead read, CancellationToken ct)
    {
        var held = Kept.Cache.Under(path);
        Interlocked.Add(ref _listingsReadBack, held.Count);
        if (!held.TryGetValue(path, out var top) || await ChangedIssuesAsync(path, folder, read, top, ct).ConfigureAwait(false) is not var (changed, started))
        {
            return null;
        }

        var issues = top.Where(e => e.IsDirectory && JiraScope.KeyOfFolder(e.Name) is not null).ToList();
        var changedKeys = changed.Select(i => i.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var listings = new Dictionary<string, IReadOnlyList<VfsEntry>>(StringComparer.Ordinal);
        var entries = new List<VfsEntry>();
        if (folder is JiraProjectFolder project)
        {
            entries.Add((await ProjectFileAsync(project.Project.Key, ct).ConfigureAwait(false)).Entry);
        }

        // the unchanged issues as held, those whose listings are not all held read again with the changed ones
        var missing = new List<string>();
        foreach (var entry in issues.Where(e => !changedKeys.Contains(JiraScope.KeyOfFolder(e.Name)!)))
        {
            var issuePath = VfsPath.Join(path, entry.Name);
            if (!held.TryGetValue(issuePath, out var listing)
                || listing.Any(c => c.IsDirectory) && listing.Where(c => c.IsDirectory).Any(c => !held.ContainsKey(VfsPath.Join(issuePath, c.Name))))
            {
                missing.Add(JiraScope.KeyOfFolder(entry.Name)!);
                continue;
            }

            entries.Add(entry);
            listings[issuePath] = listing;
            foreach (var sub in listing.Where(c => c.IsDirectory))
            {
                listings[VfsPath.Join(issuePath, sub.Name)] = held[VfsPath.Join(issuePath, sub.Name)];
            }
        }

        foreach (var batch in missing.Chunk(IssuesPerRequest))
        {
            await foreach (var (json, names) in SearchWholeAsync($"key in ({string.Join(", ", batch)})", ct, validate: false).ConfigureAwait(false))
            {
                changed.Add(JiraIssue.Parse(json, names));
            }
        }

        foreach (var issue in changed)
        {
            entries.Add(await ListIssueAsync(path, issue, listings, ct).ConfigureAwait(false));
        }

        listings[path] = entries;
        _treeReads[path] = read with { At = started };
        Logger.LogDebug("jira: {Folder}: {Changed:N0} issues changed since the last walk, {Kept:N0} kept", path.Length == 0 ? "the scope" : path, changed.Count, entries.Count - changed.Count);
        return listings;
    }

    /// <summary>
    /// For a walk that finds a folder of issues' stamp moved (<see cref="KeptListingsOptions.ChangesOf"/>): the listings
    /// of the issues changed since its last read and the folder's own with their entries in it, and the folders of
    /// issues that go by another name now. Every other issue's listings stand as they are held, unread: the whole
    /// folder was read back from what was held, made again and handed to the walk to compare, listing by listing,
    /// though one issue had changed (the review of 21-Nov-2026, P12; row 21 of the list of 28-Nov-2026). Null where
    /// the changes cannot be trusted or a whole read is due, and the folder is read by <see cref="ListTreeAsync"/>.
    /// </summary>
    private async Task<TreeChanges?> ChangesOfAsync(string path, string stampHeld, CancellationToken ct)
    {
        if (await ResolveAsync(path, ct).ConfigureAwait(false) is not JiraIssuesFolder folder
            || !_treeReads.TryGetValue(path, out var read) || DateTimeOffset.UtcNow - read.Whole >= ReadWholeEvery
            || Kept.Cache.Held(path) is not { } top)
        {
            return null;
        }

        return await Guard(async () =>
        {
            if (await ChangedIssuesAsync(path, folder, read, top, ct).ConfigureAwait(false) is not var (changed, started))
            {
                return null;
            }

            var listings = new Dictionary<string, IReadOnlyList<VfsEntry>>(StringComparer.Ordinal);
            var fresh = new Dictionary<string, VfsEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var issue in changed)
            {
                fresh[issue.Key] = await ListIssueAsync(path, issue, listings, ct).ConfigureAwait(false);
            }

            // the folder's own listing: a changed issue's entry in the place of the one held for it, a new issue's after
            var gone = new List<string>();
            var entries = new List<VfsEntry>(top.Count + fresh.Count);
            if (folder is JiraProjectFolder project)
            {
                entries.Add((await ProjectFileAsync(project.Project.Key, ct).ConfigureAwait(false)).Entry);
            }

            foreach (var entry in top)
            {
                if (!entry.IsDirectory || JiraScope.KeyOfFolder(entry.Name) is not { } key)
                {
                    continue;
                }

                if (!fresh.Remove(key, out var now))
                {
                    entries.Add(entry);
                    continue;
                }

                entries.Add(now);
                if (!string.Equals(now.Name, entry.Name, StringComparison.Ordinal))
                {
                    // its folder goes by another name now (its summary changed): the one held is no more
                    gone.Add(VfsPath.Join(path, entry.Name));
                }
            }

            entries.AddRange(fresh.Values);
            listings[path] = entries;
            _treeReads[path] = read with { At = started };
            Logger.LogDebug("jira: {Folder}: {Changed:N0} issues changed since the last walk, the rest left as held", path.Length == 0 ? "the scope" : path, changed.Count);
            return (TreeChanges?)new TreeChanges(listings, gone);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The issues of a folder changed since its last read (<paramref name="read"/>), and when this look began; null
    /// where that cannot be trusted (a last read too long ago, an issue count that does not add up to those held in
    /// <paramref name="top"/>, the folder's own listing, and those changed). The window starts from the last read.
    /// </summary>
    private async Task<(List<JiraIssue> Changed, DateTimeOffset Started)?> ChangedIssuesAsync(string path, JiraIssuesFolder folder, JiraTreeRead read, IReadOnlyList<VfsEntry> top, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        var issues = top.Where(e => e.IsDirectory && JiraScope.KeyOfFolder(e.Name) is not null).ToList();

        // a length of time since the last read, so the two clocks need not agree; a couple of minutes more, as Jira's
        // relative times count in whole minutes and an issue may have changed as the last read went by it
        var minutes = (long)Math.Ceiling((started - read.At).TotalMinutes) + 2;
        if (minutes > TimeSpan.FromDays(7).TotalMinutes)
        {
            return null;
        }

        var condition = folder.Condition(this);
        var since = (condition.Length == 0 ? "" : condition + " AND ") + $"updated >= -{minutes}m";
        var changed = new List<JiraIssue>();
        await foreach (var (json, names) in SearchWholeAsync(since, ct).ConfigureAwait(false))
        {
            changed.Add(JiraIssue.Parse(json, names));
        }

        // an issue deleted or moved out leaves no update to find: the count tells
        using (var count = await SearchPageAsync((condition.Length == 0 ? "" : condition + " ") + "ORDER BY id ASC", ["updated"], 0, null, validate: true, ct).ConfigureAwait(false))
        {
            var keys = issues.Select(e => JiraScope.KeyOfFolder(e.Name)!).Concat(changed.Select(i => i.Key)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            if (count.RootElement.Long("total") != keys)
            {
                Logger.LogDebug("jira: {Folder} has {Total:N0} issues, not the {Held:N0} held and changed: reading it whole", path, count.RootElement.Long("total"), keys);
                return null;
            }
        }

        return (changed, started);
    }

    // --- health and keeping --------------------------------------------------------------------------------------------

    public override async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);

        // the walks stop before what they ask through goes, and what they kept is saved
        if (_kept is not null)
        {
            await _kept.DisposeAsync().ConfigureAwait(false);
            SaveTreeReads();
        }

        if (_spool is not null)
        {
            await _spool.DisposeAsync().ConfigureAwait(false);
        }

        _api?.Dispose();
        if (_session is not null)
        {
            _session.Save();
            _session.Dispose();
        }

        _stopping.Dispose();
        await base.DisposeAsync().ConfigureAwait(false);
    }
}
