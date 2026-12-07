using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>Builds a small FAT12/FAT16 volume in memory, the shape of a Lumia DPP partition.</summary>
internal sealed class FatImage
{
    private const int Bps = 512;
    private readonly byte[] _img;
    private readonly int _fatSz, _rootEntries, _reserved = 1, _fats = 2;
    private readonly bool _fat12;
    private uint _next = 2;
    private int _rootUsed;

    public FatImage(bool fat12)
    {
        _fat12 = fat12;
        int totSec = fat12 ? 2048 : 8192;
        _fatSz = fat12 ? 6 : 32;
        _rootEntries = fat12 ? 224 : 512;
        _img = new byte[totSec * Bps];
        var b = _img.AsSpan();
        b[0] = 0xEB; b[1] = 0x3C; b[2] = 0x90;
        Encoding.ASCII.GetBytes("MSDOS5.0").CopyTo(b[3..]);
        BinaryPrimitives.WriteUInt16LittleEndian(b[11..], Bps);
        b[13] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(b[14..], (ushort)_reserved);
        b[16] = (byte)_fats;
        BinaryPrimitives.WriteUInt16LittleEndian(b[17..], (ushort)_rootEntries);
        BinaryPrimitives.WriteUInt16LittleEndian(b[19..], (ushort)totSec);
        b[21] = 0xF8;
        BinaryPrimitives.WriteUInt16LittleEndian(b[22..], (ushort)_fatSz);
        b[510] = 0x55; b[511] = 0xAA;
        SetFat(0, fat12 ? 0xFF8u : 0xFFF8u);
        SetFat(1, fat12 ? 0xFFFu : 0xFFFFu);
    }

    public byte[] Bytes => _img;
    private int FatOffset => _reserved * Bps;
    private int RootOffset => (_reserved + _fats * _fatSz) * Bps;
    private int DataOffset => RootOffset + _rootEntries * 32;

    private void SetFat(uint n, uint v)
    {
        for (int f = 0; f < _fats; f++)
        {
            int baseOff = FatOffset + f * _fatSz * Bps;
            if (_fat12)
            {
                int off = baseOff + (int)(n + n / 2);
                ushort cur = BinaryPrimitives.ReadUInt16LittleEndian(_img.AsSpan(off));
                cur = (n & 1) == 1 ? (ushort)((cur & 0x000F) | (v << 4)) : (ushort)((cur & 0xF000) | (v & 0xFFF));
                BinaryPrimitives.WriteUInt16LittleEndian(_img.AsSpan(off), cur);
            }
            else BinaryPrimitives.WriteUInt16LittleEndian(_img.AsSpan(baseOff + (int)n * 2), (ushort)v);
        }
    }

    /// <summary>Writes data into a fresh cluster chain; returns the first cluster.</summary>
    public uint Alloc(byte[] data)
    {
        int clusters = Math.Max(1, (data.Length + Bps - 1) / Bps);
        uint first = _next;
        for (int i = 0; i < clusters; i++)
        {
            uint c = _next++;
            int len = Math.Min(Bps, data.Length - i * Bps);
            if (len > 0) Array.Copy(data, i * Bps, _img, DataOffset + (int)(c - 2) * Bps, len);
            SetFat(c, i == clusters - 1 ? (_fat12 ? 0xFFFu : 0xFFFFu) : c + 1);
        }
        return first;
    }

