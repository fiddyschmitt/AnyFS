using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AnyFS.Sdk;
using Microsoft.Extensions.Logging;

namespace AnyFS.Sources.Artifactory;

/// <summary>
/// Artifactory's REST API and its query language, as the source asks them (spec 7.13): at most so many requests open at
/// once (the settings' repositories at a time times the requests at a time per repository), a client's ahead of a walk's,
/// and no pace of AnyFS's own. A throttled answer (429, 503 with Retry-After) holds every request and is tried again; a
/// server that runs only so many queries at once and refuses the rest (429, after making them wait) is sent fewer at a
/// time from then on (<see cref="SendFewer"/>); a server error or a dropped connection tried again twice; a refusal of a
/// web session's access token (401) renewed once through the session and tried again; a request sent on elsewhere (a
/// file kept in a storage service: a signed address there for a time) followed, the sign-in kept to the server; errors
/// as <see cref="VfsException"/>s by status. The sending is <see cref="RequestCore"/>'s, the same for every source; what
/// is Artifactory's own is here.
/// </summary>
internal sealed class ArtifactoryApi : RequestCore
{
    private readonly ArtifactorySession _session;
    private readonly PriorityGate _queryGate;
    private long _queriesCutAt;

    // the holds a server asks for, shared by every source and client of that host; no pace besides. A client's request (a
    // listing or an open someone waits on) takes the next free slot ahead of the walk's
    public ArtifactoryApi(ArtifactorySession session, int concurrency, ILogger logger)
        : base(session, RequestPace.Unpaced("artifactory:" + session.Address.Base.Authority), Math.Clamp(concurrency, 1, 64 * 64), logger)
    {
        _session = session;

        // queries at once: as many as requests, until the server refuses some (SendFewer)
        _queryGate = new PriorityGate(Slots);
    }

    public ArtifactoryAddress Address => _session.Address;

    protected override string Product => "Artifactory";

    protected override string Host => Address.Base.Host;

    protected override string LogName => "artifactory";

    protected override Uri Server => Address.Base;

    // a download kept elsewhere (a cloud's object storage) is answered with where it is
    protected override bool FollowsRedirects => true;

    // the sign-in is the server's own: not made again for an answer from where a request was sent on to
    protected override bool MayRenew(Sent sent) => sent.SentOn is null;

    protected override TimeSpan Pause(int attempt, bool answered) => _session.Pause ?? base.Pause(attempt, answered);

    protected override void OnHold(TimeSpan hold, HttpResponseMessage response, string? kind, string what)
        => Logger.LogInformation("artifactory: {Host} asks AnyFS to wait {Seconds:N0} s ({Status}); the request it answered so: {What}", Host, hold.TotalSeconds, (int)response.StatusCode, what);

    // a query refused as one too many (429 with no time to wait) is its caller's to send again (OneTooManyException)
    protected override Exception? Refusal(HttpResponseMessage response, Sent sent)
        => sent.Hint is QueryTurn && response.StatusCode == HttpStatusCode.TooManyRequests && response.Headers.RetryAfter is null ? new OneTooManyException() : null;

    // A query's place among the queries is taken as each try of it is sent, and given back by the core when the try ends
    // with no answer to read. It was taken round the whole request, pauses and all: with the server sent one query at a
    // time, the next waited a second behind a query that was only waiting to be asked again (the review of 21-Nov-2026)
    protected override Task TakePlaceAsync(object? hint, CancellationToken ct) => hint is QueryTurn turn ? turn.TakeAsync(ct) : Task.CompletedTask;

    protected override void GivePlaceBack(object? hint) => (hint as QueryTurn)?.GiveBack();

    /// <summary>
    /// One asking of a query, given to the core with its request: its place among the queries the server is sent at
    /// once, which it has from when a try of it is sent until that try comes to nothing or its answer has been read.
    /// </summary>
    private sealed class QueryTurn(PriorityGate gate)
    {
        private int _held;

        /// <summary>When the try that has, or last had, the place was sent.</summary>
        public long SentAt { get; private set; }

        public async Task TakeAsync(CancellationToken ct)
        {
            await gate.WaitAsync(urgent: !Walks.Current, ct).ConfigureAwait(false);
            SentAt = System.Diagnostics.Stopwatch.GetTimestamp();
            Volatile.Write(ref _held, 1);
        }

        /// <summary>Gives the place back, where it is held: by the core for a try that got no answer to read, by the query once it has read one, or failed.</summary>
        public void GiveBack()
        {
            if (Interlocked.Exchange(ref _held, 0) == 1)
            {
                gate.Release();
            }
        }
    }

