using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using AnyFS.Sdk.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnyFS.Sdk.Tests;

/// <summary>A slow source's listings kept and its tree walked into them (spec 6.8), over a tree held in memory.</summary>
[TestClass]
public class KeptListingsTests
{
    private readonly ConcurrentDictionary<string, List<VfsEntry>> _tree = new(StringComparer.Ordinal)
    {
        [""] = [VfsEntry.Directory("docs"), VfsEntry.Directory("photos"), VfsEntry.File("readme.txt", 10)],
        ["docs"] = [VfsEntry.Directory("sub"), VfsEntry.File("a.txt", 1), VfsEntry.File("b.txt", 2)],
        ["docs/sub"] = [VfsEntry.File("c.txt", 3)],
        ["photos"] = [VfsEntry.File("p1.jpg", 100), VfsEntry.File("p2.jpg", 200)],
    };

    private readonly ConcurrentDictionary<string, int> _listed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, VfsException> _failing = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _held = new(StringComparer.Ordinal);
    private TaskCompletionSource? _gate;

    private int Listed(string path) => _listed.GetValueOrDefault(path);

    private async IAsyncEnumerable<VfsEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken ct)
    {
        _listed.AddOrUpdate(path, 1, (_, n) => n + 1);
        if (_gate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        if (_held.TryGetValue(path, out var held))
        {
            await held.Task.WaitAsync(ct);
        }

        if (_failing.TryGetValue(path, out var failure))
        {
            throw failure;
        }

        if (!_tree.TryGetValue(path, out var entries))
        {
            throw VfsException.NotFound(path);
        }

        foreach (var e in entries.ToList())
        {
            yield return e;
        }
    }

    private KeptListings Kept(SourceCounters counters, KeptListingsOptions? options = null, TimeProvider? time = null)
        => new(ListAsync, counters, NullLogger.Instance, options ?? new KeptListingsOptions { WalkEvery = TimeSpan.Zero }, time);

    // the folders' stamps, as a source would give them (none for a folder not here), and how often each was asked for
    private readonly ConcurrentDictionary<string, string> _stamps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _stamped = new(StringComparer.Ordinal);

    private ValueTask<string?> StampOf(string path, string? held, CancellationToken ct)
    {
        _stamped.AddOrUpdate(path, 1, (_, n) => n + 1);
        return ValueTask.FromResult(_stamps.GetValueOrDefault(path));
    }

    private static string TempFile() => Path.Combine(Path.GetTempPath(), $"anyfs-kept-{Guid.NewGuid():N}.json.gz");

    private static async Task UntilAsync(Func<bool> done, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!done())
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, what);
            await Task.Delay(10);
        }
    }

    [TestMethod]
    public async Task TheCountSaysWhichFolderItHasBeenInLongest()
    {
        var counters = new SourceCounters();
        _held[""] = new TaskCompletionSource();
        _held["docs"] = new TaskCompletionSource();
        _held["photos"] = new TaskCompletionSource();
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.Zero, Parallelism = 2, MaxInFlight = 2 });
        var counting = kept.CountAsync(CancellationToken.None);
        await UntilAsync(() => Listed("") == 1, "the root asked for");
        Assert.AreEqual("", counters.CurrentFolder, "the root, while it is listed");
        _held[""].SetResult();
        await UntilAsync(() => Listed("docs") == 1 && Listed("photos") == 1, "both folders asked for");

        // whichever of the two a worker went into first stays while the other ends, and the total goes on
        var longest = counters.CurrentFolder;
        Assert.IsTrue(longest is "docs" or "photos", $"in '{longest}'");
        var other = longest == "docs" ? "photos" : "docs";
        var before = counters.FilesKnown;
        _held[other].SetResult();
        await UntilAsync(() => counters.FilesKnown > before, "the other folder counted");
        Assert.AreEqual(longest, counters.CurrentFolder, "the slow one is what shows");
        _held[longest!].SetResult();
        await counting;
        Assert.IsNull(counters.CurrentFolder, "the count is over");
        Assert.AreEqual(6, counters.FilesKnown);
    }

    [TestMethod]
    public async Task AFolderIsWhereTheCountIsFromItsStampOn()
    {
        var counters = new SourceCounters();
        var stamp = new TaskCompletionSource();
        await using var kept = Kept(counters, new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            StampOf = async (path, _, ct) =>
            {
                if (path == "docs")
                {
                    await stamp.Task.WaitAsync(ct);
                }

                return null;
            },
        });
        var counting = kept.CountAsync(CancellationToken.None);
        await UntilAsync(() => counters.CurrentFolder == "docs", "in docs, while its stamp is read");
        Assert.AreEqual(0, Listed("docs"), "nothing listed of it yet");
        stamp.SetResult();
        await counting;
        Assert.IsNull(counters.CurrentFolder);
    }

    [TestMethod]
    public async Task AWalkAfterTheCountDoesNotSayItIsTheCount()
    {
        var counters = new SourceCounters();
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.FromMilliseconds(30) });
        await kept.CountAsync(CancellationToken.None);
        var listed = Listed("docs");
        _held["docs"] = new TaskCompletionSource();
        try
        {
            await UntilAsync(() => Listed("docs") > listed, "the next walk in docs");
            Assert.IsNull(counters.CurrentFolder, "it counts aside");
        }
        finally
        {
            _held["docs"].SetResult();
        }
    }

    [TestMethod]
    public async Task AWatcherHearsOfEveryFolderTheCountGoesThrough()
    {
        var watcher = new RecordingFolderWatcher();
        var counters = new SourceCounters { FolderWatcher = watcher };
        _failing["photos"] = new VfsException(VfsError.AccessDenied, "refused");
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.Zero, Parallelism = 1, MaxInFlight = 1 });
        await kept.CountAsync(CancellationToken.None);
        CollectionAssert.AreEquivalent(
            new[] { "in (root)", "listed (root) 3", "done (root)", "in docs", "listed docs 3", "done docs", "in docs/sub", "listed docs/sub 1", "done docs/sub", "in photos", "failed photos: refused", "done photos" },
            watcher.Lines.ToList(),
            string.Join("; ", watcher.Lines));
    }

    [TestMethod]
    public async Task AWalkHasDoneWithAFolderAndAllBelowItBeforeItGoesOnToTheNext()
    {
        // level by level, a big tree's walk came back to each folder after what it had asked about it had aged out, and asked it all again
        var watcher = new RecordingFolderWatcher();
        var counters = new SourceCounters { FolderWatcher = watcher };
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.Zero, Parallelism = 1, MaxInFlight = 1 });
        await kept.CountAsync(CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "in (root)", "in docs", "in docs/sub", "in photos" }, watcher.Lines.Where(l => l.StartsWith("in ", StringComparison.Ordinal)).ToList(), string.Join("; ", watcher.Lines));
    }

    [TestMethod]
    public async Task AWatcherHearsOfAFolderReadWholeAndOfOneKeptByItsStamp()
    {
        _stamps["docs"] = "v1";
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            Parallelism = 1,
            MaxInFlight = 1,
            StampOf = StampOf,
            ListTree = (path, _) => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(path != "photos" ? null : new Dictionary<string, IReadOnlyList<VfsEntry>>
            {
                ["photos"] = [VfsEntry.Directory("old"), VfsEntry.File("p1.jpg", 100)],
                ["photos/old"] = [VfsEntry.File("p0.jpg", 50)],
            }),
        };
        await using var kept = Kept(new SourceCounters(), options);

        var first = new RecordingFolderWatcher();
        await kept.WalkAsync(new SourceCounters { FolderWatcher = first }, full: false, CancellationToken.None);
        CollectionAssert.Contains(first.Lines.ToList(), "listed photos 3", "the folder and what is below it, read at once: " + string.Join("; ", first.Lines));
        CollectionAssert.Contains(first.Lines.ToList(), "listed docs 3");

        var second = new RecordingFolderWatcher();
        await kept.WalkAsync(new SourceCounters { FolderWatcher = second }, full: false, CancellationToken.None);
        CollectionAssert.Contains(second.Lines.ToList(), "kept docs", "its stamp holds: " + string.Join("; ", second.Lines));
        Assert.IsFalse(second.Lines.Contains("in docs/sub"), "what is held below it is kept with it");
    }

    [TestMethod]
    public async Task AFolderThatCannotBeListedLeavesTheCountInNoFolder()
    {
        var counters = new SourceCounters();
        _failing["docs"] = new VfsException(VfsError.AccessDenied, "refused");
        await using var kept = Kept(counters);
        await kept.CountAsync(CancellationToken.None);
        Assert.IsNull(counters.CurrentFolder);
    }

    [TestMethod]
    public async Task WalksOfWhatIsHeldGoIntoNothingNobodyAskedFor()
    {
        var counters = new SourceCounters();
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.FromMilliseconds(50) });
        await kept.Cache.GetAsync("", CancellationToken.None);
        await kept.Cache.GetAsync("docs", CancellationToken.None);
        _tree["docs"].Add(VfsEntry.File("new.txt", 4));

        kept.StartWalksOfHeld();
        await UntilAsync(() => kept.Cache.Held("docs")!.Count == 4, "the walk lists afresh what was asked for");
        await UntilAsync(() => Listed("docs") >= 3, "and again each interval");
        Assert.AreEqual(0, Listed("photos"), "nobody asked for it");
        Assert.AreEqual(0, Listed("docs/sub"), "nor for this");
        Assert.AreEqual(0, counters.FilesKnown, "no count without the count");
    }

    [TestMethod]
    public async Task AWalkOfWhatIsHeldKeepsByStampAndAsksAgainWhatFailed()
    {
        _stamps["docs"] = "v1";
        _failing["photos"] = new VfsException(VfsError.AccessDenied, "refused");
        var options = new KeptListingsOptions { WalkEvery = TimeSpan.FromMilliseconds(50), StampOf = StampOf, KeepFailures = true };
        await using var kept = Kept(new SourceCounters(), options);
        await kept.Cache.GetAsync("", CancellationToken.None);
        await kept.Cache.GetAsync("docs", CancellationToken.None);
        await kept.Cache.GetAsync("docs/sub", CancellationToken.None);
        await Assert.ThrowsExactlyAsync<VfsException>(async () => await kept.Cache.GetAsync("photos", CancellationToken.None));
        await Assert.ThrowsExactlyAsync<VfsException>(async () => await kept.Cache.GetAsync("photos", CancellationToken.None));
        Assert.AreEqual(1, Listed("photos"), "the failure answers");

        // the refusal gone, and docs/sub changed below a stamp that holds
        _failing.Clear();
        _tree["docs/sub"].Add(VfsEntry.File("d.txt", 4));
        kept.StartWalksOfHeld();
        await UntilAsync(() => kept.Cache.Held("photos") is not null, "the walk asks again what failed");
        Assert.AreEqual(1, Listed("docs"), "its stamp holds");
        Assert.AreEqual(1, Listed("docs/sub"), "below a stamp that holds");
        Assert.AreEqual(1, kept.Cache.Held("docs/sub")!.Count);

        // the stamp moves: what is held below it is listed afresh too
        _stamps["docs"] = "v2";
        await UntilAsync(() => kept.Cache.Held("docs/sub")!.Count == 2, "the walk after the stamp moved");
    }

    [TestMethod]
    public async Task TheCountTurnsWalksOfWhatIsHeldIntoWalksOfEveryFolder()
    {
        var counters = new SourceCounters();
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.FromMilliseconds(50) });
        await kept.Cache.GetAsync("", CancellationToken.None);
        kept.StartWalksOfHeld();
        await UntilAsync(() => Listed("") >= 2, "a walk of what is held");
        Assert.AreEqual(0, Listed("docs"));

        await kept.CountAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, Listed("docs/sub"), "every folder now");
        Assert.AreEqual((6L, 3L, EnumerationState.Complete), (counters.FilesKnown, counters.DirectoriesKnown, counters.State));
    }

    [TestMethod]
    public async Task TheCountDoesNotWaitForTheNextWalkOfWhatIsHeld()
    {
        var counters = new SourceCounters();
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.FromMinutes(30) });
        await kept.Cache.GetAsync("", CancellationToken.None);
        kept.StartWalksOfHeld();
        await Task.Delay(50);
        Assert.AreEqual(1, Listed(""), "nothing saved: nothing to check yet");

        await kept.CountAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(6, counters.FilesKnown);
    }

    [TestMethod]
    public async Task WhatAnEarlierRunSavedIsCheckedAsTheSourceStarts()
    {
        var file = TempFile();
        try
        {
            var options = new KeptListingsOptions { WalkEvery = TimeSpan.FromMinutes(30), SaveTo = file, OnDisk = false, SaveKey = "jane@contoso.com" };
            await using (var first = Kept(new SourceCounters(), options))
            {
                await first.Cache.GetAsync("", CancellationToken.None);
                await first.Cache.GetAsync("docs", CancellationToken.None);
            }

            _listed.Clear();
            _tree["docs"].Add(VfsEntry.File("new.txt", 4));
            await using var next = Kept(new SourceCounters(), options);
            next.StartWalksOfHeld();
            await UntilAsync(() => next.Cache.Held("docs")!.Count == 4, "the first walk, half an hour before the next");
            Assert.AreEqual(0, Listed("photos"), "nobody asked for it");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task AWalkOfWhatIsHeldReadsAtOnceWhereMuchIsHeld()
    {
        var trees = new ConcurrentBag<string>();
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.FromMilliseconds(50),
            ListTree = (folder, _) =>
            {
                if (folder is "docs" or "photos")
                {
                    trees.Add(folder);
                    return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(new Dictionary<string, IReadOnlyList<VfsEntry>> { [folder] = _tree[folder] });
                }

                return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(null);
            },
        };

        // a client has been through docs: more than a few folders held below it; of photos only the folder
        for (var i = 0; i < 60; i++)
        {
            _tree[$"docs/{i}"] = [];
        }

        await using var kept = Kept(new SourceCounters(), options);
        await kept.Cache.GetAsync("", CancellationToken.None);
        await kept.Cache.GetAsync("docs", CancellationToken.None);
        await kept.Cache.GetAsync("photos", CancellationToken.None);
        for (var i = 0; i < 60; i++)
        {
            await kept.Cache.GetAsync($"docs/{i}", CancellationToken.None);
        }

        kept.StartWalksOfHeld();
        await UntilAsync(() => trees.Contains("docs"), "read at once");
        await UntilAsync(() => Listed("photos") >= 2, "listed alone");
        Assert.IsFalse(trees.Contains("photos"), "little held: nothing read that nobody asked for");
    }

    [TestMethod]
    public async Task ACountAskedForAsTheSourceStartsIsItsFirstWalk()
    {
        var counters = new SourceCounters();
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.Zero });
        kept.StartWalksOfHeld();
        await kept.CountAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, Listed(""), "no walk of what is held before it");
        Assert.AreEqual(6, counters.FilesKnown);
    }

    [TestMethod]
    public async Task AFolderLeftOutIsWalkedAsFarAsItHasBeenOpened()
    {
        _tree["docs/sub"] = [VfsEntry.Directory("deep"), VfsEntry.Directory("deeper")];
        _tree["docs/sub/deep"] = [VfsEntry.File("c.txt", 3)];
        _tree["docs/sub/deeper"] = [VfsEntry.File("e.txt", 5)];
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            LeftOut = (folder, _) => ValueTask.FromResult<IReadOnlySet<string>?>(folder == "docs" ? new HashSet<string> { "sub" } : null),
        };
        await using var kept = Kept(new SourceCounters(), options);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(0, Listed("docs/sub"), "not opened: not walked into");

        await kept.Cache.GetAsync("docs/sub", CancellationToken.None);
        await kept.Cache.GetAsync("docs/sub/deep", CancellationToken.None);
        await kept.WalkAsync(new SourceCounters(), CancellationToken.None);
        Assert.AreEqual(2, Listed("docs/sub"), "opened: walked, so a change there shows like any other");
        Assert.AreEqual(2, Listed("docs/sub/deep"));
        Assert.AreEqual(0, Listed("docs/sub/deeper"), "not opened");
    }

    [TestMethod]
    public async Task WhatCannotBeReadAtOnceIsWalkedFolderByFolder()
    {
        var asked = 0;
        var counters = new SourceCounters();
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            Parallelism = 1,
            ListTree = (folder, _) =>
            {
                if (folder is "docs" or "photos")
                {
                    Interlocked.Increment(ref asked);
                    throw new VfsException(VfsError.Unavailable, "too much at once");
                }

                return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(null);
            },
        };
        await using var kept = Kept(counters, options);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(2, asked, "each asked for once: one that cannot be read at once says nothing of the next");
        Assert.AreEqual((1, 1, 1), (Listed("docs"), Listed("docs/sub"), Listed("photos")), "each listed alone");
        Assert.AreEqual((6L, EnumerationState.Complete), (counters.FilesKnown, counters.State), "nothing left out");
    }

    [TestMethod]
    public async Task AFolderThatCannotBeReadAtOnceIsListedAloneAndTheRestStillReadAtOnce()
    {
        // until 22-Nov-2026 one folder that could not be read at once sent the rest of the walk folder by folder: on a big
        // GitLab, one folder gone since its parent was listed made every project after it cost a request a folder
        var asked = new ConcurrentQueue<string>();
        var counters = new SourceCounters();
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            Parallelism = 1,
            ListTree = (folder, _) =>
            {
                asked.Enqueue(folder);
                return folder switch
                {
                    "docs" => throw new VfsException(VfsError.Unavailable, "too much at once"),
                    "photos" => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(new Dictionary<string, IReadOnlyList<VfsEntry>> { ["photos"] = _tree["photos"] }),
                    _ => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(null),
                };
            },
        };
        await using var kept = Kept(counters, options);
        await kept.CountAsync(CancellationToken.None);
        CollectionAssert.Contains(asked.ToArray(), "photos", "asked for at once though docs could not be");
        Assert.AreEqual((1, 1, 0), (Listed("docs"), Listed("docs/sub"), Listed("photos")), "docs and what is below it listed alone, photos read at once");
        Assert.AreEqual((6L, EnumerationState.Complete), (counters.FilesKnown, counters.State), "nothing left out");
    }

    [TestMethod]
    public async Task AFolderThatFailsMakesTheCountALowerBoundAndTheNextWalkAsksAgain()
    {
        _failing["photos"] = new VfsException(VfsError.Unavailable, "no answer");
        var counters = new SourceCounters();
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.FromMilliseconds(50) });
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(4, counters.FilesKnown);
        Assert.AreEqual(EnumerationState.Unknown, counters.State, "what could not be listed may hold more");

        _failing.Clear();
        await UntilAsync(() => counters.FilesKnown == 6 && counters.State == EnumerationState.Complete, "the next walk");
    }

    [TestMethod]
    public async Task TheCountWalksEveryFolderAndKeepsWhatItListed()
    {
        var counters = new SourceCounters();
        await using var kept = Kept(counters);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(6, counters.FilesKnown);
        Assert.AreEqual(3, counters.DirectoriesKnown);
        Assert.AreEqual(EnumerationState.Complete, counters.State);

        // what the host's generic walk counts of the same tree
        var generic = new SourceCounters();
        await TreeCount.CountAsync(new ListingSource(ListAsync), generic, TreeCount.DefaultParallelism, null, CancellationToken.None);
        Assert.AreEqual(generic.FilesKnown, counters.FilesKnown);
        Assert.AreEqual(generic.DirectoriesKnown, counters.DirectoriesKnown);

        // every folder answers from what the walk saw
        _listed.Clear();
        foreach (var folder in new[] { "", "docs", "docs/sub", "photos" })
        {
            await kept.Cache.GetAsync(folder, CancellationToken.None);
        }

        Assert.AreEqual(2, (await kept.Cache.StatAsync("docs/b.txt", CancellationToken.None))!.Length);
        Assert.IsTrue(_listed.IsEmpty, "nothing listed again: " + string.Join(", ", _listed.Keys));
    }

    [TestMethod]
    public async Task WithoutKeepingTheCountIsOneWalkAndListingsLastTheirTime()
    {
        var time = new FakeTime();
        var counters = new SourceCounters();
        await using var kept = Kept(counters, new KeptListingsOptions { Keep = false }, time);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(6, counters.FilesKnown);
        Assert.AreEqual(EnumerationState.InProgress, counters.State, "the host says Complete when the count returns");

        await kept.Cache.GetAsync("docs", CancellationToken.None);
        var listed = Listed("docs");
        time.Advance(TimeSpan.FromSeconds(3));
        await kept.Cache.GetAsync("docs", CancellationToken.None);
        Assert.AreEqual(listed + 1, Listed("docs"), "two seconds, then listed again");
    }

    [TestMethod]
    public async Task FoldersLeftOutAreListedWhenOpenedAndMakeTheCountALowerBound()
    {
        var counters = new SourceCounters();
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            LeftOut = (folder, _) => ValueTask.FromResult<IReadOnlySet<string>?>(folder == "docs" ? new HashSet<string> { "sub" } : null),
        };
        await using var kept = Kept(counters, options);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(0, Listed("docs/sub"), "not walked into");
        Assert.AreEqual(5, counters.FilesKnown, "its file not counted");
        Assert.AreEqual(3, counters.DirectoriesKnown, "though it is counted as a folder");
        Assert.AreEqual(EnumerationState.Unknown, counters.State, "a lower bound");

        await kept.Cache.GetAsync("docs/sub", CancellationToken.None);
        Assert.AreEqual(1, Listed("docs/sub"), "listed when opened");
    }

    [TestMethod]
    public async Task AWholeSubtreeGivenAtOnceIsKeptAndCountedWithoutListingItsFolders()
    {
        var counters = new SourceCounters();
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            ListTree = (folder, _) => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(folder != "docs" ? null : new Dictionary<string, IReadOnlyList<VfsEntry>>
            {
                ["docs"] = _tree["docs"],
                ["docs/sub"] = [VfsEntry.File("c.txt", 3), VfsEntry.File("given.txt", 5)],
            }),
        };
        await using var kept = Kept(counters, options);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(0, Listed("docs") + Listed("docs/sub"), "neither listed alone");
        Assert.AreEqual(1, Listed("photos"));
        Assert.AreEqual(7, counters.FilesKnown, "the subtree's files as given");
        Assert.AreEqual(EnumerationState.Complete, counters.State);
        Assert.AreEqual(5, (await kept.Cache.StatAsync("docs/sub/given.txt", CancellationToken.None))!.Length, "kept as given");
        Assert.AreEqual(0, Listed("docs/sub"));
    }

    /// <summary>
    /// A source that can tell what changed below a stamped folder is asked that when the stamp has moved, and those
    /// listings alone are kept anew: the rest stands as where the stamp holds, unread. The folder was read whole again,
    /// every listing of it made and compared, for one change in it (the review of 21-Nov-2026, P12).
    /// </summary>
    [TestMethod]
    public async Task AStampedFolderWhoseSourceTellsWhatChangedKeepsThoseListingsAndLeavesTheRest()
    {
        var stamp = "1";
        var asked = new List<(string Folder, string Held)>();
        var whole = 0;
        TreeChanges? changes = null;
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            Parallelism = 1,
            MaxInFlight = 1,
            StampOf = (folder, _, _) => ValueTask.FromResult(folder == "docs" ? stamp : null),
            ListTree = (folder, _) =>
            {
                if (folder != "docs")
                {
                    return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(null);
                }

                whole++;
                return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(_tree.Where(p => p.Key.StartsWith("docs", StringComparison.Ordinal)).ToDictionary(p => p.Key, p => (IReadOnlyList<VfsEntry>)p.Value.ToList()));
            },
            ChangesOf = (folder, held, _) =>
            {
                asked.Add((folder, held));
                return Task.FromResult(changes);
            },
        };
        await using var kept = Kept(new SourceCounters(), options);
        await kept.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        Assert.AreEqual((1, 0), (whole, asked.Count), "nothing held of it yet: read whole, and not asked what changed");

        // the stamp holds: nothing asked at all
        await kept.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        Assert.AreEqual((1, 0), (whole, asked.Count));

        // a file added in docs/sub: its listing alone is given, and kept
        stamp = "2";
        _tree["docs/sub"] = [VfsEntry.File("c.txt", 3), VfsEntry.File("d.txt", 4)];
        changes = new TreeChanges(new Dictionary<string, IReadOnlyList<VfsEntry>> { ["docs/sub"] = _tree["docs/sub"] }, []);
        var counters = new SourceCounters();
        await kept.WalkAsync(counters, full: false, CancellationToken.None);
        CollectionAssert.AreEqual(new[] { ("docs", "1") }, asked, "asked once, with the stamp that was held");
        Assert.AreEqual(1, whole, "not read whole again");
        Assert.AreEqual((0, 0), (Listed("docs"), Listed("docs/sub")), "and no folder of it listed alone");
        CollectionAssert.AreEqual(new[] { "c.txt", "d.txt" }, kept.Cache.Held("docs/sub")!.Select(e => e.Name).ToArray());
        Assert.AreEqual("2", kept.Cache.StampHeld("docs"), "the stamp read now is on the folder, whose own listing stands");
        Assert.AreEqual((7L, 3L), (counters.FilesKnown, counters.DirectoriesKnown), "counted whole: what changed and what was left");

        // a folder that goes by another name now, and one that is new with no listing given for it: the old one is let
        // go with what was below it, and the new one walked as any folder with no listing held
        stamp = "3";
        _tree.TryRemove("docs/sub", out _);
        _tree["docs"] = [VfsEntry.Directory("sub2"), VfsEntry.Directory("fresh"), VfsEntry.File("a.txt", 1), VfsEntry.File("b.txt", 2)];
        _tree["docs/sub2"] = [VfsEntry.File("c.txt", 3)];
        _tree["docs/fresh"] = [VfsEntry.File("f.txt", 6)];
        changes = new TreeChanges(new Dictionary<string, IReadOnlyList<VfsEntry>> { ["docs"] = _tree["docs"], ["docs/sub2"] = _tree["docs/sub2"] }, ["docs/sub"]);
        counters = new SourceCounters();
        await kept.WalkAsync(counters, full: false, CancellationToken.None);
        Assert.IsNull(kept.Cache.Held("docs/sub"), "gone");
        Assert.AreEqual("c.txt", kept.Cache.Held("docs/sub2")!.Single().Name);
        Assert.AreEqual((0, 0, 1), (Listed("docs"), Listed("docs/sub2"), Listed("docs/fresh")), "the folder no listing came for is listed, alone");
        Assert.AreEqual("3", kept.Cache.StampHeld("docs"));
        Assert.AreEqual((7L, 4L), (counters.FilesKnown, counters.DirectoriesKnown));
        Assert.AreEqual(1, whole);

        // a source that cannot tell this time, and one that fails at it: read whole, as a folder whose stamp moved was
        stamp = "4";
        changes = null;
        await kept.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        Assert.AreEqual(2, whole);
        Assert.AreEqual("4", kept.Cache.StampHeld("docs"));

        // and a walk that lists every folder whatever its stamp does not ask
        asked.Clear();
        stamp = "5";
        changes = new TreeChanges(new Dictionary<string, IReadOnlyList<VfsEntry>>(), []);
        await kept.WalkAsync(new SourceCounters(), full: true, CancellationToken.None);
        Assert.AreEqual((3, 0), (whole, asked.Count));
    }

    [TestMethod]
    public async Task ASourceThatFailsToTellWhatChangedHasItsFolderReadWhole()
    {
        var stamp = "1";
        var whole = 0;
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            Parallelism = 1,
            StampOf = (folder, _, _) => ValueTask.FromResult(folder == "docs" ? stamp : null),
            ListTree = (folder, _) =>
            {
                if (folder != "docs")
                {
                    return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(null);
                }

                whole++;
                return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(new Dictionary<string, IReadOnlyList<VfsEntry>> { ["docs"] = _tree["docs"], ["docs/sub"] = _tree["docs/sub"] });
            },
            ChangesOf = (_, _, _) => throw new VfsException(VfsError.Unavailable, "no answer"),
        };
        await using var kept = Kept(new SourceCounters(), options);
        await kept.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        stamp = "2";
        var counters = new SourceCounters();
        await kept.WalkAsync(counters, full: false, CancellationToken.None);
        Assert.AreEqual(2, whole);
        Assert.AreEqual("2", kept.Cache.StampHeld("docs"));
        Assert.AreEqual(6L, counters.FilesKnown);
    }

    [TestMethod]
    public async Task ATreeReadAtOnceCanStampEveryFolderSoALaterWalkListsOnlyTheOnesThatChanged()
    {
        // a source whose stamp says of a folder what it says of all below it (Artifactory's: the time its listings are as of)
        var stamps = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var reads = 0;
        var whole = true;
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            Parallelism = 1,
            MaxInFlight = 1,
            StampWholeTree = true,
            StampOf = (path, held, _) => ValueTask.FromResult(path.Length == 0 ? null : stamps.GetValueOrDefault(path) ?? held ?? "t1"),
            ListTree = (folder, _) =>
            {
                if (folder != "docs" || !whole)
                {
                    return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(null);
                }

                reads++;
                return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<VfsEntry>>?>(new Dictionary<string, IReadOnlyList<VfsEntry>>
                {
                    ["docs"] = [VfsEntry.Directory("sub"), VfsEntry.Directory("other"), VfsEntry.File("a.txt", 1)],
                    ["docs/sub"] = _tree["docs/sub"],
                    ["docs/other"] = [VfsEntry.File("o.txt", 4)],
                });
            },
        };
        _tree["docs"] = [VfsEntry.Directory("sub"), VfsEntry.Directory("other"), VfsEntry.File("a.txt", 1)];
        _tree["docs/other"] = [VfsEntry.File("o.txt", 4)];
        await using var kept = Kept(new SourceCounters(), options);
        await kept.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
        Assert.AreEqual(1, reads);
        Assert.AreEqual("t1", kept.Cache.StampHeld("docs"));
        Assert.AreEqual("t1", kept.Cache.StampHeld("docs/sub"), "every folder of the tree has the stamp read for its root");
        Assert.AreEqual("t1", kept.Cache.StampHeld("docs/other"));

        // something changed in docs/sub: the source says so of it and of the folder above, and lists each alone
        _tree["docs/sub"] = [VfsEntry.File("c.txt", 3), VfsEntry.File("new.txt", 9)];
        stamps["docs"] = "t2";
        stamps["docs/sub"] = "t2";
        whole = false;
        var watcher = new RecordingFolderWatcher();
        await kept.WalkAsync(new SourceCounters { FolderWatcher = watcher }, full: false, CancellationToken.None);
        Assert.AreEqual(1, Listed("docs"));
        Assert.AreEqual(1, Listed("docs/sub"));
        Assert.AreEqual(0, Listed("docs/other"), "kept by its own stamp: " + string.Join("; ", watcher.Lines));
        CollectionAssert.Contains(watcher.Lines.ToList(), "kept docs/other");
        Assert.AreEqual(2, kept.Cache.Held("docs/sub")!.Count);
        Assert.AreEqual("t2", kept.Cache.StampHeld("docs/sub"));
        Assert.AreEqual("t1", kept.Cache.StampHeld("docs/other"));
    }

    [TestMethod]
    public async Task AFolderThatCannotBeListedIsLeftOutAndTheRestCounted()
    {
        _tree["docs"] = [VfsEntry.Directory("gone"), VfsEntry.File("a.txt", 1)];
        var counters = new SourceCounters();
        await using var kept = Kept(counters);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(1 + 1 + 2, counters.FilesKnown);
        Assert.AreEqual(EnumerationState.Complete, counters.State, "a folder that fails is no folder left out on purpose");
    }

    [TestMethod]
    public async Task PartsAreWalkedAtOnceAFewFoldersOfEachAtATime()
    {
        foreach (var part in new[] { "docs", "photos" })
        {
            _tree[part] = Enumerable.Range(0, 12).Select(i => VfsEntry.Directory($"f{i}")).ToList();
            for (var i = 0; i < 12; i++)
            {
                _tree[$"{part}/f{i}"] = [VfsEntry.File("x.txt", 1)];
            }
        }

        var inFlight = new ConcurrentDictionary<string, int>();
        var most = new ConcurrentDictionary<string, int>();
        async IAsyncEnumerable<VfsEntry> SlowAsync(string path, [EnumeratorCancellation] CancellationToken ct)
        {
            var part = path.Split('/')[0];
            var now = inFlight.AddOrUpdate(part, 1, (_, n) => n + 1);
            most.AddOrUpdate(part, now, (_, n) => Math.Max(n, now));
            await Task.Delay(20, ct);
            inFlight.AddOrUpdate(part, 0, (_, n) => n - 1);
            await foreach (var e in ListAsync(path, ct))
            {
                yield return e;
            }
        }

        var counters = new SourceCounters();
        var options = new KeptListingsOptions { WalkEvery = TimeSpan.Zero, Parallelism = 2, PartsBelow = (folder, _) => ValueTask.FromResult(folder.Length == 0) };
        await using var kept = new KeptListings(SlowAsync, counters, NullLogger.Instance, options);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(1 + 24, counters.FilesKnown);
        foreach (var part in new[] { "docs", "photos" })
        {
            Assert.AreEqual(2, most[part], $"{part}: two folders at a time");
        }
    }

    [TestMethod]
    public async Task PartsTakeTurnsAsManyAtATimeAsSetInTheOrderFound()
    {
        // four parts of two folders each; every listing takes a moment, so parts walking together overlap
        var tree = new Dictionary<string, List<VfsEntry>>(StringComparer.Ordinal) { [""] = [] };
        foreach (var part in new[] { "a", "b", "c", "d" })
        {
            tree[""].Add(VfsEntry.Directory(part));
            tree[part] = [VfsEntry.Directory("x"), VfsEntry.Directory("y"), VfsEntry.File("f.txt", 1)];
            tree[$"{part}/x"] = [VfsEntry.File("g.txt", 1)];
            tree[$"{part}/y"] = [VfsEntry.File("h.txt", 1)];
        }

        // a walk with so many parts at once: the most that had a listing in flight together, and the order they began in
        async Task<(int Most, List<string> Started)> WalkAsync(int partsAtOnce)
        {
            var inFlight = new Dictionary<string, int>(StringComparer.Ordinal);
            var started = new List<string>();
            var most = 0;
            async IAsyncEnumerable<VfsEntry> SlowAsync(string path, [EnumeratorCancellation] CancellationToken ct)
            {
                var part = path.Split('/')[0];
                if (part.Length > 0)
                {
                    lock (inFlight)
                    {
                        if (!started.Contains(part))
                        {
                            started.Add(part);
                        }

                        inFlight[part] = inFlight.GetValueOrDefault(part) + 1;
                        most = Math.Max(most, inFlight.Count);
                    }
                }

                try
                {
                    await Task.Delay(15, ct);
                    foreach (var e in tree[path])
                    {
                        yield return e;
                    }
                }
                finally
                {
                    if (part.Length > 0)
                    {
                        lock (inFlight)
                        {
                            if (--inFlight[part] == 0)
                            {
                                inFlight.Remove(part);
                            }
                        }
                    }
                }
            }

            var counters = new SourceCounters();
            var options = new KeptListingsOptions { WalkEvery = TimeSpan.Zero, Parallelism = 2, PartsBelow = (folder, _) => ValueTask.FromResult(folder.Length == 0), PartsAtOnce = partsAtOnce };
            await using var kept = new KeptListings(SlowAsync, counters, NullLogger.Instance, options);
            await kept.CountAsync(CancellationToken.None);
            Assert.AreEqual(12, counters.FilesKnown, "every part walked");
            return (most, started);
        }

        var (most, started) = await WalkAsync(2);
        Assert.AreEqual(2, most, "two parts at a time, no more");
        CollectionAssert.AreEquivalent(new[] { "a", "b" }, started.Take(2).ToList(), "the first two found go first");

        // two turns that come free together (a and b ending at once) are taken together, and which of their parts begins first
        // is anyone's guess (CI, 6-Nov-2026: d before c): one at a time, each turn comes free alone, and the order found shows
        (most, started) = await WalkAsync(1);
        Assert.AreEqual(1, most, "one part at a time");
        CollectionAssert.AreEqual(new[] { "a", "b", "c", "d" }, started, $"each in the order it was found: {string.Join(", ", started)}");
    }

    [TestMethod]
    public async Task TheWalksComeAgainAndShowTheirTotalWhenDone()
    {
        var counters = new SourceCounters();
        await using var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.FromMilliseconds(50) });
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(6, counters.FilesKnown);

        // changed upstream: the next walk lists it afresh, counts aside, and shows the total when done
        _tree["photos"] = [.. _tree["photos"], VfsEntry.File("p3.jpg", 300)];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (counters.FilesKnown != 7 || (await kept.Cache.GetAsync("photos", CancellationToken.None)).Count != 3)
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, "the next walk");
            Assert.IsTrue(counters.FilesKnown is 6 or 7, $"never a count half way: {counters.FilesKnown}");
            await Task.Delay(10);
        }

        Assert.AreEqual(EnumerationState.Complete, counters.State);
    }

    [TestMethod]
    public async Task TheCountSaysHowTheWalkEndedThoughItEndedBeforeTheCountAsked()
    {
        var counters = new SourceCounters();
        var options = new KeptListingsOptions
        {
            WalkEvery = TimeSpan.Zero,
            LeftOut = (folder, _) => ValueTask.FromResult<IReadOnlySet<string>?>(folder == "docs" ? new HashSet<string> { "sub" } : null),
        };
        await using var kept = Kept(counters, options);

        // the source starts the walks itself (SharePoint does); the host marks the count in progress when it asks
        kept.StartWalks();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (counters.State != EnumerationState.Unknown)
        {
            Assert.IsTrue(DateTime.UtcNow < deadline, "the walk");
            await Task.Delay(10);
        }

        counters.SetState(EnumerationState.InProgress);
        await kept.CountAsync(CancellationToken.None);
        Assert.AreEqual(EnumerationState.Unknown, counters.State);
    }

    [TestMethod]
    public async Task DisposingStopsTheWalksAndTheCountWaitingForThem()
    {
        _gate = new TaskCompletionSource();
        var counters = new SourceCounters();
        var kept = Kept(counters, new KeptListingsOptions { WalkEvery = TimeSpan.FromMinutes(30) });
        var counting = kept.CountAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.IsFalse(counting.IsCompleted, "the walk waits on the upstream");
        await kept.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        await counting.WaitAsync(TimeSpan.FromSeconds(10));

        // and none starts again
        kept.StartWalks();
        Assert.AreEqual(1, Listed(""));
    }

    [TestMethod]
    public async Task SavedListingsAnswerTheNextRunUntilAWalkListsThemAfresh()
    {
        var file = Path.Combine(Path.GetTempPath(), $"anyfs-kept-{Guid.NewGuid():N}.json.gz");
        try
        {
            var options = new KeptListingsOptions { WalkEvery = TimeSpan.Zero, SaveTo = file, OnDisk = false, SaveKey = "jane@contoso.com" };
            await using (var first = Kept(new SourceCounters(), options))
            {
                await first.Cache.GetAsync("", CancellationToken.None);
                await first.Cache.GetAsync("docs", CancellationToken.None);
            }

            Assert.IsTrue(File.Exists(file), "saved when the source stops");
            _listed.Clear();
            _tree["docs"].Add(VfsEntry.File("new.txt", 4));

            // the next run: the saved listing at once, without the upstream, nothing behind that answer; a walk lists it afresh
            await using (var next = Kept(new SourceCounters(), options))
            {
                var docs = await next.Cache.GetAsync("docs", CancellationToken.None);
                CollectionAssert.AreEqual(new[] { "sub", "a.txt", "b.txt" }, docs.Select(e => e.Name).ToArray(), "what the last run saw");
                await Task.Delay(50);
                Assert.AreEqual(0, Listed("docs"), "nothing behind the answer");

                await next.WalkAsync(new SourceCounters(), CancellationToken.None);
                Assert.AreEqual(1, Listed("docs"), "listed afresh by the walk");
                Assert.AreEqual(4, (await next.Cache.GetAsync("docs", CancellationToken.None)).Count);
            }

            // another account's saved listings are not read
            _listed.Clear();
            await using (var other = Kept(new SourceCounters(), options with { SaveKey = "john@contoso.com" }))
            {
                await other.Cache.GetAsync("docs", CancellationToken.None);
                Assert.AreEqual(1, Listed("docs"), "listed, not answered from jane's");
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task AWalkThatFindsNothingChangedSavesNothingAgain()
    {
        var file = TempFile();
        try
        {
            _stamps["docs"] = "v1";
            _stamps["photos"] = "v1";
            var options = new KeptListingsOptions { WalkEvery = TimeSpan.Zero, SaveTo = file, OnDisk = false, SaveKey = "jane@contoso.com", StampOf = StampOf };
            var then = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            await using (var kept = Kept(new SourceCounters(), options))
            {
                await kept.CountAsync(CancellationToken.None);
                Assert.IsTrue(File.Exists(file), "saved after the first walk");
                File.SetLastWriteTimeUtc(file, then);

                // the root is listed again (it has no stamp) and found as it was; the stamped folders are kept: nothing to save
                await kept.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
            }

            Assert.AreEqual(then, File.GetLastWriteTimeUtc(file), "not written again when the source stopped");

            // a change: the next run's walk finds it, and saves
            _tree["docs"].Add(VfsEntry.File("new.txt", 4));
            _stamps["docs"] = "v2";
            await using (var next = Kept(new SourceCounters(), options))
            {
                await next.WalkAsync(new SourceCounters(), full: false, CancellationToken.None);
            }

            Assert.AreNotEqual(then, File.GetLastWriteTimeUtc(file), "saved with the change");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task AFolderWhoseStampHoldsIsKeptWithEverythingBelowItFromTheLastRun()
    {
        var file = TempFile();
        try
        {
            _stamps["docs"] = "v1";
            _stamps["photos"] = "v1";
            var options = new KeptListingsOptions { WalkEvery = TimeSpan.Zero, SaveTo = file, OnDisk = false, SaveKey = "jane@contoso.com", StampOf = StampOf };
            await using (var first = Kept(new SourceCounters(), options))
            {
                await first.CountAsync(CancellationToken.None);
            }

            // photos changed, and its stamp with it; docs/sub changed too but docs' stamp did not: the kept listing stands
            _listed.Clear();
            _tree["photos"].Add(VfsEntry.File("p3.jpg", 300));
            _stamps["photos"] = "v2";
            _tree["docs/sub"].Add(VfsEntry.File("d.txt", 4));
            var counters = new SourceCounters();
            await using var next = Kept(counters, options);
            await next.CountAsync(CancellationToken.None);

            Assert.AreEqual(1, Listed(""), "the root has no stamp: listed");
            Assert.AreEqual(1, Listed("photos"), "its stamp moved: listed");
            Assert.AreEqual(0, Listed("docs"), "its stamp holds: kept");
            Assert.AreEqual(0, Listed("docs/sub"), "below a folder whose stamp holds: kept");
            Assert.AreEqual((7L, 3L, EnumerationState.Complete), (counters.FilesKnown, counters.DirectoriesKnown, counters.State), "the kept folders counted with the listed");
            CollectionAssert.AreEqual(new[] { "c.txt" }, (await next.Cache.GetAsync("docs/sub", CancellationToken.None)).Select(e => e.Name).ToArray(), "as the last run saw it");
            Assert.AreEqual("v2", next.Cache.StampHeld("photos"), "the stamp read before the listing, kept with it");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task AFolderLeftOutIsRememberedFromOneRunToTheNext()
    {
        // keeping a folder by its stamp, a walk has to know that one below it with no listing was left out on purpose: asking the
        // source meant the source listing all above it again, thousands of times at every start of a big GitLab
        var file = TempFile();
        try
        {
            _stamps["docs"] = "v1";
            var asked = 0;
            var options = new KeptListingsOptions
            {
                WalkEvery = TimeSpan.Zero,
                SaveTo = file,
                OnDisk = false,
                SaveKey = "jane@contoso.com",
                StampOf = StampOf,
                LeftOut = (path, _) =>
                {
                    Interlocked.Increment(ref asked);
                    return ValueTask.FromResult<IReadOnlySet<string>?>(path == "docs" ? new HashSet<string> { "sub" } : null);
                },
            };
            await using (var first = Kept(new SourceCounters(), options))
            {
                await first.CountAsync(CancellationToken.None);
            }

            Assert.AreEqual(0, Listed("docs/sub"), "left out");
            Assert.IsTrue(asked > 0);

            _listed.Clear();
            asked = 0;
            var counters = new SourceCounters();
            await using var next = Kept(counters, options);
            await next.CountAsync(CancellationToken.None);
            Assert.AreEqual(0, Listed("docs"), "its stamp holds: kept");
            Assert.AreEqual(0, Listed("docs/sub"), "still left out");
            Assert.AreEqual(1, asked, "only about what was listed afresh, the root: not about what was kept");
            Assert.AreEqual(EnumerationState.Unknown, counters.State, "and the count says what it left out");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task AnEntrysKeyIsSavedWithItsListing()
    {
        var file = TempFile();
        try
        {
            _tree["docs"][1] = _tree["docs"][1] with { Key = "the source's own" };
            var options = new KeptListingsOptions { WalkEvery = TimeSpan.Zero, SaveTo = file, OnDisk = false, SaveKey = "jane@contoso.com" };
            await using (var first = Kept(new SourceCounters(), options))
            {
                await first.Cache.GetAsync("docs", CancellationToken.None);
            }

            await using var next = Kept(new SourceCounters(), options);
            var held = next.Cache.Held("docs");
            Assert.IsNotNull(held, "from the last run");
            Assert.AreEqual("the source's own", held.Single(e => e.Name == "a.txt").Key);
            Assert.IsNull(held.Single(e => e.Name == "b.txt").Key, "none where there was none");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task AFolderBelowAKeptOneWithNoListingHeldIsWalked()
    {
        var file = TempFile();
        try
        {
            _stamps["docs"] = "v1";
            var options = new KeptListingsOptions { WalkEvery = TimeSpan.Zero, SaveTo = file, OnDisk = false, SaveKey = "jane@contoso.com", StampOf = StampOf };
            await using (var first = Kept(new SourceCounters(), options))
            {
                // docs listed by hand, never walked: nothing of docs/sub is held
                await first.Cache.GetAsync("", CancellationToken.None);
                await first.Cache.GetAsync("docs", CancellationToken.None);
            }

            _listed.Clear();
            var counters = new SourceCounters();
            await using var next = Kept(counters, options);
            await next.CountAsync(CancellationToken.None);
            Assert.AreEqual(0, Listed("docs"), "its stamp holds: kept");
            Assert.AreEqual(1, Listed("docs/sub"), "not held: listed");
            Assert.AreEqual((6L, 3L), (counters.FilesKnown, counters.DirectoriesKnown));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task OnceADayAWalkListsEveryFolderWhateverItsStamp()
    {
        var file = TempFile();
        try
        {
            var time = new FakeTime();
            _stamps["docs"] = "v1";
            var options = new KeptListingsOptions { WalkEvery = TimeSpan.FromMilliseconds(50), SaveTo = file, OnDisk = false, SaveKey = "jane@contoso.com", StampOf = StampOf };
            await using (var first = Kept(new SourceCounters(), options, time))
            {
                await first.CountAsync(CancellationToken.None);
            }

            // the same day: the walks keep docs by its stamp
            _listed.Clear();
            await using var next = Kept(new SourceCounters(), options, time);
            await next.CountAsync(CancellationToken.None);
            Assert.AreEqual(0, Listed("docs"));
            for (var i = 0; i < 20 && Listed("photos") < 3; i++)
            {
                await Task.Delay(50);
            }

            Assert.IsTrue(Listed("photos") >= 3, "the walks go on");
            Assert.AreEqual(0, Listed("docs"), "kept by every walk of the day");

            // a day on: the next walk lists it whatever its stamp, and the one after keeps it again
            time.Advance(TimeSpan.FromDays(1));
            for (var i = 0; i < 100 && Listed("docs") == 0; i++)
            {
                await Task.Delay(20);
            }

            Assert.AreEqual(1, Listed("docs"), "the day's full walk");
            var photos = Listed("photos");
            for (var i = 0; i < 20 && Listed("photos") < photos + 2; i++)
            {
                await Task.Delay(50);
            }

            Assert.AreEqual(1, Listed("docs"), "kept again after it");
        }
        finally
        {
            File.Delete(file);
        }
    }

    // --- a stamp is kept once everything below it has been walked (22-Nov-2026) -----------------------------------------

    /// <summary>The first run's count of the usual tree with docs stamped v1, saved to <paramref name="file"/>.</summary>
    private async Task<KeptListingsOptions> CountedOnceAsync(string file, TimeSpan? walkEvery = null, TimeProvider? time = null)
    {
        _stamps["docs"] = "v1";
        var options = new KeptListingsOptions { WalkEvery = walkEvery ?? TimeSpan.Zero, SaveTo = file, OnDisk = false, SaveKey = "jane@contoso.com", StampOf = StampOf };
        await using (var first = Kept(new SourceCounters(), options, time))
        {
            await first.CountAsync(CancellationToken.None);
        }

        _listed.Clear();
        return options;
    }

    [TestMethod]
    public async Task AStampedFolderIsKeptByItsNewStampOnlyOnceEverythingBelowItWasListed()
    {
        // until 22-Nov-2026 a folder's new stamp was kept as the folder was listed, before anything below it was: a folder
        // below that then could not be listed kept its old listing, and the next walk, finding the stamp held, kept that too
        var file = TempFile();
        try
        {
            var options = await CountedOnceAsync(file);
            _tree["docs/sub"].Add(VfsEntry.File("d.txt", 4));
            _stamps["docs"] = "v2";
            _failing["docs/sub"] = new VfsException(VfsError.Unavailable, "no answer");
            var counters = new SourceCounters();
            await using (var second = Kept(counters, options))
            {
                await second.CountAsync(CancellationToken.None);
                Assert.AreEqual((1, 1), (Listed("docs"), Listed("docs/sub")), "docs listed afresh, docs/sub asked for");
                Assert.AreEqual(EnumerationState.Unknown, counters.State);
                Assert.AreEqual(1, second.Cache.Held("docs/sub")!.Count, "what was held of it answers meanwhile");
                Assert.AreEqual("v1", second.Cache.StampHeld("docs"), "the stamp read for docs is not kept: not everything below it was listed");
            }

            // the next run, the folder answering again: docs is walked again, though its stamp has not moved since
            _failing.Clear();
            _listed.Clear();
            await using var third = Kept(counters = new SourceCounters(), options);
            await third.CountAsync(CancellationToken.None);
            Assert.AreEqual(1, Listed("docs/sub"), "listed by the walk after the one that could not");
            CollectionAssert.AreEqual(new[] { "c.txt", "d.txt" }, third.Cache.Held("docs/sub")!.Select(e => e.Name).ToArray());
            Assert.AreEqual("v2", third.Cache.StampHeld("docs"), "kept now that everything below was listed");
            Assert.AreEqual(EnumerationState.Complete, counters.State);

            // and from then on by its stamp
            _listed.Clear();
            await third.DisposeAsync();
            await using var fourth = Kept(new SourceCounters(), options);
            await fourth.CountAsync(CancellationToken.None);
            Assert.AreEqual((0, 0), (Listed("docs"), Listed("docs/sub")));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task AWalkStoppedPartWayLeavesNoStampOverWhatItDidNotReach()
    {
        var file = TempFile();
        try
        {
            var options = await CountedOnceAsync(file);
            _tree["docs/sub"].Add(VfsEntry.File("d.txt", 4));
            _stamps["docs"] = "v2";
            var stuck = _held["docs/sub"] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = Kept(new SourceCounters(), options);
            var counting = second.CountAsync(CancellationToken.None);
            await UntilAsync(() => Listed("docs") == 1 && Listed("docs/sub") == 1, "the walk listed docs and is at docs/sub");

            // the program is closed with docs listed afresh and docs/sub not yet
            await second.DisposeAsync();
            await counting;
            stuck.TrySetException(new VfsException(VfsError.Unavailable, "closed"));
            _held.Clear();
            _listed.Clear();

            await using var third = Kept(new SourceCounters(), options);
            await third.CountAsync(CancellationToken.None);
            Assert.AreEqual(1, Listed("docs/sub"), "the next run's walk goes below docs again");
            CollectionAssert.AreEqual(new[] { "c.txt", "d.txt" }, third.Cache.Held("docs/sub")!.Select(e => e.Name).ToArray());
            Assert.AreEqual("v2", third.Cache.StampHeld("docs"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task AFolderThatFailsWalkAfterWalkHoldsUpTheStampAboveItOnce()
    {
        // a folder that will not list any more (refused for good, or a fault of the upstream's) would otherwise have
        // everything unstamped below the stamped folder above it listed again at every walk, for ever
        var file = TempFile();
        try
        {
            var options = await CountedOnceAsync(file, TimeSpan.FromMilliseconds(40));
            _stamps["docs"] = "v2";
            _failing["docs/sub"] = new VfsException(VfsError.AccessDenied, "refused");
            await using var kept = Kept(new SourceCounters(), options);
            await kept.CountAsync(CancellationToken.None);
            await UntilAsync(() => Listed("photos") >= 6, "five walks after the count");
            Assert.AreEqual(2, Listed("docs"), "listed by the walk that found its stamp moved and by the one after; then kept by its stamp");
            Assert.AreEqual(2, Listed("docs/sub"), "asked for by those two");
            Assert.AreEqual("v2", kept.Cache.StampHeld("docs"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task ADaysFullWalkThatCouldNotListIsStillDue()
    {
        // until 22-Nov-2026 the day's walk of every folder counted as done however it ended: one that failed at the root
        // (the computer awake before its network) put the next off a day
        var file = TempFile();
        try
        {
            var time = new FakeTime();
            var options = await CountedOnceAsync(file, TimeSpan.FromMilliseconds(40), time);
            time.Advance(TimeSpan.FromDays(1));
            _failing[""] = new VfsException(VfsError.Unavailable, "no network yet");
            await using var kept = Kept(new SourceCounters(), options, time);
            await kept.CountAsync(CancellationToken.None);
            Assert.AreEqual(0, Listed("docs"), "the day's walk got nowhere");

            _failing.Clear();
            await UntilAsync(() => Listed("docs") >= 1, "the next walk is the day's, listing docs whatever its stamp");
            var photos = Listed("photos");
            await UntilAsync(() => Listed("photos") >= photos + 3, "walks after it");
            Assert.AreEqual(1, Listed("docs"), "and once it has been through, docs is kept by its stamp again");
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>A source that only lists, for the host's generic walk.</summary>
    /// <summary>A log that keeps what it is told.</summary>
    private sealed class Lines : ILogger
    {
        public List<(LogLevel Level, string Text, Exception? Error)> Said { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Said)
            {
                Said.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }

    [TestMethod]
    public async Task AWalkSaysWhatItLeftOutWhereTheLogIsReadAndAFaultOfTheListingsOwnWithItsKind()
    {
        // every folder a walk left out was a line at Debug with the failure's message alone: nothing where the log is
        // read by default, and of a fault in the listing itself neither its kind nor where it was thrown
        static async IAsyncEnumerable<VfsEntry> ListAsync(string path, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            switch (path)
            {
                case "":
                    yield return VfsEntry.Directory("gone");
                    yield return VfsEntry.Directory("refused");
                    yield return VfsEntry.Directory("failed");
                    yield return VfsEntry.Directory("faulty");
                    yield return VfsEntry.Directory("faulty too");
                    yield return VfsEntry.File("x.txt", 1, null, null);
                    break;
                case "gone":
                    throw VfsException.NotFound(path);
                case "refused":
                    throw VfsException.AccessDenied(path);
                case "failed":
                    throw new VfsException(VfsError.IoError, "the server failed on this folder");
                default:
                    throw new InvalidOperationException("a fault in the listing");
            }
        }

        var log = new Lines();
        var counters = new SourceCounters();
        await using (var kept = new KeptListings(ListAsync, counters, log, new KeptListingsOptions { WalkEvery = TimeSpan.Zero, Parallelism = 1 }))
        {
            await kept.CountAsync(CancellationToken.None);
        }

        var leftOut = log.Said.Where(s => s.Text.Contains("the walk left out '", StringComparison.Ordinal)).ToList();
        Assert.AreEqual(5, leftOut.Count);
        var said = leftOut.Single(s => s.Level == LogLevel.Information);
        Assert.IsFalse(said.Text.Contains("'gone'", StringComparison.Ordinal), "the first the upstream refused or failed, where the log is read; one that is gone is nothing left out");
        Assert.AreEqual(3, leftOut.Count(s => s.Level == LogLevel.Debug), "the others with everything else");
        var fault = leftOut.Single(s => s.Level == LogLevel.Warning);
        StringAssert.Contains(fault.Text, "'faulty", "the first of its kind, and no warning for every folder a fault is met in");
        StringAssert.Contains(fault.Text, "InvalidOperationException");
        Assert.IsInstanceOfType<InvalidOperationException>(fault.Error, "with where it was thrown");
        Assert.AreEqual(EnumerationState.Unknown, counters.State, "and the count is a lower bound, as it was");
    }
    private sealed class ListingSource(Func<string, CancellationToken, IAsyncEnumerable<VfsEntry>> list) : IVfsOperations
    {
        public IAsyncEnumerable<VfsEntry> ListAsync(string path, CancellationToken ct) => list(path, ct);

        public Task<VfsEntry?> StatAsync(string path, CancellationToken ct) => throw new NotSupportedException();

        public Task<IVfsFile> OpenAsync(string path, VfsOpenMode mode, CancellationToken ct) => throw new NotSupportedException();

        public Task CreateDirectoryAsync(string path, CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteAsync(string path, CancellationToken ct) => throw new NotSupportedException();

        public Task RenameAsync(string fromPath, string toPath, bool replace, CancellationToken ct) => throw new NotSupportedException();

        public Task SetTimesAsync(string path, DateTimeOffset? created, DateTimeOffset? modified, CancellationToken ct) => throw new NotSupportedException();

        public Task<VfsSpace?> GetSpaceAsync(string path, CancellationToken ct) => throw new NotSupportedException();
    }
}
