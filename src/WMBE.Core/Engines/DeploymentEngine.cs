using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// LES's own modular Windows-ARM64 deployment engine. It runs as a staged pipeline with a validation
/// gate after every destructive step, and it defines deployment success by what is actually on the
/// disk — never by a tool's exit code alone. This is a direct response to the diagnosed WOA defect,
/// where a failed boot-config stage (bcdboot exit 193) was reported as "Deployment successful".
///
/// Safety model:
///  • <see cref="DeploymentMode.Preflight"/> is non-destructive (enumerate, classify, validate, plan).
///  • <see cref="DeploymentMode.Execute"/> requires admin rights, a target that is not the host
///    system/boot disk, and a confirmation token the caller must obtain from the user after showing
///    the full layout. It never writes to a disk the classifier did not mark deployable.
///  • A phone's own internal storage (e.g. a Lumia eMMC in mass-storage mode) is never a target: the
///    whole-disk <c>clean</c> would erase its bootloaders and brick it. Execute re-verifies the target
///    (same device, readable, no phone firmware layout) immediately before diskpart runs.
///  • Original images are read-only inputs; nothing here modifies the source image or driver files.
/// </summary>
public sealed class DeploymentEngine
{
    private readonly ProcessRunner _proc;
    private readonly PowerShellRunner _ps;
    private readonly ImageEngine _image;
    private readonly IActivityLog _log;

    public DeploymentEngine(ProcessRunner proc, PowerShellRunner ps, ImageEngine image, IActivityLog log)
    {
        _proc = proc;
        _ps = ps;
        _image = image;
        _log = log;
    }

    /// <summary>The exact phrase the user must type to authorize erasing a given disk.</summary>
    public static string RequiredConfirmationToken(PhysicalDiskInfo disk) => $"ERASE DISK {disk.Number}";

    // ----------------------------------------------------------------------------------
    // Disk enumeration (read-only)
    // ----------------------------------------------------------------------------------

    private sealed class DiskDto
    {
        public int Number { get; set; }
        public string? FriendlyName { get; set; }
        public long Size { get; set; }
        public string? BusType { get; set; }
        public bool IsBoot { get; set; }
        public bool IsSystem { get; set; }
        public bool IsReadOnly { get; set; }
        public string? PartitionStyle { get; set; }
    }

    /// <summary>Enumerates physical disks and annotates each with a safety classification. Read-only.</summary>
    public async Task<List<PhysicalDiskInfo>> EnumerateDisksAsync(CancellationToken ct = default)
    {
        _log.Info("Deploy", "Enumerating physical disks…");
        var dtos = await _ps.QueryListAsync<DiskDto>(
            "Get-Disk | Select-Object Number,FriendlyName,Size,BusType," +
            "@{n='IsBoot';e={[bool]$_.IsBoot}},@{n='IsSystem';e={[bool]$_.IsSystem}}," +
            "@{n='IsReadOnly';e={[bool]$_.IsReadOnly}},@{n='PartitionStyle';e={[string]$_.PartitionStyle}}",
            depth: 2, timeout: TimeSpan.FromMinutes(1), ct: ct).ConfigureAwait(false);

        var disks = dtos.Select(d => new PhysicalDiskInfo
        {
            Number = d.Number,
            FriendlyName = d.FriendlyName ?? "(unknown)",
            SizeBytes = d.Size,
            BusType = d.BusType,
            IsBoot = d.IsBoot,
            IsSystem = d.IsSystem,
            IsReadOnly = d.IsReadOnly,
            PartitionStyle = d.PartitionStyle
        }).ToList();

        foreach (var d in disks)
        {
            // Read-only GPT probe so a phone's internal storage is recognised by its firmware layout,
            // not only by its name. Needs admin; without it the probe is skipped and the name check
            // still applies (and Execute re-probes, elevated, before erasing anything).
            if (!d.IsBoot && !d.IsSystem)
                DiskSafetyClassifier.ApplyProbe(d, await ProbeAsync(d.Number, ct).ConfigureAwait(false));
            DiskSafetyClassifier.Annotate(d);
        }
        var phones = disks.Where(x => x.Safety == DiskSafety.PhoneInternalStorage).ToList();
        foreach (var p in phones)
            _log.Warn("Deploy", $"Disk {p.Number} ({p.FriendlyName}) is a phone's internal storage — excluded from deployment.");
        _log.Info("Deploy", $"{disks.Count} disk(s); eligible targets: {disks.Count(x => x.IsDeployable)}.");
        return disks;
    }

