using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace AnyFS.Sources.Outlook.Ews;

/// <summary>
/// The long base64 texts of a SOAP answer (an attachment's <c>Content</c>, a message's <c>MimeContent</c>), decoded
/// from the answer's own bytes before the answer is made XML. Made XML with the rest, such a text was a string twice
/// the size it came in, held beside the answer until its bytes were decoded from it: an answer that is nearly all one
/// attachment of 30 MB was held as its 40 MB, an 80 MB string and the 30 MB decoded (the review of 21-Nov-2026, P9;
/// row 20 of the list of 28-Nov-2026). Here it is the 40 MB and the 30 MB, and the 40 MB is let go as the XML is made.
/// <para>
/// A text is taken where it is the whole text of an element named <c>Content</c> or <c>MimeContent</c>, is at least
/// <see cref="Long"/> bytes and decodes as base64 as it stands. Anything else is left for the XML as it always was:
/// a short one, one with a line break or an entity in it, one of another element.
/// </para>
/// </summary>
internal static class Base64Texts
{
    /// <summary>The shortest text taken: below it the string made of it is small, and is decoded as it was.</summary>
    public const int Long = 64 * 1024;

    // what stands in the XML for a text taken, with its place among those taken after it
    private const string Mark = "anyfs-taken-";

    /// <summary>
    /// Takes the long base64 texts out of <paramref name="answered"/>, decoded, each leaving its mark; the answer
    /// without them is put in its place. None taken leaves the answer as it is.
    /// </summary>
    public static List<byte[]> Take(ref byte[] answered)
    {
        var taken = new List<byte[]>();
        List<(int From, int To)>? gaps = null;
        var at = 0;
        while (at < answered.Length)
        {
            // an element's text: from the end of a tag to the start of the next
            var close = Array.IndexOf(answered, (byte)'>', at);
            if (close < 0)
            {
                break;
            }

            var open = Array.IndexOf(answered, (byte)'<', close + 1);
            if (open < 0)
            {
                break;
            }

            at = open;
            var length = open - close - 1;
            if (length < Long || !Carries(answered, close) || Decoded(answered.AsSpan(close + 1, length)) is not { } bytes)
            {
                continue;
            }

            taken.Add(bytes);
            (gaps ??= []).Add((close + 1, open));
        }

        if (gaps is null)
        {
            return taken;
        }

        // the answer without them: what is between the texts taken, and a mark where each was
        using var slim = new MemoryStream(answered.Length - gaps.Sum(g => g.To - g.From) + (gaps.Count * (Mark.Length + 10)));
        var from = 0;
        for (var i = 0; i < gaps.Count; i++)
        {
            slim.Write(answered, from, gaps[i].From - from);
            slim.Write(Encoding.ASCII.GetBytes(Mark + i.ToString(CultureInfo.InvariantCulture)));
            from = gaps[i].To;
        }

        slim.Write(answered, from, answered.Length - from);
        answered = slim.ToArray();
        return taken;
    }

    /// <summary>Gives each element that carries a mark the bytes taken for it (<see cref="Of"/> finds them there).</summary>
    public static void PutBack(XDocument document, List<byte[]> taken)
    {
        if (taken.Count == 0)
        {
            return;
        }

        foreach (var element in document.Descendants())
        {
            if (!element.HasElements && element.Value is { } value && value.StartsWith(Mark, StringComparison.Ordinal)
                && int.TryParse(value.AsSpan(Mark.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var place) && place < taken.Count)
            {
                element.AddAnnotation(taken[place]);
            }
        }
    }

    /// <summary>The bytes an element's base64 text says: those taken for it before the XML was made, else decoded from its text; null for no element or no text.</summary>
    public static byte[]? Of(XElement? element)
    {
        if (element is null)
        {
            return null;
        }

        if (element.Annotation<byte[]>() is { } taken)
        {
            return taken;
        }

        return string.IsNullOrEmpty(element.Value) ? null : Convert.FromBase64String(element.Value);
    }

    /// <summary>Whether the tag that ends at <paramref name="close"/> opens an element named Content or MimeContent, in any prefix.</summary>
    private static bool Carries(byte[] answered, int close)
    {
        var open = Array.LastIndexOf(answered, (byte)'<', close, Math.Min(close + 1, 512));
        if (open < 0 || open + 1 >= close || answered[open + 1] == (byte)'/' || answered[close - 1] == (byte)'/')
        {
            return false;
        }

        // the name: up to the first space, and after its prefix
        var tag = answered.AsSpan(open + 1, close - open - 1);
        var space = tag.IndexOfAny(" \t\r\n"u8);
        var name = space < 0 ? tag : tag[..space];
        var colon = name.IndexOf((byte)':');
        var local = colon < 0 ? name : name[(colon + 1)..];
        return local.SequenceEqual("Content"u8) || local.SequenceEqual("MimeContent"u8);
    }

    /// <summary>The bytes a base64 text says, where it is base64 as it stands, with nothing else in it; else null.</summary>
    private static byte[]? Decoded(ReadOnlySpan<byte> text)
    {
        if (text.Length % 4 != 0)
        {
            return null;
        }

        var padding = text[^1] == (byte)'=' ? (text[^2] == (byte)'=' ? 2 : 1) : 0;
        var bytes = GC.AllocateUninitializedArray<byte>((text.Length / 4 * 3) - padding);
        return Base64.DecodeFromUtf8(text, bytes, out var consumed, out var written) == OperationStatus.Done && consumed == text.Length && written == bytes.Length ? bytes : null;
    }
}
