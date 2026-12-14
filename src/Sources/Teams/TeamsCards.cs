using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.Teams;

/// <summary>
/// A message's cards as Markdown (spec 7.9): what an app, a bot or a connector posts beside (or in place of) a message's
/// text. The chat service keeps them in <c>properties.cards</c>, a list (or a JSON string of one) whose entries have a
/// <c>contentType</c> and the card as <c>content</c>, an object or a JSON string of one (the sandbox, December 2026; a
/// GCC High tenant's the same, the work probe of 30-Oct-2026); a card message (<c>RichText/Media_Card</c>) carries its
/// own as base64 JSON in its content. Shown: an Adaptive Card's text, facts, images and actions; a hero or thumbnail
/// card's title, text and buttons; a connector card's title, sections and actions. What a card asks to be filled in
/// (its inputs) is not shown, and one of a kind not known is said to be there. An announcement's banner is no card to
/// show: its headline is the post's (<see cref="TeamsMessage.Banner"/>).
/// </summary>
internal static partial class TeamsCards
{
    private const string SwiftMarker = "<Swift b64=\"";

    /// <summary>A message's cards, each as Markdown (none it could say nothing of), and its announcement banner's headline where it has one.</summary>
    public static (IReadOnlyList<string> Cards, string? Banner) Of(JsonElement properties, string messageType, string? content)
    {
        var cards = new List<string>();
        string? banner = null;
        foreach (var card in List(properties.ValueKind == JsonValueKind.Object && properties.TryGetProperty("cards", out var held) ? held : default))
        {
            var kind = Str(card, "contentType") ?? "";
            var body = Value(card.ValueKind == JsonValueKind.Object && card.TryGetProperty("content", out var c) ? c : default);
            if (kind.Contains("announcementBanner", StringComparison.OrdinalIgnoreCase) || string.Equals(Str(card, "appId"), "announcement-card", StringComparison.OrdinalIgnoreCase))
            {
                banner ??= Line(Str(body, "title"));
                continue;
            }

            if (Render(kind, body, Str(card, "appName")) is { } shown)
            {
                cards.Add(shown);
            }
        }

        // a card message's own: {"type":"message/card","attachments":[{contentType, content}]}, base64 in its markup
        if (messageType.EndsWith("Media_Card", StringComparison.OrdinalIgnoreCase) && content is not null && content.IndexOf(SwiftMarker, StringComparison.Ordinal) is >= 0 and var at)
        {
            var from = at + SwiftMarker.Length;
            var to = content.IndexOf('"', from);
            if (to > from && Decode(content[from..to]) is { } swift)
            {
                foreach (var attachment in List(swift.ValueKind == JsonValueKind.Object && swift.TryGetProperty("attachments", out var a) ? a : default))
                {
                    var body = Value(attachment.ValueKind == JsonValueKind.Object && attachment.TryGetProperty("content", out var c) ? c : default);
                    if (Render(Str(attachment, "contentType") ?? "", body, null) is { } shown)
                    {
                        cards.Add(shown);
                    }
                }
            }
        }

        return (cards, banner);
    }

