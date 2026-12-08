using System;
using System.IO;
using System.Linq;
using System.Text;
using Wmbe.Core.Devices;
using Wmbe.Core.Engines;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// The native FFU flash building blocks (see docs/features/LUMIA_FLASH.md): the NOKXFS packet framing
/// (header + V1/V2 payloads + reply parsing) reimplemented from the documented byte layout, and the FFU
/// flash planner that finds the payload start and chunk count. Pure — nothing writes to a phone.
/// </summary>
public class FfuFlashTests
{
    // ------------------------------------------------------------- packet framing

    [Fact]
    public void Header_v1_has_the_documented_layout()
    {
        var headerBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var p = LumiaFlashProtocol.BuildFfuHeaderV1(headerBytes);

        Assert.Equal(0x20 + 4, p.Length);
        Assert.Equal("NOKXFS", Encoding.ASCII.GetString(p, 0, 6));
        Assert.Equal(new byte[] { 0x00, 0x01 }, p[6..8]);          // ProtocolSyncV1
        Assert.Equal(1, p[0x0B]);                                   // subblock count
        Assert.Equal(new byte[] { 0, 0, 0, 0x0B }, p[0x0C..0x10]);  // subblock type
        Assert.Equal(new byte[] { 0, 0, 0, 0x10 }, p[0x10..0x14]);  // length = H + 0x0C = 16
        Assert.Equal(new byte[] { 0, 0, 0, 0x04 }, p[0x18..0x1C]);  // payload length = H = 4
        Assert.Equal(0, p[0x1C]);                                   // options = 0 (no skip)
        Assert.Equal(headerBytes, p[0x20..]);
    }

    [Fact]
    public void Payload_v1_has_the_documented_layout()
    {
        var data = new byte[] { 1, 2, 3 };
        var p = LumiaFlashProtocol.BuildFfuPayloadV1(data, progressPercent: 50);

        Assert.Equal(0x1C + 3, p.Length);
        Assert.Equal("NOKXFS", Encoding.ASCII.GetString(p, 0, 6));
        Assert.Equal(new byte[] { 0x00, 0x01 }, p[6..8]);
        Assert.Equal(50, p[0x08]);                                 // progress
        Assert.Equal(new byte[] { 0, 0, 0, 0x0C }, p[0x0C..0x10]);  // subblock type
        Assert.Equal(new byte[] { 0, 0, 0, 11 }, p[0x10..0x14]);    // length = N + 8
        Assert.Equal(new byte[] { 0, 0, 0, 3 }, p[0x14..0x18]);     // payload length = N
        Assert.Equal(data, p[0x1C..]);
    }

    [Fact]
    public void Payload_v2_has_the_documented_layout()
    {
        var data = new byte[] { 9, 8, 7 };
        var p = LumiaFlashProtocol.BuildFfuPayloadV2(data, progressPercent: 100);

        Assert.Equal(0x20 + 3, p.Length);
        Assert.Equal(new byte[] { 0x00, 0x04 }, p[6..8]);          // ProtocolSyncV2
        Assert.Equal(new byte[] { 0, 0, 0, 0x1B }, p[0x0C..0x10]);  // subblock type
        Assert.Equal(new byte[] { 0, 0, 0, 15 }, p[0x10..0x14]);    // length = N + 0x0C
        Assert.Equal(new byte[] { 0, 0, 0, 3 }, p[0x14..0x18]);
        Assert.Equal(data, p[0x20..]);
    }

