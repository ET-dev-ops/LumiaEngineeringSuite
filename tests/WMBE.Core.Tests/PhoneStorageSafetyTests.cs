using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// Guards against the 2026-12-07 incident: the deploy engine classified a Lumia 950's internal eMMC
/// (mass-storage mode, "MSFT Phone MMC Stor") as an eligible target and ran diskpart <c>clean</c> on it,
/// erasing the bootloader chain and bricking the phone into Qualcomm EDL (05C6:9008).
/// </summary>
public class PhoneStorageSafetyTests
{
    private const long Gb = 1024L * 1024 * 1024;

    private static PhysicalDiskInfo Disk(string name, long size = 29 * Gb, string bus = "USB", bool sys = false)
        => new() { Number = 2, FriendlyName = name, SizeBytes = size, BusType = bus, IsSystem = sys };

    private static GptLayout Layout(params string[] names)
    {
        var l = new GptLayout { IsValid = true, SectorSize = 512 };
        ulong lba = 4096;
        int i = 0;
        foreach (var n in names)
        {
            var type = n switch
            {
                "SYSTEM" => GptTypes.Esp,
                "MSR" => GptTypes.MicrosoftReserved,
                _ => GptTypes.BasicData
            };
            l.Partitions.Add(new GptPartition
            {
                Number = i + 1, EntryIndex = i, Name = n, TypeGuid = type,
                FirstLba = lba, LastLba = lba + 2047, SizeBytes = 2048 * 512
            });
            lba += 4096;
            i++;
        }
        return l;
    }

    // The actual Lumia 950 (RM-1104) layout, as read from the retail FFU's GPT.
    private static GptLayout Lumia950() => Layout(
        "DPP", "MODEM_FSG", "MODEM_FS1", "MODEM_FS2", "MODEM_FSC", "DDR", "SEC", "APDP", "MSADP", "DPO",
        "LogFS", "SSD", "UEFI_BS_NV", "UEFI_RT_NV", "LIMITS", "SBL1", "PMIC", "DBI", "UEFI", "RPM", "TZ",
        "HYP", "WINSECAPP", "TZAPPS", "BACKUP_SBL1", "PLAT", "EFIESP", "MMOS", "MainOS", "Data");

    private static GptLayout WindowsDisk() => Layout("SYSTEM", "MSR", "Windows");

    private static DiskProbeResult Readable(GptLayout? gpt) =>
        gpt is null
            ? new DiskProbeResult(true, false, new GptLayout { IsValid = false, Error = "No GPT signature." }, null)
            : new DiskProbeResult(true, true, gpt, null);

    // ---------------- Classification by name ----------------

    [Theory]
    [InlineData("MSFT Phone MMC Stor")]              // what Get-Disk reported for the bricked 950
    [InlineData("MSFT PHONE MMC STOR USB Device")]
    [InlineData("Qualcomm MMC Storage")]
    [InlineData("Microsoft Lumia 950")]
    [InlineData("Nokia Lumia 1520")]
    public void Phone_mass_storage_disk_is_never_deployable(string name)
    {
        var safety = DiskSafetyClassifier.Classify(Disk(name), out var reason);
        Assert.Equal(DiskSafety.PhoneInternalStorage, safety);
        Assert.Contains("brick", reason);
    }

    [Theory]
    [InlineData("SanDisk Ultra USB Device")]
    [InlineData("Generic- SD/MMC USB Device")]
    [InlineData("Samsung Flash Drive FIT")]
    public void Ordinary_usb_disks_stay_eligible(string name)
        => Assert.Equal(DiskSafety.EligibleTarget, DiskSafetyClassifier.Classify(Disk(name), out _));

    [Fact]
    public void Host_system_disk_still_reports_blocked_even_with_a_phone_like_name()
        => Assert.Equal(DiskSafety.Blocked, DiskSafetyClassifier.Classify(Disk("Lumia", 256 * Gb, "NVMe", sys: true), out _));

    [Fact]
    public void Phone_storage_is_not_deployable()
    {
        var d = Disk("MSFT Phone MMC Stor");
        DiskSafetyClassifier.Annotate(d);
        Assert.False(d.IsDeployable);
    }

    // ---------------- Classification by firmware layout ----------------

    [Fact]
    public void Lumia_firmware_layout_is_detected_with_evidence()
    {
        Assert.True(DiskSafetyClassifier.DetectPhoneFirmwareLayout(Lumia950(), out var evidence));
        Assert.Contains("SBL1", evidence);
        Assert.InRange(evidence.Count, 1, 6);
    }

