using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnyFS.Core.Settings;
using AnyFS.Core.Status;

namespace AnyFS.TestLab;

/// <summary>Which protocol a row reaches a collection through; one mount of each kind the host's OS has sits on every collection.</summary>
public enum MountKind
{
    WinFsp,
    Fuse,
    Smb,
    WebDav,
    Ftp,
    Http,
}

/// <summary>A source as the host serves it: its collection names and where the fixture tree sits inside them.</summary>
public sealed record SourceSpec(string Name, string Type, string TreePrefix, JsonObject Settings)
{
    /// <summary>The writable collection and its read-only twin.</summary>
    public string Collection => Name;

    public string ReadOnlyCollection => Name + "-ro";
}

/// <summary>
/// anyfs on one host machine of the lab (spec 16.2): the binaries copied out of the shared publish folder (or
/// over SCP for the Mac), then either AnyFS.E2E's settings (<see cref="Deploy"/>: the fixture generated there and on the
/// upstream, a collection per source plus a read-only twin, an upstream-outage collection and a prompt-needing one, every
/// mount provider the OS has on each) or LibSmb.E2E's (<see cref="DeploySmbShares"/>: the SMB conditions' shares
/// alone), and <c>anyfs serve</c> started and watched through state/status.json.
/// </summary>
public sealed class AnyFsHost : IDisposable
{
    public const int HttpPort = 11001;
    public const int WebDavPort = 11000;
    public const int FtpPort = 2121;
    public const int SmbPort = 1445;
    public const string SmbUser = "user";
    public const string SmbPassword = "anyfs-smb";

    /// <summary>The port of the SMB conditions' guest server (smbguest): one server has one login, so guests get their own.</summary>
    public const int SmbGuestPort = 1446;

    private readonly List<string> _started = [];

    /// <param name="sharePoint">The upstream servers' sources: AnyFS.E2E's SharePointFixture.TryPrepare, one per farm that is up, and its GitLabFixture's.</param>
    public AnyFsHost(Machine host, Machine upstream, IReadOnlyList<SourceSpec>? sharePoint = null)
    {
        Host = host;
        Upstream = upstream;
        Sources = DefineSources(sharePoint ?? []);
    }

    public Machine Host { get; }

    public Machine Upstream { get; }

    public IReadOnlyList<SourceSpec> Sources { get; }

    /// <summary>
    /// The SMB conditions' collections (LibSmb.E2E), each with an SMB mount only. smbslow is smbdata's folder with the lab's
    /// slow source (tests/fixtures/SlowPlugin) in its <see cref="HeldFolder"/>, so a client reads a slow file and works in
    /// the folder over the same mount, the same connection.
    /// </summary>
    public static readonly IReadOnlyList<string> SmbCollections = ["smbdata", "smbsecond", "smbro", "smbguest", "smbslow"];

    /// <summary>Where a collection shows the lab's slow source: slow.bin (each read waits <see cref="HeldDelaySeconds"/>), quick.bin, quick/.</summary>
    public const string HeldFolder = "held";

    /// <summary>
    /// How long a slow call of the slow source waits on the source: every read of slow.bin and of slow/'s files, every
    /// listing of one of slowdirs/'s folders, every lookup of one of slowstat/'s files, every open of one of slowopen/'s.
    /// </summary>
    public const int HeldDelaySeconds = 10;

    /// <summary>
    /// How long every read of one of the slow source's long/ files waits: longer than a client waits for a server that
    /// says nothing (Windows gives a silent server a minute), so it comes back only to a client the server kept waiting.
    /// </summary>
    public const int HeldLongDelaySeconds = 90;

    /// <summary>The size of the slow source's slow.bin, small enough that every client reads it in one request.</summary>
    public const int HeldSlowKiB = 4;

    /// <summary>AnyFS.E2E's collection of the slow source alone, with an SMB mount.</summary>
    public const string HeldCollection = "held";

    /// <summary>The slow source's quick.bin's size, and how many files its quick/ holds (tests/fixtures/SlowPlugin).</summary>
    public const int HeldQuickBytes = 16 << 10;

    public const int HeldQuickFiles = 5;

