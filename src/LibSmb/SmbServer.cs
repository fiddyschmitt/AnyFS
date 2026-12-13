using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace LibSmb;

/// <summary>How an <see cref="SmbServer"/> listens and whom it lets in.</summary>
public sealed class SmbServerOptions
{
    /// <summary>The address and port to listen on; port 0 takes a free one (see <see cref="SmbServer.LocalEndPoint"/>).</summary>
    public IPEndPoint EndPoint { get; set; } = new(IPAddress.Loopback, 1445);

    /// <summary>
    /// The one account clients sign in with (NTLMv2); null or empty lets every client in as a guest, which Windows refuses
    /// unless its EnableInsecureGuestLogons policy is on, since a guest session cannot be signed.
    /// </summary>
    public string? User { get; set; }

    /// <summary>The account's password; required with <see cref="User"/>.</summary>
    public string? Password { get; set; }

    /// <summary>The server's NetBIOS name in the sign-in challenge.</summary>
    public string ServerName { get; set; } = "SMBSERVER";

    /// <summary>The domain (or workgroup) in the sign-in challenge.</summary>
    public string DomainName { get; set; } = "WORKGROUP";

    /// <summary>Where the server logs: connections at debug, requests at trace, failures as warnings.</summary>
    public ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// The most requests of one connection worked on at once (64 unless set; at least 1). A client machine sends all it asks
    /// of a server over one connection, so this is how many of its requests can wait on the file system together, a slow
    /// one holding up none of the others; past it, a request waits for one to be done. It is read all the same: it is told
    /// it is waiting like any request that takes long (<see cref="InterimResponseDelay"/>), a CANCEL reaches it, and what
    /// never calls the file system (an ECHO) is answered at once. A request counts while the file system works for it:
    /// not while it waits for its open's turn (one open's requests take turns whatever this is), nor while its reply
    /// waits for the wire. As many READ replies as this are kept in memory at once.
    /// </summary>
    public int MaxConcurrentRequests { get; set; } = 64;

    /// <summary>
    /// The most files one connection holds open in the file system at once (16,384 unless set; at least 1), so a client
    /// that never closes cannot use up what the file system opens them with. Past it an open is refused with
    /// STATUS_TOO_MANY_OPENED_FILES until one is closed. Only an open that holds a file there counts
    /// (<see cref="ISmbFileSystem.OpenAsync"/>): a directory's open holds none, and neither does an open of a file for
    /// its attributes, to rename it or to delete it. Those are not limited: a client machine sends every program's
    /// opens over one connection, and a program that lists a tree may hold tens of thousands of its directories open
    /// at once (.NET's recursive listing opens every directory in a directory before it reads any of them). A file
    /// system whose open files cost it nothing can set this to <see cref="int.MaxValue"/>.
    /// </summary>
    public int MaxOpenFiles { get; set; } = 16384;

    /// <summary>
    /// How much the requests of one connection read and not yet worked on, and their replies not yet with the writer,
    /// may hold in memory together (64 MiB): past it, the next message is left in the socket until some of them are
    /// done. A reader that always read would let a client that never stops sending, or never reads, fill the memory. A
    /// READ or a listing waiting is a few hundred bytes, so this is met only by a thousand writes queued behind a file
    /// system that takes none of them.
    /// </summary>
    internal long WaitingBytes { get; set; } = 64L << 20;

    /// <summary>
    /// How long a request may run before the client is told it is still being worked on (half a second unless set;
    /// <see cref="Timeout.InfiniteTimeSpan"/> never tells): an interim STATUS_PENDING response, which also returns the
    /// request's credits, so a client waits out a slow file system call rather than giving up on the connection, and can
    /// cancel it. The real response follows when the call is done.
    /// </summary>
    public TimeSpan InterimResponseDelay { get; set; } = TimeSpan.FromMilliseconds(500);
}

