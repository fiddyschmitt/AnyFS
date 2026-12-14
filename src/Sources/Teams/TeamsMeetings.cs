using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace AnyFS.Sources.Teams;

/// <summary>A meeting (or call) a chat held, from its "call ended" message (<c>Event/Call</c> with <c>ended</c>): when, what for, who came and for how long.</summary>
/// <param name="Started">When the call began (<c>conversationStartTime</c>); <paramref name="Ended"/> when it ended (the message's time).</param>
/// <param name="Organiser">The organiser's sign-in name (<c>meetingDetails/organizerUpn</c>).</param>
/// <param name="Kind">Teams' kind of meeting (<c>meetingType</c>: Scheduled, Adhoc…).</param>
/// <param name="ScheduledStart">The meeting's own times (<c>meetingDetails/startTime</c>, <c>endTime</c>), where it was scheduled.</param>
internal sealed record MeetingCall(DateTimeOffset? Started, DateTimeOffset? Ended, string? Subject, string? Organiser, string? Kind,
    DateTimeOffset? ScheduledStart, DateTimeOffset? ScheduledEnd, IReadOnlyList<Attendee> Attended, string? CallId);

/// <summary>Someone who joined a call, and how long they were in it (<c>partlist/part</c>).</summary>
internal sealed record Attendee(string Name, TimeSpan? Time);

/// <summary>
/// A meeting's recording, from its <c>Media_CallRecording</c> message: its video as Teams' media service serves it
/// (<c>amsVideo</c>, to the skype token: MP4, read in ranges) where the message names one, its title, its file name as
/// Teams gave it, when and how long.
/// </summary>
internal sealed record MeetingRecording(string? Video, string? Title, string? FileName, DateTimeOffset? At, TimeSpan? Length, string? CallId)
{
    /// <summary>The recording's file in the organiser's OneDrive, where the message names it (<c>onedriveForBusinessVideo</c>, else the transcript's item).</summary>
    public DriveItemRef? Drive { get; init; }

    /// <summary>Its transcript's id on that file, where the message names one (<c>onedriveForBusinessTranscript</c>).</summary>
    public string? TranscriptId { get; init; }

    /// <summary>What tells it from another recording: Teams' own id for it where the message gives one, else its video's address, else its file.</summary>
    public string Key { get; init; } = Video ?? "";
}

/// <summary>A file in SharePoint or OneDrive by its drive and its id there (as a recording's message names it), on <paramref name="Site"/>, the host's address.</summary>
internal sealed record DriveItemRef(string Site, string DriveId, string ItemId);

/// <summary>A meeting's transcript: what was said, in order, each with who said it (where told) and from when to when in the recording.</summary>
internal sealed record Transcript(IReadOnlyList<TranscriptCue> Cues);

internal sealed record TranscriptCue(string? Speaker, TimeSpan Start, TimeSpan End, string Text);

/// <summary>
/// A conversation's meetings and recordings, from its messages (spec 7.9), as a GCC High tenant's are shaped (the work
/// probe, 30-Oct-2026): the markup read as XML, each part looked for by name in either case, what is missing left out.
/// </summary>
internal static partial class TeamsMeetings
{
    /// <summary>The calls that ended, newest first, each once (by its call id).</summary>
    public static IReadOnlyList<MeetingCall> Calls(IEnumerable<TeamsMessage> messages)
    {
        var calls = new Dictionary<string, MeetingCall>(StringComparer.Ordinal);
        foreach (var message in messages.Where(m => m.MessageType.Equals("Event/Call", StringComparison.OrdinalIgnoreCase) && m.Deleted is null))
        {
            if (Markup(message.Html) is not { } root || Child(root, "ended") is null)
            {
                continue;
            }

            // a Microsoft 365 tenant's details are one level down, meetingDetails within meetingDetails (the sandbox, December 2026)
            var details = Child(root, "meetingDetails");
            details = Child(details, "meetingDetails") ?? details;

            // who came: but for a bot with no name, which is the recorder (it is in the call for as long as it records)
            var attended = Children(Child(root, "partlist"), "part")
                .Where(p => Text(p, "displayName") is not null || !(Attribute(p, "identity") ?? Text(p, "name") ?? "").StartsWith("28:", StringComparison.Ordinal))
                .Select(p => new Attendee(Text(p, "displayName") ?? Text(p, "name") ?? Attribute(p, "identity") ?? "?", Length(Text(p, "duration"))))
                .ToList();
            // its start as Teams wrote it, else (a form it does not read) its end less the longest anyone stayed
            var longest = attended.Select(a => a.Time).Max();
            var started = Time(Text(root, "conversationStartTime")) ?? (message.Composed is { } end && longest is { } span ? end - span : null);
            var call = new MeetingCall(started, message.Composed, Text(details, "subject"), Text(details, "organizerUpn"),
                Text(details, "meetingType"), Time(Text(details, "startTime")), Time(Text(details, "endTime")), attended, Text(root, "callId"));
            calls[call.CallId ?? message.Id] = call;
        }

        return calls.Values.OrderByDescending(c => c.Ended ?? c.Started ?? DateTimeOffset.MinValue).ToList();
    }