    [Fact]
    public void Reply_parsing_reads_the_result_code()
    {
        Assert.True(LumiaFlashProtocol.IsFlashOk(MakeReply(0x0000)));
        var (code, err) = LumiaFlashProtocol.ParseFlashReply(MakeReply(0x1100));
        Assert.Equal(0x1100, code);
        Assert.Contains("signature", err, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(0xFFFF, LumiaFlashProtocol.ParseFlashReply(Array.Empty<byte>()).Code); // no reply
        Assert.Equal(0xFFFF, LumiaFlashProtocol.ParseFlashReply(new byte[4]).Code);         // "not supported"
    }

    [Fact]
    public void Reboot_signature_is_nokr()
        => Assert.Equal("NOKR", LumiaFlashProtocol.Signatures.RebootNormal);

    private static byte[] MakeReply(ushort code)
    {
        var r = new byte[12];
        Encoding.ASCII.GetBytes("NOKXFS").CopyTo(r, 0);
        r[6] = (byte)(code >> 8); r[7] = (byte)code;
        return r;
    }

    // ------------------------------------------------------------- flash planner

    [Fact]
    public void Planner_finds_header_end_and_chunk_count()
    {
        const int chunk = 1024;
        var ffu = BuildSyntheticFfu(chunkKb: 1, catalog: 0, hashTable: 0, manifest: 0, writeDesc: 0, validateDesc: 0,
            platformId: "Microsoft.MSM8992.P6218.1.0", payloadChunks: 2, out long expectedHeader);

        var path = Path.Combine(Path.GetTempPath(), "flashplan-" + Guid.NewGuid().ToString("N") + ".ffu");
        File.WriteAllBytes(path, ffu);
        try
        {
            var plan = FfuFlashPlanner.Plan(path);
            Assert.True(plan.Ok, plan.Error);
            Assert.Equal(chunk, plan.ChunkSize);
            Assert.Equal(3 * chunk, expectedHeader);        // sanity: 3 one-chunk headers
            Assert.Equal(expectedHeader, plan.HeaderLength);
            Assert.Equal(2, plan.TotalChunkCount);
            Assert.Equal("Microsoft.MSM8992.P6218.1.0", plan.PlatformId);
            Assert.Equal(expectedHeader + 2L * chunk, plan.FlashBytes);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Planner_rejects_a_truncated_payload()
    {
        var ffu = BuildSyntheticFfu(1, 0, 0, 0, 0, 0, "X", payloadChunks: 2, out long header);
        Array.Resize(ref ffu, (int)header + 1024 + 100); // one full chunk + a stray 100 bytes
        var path = Path.Combine(Path.GetTempPath(), "flashplan-bad-" + Guid.NewGuid().ToString("N") + ".ffu");
        File.WriteAllBytes(path, ffu);
        try
        {
            var plan = FfuFlashPlanner.Plan(path);
            Assert.False(plan.Ok);
            Assert.Contains("chunk", plan.Error!, StringComparison.OrdinalIgnoreCase);
        }
        finally { File.Delete(path); }
    }

    // ------------------------------------------------------------- live flash sequence (fake USB)

    [Fact]
    public void FlashFfu_sends_header_then_one_payload_per_chunk_each_acked()
    {
        var ffu = BuildSyntheticFfu(1, 0, 0, 0, 0, 0, "Microsoft.MSM8992.P6218.1.0", payloadChunks: 2, out long header);
        var path = Path.Combine(Path.GetTempPath(), "flash-" + Guid.NewGuid().ToString("N") + ".ffu");
        File.WriteAllBytes(path, ffu);
        try
        {
            var fake = new FakeUsbDevice();
            fake.EnqueueResponse(NokvFlashApp(mask: 0x0001)); // SyncV1 only
            fake.EnqueueResponse(FlashOk());                  // header ack
            fake.EnqueueResponse(FlashOk());                  // chunk 1 ack
            fake.EnqueueResponse(FlashOk());                  // chunk 2 ack

            new LumiaFlashProtocol(fake).FlashFfu(path);

            Assert.Equal(4, fake.Writes.Count);
            Assert.Equal("NOKV", Encoding.ASCII.GetString(fake.Writes[0], 0, 4));             // probe for the mask
            Assert.Equal("NOKXFS", Encoding.ASCII.GetString(fake.Writes[1], 0, 6));           // header packet
            Assert.Equal(0x20 + (int)header, fake.Writes[1].Length);
            Assert.Equal(new byte[] { 0x00, 0x01 }, fake.Writes[1][6..8]);                    // SyncV1
            foreach (var w in fake.Writes.Skip(2))
            {
                Assert.Equal("NOKXFS", Encoding.ASCII.GetString(w, 0, 6));
                Assert.Equal(0x1C + 1024, w.Length);                                          // V1 chunk payload
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FlashFfu_uses_v2_framing_when_the_phone_advertises_it()
    {
        var ffu = BuildSyntheticFfu(1, 0, 0, 0, 0, 0, "X", payloadChunks: 1, out _);
        var path = Path.Combine(Path.GetTempPath(), "flashv2-" + Guid.NewGuid().ToString("N") + ".ffu");
        File.WriteAllBytes(path, ffu);
        try
        {
            var fake = new FakeUsbDevice();
            fake.EnqueueResponse(NokvFlashApp(mask: 0x0005)); // SyncV1 | SyncV2
            fake.EnqueueResponse(FlashOk());
            fake.EnqueueResponse(FlashOk());

            new LumiaFlashProtocol(fake).FlashFfu(path);

            Assert.Equal(new byte[] { 0x00, 0x04 }, fake.Writes[2][6..8]);                    // SyncV2 chunk
            Assert.Equal(0x20 + 1024, fake.Writes[2].Length);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void FlashFfu_aborts_when_the_phone_rejects_a_packet()
    {
        var ffu = BuildSyntheticFfu(1, 0, 0, 0, 0, 0, "X", payloadChunks: 1, out _);
        var path = Path.Combine(Path.GetTempPath(), "flashbad-" + Guid.NewGuid().ToString("N") + ".ffu");
        File.WriteAllBytes(path, ffu);
        try
        {
            var fake = new FakeUsbDevice();
            fake.EnqueueResponse(NokvFlashApp(mask: 0x0001));
            fake.EnqueueResponse(FlashReply(0x1100)); // header rejected: invalid signature

            var ex = Assert.Throws<UsbTransferException>(() => new LumiaFlashProtocol(fake).FlashFfu(path));
            Assert.Contains("signature", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Single(fake.Writes.Where(w => w.Length >= 6 && Encoding.ASCII.GetString(w, 0, 6) == "NOKXFS")); // stopped after the header
        }
        finally { File.Delete(path); }
    }

    private static byte[] FlashOk() => FlashReply(0x0000);

    private static byte[] FlashReply(ushort code)
    {
        var r = new byte[12];
        Encoding.ASCII.GetBytes("NOKXFS").CopyTo(r, 0);
        r[6] = (byte)(code >> 8); r[7] = (byte)code;
        return r;
    }

    // A minimal NOKV flash-app readout carrying one subblock 0x10 (SecureFfuSupportedProtocolMask).
    private static byte[] NokvFlashApp(ushort mask)
    {
        var r = new byte[17];
        Encoding.ASCII.GetBytes("NOKV").CopyTo(r, 0);
        r[5] = 2;   // FlashApp
        r[10] = 1;  // one subblock
        r[11] = 0x10;                 // id
        r[12] = 0x00; r[13] = 0x03;   // payload length = 3 (BE)
        r[14] = 0x01;                 // version
        r[15] = (byte)(mask >> 8); r[16] = (byte)mask; // mask (BE)
        return r;
    }

    // chunkKb-sized headers, all one chunk each when the extra fields are zero.
    private static byte[] BuildSyntheticFfu(uint chunkKb, uint catalog, uint hashTable, uint manifest,
        uint writeDesc, uint validateDesc, string platformId, int payloadChunks, out long headerLength)
    {
        int chunk = (int)(chunkKb * 1024);
        long secLen = Align(0x20 + (long)catalog + hashTable, chunk);
        long imgLen = Align(0x18 + (long)manifest, chunk);
        long storeLen = Align(0xF8 + (long)writeDesc + validateDesc, chunk);
        headerLength = secLen + imgLen + storeLen;

        var buf = new byte[headerLength + (long)payloadChunks * chunk];

        // security header
        BitConverter.GetBytes(0x20u).CopyTo(buf, 0x00);
        Encoding.ASCII.GetBytes("SignedImage ").CopyTo(buf, 0x04);
        BitConverter.GetBytes(chunkKb).CopyTo(buf, 0x10);
        BitConverter.GetBytes(catalog).CopyTo(buf, 0x18);
        BitConverter.GetBytes(hashTable).CopyTo(buf, 0x1C);

        // image header
        BitConverter.GetBytes(0x18u).CopyTo(buf, (int)secLen + 0x00);
        Encoding.ASCII.GetBytes("ImageFlash  ").CopyTo(buf, (int)secLen + 0x04);
        BitConverter.GetBytes(manifest).CopyTo(buf, (int)secLen + 0x10);

        // store header
        int store = (int)(secLen + imgLen);
        Encoding.ASCII.GetBytes(platformId).CopyTo(buf, store + 0x0C);
        BitConverter.GetBytes(writeDesc).CopyTo(buf, store + 0xD4);
        BitConverter.GetBytes(validateDesc).CopyTo(buf, store + 0xDC);

        return buf;
    }

    private static long Align(long v, long a) => (v + a - 1) / a * a;
}
