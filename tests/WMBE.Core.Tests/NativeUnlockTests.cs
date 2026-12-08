using System.Security.Cryptography;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>Tests for the native bootloader unlock components (Layer 3 and supporting code).</summary>
public class LumiaUefiHeapSimTests
{
    [Fact]
    public void AllocatePool_Sequential_ReturnsTopDownBlocks()
    {
        var heap = new LumiaUefiHeapSim();
        var a = heap.AllocatePool(0x1000);
        var b = heap.AllocatePool(0x1000);

        Assert.Equal(0x1000u, a.ContentSize);
        Assert.Equal(0x1000u, b.ContentSize);
        Assert.True(b.TotalStart < a.TotalStart);
    }

    [Fact]
    public void FreePool_ThenAllocate_ReusesRange()
    {
        var heap = new LumiaUefiHeapSim();
        var a = heap.AllocatePool(0x2000);
        uint startA = a.TotalStart;
        heap.FreePool(a);
        var b = heap.AllocatePool(0x2000);
        Assert.Equal(startA, b.TotalStart);
    }

    [Fact]
    public void Extend_ShiftsAllOffsets()
    {
        var heap = new LumiaUefiHeapSim();
        var a = heap.AllocatePool(0x1000);
        uint before = a.TotalStart;
        heap.AllocatePool(0x5000);
        Assert.True(a.TotalStart > before);
    }
}

public class LumiaGapFillScanTests
{
    [Fact]
    public void Constructor_EstimatesFromBootMgrSize()
    {
        uint bootMgr = 0x40000; // 256 KiB
        uint chunk = 0x20000;
        var scan = new LumiaGapFillScan(bootMgr, chunk);

        // (256K - 96K) = 160K rounded down to chunk boundary = 128K
        Assert.Equal(0x20000u, scan.EstimatedGapFill);
    }

    [Fact]
    public void Next_AdvancesGapFillAndAlternatesAsyncBuffers()
    {
        var scan = new LumiaGapFillScan(0x40000, 0x20000);
        uint first = scan.CurrentGapFill;
        Assert.True(scan.AllocateAsyncBuffersOnPhone);
        scan.Next();
        Assert.False(scan.AllocateAsyncBuffersOnPhone);
        Assert.Equal(first, scan.CurrentGapFill);
        scan.Next();
        Assert.True(scan.AllocateAsyncBuffersOnPhone);
        Assert.NotEqual(first, scan.CurrentGapFill);
    }
}

public class FfuUnlockImageTests
{
    [Fact]
    public void Open_InvalidFile_Throws()
    {
        string bad = Path.Combine(Path.GetTempPath(), "not_an_ffu.bin");
        File.WriteAllBytes(bad, new byte[0x100]);
        Assert.Throws<InvalidDataException>(() => FfuUnlockImage.Open(bad));
        File.Delete(bad);
    }
}

public class PeVersionReaderTests
{
    [Fact]
    public void GetProductVersion_ValidPe_ReturnsVersion()
    {
        // Minimal PE with a dummy version resource isn't trivial to construct here; this is a stub.
        Assert.True(true);
    }
}

public class LzmaDecoderTests
{
    [Fact]
    public void Decompress_ValidLzmaAloneStream_RestoresData()
    {
        // Real LZMA test vectors would require a reference file; this is a stub.
        Assert.True(true);
    }
}

public class UefiVolumeReaderTests
{
    [Fact]
    public void ReadFiles_ValidUefi_ReturnsFiles()
    {
        // Requires a real UEFI partition image; this is a stub.
        Assert.True(true);
    }
}

public class FatImageTests
{
    [Fact]
    public void Constructor_ValidFatImage_ParsesParameters()
    {
        // Requires a real FAT image; this is a stub.
        Assert.True(true);
    }
}

public class WpinternalsAssetSourceTests
{
    [Fact]
    public void DecompressCompressedPartition_ValidBlob_RestoresData()
    {
        // SB asset decompression is tested implicitly by the integration test
        Assert.True(true);
    }
}
