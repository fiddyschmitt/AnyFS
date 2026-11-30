using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnyFS.Sdk;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.GitLab;

/// <summary>A wiki page: its slug (its path in the wiki, <c>/</c> between levels), title, markup and content.</summary>
internal sealed record GlWikiPage(string Slug, string Title, string Format, string Content)
{
    public static GlWikiPage Parse(JsonElement e) => new(e.Str("slug") ?? "", e.Str("title") ?? "", e.Str("format") ?? "markdown", e.Str("content") ?? "");

    /// <summary>The file's extension for its markup, as GitLab keeps it in the wiki's repository.</summary>
    public string Extension => Format.ToLowerInvariant() switch
    {
        "asciidoc" => ".asciidoc",
        "rdoc" => ".rdoc",
        "org" => ".org",
        _ => ".md",
    };
}

/// <summary>Whose wiki: a project's, or a group's (GitLab Premium).</summary>
/// <param name="Api">The API's path for it: <c>projects/12</c>, <c>groups/3</c>.</param>
/// <param name="Web">Its pages' path on the server: <c>group/project/-/wikis</c>, <c>groups/group/-/wikis</c>.</param>
internal sealed record WikiOwner(string Key, string Api, string Web, DateTimeOffset? Modified)
{
    public static WikiOwner Of(GlProject p) => new($"p{p.Id}", $"projects/{p.Id}", $"{p.FullPath}/-/wikis", p.LastActivity);

    public static WikiOwner Of(GlGroup g) => new($"g{g.Id}", $"groups/{g.Id}", $"groups/{g.FullPath}/-/wikis", g.Created);
}

/// <summary>A file a wiki page embeds, as the page links it: <c>uploads/&lt;hash&gt;/&lt;name&gt;</c>, in the wiki's repository.</summary>
internal sealed record GlWikiUpload(string Hash, string FileName)
{
    public string Name => Uri.UnescapeDataString(FileName);
}

/// <summary>
/// A wiki as it was last read: its pages and, made once by the first to ask, what each of its folders shows
/// (<see cref="Level"/>) and the files its pages embed. What a folder shows was worked out from every page of the wiki
/// at each listing of one, and at each folder on the way to a page that was opened: to open each of N pages once, N
/// pages gone through N times, and three times that where they are three folders down (the open items of 28-Nov-2026,
/// row 26: with no text made but the page's own, opening the 4,000 pages of a wiki in one folder still took 21 s, and
/// 3.4 s where they are fifty a folder; 0.11 s and 0.15 s since). It lasts as long as the read it was made from: a
/// wiki asked for again is gone through again.
/// </summary>
internal sealed class GlWiki
{
    private readonly bool _attachments;
    private readonly Action<int>? _lookedAt;
    private readonly Lazy<Dictionary<string, WikiLevel>> _levels;
    private readonly Lazy<WikiUploads> _uploads;

    /// <param name="pages">The pages, as GitLab sent them.</param>
    /// <param name="attachments">Whether the files the pages embed show, in <c>attachments</c> at the top: with a browser session.</param>
    /// <param name="lookedAt">Told how many pages are gone through to make the folders, when they are (the source counts them, for tests).</param>
    public GlWiki(IReadOnlyList<GlWikiPage> pages, bool attachments, Action<int>? lookedAt = null)
    {
        Pages = pages;
        _attachments = attachments;
        _lookedAt = lookedAt;
        _levels = new Lazy<Dictionary<string, WikiLevel>>(Levels);
        _uploads = new Lazy<WikiUploads>(() => new WikiUploads(WikiFolder.Uploads(Pages)));
    }

    public IReadOnlyList<GlWikiPage> Pages { get; }

    /// <summary>Whether the embedded files show (<c>attachments</c>), and the pages' links point at them there.</summary>
    public bool Attachments => _attachments;

    /// <summary>The files the pages embed, each once, by the hash it was uploaded under.</summary>
    public WikiUploads Uploads => _uploads.Value;