    public static byte[] Entry(string name83, byte attr, uint cluster, uint size)
    {
        var e = new byte[32];
        Encoding.ASCII.GetBytes(name83.PadRight(11)).CopyTo(e, 0);
        e[11] = attr;
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(26), (ushort)cluster);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(28), size);
        return e;
    }

    /// <summary>A single long-name entry (names up to 13 characters).</summary>
    public static byte[] LongName(string name)
    {
        var e = new byte[32];
        e[0] = 0x41; e[11] = 0x0F;
        var chars = new char[13];
        for (int i = 0; i < 13; i++) chars[i] = i < name.Length ? name[i] : i == name.Length ? '\0' : '￿';
        var bytes = Encoding.Unicode.GetBytes(chars);
        Array.Copy(bytes, 0, e, 1, 10);
        Array.Copy(bytes, 10, e, 14, 12);
        Array.Copy(bytes, 22, e, 28, 4);
        return e;
    }

    public void AddRoot(params byte[][] entries)
    {
        foreach (var e in entries) { Array.Copy(e, 0, _img, RootOffset + _rootUsed, 32); _rootUsed += 32; }
    }

    public uint AddDirectory(params byte[][] entries)
    {
        var dir = new byte[Bps];
        int o = 0;
        foreach (var e in entries) { Array.Copy(e, 0, dir, o, 32); o += 32; }
        return Alloc(dir);
    }

    /// <summary>A DPP-like volume with MMO\product.dat.</summary>
    public static FatImage Dpp(string productDat, bool fat12 = false)
    {
        var img = new FatImage(fat12);
        var data = Encoding.ASCII.GetBytes(productDat);
        uint fc = img.Alloc(data);
        uint dc = img.AddDirectory(Entry(".", 0x10, 0, 0), Entry("..", 0x10, 0, 0), Entry("PRODUCT DAT", 0x20, fc, (uint)data.Length));
        img.AddRoot(Entry("DPP", 0x08, 0, 0), Entry("MMO", 0x10, dc, 0));
        return img;
    }
}

public class PhoneIdentityTests
{
    private const string ProductDat950 = "TYPE:RM-1104\r\nLPSN:123456789\r\nCTR:059X4S9\r\nHWID:1000\r\n";

    private static IBlockSource Src(FatImage img) => new StreamBlockSource(new MemoryStream(img.Bytes));

    // ---- FAT reader ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fat_reader_finds_product_dat_in_a_subdirectory(bool fat12)
    {
        var img = FatImage.Dpp(ProductDat950, fat12);
        var fat = FatReader.Open(Src(img), out var err);
        Assert.NotNull(fat);
        Assert.Null(err);
        Assert.Equal(fat12 ? 12 : 16, fat!.FatType);
        var bytes = fat.ReadFile("MMO/product.dat");
        Assert.Equal(ProductDat950, Encoding.ASCII.GetString(bytes!));
        Assert.Null(fat.ReadFile("MMO/missing.dat"));
        Assert.Null(fat.ReadFile("MMO"));          // a directory is not a file
    }

    [Fact]
    public void Fat_reader_follows_a_multi_cluster_chain()
    {
        var text = ProductDat950 + new string('X', 1500) + "\r\nEND:1\r\n";
        var fat = FatReader.Open(Src(FatImage.Dpp(text)), out _);
        Assert.Equal(text, Encoding.ASCII.GetString(fat!.ReadFile("mmo\\PRODUCT.DAT")!));
    }

    [Fact]
    public void Fat_reader_uses_long_file_names()
    {
        var img = new FatImage(fat12: false);
        var data = Encoding.ASCII.GetBytes("hello");
        uint c = img.Alloc(data);
        img.AddRoot(FatImage.LongName("pconf.bin.txt"), FatImage.Entry("PCONFB~1TXT", 0x20, c, 5));
        var fat = FatReader.Open(Src(img), out _);
        Assert.Equal("hello", Encoding.ASCII.GetString(fat!.ReadFile("pconf.bin.txt")!));
        Assert.Contains(fat.ListRoot(), e => e.Name == "pconf.bin.txt");
    }

    [Fact]
    public void Fat_reader_rejects_a_volume_without_a_boot_signature()
    {
        Assert.Null(FatReader.Open(new StreamBlockSource(new MemoryStream(new byte[4096])), out var err));
        Assert.Contains("signature", err);
    }

    [Fact]
    public void Aligned_source_reads_unaligned_ranges_with_sector_reads()
    {
        var data = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();
        var src = new AlignedBlockSource(new MemoryStream(data), baseOffset: 1024, sectorSize: 512);
        var buf = new byte[10];
        Assert.Equal(10, src.Read(3, buf, 10));
        Assert.Equal(data.Skip(1027).Take(10), buf);
    }