    /// <summary>How many slow files the slow source's slow/ holds (s00000.bin on), each read once so no client answers it from its cache.</summary>
    public const int HeldSlowFiles = 2000;

    /// <summary>One of slow/'s files, picked at random: one this client has not read, as far as any run of the tests goes.</summary>
    public static string HeldFreshSlowFile() => $"s{Random.Shared.Next(HeldSlowFiles):D5}.bin";

    /// <summary>
    /// The slow source's other slow things, each picked at random like <see cref="HeldFreshSlowFile"/>, as paths from its
    /// root: a file of long/ (g00000.bin on, 200), a folder of slowdirs/ (d00000 on, 200, each holding
    /// <see cref="HeldQuickFiles"/> small files), a file of slowstat/ (t00000.bin on, 500) and one of slowopen/
    /// (o00000.bin on, 500).
    /// </summary>
    public static string HeldFreshLongFile() => $"long/g{Random.Shared.Next(200):D5}.bin";

    public static string HeldFreshSlowFolder() => $"slowdirs/d{Random.Shared.Next(200):D5}";

    public static string HeldFreshSlowToFindFile() => $"slowstat/t{Random.Shared.Next(500):D5}.bin";

    public static string HeldFreshSlowToOpenFile() => $"slowopen/o{Random.Shared.Next(500):D5}.bin";

