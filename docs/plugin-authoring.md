# Writing a plugin

A plugin is a .NET class library that references `AnyFS.Sdk` and contains a class implementing
`ISourcePlugin` (a kind of source) or `IMountProviderPlugin` (a kind of mount). Drop the DLL
into the `plugins` folder beside `settings` and AnyFS loads it at start. Nothing in the SDK
references a UI framework.

## Getting the SDK

```
dotnet new classlib -n MyPlugin -f net10.0
cd MyPlugin
dotnet add package AnyFS.Sdk
dotnet add package AnyFS.Sdk.Testing      # for the tests project: contract tests and fakes
```

Add `<EnableDynamicLoading>true</EnableDynamicLoading>` to the project so a build copies the
plugin's own dependencies next to it, and reference the SDK with `<PrivateAssets>all</PrivateAssets>`
and `<ExcludeAssets>runtime</ExcludeAssets>` so your build output carries no `AnyFS.Sdk.dll`: the
host's copy is the one that must load, or your plugin's interface types are not the host's. The
packages are built from this repository by `scripts/pack.ps1` (the release workflow publishes
them with each tag); until a release is on NuGet.org, a project reference to `src/AnyFS.Sdk`
with the same two settings does the same, which is how
[tests/fixtures/SamplePlugin](../tests/fixtures/SamplePlugin) is built.

## Checking a plugin: `anyfs plugin check`

```
anyfs plugin check bin/Release/net10.0/MyPlugin.dll
```

prints one PASS, WARN or FAIL line per thing it looked at and exits 1 on any FAIL: the
`AnyFS.Sdk` version against the host's; every framework assembly the DLL references against the
set below (one outside it is not in the trimmed host, and a plugin cannot ship a framework
assembly); every other referenced assembly against the files beside the DLL; then the DLL is
loaded the way the host loads it, its plugin types are listed, and each one's settings class is
described, defaulted, round-tripped through JSON and run through `Validate`. Run it on the
`anyfs` you ship for, since the set is that build's.

## A source in 60 lines

[tests/fixtures/SamplePlugin](../tests/fixtures/SamplePlugin) is the complete example. The
shape:

```csharp
public sealed class SampleSettings
{
    [Setting("Greeting", Hint = "Shown in hello.txt", Required = true)]
    public string Greeting { get; set; } = "Hello from the sample plugin";

    [Setting("API token", Secret = true)]
    public string? Token { get; set; }
}

public sealed class SamplePlugin : ISourcePlugin
{
    public string TypeId => "sample";          // stable; stored in sources.json
    public string DisplayName => "Sample";
    public string Description => "A tiny read-only source.";
    public string TypeFolder => "sample";      // first segment of the default source path
    public Stream? OpenIcon() => null;         // a PNG, about 64 px square and transparent, or null for a letter

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicConstructors)]
    public Type SettingsType => typeof(SampleSettings);
    public object CreateDefaultSettings() => new SampleSettings();
    public ISource CreateSource(object settings) => new SampleSource((SampleSettings)settings);
}

public sealed class SampleSource(SampleSettings settings) : SourceBase
{
    protected override Task OnInitialiseAsync(CancellationToken ct) { ...; return Task.CompletedTask; }
    public override IAsyncEnumerable<VfsEntry> ListAsync(string path, CancellationToken ct) { ... }
    public override Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct) { ... }
}
```

`SourceBase` gives you `StatAsync` (from a listing of the parent), refuses writes unless your
`Capabilities` say `CanWrite`, and holds the `ISourceContext` (`Context`, `Logger`).

## The contract

- Paths are relative to your root, `/`-separated, no leading slash; the root is `""`. The host
  normalises them and rejects `..` before they reach you.
