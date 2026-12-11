using AnyFS.App;
using AnyFS.App.Gui.ViewModels;
using AnyFS.App.Gui.Views;
using AnyFS.Core.Runtime;
using AnyFS.Core.Settings;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;

namespace AnyFS.App.Tests;

[TestClass]
public class DialogLayoutTests
{
    private static HeadlessUnitTestSession Session => HeadlessUnitTestSession.GetOrStartForAssembly(typeof(DialogLayoutTests).Assembly);

    /// <summary>
    /// A tiling window manager gives a dialog the height it has, not the height it asks for. The list of source
    /// types is far taller than that, so it has to scroll inside the dialog (and the form beside it has to stay
    /// on screen); laid out at its full height inside one scroll area around the whole dialog, it scrolled the form away.
    /// </summary>
    [TestMethod]
    [DataRow(300)]
    [DataRow(450)]
    [DataRow(700)]
    public Task TheSourceTypeListScrollsInsideADialogGivenLessHeightThanItAsksFor(int height)
        => AssertListScrollsAsync(height, engine =>
        {
            var vm = new SourceDialogViewModel(engine, new FakeDialogs(), null, null, askPath: true);
            return (new SourceDialog(vm), vm.VisiblePlugins.Count);
        });

    /// <summary>The same for the Add mount dialog's list of providers.</summary>
    [TestMethod]
    [DataRow(300)]
    [DataRow(450)]
    [DataRow(700)]
    public Task TheMountProviderListScrollsInsideADialogGivenLessHeightThanItAsksFor(int height)
        => AssertListScrollsAsync(height, engine =>
        {
            var vm = new MountDialogViewModel(engine, new FakeDialogs(), engine.Collections.Single(), null);
            return (new MountDialog(vm), vm.VisibleProviders.Count);
        });

    /// <summary>
    /// Shows the dialog <paramref name="create"/> makes at <paramref name="height"/>: its list fits above the OK
    /// button and scrolls, every item has its row, and the Name box is on screen.
    /// </summary>
    private static async Task AssertListScrollsAsync(int height, Func<AnyFsEngine, (Window Dialog, int Items)> create)
    {
        var root = Path.Combine(Path.GetTempPath(), "anyfs-tests", "layout-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Session.Dispatch(async () =>
            {
                // every built-in plugin and provider, for a list long enough to scroll; Collection 1, which a first
                // start makes, is disabled so its native mount (FUSE in the real ~/anyfs, WinFsp, SMB) isn't started
                await using var engine = new AnyFsEngine(SettingsPaths.Resolve(Path.Combine(root, "settings")), BuiltIns.CreateRegistry(), NullLoggerFactory.Instance);
                engine.Load();
                foreach (var collection in engine.Settings.Collections)
                {
                    collection.Enabled = false;
                }

                await engine.StartAsync(null, CancellationToken.None);
                var (dialog, items) = create(engine);
                dialog.SizeToContent = SizeToContent.Manual;
                dialog.Height = height;
                dialog.Show();
                await Task.Delay(100);

                var list = dialog.GetVisualDescendants().OfType<ListBox>().First();
                var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
                var ok = dialog.GetVisualDescendants().OfType<Button>().First(b => b.IsDefault);
                var listBottom = list.TranslatePoint(new Point(0, list.Bounds.Height), dialog)!.Value.Y;
                var okTop = ok.TranslatePoint(default, dialog)!.Value.Y;
                Assert.IsTrue(listBottom <= okTop, $"the list ends ({listBottom}) above the OK button ({okTop}) in a dialog {height} high");
                Assert.IsTrue(scroller.Extent.Height > scroller.Viewport.Height, $"and scrolls: {scroller.Extent.Height} of content in {scroller.Viewport.Height}");

                // every item is realized, not only as many as fit now: a virtualizing panel left the rest blank when the
                // window manager gave the dialog more height than it was first measured at
                Assert.AreEqual(items, list.GetVisualDescendants().OfType<ListBoxItem>().Count(), "every item has its row");

                var name = dialog.FindControl<TextBox>("NameBox")!;
                var y = name.TranslatePoint(default, dialog)!.Value.Y;
                Assert.IsTrue(y >= 0 && y < height, $"the Name box is on screen, at {y} in a dialog {height} high");

                dialog.Close();
                return true;
            }, CancellationToken.None);
        }
        finally
        {
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }
}