    protected override VfsException NotData(HttpResponseMessage response, string what)
        => new(VfsError.IoError, $"Artifactory ({Host}) answered {what} with {ContentType(response)}, not data.");

    /// <summary>One REST call's JSON (<paramref name="relative"/> to <c>api/</c>).</summary>
    public async Task<JsonDocument> GetAsync(string relative, CancellationToken ct)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, Address.Api(relative)), relative, ct).ConfigureAwait(false);
        return await JsonAsync(response, relative, ct).ConfigureAwait(false);
    }

    /// <summary>One REST call's JSON, or null where Artifactory answers 404 (a thing that is not there, or not to this account).</summary>
    public Task<JsonDocument?> FindAsync(string relative, CancellationToken ct) => FoundAsync(GetAsync(relative, ct));


    /// <summary>
    /// A query's items (<c>items.find(…)</c>, posted as text), read as they arrive: up to <paramref name="most"/> of them,
    /// and whether there were more (the rest is not read: the answer is let go of, and the server stops making it). The
    /// <paramref name="what"/> is for messages and the Operations tab. A query that may find a great many
    /// (<paramref name="streamed"/>) asks the server to read its database a batch at a time (<c>stream: true</c>) rather
    /// than all it finds at once; it is not given a limit instead, since Artifactory applies one before it leaves out what
    /// the account may not read, and an answer cut short that way looks whole.
    /// </summary>
    public async Task<AqlAnswer> AqlAsync(string query, int most, string what, CancellationToken ct, bool streamed = false)
    {
        for (int refusals = 0, breaks = 0; ;)
        {
            var turn = new QueryTurn(_queryGate);
            TimeSpan? brokeOff = null;
            try
            {
                return await AqlNowAsync(query, most, what, streamed, turn, ct).ConfigureAwait(false);
            }
            catch (OneTooManyException)
            {
                // its place is given back first: it goes again when there is one under what the server takes
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                // The answer began, and the connection was lost part way through it. That was the query's failure at
                // once, where a request that gets no answer is sent again: a walk then read the repository a folder at a
                // time, or went without what had changed in it (the review of 21-Nov-2026, N20). It is asked again from
                // the start, as often and after the same pauses as a request that got no answer, its place given back first.
                if (++breaks >= Attempts)
                {
                    throw new VfsException(VfsError.Unavailable, $"Artifactory ({Host}) broke off its answer to {what}: {ex.Message}", ex);
                }

                Logger.LogInformation("artifactory: {Host} broke off its answer to {What} ({Error}); asking again", Host, what, ex.Message);
                brokeOff = Pause(breaks, answered: false);
            }
            finally
            {
                // the place the answer came with, once it has been read or its reading has failed
                turn.GiveBack();
            }

            if (brokeOff is { } pause)
            {
                await Task.Delay(pause, ct).ConfigureAwait(false);
            }
            else if (!SendFewer(turn.SentAt))
            {
                // one at a time already: the server is busy with others' queries, and made this one wait before it refused it
                if (++refusals >= ThrottledAttempts)
                {
                    throw new VfsException(VfsError.Unavailable, $"Artifactory ({Host}) is busy with other queries and refused {what} {refusals} times (429)");
                }

                await Task.Delay(TimeSpan.FromSeconds(refusals), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// A query was refused as one too many (429): Artifactory runs so many at once, makes the rest wait ten seconds, then
    /// refuses them. Half as many are sent at a time from here on, once for all those refused together (each was sent
    /// before the cut the first of them made). False where they go one at a time already.
    /// </summary>
    private bool SendFewer(long sentAt)
    {
        if (sentAt < Interlocked.Read(ref _queriesCutAt))
        {
            return true;
        }

        var fewer = Math.Max(1, _queryGate.Slots / 2);
        if (fewer >= _queryGate.Slots)
        {
            return false;
        }

        Interlocked.Exchange(ref _queriesCutAt, System.Diagnostics.Stopwatch.GetTimestamp());
        _queryGate.Shrink(fewer);
        Logger.LogInformation("artifactory: {Host} refuses queries beyond those it runs at once (429); AnyFS sends it {Count} at a time from now on", Host, fewer);
        return true;
    }

    /// <summary>A query refused as one too many.</summary>
    private sealed class OneTooManyException : Exception;

    private async Task<AqlAnswer> AqlNowAsync(string query, int most, string what, bool streamed, QueryTurn turn, CancellationToken ct)
    {
        using var response = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Address.Api("search/aql")) { Content = new StringContent(query, Encoding.UTF8, "text/plain") };
            if (streamed)
            {
                request.Headers.TryAddWithoutValidation("stream", "true");
            }

            return request;
        }, what, ct, HttpCompletionOption.ResponseHeadersRead, turn).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var reader = new AqlReader();
        var items = new List<ArtItem>();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var filled = 0;
            var final = false;
            while (true)
            {
                int consumed;
                try
                {
                    consumed = reader.Read(buffer.AsSpan(0, filled), final, items);
                }
                catch (JsonException ex)
                {
                    throw new VfsException(VfsError.IoError, $"Artifactory answered {what} with JSON AnyFS cannot read: {ex.Message}", ex);
                }

                if (items.Count > most)
                {
                    items.RemoveRange(most, items.Count - most);
                    return new AqlAnswer(items, More: true);
                }

                if (final || reader.Done)
                {
                    // cut at a limit of the server's own (a hosted Artifactory's half a million): there was more
                    return new AqlAnswer(items, More: reader.Trimmed);
                }

                // what is left is the start of something not all here yet: more of it, in a buffer that holds it
                filled -= consumed;
                if (filled > 0 && consumed > 0)
                {
                    buffer.AsSpan(consumed, filled).CopyTo(buffer);
                }

                if (filled == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, filled).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }

                // a connection lost here is the caller's to ask again for (AqlAsync)
                var read = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
                final = read == 0;
                filled += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// A file's bytes from <paramref name="offset"/> on (a Range request, where it is not the start): the response with its
    /// body unread, for the caller to stream and dispose. A server that ignores the range answers 200 with the whole file.
    /// </summary>
    public Task<HttpResponseMessage> OpenAsync(Uri url, long offset, string what, CancellationToken ct)
        => SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
            }

            return request;
        }, what, ct, HttpCompletionOption.ResponseHeadersRead);

    protected override string Who => _session.Settings.Who;

    protected override string? Words(string body) => Message(body);

    // a call this server does not have, or does not take in this form (an edition without it, a query it cannot run)
    protected override VfsException Error(HttpStatusCode status, string what, string? message)
        => status is HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented
            ? new VfsException(VfsError.NotSupported, $"Artifactory would not take {what} ({(int)status}){(message is null ? "" : ": " + message)}", new HttpRequestException(message, null, status))
            : base.Error(status, what, message);
    /// <summary>Artifactory's own words for an error: the messages of its <c>errors</c>, else a short start of a body that is not a page.</summary>
    internal static string? Message(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var text = body.Trim();
        if (text.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                var parts = doc.RootElement.Arr("errors").Select(e => e.Str("message")).Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
                if (parts.Count > 0)
                {
                    return string.Join("; ", parts);
                }

                return doc.RootElement.Str("message") ?? doc.RootElement.Str("error");
            }
            catch (JsonException)
            {
            }
        }

        return text.StartsWith('<') ? null : text.Length <= 200 ? text : text[..200];
    }
}