    /// <summary>A file of the slow source as the client must read it: every byte its offset's, as SlowPlugin.ByteAt has it.</summary>
    public static string HeldSha256(int length)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Enumerable.Range(0, length).Select(i => (byte)(((long)i * 31) ^ ((long)i >> 9))).ToArray()));

    /// <summary>Collections with every mount: the sources' and their read-only twins.</summary>
    public IEnumerable<(string Collection, SourceSpec Source, bool ReadOnly)> FullCollections
        => Sources.SelectMany(s => new[] { (s.Collection, s, false), (s.ReadOnlyCollection, s, true) });

    public IReadOnlyList<MountKind> Mounts => Host.Info.Os switch
    {
        "windows" => [MountKind.WinFsp, MountKind.Smb, MountKind.WebDav, MountKind.Ftp, MountKind.Http],
        "linux" => [MountKind.Fuse, MountKind.Smb, MountKind.WebDav, MountKind.Ftp, MountKind.Http],
        _ => [MountKind.Smb, MountKind.WebDav, MountKind.Ftp, MountKind.Http],
    };

    // where things live on the host
    public string LabDir => Host.Info.Os switch
    {
        "windows" => @"C:\anyfs-lab\anyfs",
        "macos" => $"/Users/{Host.Info.User}/anyfs-lab/anyfs",
        _ => $"/home/{Host.Info.User}/anyfs-lab/anyfs",
    };

    public string Exe => Host.IsWindows ? LabDir + @"\anyfs.exe" : LabDir + "/anyfs";

    public string SettingsDir => Join("settings");

    public string StatusFile => Join("state", "status.json");

    public string LogFile => Join("anyfs.log");

    public string FixtureDir => Host.IsWindows ? @"C:\anyfs-lab\fixture" : Parent(LabDir) + "/fixture";

    public string OutageDir => Host.IsWindows ? @"C:\anyfs-lab\outage" : Parent(LabDir) + "/outage";

    /// <summary>
    /// The SMB conditions' folder (LibSmb.E2E), empty at each deployment: mirrored as the collections smbdata (writable),
    /// smbro (read-only) and smbguest (to guests, on <see cref="SmbGuestPort"/>).
    /// </summary>
    public string SmbDataDir => Host.IsWindows ? @"C:\anyfs-lab\smbdata" : Parent(LabDir) + "/smbdata";

    /// <summary>The folder of smbsecond, a second share of the same server, for the isolation condition.</summary>
    public string SmbSecondDir => Host.IsWindows ? @"C:\anyfs-lab\smbsecond" : Parent(LabDir) + "/smbsecond";

    public string SshfsKeyFile => Join("sshfs_key");

    /// <summary>The FUSE mount point of a collection (Linux hosts).</summary>
    public string FuseMountPoint(string collection) => $"/home/{Host.Info.User}/anyfs/{collection}";

    private string Join(params string[] parts) => Host.IsWindows ? LabDir + "\\" + string.Join("\\", parts) : LabDir + "/" + string.Join("/", parts);

    /// <summary>A host path as its SFTP server takes it: Win32-OpenSSH wants <c>/C:/...</c>.</summary>
    private string Sftp(string path) => Host.IsWindows ? "/" + path.Replace('\\', '/') : path;

    private static string Parent(string path) => path[..path.LastIndexOf('/')];

    // ---- deployment -----------------------------------------------------------------------------------------

    /// <summary>AnyFS.E2E's anyfs: every source over the fixture, each with every mount.</summary>
    public void Deploy()
    {
        Stop();
        CopyBinaries();
        EnsureFixture(Host, FixtureDir, Host.IsWindows ? LabDir + @"\MakeTree.exe" : LabDir + "/MakeTree");
        EnsureFixture(Upstream, Lab.FixtureDir, $"/home/{Upstream.Info.User}/anyfs-lab/MakeTree");
        EnsureOutageTree();
        InstallSshfsKey();
        StoreUpstreamShareCredential();
        WriteSettings();
    }

    /// <summary>LibSmb.E2E's anyfs: the SMB conditions' shares (<see cref="SmbCollections"/>) over their emptied folders, nothing else.</summary>
    public void DeploySmbShares()
    {
        Stop();
        CopyBinaries();
        EnsureSmbFolders();
        WriteSmbShareSettings();
    }

    /// <summary>
    /// The Windows host's Mirror of <c>\\upstream\fixture</c> logs in to Samba with the lab's Linux account, which
    /// Windows takes from the user's Credential Manager (spec 8.1: Mirror itself carries no credentials). The entry
    /// is made in the logged-on session through RunRemote: a key-authenticated SSH session has no credentials of
    /// its own, and cmdkey fails there with "A specified logon session does not exist".
    /// </summary>
    private void StoreUpstreamShareCredential()
    {
        if (!Host.IsWindows)
        {
            return;
        }

        RunRemote("cmdkey", $"/add:{Upstream.Ip}", $"/user:{Lab.LinuxLogin.User}", $"/pass:{Lab.LinuxLogin.Password}");
    }

    /// <summary>
    /// Asks the Windows host's RunRemote server (UDP 8888, in the logged-on session) to start a program; the
    /// client is this PC's runremote.exe (settings.yml windows.runremote_client). A liveness probe first, so a
    /// machine whose account isn't logged on at the console says so instead of a silent non-start.
    /// </summary>
    private void RunRemote(string exe, params string[] args)
    {
        var ping = RunRemoteClient("PING");
        if (ping.Code != 0)
        {
            throw new InvalidOperationException($"RunRemote on {Host.Name} ({Host.Ip}:8888) does not answer: is {Host.Info.User} logged on at the console? (provisioning/windows/smoke-test.ps1 checks)\n{ping.Output}");
        }

        // the client waits 1.2 s for the server's "OK <pid>"; a big exe can take longer to start, and the client then
        // reports the request as sent (the server logs every launch). The callers check the effect instead.
        var launch = RunRemoteClient([exe, .. args]);
        if (launch.Code != 0)
        {
            throw new InvalidOperationException($"RunRemote on {Host.Name} did not start {exe} (exit {launch.Code}): {launch.Output}");
        }

        Trace.WriteLine($"runremote {Host.Ip}: {exe} {string.Join(' ', args)} -> {launch.Output}");
    }

    /// <summary>Windows: anyfs.exe from the lab folder is running (started through RunRemote) within <paramref name="seconds"/>.</summary>
    private bool WaitForProcess(int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var (code, output) = Host.Run($"@(Get-Process anyfs -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -eq '{Exe}' }}).Count", 30);
            if (code == 0 && int.TryParse(output.Trim(), out var n) && n > 0)
            {
                return true;
            }

            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            Thread.Sleep(1000);
        }
    }

    private (int Code, string Output) RunRemoteClient(params string[] args)
    {
        if (!File.Exists(Lab.RunRemoteClient))
        {
            throw new InvalidOperationException($"no RunRemote client at {Lab.RunRemoteClient} (settings.yml windows.runremote_client)");
        }

        var info = new ProcessStartInfo(Lab.RunRemoteClient)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add($"{Host.Ip}:8888");
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        using var p = Process.Start(info) ?? throw new InvalidOperationException("runremote did not start");
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        if (!p.WaitForExit(20_000))
        {
            p.Kill();
            return (-1, "runremote client did not finish in 20 s");
        }

        return (p.ExitCode, output.Trim());
    }

    private void CopyBinaries()
    {
        var rid = Host.Info.Os switch { "windows" => "win-x64", "macos" => "osx-arm64", _ => "linux-x64" };
        if (Host.IsWindows)
        {
            Host.Sh($"""
                $ErrorActionPreference = 'Stop'
                New-Item -ItemType Directory -Force '{LabDir}', '{LabDir}\plugins', '{LabDir}\settings' | Out-Null
                Copy-Item '\\vboxsvr\publish\{rid}\anyfs.exe', '\\vboxsvr\publish\{rid}\MakeTree.exe' '{LabDir}\' -Force
                Copy-Item '\\vboxsvr\publish\plugins\AnyFS.SamplePlugin.dll', '\\vboxsvr\publish\plugins\AnyFS.SlowPlugin.dll' '{LabDir}\plugins\' -Force
                Get-Item '{LabDir}\anyfs.exe' | Select-Object -ExpandProperty Length
                """);
        }
        else if (Host.IsMac)
        {
            Host.Sh($"mkdir -p '{LabDir}/plugins' '{LabDir}/settings'");
            // a fresh file, renamed into place: macOS may refuse to run a binary overwritten in place (the ft lab's finding)
            Host.Upload(Path.Combine(Lab.PublishDir, rid, "anyfs"), LabDir + "/anyfs.new");
            Host.Upload(Path.Combine(Lab.PublishDir, rid, "MakeTree"), LabDir + "/MakeTree.new");
            Host.Upload(Path.Combine(Lab.PublishDir, "plugins", "AnyFS.SamplePlugin.dll"), LabDir + "/plugins/AnyFS.SamplePlugin.dll");
            Host.Upload(Path.Combine(Lab.PublishDir, "plugins", "AnyFS.SlowPlugin.dll"), LabDir + "/plugins/AnyFS.SlowPlugin.dll");
            Host.Sh($"cd '{LabDir}' && chmod +x anyfs.new MakeTree.new && mv -f anyfs.new anyfs && mv -f MakeTree.new MakeTree && xattr -d com.apple.quarantine anyfs MakeTree 2>/dev/null; ls -l anyfs");
        }
        else
        {
            var share = $"{Lab.LinuxPublishDir}/{rid}";
            Host.Sh($"set -e; mkdir -p '{LabDir}/plugins' '{LabDir}/settings'; test -f '{share}/anyfs' || {{ echo 'no build in {share}: run provisioning/publish.ps1 on the PC' >&2; exit 2; }}; cp '{share}/anyfs' '{share}/MakeTree' '{LabDir}/'; cp '{Lab.LinuxPublishDir}/plugins/AnyFS.SamplePlugin.dll' '{Lab.LinuxPublishDir}/plugins/AnyFS.SlowPlugin.dll' '{LabDir}/plugins/'; chmod +x '{LabDir}/anyfs' '{LabDir}/MakeTree'; ls -l '{LabDir}/anyfs'");
        }

        // the upstream generates its own copy of the fixture with MakeTree from the share
        if (!ReferenceEquals(Upstream, Host))
        {
            Upstream.Sh($"set -e; mkdir -p ~/anyfs-lab; cp '{Lab.LinuxPublishDir}/linux-x64/MakeTree' ~/anyfs-lab/MakeTree; chmod +x ~/anyfs-lab/MakeTree");
        }
    }

    /// <summary>The fixture tree, generated on the machine when its manifest is missing or short (so a re-run is instant).</summary>
    private static void EnsureFixture(Machine machine, string dir, string makeTree)
    {
        if (machine.IsWindows)
        {
            machine.Sh($$"""
                $ErrorActionPreference = 'Stop'
                $m = '{{dir}}\{{Fixture.ManifestName}}'
                if (-not (Test-Path $m) -or @(Get-Content $m).Count -ne {{Fixture.ManifestLines}}) {
                    if (Test-Path '{{dir}}') { Remove-Item -Recurse -Force '{{dir}}' }
                    & '{{makeTree}}' '{{dir}}' | Out-Null
                    if ($LASTEXITCODE -ne 0) { throw "MakeTree failed with $LASTEXITCODE" }
                }
                @(Get-Content $m).Count
                """, 600);
        }
        else
        {
            machine.Sh($"set -e; if [ \"$(wc -l < '{dir}/{Fixture.ManifestName}' 2>/dev/null)\" != \"{Fixture.ManifestLines}\" ]; then rm -rf '{dir}'; mkdir -p \"$(dirname '{dir}')\"; '{makeTree}' '{dir}' >/dev/null; fi; wc -l < '{dir}/{Fixture.ManifestName}'", 600);
        }
    }

    /// <summary>A small tree the upstream-outage row moves away and back.</summary>
    private void EnsureOutageTree()
    {
        if (Host.IsWindows)
        {
            Host.Sh($"$ErrorActionPreference = 'Stop'; if (Test-Path '{OutageDir}.off') {{ Move-Item '{OutageDir}.off' '{OutageDir}' }}; New-Item -ItemType Directory -Force '{OutageDir}' | Out-Null; Copy-Item '{FixtureDir}\\readme.txt', '{FixtureDir}\\small.bin' '{OutageDir}\\' -Force");
        }
        else
        {
            Host.Sh($"set -e; [ ! -d '{OutageDir}.off' ] || mv '{OutageDir}.off' '{OutageDir}'; mkdir -p '{OutageDir}'; cp '{FixtureDir}/readme.txt' '{FixtureDir}/small.bin' '{OutageDir}/'");
        }
    }

    /// <summary>The SMB conditions' folders, emptied: what an earlier run left (a failed condition's files) goes.</summary>
    private void EnsureSmbFolders()
    {
        if (Host.IsWindows)
        {
            Host.Sh($"$ErrorActionPreference = 'Stop'; foreach ($d in '{SmbDataDir}', '{SmbSecondDir}') {{ if (Test-Path $d) {{ Remove-Item -Recurse -Force $d }}; New-Item -ItemType Directory -Force $d | Out-Null }}", 600);
        }
        else
        {
            Host.Sh($"set -e; rm -rf '{SmbDataDir}' '{SmbSecondDir}'; mkdir -p '{SmbDataDir}' '{SmbSecondDir}'", 600);
        }
    }

    /// <summary>The key the SSHFS source logs in to the upstream with, fetched from the upstream and put beside anyfs.</summary>
    private void InstallSshfsKey()
    {
        var key = Upstream.DownloadText(Lab.SshfsKeyPath) ?? throw new InvalidOperationException($"no SSHFS key at {Upstream.Name}:{Lab.SshfsKeyPath}; was the upstream provisioned?");
        Host.UploadText(key, Sftp(SshfsKeyFile));
        if (!Host.IsWindows)
        {
            Host.Sh($"chmod 600 '{SshfsKeyFile}'");
        }
    }

    private IReadOnlyList<SourceSpec> DefineSources(IReadOnlyList<SourceSpec> sharePoint)
    {
        var list = new List<SourceSpec>
        {
            new("mirror", "mirror", TreePrefixOfLocalPath(FixtureDir), new JsonObject { ["paths"] = FixtureDir }),
            new("sshfs", "sshfs", "", new JsonObject
            {
                ["host"] = Upstream.Ip,
                ["port"] = 22,
                ["username"] = Upstream.Info.User,
                ["root"] = Lab.FixtureDir,
                ["keyFile"] = SshfsKeyFile,
                ["connections"] = 4,
            }),
        };
        if (Host.IsWindows)
        {
            list.Add(new("unc", "mirror", $"{Upstream.Ip}/fixture", new JsonObject { ["paths"] = $@"\\{Upstream.Ip}\fixture" }));
        }

        list.AddRange(sharePoint);
        return list;
    }

    /// <summary>Mirror shows a path under its own chain: /home/user/x as home/user/x, C:\a as c/a (docs/settings-format.md).</summary>
    public static string TreePrefixOfLocalPath(string path)
    {
        if (path.Length >= 2 && path[1] == ':')
        {
            return char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');
        }

        return path.TrimStart('/');
    }

    private void WriteSettings()
    {
        var ids = new Dictionary<string, Guid>();
        Guid IdOf(string name) => ids.TryGetValue(name, out var id) ? id : ids[name] = Guid.NewGuid();

        var sources = new JsonArray();
        foreach (var s in Sources)
        {
            sources.Add(SourceJson(IdOf(s.Name), s.Name, s.Type, (JsonObject)JsonNode.Parse(s.Settings.ToJsonString())!));
        }

        sources.Add(SourceJson(IdOf("outage"), "outage", "mirror", new JsonObject { ["paths"] = OutageDir, ["checkIntervalSeconds"] = 5 }));
        // no key, no password: headless anyfs can't answer the prompt, so this fails cleanly with "Needs input"
        sources.Add(SourceJson(IdOf("prompt"), "prompt", "sshfs", new JsonObject { ["host"] = Upstream.Ip, ["port"] = 22, ["username"] = Upstream.Info.User, ["root"] = Lab.FixtureDir }));

        var collections = new JsonArray();
        foreach (var (collection, source, readOnly) in FullCollections)
        {
            collections.Add(CollectionJson(collection, IdOf(source.Name), readOnly, Mounts.Select(m => MountJson(m, collection))));
        }

        collections.Add(CollectionJson("outage", IdOf("outage"), false, [MountJson(MountKind.Http, "outage")]));
        collections.Add(CollectionJson("prompt", IdOf("prompt"), false, [MountJson(MountKind.Http, "prompt")]));

        // the lab's slow source alone, over SMB: a slow source call must hold up nothing else on the mount
        sources.Add(HeldSourceJson(IdOf("held")));
        collections.Add(CollectionJson(HeldCollection, IdOf("held"), true, [MountJson(MountKind.Smb, HeldCollection)]));
        UploadSettings(sources, collections);
    }

    /// <summary>The lab's slow source (type lab-slow, tests/fixtures/SlowPlugin).</summary>
    private static JsonObject HeldSourceJson(Guid id)
        => SourceJson(id, "held", "lab-slow", new JsonObject { ["delaySeconds"] = HeldDelaySeconds, ["slowKiB"] = HeldSlowKiB, ["longDelaySeconds"] = HeldLongDelaySeconds });

    /// <summary>The SMB conditions' shares: on the port of every collection's SMB mount, with its login; guests on their own.</summary>
    private void WriteSmbShareSettings()
    {
        var smbdata = Guid.NewGuid();
        var smbsecond = Guid.NewGuid();
        var held = Guid.NewGuid();
        var sources = new JsonArray
        {
            SourceJson(smbdata, "smbdata", "mirror", new JsonObject { ["paths"] = SmbDataDir }),
            SourceJson(smbsecond, "smbsecond", "mirror", new JsonObject { ["paths"] = SmbSecondDir }),
            HeldSourceJson(held),
        };
        var collections = new JsonArray
        {
            CollectionJson("smbdata", smbdata, false, [MountJson(MountKind.Smb, "smbdata")]),
            CollectionJson("smbsecond", smbsecond, false, [MountJson(MountKind.Smb, "smbsecond")]),
            CollectionJson("smbro", smbdata, true, [MountJson(MountKind.Smb, "smbro")]),
            CollectionJson("smbguest", smbdata, false, [SmbGuestMountJson()]),
            CollectionJson("smbslow", [(smbdata, "", false), (held, HeldFolder, true)], [MountJson(MountKind.Smb, "smbslow")]),
        };
        UploadSettings(sources, collections);
    }

    private void UploadSettings(JsonArray sources, JsonArray collections)
    {
        var sourcesJson = new JsonObject { ["version"] = 1, ["sources"] = sources }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var collectionsJson = new JsonObject { ["version"] = 1, ["collections"] = collections }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        var appJson = new JsonObject { ["version"] = 1, ["logLevel"] = "debug", ["bindAddress"] = "0.0.0.0", ["countFilesOnStart"] = true }.ToJsonString();
        // fresh state and a fresh log, so the log check sees this run only
        if (Host.IsWindows)
        {
            Host.Sh($"Remove-Item -Recurse -Force '{Join("state")}', '{LogFile}' -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force '{SettingsDir}' | Out-Null");
        }
        else
        {
            Host.Sh($"rm -rf '{Join("state")}' '{LogFile}'; mkdir -p '{SettingsDir}'");
        }

        Host.UploadText(sourcesJson, Sftp(Join("settings", "sources.json")));
        Host.UploadText(collectionsJson, Sftp(Join("settings", "collections.json")));
        Host.UploadText(appJson, Sftp(Join("settings", "app.json")));
    }

    private static JsonObject SourceJson(Guid id, string name, string type, JsonObject settings) => new()
    {
        ["id"] = id.ToString(),
        ["name"] = name,
        ["type"] = type,
        ["enabled"] = true,
        ["countFilesOnStart"] = true,
        ["settings"] = settings,
    };

    private static JsonObject CollectionJson(string name, Guid sourceId, bool readOnly, IEnumerable<JsonObject> mounts)
        => CollectionJson(name, [(sourceId, "", readOnly)], mounts);

    /// <summary>A collection of several sources, each at its path in the collection's tree.</summary>
    private static JsonObject CollectionJson(string name, IEnumerable<(Guid Source, string Path, bool ReadOnly)> sources, IEnumerable<JsonObject> mounts) => new()
    {
        ["id"] = Guid.NewGuid().ToString(),
        ["name"] = name,
        ["enabled"] = true,
        ["sources"] = new JsonArray(sources.Select(s => new JsonObject { ["id"] = s.Source.ToString(), ["path"] = s.Path, ["readOnly"] = s.ReadOnly }).ToArray<JsonNode?>()),
        ["mounts"] = new JsonArray(mounts.ToArray<JsonNode?>()),
    };

    private JsonObject MountJson(MountKind kind, string collection)
    {
        var (provider, settings) = kind switch
        {
            MountKind.WinFsp => ("winfsp", new JsonObject()),
            MountKind.Fuse => ("fuse", new JsonObject { ["mountPoint"] = FuseMountPoint(collection), ["allowOther"] = true }),
            MountKind.Smb => ("smb", new JsonObject { ["bindAddress"] = "0.0.0.0", ["port"] = SmbPort, ["guest"] = false, ["user"] = SmbUser, ["password"] = SmbPassword }),
            MountKind.WebDav => ("webdav", new JsonObject { ["bindAddress"] = "0.0.0.0", ["port"] = WebDavPort }),
            // a hundred passive ports: a row opens a data connection per listing, read and range, eight at once for the
            // concurrent readers, and a port whose last connection is still closing is not free again at once
            MountKind.Ftp => ("ftp", new JsonObject { ["bindAddress"] = "0.0.0.0", ["port"] = FtpPort, ["allowAnonymous"] = true, ["passivePortFrom"] = 21100, ["passivePortTo"] = 21199 }),
            MountKind.Http => ("http", new JsonObject { ["bindAddress"] = "0.0.0.0", ["port"] = HttpPort }),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString(),
            ["name"] = kind.ToString(),
            ["provider"] = provider,
            ["enabled"] = true,
            ["readOnly"] = false,
            ["settings"] = settings,
        };
    }

    private static JsonObject SmbGuestMountJson() => new()
    {
        ["id"] = Guid.NewGuid().ToString(),
        ["name"] = "SmbGuest",
        ["provider"] = "smb",
        ["enabled"] = true,
        ["readOnly"] = false,
        ["settings"] = new JsonObject { ["bindAddress"] = "0.0.0.0", ["port"] = SmbGuestPort, ["guest"] = true },
    };

    // ---- the process ------------------------------------------------------------------------------------------

    /// <summary>
    /// The log level anyfs runs at on the hosts: debug, unless <c>ANYFS_E2E_LOG_LEVEL</c> says otherwise (<c>trace</c> has
    /// the SMB server log every request and reply as it comes and goes, to tell a server that holds a request from a
    /// client that has not sent it).
    /// </summary>
    public static string LogLevel => Environment.GetEnvironmentVariable("ANYFS_E2E_LOG_LEVEL") is { Length: > 0 } level ? level : "debug";

    public void Start()
    {
        if (Host.IsWindows)
        {
            // through RunRemote, in the logged-on session (spec 16.2): WinFsp's \\anyfs\... and stored credentials live there
            RunRemote(Exe, "serve", "--settings-dir", SettingsDir, "--log-level", LogLevel);
            if (!WaitForProcess(30))
            {
                throw new InvalidOperationException($"anyfs did not start on {Host.Name} through RunRemote (no {Exe} process after 30 s); RunRemote's own log on the machine says what it ran");
            }
        }
        else
        {
            Host.Sh($"cd '{LabDir}' && (nohup '{Exe}' serve --settings-dir '{SettingsDir}' --log-level {LogLevel} > '{LabDir}/serve.out' 2>&1 &) ; sleep 1; pgrep -f '{Exe} serve' >/dev/null && echo started");
        }

        _started.Add(Exe);
    }

    /// <summary>Waits until the named collections are green (every source and mount up); throws with the status and the log tail otherwise.</summary>
    public StatusSnapshot WaitReady(IEnumerable<string> collections, TimeSpan? timeout = null)
    {
        var wanted = collections.ToList();
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(120));
        StatusSnapshot? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = Status();
            if (last is not null && wanted.All(name => last.Collections.FirstOrDefault(c => c.Name == name) is { Colour: "Green" }))
            {
                return last;
            }

            Thread.Sleep(1000);
        }

        var state = last is null ? "no status.json yet" : string.Join("\n", last.Collections.Select(c => $"{c.Name}: {c.Colour} {c.Text}; " + string.Join(", ", c.Sources.Select(s => $"{s.Name}={s.State}({s.Text})").Concat(c.Mounts.Select(m => $"{m.Name}={m.State}({m.Text})")))));
        throw new TimeoutException($"anyfs on {Host.Name} did not get {string.Join(", ", wanted)} green:\n{state}\n--- anyfs.log tail\n{LogTail(40)}");
    }

    public StatusSnapshot? Status()
    {
        // status.json is replaced every two seconds, written beside it and moved over it. On Windows an open that meets the
        // move fails, an SFTP "Failure" that ended CountsReachTheFixture on 29-Nov-2026: such a read is tried again
        string? json;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                json = Host.DownloadText(Sftp(StatusFile));
                break;
            }
            catch (Renci.SshNet.Common.SftpException) when (attempt < 5)
            {
                Thread.Sleep(300);
            }
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, CoreJsonContext.Default.StatusSnapshot);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string LogTail(int lines)
    {
        var log = Log();
        var all = log.Split('\n');
        return string.Join("\n", all.Skip(Math.Max(0, all.Length - lines)));
    }

    public string Log() => Host.DownloadText(Sftp(LogFile)) ?? "";

    public void Stop()
    {
        if (Host.IsWindows)
        {
            Host.Run($"Get-Process anyfs -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -eq '{Exe}' }} | Stop-Process -Force; Start-Sleep -Milliseconds 800; Remove-Item '{StatusFile}' -ErrorAction SilentlyContinue", 60);
        }
        else
        {
            Host.Run($"pkill -TERM -f '{Exe} serve' || true; for i in 1 2 3 4 5 6 7 8 9 10; do pgrep -f '{Exe} serve' >/dev/null || break; sleep 1; done; pkill -KILL -f '{Exe} serve' || true; rm -f '{StatusFile}'", 60);
            if (Host.IsLinux)
            {
                // a FUSE mount left behind by a killed process would make the next start fail
                Host.Run($"for m in $(findmnt -rn -t fuse.anyfs,fuse -o TARGET | grep '^/home/{Host.Info.User}/anyfs/' || true); do fusermount3 -u \"$m\" 2>/dev/null || true; done", 60);
            }
        }

        _started.Clear();
    }

    public void Dispose() => Stop();
}
