# Developing AnyFS

How to build, run, test, publish and release AnyFS from a clone. The [README](../README.md) is for
users; this page is for anyone changing the code.

## Prerequisites

- The .NET SDK named in [global.json](../global.json) (any later feature band of the same major
  also works).
- PowerShell for the scripts: Windows PowerShell 5.1 or pwsh 7 both run them.
- Two downloads the build embeds, fetched once into gitignored folders:

```
.\scripts\fetch-winfsp.ps1            # the pinned WinFsp installer into tools/winfsp/
.\scripts\fetch-geckodriver.ps1       # the pinned geckodriver, every runtime's, into tools/geckodriver/
```

A build embeds them for the runtime it targets: the publish RID, or the SDK's own RID for a plain
`dotnet build`, so a Debug run has them too. The WinFsp installer goes into Windows builds only.
Without it the solution still builds, but the **Install WinFsp driver** button falls back to
winget. geckodriver, Firefox's WebDriver driver, goes into every build: a web session that signs
in through Firefox writes it out once per version under `%LOCALAPPDATA%\AnyFS\drivers` and
downloads nothing. Without it, a local build still works, and Selenium Manager downloads a driver
when Firefox is first used; in CI, a build without it fails.

## Build, test, run

```
dotnet build
dotnet test
dotnet run --project src/AnyFS.App -- --settings-dir ./scratch/settings
```

The last line opens the window against a scratch settings folder. The first start creates
"Collection 1" with the native mount provider for the OS (WinFsp on Windows, FUSE on Linux, SMB on
macOS). **Add ▾ › New source...** under Sources adds a Mirror of a folder; on Windows with WinFsp
installed the collection is at `\\anyfs\Collection 1` at once and **Open containing folder** opens
it in Explorer. **Add** under Mounts adds the others: an HTTP mount, say, serves
<http://localhost:11001/Collection%201/> to a browser.

The build treats warnings as errors, and the App project is trimmed, so a trim warning from a new
dependency fails the publish rather than the build. Test projects turn trimming off.

### Headless

The same settings files drive `anyfs serve`. Their format, with a worked example of a folder
served over HTTP, is in [settings-format.md](settings-format.md).

```
anyfs                                  the window
anyfs serve [--collection NAME]...     run all (or the named) enabled collections until Ctrl+C
anyfs status                           collections, sources, mounts, states, access paths; exit 0 when all green
anyfs status --operations              also what each source was asked, and asked of its server, this session, per kind of operation
anyfs plugin check <dll>               whether a third-party plugin loads in the trimmed host
anyfs --settings-dir DIR ...           use another settings folder (window or command)
anyfs --log-level LEVEL ...            trace, debug, info, warn, error
anyfs --version
```

Settings live beside the executable when that folder is writable, else in the user's config folder
(`%APPDATA%\AnyFS`, `~/.config/anyfs`, `~/Library/Application Support/AnyFS`). Secrets never go
into `sources.json`; they are protected in `state/secrets.json`.

On Windows `anyfs.exe` is a GUI program, so a console window never flashes up when the window
starts. With arguments it attaches to the console it was started from and prints there; because the
shell does not wait for GUI programs, `anyfs status` returns the prompt at once unless its output
goes through a pipeline (`anyfs status | more`, `$s = anyfs status | Out-String`; a plain
`$s = anyfs status` does not wait), and `anyfs serve` keeps running in the background of that
console until Ctrl+C. Scripts that need the exit code use a pipeline (`$LASTEXITCODE` is set
afterwards) or `Start-Process -Wait`.

### Unit tests

