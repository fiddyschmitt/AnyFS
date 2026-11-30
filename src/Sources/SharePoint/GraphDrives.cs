using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AnyFS.Sdk;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.SharePoint;

/// <summary>A document library (a Graph drive) of the site.</summary>
internal sealed record DriveInfo(string Id, string Name, long? QuotaTotal, long? QuotaRemaining);

/// <summary>
/// SharePoint's libraries as Microsoft Graph has them, drives and their items, over the shared <see cref="GraphClient"/>:
/// an item as a listing entry, a drive's quota, and a file's content put in one request or through an upload session.
/// </summary>
internal static class GraphDrives
{
    /// <summary>Graph's limit for a one-request upload; bigger files use an upload session.</summary>
    public const long SimpleUploadLimit = 4 * 1024 * 1024;

    /// <summary>An upload session's chunks must be multiples of 320 KiB; 10 MiB is Graph's own suggestion.</summary>
    public const int UploadChunkSize = 32 * 320 * 1024;

    // --- items and drives ----------------------------------------------------------------------------------

    /// <summary>A drive item as a listing entry plus the ids the source needs later.</summary>
    public static (VfsEntry Entry, ItemRef Item) ParseItem(JsonElement item)
    {
        var name = item.GetProperty("name").GetString() ?? "";
        var isFolder = item.TryGetProperty("folder", out _);
        var size = item.Long("size");
        var id = item.GetProperty("id").GetString() ?? "";
        var cTag = item.TryGetProperty("cTag", out var ct) ? ct.GetString() : null;
        var eTag = item.TryGetProperty("eTag", out var et) ? et.GetString() : null;
        var downloadUrl = item.TryGetProperty("@microsoft.graph.downloadUrl", out var du) ? du.GetString() : null;
        DateTimeOffset? created = null, modified = null;
        if (item.TryGetProperty("fileSystemInfo", out var fsi))
        {
            created = ReadTime(fsi, "createdDateTime");
            modified = ReadTime(fsi, "lastModifiedDateTime");
        }

        created ??= ReadTime(item, "createdDateTime");
        modified ??= ReadTime(item, "lastModifiedDateTime");
        // with the item's id, which is how Graph names what changed (GraphDocumentStore.ChangesAsync)
        var entry = new VfsEntry(name, isFolder, isFolder ? 0 : size, created, modified, VfsAttributes.None, cTag ?? eTag) { Key = id.Length > 0 ? id : null };
        return (entry, new ItemRef(id, cTag, downloadUrl, size, isFolder));
    }

    /// <summary>A drive; a quota or a number of it that is missing or given as null is none (it threw).</summary>
    public static DriveInfo ParseDrive(JsonElement drive)
    {
        var quota = drive.Obj("quota");
        return new DriveInfo(drive.GetProperty("id").GetString() ?? "", drive.GetProperty("name").GetString() ?? "", quota.LongOrNull("total"), quota.LongOrNull("remaining"));
    }

    private static DateTimeOffset? ReadTime(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var time) ? time : null;

    // --- uploads -------------------------------------------------------------------------------------------

