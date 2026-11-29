using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using AnyFS.Sdk;
using Microsoft.Extensions.Logging;

namespace AnyFS.Mounts.Smb;

public sealed class SmbMountSettings
{
    [Setting("Bind address", Required = true, Order = 0, Hint = "127.0.0.1 serves this machine only; 0.0.0.0 serves the LAN.")]
    public string BindAddress { get; set; } = "127.0.0.1";

    [Setting("Port", Required = true, Order = 1, Hint = "1445 needs no administrator rights and doesn't clash with Windows' own SMB on 445. Collections on the same address and port share one server.")]
    public int Port { get; set; } = SmbMountProvider.DefaultPort;

    [Setting("Drive letter", Order = 2, Platforms = new[] { "windows" }, Placeholder = "X", Hint = "Optional. Maps the letter to the share while the mount runs, so Explorer and every program open it at once; leave empty to use the UNC path alone.")]
    public string? DriveLetter { get; set; }

    [Setting("Guest access", Order = 3, Group = "Authentication", Hint = "No password at all. Windows refuses guest shares unless its EnableInsecureGuestLogons policy is on, so a user and password is the usual choice.")]
    public bool Guest { get; set; }

    [Setting("User name", Order = 4, Group = "Authentication", Hint = "Every collection on the same port uses the same login.")]
    public string? User { get; set; } = "user";

    [Setting("Password", Secret = true, Order = 5, Group = "Authentication")]
    public string? Password { get; set; }

    [Setting("Requests at a time", Advanced = true, Order = 6,
        Hint = "How many of one client machine's requests the server works on at once. A machine sends everything over one connection, so a slow read holds up none of the others until this many are waiting. Collections on the same address and port share one server, with the number of the first one mounted.")]
    public int RequestsAtATime { get; set; } = 64;
}

/// <summary>
/// SMB (type <c>smb</c>, spec 8.2), served in this process by LibSmb: one server per bind address and port serving every
/// collection mounted there as a share of its own name. Reached with a device-less
/// <c>net use \\host\collection /TCPPORT:1445</c> on Windows 11 (or an opt-in drive letter mapped the same way while
/// the mount runs), <c>mount -t cifs</c> on Linux and Finder's <c>smb://host:1445/collection</c> on macOS.
/// </summary>
public sealed class SmbMountProvider : IMountProviderPlugin, IValidatable
{
    public const int DefaultPort = 1445;

    public string TypeId => "smb";

    public string DisplayName => "SMB";

    public string Description => "A Windows-style file share (SMB 2/3) for this machine and the LAN, served by AnyFS itself. Explorer, Finder and Linux mount it.";

    public Stream? OpenIcon() => null;

    public IReadOnlyList<OSPlatform> SupportedPlatforms { get; } = [OSPlatform.Windows, OSPlatform.Linux, OSPlatform.OSX];

    public string? UnavailableReason => null;

    public PerformanceTier Tier => PerformanceTier.Network;

    public bool SupportsWrites => true;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type SettingsType => typeof(SmbMountSettings);

    public object CreateDefaultSettings(ICollectionInfo collection) => new SmbMountSettings();

    public IMount CreateMount(object settings, ICollectionInfo collection) => new SmbMount((SmbMountSettings)settings, collection);

    public IEnumerable<ValidationMessage> Validate(object settings)
    {
        var s = (SmbMountSettings)settings;
        foreach (var message in BindAddress.Validate(s.BindAddress, s.Port, nameof(SmbMountSettings.BindAddress), nameof(SmbMountSettings.Port)))
        {
            yield return message;
        }

        if (s.Port == 445)
        {
            yield return new ValidationMessage("Port 445 is held by Windows' own file sharing on Windows and needs administrator rights elsewhere; 1445 is the usual choice.", nameof(SmbMountSettings.Port), IsError: false);
        }

        if (s.RequestsAtATime < 1)
        {
            yield return new ValidationMessage("The server must work on at least one request at a time.", nameof(SmbMountSettings.RequestsAtATime));
        }

        // the letter is a Windows setting: elsewhere the box isn't shown and a value from a shared settings file is ignored
        if (OperatingSystem.IsWindows() && DriveLetter.Validate(s.DriveLetter, nameof(SmbMountSettings.DriveLetter)) is { } letterMessage)
        {
            yield return letterMessage;
        }

        if (!s.Guest)
        {
            if (string.IsNullOrWhiteSpace(s.User))
            {
                yield return new ValidationMessage("Give the share a user name, or turn on guest access.", nameof(SmbMountSettings.User));
            }

            if (string.IsNullOrEmpty(s.Password))
            {
                yield return new ValidationMessage("Give the user a password, or turn on guest access.", nameof(SmbMountSettings.Password));
            }
        }
        else if (BindAddress.TryParse(s.BindAddress, out var address) && BindAddress.IsLanExposed(address))
        {
            yield return new ValidationMessage("Guest access on a LAN address: anyone on the network can read (and write) the collection.", nameof(SmbMountSettings.Guest), IsError: false);
        }
    }