One test project per assembly under `tests/`, MSTest throughout. The GUI tests run the window and
every dialog on headless Avalonia. A few tests need something from outside and mark themselves
inconclusive or skipped without it: the live SSHFS tests want `ANYFS_TEST_SSH_HOST`, `_PORT`,
`_USER`, `_KEY` and `_ROOT` (plus `_PASSWORD_USER` and `_PASSWORD` for the password paths), the
SMB mount's test through Windows' own client wants Windows 11 24H2 (for `net use /TCPPORT`), and
the WinFsp tests want the driver installed. LibSmb's tests talk to the server over loopback TCP with
an SMB2 client of their own (`tests/LibSmb.Tests/SmbTestClient.cs`: NTLMv2, signing, compounds),
which the SMB mount's tests share. The 3DX source's tests run against a small fake 3DEXPERIENCE
platform on 127.0.0.1 (`tests/AnyFS.Sources.Tests/Fake3DX.cs`: 3DPassport, 3DSpace, 3DSearch, a file
server and an identity provider), so they need nothing outside; the Windows sign-ins among them run
on Windows only. Four of them open more: `ANYFS_TEST_3DX_BROWSER=1` lets the web session's browser
tests start Edge and Firefox headless (over DevTools, and through WebDriver with each, an identity
provider on a site of its own, one that shows a dialog and a Browser setting naming Firefox among them, that one also with
the geckodriver `scripts/fetch-geckodriver.ps1` fetched), `ANYFS_TEST_3DX_EXE` pointing at
a published `anyfs.exe` serves a 3DX source of the fake through that build's HTTP mount, signed in once as yourself and
once through the Firefox a Browser setting names, with the geckodriver the build carries,
`ANYFS_TEST_3DX_SCALE=1` builds, saves and reads back a tree of 200,000 documents and prints the
times and memory to the test's output, and `ANYFS_TEST_3DX_WINDOW` pointing at a published
`anyfs.exe` opens its window over a 3DX source listing the fake and prints how long the window took
to answer while it listed (`ANYFS_TEST_3DX_WINDOW_DOCS`, 50,000 documents; `_DELAY_MS`, each listing
call's time, 150; `_CRAWL=1` walks the drive after; `_CPU=1` measures the window's CPU instead). The
GUI tests' `ANYFS_TEST_UI_LOAD=1` does the same on headless Avalonia with a listing of its own, and with
sources keeping their sign-ins in the secret store while something holds secrets.json; and
`ANYFS_TEST_UI_SHAREPOINT` (a SharePoint Server site, with `ANYFS_TEST_SPS_USER` and `_PASSWORD`) adds
three sources of it to the window and measures it as they start.

