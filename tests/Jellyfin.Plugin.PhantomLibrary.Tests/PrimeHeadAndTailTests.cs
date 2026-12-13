using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.PhantomLibrary.Channels;
using Xunit;

namespace Jellyfin.Plugin.PhantomLibrary.Tests;

public class PrimeHeadAndTailTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(3 * 1024 * 1024 + 17)]
    public async Task ReadableFile_IsPrimed(int size)
    {
        var path = Path.Combine(Path.GetTempPath(), "prime-" + Guid.NewGuid().ToString("N") + ".mkv");
        await File.WriteAllBytesAsync(path, new byte[size]);
        try
        {
            Assert.True(await PhantomMaterialisingMediaSourceProvider.PrimeHeadAndTailAsync(path, TimeSpan.FromSeconds(10), CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MissingFile_ReturnsFalse_WithoutThrowing()
    {
        var path = Path.Combine(Path.GetTempPath(), "prime-missing-" + Guid.NewGuid().ToString("N"));
        Assert.False(await PhantomMaterialisingMediaSourceProvider.PrimeHeadAndTailAsync(path, TimeSpan.FromSeconds(5), CancellationToken.None));
    }

    [Fact]
    public async Task BlockingRead_TimesOut_ReturnsFalse()
    {
        // A FIFO with no writer blocks open()/read() exactly like a FUSE file whose pieces
        // have not arrived yet.
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var fifo = Path.Combine(Path.GetTempPath(), "prime-fifo-" + Guid.NewGuid().ToString("N"));
        using (var mk = System.Diagnostics.Process.Start("mkfifo", fifo))
        {
            mk!.WaitForExit();
        }

        try
        {
            var started = DateTime.UtcNow;
            Assert.False(await PhantomMaterialisingMediaSourceProvider.PrimeHeadAndTailAsync(fifo, TimeSpan.FromMilliseconds(500), CancellationToken.None));
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        }
        finally
        {
            // Unblock the reader thread left behind by the timed-out prime, then clean up.
            using (var w = new FileStream(fifo, FileMode.Open, FileAccess.Write))
            {
            }

            File.Delete(fifo);
        }
    }
}
