using System.Security.Cryptography;
using System.Text;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Plans a Windows-on-ARM deployment into a Lumia's internal storage <em>in place</em>, the way WOA
/// Deployer does it for the Lumia 950/950 XL: keep every firmware, configuration and device-unique
/// partition exactly where it is, remove only the Windows 10 Mobile OS/Data partitions (and partitions
/// left by an earlier WOA/LES deployment), and create SYSTEM (ESP, 100 MB) + MSR (16 MB) + Windows in
/// the freed tail of the disk. Pure: it reads a <see cref="GptLayout"/> and never touches a device.
///
/// <para>Refusals are deliberate and fail closed: no Lumia layout, bootloader not unlocked (no
/// <c>IS_UNLOCKED</c> partition from WPinternals), no EFIESP, a removable partition that is not at the
/// tail of the disk, or too little space. A removal candidate is never a bootloader, TrustZone, modem,
/// configuration or factory-backup partition.</para>
/// </summary>
public static class LumiaInPlacePlanner
{
    public const long EspBytes = 100L * 1024 * 1024;
    public const long MsrBytes = 16L * 1024 * 1024;
    public const long AlignBytes = 1024L * 1024;

    /// <summary>Partition WPinternals adds when it unlocks a Spec-B Lumia (950/950 XL) bootloader.</summary>
    public const string UnlockMarker = "IS_UNLOCKED";

