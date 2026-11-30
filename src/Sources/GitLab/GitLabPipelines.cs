using System.Text;
using System.Text.Json;
using AnyFS.Sdk;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.GitLab;

/// <summary>A pipeline: its number, the ref it ran on, how it went.</summary>
internal sealed record GlPipeline(long Id, string Ref, string Sha, string Status, string? Source, DateTimeOffset? Created, DateTimeOffset? Updated, string WebUrl)
{
    public static GlPipeline Parse(JsonElement e) => new(e.Long("id"), e.Str("ref") ?? "", e.Str("sha") ?? "", e.Str("status") ?? "", e.Str("source"),
        e.Date("created_at"), e.Date("updated_at"), e.Str("web_url") ?? "");

    public bool Finished => Status is "success" or "failed" or "canceled" or "skipped" or "manual";
}

/// <summary>
/// A job of a pipeline: its name, stage and status, its artifacts archive where it kept one, and its log's length where
/// GitLab has archived the log (its "trace" artifact, <c>job.log</c>: a finished job's, not a running one's).
/// </summary>
internal sealed record GlJob(long Id, string Name, string Stage, string Status, DateTimeOffset? Started, DateTimeOffset? Finished, double? Duration, long? ArchiveSize, long? LogSize, DateTimeOffset? ArtifactsExpire, string WebUrl)
{
    public static GlJob Parse(JsonElement e)
    {
        long? archive = null;
        long? log = null;
        foreach (var a in e.Arr("artifacts"))
        {
            switch (a.Str("file_type"))
            {
                case "archive":
                    archive = a.Long("size");
                    break;
                case "trace":
                    log = a.Long("size");
                    break;
            }
        }

        double? duration = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : null;
        return new GlJob(e.Long("id"), e.Str("name") ?? "", e.Str("stage") ?? "", e.Str("status") ?? "", e.Date("started_at"), e.Date("finished_at"), duration, archive, log, e.Date("artifacts_expire_at"), e.Str("web_url") ?? "");
    }

    public bool Done => Status is "success" or "failed" or "canceled" or "skipped" or "manual";
}

/// <summary>A project's newest pipelines (as many as the settings keep): a folder each, named by its number and ref.</summary>
internal sealed class PipelinesFolder(GlProject project, string name) : GlFolder(name, project.LastActivity, project.Created)
{
    public override async Task<IReadOnlyList<GlNode>> ListAsync(GitLabSource source, CancellationToken ct)
    {
        var pipelines = await source.PipelinesAsync(project, ct).ConfigureAwait(false);
        var names = GitLabNames.Unique(pipelines.Select(p => $"{p.Id} {p.Ref}").ToList());
        return pipelines.Select((p, i) => (GlNode)new PipelineFolder(project, p, names[i])).ToList();
    }
}

/// <summary>A pipeline: <c>pipeline.md</c> (its ref, commit, status, times and jobs), and a folder per job.</summary>
internal sealed class PipelineFolder(GlProject project, GlPipeline pipeline, string name) : GlFolder(name, pipeline.Updated, pipeline.Created)
{
    public GlPipeline Pipeline { get; } = pipeline;

    public override async Task<IReadOnlyList<GlNode>> ListAsync(GitLabSource source, CancellationToken ct)
    {
        var jobs = await source.JobsAsync(project, Pipeline, ct).ConfigureAwait(false);
        var names = GitLabNames.Unique(jobs.Select(j => j.Name).ToList());
        var children = new List<GlNode> { new TextFile("pipeline.md", Document(Pipeline, jobs), Pipeline.Updated, Pipeline.Created) };
        children.AddRange(jobs.Select((j, i) => (GlNode)new JobFolder(project, j, names[i])));
        return children;
    }

