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
    public async Task TheSourceTypeListScrollsInsideADialogGivenLessHeightThanItAsksFor(int height)
    {
        var root = Path.Combine(Path.GetTempPath(), "anyfs-tests", "layout-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Session.Dispatch(async () =>
            {
                await using var engine = new AnyFsEngine(SettingsPaths.Resolve(Path.Combine(root, "settings")), BuiltIns.CreateRegistry(), NullLoggerFactory.Instance);
                engine.Load();
                await engine.StartAsync(null, CancellationToken.None);
                var dialog = new SourceDialog(new SourceDialogViewModel(engine, new FakeDialogs(), null, null, askPath: true))
                {
                    SizeToContent = SizeToContent.Manual,
                    Height = height,
                };
                dialog.Show();
                await Task.Delay(100);

                var list = dialog.GetVisualDescendants().OfType<ListBox>().First();
                var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
                Assert.IsTrue(list.Bounds.Height <= height, $"the list ({list.Bounds.Height}) fits the dialog ({height})");
                Assert.IsTrue(scroller.Extent.Height > scroller.Viewport.Height, $"and scrolls: {scroller.Extent.Height} of content in {scroller.Viewport.Height}");

                // every type is realized, not only as many as fit now: a virtualizing panel left the rest blank when the
                // window manager gave the dialog more height than it was first measured at
                var types = ((SourceDialogViewModel)dialog.DataContext!).VisiblePlugins.Count;
                Assert.AreEqual(types, list.GetVisualDescendants().OfType<ListBoxItem>().Count(), "every source type has its row");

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

    /// <summary>The same for the Add mount dialog's list of providers.</summary>
    [TestMethod]
    [DataRow(300)]
    [DataRow(450)]
    [DataRow(700)]
    public async Task TheMountProviderListScrollsInsideADialogGivenLessHeightThanItAsksFor(int height)
    {
        var root = Path.Combine(Path.GetTempPath(), "anyfs-tests", "layout-" + Guid.NewGuid().ToString("N"));
        try
        {
            await Session.Dispatch(async () =>
            {
                await using var engine = new AnyFsEngine(SettingsPaths.Resolve(Path.Combine(root, "settings")), BuiltIns.CreateRegistry(), NullLoggerFactory.Instance);
                engine.Load();
                await engine.StartAsync(null, CancellationToken.None);
                var vm = new MountDialogViewModel(engine, new FakeDialogs(), engine.Collections.Single(), null);
                var dialog = new MountDialog(vm)
                {
                    SizeToContent = SizeToContent.Manual,
                    Height = height,
                };
                dialog.Show();
                await Task.Delay(100);

                var list = dialog.GetVisualDescendants().OfType<ListBox>().First();
                var scroller = list.GetVisualDescendants().OfType<ScrollViewer>().First();
                Assert.IsTrue(list.Bounds.Height <= height, $"the list ({list.Bounds.Height}) fits the dialog ({height})");
                Assert.IsTrue(scroller.Extent.Height > scroller.Viewport.Height, $"and scrolls: {scroller.Extent.Height} of content in {scroller.Viewport.Height}");
                Assert.AreEqual(vm.VisibleProviders.Count, list.GetVisualDescendants().OfType<ListBoxItem>().Count(), "every provider has its row");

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