/// <summary>A share: its name and the file system behind it.</summary>
public sealed class SmbShare
{
    /// <summary>A share named <paramref name="name"/> serving <paramref name="fileSystem"/>, refusing every change when <paramref name="readOnly"/>.</summary>
    public SmbShare(string name, ISmbFileSystem fileSystem, bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(fileSystem);
        if (name.Equals("IPC$", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("the share name IPC$ is reserved", nameof(name));
        }

        Name = name;
        FileSystem = fileSystem;
        ReadOnly = readOnly;
    }

    /// <summary>The name clients connect to (<c>\\host\name</c>); matched without regard to case.</summary>
    public string Name { get; }

    /// <summary>What the share serves.</summary>
    public ISmbFileSystem FileSystem { get; }

    /// <summary>Whether every change is refused with STATUS_MEDIA_WRITE_PROTECTED.</summary>
    public bool ReadOnly { get; }
}

/// <summary>
/// An SMB 2/3 file server ([MS-SMB2] dialects 2.0.2 to 3.0.2) serving shares from <see cref="ISmbFileSystem"/>s: NTLMv2
/// sign-in through SPNEGO for one account, or guests; message signing; compounded requests; Apple's SMB2 extensions for
/// macOS. Shares can be added and removed while it runs. It listens from <see cref="Start"/> until it is disposed.
/// </summary>
public sealed class SmbServer : IAsyncDisposable
{
    private readonly Socket _listener;
    private readonly ConcurrentDictionary<string, SmbShare> _shares = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<SmbConnection, byte> _connections = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private long _sessions;
    private int _trees;
    private int _disposed;

    private SmbServer(SmbServerOptions options, Socket listener)
    {
        Options = options;
        _listener = listener;
        LocalEndPoint = (IPEndPoint)listener.LocalEndPoint!;
        RandomNumberGenerator.Fill(ServerGuid);
        _accepting = Task.Run(AcceptAsync);
    }

    /// <summary>Raised when the server stops accepting connections on its own (the listening socket failed).</summary>
    public event Action<Exception>? Faulted;

    /// <summary>The address and port the server listens on.</summary>
    public IPEndPoint LocalEndPoint { get; }

    /// <summary>The shares served now.</summary>
    public IReadOnlyCollection<SmbShare> Shares => _shares.Values.ToList();

    internal SmbServerOptions Options { get; }

    /// <summary>The connections being served.</summary>
    internal ConcurrentDictionary<SmbConnection, byte> Connections => _connections;

    internal byte[] ServerGuid { get; } = new byte[16];

    internal ILogger Logger => Options.Logger;

    internal bool GuestOnly => string.IsNullOrEmpty(Options.User);

    /// <summary>Whether the hint about Windows refusing guest sessions was logged already (it is logged once).</summary>
    internal bool WarnedWindowsGuest { get; set; }

    /// <summary>Starts listening on <see cref="SmbServerOptions.EndPoint"/> with the given shares.</summary>
    public static SmbServer Start(SmbServerOptions options, IEnumerable<SmbShare>? shares = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!string.IsNullOrEmpty(options.User) && string.IsNullOrEmpty(options.Password))
        {
            throw new ArgumentException("a password is required with a user", nameof(options));
        }

        if (options.MaxConcurrentRequests < 1)
        {
            throw new ArgumentException("MaxConcurrentRequests must be at least 1", nameof(options));
        }

        if (options.MaxOpenFiles < 1)
        {
            throw new ArgumentException("MaxOpenFiles must be at least 1", nameof(options));
        }

        if (options.InterimResponseDelay < TimeSpan.Zero && options.InterimResponseDelay != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentException("InterimResponseDelay must not be negative", nameof(options));
        }