The SharePoint source's suites run against the lab's farms and the Microsoft 365 developer sandbox when
`ANYFS_TEST_SPS_*`, `_SPO_*` and `_SPE_*` name them ([provisioning/sharepoint](../provisioning/sharepoint/README.md)),
and otherwise against fakes made from what those were seen to answer (`tests/AnyFS.Sources.Tests/FakeSharePoint/`):
a farm's REST API on 127.0.0.1 (Basic, or Windows' own sign-in on Windows) and a tenant's REST API, Graph and
SharePoint Embedded in-process, so they need nothing outside either. `FakeSharePointTests` has what only a
fake does on demand (throttling, a lapsed session or token, a server that ignores ranges, an answer that is not
SharePoint's); `ANYFS_TEST_SHAREPOINT_FAKES=0` turns the fakes off, and the suites are then inconclusive without
the lab. The fakes' lists carry a library's `LastItemModifiedDate`/`ItemCount` (REST) and `lastModifiedDateTime`
(Graph, with `drives/{id}/list`), what a library's stamp is read from; `SharePointWalkTests` checks the walk keeps a
library whose stamp holds against the in-memory store (`MemoryDocumentStore.Stamps`), and a `MemorySharePointSource`
can be started in a given context, for a restart in the same state folder.

The GitLab source's unit tests run against `tests/AnyFS.Sources.Tests/FakeGitLab*.cs`, a stand-in made from what the
lab's GitLab answered (REST v4 and GraphQL, paging, Git LFS, wikis, issues, merge requests, pipelines with zipped
artifacts and ranges, releases, browser sessions, and the sign-in page with its Kerberos, LDAP and password forms),
in-process, or on 127.0.0.1 with Windows' own sign-in for the Negotiate page (Windows only). `GitLabLiveTests` read the
lab's GitLab ([provisioning/gitlab](../provisioning/gitlab/README.md)) when `ANYFS_TEST_GITLAB_URL` (the server, by name
or address) and `ANYFS_TEST_GITLAB_TOKEN` (the tester's token) are set; `ANYFS_TEST_GITLAB_USER` (`sp_user@anyfs.lab`) and
`_PASSWORD` add the Windows account's sign-in (LDAP, where Kerberos cannot get through), and `ANYFS_TEST_GITLAB_BROWSER=1`
the web session with Edge (a profile of its own, signed in through GitLab's LDAP form). AnyFS.E2E's `gitlab` rows serve
the seeded project's `files/e2e` from each host (a token by address on Linux and macOS, the tester's domain account by name,
through Kerberos, on Windows; `ANYFS_E2E_GITLAB_SIGNIN=token` uses the token everywhere). The fake counts its `Requests`
(`Count(what)`), so a test can check what a walk asked and what a restart did not; a project's `LastActivity` can be moved
to make a stamped project worth walking again, and the source's `Listings` shows the stamps.

The Teams source's unit tests run against `tests/AnyFS.Sources.Tests/FakeTeams.cs`, a stand-in for Microsoft's Teams
services made from what the Microsoft 365 developer sandbox answered (the aggregator's teams, channels and chats; the chat
service's messages with their reactions, edits, deletions, shared files and inline images; a team's SharePoint library and
the media service), in-process. It can hold back SharePoint's token as the page at work often does (`SharePointReady`,
and `SharePointComesWhenAsked` with `SeekHold` for one that comes when asked for behind the listings), and refuses its
file calls without it or Graph's (`GraphReady`) as the live seam does; with Graph's alone it gives the groups without
their sites, as Graph's list of groups does, or (`GraphListsNoGroups`) the sites without their groups, as Microsoft Search
does where Graph refuses that list. Its `Calls` and `Activity` are the chat service's call history and activity feed (null
for an account with none: the sandbox has no call history), and `CallsFail` refuses the call history. `Threads` holds what the chat service tells of a channel's thread (its site,
folder and roster, for channel.md and team.md), and `SetTeam` gives a team its details; `AddPerson` can make someone a
guest, a bot or of another organisation, and `SetChat` gives a chat its details (who started it, pinned messages).
`StandIn(newest, pageSize, historyWait)` makes a conversation's newest read and its pages small, so a few messages have a
history (read behind the listings), and sets how long the listing that begins it waits for it; `OlderDelay` slows the
older pages, so a chat.md can be read, or an old post or image opened, before the history reaches it, `OlderAsked`
records whose older pages were asked for, in order, and `MostMessageCallsAtOnce` how many newest pages were in flight
together (a walk takes half the requests). The source's `Listings` (its kept listings) shows a test the stamps the walk
keeps a conversation by; a source made with `KeepListings` off has no walk, for a test of what browsing alone reads.
`AddMedia` puts a meeting recording's video in its stand-in for Teams' media service, served in ranges (`MediaCalls`
counts the reads); the tests' meeting messages (`Event/Call`, `Media_CallRecording`) are shaped as a GCC High tenant's are. `TeamsRestTests` read the
services' answers through a fake handler (the call history's, activity feed's and threads' shapes as a GCC High account's
are), and
`TeamsFilesTests` check where its tokens may go. `TeamsLiveTests` read the sandbox when `ANYFS_TEST_TEAMS_ACCOUNT` (the tester,
`anyfs-tester@<tenant>.onmicrosoft.com`) and `ANYFS_TEAMS_PROFILES` (the root of the browser profiles signed in as it, such as
`%LOCALAPPDATA%\AnyFS\tests\outlook-browser`: Teams signs in from the same Microsoft 365 session) are set;
`ANYFS_TEAMS_BROWSER` names the browser (a Firefox takes the WebDriver route that a work machine's Edge policy can make the
only one). `TheLibrariesAreReadThroughGraphWithoutSharePointsToken` reads the libraries through Microsoft Graph alone, as
at work: the sandbox's Teams page mints no Graph token, so it takes the AnyFS app's from a `tests/fixtures/SharePointSignIn`
sign-in as the tester (`ANYFS_TEST_GRAPH_CACHE`, else the fixture's default file) and withholds SharePoint's.
`EarlierMessagesAreReadBackThroughTheChatServicesOwnLinks` gives the sandbox's few posts a history (a newest read of two,
two to a page) and checks the posts folder then shows every post once.
`ATeamsSharePointSiteHandsOutTheTokensTeamsPageDoesNot` asks for Graph's token (which Teams' page never hands out in
Microsoft 365) with a load of the team's SharePoint site, as the source asks for its missing tokens. `TeamsSandboxSeed` seeds the sandbox for them, once, with `ANYFS_SEED_TEAMS=1` beside those two: the team "AnyFS
Lab" with its SharePoint site, a thread in General with replies, reactions, an edit, a deletion, a shared file and an inline
image, files in the channel's folder, and the same in the tester's first chat; a run skips what it finds seeded. That chat
is hidden in Teams; the source lists it in `Chats` with the others. Teams is cloud only, so there is no lab machine or
E2E row for it.