    private static JsonElement? Decode(string base64)
    {
        try
        {
            using var doc = JsonDocument.Parse(Convert.FromBase64String(base64));
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>One card as a quoted block: "Card" (and the app's name where given), then what it shows; null where it shows nothing that can be told.</summary>
    internal static string? Render(string contentType, JsonElement content, string? app)
    {
        var text = new StringBuilder();
        if (content.ValueKind != JsonValueKind.Object)
        {
            // a card whose content is no object (text, or none): its text where it has some
            if (content.ValueKind == JsonValueKind.String && Line(content.GetString()) is { } plain)
            {
                Paragraph(text, plain);
            }
        }
        else if (contentType.Contains("adaptive", StringComparison.OrdinalIgnoreCase) || string.Equals(Str(content, "type"), "AdaptiveCard", StringComparison.OrdinalIgnoreCase))
        {
            Adaptive(text, content, 0);
        }
        else if (contentType.Contains("o365connector", StringComparison.OrdinalIgnoreCase) || string.Equals(Str(content, "@type"), "MessageCard", StringComparison.OrdinalIgnoreCase))
        {
            Connector(text, content);
        }
        else
        {
            // a hero, thumbnail or other card of the Bot Framework's: a title, a subtitle, a text, buttons
            Legacy(text, content);
        }

        var shown = text.ToString().Trim();
        var head = string.IsNullOrWhiteSpace(app) ? "*Card:*" : $"*Card from {Line(app)}:*";
        if (shown.Length == 0)
        {
            var named = Kind().Match(contentType) is { Success: true } kind ? kind.Groups[1].Value : null;
            return Quote(head[..^2] + (named is null ? "" : $" ({named})") + ".*");
        }

        return Quote($"{head}\n\n{shown}");
    }

    /// <summary>A block as a Markdown quotation: each of its lines behind a mark.</summary>
    internal static string Quote(string block)
        => string.Join('\n', block.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(line => line.Length == 0 ? ">" : "> " + line));

    // --- Adaptive Cards ------------------------------------------------------------------------------------------------

    // how deep a card's containers are gone into: a card nests a few levels, and one made to nest without end stops here
    private const int Deepest = 32;

    private static void Adaptive(StringBuilder text, JsonElement element, int depth)
    {
        if (element.ValueKind != JsonValueKind.Object || depth > Deepest)
        {
            return;
        }

        switch (Str(element, "type"))
        {
            case "TextBlock":
                if (Line(Str(element, "text"), keepBreaks: true) is { } block)
                {
                    // a heading as a card makes one: bolder, or large
                    var strong = string.Equals(Str(element, "weight"), "bolder", StringComparison.OrdinalIgnoreCase)
                        || (Str(element, "size") ?? "").Contains("large", StringComparison.OrdinalIgnoreCase);
                    Paragraph(text, strong && !block.Contains('\n', StringComparison.Ordinal) && !block.StartsWith("**", StringComparison.Ordinal) ? $"**{block}**" : block);
                }

                return;
            case "RichTextBlock":
                // its runs, each a text or an object with one, in order
                var inlines = Of(element, "inlines");
                var runs = inlines.ValueKind == JsonValueKind.Array
                    ? string.Concat(inlines.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.String ? i.GetString() : Str(i, "text")))
                    : null;
                if (Line(runs, keepBreaks: true) is { } rich)
                {
                    Paragraph(text, rich);
                }

                return;
            case "FactSet":
                var facts = List(Of(element, "facts")).Select(f => (Title: Line(Str(f, "title")), Value: Line(Str(f, "value")))).Where(f => f.Title is not null || f.Value is not null).ToList();
                if (facts.Count > 0)
                {
                    Paragraph(text, string.Join('\n', facts.Select(f => f.Title is null ? $"- {f.Value}" : $"- **{f.Title.TrimEnd(':')}**: {f.Value}")));
                }

                return;
            case "Image":
                if (Link(Str(element, "url")) is { } image)
                {
                    Paragraph(text, $"![{Line(Str(element, "altText")) ?? "image"}](<{image}>)");
                }

                return;
            case "Action.OpenUrl":
                Paragraph(text, Link(Str(element, "url")) is { } url ? $"[{Line(Str(element, "title")) ?? url}](<{url}>)" : $"[{Line(Str(element, "title")) ?? "Open"}]");
                return;
            case "Action.ShowCard":
                Button(text, element);
                Adaptive(text, Of(element, "card"), depth + 1);
                return;
            case { } action when action.StartsWith("Action.", StringComparison.Ordinal):
                Button(text, element);
                return;
            case { } input when input.StartsWith("Input.", StringComparison.Ordinal):
                return;
        }

        // the card itself, a container, a column set, a table, an image or action set: what it holds, in order
        foreach (var name in new[] { "body", "items", "columns", "rows", "cells", "images", "actions", "selectAction" })
        {
            var held = Of(element, name);
            if (held.ValueKind == JsonValueKind.Object)
            {
                Adaptive(text, held, depth + 1);
            }

            foreach (var child in List(held))
            {
                Adaptive(text, child, depth + 1);
            }
        }
    }

    private static void Button(StringBuilder text, JsonElement action)
    {
        if (Line(Str(action, "title")) is { } title)
        {
            Paragraph(text, $"[{title}]");
        }
    }

    // --- connector cards (Office 365 "MessageCard") ---------------------------------------------------------------------

    private static void Connector(StringBuilder text, JsonElement card)
    {
        if (Line(Str(card, "title")) is { } title)
        {
            Paragraph(text, $"**{title}**");
        }

        Markup(text, Str(card, "text"));
        foreach (var section in List(Of(card, "sections")))
        {
            if (Line(Str(section, "title")) is { } heading)
            {
                Paragraph(text, $"**{heading}**");
            }

            if (Line(Str(section, "activityTitle"), keepBreaks: true) is { } activity)
            {
                Paragraph(text, activity);
            }

            Markup(text, Str(section, "activitySubtitle"));
            Markup(text, Str(section, "activityText"));
            Markup(text, Str(section, "text"));
            var facts = List(Of(section, "facts")).Select(f => (Name: Line(Str(f, "name")), Value: Line(Str(f, "value"), keepBreaks: true))).Where(f => f.Name is not null || f.Value is not null).ToList();
            if (facts.Count > 0)
            {
                Paragraph(text, string.Join('\n', facts.Select(f => f.Name is null ? $"- {f.Value}" : $"- **{f.Name.TrimEnd(':')}**: {f.Value}")));
            }

            Actions(text, Of(section, "potentialAction"));
        }

        Actions(text, Of(card, "potentialAction"));
        if (text.Length == 0)
        {
            Markup(text, Str(card, "summary"));
        }
    }

    /// <summary>A connector card's actions: one that opens an address as a link to it (its first target's), another by its name.</summary>
    private static void Actions(StringBuilder text, JsonElement actions)
    {
        foreach (var action in List(actions))
        {
            var name = Line(Str(action, "name"));
            var target = List(Of(action, "targets")).Select(t => Link(Str(t, "uri"))).FirstOrDefault(u => u is not null) ?? Link(Str(action, "target"));
            if (target is not null)
            {
                Paragraph(text, $"[{name ?? target}](<{target}>)");
            }
            else if (name is not null)
            {
                Paragraph(text, $"[{name}]");
            }
        }
    }

    // --- hero, thumbnail and the like -----------------------------------------------------------------------------------

    private static void Legacy(StringBuilder text, JsonElement card)
    {
        if (Line(Str(card, "title")) is { } title)
        {
            Paragraph(text, $"**{title}**");
        }

        if (Line(Str(card, "subtitle")) is { } subtitle)
        {
            Paragraph(text, $"*{subtitle}*");
        }

        Markup(text, Str(card, "text"));
        foreach (var image in List(Of(card, "images")))
        {
            if (Link(Str(image, "url")) is { } url)
            {
                Paragraph(text, $"![{Line(Str(image, "alt")) ?? "image"}](<{url}>)");
            }
        }

        foreach (var button in List(Of(card, "buttons")))
        {
            var name = Line(Str(button, "title"));
            if (string.Equals(Str(button, "type"), "openUrl", StringComparison.OrdinalIgnoreCase) && Link(Str(button, "value")) is { } url)
            {
                Paragraph(text, $"[{name ?? url}](<{url}>)");
            }
            else if (name is not null)
            {
                Paragraph(text, $"[{name}]");
            }
        }
    }

    // --- text ----------------------------------------------------------------------------------------------------------

    private static void Paragraph(StringBuilder text, string paragraph) => text.Append(paragraph).Append("\n\n");

    /// <summary>A card's text that may be HTML (a hero card's, a connector card's): converted where it has tags, else as it is (it may be Markdown already).</summary>
    private static void Markup(StringBuilder text, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var shown = Tag().IsMatch(value) ? HtmlMarkdown.Convert(value).Trim() : Line(value, keepBreaks: true);
        if (!string.IsNullOrEmpty(shown))
        {
            Paragraph(text, shown);
        }
    }

    /// <summary>A text on one line, its white space run together (or, with <paramref name="keepBreaks"/>, its lines kept, each so); null where there is none.</summary>
    private static string? Line(string? value, bool keepBreaks = false)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        static string One(string line) => string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var shown = keepBreaks
            ? string.Join('\n', value.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(One)).Trim('\n')
            : One(value);
        return shown.Length == 0 ? null : shown;
    }

    /// <summary>An address a card names, where it is one of the web's (a card may name anything: a script, a file, an app's own scheme).</summary>
    private static string? Link(string? url)
        => url is not null && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var address) && address.Scheme is "https" or "http" && !url.Contains('>', StringComparison.Ordinal) ? url.Trim() : null;

    // --- JSON ----------------------------------------------------------------------------------------------------------

    private static JsonElement Of(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => null,
        } : null;

    /// <summary>A value that may be held as a JSON string of itself.</summary>
    private static JsonElement Value(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && text.TrimStart() is { Length: > 0 } held && (held[0] == '{' || held[0] == '['))
        {
            try
            {
                using var doc = JsonDocument.Parse(held);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return value;
            }
        }

        return value;
    }

    /// <summary>A list's objects: an array's, one object alone, or either held as a JSON string.</summary>
    private static IEnumerable<JsonElement> List(JsonElement value)
    {
        value = Value(value);
        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object).ToList(),
            JsonValueKind.Object => [value],
            _ => [],
        };
    }

    [GeneratedRegex(@"<[a-zA-Z/][^>]*>")]
    private static partial Regex Tag();

    // application/vnd.microsoft.card.hero is "hero"; …teams.card.o365connector is "o365connector"
    [GeneratedRegex(@"\.([A-Za-z0-9-]+)$")]
    private static partial Regex Kind();
}