    private static byte[] Document(GlPipeline p, IReadOnlyList<GlJob> jobs)
    {
        var sb = new StringBuilder();
        sb.Append("# Pipeline ").Append(p.Id).Append(" on ").Append(p.Ref).Append("\n\n");
        GitLabDocuments.Line(sb, "Status", p.Status);
        GitLabDocuments.Line(sb, "Commit", p.Sha);
        GitLabDocuments.Line(sb, "Source", p.Source);
        GitLabDocuments.Line(sb, "Created", GitLabDocuments.Date(p.Created));
        GitLabDocuments.Line(sb, "Updated", GitLabDocuments.Date(p.Updated));
        GitLabDocuments.Line(sb, "Web", p.WebUrl);
        sb.Append("\n---\n\n| Job | Stage | Status | Started | Took |\n|---|---|---|---|---|\n");
        foreach (var j in jobs)
        {
            sb.Append("| ").Append(j.Name.Replace("|", "\\|", StringComparison.Ordinal)).Append(" | ").Append(j.Stage).Append(" | ").Append(j.Status)
                .Append(" | ").Append(GitLabDocuments.Date(j.Started) ?? "").Append(" | ").Append(j.Duration is { } d ? $"{d:0} s" : "").Append(" |\n");
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}

/// <summary>A job: its log (<c>job.log</c>, as GitLab keeps it) and, while they are kept, its artifacts as files.</summary>
internal sealed class JobFolder(GlProject project, GlJob job, string name) : GlFolder(name, job.Finished ?? job.Started, job.Started)
{
    public override async Task<IReadOnlyList<GlNode>> ListAsync(GitLabSource source, CancellationToken ct)
    {
        var children = new List<GlNode> { new JobLog(project, job, await source.LogLengthAsync(project, job, ct).ConfigureAwait(false)) };
        if (job.ArchiveSize is > 0 && (job.ArtifactsExpire is null || job.ArtifactsExpire > DateTimeOffset.UtcNow))
        {
            children.Add(new ArtifactsFolder(project, job, "", "artifacts", job.Finished));
        }

        return children;
    }
}

/// <summary>
/// A job's artifacts archive as folders: what each folder of it shows, made in one pass over the archive's entries when
/// its directory is read, and kept in its place among the source's answers. Each folder was made by going through
/// every entry of the archive, at each listing of one and at each folder on the way to a file that was opened: to open
/// each file of an archive of N entries once, N entries were gone through once for each level of each file (the open
/// items of 28-Nov-2026, row 26: 10 ms and 7.7 MiB allocated to find one file of an archive of 50,000 entries four
/// levels down, which is 500 s and 376 GiB for them all; 1.7 ms each of 10,000). It is kept in the entries' place and
/// not beside them: a file's path in the archive is its folder's and its name, so each name is held once, and the
/// whole holds about what the list of entries did, and less where they are many (for 50,000 entries 5.9 MB with
/// every folder's index of names made, where the list held 8.1 MB; kept beside the list it came to 13.9 MB).
/// </summary>
internal sealed class ArtifactTree
{
    private readonly Dictionary<string, ArtifactLevel> _levels;

    private ArtifactTree(Dictionary<string, ArtifactLevel> levels) => _levels = levels;

    /// <summary>
    /// What the folder at <paramref name="prefix"/> shows: the archive's top for none, another by its path in the
    /// archive and a slash (<c>out/sub/</c>). Null where the archive has nothing under it.
    /// </summary>
    public ArtifactLevel? Level(string prefix) => _levels.GetValueOrDefault(prefix);

    /// <summary>
    /// Every folder's level from one pass over the entries: each entry is a name in the folder it is in, and puts a
    /// folder at each name on the way to that one. A file has its name whatever else is called the same, and of two
    /// files of one name the later.
    /// </summary>
    public static ArtifactTree Of(IReadOnlyList<ZipEntry> entries)
    {
        // by a folder's prefix, each name in it: a file's entry, or null for a folder
        var found = new Dictionary<string, Dictionary<string, ZipEntry?>>(StringComparer.Ordinal);
        var byPrefix = found.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var entry in entries)
        {
            var path = entry.Path.AsSpan();
            for (var start = 0; start < path.Length;)
            {
                if (!byPrefix.TryGetValue(path[..start], out var level))
                {
                    byPrefix[path[..start]] = level = new Dictionary<string, ZipEntry?>(StringComparer.Ordinal);
                }

                var names = level.GetAlternateLookup<ReadOnlySpan<char>>();
                var slash = path[start..].IndexOf('/');
                if (slash >= 0)
                {
                    names.TryAdd(path.Slice(start, slash), null);
                    start += slash + 1;
                    continue;
                }

                if (entry.IsDirectory)
                {
                    names.TryAdd(path[start..], null);
                }
                else
                {
                    names[path[start..]] = entry;
                }

                break;
            }
        }

        var levels = new Dictionary<string, ArtifactLevel>(found.Count, StringComparer.Ordinal);
        foreach (var (prefix, names) in found)
        {
            var segments = names.Keys.ToArray();
            Array.Sort(segments, StringComparer.Ordinal);
            var places = Array.ConvertAll(segments, segment => names[segment] is { } file
                ? new ArtifactPlace(segment, true, file.Size, file.Modified)
                : new ArtifactPlace(segment, false, 0, null));
            levels[prefix] = new ArtifactLevel(places, GitLabNames.Unique(segments));
        }

        return new ArtifactTree(levels);
    }
}

/// <summary>What one folder of an archive shows, in the order of the names the archive has for them, each with the name it shows by at the same place.</summary>
internal sealed class ArtifactLevel(ArtifactPlace[] places, IReadOnlyList<string> names)
{
    public int Count => places.Length;

