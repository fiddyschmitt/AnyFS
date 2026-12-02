# Changelog

## 0.3.0 (2026-12-02)

The release notes are in [docs/release-notes/v0.3.0.md](docs/release-notes/v0.3.0.md).

### Sources: nine new, and the others

- **3DX** (`3dx`, spec 7.6): a 3DEXPERIENCE platform's documents (3DSpace) as Mount3DX shows them, a folder per
  document revision ("Name Rev A (Title)") with its files by title, and `_link.url` and `_metadata.json` beside them
  ("Show _link.url and _metadata.json"). Listed through 3DSearch, several pages of results at a time ("Queries at a
  time"), each page's documents described in one request; the index is kept between starts. Sign-in: the platform's
  single sign-on in a browser of AnyFS's own (the web session, step for step as Mount3DX signs in), or a Windows
  account, as yourself or by name. Each download ticket is asked with a CSRF token just given; a file 3DX gives no
  ticket for is looked up afresh in its document, and a document 3DX fails to describe is passed over while the rest
  are listed. Read-only.
- **Outlook** (`outlook`, spec 7.7): three stores behind one source, told apart by the first field. A `.pst` or `.ost`
  path is read by **LibOutlook** (`src/LibOutlook`), AnyFS's own reader of Outlook's data files: positional reads, a
  mapping only where Outlook's lock bars them, the column stores of a 4 KiB OST, recurring series and their
  occurrences, a damaged heap read around. An email address is a mailbox on Exchange Online, through the web session
  (Outlook on the web's own service with the token it mints: no app registration) or an app sign-in and Microsoft
  Graph; an Exchange server's address is EWS over SOAP with a Windows account. Folders by year and month, a folder
  per item with `message.md`, `message.eml` (S/MIME mail as signed or encrypted; its Markdown from the decrypted
  message, the signature checked, with MimeKitLite and the CMS classes) and its attachments; contacts as `.vcf`,
  appointments as `.ics`; Address Books (the organisation's address lists through the web session, NSPI on an
  Exchange server). A mailbox's listing is kept between starts, a refresh syncs only the folders whose change marks
  moved, and "Count files on start" lists every message. Several items, and several attachments, in one request.
  **Detect** (Windows) offers classic Outlook's mailboxes and data files. Read-only.
- **GitLab** (`gitlab`, spec 7.8): a server, group or project from the address, on GitLab.com or self-managed. A
  server shows every project the account can see, as GitLab's Explore lists them, read in ranges of ids side by
  side. Each project's repository on its default branch, every branch and every tag (a tree read whole once at a
  commit, its folders stamped by the commit), its wiki and a group's, its issues and merge requests (a folder each:
  Markdown with the comments at the end of `issue.md`, the changes, the attachments), its pipelines with each job's
  log (asked for only when read) and artifacts (an archive read as it comes, a file in it found by its name), its
  releases with their notes and files. Sign-in: an access token, the web
  session (the server's own sign-in, SAML or OIDC included), or a Windows account through GitLab's Kerberos sign-in,
  as yourself or by name. The server's limits are kept to by its own RateLimit headers, a client's request goes ahead
  of the walk's, and the walk's pace is in the settings ("Requests a second", "Projects at a time"). Read-only.
- **Microsoft Teams** (`teams`, spec 7.9): the account's teams, channels and chats as Markdown, each conversation's
  whole history (earlier messages by month) with reactions, edits and deletions; `team.md`, `channel.md`, `chat.md`
  (who is in it, who started it, what is pinned), `calls.md`, `activity.md`, `groups.md` and `all-groups.md`; each
  channel's files, each post's and chat's attachments and inline images; meetings with `meeting.md` and their
  recordings. The web session only: the Teams web client runs in a browser of AnyFS's own, and the tokens it mints
  read Microsoft's Teams services (the chat service, the aggregator, the middle tier), with SharePoint's or Graph's
  for files. The cloud is found from the account (global, GCC High, DoD). Listings are kept across restarts, and a
  conversation is read only as far as it changed. Read-only.
- **Jira and Confluence** (`jira`, `confluence`, spec 7.10), Data Center: Jira's server, project, saved filter or
  board as a folder per issue (`issue.md` with its fields, description and comments, and its attachments), whole
  issues read as many at once as the server answers; Confluence's server, space or page as a folder per page (its
  Markdown, attachments and child pages) and each space's blog. A walk asks for the issues and pages that changed,
  and after a restart for what changed since the last run's read. Sign-in, as for Bitbucket and Bamboo: a personal
  access token, the web session, or a user name and password (Seraph's form, or the two-step verification login of
  Jira 10.2+ and Confluence 9.1+). Read-only.
- **Bitbucket** (`bitbucket`, spec 7.11) and **Bamboo** (`bamboo`, spec 7.12), Data Center: Bitbucket's server, project
  or repository as each repository's files on its branches and tags (a file kept by its content and read once,
  however many commits hold it) and its pull requests as Markdown with their diffs; Bamboo's server, project or plan
  as each plan's builds in Markdown with the jobs' logs and the artifacts they kept. After a restart a file opens from
  the kept listings without its folder being asked for. Read-only.
