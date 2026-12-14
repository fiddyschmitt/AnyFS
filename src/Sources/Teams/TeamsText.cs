using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.Teams;

/// <summary>
/// A conversation as Markdown (spec 7.9): a channel post (the opening message and its replies) or a whole chat, oldest
/// first, each message headed by who sent it and when, its HTML body converted as the SharePoint pages and Outlook bodies
/// are (ReverseMarkdown), with what it quotes or forwards as a quotation headed by whose it was, its subject and its
/// cards. System activities (a member added, a call, a rename) are left out. UTF-8, no byte-order mark.
/// A message is converted once however often its thread is named or built (<see cref="Converted"/>).
/// </summary>
/// <summary>A conversation's attachments' names in its attachments folder: an inline image's by its address, a shared file's by its.</summary>
internal sealed record AttachmentNames(IReadOnlyDictionary<string, string> Images, IReadOnlyDictionary<string, string> Files)
{
    public static readonly AttachmentNames None = new(new Dictionary<string, string>(), new Dictionary<string, string>());

    /// <summary>Its meeting recordings' names in its recordings folder, each by its recording (<see cref="MeetingRecording.Key"/>).</summary>
    public IReadOnlyDictionary<string, string> Recordings { get; init; } = new Dictionary<string, string>();

    /// <summary>Its recordings' transcripts' names there (the Markdown ones), each by its recording.</summary>
    public IReadOnlyDictionary<string, string> Transcripts { get; init; } = new Dictionary<string, string>();
}

internal static class TeamsText
{
    /// <summary>
    /// Bumped when what the Markdown files hold, or what the tree's folders are named, changes: the sizes in the listings
    /// a run before saved would no longer be the files', so they are not read back.
    /// </summary>
    public const int Format = 5;


    // a message's Markdown body, by the message itself: a fetched page's messages are reused for every naming and build
    // until the page is fetched again, so each is converted once (a posts folder named and built its roots three times)
    private static readonly ConditionalWeakTable<TeamsMessage, string> Converted = new();