    public NamesShown Names { get; } = new(names);

    public ArtifactPlace this[int at] => places[at];
}

/// <summary>One name in a folder of an archive, as the archive has it: a folder's, or a file's with its length and when it was written.</summary>
internal readonly record struct ArtifactPlace(string Segment, bool IsFile, long Size, DateTimeOffset? Written);

/// <summary>
/// A folder of a job's artifacts archive, from the archive's own list of files (<see cref="ArtifactTree"/>): the
/// archive's top where <paramref name="prefix"/> is empty, another by its path in the archive and a slash.
/// </summary>
internal sealed class ArtifactsFolder(GlProject project, GlJob job, string prefix, string name, DateTimeOffset? modified) : GlFolder(name, modified, modified)
{
    public override async Task<IReadOnlyList<GlNode>> ListAsync(GitLabSource source, CancellationToken ct)
    {
        if ((await source.ArtifactsAsync(project, job, ct).ConfigureAwait(false)).Level(prefix) is not { } level)
        {
            return [];
        }

        var children = new GlNode[level.Count];
        for (var i = 0; i < children.Length; i++)
        {
            children[i] = Node(level, i);
        }

        return children;
    }

    /// <summary>
    /// One file or folder by its name, from the archive's folders as they were made when it was read: no entry of the
    /// archive is gone through for it, and no folder listed. The names are a listing's own.
    /// </summary>
    public override async Task<GlNode?> FindAsync(GitLabSource source, string path, string name, CancellationToken ct)
        => (await source.ArtifactsAsync(project, job, ct).ConfigureAwait(false)).Level(prefix) is { } level && level.Names.Find(name) is >= 0 and var at
            ? Node(level, at)
            : null;

    private GlNode Node(ArtifactLevel level, int at)
    {
        var place = level[at];
        return place.IsFile
            ? new ArtifactFile(project, job, prefix + place.Segment, place.Size, place.Written, level.Names[at], Modified)
            : new ArtifactsFolder(project, job, prefix + place.Segment + "/", level.Names[at], Modified);
    }
}

/// <summary>
/// A job's log, <c>job.log</c>: listed with its length (<see cref="GitLabSource.LogLengthAsync"/>), its bytes asked of GitLab
/// only when it is read, through the spool as the artifacts' files are.
/// </summary>
internal sealed class JobLog(GlProject project, GlJob job, long length) : GlFile("job.log", length, job.Finished ?? job.Started, job.Started)
{
    public override Task<IVfsFile> OpenAsync(GitLabSource source, CancellationToken ct) => source.OpenLogAsync(project, job, Length, ct);
}

/// <summary>A file of a job's artifacts, by its path in the archive: read alone (GitLab takes it out of the archive), never the whole archive.</summary>
internal sealed class ArtifactFile(GlProject project, GlJob job, string path, long size, DateTimeOffset? written, string name, DateTimeOffset? modified) : GlFile(name, size, written ?? modified, modified)
{
    public override Task<IVfsFile> OpenAsync(GitLabSource source, CancellationToken ct) => source.OpenArtifactAsync(project, job, path, Length, ct);
}