- **Artifactory** (`artifactory`, spec 7.13): a server, repository or folder, as the folders and files of its local,
  remote and virtual repositories, listed by AQL (a whole subtree in one query, a repository kept by its "changed
  since" stamp); a query whose answer breaks off or goes quiet is asked again. Sign-in: an access token (an identity
  token, an access token or an API key; a reference token's account asked of the access service), the web session
  (the server's own sign-in, then the code of JFrog's client sign-in, Artifactory 7.64+), a user name and password,
  or none. Read-only.
- **SharePoint**: a walk asks what changed (Graph's delta of a drive, the REST change log of a library) and lists
  those folders; the web session is kept between starts and the browser launched only when it has lapsed; an upload
  that fails is kept and tried again, in this run and the next, and one that can never land is told at the close; an
  upload in pieces that fails leaves the file that was there; a rename over a file replaces it in one move; a file
  changed since its folder was listed is read whole; Graph's download address is asked once, not at every read; a
  REST upload of 8 to 10 MiB is no longer left empty. The suites run against stand-ins of a farm and of a tenant
  (`tests/AnyFS.Sources.Tests/FakeSharePoint`).
- **Mirror and SSHFS**: Mirror counts 8 folders of a path and 8 paths at a time (`countThreadsPerPath`,
  `countPathsInParallel`), and a folder it may not read is an error. SFTP: a save that did not reach the server fails
  its close, a time set on a file still open holds after the close, a copy into a folder lists it once, a stat in a
  long folder asks about the one path, and a run's first calls go over the open connection while the others connect.
  Both remember a place that cannot be reached and try it again every ten seconds.

### Kept listings and walks

- **KeptListings** (SDK; SharePoint, GitLab, Teams, Jira, Confluence, Bitbucket, Bamboo, Artifactory): a slow
  source's folder listings, kept and filled by walks of its tree. They are held as bytes (about 90 B an entry) and on
  disk in a SQLite database (`listings.db`, Microsoft.Data.Sqlite), written as a walk goes, so a run closed part way
  resumes. A folder's stamp (a library's change token, a project's activity, a commit, a conversation's last
  message) keeps what has not changed; a walk told what changed below a stamped folder lists that and leaves the
  rest unread; a database that cannot be opened is put aside and the listings walked again.
- **Walks are the only check**: a kept folder is checked by the next walk and at no other time, a folder whose
  listing failed stays so until then, and a folder listed twice within five seconds is fetched afresh. "Count files
  on start" is the first walk; a source that counts itself is asked whenever it is on. A count has a row in the
  Operations tab for each folder it goes through, a bar on the tile where the source says how far it has got, and a
  total that is a lower bound where it left folders out.
- **What a source keeps of the answers** (`RequestCache`, Common) is bounded by what the answers weigh, 64 MB a
  source, as well as by their number; a long read puts its text by on disk (Confluence's spaces).
- **No caps that the settings do not say**: the fixed rates and connection counts of GitLab, the Atlassian products
  and Teams are gone, and each source's pace is a setting. The one pace kept is Microsoft 365's 10 requests a second,
  for SharePoint Online and now for Teams' requests to SharePoint and Graph.

### The window and the host

- **The Operations tab** (spec 11.5): every operation asked of a source, as it runs and for five seconds after, with
  its source, path, duration, detail and result; filters per source and by duration; "Asked of: AnyFS, Source,
  Either", with a row for each request a source sends to what is behind it (`ISourceContext.UpstreamWatcher`).
  `anyfs status --operations` reports the same.
- **The window**: a Detect button for plugins that can find their sources on the machine (`IDetectable`); a
  collection's sources grouped by type, then by name; the types' icons, drawn alone in their badges and in the Add
  dialogs' lists; Copy path beside Open containing folder; a bar that fills where a count's progress is known, and a
  small one beside the file count where it is not; a status that wraps; a clearer border in dark mode. Its calls into
  the engine do their work off its thread, its thread runs ahead of the sources', the garbage collector takes memory
  to be short only from 97% in use (`System.GC.HighMemoryPercent`), a hold-up of a quarter second is logged, and an
  exception on its thread is logged while the window goes on.
- **The host**: one AnyFS runs on a settings folder at a time (`state/anyfs.lock`; a second `anyfs serve` exits with
  3); what goes wrong with the settings as AnyFS starts is told to the person; settings and state files are written
  though another program holds them a moment; secrets are encrypted outside the secret store's lock. Collections and
  sources stop all at once; a change made while the engine starts finds it started or not; a source or mount that
  will not stop holds up no other change; a mount that failed to start is tried again; a count that throws leaves
  the source up. A person's call stops waiting for a server that sends nothing (`silenceLimitSeconds`, 60 by
  default, set in the source's dialog). Renaming a collection moves its mounts to the new name.

### Mounts

- **SMB is LibSmb** (`src/LibSmb`, spec 8.2): AnyFS's own SMB 2/3 server in C#, in the process, in place of
  the separate server (`scripts/go-servers.json` and its fetch script are gone). Dialects 2.0.2 to 3.0.2, NTLMv2 or
  guest, signing, compounding and Apple's macOS extensions; a connection's requests run side by side
  (`requestsAtATime`, 64) and slow ones go asynchronous; reads and writes of 64 KiB; one open's reads and writes in
  the order they came; a source that does not answer is an unreachable host. A drive letter Windows refuses as the
  mount starts is tried again; a port Windows calls forbidden is said to be taken. LibSmb is a NuGet package of its
  own, published by a `libsmb-v<version>` tag (`libsmb.yml`).
- **WinFsp**: a folder whose listing fails is an error, not an empty folder; an open only to look at a file opens
  nothing in the source; a file is looked up once for an open; an open that truncates a file cuts it; a query for one
  name asks about that name; a long listing is handed over in a time that goes with its length; what is open as the
  volume goes is closed; whether the driver is there is looked up once in five seconds.
- **FUSE**: a source that does not answer is `EHOSTDOWN`; a read that fails after its open is `EIO`.
- **WebDAV**: a folder's listing is written as it is made, and one broken off ends its answer so that the client is
  told; a request's path is decoded once; an XML body is refused past its limit, and one that is not well-formed is a
  400 at the root too; the root names no collection before sign-in; a copy that fails part way is given up.
- **FTP**: a login sees only the collections whose password it gave; a REST offset is for the transfer that follows
  it; a line over 8,192 bytes is answered; a transfer has one final reply; the idle timeout holds after a transfer;
  what no handler expected is answered and logged, and the session goes on.
- **HTTP**: an address the LAN reaches is warned of; a HEAD and a "not modified" open no file; a download reads a
  megabyte ahead (WebDAV's too).
- **Every mount**: a file is shown read-only only when it is read-only itself; a write that broke off is given up,
  not kept as far as it came; a file whose close fails is a warning in the log.

### Sign-ins

- **`AnyFS.Sources.Common`** (spec 7.0) holds what the sources share: the web session, Windows accounts, the cookie
  jar, the pace of requests, the answers kept, one loop that sends GitLab's, the Atlassian products', Artifactory's
  and Teams' requests, one JSON reader, HTML as Markdown in one place (where nesting cannot end the program).
  **`AnyFS.Sources.Microsoft365`** holds the Microsoft clouds, the app sign-in and the Graph client.
- **Web sessions**: one browser launcher and DevTools client; Firefox driven over WebDriver BiDi, and geckodriver
  carried in every build (`scripts/geckodriver.json`), so a Firefox sign-in downloads nothing; the Browser setting's
  browser, or a sign-in that says it is not there; nothing a WebDriver session starts outlives it, and a Browser
  setting naming Firefox no longer blocks the person's own Firefox. A session is kept between starts; only a start a
  person asked for shows a sign-in window, and a sign-in refused or left waits for Retry; a sign-in is made again by
  one shared renewal, kept by the source that made it, and taken by another source of the same host that starts just
  after; a sign-in goes to the server and to no other host.

### SDK

- `SdkInfo.SdkVersion` is 0.3.0: a 0.2 host refuses a plugin built against this SDK.
- New: `KeptListings` and `KeptListingsOptions`, with `ListingStore`, `SqliteListingStore`, `ListingCodec` and
  `TreeChanges`; `Walks`; `SafeNames`, the name maker behind the Atlassian, GitLab and Teams sources; `IDetectable` and
  `DetectedSource`; `IUpstreamWatcher` and `UpstreamRequestsHandler`; `UpstreamPatience`; `ReachMemory`;
  `HttpValidators`; `SourceCounters.EnterFolder`. `SourceBase` keeps a source's health (`MarkDegraded`, `MarkHealthy`,
  `Guard`).
- Changed: `ListingCache` finds the folders under one by a sorted index and has a `Version`; its refresh-window
  constructor and `ListAsync`, obsolete in 0.2, are gone. `SequentialReadAhead` keeps a fill for each place a handle
  reads at; `VfsFileStream` can read ahead and open its file when first read; `SpoolCache`'s cost at each open no
  longer grows with the files it holds, and a file of no bytes is answered as one. `docs/plugin-authoring.md` covers
  the new members a plugin uses.

### Build and the lab

- geckodriver for each runtime (`scripts/fetch-geckodriver.ps1`); CI caches WinFsp's installer and geckodriver by
  their pin files. MimeKitLite (MIT) and System.Security.Cryptography.Pkcs for S/MIME, Microsoft.Data.Sqlite for the
  listings database.
- Lab machines (`provisioning/`): an Exchange Server (`anyfs-ex-1`), a GitLab server (`anyfs-gitlab-1`), an
  Artifactory server (`anyfs-art-1`, JFrog Container Registry), and Jira and Confluence Data Center (`anyfs-atl-1`,
  which needs a licence key of your own). End-to-end rows for GitLab, and `tests/LibSmb.E2E`, LibSmb's own,
  with a slow source among its rows.

## 0.2.0 (2026-10-22)

The release notes are in [docs/release-notes/v0.2.0.md](docs/release-notes/v0.2.0.md).

### Milestone 6: SharePoint

- **SharePoint** (`sharepoint`, spec 7.3): one source for every kind of SharePoint, told apart by
  the address. A site under `.sharepoint.com` or `.sharepoint.us` is SharePoint Online, a container
  type's id is SharePoint Embedded's containers (each a drive, one pinned by name or by id), and any
  other address is SharePoint Server on the person's own network, by name or by address. Every kind
  shares one file-system half: ranged reads with spooling below a threshold, write-on-close uploads,
  renames, times, quota, SharePoint's name rules checked before any request. A site's subsites are
  in a `Subsites` folder beside its libraries (there when it has any; "Subsites (2)" where a library
  has that title), each named by the last part of its address and holding its own libraries and
  `Subsites`, listed when first opened; over the REST API a subsite's calls go to its own `_api`
  (subsites the account may open, `getsubwebsfilteredforcurrentuser`), over Graph to
  `sites/{id}/sites`; the Test button names them. At the tenant's root site (an address with no
  path) a `Sites` folder beside them holds the tenant's other sites, the site collections the
  account can open (`/sites/x`, `/teams/x`), found by SharePoint's search (`contentclass:STS_Site`;
  Graph's site search with the app sign-in) at the start and again at most every five minutes,
  each named as its address ends ("Ops (teams)" beside "Ops (sites)") and holding its own libraries
  and `Subsites`; a search that fails (a farm without a search service) leaves the folder out.
- **Several sites in one source**: the Site URLs setting takes one address per line. Each site is
  then a top-level folder, named as its address ends (a root site by its host; the rest of its path,
  or its server, in brackets where two would share a name), with its libraries, `Subsites` and, for a
  root site, `Sites`; a library is pinned only with one site. The sites share the one sign-in: a
  Windows account reaches sites on several servers, the web session one server, an app sign-in one
  Microsoft cloud. A site that does not open (the account refused, no site there, a server not
  answering) is left out: the log says why, and it is tried again every five minutes in the
  background, joining under a name clear of those shown once it opens. The start waits up to 15
  seconds for every site, then goes on as soon as one has opened, and a site still being looked up
  shows when it answers. Over the REST API a lookup makes two attempts and leaves the source's
  health alone, so a server that is down neither holds the start nor shows the source as degraded.
  The source fails only when none opens, for good when each was refused or is not there. The Test
  button waits the same way, gives a line per site that opens and lists the ones left out. The
  suggested name is the server they share (`acme.sharepoint.us`), none when they share none. An
  address deeper than a site now finds its site: a subsite under `/sites/x` is kept, and a page,
  view, list or well-known library after the site is cut; since SharePoint answers a library's or a
  folder's address with 404, connecting steps back a name at a time to the site that answers. The
  addresses are stored one per line, trimmed, each once, in alphabetical order (the SDK's new
  `ISourcePlugin.NormaliseSettings`). With the root site of the one server they are on among them,
  the root site is the source's own (no folder named after the server) and the others go where
  they belong: a site collection's own site in its `Sites` folder, a subsite in its `Subsites`
  folder, as SharePoint says (REST's `_api/site` against the site's address, Graph's
  `siteCollection` facet). A site given shows once, where the enumeration puts it: one the root
  lists anyway, or one below a site that shows (a subsite of a site search found), is left to its
  place, found by listing subsites down from the site above it, so one below a site the account may
  not list still shows; without the root, a site below another given one is no folder of its own.
  The Test button says where each shows.
- **A site's pages** (the Site Pages library) show in a `Site Pages` folder as Markdown, read-only:
  `Page.aspx` is `Page.aspx.md`, the page's full address on the first line, then its title as a
  heading and its body from the HTML SharePoint keeps it in (`CanvasContent1` for a modern page,
  `WikiField` for a wiki page), web parts by the text SharePoint renders of them for search,
  addresses made absolute. Over REST the folder's listing carries every page's content in one
  request; over Graph, which keeps Site Pages out of a site's drives, its drive is found through the
  site's lists. Converted with ReverseMarkdown (MIT) over AngleSharp (MIT): MarkItDown's .NET ports
  carry cloud SDKs and image libraries for other formats. Over REST the pages in a site's own folder
  (a classic site's `default.aspx`, its landing page) show beside its libraries the same way,
  rendered by SharePoint and made Markdown from the page's main area; one that forwards elsewhere (a
  modern site's) is left out. An account that may only read a site may not list that folder: there
  `default.aspx` is looked for by name.
- **Library names**: a library shows by its title, and a title may hold what a name cannot
  (`Health / Safety`): each of `" * : < > ? / \ |` shows as its full-width look-alike
  (`Health ／ Safety`), a trailing dot as `．`, trailing spaces and control characters dropped; a
  changed name takes a number where another has it. Containers' names go the same way.
- **Kept listings** (SharePoint, on by default, "Keep folder listings"): folders are answered from
  what the source last saw; a folder a client lists twice within five seconds (refresh pressed) is
  listed afresh; and the source walks every site and folder in the background, at the start (which
  is the count of "Count files on start") and every 30 minutes after ("Walk every folder every
  (minutes)"), every site at once, four folders of each at a time. Off, listings are kept for two
  seconds as before.
- **Pace** (SharePoint Online): requests to a tenant go at 10 a second on average, up to 100 at
  once after a quiet spell (a token bucket, `System.Threading.RateLimiting`), from every source and
  worker together, inside the published default of 3,000 requests in 5 minutes a user; a throttled
  answer (429 or 503 with Retry-After) holds every request to the tenant until it has passed, as
  Microsoft asks of a client with many threads. SharePoint Server is not paced.
- **Sign in with** (Automatic by default; a sign-in that cannot serve the address, such as a Windows
  password for Microsoft 365, is caught in the settings): an *app sign-in*, browser or device code,
  with the shipped app registration or the organisation's own (MSAL, the cache in the source's
  secret store), then Microsoft Graph (one PUT up to 4 MiB, upload sessions in 10 MiB pieces above,
  Graph's error codes mapped); a *web session*, for an organisation that allows no app
  registration, where the person signs in in Edge or Chrome opened by AnyFS with a profile of its
  own, the session's cookies go to SharePoint's REST API, and a headless browser renews them while
  Microsoft's sign-in lasts (one browser per profile at a time, a browser left open on it closed
  first; a closed window or a Defender for Cloud Apps proxy named, and the source then waits for
  Retry). It renews only when the session has lapsed: SharePoint Online refuses a signed-in account
  what it may not open exactly as it refuses a lapsed session (403, `X-Forms_Based_Auth_Required`),
  but then sets a new session cookie, so a refusal that does, or one older than a request since
  answered, passes through; and never twice within two minutes. Where AnyFS cannot reach the
  browser's DevTools port itself (Edge's or Chrome's RemoteDebuggingAllowed or UserDataDir policy,
  or no port opening), the sign-in goes through
  Selenium WebDriver instead, as Mount3DX's does: the default browser first, then Firefox, Chrome and
  Edge, each with a profile of AnyFS's own; a *Windows account* (NTLM or Kerberos; a user name and password, or the
  current logon on Windows, which *Windows account, as yourself* names outright and asks nothing for: a smartcard
  or Windows Hello sign-in passes through) for SharePoint Server through the REST API. A refused sign-in says what
  the server asks for (Negotiate, NTLM, a sign-in in a browser) or where it sends the request, and which Windows
  account AnyFS tried; a site that takes the sign-in but refuses the account (SharePoint's "Access denied", a 401 for
  a Windows sign-in) says so instead, as whom, and at the server's root that everything shown there is listed
  through the root site, so a site the account may open is the address to give. The REST store uploads in
  chunks through `StartUpload`/`ContinueUpload`/`FinishUpload` and sets times through a
  client-object-model request (`UpdateOverwriteVersion`), which SharePoint honours for site
  collection administrators.