    private static Task<DiskProbeResult> ProbeAsync(int diskNumber, CancellationToken ct) =>
        Task.Run(() => PhysicalDiskReader.Probe(diskNumber), ct);

    // ----------------------------------------------------------------------------------
    // Image validation (read-only)
    // ----------------------------------------------------------------------------------

    public sealed record ImageValidation(bool Ok, int Index, string Message, string? EditionName);

    /// <summary>Confirms the image exists and contains an ARM64 edition; returns the chosen index.</summary>
    public async Task<ImageValidation> ValidateImageAsync(string imagePath, int preferredIndex, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return new ImageValidation(false, 0, "Image file not found.", null);

        var ext = Path.GetExtension(imagePath).ToLowerInvariant();
        if (ext is not (".wim" or ".esd" or ".swm"))
            return new ImageValidation(false, 0, $"Unsupported image type '{ext}'. Provide a Windows ARM64 WIM/ESD (install.wim/.esd).", null);

        List<WimEditionInfo> editions;
        // Prefer the elevation-free WIM metadata reader — pre-flight must work when LES runs per-user.
        // Fall back to DISM only if the metadata can't be read directly (e.g. a compressed ESD resource).
        var meta = WimMetadataReader.Read(imagePath);
        if (meta.Ok && meta.Editions.Count > 0)
        {
            editions = meta.Editions;
        }
        else
        {
            try
            {
                editions = await _image.GetEditionsAsync(imagePath, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var msg = ex.Message.Contains("elevation", StringComparison.OrdinalIgnoreCase)
                    ? "Reading this image's editions needs Administrator rights (DISM) or an uncompressed install.wim. "
                      + "Restart LES as Administrator, or point to an install.wim."
                    : "Could not read image editions: " + ex.Message;
                if (meta.Error is not null) msg += $" (direct metadata read: {meta.Error})";
                return new ImageValidation(false, 0, msg, null);
            }
        }

        if (editions.Count == 0)
            return new ImageValidation(false, 0, "The image contains no editions.", null);

        // Prefer the requested index if it is ARM64; otherwise the first ARM64 edition.
        var chosen = editions.FirstOrDefault(e => e.Index == preferredIndex && e.Architecture == TargetArchitecture.Arm64)
                     ?? editions.FirstOrDefault(e => e.Architecture == TargetArchitecture.Arm64);

        if (chosen is null)
        {
            var archList = string.Join(", ", editions.Select(e => e.Architecture).Distinct());
            return new ImageValidation(false, 0,
                $"No ARM64 edition in this image (found: {archList}). The Lumia target requires an ARM64 image.", null);
        }

        return new ImageValidation(true, chosen.Index, $"ARM64 edition found: index {chosen.Index} — {chosen.Name}.", chosen.Name);
    }

    // ----------------------------------------------------------------------------------
    // Pipeline
    // ----------------------------------------------------------------------------------

    /// <summary>
    /// Runs the deployment pipeline. In <see cref="DeploymentMode.Preflight"/> only the non-destructive
    /// stages run. In <see cref="DeploymentMode.Execute"/> the destructive stages run, each followed by
    /// a validation gate; the run is reported successful only if partitions and boot files are verified.
    /// </summary>
    public async Task<DeploymentRunResult> RunAsync(
        DeploymentConfig config, IProgress<DeploymentStageResult>? progress = null, CancellationToken ct = default)
    {
        var result = new DeploymentRunResult();
        bool execute = config.Mode == DeploymentMode.Execute;

        DeploymentStageResult Begin(string name)
        {
            var s = new DeploymentStageResult { Name = name, Status = DeploymentStageStatus.Running };
            result.Stages.Add(s);
            progress?.Report(s);
            return s;
        }
        void End(DeploymentStageResult s, DeploymentStageStatus status, string detail, int? exit = null, string? evidence = null)
        {
            s.Status = status; s.Detail = detail; s.ExitCode = exit; s.Evidence = evidence;
            progress?.Report(s);
        }
        DeploymentRunResult Fail(DeploymentStageResult s, string detail, int? exit = null, string? evidence = null)
        {
            End(s, DeploymentStageStatus.Failed, detail, exit, evidence);
            result.Outcome = DeploymentOutcome.Failed;
            result.Summary = $"{s.Name} failed: {detail}";
            _log.Error("Deploy", result.Summary);
            return result;
        }

        try
        {
            // --- Stage 1: validate image ---
            var s1 = Begin("Validate image");
            var iv = await ValidateImageAsync(config.ImagePath, config.ImageIndex, ct).ConfigureAwait(false);
            if (!iv.Ok) return Fail(s1, iv.Message);
            config.ImageIndex = iv.Index;
            End(s1, DeploymentStageStatus.Ok, iv.Message);

            // --- Stage 2: identify & classify target disk ---
            var s2 = Begin("Identify target disk");
            var disks = await EnumerateDisksAsync(ct).ConfigureAwait(false);
            var disk = disks.FirstOrDefault(d => d.Number == config.TargetDiskNumber);
            if (disk is null) return Fail(s2, $"No disk with number {config.TargetDiskNumber} is connected.");
            // Allow-list: only the two deployable classifications pass (Blocked, TooSmall,
            // PhoneInternalStorage and any future refusal all stop here).
            if (!disk.IsDeployable) return Fail(s2, disk.SafetyReason);
            if (disk.Safety == DiskSafety.EligibleWithWarning && !config.AcknowledgeWarnings)
                return Fail(s2, "Target needs explicit acknowledgement: " + disk.SafetyReason);
            if (disk.Safety == DiskSafety.EligibleWithWarning) result.Warnings.Add(disk.SafetyReason);
            End(s2, DeploymentStageStatus.Ok, $"{disk.DisplayName} — {disk.SafetyReason}");

            // --- Stage 3: build & validate partition plan ---
            var s3 = Begin("Build partition plan");
            var plan = PartitionPlanner.Build(disk.Number, disk.SizeBytes);
            result.Plan = plan;
            foreach (var w in plan.Warnings) result.Warnings.Add(w);
            if (!plan.IsValid) return Fail(s3, string.Join(" ", plan.Warnings));
            End(s3, DeploymentStageStatus.Ok,
                $"SYSTEM 100 MB FAT32 (ESP) · Windows {plan.Partitions.Last().SizeText} NTFS · MSR reserved by GPT");

            // --- Pre-flight stops here (non-destructive) ---
            if (!execute)
            {
                result.Outcome = DeploymentOutcome.Preflighted;
                result.Summary = $"Pre-flight passed. Ready to deploy {iv.EditionName} to {disk.DisplayName}. "
                               + "Nothing has been written — review the layout, then confirm to execute.";
                _log.Info("Deploy", result.Summary);
                return result;
            }

            // --- Execute: authorization gate ---
            var sg = Begin("Authorize");
            if (!Platform.IsElevated())
                return Fail(sg, "Administrator rights are required to partition a disk. Restart LES as Administrator.");
            var required = RequiredConfirmationToken(disk);
            if (!string.Equals(config.ConfirmationToken?.Trim(), required, StringComparison.Ordinal))
                return Fail(sg, $"Confirmation token mismatch — expected \"{required}\". Aborted; nothing was written.");
            End(sg, DeploymentStageStatus.Ok, "Authorized by the user.");

            // --- Final re-verification, immediately before the erase (fail closed) ---
            // Fresh enumeration + elevated raw probe: the disk must still be the confirmed device, be
            // readable, and not carry a phone firmware layout. Nothing has been written yet.
            var sv = Begin("Re-verify target");
            var fresh = await EnumerateDisksAsync(ct).ConfigureAwait(false);
            var current = fresh.FirstOrDefault(d => d.Number == disk.Number);
            var probe = await ProbeAsync(disk.Number, ct).ConfigureAwait(false);
            if (!DiskSafetyClassifier.VerifyWipeTarget(disk, current, probe, out var verifyReason))
                return Fail(sv, verifyReason);
            End(sv, DeploymentStageStatus.Ok, verifyReason + " This is the point of no return — the disk will be erased.");

            // --- Stage 4: partition (DESTRUCTIVE) ---
            var s4 = Begin("Partition disk");
            var dp = await RunDiskPartAsync(plan.DiskPartScript, ct).ConfigureAwait(false);
            var dpEvidence = Tail(dp.StandardOutput, dp.StandardError);
            if (!dp.Success)
                return Fail(s4, "diskpart failed to create the partitions.", dp.ExitCode, dpEvidence);
            // Assign letters deterministically by partition type (ESP→S:, Windows→W:) — diskpart's
            // inline assign does not reliably letter an EFI System Partition.
            var mount = await AssignLettersAsync(disk.Number, ct).ConfigureAwait(false);
            End(s4, DeploymentStageStatus.Ok, "GPT layout created; " + mount.Detail, dp.ExitCode, dpEvidence);

            // --- Stage 5: VALIDATE partitions before proceeding ---
            var s5 = Begin("Validate partitions");
            var pv = await ValidatePartitionsAsync(disk.Number, ct).ConfigureAwait(false);
            if (!pv.Ok) return Fail(s5, pv.Detail, evidence: pv.Evidence);
            result.PartitionsValidated = true;
            End(s5, DeploymentStageStatus.Ok, pv.Detail, evidence: pv.Evidence);

            // --- Stage 6: apply ARM64 image (DESTRUCTIVE) — reports live % from DISM ---
            var s6 = Begin("Apply Windows image");
            s6.Percent = 0;
            progress?.Report(s6);
            int lastPct = -1;
            var ap = await ApplyImageAsync(config, pct =>
            {
                if (pct == lastPct) return;        // only push on a real change — don't flood the UI thread
                lastPct = pct;
                s6.Percent = pct;
                s6.Detail = $"Applying ARM64 image to W:\\ … {pct}%";
                progress?.Report(s6);
            }, ct).ConfigureAwait(false);
            s6.Percent = null;
            if (!ap.Success)
                return Fail(s6, "DISM failed to apply the image.", ap.ExitCode, Tail(ap.StandardOutput, ap.StandardError));
            End(s6, DeploymentStageStatus.Ok, "ARM64 image applied to the Windows partition (W:).", ap.ExitCode);

            // --- Stage 7: boot configuration (the fixed stage) ---
            var s7 = Begin("Write boot configuration");
            var boot = await ConfigureBootAsync(ct).ConfigureAwait(false);
            // Non-zero bcdboot is recorded but not yet fatal — the ESP validation below is authoritative.
            if (boot.Result != BootConfigResult.Ok)
                _log.Warn("Deploy", $"bcdboot: {BootConfigAnalyzer.Explain(boot.Result)} (exit {boot.ExitCode}).");

            // --- Stage 8: VALIDATE boot files — success is defined here, not by bcdboot's exit code ---
            var espFiles = await ListEspFilesAsync(ct).ConfigureAwait(false);
            var (espOk, missing) = BootConfigAnalyzer.ValidateEsp(espFiles);
            if (!espOk)
            {
                var detail = BootConfigAnalyzer.Explain(
                    boot.Result == BootConfigResult.Ok ? BootConfigResult.MissingBootFiles : boot.Result);
                return Fail(s7, detail, boot.ExitCode,
                    "Missing on ESP: " + string.Join("; ", missing)
                    + (string.IsNullOrWhiteSpace(boot.Output) ? "" : "\nbcdboot: " + Tail(boot.Output, "")));
            }
            result.BootFilesValidated = true;
            End(s7, DeploymentStageStatus.Ok, "BCD store and boot manager verified on the ESP.", boot.ExitCode);

            // --- Final verdict: only success when BOTH gates passed ---
            result.Outcome = DeploymentOutcome.Succeeded;
            result.Summary = $"Deployment verified: partitions created, ARM64 image applied, and boot files present on the ESP. "
                           + $"Target {disk.DisplayName}.";
            _log.Info("Deploy", result.Summary);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Outcome = DeploymentOutcome.Aborted;
            result.Summary = "Deployment cancelled.";
            return result;
        }
        catch (Exception ex)
        {
            result.Outcome = DeploymentOutcome.Failed;
            result.Summary = "Deployment error: " + ex.Message;
            _log.Error("Deploy", result.Summary);
            return result;
        }
    }

    // ----------------------------------------------------------------------------------
    // Destructive stage implementations (only reached in Execute mode, after the gates)
    // ----------------------------------------------------------------------------------

    private async Task<ProcessResult> RunDiskPartAsync(string script, CancellationToken ct)
    {
        var scriptPath = Path.Combine(Path.GetTempPath(), $"les-diskpart-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(scriptPath, script, ct).ConfigureAwait(false);
        try
        {
            _log.Info("Deploy", "Running diskpart to create the GPT layout…");
            return await _proc.RunAsync("diskpart.exe", new[] { "/s", scriptPath },
                timeout: TimeSpan.FromMinutes(5), cancellationToken: ct).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(scriptPath); } catch { /* best-effort */ }
        }
    }

    private sealed record GateResult(bool Ok, string Detail, string? Evidence);
    private sealed record MountResult(string Detail);

    // GPT partition type GUIDs.
    private const string EspGuid = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";   // EFI System Partition
    private const string BasicGuid = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}"; // Basic data (Windows)