        var listener = new Socket(options.EndPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (options.EndPoint.AddressFamily == AddressFamily.InterNetworkV6 && options.EndPoint.Address.Equals(IPAddress.IPv6Any))
            {
                listener.DualMode = true;
            }

            // The port is this server's alone, and a second server on it is refused. On Linux and macOS that takes asking
            // for nothing: ReuseAddress there is SO_REUSEPORT as well, with which a second server of the same user started
            // on the port without a word and took some of the connections (Linux) or all of them (macOS), and a bind takes
            // a port back while the last run's connections linger without it. On Windows a server on one address could
            // start beside one on every address and take its connections at that address, which exclusive use refuses.
            // macOS still lets that pair be: its rule for one address beside every address.
            if (OperatingSystem.IsWindows())
            {
                listener.ExclusiveAddressUse = true;
            }

            listener.Bind(options.EndPoint);
            listener.Listen(128);
        }
        catch
        {
            listener.Dispose();
            throw;
        }

        var server = new SmbServer(options, listener);
        foreach (var share in shares ?? [])
        {
            server.AddShare(share);
        }

        return server;
    }

    /// <summary>Starts serving a share; a name already served (in any case) is refused.</summary>
    public void AddShare(SmbShare share)
    {
        ArgumentNullException.ThrowIfNull(share);
        if (!_shares.TryAdd(share.Name, share))
        {
            throw new InvalidOperationException($"a share named '{share.Name}' is already served");
        }

        Logger.LogDebug("smb: serving share {Share}{ReadOnly}", share.Name, share.ReadOnly ? " (read-only)" : "");
    }

    /// <summary>
    /// Stops serving a share: its tree connects answer STATUS_NETWORK_NAME_DELETED from now on and its open files are
    /// closed. False when no share has that name.
    /// </summary>
    public async ValueTask<bool> RemoveShareAsync(string name)
    {
        if (!_shares.TryRemove(name, out var share))
        {
            return false;
        }

        foreach (var connection in _connections.Keys)
        {
            await connection.ForgetShareAsync(share).ConfigureAwait(false);
        }

        Logger.LogDebug("smb: stopped serving share {Share}", share.Name);
        return true;
    }

    /// <summary>Stops listening, drops every connection and closes their files.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        _listener.Dispose();
        try
        {
            await _accepting.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }

        await Task.WhenAll(_connections.Keys.Select(c => c.CloseAsync())).ConfigureAwait(false);
        _stop.Dispose();
    }

    internal SmbShare? FindShare(string name) => _shares.TryGetValue(name, out var share) ? share : null;

    internal bool Serves(SmbShare share) => _shares.TryGetValue(share.Name, out var current) && ReferenceEquals(current, share);

    internal ulong NextSessionId() => (ulong)Interlocked.Increment(ref _sessions);

    internal uint NextTreeId() => (uint)Interlocked.Increment(ref _trees);

    private async Task AcceptAsync()
    {
        var delay = TimeSpan.Zero;
        while (!_stop.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await _listener.AcceptAsync(_stop.Token).ConfigureAwait(false);
                delay = TimeSpan.Zero;
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TooManyOpenSockets or SocketError.NoBufferSpaceAvailable)
            {
                // a transient failure (a client gone before it was accepted, descriptors running out) must not end the
                // server: back off and accept again
                delay = delay == TimeSpan.Zero ? TimeSpan.FromMilliseconds(5) : TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.TicksPerSecond));
                Logger.LogWarning("smb: accepting a connection failed, trying again in {Delay} ms: {Error}", delay.TotalMilliseconds, ex.Message);
                await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
                continue;
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, "smb: the listener on {EndPoint} failed; no more connections are accepted", LocalEndPoint);
                Faulted?.Invoke(ex);
                return;
            }

            var connection = new SmbConnection(this, socket);
            _connections[connection] = 0;
            _ = Task.Run(async () =>
            {
                try
                {
                    await connection.RunAsync(_stop.Token).ConfigureAwait(false);
                }
                finally
                {
                    _connections.TryRemove(connection, out _);
                }
            });
        }
    }
}