/// <summary>A query's items as read: all of them, or the first so many with <paramref name="More"/> there (not read, or cut off by the server at a limit of its own).</summary>
internal sealed record AqlAnswer(List<ArtItem> Items, bool More);

/// <summary>
/// Reads the answer to <c>items.find</c> as it arrives, a buffer at a time: <c>{"results":[{…},{…}],"range":{…}}</c>. Each
/// item is read once it is all there, straight into an <see cref="ArtItem"/>: an answer of a million items is never held
/// as text or as a document. A folder's path, the same for every item in it, is one string.
/// </summary>
internal sealed class AqlReader
{
    private enum Phase
    {
        Start,
        Top,
        Results,
        Done,
    }

    private JsonReaderState _state;
    private Phase _phase;
    private string? _lastFolder;

    /// <summary>Whether the whole answer has been read.</summary>
    public bool Done => _phase == Phase.Done;

    /// <summary>Whether the server says it cut the answer short at a limit of its own (<c>range.notification</c>: "…results are trimmed").</summary>
    public bool Trimmed { get; private set; }

    /// <summary>Reads what is whole in <paramref name="data"/>, adding the items it holds; how many bytes it took (the rest wants more after it).</summary>
    public int Read(ReadOnlySpan<byte> data, bool final, List<ArtItem> into)
    {
        var reader = new Utf8JsonReader(data, final, _state);
        while (_phase != Phase.Done)
        {
            var before = reader;
            if (!reader.Read())
            {
                reader = before;
                break;
            }

            var whole = true;
            switch (_phase)
            {
                case Phase.Start:
                    _phase = reader.TokenType == JsonTokenType.StartObject ? Phase.Top : throw new JsonException("not an object");
                    break;

                case Phase.Top when reader.TokenType == JsonTokenType.EndObject:
                    _phase = Phase.Done;
                    break;

                case Phase.Top when reader.TokenType == JsonTokenType.PropertyName:
                    if (reader.ValueTextEquals("results"u8))
                    {
                        whole = reader.Read();
                        if (whole)
                        {
                            _phase = reader.TokenType == JsonTokenType.StartArray ? Phase.Results : throw new JsonException("results is not a list");
                        }
                    }
                    else if (reader.ValueTextEquals("range"u8))
                    {
                        whole = Whole(ref reader) && ReadRange(ref reader);
                    }
                    else
                    {
                        whole = reader.TrySkip();
                    }

                    break;

                case Phase.Results when reader.TokenType == JsonTokenType.EndArray:
                    _phase = Phase.Top;
                    break;

                case Phase.Results when reader.TokenType == JsonTokenType.StartObject:
                    var item = reader;
                    whole = item.TrySkip();
                    if (whole && ReadItem(ref reader) is { } read)
                    {
                        into.Add(read);
                    }

                    break;

                default:
                    whole = reader.TrySkip();
                    break;
            }

            if (!whole)
            {
                // not all here yet: from before it again, with more
                reader = before;
                break;
            }
        }

        _state = reader.CurrentState;
        return (int)reader.BytesConsumed;
    }