    /// <summary>
    /// The recordings that name where they are (the media service's video, the file in the organiser's OneDrive, or both),
    /// newest first, each once: by Teams' own id for the recording where its messages give one (a recording has a message
    /// as it starts, as it goes and when it is done, and the last says the most), else by its video's address or its
    /// file. A later message's word stands; what only an earlier one says is kept.
    /// </summary>
    public static IReadOnlyList<MeetingRecording> Recordings(IEnumerable<TeamsMessage> messages)
    {
        var recordings = new Dictionary<string, MeetingRecording>(StringComparer.Ordinal);
        foreach (var message in messages.Where(m => m.MessageType.EndsWith("Media_CallRecording", StringComparison.OrdinalIgnoreCase) && m.Deleted is null)
            .OrderBy(m => m.Composed ?? DateTimeOffset.MinValue))
        {
            if (Markup(message.Html) is not { } root)
            {
                continue;
            }

            var recording = Child(root, "URIObject") ?? root;
            var content = Child(recording, "RecordingContent");
            XElement? Item(string type) => Children(content, "item").FirstOrDefault(i => string.Equals(Attribute(i, "type"), type, StringComparison.OrdinalIgnoreCase));
            var video = Attribute(Item("amsVideo"), "uri");
            var transcript = Item("onedriveForBusinessTranscript");
            var drive = DriveOf(Item("onedriveForBusinessVideo")) ?? DriveOf(transcript);
            if (video is null && drive is null)
            {
                continue;
            }

            string? Identifier(string type) => Attribute(Children(Child(recording, "Identifiers"), "Id")
                .FirstOrDefault(i => string.Equals(Attribute(i, "type"), type, StringComparison.OrdinalIgnoreCase)), "value");
            var key = Identifier("AMSDocumentID") ?? video ?? $"drive:{drive!.DriveId}/{drive.ItemId}";
            recordings.TryGetValue(key, out var before);
            recordings[key] = new MeetingRecording(video ?? before?.Video, Text(recording, "Title") ?? before?.Title, Attribute(Child(recording, "OriginalName"), "v") ?? before?.FileName,
                Time(Attribute(content, "timestamp")) ?? before?.At ?? message.Composed, Length(Attribute(content, "duration")) ?? before?.Length, Identifier("callId") ?? before?.CallId)
            {
                Drive = drive ?? before?.Drive,
                TranscriptId = Attribute(transcript, "id") ?? before?.TranscriptId,
                Key = key,
            };
        }

        return recordings.Values.OrderByDescending(r => r.At ?? DateTimeOffset.MinValue).ToList();
    }

    /// <summary>
    /// The call a recording's or a transcript's message is of (its <c>callId</c>): a recording's among its identifiers, a
    /// transcript's in its content, which is JSON with its quotes escaped; null where it names none.
    /// </summary>
    public static string? CallIdOf(TeamsMessage message)
    {
        if (message.MessageType.EndsWith("Media_CallTranscript", StringComparison.OrdinalIgnoreCase))
        {
            return message.Html is { } content && TranscriptCall().Match(content) is { Success: true } named ? named.Groups[1].Value : null;
        }

        var recording = Markup(message.Html) is { } root ? Child(root, "URIObject") ?? root : null;
        return Attribute(Children(Child(recording, "Identifiers"), "Id").FirstOrDefault(i => string.Equals(Attribute(i, "type"), "callId", StringComparison.OrdinalIgnoreCase)), "value");
    }

    [System.Text.RegularExpressions.GeneratedRegex("""callId\\?"\s*:\s*\\?"([^"\\]+)""")]
    private static partial System.Text.RegularExpressions.Regex TranscriptCall();

    /// <summary>
    /// The file an item of a recording names: its drive and its id there (<c>driveId</c>, <c>driveItemId</c>), on the host
    /// of its address (<c>uri</c>), which must be a SharePoint or OneDrive one over https; null where it names none.
    /// </summary>
    private static DriveItemRef? DriveOf(XElement? item)
        => Attribute(item, "driveId") is { } drive && Attribute(item, "driveItemId") is { } id
            && Uri.TryCreate(Attribute(item, "uri"), UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps && TeamsServices.IsSharePointHost(address.Host)
            ? new DriveItemRef($"https://{address.Host}", drive, id)
            : null;

    /// <summary>An attribute's value by its name in either case; null where it has none or an empty one.</summary>
    private static string? Attribute(XElement? element, string name)
        => element?.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Trim() is { Length: > 0 } value ? value : null;

    /// <summary>A message's markup as one XML element (it holds several at its top); null where it is none or does not parse.</summary>
    private static XElement? Markup(string? content)
    {
        if (string.IsNullOrWhiteSpace(content) || !content.TrimStart().StartsWith('<'))
        {
            return null;
        }

        try
        {
            return XElement.Parse($"<markup>{content}</markup>", LoadOptions.None);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static XElement? Child(XElement? parent, string name)
        => parent?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<XElement> Children(XElement? parent, string name)
        => parent?.Elements().Where(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? [];

    private static string? Text(XElement? parent, string name) => Child(parent, name)?.Value.Trim() is { Length: > 0 } text ? text : null;

    /// <summary>A time as Teams writes one (ISO, or month/day/year as the sandbox's call messages have it), in UTC where it names no zone; a time not set (the year 1) is none.</summary>
    private static DateTimeOffset? Time(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at.Year > 1900 ? at : null;

    /// <summary>A length as Teams writes one: seconds (whole or not), <c>h:mm:ss</c>, or an XML duration (<c>PT1H2M</c>).</summary>
    internal static TimeSpan? Length(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (value.Contains(':', StringComparison.Ordinal) && TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var span))
        {
            return span;
        }

        try
        {
            return value.StartsWith('P') ? XmlConvert.ToTimeSpan(value) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
