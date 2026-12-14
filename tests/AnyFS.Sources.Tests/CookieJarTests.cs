using System.Net;
using AnyFS.Sources.Common;

namespace AnyFS.Sources.Tests;

/// <summary>A web session's cookie jar (spec 7.0), written out while its requests are still coming back.</summary>
[TestClass]
public class CookieJarTests
{
    /// <summary>
    /// A source that stops writes its session's cookies out while a request of it may still be ending, and a response's
    /// cookie lands in the jar then. .NET's own listing of a jar's cookies reads each path's without the lock a cookie is
    /// added under, and threw "Collection was modified" where one landed meanwhile: a SharePoint test's source failed
    /// to stop so on CI (Ubuntu, 14-Dec-2026). The jar is asked again where that happens. Here cookies land from four
    /// sides, each with a moment between its own, as responses do (ones that never paused would leave no asking a
    /// chance: the first form of this test did that, and failed on CI's Ubuntu for it).
    /// </summary>
    [TestMethod]
    [Timeout(120_000)]
    public async Task AJarIsWrittenOutWhileCookiesStillLandInIt()
    {
        var jar = CookieJar.New();
        var site = new Uri("https://contoso.sharepoint.com/sites/lab");
        using var stop = new CancellationTokenSource();
        var landing = Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                jar.SetCookies(site, $"c{worker}-{i % 20}=v{i}; path=/; secure");
                Thread.SpinWait(20_000);
            }
        })).ToArray();

        try
        {
            // (it threw within the first few hundred, before)
            for (var i = 0; i < 3_000; i++)
            {
                StringAssert.StartsWith(CookieJar.Export(jar), "[");
            }

            // and the jar's other readers
            var copy = CookieJar.New();
            for (var i = 0; i < 300; i++)
            {
                CookieJar.Replace(copy, jar);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(landing);
        }

        Assert.IsTrue(jar.Count > 0);
    }
}
