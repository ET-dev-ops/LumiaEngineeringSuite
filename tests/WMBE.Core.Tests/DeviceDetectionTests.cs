using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

public class DeviceDetectionTests
{
    [Theory]
    [InlineData(@"USB\VID_0421&PID_0661\0123456789", "0421", "0661")]
    [InlineData(@"USB\VID_05C6&PID_9008\5&abc", "05C6", "9008")]
    [InlineData(@"USB\VID_045e&PID_0a00", "045E", "0A00")]
    public void ParseVidPid_extracts_upper_hex(string id, string vid, string pid)
    {
        var (v, p) = DeviceDetectionEngine.ParseVidPid(id);
        Assert.Equal(vid, v);
        Assert.Equal(pid, p);
    }

    [Fact]
    public void ParseVidPid_returns_null_when_absent()
    {
        var (v, p) = DeviceDetectionEngine.ParseVidPid(@"SWD\WPDBUSENUM\_??_USBSTOR");
        Assert.Null(v);
        Assert.Null(p);
    }

    [Theory]
    [InlineData(@"USB\VID_0421&PID_0661", DeviceVendor.Nokia)]
    [InlineData(@"USB\VID_045E&PID_0A00", DeviceVendor.Microsoft)]
    [InlineData(@"USB\VID_05C6&PID_9008", DeviceVendor.Qualcomm)]
    [InlineData(@"USB\VID_8087&PID_0029", DeviceVendor.Unknown)]
    public void ClassifyVendor_maps_known_vids(string id, DeviceVendor expected)
        => Assert.Equal(expected, DeviceDetectionEngine.ClassifyVendor(id));

    [Fact]
    public void ClassifyMode_detects_edl_from_qdloader_name()
        => Assert.Equal(LumiaConnectionMode.EmergencyDownload,
            DeviceDetectionEngine.ClassifyMode(@"USB\VID_05C6&PID_9008", "Qualcomm HS-USB QDLoader 9008"));

    [Fact]
    public void ClassifyMode_detects_mass_storage()
        => Assert.Equal(LumiaConnectionMode.MassStorage,
            DeviceDetectionEngine.ClassifyMode(@"USB\VID_045E&PID_F0CA", "MSFT Phone MMC Stor USB Device"));

    [Fact]
    public void ClassifyMode_detects_normal_mtp_lumia()
        => Assert.Equal(LumiaConnectionMode.Normal,
            DeviceDetectionEngine.ClassifyMode(@"USB\VID_0421&PID_0661", "Lumia 950 XL"));

    [Fact]
    public void ClassifyMode_unknown_when_no_signature()
        => Assert.Equal(LumiaConnectionMode.Unknown,
            DeviceDetectionEngine.ClassifyMode(@"USB\VID_0421&PID_1234", "Some Nokia widget"));

    [Fact]
    public void IsLumiaRelated_true_for_lumia_name()
        => Assert.True(DeviceDetectionEngine.IsLumiaRelated(@"USB\VID_0421&PID_0661", "Microsoft Lumia 950 XL"));

    [Fact]
    public void IsLumiaRelated_true_for_edl()
        => Assert.True(DeviceDetectionEngine.IsLumiaRelated(@"USB\VID_05C6&PID_9008", "Qualcomm HS-USB QDLoader 9008"));

    [Fact]
    public void IsLumiaRelated_false_for_microsoft_mouse()
        => Assert.False(DeviceDetectionEngine.IsLumiaRelated(@"USB\VID_045E&PID_00CB", "Microsoft Basic Optical Mouse"));

    [Fact]
    public void IsLumiaRelated_false_for_unrelated_hub()
        => Assert.False(DeviceDetectionEngine.IsLumiaRelated(@"USB\VID_8087&PID_0029", "Generic USB Hub"));
}
