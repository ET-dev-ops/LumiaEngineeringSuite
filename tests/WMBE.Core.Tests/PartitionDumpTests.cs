using System;
using System.IO;
using System.Security.Cryptography;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class PartitionDumpTests
{
    private static byte[] Data(int n)
    {
        var b = new byte[n];
        new Random(42).NextBytes(b);
        return b;
    }

    [Fact]
    public void CopyWithHash_copies_exact_length_and_hashes_it()
    {
        var src = Data(10_000);
        using var input = new MemoryStream(src);
        using var output = new MemoryStream();

        var hash = PartitionDumpEngine.CopyWithHash(input, output, 7_000, 1024);

        Assert.Equal(7_000, output.Length);
        Assert.Equal(src.AsSpan(0, 7_000).ToArray(), output.ToArray());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(src.AsSpan(0, 7_000))), hash);
    }

    [Fact]
    public void CopyWithHash_reads_from_current_position()
    {
        var src = Data(4096);
        using var input = new MemoryStream(src);
        input.Seek(1024, SeekOrigin.Begin);
        using var output = new MemoryStream();

        PartitionDumpEngine.CopyWithHash(input, output, 2048, 300);

        Assert.Equal(src.AsSpan(1024, 2048).ToArray(), output.ToArray());
    }

    [Fact]
    public void CopyWithHash_throws_when_source_is_short()
    {
        using var input = new MemoryStream(Data(100));
        using var output = new MemoryStream();
        Assert.Throws<EndOfStreamException>(() => PartitionDumpEngine.CopyWithHash(input, output, 200, 64));
    }

    [Fact]
    public void CopyWithHash_reports_progress_to_completion()
    {
        using var input = new MemoryStream(Data(5000));
        using var output = new MemoryStream();
        int last = -1;
        var progress = new SyncProgress(p => last = p.Percent);

        PartitionDumpEngine.CopyWithHash(input, output, 5000, 1000, progress);

        Assert.Equal(100, last);
    }

    [Fact]
    public async System.Threading.Tasks.Task Dump_refuses_to_overwrite_existing_output()
    {
        var existing = Path.Combine(Path.GetTempPath(), $"les-dump-{Guid.NewGuid():N}.img");
        File.WriteAllBytes(existing, new byte[] { 1 });
        try
        {
            var engine = new PartitionDumpEngine(new Wmbe.Core.Logging.ActivityLog());
            var result = await engine.RunAsync(new PartitionDumpConfig
            {
                Disk = new PhysicalDiskInfo { Number = 99 },
                PartitionName = "EFIESP",
                OutputPath = existing
            });
            Assert.False(result.Ok);
            Assert.Contains("immutable", result.Summary);
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(existing)); // untouched
        }
        finally { File.Delete(existing); }
    }

    /// <summary>Synchronous IProgress (System.Progress posts asynchronously, which races a test).</summary>
    private sealed class SyncProgress(Action<FlashProgress> on) : IProgress<FlashProgress>
    {
        public void Report(FlashProgress value) => on(value);
    }
}