The Jira and Confluence sources' unit tests run against `tests/AnyFS.Sources.Tests/FakeJira.cs` and `FakeConfluence.cs`,
in-process stand-ins for Data Center servers at a context path that share `FakeAtlassian.cs`: the accounts and their
sign-ins (a personal access token, the two-step verification login of Jira 10.2+ and Confluence 9.1+, Seraph's older
login form, Basic authentication where `BasicAllowed`), the application links manifest that names the product, 401 for
a REST call without a sign-in (or the anonymous user's answer where `Anonymous`), `X-AUSERNAME`, and 429 when told
(`ThrottleNext`). `FakeJira` holds projects (visible to everyone or to some accounts), issues with fields, rendered text,
comments and attachments, filters and boards, and answers the JQL the source writes (`Searches` records it);
`CommentsCarried` caps the comments a search carries and `MaxResults` a search's page. `FakeConfluence` holds spaces,
a page tree, blog posts, attachments, comments (footer, inline, replies) and read restrictions, and pages its lists with
`_links.next` as Confluence does (`LimitWithBodies` caps a request with bodies; `Scan` turns the cursor scan off).
`AtlassianLiveTests` read the lab's servers ([provisioning/atlassian](../provisioning/atlassian/README.md)) when
`ANYFS_TEST_JIRA_URL` (`http://192.168.0.78:8080/jira`) and `ANYFS_TEST_JIRA_TOKEN` (the tester's token, which the seed
writes to `provisioning/atlassian/secrets/jira-tester.token`) are set, and the same for `CONFLUENCE` (`:8090/confluence`);
`ANYFS_TEST_JIRA_USER` and `_PASSWORD` (the tester, `atl_user`, and its password in settings.yml) add the password
sign-in. The sources' folders are made of documents and attachments, not the fixture tree the E2E compares, so there are
no E2E rows for them.

The Bitbucket and Bamboo sources' unit tests run the same way against `FakeBitbucket.cs` and `FakeBamboo.cs`, which share
`FakeAtlassian.cs` too (its login form answers Bitbucket's `j_atl_security_check` and Bamboo's `userlogin!doDefault.action`
as well, and a HEAD answers with the size GET would give). `FakeBitbucket` holds projects (visible to everyone or to some
accounts, a person's `~NAME` among them), repositories whose commits are snapshots of files, branches and tags, submodules,
and pull requests with their activities and a diff; its lists page with `isLastPage` and `nextPageStart` (`PageLimit` caps a
page). `FakeBamboo` holds projects, plans with their jobs, plan branches, and builds with a result per job, its log and the
artifacts it kept (a folder of files, shown as a page of links as Bamboo shows one, or a single file); its lists page with
`start-index`, `max-result` and `size`. Neither product is in the lab and there are no live tests for them; all four
Atlassian sources were tried against real servers on 8-Nov-2026 and worked.

The Artifactory source's unit tests run against `tests/AnyFS.Sources.Tests/FakeArtifactory.cs`, an in-process stand-in
made from JFrog's documentation, the published source of its open-source edition and what JFrog's own public server
answered: repositories (local, remote with what they have cached under `<key>-cache`, virtual) of folders and files;
accounts that read all of a repository, a folder of one, or nothing (`Reads`); the repositories list, the storage calls
(folder info, file info, the file list unless `FileList` is off), downloads with ranges and, with `Redirects`, a
redirect to a signed address that refuses a request carrying Artifactory's sign-in; bearer tokens (`TokenFor` makes a
signed one that names its account), API keys, Basic, the anonymous user where `Anonymous`, and JFrog's client sign-in
as the lab's 7.161 answered it (`SignInAt`, `Person` and `PersonTaking` stand in for the person at the sign-in page,
`ClientSessionsLast` is how long the platform holds a sign-in for them, `ClientSignIn` off for a server without it,
`Revoke` and `EndSessions` refuse tokens). It answers the queries the source writes (`Queries`
records them, with `stream ` before one that asked for a streamed answer): a limit applied before what the account may
not read is left out, as the real one does; `Queryable` off for an edition without the query language, `HardLimit` for
a server that cuts its answers, `QueriesAtOnce` for one that refuses queries past so many at a time. Its clock is
`Now`: what new files are dated and what its answers' `Date` says, which is what the source's stamps are measured by.
`ArtifactoryLiveTests` read the lab's server ([provisioning/artifactory](../provisioning/artifactory/README.md)) when
`ANYFS_TEST_ARTIFACTORY_URL` (`http://192.168.0.77:8082/artifactory`) and `ANYFS_TEST_ARTIFACTORY_TOKEN` (the tester's
access token, which the setup writes to `provisioning/artifactory/secrets/tester.token`) are set;
`ANYFS_TEST_ARTIFACTORY_REFERENCE_TOKEN` (`tester.reference-token`) with `ANYFS_TEST_ARTIFACTORY_USER` and `_PASSWORD`
(the tester, `art_user`, and its password in settings.yml) add the other sign-ins. One of them puts and deletes files in
`anyfs-scratch-local`, the one repository the tester may write to. There are no E2E rows for it.

