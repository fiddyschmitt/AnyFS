using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Runtime.ExceptionServices;
using AnyFS.Sdk;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnyFS.Sources.SharePoint;

/// <summary>What a SharePoint address is, deduced from it, never asked (spec 7.3).</summary>
internal enum SharePointKind
{
    /// <summary>Microsoft 365: a site under .sharepoint.com, or .sharepoint.us in the US Government cloud.</summary>
    Online,

    /// <summary>On-premises: any other address, by name or by IP, reached with a Windows account.</summary>
    Server,

    /// <summary>SharePoint Embedded: no site, so the container type's id stands in for the address.</summary>
    Embedded,
}

/// <summary>How a SharePoint source signs in once Automatic has been resolved for its address.</summary>
internal enum SharePointSignIn
{
    /// <summary>A Microsoft sign-in as a registered app (AnyFS's own, or the organisation's), in the browser; then Microsoft Graph.</summary>
    AppBrowser,

    /// <summary>The same with a device code, for a machine without a browser.</summary>
    AppDeviceCode,

    /// <summary>The person signs in in a browser AnyFS opens; its session cookies then go to SharePoint's REST API. No app registration.</summary>
    WebSession,

    /// <summary>A Windows account over NTLM or Kerberos, to SharePoint's REST API on the person's own network.</summary>
    Windows,
}

public sealed class SharePointSettings
{
    public const string Automatic = "Automatic";
    public const string AppBrowser = EntraSignIn.WithBrowser;
    public const string AppDeviceCode = EntraSignIn.WithDeviceCode;
    public const string WebSession = "Web session, no app registration";
    public const string WindowsCurrent = Common.WindowsAccount.AsYourself;
    public const string Windows = Common.WindowsAccount.WithPassword;

    [Setting("Site URLs (one per line)", Required = true, Primary = true, Order = 0, Kind = SettingKind.Multiline, Placeholder = "https://contoso.sharepoint.com/sites/Team\nhttps://contoso.sharepoint.com/sites/Sales",
        Hint = "The site's address: SharePoint Online (contoso.sharepoint.com, or .sharepoint.us in GCC High) or SharePoint Server on your own network (http://intranet/sites/Team). A subsite's address, or a library or page pasted after the site, is fine. Several sites, one per line, each show as a folder of their own, under the one sign-in; one that does not open is left out until it does. For SharePoint Embedded, the container type's id instead.")]
    public string SiteUrl { get; set; } = "";

    [Setting("Library", Order = 1, Placeholder = "Documents",
        Hint = "Leave empty to show every document library as a top-level folder (the site's pages among them, as Markdown), and the site's subsites in a Subsites folder beside them (at the tenant's root site also a Sites folder with every other site you can open), or name one library to serve just that, with one site only. For SharePoint Embedded, a container, by its name or its id.")]
    public string? Library { get; set; }

    [Setting("Sign in with", Order = 2, Group = "Sign-in", Kind = SettingKind.Choice, Choices = [Automatic, AppBrowser, AppDeviceCode, WebSession, WindowsCurrent, Windows],
        Hint = "Automatic picks for the address: a Windows account on your own network; for Microsoft 365, app sign-in where AnyFS's app (or your organisation's, under Advanced) can be used, the web session otherwise. App sign-in: AnyFS signs in as a registered app; an administrator may have to approve it once. Web session: you sign in in a browser window and AnyFS uses that session, for when no app registration is allowed. Windows account, as yourself: SharePoint Server, as you are signed in to Windows (a smartcard or Windows Hello sign-in too), with nothing to type. Windows account: SharePoint Server, with a user name and password.")]
    public string SignInMethod { get; set; } = Automatic;

    [Setting("Account", Order = 3, Group = "Sign-in", Placeholder = "name@contoso.com",
        Hint = "The work or school account to sign in with. Optional: it pre-fills the sign-in page and picks the saved sign-in.")]
    public string? Account { get; set; }

    [Setting("Username", Order = 4, Group = "Sign-in", Placeholder = @"CONTOSO\name or name@contoso.local",
        Hint = "A Windows account the server knows. Left empty, AnyFS signs in as you are signed in to Windows, as Windows account, as yourself does (Windows only).")]
    public string? Username { get; set; }

    [Setting("Password", Secret = true, Order = 5, Group = "Sign-in")]
    public string? Password { get; set; }

    [Setting("Cloud", Advanced = true, Order = 9, Group = "Sign-in", Kind = SettingKind.Choice,
        Choices = [MicrosoftCloud.AutomaticName, MicrosoftCloud.GlobalName, MicrosoftCloud.UsGovernmentName],
        Hint = "The Microsoft cloud the tenant is in. Automatic goes by the site's address (a site under .sharepoint.us is in the US Government cloud, GCC High) or, for SharePoint Embedded, the tenant's domain (.onmicrosoft.us). The US Government cloud needs your organisation's own app registration in Client ID.")]
    public string Cloud { get; set; } = MicrosoftCloud.AutomaticName;

    [Setting("Tenant", Advanced = true, Order = 10, Group = "Sign-in",
        Hint = "organizations (any work or school account), or your tenant's domain or id when the sign-in needs steering to it. In the US Government cloud, organizations means the site's own tenant; SharePoint Embedded there needs the tenant named.")]
    public string Tenant { get; set; } = "organizations";

    [Setting("Client ID", Advanced = true, Order = 11, Group = "Sign-in",
        Hint = "The app registration AnyFS signs in as. Leave the default unless your organisation registered its own for AnyFS; in the US Government cloud it must have, since AnyFS's own exists only in the global cloud. For SharePoint Embedded, an app registered on the container type.")]
    public string ClientId { get; set; } = EntraSignIn.DefaultClientId;

    [Setting("Browser", Advanced = true, Order = 12, Kind = SettingKind.FilePath,
        Hint = "The Edge, Chrome, Chromium or Firefox to open for the web session's sign-in. Leave empty to find one automatically. AnyFS opens it with a profile of its own, never your everyday browser's.")]
    public string? BrowserPath { get; set; }

    [Setting("Trust any certificate", Advanced = true, Order = 13,
        Hint = "Accept the server's HTTPS certificate whatever it is (a lab with a self-signed one). Off for a real server.")]
    public bool TrustAnyCertificate { get; set; }

    [Setting("Requests at a time per site", Advanced = true, Order = 19,
        Hint = "Folders of one site a walk lists at once; every site at once besides. SharePoint Online is asked 600 requests a minute at most whatever this says, within what Microsoft allows an account; a server of your own is asked as fast as this allows.")]
    public int WalkPerSite { get; set; } = DefaultWalkPerSite;

    /// <summary>"Requests at a time per site" unless set: a few, every site at once besides.</summary>
    public const int DefaultWalkPerSite = 4;

    [Setting("Connections", Advanced = true, Order = 20, Hint = "Parallel downloads per open file.")]
    public int Connections { get; set; } = 4;

    [Setting("Spool files below (MiB)", Advanced = true, Order = 21,
        Hint = "Files this small are downloaded whole when opened and kept in the cache; larger ones are read in ranges as the client asks.")]
    public int SpoolBelowMiB { get; set; } = 8;

    [Setting(KeptListings.KeepSetting, Advanced = true, Order = 22,
        Hint = "Answer from what AnyFS last saw of each folder instead of asking SharePoint every time, so folders open at once. Every site and folder is walked again in the background (below), so changes made outside AnyFS show then. Off: listings are kept for two seconds.")]
    public bool KeepListings { get; set; } = true;

    [Setting(KeptListings.WalkSetting, Advanced = true, Order = 23,
        Hint = "With folder listings kept: how long after one walk of every site and folder the next begins (the first is at the start). 0 walks at the start only.")]
    public int WalkMinutes { get; set; } = 30;