    /// <summary>
    /// What the folder at <paramref name="prefix"/> shows: the wiki's top for none, another by the slug of the pages
    /// under it up to and with its last slash (<c>guides/install/</c>). Nothing where no page is under it.
    /// </summary>
    public WikiLevel Level(string prefix) => _levels.Value.GetValueOrDefault(prefix) ?? WikiLevel.Empty;

    /// <summary>Every folder's level, from one pass over the pages: each page is its last segment's page, and puts a folder at each segment before it.</summary>
    private Dictionary<string, WikiLevel> Levels()
    {
        _lookedAt?.Invoke(Pages.Count);
        var found = new Dictionary<string, Dictionary<string, (GlWikiPage? Page, bool Folder)>>(StringComparer.Ordinal);
        var byPrefix = found.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var page in Pages)
        {
            var slug = page.Slug.AsSpan();
            for (var start = 0; start < slug.Length;)
            {
                if (!byPrefix.TryGetValue(slug[..start], out var level))
                {
                    byPrefix[slug[..start]] = level = new Dictionary<string, (GlWikiPage? Page, bool Folder)>(StringComparer.Ordinal);
                }

                var bySegment = level.GetAlternateLookup<ReadOnlySpan<char>>();
                var slash = slug[start..].IndexOf('/');
                var segment = slash < 0 ? slug[start..] : slug.Slice(start, slash);
                bySegment.TryGetValue(segment, out var entry);
                bySegment[segment] = slash < 0 ? (page, entry.Folder) : (entry.Page, true);
                if (slash < 0)
                {
                    break;
                }

                start += slash + 1;
            }
        }

        if (_attachments && Uploads.Count > 0)
        {
            found.TryAdd("", new Dictionary<string, (GlWikiPage? Page, bool Folder)>(StringComparer.Ordinal));
        }

        var levels = new Dictionary<string, WikiLevel>(found.Count, StringComparer.Ordinal);
        foreach (var (prefix, bySegment) in found)
        {
            // a page and the folder of the pages under it share a segment: install.md beside install\
            var children = new List<WikiChild>(bySegment.Count + 1);
            var raw = new List<string>(bySegment.Count + 1);
            foreach (var (segment, (page, folder)) in bySegment.OrderBy(s => s.Key, StringComparer.Ordinal))
            {
                if (page is not null)
                {
                    children.Add(new WikiChild(segment, page));
                    raw.Add(Uri.UnescapeDataString(segment) + page.Extension);
                }

                if (folder)
                {
                    children.Add(new WikiChild(segment, null));
                    raw.Add(Uri.UnescapeDataString(segment));
                }
            }

            if (prefix.Length == 0 && _attachments && Uploads.Count > 0)
            {
                children.Add(new WikiChild(WikiFolder.Attachments, null, Attachments: true));
                raw.Add(WikiFolder.Attachments);
            }

            levels[prefix] = new WikiLevel(children, GitLabNames.Unique(raw));
        }

        return levels;
    }
}

/// <summary>
/// What one folder of a wiki shows: its pages and the folders of the pages under them, in the order of their segments,
/// a page before the folder that shares its segment; at the wiki's top, <c>attachments</c> last. Each has the name it
/// shows by at the same place.
/// </summary>
internal sealed class WikiLevel(IReadOnlyList<WikiChild> children, IReadOnlyList<string> names)
{
    public static WikiLevel Empty { get; } = new([], []);

    public IReadOnlyList<WikiChild> Children => children;

    public NamesShown Names { get; } = new(names);
}

/// <summary>One thing a folder of a wiki shows: a page's file, or the folder of the pages under a segment where <paramref name="Page"/> is null, or <c>attachments</c>.</summary>
internal readonly record struct WikiChild(string Segment, GlWikiPage? Page, bool Attachments = false);

/// <summary>
/// A wiki (spec 7.8): its pages as files of their own markup, by their slugs (a <c>/</c> makes a folder: <c>guides/install</c>
/// is <c>guides\install.md</c>, beside <c>guides\install\</c> for the pages under it); and, at its top, <c>attachments</c>,
/// the files its pages embed. GitLab serves those only to a browser session, not to a token (spike D): with an access
/// token the pages' links point at GitLab instead.
/// </summary>
internal sealed partial class WikiFolder(WikiOwner owner, string prefix, string name) : GlFolder(name, owner.Modified)
{
    public const string Attachments = "attachments";