    /// <summary>
    /// A channel post: the address that opens it in Teams (<paramref name="link"/>, where given) on the first line, then the
    /// thread's messages (the root first, then its replies in time order) under a heading.
    /// </summary>
    public static byte[] Post(IReadOnlyList<TeamsMessage> thread, Func<string?, string> nameOf, AttachmentNames? attachments = null, string? link = null)
    {
        var text = Start(link);
        var root = thread[0];
        var heading = Headline(root) ?? $"{Who(root, nameOf)} · {Stamp(root.Composed, "d MMM yyyy HH:mm")}";
        text.Append("# ").Append(Clean(heading)).Append("\n\n");
        Conversation(text, thread, nameOf, attachments ?? AttachmentNames.None, headed: root);
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>
    /// A chat: the address that opens it in Teams (where given) on the first line, its title, what it is (<paramref name="details"/>:
    /// its kind, members, who started it and when, its pinned messages…), then its messages, oldest first.
    /// </summary>
    public static byte[] Chat(IReadOnlyList<TeamsMessage> messages, string title, Func<string?, string> nameOf, AttachmentNames? attachments = null, ChatDetails? details = null)
    {
        var text = Start(details?.Link);
        text.Append("# ").Append(Clean(title)).Append("\n\n");
        if (details is not null)
        {
            Details(text, details, nameOf);
        }

        Conversation(text, messages, nameOf, attachments ?? AttachmentNames.None);
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>How many of a chat's members chat.md names (a meeting's chat can have hundreds).</summary>
    public const int MembersShown = 50;

    private static void Details(StringBuilder text, ChatDetails details, Func<string?, string> nameOf)
    {
        text.Append("- Kind: ").Append(details.Kind switch { ChatKind.OneOnOne => "1:1 chat", ChatKind.Meeting => "Meeting chat", _ => "Group chat" }).Append('\n');
        if (details.Members.Count > 0)
        {
            var more = details.MemberCount - details.Members.Count;
            text.Append(CultureInfo.InvariantCulture, $"- Members ({details.MemberCount:N0}): ").AppendJoin(", ", details.Members.Select(Clean))
                .Append(more > 0 ? string.Create(CultureInfo.InvariantCulture, $" and {more:N0} more") : "").Append('\n');
        }

        if (details.Started is not null || details.StartedBy is not null)
        {
            text.Append("- Started: ").Append(Stamp(details.Started, "yyyy-MM-dd HH:mm") ?? "?").Append(details.StartedBy is { } who ? $" by {Clean(who)}" : "").Append('\n');
        }

        if (details.External)
        {
            text.Append("- With people from other organisations\n");
        }

        if (details.Muted)
        {
            text.Append("- Muted\n");
        }

        if (details.Pinned.Count > 0)
        {
            text.Append("- Pinned:\n");
            foreach (var message in details.Pinned)
            {
                text.Append("  - ").Append(Clean(Who(message, nameOf))).Append(", ").Append(Stamp(message.Composed, "yyyy-MM-dd HH:mm") ?? "?")
                    .Append(Headline(message) is { } first ? $": {Clean(first)}" : "").Append('\n');
            }
        }

        if (details.Earlier is { } earlier)
        {
            text.Append("- Earlier messages: ").Append(earlier).Append('\n');
        }

        text.Append('\n');
    }

    /// <summary>A file's text so far: the address that opens its thing in Teams on the first line, as a SharePoint page's Markdown starts with the page's.</summary>
    private static StringBuilder Start(string? link) => link is null ? new StringBuilder() : new StringBuilder(link).Append("\n\n");

    /// <summary>
    /// <c>groups.md</c> (the account's groups) or <c>all-groups.md</c> (every group): what the groups are and where they came
    /// from, a table of them all (name, kind, visibility, team, the account's part, email), then each one's details, every
    /// field known. Sorted by name.
    /// </summary>
    public static byte[] Groups(GroupsDirectory directory, string account)
    {
        var groups = directory.Groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Id, StringComparer.Ordinal).ToList();
        string You(GroupInfo g) => directory.Owner.Contains(g.Id) ? "owner" : directory.Member.Contains(g.Id) ? "member" : "";
        string YesNo(bool? b) => b switch { true => "yes", false => "no", _ => "" };

        var text = new StringBuilder(directory.Scope is GroupsScope.Organisation or GroupsScope.Visible ? "# All groups\n\n" : "# Your groups\n\n");
        var mine = groups.Count(g => You(g).Length > 0);
        var kinds = string.Join(", ", groups.GroupBy(g => g.Kind ?? "Group").OrderByDescending(k => k.Count()).Select(k => $"{k.Count():N0} {Plural(k.Key, k.Count())}"));
        switch (directory.Scope)
        {
            case GroupsScope.Organisation:
                text.Append(CultureInfo.InvariantCulture, $"Every group in the organisation, as {directory.From} lists them for {account}: {groups.Count:N0} ({kinds}; {groups.Count(g => g.Team == true):N0} with a team). ")
                    .Append(CultureInfo.InvariantCulture, $"{account} is in {mine:N0} of them (groups.md lists those).\n\n");
                break;
            case GroupsScope.Visible:
                text.Append(CultureInfo.InvariantCulture, $"The groups {account} can see, from {directory.From}: {groups.Count:N0}, being every public group and the private ones it is in. It is in {mine:N0} of them. ")
                    .Append("Private groups it is not in are not listed, and whether a group it is not in has a team is not known: Teams on the web has handed out no token that can list every group (Microsoft 365's never does; GCC High's does as it gets round to it, and every group is listed here then).\n\n");
                break;
            case GroupsScope.Yours:
                text.Append(CultureInfo.InvariantCulture, $"The groups {account} is in, as {directory.From} lists them: {groups.Count:N0} ({kinds}). It owns {groups.Count(g => directory.Owner.Contains(g.Id)):N0} of them. ")
                    .Append("Every group in the organisation is in all-groups.md.\n\n");
                break;
            default:
                text.Append(CultureInfo.InvariantCulture, $"The groups of {account}'s own teams, from {directory.From}: {groups.Count:N0}. ")
                    .Append("Its other groups need Microsoft Graph's token, which Teams on the web hands out in GCC High (as it gets round to it; AnyFS asks for it in the background) and never in Microsoft 365.\n\n");
                break;
        }

        text.Append("| Group | Kind | Visibility | Team | You | Email |\n|---|---|---|---|---|---|\n");
        foreach (var g in groups)
        {
            text.Append(CultureInfo.InvariantCulture, $"| {Cell(g.Name)} | {Cell(g.Kind)} | {Cell(g.Visibility)} | {YesNo(g.Team)} | {You(g)} | {Cell(g.Mail)} |\n");
        }

        text.Append("\n## Details\n");
        foreach (var g in groups)
        {
            text.Append("\n### ").Append(Clean(g.Name)).Append("\n\n");
            void Field(string name, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    text.Append("- ").Append(name).Append(": ").Append(Clean(value)).Append('\n');
                }
            }

            Field("Kind", g.Kind is null ? null : g.Team == true ? $"{g.Kind}, with a team" : g.Kind);
            Field("Visibility", g.Visibility);
            Field("You", You(g));
            Field("Members", g.Members?.ToString("N0", CultureInfo.InvariantCulture));
            Field("Email", g.Mail);
            Field("Alias", g.Alias);
            Field("Site", g.SiteUrl);
            Field("Created", Stamp(g.Created, "yyyy-MM-dd HH:mm"));
            Field("Renewed", Stamp(g.Renewed, "yyyy-MM-dd HH:mm"));
            Field("Expires", Stamp(g.Expires, "yyyy-MM-dd HH:mm"));
            Field("Classification", g.Classification);
            Field("Membership", g.Dynamic ? $"dynamic{(g.MembershipRule is { Length: > 0 } rule ? $", by the rule {rule}" : "")}" : null);
            Field("Synced from on-premises", YesNo(g.OnPremisesSynced));
            Field("Can be given roles", YesNo(g.RoleAssignable));
            Field("Description", g.Description);
            Field("Id", g.Id);
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary><c>groups.md</c> or <c>all-groups.md</c> when the groups could not be read: why, rather than a root that fails to list.</summary>
    public static byte[] GroupsUnread(string why) => Unread("Groups", "The groups", why);

    /// <summary>A file built behind the listings (groups.md, calls.md…) when what it shows could not be read: why.</summary>
    public static byte[] Unread(string title, string what, string why) => Encoding.UTF8.GetBytes($"# {title}\n\n{what} could not be read: {Clean(why)}\n");

    /// <summary><c>groups.md</c> or <c>all-groups.md</c> until its first reading lands (each is read behind the listings, which never wait on it).</summary>
    public static byte[] GroupsBeingRead() => Encoding.UTF8.GetBytes("# Groups\n\nThe groups are being read; this file fills in shortly (a large organisation's take minutes).\n");

    private static string Plural(string kind, int count) => count == 1 ? kind : kind.EndsWith("list", StringComparison.Ordinal) ? kind + "s" : kind.Replace("group", "groups", StringComparison.Ordinal);

    /// <summary>
    /// <c>calls.md</c>: the account's call history, newest first: when, which way, with whom, what kind, how it went, and how
    /// long it lasted (from the answer to the end).
    /// </summary>
    public static byte[] Calls(IReadOnlyList<CallRecord> calls)
    {
        var text = new StringBuilder("# Calls\n\n");
        text.Append(CultureInfo.InvariantCulture, $"The account's call history as Teams keeps it: {calls.Count:N0} call{(calls.Count == 1 ? "" : "s")}, newest first.\n");
        if (calls.Count > 0)
        {
            text.Append("\n| When | Which way | With | Kind | How it went | Length |\n|---|---|---|---|---|---|\n");
            foreach (var call in calls)
            {
                var incoming = string.Equals(call.Direction, "incoming", StringComparison.OrdinalIgnoreCase);
                var with = incoming ? call.Originator : call.Target;
                var others = call.Participants > 2 ? $"{with ?? "?"} (+{call.Participants - 2})" : with;
                var length = call.Connected is { } from && call.End is { } to && to > from ? Duration(to - from) : "";
                text.Append(CultureInfo.InvariantCulture, $"| {Stamp(call.Start, "yyyy-MM-dd HH:mm")} | {Cell(incoming ? "In" : string.Equals(call.Direction, "outgoing", StringComparison.OrdinalIgnoreCase) ? "Out" : call.Direction)} | {Cell(others)} | {Cell(CallKind(call.Type))} | {Cell(Outcome(call.State))} | {length} |\n");
            }
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static string? CallKind(string? type) => type?.ToLowerInvariant() switch
    {
        "twoparty" => "1:1",
        "group" or "multiparty" => "Group",
        "meeting" => "Meeting",
        _ => Words(type),
    };

    private static string? Outcome(string? state) => state?.ToLowerInvariant() switch
    {
        "accepted" => "Answered",
        "missed" => "Missed",
        "declined" => "Declined",
        "voicemail" => "Voicemail",
        "transferred" => "Transferred",
        "forwarded" => "Forwarded",
        _ => Words(state),
    };

    private static string Duration(TimeSpan span) => span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : span.ToString(@"m\:ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// <c>meeting.md</c>: a meeting as its chat names it (<paramref name="info"/>: its subject, when it is scheduled for, how
    /// it repeats, where, its organiser, its kind, the account's answer, whether it was cancelled, the address to join it);
    /// then each time it was held as Teams recorded it, newest first (from its start to its end, and who came and for how
    /// long, longest first; what its call says of it besides); then its recordings, each linked to its file in the
    /// recordings folder.
    /// </summary>
    public static byte[] Meeting(string title, MeetingInfo? info, string? organiser, IReadOnlyList<MeetingCall> calls, IReadOnlyList<MeetingRecording> recordings,
        IReadOnlyDictionary<string, string> files, string? link, IReadOnlyDictionary<string, string>? transcripts = null)
    {
        var text = Start(link).Append("# ").Append(Clean(title)).Append("\n\n");
        if (info is not null)
        {
            void Detail(string name, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    text.Append("- ").Append(name).Append(": ").Append(Clean(value)).Append('\n');
                }
            }

            Detail("Subject", info.Subject);
            Detail("Scheduled", info.Start is null && info.End is null ? null : Span(info.Start, info.End));
            Detail("Repeats", info.Recurrence);
            Detail("Location", info.Location);
            Detail("Organiser", organiser);
            Detail("Kind", Words(info.Kind));
            Detail("Your answer", Words(info.Response));
            Detail("Cancelled", info.Cancelled ? "yes" : null);
            Detail("Join", info.JoinUrl is { } join ? $"<{join}>" : null);
            text.Append('\n');
        }

        text.Append(CultureInfo.InvariantCulture, $"Held {calls.Count:N0} time{(calls.Count == 1 ? "" : "s")} as Teams recorded it, newest first; {recordings.Count:N0} recording{(recordings.Count == 1 ? "" : "s")}.\n");
        foreach (var call in calls)
        {
            text.Append("\n## ").Append(Span(call.Started, call.Ended)).Append("\n\n");
            void Field(string name, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    text.Append("- ").Append(name).Append(": ").Append(Clean(value)).Append('\n');
                }
            }

            Field("Subject", call.Subject);
            Field("Organiser", call.Organiser);
            Field("Kind", Words(call.Kind));
            Field("Scheduled", call.ScheduledStart is null && call.ScheduledEnd is null ? null : Span(call.ScheduledStart, call.ScheduledEnd));
            if (call.Attended.Count > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $"- Attended ({call.Attended.Count:N0}): ")
                    .AppendJoin(", ", call.Attended.OrderByDescending(a => a.Time ?? TimeSpan.Zero).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(a => a.Time is { } time ? $"{Clean(a.Name)} ({Duration(time)})" : Clean(a.Name)))
                    .Append('\n');
            }
        }

        if (recordings.Count > 0)
        {
            text.Append("\n## Recordings\n\n");
            foreach (var recording in recordings)
            {
                text.Append("- ").Append(Stamp(recording.At, "yyyy-MM-dd HH:mm") ?? "?").Append(recording.Title is { } name ? $": {Clean(name)}" : "")
                    .Append(recording.Length is { } length ? $" ({Duration(length)})" : "")
                    .Append(files.TryGetValue(recording.Key, out var file) ? $", [{Escape(file)}](<recordings/{file}>)" : ", its video not served now")
                    .Append(transcripts is not null && transcripts.TryGetValue(recording.Key, out var said) ? $", transcript [{Escape(said)}](<recordings/{said}>)" : "")
                    .Append('\n');
            }
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>
    /// A recording's transcript as Markdown: what it is of, then what was said, in order: who (where the transcript tells)
    /// and from when in the recording, what one person said on end run together as a paragraph.
    /// </summary>
    public static byte[] TranscriptMarkdown(MeetingRecording recording, Transcript transcript)
    {
        var text = new StringBuilder("# Transcript");
        if ((recording.Title ?? recording.FileName) is { } title)
        {
            text.Append(": ").Append(Clean(title));
        }

        text.Append("\n\n");
        if (recording.At is not null)
        {
            text.Append("- Recorded: ").Append(Stamp(recording.At, "yyyy-MM-dd HH:mm")).Append(recording.Length is { } length ? $" ({Duration(length)})" : "").Append('\n');
        }

        var speakers = transcript.Cues.Select(c => c.Speaker).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (speakers.Count > 0)
        {
            text.Append(CultureInfo.InvariantCulture, $"- Speakers ({speakers.Count:N0}): ").AppendJoin(", ", speakers.Select(Clean)).Append('\n');
        }

        text.Append('\n');
        if (transcript.Cues.Count == 0)
        {
            text.Append("*Nothing was said.*\n");
        }

        for (var i = 0; i < transcript.Cues.Count;)
        {
            // what one speaker said on end: one paragraph, from where it began
            var first = transcript.Cues[i];
            var said = new StringBuilder(Clean(first.Text));
            for (i++; i < transcript.Cues.Count && string.Equals(transcript.Cues[i].Speaker, first.Speaker, StringComparison.OrdinalIgnoreCase); i++)
            {
                said.Append(' ').Append(Clean(transcript.Cues[i].Text));
            }

            text.Append("**").Append(Clean(first.Speaker ?? "Someone")).Append("**  ·  ").Append(Offset(first.Start, false)).Append("\n\n").Append(said).Append("\n\n");
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>
    /// A recording's transcript as WebVTT, for a player to show beside the video of the same name: a cue for each thing
    /// said, from when to when, with who said it as the cue's voice.
    /// </summary>
    public static byte[] TranscriptVtt(Transcript transcript)
    {
        var text = new StringBuilder("WEBVTT\n");
        foreach (var cue in transcript.Cues)
        {
            // a cue's end is after its start; its text is on one line, its markup's own characters written as WebVTT escapes them
            var end = cue.End > cue.Start ? cue.End : cue.Start + TimeSpan.FromSeconds(1);
            var said = Clean(cue.Text).Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
            text.Append('\n').Append(Offset(cue.Start, true)).Append(" --> ").Append(Offset(end, true)).Append('\n')
                .Append(cue.Speaker is { } speaker ? $"<v {Clean(speaker).Replace('>', ' ')}>{said}</v>" : said).Append('\n');
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>A time into a recording: <c>h:mm:ss</c> for reading, <c>hh:mm:ss.fff</c> as WebVTT writes one.</summary>
    private static string Offset(TimeSpan at, bool vtt)
        => vtt
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)at.TotalHours:00}:{at.Minutes:00}:{at.Seconds:00}.{at.Milliseconds:000}")
            : string.Create(CultureInfo.InvariantCulture, $"{(int)at.TotalHours}:{at.Minutes:00}:{at.Seconds:00}");

    /// <summary>A transcript entry's text that is a WebVTT voice span (<c>&lt;v Jane Doe&gt;Hello&lt;/v&gt;</c>): who, and what was said; null for any other.</summary>
    internal static (string Speaker, string Text)? Voice(string text)
    {
        var said = text.Trim();
        if (!said.StartsWith("<v ", StringComparison.OrdinalIgnoreCase) || said.IndexOf('>', StringComparison.Ordinal) is not (> 3 and var close))
        {
            return null;
        }

        var speaker = said[3..close].Trim();
        var rest = said[(close + 1)..];
        rest = rest.EndsWith("</v>", StringComparison.OrdinalIgnoreCase) ? rest[..^4] : rest;
        return speaker.Length == 0 ? null : (speaker, WebUtility.HtmlDecode(rest).Trim());
    }

    /// <summary>A span of time: its start, its end (the time alone on the same day), and how long it lasted.</summary>
    private static string Span(DateTimeOffset? from, DateTimeOffset? to)
    {
        var start = Stamp(from, "yyyy-MM-dd HH:mm") ?? "?";
        var end = to is not { } until ? "?" : Stamp(until, from is { } since && since.ToLocalTime().Date == until.ToLocalTime().Date ? "HH:mm" : "yyyy-MM-dd HH:mm");
        return $"{start} – {end}" + (from is { } a && to is { } b && b > a ? $" ({Duration(b - a)})" : "");
    }

    /// <summary>
    /// A message as the conversation shows it: a meeting recording as what it is (its title, its length, a link to its file
    /// in the recordings folder), a transcript as where it is kept, any other as its body.
    /// </summary>
    private static string Shown(TeamsMessage message, AttachmentNames attachments, Func<string?, string> nameOf)
    {
        if (message.MessageType.EndsWith("Media_CallRecording", StringComparison.OrdinalIgnoreCase))
        {
            // a message of a recording that never said it was done (still going, or it failed)
            if (TeamsMeetings.Recordings([message]) is not [var recording])
            {
                return "*🎥 A meeting recording (not finished, as far as this message says).*";
            }

            return $"*🎥 Meeting recording{(recording.Title is { } title ? $": {Clean(title)}" : "")}{(recording.Length is { } length ? $" ({Duration(length)})" : "")}*"
                + (attachments.Recordings.TryGetValue(recording.Key, out var file) ? $" — [{Escape(file)}](<recordings/{file}>)" : "")
                + (attachments.Transcripts.TryGetValue(recording.Key, out var said) ? $" — transcript [{Escape(said)}](<recordings/{said}>)" : "");
        }

        return message.MessageType.EndsWith("Media_CallTranscript", StringComparison.OrdinalIgnoreCase)
            ? "*📝 A meeting transcript (Teams keeps it in the organiser's OneDrive; a recording's is beside it in the recordings folder).*"
            : Linked(message, attachments, nameOf);
    }

    /// <summary>
    /// <c>activity.md</c>: the account's activity feed as Teams keeps it, newest first: its mentions, then everything else
    /// (replies, reactions, being added to a team…): when, what, who, where, and the start of the message.
    /// </summary>
    public static byte[] Activity(IReadOnlyList<ActivityItem> items, Func<ActivityItem, string?> whereOf)
    {
        var mentions = items.Where(i => i.Mention).ToList();
        var others = items.Where(i => !i.Mention).ToList();
        var text = new StringBuilder("# Activity\n\n");
        text.Append(CultureInfo.InvariantCulture, $"The account's activity feed as Teams keeps it: {mentions.Count:N0} mention{(mentions.Count == 1 ? "" : "s")} and {others.Count:N0} other entr{(others.Count == 1 ? "y" : "ies")}, newest first.\n");
        Section("Mentions", mentions);
        Section("Everything else", others);
        return Encoding.UTF8.GetBytes(text.ToString());

        void Section(string title, List<ActivityItem> list)
        {
            text.Append("\n## ").Append(title).Append("\n\n");
            if (list.Count == 0)
            {
                text.Append("None.\n");
                return;
            }

            text.Append("| When | What | Who | Where | Message |\n|---|---|---|---|---|\n");
            foreach (var item in list)
            {
                text.Append(CultureInfo.InvariantCulture, $"| {Stamp(item.When, "yyyy-MM-dd HH:mm")} | {Cell(What(item))} | {Cell(item.From)} | {Cell(whereOf(item))} | {Cell(Shorten(item.Preview, 120))} |\n");
            }
        }
    }

    /// <summary>
    /// <c>saved.md</c>: the messages the account saved in Teams, newest first: when it saved each, where the message is, who
    /// wrote it, how it starts, and the address that opens it in Teams.
    /// </summary>
    public static byte[] Saved(IReadOnlyList<SavedMessage> saved, Func<SavedMessage, string?> whereOf, Func<SavedMessage, string?> linkOf)
    {
        var text = new StringBuilder("# Saved messages\n\n");
        text.Append(CultureInfo.InvariantCulture, $"The messages the account saved in Teams: {saved.Count:N0}, newest first.\n");
        if (saved.Count > 0)
        {
            text.Append("\n| Saved | Where | From | Message | In Teams |\n|---|---|---|---|---|\n");
            foreach (var message in saved)
            {
                text.Append(CultureInfo.InvariantCulture, $"| {Stamp(message.Saved, "yyyy-MM-dd HH:mm")} | {Cell(whereOf(message))} | {Cell(message.From)} | {Cell(Shorten(message.Preview, 200))} | {(linkOf(message) is { } link ? $"[open](<{link}>)" : "")} |\n");
            }
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>What an activity was, in words: a mention, a reply, a reaction, else Teams' own name for it.</summary>
    private static string What(ActivityItem item)
    {
        var kind = $"{item.Type} {item.Subtype}";
        return item.Mention || kind.Contains("mention", StringComparison.OrdinalIgnoreCase) ? "Mentioned you"
            : kind.Contains("reply", StringComparison.OrdinalIgnoreCase) ? "Replied"
            : kind.Contains("reaction", StringComparison.OrdinalIgnoreCase) || kind.Contains("like", StringComparison.OrdinalIgnoreCase) ? "Reacted"
            : string.Equals(item.Subtype, "addedToTeam", StringComparison.OrdinalIgnoreCase) ? "Added you to a team"
            : Words(item.Subtype ?? item.Type) ?? "Activity";
    }

    /// <summary>Teams' camel-case names in words: <c>privateMeetingCreated</c> is "Private meeting created".</summary>
    private static string? Words(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var spaced = string.Concat(name.Select((c, i) => i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1]) ? " " + char.ToLowerInvariant(c) : c.ToString()));
        return char.ToUpperInvariant(spaced[0]) + spaced[1..];
    }

    private static string? Shorten(string? text, int length)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var clean = Clean(text);
        return clean.Length <= length ? clean : clean[..length].TrimEnd() + "…";
    }

    /// <summary>
    /// <c>team.md</c>: a team's details: what it is for, who may join, its email, how many belong to it (its General channel's
    /// roster where the chat service gives it, as channel.md says: the aggregator's count leaves owners and bots out) and the
    /// account's part, its site, its channels, and who is in it (<paramref name="members"/>, where read); the address that
    /// opens it in Teams (where given) on the first line.
    /// </summary>
    public static byte[] Team(TeamInfo team, ThreadDetails? general, string? link = null, MemberList? members = null)
    {
        var text = Start(link).Append("# ").Append(Clean(team.DisplayName)).Append("\n\n");
        if (team.Description is { } description)
        {
            text.Append(description.Trim()).Append("\n\n");
        }

        void Field(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                text.Append("- ").Append(name).Append(": ").Append(Clean(value)).Append('\n');
            }
        }

        Field("Privacy", team.AccessType switch { 1 => "Private", 2 => "Public", 3 => "Org-wide", _ => null });
        Field("Email", team.Mail);
        Field("You", team.Owner ? "owner" : "member");
        Field("Members", Members(general?.Members ?? team.Members, general?.Owners ?? team.Owners, general?.External, general?.Bots ?? team.Bots));
        Field("Classification", team.Classification);
        Field("Site", general?.SiteUrl);
        Field("Favourite", team.Favourite ? "yes" : null);
        Field("Archived", team.Archived ? "yes" : null);
        Field("Locked", team.Locked ? "yes" : null);
        text.Append("\n## Channels\n\n| Channel | Kind | Description |\n|---|---|---|\n");
        foreach (var channel in team.Channels)
        {
            text.Append(CultureInfo.InvariantCulture, $"| {Cell(channel.DisplayName)} | {ChannelKind(channel)} | {Cell(channel.Description)} |\n");
        }

        Members(text, members);
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>
    /// Who is in a team or a channel, as a table: each by name (the account marked), what it is there (Owner, Member, Guest,
    /// Bot), and its email, job title and department where Teams tells them; said where Teams listed fewer than there are.
    /// </summary>
    private static void Members(StringBuilder text, MemberList? members)
    {
        if (members is null || members.Rows.Count == 0)
        {
            return;
        }

        text.Append("\n## Members\n\n");
        if (members.Total is { } total)
        {
            text.Append(CultureInfo.InvariantCulture, $"Teams listed {members.Rows.Count:N0} of {total:N0}.\n\n");
        }

        text.Append("| Name | Role | Email | Job title | Department |\n|---|---|---|---|---|\n");
        foreach (var member in members.Rows)
        {
            text.Append(CultureInfo.InvariantCulture, $"| {Cell(member.Name)} | {member.Role} | {Cell(member.Email)} | {Cell(member.JobTitle)} | {Cell(member.Department)} |\n");
        }
    }

    /// <summary>
    /// <c>channel.md</c>: a channel's details: what it is for, its kind, when and by whom it was made, how many are in it,
    /// where its files are, its tabs (each website's address), and who is in it where it has members of its own
    /// (<paramref name="members"/>: a private or shared channel's); the address that opens it in Teams (where given) on the
    /// first line.
    /// </summary>
    public static byte[] Channel(ChannelInfo channel, TeamInfo team, ThreadDetails? details, Func<string?, string> nameOf, string? link = null, MemberList? members = null)
    {
        var text = Start(link).Append("# ").Append(Clean(channel.DisplayName)).Append("\n\nA channel of ").Append(Clean(team.DisplayName)).Append(".\n\n");
        if (channel.Description is { } description)
        {
            text.Append(description.Trim()).Append("\n\n");
        }

        void Field(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                text.Append("- ").Append(name).Append(": ").Append(value).Append('\n');
            }
        }

        Field("Kind", ChannelKind(channel));
        Field("Made", channel.Created is null && channel.CreatorMri is null ? null : $"{Stamp(channel.Created, "yyyy-MM-dd") ?? "?"}{(channel.CreatorMri is { } creator ? $" by {Clean(nameOf(creator))}" : "")}");
        Field("Members", Members(details?.Members ?? (channel.IsGeneral ? team.Members : null), details?.Owners, details?.External, details?.Bots));
        Field("Files", FilesAddress(details) is { } files ? $"<{files}>" : null);
        Field("Favourite", channel.Favourite ? "yes" : null);
        if (channel.Tabs.Count > 0)
        {
            text.Append("\n## Tabs\n\n");
            foreach (var tab in channel.Tabs)
            {
                text.Append("- ").Append(Clean(tab.Name)).Append(": ").Append(tab.Kind).Append(tab.Url is { } url ? $", <{url}>" : "").Append('\n');
            }
        }

        Members(text, members);
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    private static string ChannelKind(ChannelInfo channel) => (channel.Shared ? "Shared" : channel.IsPrivate ? "Private" : "Standard") + (channel.IsGeneral ? " (General)" : "");

    private static string? Members(int? members, int? owners, int? external, int? bots)
    {
        if (members is null)
        {
            return null;
        }

        var parts = new List<string>();
        if (owners is > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{owners:N0} owner{(owners == 1 ? "" : "s")}"));
        }

        if (external is > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{external:N0} from other organisations"));
        }

        if (bots is > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{bots:N0} bot{(bots == 1 ? "" : "s")}"));
        }

        return string.Create(CultureInfo.InvariantCulture, $"{members:N0}") + (parts.Count == 0 ? "" : $" ({string.Join(", ", parts)})");
    }

    /// <summary>The channel's folder's address: its site's host with the folder's server-relative path; null where either is unknown.</summary>
    private static string? FilesAddress(ThreadDetails? details)
        => details?.SiteUrl is { } site && details.FolderPath is { } folder && Uri.TryCreate(site, UriKind.Absolute, out var root) && Uri.TryCreate(root, folder, out var address)
            ? address.AbsoluteUri
            : null;

    /// <summary>A table cell's text: on one line, its pipes escaped.</summary>
    private static string Cell(string? text) => text is null ? "" : Clean(text).Replace("|", "\\|", StringComparison.Ordinal);

    /// <summary>The thread-folder name: the time, the author and, where the opening message has text, its first line; safe for Windows.</summary>
    public static string ThreadName(TeamsMessage root, Func<string?, string> nameOf)
    {
        var parts = new[] { Stamp(root.Composed, "yyyy-MM-dd HHmm"), Who(root, nameOf), Headline(root) }.Where(p => !string.IsNullOrWhiteSpace(p));
        return TeamsNames.Safe(string.Join(" ", parts));
    }

    /// <summary>
    /// The messages, oldest first: who and when (edited, important or urgent where it was), a subject where it has one,
    /// the body, its cards, the files it shares and its reactions. <paramref name="headed"/> is the message whose headline
    /// is the file's heading already (a post's opening message), not said again above its body.
    /// </summary>
    private static void Conversation(StringBuilder text, IReadOnlyList<TeamsMessage> messages, Func<string?, string> nameOf, AttachmentNames attachments, TeamsMessage? headed = null)
    {
        // A recording has a message as it starts and one as it stops, for its video and again for its transcript, and a
        // transcript a message of its own: five before the one that says it is done (the sandbox's, December 2026). With
        // that one in the conversation the others say nothing more, and are left out: those of a call whose recording is
        // finished, and a transcript's where the finished recording's line links it.
        var finished = messages.Any(m => m.MessageType.Contains("Media_Call", StringComparison.OrdinalIgnoreCase)) ? TeamsMeetings.Recordings(messages) : [];
        var recorded = finished.Select(r => r.CallId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var transcribed = finished.Where(r => attachments.Transcripts.ContainsKey(r.Key)).Select(r => r.CallId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool SaidByAnother(TeamsMessage message)
            => message.MessageType.EndsWith("Media_CallTranscript", StringComparison.OrdinalIgnoreCase) ? TeamsMeetings.CallIdOf(message) is { } call && transcribed.Contains(call)
                : message.MessageType.EndsWith("Media_CallRecording", StringComparison.OrdinalIgnoreCase) && recorded.Count > 0
                    && TeamsMeetings.Recordings([message]).Count == 0 && TeamsMeetings.CallIdOf(message) is { } of && recorded.Contains(of);

        var any = false;
        foreach (var message in messages.Where(m => m.IsContent).OrderBy(m => m.Composed ?? DateTimeOffset.MinValue).ThenBy(m => m.Id, StringComparer.Ordinal))
        {
            if (message.Deleted is null && SaidByAnother(message))
            {
                continue;
            }

            any = true;
            text.Append("**").Append(Clean(Who(message, nameOf))).Append("**");
            if (message.Composed is not null)
            {
                text.Append("  ·  ").Append(Stamp(message.Composed, "ddd d MMM yyyy HH:mm"));
            }

            if (message.Edited is not null && message.Deleted is null)
            {
                text.Append("  ·  edited");
            }

            if (message.Importance is { } importance && message.Deleted is null)
            {
                text.Append("  ·  ").Append(importance == "urgent" ? "urgent" : "important");
            }

            text.Append("\n\n");
            if (message.Deleted is null)
            {
                // an announcement's headline, then its subject: but for the one that is the file's heading
                var title = message.Banner ?? message.Subject;
                foreach (var line in new[] { message.Banner, message.Subject }.OfType<string>().Distinct(StringComparer.Ordinal))
                {
                    if (!ReferenceEquals(message, headed) || !string.Equals(line, title, StringComparison.Ordinal))
                    {
                        text.Append("**").Append(Clean(line)).Append("**\n\n");
                    }
                }
            }

            // a deleted message keeps its place in the conversation, as Teams shows it
            var shown = message.Deleted is null ? Shown(message, attachments, nameOf) : "*This message was deleted.*";
            if (shown.Length > 0)
            {
                text.Append(shown).Append("\n\n");
            }

            foreach (var card in message.Deleted is null ? message.Cards : [])
            {
                text.Append(card).Append("\n\n");
            }

            if (message.Deleted is null && message.Files.Count > 0)
            {
                // a shared file, linked to its copy in the attachments folder where it is there
                foreach (var file in message.Files)
                {
                    text.Append("- 📎 ").Append(attachments.Files.TryGetValue(file.Url, out var name) ? $"[{Escape(file.Name)}](<attachments/{name}>)" : Escape(file.Name)).Append('\n');
                }

                text.Append('\n');
            }

            if (message.Deleted is null && message.Reactions.Count > 0)
            {
                text.Append(string.Join("  ·  ", message.Reactions.Select(r => $"{EmojiOf(r.Key)} {string.Join(", ", r.Mris.Select(nameOf).Distinct())}"))).Append("\n\n");
            }
        }

        if (!any)
        {
            text.Append("*No messages.*\n");
        }
    }

    // Teams' six classic reactions; the rest name their emoji by its code point (1f600_grinningface)
    private static readonly Dictionary<string, string> Emoji = new(StringComparer.OrdinalIgnoreCase)
    {
        ["like"] = "👍",
        ["heart"] = "❤️",
        ["laugh"] = "😆",
        ["surprised"] = "😮",
        ["sad"] = "😢",
        ["angry"] = "😠",
    };

    /// <summary>A reaction's emoji: the classic six by name, another by the code point its key starts with, else <c>:key:</c>.</summary>
    internal static string EmojiOf(string key)
    {
        if (Emoji.TryGetValue(key, out var emoji))
        {
            return emoji;
        }

        var hex = key.Split('_', 2)[0];
        return hex.Length is >= 4 and <= 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var codePoint)
            && codePoint is >= 0x2000 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF)
            ? char.ConvertFromUtf32(codePoint)
            : $":{key}:";
    }

    private static string Who(TeamsMessage message, Func<string?, string> nameOf)
        => message.FromDisplayName is { Length: > 0 } name ? name : nameOf(message.FromMri);

    /// <summary>A local time in a fixed, culture-free form, so a folder name is the same on every machine.</summary>
    private static string? Stamp(DateTimeOffset? when, string format) => when?.ToLocalTime().ToString(format, CultureInfo.InvariantCulture);

    /// <summary>A message's body as Markdown: the HTML converted, or the plain text; "" when empty. Converted once per message.</summary>
    private static string Body(TeamsMessage message) => Converted.GetValue(message, Convert);

    /// <summary>The body with each inline image read into the attachments folder pointing at its copy there, and whoever a forwarded message is from named.</summary>
    private static string Linked(TeamsMessage message, AttachmentNames attachments, Func<string?, string> nameOf)
    {
        var body = Named(Body(message), nameOf);
        foreach (var src in message.Images)
        {
            if (attachments.Images.TryGetValue(src, out var name))
            {
                // a twin's name ("… (2).png") has a space: such a link is written in angle brackets
                body = body.Replace(src, name.Contains(' ', StringComparison.Ordinal) ? $"<attachments/{name}>" : $"attachments/{name}", StringComparison.Ordinal);
            }
        }

        return body;
    }

    /// <summary>A file name as link text: the Markdown characters that would end or break it escaped.</summary>
    private static string Escape(string name) => name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);

    private static string Convert(TeamsMessage message)
    {
        // a card message's markup holds its card and nothing to read: the card is shown (TeamsCards)
        if (string.IsNullOrWhiteSpace(message.Html) || message.MessageType.EndsWith("Media_Card", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        if (message.MessageType.Equals("Text", StringComparison.OrdinalIgnoreCase))
        {
            return message.Html.Trim();
        }

        return message.Html.Contains("schema.skype.com/Reply", StringComparison.OrdinalIgnoreCase) || message.Html.Contains("schema.skype.com/Forward", StringComparison.OrdinalIgnoreCase)
            ? Quoting(message)
            : HtmlMarkdown.Convert(message.Html).Trim();
    }

    // stands in a converted body for " from <name>" of whoever a forwarded message is from: the names are learned after a
    // message is converted, so the body keeps the mri between two of these and each build names it (Named)
    private const char NameMark = '\u0001';

    /// <summary>
    /// A message that quotes or forwards another, as Teams writes them (the sandbox, December 2026). A quotation is a
    /// <c>blockquote</c> of type Reply holding the author's name, the time (a <c>span</c>'s <c>itemid</c>, in milliseconds)
    /// and the start of the message quoted: shown as "name, time:" above that start. A forwarded message is a
    /// <c>blockquote</c> of type Forward holding the whole message, and who wrote it and when are the message's
    /// <see cref="TeamsMessage.Forwards"/>, in order: shown as "Forwarded message from name, sent time:" above it. What the
    /// sender wrote around them is converted as any message is.
    /// </summary>
    private static string Quoting(TeamsMessage message) => HtmlMarkdown.Deep(() =>
    {
        var document = new HtmlParser().ParseDocument($"<body>{message.Html}</body>");
        var forwarded = new List<string>();
        foreach (var quote in document.QuerySelectorAll("blockquote").ToList())
        {
            var kind = quote.GetAttribute("itemtype") ?? "";
            if (kind.EndsWith("/Reply", StringComparison.OrdinalIgnoreCase))
            {
                var who = quote.QuerySelector("[itemprop=mri]")?.TextContent.Trim();
                var when = long.TryParse(quote.QuerySelector("[itemprop=time]")?.GetAttribute("itemid"), NumberStyles.None, CultureInfo.InvariantCulture, out var ms) && ms > 0
                    ? Stamp(DateTimeOffset.FromUnixTimeMilliseconds(ms), "d MMM yyyy HH:mm")
                    : null;
                var preview = quote.QuerySelector("[itemprop=preview]");
                var head = document.CreateElement("p");
                var name = document.CreateElement("strong");
                name.TextContent = string.IsNullOrEmpty(who) ? "Someone" : who;
                head.AppendChild(name);
                head.AppendChild(document.CreateTextNode(when is null ? ":" : $", {when}:"));
                var shown = document.CreateElement("blockquote");
                shown.AppendChild(head);
                if (preview is not null)
                {
                    var start = document.CreateElement("p");
                    start.InnerHtml = preview.InnerHtml;
                    shown.AppendChild(start);
                }

                quote.Replace(shown);
            }
            else if (kind.EndsWith("/Forward", StringComparison.OrdinalIgnoreCase))
            {
                // converted on its own and put back as a quotation: a line the converter leaves as it is holds its place
                var place = document.CreateElement("p");
                place.TextContent = $"ANYFSFORWARD{forwarded.Count}X";
                forwarded.Add(quote.InnerHtml);
                quote.Replace(place);
            }
        }

        var body = HtmlMarkdown.Convert(document.Body?.InnerHtml ?? "").Trim();
        for (var i = 0; i < forwarded.Count; i++)
        {
            var from = i < message.Forwards.Count ? message.Forwards[i] : null;
            var head = "*Forwarded message" + (from?.SenderMri is { } mri ? $"{NameMark}{mri}{NameMark}" : "")
                + (from?.Sent is { } sent ? $", sent {Stamp(sent, "d MMM yyyy HH:mm")}" : "") + ":*";
            body = body.Replace($"ANYFSFORWARD{i}X", TeamsCards.Quote($"{head}\n\n{HtmlMarkdown.Convert(forwarded[i]).Trim()}".TrimEnd()), StringComparison.Ordinal);
        }

        return body;
    });

    /// <summary>A converted body with whoever a forwarded message is from named (" from name" where the mri stood), or left out where <paramref name="nameOf"/> is null.</summary>
    private static string Named(string body, Func<string?, string>? nameOf)
    {
        var at = body.IndexOf(NameMark, StringComparison.Ordinal);
        if (at < 0)
        {
            return body;
        }

        var text = new StringBuilder(body.Length + 32);
        var from = 0;
        while (at >= 0 && body.IndexOf(NameMark, at + 1) is >= 0 and var end)
        {
            text.Append(body, from, at - from);
            if (nameOf is not null)
            {
                text.Append(" from ").Append(Clean(nameOf(body[(at + 1)..end])));
            }

            from = end + 1;
            at = body.IndexOf(NameMark, from);
        }

        return text.Append(body, from, body.Length - from).ToString();
    }

    /// <summary>
    /// What a message is headed by: an announcement's headline, else its subject, else the first line of its text, cut at
    /// 80; null when it has none (an image-only post).
    /// </summary>
    private static string? Headline(TeamsMessage root)
    {
        var firstLine = root.Banner ?? root.Subject ?? Named(Body(root), null).Replace("\r", "", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim().TrimStart('#', '*', '>', ' ').TrimEnd('*')).FirstOrDefault(l => l.Length > 0);
        return firstLine is null ? null : firstLine.Length <= 80 ? firstLine : firstLine[..80].TrimEnd() + "…";
    }

    private static string Clean(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