- `ListAsync` throws `VfsException` with `NotFound` or `NotADirectory`; `StatAsync` returns null
  for a missing path; `OpenAsync` returns an `IVfsFile` whose `ReadAsync(offset, buffer)` is the
  primitive (that's what every mount asks for; `VfsFileStream` wraps it when you need a `Stream`).
- Throw `VfsException` for anything the client should see (`VfsException.FromIo` maps the usual
  `System.IO` exceptions). Throw `SourceFailedException(message, permanent: true)` from
  `InitialiseAsync` when the settings are wrong; any other failure is retried with backoff.
- Report progress during a slow start with `Context.ReportProgress("Logging in", 0.3)`; ask
  the user for a PIN or code with `Context.PromptAsync(...)` (headless without a terminal, the
  source fails with "Needs input" until it's retried from the UI); report later trouble with
  `Context.ReportHealth(ComponentHealth.Degraded, "root X unreachable")` and recovery with
  `ComponentHealth.Ready`. `SourceBase` keeps the book for you: `MarkDegraded(detail)` reports once,
  until `MarkHealthy()` reports Ready again, and `Guard(() => call)` runs a call to the upstream,
  marking the source Degraded while a call fails with `Unavailable` and Ready again when one succeeds.
  `HoldDegraded(detail)` is for what lasts until you say it is over (a write kept that the upstream
  has not taken): the source stays Degraded with it whatever its other calls do, until
  `HoldDegraded(null)`. A source with several such things holds each by a name of its own,
  `HoldDegraded("uploads", detail)` and `HoldDegraded("list", detail)`: every one is said, each until
  it is itself over, and the source is Ready when none is left and the upstream is reached. A source
  that hears of each request to its upstream as it goes (an HTTP client that tells of answers and of
  failures) marks itself by those and overrides `HealthFollowsCalls` to false, so that `Guard` says
  nothing: a call may succeed with nothing asked, which says nothing of the upstream.
  `ReachMemory` is for a server or a folder that cannot be reached: after
  `Remember(message)` a caller's `Enter()` throws `Unavailable` with that message at once, where it
  would have waited out a timeout to learn the same, but for one caller every ten seconds who is let
  through to try for real, until a try that reaches it says `Forget()`.
- `Context.Attended` says whether a person asked for this start (the program starting, or a source
  added, edited, enabled or retried by hand) or the host is trying again by itself after a failure,
  which it does at 10 s, 30 s, a minute and then every five minutes. Show a sign-in window, or
  anything else that waits on a person, only when it is true; otherwise sign in from what you hold or
  fail with what the person is to do, and their Retry starts you attended.
- A file that holds its writes until it closes (an upload of the whole file) should implement
  `IVfsFile.AbandonAsync`: the mounts call it instead of `DisposeAsync` for a write that broke off
  part way (a WebDAV `PUT` or FTP upload cut short, a file deleted as it closes, a file still being
  written as a WinFsp volume or an SMB connection goes), and nothing of that write is to be kept. By default it is the
  close, which is right for a file whose writes land as they are made. A wrapper passes it on.
  `DisposeAsync` may throw when the close fails (the upload was refused): the mounts that can tell
  their client do.
- Names: what the upstream calls a thing may be no file name. `SafeNames.Safe` makes one Windows takes
  (refused characters as underscores, a refused ending or device name mended, cut to a length),
  `SafeNames.Unique` tells a folder's twins in case apart with a number (`notes (2).pdf`), and
  `SafeNames.Title` puts a title on one line and cuts it with an ellipsis. The name `SuggestName`
  returns is a path segment, which may be less than a file's name may (no dot at its start):
  `SafeNames.Suggested` makes one.
- Everything may be called concurrently from many threads.
- What you ask of whatever is behind your source, a server, a folder, a file: `Context.UpstreamWatcher`
  hears of it, and the Operations tab shows each as a row, under "Asked of: Source". Over HTTP, put
  `UpstreamRequestsHandler.Around(handler, Context.UpstreamWatcher)` just above what sends the requests,
  below anything of yours that retries, and each exchange shows with its address (anything secret in
  the query left out, `UpstreamRequestsHandler.Shown`), what the server answered and the bytes, until
  the answer has been read or the response disposed. Over anything else, wrap each call:
  `await Context.UpstreamWatcher.AskAsync("LIST", path, () => client.ListAsync(path, ct), ct)`, or
  `Ask` for one that blocks; for one that stays open, say `Asked(what, target)` yourself, and `Done()`
  when it ends. A call answered from what you hold asks nothing, and is no row here.
- The same handler ends the wait for an answer that goes quiet part way. Your client's timeout
  covers a request until its answer's headers where you read the body after them
  (`HttpCompletionOption.ResponseHeadersRead`), and nothing after that: a server that then sent
  nothing, its connection still up, would hold your read for ever, and a walk's request has no one to
  give it up. A read of a body that gets nothing for two minutes fails with an `IOException`, as a
  connection lost part way does, so treat it as you treat that. Give
  `Around(handler, watcher, quiet)` another time where an answer may by rights be quiet for longer.
- The host stops waiting for an upstream that says nothing, by what you report here. A stat, a
  listing or an open for reading that a person's file manager made is given up, as Unavailable, once
  your source has had requests out to a server and nothing back from it for the source's limit (60
  seconds unless the person set another; 0 for none). "Back" is an answer, bytes, entries, or a call
  that ended well. It is not how long the call has taken: a great folder is long while its pages keep
  coming. From then until something comes from that server, a request to it made for a person's call
  is refused before it is sent: `Asked` throws that Unavailable, which you let through as the call's
  failure; one call every ten seconds is let wait, and a walk's requests are sent as ever. Servers
  are told apart by the address in `target`, so report each request to the server it goes to. Three
  things are yours:
  - Bytes that go out with a request are no sign of life: say them with `IWatchedRequest.Sent`, as
    `UpstreamRequestsHandler` does, not `AddBytes`.
  - A wait you make before you send anything because the server asked for it (a hold after a 429)
    is invisible to the host: call `UpstreamPatience.ThrowIfOutlasted(wait)` before it, which refuses
    a person's call at once where the wait is longer than its patience, and does nothing for a walk.
  - A fetch your callers share must give up its place when `UpstreamPatience.GivenUp` is true as a
    caller's wait is cancelled, so that the next caller starts a new one. `ListingCache` and
    `RequestCache` do.
  Not limited: reads (a spooled or ranged read fails after a minute without a byte), anything that
  writes, and whatever you do by yourself.
- Read-only is not your setting: say what you *can* do in `Capabilities`; the user decides per
  collection and per mount whether writes are allowed.
- File counts: keep `Counters` up to date if you know your tree's size. When the user ticks
  "Count files on start" the host walks your tree through `ListAsync`, eight folders at a time
  (`TreeCount`), unless your source implements `ICountable`, in which case it calls your
  `CountFilesAsync` instead (Mirror walks every configured path at the same time). A source with a
  cheaper listing of its own can pass it to `TreeCount.CountAsync` from there, as SSHFS does with
  SFTP. Return `true` from the plugin's `IsQuickToCount` when that walk is cheap for your kind of
  source (local disks): the checkbox then defaults on for new sources of it. Say `Complete` only
  when the number is the whole tree: the window drops the "+" for it, and the host skips its walk
  for a source already `Complete` when its start ends (Outlook knows a message's attachments only
  once it has opened the message, and an address list's entries once it has read the list, so its
  count says `Unknown` until it has done both for all of them; its `CountFilesAsync` does the rest,
  sixteen messages a request). An `ICountable` source is asked whenever the option is on,
  `Complete` or not, so that it knows the option is on (return at once when nothing is left); what
  it says with `Context.ReportProgress` while it counts shows on its tile ("Counting files: 1,200
  of 20,000"). Its count is one row in the Operations tab, showing the running total and the folder
  it has been in longest of those it is in now, with a row of its own for each folder it goes
  through. For a walk of your own, `using var at = Counters.EnterFolder(path)` says which folder it
  is in, and `at.Listed(entries)` and `at.Failed(error)` how it went; `TreeCount` and `KeptListings`
  do it for theirs. When `CountFilesAsync` returns the
  count is `Complete`, unless the source set `Unknown` itself because some of it could not be
  counted. A source that is slow to list should keep what that walk finds, so its folders open at
  once afterwards: `KeptListings` (below) does the walk and the keeping, and its `CountAsync` is
  the whole of such a source's `CountFilesAsync`.

## Settings

A plain POCO with public get/set properties. `[Setting]` gives the label and, optionally,
`Hint`, `Placeholder`, `Required`, `Kind`, `Group`, `Advanced`, `Order`, `Choices`, `Platforms` and `Primary`. With
`Kind = Auto` (the default) the form follows the property type: `bool` is a checkbox, `int`,
`long`, `double`, `float` and `decimal` are number boxes (nullable ones may be left empty), an
enum or a property with `Choices` is a drop-down, a `Secret` string is a masked password box,
anything else is a text box; `Multiline`, `FilePath` and `FolderPath` (with a Browse button)
are chosen explicitly. An empty box becomes null for a property declared nullable (`string?`,
`int?`) and `""` for a plain `string`, so you only ever see a null you declared. `Group` puts fields under a heading and `Advanced` collapses them. `Platforms`
(`new[] { "windows" }`, names as `OperatingSystem.IsOSPlatform` takes them) shows a field only on
those operating systems; the JSON keeps the value everywhere, so a shared settings file travels,
and your `Validate` should ignore the property elsewhere (`DriveLetter.Validate` is the helper
for a letter). The host builds the form, the
JSON (camelCase names in `sources.json`) and the secret handling: a `Secret` property is never
written to the settings files; it's kept in the protected secret store and filled back into your
POCO. Implement `IValidatable` to check settings before they're saved and `ITestable` to back a
Test button. When a hint or placeholder depends on the machine (an example path for this OS),
implement `ISettingTextProvider` on the plugin: `HintFor(propertyName)` and
`PlaceholderFor(propertyName)` are asked for each property and null keeps the attribute's text.
When which fields apply depends on what has been entered (one plugin for several kinds of upstream,
each with its own sign-in, like SharePoint's), implement `ISettingVisibility`: after every change
the form writes its values into a settings object and asks `IsVisible(settings, propertyName)` for
each property, hiding those you answer false for, and a group whose fields are all hidden. A hidden
field keeps its value in the JSON, and a parse error in it doesn't hold up the save, so your
`Validate` should ignore what it hides; a message it still returns for a hidden field is shown at
the top of the form.

Mark the one setting that says what the source is (a server's address, a site's URL) with
`Primary = true`: the Add source dialog asks it first, above the source's name. Then implement
`SuggestName(settings)` on the plugin (an `ISourcePlugin` member that returns null unless you
override it) to make a name from the settings as they stand, such as the server's name from its
address; the dialog keeps the Name box, and with it the default path, filled with it until the
person types a name of their own, and does the same when a source whose name is still yours is
edited later. Return something that is valid as a path segment (no
`\ / : * ? " < > |`, no leading or trailing dot or space), or null while there is nothing to go on.

To tidy settings before they are stored, implement `NormaliseSettings(settings)` (another optional
`ISourcePlugin` member) and change the object in place: the host calls it when a source is added
and when it is edited, then stores what it leaves and starts the source from that. SharePoint sorts
its site addresses there.

When sources of your kind can be found on the machine itself, implement `IDetectable` to back a
Detect button: `DetectAsync(progress, ct)` returns what you find as `DetectedSource`s, each a
one-line label and a settings object of your own settings type, filled in. The dialog lists them,
and the one chosen fills the form, the name following as it does when the person types; an empty
list says nothing was found. Answer `CanDetect` false where you cannot look, which leaves the button
out (the Outlook plugin reads classic Outlook's profiles, which are in the Windows registry).
Detection should read only what is already on the machine and sign in to nothing. The button sits
under the setting marked `Primary` in the Add source dialog, and beside Test otherwise.

## Prompts

When a source needs something only the user has (a PIN, a one-time code, a passphrase that
isn't stored), call `Context.PromptAsync(new PromptRequest(PromptKind.Password, title, message))`
from `InitialiseAsync`; `Text`, `YesNo` and `Choice` are the other kinds. The window shows a modal
dialog naming the source, `anyfs serve` asks on the console, and headless without a console the
call throws `SourceFailedException("Needs input: ...", permanent: true)`, so the source shows that
and waits for a Retry rather than looping. Prompts are serialised: two sources never ask at once.
A library that asks through a synchronous callback (SSH.NET's keyboard-interactive event) can
block on the prompt inside the callback, as `src/Sources/Sshfs/SftpPool.cs` does.

## Mount providers

A mount provider implements `IMountProviderPlugin` and returns an `IMount` per collection; the
mount gets an `IVirtualFileSystem` (the whole collection with the read-only layers applied, plus
`CanWrite(path)`) and an `IMountContext` (logger, a state folder per mount, a cache folder shared by
the provider's mounts for files that can always be made again, stats sink, health reports and
`AcquireSharedAsync` for one listener shared by every mount on the same port). Report where the
mount can be reached in `AccessPaths` and what Open should do in `OpenAction` (a path for the
file manager, a URL, a command to run first, or text to show). `BindAddress` parses the usual
bind-address setting and names the host for access paths. A provider that can install what it is
missing (WinFsp through winget) implements `IInstallableProvider`: the tile and the Add mount
dialog show its button while `UnavailableReason` is set, and retry the mount after a success.

## Caching helpers

Caching is the source's business; the SDK makes the common strategies one-liners:

- `ListingCache`: memoises listings for a TTL, shares one upstream call between concurrent
  misses, invalidate on writes (`Update` changes one name in place, also in a listing still on
  its way). For a source that is slow to list, `ListingCache.Kept` keeps each listing until it is
  listed afresh: call `RefreshAsync` from a walk of your tree now and then. Nothing is checked
  behind an answer: a client going through a kept tree asks for thousands of folders in seconds, and
  whatever it asks next would wait behind them all. A folder listed again soon after is no sign that
  the person pressed refresh either: programs list a folder over and over (opening a file in Adobe
  Acrobat does). `Held` looks at a listing without asking anything, `Asked` says whether a folder has
  been asked for, and an entry's `Key` is yours to keep what finding that thing again takes (a page's
  id), kept and saved with the listing, so an open need not walk down from the root. `OnListing` is
  told why each folder goes to the upstream; `KeptListings` logs it at debug.
- `KeptListings`: a slow source's listings kept, and the walks of its tree that fill them. Give it
  your listing, your `Counters` and `KeptListingsOptions`; answer `ListAsync` and stats from its
  `Cache`, and make `CountFilesAsync` its `CountAsync`: "Count files on start" is then the first
  walk, which lists every folder (eight at a time), counts as it goes and keeps what it saw, and a
  walk comes again every `WalkEvery` (30 minutes) after the last ends. A change upstream shows when
  a walk comes to it and at no other time. `StartWalks` starts them without the count.
  `StartWalksOfHeld` starts walks that go only through the folders that have been asked for, reading
  nothing nobody asked for, until the count is asked for: call it as your source starts unless you
  mean to walk everything anyway, or what was kept is never checked. The first comes at once where an
  earlier run saved listings. Where much is held below a folder (a client has been through it) such a
  walk uses `ListTree` all the same. The options shape the walk: `PartsBelow` walks the folders of a folder each on
  its own (SharePoint's sites, four folders of each at a time, 64 listings in flight in all);
  `LeftOut` names folders not worth a walk, listed when opened (ones that cost a request or more
  each), which makes the count a lower bound, and what has been opened of them the walks check like
  the rest; `ListTree` hands it a whole subtree at once where you have a quicker way than folder by
  folder (GitLab lists a repository a hundred entries a request), and a folder it fails for is listed
  alone, the rest of the walk still read at once. A folder that could not be listed makes the count a
  lower bound too.
  `SaveTo` keeps the listings in your state folder, in a database beside the file it names
  (`listings.db`), written as they change and committed every `SaveEvery`, thirty seconds, after each
  walk and when the source stops, so every folder opens at once from the first moment of the next
  start, which reads nothing back, a source stopped part way through its first walk goes on from where
  it was, and a server of tens of millions of files fits (`KeptListings.DiskStatistics` says what the
  database has done: reads, writes, commits, waits). Kept listings are held as bytes, a folder's
  entries made when a client asks (the last few thousand asked for stay made); `OnDisk = false` holds
  them all in memory instead, with the file written as they change (appended to, so a stop costs only
  what changed since) and read back at the next start; nothing moves between the two, and a file
  beside the database is deleted unread;
  `SaveKey` says what they were saved for (the account, the server, the settings that shape the tree
  and a version of your own that moves when what you list or how you measure files changes), and
  another's are not read. `StampOf` gives a folder's stamp: what its listing and every listing below
  it depend on, as the upstream tells it cheaply (a chat's version, a library's last change and item
  count, a project's last activity), given the stamp held, the same string back when nothing changed.
  A walk asks a stamped folder for its stamp first and, where it holds, keeps its listing and
  everything held below it without listing any of it, so a walk over a tree that has not changed,
  the first after a restart among them, asks for the stamps alone. A folder listed afresh keeps its
  old stamp until the walk has been through everything it found below it, so a walk that is stopped
  part way, or cannot list a folder below, leaves no new stamp over what it did not reach, and the
  next walk goes there again. (A folder that fails walk after walk holds the stamp above it up once
  only.) Once a `FullWalkEvery` (a day), a walk lists every folder whatever its stamp, for what a
  stamp does not cover; one in which a folder failed that had not failed in the walk before is still
  due. `ChangesOf` is for a stamped folder whose stamp has moved, where you can tell what changed
  below it more cheaply than you can read it whole (a tracker asked for the tickets updated since
  your last read): hand back a `TreeChanges`, the listings that changed, each whole, and the folders
  that are gone, and the walk keeps those and leaves every other listing held below the folder as it
  is, unread; a folder it then names with no listing held is walked as any other. Null says you
  cannot tell this time, and the folder is read by `ListTree` or alone. Jira and Confluence use it:
  one changed issue no longer costs a walk the whole project's listings.
  `KeepFailures` keeps a
  folder whose listing failed (nothing held for it) answering with that failure at once until the next
  walk, which asks again: a search that lists the tree over and over then pays for a folder the
  upstream refuses once, not on every pass. `ForgetFailures` lets them all go (a sign-in renewed), and
  a folder not found is never kept so. Teams, SharePoint and GitLab keep their
  listings so; their settings `KeptListings.KeepSetting` and `KeptListings.WalkSetting` give the
  same names to the same choices.
- `SpoolCache`: for upstreams that only stream sequentially. The first open starts the download
  into `Context.CacheDirectory`; any sub-range is served as soon as the file has reached it;
  concurrent readers share one download; eviction by size and age. An upstream that sends
  nothing for a minute fails the download, so its readers get an error rather than wait.
- `RandomAccessOverStream`: for upstreams that support ranged requests but hand back streams
  (SFTP, HTTP Range): keeps a few streams positioned where recent reads ended. A stream that goes
  quiet for a minute fails its read and is replaced.

## Testing

Reference `AnyFS.Sdk.Testing` and derive a test class from `SourceContractTests`: point it at an
initialised instance of your source and it checks list/stat/read/range/write semantics.
`TestSourceContext` and `TestMountContext` stand in for the host; `MemorySource` is an in-memory
source for testing a mount provider.

## What a plugin may use from the framework

The host is a trimmed single file. Besides the whole of `AnyFS.Sdk`, these framework assemblies
are kept intact and may be used freely:

`System.Private.CoreLib`, `System.Runtime`, `System.Collections`, `System.Collections.Concurrent`,
`System.Linq`, `System.Memory`, `System.Threading`, `System.Threading.Tasks`,
`System.IO.Compression`, `System.IO.Pipelines`, `System.Net.Http`, `System.Net.Primitives`,
`System.Text.Json`, `System.Text.RegularExpressions`, `System.Security.Cryptography`,
`System.Diagnostics.Process`, `System.ComponentModel.Primitives`,
`Microsoft.Extensions.Logging.Abstractions`.

Other framework assemblies are not there: the trimmed host does not carry them and a plugin
cannot ship one (a call into `System.Xml.Linq`, say, fails with `FileNotFoundException`; `anyfs
plugin check` points such references out). Your own NuGet packages ship beside your DLL: the host
loads each plugin in its own `AssemblyLoadContext` with `AnyFS.Sdk` resolved to the host's copy,
and resolves the rest from your `.deps.json`. Set `<EnableDynamicLoading>true</EnableDynamicLoading>`
in your project so the dependencies are copied next to it. Build for `net10.0`, not .NET Standard:
a `netstandard` facade keeps only the type forwards something in the host uses.

The host refuses a plugin built against a newer SDK than its own; the version is
`SdkInfo.SdkVersion`.