## Publish

```
.\scripts\publish.ps1                 # every RID into publish/<rid>/
.\scripts\publish.ps1 -Rid win-x64    # one
.\scripts\smoke.ps1 -Exe publish\win-x64\anyfs.exe -SamplePluginDll tests\fixtures\SamplePlugin\bin\Release\net10.0\AnyFS.SamplePlugin.dll
```

The executable is self-contained, single file and trimmed. A documented set of framework
assemblies is kept whole so third-party plugins can rely on it; [plugin-authoring.md](plugin-authoring.md)
lists it, and a test ties the list to the project file. The smoke script starts the published
executable against a generated tree and checks the HTTP, WebDAV, FTP and SMB mounts (and WinFsp
where the driver is installed), the sample plugin in the trimmed host, `status` and the log; run
it after any change to publishing or trimming.

The SMB provider's server is [LibSmb](../src/LibSmb/README.md), AnyFS's own SMB 2 and 3 server,
which runs in the anyfs process; its README lists what it implements and what it leaves out, and
`tests/LibSmb.Tests` drives it over the wire with a client of its own, and `tests/LibSmb.E2E` with
the lab's Windows, Linux and macOS clients (below). The WinFsp installer pinned in
`scripts/winfsp.json` and the `winfsp.net` package must share a major.minor version, or the .NET
layer refuses the driver it installs; the App project checks this at build time.

## Continuous integration and release

[build.yml](../.github/workflows/build.yml) runs on every push to `main` and on pull requests, on
Windows, Linux and macOS: the bundled tools fetched (each kept in the workflow's cache, keyed on
its JSON pin), restore, build with warnings as errors, unit tests, the trimmed publish for that
runner, the smoke test, and the executable as an artifact.

A tag `v<version>` runs [release.yml](../.github/workflows/release.yml): the five runtimes are
published (trimmed; smoke-tested where the runner can run them) and attached to a GitHub release
as bare executables named by runtime (`anyfs-win-x64.exe`, `anyfs-linux-x64`, `anyfs-linux-arm64`,
`anyfs-osx-arm64`, `anyfs-osx-x64`; a download has no execute bit, so Linux and macOS users
`chmod +x` it), with `SHA256SUMS.txt` and the SDK packages (`scripts/pack.ps1`). The notes come
from `docs/release-notes/<tag>.md` when that file exists. The packages also go to NuGet.org when the `NUGET_API_KEY` secret is
set. Nothing runs on commit: there are no git hooks.

LibSmb is also a package of its own on NuGet.org, with its own version (`<Version>` in
`src/LibSmb/LibSmb.csproj`, not AnyFS's; `<PackageReleaseNotes>` beside it says what the version
changed). A tag `libsmb-v<version>` naming that version runs
[libsmb.yml](../.github/workflows/libsmb.yml): LibSmb's tests, the package and its symbols (kept as
the run's artifact), and the push to NuGet.org through trusted publishing, so no API key is stored.
That needs a trusted publishing policy on nuget.org for this repository and the workflow file
`libsmb.yml`, and the repository secret `NUGET_USER` holding the nuget.org user name. AnyFS's `v*`
tags do not publish it. `dotnet pack src/LibSmb -c Release -o publish/nuget` makes the same package
locally.

## Test lab