    // The only names the plan may remove: the W10M OS + user data, the partitions WOA Deployer creates,
    // and Windows' default GPT names for partitions created by a previous LES run.
    private static readonly HashSet<string> RemovableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "MainOS", "Data",
        "SYSTEM", "MSR", "Windows",
        "EFI system partition", "Microsoft reserved partition", "Basic data partition",
    };

    public static LumiaDeployPlan Build(GptLayout? layout, long diskSizeBytes,
        SpaceAllocationMode mode = SpaceAllocationMode.WipeMobile)
    {
        var plan = new LumiaDeployPlan();
        if (layout is null || !layout.IsValid)
        {
            plan.Errors.Add("Could not read the phone's partition table" + (layout?.Error is { Length: > 0 } e ? $" ({e})." : "."));
            return Finish(plan);
        }
        int sector = layout.SectorSize > 0 ? layout.SectorSize : 512;
        plan.SectorSize = sector;
        plan.DiskGuid = layout.DiskGuid;
        plan.LayoutFingerprint = Fingerprint(layout);

        if (!DiskSafetyClassifier.DetectPhoneFirmwareLayout(layout, out _))
            plan.Errors.Add("This disk does not carry a Lumia firmware layout, so it is not a Lumia's internal storage.");

        if (mode == SpaceAllocationMode.KeepMobile)
            plan.Errors.Add("Keeping Windows 10 Mobile (dual boot) is not supported by LES's in-place deployment yet. "
                          + "Choose \"Overwrite (Wipe) Windows 10 Mobile\" on the Advanced tab.");

        plan.BootloaderUnlocked = layout.Partitions.Any(p => p.Name.Equals(UnlockMarker, StringComparison.OrdinalIgnoreCase));
        if (!plan.BootloaderUnlocked)
            plan.Errors.Add($"The bootloader is not unlocked (no {UnlockMarker} partition). Unlock it with WPinternals first: "
                          + "a locked Lumia refuses to start the unsigned UEFI, so Windows would never boot.");

        var esp = layout.Partitions.FirstOrDefault(p => p.Name.Equals("EFIESP", StringComparison.OrdinalIgnoreCase));
        if (esp is null) plan.Errors.Add("No EFIESP partition — the phone's boot partition is missing.");
        else plan.EfiEsp = LumiaPartitionRef.From(esp, sector);

        var analysis = GptAnalyzer.Analyze(layout);
        foreach (var cp in analysis.Partitions)
        {
            var p = cp.Partition;
            var r = LumiaPartitionRef.From(p, sector);
            if (IsRemovable(p))
            {
                if (cp.IsBootCritical || cp.Role is PartitionRole.Configuration or PartitionRole.FactoryBackup)
                {
                    plan.Errors.Add($"Refusing to remove '{p.Name}': it is a {cp.Role} partition.");
                    plan.Preserve.Add(r);
                }
                else plan.Remove.Add(r);
            }
            else plan.Preserve.Add(r);
        }

        if (plan.Preserve.Count == 0)
        {
            plan.Errors.Add("No firmware partitions found to preserve.");
            return Finish(plan);
        }

        // Everything removed must sit after every preserved partition, so the freed space is one
        // contiguous tail and no firmware partition is ever moved.
        ulong lastPreserved = plan.Preserve.Max(p => p.LastLba);
        foreach (var r in plan.Remove.Where(r => r.FirstLba <= lastPreserved))
            plan.Errors.Add($"'{r.Name}' lies before a partition that must be preserved — this is not the expected "
                          + "Lumia layout, so nothing will be changed.");

        ulong lastUsable = layout.LastUsableLba;
        if (diskSizeBytes > 0)
        {
            var diskLastLba = (ulong)(diskSizeBytes / sector) - 1;
            if (lastUsable > diskLastLba)
            {
                plan.Errors.Add("The partition table describes more space than the disk has.");
                lastUsable = diskLastLba;
            }
            else if (diskLastLba - lastUsable > 2048)
                plan.Warnings.Add($"The partition table ends {(diskLastLba - lastUsable) * (ulong)sector / (1024 * 1024):N0} MB "
                                + "before the end of the disk; Windows may claim that space when the partition is created.");
        }

        long start = AlignUp(checked((long)(lastPreserved + 1) * sector), AlignBytes);
        long end = checked((long)(lastUsable + 1) * sector);
        long winOffset = start + EspBytes + MsrBytes;
        long winBytes = AlignDown(end - winOffset, AlignBytes);
        plan.WindowsBytes = Math.Max(0, winBytes);

        if (winBytes < SpaceAllocationPlan.MinimumWindowsBytes)
            plan.Errors.Add($"Only {Math.Max(0, winBytes) / (1024d * 1024 * 1024):N1} GB would be left for Windows — below the "
                          + $"{SpaceAllocationPlan.MinimumWindowsBytes / (1024d * 1024 * 1024):N0} GB minimum.");

        plan.Create.Add(new LumiaNewPartition { Name = "SYSTEM", TypeGuid = GptTypes.Esp, OffsetBytes = start, SizeBytes = EspBytes, FileSystem = "FAT32" });
        plan.Create.Add(new LumiaNewPartition { Name = "MSR", TypeGuid = GptTypes.MicrosoftReserved, OffsetBytes = start + EspBytes, SizeBytes = MsrBytes });
        plan.Create.Add(new LumiaNewPartition { Name = "Windows", TypeGuid = GptTypes.BasicData, OffsetBytes = winOffset, SizeBytes = 0, FileSystem = "NTFS" });

        if (plan.Remove.Count == 0)
            plan.Warnings.Add("No Windows 10 Mobile or earlier WOA partitions found; the free space at the end of the disk will be used.");

        return Finish(plan);
    }

    private static bool IsRemovable(GptPartition p) =>
        RemovableNames.Contains(p.Name)
        // A partition with no GPT name whose type is ESP/MSR/basic data was made by an earlier run.
        || (string.IsNullOrWhiteSpace(p.Name)
            && (p.TypeGuid == GptTypes.Esp || p.TypeGuid == GptTypes.MicrosoftReserved || p.TypeGuid == GptTypes.BasicData));

    private static LumiaDeployPlan Finish(LumiaDeployPlan plan)
    {
        plan.IsValid = plan.Errors.Count == 0;
        plan.Summary = plan.IsValid
            ? $"Keep {plan.Preserve.Count} firmware/config partitions untouched; remove "
              + (plan.Remove.Count == 0 ? "nothing" : string.Join(", ", plan.Remove.Select(r => r.Name)))
              + $"; create SYSTEM 100 MB, MSR 16 MB and Windows {plan.WindowsBytes / (1024d * 1024 * 1024):N1} GB."
            : string.Join(" ", plan.Errors);
        return plan;
    }

    /// <summary>
    /// A stable hash of a GPT layout (disk GUID, usable range and every entry's name, GUIDs, extent and
    /// attributes). Execution compares it with the reviewed pre-flight value and refuses on any change.
    /// </summary>
    public static string Fingerprint(GptLayout layout)
    {
        var sb = new StringBuilder();
        sb.Append(layout.DiskGuid).Append('|').Append(layout.SectorSize).Append('|')
          .Append(layout.FirstUsableLba).Append('|').Append(layout.LastUsableLba).Append('\n');
        foreach (var p in layout.Partitions.OrderBy(p => p.FirstLba).ThenBy(p => p.UniqueGuid))
            sb.Append(p.Name).Append('|').Append(p.UniqueGuid).Append('|').Append(p.TypeGuid).Append('|')
              .Append(p.FirstLba).Append('|').Append(p.LastLba).Append('|').Append(p.Attributes).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// Checks the partition table after repartitioning: every preserved partition is unchanged (same
    /// name, type, extent and attributes, found by its unique GUID), every removed partition is gone,
    /// and exactly the planned ESP, MSR and Windows partitions were added at the planned offsets.
    /// </summary>
    public static bool VerifyAfterRepartition(LumiaDeployPlan plan, GptLayout? after, out List<string> problems)
    {
        problems = new List<string>();
        if (after is null || !after.IsValid)
        {
            problems.Add("Could not re-read the partition table after repartitioning.");
            return false;
        }
        int sector = plan.SectorSize;
        var byGuid = after.Partitions.GroupBy(p => p.UniqueGuid).ToDictionary(g => g.Key, g => g.First());

        foreach (var keep in plan.Preserve)
        {
            if (!byGuid.TryGetValue(keep.UniqueGuid, out var now))
                problems.Add($"Preserved partition '{keep.Name}' is missing.");
            else if (!string.Equals(now.Name, keep.Name, StringComparison.Ordinal) || now.TypeGuid != keep.TypeGuid
                     || now.FirstLba != keep.FirstLba || now.LastLba != keep.LastLba || now.Attributes != keep.Attributes)
                problems.Add($"Preserved partition '{keep.Name}' changed.");
        }
        foreach (var gone in plan.Remove.Where(r => byGuid.ContainsKey(r.UniqueGuid)))
            problems.Add($"Partition '{gone.Name}' was not removed.");

        var known = new HashSet<Guid>(plan.Preserve.Select(p => p.UniqueGuid));
        var added = after.Partitions.Where(p => !known.Contains(p.UniqueGuid)).ToList();
        foreach (var want in plan.Create)
        {
            ulong firstLba = (ulong)(want.OffsetBytes / sector);
            var match = added.FirstOrDefault(p => p.TypeGuid == want.TypeGuid && p.FirstLba == firstLba);
            if (match is null) { problems.Add($"New {want.Name} partition not found at the planned offset."); continue; }
            long size = checked((long)(match.LastLba - match.FirstLba + 1) * sector);
            if (want.SizeBytes > 0 && size != want.SizeBytes)
                problems.Add($"New {want.Name} partition is {size / (1024 * 1024)} MB, expected {want.SizeBytes / (1024 * 1024)} MB.");
            if (want.SizeBytes == 0 && size < SpaceAllocationPlan.MinimumWindowsBytes)
                problems.Add($"New {want.Name} partition is only {size / (1024d * 1024 * 1024):N1} GB.");
        }
        if (added.Count != plan.Create.Count)
            problems.Add($"Expected {plan.Create.Count} new partitions, found {added.Count}.");

        return problems.Count == 0;
    }

    /// <summary>
    /// Recognises a phone whose in-place deployment was interrupted after repartitioning: a valid Lumia
    /// layout (unlocked, EFIESP present), no MainOS/Data left, and at the tail exactly one ESP, one MSR
    /// and one Windows (basic data) partition of a usable size. Anything else is refused, because
    /// Continue never changes the partition table; use the full deployment instead.
    /// </summary>
    public static LumiaResumeState AssessResume(GptLayout? layout, long diskSizeBytes)
    {
        var state = new LumiaResumeState();
        var plan = Build(layout, diskSizeBytes, SpaceAllocationMode.WipeMobile);
        state.DiskGuid = plan.DiskGuid;
        state.SectorSize = plan.SectorSize;
        state.LayoutFingerprint = plan.LayoutFingerprint;
        state.EfiEsp = plan.EfiEsp;
        state.FirmwarePartitionCount = plan.Preserve.Count;

        if (!plan.IsValid)
        {
            state.Errors.AddRange(plan.Errors);
            return FinishResume(state);
        }
        var mobile = plan.Remove.Where(r => r.Name.Equals("MainOS", StringComparison.OrdinalIgnoreCase)
                                         || r.Name.Equals("Data", StringComparison.OrdinalIgnoreCase)).ToList();
        if (mobile.Count > 0)
            state.Errors.Add("Windows 10 Mobile (" + string.Join(", ", mobile.Select(m => m.Name)) + ") is still on the phone, "
                           + "so there is no deployment to continue. Use Deploy instead.");

        var esp = plan.Remove.Where(r => r.TypeGuid == GptTypes.Esp).ToList();
        var msr = plan.Remove.Where(r => r.TypeGuid == GptTypes.MicrosoftReserved).ToList();
        var win = plan.Remove.Where(r => r.TypeGuid == GptTypes.BasicData && !mobile.Contains(r)).ToList();
        if (esp.Count != 1 || msr.Count != 1 || win.Count != 1 || plan.Remove.Count != 3)
            state.Errors.Add($"Expected exactly one SYSTEM (ESP), one MSR and one Windows partition after the firmware "
                           + $"partitions; found {esp.Count} ESP, {msr.Count} MSR, {win.Count} basic-data and "
                           + $"{plan.Remove.Count} removable partitions in all. Use Deploy instead.");
        else
        {
            state.System = esp[0];
            state.Msr = msr[0];
            state.Windows = win[0];
            if (state.System.SizeBytes < 32L * 1024 * 1024)
                state.Errors.Add($"The SYSTEM partition is only {state.System.SizeText}.");
            if (state.Windows.SizeBytes < SpaceAllocationPlan.MinimumWindowsBytes)
                state.Errors.Add($"The Windows partition is only {state.Windows.SizeText}.");
        }
        return FinishResume(state);
    }

    private static LumiaResumeState FinishResume(LumiaResumeState s)
    {
        s.IsValid = s.Errors.Count == 0;
        s.Summary = s.IsValid
            ? $"{s.FirmwarePartitionCount} firmware partitions, then SYSTEM {s.System!.SizeText}, MSR {s.Msr!.SizeText} and "
              + $"Windows {s.Windows!.SizeText}. The partition table will not be changed."
            : string.Join(" ", s.Errors);
        return s;
    }

    private static long AlignUp(long value, long align) => (value + align - 1) / align * align;
    private static long AlignDown(long value, long align) => value / align * align;
}
