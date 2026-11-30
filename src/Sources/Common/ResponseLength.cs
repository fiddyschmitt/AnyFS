using System.Buffers;
using System.Net;
using System.Net.Http.Headers;

namespace AnyFS.Sources.Common;

/// <summary>
/// A file's length learnt from a server without keeping the file (the rule since 9-Nov-2026: a listed length comes from the
/// listing, or from a request measured and dropped). A server that keeps to ranges answers a request for the first byte or
/// few (<see cref="First"/>) with 206 and the whole file's length in its Content-Range, and nothing more crosses the network.
/// A GET for the whole file left unread is not as cheap as it looks: HttpClient reads what is left of a body of up to a
/// megabyte so that the connection can be used again, and drops the connection after a longer one's headers. A server that
/// ignores the range answers 200 with the whole file, its length in Content-Length where it gives one; where it gives none,
/// the body is counted as it comes (<see cref="CountAsync"/>). A HEAD does as well where a server answers it truly, but not
/// every one does: GitLab's says 0 for a job's log (the lab's GitLab 19.5, 27-Oct-2026), and what Teams' media service and
/// 3DX's file servers answer to one is not known, while both are known to keep to ranges.
/// </summary>
public static class ResponseLength
{
    /// <summary>A range of the first <paramref name="bytes"/> bytes of a file.</summary>
    public static RangeHeaderValue First(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, 1);
        return new RangeHeaderValue(0, bytes - 1);
    }

    /// <summary>Whether <paramref name="response"/> answers for part of the file alone (206, or 416 for a range past its end): its Content-Length is not the file's.</summary>
    public static bool IsPart(HttpResponseMessage response)
        => response.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable;

    /// <summary>
    /// The whole file's length as <paramref name="response"/> gives it: a part's (206, 416) from its Content-Range, else its
    /// Content-Length; null where it gives none (a body sent in chunks, a part of a whole of unknown length).
    /// </summary>
    public static long? Of(HttpResponseMessage response)
        => IsPart(response) ? response.Content.Headers.ContentRange?.Length : response.Content.Headers.ContentLength;

    /// <summary>
    /// The whole file's length where <paramref name="response"/> is the answer a request for the first byte asks for
    /// (<see cref="First"/> of 1) and nothing else: 206, byte 0 to 0 of a whole whose length it says, of at least that
    /// byte, in a body it says is one byte long. Null for anything else: the whole (200); a part that starts elsewhere,
    /// is longer, or is of a whole of unknown length (<c>0-0/*</c>); a part with no Content-Range at all; an empty
    /// file's 416; and a part compressed as it was sent, whose Content-Range counts the compressed bytes (HttpClient
    /// takes the Content-Length off an answer it decompresses, so such a one says no length of its own here).
    /// <para>
    /// For a server whose way with a Range is not known: an answer that passes was made by something that read the
    /// range and kept to it, so the kind its headers name and the length are the file's own. <see cref="Of"/> takes
    /// more on trust, as is right for a server that is known to keep to ranges.
    /// </para>
    /// </summary>
    public static long? OfFirstByte(HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(response);
        return response.StatusCode == HttpStatusCode.PartialContent
            && response.Content.Headers.ContentLength == 1
            && response.Content.Headers.ContentRange is { From: 0, To: 0, Length: >= 1 and var whole } range
            && string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            ? whole
            : null;
    }

    /// <summary>
    /// What <paramref name="body"/> holds from <paramref name="from"/> to its end, the bytes before that read and let go as
    /// they come: for a server that ignores a range and sends the whole file where its end alone is wanted (a zip
    /// archive's directory). The whole is still sent, as the server chose, but it is not held: taken whole into memory
    /// first, an archive cost more than twice its size for as long as it was read, and one past 2 GB could not be read
    /// at all (the review of 21-Nov-2026, P11).
    /// </summary>
    /// <param name="length">The body's length where the server gave one, to make room for what is kept at once.</param>
    public static async Task<byte[]> FromAsync(Stream body, long from, long? length, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegative(from);
        var room = length is { } whole && whole > from ? (int)Math.Min(whole - from, Array.MaxLength) : 0;
        using var kept = new MemoryStream(room);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long at = 0;
            for (int n; (n = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0; at += n)
            {
                if (at + n > from)
                {
                    var skip = (int)Math.Max(0, from - at);
                    kept.Write(buffer, skip, n - skip);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        // its own array where it came out as long as the server said, and no second copy made of it
        return kept.Length == kept.Capacity && kept.TryGetBuffer(out var all) && all.Offset == 0 && all.Count == all.Array!.Length ? all.Array : kept.ToArray();
    }

    /// <summary>
    /// What is left of <paramref name="body"/> counted, nothing kept, on from the <paramref name="counted"/> bytes already
    /// read of it; null as soon as the count passes <paramref name="most"/> (where one is given), the rest left unread.
    /// </summary>
    public static async Task<long?> CountAsync(Stream body, long counted, long? most, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            for (int n; (n = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
            {
                counted += n;
                if (counted > most)
                {
                    return null;
                }
            }

            return counted;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