    // ---- product.dat ----

    [Fact]
    public void Product_dat_identifies_a_lumia_950()
    {
        var info = LumiaPhoneIdentity.ReadProductDat(Src(FatImage.Dpp(ProductDat950)));
        Assert.True(info.Ok);
        Assert.Equal("RM-1104", info.RmCode);
        Assert.Equal("059X4S9", info.ProductCode);
        Assert.Equal(LumiaModelId.Lumia950, info.Model!.Id);
        Assert.False(info.DualSim);
    }

    [Theory]
    [InlineData("TYPE:RM-1085", LumiaModelId.Lumia950Xl, false)]
    [InlineData("TYPE:RM-1116\r\n", LumiaModelId.Lumia950Xl, true)]
    [InlineData("TYPE:RM-1118", LumiaModelId.Lumia950, true)]
    [InlineData("type: rm_1104", LumiaModelId.Lumia950, false)]
    public void Product_dat_variants(string text, LumiaModelId expected, bool dual)
    {
        var info = LumiaPhoneIdentity.ParseProductDat(text);
        Assert.Equal(expected, info.Model?.Id);
        Assert.Equal(dual, info.DualSim);
    }

    [Theory]
    [InlineData("TYPE:RM-1045")]   // Lumia 930: not a 950/950 XL
    [InlineData("LPSN:123")]
    [InlineData("")]
    public void Product_dat_without_a_950_code_is_not_ok(string text)
    {
        var info = LumiaPhoneIdentity.ParseProductDat(text);
        Assert.False(info.Ok);
        Assert.NotNull(info.Error);
    }

    [Fact]
    public void Missing_product_dat_is_reported()
    {
        var img = new FatImage(false);
        img.AddRoot(FatImage.Entry("DPP", 0x08, 0, 0));
        var info = LumiaPhoneIdentity.ReadProductDat(Src(img));
        Assert.False(info.Ok);
        Assert.Contains("No product.dat", info.Error);
    }

    // ---- grouping USB entries into phones ----

    private static DetectedDevice Dev(string id, string name) => new()
    {
        InstanceId = id, Name = name,
        Mode = DeviceDetectionEngine.ClassifyMode(id, name),
        Vendor = DeviceDetectionEngine.ClassifyVendor(id)
    };

    [Fact]
    public void Running_phone_counts_once_and_takes_its_model_from_the_usb_name()
    {
        var phones = LumiaPhoneIdentity.BuildPhones(new[]
        {
            Dev(@"USB\VID_045E&PID_0A00\110000008A2C5490", "USB Composite Device"),
            Dev(@"USB\VID_045E&PID_0A00&MI_00\6&31D83B73&1&0000", "Windows phone"),
            Dev(@"USB\VID_045E&PID_0A00&MI_01\6&31D83B73&1&0001", "Lumia 950 (RM-1104)"),
            Dev(@"USB\VID_045E&PID_0A00&MI_03\6&31D83B73&1&0003", "Lumia 950 (RM-1104)"),
        });
        var p = Assert.Single(phones);
        Assert.Equal(LumiaConnectionMode.Normal, p.Mode);
        Assert.Equal("RM-1104", p.RmCode);
        Assert.Equal(LumiaModelId.Lumia950, p.Model!.Id);
        Assert.Equal(PhoneModelSource.UsbName, p.ModelSource);
        Assert.True(p.ModelConfirmed);
    }

    [Fact]
    public void Flash_mode_phone_gets_only_a_last_seen_hint()
    {
        var phones = LumiaPhoneIdentity.BuildPhones(new[] { Dev(@"USB\VID_045E&PID_0A02\5&2DF55182&0&1", "Lumia BootMgr") });
        var p = Assert.Single(phones);
        Assert.Null(p.Model);
        LumiaPhoneIdentity.ApplyLastSeen(phones, "RM-1104");
        Assert.Equal(LumiaModelId.Lumia950, p.Model!.Id);
        Assert.Equal(PhoneModelSource.LastSeen, p.ModelSource);
        Assert.False(p.ModelConfirmed);
        Assert.Contains("last seen", p.Headline);
    }