    /// <summary>Whether the value after the property name the reader is at is all here (the reader is not moved).</summary>
    private static bool Whole(ref Utf8JsonReader reader)
    {
        var probe = reader;
        return probe.Read() && probe.TrySkip();
    }

    /// <summary>The range object after its property name, all of it here: whether it says the answer was cut short.</summary>
    private bool ReadRange(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            return reader.TrySkip();
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var notification = reader.ValueTextEquals("notification"u8);
            reader.Read();
            if (notification && reader.TokenType == JsonTokenType.String && reader.GetString() is { Length: > 0 })
            {
                Trimmed = true;
            }
            else
            {
                reader.TrySkip();
            }
        }

        return true;
    }

    /// <summary>
    /// One item, all of it here, from its opening brace to its closing one: <c>path</c> is its folder's (<c>.</c> for the
    /// repository's root), and the root is an item too, named <c>.</c>, which is nobody's child: null for it.
    /// </summary>
    private ArtItem? ReadItem(ref Utf8JsonReader reader)
    {
        string? folder = null;
        string? name = null;
        string? sha1 = null;
        var isFolder = false;
        long size = 0;
        DateTimeOffset? created = null;
        DateTimeOffset? modified = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("path"u8))
            {
                reader.Read();
                folder = _lastFolder is not null && reader.ValueTextEquals(_lastFolder) ? _lastFolder : _lastFolder = reader.GetString();
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                reader.Read();
                name = reader.GetString();
            }
            else if (reader.ValueTextEquals("type"u8))
            {
                reader.Read();
                isFolder = reader.ValueTextEquals("folder"u8);
            }
            else if (reader.ValueTextEquals("size"u8))
            {
                reader.Read();
                size = reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var n) ? n
                    : reader.TokenType == JsonTokenType.String && long.TryParse(reader.GetString(), out var s) ? s : 0;
            }
            else if (reader.ValueTextEquals("created"u8))
            {
                reader.Read();
                created = Time(ref reader);
            }
            else if (reader.ValueTextEquals("modified"u8))
            {
                reader.Read();
                modified = Time(ref reader);
            }
            else if (reader.ValueTextEquals("actual_sha1"u8))
            {
                reader.Read();
                sha1 = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            }
            else
            {
                reader.Read();
                reader.TrySkip();
            }
        }

        if (string.IsNullOrEmpty(name) || name == ".")
        {
            return null;
        }

        folder = folder is null or "." or "/" ? "" : folder.Trim('/');
        return new ArtItem(folder, name, isFolder, isFolder ? 0 : Math.Max(0, size), created, modified, isFolder ? null : ArtItem.Hex(sha1));
    }

    private static DateTimeOffset? Time(ref Utf8JsonReader reader)
        => reader.TokenType != JsonTokenType.String ? null : reader.TryGetDateTimeOffset(out var time) ? time : Json.ParseDate(reader.GetString());
}
