namespace AnyFS.Sources.Teams;

/// <summary>
/// What a Teams source reads, from Microsoft's own Teams services (spec 7.9): the account's teams and channels and chats
/// (the aggregator), a conversation's messages (the chat service), and a person's name (the middle tier). The live
/// implementation signs in with the web session and calls those services with the tokens the Teams web client mints; the
/// fake stands in for them in tests. Files are read from SharePoint and OneDrive, and inline images from Teams' media
/// service, with the tokens the same client mints for them.
/// </summary>
internal interface ITeamsApi : IAsyncDisposable
{
    /// <summary>The account signed in as, from the token once signed in (for messages and naming the "me" side of a chat).</summary>
    string Account { get; }

    /// <summary>The account's own mri (<c>8:orgid:&lt;object id&gt;</c>), so its own messages and chat membership are known.</summary>
    string? Mri { get; }

    /// <summary>The teams the account is in (each with its channels) and its chats (1:1, group and meeting), from one call: the aggregator answers both at once.</summary>
    Task<TeamsStructure> StructureAsync(CancellationToken ct);

    /// <summary>A conversation's newest messages (a channel's or a chat's, by its thread id), up to <paramref name="max"/>, with a link to older ones.</summary>
    Task<MessagePage> MessagesAsync(string threadId, int max, CancellationToken ct);

    /// <summary>The next page back (older messages) from a page's <see cref="MessagePage.OlderLink"/>.</summary>
    Task<MessagePage> OlderAsync(string olderLink, CancellationToken ct);

    /// <summary>The people's display names by mri, as many as are known in one call (the middle tier); an mri with no name is left out.</summary>
    Task<IReadOnlyList<Person>> PeopleAsync(IReadOnlyList<string> mris, CancellationToken ct);

    /// <summary>The account's call history, newest first, up to <paramref name="max"/> calls (the chat service's <c>48:calllogs</c>); null where the account has none.</summary>
    Task<IReadOnlyList<CallRecord>?> CallsAsync(int max, CancellationToken ct);

    /// <summary>
    /// The account's activity feed and its mentions, newest first, up to <paramref name="max"/> of each (the chat service's
    /// <c>48:notifications</c> and <c>48:mentions</c>); null where the account has neither.
    /// </summary>
    Task<IReadOnlyList<ActivityItem>?> ActivityAsync(int max, CancellationToken ct);

    /// <summary>
    /// The messages the account saved, newest first, every one (the chat service's <c>48:saved</c>; one unsaved since is left
    /// out); null where the account has none (it never saved one).
    /// </summary>
    Task<IReadOnlyList<SavedMessage>?> SavedAsync(CancellationToken ct);

    /// <summary>What the chat service tells of a channel's thread: its SharePoint site and folder, and how many are in it; null where it does not answer.</summary>
    Task<ThreadDetails?> ThreadDetailsAsync(string threadId, CancellationToken ct);

    /// <summary>
    /// Who is in a conversation, every one (the chat service's roster of its thread: a team's by the team's own id, a private
    /// or shared channel's by the channel's); null where it does not answer.
    /// </summary>
    Task<Roster?> RosterAsync(string threadId, CancellationToken ct);

    /// <summary>
    /// Where a channel's files are: its site and the folder's path within the site's default library. As the channel's
    /// thread names them (<paramref name="thread"/>: a private or shared channel keeps its files in a site of its own);
    /// else the channel's <see cref="ChannelInfo.FilesPath"/> where Teams gives one, else the channel's name in its team's
    /// site, found from the team's Microsoft 365 group; null when the team has no site (yet).
    /// </summary>
    Task<(string SiteUrl, string Path)?> ChannelFilesAsync(TeamInfo team, ChannelInfo channel, ThreadDetails? thread, CancellationToken ct);

    /// <summary>A folder of a site's default library, by its path within the library (<c>General/Specs</c>): its folders and files; empty when it does not exist.</summary>
    Task<IReadOnlyList<DriveEntry>> FolderAsync(string siteUrl, string path, CancellationToken ct);

    /// <summary>
    /// A file of a site's default library, by its path within the library, with a fresh download address; null when it is
    /// gone. <paramref name="url"/> is the file's own address where a message gave it (a shared file): Graph opens such a
    /// file by it, as one shared with the account can sit in a site it cannot open (another's OneDrive).
    /// </summary>
    Task<DriveEntry?> FileAsync(string siteUrl, string path, string? url, CancellationToken ct);

    /// <summary>
    /// A group's own site: to open a group Graph's list named without its site, and to tell a site Microsoft Search found
    /// without its group from a team's; null while the group has none.
    /// </summary>
    Task<string?> SiteOfGroupAsync(string groupId, CancellationToken ct);