    [Fact]
    public void Mass_storage_phone_is_counted_by_its_disk_entry()
    {
        var phones = LumiaPhoneIdentity.BuildPhones(new[]
        {
            Dev(@"USBSTOR\DISK&VEN_MSFT&PROD_PHONE_MMC_STOR&REV_0000\7&123&0", "MSFT Phone MMC Stor USB Device"),
        });
        var p = Assert.Single(phones);
        Assert.Equal(LumiaConnectionMode.MassStorage, p.Mode);
        Assert.Null(p.Model); // filled in from product.dat by the app, once it knows the disk
    }

    [Fact]
    public void Two_phones_in_different_modes_are_two_phones()
    {
        var phones = LumiaPhoneIdentity.BuildPhones(new[]
        {
            Dev(@"USB\VID_045E&PID_0A02\5&2DF55182&0&1", "Lumia BootMgr"),
            Dev(@"USB\VID_05C6&PID_9008\5&2DF55182&0&2", "Qualcomm HS-USB QDLoader 9008"),
        });
        Assert.Equal(2, phones.Count);
    }

    [Fact]
    public void Running_phones_reporting_different_models_stay_unidentified()
    {
        var phones = LumiaPhoneIdentity.BuildPhones(new[]
        {
            Dev(@"USB\VID_045E&PID_0A00\A", "USB Composite Device"),
            Dev(@"USB\VID_045E&PID_0A00\B", "USB Composite Device"),
            Dev(@"USB\VID_045E&PID_0A00&MI_01\X", "Lumia 950 (RM-1104)"),
            Dev(@"USB\VID_045E&PID_0A00&MI_01\Y", "Lumia 950 XL (RM-1085)"),
        });
        Assert.Equal(2, phones.Count);
        Assert.All(phones, p => Assert.Null(p.Model));
    }

    [Fact]
    public void Native_enumeration_works_on_this_pc()
    {
        var list = Wmbe.Core.Devices.PnpEnumerator.EnumeratePresent();
        Assert.NotNull(list);
        Assert.NotEmpty(list!);
        Assert.All(list!, e => Assert.False(string.IsNullOrEmpty(e.InstanceId)));
    }
}