    /// <summary>The lines of <see cref="SiteUrl"/> that hold something, trimmed: one site's address, several, or a container type's id.</summary>
    internal IReadOnlyList<string> SiteLines => (SiteUrl ?? "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();

    /// <summary>The first address given, which says what the source is (<see cref="Kind"/>).</summary>
    internal string FirstSite => SiteLines.FirstOrDefault() ?? "";

    /// <summary>The sites given, each once; lines that are no site's address are left out (validation names them).</summary>
    internal IReadOnlyList<SiteAddress> Sites
        => SiteLines.Select(line => SiteAddress.TryParse(line, out var site, out _) ? site : null).OfType<SiteAddress>().DistinctBy(site => site.Url, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Several sites were given: each shows as a folder of its own at the source's root.</summary>
    internal bool IsMultiSite => Kind is SharePointKind.Online or SharePointKind.Server && Sites.Count > 1;

    /// <summary>What the address is: a container type's id is Embedded, a Microsoft 365 host is Online, anything else that parses is Server; null while it is neither. The first address decides.</summary>
    internal SharePointKind? Kind => KindOf(FirstSite);

    internal static SharePointKind? KindOf(string? address)
    {
        var text = (address ?? "").Trim();
        if (Guid.TryParse(text, out _))
        {
            return SharePointKind.Embedded;
        }

        if (!SiteAddress.TryParse(text, out var site, out _))
        {
            return null;
        }

        return MicrosoftCloud.FromSiteHost(site.Host) is null ? SharePointKind.Server : SharePointKind.Online;
    }

    /// <summary>Whether the sign-in is left to <see cref="EffectiveSignIn"/> to pick.</summary>
    internal bool IsAutomatic => SignInFrom(SignInMethod) is null;

    /// <summary>
    /// The sign-in in use: the one chosen, else the one the address calls for. Online: app sign-in when AnyFS's
    /// registration exists in the site's cloud or a client ID of the organisation's own is given, the web session
    /// otherwise (the US Government cloud with no registration). Server: a Windows account. Embedded: app sign-in.
    /// </summary>
    internal SharePointSignIn EffectiveSignIn => SignInFrom(SignInMethod) ?? Kind switch
    {
        SharePointKind.Server => SharePointSignIn.Windows,
        SharePointKind.Online when !EffectiveCloud.HasShippedRegistration && IsShippedClientId => SharePointSignIn.WebSession,
        _ => SharePointSignIn.AppBrowser,
    };

    /// <summary>The Microsoft sign-in flavour for <see cref="EntraSignIn"/>: a device code when chosen, else the browser.</summary>
    internal SignInMethod Method => EffectiveSignIn == SharePointSignIn.AppDeviceCode ? Microsoft365.SignInMethod.DeviceCode : Microsoft365.SignInMethod.Browser;

    internal string? PinnedLibrary => string.IsNullOrWhiteSpace(Library) ? null : Library.Trim();

    /// <summary>Whether the one address given is the tenant's root site (no path after the host), where the tenant's other sites show.</summary>
    internal bool IsRootSite => !IsMultiSite && Kind is SharePointKind.Online or SharePointKind.Server && SiteAddress.TryParse(FirstSite, out var site, out _) && site.IsRoot;

    /// <summary>SharePoint Embedded's pinned container when it was given by id rather than by name.</summary>
    internal string? PinnedContainerId => Kind == SharePointKind.Embedded && PinnedLibrary is { } pinned && GraphDocumentStore.LooksLikeContainerId(pinned) ? pinned : null;

    internal string? LoginHint => string.IsNullOrWhiteSpace(Account) ? null : Account.Trim();

    internal string? Browser => string.IsNullOrWhiteSpace(BrowserPath) ? null : BrowserPath.Trim();

    internal string EffectiveClientId => string.IsNullOrWhiteSpace(ClientId) ? EntraSignIn.DefaultClientId : ClientId.Trim();

    /// <summary>The cloud to sign in to: the one chosen, else the site's (a .sharepoint.us site is US Government), else the tenant's.</summary>
    internal MicrosoftCloud EffectiveCloud => MicrosoftCloud.Resolve(Cloud, Kind == SharePointKind.Online ? SiteHost : null, Tenant);

    /// <summary>
    /// The tenant the Microsoft sign-in goes to. For a site outside the global cloud, organizations becomes the
    /// site's own tenant (contoso.sharepoint.us is contoso.onmicrosoft.us): an organisation's own registration there
    /// is usually for its own tenant only, which the organizations endpoint refuses (AADSTS50194).
    /// </summary>
    internal string EffectiveTenant
    {
        get
        {
            var tenant = string.IsNullOrWhiteSpace(Tenant) ? "organizations" : Tenant.Trim();
            var cloud = EffectiveCloud;
            if (Kind == SharePointKind.Online && !cloud.IsGlobal && string.Equals(tenant, "organizations", StringComparison.OrdinalIgnoreCase) && cloud.TenantForSiteHost(SiteHost) is { } siteTenant)
            {
                return siteTenant;
            }

            return tenant;
        }
    }

    /// <summary>Windows account, as yourself was chosen: the user name and password are not asked for, or used.</summary>
    internal bool IsWindowsCurrent => string.Equals((SignInMethod ?? "").Trim(), WindowsCurrent, StringComparison.OrdinalIgnoreCase);

    /// <summary>The Windows sign-in AnyFS runs as, not a user name and password: chosen outright, or no user name given.</summary>
    internal bool UsesCurrentLogon => Common.WindowsAccount.UsesCurrentLogon(IsWindowsCurrent, Username);

    /// <summary>The Windows account a Windows sign-in goes as, for messages.</summary>
    internal string WindowsAccount => Common.WindowsAccount.Name(IsWindowsCurrent, Username);

    internal bool TryGetContainerType(out Guid id) => Guid.TryParse(FirstSite, out id);

    /// <summary>The credentials for the Windows sign-in: DOMAIN\name is split, name@domain is passed as a user principal name, none means the account AnyFS runs as.</summary>
    internal ICredentials Credentials() => Common.WindowsAccount.Credentials(IsWindowsCurrent, Username, Password);

    private bool IsShippedClientId => string.Equals(EffectiveClientId, EntraSignIn.DefaultClientId, StringComparison.OrdinalIgnoreCase);

    private string? SiteHost => SiteAddress.TryParse(FirstSite, out var site, out _) ? site.Host : null;

    /// <summary>The sign-in a choice names, or null for Automatic (and anything not offered). "Browser" and "Device code" are the earlier values.</summary>
    internal static SharePointSignIn? SignInFrom(string? choice) => (choice ?? "").Trim() switch
    {
        var c when c.Equals(AppBrowser, StringComparison.OrdinalIgnoreCase) || c.Equals("Browser", StringComparison.OrdinalIgnoreCase) => SharePointSignIn.AppBrowser,
        var c when c.Equals(AppDeviceCode, StringComparison.OrdinalIgnoreCase) || c.Equals("Device code", StringComparison.OrdinalIgnoreCase) => SharePointSignIn.AppDeviceCode,
        var c when c.Equals(WebSession, StringComparison.OrdinalIgnoreCase) => SharePointSignIn.WebSession,
        var c when c.Equals(Windows, StringComparison.OrdinalIgnoreCase) || c.Equals(WindowsCurrent, StringComparison.OrdinalIgnoreCase) => SharePointSignIn.Windows,
        _ => null,
    };
}

/// <summary>
/// SharePoint (type <c>sharepoint</c>, folder <c>sharepoint</c>, spec 7.3): one source for every kind, told apart by
/// the address given. SharePoint Online and its US Government cloud through Microsoft Graph after an app sign-in,
/// or through SharePoint's REST API on a browser session for people whose organisation will not register an app;
/// SharePoint Server on the person's own network through the REST API with a Windows account; SharePoint Embedded's
/// containers through Graph, the container type's id standing in for the address. Every kind shares one tree,
/// cache, spool and write path (<see cref="SharePointSource"/>); the form shows only the fields the address and
/// the sign-in call for.
/// </summary>
public sealed class SharePointPlugin : ISourcePlugin, IValidatable, ITestable, ISettingVisibility
{
    /// <summary>The service SharePoint's sign-ins and Graph calls are for, as their messages and log lines name it.</summary>
    internal static readonly Microsoft365Service Service = new("SharePoint", "sharepoint", "the site");

    /// <summary>The delegated Microsoft Graph scopes for a SharePoint Online site; AnyFS's app registration lists the same (provisioning/sharepoint/register-app.ps1).</summary>
    internal static readonly string[] SiteScopes = ["User.Read", "Files.ReadWrite.All", "Sites.ReadWrite.All"];

    /// <summary>The delegated Microsoft Graph scopes for SharePoint Embedded containers (spec 7.5): the one scope Embedded uses, which the container type's registration then narrows per app.</summary>
    internal static readonly string[] ContainerScopes = ["User.Read", "FileStorageContainer.Selected"];

    /// <summary>The delegated Graph permissions an organisation's own registration needs for a site (<see cref="SiteScopes"/>), as messages list them.</summary>
    internal const string SitePermissions = "User.Read, Files.ReadWrite.All and Sites.ReadWrite.All";

    /// <summary>The same for SharePoint Embedded (<see cref="ContainerScopes"/>).</summary>
    internal const string ContainerPermissions = "User.Read and FileStorageContainer.Selected";

    /// <summary>What an organisation's own registration for SharePoint Embedded needs besides its permissions.</summary>
    internal const string ContainerRegistrationExtra = ", and registers it on the container type";

    public string TypeId => "sharepoint";

    public string DisplayName => "SharePoint";

    public string Description => "A SharePoint site's document libraries, subsites and pages (as Markdown), or several sites' in one source: SharePoint Online (Microsoft 365, GCC High too), SharePoint Server on your own network, or SharePoint Embedded's containers, told apart by the address. Reads, writes, renames.";

    public string TypeFolder => "sharepoint";

    /// <summary>SharePoint's logo, a PNG rendered from Assets/sharepoint.svg.</summary>
    public Stream? OpenIcon() => typeof(SharePointPlugin).Assembly.GetManifestResourceStream("sharepoint.png");

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type SettingsType => typeof(SharePointSettings);

    public object CreateDefaultSettings() => new SharePointSettings();

    public ISource CreateSource(object settings) => new SharePointSiteSource((SharePointSettings)settings);

    /// <summary>
    /// A new source's name from its address: the host as given and the site after it ("contoso.sharepoint.com Team",
    /// "intranet Team"; a root site is the host alone, "acme.sharepoint.us"), without a port, and for SharePoint
    /// Embedded the pinned container, else "Embedded". Several sites are named by the server they share (its root
    /// site's name), and get no name when they share none. Null until the address parses.
    /// </summary>
    public string? SuggestName(object settings)
    {
        var s = (SharePointSettings)settings;
        if (s.Kind is not { } kind)
        {
            return null;
        }

        if (kind == SharePointKind.Embedded)
        {
            return SafeName(s.PinnedLibrary ?? "Embedded");
        }

        if (s.IsMultiSite)
        {
            var sites = s.Sites;
            return sites.Select(site => (site.Scheme, site.Host)).Distinct().Count() == 1 ? SafeName(HostName(sites[0])) : null;
        }

        SiteAddress.TryParse(s.FirstSite, out var one, out _);
        var siteName = one.ServerRelativePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return SafeName(siteName is null ? HostName(one) : $"{HostName(one)} {siteName}");
    }

    /// <summary>
    /// Where a site given shows, for the Test's line, as the source places it by the addresses: a subsite among its own
    /// site's subsites (the nearest site given above it, else the site its address is in); with the root site of their
    /// server among them, a site collection in the root site's Sites folder. Empty for a top-level folder.
    /// </summary>
    internal static string WhereItShows(WebInfo web, IReadOnlyList<WebInfo> webs, WebInfo? root)
    {
        if (web == root || web.Url is not { } url)
        {
            return "";
        }

        if (web.SiteCollection == true)
        {
            return root is null ? "" : $" It shows in the root site's {SharePointSource.SitesFolder} folder.";
        }

        if (webs.Where(w => w != web && w != root && w.Url is { } above && SharePointSource.IsBelow(url, above)).MaxBy(w => w.Url!.Length) is { } site)
        {
            return $" It shows below {site.Name}, among its subsites.";
        }

        if (root is null)
        {
            return "";
        }

        var path = new Uri(url).AbsolutePath.TrimEnd('/');
        var parent = path[..Math.Max(0, path.LastIndexOf('/'))];
        return parent.Length == 0
            ? $" It shows in the root site's {SharePointSource.SubsitesFolder} folder."
            : $" It shows below {Uri.UnescapeDataString(parent[(parent.LastIndexOf('/') + 1)..])}, among its subsites.";
    }

    /// <summary>The site addresses are stored one per line, trimmed, in alphabetical order, each once.</summary>
    public void NormaliseSettings(object settings)
    {
        var s = (SharePointSettings)settings;
        s.SiteUrl = string.Join("\n", s.SiteLines.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>A site's host as a name: without its port.</summary>
    private static string HostName(SiteAddress site) => site.Host.StartsWith('[') ? site.Host[..(site.Host.IndexOf(']') + 1)] : site.Host.Split(':')[0];

    /// <summary>A name that is also a valid path segment: what no file system takes becomes a dash, and no leading or trailing dot or space.</summary>
    private static string? SafeName(string name)
    {
        var safe = string.Concat(name.Select(c => c < ' ' || "\\/:*?\"<>|".Contains(c) ? '-' : c)).Trim().Trim('.').Trim();
        return safe.Length == 0 ? null : safe;
    }

    /// <summary>
    /// The browser profile that keeps a web session's sign-in, one per site host, shared by every source for that
    /// site and by the Test button. It lives in the user's app data rather than the portable settings because a
    /// browser profile is bound to the machine; <c>ANYFS_SHAREPOINT_PROFILES</c> moves the root (tests).
    /// </summary>
    internal static string ProfileDir(string host) => WebSignInTarget.ProfileFor("sharepoint-browser", host, "ANYFS_SHAREPOINT_PROFILES");

    /// <summary>The variable whose browser path wins over the settings' (tests).</summary>
    internal const string BrowserVariable = "ANYFS_SHAREPOINT_BROWSER";

    /// <summary>The web session for a site: the browser the settings name or the one found, and the site's profile.</summary>
    internal static BrowserSession WebSession(SharePointSettings s, Uri site, Microsoft.Extensions.Logging.ILogger logger)
        => new(BrowserLocator.Find(s.Browser, BrowserVariable), new SharePointSignInTarget(site), logger, s.Browser);

    /// <summary>The web session's message when there is no browser to sign in with at all.</summary>
    internal const string NoBrowser = "No Edge, Chrome, Chromium or Firefox was found for the web session's sign-in. Install one, or set the Browser path under Advanced.";

    /// <summary>
    /// The answer when SharePoint takes the Windows sign-in but refuses the account the site (its "Access denied", not a
    /// refused sign-in): who AnyFS went as, what SharePoint said, and at the server's root what that costs.
    /// </summary>
    internal static string Denied(string who, VfsException ex, bool rootSite)
        => $"Signed in as {who}, but {ex.Message.TrimEnd('.')}." + (rootSite
            ? " Everything AnyFS shows at the server's root (the root site's libraries, its Subsites, the other sites in Sites) is listed through the root site, so give the address of a site this account may open instead."
            : "");

    /// <summary>Why a sign-in cannot serve the kind of address, or null when it can.</summary>
    internal static string? Mismatch(SharePointKind kind, SharePointSignIn signIn) => (kind, signIn) switch
    {
        (SharePointKind.Online, SharePointSignIn.Windows) => "SharePoint Online takes a Microsoft sign-in, not a Windows password: choose Automatic, an app sign-in or the web session.",
        (SharePointKind.Server, not SharePointSignIn.Windows) => "SharePoint Server on your own network signs in with a Windows account: choose Automatic, Windows account, as yourself (as you are signed in to Windows, a smartcard too), or Windows account (a user name and password). (An address under .sharepoint.com or .sharepoint.us is SharePoint Online.)",
        (SharePointKind.Embedded, SharePointSignIn.WebSession or SharePointSignIn.Windows) => "SharePoint Embedded's containers take an app sign-in: choose Automatic or one of the app sign-ins.",
        _ => null,
    };

    public bool IsVisible(object settings, string propertyName)
    {
        var s = (SharePointSettings)settings;

        // nothing sign-in specific until the address says what it is, unless a sign-in was chosen outright
        SharePointSignIn? signIn = s.Kind is null && s.IsAutomatic ? null : s.EffectiveSignIn;
        var app = signIn is SharePointSignIn.AppBrowser or SharePointSignIn.AppDeviceCode;
        return propertyName switch
        {
            nameof(SharePointSettings.Account) => app,

            // under Automatic these decide which sign-in an Online site gets (a client ID of the organisation's own
            // turns the US Government cloud's web session into an app sign-in), so they stay in sight
            nameof(SharePointSettings.Cloud) or nameof(SharePointSettings.Tenant) or nameof(SharePointSettings.ClientId)
                => app || (s.IsAutomatic && s.Kind == SharePointKind.Online),
            nameof(SharePointSettings.Username) or nameof(SharePointSettings.Password) => signIn is SharePointSignIn.Windows && !s.IsWindowsCurrent,
            nameof(SharePointSettings.TrustAnyCertificate) => signIn is SharePointSignIn.Windows,
            nameof(SharePointSettings.BrowserPath) => signIn is SharePointSignIn.WebSession,
            _ => true,
        };
    }

    public IEnumerable<ValidationMessage> Validate(object settings)
    {
        var s = (SharePointSettings)settings;
        if (s.Kind is not { } kind)
        {
            if (!SiteAddress.TryParse(s.FirstSite, out _, out var reason))
            {
                yield return new ValidationMessage(reason, nameof(SharePointSettings.SiteUrl));
            }

            yield break;
        }

        var lines = s.SiteLines;
        if (kind == SharePointKind.Embedded && lines.Count > 1)
        {
            yield return new ValidationMessage("SharePoint Embedded takes one container type's id.", nameof(SharePointSettings.SiteUrl));
        }

        if (kind != SharePointKind.Embedded)
        {
            for (var i = 1; i < lines.Count; i++)
            {
                if (!SiteAddress.TryParse(lines[i], out _, out var reason))
                {
                    yield return new ValidationMessage($"{lines[i]}: {reason}", nameof(SharePointSettings.SiteUrl));
                }
                else if (SharePointSettings.KindOf(lines[i]) != kind)
                {
                    yield return new ValidationMessage($"{lines[i]} is SharePoint {SharePointSettings.KindOf(lines[i])}, the first site SharePoint {kind}: the sites share one sign-in, so they are all SharePoint Online or all SharePoint Server. Add a source for the others.", nameof(SharePointSettings.SiteUrl));
                }
            }
        }

        if (s.IsMultiSite)
        {
            if (s.PinnedLibrary is not null)
            {
                yield return new ValidationMessage("With several sites each shows all its libraries; name one library only with one site.", nameof(SharePointSettings.Library));
            }

            var servers = s.Sites.Select(site => $"{site.Scheme}://{site.Host}").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (s.EffectiveSignIn == SharePointSignIn.WebSession && servers.Count > 1)
            {
                yield return new ValidationMessage($"The web session signs in to one server, and these sites are on {servers.Count} ({string.Join(", ", servers)}): add a source for each server.", nameof(SharePointSettings.SiteUrl));
            }

            if (kind == SharePointKind.Online && s.Sites.Select(site => MicrosoftCloud.FromSiteHost(site.Host)?.Name).Distinct().Count() > 1)
            {
                yield return new ValidationMessage("These sites are in different Microsoft clouds (.sharepoint.com and .sharepoint.us), which one sign-in cannot reach: add a source for each.", nameof(SharePointSettings.SiteUrl));
            }
        }

        if (!s.IsAutomatic && SharePointSettings.SignInFrom(s.SignInMethod) is null)
        {
            yield return new ValidationMessage($"Sign in with one of: {SharePointSettings.Automatic}, {SharePointSettings.AppBrowser}, {SharePointSettings.AppDeviceCode}, {SharePointSettings.WebSession}, {SharePointSettings.WindowsCurrent}, {SharePointSettings.Windows}.", nameof(SharePointSettings.SignInMethod));
        }

        var signIn = s.EffectiveSignIn;
        if (Mismatch(kind, signIn) is { } mismatch)
        {
            yield return new ValidationMessage(mismatch, nameof(SharePointSettings.SignInMethod));
        }

        if (s.PinnedLibrary is { } library)
        {
            if (library.Contains('/') || library.Contains('\\'))
            {
                yield return new ValidationMessage(kind == SharePointKind.Embedded ? "The container is a name, as it shows in the application, or an id; not a path." : "The library is a name, like Documents, not a path.", nameof(SharePointSettings.Library));
            }
            else if (kind != SharePointKind.Embedded && SharePointNames.Problem(library) is { } problem)
            {
                yield return new ValidationMessage(problem, nameof(SharePointSettings.Library));
            }
        }

        if (signIn is SharePointSignIn.AppBrowser or SharePointSignIn.AppDeviceCode)
        {
            if (s.LoginHint is { } account && (!account.Contains('@') || account.Any(char.IsWhiteSpace)))
            {
                yield return new ValidationMessage("The account is a sign-in name like name@contoso.com.", nameof(SharePointSettings.Account));
            }

            var siteHost = kind == SharePointKind.Online && SiteAddress.TryParse(s.FirstSite, out var site, out _) ? site.Host : null;
            var embedded = kind == SharePointKind.Embedded;
            foreach (var message in CloudSettings.Check(s.Cloud, s.EffectiveCloud, s.Tenant, s.EffectiveClientId, siteHost,
                         embedded ? ContainerPermissions : SitePermissions, tenantRequired: embedded, embedded ? ContainerRegistrationExtra : ""))
            {
                yield return message;
            }
        }

        if (signIn == SharePointSignIn.Windows)
        {
            foreach (var problem in Common.WindowsAccount.Problems(s.IsWindowsCurrent, s.Username, s.Password, nameof(SharePointSettings.SignInMethod), nameof(SharePointSettings.Username)))
            {
                yield return problem;
            }
        }

        if (signIn == SharePointSignIn.WebSession && s.Browser is { } browser && !File.Exists(browser))
        {
            yield return new ValidationMessage("No browser at that path; leave it empty to find Edge or Chrome automatically.", nameof(SharePointSettings.BrowserPath), IsError: false);
        }

        if (s.WalkPerSite is < 1 or > 64)
        {
            yield return new ValidationMessage("Requests at a time per site must be between 1 and 64.", nameof(SharePointSettings.WalkPerSite));
        }

        if (s.Connections is < 1 or > 16)
        {
            yield return new ValidationMessage("Connections must be between 1 and 16.", nameof(SharePointSettings.Connections));
        }

        if (s.SpoolBelowMiB is < 0 or > 1024)
        {
            yield return new ValidationMessage("Spool files below must be between 0 (never) and 1024 MiB.", nameof(SharePointSettings.SpoolBelowMiB));
        }
    }

    /// <summary>
    /// Signs in the way the source will (a browser window or a device code for an app sign-in or a web session, none
    /// for a Windows account) and lists what the source would show. A Microsoft sign-in is kept in memory and a web
    /// session in its browser profile, so the source started from the same dialog does not ask again.
    /// </summary>
    public Task<TestResult> TestAsync(object settings, IProgress<string> progress, CancellationToken ct) => TestAsync((SharePointSettings)settings, progress, standIn: null, ct);

    /// <summary>The Test button, with a test's stand-in for Microsoft 365 and the browser in place of the real ones when it gives one.</summary>
    internal async Task<TestResult> TestAsync(SharePointSettings s, IProgress<string> progress, SharePointStandIn? standIn, CancellationToken ct)
    {
        if (s.Kind is not { } kind)
        {
            return new TestResult(false, SiteAddress.TryParse(s.FirstSite, out _, out var reason) ? "The address is not a SharePoint site or a container type id." : reason);
        }

        if (Mismatch(kind, s.EffectiveSignIn) is { } mismatch)
        {
            return new TestResult(false, mismatch);
        }

        try
        {
            return (kind, s.EffectiveSignIn) switch
            {
                (SharePointKind.Embedded, _) => await TestContainersAsync(s, progress, standIn, ct).ConfigureAwait(false),
                (_, SharePointSignIn.Windows) => await TestWindowsAsync(s, progress, ct).ConfigureAwait(false),
                (_, SharePointSignIn.WebSession) => await TestWebSessionAsync(s, progress, standIn, ct).ConfigureAwait(false),
                _ => await TestGraphSiteAsync(s, progress, standIn, ct).ConfigureAwait(false),
            };
        }
        catch (SignInRequiredException ex)
        {
            return new TestResult(false, ex.Message);
        }
        catch (VfsException ex)
        {
            return new TestResult(false, ex.Message);
        }
    }

    private static async Task<TestResult> TestGraphSiteAsync(SharePointSettings s, IProgress<string> progress, SharePointStandIn? standIn, CancellationToken ct)
    {
        SiteAddress.TryParse(s.FirstSite, out var site, out _);
        var cloud = s.EffectiveCloud;
        if (CloudSettings.NeedsOwnRegistration(cloud, s.EffectiveClientId))
        {
            return new TestResult(false, CloudSettings.OwnRegistrationNeeded(cloud, SitePermissions));
        }

        var app = await TestSignInAsync(s, SiteScopes, cloud, progress, standIn, ct).ConfigureAwait(false);

        // the store is not disposed: it would dispose the client, which the using here does
        using var graph = new GraphClient(app.Token, NullLogger.Instance, Service, handler: standIn?.Handler(), cloud: cloud);
        if (s.IsMultiSite)
        {
            progress.Report($"Signed in as {app.Username}; looking up {s.Sites.Count} sites");
            return await SitesAsync($"Signed in as {app.Username}.", GraphDocumentStore.ForSites(graph), s.Sites, ct).ConfigureAwait(false);
        }

        progress.Report($"Signed in as {app.Username}; looking up {site.Url}");
        var notFound = new TestResult(false, $"Signed in as {app.Username}, but {site.Url} was not found, or this account has no access to it.");
        try
        {
            var store = await GraphDocumentStore.ConnectAsync(graph, site, ct).ConfigureAwait(false);
            return store is null ? notFound : await LibrariesAsync($"Signed in as {app.Username}. {store.Description}", s.PinnedLibrary, store, s.IsRootSite, ct).ConfigureAwait(false);
        }
        catch (VfsException ex) when (ex.Error == VfsError.NotFound)
        {
            return notFound;
        }
    }

    /// <summary>The Test button's app sign-in: MSAL's, kept in memory for the source started next, or the stand-in's account.</summary>
    private static async Task<AppSignIn> TestSignInAsync(SharePointSettings s, IReadOnlyList<string> scopes, MicrosoftCloud cloud, IProgress<string> progress, SharePointStandIn? standIn, CancellationToken ct)
    {
        if (standIn is not null)
        {
            return new AppSignIn(standIn.Account, standIn.Token);
        }

        var signIn = MicrosoftSignIn(s, scopes, progress.Report, prompt: null, loadCache: () => EntraSignIn.RecentCache(s.EffectiveClientId, s.EffectiveTenant, s.LoginHint), saveCache: _ => { });
        progress.Report(cloud.IsGlobal ? "Signing in" : $"Signing in to the {cloud.Name} cloud");
        await signIn.SignInAsync(ct).ConfigureAwait(false);
        return new AppSignIn(signIn.Username, signIn.GetAccessTokenAsync);
    }

    private static async Task<TestResult> TestWebSessionAsync(SharePointSettings s, IProgress<string> progress, SharePointStandIn? standIn, CancellationToken ct)
    {
        SiteAddress.TryParse(s.FirstSite, out var site, out _);
        var siteUri = new Uri(site.Url);
        BrowserSessionHandler handler;
        string browser;
        if (standIn is not null)
        {
            handler = new BrowserSessionHandler(await standIn.Cookies(true, ct).ConfigureAwait(false), siteUri, c => standIn.Cookies(false, c), NullLogger.Instance, standIn.Handler());
            browser = standIn.BrowserName;
        }
        else
        {
            var session = WebSession(s, siteUri, NullLogger.Instance);
            if (!session.CanSignIn)
            {
                return new TestResult(false, NoBrowser);
            }

            var cookies = await session.SignInAsync(interactive: true, progress.Report, ct).ConfigureAwait(false);
            handler = new BrowserSessionHandler(cookies, siteUri, c => session.SignInAsync(interactive: false, progress.Report, c), NullLogger.Instance);
            browser = session.BrowserName;
        }

        // the client disposes the handler
        using var rest = new SharePointRestClient(siteUri, credentials: null, trustAnyCertificate: false, NullLogger.Instance, handler: handler);
        if (s.IsMultiSite)
        {
            return await SitesAsync($"Signed in with {browser}.", RestDocumentStore.ForSites(rest), s.Sites, ct).ConfigureAwait(false);
        }

        var store = await RestDocumentStore.ConnectAsync(rest, site, ct).ConfigureAwait(false);
        progress.Report($"Signed in to {store.Description}; listing the libraries");
        return await LibrariesAsync($"Signed in with {browser}. {store.Description}", s.PinnedLibrary, store, s.IsRootSite, ct).ConfigureAwait(false);
    }

    private static async Task<TestResult> TestWindowsAsync(SharePointSettings s, IProgress<string> progress, CancellationToken ct)
    {
        SiteAddress.TryParse(s.FirstSite, out var site, out _);
        var who = s.WindowsAccount;
        progress.Report(s.IsMultiSite ? $"Connecting to {s.Sites.Count} sites as {who}" : $"Connecting to {site.Url} as {who}");
        using var rest = new SharePointRestClient(new Uri(site.Url), s.Credentials(), s.TrustAnyCertificate, NullLogger.Instance);
        if (s.IsMultiSite)
        {
            return await SitesAsync($"Signed in as {who}.", RestDocumentStore.ForSites(rest), s.Sites, ct).ConfigureAwait(false);
        }

        try
        {
            var store = await RestDocumentStore.ConnectAsync(rest, site, ct).ConfigureAwait(false);
            progress.Report($"Connected to {store.Description}; listing the libraries");
            return await LibrariesAsync($"Signed in as {who}. {store.Description}", s.PinnedLibrary, store, s.IsRootSite, ct).ConfigureAwait(false);
        }
        catch (VfsException ex) when (SharePointRestClient.IsDenial(ex))
        {
            return new TestResult(false, Denied(who, ex, s.IsRootSite));
        }
        catch (VfsException ex) when (ex.Error == VfsError.AccessDenied)
        {
            return new TestResult(false, $"{ex.Message.TrimEnd('.')}. AnyFS tried to sign in as {who}.");
        }
    }

    private static async Task<TestResult> TestContainersAsync(SharePointSettings s, IProgress<string> progress, SharePointStandIn? standIn, CancellationToken ct)
    {
        s.TryGetContainerType(out var containerType);
        var cloud = s.EffectiveCloud;
        if (CloudSettings.NeedsOwnRegistration(cloud, s.EffectiveClientId))
        {
            return new TestResult(false, CloudSettings.OwnRegistrationNeeded(cloud, ContainerPermissions, ContainerRegistrationExtra));
        }

        var app = await TestSignInAsync(s, ContainerScopes, cloud, progress, standIn, ct).ConfigureAwait(false);
        using var graph = new GraphClient(app.Token, NullLogger.Instance, Service, handler: standIn?.Handler(), cloud: cloud);
        try
        {
            if (s.PinnedContainerId is { } id)
            {
                progress.Report($"Signed in as {app.Username}; looking up container {id}");
                await GraphDocumentStore.GetContainerAsync(graph, containerType, id, ct).ConfigureAwait(false);
                return new TestResult(true, $"Signed in as {app.Username}. Container {id} is there and active.");
            }

            progress.Report($"Signed in as {app.Username}; listing the containers");
            var containers = await GraphDocumentStore.ListContainersAsync(graph, containerType, ct).ConfigureAwait(false);
            if (containers.Count == 0)
            {
                return new TestResult(false, $"Signed in as {app.Username}, but Graph lists no container of type {containerType} for this account. It lists only containers the account is a direct member of, and nothing at all for an account without a OneDrive; a container's id in the Library setting works regardless.");
            }

            var names = string.Join(", ", containers.Select(c => c.Name));
            if (s.PinnedLibrary is { } pinned && !containers.Any(c => string.Equals(c.Name, pinned, StringComparison.OrdinalIgnoreCase)))
            {
                return new TestResult(false, $"Signed in as {app.Username}. No container named {pinned}; this account's containers of the type are: {names}.");
            }

            return new TestResult(true, $"Signed in as {app.Username}. {containers.Count} container{(containers.Count == 1 ? "" : "s")} of the type: {names}.");
        }
        catch (VfsException ex) when (ex.Error == VfsError.AccessDenied)
        {
            return new TestResult(false, $"Signed in as {app.Username}, but Graph refused: {ex.Message}. The application (client ID {s.EffectiveClientId}) must be registered on the container type with permission to read and write its containers, and the account must be a member of the container.");
        }
        catch (VfsException ex) when (ex.Error == VfsError.NotFound && s.PinnedContainerId is { } id)
        {
            return new TestResult(false, $"Signed in as {app.Username}, but there is no container {id} that this account can see.");
        }
    }

    /// <summary>
    /// The Test button's answer for a site: its libraries and, unless one library is pinned, its subsites, and at the
    /// tenant's root site how many other sites search finds (the first ten named).
    /// </summary>
    private static async Task<TestResult> LibrariesAsync(string what, string? pinned, IDocumentStore store, bool rootSite, CancellationToken ct)
    {
        var names = (await store.ListLibrariesAsync(null, ct).ConfigureAwait(false)).Select(l => l.Name).ToList();
        if (pinned is not null && !names.Any(n => string.Equals(n, pinned, StringComparison.OrdinalIgnoreCase)))
        {
            return new TestResult(false, $"{what} has no library named {pinned}; it has: {string.Join(", ", names)}.");
        }

        return new TestResult(true, $"{what} has {await SummaryAsync(store, null, names, pinned is null, rootSite, ct).ConfigureAwait(false)}.");
    }

    /// <summary>
    /// The Test button's answer for several sites, a line each: what each site that opens has, then the addresses that
    /// do not, with what SharePoint answered, as the source leaves them out (and tries them again now and then). It waits
    /// for them as the source's start does (<see cref="SharePointSource.WaitForLookupsAsync"/>). A success when at least
    /// one site opens, since the source then starts with it.
    /// </summary>
    private static async Task<TestResult> SitesAsync(string what, IDocumentStore store, IReadOnlyList<SiteAddress> sites, CancellationToken ct)
    {
        // a lookup still going when the answer is ready is called off
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            return await SitesAsync(what, store, sites, stop.Token, ct).ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async Task<TestResult> SitesAsync(string what, IDocumentStore store, IReadOnlyList<SiteAddress> sites, CancellationToken lookupsCt, CancellationToken ct)
    {
        var lookups = sites.Select(site => (Site: site, Lookup: SharePointSource.LookUpAsync(store, site, lookupsCt))).ToList();
        await SharePointSource.WaitForLookupsAsync([.. lookups.Select(l => l.Lookup)], SharePointSource.DefaultOpenWait, ct).ConfigureAwait(false);
        var results = lookups.Select(l => l.Lookup.IsCompleted
            ? (l.Site, l.Lookup.Result.Web, Problem: l.Lookup.Result.Problem?.Message)
            : (l.Site, Web: (WebInfo?)null, Problem: $"no answer in {SharePointSource.DefaultOpenWait.TotalSeconds:0} seconds (the source shows it when it answers)")).ToList();
        var opened = results.Where(r => r.Web is not null).Select(r => r.Web!).DistinctBy(w => w.Key, StringComparer.OrdinalIgnoreCase).ToList();
        if (opened.Count == 0 && lookups.Select(l => l.Lookup.Result.Problem).OfType<SignInRequiredException>().FirstOrDefault() is { } signIn)
        {
            ExceptionDispatchInfo.Throw(signIn);   // as for one site: the sign-in's own answer
        }

        var lines = new List<string> { what };
        var shown = 0;
        var webs = WebInfo.Listed(opened);

        // as the source shows them: the root site of the one server they are all on is the source's own, the others in it
        var root = sites.Select(s => (s.Scheme, s.Host)).Distinct().Count() == 1 ? webs.FirstOrDefault(w => w.IsRoot) : null;
        foreach (var web in webs)
        {
            try
            {
                var names = (await store.ListLibrariesAsync(web, ct).ConfigureAwait(false)).Select(l => l.Name).ToList();
                lines.Add($"{web.Name} ({web.Url}) has {await SummaryAsync(store, web, names, subsites: true, web.IsRoot, ct).ConfigureAwait(false)}.{WhereItShows(web, webs, root)}");
                shown++;
            }
            catch (VfsException ex)
            {
                lines.Add($"{web.Name} ({web.Url}): {ex.Message}");
            }
        }

        var left = results.Where(r => r.Problem is not null).ToList();
        if (left.Count > 0)
        {
            lines.Add(shown == 0 ? "None of the sites opens:" : $"Left out, as SharePoint does not open {(left.Count == 1 ? "it" : "them")} (tried again every few minutes):");
            lines.AddRange(left.Select(r => $"{SharePointSource.WhyNot(r.Site, r.Problem!)}."));
        }

        return new TestResult(shown > 0, string.Join("\n", lines));
    }

    /// <summary>"3 document libraries: a, b, c, and 2 subsites: x, y", and at a root site what search finds.</summary>
    private static async Task<string> SummaryAsync(IDocumentStore store, WebInfo? web, IReadOnlyList<string> names, bool subsites, bool rootSite, CancellationToken ct)
    {
        List<string> found = [];
        try
        {
            found = subsites ? (await store.ListSubsitesAsync(web, ct).ConfigureAwait(false)).Select(w => w.Name).ToList() : [];
        }
        catch (VfsException ex) when (ex.Error == VfsError.AccessDenied)
        {
            // as the source: an account that may not list the subsites still has the libraries
        }

        var also = found.Count == 0 ? "" : $", and {found.Count} subsite{(found.Count == 1 ? "" : "s")}: {string.Join(", ", found)}";
        if (subsites && rootSite)
        {
            try
            {
                var sites = (await store.ListSitesAsync(web, ct).ConfigureAwait(false)).Select(w => w.Name).ToList();
                if (sites.Count > 0)
                {
                    var shown = string.Join(", ", sites.Take(10)) + (sites.Count > 10 ? $" and {sites.Count - 10} more" : "");
                    also += $". Search finds {sites.Count} other site{(sites.Count == 1 ? "" : "s")} in the tenant, shown in a Sites folder: {shown}";
                }
            }
            catch (VfsException ex)
            {
                also += $". The tenant's other sites could not be listed through search: {ex.Message}";
            }
        }

        return $"{names.Count} document librar{(names.Count == 1 ? "y" : "ies")}: {string.Join(", ", names)}{also}";
    }

    /// <summary>The Microsoft sign-in for an app sign-in, as the settings describe it.</summary>
    /// <param name="attended">Whether a person asked for the sign-in; false (the host's own retry of a start) opens no browser and shows no code.</param>
    internal static EntraSignIn MicrosoftSignIn(SharePointSettings s, IReadOnlyList<string> scopes, Action<string> progress, Func<string, string, Task>? prompt, Func<byte[]?> loadCache, Action<byte[]> saveCache, Microsoft.Extensions.Logging.ILogger? logger = null, bool attended = true)
        => new(new SignInOptions(Service, s.EffectiveClientId, s.EffectiveTenant, s.LoginHint, s.Method, scopes, progress, prompt, loadCache, saveCache, Cloud: s.EffectiveCloud, Attended: attended), logger ?? NullLogger.Instance);
}

/// <summary>A SharePoint source of whichever kind its address is, signed in as its settings say (<see cref="SharePointPlugin"/>).</summary>
public sealed class SharePointSiteSource : SharePointSource
{
    private readonly SharePointSettings _settings;
    private readonly SharePointStandIn? _standIn;

    // who a source of several sites signed in as, where that is known, for what it says of the sites it could not open
    private string? _account;

    public SharePointSiteSource(SharePointSettings settings)
        : this(settings, standIn: null)
    {
    }

    /// <param name="standIn">A test's stand-in for Microsoft 365 and the browser (<see cref="SharePointStandIn"/>); null for the real thing.</param>
    internal SharePointSiteSource(SharePointSettings settings, SharePointStandIn? standIn)
    {
        _settings = settings;
        _standIn = standIn;
    }

    /// <summary>The site's id in Graph, for an app-signed-in Online site (for tests).</summary>
    public string SiteId => (Store as GraphDocumentStore)?.SiteId ?? "";

    protected override string? PinnedLibrary => _settings.PinnedLibrary;

    protected override int Connections => _settings.Connections;

    protected override long SpoolBelowBytes => (long)_settings.SpoolBelowMiB << 20;

    protected override string Target => _settings.Kind == SharePointKind.Embedded ? $"container type {_settings.FirstSite}"
        : _settings.IsMultiSite ? string.Join(", ", _settings.Sites.Select(s => s.Url)) : _settings.FirstSite;

    /// <summary>The tenant's root site (https://contoso.sharepoint.com, http://intranet) shows the tenant's other sites in a Sites folder.</summary>
    protected override bool ShowsOtherSites => _settings.IsRootSite;

    protected override IReadOnlyList<SiteAddress>? GivenSites => _settings.IsMultiSite ? _settings.Sites : null;

    protected override string? SignedInAs => _account;

    protected override bool KeepListings => _settings.KeepListings;

    protected override TimeSpan WalkEvery => TimeSpan.FromMinutes(Math.Max(0, _settings.WalkMinutes));

    protected override int WalkPerSite => _settings.WalkPerSite;

    private protected override Task<IDocumentStore> ConnectAsync(CancellationToken ct)
    {
        if (_settings.Kind is not { } kind)
        {
            throw new SourceFailedException(SiteAddress.TryParse(_settings.FirstSite, out _, out var reason) ? "The address is not a SharePoint site or a container type id." : reason, permanent: true);
        }

        var signIn = _settings.EffectiveSignIn;
        if (SharePointPlugin.Mismatch(kind, signIn) is { } mismatch)
        {
            throw new SourceFailedException(mismatch, permanent: true);
        }

        // the settings dialog checks this too, but a source edited by hand gets here unchecked
        if (_settings.IsMultiSite && _settings.PinnedLibrary is not null)
        {
            throw new SourceFailedException("With several sites each shows all its libraries; name one library only with one site.", permanent: true);
        }

        return (kind, signIn) switch
        {
            (SharePointKind.Embedded, _) => ConnectContainersAsync(ct),
            (_, SharePointSignIn.Windows) => ConnectWindowsAsync(ct),
            (_, SharePointSignIn.WebSession) => ConnectWebSessionAsync(ct),
            _ => ConnectGraphSiteAsync(ct),
        };
    }

    private void Progress(string message) => Context.ReportProgress(message);

    /// <summary>The Microsoft sign-in for an app sign-in, its cache in the source's secret store.</summary>
    private EntraSignIn MicrosoftSignIn(IReadOnlyList<string> scopes, CancellationToken ct)
    {
        var secrets = Context.Secrets;
        return SharePointPlugin.MicrosoftSignIn(_settings, scopes, Progress,
            prompt: (title, message) => Context.PromptAsync(new PromptRequest(PromptKind.YesNo, title, message), ct),
            loadCache: () => secrets.Get("msal-cache") is { } saved ? Convert.FromBase64String(saved) : null,
            saveCache: bytes => secrets.Set("msal-cache", Convert.ToBase64String(bytes)),
            Logger,
            attended: Context.Attended);
    }

    /// <summary>The app sign-in: MSAL's, its cache in the source's secret store, or the test's stand-in's account.</summary>
    private async Task<AppSignIn> SignInAppAsync(IReadOnlyList<string> scopes, MicrosoftCloud cloud, CancellationToken ct)
    {
        if (_standIn is { } standIn)
        {
            return new AppSignIn(standIn.Account, standIn.Token);
        }

        var signIn = MicrosoftSignIn(scopes, ct);
        Progress(cloud.IsGlobal ? "Signing in to Microsoft 365" : $"Signing in to Microsoft 365 in the {cloud.Name} cloud");
        try
        {
            await signIn.SignInAsync(ct).ConfigureAwait(false);
        }
        catch (SignInRequiredException ex)
        {
            throw new SourceFailedException(ex.Message, permanent: ex.Permanent, ex);
        }

        return new AppSignIn(signIn.Username, signIn.GetAccessTokenAsync);
    }

    private void RefuseWithoutOwnRegistration(MicrosoftCloud cloud, string permissions, string extra = "")
    {
        if (!Guid.TryParse(_settings.EffectiveClientId, out _))
        {
            throw new SourceFailedException("The client ID is not a GUID.", permanent: true);
        }

        // the settings dialog checks this too, but a source saved before (or edited by hand) gets here unchecked
        if (CloudSettings.NeedsOwnRegistration(cloud, _settings.EffectiveClientId))
        {
            throw new SourceFailedException(CloudSettings.OwnRegistrationNeeded(cloud, permissions, extra), permanent: true);
        }
    }

    private async Task<IDocumentStore> ConnectGraphSiteAsync(CancellationToken ct)
    {
        SiteAddress.TryParse(_settings.FirstSite, out var site, out _);
        var cloud = _settings.EffectiveCloud;
        RefuseWithoutOwnRegistration(cloud, SharePointPlugin.SitePermissions);
        var signIn = await SignInAppAsync(SharePointPlugin.SiteScopes, cloud, ct).ConfigureAwait(false);

        var graph = new GraphClient(signIn.Token, Logger, SharePointPlugin.Service, MarkDegraded, MarkHealthy, _standIn?.Handler(), cloud, MicrosoftPace.ForHost(site.Host), Context.UpstreamWatcher);
        if (_settings.IsMultiSite)
        {
            // the source opens the sites itself, and leaves out those that do not open
            _account = signIn.Username;
            return GraphDocumentStore.ForSites(graph);
        }

        Progress($"Looking up {site.Url}");
        GraphDocumentStore? store;
        try
        {
            store = await GraphDocumentStore.ConnectAsync(graph, site, ct).ConfigureAwait(false);
        }
        catch (SignInRequiredException ex)
        {
            graph.Dispose();
            throw new SourceFailedException(ex.Message, permanent: false, ex);
        }
        catch (VfsException ex) when (ex.Error == VfsError.AccessDenied)
        {
            graph.Dispose();
            throw new SourceFailedException($"{signIn.Username} has no access to {site.Url}", permanent: true, ex);
        }
        catch (VfsException ex)
        {
            graph.Dispose();
            throw new SourceFailedException($"{site.Url}: {ex.Message}", permanent: false, ex);
        }

        if (store is null)
        {
            graph.Dispose();
            throw new SourceFailedException($"{site.Url} was not found, or {signIn.Username} has no access to it", permanent: true);
        }

        Progress($"Signed in as {signIn.Username}");
        return store;
    }

    private async Task<IDocumentStore> ConnectContainersAsync(CancellationToken ct)
    {
        _settings.TryGetContainerType(out var containerType);
        var cloud = _settings.EffectiveCloud;
        RefuseWithoutOwnRegistration(cloud, SharePointPlugin.ContainerPermissions, SharePointPlugin.ContainerRegistrationExtra);
        var signIn = await SignInAppAsync(SharePointPlugin.ContainerScopes, cloud, ct).ConfigureAwait(false);

        // containers have no site host to go by: their pace is the account's
        var graph = new GraphClient(signIn.Token, Logger, SharePointPlugin.Service, MarkDegraded, MarkHealthy, _standIn?.Handler(), cloud, MicrosoftPace.For(signIn.Username ?? containerType.ToString()), Context.UpstreamWatcher);
        Progress($"Listing the containers of type {containerType}");
        try
        {
            var store = await GraphDocumentStore.ForContainersAsync(graph, containerType, _settings.PinnedContainerId, ct).ConfigureAwait(false);
            Progress($"Signed in as {signIn.Username}");
            return store;
        }
        catch (SignInRequiredException ex)
        {
            graph.Dispose();
            throw new SourceFailedException(ex.Message, permanent: false, ex);
        }
        catch (VfsException ex) when (ex.Error is VfsError.AccessDenied or VfsError.InvalidPath or VfsError.NotFound)
        {
            graph.Dispose();
            throw new SourceFailedException($"{signIn.Username} cannot reach the containers of type {containerType}: {ex.Message}. The application (client ID {_settings.EffectiveClientId}) must be registered on the container type, and the account must be a member of the container.", permanent: true, ex);
        }
        catch (VfsException ex)
        {
            graph.Dispose();
            throw new SourceFailedException($"container type {containerType}: {ex.Message}", permanent: false, ex);
        }
    }

    private async Task<IDocumentStore> ConnectWindowsAsync(CancellationToken ct)
    {
        SiteAddress.TryParse(_settings.FirstSite, out var site, out _);
        if (_settings.UsesCurrentLogon && !OperatingSystem.IsWindows())
        {
            throw new SourceFailedException("Give a user name and password: signing in as the current account works on Windows only.", permanent: true);
        }

        var rest = new SharePointRestClient(new Uri(site.Url), _settings.Credentials(), _settings.TrustAnyCertificate, Logger, MarkDegraded, MarkHealthy, watcher: Context.UpstreamWatcher);
        if (_settings.IsMultiSite)
        {
            _account = _settings.WindowsAccount;
            return RestDocumentStore.ForSites(rest);
        }

        Progress($"Connecting to {site.Url} as {_settings.WindowsAccount}");
        try
        {
            return await RestDocumentStore.ConnectAsync(rest, site, ct).ConfigureAwait(false);
        }
        catch (VfsException ex)
        {
            rest.Dispose();
            if (SharePointRestClient.IsDenial(ex))
            {
                throw new SourceFailedException(SharePointPlugin.Denied(_settings.WindowsAccount, ex, _settings.IsRootSite), permanent: true, ex);
            }

            var who = ex.Error == VfsError.AccessDenied ? $" (AnyFS tried to sign in as {_settings.WindowsAccount})" : "";
            throw new SourceFailedException($"{site.Url}: {ex.Message}{who}", permanent: ex.Error is VfsError.AccessDenied or VfsError.NotFound, ex);
        }
    }

    /// <summary>The name the web session's cookies are kept under among the source's secrets, between starts.</summary>
    internal const string WebSessionSecret = "sharepoint-web-session";

    // who signs in, as a kept sign-in is told apart by it: the browser profile's account, which the settings do not name
    private const string WebSessionWho = "web session";

    // keeps the web session's cookies as they are now, where the source has one
    private Action? _keepWebSession;

    public override async ValueTask DisposeAsync()
    {
        _keepWebSession?.Invoke();
        await base.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>The cookies a kept web session holds, those since expired left out; none where the text is no such list.</summary>
    private static List<SessionCookie> SessionCookies(string text, string host)
    {
        var jar = CookieJar.New();
        return CookieJar.Import(jar, text, host) <= 0 ? [] : [.. jar.GetAllCookies().Select(c => new SessionCookie(c.Name, c.Value, c.Domain, c.Path, c.Secure, c.HttpOnly))];
    }

    /// <summary>
    /// Whether SharePoint takes a kept session still: one request, of the site itself. Anything but its answer (a
    /// refusal, a page to sign in on, no answer at all) says no, and the browser is asked as it always was.
    /// </summary>
    private async Task<bool> StillSignedInAsync(IReadOnlyList<SessionCookie> cookies, Uri site, CancellationToken ct)
    {
        var jar = CookieJar.New();
        CookieJar.Add(jar, cookies);
        HttpMessageHandler handler = _standIn?.Handler() is { } standIn
            ? new CookieJarHandler(jar, UpstreamRequestsHandler.Around(standIn, Context.UpstreamWatcher))
            : UpstreamRequestsHandler.Around(new SocketsHttpHandler { CookieContainer = jar, UseCookies = true, AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All }, Context.UpstreamWatcher);
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(site.AbsoluteUri.TrimEnd('/') + "/_api/web?$select=Id"));
            request.Headers.Accept.ParseAdd("application/json;odata=nometadata");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.OK)
            {
                return true;
            }

            Logger.LogInformation("sharepoint: {Host} no longer takes the web session kept from the last run ({Status}); signing in with the browser", site.Host, (int)response.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            Logger.LogInformation("sharepoint: the web session kept from the last run could not be tried on {Host} ({Error}); signing in with the browser", site.Host, ex.Message);
            return false;
        }
    }

    private async Task<IDocumentStore> ConnectWebSessionAsync(CancellationToken ct)
    {
        SiteAddress.TryParse(_settings.FirstSite, out var site, out _);
        var siteUri = new Uri(site.Url);
        Func<bool, CancellationToken, Task<IReadOnlyList<SessionCookie>>> signIn;
        if (_standIn is { } standIn)
        {
            signIn = standIn.Cookies;
        }
        else
        {
            var session = SharePointPlugin.WebSession(_settings, siteUri, Logger);
            if (!session.CanSignIn)
            {
                throw new SourceFailedException(SharePointPlugin.NoBrowser, permanent: true);
            }

            signIn = (interactive, c) => session.SignInAsync(interactive, Progress, c);
        }

        Progress($"Signing in to {site.Host}");

        // The session kept at the last run first, tried by one request: while SharePoint still takes it the browser is
        // not launched. Every start of the program launched it once for each host to read the same cookies again, some
        // six seconds a host where the profile's sign-in held (the review of 21-Nov-2026, C2 and R9d).
        var kept = new KeptSignIn(Context.Secrets, WebSessionSecret, "sharepoint", Logger);
        var server = new Uri(siteUri.GetLeftPart(UriPartial.Authority));
        IReadOnlyList<SessionCookie>? cookies = null;
        foreach (var text in kept.Find(server, WebSessionWho))
        {
            if (SessionCookies(text, siteUri.Host) is { Count: > 0 } had && await StillSignedInAsync(had, siteUri, ct).ConfigureAwait(false))
            {
                Logger.LogInformation("sharepoint: {Host} still takes the web session kept from the last run; the browser is not launched for it", site.Host);
                cookies = had;
                break;
            }
        }

        if (cookies is null)
        {
            try
            {
                // with a window where a person asked for the start; the host's own retry signs in without one, or not at all
                cookies = await signIn(Context.Attended, ct).ConfigureAwait(false);
            }
            catch (SignInRequiredException ex)
            {
                throw new SourceFailedException(ex.Message, permanent: ex.Permanent, ex);
            }
        }

        BrowserSessionHandler? carried = null;
        void Keep()
        {
            if (carried is not null)
            {
                kept.Keep(server, WebSessionWho, CookieJar.Export(carried.Cookies));
            }
        }

        var handler = carried = new BrowserSessionHandler(cookies, siteUri, c => signIn(false, c), Logger, _standIn?.Handler(), watcher: Context.UpstreamWatcher, renewed: () =>
        {
            SignInRenewed();
            Keep();
        });

        // kept now, at each renewal, and as the source stops: SharePoint hands out a new session cookie as it goes
        Keep();
        _keepWebSession = Keep;
        var rest = new SharePointRestClient(siteUri, credentials: null, trustAnyCertificate: false, Logger, MarkDegraded, MarkHealthy, handler);
        if (_settings.IsMultiSite)
        {
            Progress($"Signed in to {site.Host}");
            return RestDocumentStore.ForSites(rest);
        }

        try
        {
            var store = await RestDocumentStore.ConnectAsync(rest, site, ct).ConfigureAwait(false);
            Progress($"Signed in to {site.Host}");
            return store;
        }
        catch (VfsException ex)
        {
            rest.Dispose();
            throw new SourceFailedException($"{site.Url}: {ex.Message}", permanent: ex.Error is VfsError.NotFound, ex);
        }
    }
}
