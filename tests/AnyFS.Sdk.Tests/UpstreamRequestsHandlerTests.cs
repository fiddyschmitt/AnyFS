using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AnyFS.Sdk.Testing;

namespace AnyFS.Sdk.Tests;

/// <summary>What a watcher is told of each request: from an answer made here, and over a real connection, whose body comes as it comes.</summary>
[TestClass]
public class UpstreamRequestsHandlerTests
{
    private sealed class Answering(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request, cancellationToken);
    }

    private static (HttpClient Client, RecordingUpstreamWatcher Watcher) Client(Func<HttpRequestMessage, HttpResponseMessage> answer)
    {
        var watcher = new RecordingUpstreamWatcher();
        return (new HttpClient(UpstreamRequestsHandler.Around(new Answering((r, _) => Task.FromResult(answer(r))), watcher)), watcher);
    }

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    [TestMethod]
    public void WithNoWatcherNothingIsPutInTheWay()
    {
        using var inner = new Answering((_, _) => Task.FromResult(Ok("")));
        Assert.AreSame(inner, UpstreamRequestsHandler.Around(inner, null));
        Assert.AreNotSame(inner, UpstreamRequestsHandler.Around(inner, new RecordingUpstreamWatcher()));
    }

    [TestMethod]
    public async Task AnAnswerReadWholeIsOneRequestWithWhatTheServerSaidAndItsBytes()
    {
        var (client, watcher) = Client(_ => Ok("hello"));
        using var _c = client;
        Assert.AreEqual("hello", await client.GetStringAsync("https://server.test/api/thing?page=2"));
        var asked = watcher.Requests.Single();
        Assert.AreEqual("GET", asked.What);
        Assert.AreEqual("https://server.test/api/thing?page=2", asked.Target);
        Assert.AreEqual("200 OK", asked.Answer);
        Assert.IsFalse(asked.Refused);
        Assert.AreEqual(5, asked.Bytes);
        Assert.IsTrue(asked.IsDone);
        Assert.IsNull(asked.Error);
    }

    [TestMethod]
    public async Task AWalksRequestSaysItIsOne()
    {
        // what the walks start carries the mark; a client's request, made outside them, does not (the Operations tab's Operation column)
        var (client, watcher) = Client(_ => Ok("hello"));
        using var _c = client;
        Assert.AreEqual("hello", await client.GetStringAsync("https://server.test/api/mine"));
        await Task.Run(async () =>
        {
            Walks.Current = true;
            Assert.AreEqual("hello", await client.GetStringAsync("https://server.test/api/walked"));
        });

        Assert.IsFalse(Walks.Current, "the walk's mark stays with the walk");
        Assert.AreEqual("hello", await client.GetStringAsync("https://server.test/api/mine-again"));
        CollectionAssert.AreEqual(new[] { "GET", "GET (walk)", "GET" }, watcher.Requests.Select(r => r.What).ToList());
    }

    [TestMethod]
    public async Task ARequestRunsUntilItsBodyHasBeenRead()
    {
        var (client, watcher) = Client(_ => Ok("hello world"));
        using var _c = client;
        using var response = await client.GetAsync("https://server.test/big", HttpCompletionOption.ResponseHeadersRead);
        var asked = watcher.Requests.Single();
        Assert.AreEqual("200 OK", asked.Answer, "it says what the server answered as soon as it has");
        Assert.IsFalse(asked.IsDone, "and goes on while the body comes");

        await using var body = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[5];
        Assert.AreEqual(5, await body.ReadAsync(buffer));
        Assert.AreEqual(5, asked.Bytes);
        Assert.IsFalse(asked.IsDone);

        var rest = new byte[100];
        Assert.AreEqual(6, await body.ReadAsync(rest));
        Assert.AreEqual(0, await body.ReadAsync(rest));
        Assert.AreEqual(11, asked.Bytes);
        Assert.IsTrue(asked.IsDone, "its end is the request's");
    }

    [TestMethod]
    public async Task AnAnswerLeftUnreadEndsTheRequestWhenItIsDisposed()
    {
        var (client, watcher) = Client(_ => Ok("hello"));
        using var _c = client;
        var response = await client.GetAsync("https://server.test/x", HttpCompletionOption.ResponseHeadersRead);
        Assert.IsFalse(watcher.Requests.Single().IsDone);
        response.Dispose();
        Assert.IsTrue(watcher.Requests.Single().IsDone);
        Assert.AreEqual(0, watcher.Requests.Single().Bytes);
        Assert.IsNull(watcher.Requests.Single().Error, "giving up on the rest of an answer is no failure of the server's");
    }

    [TestMethod]
    public async Task AStreamClosedEarlyEndsTheRequest()
    {
        var (client, watcher) = Client(_ => Ok("hello world"));
        using var _c = client;
        var response = await client.GetAsync("https://server.test/x", HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStreamAsync();
        Assert.AreEqual(3, await body.ReadAsync(new byte[3]));
        await body.DisposeAsync();
        Assert.IsTrue(watcher.Requests.Single().IsDone);
        Assert.AreEqual(3, watcher.Requests.Single().Bytes);
    }

    [TestMethod]
    public async Task ARefusalIsToldAsARefusalWithWhatTheServerSaid()
    {
        var (client, watcher) = Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("no such thing") });
        using var _c = client;
        using var response = await client.GetAsync("https://server.test/x");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual("no such thing", await response.Content.ReadAsStringAsync(), "the body is there for whoever wants it");
        var asked = watcher.Requests.Single();
        Assert.AreEqual("404 Not Found", asked.Answer);
        Assert.IsTrue(asked.Refused);
        Assert.IsTrue(asked.IsDone);
    }

    [TestMethod]
    public async Task ARedirectIsAnAnswerAndNoRefusal()
    {
        var (client, watcher) = Client(_ => new HttpResponseMessage(HttpStatusCode.Found));
        using var _c = client;
        using var response = await client.GetAsync("https://server.test/x");
        Assert.AreEqual("302 Found", watcher.Requests.Single().Answer);
        Assert.IsFalse(watcher.Requests.Single().Refused);
    }

    [TestMethod]
    public async Task ARequestThatGotNoAnswerFailed()
    {
        var watcher = new RecordingUpstreamWatcher();
        using var client = new HttpClient(UpstreamRequestsHandler.Around(new Answering((_, _) => throw new HttpRequestException("no route to host")), watcher));
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetAsync("https://server.test/x"));
        var asked = watcher.Requests.Single();
        Assert.AreEqual("no route to host", asked.Error?.Message);
        Assert.IsNull(asked.Answer);
        Assert.IsTrue(asked.IsDone);
    }

    [TestMethod]
    public async Task ABodyThatBreaksOffFailsTheRequest()
    {
        var (client, watcher) = Client(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new BreakingStream()) });
        using var _c = client;
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetAsync("https://server.test/x"));
        var asked = watcher.Requests.Single();
        Assert.IsNotNull(asked.Error, "the answer began well and came to nothing");
        Assert.AreEqual(3, asked.Bytes, "what got through counts");
        Assert.IsTrue(asked.IsDone);
    }

    private sealed class BreakingStream : MemoryStream
    {
        private int _reads;

        // no length to go by: a stream's says how much will come, and this one's is nothing
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_reads++ > 0)
            {
                throw new IOException("the connection dropped");
            }

            "abc"u8.CopyTo(buffer.Span);
            return ValueTask.FromResult(3);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    [TestMethod]
    public async Task WhatHasNoBodyEndsAsSoonAsItIsAnswered()
    {
        var (client, watcher) = Client(r => r.RequestUri!.AbsolutePath switch
        {
            "/none" => new HttpResponseMessage(HttpStatusCode.NoContent),
            "/same" => new HttpResponseMessage(HttpStatusCode.NotModified),
            "/empty" => new HttpResponseMessage(HttpStatusCode.OK),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new HeadersOnlyContent(4096) },
        });
        using var _c = client;
        foreach (var address in new[] { "https://server.test/none", "https://server.test/same", "https://server.test/empty" })
        {
            var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead);
            Assert.IsTrue(watcher.Requests[^1].IsDone, address);
            response.Dispose();
        }

        using var request = new HttpRequestMessage(HttpMethod.Head, "https://server.test/size");
        using var head = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.AreEqual("HEAD", watcher.Requests[^1].What);
        Assert.IsTrue(watcher.Requests[^1].IsDone, "whatever length it says, none will come");
        Assert.AreEqual(4096, head.Content.Headers.ContentLength, "and what it says stays as it was");
    }

    private sealed class HeadersOnlyContent : HttpContent
    {
        public HeadersOnlyContent(long length) => Headers.ContentLength = length;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [TestMethod]
    public async Task WhatIsSentCounts()
    {
        var (client, watcher) = Client(_ => Ok("ok"));
        using var _c = client;
        using var response = await client.PutAsync("https://server.test/upload", new ByteArrayContent(new byte[1000]));
        var asked = watcher.Requests.Single();
        Assert.AreEqual("PUT", asked.What);
        Assert.AreEqual(1002, asked.Bytes, "what went up and what came back");
    }

    [TestMethod]
    public async Task AnAnswersHeadersAreAsTheyWere()
    {
        var modified = new DateTimeOffset(2026, 11, 5, 1, 2, 3, TimeSpan.Zero);
        var (client, _) = Client(_ =>
        {
            var content = new ByteArrayContent(new byte[10]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(5, 14, 100);
            content.Headers.LastModified = modified;
            content.Headers.ContentDisposition = new System.Net.Http.Headers.ContentDispositionHeaderValue("attachment") { FileName = "a.txt" };
            return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
        });
        using var _c = client;
        using var response = await client.GetAsync("https://server.test/x", HttpCompletionOption.ResponseHeadersRead);
        var headers = response.Content.Headers;
        Assert.AreEqual("application/json", headers.ContentType?.MediaType);
        Assert.AreEqual("utf-8", headers.ContentType?.CharSet);
        Assert.AreEqual(10, headers.ContentLength);
        Assert.AreEqual(5, headers.ContentRange?.From);
        Assert.AreEqual(100, headers.ContentRange?.Length);
        Assert.AreEqual(modified, headers.LastModified);
        Assert.AreEqual("a.txt", headers.ContentDisposition?.FileName);
    }

    [TestMethod]
    [DataRow("https://server.test/api/v4/projects/1?ref=main&per_page=100", "https://server.test/api/v4/projects/1?ref=main&per_page=100", DisplayName = "nothing to leave out")]
    [DataRow("https://me:secret@server.test:8443/a/b", "https://server.test:8443/a/b", DisplayName = "no account, and the port stays")]
    [DataRow("https://server.test/a#fragment", "https://server.test/a", DisplayName = "no fragment")]
    [DataRow("https://server.test/a%20b/c%2Fd?path=x%2Fy", "https://server.test/a%20b/c%2Fd?path=x%2Fy", DisplayName = "as it was sent")]
    [DataRow("https://server.test/a?private_token=abc&page=2", "https://server.test/a?private_token=…&page=2", DisplayName = "GitLab's token")]
    [DataRow("https://server.test/a?access_token=abc", "https://server.test/a?access_token=…", DisplayName = "a bearer")]
    [DataRow("https://tenant.test/_layouts/15/download.aspx?UniqueId=abc&tempauth=def", "https://tenant.test/_layouts/15/download.aspx?UniqueId=abc&tempauth=…", DisplayName = "SharePoint's download link")]
    [DataRow("https://s3.test/o?X-Amz-Credential=a&X-Amz-Signature=b&X-Amz-Security-Token=c&X-Amz-Expires=60", "https://s3.test/o?X-Amz-Credential=…&X-Amz-Signature=…&X-Amz-Security-Token=…&X-Amz-Expires=60", DisplayName = "a signed S3 link")]
    [DataRow("https://blob.test/o?sv=2020&sig=abc", "https://blob.test/o?sv=2020&sig=…", DisplayName = "an Azure SAS")]
    [DataRow("https://fcs.test/d?__fcs__jobTicket=abc&name=a.pdf", "https://fcs.test/d?__fcs__jobTicket=…&name=a.pdf", DisplayName = "3DX's download ticket")]
    [DataRow("https://login.test/t?code=abc&client_secret=def&password=ghi&SessionId=jkl&api_key=mno", "https://login.test/t?code=…&client_secret=…&password=…&SessionId=…&api_key=…", DisplayName = "a sign-in's")]
    [DataRow("https://server.test/a?id=eyJhbGciOiJSUzI1NiJ9", "https://server.test/a?id=…", DisplayName = "a JWT under any name")]
    [DataRow("https://server.test/a?flag&x=", "https://server.test/a?flag&x=", DisplayName = "values not all there")]
    public void AnAddressIsShownWithoutWhatIsSecret(string address, string shown) => Assert.AreEqual(shown, UpstreamRequestsHandler.Shown(new Uri(address)));

    [TestMethod]
    public void ALongValueIsLeftOutWhateverItIsCalled()
    {
        var value = new string('x', 129);
        Assert.AreEqual("https://server.test/a?syncState=…&page=1", UpstreamRequestsHandler.Shown(new Uri($"https://server.test/a?syncState={value}&page=1")));
        var shorter = new string('x', 128);
        Assert.AreEqual($"https://server.test/a?path={shorter}", UpstreamRequestsHandler.Shown(new Uri($"https://server.test/a?path={shorter}")));
        Assert.AreEqual("https://server.test/a?…", UpstreamRequestsHandler.Shown(new Uri($"https://server.test/a?{value}")));
    }

    [TestMethod]
    public void AnAddressThatIsNotWholeLosesItsQuery()
    {
        Assert.AreEqual("", UpstreamRequestsHandler.Shown(null));
        Assert.AreEqual("a/b", UpstreamRequestsHandler.Shown(new Uri("a/b?token=abc", UriKind.Relative)));
    }

    [TestMethod]
    public async Task ACallIsOneRequestHoweverItGoes()
    {
        var watcher = new RecordingUpstreamWatcher();
        Assert.AreEqual(7, await watcher.AskAsync("SFTP stat", "/a", () => Task.FromResult(7), CancellationToken.None));
        Assert.IsTrue(watcher.Requests[0].IsDone);
        Assert.IsNull(watcher.Requests[0].Error);

        await Assert.ThrowsExactlyAsync<IOException>(() => watcher.AskAsync<int>("SFTP stat", "/b", () => throw new IOException("gone"), CancellationToken.None));
        Assert.AreEqual("gone", watcher.Requests[1].Error?.Message);
        Assert.IsTrue(watcher.Requests[1].IsDone);

        await watcher.AskAsync("SFTP mkdir", "/c", () => Task.CompletedTask, CancellationToken.None);
        Assert.AreEqual(("SFTP mkdir", "/c", true), (watcher.Requests[2].What, watcher.Requests[2].Target, watcher.Requests[2].IsDone));

        await Assert.ThrowsExactlyAsync<IOException>(() => watcher.AskAsync("SFTP mkdir", "/d", () => throw new IOException("full"), CancellationToken.None));
        Assert.AreEqual("full", watcher.Requests[3].Error?.Message);

        IUpstreamWatcher? nobody = null;
        Assert.AreEqual(8, await nobody.AskAsync("SFTP stat", "/e", () => Task.FromResult(8), CancellationToken.None), "with nobody to tell, it is the call");
        var called = false;
        await nobody.AskAsync("SFTP mkdir", "/f", () =>
        {
            called = true;
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.IsTrue(called);
    }

    [TestMethod]
    public void ACallThatBlocksIsOneRequestHoweverItGoes()
    {
        var watcher = new RecordingUpstreamWatcher();
        Assert.AreEqual(7, watcher.Ask("Get metadata", "/a", () => 7));
        Assert.AreEqual(("Get metadata", "/a", true), (watcher.Requests[0].What, watcher.Requests[0].Target, watcher.Requests[0].IsDone));
        Assert.IsNull(watcher.Requests[0].Error);

        Assert.ThrowsExactly<IOException>(() => watcher.Ask<int>("Get metadata", "/b", () => throw new IOException("gone")));
        Assert.AreEqual(("gone", true), (watcher.Requests[1].Error?.Message, watcher.Requests[1].IsDone));

        var ran = 0;
        watcher.Ask("Delete", "/c", () => ran++);
        Assert.AreEqual((1, "Delete", true), (ran, watcher.Requests[2].What, watcher.Requests[2].IsDone));

        Assert.ThrowsExactly<IOException>(() => watcher.Ask("Delete", "/d", () => throw new IOException("in use")));
        Assert.AreEqual(("in use", true), (watcher.Requests[3].Error?.Message, watcher.Requests[3].IsDone));

        IUpstreamWatcher? nobody = null;
        Assert.AreEqual(8, nobody.Ask("Get metadata", "/e", () => 8), "with nobody to tell, it is the call");
        nobody.Ask("Delete", "/f", () => ran++);
        Assert.AreEqual(2, ran);
    }

    // --- over a real connection -----------------------------------------------------------------------------------------

    /// <summary>HTTP/1.1 on a port of this machine: a fake handler's answer is already in memory, where a real one's comes off a socket and holds the connection until it has been read.</summary>
    private sealed class Server : IDisposable
    {
        private static readonly byte[] Compressed = Gzip("hello from far away");
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopping = new();
        private int _connections;
        private int _disposed;

        public Server()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public string Address => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public int Connections => Volatile.Read(ref _connections);

        private static byte[] Gzip(string text)
        {
            using var bytes = new MemoryStream();
            using (var gzip = new GZipStream(bytes, CompressionMode.Compress))
            {
                gzip.Write(Encoding.UTF8.GetBytes(text));
            }

            return bytes.ToArray();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                    Interlocked.Increment(ref _connections);
                    _ = ServeAsync(client);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                while (true)
                {
                    var head = new StringBuilder();
                    var one = new byte[1];
                    while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                    {
                        if (await stream.ReadAsync(one, _stopping.Token) == 0)
                        {
                            return;
                        }

                        head.Append((char)one[0]);
                    }

                    var path = head.ToString().Split(' ')[1];
                    switch (path)
                    {
                        case "/plain":
                            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 11\r\n\r\nhello world");
                            break;
                        case "/chunked":
                            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n");
                            await WriteAsync(stream, "6\r\n world\r\n0\r\n\r\n");
                            break;
                        case "/gzip":
                            await WriteAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: {Compressed.Length}\r\n\r\n");
                            await stream.WriteAsync(Compressed, _stopping.Token);
                            break;
                        case "/missing":
                            await WriteAsync(stream, "HTTP/1.1 404 Not Found\r\nContent-Length: 4\r\n\r\ngone");
                            break;
                        case "/hang":
                            await Task.Delay(Timeout.Infinite, _stopping.Token);
                            break;
                        case "/half":
                            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nonly this");
                            return;
                        case "/stall":
                            // the headers, the start of the body, and then nothing, the connection left up
                            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nonly this");
                            await Task.Delay(Timeout.Infinite, _stopping.Token);
                            break;
                        case "/slow":
                            await WriteAsync(stream, "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n");
                            foreach (var word in new[] { "slow", " but", " it", " keeps", " coming" })
                            {
                                await Task.Delay(100, _stopping.Token);
                                await WriteAsync(stream, $"{word.Length:x}\r\n{word}\r\n");
                            }

                            await WriteAsync(stream, "0\r\n\r\n");
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
        }

        private Task WriteAsync(NetworkStream stream, string text) => stream.WriteAsync(Encoding.UTF8.GetBytes(text), _stopping.Token).AsTask();

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _stopping.Cancel();
            _listener.Stop();
            _stopping.Dispose();
        }
    }

    private static (HttpClient Client, RecordingUpstreamWatcher Watcher) RealClient()
    {
        var watcher = new RecordingUpstreamWatcher();
        var sockets = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, UseCookies = false };
        return (new HttpClient(UpstreamRequestsHandler.Around(sockets, watcher)) { Timeout = TimeSpan.FromSeconds(30) }, watcher);
    }

    [TestMethod]
    public async Task OverARealConnectionEveryBodyIsCountedAndTheConnectionIsUsedAgain()
    {
        using var server = new Server();
        var (client, watcher) = RealClient();
        using var _c = client;

        Assert.AreEqual("hello world", await client.GetStringAsync(server.Address + "/plain"));
        Assert.AreEqual((11L, "200 OK", true), (watcher.Requests[^1].Bytes, watcher.Requests[^1].Answer, watcher.Requests[^1].IsDone));

        Assert.AreEqual("hello world", await client.GetStringAsync(server.Address + "/chunked"));
        Assert.AreEqual((11L, true), (watcher.Requests[^1].Bytes, watcher.Requests[^1].IsDone), "a length nobody said");

        Assert.AreEqual("hello from far away", await client.GetStringAsync(server.Address + "/gzip"));
        Assert.AreEqual((19L, true), (watcher.Requests[^1].Bytes, watcher.Requests[^1].IsDone), "as it came out of the decompression, which is below");

        using (var response = await client.GetAsync(server.Address + "/plain", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.IsFalse(watcher.Requests[^1].IsDone);
            Assert.AreEqual(11, response.Content.Headers.ContentLength);
            Assert.AreEqual("text/plain", response.Content.Headers.ContentType?.MediaType);
            await using var body = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(body);
            Assert.AreEqual("hello world", await reader.ReadToEndAsync());
            Assert.IsTrue(watcher.Requests[^1].IsDone);
        }

        using (var refused = await client.GetAsync(server.Address + "/missing"))
        {
            Assert.AreEqual("gone", await refused.Content.ReadAsStringAsync());
        }

        Assert.AreEqual(("404 Not Found", true, 4L, true), (watcher.Requests[^1].Answer, watcher.Requests[^1].Refused, watcher.Requests[^1].Bytes, watcher.Requests[^1].IsDone));
        Assert.AreEqual(5, watcher.Requests.Count);
        Assert.AreEqual(0, watcher.Running.Count);
        Assert.AreEqual(1, server.Connections, "each answer read to its end gave its connection back for the next");
    }

    [TestMethod]
    public async Task OverARealConnectionWhatHangsIsGivenUpOnAndWhatBreaksOffFails()
    {
        using var server = new Server();
        var (client, watcher) = RealClient();
        using var _c = client;
        using (var gaveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => client.GetAsync(server.Address + "/hang", gaveUp.Token));
        }

        Assert.IsInstanceOfType<OperationCanceledException>(watcher.Requests[^1].Error);
        Assert.IsTrue(watcher.Requests[^1].IsDone);
        Assert.IsNull(watcher.Requests[^1].Answer, "the server said nothing");

        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetStringAsync(server.Address + "/half"));
        Assert.AreEqual("200 OK", watcher.Requests[^1].Answer, "it began well");
        Assert.IsNotNull(watcher.Requests[^1].Error, "and ended short of what it said");
        Assert.AreEqual(9, watcher.Requests[^1].Bytes);
        Assert.IsTrue(watcher.Requests[^1].IsDone);
    }

    private static (HttpClient Client, RecordingUpstreamWatcher Watcher) RealClient(TimeSpan quiet)
    {
        var watcher = new RecordingUpstreamWatcher();
        var sockets = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, UseCookies = false };
        return (new HttpClient(UpstreamRequestsHandler.Around(sockets, watcher, quiet)) { Timeout = TimeSpan.FromSeconds(30) }, watcher);
    }

    [TestMethod]
    public async Task ABodyThatGoesQuietPartWayFailsItsReadInsteadOfHoldingItForEver()
    {
        // A client's timeout covers a request until its answer's headers where the body is read after them, and nothing
        // after that: a server that sent the headers and the start of the body and then nothing held the read for ever,
        // and a walk's request has no one to give it up (the review of 21-Nov-2026, R6)
        using var server = new Server();
        var (client, watcher) = RealClient(TimeSpan.FromMilliseconds(300));
        using var _c = client;
        var started = Stopwatch.GetTimestamp();
        using (var response = await client.GetAsync(server.Address + "/stall", HttpCompletionOption.ResponseHeadersRead))
        {
            await using var body = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[64];
            Assert.AreEqual("only this", Encoding.UTF8.GetString(buffer, 0, await body.ReadAsync(buffer)));
            var quiet = await Assert.ThrowsExactlyAsync<IOException>(async () => _ = await body.ReadAsync(buffer));
            StringAssert.Contains(quiet.Message, "sent nothing for 0.3 s");
            Assert.AreSame(quiet, watcher.Requests[^1].Error, "the request's row says why it ended");
        }

        Assert.IsTrue(watcher.Requests[^1].IsDone);
        Assert.AreEqual(9, watcher.Requests[^1].Bytes);

        // and one HttpClient reads whole before it hands the answer over fails as a connection lost part way does, long
        // before the client's own thirty seconds
        var whole = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => client.GetStringAsync(server.Address + "/stall"));
        Assert.IsInstanceOfType<IOException>(whole.InnerException);
        Assert.IsTrue(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15), "neither waited for the client's timeout");
        Assert.AreEqual(0, watcher.Running.Count);
    }

    [TestMethod]
    public async Task ABodyThatComesSlowlyIsReadToItsEndAndAReadGivenUpIsGivenUp()
    {
        using var server = new Server();
        var (client, watcher) = RealClient(TimeSpan.FromMilliseconds(2000));
        using var _c = client;

        // six gaps of a tenth of a second, none as long as the quiet allowed: the time is each wait's, not the body's
        using (var response = await client.GetAsync(server.Address + "/slow", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.AreEqual("slow but it keeps coming", await response.Content.ReadAsStringAsync());
        }

        Assert.IsNull(watcher.Requests[^1].Error);
        Assert.IsTrue(watcher.Requests[^1].IsDone);

        // a read its caller gives up is a cancellation, as it was, and not the quiet's failure
        using (var response = await client.GetAsync(server.Address + "/stall", HttpCompletionOption.ResponseHeadersRead))
        {
            await using var body = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[64];
            Assert.AreEqual(9, await body.ReadAsync(buffer));
            using var gaveUp = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var cancelled = await Assert.ThrowsAsync<OperationCanceledException>(async () => _ = await body.ReadAsync(buffer, gaveUp.Token));
            Assert.IsNotInstanceOfType<IOException>(cancelled);
        }
    }

    [TestMethod]
    [DataRow("array", DisplayName = "Read into an array")]
    [DataRow("span", DisplayName = "Read into a span")]
    [DataRow("copy", DisplayName = "CopyTo")]
    [DataRow("text", DisplayName = "StreamReader.ReadToEnd")]
    public async Task ABodyThatGoesQuietPartWayFailsAReadMadeSynchronouslyToo(string how)
    {
        // The limit on a body that goes quiet was the asynchronous reads' alone: one made synchronously (what unpacks an
        // archive or parses a document off the stream) waited for ever, and with it the thread that made it
        using var server = new Server();
        var (client, watcher) = RealClient(TimeSpan.FromMilliseconds(300));
        using var _c = client;
        using var response = await client.GetAsync(server.Address + "/stall", HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsStreamAsync();
        var got = new MemoryStream();
        var reading = Task.Factory.StartNew(() =>
        {
            var buffer = new byte[64];
            switch (how)
            {
                case "array":
                    for (int n; (n = body.Read(buffer, 0, buffer.Length)) > 0;)
                    {
                        got.Write(buffer, 0, n);
                    }

                    break;
                case "span":
                    for (int n; (n = body.Read(buffer.AsSpan())) > 0;)
                    {
                        got.Write(buffer, 0, n);
                    }

                    break;
                case "copy":
                    body.CopyTo(got);
                    break;
                default:
                    using (var reader = new StreamReader(body, leaveOpen: true))
                    {
                        reader.ReadToEnd();
                    }

                    break;
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            // the wait is this test's own: without the limit the read never ends, and the test says so rather than hang
            var quiet = await Assert.ThrowsExactlyAsync<IOException>(() => reading.WaitAsync(TimeSpan.FromSeconds(15)));
            StringAssert.Contains(quiet.Message, "sent nothing for 0.3 s", "the asynchronous read's error, word for word");
            Assert.AreSame(quiet, watcher.Requests[^1].Error, "the request's row says why it ended");
            if (how != "text")
            {
                Assert.AreEqual("only this", Encoding.UTF8.GetString(got.ToArray()), "what came before the quiet was read");
            }

            Assert.AreEqual(9, watcher.Requests[^1].Bytes);
        }
        finally
        {
            // the connection closed under a read that still waits (the old code's) lets its thread go
            server.Dispose();
            await reading.ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(15));
            await body.DisposeAsync();
        }

        Assert.IsTrue(watcher.Requests[^1].IsDone);
    }

    [TestMethod]
    public async Task ABodyReadSynchronouslyIsCountedAndReadToItsEndHoweverSlowlyItComes()
    {
        using var server = new Server();
        var (client, watcher) = RealClient(TimeSpan.FromMilliseconds(2000));
        using var _c = client;

        // six gaps of a tenth of a second, none as long as the quiet allowed: the time is each wait's, not the body's
        foreach (var (path, text) in new[] { ("/slow", "slow but it keeps coming"), ("/plain", "hello world"), ("/chunked", "hello world"), ("/gzip", "hello from far away") })
        {
            using var response = await client.GetAsync(server.Address + path, HttpCompletionOption.ResponseHeadersRead);
            await using var body = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(body);
            Assert.AreEqual(text, await Task.Run(reader.ReadToEnd).WaitAsync(TimeSpan.FromSeconds(30)), path);
            Assert.IsNull(watcher.Requests[^1].Error, path);
            Assert.AreEqual(text.Length, watcher.Requests[^1].Bytes, path);
            Assert.IsTrue(watcher.Requests[^1].IsDone, path + ": its end is the request's");
        }

        // a body that breaks off fails the synchronous read as it did, with the connection's own error
        using (var response = await client.GetAsync(server.Address + "/half", HttpCompletionOption.ResponseHeadersRead))
        {
            await using var body = await response.Content.ReadAsStreamAsync();
            var broke = await Assert.ThrowsAsync<IOException>(() => Task.Run(() => body.CopyTo(Stream.Null)).WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.IsFalse(broke.Message.Contains("sent nothing", StringComparison.Ordinal), broke.Message);
            Assert.AreSame(broke, watcher.Requests[^1].Error);
        }

        Assert.AreEqual(0, watcher.Running.Count);
    }

    [TestMethod]
    public async Task ARequestSentSynchronouslyIsAnsweredAndItsAnswerReadWithinTheLimit()
    {
        // HttpClient.Send reads the answer whole through the content's synchronous copy, which the watched content did
        // not have: every request sent that way through the handler failed as one whose content cannot be read
        // synchronously, where with no watcher it was answered
        using var server = new Server();
        var (client, watcher) = RealClient(TimeSpan.FromMilliseconds(300));
        using var _c = client;
        await Task.Run(() =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, server.Address + "/plain");
            using var response = client.Send(request);
            using var reader = new StreamReader(response.Content.ReadAsStream());
            Assert.AreEqual("hello world", reader.ReadToEnd());
        }).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual((11L, "200 OK", true), (watcher.Requests[^1].Bytes, watcher.Requests[^1].Answer, watcher.Requests[^1].IsDone));

        // its body read after the headers, synchronously, as it comes
        await Task.Run(() =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, server.Address + "/chunked");
            using var response = client.Send(request, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(response.Content.ReadAsStream());
            Assert.AreEqual("hello world", reader.ReadToEnd());
        }).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual((11L, true), (watcher.Requests[^1].Bytes, watcher.Requests[^1].IsDone));

        // and one that goes quiet fails as a connection lost part way does, long before the client's own thirty seconds
        var started = Stopwatch.GetTimestamp();
        var whole = await Assert.ThrowsExactlyAsync<HttpRequestException>(() => Task.Run(() =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, server.Address + "/stall");
            using var response = client.Send(request);
        }).WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.IsInstanceOfType<IOException>(whole.InnerException);
        StringAssert.Contains(whole.InnerException.Message, "sent nothing for 0.3 s");
        Assert.IsTrue(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15), "it did not wait for the client's timeout");
        Assert.AreEqual(0, watcher.Running.Count);
    }

    [TestMethod]
    public void TheQuietAllowedIsTwoMinutesUnlessAnotherIsGivenAndMustBeATime()
    {
        Assert.AreEqual(TimeSpan.FromSeconds(120), UpstreamRequestsHandler.DefaultQuiet);
        using var inner = new Answering((_, _) => Task.FromResult(Ok("x")));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => UpstreamRequestsHandler.Around(inner, new RecordingUpstreamWatcher(), TimeSpan.Zero));
        Assert.AreSame(inner, UpstreamRequestsHandler.Around(inner, null, TimeSpan.FromSeconds(5)), "with no watcher the handler is as it was");
    }
}
