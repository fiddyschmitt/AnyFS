using System.Text;
using System.Xml.Linq;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using AnyFS.Sources.Outlook;
using AnyFS.Sources.Outlook.Ews;

namespace AnyFS.Sources.Tests;

/// <summary>
/// The long base64 texts of a SOAP answer, decoded from the answer's bytes and left out of its XML (the review of
/// 21-Nov-2026, P9; row 20 of the list of 28-Nov-2026): what is taken, what is left for the XML as it was, and that a
/// source reads the same bytes either way.
/// </summary>
[TestClass]
public class Base64TextsTests
{
    private static readonly XNamespace T = "http://schemas.microsoft.com/exchange/services/2006/types";

    private static byte[] Bytes(int count, int seed)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Answer(params string[] elements)
        => $"<?xml version=\"1.0\" encoding=\"utf-8\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:t=\"{T}\"><s:Body>{string.Concat(elements)}</s:Body></s:Envelope>";

    [TestMethod]
    public void ALongContentAndALongMimeContentAreTakenAndReadBackAsTheyWere()
    {
        var content = Bytes(200_000, 1);
        var mime = Bytes(Base64Texts.Long, 2);
        var small = Bytes(1_000, 3);
        var answered = Encoding.UTF8.GetBytes(Answer(
            $"<t:FileAttachment><t:Name>big.bin</t:Name><t:Content>{Convert.ToBase64String(content)}</t:Content></t:FileAttachment>",
            $"<t:Message><t:MimeContent CharacterSet=\"UTF-8\">{Convert.ToBase64String(mime)}</t:MimeContent><t:Subject>Hello &amp; goodbye</t:Subject></t:Message>",
            $"<t:FileAttachment><t:Name>small.bin</t:Name><t:Content>{Convert.ToBase64String(small)}</t:Content></t:FileAttachment>"));
        var whole = answered.Length;

        var taken = Base64Texts.Take(ref answered);
        Assert.AreEqual(2, taken.Count, "the two long ones");
        Assert.IsTrue(answered.Length < whole - 300_000, $"left out of what is made XML: {answered.Length:N0} bytes of {whole:N0}");
        var document = XDocument.Parse(Encoding.UTF8.GetString(answered));
        Base64Texts.PutBack(document, taken);

        var attachments = document.Descendants(T + "FileAttachment").ToList();
        CollectionAssert.AreEqual(content, Base64Texts.Of(attachments[0].Element(T + "Content")));
        Assert.AreSame(taken[0], Base64Texts.Of(attachments[0].Element(T + "Content")), "the bytes taken, not decoded again");
        CollectionAssert.AreEqual(mime, Base64Texts.Of(document.Descendants(T + "MimeContent").Single()));
        CollectionAssert.AreEqual(small, Base64Texts.Of(attachments[1].Element(T + "Content")), "a short one is the XML's, decoded as it was");
        Assert.AreEqual("Hello & goodbye", document.Descendants(T + "Subject").Single().Value, "the rest of the answer as it was");
        Assert.AreEqual("big.bin", attachments[0].Element(T + "Name")!.Value);
        Assert.IsNull(Base64Texts.Of(null));
        Assert.IsNull(Base64Texts.Of(new XElement(T + "Content")));
    }

    [TestMethod]
    public void WhatIsNotALongBase64TextOfItsOwnElementIsLeftForTheXml()
    {
        var bytes = Bytes(150_000, 4);
        var base64 = Convert.ToBase64String(bytes);

        // in an element of another name; with a line break in it; with an entity in it; one byte short of a text
        foreach (var element in new[]
        {
            $"<t:Body>{base64}</t:Body>",
            $"<t:Content>{base64.Insert(76, "\r\n")}</t:Content>",
            $"<t:Content>{base64[..^4]}&#x3D;&#x3D;==</t:Content>",
            $"<t:Content>{base64[..^1]}</t:Content>",
            "<t:Content/>",
        })
        {
            var answered = Encoding.UTF8.GetBytes(Answer(element));
            var before = answered;
            var taken = Base64Texts.Take(ref answered);
            Assert.AreEqual(0, taken.Count, element[..Math.Min(40, element.Length)]);
            Assert.AreSame(before, answered, "the answer as it came");
        }

        // and one with a line break still reads, from the XML
        var broken = Encoding.UTF8.GetBytes(Answer($"<t:Content>{base64.Insert(76, "\r\n")}</t:Content>"));
        var none = Base64Texts.Take(ref broken);
        var document = XDocument.Parse(Encoding.UTF8.GetString(broken));
        Base64Texts.PutBack(document, none);
        CollectionAssert.AreEqual(bytes, Base64Texts.Of(document.Descendants(T + "Content").Single()));
    }

    [TestMethod]
    public async Task AnExchangeServersAttachmentAndMessageReadAsTheyAreWhateverTheirSize()
    {
        // through the source, on the fake server: an attachment long enough to be taken from the answer's bytes, and one
        // short enough to be the XML's
        var fake = FakeExchange.Mailbox();
        var inbox = fake.Folders.Values.Single(f => f.Name == "Inbox");
        var big = Bytes(300_000, 5);
        var small = Bytes(2_000, 6);
        fake.AddMessage(inbox, "Two attachments of two sizes", ("Adele Vance", "adelev@fake.test"), new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero), "<p>See attached.</p>",
            [new FakeExchange.Attachment("big.bin", "application/octet-stream", big, false, null), new FakeExchange.Attachment("small.bin", "application/octet-stream", small, false, null)]);
        // a Windows account by its name and password: left to the default, the sign-in is "as yourself", which Windows alone has
        var settings = new OutlookSettings { Path = "https://exchange.fake.test/owa", SignInMethod = OutlookSettings.Windows, Username = @"FAKE\jane", Password = "pw", TrustAnyCertificate = true, RefreshMinutes = 0 };
        using var context = new TestSourceContext("outlook");
        await using var source = new OutlookSource(settings, fake.StandIn());
        await source.InitialiseAsync(context, CancellationToken.None);

        var item = await OutlookFixtures.ItemFolderAsync(source, "Inbox/2026/06", "Two attachments of two sizes");
        CollectionAssert.AreEqual(big, await OutlookFixtures.ReadAsync(source, $"{item}/attachments/big.bin"));
        CollectionAssert.AreEqual(small, await OutlookFixtures.ReadAsync(source, $"{item}/attachments/small.bin"));
        var eml = await OutlookFixtures.ReadAsync(source, $"{item}/message.eml");
        Assert.IsTrue(eml.Length > big.Length, $"the message as it came, its attachments in it: {eml.Length:N0} bytes");
        StringAssert.Contains(Encoding.ASCII.GetString(eml, 0, 4000), "Two attachments of two sizes");
    }
}
