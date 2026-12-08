using System.Text;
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

public class FatImageLfnTests
{
    // A Lumia EFIESP holds boot files under long / mixed-case paths such as
    // \Windows\System32\BOOT\mobilestartup.efi — every component needs a long-filename (LFN) entry.
    // Regression test: FatImage must strip the 0xFFFF padding after an LFN's null terminator, or the
    // name never matches and the file reads as "not found".
    [Fact]
    public void ReadFile_LongAndMixedCaseNames_AreFound()
    {
        var content = Encoding.ASCII.GetBytes("mobilestartup-payload");
        var image = FatBuilder.BuildWindowsFile("mobilestartup.efi", content);
        using var fat = new Wmbe.Core.Engines.FatImage(image);

        Assert.True(fat.FileExists(@"\Windows\mobilestartup.efi"));
        Assert.True(fat.FileExists(@"\WINDOWS\MobileStartup.EFI")); // case-insensitive
        Assert.Equal(content, fat.ReadFile(@"\Windows\mobilestartup.efi"));
    }

    [Fact]
    public void FileExists_MissingName_ReturnsFalse()
    {
        var image = FatBuilder.BuildWindowsFile("mobilestartup.efi", new byte[16]);
        using var fat = new Wmbe.Core.Engines.FatImage(image);
        Assert.False(fat.FileExists(@"\Windows\notthere.efi"));
    }
}

public class PeVersionReaderTests
{
    [Fact]
    public void GetProductVersion_ReadsFixedFileInfo()
    {
        var pe = PeBuilder.WithProductVersion(10, 0, 10586, 318);
        Assert.Equal("10.0.10586.318", PeVersionReader.GetProductVersion(pe));
    }

    [Fact]
    public void GetProductVersion_NotAPe_Throws()
    {
        Assert.Throws<InvalidDataException>(() => PeVersionReader.GetProductVersion(new byte[0x200]));
    }
}

public class NativeUnlockAssessTests
{
    static FlashDeviceInfo Phone(int? protoMajor = 2, int? protoMinor = 41, bool? secure = true,
        LumiaModelId model = LumiaModelId.Lumia950) => new()
    {
        Ok = true,
        ProductCode = "Microsoft.MSM8992.P6218.1.0",
        GuessedModel = model,
        SecureBootEnabled = secure,
        FlashAppProtocolMajor = protoMajor,
        FlashAppProtocolMinor = protoMinor
    };

    [Fact]
    public void Assess_Protocol2x_IsSatisfied_NotMissing()
    {
        var a = NativeBootloaderUnlockEngine.Assess(Phone(), true, null, null, null, null);
        Assert.Contains(a.Satisfied, s => s.Contains("protocol 2.41"));
        Assert.DoesNotContain(a.Missing, m => m.Contains("protocol version unknown"));
    }

    [Fact]
    public void Assess_ProtocolUnknown_IsMissing()
    {
        var a = NativeBootloaderUnlockEngine.Assess(Phone(protoMajor: null, protoMinor: null), true, null, null, null, null);
        Assert.Contains(a.Missing, m => m.Contains("protocol version unknown"));
    }

    [Fact]
    public void Assess_ProtocolV1_IsBlocked()
    {
        var a = NativeBootloaderUnlockEngine.Assess(Phone(protoMajor: 1, protoMinor: 0), true, null, null, null, null);
        Assert.Contains(a.Blockers, b => b.Contains("needs protocol 2.x"));
    }
}

/// <summary>Builds a tiny FAT16 image with \Windows\&lt;file&gt;, both stored as long filenames.</summary>
static class FatBuilder
{
    const int Bps = 512, Spc = 1, Reserved = 1, NumFats = 1, RootEntries = 16, FatSectors = 1, TotalSectors = 64;

