using System.Collections.Concurrent;
using Wasla.PrintBridge.UI;

namespace Wasla.PrintBridge.Tests;

/// <summary>
/// WAS-176: the process-wide embedded logo is used from many threads at once (the native windows' paint, the window
/// icon, and tests running in parallel). GDI+ objects are not thread-safe, so the logo shares no mutable path between
/// callers: drawing the wordmark and building the icon at the same moment must never throw "Object is currently in use
/// elsewhere", and the shared icon must still be there afterwards.
/// </summary>
public sealed class WaslaLogoConcurrencyTests
{
    private const int Threads = 8;
    private const int Rounds = 40;

    [Fact]
    public void TheEmbeddedLogo_DrawsAndBuildsIcons_OnManyThreadsAtOnce()
    {
        var shape = WaslaLogoShape.Instance;
        Assert.NotNull(shape);
        using var start = new Barrier(Threads);
        var failures = new ConcurrentQueue<Exception>();
        var icons = new ConcurrentBag<Icon?>();

        var workers = Enumerable.Range(0, Threads).Select(index => new Thread(() =>
        {
            start.SignalAndWait();
            try
            {
                icons.Add(WaslaAppIcon.Instance);
                for (var round = 0; round < Rounds; round++)
                {
                    if (index % 2 == 0)
                    {
                        using var bitmap = new Bitmap(180, 68);
                        using var g = Graphics.FromImage(bitmap);
                        WaslaLogo.Draw(g, bitmap.Size);
                    }
                    else
                    {
                        Assert.NotEmpty(WaslaAppIcon.Render(shape, 32));
                    }
                }
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex);
            }
        })
        { IsBackground = true }).ToList();

        workers.ForEach(worker => worker.Start());
        foreach (var worker in workers)
            Assert.True(worker.Join(TimeSpan.FromSeconds(60)), "A drawing thread did not finish.");

        Assert.Empty(failures);
        Assert.All(icons, icon => Assert.Same(WaslaAppIcon.Instance, icon));
        Assert.NotNull(WaslaAppIcon.Instance);
    }
}
