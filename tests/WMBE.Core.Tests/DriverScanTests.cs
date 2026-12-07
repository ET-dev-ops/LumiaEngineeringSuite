using Wmbe.Core.Engines;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>Tests for the folder-based driver scanner / INF parser (Driver Management module).</summary>
public class DriverScanTests
{
    // A Lumia-style ARM64 device INF with hardware IDs, modelled on the real WOA driver packages.
    private const string DeviceInf = @"
; sample device driver
[Version]
Signature   = ""$Windows NT$""
Class       = Bluetooth
ClassGuid   = {e0cbf06c-cd8b-4647-bb8a-263b43f0f974}
Provider    = %QCOM%
DriverVer   = 03/18/2021,1.0.1067.0000
CatalogFile.NTarm64 = cityman_qcbt8994.arm64.cat

[Manufacturer]
%StdMfg% = Models, NTarm, NTarm64

[Models.NTarm64]
%BT.DeviceDesc% = BT_Install, SLM1\QCOM242D, ACPI\QCOM242D

[Models.NTarm]
%BT.DeviceDesc% = BT_Install, SLM1\QCOM242D

[Strings]
QCOM = ""Qualcomm Technologies, Inc.""
StdMfg = ""Standard""
BT.DeviceDesc = ""Qualcomm Bluetooth""
";

    // An Extension INF (no hardware models), like the ACSP calibration package.
    private const string ExtensionInf = @"
[Version]
Signature = ""$Windows NT$""
Class     = Extension
ClassGuid = {e2f84ce7-8efa-411c-aa69-97454ca4cb57}
Provider  = %QCOM%
DriverVer = 01/02/2020,2.0.0.0
CatalogFile.NTarm   = acsp.arm.cat
CatalogFile.NTarm64 = acsp.arm64.cat
[Strings]
QCOM = ""Qualcomm""
";

    [Fact]
    public void Parses_class_provider_version_and_date()
    {
        var p = DriverRepositoryEngine.ParseInf(DeviceInf);
        Assert.Equal("Bluetooth", p.Class);
        Assert.Equal("Qualcomm Technologies, Inc.", p.Provider); // %QCOM% resolved from [Strings]
        Assert.Equal("1.0.1067.0000", p.Version);
        Assert.NotNull(p.Date);
        Assert.Equal(2021, p.Date!.Value.Year);
    }

    [Fact]
    public void Detects_arm64_architecture()
    {
        var p = DriverRepositoryEngine.ParseInf(DeviceInf);
        Assert.Contains(TargetArchitecture.Arm64, p.Architectures);
        Assert.Contains(TargetArchitecture.Arm, p.Architectures);
        Assert.True(p.TargetsArm64);
        Assert.DoesNotContain(TargetArchitecture.X64, p.Architectures);
    }

    [Fact]
    public void Extracts_hardware_ids_without_install_section()
    {
        var p = DriverRepositoryEngine.ParseInf(DeviceInf);
        Assert.Contains(@"SLM1\QCOM242D", p.HardwareIds);
        Assert.Contains(@"ACPI\QCOM242D", p.HardwareIds);
        Assert.DoesNotContain("BT_Install", p.HardwareIds); // install section is not a hardware id
    }

    [Fact]
    public void Extension_inf_is_flagged_and_has_no_hardware_ids()
    {
        var p = DriverRepositoryEngine.ParseInf(ExtensionInf);
        Assert.True(p.IsExtension);
        Assert.Empty(p.HardwareIds);
        Assert.Contains(TargetArchitecture.Arm64, p.Architectures);
    }

    [Fact]
    public void Scan_missing_folder_reports_warning_not_crash()
    {
        var e = new DriverRepositoryEngine(new ActivityLog());
        var r = e.Scan(Path.Combine(Path.GetTempPath(), "les-does-not-exist-" + Guid.NewGuid()));
        Assert.Empty(r.Packages);
        Assert.NotEmpty(r.Warnings);
    }

    [Fact]
    public void Scan_detects_packages_and_duplicates()
    {
        var root = Path.Combine(Path.GetTempPath(), "les-drvscan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "a"));
        Directory.CreateDirectory(Path.Combine(root, "b"));
        try
        {
            File.WriteAllText(Path.Combine(root, "a", "bt.inf"), DeviceInf);
            File.WriteAllText(Path.Combine(root, "b", "bt.inf"), DeviceInf); // duplicate inf name
            File.WriteAllText(Path.Combine(root, "a", "acsp.inf"), ExtensionInf);

            var e = new DriverRepositoryEngine(new ActivityLog());
            var r = e.Scan(root);

            Assert.Equal(3, r.PackageCount);
            Assert.True(r.Arm64Count >= 3);
            Assert.Single(r.Duplicates);
            Assert.Equal("bt.inf", r.Duplicates[0].Key, ignoreCase: true);
            Assert.Equal(2, r.Duplicates[0].Packages.Count);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void Scan_counts_loose_sys_with_no_inf()
    {
        var root = Path.Combine(Path.GetTempPath(), "les-rawsys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "foo.sys"), "binary");
            File.WriteAllText(Path.Combine(root, "bar.sys"), "binary");

            var e = new DriverRepositoryEngine(new ActivityLog());
            var r = e.Scan(root);

            Assert.Empty(r.Packages);
            Assert.Equal(2, r.LooseSysCount);
            Assert.NotEmpty(r.Warnings); // explains it's a raw dump, not packages
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