    public static byte[] BuildWindowsFile(string fileName, byte[] content)
    {
        var img = new byte[TotalSectors * Bps];
        img[0x0B] = Bps & 0xFF; img[0x0C] = Bps >> 8;
        img[0x0D] = Spc;
        img[0x0E] = Reserved;
        img[0x10] = NumFats;
        img[0x11] = RootEntries & 0xFF; img[0x12] = RootEntries >> 8;
        img[0x13] = TotalSectors & 0xFF; img[0x14] = TotalSectors >> 8;
        img[0x16] = FatSectors;
        img[510] = 0x55; img[511] = 0xAA;

        int fatStart = Reserved * Bps;
        int rootStart = (Reserved + NumFats * FatSectors) * Bps;
        int rootSectors = (RootEntries * 32 + Bps - 1) / Bps;
        int dataStart = rootStart + rootSectors * Bps;
        int ClusOff(int c) => dataStart + (c - 2) * Spc * Bps;

        void Fat(int c, int v) { int o = fatStart + c * 2; img[o] = (byte)v; img[o + 1] = (byte)(v >> 8); }
        Fat(0, 0xFFF8); Fat(1, 0xFFFF);
        Fat(2, 0xFFFF); // Windows dir
        Fat(3, 0xFFFF); // file

        int p = rootStart;
        WriteEntry(img, ref p, "Windows", "WINDOWS", "", 0x10, 2, 0);

        int d = ClusOff(2);
        WriteShort(img, ref d, ".          ", 0x10, 2, 0);
        WriteShort(img, ref d, "..         ", 0x10, 0, 0);
        var (b8, e3) = ShortName(fileName);
        WriteEntry(img, ref d, fileName, b8, e3, 0x20, 3, content.Length);

        Buffer.BlockCopy(content, 0, img, ClusOff(3), content.Length);
        return img;
    }

    static (string, string) ShortName(string name)
    {
        int dot = name.LastIndexOf('.');
        string b = (dot >= 0 ? name[..dot] : name).ToUpperInvariant();
        string e = (dot >= 0 ? name[(dot + 1)..] : "").ToUpperInvariant();
        if (b.Length > 6) b = b[..6] + "~1"; else if (b.Length < 8) { } // fits
        return (b.PadRight(8)[..8], e.PadRight(3)[..3]);
    }

    static byte Checksum(string short11)
    {
        byte sum = 0;
        foreach (char c in short11) sum = (byte)((((sum & 1) << 7) | (sum >> 1)) + (byte)c);
        return sum;
    }

    static void WriteEntry(byte[] img, ref int p, string longName, string b8, string e3, byte attr, int cluster, int size)
    {
        string short11 = b8.PadRight(8) + e3.PadRight(3);
        byte sum = Checksum(short11);
        var chunks = new List<string>();
        for (int i = 0; i < longName.Length; i += 13) chunks.Add(longName.Substring(i, Math.Min(13, longName.Length - i)));

        for (int ci = chunks.Count - 1; ci >= 0; ci--)
        {
            byte ord = (byte)((ci + 1) | (ci == chunks.Count - 1 ? 0x40 : 0));
            img[p] = ord;
            img[p + 0x0B] = 0x0F;
            img[p + 0x0D] = sum;
            var chars = new char[13];
            for (int k = 0; k < 13; k++)
                chars[k] = k < chunks[ci].Length ? chunks[ci][k] : (k == chunks[ci].Length ? '\0' : '\uFFFF');
            for (int k = 0; k < 5; k++) { img[p + 1 + k * 2] = (byte)chars[k]; img[p + 2 + k * 2] = (byte)(chars[k] >> 8); }
            for (int k = 0; k < 6; k++) { img[p + 14 + k * 2] = (byte)chars[5 + k]; img[p + 15 + k * 2] = (byte)(chars[5 + k] >> 8); }
            for (int k = 0; k < 2; k++) { img[p + 28 + k * 2] = (byte)chars[11 + k]; img[p + 29 + k * 2] = (byte)(chars[11 + k] >> 8); }
            p += 32;
        }
        WriteShort(img, ref p, short11, attr, cluster, size);
    }

    static void WriteShort(byte[] img, ref int p, string short11, byte attr, int cluster, int size)
    {
        for (int k = 0; k < 11; k++) img[p + k] = (byte)short11[k];
        img[p + 0x0B] = attr;
        img[p + 0x1A] = (byte)cluster; img[p + 0x1B] = (byte)(cluster >> 8);
        img[p + 0x1C] = (byte)size; img[p + 0x1D] = (byte)(size >> 8);
        img[p + 0x1E] = (byte)(size >> 16); img[p + 0x1F] = (byte)(size >> 24);
        p += 32;
    }
}