    /// <summary>
    /// PUT a whole small file (at most <see cref="SimpleUploadLimit"/>) to an item address's <c>/content</c>; the created
    /// or updated item comes back. With <paramref name="onlyIfNew"/> a file that is there is not replaced: AlreadyExists.
    /// </summary>
    public static async Task<JsonDocument> PutContentAsync(this GraphClient graph, string itemAddress, Func<Stream> openContent, long length, string pathForErrors, CancellationToken ct, bool onlyIfNew = false)
    {
        // One that replaces may be sent again: the same bytes over the same file. One that is to be new only may not: had
        // its first try made the file and the answer been lost (a gateway that stopped waiting, a connection that
        // dropped), "already exists" was the answer to its own second try. The source tries it again in its own time,
        // and not as new (the review of 21-Nov-2026, R16).
        using var response = await graph.SendAsync(() =>
        {
            var content = new StreamContent(openContent());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.ContentLength = length;
            return new HttpRequestMessage(HttpMethod.Put, graph.Absolute($"{itemAddress}/content?@microsoft.graph.conflictBehavior={(onlyIfNew ? "fail" : "replace")}")) { Content = content };
        }, HttpCompletionOption.ResponseContentRead, authenticated: true, idempotent: !onlyIfNew, ct).ConfigureAwait(false);
        return await graph.ReadJsonAsync(response, pathForErrors, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Uploads a file of any size through an upload session: one request to create it, then
    /// <see cref="UploadChunkSize"/> pieces, each put until the session has it (<see cref="PutPieceAsync"/>). The item
    /// comes back with the last piece.
    /// </summary>
    public static async Task<JsonDocument> UploadAsync(this GraphClient graph, string itemAddress, Stream content, long length, string pathForErrors, CancellationToken ct, bool onlyIfNew = false)
    {
        var session = await graph.SendJsonAsync(HttpMethod.Post, $"{itemAddress}/createUploadSession",
            onlyIfNew ? """{"item":{"@microsoft.graph.conflictBehavior":"fail"}}""" : """{"item":{"@microsoft.graph.conflictBehavior":"replace"}}""", pathForErrors, ct).ConfigureAwait(false);
        string uploadUrl;
        using (session)
        {
            uploadUrl = session.RootElement.GetProperty("uploadUrl").GetString() ?? throw new VfsException(VfsError.IoError, $"'{pathForErrors}': Graph returned no upload URL");
        }

        var buffer = new byte[UploadChunkSize];
        long offset = 0;
        try
        {
            while (true)
            {
                var want = (int)Math.Min(buffer.Length, length - offset);
                var read = 0;
                while (read < want)
                {
                    var n = await content.ReadAsync(buffer.AsMemory(read, want - read), ct).ConfigureAwait(false);
                    if (n <= 0)
                    {
                        break;
                    }

                    read += n;
                }

                if (read < want)
                {
                    throw new VfsException(VfsError.IoError, $"'{pathForErrors}': the file shrank while it was being uploaded");
                }

                if (await graph.PutPieceAsync(uploadUrl, buffer, offset, read, length, pathForErrors, ct).ConfigureAwait(false) is { } item)
                {
                    return item;
                }

                offset += read;
            }
        }
        catch (Exception) when (TryCancelSession(graph, uploadUrl))
        {
            throw; // never reached: TryCancelSession returns false
        }
    }

    /// <summary>
    /// Puts one piece of an upload session until the session has it: the item where it was the last piece, which makes
    /// the file; null where more are to come.
    /// <para>
    /// A piece is sent once. Where nothing says what came of it (no answer; a gateway's 504 or 502 or a 500, none of
    /// which says what the server behind did with the bytes), the session is asked what it has: a GET of its address
    /// answers the ranges it has not received (<c>nextExpectedRanges</c>), which is how Microsoft documents resuming an
    /// upload. The piece is sent again only where the session says it has none of it. A piece was sent again as it was
    /// after any of these, and one that had arrived was refused when it came again (416, "a fragment the server already
    /// received"), or, the last one, found its session gone (404, taken for a place that is not there): the upload's
    /// failure, for a piece or a whole file that had landed (the review of 21-Nov-2026, R16).
    /// </para>
    /// <para>
    /// A session that is gone says nothing of how it ended. After the last piece it may have ended by making the file:
    /// the upload fails as <see cref="VfsError.Unavailable"/>, saying it is not known, and whoever keeps the bytes sends
    /// them again in a session of its own.
    /// </para>
    /// </summary>
    private static async Task<JsonDocument?> PutPieceAsync(this GraphClient graph, string uploadUrl, byte[] buffer, long from, int chunk, long length, string pathForErrors, CancellationToken ct)
    {
        var last = from + chunk >= length;
        for (var sent = 1; ; sent++)
        {
            using var response = await graph.SendPieceAsync(uploadUrl, buffer, from, chunk, length, ct).ConfigureAwait(false);
            if (response is { IsSuccessStatusCode: true })
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                return response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK ? JsonDocument.Parse(body)
                    : !last ? null
                    : throw new VfsException(VfsError.IoError, $"'{pathForErrors}': the upload session ended without the item (HTTP {(int)response.StatusCode})");
            }

            if (response?.StatusCode == HttpStatusCode.NotFound)
            {
                // sent again after an answer that never came, the last piece may be finding gone the session its own first sending ended
                throw SessionGone(pathForErrors, mayHaveLanded: last && sent > 1);
            }

            // what became of it is not known, or is the session's to say (416: it has the piece, or some of it, already)
            var unknown = response is null || response.StatusCode is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout;
            if (!unknown && response!.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                throw GraphClient.MapError(response.StatusCode, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false), pathForErrors, graph.Service);
            }

            if (sent >= GraphClient.MaxAttempts)
            {
                throw VfsException.Unavailable($"'{pathForErrors}': a piece of the upload was sent {sent} times and {graph.Service.Name} took none of them{(last ? ": it is not known whether the file landed" : "")}");
            }

            if (unknown)
            {
                await Task.Delay(GraphClient.Backoff(sent), ct).ConfigureAwait(false);
            }

            var next = await graph.NextExpectedAsync(uploadUrl, pathForErrors, last, ct).ConfigureAwait(false);
            if (next == from + chunk && !last)
            {
                return null;
            }

            if (next != from)
            {
                // all of the file is there and no file was made of it, or the session is where this upload never was
                throw next is null || next >= length
                    ? VfsException.Unavailable($"'{pathForErrors}': the upload session has all of the file and has not said it made it: it is not known whether the file landed")
                    : new VfsException(VfsError.IoError, $"'{pathForErrors}': the upload session expects byte {next:N0} next, and the piece sent was bytes {from:N0} to {from + chunk - 1:N0}");
            }
        }
    }