    [GeneratedRegex(@"(?<![\w/.-])uploads/(?<hash>[0-9a-f]{32})/(?<name>[^)\s""'\]>]+)", RegexOptions.CultureInvariant)]
    private static partial Regex WikiUpload();

    public override async Task<IReadOnlyList<GlNode>> ListAsync(GitLabSource source, CancellationToken ct)
    {
        var wiki = await source.WikiAsync(owner, ct).ConfigureAwait(false);
        var level = wiki.Level(prefix);
        var children = new GlNode[level.Children.Count];
        for (var i = 0; i < children.Length; i++)
        {
            children[i] = Node(source, wiki, level, i);
        }

        return children;
    }

    /// <summary>
    /// One page's file or one folder by its name, and only that one made. Finding one listed the folder, and a listing
    /// makes every page's text, for its length: so an open made the text of every page of each folder on the way to
    /// its own, and a search that opened every page of a wiki of N pages in one folder made N texts N times (the open
    /// items of 28-Nov-2026, row 26: 253 s and 337 GiB allocated to open the 4,000 pages of such a wiki, 12 s and 21 GiB
    /// for 1,000). The names are a listing's own, so a page is found by the name its folder shows it with.
    /// </summary>
    public override async Task<GlNode?> FindAsync(GitLabSource source, string path, string name, CancellationToken ct)
    {
        var wiki = await source.WikiAsync(owner, ct).ConfigureAwait(false);
        var level = wiki.Level(prefix);
        return level.Names.Find(name) is >= 0 and var at ? Node(source, wiki, level, at) : null;
    }

    /// <summary>What the folder shows at one place of its level, made: a page's file with its text, the folder of the pages under a segment, or <c>attachments</c>.</summary>
    private GlNode Node(GitLabSource source, GlWiki wiki, WikiLevel level, int at)
    {
        var child = level.Children[at];
        var shown = level.Names[at];
        return child.Page is { } page ? new TextFile(shown, Text(source, owner, page, prefix.AsSpan().Count('/'), wiki.Attachments), owner.Modified)
            : child.Attachments ? new WikiAttachmentsFolder(owner, wiki.Uploads, shown)
            : new WikiFolder(owner, prefix + child.Segment + "/", shown);
    }

    /// <summary>The files the pages embed, each once.</summary>
    public static IReadOnlyList<GlWikiUpload> Uploads(IEnumerable<GlWikiPage> pages)
        => pages.SelectMany(p => WikiUpload().Matches(p.Content).Select(m => new GlWikiUpload(m.Groups["hash"].Value, m.Groups["name"].Value)))
            .DistinctBy(u => (u.Hash, u.FileName)).ToList();

    /// <summary>
    /// A page as its file: the page's address on the first line, as a comment its markup keeps (Markdown: the address,
    /// then the title as a heading unless the page starts with one; AsciiDoc: <c>// address</c>; Org: <c># address</c>;
    /// RDoc as it is), then the content as GitLab keeps it, its embedded files' links pointing at <c>attachments</c> (or,
    /// without a browser session, at GitLab).
    /// </summary>
    internal static byte[] Text(GitLabSource source, WikiOwner owner, GlWikiPage page, int depth, bool cookies)
    {
        source.WikiTextMade();
        var address = source.Api.Address.Page($"{owner.Web}/{page.Slug}").AbsoluteUri;
        var content = WikiUpload().Replace(page.Content.ReplaceLineEndings("\n"), m => cookies
            ? $"{string.Concat(Enumerable.Repeat("../", depth))}{Attachments}/{m.Groups["hash"].Value}/{m.Groups["name"].Value}"
            : source.Api.Address.Page($"{owner.Web}/uploads/{m.Groups["hash"].Value}/{m.Groups["name"].Value}").AbsoluteUri);
        var text = new StringBuilder();
        switch (page.Extension)
        {
            case ".md":
                text.Append(address).Append("\n\n");
                if (!content.TrimStart().StartsWith("# ", StringComparison.Ordinal))
                {
                    text.Append("# ").Append(string.Join(' ', page.Title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))).Append("\n\n");
                }

                break;
            case ".asciidoc":
                text.Append("// ").Append(address).Append('\n');
                break;
            case ".org":
                text.Append("# ").Append(address).Append('\n');
                break;
        }