    [Fact]
    public void Windows_layout_is_not_a_phone_layout()
        => Assert.False(DiskSafetyClassifier.DetectPhoneFirmwareLayout(WindowsDisk(), out _));

    [Fact]
    public void Invalid_or_missing_gpt_is_not_a_phone_layout()
    {
        Assert.False(DiskSafetyClassifier.DetectPhoneFirmwareLayout(null, out _));
        Assert.False(DiskSafetyClassifier.DetectPhoneFirmwareLayout(new GptLayout { IsValid = false }, out _));
    }

    [Fact]
    public void Generic_name_with_lumia_gpt_is_phone_storage()
    {
        var d = Disk("USB Mass Storage Device");
        DiskSafetyClassifier.ApplyProbe(d, Readable(Lumia950()));
        DiskSafetyClassifier.Annotate(d);
        Assert.Equal(DiskSafety.PhoneInternalStorage, d.Safety);
        Assert.Contains("SBL1", d.SafetyReason);
    }

    // ---------------- Re-verification immediately before the erase ----------------

    private static PhysicalDiskInfo Authorized(string name = "SanDisk Ultra USB Device")
    {
        var d = Disk(name);
        DiskSafetyClassifier.Annotate(d);
        return d;
    }

    [Fact]
    public void Verify_passes_for_same_blank_usb_disk()
        => Assert.True(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), Disk("SanDisk Ultra USB Device"), Readable(null), out _));

    [Fact]
    public void Verify_passes_for_same_disk_with_a_windows_layout()
        => Assert.True(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), Disk("SanDisk Ultra USB Device"), Readable(WindowsDisk()), out _));

    [Fact]
    public void Verify_fails_when_the_disk_is_gone()
    {
        Assert.False(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), null, Readable(null), out var why));
        Assert.Contains("Nothing was written", why);
    }

    [Fact]
    public void Verify_fails_when_the_disk_number_now_points_at_another_device()
    {
        Assert.False(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), Disk("SanDisk Ultra USB Device", 64 * Gb), Readable(null), out _));
        Assert.False(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), Disk("Kingston DataTraveler"), Readable(null), out _));
    }

    [Fact]
    public void Verify_fails_closed_when_the_disk_cannot_be_read()
    {
        var unreadable = new DiskProbeResult(false, false, new GptLayout { IsValid = false }, "Access denied.");
        Assert.False(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), Disk("SanDisk Ultra USB Device"), unreadable, out var why));
        Assert.Contains("Access denied", why);
        Assert.False(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), Disk("SanDisk Ultra USB Device"), null, out _));
    }

    [Fact]
    public void Verify_fails_closed_on_an_unparsable_gpt()
    {
        var broken = new DiskProbeResult(true, true, new GptLayout { IsValid = false, Error = "entry count out of range" }, "entry count out of range");
        Assert.False(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), Disk("SanDisk Ultra USB Device"), broken, out _));
    }

    [Fact]
    public void Verify_refuses_a_disk_whose_gpt_is_a_phone_firmware_layout()
    {
        var current = Disk("SanDisk Ultra USB Device");
        Assert.False(DiskSafetyClassifier.VerifyWipeTarget(Authorized(), current, Readable(Lumia950()), out var why));
        Assert.Equal(DiskSafety.PhoneInternalStorage, current.Safety);
        Assert.Contains("Nothing was written", why);
    }

    [Fact]
    public void Verify_refuses_phone_storage_even_when_its_gpt_is_already_gone()
    {
        // A previously wiped phone has no Lumia GPT left; the name alone must still stop a second erase.
        var authorized = Disk("MSFT Phone MMC Stor");
        Assert.False(DiskSafetyClassifier.VerifyWipeTarget(authorized, Disk("MSFT Phone MMC Stor"), Readable(null), out _));
    }

    // ---------------- Partition-scoped writes are a separate path ----------------

    [Fact]
    public void Partition_restore_is_not_refused_just_because_the_target_is_phone_storage()
    {
        var gpt = Layout("Data");
        var target = Disk("MSFT Phone MMC Stor");
        DiskSafetyClassifier.Annotate(target);
        var plan = PartitionRestoreEngine.Validate(gpt, target, "Data", 512, 512);
        Assert.True(plan.Ok, plan.Message);
    }
}