- **The US Government cloud** (GCC High): app sign-ins go to `login.microsoftonline.us` and
  `graph.microsoft.us` for a site under `.sharepoint.us` or a tenant under `.onmicrosoft.us`, and a
  Cloud setting overrides; an app sign-in there needs the organisation's own registration, since
  AnyFS's exists only in the global cloud, so Automatic takes the web session until its client ID is
  given. Sign-in refusals say which setting to fix and stop the source instead of retrying.
- **The lab farms** (`provisioning/sharepoint/`, `provisioning/windows/dc-*.ps1`, `sp-*.ps1`): a
  domain controller and two one-server farms on SQL Server 2022 Developer, SharePoint Server
  Subscription Edition on Windows Server 2022 (`anyfs-sp-1`) and SharePoint Server 2019 on Windows
  Server 2019 (`anyfs-sp-2`), built by SharePointDsc from pinned images
  (`scripts/fetch-sharepoint.ps1`), with the restarts the build needs driven by the Vagrantfile; the
  shipped app registration (`register-app.ps1`) and the sandbox tenant's Embedded rig
  (`embedded-rig.ps1`) as scripts.
- **E2E**: a collection pair per lab farm on every host (`sharepoint`, `sharepoint2019`, each with a
  `-ro` twin), the fixture seeded through the source; `ANYFS_E2E_COLLECTIONS` selects collections.
