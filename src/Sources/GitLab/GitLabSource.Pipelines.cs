using AnyFS.Sdk;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.GitLab;

/// <summary>A job's log's length as GitLab answered it (a class, for the request cache).</summary>
internal sealed record LogLength(long Bytes);

public sealed partial class GitLabSource
{
    /// <summary>A project's newest pipelines, as many as the settings keep, asked again once the refresh interval has passed.</summary>
    internal Task<List<GlPipeline>> PipelinesAsync(GlProject project, CancellationToken ct)
        => Cache.GetAsync($"pipelines:{project.Id}", Refresh, async c =>
        {
            var kept = Math.Clamp(Settings.PipelinesKept, 1, 1000);
            var pipelines = new List<GlPipeline>();
            await foreach (var e in Api.PagesAsync($"projects/{project.Id}/pipelines?per_page={Math.Min(kept, 100)}&order_by=id&sort=desc", c).ConfigureAwait(false))
            {
                pipelines.Add(GlPipeline.Parse(e));
                if (pipelines.Count >= kept)
                {
                    break;
                }
            }

            return pipelines;
        }, ct);

    /// <summary>A pipeline's jobs (their latest tries): kept for good once the pipeline has finished, else asked again after the refresh interval.</summary>
    internal Task<List<GlJob>> JobsAsync(GlProject project, GlPipeline pipeline, CancellationToken ct)
        => Cache.GetAsync($"jobs:{project.Id}:{pipeline.Id}@{pipeline.Updated:O}", pipeline.Finished ? null : Refresh, async c =>
        {
            var jobs = new List<GlJob>();
            await foreach (var e in Api.PagesAsync($"projects/{project.Id}/pipelines/{pipeline.Id}/jobs?per_page=100&include_retried=false", c).ConfigureAwait(false))
            {
                jobs.Add(GlJob.Parse(e));
            }

            return jobs.OrderBy(j => j.Id).ToList();
        }, ct);

    /// <summary>
    /// The length of a job's log, without the log: the job list's where GitLab has archived the log (its "trace" artifact),
    /// none for a job that never started, else (a running job, or a finished one whose log is not archived yet) the length
    /// of a GET's answer, its body left unread where the length is given, else counted as it comes. Not a HEAD: GitLab
    /// answers one with a length of 0 (the lab's 19.5, 27-Oct-2026). A GET that asks for no compression carries the length
    /// (the lab, 9-Nov-2026), but HttpClient reads up to a megabyte of a body left unread to use its connection again: more
    /// than most logs come to compressed, as they are counted here. A running job's is asked again once the refresh interval
    /// has passed.
    /// </summary>
    internal async Task<long> LogLengthAsync(GlProject project, GlJob job, CancellationToken ct)
    {
        if (job.LogSize is { } archived)
        {
            return archived;
        }

        if (job.Started is null)
        {
            return 0;
        }

        var asked = await Cache.GetAsync($"log-length:{project.Id}:{job.Id}", job.Done ? null : Refresh, async c =>
        {
            using var response = await Api.OpenAsync($"projects/{project.Id}/jobs/{job.Id}/trace", c).ConfigureAwait(false);
            if (response.Content.Headers.ContentLength is { } given)
            {
                return new LogLength(given);
            }

            // no length given (the server compressed it as it went): counted as it comes, nothing kept
            await using var body = await response.Content.ReadAsStreamAsync(c).ConfigureAwait(false);
            return new LogLength((await ResponseLength.CountAsync(body, 0, null, c).ConfigureAwait(false))!.Value);
        }, ct).ConfigureAwait(false);
        return asked.Bytes;
    }

    /// <summary>
    /// A job's log, asked of GitLab when it is read and spooled as the artifacts' files are, as long as it was listed (a
    /// running job's grows: the key carries the length, so a longer listing reads anew).
    /// </summary>
    internal Task<IVfsFile> OpenLogAsync(GlProject project, GlJob job, long length, CancellationToken ct)
        => Spool.OpenAsync($"gitlab:{Api.Address.Server.Host}:{project.Id}:log:{job.Id}:{length}", length,
                async c => await ResponseStream.OpenAsync(await Api.OpenAsync($"projects/{project.Id}/jobs/{job.Id}/trace", c).ConfigureAwait(false), c).ConfigureAwait(false), ct);

    // of an archive a server sent whole, at least this much of its end is kept: the directory of an archive of some
    // tens of thousands of files, so that the one answer serves both the end record and the directory
    private const int WholeArchiveEndKept = 4 * 1024 * 1024;

    private long _wholeArchiveBytesKept;

    /// <summary>How many bytes were kept of archives that came whole, their ends (for tests).</summary>
    internal long WholeArchiveBytesKept => Interlocked.Read(ref _wholeArchiveBytesKept);

    /// <summary>How many entries of jobs' archives were gone through to make their folders (<see cref="ArtifactTree"/>), for tests: each archive's once, when it is read.</summary>
    internal long ArtifactEntriesLookedAt => Interlocked.Read(ref _artifactEntriesLookedAt);

