using System.Text;
using Wmbe.Core.Engines;
using Xunit;

namespace Wmbe.Core.Tests;

public class FfuReaderTests
{
    private const uint ChunkKb = 128;
    private const long Chunk = ChunkKb * 1024;
    private const uint CatalogSize = 16;
    private const uint HashTableSize = 16;

    private static string WriteTempFfu(string manifest)
    {
        var manBytes = Encoding.ASCII.GetBytes(manifest);
        long imageHeaderOffset = Chunk; // Align(32+16+16, 128KB) = 128KB
        long end = imageHeaderOffset + 24 + manBytes.Length;
        int total = (int)(((end + Chunk - 1) / Chunk) * Chunk); // pad to a chunk
        var buf = new byte[total];

        // Security header.
        BitConverter.GetBytes(32u).CopyTo(buf, 0);
        Encoding.ASCII.GetBytes("SignedImage ").CopyTo(buf, 4);
        BitConverter.GetBytes(ChunkKb).CopyTo(buf, 16);
        BitConverter.GetBytes(0x0000800Eu).CopyTo(buf, 20); // algId (CALG_SHA_256)
        BitConverter.GetBytes(CatalogSize).CopyTo(buf, 24);
        BitConverter.GetBytes(HashTableSize).CopyTo(buf, 28);

        // Image header at the chunk boundary.
        int ih = (int)imageHeaderOffset;
        BitConverter.GetBytes(24u).CopyTo(buf, ih);
        Encoding.ASCII.GetBytes("ImageFlash  ").CopyTo(buf, ih + 4);
        BitConverter.GetBytes((uint)manBytes.Length).CopyTo(buf, ih + 16);
        BitConverter.GetBytes(ChunkKb).CopyTo(buf, ih + 20);
        manBytes.CopyTo(buf, ih + 24);

        var path = Path.Combine(Path.GetTempPath(), $"les-test-{Guid.NewGuid():N}.ffu");
        File.WriteAllBytes(path, buf);
        return path;
    }

    private const string SampleManifest =
        "[Store]\r\n" +
        "SectorSize = 512\r\n" +
        "PlatformID = Microsoft.MSM8994.P6211\r\n" +
        "OSVersion = 10.0.15063.0\r\n" +
        "\r\n" +
        "[Partition]\r\n" +
        "Name = MainOS\r\n";

    [Fact]
    public void Reads_security_header_image_header_and_manifest()
    {
        var path = WriteTempFfu(SampleManifest);
        try
        {
            var ffu = FfuReader.Read(path);

            Assert.True(ffu.IsFfu);
            Assert.Null(ffu.Error);
            Assert.Equal(ChunkKb, ffu.ChunkSizeKb);
            Assert.Equal(128L * 1024, ffu.ChunkSizeBytes);
            Assert.Equal(CatalogSize, ffu.CatalogSize);
            Assert.Equal(HashTableSize, ffu.HashTableSize);

            Assert.True(ffu.ImageHeaderFound);
            Assert.Equal("512", ffu.SectorSize);
            Assert.Equal("10.0.15063.0", ffu.OsVersion);
            Assert.Contains("Microsoft.MSM8994.P6211", ffu.PlatformIds);
            Assert.Equal("MainOS", ffu.Manifest["Partition"]["Name"]);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Non_ffu_file_is_rejected()
    {
        var path = Path.Combine(Path.GetTempPath(), $"les-test-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, new byte[256]); // no "SignedImage " signature
        try
        {
            var ffu = FfuReader.Read(path);
            Assert.False(ffu.IsFfu);
            Assert.NotNull(ffu.Error);
            Assert.Contains("SignedImage", ffu.Error!);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Missing_file_reports_not_found()
    {
        var ffu = FfuReader.Read(@"Z:\no\such.ffu");
        Assert.False(ffu.IsFfu);
        Assert.Equal("File not found.", ffu.Error);
    }

    [Fact]
    public void ParseManifest_handles_sections_comments_and_both_separators()
    {
        const string text =
            "; a comment\n" +
            "topkey = topvalue\n" +
            "[Store]\n" +
            "SectorSize = 4096\n" +
            "# another comment\n" +
            "PlatformID: Qualcomm.APQ8094.Generic\n";

        var m = FfuReader.ParseManifest(text);

        Assert.Equal("topvalue", m[""]["topkey"]);
        Assert.Equal("4096", m["Store"]["SectorSize"]);
        Assert.Equal("Qualcomm.APQ8094.Generic", m["Store"]["PlatformID"]);
    }

    [Fact]
    public void ParseManifest_is_case_insensitive_on_sections_and_keys()
    {
        var m = FfuReader.ParseManifest("[STORE]\nSECTORSIZE = 512\n");
        Assert.Equal("512", m["store"]["sectorsize"]);
    }
}