- **Count files on start** lists several folders at a time: the host's walk, for every source that
  is not `ICountable`, keeps 8 listings in flight through the SDK's new `TreeCount`, and SSHFS's own
  count uses the same helper with its SFTP listing (a SharePoint site's walk went from 4.3 s to 1.2 s
  on the test site's small tree).
- **SDK**: `ListingCache.Kept` keeps a listing until it is listed afresh, `ListAsync` takes a
  client's second listing within `refreshOnRepeat` as refresh pressed, `RefreshAsync` lists a folder
  for a walk; a listing's time now counts from when it arrived, not when it was asked for (a folder
  slower to list than its TTL was stale on arrival, so every stat in it listed it again: a 24-thread
  search read 108 files of a 5,000-file SharePoint folder in ten minutes before, 1,000 in 15 s
  after); a write or invalidation while a folder is being listed applies to that listing.
  `SpoolCache` and `RandomAccessOverStream` fail a download that sends nothing for 60 s, and a spool
  whose download failed is let go, so the file opens again; `ISourcePlugin.NormaliseSettings` tidies
  a plugin's settings before they are stored. `SdkInfo.SdkVersion` is 0.2.0: a 0.1 host refuses a
  plugin built against this SDK. `ListingCache.Update` corrects one cached entry in
  place after a source's own write;
  `SequentialReadAhead`, the per-handle read-ahead the WinFsp mount had, as a helper for mounts;
  `ISettingVisibility`, for a plugin whose fields depend on what has been entered (the window's
  form asks it after every change and hides what it rules out; Test now waits up to ten minutes,
  for a sign-in in a browser window); `SettingAttribute.Primary` and `ISourcePlugin.SuggestName`:
  the Add source dialog asks the setting that says what the source is first, above the name, and
  fills the name (and so the path) from it until the person types one (SharePoint's Site URLs give
  "contoso.sharepoint.com Team" for `https://contoso.sharepoint.com/sites/Team`, and the host alone
  for a root site or for several sites on one server); editing a source whose name is still the
  derived one keeps it in step, and on
  edit the path follows the name while it is the default one for the name.