    /// <summary>
    /// One piece, put once: the answer, or null where none came or a gateway stopped waiting for one (504), which is
    /// what a request that may not be sent again fails as (<see cref="GraphClient.SendAsync"/>). A piece refused before
    /// it was sent (a hold longer than a person's request waits) is null too, and the question put to the session
    /// after it is refused the same way.
    /// </summary>
    private static async Task<HttpResponseMessage?> SendPieceAsync(this GraphClient graph, string uploadUrl, byte[] buffer, long from, int chunk, long length, CancellationToken ct)
    {
        try
        {
            return await graph.SendAsync(() =>
            {
                var piece = new ByteArrayContent(buffer, 0, chunk);
                piece.Headers.ContentRange = new ContentRangeHeaderValue(from, from + chunk - 1, length);
                return new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = piece };
            }, HttpCompletionOption.ResponseContentRead, authenticated: false, idempotent: false, ct).ConfigureAwait(false);
        }
        catch (VfsException ex) when (ex.Error == VfsError.Unavailable)
        {
            return null;
        }
    }

    /// <summary>
    /// Where an upload session expects its next byte, asked of the session: the start of the first range it has not
    /// received (<c>nextExpectedRanges</c>); null where it names none. A read, asked again where it gets no answer.
    /// </summary>
    private static async Task<long?> NextExpectedAsync(this GraphClient graph, string uploadUrl, string pathForErrors, bool last, CancellationToken ct)
    {
        using var response = await graph.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, uploadUrl), HttpCompletionOption.ResponseContentRead, authenticated: false, idempotent: true, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw SessionGone(pathForErrors, mayHaveLanded: last);
        }

        // "12345-", or "12345-55232" where it names an end: where the first range it still wants begins
        using var status = await graph.ReadJsonAsync(response, pathForErrors, ct).ConfigureAwait(false);
        if (!status.RootElement.TryGetProperty("nextExpectedRanges", out var ranges) || ranges.ValueKind != JsonValueKind.Array || ranges.GetArrayLength() == 0 || ranges[0].GetString() is not { } range)
        {
            return null;
        }

        var dash = range.IndexOf('-');
        return long.TryParse(range.AsSpan(0, dash < 0 ? range.Length : dash), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var next)
            ? next
            : throw new VfsException(VfsError.IoError, $"'{pathForErrors}': the upload session said it expects '{range}' next, which is no range of bytes");
    }

    /// <summary>
    /// An upload session that is no longer there (404), which is how Microsoft documents one that is over: the upload
    /// starts over, in a session of its own, at the next try of whoever keeps the bytes. Unavailable, so that they are
    /// kept: the answer was taken for a place that is not there, which no later try could mend. With the last piece sent
    /// and its answer never had, the session may have ended by making the file, and the message says so.
    /// </summary>
    private static VfsException SessionGone(string pathForErrors, bool mayHaveLanded) => VfsException.Unavailable(mayHaveLanded
        ? $"'{pathForErrors}': the upload session ended with the answer to its last piece never had: it is not known whether the file landed"
        : $"'{pathForErrors}': the upload session is no longer there (404): the upload starts over at its next try");

    private static bool TryCancelSession(GraphClient graph, string uploadUrl)
    {
        // best effort, fire and forget: an abandoned session expires by itself after a few days
        _ = graph.SendAsync(() => new HttpRequestMessage(HttpMethod.Delete, uploadUrl), HttpCompletionOption.ResponseContentRead, authenticated: false, idempotent: false, CancellationToken.None)
            .ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully)
                {
                    t.Result.Dispose();
                }
                else
                {
                    _ = t.Exception;
                }
            });
        return false;
    }
}