public class WoaDownloadTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "woa", name));

    [Fact]
    public void Talkman_script_lists_everything_the_950_deployment_needs()
    {
        var items = WoaScript.Parse(Fixture("Talkman-SingleSim.txt"));
        Assert.DoesNotContain(items, i => i.Name == "Changelog.zip");
        Assert.Contains(items, i => i.Kind == WoaSourceKind.GitHubReleaseAsset && i.Repo == "Lumia950XLPkg" && i.FolderName == "MSM8992.UEFI.Lumia.950");
        var shim = Assert.Single(items, i => i.Kind == WoaSourceKind.AzureDevOpsArtifact);
        Assert.Equal("LumiaWOA", shim.Owner);
        Assert.Equal("Boot Shim", shim.AzureProject);
        Assert.Equal(3, shim.AzureDefinition);
        Assert.Equal("UEFI Loader for 8992 and 8994", shim.FolderName);
        Assert.Empty(WoaScript.MissingFor(LumiaModelCatalog.Lumia950, items));
        // The 950 script is not enough for a 950 XL.
        Assert.NotEmpty(WoaScript.MissingFor(LumiaModelCatalog.Lumia950Xl, items));
    }

    [Fact]
    public void Cityman_script_lists_everything_the_950_xl_deployment_needs()
    {
        var items = WoaScript.Parse(Fixture("Cityman-SingleSim.txt"));
        Assert.Contains(items, i => i.FolderName == "MSM8994.UEFI.Lumia.950.XL");
        Assert.Contains(items, i => i.FolderName == "DEVICE.SOC_QC899X.CITYMAN");
        Assert.Empty(WoaScript.MissingFor(LumiaModelCatalog.Lumia950Xl, items));
    }

    [Theory]
    [InlineData(LumiaModelId.Lumia950)]
    [InlineData(LumiaModelId.Lumia950Xl)]
    public void Built_in_list_covers_the_deployment(LumiaModelId id)
    {
        var model = LumiaModelCatalog.ById(id)!;
        var items = WoaScript.BuiltIn(model);
        Assert.Empty(WoaScript.MissingFor(model, items));
        Assert.Equal(items.Count, items.Select(i => i.FolderName).Distinct().Count());
    }

    [Fact]
    public void Script_paths_follow_the_woa_repository_layout()
    {
        Assert.Equal("Lumia/Talkman/SingleSim.txt", WoaScript.ScriptPath(LumiaModelCatalog.Lumia950, false));
        Assert.Equal("Lumia/Cityman/DualSim.txt", WoaScript.ScriptPath(LumiaModelCatalog.Lumia950Xl, true));
        Assert.StartsWith("https://raw.githubusercontent.com/WOA-Project/Deployment-Scripts/master/",
            WoaScript.ScriptRawUrl(LumiaModelCatalog.Lumia950, false));
    }

    [Fact]
    public void Unrelated_lines_are_ignored()
    {
        var items = WoaScript.Parse("# hi\nCopy \"a\" \"b\"\nInjectDrivers \"Downloaded\\X\"\nDeployWindows\n");
        Assert.Empty(items);
    }

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "les-woa-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static string MakeZip(string dir, params (string Path, string Content)[] entries)
    {
        var zip = Path.Combine(dir, "pkg.zip");
        using var z = ZipFile.Open(zip, ZipArchiveMode.Create);
        foreach (var (p, c) in entries)
        {
            var e = z.CreateEntry(p);
            using var w = new StreamWriter(e.Open());
            w.Write(c);
        }
        return zip;
    }

    [Fact]
    public void Extract_places_package_contents_in_its_folder()
    {
        var root = TempDir();
        try
        {
            var zip = MakeZip(root, ("a.inf", "x"), ("sub/b.sys", "y"));
            var target = Path.Combine(root, "PKG");
            WoaDownloadEngine.ExtractInto(zip, Path.Combine(root, ".partial"), target, "PKG");
            Assert.True(File.Exists(Path.Combine(target, "a.inf")));
            Assert.True(File.Exists(Path.Combine(target, "sub", "b.sys")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Extract_unwraps_a_top_folder_named_after_the_package()
    {
        var root = TempDir();
        try
        {
            var zip = MakeZip(root, ("UEFI Loader for 8992 and 8994/ARM/Debug/BootShim.efi", "shim"));
            var target = Path.Combine(root, "UEFI Loader for 8992 and 8994");
            WoaDownloadEngine.ExtractInto(zip, Path.Combine(root, ".partial"), target, "UEFI Loader for 8992 and 8994");
            Assert.True(File.Exists(Path.Combine(target, @"ARM\Debug\BootShim.efi")));
            Assert.True(File.Exists(Path.Combine(root, LumiaWoaPackageValidator.BootShimRelative)));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Extract_refuses_paths_that_escape_the_folder()
    {
        var root = TempDir();
        try
        {
            var zip = MakeZip(root, ("../evil.txt", "x"));
            var target = Path.Combine(root, "PKG");
            Assert.Throws<InvalidDataException>(() =>
                WoaDownloadEngine.ExtractInto(zip, Path.Combine(root, ".partial"), target, "PKG"));
            Assert.False(File.Exists(Path.Combine(root, ".partial", "evil.txt")));
            Assert.False(Directory.Exists(target));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Lumia_950_profile_exists_alongside_the_950_xl()
    {
        var p = DeviceProfiles.For(LumiaModelId.Lumia950);
        Assert.Equal("Microsoft Lumia 950", p.DeviceName);
        Assert.Contains(p.HardwareChecklist, h => h.Component == "GPU (Adreno 418)");
        Assert.Equal("Microsoft Lumia 950 XL", DeviceProfiles.For(LumiaModelId.Lumia950Xl).DeviceName);
    }
}
