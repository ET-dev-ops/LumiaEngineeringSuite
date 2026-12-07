using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class LumiaFlashProtocolTests
{
    private static byte[] Bytes(params byte[][] parts)
    {
        var list = new List<byte>();
        foreach (var p in parts) list.AddRange(p);
        return list.ToArray();
    }

    [Fact]
    public void BuildCommand_prefixes_signature_then_payload()
    {
        var cmd = LumiaFlashProtocol.BuildCommand("NOKXFR", new byte[] { 1, 2, 3 });
        Assert.Equal("NOKXFR", Encoding.ASCII.GetString(cmd, 0, 6));
        Assert.Equal(new byte[] { 1, 2, 3 }, cmd[6..]);
    }

    [Fact]
    public void ReadSignature_returns_leading_ascii_run()
    {
        var resp = Bytes(Encoding.ASCII.GetBytes("NOKV"), new byte[] { 0x00, 0xFF, 0x10 });
        Assert.Equal("NOKV", LumiaFlashProtocol.ReadSignature(resp));
    }

    [Fact]
    public void ParseDeviceInfo_extracts_product_version_model_and_secureboot()
    {
        var resp = Bytes(
            Encoding.ASCII.GetBytes("NOKV"),
            new byte[] { 0x00 },
            Encoding.ASCII.GetBytes("RM-1085 2.1.0.0 SecureBoot=1"));

        var info = LumiaFlashProtocol.ParseDeviceInfo(resp);

        Assert.True(info.Ok);
        Assert.Equal("RM-1085", info.ProductCode);
        Assert.Equal(LumiaModelId.Lumia950Xl, info.GuessedModel);
        Assert.Equal("2.1.0.0", info.FirmwareVersion);
        Assert.True(info.SecureBootEnabled);
    }

    [Fact]
    public void ParseDeviceInfo_on_empty_response_reports_failure()
    {
        var info = LumiaFlashProtocol.ParseDeviceInfo(Array.Empty<byte>());
        Assert.False(info.Ok);
        Assert.NotNull(info.Error);
    }

    [Fact]
    public void ReadDeviceInfo_writes_version_command_and_parses_response()
    {
        var fake = new FakeUsbDevice();
        fake.EnqueueResponse(Bytes(Encoding.ASCII.GetBytes("NOKV"), new byte[] { 0 }, Encoding.ASCII.GetBytes("RM-1104")));
        var proto = new LumiaFlashProtocol(fake);

        var info = proto.ReadDeviceInfo();

        Assert.True(info.Ok);
        Assert.Equal("RM-1104", info.ProductCode);
        Assert.Equal(LumiaModelId.Lumia950, info.GuessedModel);   // RM-1104 = Lumia 950 (Talkman)
        Assert.Single(fake.Writes);
        Assert.Equal("NOKV", Encoding.ASCII.GetString(fake.Writes[0]));
    }

    [Fact]
    public void ReadSectors_returns_the_requested_byte_count()
    {
        var payload = new byte[1024];           // 2 sectors @ 512
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)i; // payload[0] == 0 → no signature skip
        var fake = new FakeUsbDevice().EnqueueResponse(payload);
        var proto = new LumiaFlashProtocol(fake);

        var read = proto.ReadSectors(0, 2, 512);

        Assert.Equal(payload, read);
    }

    [Fact]
    public void ReadGpt_parses_a_gpt_served_as_device_sectors()
    {
        // Build a valid 34-sector GPT image and serve it as the device's sector read.
        var layout = new GptLayout
        {
            IsValid = true, SectorSize = 512, Revision = 0x0001_0000,
            FirstUsableLba = 34, LastUsableLba = 2000, PartitionEntryLba = 2,
            DeclaredEntryCount = 128, EntrySize = 128, DiskGuid = Guid.NewGuid()
        };
        layout.Partitions.Add(new GptPartition { EntryIndex = 0, Number = 1, TypeGuid = GptTypes.Esp, UniqueGuid = Guid.NewGuid(), FirstLba = 34, LastLba = 233, Name = "SYSTEM" });

        var image = new byte[34 * 512];
        using (var ms = new MemoryStream(image)) GptWriter.WritePrimary(ms, layout);

        var fake = new FakeUsbDevice().EnqueueResponse(image);
        var proto = new LumiaFlashProtocol(fake);

        var parsed = proto.ReadGpt(512);

        Assert.True(parsed.IsValid);
        Assert.Single(parsed.Partitions);
        Assert.Equal("SYSTEM", parsed.Partitions[0].Name);
    }
}
