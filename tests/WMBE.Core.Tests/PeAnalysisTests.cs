using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class PeAnalysisTests
{
    /// <summary>Builds a minimal but structurally valid PE header buffer for testing.</summary>
    private static byte[] BuildPe(ushort machine, ushort characteristics, ushort magic, ushort subsystem,
        ushort sections = 1, uint timestamp = 0)
    {
        var d = new byte[0x200];
        d[0] = (byte)'M'; d[1] = (byte)'Z';
        const int peOff = 0x80;
        WriteI32(d, 0x3C, peOff);

        d[peOff] = (byte)'P'; d[peOff + 1] = (byte)'E'; d[peOff + 2] = 0; d[peOff + 3] = 0;
        int coff = peOff + 4;
        WriteU16(d, coff + 0, machine);
        WriteU16(d, coff + 2, sections);
        WriteU32(d, coff + 4, timestamp);
        WriteU16(d, coff + 16, 0xF0);            // SizeOfOptionalHeader (>= 70)
        WriteU16(d, coff + 18, characteristics);

        int opt = coff + 20;
        WriteU16(d, opt + 0, magic);
        WriteU16(d, opt + 68, subsystem);
        return d;
    }

    private static void WriteU16(byte[] d, int o, ushort v) { d[o] = (byte)v; d[o + 1] = (byte)(v >> 8); }
    private static void WriteU32(byte[] d, int o, uint v) { for (int i = 0; i < 4; i++) d[o + i] = (byte)(v >> (8 * i)); }
    private static void WriteI32(byte[] d, int o, int v) => WriteU32(d, o, (uint)v);

    [Fact]
    public void Arm64_native_driver_is_detected()
    {
        var a = PeAnalyzer.AnalyzeBytes(BuildPe(0xAA64, 0x0002, 0x20B, subsystem: 1));
        Assert.True(a.IsValidPe);
        Assert.Equal(PeMachine.Arm64, a.Machine);
        Assert.True(a.TargetsArm64);
        Assert.True(a.Is64Bit);
        Assert.True(a.IsNativeDriver);
        Assert.False(a.IsDll);
    }

    [Fact]
    public void X64_dll_is_detected()
    {
        var a = PeAnalyzer.AnalyzeBytes(BuildPe(0x8664, 0x2002, 0x20B, subsystem: 2));
        Assert.True(a.IsValidPe);
        Assert.Equal(PeMachine.X64, a.Machine);
        Assert.True(a.Is64Bit);
        Assert.True(a.IsDll);
        Assert.False(a.TargetsArm64);
    }

    [Fact]
    public void X86_executable_is_detected()
    {
        var a = PeAnalyzer.AnalyzeBytes(BuildPe(0x014C, 0x0002, 0x10B, subsystem: 3));
        Assert.Equal(PeMachine.X86, a.Machine);
        Assert.False(a.Is64Bit);
        Assert.Equal(3, a.Subsystem);
    }

    [Fact]
    public void Efi_application_is_flagged()
    {
        var a = PeAnalyzer.AnalyzeBytes(BuildPe(0xAA64, 0x0002, 0x20B, subsystem: 10));
        Assert.True(a.IsEfiImage);
        Assert.Contains("EFI", a.KindText);
    }

    [Fact]
    public void Timestamp_parsed_when_plausible()
    {
        // 2016-01-01 UTC = 1451606400
        var a = PeAnalyzer.AnalyzeBytes(BuildPe(0xAA64, 0x0002, 0x20B, 1, timestamp: 1451606400));
        Assert.NotNull(a.TimestampUtc);
        Assert.Equal(2016, a.TimestampUtc!.Value.Year);
    }

    [Fact]
    public void Non_pe_buffer_is_rejected()
    {
        var a = PeAnalyzer.AnalyzeBytes(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 0, 0, 0, 0 });
        Assert.False(a.IsValidPe);
        Assert.NotNull(a.Error);
    }
}