- **WinFsp 2026 Beta 5** (2.2.26286) is the bundled driver, with `winfsp.net` 2.2.26286 (the
  prefix-only mount's reflection finds the same internals, byte for byte). Its network provider
  accepts a connection to a share no launcher manages (WinFsp commit f021496), which 2.1's refused:
  on a PC with nothing else answering for the share (Dokan's network provider does), Explorer could
  not open `\\anyfs\<collection>` itself and programs that look a path up through the shell (Paint,
  Open dialogs) could not open files below it. Checked in the lab's Windows VM, 2.1 then the beta. A
  2.1 install now shows **Upgrade WinFsp driver** on the tile.
- **A failure stays with its request**: WinFsp logs an exception that leaves a callback and its
  cleanup, close and directory listings catch their own; the mount runs 64 dispatcher threads, not one
  per processor (each request holds its thread until the source answers); the SMB bridge drops its
  kept handle after a failed read and answers anything unexpected with a 500 and its message; FUSE's
  statfs catches everything; an FTP session's failure is logged; an exception nothing caught goes to
  the log (GUI and `anyfs serve`); a source edited straight after it was added no longer fails with a
  NullReferenceException (a race in the source runner's start).
- **SMB**: the VFS endpoint keeps read handles between `/read` requests (`ReadHandles`); the bundled
  server gets a minute to start, not 15 s (its first launch on a freshly booted Windows machine).
- **FUSE**: per-handle read-ahead through `SequentialReadAhead` (the kernel's 128 KiB reads cost a
  round trip each on a slow source); WinFsp uses the same helper.
- **Sources that upload on close**: a pending file answers stats, listings, reads, times, deletes and
  renames itself until the upload lands (Windows opens files for their attributes alone and posts the
  close without waiting).
- **Publishing**: `System.Net.Security.UseManagedNtlm` on, for NTLM from Linux without the
  gss-ntlmssp plugin (on in macOS builds too, untested there so far). Selenium Manager rides in the
  single-file build as a native file (3.7 MB on Windows), for the web session's WebDriver fallback.
  ReverseMarkdown and AngleSharp add 1.4 MB; the trimmer keeps ReverseMarkdown whole, since it finds
  its tag converters by reflection. `System.Threading.RateLimiting` (MIT, the .NET runtime's) paces
  SharePoint Online.

## 0.1.1 (2026-10-17)

The release notes are in [docs/release-notes/v0.1.1.md](docs/release-notes/v0.1.1.md).

- **portable-smb-server 0.4.2** bundled (`scripts/go-servers.json`): a performance release of the
  SMB server (faster message signing, pipelined writes, one gathered write per response, zero-copy
  reads); its SMB behaviour and the VFS contract are unchanged. Retested with the unit suite, the
  trimmed smoke test and the E2E SMB rows on the Windows, Linux and macOS hosts from every client.

## 0.1.0 (2026-10-16)

The first release: everything below, from milestone 1 to the end of milestone 5. The release notes
are in [docs/release-notes/v0.1.0.md](docs/release-notes/v0.1.0.md).

### Milestone 5: the lab, the E2E matrix, release workflow, `plugin check`, the SDK package

- **The test lab** (`provisioning/`, spec 16.2): `settings.yml`, a Vagrantfile for the VirtualBox
  VMs (`anyfs-debian-2` the upstream at 192.168.0.96, `anyfs-debian-1` the Linux host at .95,
  `anyfs-win11-1` the Windows host at .99), `ansible_local` for the Linux machines (Debian kept
  current, the test account, the lab key, cifs/davfs2/curl/lftp clients; the upstream's sshd with
  passwords and keyboard-interactive, a Samba share of the fixture and a key pair for the SSHFS
  source; fuse3 on the host), a PowerShell provisioner for Windows (OpenSSH, the pinned WinFsp
  installer checked against `scripts/winfsp.json`, the WebClient service with its file-size cap
  lifted, RunRemote, autologon), and the macOS VM on the Mac mini through `mac.ps1`/`macos/` (tart,
  a pinned MAC address, TCP segmentation offload off). Each machine runs a smoke test after every
  up/provision; `check.ps1` runs them all over the LAN; `publish.ps1` builds anyfs per runtime,
  `MakeTree` and the sample plugin into the shared `publish\` folder.
- **The E2E suite** (`tests/AnyFS.E2E`, MSTest over SSH.NET, reading `settings.yml`): per host OS,
  anyfs is deployed once with a collection per source (the local Mirror, the SSHFS source on the
  upstream, on Windows the Mirror of the upstream's Samba share) and its read-only twin, every
  mount provider of the OS on each; a row is (collection × mount × client) and checks the listing
  against the fixture (names, unicode, spaces, a 204-character name, nesting, an empty folder, the
  5,000-file folder), the 1 KiB / 1 MiB / 200 MiB hashes with a throughput floor, three ranged
  reads, the write round trip (refused on the read-only twin), eight concurrent readers and, over
  HTTP, `curl -C -` and `wget -c` resumes. Also: counts reach the fixture, a prompt-needing source
  fails cleanly headless, the sample plugin loads in the trimmed build, an upstream outage degrades
  then recovers, and the log has no errors. An unreachable machine makes its rows Inconclusive.
- Two things the lab's first runs caught: FTP names are UTF-8 for every client (the server's default
  was ASCII until a client sent `OPTS UTF8 ON`, which curl, wget and lftp never do, so a name like
  `ünïcödé ✓ 日本語.txt` listed as question marks); and a folder could not be created at the root of a
  collection whose source sits at an empty path over FUSE or WebDAV (the write check refused the
  root as a layout folder while the create path accepted it, so SMB, which asks nothing first,
  worked and the others got "permission denied").
- **Secrets in the settings files**: a secret property found in `sources.json` or
  `collections.json` at load moves into the secret store and the file is rewritten without it (as
  Import already did), so scripts can hand anyfs a password.
- **`anyfs plugin check <dll>`** (spec 14.1): the SDK version against the host's, every framework
  assembly the DLL references against the guaranteed set the trimmed host keeps (one outside it
  fails: the host doesn't carry it and a plugin can't ship one), other references against the files
  beside the DLL, then the DLL loaded as the host loads it, its plugin types, and each settings
  class described, defaulted, round-tripped through JSON and validated. PASS/WARN/FAIL lines, exit
  1 on a FAIL. The guaranteed set now lives in `GuaranteedFramework` with a test holding it to the
  App project's roots and the docs.
- **SDK packages**: `AnyFS.Sdk` and `AnyFS.Sdk.Testing` pack with a README, tags, SourceLink and
  symbol packages (`scripts/pack.ps1`); `docs/plugin-authoring.md` gained "Getting the SDK" and
  "Checking a plugin".
- **Release workflow** (`.github/workflows/release.yml`): a `v*` tag publishes the five runtimes
  (trimmed, smoke-tested where the runner can run them), packs the SDK, and creates the GitHub
  release with one bare executable per runtime (`anyfs-win-x64.exe`, `anyfs-linux-x64`, ...; no
  archive, so nothing to unpack), the packages and `SHA256SUMS.txt`; the packages go to
  NuGet.org when `NUGET_API_KEY` is set. `build.yml` now fetches the bundled tools before
  publishing, and `scripts/publish.ps1` takes `-Version`. The smoke script runs `plugin check` on
  the sample plugin.
- **WinFsp read-ahead**: the Windows rows of the lab showed a 4 KB sequential reader (Get-FileHash)
  getting 17 MiB/s through a WinFsp mount on the VM, one round trip to the source per read, because
  WinFsp passes application reads through as they are (its full caching mode was tried and rejected:
  it served a file's old contents after the source changed). A handle that reads on from where it
  stopped now gets 1 MiB from the source at a time; nothing outlives the handle. The Windows lab
  machine moved to 192.168.0.99 (`settings.yml`), the Windows provisioner and smoke test lost two
  PowerShell slips (`$msi:` in a string, a DWORD compared with the Int32 `0xFFFFFFFF`), and the E2E
  Windows client escapes its commands for Win32-OpenSSH, writes UTF-8, stores the Samba credential
  through RunRemote and treats a late RunRemote acknowledgement as what it is.
- **The FTP mount is AnyFS's own server now** (`src/Mounts/Ftp/FtpServer.cs`, `FtpSession.cs`); the
  FubarDev.FtpServer library is gone, with its package, its trimming roots and the Newtonsoft.Json
  pin it dragged in. RFC 959 with UTF-8 names, FEAT, REST, SIZE, MDTM, MLSD/MLST, STAT, EPSV/EPRT and
  PORT (to the client's own address only), APPE, ABOR during a transfer, a passive port range
  handed out round robin, 1 MiB reads and 256 KiB writes against the collection's tree, the same
  settings, logins and root of collections as before; listings no longer carry `.` and `..`. New
  unit tests: active mode with MLSD facts and MDTM, eight concurrent readers, APPE and REST before
  STOR, ABOR mid-transfer. The library dropped connections under concurrent downloads on the lab's
  slow Windows VM with a null reference inside its RETR handler, copied files to the data
  connection a few KB at a time, and has had no release since 2021.
- **portable-smb-server 0.4.0** (`scripts/go-servers.json`): a lookup by name is one stat instead
  of a listing of the whole folder, and Apple's SMB2 extensions are answered (the `AAPL` create
  context, ReadDirAttr entries), so macOS, which resolves every entry of a folder by name, lists
  the lab's 5,000-file folder from a remote anyfs in about 8 s with or without attributes where
  it never finished within two minutes before (Samba without `vfs_fruit`: 10 s and 48 s from the
  same Mac). The ten Mac-over-SMB rows that failed by timeout pass.
- **Every lab machine is a client of every host**: the E2E rows reach each host's mounts from the
  host itself, from the Linux upstream, and now from the Windows and macOS machines too (Windows
  `net use /TCPPORT` and WebClient against the Linux and Mac hosts, `mount_smbfs` and
  `mount_webdav` against the Linux and Windows hosts, curl from all); a machine that is down makes
  its rows Inconclusive. 194 rows in all (Linux 68, Windows 78, macOS 48) instead of 122.
- The FTP library's own debug log (each command, connection and data channel event) now reaches
  `anyfs.log` at debug level; it was cut off at warning. The lab's concurrent-reader rows from the
  Windows machine saw sporadic control-connection resets under eight simultaneous downloads, once
  with a `NullReferenceException` inside the library's RETR handler, and those lines are what a
  diagnosis needs.
- **FTP downloads read the source 1 MiB at a time**: the Windows rows' Mirror of the upstream's
  Samba share served 3.5 MiB/s over FTP against 23 over HTTP, because the FTP library copies a file
  to the data connection a few KB at a time and each piece was a round trip to the share. The
  stream handed to it is now buffered.
- **One unpacked SMB server per version**: the bundled portable-smb-server is written to
  `cache/mount-providers/smb/portable-smb-server-<hash>` and shared by every SMB mount (it used to
  be one copy per mount under `state/mounts/<id>/bin/`, and nothing removed old versions); copies
  of other versions, and the temporary file of a write that never finished, are deleted when a
  new one lands, except a copy an older anyfs is still running, which goes next time. The SDK's
  `IMountContext` gained `ProviderCacheDirectory` for files a provider's mounts can share;
  `TestMountContext` shares it between contexts built with `shareWith`. The smoke test checks
  that exactly one copy is there.
- **The same for anyfs's own unpacked files**: the single-file host unpacks the native libraries
  (Skia, HarfBuzz, ANGLE) into `%TEMP%\.net\anyfs\<build>\` (`~/.net/anyfs/` on Linux and macOS)
  and never removes a previous build's folder, so every build a user ran left 18 MB behind. At
  start-up anyfs now deletes the other builds' folders, except one a running anyfs has loaded and
  one written in the last ten minutes (an anyfs still starting); the host puts a deleted folder
  back the next time that build runs. The WinFsp plugin's copy of `winfsp-msil` under
  `%LOCALAPPDATA%\AnyFS\winfsp` likewise loses the copies of other versions when a new one lands.
  (Having the host unpack portable-smb-server beside those libraries was tried and rejected: the
  folder is temp, which Storage Sense empties, carries no execute bit, and is reachable only
  through an undocumented runtime property.)
- **portable-smb-server 0.4.1** (`scripts/go-servers.json`): conformance fixes for the operating
  systems' own clients, found by its new client rig: a signed compound request (the `-o sign`
  Linux mount, Windows and macOS mounts) is verified as received instead of being refused; a
  Windows truncate (`FileAllocationInformation`) is accepted; removing a non-empty folder from
  Windows reports it non-empty instead of succeeding; a case-only rename is allowed; `QUERY_INFO`
  honours the caller's buffer length (Windows' `GetFileInformationByHandle` over the mount); and
  `CLOSE` returns the attributes macOS asks for. Nothing changes in the VFS contract. The lab's 46
  SMB rows and the 15 per-host checks pass on all three hosts, in the same times as with 0.4.0.
- **E2E row selection**: `ANYFS_E2E_MOUNTS` and `ANYFS_E2E_CLIENTS` (comma-separated) narrow the
  matrix to some mounts or clients, since a test-name filter cannot reach rows that are expanded
  at run time; the SMB retest above took 35 minutes instead of two hours.

### Milestone 4: SSHFS, prompts, Import/Export

- **SSHFS** source (type `sshfs`, folder `sshfs`) over SSH.NET 2026.0.0: a remote root (`/`, `~`
  or any absolute path) served through SFTP with up to 16 pooled connections (open files spread
  across them), ranged reads, listings cached for two seconds, writes (create, delete, rename
  with replace through `posix-rename@openssh.com`, truncate, modified time), `statvfs` for free
  space. Symbolic links show as what they point at (dangling ones as empty files), dot names are
  hidden, files nobody may write are read-only. A dropped connection is retried once on a fresh
  one and the source is Degraded until something succeeds.
- **Logins and prompts**: key file (asking for the passphrase when the key is encrypted and none
  is stored), password, then keyboard-interactive, whose prompts are answered with the saved
  password once and otherwise reach the user through the existing prompt dialog or the console
  (two-factor codes, PINs); declined or headless without a console, the source fails with "Needs
  input" and waits for Retry. Host keys are trusted on first use and pinned per algorithm in the
  source's state; a changed key fails the source naming both fingerprints.
- **Import... and Export...** on the All sources tab: Export writes the ticked sources to a
  `sources.json`-shaped file without secrets; Import merges by id (a clash asks replace, keep or
  import as a copy), keeps names unique, moves any secrets a hand-written file carries into the
  secret store, and starts what it added.
- SDK/App: `IDialogs` gained a save-file picker and a multi-option question; `SourceTransfer`
  (Core) reads and writes the shared file; `ImportSourcesAsync`/`ExportSources` on the engine.
- `tests/fixtures/sshfs-fixture.sh` makes the tree the live SSHFS tests expect; they run when
  `ANYFS_TEST_SSH_HOST` (and friends) point at a server and are inconclusive otherwise.
- SSHFS against a Windows OpenSSH server: the drives it lists at `/` as `C:`, `D:` (names no
  Windows mount can show) appear as folders `c`, `d`, and `C:\Users` is accepted as a root.
- SSHFS "Count files on start" is the source's own parallel walk (four folders per connection at
  once, links counted but not followed) instead of the host's one-at-a-time walk; symbolic links in
  one listing are resolved several at a time.
- Counts and stats use tabular figures (Inter's `tnum`), so a changing number no longer shifts the
  text around it.
- "Count files on start" for a source without its own count (the host's folder-by-folder walk) no
  longer pauses between folders. The status while counting is just "Counting files": the number is
  the count shown under it.
- SMB on Windows: "Open containing folder" now drops any cached connection to the server first, so a
  mount whose password you changed opens with the new password instead of failing with "the user
  name or password is incorrect" (Windows had kept the old credentials; a reconnect over them fails
  with error 1219). `MountOpenAction.Command` gained an optional best-effort `Reset` step for this,
  and the opener closes the command's stdin so a `net use /delete` never waits on a prompt.
- WinFsp: `winfsp.net` is pinned to the bundled driver's major.minor and the build fails when they
  drift (NuGet's newest, 2.2.x, is the WinFsp 2026 beta; it refuses the 2.1 driver at load with
  "incorrect dll version"). A driver older than the build needs shows the reason and an **Upgrade
  WinFsp driver** button (the same silent install); a failure to load the .NET layer is reported in
  words instead of a reflection stack. ARM64 Windows is detected (`winfsp-a64.dll`).
- The published single-file `anyfs.exe` could not mount WinFsp at all: the .NET layer reads its own
  file version through `Assembly.Location`, which is empty inside a bundle. The bundle now leaves
  `winfsp-msil` out and the WinFsp plugin hands the runtime its own copy, written once per user
  under `%LOCALAPPDATA%\AnyFS\winfsp`; `scripts/smoke.ps1` mounts WinFsp on Windows so this stays
  covered.

### Fixes after milestone 3

- Add source: a filter box above the source types matches the name, the description and the type
  id, for when there are hundreds of them.
- Add mount: the same filter box plus two pills. **High performance** keeps the native and
  network-tier providers (WinFsp, FUSE, SMB); **No admin** hides providers that need something
  installed as administrator first (WinFsp without the driver, FUSE without libfuse3), through the
  new optional `IMountProviderPlugin.NeedsAdministrator`.
- Counting files is nominal: a source that is enumerating shows green, and the collection's status
  says "counting files".
- Collections tab: the Sources and Mounts box starts level with the first collection tile, so it
  reads as part of the selected collection.
- All sources: the tiles are up to 560 px wide.
- Stats: the per-collection table drops a collection when it is deleted (and, at start, any that
  was deleted while anyfs was not running); a rename keeps its counters under the new name; the
  "A file is served when a handle..." line is gone.
- `scripts/go-servers.json` carries the SHA-256s of the portable-smb-server v0.3.0 release, so
  `scripts/fetch-go-servers.ps1` now verifies every binary it downloads.
- Stats: the per-collection breakdown is a table (bordered, shaded two-row header, a row for every
  collection whether it has served anything or not).
- Status bar: the settings path beside **Open log** is gone.
- SMB: a **Drive letter** box (Windows only) maps the letter to the share while the mount runs
  (`net use X: \\<host>\<collection> /TCPPORT:<port>`), Open opens the letter, and the mapping is
  removed when the mount stops; a letter in use by something else leaves the mount yellow with the
  UNC path still working, and a guest share gets no letter where Windows blocks guest logons (said
  at once). The Add mount dialog no longer talks about where to put
  portable-smb-server or `ANYFS_SMB_SERVER`: every build embeds the server for the runtime it
  targets (a plain build takes the SDK's own RID), so a Debug run has it too.
- WinFsp: Windows builds embed the WinFsp 2.1.25156 installer (`scripts/fetch-winfsp.ps1`,
  `tools/winfsp/`), and **Install WinFsp driver** runs it silently through `msiexec /qn` behind one
  administrator prompt; winget stays the fallback for a build without it. With a drive letter set,
  Open opens the letter.
- SDK: `SettingAttribute.Platforms` shows a field only on the named operating systems (the JSON
  keeps the value everywhere), and `DriveLetter` normalises and validates a letter setting.

### Milestone 3: mount providers

- **WinFsp** (Windows): one WinFsp network file system per collection at `\\anyfs\<collection>`,
  with no drive letter (a letter is an opt-in setting) through a prefix-only mount of winfsp.net
  2.1.25156; case-insensitive and preserving, read-only layers shown as the read-only attribute,
  normalized names, delete-on-close, rename, times. When the WinFsp driver is missing the tile and
  the Add mount dialog offer **Install WinFsp** (`winget install WinFsp.WinFsp`) and retry the mount
  afterwards.
- **SMB** (all OSes) through portable-smb-server 0.3.0: one server process per bind address and
  port serving every collection mounted there, fed by a loopback VFS endpoint that only answers
  requests carrying the per-launch token; per-file read-only reaches the share as
  `FILE_ATTRIBUTE_READONLY`; the process restarts when the set of shares changes. Access paths and
  Open: the device-less `net use \\host\<collection> /TCPPORT:1445` on Windows, `smb://` for Finder,
  the `mount -t cifs` line on Linux. `scripts/fetch-go-servers.ps1` fetches (or copies from a local
  build) the binaries that the publish embeds per RID; `ANYFS_SMB_SERVER` or a copy beside anyfs
  override it.
- **FUSE** (Linux) through LTRData.FuseDotNet over libfuse3: `~/anyfs/<collection>` by default,
  `allow_other` when `/etc/fuse.conf` permits it (otherwise a note), `default_permissions` with
  mode bits from the read-only layers, stale mounts from a crash cleaned up, the soname resolved
  for distros without the -dev package.
- **WebDAV** (all OSes): our own RFC 4918 server on Kestrel: OPTIONS, PROPFIND depth 0/1,
  PROPPATCH (dead properties accepted, live ones refused), GET with ranges, HEAD, PUT, MKCOL,
  DELETE, recursive MOVE and COPY, class 2 exclusive write locks in memory with refresh and
  lock-null files, optional Basic authentication, quota properties. On Windows the tile shows
  `\\host@port\DavWWWRoot\<collection>` and Open starts the WebClient service when it is stopped
  (administrator prompt); on macOS Open mounts it through Finder; on Linux `dav://`.
- **FTP** (all OSes) through FubarDev.FtpServer 3.1.2: each collection a folder under the server
  root, resume, passive mode with an optional port range and public address, anonymous and named
  logins that each see their own collections.
- Mount tiles gained a Retry item (failed or degraded mounts) and the Install button; the engine
  gained `RetryMountAsync`; the SDK gained `IInstallableProvider`, `BindAddress` and an `Elevated`
  flag on `MountOpenAction.Command`.
- The tile status text trims with an ellipsis instead of overflowing.
- Trimming: winfsp.net, FubarDev.FtpServer, Scrutor and NGettext are rooted whole at publish;
  ILLink's analysis of those libraries' own reflection is suppressed with a justification.

### Fixes after milestone 2

- Collections tab: the "Collection: name" header over the Sources and Mounts box is gone (the
  selected tile on the left says it), and so is the guidance line under Mounts.
- Mount tiles: a running mount's status line is its access path (URL, UNC path), so the Copy
  button now sits beside it and the separate box that repeated it is gone; any further access
  paths a provider reports still get their own box.
- Add source: the membership path is labelled "Virtual Path" with the hint "Where the source
  appears in this collection."; "Count files on start" sits under "Enabled" and defaults on for
  source types that are quick to count (`ISourcePlugin.IsQuickToCount`, true for Mirror) unless
  `app.json`'s `countFilesOnStart` forces it (now `null` by default).
- Mirror: the Paths box's ghost text is a local drive and a typical network path for this OS, one
  per line (`C:\` and `\\aus-files-01\shared` on Windows, `/` and `/mnt/aus-files-01` on Linux,
  `/` and `/Volumes/aus-files-01` on macOS); the hint is just "One per line". "Count files on
  start" walks every configured path at the same time, each on its own thread.
- Source dialog: Read-only, Enabled and Count files on start are evenly spaced. Mirror's field is
  labelled "Paths (one per line)" with no hint and no asterisk (the plugin's own validation asks
  for a path).
- Mount tiles: the Copy button follows the end of the status text instead of sitting at the tile's
  right edge; the letter in a tile's badge is centred.
- Mount tiles no longer repeat the provider's name under a mount named after it (the line stays
  for a mount with a name of its own).
- SDK: `ICountable` (a source counts its own tree when "Count files on start" is on),
  `ISourcePlugin.IsQuickToCount` (optional, default false) and `ISettingTextProvider` (per-machine
  hints and placeholders).
- The example collection in the docs is now `work`.

### Milestone 2: the window

- `anyfs` with no arguments opens the window (Avalonia 12, Fluent, follows the OS light/dark
  theme; `theme` in `app.json` overrides it). On Windows the executable is a GUI program that
  attaches to the console it was started from when given arguments, so `anyfs serve`, `anyfs status`
  and `--help` still print to the terminal.
- Collections tab: tiles for collections, the selected collection's sources and its mounts (boxed
  together), status circles and text with the full message as a tooltip, Enabled checkboxes,
  per-collection Read-only for a source (ticked and locked when the plugin can't write), file counts
  with a spinner while a source starts or counts, Open containing folder (one mount opens it, several
  show a flyout, none disables it), access paths in copyable boxes, a retry item on failed sources,
  guidance under Mounts worded from the providers' tiers.
- Add/Edit/Delete for collections, sources (New source... / Existing source ▸, with the path
  following the name until edited) and mounts; delete confirmations name the mounts and offer to
  delete orphaned source definitions.
- The settings form generated from `[Setting]` attributes: text, multiline, password (with reveal),
  number, bool, choice (enums or `Choices`), file and folder pickers, groups, a collapsed Advanced
  section, required marks, hints, inline errors and warnings from `IValidatable`, a Test button for
  `ITestable`.
- All sources tab: every source with the collections using it, Add (no collection yet), Edit, Delete.
- Stats tab: files and bytes served (total and session), active connections, a per-collection
  breakdown, Reset totals.
- Plugin prompts (PIN, code, yes/no, choice) as modal dialogs, one at a time, with the source's name.
- Status bar: overall circle and summary, files served this session, where the settings live, Open log.
- Window placement is remembered in `app.json`.
- `AnyFS.Core`: the engine now accepts changes while running (add, edit, enable, disable and delete
  sources, memberships, collections and mounts), applies them live (a source restarts only when its
  settings changed; editing or renaming restarts the mounts concerned) and persists them; a `Changed`
  event for the UI.
- `AnyFS.Sdk.Testing`: the in-memory source plugin and the recording mount provider moved here from
  the Core tests so GUI tests (and plugin authors) can use them.
- Tests: `AnyFS.App.Tests` drives the view models over the real engine with scripted dialogs, and
  opens the window and every dialog on Avalonia's headless platform.

### Milestone 1: headless core

- `AnyFS.Sdk`: `ISourcePlugin`/`ISource`, `IMountProviderPlugin`/`IMount`, `IVirtualFileSystem`,
  `IVfsFile` (positionless ranged reads), `VfsEntry`, `VfsException`, `[Setting]` attributes,
  prompts, `SourceBase`, `VfsPath`, `VfsFileStream`, `BytesVfsFile`, `ListingCache`,
  `SpoolCache`, `RandomAccessOverStream`.
- `AnyFS.Sdk.Testing`: `SourceContractTests`, `MemorySource`, `TestSourceContext`,
  `TestMountContext`, `SingleSourceVfs`.
- `AnyFS.Core`: collections with per-membership source paths and read-only flags; the router
  (tree synthesis, merging at shared paths with shadowing, case-insensitive synthetic levels,
  unique case-insensitive fallback inside case-sensitive sources, three read-only layers); settings
  files with atomic writes, versions and quarantine of corrupt files; secrets via Data Protection;
  plugin registry and DLL loading with SDK version checks; source runners with retry backoff,
  progress, health and count-on-start; mount runners; shared listeners; stats (files served,
  bytes read/written, connections; session and lifetime); status snapshots and `status.json`;
  ZLogger logging to a rolling `anyfs.log` (10 MB x 5).
- Built-in Mirror source: folders, drives and UNC shares as folder chains; reachability
  tracking (Ready/Degraded/Failed); writes.
- Built-in HTTP mount on Kestrel: directory pages, JSON listings, resumable downloads (ranges,
  ETag, If-Range, 416, HEAD, 304), one listener per port shared by collections, connection
  counting.
- `anyfs serve`, `anyfs status`, `--settings-dir`, `--log-level`, `--version`.
- Unit tests (MSTest) for every assembly; `scripts/publish.ps1` (self-contained, single file,
  trimmed, guaranteed framework set for plugins); `scripts/smoke.ps1`; GitHub Actions on Windows,
  Ubuntu and macOS.