[provisioning/](../provisioning/README.md) defines the end-to-end lab as code: `vagrant up` for the
Debian upstream, the Debian host and the Windows host, `.\mac.ps1 up` for the macOS VM on a Mac,
`.\publish.ps1` to build what the tests run, `.\check.ps1` to see it is all ready, then
`dotnet test tests/AnyFS.E2E` from the development PC. The E2E suite deploys the published anyfs to
every host and exercises every mount provider from the host itself and from each other machine
against a generated fixture; a machine that is not reachable turns its rows inconclusive rather
than red. `ANYFS_E2E_MOUNTS=Smb` (or `ANYFS_E2E_CLIENTS=local,macos`) before `dotnet test` runs
only those rows. `dotnet test tests/LibSmb.E2E` is for after a change to LibSmb or the SMB mount: on
every host, the SMB conditions from every client, every client
at once on one share, and a stress run with `SmbStress` (tests/fixtures/SmbStress), against an anyfs
that serves the conditions' own shares; `ANYFS_E2E_SMB_CONDITIONS` picks among them (the lab's
README lists them). The two share the lab's plumbing, `tests/AnyFS.TestLab`. Note that
`dotnet test AnyFS.slnx` includes both: harmless while the lab is down (their rows go inconclusive
in seconds), several hours each while it is up.

## Layout

```
src/AnyFS.Sdk            interfaces, DTOs, SourceBase, caching helpers (the NuGet package)
src/AnyFS.Sdk.Testing    contract tests and fakes for plugin authors (and our own tests)
src/AnyFS.Core           model, plugin host, router, read-only layers, status, settings, secrets, stats, operations,
                         logging
src/AnyFS.App            anyfs: the window (Gui/) and the command line (Cli/)
src/LibOutlook           a self-contained reader of Outlook's PST and OST files (no AnyFS reference; its own package)
src/LibSmb               a self-contained SMB 2 and 3 server over a file system you supply (no AnyFS reference; the
                         LibSmb package on NuGet.org)
src/Sources/Mirror       the Mirror source
src/Sources/Sshfs        the SSHFS source over SSH.NET
src/Sources/Common       what more than one source needs: the web session's sign-in in a browser of AnyFS's own over
                         DevTools (Selenium WebDriver where that is closed), Windows account credentials, small helpers
src/Sources/Microsoft365 what the Microsoft 365 sources share: the Microsoft clouds, the app sign-in (MSAL, as AnyFS's
                         registration or the organisation's own) and Microsoft Graph's calls at a tenant's pace
src/Sources/SharePoint   the SharePoint source: Graph after an MSAL sign-in, REST with a Windows account or a web
                         session read from a browser
src/Sources/ThreeDX      the 3DX source: a 3DEXPERIENCE platform's documents through 3DSearch and 3DSpace, read-only,
                         signed in through 3DPassport (single sign-on, a browser, or a Windows account)
src/Sources/Outlook      the Outlook source: a mailbox as folders, from a PST or OST file (LibOutlook), Exchange Online
                         through Outlook on the web's session, or an Exchange server over EWS with a Windows account
src/Sources/Teams        the Teams source: an account's teams, channels, chats and their files, read-only, over Microsoft's
                         own Teams services with the tokens the Teams web client mints in a browser of AnyFS's own
src/Mounts/WinFsp        the WinFsp mount (Windows)
src/Mounts/Smb           the SMB mount: LibSmb serving each collection as a share, one server per address and port
src/Mounts/Fuse          the FUSE mount (Linux)
src/Mounts/WebDav        the WebDAV server and mount
src/Mounts/Ftp           the FTP mount: AnyFS's own FTP server
src/Mounts/Http          the HTTP mount
tests/                   unit tests per assembly, GUI tests (headless Avalonia), the lab's AnyFS.E2E and LibSmb.E2E
                         (over AnyFS.TestLab), fixtures/MakeTree, fixtures/SamplePlugin, fixtures/SharePointSignIn (the
                         live SharePoint tests' sign-in), fixtures/SmbStress (LibSmb.E2E's load)
scripts/                 publish.ps1, smoke.ps1, pack.ps1, fetch-winfsp.ps1 (+ winfsp.json), fetch-geckodriver.ps1
                         (+ geckodriver.json)
provisioning/            the test lab: settings.yml, Vagrantfile, ansible/, windows/, macos/, mac.ps1, check.ps1, publish.ps1
tools/winfsp/            the fetched WinFsp installer (not in git)
tools/geckodriver/       the fetched geckodriver, one per runtime (not in git)
docs/                    settings-format.md, plugin-authoring.md, mounts.md, this page
```

Plugin authoring (the contract, the settings attributes, the guaranteed framework set and
`anyfs plugin check`) is in [plugin-authoring.md](plugin-authoring.md); how each mount is reached
from each OS without mapping anything is in [mounts.md](mounts.md).
