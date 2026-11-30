using System.Net;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.Tests;

/// <summary>What <see cref="ResponseLength"/> takes an answer's headers to say.</summary>
[TestClass]
public class ResponseLengthTests
{
    /// <summary>A body whose length nothing says until it has all been read, as one decompressed as it comes.</summary>
    private sealed class Unmeasured(byte[] body) : MemoryStream(body, writable: false)
    {
        public override bool CanSeek => false;
    }

    [TestMethod]
    [DataRow(206, 1, "bytes 0-0/3000", true, 3000L, DisplayName = "the first byte of 3,000")]
    [DataRow(206, 1, "bytes 0-0/1", true, 1L, DisplayName = "the one byte of a file of one")]
    [DataRow(200, 3000, null, true, null, DisplayName = "the whole")]
    [DataRow(200, 1, "bytes 0-0/3000", true, null, DisplayName = "a byte that is not called a part")]
    [DataRow(206, 3000, "bytes 0-2999/3000", true, null, DisplayName = "the whole, called a part")]
    [DataRow(206, 1, null, true, null, DisplayName = "a byte, and no word of which")]
    [DataRow(206, 1, "bytes 0-0/*", true, null, DisplayName = "the first byte of a whole of unknown length")]
    [DataRow(206, 1, "bytes 1-1/3000", true, null, DisplayName = "another byte than the first")]
    [DataRow(206, 0, "bytes 0-0/3000", true, null, DisplayName = "a part with nothing in it")]
    [DataRow(206, 2, "bytes 0-0/3000", true, null, DisplayName = "two bytes called one")]
    [DataRow(206, 1, "bytes 0-0/3000", false, null, DisplayName = "a part whose own length is not said")]
    [DataRow(206, 1, "items 0-0/3000", true, null, DisplayName = "a part counted in something other than bytes")]
    [DataRow(416, 0, "bytes */0", true, null, DisplayName = "an empty file's refusal")]
    public void OnlyTheFirstByteOfAWholeOfKnownLengthSaysHowLongTheWholeIs(int status, int body, string? contentRange, bool lengthSaid, long? whole)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status);
        response.Content = lengthSaid ? new ByteArrayContent(new byte[body]) : new StreamContent(new Unmeasured(new byte[body]));
        if (contentRange is not null)
        {
            Assert.IsTrue(response.Content.Headers.TryAddWithoutValidation("Content-Range", contentRange));
        }

        Assert.AreEqual(whole, ResponseLength.OfFirstByte(response));
    }
}
