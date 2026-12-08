using System.Text;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Works out the flash layout of an FFU file — where the header ends (so the chunk payload starts), the
/// chunk size, and the chunk count — by parsing the security, image and store headers. This is the
/// flash-time complement to <see cref="FfuReader"/> (which reads metadata only). Read-only; the FFU is
/// never modified. Little-endian, matching the FFU v1 format.
///
/// <para>Layout: SecurityHeader (0x20 + catalog + hash-table, padded to a chunk) · ImageHeader
/// (0x18 + manifest, padded) · StoreHeader (0xF8 + write-descriptors + validate-descriptors, padded) ·
/// then the chunk payload. See <c>docs/features/LUMIA_FLASH.md</c>.</para>
/// </summary>
public static class FfuFlashPlanner
{
    private const int SecurityHeaderSize = 0x20;
    private const int ImageHeaderSize = 0x18;
    private const int StoreHeaderFixed = 0xF8; // 248 bytes before the descriptors
    private const string SecuritySig = "SignedImage ";
    private const string ImageSig = "ImageFlash  ";

    public static FfuFlashLayout Plan(string path)
    {
        var plan = new FfuFlashLayout();
        try
        {
            using var fs = File.OpenRead(path);
            plan.FileSize = fs.Length;

            var sec = Read(fs, 0, SecurityHeaderSize);
            if (sec is null || Ascii(sec, 4, 12) != SecuritySig) { plan.Error = "Not an FFU (missing \"SignedImage \")."; return plan; }

            uint chunkKb = U32(sec, 0x10);
            uint catalogSize = U32(sec, 0x18);
            uint hashTableSize = U32(sec, 0x1C);
            int chunk = checked((int)(chunkKb * 1024));
            if (chunk <= 0) { plan.Error = "FFU reports a zero chunk size."; return plan; }
            plan.ChunkSize = chunk;

            long securityLength = Align(SecurityHeaderSize + (long)catalogSize + hashTableSize, chunk);

            var img = Read(fs, securityLength, ImageHeaderSize);
            if (img is null || Ascii(img, 4, 12) != ImageSig) { plan.Error = "FFU image header not found where expected."; return plan; }
            uint imageHeaderSize = U32(img, 0x00); if (imageHeaderSize == 0) imageHeaderSize = ImageHeaderSize;
            uint manifestSize = U32(img, 0x10);
            long imageLength = Align(imageHeaderSize + (long)manifestSize, chunk);

            long storeOffset = securityLength + imageLength;
            var store = Read(fs, storeOffset, StoreHeaderFixed);
            if (store is null) { plan.Error = "FFU store header is unreadable (file truncated?)."; return plan; }
            plan.PlatformId = Ascii(store, 0x0C, 192).TrimEnd('\0', ' ');
            uint writeDescLen = U32(store, 0xD4);
            uint validateDescLen = U32(store, 0xDC);
            long storeLength = Align(StoreHeaderFixed + (long)writeDescLen + validateDescLen, chunk);

            long h = securityLength + imageLength + storeLength;
            if (h <= 0 || h > plan.FileSize) { plan.Error = "Computed FFU header is larger than the file."; return plan; }

            long remaining = plan.FileSize - h;
            if (remaining % chunk != 0)
            { plan.Error = $"FFU payload ({remaining} bytes) isn't a whole number of {chunk}-byte chunks — the file may be truncated."; return plan; }

            plan.HeaderLength = h;
            plan.TotalChunkCount = checked((int)(remaining / chunk));
            plan.Ok = true;
            return plan;
        }
        catch (Exception ex) { plan.Error = ex.Message; return plan; }
    }

    private static long Align(long value, long alignment) => (value + alignment - 1) / alignment * alignment;

    private static byte[]? Read(Stream s, long offset, int count)
    {
        if (offset < 0 || offset + count > s.Length) return null;
        s.Seek(offset, SeekOrigin.Begin);
        var buf = new byte[count];
        int read = 0;
        while (read < count) { int n = s.Read(buf, read, count - read); if (n <= 0) return null; read += n; }
        return buf;
    }

    private static uint U32(byte[] b, int off) => BitConverter.ToUInt32(b, off);
    private static string Ascii(byte[] b, int off, int len) => Encoding.ASCII.GetString(b, off, len);
}