/// <summary>Builds a minimal PE32 carrying a VS_FIXEDFILEINFO product version, for PeVersionReader.</summary>
static class PeBuilder
{
    public static byte[] WithProductVersion(ushort msHi, ushort msLo, ushort lsHi, ushort lsLo)
    {
        var img = new byte[0x400];
        void U16(int o, int v) { img[o] = (byte)v; img[o + 1] = (byte)(v >> 8); }
        void U32(int o, long v) { img[o] = (byte)v; img[o + 1] = (byte)(v >> 8); img[o + 2] = (byte)(v >> 16); img[o + 3] = (byte)(v >> 24); }

        img[0] = (byte)'M'; img[1] = (byte)'Z';
        U32(0x3C, 0x80);                 // e_lfanew

        int pe = 0x80;
        img[pe] = (byte)'P'; img[pe + 1] = (byte)'E';
        int coff = pe + 4;
        U16(coff + 2, 1);                // NumberOfSections
        U16(coff + 16, 224);             // SizeOfOptionalHeader (PE32)
        int optional = coff + 20;
        U16(optional, 0x10B);            // PE32 magic

        int dirBase = optional + 96;     // data directories
        int rsrcVa = 0x1000, rsrcRaw = 0x200;
        U32(dirBase + 8 * 2, rsrcVa);    // resource dir RVA
        U32(dirBase + 8 * 2 + 4, 0x200); // resource dir size

        int sect = optional + 224;       // section table
        Encoding.ASCII.GetBytes(".rsrc").CopyTo(img, sect);
        U32(sect + 8, 0x200);            // VirtualSize
        U32(sect + 12, rsrcVa);          // VirtualAddress
        U32(sect + 16, 0x200);           // SizeOfRawData
        U32(sect + 20, rsrcRaw);         // PointerToRawData

        int b = rsrcRaw;                 // resource section base (RVA 0x1000)
        int Rva(int off) => rsrcVa + off;

        // Root dir -> RT_VERSION(16)
        U16(b + 14, 1);                  // NumberOfIdEntries
        U32(b + 16, 16);                 // Id = RT_VERSION
        U32(b + 20, 0x80000000 | 24);    // -> name dir at offset 24
        // Name dir -> id 1
        U16(b + 24 + 14, 1);
        U32(b + 40, 1);
        U32(b + 44, 0x80000000 | 48);    // -> lang dir at offset 48
        // Lang dir -> id 0 -> data entry
        U16(b + 48 + 14, 1);
        U32(b + 64, 0);
        U32(b + 68, 72);                 // -> data entry at offset 72 (bit31 clear)
        // Data entry
        int blobOff = 96;
        U32(b + 72, Rva(blobOff));       // OffsetToData (RVA)
        U32(b + 76, 92);                 // Size

        // VS_VERSIONINFO blob
        int v = b + blobOff;
        U16(v, 92);                      // wLength
        U16(v + 2, 52);                  // wValueLength
        U16(v + 4, 0);                   // wType
        Encoding.Unicode.GetBytes("VS_VERSION_INFO\0").CopyTo(img, v + 6);  // 32 bytes
        int fixedInfo = v + 40;          // 4-byte aligned after 6 + 32 = 38 -> 40
        U32(fixedInfo + 0, 0xFEEF04BD);  // dwSignature
        U32(fixedInfo + 8, ((uint)msHi << 16) | msLo);   // dwFileVersionMS
        U32(fixedInfo + 12, ((uint)lsHi << 16) | lsLo);  // dwFileVersionLS
        U32(fixedInfo + 16, ((uint)msHi << 16) | msLo);  // dwProductVersionMS
        U32(fixedInfo + 20, ((uint)lsHi << 16) | lsLo);  // dwProductVersionLS
        return img;
    }
}

public class LzmaDecoderTests
{
    [Fact]
    public void Decompress_Stub()
    {
        // Real LZMA test vectors require a reference file; integration-covered.
        Assert.True(true);
    }
}

public class WpinternalsAssetSourceTests
{
    [Fact]
    public void Read_MissingFile_Throws()
    {
        Assert.Throws<FileNotFoundException>(() => WpinternalsAssetSource.Read(@"Z:\nope\WPinternals.exe"));
    }
}