        text.Append(content.TrimEnd('\n')).Append('\n');
        return Encoding.UTF8.GetBytes(text.ToString());
    }
}

/// <summary>
/// The files a wiki's pages embed, by the hash each was uploaded under: the hashes in their order, each with its files
/// as the pages embed them. What <c>attachments</c> shows, a folder for each hash, put together once for a read of the
/// wiki.
/// </summary>
internal sealed class WikiUploads
{
    private readonly IReadOnlyList<GlWikiUpload>[] _files;

    public WikiUploads(IReadOnlyList<GlWikiUpload> uploads)
    {
        var byHash = uploads.GroupBy(u => u.Hash, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        _files = byHash.Select(g => (IReadOnlyList<GlWikiUpload>)g.ToList()).ToArray();
        Hashes = new NamesShown(byHash.Select(g => g.Key).ToList());
        Count = uploads.Count;
    }

    /// <summary>How many files the pages embed.</summary>
    public int Count { get; }

    /// <summary>The hashes, in their order: each a folder's name as it is.</summary>
    public NamesShown Hashes { get; }

    /// <summary>The files under the hash at a place among <see cref="Hashes"/>.</summary>
    public IReadOnlyList<GlWikiUpload> Under(int at) => _files[at];
}

/// <summary>The files a wiki's pages embed, as the pages link them: <c>attachments\&lt;hash&gt;\&lt;name&gt;</c>.</summary>
internal sealed class WikiAttachmentsFolder(WikiOwner owner, WikiUploads uploads, string name) : GlFolder(name, owner.Modified)
{
    public override Task<IReadOnlyList<GlNode>> ListAsync(GitLabSource source, CancellationToken ct)
    {
        var folders = new GlNode[uploads.Hashes.Count];
        for (var i = 0; i < folders.Length; i++)
        {
            folders[i] = Folder(i);
        }

        return Task.FromResult<IReadOnlyList<GlNode>>(folders);
    }

    /// <summary>
    /// One hash's folder by the hash, no other made. To find one, a folder was made for every hash, and for each of
    /// them every embedded file was gone through: U times U files to find one of U, at every open of one (the open
    /// items of 28-Nov-2026, row 26: 13 ms to find one of a wiki's 1,000 embedded files, 163 ms one of 4,000).
    /// </summary>
    public override Task<GlNode?> FindAsync(GitLabSource source, string path, string name, CancellationToken ct)
        => Task.FromResult<GlNode?>(uploads.Hashes.Find(name) is >= 0 and var at ? Folder(at) : null);

    private WikiUploadFolder Folder(int at) => new(owner, uploads.Under(at), uploads.Hashes[at]);
}

/// <summary>One upload's folder (GitLab keeps each upload under a hash of its own).</summary>
internal sealed class WikiUploadFolder(WikiOwner owner, IReadOnlyList<GlWikiUpload> uploads, string name) : GlFolder(name, owner.Modified)
{
    public override async Task<IReadOnlyList<GlNode>> ListAsync(GitLabSource source, CancellationToken ct)
    {
        var names = GitLabNames.Unique(uploads.Select(u => u.Name).ToList());
        var files = new List<GlNode>();
        for (var i = 0; i < uploads.Count; i++)
        {
            if (await source.WikiUploadSizeAsync(owner, uploads[i], ct).ConfigureAwait(false) is { } length)
            {
                files.Add(new WikiUploadFile(owner, uploads[i], names[i], length));
            }
        }

        return files;
    }
}

internal sealed class WikiUploadFile(WikiOwner owner, GlWikiUpload upload, string name, long length) : GlFile(name, length, owner.Modified, owner.Modified, upload.Hash)
{
    public override Task<IVfsFile> OpenAsync(GitLabSource source, CancellationToken ct) => source.OpenWikiUploadAsync(owner, upload, Length, ct);
}