    /// <summary>
    /// The connection Windows 11 24H2+ needs for a port other than 445 (spike 2): device-less, it registers the port for
    /// that server and the UNC path just works; with a <paramref name="letter"/>, it maps the letter to the share.
    /// </summary>
    public static IReadOnlyList<string> WindowsConnectArguments(string unc, int port, SmbCredentialsView credentials, string? letter = null)
    {
        var args = new List<string> { "use" };
        if (letter is not null)
        {
            args.Add(letter + ":");
        }

        args.Add(unc);
        args.Add($"/TCPPORT:{port}");
        if (!credentials.Guest)
        {
            args.Add($"/USER:{credentials.User}");
            args.Add(credentials.Password ?? "");
        }

        return args;
    }

    public static string LinuxMountCommand(string host, int port, string collection, SmbCredentialsView credentials)
        => credentials.Guest
            ? $"sudo mount -t cifs //{host}/{collection} /mnt/{collection} -o port={port},vers=3.0,guest"
            : $"sudo mount -t cifs //{host}/{collection} /mnt/{collection} -o port={port},vers=3.0,user={credentials.User}";

    public static string MacUrl(string host, int port, string collection, SmbCredentialsView credentials)
        => credentials.Guest ? $"smb://guest@{host}:{port}/{Uri.EscapeDataString(collection)}" : $"smb://{Uri.EscapeDataString(credentials.User ?? "")}@{host}:{port}/{Uri.EscapeDataString(collection)}";
}

/// <summary>The login as shown in access paths (the password never appears in them).</summary>
public sealed record SmbCredentialsView(string? User, string? Password, bool Guest);

internal sealed class SmbMount(SmbMountSettings settings, ICollectionInfo collection) : IMount
{
    // a mount's own schedule when its start failed (spec 6.4), for a letter Windows refused
    private static readonly TimeSpan[] LetterSchedule = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    private ISharedLease<SmbHost>? _lease;
    private string? _registeredName;
    private Action<string>? _onDied;
    private string? _mappedLetter;
    private ILogger? _logger;

    // the tries of a letter Windows refused as the mount started, and what stops them
    private CancellationTokenSource? _letterStopped;
    private Task? _letterTries;

    public IReadOnlyList<AccessPath> AccessPaths { get; private set; } = [];

    public MountOpenAction? OpenAction { get; private set; }

    /// <summary>How long after a refusal of the letter it is tried again, by how many refusals there have been. Overridable for tests.</summary>
    internal Func<int, TimeSpan> LetterRetryDelay { get; init; } = refusals => LetterSchedule[Math.Min(refusals, LetterSchedule.Length - 1)];

    /// <summary>What maps the letter: net use, or for a test a stand-in that refuses as Windows does, which Windows itself does only now and then.</summary>
    internal LetterMapping MapLetter { get; init; } = (letter, unc, arguments, guest, logger, ct)
        => OperatingSystem.IsWindows() ? WindowsDriveMapping.MapAsync(letter, unc, arguments, guest, logger, ct) : throw new PlatformNotSupportedException();

    internal delegate Task<WindowsDriveMapping.Outcome> LetterMapping(string letter, string unc, IReadOnlyList<string> arguments, bool guest, ILogger logger, CancellationToken ct);