    private long _artifactEntriesLookedAt;

    /// <summary>
    /// A job's artifacts, from the archive's central directory read at its end with ranged requests (spike G: GitLab answers
    /// them with 206), never the whole archive. A server that ignores Range sends the whole archive: it is read as it
    /// comes and its end alone kept, from which the list is read; a directory that begins before what was kept (one
    /// longer than <see cref="WholeArchiveEndKept"/>) has the archive sent once more. The list is kept as the folders it
    /// makes (<see cref="ArtifactTree"/>), for good: a job's artifacts never change.
    /// </summary>
    internal Task<ArtifactTree> ArtifactsAsync(GlProject project, GlJob job, CancellationToken ct)
        => Cache.GetAsync($"artifacts:{project.Id}:{job.Id}", null, async c =>
        {
            // what was kept of an archive that came whole: its end, and where in the archive that begins
            (long At, byte[] Bytes)? end = null;
            var relative = $"projects/{project.Id}/jobs/{job.Id}/artifacts";
            async Task<byte[]> ReadAsync(long offset, int length, CancellationToken token)
            {
                if (end is not { } kept || offset < kept.At)
                {
                    var from = Math.Max(0, Math.Min(offset, (job.ArchiveSize ?? 0) - WholeArchiveEndKept));
                    var (partial, bytes) = await Api.RangeAsync(relative, offset, length, from, token).ConfigureAwait(false);
                    if (partial)
                    {
                        return bytes;
                    }

                    Logger.LogInformation("gitlab: {Project} job {Job}: the artifacts archive came whole, not the range asked for; its last {Length:N0} bytes kept", project.FullPath, job.Id, bytes.Length);
                    Interlocked.Add(ref _wholeArchiveBytesKept, bytes.Length);
                    kept = (from, bytes);
                    end = kept;
                }

                var at = offset - kept.At;
                return at >= kept.Bytes.Length ? [] : kept.Bytes.AsSpan((int)at, (int)Math.Min(length, kept.Bytes.Length - at)).ToArray();
            }

            IReadOnlyList<ZipEntry> entries;
            try
            {
                entries = await ZipDirectory.ReadAsync(job.ArchiveSize ?? 0, ReadAsync, c).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                Logger.LogInformation("gitlab: {Project} job {Job}: the artifacts archive could not be listed: {Error}", project.FullPath, job.Id, ex.Message);
                entries = [];
            }

            Interlocked.Add(ref _artifactEntriesLookedAt, entries.Count);
            return ArtifactTree.Of(entries);
        }, ct);

    /// <summary>One file of a job's artifacts by its path in the archive, which GitLab takes out of the archive; spooled and kept by the job and path.</summary>
    internal Task<IVfsFile> OpenArtifactAsync(GlProject project, GlJob job, string inArchive, long size, CancellationToken ct)
    {
        var path = string.Join('/', inArchive.Split('/').Select(Uri.EscapeDataString));
        return Spool.OpenAsync($"gitlab:{Api.Address.Server.Host}:{project.Id}:job:{job.Id}:{inArchive}", size,
            async c => await ResponseStream.OpenAsync(await Api.OpenAsync($"projects/{project.Id}/jobs/{job.Id}/artifacts/{path}", c).ConfigureAwait(false), c).ConfigureAwait(false), ct);
    }

    /// <summary>A project's releases, newest first, asked again once the refresh interval has passed.</summary>
    internal Task<List<GlRelease>> ReleasesAsync(GlProject project, CancellationToken ct)
        => Cache.GetAsync($"releases:{project.Id}", Refresh, async c =>
        {
            var releases = new List<GlRelease>();
            await foreach (var e in Api.PagesAsync($"projects/{project.Id}/releases?per_page=100", c).ConfigureAwait(false))
            {
                releases.Add(GlRelease.Parse(e));
            }

            return releases;
        }, ct);

    /// <summary>Whether a project has pipelines or releases to show (a project without CI has none; most have no releases).</summary>
    internal async Task<bool> HasAnyAsync(Func<Task<int>> count)
    {
        try
        {
            return await count().ConfigureAwait(false) > 0;
        }
        catch (VfsException ex) when (ex.Error is VfsError.NotFound or VfsError.AccessDenied)
        {
            return false;
        }
        catch (VfsException ex) when (ex.Error is VfsError.IoError)
        {
            return CouldNotSay(ex);
        }
    }

    /// <summary>
    /// A part of a project or group the server could not say it has: a failure of its own on that one call (a 500 on one
    /// project's pipelines), not "there is none" and not a server that cannot be had. The part shows, and says why when
    /// it is opened. It used to be the whole folder's failure: a project's files and issues gone for the want of an
    /// answer about its pipelines (the review of 21-Nov-2026, R12).
    /// </summary>
    internal bool CouldNotSay(VfsException failure)
    {
        Logger.LogInformation("gitlab: a part of a folder could not be asked for ({Error}); it shows, and says so when it is opened", failure.Message);
        return true;
    }
}