    /// <summary>A file's content from an offset, by its download address (a range where SharePoint takes one).</summary>
    Task<HttpResponseMessage> ContentAsync(string downloadUrl, long offset, CancellationToken ct);

    /// <summary>An inline image's bytes, from Teams' media service; null when it cannot be read (a host other than Teams' own is never asked).</summary>
    Task<TeamsImage?> ImageAsync(string src, CancellationToken ct);

    /// <summary>
    /// An inline image's length and file extension without keeping the image: its first bytes asked for, the length as the
    /// media service gives it (counted as it comes where none is given), the extension from those bytes; null when it cannot
    /// be read.
    /// </summary>
    Task<(long Length, string Extension)?> ImageSizeAsync(string src, CancellationToken ct);

    /// <summary>
    /// A meeting recording's video (or another of Teams' media service's objects) from an offset, read in ranges with the
    /// skype token; refused for a host other than the media service's own.
    /// </summary>
    Task<HttpResponseMessage> MediaAsync(string address, long offset, CancellationToken ct);

    /// <summary>
    /// The length of one of the media service's objects (a recording's video), from its answer to a request for its first
    /// byte: the whole's in its Content-Range (its Content-Length where the range is not kept to); null where it gives none.
    /// Refused as <see cref="MediaAsync"/> is.
    /// </summary>
    Task<long?> MediaLengthAsync(string address, CancellationToken ct);

    /// <summary>
    /// A file by its drive and its id there (a recording in its organiser's OneDrive), with a fresh download address; null
    /// when it is gone. With SharePoint's token, else Graph's; refused for a host that is not SharePoint's or OneDrive's.
    /// </summary>
    Task<DriveEntry?> DriveItemAsync(DriveItemRef item, CancellationToken ct);

    /// <summary>
    /// A recording's transcript, from its file in OneDrive (SharePoint's token alone reads it): the one named by
    /// <paramref name="transcriptId"/>, else its default one, else its newest; null where it has none (or none shown).
    /// </summary>
    Task<Transcript?> TranscriptAsync(DriveItemRef item, string? transcriptId, CancellationToken ct);

    /// <summary>
    /// Whether SharePoint's token (and the tenant's host) is in hand now: what the files, the attachments and Other groups
    /// are read with first. Never a wait here: the page mints that token only as it gets round to it; a listing that needs
    /// it waits for the background ask (<see cref="SeekTokensAsync"/>) instead.
    /// </summary>
    bool SharePointReady { get; }

    /// <summary>
    /// Whether a Microsoft Graph token is in hand now (GCC High's client mints one, Microsoft 365's never): every group of
    /// the organisation is listed with it, and the files are read with it while SharePoint's token is not in hand.
    /// </summary>
    bool GraphReady { get; }

    /// <summary>
    /// Run behind the listings (those that need a token wait for it to end): asks the page for the tokens it has not handed
    /// out — SharePoint's, and Graph's where the cloud's client mints one — in one headless load at most, backed off when
    /// none comes (then at once, with none); true when one came.
    /// </summary>
    Task<bool> SeekTokensAsync(CancellationToken ct);

    /// <summary>
    /// Every Microsoft 365 group whose site the account can open. With SharePoint's token, SharePoint's search (which leaves
    /// out what the account may not see). With Graph's, Graph's list of the organisation's Microsoft 365 groups, the public
    /// ones and those the account is in, each named without its site; where Graph refuses that list (no Group.Read.All),
    /// Microsoft Search, which names no group and reaches no further than its first 1,000 sites.
    /// </summary>
    Task<IReadOnlyList<GroupSite>> GroupSitesAsync(CancellationToken ct);

    /// <summary>
    /// <c>all-groups.md</c>'s groups, from the tokens in hand (never waiting for one): every group of the organisation from
    /// Microsoft Graph; else <paramref name="sites"/>, the group sites SharePoint's search shows, with SharePoint's details
    /// of each; null when neither can be had. With what the aggregator says of <paramref name="joined"/>.
    /// </summary>
    Task<GroupsDirectory?> AllGroupsAsync(IReadOnlyList<TeamInfo> joined, IReadOnlyList<GroupSite>? sites, CancellationToken ct);

    /// <summary><c>groups.md</c>'s groups: those the account is in, of every kind, from Microsoft Graph; else those of its own teams.</summary>
    Task<GroupsDirectory> MyGroupsAsync(IReadOnlyList<TeamInfo> joined, CancellationToken ct);
}