    public async Task StartAsync(IVirtualFileSystem fs, IMountContext context, CancellationToken ct)
    {
        if (!BindAddress.TryParse(settings.BindAddress, out var address))
        {
            throw new InvalidOperationException($"'{settings.BindAddress}' is not a valid bind address");
        }

        if (settings.Port is < 1 or > 65535)
        {
            throw new InvalidOperationException($"port {settings.Port} is out of range");
        }

        var credentials = new SmbCredentials(settings.Guest ? null : settings.User?.Trim(), settings.Guest ? null : settings.Password, settings.Guest);
        if (!settings.Guest && (string.IsNullOrEmpty(credentials.User) || string.IsNullOrEmpty(credentials.Password)))
        {
            throw new InvalidOperationException("the share needs a user name and password, or guest access");
        }

        _logger = context.Logger;
        var key = $"smb:{address}:{settings.Port}";
        _lease = await context.AcquireSharedAsync(key, token => SmbHost.StartAsync(address, settings.Port, context.Logger, token), ct).ConfigureAwait(false);
        try
        {
            await _lease.Value.RegisterAsync(collection.Name, fs, context.Stats, credentials, settings.RequestsAtATime, ct).ConfigureAwait(false);
            _registeredName = collection.Name;
        }
        catch
        {
            await _lease.DisposeAsync().ConfigureAwait(false);
            _lease = null;
            throw;
        }

        _onDied = message => context.ReportHealth(ComponentHealth.Failed, message);
        _lease.Value.Died += _onDied;

        var host = BindAddress.HostFor(address);
        var view = new SmbCredentialsView(credentials.User, null, credentials.Guest);
        var unc = $@"\\{host}\{collection.Name}";
        var paths = new List<AccessPath>();
        (string Letter, IReadOnlyList<string> Arguments, string Refusal)? triedAgain = null;
        if (OperatingSystem.IsWindows())
        {
            var letter = DriveLetter.Normalise(settings.DriveLetter);
            var withPassword = new SmbCredentialsView(credentials.User, credentials.Password, credentials.Guest);
            paths.Add(new AccessPath("UNC path", unc));
            paths.Add(new AccessPath("Connect command", "net " + string.Join(' ', SmbMountProvider.WindowsConnectArguments(unc, settings.Port, view, letter).Select(a => a.Contains(' ') ? '"' + a + '"' : a)).TrimEnd()));
            // /delete first (ShellOpener runs it best-effort): Windows caches the server's credentials, so after the
            // password changes the reconnect would reuse the old ones and the open would fail with "the user name or
            // password is incorrect" (and a second net use would hit error 1219)
            OpenAction = new MountOpenAction.Command("net", SmbMountProvider.WindowsConnectArguments(unc, settings.Port, withPassword), unc, Reset: ["use", unc, "/delete"]);
            if (letter is not null)
            {
                // the letter is mapped now, while the mount runs, and removed in StopAsync; a letter that can't be had
                // leaves the mount usable through the UNC path with a yellow note (the runner keeps a note made during start)
                var arguments = SmbMountProvider.WindowsConnectArguments(unc, settings.Port, withPassword, letter);
                var outcome = await MapLetter(letter, unc, arguments, credentials.Guest, context.Logger, ct).ConfigureAwait(false);
                if (outcome.Success)
                {
                    _mappedLetter = letter;
                    paths.Insert(1, new AccessPath("Drive", DriveLetter.Root(letter)));
                    OpenAction = new MountOpenAction.FileManager(DriveLetter.Root(letter));
                }
                else if (outcome.MayPass)
                {
                    // Windows refuses a letter of a server for a few seconds to a minute or more after one of it went
                    // with a file deleted through it, as a restart or a settings edit brings, and this mount stayed on the
                    // UNC path until it was started again (N39, 29-Nov-2026). The letter is tried again until it is had
                    triedAgain = (letter, arguments, outcome.Message);
                    var delay = LetterRetryDelay(0);
                    context.Logger.LogWarning("{Message} It is tried again in {Delay}, and the UNC path serves meanwhile.", outcome.Message, Describe(delay));
                    context.ReportHealth(ComponentHealth.Degraded, TriedAgain(outcome.Message, delay));
                }
                else
                {
                    context.ReportHealth(ComponentHealth.Degraded, outcome.Message);
                }
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            var url = SmbMountProvider.MacUrl(host, settings.Port, collection.Name, view);
            paths.Add(new AccessPath("URL", url));
            paths.Add(new AccessPath("Mount command", $"mount -t smbfs //{(credentials.Guest ? "guest" : credentials.User)}@{host}:{settings.Port}/{collection.Name} ~/anyfs/{collection.Name}"));
            OpenAction = new MountOpenAction.Browser(url);
        }
        else
        {
            paths.Add(new AccessPath("UNC path", $"//{host}/{collection.Name}"));
            var command = SmbMountProvider.LinuxMountCommand(host, settings.Port, collection.Name, view);
            paths.Add(new AccessPath("Mount command", command));
            OpenAction = new MountOpenAction.ShowText($"Mount {collection.Name}", command + (credentials.Guest ? "" : "\n(it will ask for the password)"));
        }

        AccessPaths = paths;

        // once the paths are in place: a try that maps the letter adds the drive to them
        if (triedAgain is { } letterToTry && OperatingSystem.IsWindows())
        {
            TryLetterLater(letterToTry.Letter, unc, letterToTry.Arguments, credentials.Guest, context, letterToTry.Refusal);
        }
    }

    [SupportedOSPlatform("windows")]
    private void TryLetterLater(string letter, string unc, IReadOnlyList<string> arguments, bool guest, IMountContext context, string refusal)
    {
        _letterStopped = new CancellationTokenSource();
        var stopped = _letterStopped.Token;
        _letterTries = Task.Run(() => MapLaterAsync(letter, unc, arguments, guest, context, refusal, stopped), CancellationToken.None);
    }

    /// <summary>
    /// The letter's tries after the start's, each after its wait, until one maps it, it is taken by something else, or the
    /// mount stops. A net use under way is let finish: one cut short could leave the letter mapped and no one to remove it.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private async Task MapLaterAsync(string letter, string unc, IReadOnlyList<string> arguments, bool guest, IMountContext context, string refusal, CancellationToken stopped)
    {
        var said = refusal;
        for (var refusals = 1; ; refusals++)
        {
            try
            {
                await Task.Delay(LetterRetryDelay(refusals - 1), stopped).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            WindowsDriveMapping.Outcome outcome;
            try
            {
                outcome = await MapLetter(letter, unc, arguments, guest, context.Logger, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                outcome = new WindowsDriveMapping.Outcome(false, $"Mapping {letter}: failed: {ex.Message}", MayPass: true);
            }

            if (outcome.Success)
            {
                // the stop that waits for this try removes what it mapped
                _mappedLetter = letter;
                if (stopped.IsCancellationRequested)
                {
                    return;
                }

                var paths = AccessPaths.ToList();
                paths.Insert(Math.Min(1, paths.Count), new AccessPath("Drive", DriveLetter.Root(letter)));
                AccessPaths = paths;
                OpenAction = new MountOpenAction.FileManager(DriveLetter.Root(letter));
                context.ReportHealth(ComponentHealth.Ready);
                return;
            }

            if (stopped.IsCancellationRequested)
            {
                return;
            }

            if (!outcome.MayPass)
            {
                context.ReportHealth(ComponentHealth.Degraded, outcome.Message);
                return;
            }

            // said once: Windows refuses the same way at every try until it lets go
            var delay = LetterRetryDelay(refusals);
            context.Logger.Log(outcome.Message == said ? LogLevel.Debug : LogLevel.Warning, "{Message} That was try {Try}; the next is in {Delay}.", outcome.Message, refusals + 1, Describe(delay));
            said = outcome.Message;
            context.ReportHealth(ComponentHealth.Degraded, TriedAgain(outcome.Message, delay));
        }
    }

    private static string TriedAgain(string refusal, TimeSpan delay) => $"{refusal} The UNC path still works, and the letter is tried again in {Describe(delay)}.";

    private static string Describe(TimeSpan delay) => delay.TotalMinutes >= 1 ? $"{delay.TotalMinutes:0} min" : $"{delay.TotalSeconds:0} s";

    public async Task StopAsync(CancellationToken ct)
    {
        // the letter's tries first: none may map it behind this stop, and what one under way maps is removed below
        if (_letterStopped is not null)
        {
            await _letterStopped.CancelAsync().ConfigureAwait(false);
            try
            {
                await _letterTries!.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "the tries of the drive letter ended with a failure");
            }

            _letterStopped.Dispose();
            _letterStopped = null;
            _letterTries = null;
        }

        if (_mappedLetter is not null && OperatingSystem.IsWindows())
        {
            await WindowsDriveMapping.UnmapAsync(_mappedLetter, _logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).ConfigureAwait(false);
            _mappedLetter = null;
        }

        if (_lease is not null && _onDied is not null)
        {
            _lease.Value.Died -= _onDied;
            _onDied = null;
        }

        if (_lease is not null && _registeredName is not null)
        {
            await _lease.Value.UnregisterAsync(_registeredName).ConfigureAwait(false);
            _registeredName = null;
        }

        if (_lease is not null)
        {
            await _lease.DisposeAsync().ConfigureAwait(false);
            _lease = null;
        }

        AccessPaths = [];
        OpenAction = null;
    }

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));
}
