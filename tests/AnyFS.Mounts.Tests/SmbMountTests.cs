using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using AnyFS.Mounts.Smb;
using AnyFS.Sdk;
using AnyFS.Sdk.Testing;
using LibSmb.Protocol;
using LibSmb.Tests;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnyFS.Mounts.Tests;

/// <summary>
/// Spec 8.2 and 16.1: the SMB mount, LibSmb serving collections in this process, signed in to and used over the wire with
/// LibSmb's test client: shares sharing a port, reads and writes through the VFS, read-only collections and files, a
/// failed read, the stats; and on Windows 11 24H2 the drive letter, through Windows' own client.
/// </summary>
[TestClass]
public class SmbMountTests
{
    private const string User = "user";
    private const string Password = "password";
    private readonly List<IAsyncDisposable> _cleanup = [];

    [TestCleanup]
    public async Task Cleanup()
    {
        foreach (var d in Enumerable.Reverse(_cleanup))
        {
            await d.DisposeAsync();
        }
    }

    private static MemorySource Tree(bool canWrite = true) => new MemorySource(canWrite)
        .AddFile("readme.txt", "hello readme")
        .AddFile("docs/a.txt", "aaa")
        .AddFile("medium.bin", Medium, new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero))
        .AddDirectory("emptydir");

    private static byte[] Medium { get; } = [.. Enumerable.Range(0, 50_000).Select(i => (byte)(i * 31 % 253))];

    private sealed record Collection(string Name) : ICollectionInfo
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    /// <summary>A collection mounted over SMB on a free port with the test login; the mount, its context and the port.</summary>
    private async Task<(IMount Mount, TestMountContext Context, int Port)> MountAsync(IVirtualFileSystem fs, string collection = "work", int? port = null, TestMountContext? shareWith = null, bool guest = false, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        var provider = new SmbMountProvider();
        var settings = (SmbMountSettings)provider.CreateDefaultSettings(new Collection(collection));
        settings.Port = port ?? FreePort();
        settings.Guest = guest;
        settings.User = guest ? null : User;
        settings.Password = guest ? null : Password;
        var mount = provider.CreateMount(settings, new Collection(collection));
        var context = new TestMountContext(collection, "smb", logger: logger, shareWith: shareWith);
        await mount.StartAsync(fs, context, CancellationToken.None);
        _cleanup.Add(mount);
        return (mount, context, settings.Port);
    }

    private static async Task<SingleSourceVfs> VfsAsync(MemorySource source, string collection = "work", bool readOnly = false)
    {
        await source.InitialiseAsync(new TestSourceContext(collection), CancellationToken.None);
        return new SingleSourceVfs(source, collection, readOnly);
    }

    private async Task<(SmbTestClient Client, uint Tree)> ConnectAsync(int port, string share = "work", string? user = User, string? password = Password)
    {
        var client = await SmbTestClient.SignInAsync(new IPEndPoint(IPAddress.Loopback, port), user, password);
        _cleanup.Add(client);
        return (client, await client.TreeConnectAsync(share));
    }

    /// <summary>
    /// The mount serves its collection in this process, signed in to with its login: listed and read over the wire. A second
    /// collection on the port shares the server; a third with another login is refused; a collection unmounted is gone from
    /// the server while the other carries on, and the last one takes the server with it.
    /// </summary>
    [TestMethod]
    public async Task CollectionsOnAPortShareOneServerInThisProcess()
    {
        var (mount, context, port) = await MountAsync(await VfsAsync(Tree()));
        Assert.IsNull(new SmbMountProvider().UnavailableReason, "always there: nothing to unpack or fetch");
        Assert.IsGreaterThanOrEqualTo(2, mount.AccessPaths.Count, string.Join(" | ", mount.AccessPaths.Select(p => p.Value)));
        StringAssert.Contains(mount.AccessPaths[0].Value, "localhost");
        Assert.IsFalse(mount.AccessPaths.Any(p => p.Value.Contains(Password)), "the password never appears in an access path");
        Assert.IsNotNull(mount.OpenAction);
        if (OperatingSystem.IsWindows())
        {
            // no drive letter here, so Open is the device-less net use; it must drop a stale connection first so a
            // changed password reconnects instead of failing with "incorrect password"
            var command = mount.OpenAction as MountOpenAction.Command;
            Assert.IsNotNull(command, mount.OpenAction!.GetType().Name);
            CollectionAssert.AreEqual(new[] { "use", command.ThenOpen, "/delete" }, command.Reset!.ToList());
        }

        var (client, tree) = await ConnectAsync(port);
        CollectionAssert.AreEquivalent(new[] { "readme.txt", "docs", "medium.bin", "emptydir" }, await client.ListAsync(tree, ""));
        CollectionAssert.AreEqual(Medium, await ReadAsync(client, tree, "medium.bin"));
        Assert.IsTrue(client.Dialect is Dialect.Smb302, $"dialect 0x{client.Dialect:X4}");

        var (second, _, _) = await MountAsync(await VfsAsync(new MemorySource().AddFile("b.txt", "b"), "other"), "other", port, context);
        Assert.AreEqual(1, context.SharedCount, "one server for both");
        var (otherClient, otherTree) = await ConnectAsync(port, "other");
        Assert.AreEqual("b", Encoding.UTF8.GetString(await ReadAsync(otherClient, otherTree, "b.txt")));

        var provider = new SmbMountProvider();
        var different = (SmbMountSettings)provider.CreateDefaultSettings(new Collection("third"));
        different.Port = port;
        different.User = "someone-else";
        different.Password = "pw";
        var third = provider.CreateMount(different, new Collection("third"));
        var refused = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => third.StartAsync(new SingleSourceVfs(new MemorySource(), "third"), new TestMountContext("third", "smb", shareWith: context), CancellationToken.None));
        StringAssert.Contains(refused.Message, "same login");

        await second.StopAsync(CancellationToken.None);
        Assert.AreEqual(Status.BadNetworkName, (await client.SendAsync(Command.TreeConnect, TreeConnectBody("other"))).Status, "the unmounted collection is no share now");
        Assert.AreEqual(Status.NetworkNameDeleted, (await otherClient.CreateAsync(otherTree, "b.txt")).Status);
        Assert.AreEqual("hello readme", Encoding.UTF8.GetString(await ReadAsync(client, tree, "readme.txt")), "the other collection carries on");

        await mount.StopAsync(CancellationToken.None);
        using var probe = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(() => probe.ConnectAsync(IPAddress.Loopback, port), "the last mount takes the server with it");
    }

    /// <summary>
    /// Writes go through the VFS: a new file, a folder, a rename, a delete; an OPEN_IF of an existing file opens it rather
    /// than truncating it, and an overwrite truncates.
    /// </summary>
    [TestMethod]
    public async Task WritesGoThroughTheVfs()
    {
        var source = Tree();
        var (_, _, port) = await MountAsync(await VfsAsync(source));
        var (client, tree) = await ConnectAsync(port);

        var created = await client.OpenAsync(tree, "new.txt", write: true, disposition: Disposition.Create);
        (await client.WriteAsync(tree, created, 0, "written"u8.ToArray())).EnsureSuccess();
        (await client.CloseAsync(tree, created)).EnsureSuccess();
        Assert.AreEqual("written", Encoding.UTF8.GetString(source.GetFile("new.txt")!));

        var openIf = await client.OpenAsync(tree, "readme.txt", write: true, disposition: Disposition.OpenIf);
        (await client.WriteAsync(tree, openIf, 0, "HELLO"u8.ToArray())).EnsureSuccess();
        (await client.CloseAsync(tree, openIf)).EnsureSuccess();
        Assert.AreEqual("HELLO readme", Encoding.UTF8.GetString(source.GetFile("readme.txt")!), "OPEN_IF keeps what is there");

        var overwrite = await client.OpenAsync(tree, "docs/a.txt", write: true, disposition: Disposition.OverwriteIf);
        (await client.WriteAsync(tree, overwrite, 0, "b"u8.ToArray())).EnsureSuccess();
        (await client.CloseAsync(tree, overwrite)).EnsureSuccess();
        Assert.AreEqual("b", Encoding.UTF8.GetString(source.GetFile("docs/a.txt")!), "OVERWRITE_IF truncates");

        var folder = SmbTestClient.FileIdOf((await client.CreateAsync(tree, "made", 0x00100081, Disposition.Create, CreateOptions.DirectoryFile)).EnsureSuccess());
        await client.CloseAsync(tree, folder);
        Assert.IsTrue(source.Exists("made"));

        var moving = SmbTestClient.FileIdOf((await client.CreateAsync(tree, "new.txt", Access.Delete | 0x00100080)).EnsureSuccess());
        (await client.RenameAsync(tree, moving, @"made\moved.txt")).EnsureSuccess();
        await client.CloseAsync(tree, moving);
        Assert.AreEqual("written", Encoding.UTF8.GetString(source.GetFile("made/moved.txt")!));

        var deleting = SmbTestClient.FileIdOf((await client.CreateAsync(tree, @"made\moved.txt", Access.Delete | 0x00100080)).EnsureSuccess());
        (await client.DeleteOnCloseAsync(tree, deleting)).EnsureSuccess();
        (await client.CloseAsync(tree, deleting)).EnsureSuccess();
        Assert.IsFalse(source.Exists("made/moved.txt"));
    }

    /// <summary>A read-only collection is a read-only share: read-only access in TREE_CONNECT, writes refused, reads served.</summary>
    [TestMethod]
    public async Task AReadOnlyCollectionIsAReadOnlyShare()
    {
        var source = Tree();
        var (_, _, port) = await MountAsync(await VfsAsync(source, readOnly: true));
        var client = await SmbTestClient.SignInAsync(new IPEndPoint(IPAddress.Loopback, port), User, Password);
        _cleanup.Add(client);
        var tree = await client.SendAsync(Command.TreeConnect, TreeConnectBody("work"));
        Assert.AreEqual(Access.ReadExecute, Wire.U32(tree.Body, 12), "MaximalAccess");
        Assert.AreEqual(Status.MediaWriteProtected, (await client.CreateAsync(tree.TreeId, "readme.txt", Access.FileWriteData, Disposition.OpenIf)).Status);
        Assert.AreEqual(Status.MediaWriteProtected, (await client.CreateAsync(tree.TreeId, "new.txt", 0x00120089, Disposition.OpenIf)).Status);
        Assert.AreEqual("hello readme", Encoding.UTF8.GetString(await ReadAsync(client, tree.TreeId, "readme.txt")));
        Assert.IsFalse(source.Exists("new.txt"));
    }

    /// <summary>
    /// A file read-only itself shows FILE_ATTRIBUTE_READONLY and refuses write opens; a file that is read-only only because
    /// its source cannot write carries no flag (every copy of it would keep one), and its writes are refused when tried.
    /// </summary>
    [TestMethod]
    public async Task ReadOnlyFilesAndReadOnlySources()
    {
        var source = Tree();
        var (_, _, port) = await MountAsync(new ReadOnlyFile(await VfsAsync(source), "readme.txt"));
        var (client, tree) = await ConnectAsync(port);
        var readme = await client.OpenAsync(tree, "readme.txt");
        var basic = await client.QueryInfoAsync(tree, readme, InfoType.File, FileInfoClass.Basic);
        Assert.AreEqual(FileAttribute.ReadOnly, Wire.U32(basic.Body, 8 + 32));
        Assert.AreEqual(Status.AccessDenied, (await client.CreateAsync(tree, "readme.txt", Access.FileWriteData)).Status);

        var locked = Tree(canWrite: false);
        var (_, _, lockedPort) = await MountAsync(await VfsAsync(locked, "locked"), "locked");
        var (lockedClient, lockedTree) = await ConnectAsync(lockedPort, "locked");
        var file = await lockedClient.OpenAsync(lockedTree, "readme.txt");
        basic = await lockedClient.QueryInfoAsync(lockedTree, file, InfoType.File, FileInfoClass.Basic);
        Assert.AreEqual(FileAttribute.Normal, Wire.U32(basic.Body, 8 + 32), "no flag for every copy to keep");
        var write = await lockedClient.CreateAsync(lockedTree, "readme.txt", Access.FileWriteData);
        Assert.IsTrue(Status.IsError(write.Status), $"0x{write.Status:X8}: the write open is refused");
        Assert.AreEqual(Status.MediaWriteProtected, write.Status, "by the read-only source");
    }

    /// <summary>
    /// A read that fails (a download that broke off) fails that request; the client opens the file again and reads afresh,
    /// since an open's read-ahead goes with it.
    /// </summary>
    [TestMethod]
    public async Task AFailedReadIsTriedAgainOnAFreshOpen()
    {
        var flaky = new FirstOpenFailsReads(await VfsAsync(new MemorySource().AddFile("readme.txt", "hello readme")));
        var (_, _, port) = await MountAsync(flaky);
        var (client, tree) = await ConnectAsync(port);
        var first = await client.OpenAsync(tree, "readme.txt");
        Assert.AreEqual(Status.Unsuccessful, (await client.ReadRawAsync(tree, first, 0, 5)).Status);
        await client.CloseAsync(tree, first);
        Assert.AreEqual("hello readme", Encoding.UTF8.GetString(await ReadAsync(client, tree, "readme.txt")));
        Assert.AreEqual(2, flaky.Opens);
    }

    /// <summary>A sequential reader in 64 KiB pieces reaches the source in 1 MiB ones (the read-ahead WinFsp and FUSE have too).</summary>
    [TestMethod]
    public async Task SequentialReadsReachTheSourceInBigPieces()
    {
        var big = new byte[3 << 20];
        new Random(7).NextBytes(big);
        var counting = new CountingReads(await VfsAsync(new MemorySource().AddFile("big.bin", big)));
        var (_, _, port) = await MountAsync(counting);
        var (client, tree) = await ConnectAsync(port);
        CollectionAssert.AreEqual(big, await ReadAsync(client, tree, "big.bin"));
        Assert.IsLessThanOrEqualTo(6, counting.Reads, $"{counting.Reads} reads of the source for 48 SMB READs");
    }

    /// <summary>Every call into the VFS is a connection in the stats while it runs, and none is left counted after.</summary>
    [TestMethod]
    public async Task CallsAreCountedAsConnections()
    {
        var (_, context, port) = await MountAsync(await VfsAsync(Tree()));
        var (client, tree) = await ConnectAsync(port);
        await client.ListAsync(tree, "");
        await ReadAsync(client, tree, "medium.bin");
        Assert.AreEqual(0, context.ActiveConnections);
    }

    /// <summary>A port another program holds: the mount fails saying so.</summary>
    [TestMethod]
    public async Task APortInUseIsSaid()
    {
        using var holder = new TcpListener(IPAddress.Loopback, 0);
        holder.Start();
        var port = ((IPEndPoint)holder.LocalEndpoint).Port;
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => MountAsync(new SingleSourceVfs(new MemorySource(), "work"), port: port));
        StringAssert.Contains(ex.Message, $"cannot listen on 127.0.0.1:{port}");
    }

    [TestMethod]
    public void SettingsValidationAndCommands()
    {
        var provider = new SmbMountProvider();
        Assert.IsTrue(provider.Validate(new SmbMountSettings()).Any(m => m.IsError && m.Property == nameof(SmbMountSettings.Password)), "no password yet");
        Assert.AreEqual(0, provider.Validate(new SmbMountSettings { Password = "pw" }).Count(m => m.IsError));
        Assert.AreEqual(0, provider.Validate(new SmbMountSettings { Guest = true, User = null }).Count(m => m.IsError), "guest needs no login");
        Assert.IsTrue(provider.Validate(new SmbMountSettings { Guest = true, BindAddress = "0.0.0.0" }).Any(m => !m.IsError), "guest on the LAN warns");
        Assert.IsTrue(provider.Validate(new SmbMountSettings { Password = "pw", Port = 445 }).Any(m => !m.IsError), "445 warns");

        var user = new SmbCredentialsView("alice", "pw", false);
        CollectionAssert.AreEqual(new[] { "use", @"\\localhost\work", "/TCPPORT:1445", "/USER:alice", "pw" }, SmbMountProvider.WindowsConnectArguments(@"\\localhost\work", 1445, user).ToList());
        CollectionAssert.AreEqual(new[] { "use", @"\\localhost\work", "/TCPPORT:1445" }, SmbMountProvider.WindowsConnectArguments(@"\\localhost\work", 1445, new SmbCredentialsView(null, null, true)).ToList());
        CollectionAssert.AreEqual(new[] { "use", "Y:", @"\\localhost\work", "/TCPPORT:1445", "/USER:alice", "pw" }, SmbMountProvider.WindowsConnectArguments(@"\\localhost\work", 1445, user, "Y").ToList());
        Assert.AreEqual("sudo mount -t cifs //nas/work /mnt/work -o port=1445,vers=3.0,user=alice", SmbMountProvider.LinuxMountCommand("nas", 1445, "work", user));
        Assert.AreEqual("smb://alice@nas:1445/work", SmbMountProvider.MacUrl("nas", 1445, "work", user));

        if (OperatingSystem.IsWindows())
        {
            Assert.IsTrue(provider.Validate(new SmbMountSettings { Password = "pw", DriveLetter = "1" }).Any(m => m.IsError && m.Property == nameof(SmbMountSettings.DriveLetter)), "a bad letter is refused");
            Assert.AreEqual(0, provider.Validate(new SmbMountSettings { Password = "pw", DriveLetter = "y:" }).Count(m => m.IsError));
            Assert.IsNull(WindowsDriveMapping.CurrentTarget("C:"), "a local disk is not a network connection");
        }
        else
        {
            Assert.AreEqual(0, provider.Validate(new SmbMountSettings { Password = "pw", DriveLetter = "1" }).Count(m => m.IsError), "the letter is a Windows setting; elsewhere it is ignored");
        }
    }

    /// <summary>
    /// Spec 8.2 with the opt-in letter, through Windows' own SMB client: net use maps it to the server, the share reads and
    /// writes through it, and the stop removes it (Windows 11 24H2's /TCPPORT).
    /// </summary>
    [TestMethod]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ADriveLetterIsMappedWhileTheMountRunsOnWindows()
    {
        if (!OperatingSystem.IsWindows() || Environment.OSVersion.Version.Build < 26100)
        {
            Assert.Inconclusive("net use /TCPPORT needs Windows 11 24H2");
            return;
        }

        var letter = FreeLetter();
        if (letter is null)
        {
            Assert.Inconclusive("no free drive letter");
            return;
        }

        var source = Tree();
        var vfs = await VfsAsync(source);

        // Windows holds on to a server for a few seconds to a minute or more after a letter of it goes, once a file was
        // deleted through it, and refuses a mapping of it meanwhile: run again soon after itself, this test failed (N39).
        // The mount waits that out itself now, its letter tried again until it is had
        var (mount, context) = await LetteredAsync(vfs, letter);
        Assert.IsTrue(await HasItsLetterAsync(mount, context, letter), Told(context));
        Assert.IsTrue(mount.AccessPaths.Any(p => p.Value == letter + @":\"), string.Join(" | ", mount.AccessPaths.Select(p => p.Value)));
        Assert.IsInstanceOfType<MountOpenAction.FileManager>(mount.OpenAction);
        Assert.AreEqual(letter + @":\", ((MountOpenAction.FileManager)mount.OpenAction!).Path);

        var root = letter + @":\";
        Assert.AreEqual("hello readme", File.ReadAllText(Path.Combine(root, "readme.txt")), "the share is readable through the letter");
        CollectionAssert.AreEqual(Medium, File.ReadAllBytes(Path.Combine(root, "medium.bin")));
        CollectionAssert.AreEquivalent(new[] { "readme.txt", "docs", "medium.bin", "emptydir" }, Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).ToList());
        File.WriteAllText(Path.Combine(root, "from-windows.txt"), "written by Windows");
        Assert.AreEqual("written by Windows", Encoding.UTF8.GetString(source.GetFile("from-windows.txt")!));
        File.Move(Path.Combine(root, "from-windows.txt"), Path.Combine(root, "docs", "moved.txt"));
        Directory.CreateDirectory(Path.Combine(root, "made"));
        File.Delete(Path.Combine(root, "docs", "moved.txt"));
        Assert.IsFalse(source.Exists("docs/moved.txt"));
        Assert.IsTrue(source.Exists("made"));

        // An open that cuts the file to nothing does. Windows makes TRUNCATE_EXISTING of an open and an allocation size
        // of zero, and an allocation size below a file's length cuts the file; the server took the size for a hint and
        // did nothing, so a shorter text written over a longer one kept the longer one's end (found by a probe for the
        // review of 21-Nov-2026, P3)
        var cut = Path.Combine(root, "docs", "a.txt");
        File.WriteAllText(cut, "second, and longer");
        using (var stream = new FileStream(cut, FileMode.Truncate, FileAccess.Write, FileShare.Read))
        {
            stream.Write("third"u8);
        }

        Assert.AreEqual("third", Encoding.UTF8.GetString(source.GetFile("docs/a.txt")!), "TRUNCATE_EXISTING cuts the file");
        Assert.AreEqual("third", File.ReadAllText(cut));

        // and room asked for beyond a file's length is not its length
        using (var stream = new FileStream(Path.Combine(root, "docs", "roomy.bin"), new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, PreallocationSize = 1 << 20 }))
        {
            stream.Write("five!"u8);
        }

        Assert.AreEqual(5, source.GetFile("docs/roomy.bin")!.Length);

        await mount.StopAsync(CancellationToken.None);
        Assert.IsNull(WindowsDriveMapping.CurrentTarget(letter + ":"), "the letter is gone once the mount stops");
    }

    /// <summary>
    /// A letter Windows refuses as the mount starts is tried again until it is had. Once a file has been deleted through a
    /// letter, Windows refuses a mapping of that server for a few seconds to a minute or more after the letter goes, as a
    /// restart or a settings edit brings, and such a mount stayed on the UNC path until it was started again (29-Nov-2026).
    /// Windows does so only now and then (a probe: five deletes in five, here one test run in three), so the refusals are a
    /// stand-in's, in Windows' words, and the letter is then mapped by net use itself. Meanwhile the tile says what Windows
    /// said and that the letter is tried again. A stop during a try waits for it and removes what it mapped; a letter taken
    /// by something else as it waits is not tried again.
    /// </summary>
    [TestMethod]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ALetterWindowsRefusesIsTriedAgainUntilItIsHad()
    {
        if (!OperatingSystem.IsWindows() || Environment.OSVersion.Version.Build < 26100)
        {
            Assert.Inconclusive("net use /TCPPORT needs Windows 11 24H2");
            return;
        }

        var letter = FreeLetter();
        if (letter is null)
        {
            Assert.Inconclusive("no free drive letter");
            return;
        }

        var vfs = await VfsAsync(Tree());
        var root = letter + @":\";
        var refused = $"Mapping {letter}: failed: Multiple connections to a server or shared resource by the same user, using more than one user name, are not allowed. Disconnect all previous connections to the server or shared resource and try again.";
        var refusal = Task.FromResult(new WindowsDriveMapping.Outcome(false, refused, MayPass: true));

        // refused at the start and at the first try, then had: the tile says so meanwhile, and Open connects the UNC path
        var tries = 0;
        var (mount, context) = await LetteredAsync(vfs, letter, (l, unc, arguments, guest, logger, ct) => Interlocked.Increment(ref tries) <= 2 ? refusal : WindowsDriveMapping.MapAsync(l, unc, arguments, guest, logger, ct));
        CollectionAssert.AreEqual(new[] { (ComponentHealth.Degraded, (string?)$"{refused} The UNC path still works, and the letter is tried again in 2 s.") }, Said(context));
        Assert.IsFalse(mount.AccessPaths.Any(p => p.Label == "Drive"));
        Assert.IsInstanceOfType<MountOpenAction.Command>(mount.OpenAction);
        Assert.IsTrue(await HasItsLetterAsync(mount, context, letter), Told(context));
        Assert.IsGreaterThanOrEqualTo(3, Volatile.Read(ref tries));
        Assert.AreEqual(ComponentHealth.Ready, Said(context)[^1].Health, "the tile well again");
        Assert.AreEqual(root, ((MountOpenAction.FileManager)mount.OpenAction!).Path, "Open opens the letter");
        Assert.AreEqual("hello readme", File.ReadAllText(Path.Combine(root, "readme.txt")));
        await mount.StopAsync(CancellationToken.None);
        Assert.IsNull(WindowsDriveMapping.CurrentTarget(letter + ":"), "the letter a try had is removed with the mount");

        // a stop during a try waits for it, and removes what it mapped
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        WindowsDriveMapping.Outcome? mapped = null;
        var calls = 0;
        var (stopped, _) = await LetteredAsync(vfs, letter, async (l, unc, arguments, guest, logger, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return await refusal;
            }

            entered.TrySetResult();
            await release.Task;
            return mapped = await WindowsDriveMapping.MapAsync(l, unc, arguments, guest, logger, ct);
        });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var stopping = stopped.StopAsync(CancellationToken.None);
        await Task.Delay(500);
        Assert.IsFalse(stopping.IsCompleted, "the stop waits for the try under way");
        release.SetResult();
        await stopping;
        Assert.IsTrue(mapped?.Success, mapped?.Message);
        Assert.IsNull(WindowsDriveMapping.CurrentTarget(letter + ":"), "what the try mapped is removed with the mount");

        // a letter taken by something else as it waits is said, and not tried again
        var takenTries = 0;
        var taken = $"{letter}: is already mapped to \\\\elsewhere\\share; choose another letter or disconnect it.";
        var (waits, waitsContext) = await LetteredAsync(vfs, letter, (_, _, _, _, _, _) => Interlocked.Increment(ref takenTries) == 1 ? refusal : Task.FromResult(new WindowsDriveMapping.Outcome(false, taken)));
        await Task.Delay(4 * LetterRetry);
        Assert.AreEqual(2, Volatile.Read(ref takenTries), "not tried again");
        Assert.AreEqual((ComponentHealth.Degraded, (string?)taken), Said(waitsContext)[^1]);
        await waits.StopAsync(CancellationToken.None);
    }

    // the drive letters a test may take: R is the rigs' never to use
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? FreeLetter() => "ZYXWVUTSQPONMLKJIHGFED".Select(c => c.ToString()).FirstOrDefault(l => !Directory.Exists(l + @":\") && WindowsDriveMapping.CurrentTarget(l + ":") is null);

    private static readonly TimeSpan LetterRetry = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The collection mounted over SMB with a drive letter on a free port, its letter tried again every two seconds while it
    /// is refused: by Windows, or by <paramref name="mapping"/> in place of net use.
    /// </summary>
    private async Task<(SmbMount Mount, TestMountContext Context)> LetteredAsync(IVirtualFileSystem fs, string letter, SmbMount.LetterMapping? mapping = null)
    {
        var settings = new SmbMountSettings { User = User, Password = Password, DriveLetter = letter, Port = FreePort() };
        var mount = mapping is null
            ? new SmbMount(settings, new Collection("work")) { LetterRetryDelay = _ => LetterRetry }
            : new SmbMount(settings, new Collection("work")) { LetterRetryDelay = _ => LetterRetry, MapLetter = mapping };
        var context = new TestMountContext("work", "smb");
        _cleanup.Add(mount);
        await mount.StartAsync(fs, context, CancellationToken.None);
        return (mount, context);
    }

    /// <summary>What a mount has said of its health so far: its letter's tries say it from a task of their own.</summary>
    private static (ComponentHealth Health, string? Detail)[] Said(TestMountContext context)
    {
        lock (context.HealthReports)
        {
            return [.. context.HealthReports];
        }
    }

    private static string Told(TestMountContext context) => string.Join(" | ", Said(context).Select(h => $"{h.Health}: {h.Detail}"));

    /// <summary>Whether the mount has its letter, and says it is well, within the three minutes Windows is given to let go of one before.</summary>
    private static async Task<bool> HasItsLetterAsync(IMount mount, TestMountContext context, string letter)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (!mount.AccessPaths.Any(p => p.Value == letter + @":\") || Said(context) is [.., (not ComponentHealth.Ready, _)])
        {
            if (waited.Elapsed > TimeSpan.FromMinutes(3))
            {
                return false;
            }

            await Task.Delay(250);
        }

        if (Said(context).Length > 0)
        {
            Console.WriteLine($"[test] {letter}: had after {waited.Elapsed.TotalSeconds:N0} s of waiting, {Said(context).Count(h => h.Health == ComponentHealth.Degraded)} refusals: {Told(context)}");
        }

        return true;
    }

    /// <summary>A guest share gets no letter where Windows blocks guest logons, and anyfs says so at once (net use would take twenty seconds to).</summary>
    [TestMethod]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task AGuestShareGetsNoLetterWhereWindowsBlocksGuestLogons()
    {
        if (!OperatingSystem.IsWindows() || WindowsDriveMapping.GuestLogonsAllowed())
        {
            Assert.Inconclusive("Windows with guest logons blocked only");
            return;
        }

        var outcome = await WindowsDriveMapping.MapAsync("Q", @"\\localhost\nothing", ["use", "Q:", @"\\localhost\nothing", "/TCPPORT:1"], guest: true, NullLogger.Instance, CancellationToken.None);
        Assert.IsFalse(outcome.Success);
        Assert.IsFalse(outcome.MayPass, "a policy is not tried again: it waits for the person");
        StringAssert.Contains(outcome.Message, "guest");
        StringAssert.Contains(outcome.Message, "user name and password");
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static byte[] TreeConnectBody(string share)
    {
        var path = Encoding.Unicode.GetBytes(@"\\localhost\" + share);
        var body = new byte[8 + path.Length];
        Wire.Put16(body, 0, 9);
        Wire.Put16(body, 4, Smb2.HeaderSize + 8);
        Wire.Put16(body, 6, (ushort)path.Length);
        path.CopyTo(body, 8);
        return body;
    }

    private static async Task<byte[]> ReadAsync(SmbTestClient client, uint tree, string name)
    {
        var fileId = await client.OpenAsync(tree, name);
        var data = new List<byte>();
        while (true)
        {
            var piece = await client.ReadAsync(tree, fileId, data.Count, 65536);
            if (piece.Length == 0)
            {
                break;
            }

            data.AddRange(piece);
        }

        (await client.CloseAsync(tree, fileId)).EnsureSuccess();
        return [.. data];
    }

    /// <summary>
    /// A source that does not answer is an unreachable host over SMB (STATUS_HOST_UNREACHABLE): "The network location cannot
    /// be reached" on Windows, "Host is down" on Linux, "No route to host" on a Mac. It was STATUS_UNSUCCESSFUL, which
    /// Windows calls "A device attached to the system is not functioning" and a Mac "Invalid argument"; and a folder it
    /// could not list was shown empty, which a person takes for a folder whose files are gone and a tool mirroring the
    /// share for one to empty (the review of 21-Nov-2026, C6). A folder that cannot be listed for another reason is still
    /// shown empty, as the Windows shell's copy needs, and the share carries on.
    /// </summary>
    [TestMethod]
    public async Task ASourceThatDoesNotAnswerIsAnUnreachableHost()
    {
        const uint HostUnreachable = 0xC000023D;
        var source = new MemorySource()
            .AddFile("readme.txt", "hello readme")
            .AddFile("medium.bin", Medium)
            .AddFile("docs/a.txt", "aaa")
            .AddFile("locked/b.txt", "bbb");
        var unanswered = VfsException.Unavailable("the source did not answer");
        var faulty = new Faulty(await VfsAsync(source), (op, path, _) => (op, path) switch
        {
            ("open", "readme.txt") or ("read", "medium.bin") or ("list", "docs") or ("stat", "docs/gone.txt") => unanswered,
            ("list", "locked") => VfsException.AccessDenied("locked"),
            _ => null,
        });
        var (_, _, port) = await MountAsync(faulty);
        var (client, tree) = await ConnectAsync(port);

        Assert.AreEqual(HostUnreachable, (await client.CreateAsync(tree, "readme.txt")).Status, "an open");
        var medium = await client.OpenAsync(tree, "medium.bin");
        Assert.AreEqual(HostUnreachable, (await client.ReadRawAsync(tree, medium, 0, 4096)).Status, "a read");
        (await client.CloseAsync(tree, medium)).EnsureSuccess();

        var docs = await client.OpenAsync(tree, "docs", options: CreateOptions.DirectoryFile);
        Assert.AreEqual(HostUnreachable, (await client.SendAsync(Command.QueryDirectory, SmbTestClient.QueryDirectoryBody(docs, "gone.txt", flags: QueryDirectoryFlags.RestartScans), tree)).Status, "a lookup by name, not a file that isn't there");
        Assert.AreEqual(HostUnreachable, (await client.SendAsync(Command.QueryDirectory, SmbTestClient.QueryDirectoryBody(docs, flags: QueryDirectoryFlags.RestartScans), tree)).Status, "a listing, not an empty folder");
        (await client.CloseAsync(tree, docs)).EnsureSuccess();

        CollectionAssert.AreEqual(Array.Empty<string>(), await client.ListAsync(tree, "locked"), "a folder refused for another reason is shown empty, as before");
        Assert.AreEqual("aaa", Encoding.UTF8.GetString(await ReadAsync(client, tree, "docs/a.txt")), "the share carries on");
    }

    /// <summary>
    /// A file deleted as it closes (SMB's delete-on-close, which is how Explorer drops the part of a copy it cancels) is
    /// given up, not kept first: its close kept what was written, which on a source that uploads at the close uploaded
    /// the part and then deleted it. And the delete follows whatever the close does: a close that failed skipped it, so
    /// with a source that keeps a failed upload to try again the cancelled copy landed later (the review's second pass,
    /// 22-Nov-2026, N5 and N12).
    /// </summary>
    [TestMethod]
    public async Task AFileDeletedAsItClosesIsGivenUpAndStillDeletedWhenItsCloseFails()
    {
        var source = Tree();
        var told = new ClosesTold(await VfsAsync(source));
        var (_, _, port) = await MountAsync(new CloseFails(told, "refused.bin"));
        var (client, tree) = await ConnectAsync(port);

        foreach (var name in new[] { "part.bin", "refused.bin" })
        {
            var id = SmbTestClient.FileIdOf((await client.CreateAsync(tree, name, Access.Delete | Access.FileWriteData | 0x00100080, Disposition.Create)).EnsureSuccess());
            (await client.WriteAsync(tree, id, 0, new byte[1000])).EnsureSuccess();
            (await client.DeleteOnCloseAsync(tree, id)).EnsureSuccess();
            Assert.AreEqual(Status.Success, (await client.CloseAsync(tree, id)).Status, name);
            CollectionAssert.AreEqual(new[] { "given up" }, told.Of(name), $"{name}: {string.Join(", ", told.Of(name))}");
            Assert.IsNull(source.GetFile(name), $"{name} is deleted");
        }

        // a file closed in the ordinary way is kept as before, and one whose close fails says so
        var kept = await client.OpenAsync(tree, "kept.bin", write: true, disposition: Disposition.Create);
        (await client.WriteAsync(tree, kept, 0, new byte[1000])).EnsureSuccess();
        (await client.CloseAsync(tree, kept)).EnsureSuccess();
        CollectionAssert.AreEqual(new[] { "closed" }, told.Of("kept.bin"));
        Assert.AreEqual(1000, source.GetFile("kept.bin")!.Length);
    }

    /// <summary>
    /// A file still being written when its connection goes is given up: the client went (a cable, a sleep, a crash)
    /// part way through, and what had arrived is not the file. It was closed like any other, which keeps it: half a file
    /// on a source that uploads at the close. A file only read, or closed by its client before the connection went, is
    /// closed as before.
    /// </summary>
    [TestMethod]
    public async Task AFileStillBeingWrittenWhenItsConnectionGoesIsGivenUp()
    {
        var source = Tree();
        var told = new ClosesTold(await VfsAsync(source));
        var (_, _, port) = await MountAsync(told);
        var (client, tree) = await ConnectAsync(port);

        var whole = await client.OpenAsync(tree, "whole.bin", write: true, disposition: Disposition.Create);
        (await client.WriteAsync(tree, whole, 0, new byte[1000])).EnsureSuccess();
        (await client.CloseAsync(tree, whole)).EnsureSuccess();
        var half = await client.OpenAsync(tree, "half.bin", write: true, disposition: Disposition.Create);
        (await client.WriteAsync(tree, half, 0, new byte[1000])).EnsureSuccess();
        await client.OpenAsync(tree, "readme.txt");

        await client.DisposeAsync();   // the connection goes with two files open

        var watch = System.Diagnostics.Stopwatch.StartNew();
        while ((told.Of("half.bin").Length == 0 || told.Of("readme.txt").Length == 0) && watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(20);
        }

        CollectionAssert.AreEqual(new[] { "given up" }, told.Of("half.bin"), string.Join(", ", told.Of("half.bin")));
        CollectionAssert.AreEqual(new[] { "closed" }, told.Of("readme.txt"), "only read: closed");
        CollectionAssert.AreEqual(new[] { "closed" }, told.Of("whole.bin"), "closed by its client before: kept");
    }

    /// <summary>
    /// A file written over SMB whose close fails (its upload refused) is a warning in the log. The client is answered so,
    /// but Windows tells a program its close went well whatever the answer, so the log is where it shows; it said so at
    /// Debug, which the log leaves out (the review of 21-Nov-2026). A file only read whose close fails is no warning.
    /// </summary>
    [TestMethod]
    public async Task AFileWrittenOverSmbWhoseCloseFailsIsAWarningInTheLog()
    {
        var log = new RecordedLog();
        var (_, _, port) = await MountAsync(new CloseFails(new CloseFails(await VfsAsync(Tree()), "refused.bin"), "readme.txt"), logger: log);
        var (client, tree) = await ConnectAsync(port);

        var written = await client.OpenAsync(tree, "refused.bin", write: true, disposition: Disposition.Create);
        (await client.WriteAsync(tree, written, 0, new byte[1000])).EnsureSuccess();
        Assert.AreNotEqual(Status.Success, (await client.CloseAsync(tree, written)).Status, "the client is answered that it failed");
        var read = await client.OpenAsync(tree, "readme.txt");
        Assert.AreNotEqual(Status.Success, (await client.CloseAsync(tree, read)).Status);

        Assert.AreEqual(1, log.At(Microsoft.Extensions.Logging.LogLevel.Warning, "refused.bin").Length, string.Join(" | ", log.Lines.Select(l => $"{l.Level} {l.Message}")));
        Assert.AreEqual(0, log.At(Microsoft.Extensions.Logging.LogLevel.Warning, "readme.txt").Length, "only read: no warning");
    }

    /// <summary>A collection where one file cannot be closed, as on a source whose upload at the close the server refuses.</summary>
    private sealed class CloseFails(IVirtualFileSystem inner, string name) : Passthrough(inner)
    {
        public override async Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct)
        {
            var file = await Inner.OpenAsync(path, mode, ct);
            return path.EndsWith(name, StringComparison.OrdinalIgnoreCase) ? new Failing(file) : file;
        }

        private sealed class Failing(IVfsFile file) : IVfsFile
        {
            public long Length => file.Length;

            public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct) => file.ReadAsync(offset, buffer, ct);

            public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken ct) => file.WriteAsync(offset, data, ct);

            public ValueTask SetLengthAsync(long length, CancellationToken ct) => file.SetLengthAsync(length, ct);

            public ValueTask FlushAsync(CancellationToken ct) => file.FlushAsync(ct);

            public async ValueTask AbandonAsync()
            {
                await file.AbandonAsync();
                throw new VfsException(VfsError.Unavailable, "the server did not answer");
            }

            public async ValueTask DisposeAsync()
            {
                await file.DisposeAsync();
                throw new VfsException(VfsError.Unavailable, "the server did not take the upload; it is kept and tried again");
            }
        }
    }

    /// <summary>A collection passed through, changed by the subclass where it says.</summary>
    private abstract class Passthrough(IVirtualFileSystem inner) : IVirtualFileSystem
    {
        protected IVirtualFileSystem Inner => inner;

        public string CollectionName => inner.CollectionName;

        public bool ReadOnly => inner.ReadOnly;

        public bool CanWrite(string path) => inner.CanWrite(path);

        public virtual Task<VfsEntry?> StatAsync(string path, CancellationToken ct) => inner.StatAsync(path, ct);

        public virtual IAsyncEnumerable<VfsEntry> ListAsync(string path, CancellationToken ct) => inner.ListAsync(path, ct);

        public virtual Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct) => inner.OpenAsync(path, mode, ct);

        public Task CreateDirectoryAsync(string path, CancellationToken ct) => inner.CreateDirectoryAsync(path, ct);

        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);

        public Task RenameAsync(string fromPath, string toPath, bool replace, CancellationToken ct) => inner.RenameAsync(fromPath, toPath, replace, ct);

        public Task SetTimesAsync(string path, DateTimeOffset? created, DateTimeOffset? modified, CancellationToken ct) => inner.SetTimesAsync(path, created, modified, ct);

        public Task<VfsSpace?> GetSpaceAsync(string path, CancellationToken ct) => inner.GetSpaceAsync(path, ct);
    }

    /// <summary>A collection where one file is read-only itself.</summary>
    private sealed class ReadOnlyFile(IVirtualFileSystem inner, string path) : Passthrough(inner)
    {
        public override async Task<VfsEntry?> StatAsync(string p, CancellationToken ct) => Mark(p, await Inner.StatAsync(p, ct));

        public override async IAsyncEnumerable<VfsEntry> ListAsync(string p, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var entry in Inner.ListAsync(p, ct))
            {
                yield return Mark(VfsPath.Join(p, entry.Name), entry)!;
            }
        }

        private VfsEntry? Mark(string p, VfsEntry? entry) => entry is not null && p == path ? entry with { Attributes = entry.Attributes | VfsAttributes.ReadOnly } : entry;
    }

    /// <summary>A collection whose first opened file fails every read, as a source whose download broke off would; later opens are fine.</summary>
    private sealed class FirstOpenFailsReads(IVirtualFileSystem inner) : Passthrough(inner)
    {
        private int _opens;

        public int Opens => _opens;

        public override async Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct)
        {
            var file = await Inner.OpenAsync(path, mode, ct);
            return Interlocked.Increment(ref _opens) == 1 ? new Broken(file) : file;
        }

        private sealed class Broken(IVfsFile file) : IVfsFile
        {
            public long Length => file.Length;

            public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct) => throw new IOException("the download broke off");

            public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken ct) => file.WriteAsync(offset, data, ct);

            public ValueTask SetLengthAsync(long length, CancellationToken ct) => file.SetLengthAsync(length, ct);

            public ValueTask FlushAsync(CancellationToken ct) => file.FlushAsync(ct);

            public ValueTask DisposeAsync() => file.DisposeAsync();
        }
    }

    /// <summary>A collection that counts the reads its files are asked for.</summary>
    private sealed class CountingReads(IVirtualFileSystem inner) : Passthrough(inner)
    {
        private int _reads;

        public int Reads => _reads;

        public override async Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct) => new Counted(await Inner.OpenAsync(path, mode, ct), this);

        private sealed class Counted(IVfsFile file, CountingReads owner) : IVfsFile
        {
            public long Length => file.Length;

            public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
            {
                Interlocked.Increment(ref owner._reads);
                return file.ReadAsync(offset, buffer, ct);
            }

            public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken ct) => file.WriteAsync(offset, data, ct);

            public ValueTask SetLengthAsync(long length, CancellationToken ct) => file.SetLengthAsync(length, ct);

            public ValueTask FlushAsync(CancellationToken ct) => file.FlushAsync(ct);

            public ValueTask DisposeAsync() => file.DisposeAsync();
        }
    }
}