    /// <summary>
    /// Mounts the just-created partitions to fixed letters by GPT type (ESP→S:, Windows→W:). diskpart's
    /// inline <c>assign</c> does not reliably letter an EFI System Partition, so this is done afterward
    /// via Add-PartitionAccessPath, which mounts an ESP correctly.
    /// </summary>
    private async Task<MountResult> AssignLettersAsync(int diskNumber, CancellationToken ct)
    {
        var script =
            "$d=" + diskNumber + "; " +
            "$esp = Get-Partition -DiskNumber $d -ErrorAction SilentlyContinue | Where-Object { $_.GptType -eq '" + EspGuid + "' } | Select-Object -First 1; " +
            "if ($esp) { try { Add-PartitionAccessPath -DiskNumber $d -PartitionNumber $esp.PartitionNumber -AccessPath 'S:\\' -ErrorAction Stop } catch {} } " +
            "$win = Get-Partition -DiskNumber $d -ErrorAction SilentlyContinue | Where-Object { $_.GptType -eq '" + BasicGuid + "' } | Sort-Object Size -Descending | Select-Object -First 1; " +
            "if ($win) { try { Add-PartitionAccessPath -DiskNumber $d -PartitionNumber $win.PartitionNumber -AccessPath 'W:\\' -ErrorAction Stop } catch {} }";
        try
        {
            await _ps.RunRawAsync(script, timeout: TimeSpan.FromMinutes(1), ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("Deploy", "Letter assignment issue: " + ex.Message);
        }
        return new MountResult("mounted ESP→S:, Windows→W:");
    }

    /// <summary>
    /// Re-reads the disk and confirms the required partitions exist (by GPT type) AND that the ESP and
    /// Windows partitions are mounted as S:/W: with the right filesystems — both are needed for the
    /// image-apply and boot-config stages that follow.
    /// </summary>
    private async Task<GateResult> ValidatePartitionsAsync(int diskNumber, CancellationToken ct)
    {
        var parts = await QueryPartitionsAsync(diskNumber, ct).ConfigureAwait(false);
        bool espPart = parts.Any(p => string.Equals(p.GptType, EspGuid, StringComparison.OrdinalIgnoreCase));
        bool winPart = parts.Any(p => string.Equals(p.GptType, BasicGuid, StringComparison.OrdinalIgnoreCase));
        bool sysMounted = await VolumeExistsAsync("S", "FAT32", ct).ConfigureAwait(false);
        bool winMounted = await VolumeExistsAsync("W", "NTFS", ct).ConfigureAwait(false);

        var layout = PartSummary(parts);
        if (espPart && winPart && sysMounted && winMounted)
            return new GateResult(true, "SYSTEM (S:, FAT32, ESP) and Windows (W:, NTFS) confirmed.", layout);

        var missing = new List<string>();
        if (!espPart) missing.Add("EFI System partition");
        if (!winPart) missing.Add("Windows data partition");
        if (espPart && !sysMounted) missing.Add("ESP not mounted as S: (FAT32)");
        if (winPart && !winMounted) missing.Add("Windows not mounted as W: (NTFS)");
        return new GateResult(false,
            "Required partition(s)/mount(s) were not created — aborting before applying the image.",
            "Missing: " + string.Join("; ", missing) + ". Layout: " + layout);
    }

    private static string PartSummary(List<PartDto> parts) =>
        parts.Count == 0 ? "(no partitions)" :
        string.Join(", ", parts.Select(p =>
            $"#{p.PartitionNumber} {TypeName(p.GptType)} {Math.Round(p.Size / (1024d * 1024), 0):N0}MB"
            + (string.IsNullOrEmpty(p.DriveLetter) ? "" : $" {p.DriveLetter}:")));

    private static string TypeName(string? gpt) =>
        string.Equals(gpt, EspGuid, StringComparison.OrdinalIgnoreCase) ? "ESP" :
        string.Equals(gpt, BasicGuid, StringComparison.OrdinalIgnoreCase) ? "Windows" :
        "MSR/other";

    private async Task<List<PartDto>> QueryPartitionsAsync(int diskNumber, CancellationToken ct)
    {
        try
        {
            return await _ps.QueryListAsync<PartDto>(
                $"Get-Partition -DiskNumber {diskNumber} -ErrorAction SilentlyContinue | Select-Object PartitionNumber," +
                "@{n='DriveLetter';e={[string]$_.DriveLetter}},@{n='GptType';e={[string]$_.GptType}},Size",
                depth: 2, timeout: TimeSpan.FromSeconds(30), ct: ct).ConfigureAwait(false);
        }
        catch { return new List<PartDto>(); }
    }

    private async Task<bool> VolumeExistsAsync(string letter, string fs, CancellationToken ct)
    {
        try
        {
            var vols = await _ps.QueryListAsync<VolumeDto>(
                $"Get-Volume -DriveLetter {letter} -ErrorAction SilentlyContinue | Select-Object DriveLetter,FileSystem",
                depth: 2, timeout: TimeSpan.FromSeconds(30), ct: ct).ConfigureAwait(false);
            return vols.Any(v => string.Equals(v.FileSystem, fs, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    private sealed class VolumeDto { public string? DriveLetter { get; set; } public string? FileSystem { get; set; } }
    private sealed class PartDto { public int PartitionNumber { get; set; } public string? DriveLetter { get; set; } public string? GptType { get; set; } public long Size { get; set; } }

    private Task<ProcessResult> ApplyImageAsync(DeploymentConfig config, Action<int>? onPercent, CancellationToken ct)
    {
        _log.Info("Deploy", $"Applying image index {config.ImageIndex} to W:\\ …");
        var args = new List<string>
        {
            "/Apply-Image",
            $"/ImageFile:{config.ImagePath}",
            $"/Index:{config.ImageIndex}",
            "/ApplyDir:W:\\"
        };
        if (config.Compact) args.Add("/Compact");
        return _proc.RunWithProgressAsync("dism.exe", args, segment =>
        {
            if (ParsePercent(segment) is int pct) onPercent?.Invoke(pct);
        }, timeout: TimeSpan.FromMinutes(60), cancellationToken: ct);
    }

    // DISM, bcdboot and the driver tools all print a redrawing "NN.N%" progress token. Pull the last
    // percentage out of a freshly-read output segment; returns null when the segment has no percentage.
    private static readonly Regex PercentRx = new(@"(\d{1,3}(?:[.,]\d+)?)\s*%", RegexOptions.Compiled);

    /// <summary>Extracts the latest completion percentage (0–100) from a tool-output segment, if any.</summary>
    public static int? ParsePercent(string segment)
    {
        if (string.IsNullOrEmpty(segment)) return null;
        var matches = PercentRx.Matches(segment);
        if (matches.Count == 0) return null;
        var raw = matches[^1].Groups[1].Value.Replace(',', '.');
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? (int)Math.Clamp(Math.Round(v, MidpointRounding.AwayFromZero), 0, 100)
            : null;
    }

    private sealed record BootResult(BootConfigResult Result, int ExitCode, string Output);

    /// <summary>
    /// Writes the UEFI boot configuration to the ESP. Primary path is bcdboot from the applied image.
    /// If bcdboot fails with 193 (architecture mismatch), it attempts to stage the ARM64 boot manager
    /// directly from the applied image and re-run bcdboot. The ESP validation in the pipeline is the
    /// final arbiter of success.
    /// </summary>
    private async Task<BootResult> ConfigureBootAsync(CancellationToken ct)
    {
        _log.Info("Deploy", "Writing boot configuration (bcdboot)…");
        var first = await _proc.RunAsync("bcdboot.exe",
            new[] { "W:\\Windows", "/s", "S:", "/f", "UEFI" },
            timeout: TimeSpan.FromMinutes(5), cancellationToken: ct).ConfigureAwait(false);

        var r = BootConfigAnalyzer.InterpretExitCode(first.ExitCode);
        if (r == BootConfigResult.Ok)
            return new BootResult(r, first.ExitCode, first.StandardOutput);

        // 193 / other: attempt an ARM64-matched boot-file staging from the applied image, then retry.
        _log.Warn("Deploy", $"bcdboot exit {first.ExitCode}; attempting ARM64 boot-file staging fallback…");
        var fallbackLog = new StringBuilder(first.StandardOutput);
        try
        {
            var stage = await _ps.RunRawAsync(
                "New-Item -ItemType Directory -Force 'S:\\EFI\\Boot' | Out-Null; " +
                "if (Test-Path 'W:\\Windows\\Boot\\EFI\\bootmgfw.efi') { " +
                "Copy-Item 'W:\\Windows\\Boot\\EFI\\bootmgfw.efi' 'S:\\EFI\\Boot\\bootaa64.efi' -Force }",
                timeout: TimeSpan.FromMinutes(2), ct: ct).ConfigureAwait(false);
            fallbackLog.AppendLine(stage.StandardOutput);

            var retry = await _proc.RunAsync("bcdboot.exe",
                new[] { "W:\\Windows", "/s", "S:", "/f", "UEFI" },
                timeout: TimeSpan.FromMinutes(5), cancellationToken: ct).ConfigureAwait(false);
            fallbackLog.AppendLine(retry.StandardOutput);
            var r2 = BootConfigAnalyzer.InterpretExitCode(retry.ExitCode);
            return new BootResult(r2, retry.ExitCode, fallbackLog.ToString());
        }
        catch (Exception ex)
        {
            fallbackLog.AppendLine("Fallback staging error: " + ex.Message);
            return new BootResult(r, first.ExitCode, fallbackLog.ToString());
        }
    }

    /// <summary>Lists files on the ESP (S:) relative to its root, for boot-file validation.</summary>
    private async Task<List<string>> ListEspFilesAsync(CancellationToken ct)
    {
        try
        {
            var files = await _ps.QueryListAsync<string>(
                "Get-ChildItem -Path 'S:\\' -Recurse -File -Force -ErrorAction SilentlyContinue | " +
                "ForEach-Object { $_.FullName.Substring(3) }",
                depth: 1, timeout: TimeSpan.FromMinutes(1), ct: ct).ConfigureAwait(false);
            return files;
        }
        catch { return new List<string>(); }
    }

    private static string Tail(string stdout, string stderr, int max = 600)
    {
        var text = (stdout + "\n" + stderr).Trim();
        return text.Length <= max ? text : "…" + text[^max..];
    }
}
