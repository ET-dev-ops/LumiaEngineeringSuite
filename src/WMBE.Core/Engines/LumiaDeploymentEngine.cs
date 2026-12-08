using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Deploys Windows on ARM into a Lumia 950 / 950 XL's internal storage <em>in place</em>, the way WOA
/// Deployer does: the phone (bootloader unlocked with WPinternals, in mass-storage mode) keeps every
/// firmware, configuration and device-unique partition; only Windows 10 Mobile's MainOS and Data (and
/// partitions from an earlier WOA/LES run) are removed, and SYSTEM + MSR + Windows are created in the
/// freed tail. The phone's own EFIESP boot store is then pointed at BootShim → WOA UEFI.
///
/// Safety model (on top of <see cref="DeploymentEngine"/>'s):
///  • The target must be a phone's internal storage whose GPT is a Lumia firmware layout. The disk is
///    never cleaned, initialised or converted; partitions are removed one by one, each matched by unique
///    GUID, offset and size, and only from <see cref="LumiaInPlacePlanner"/>'s reviewed removal set.
///  • Pre-flight reads and plans only. Execute needs administrator rights, the typed token
///    <c>DEPLOY TO LUMIA DISK n</c>, and a GPT fingerprint identical to the one the user reviewed.
///  • Both copies of the GPT and the EFIESP boot store are backed up before anything is written, and
///    the partition table is re-read and checked after repartitioning before the image is applied.
/// </summary>
public sealed class LumiaDeploymentEngine
{
    private readonly ProcessRunner _proc;
    private readonly PowerShellRunner _ps;
    private readonly DeploymentEngine _deploy;
    private readonly WindowsBootWriter _boot;
    private readonly IActivityLog _log;

    public LumiaDeploymentEngine(ProcessRunner proc, PowerShellRunner ps, DeploymentEngine deploy, WindowsBootWriter boot, IActivityLog log)
    {
        _proc = proc;
        _ps = ps;
        _deploy = deploy;
        _boot = boot;
        _log = log;
    }

    public static string RequiredConfirmationToken(int diskNumber) => $"DEPLOY TO LUMIA DISK {diskNumber}";

    public static string BackupRoot => Path.Combine(AppPaths.LocalAppData, "Backups");

    public async Task<DeploymentRunResult> RunAsync(LumiaDeployConfig config,
        IProgress<DeploymentStageResult>? progress = null, CancellationToken ct = default)
    {
        var result = new DeploymentRunResult();
        bool execute = config.Mode == DeploymentMode.Execute;
        bool mobileRemoved = false, imageApplied = false;
        var mounts = new List<(Guid Partition, char Letter)>();
        int diskNumber = config.TargetDiskNumber;

        DeploymentStageResult Begin(string name)
        {
            var s = new DeploymentStageResult { Name = name, Status = DeploymentStageStatus.Running };
            result.Stages.Add(s);
            progress?.Report(s);
            return s;
        }
        void End(DeploymentStageResult s, DeploymentStageStatus status, string detail, int? exit = null, string? evidence = null)
        {
            s.Status = status; s.Detail = detail; s.ExitCode = exit; s.Evidence = evidence; s.Percent = null;
            progress?.Report(s);
        }
        DeploymentRunResult Fail(DeploymentStageResult s, string detail, int? exit = null, string? evidence = null)
        {
            if (imageApplied)
                detail += " Windows 10 Mobile has been removed and the Windows image is already on the phone; its firmware "
                        + "partitions were not touched. Fix the problem, then press \"Continue deployment\" to finish without "
                        + "repartitioning or re-applying the image.";
            else if (mobileRemoved)
                detail += " Windows 10 Mobile has already been removed from the phone. Its firmware partitions were not "
                        + "touched, so you can fix the problem and run the deployment again, or reflash Windows 10 Mobile "
                        + "with Windows Device Recovery Tool / thor2.";
            End(s, DeploymentStageStatus.Failed, detail, exit, evidence);
            result.Outcome = DeploymentOutcome.Failed;
            result.Summary = $"{s.Name} failed: {detail}";
            _log.Error("LumiaDeploy", result.Summary);
            return result;
        }

        try
        {
            // --- 1. Image ---
            var s1 = Begin("Validate image");
            var iv = await _deploy.ValidateImageAsync(config.ImagePath, config.ImageIndex, ct).ConfigureAwait(false);
            if (!iv.Ok) return Fail(s1, iv.Message);
            config.ImageIndex = iv.Index;
            End(s1, DeploymentStageStatus.Ok, iv.Message);

            // --- 2. The phone ---
            var s2 = Begin("Identify the phone");
            var disks = await _deploy.EnumerateDisksAsync(ct).ConfigureAwait(false);
            var disk = disks.FirstOrDefault(d => d.Number == diskNumber);
            if (disk is null) return Fail(s2, $"No disk with number {diskNumber} is connected. Put the phone in mass-storage mode.");
            if (disk.Safety == DiskSafety.Blocked) return Fail(s2, disk.SafetyReason);
            if (disk.Safety != DiskSafety.PhoneInternalStorage)
                return Fail(s2, $"{disk.DisplayName} is not a phone's internal storage. Use the standard deployment for "
                              + "SD cards and USB drives.");
            if (!Platform.IsElevated())
                return Fail(s2, "Reading the phone's partition table needs administrator rights. Restart LES as Administrator.");
            var probe = await Task.Run(() => PhysicalDiskReader.Probe(diskNumber), ct).ConfigureAwait(false);
            if (!probe.Readable || !probe.Layout.IsValid)
                return Fail(s2, "Could not read the phone's partition table: " + (probe.Error ?? probe.Layout.Error ?? "unknown error"));
            End(s2, DeploymentStageStatus.Ok, $"{disk.DisplayName} — Lumia storage, {probe.Layout.Partitions.Count} partitions.");

            // --- 3. WOA files ---
            var s3 = Begin("Check WOA files");
            var model = LumiaModelCatalog.ById(config.Model);
            var pkg = LumiaWoaPackageValidator.Validate(config.PackageFolder, model);
            result.LumiaPackage = pkg;
            foreach (var w in pkg.Warnings) result.Warnings.Add(w);
            if (!pkg.Ok) return Fail(s3, pkg.Summary + " Missing: " + string.Join("; ", pkg.Missing));
            if (config.InstallDeveloperMenu && pkg.DeveloperMenuFolder is null)
                result.Warnings.Add("The Developer Menu will not be installed (not found in the WOA files).");
            End(s3, DeploymentStageStatus.Ok, pkg.Summary);

            // --- 4. Plan ---
            var s4 = Begin("Plan in-place layout");
            var plan = LumiaInPlacePlanner.Build(probe.Layout, disk.SizeBytes, config.SpaceAllocation);
            result.LumiaPlan = plan;
            foreach (var w in plan.Warnings) result.Warnings.Add(w);
            if (!plan.IsValid) return Fail(s4, plan.Summary);
            End(s4, DeploymentStageStatus.Ok, plan.Summary);

            if (!execute)
            {
                result.Outcome = DeploymentOutcome.Preflighted;
                result.Summary = $"Pre-flight passed. Ready to put {iv.EditionName} on the {model!.FriendlyName} "
                               + $"(disk {diskNumber}). Windows 10 Mobile and everything in its Data partition will be erased; "
                               + "the firmware partitions stay as they are. Nothing has been written.";
                _log.Info("LumiaDeploy", result.Summary);
                return result;
            }

            // --- 5. Authorize ---
            var sa = Begin("Authorize");
            var required = RequiredConfirmationToken(diskNumber);
            if (!string.Equals(config.ConfirmationToken?.Trim(), required, StringComparison.Ordinal))
                return Fail(sa, $"Confirmation token mismatch — expected \"{required}\". Nothing was written.");
            if (string.IsNullOrEmpty(config.ReviewedLayoutFingerprint))
                return Fail(sa, "Run pre-flight first so the partition plan can be reviewed. Nothing was written.");
            End(sa, DeploymentStageStatus.Ok, "Authorized by the user.");

            // --- 6. Re-verify, immediately before the first write ---
            var sv = Begin("Re-verify the phone");
            var fresh = (await _deploy.EnumerateDisksAsync(ct).ConfigureAwait(false)).FirstOrDefault(d => d.Number == diskNumber);
            var probe2 = await Task.Run(() => PhysicalDiskReader.Probe(diskNumber), ct).ConfigureAwait(false);
            if (fresh is null || fresh.SizeBytes != disk.SizeBytes || fresh.FriendlyName != disk.FriendlyName)
                return Fail(sv, "The phone disappeared or a different disk now has this number. Nothing was written.");
            if (!probe2.Readable || !probe2.Layout.IsValid)
                return Fail(sv, "The phone's partition table can no longer be read. Nothing was written.");
            var fp = LumiaInPlacePlanner.Fingerprint(probe2.Layout);
            if (fp != plan.LayoutFingerprint || fp != config.ReviewedLayoutFingerprint)
                return Fail(sv, "The phone's partition table changed since the pre-flight you reviewed. Run pre-flight again. "
                              + "Nothing was written.");
            End(sv, DeploymentStageStatus.Ok, "Same phone, same partition table as reviewed.");

            // --- 7. Back up ---
            var sb = Begin("Back up partition table");
            var backup = await Task.Run(() => BackupGpt(diskNumber, disk.SizeBytes, plan, probe2.Layout), ct).ConfigureAwait(false);
            if (backup.Error is not null) return Fail(sb, backup.Error + " Nothing was written.");
            result.BackupFolder = backup.Folder;
            End(sb, DeploymentStageStatus.Ok, "Primary and backup GPT saved to " + backup.Folder);

            // --- 8. Remove the Windows 10 Mobile partitions (DESTRUCTIVE) ---
            var sr = Begin("Remove Windows 10 Mobile partitions");
            var removeLog = new StringBuilder();
            foreach (var part in plan.Remove.OrderByDescending(p => p.FirstLba))
            {
                var r = await _ps.RunRawAsync(LumiaPartitionScripts.Remove(diskNumber, plan.DiskGuid, part, plan.SectorSize),
                    timeout: TimeSpan.FromMinutes(2), ct: ct).ConfigureAwait(false);
                removeLog.AppendLine($"{part.Name}: exit {r.ExitCode} {Tail(r.StandardOutput, r.StandardError, 200)}");
                if (!r.Success)
                    return Fail(sr, $"Could not remove '{part.Name}': {Explain(r)}", r.ExitCode, removeLog.ToString());
                mobileRemoved = true;
            }
            End(sr, DeploymentStageStatus.Ok, plan.Remove.Count == 0 ? "Nothing to remove."
                : "Removed " + string.Join(", ", plan.Remove.Select(p => p.Name)) + ".", evidence: removeLog.ToString());

            // --- 9. Create SYSTEM / MSR / Windows ---
            var sc = Begin("Create Windows partitions");
            var letters = LumiaPartitionScripts.PickLetters(UsedDriveLetters(), 3);
            char espLetter = letters[0], winLetter = letters[1], efiEspLetter = letters[2];
            var created = new Dictionary<string, Guid>();
            var createLog = new StringBuilder();
            foreach (var np in plan.Create)
            {
                char? letter = np.Name == "SYSTEM" ? espLetter : np.Name == "Windows" ? winLetter : null;
                var r = await _ps.RunRawAsync(LumiaPartitionScripts.Create(diskNumber, plan.DiskGuid, np, letter),
                    timeout: TimeSpan.FromMinutes(10), ct: ct).ConfigureAwait(false);
                createLog.AppendLine($"{np.Name}: exit {r.ExitCode} {Tail(r.StandardOutput, r.StandardError, 200)}");
                if (!r.Success || !LumiaPartitionScripts.TryParseCreated(r.StandardOutput, out _, out var guid))
                    return Fail(sc, $"Could not create the {np.Name} partition: {Explain(r)}", r.ExitCode, createLog.ToString());
                created[np.Name] = guid;
                if (letter is char l) mounts.Add((guid, l));
            }
            End(sc, DeploymentStageStatus.Ok, $"SYSTEM ({espLetter}:), MSR and Windows ({winLetter}:) created.",
                evidence: createLog.ToString());

            // --- 10. Verify the partition table ---
            var sp = Begin("Verify partition table");
            var after = await Task.Run(() => PhysicalDiskReader.Probe(diskNumber), ct).ConfigureAwait(false);
            if (!LumiaInPlacePlanner.VerifyAfterRepartition(plan, after.Layout, out var problems))
                return Fail(sp, "The partition table is not as planned: " + string.Join(" ", problems));
            if (!Directory.Exists($@"{espLetter}:\") || !Directory.Exists($@"{winLetter}:\"))
                return Fail(sp, $"The new partitions are not mounted at {espLetter}: and {winLetter}:.");
            result.PartitionsValidated = true;
            End(sp, DeploymentStageStatus.Ok, $"All {plan.Preserve.Count} firmware partitions unchanged; new partitions in place.");

            // --- 11. Apply the image ---
            var si = Begin("Apply Windows image");
            si.Percent = 0;
            progress?.Report(si);
            int lastPct = -1;
            var dismArgs = new List<string> { "/Apply-Image", $"/ImageFile:{config.ImagePath}", $"/Index:{config.ImageIndex}", $@"/ApplyDir:{winLetter}:\" };
            if (config.Compact) dismArgs.Add("/Compact");
            var ap = await _proc.RunWithProgressAsync("dism.exe", dismArgs, seg =>
            {
                if (DeploymentEngine.ParsePercent(seg) is not int pct || pct == lastPct) return;
                lastPct = pct;
                si.Percent = pct;
                si.Detail = $@"Applying the image to {winLetter}:\ … {pct}%";
                progress?.Report(si);
            }, timeout: TimeSpan.FromHours(2), cancellationToken: ct).ConfigureAwait(false);
            if (!ap.Success) return Fail(si, "DISM failed to apply the image.", ap.ExitCode, Tail(ap.StandardOutput, ap.StandardError));
            End(si, DeploymentStageStatus.Ok, "Windows image applied.", ap.ExitCode);

            // --- 12. Windows boot files on SYSTEM ---
            var sw = Begin("Make Windows bootable");
            var boot = await _boot.WriteAsync($"{winLetter}:", $"{espLetter}:", ct).ConfigureAwait(false);
            if (!boot.Ok)
                return Fail(sw, "The Windows boot files could not be written: " + string.Join("; ", boot.Missing), boot.BcdbootExitCode, boot.Log);
            var winStore = $@"{espLetter}:\EFI\Microsoft\Boot\BCD";
            var opts = await _boot.RunStepsAsync(LumiaBootCommands.WoaLoaderOptions(winStore), ct).ConfigureAwait(false);
            if (!opts.Ok) return Fail(sw, $"Could not set \"{opts.FailedStep}\" in the Windows boot store.", evidence: opts.Log);
            result.BootFilesValidated = true;
            End(sw, DeploymentStageStatus.Ok, (boot.UsedManualStore
                ? $"bcdboot failed (exit {boot.BcdbootExitCode}); boot store written by hand and verified."
                : "bcdboot wrote the boot files; verified.") + " Test signing enabled for the WOA drivers.",
                boot.BcdbootExitCode, boot.Log + opts.Log);

            imageApplied = true;

            // --- 13. Drivers ---
            var sd = Begin("Install drivers");
            var drv = await InstallDriversAsync(pkg, winLetter, backup.Folder!, sd, progress, ct).ConfigureAwait(false);
            if (!drv.Ok) return Fail(sd, drv.Detail, drv.ExitCode, drv.Evidence);
            End(sd, DeploymentStageStatus.Ok, drv.Detail, drv.ExitCode, drv.Evidence);

            // --- 14. Phone boot chain on EFIESP ---
            var se = Begin("Configure the phone's boot menu");
            var efi = await ConfigureEfiEspAsync(diskNumber, plan.DiskGuid, plan.EfiEsp!.UniqueGuid, efiEspLetter, pkg,
                config.InstallDeveloperMenu, backup.Folder!, mounts, ct).ConfigureAwait(false);
            if (!efi.Ok) return Fail(se, efi.Detail, efi.ExitCode, efi.Evidence);
            End(se, DeploymentStageStatus.Ok, efi.Detail, evidence: efi.Evidence);

            // --- 15. Tidy up ---
            var sf = Begin("Finish");
            if (created.TryGetValue("Windows", out var winGuid))
                await _ps.RunRawAsync(LumiaPartitionScripts.NoDefaultDriveLetter(diskNumber, winGuid), timeout: TimeSpan.FromMinutes(1), ct: ct)
                    .ConfigureAwait(false);
            await UnmountAllAsync(diskNumber, mounts).ConfigureAwait(false);
            End(sf, DeploymentStageStatus.Ok, "Temporary drive letters removed.");

            result.Outcome = DeploymentOutcome.Succeeded;
            result.Summary = $"Windows deployed to the {model!.FriendlyName}. Firmware partitions verified unchanged, image applied, "
                           + $"{pkg.DriverFolders.Count} driver packages added, boot chain set (Lumia boot manager → BootShim → UEFI → Windows). "
                           + "Leave mass-storage mode and restart the phone; the first boot takes several minutes. Backups: " + backup.Folder;
            _log.Info("LumiaDeploy", result.Summary);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Outcome = DeploymentOutcome.Aborted;
            result.Summary = "Deployment cancelled." + (mobileRemoved ? " Windows 10 Mobile had already been removed." : "");
            await UnmountAllAsync(diskNumber, mounts).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            result.Outcome = DeploymentOutcome.Failed;
            result.Summary = "Deployment error: " + ex.Message + (mobileRemoved ? " Windows 10 Mobile had already been removed." : "");
            _log.Error("LumiaDeploy", result.Summary);
            await UnmountAllAsync(diskNumber, mounts).ConfigureAwait(false);
            return result;
        }
    }

    public static string RequiredContinueToken(int diskNumber) => $"CONTINUE ON LUMIA DISK {diskNumber}";

    /// <summary>
    /// Finishes a Lumia deployment that stopped after repartitioning (for example at "Install drivers"),
    /// without touching the partition table or re-applying the image: recognise the prepared layout
    /// (<see cref="LumiaInPlacePlanner.AssessResume"/>), check the Windows image is on the phone, write the
    /// Windows boot files only if SYSTEM lacks them, add the drivers, point the phone's boot menu at
    /// BootShim and remove the temporary drive letters. Every step is safe to repeat.
    /// </summary>
    public async Task<DeploymentRunResult> ContinueAsync(LumiaDeployConfig config,
        IProgress<DeploymentStageResult>? progress = null, CancellationToken ct = default)
    {
        var result = new DeploymentRunResult();
        var mounts = new List<(Guid Partition, char Letter)>();
        int diskNumber = config.TargetDiskNumber;
        bool wrote = false;

        DeploymentStageResult Begin(string name)
        {
            var s = new DeploymentStageResult { Name = name, Status = DeploymentStageStatus.Running };
            result.Stages.Add(s);
            progress?.Report(s);
            return s;
        }
        void End(DeploymentStageResult s, DeploymentStageStatus status, string detail, int? exit = null, string? evidence = null)
        {
            s.Status = status; s.Detail = detail; s.ExitCode = exit; s.Evidence = evidence; s.Percent = null;
            progress?.Report(s);
        }
        DeploymentRunResult Fail(DeploymentStageResult s, string detail, int? exit = null, string? evidence = null)
        {
            detail += wrote
                ? " The partition table was not changed. Fix the problem and press \"Continue deployment\" again; the steps "
                  + "that already finished are safe to repeat."
                : " Nothing was written.";
            End(s, DeploymentStageStatus.Failed, detail, exit, evidence);
            result.Outcome = DeploymentOutcome.Failed;
            result.Summary = $"{s.Name} failed: {detail}";
            _log.Error("LumiaDeploy", result.Summary);
            return result;
        }

        try
        {
            // --- 1. Authorize ---
            var sa = Begin("Authorize");
            var required = RequiredContinueToken(diskNumber);
            if (!string.Equals(config.ConfirmationToken?.Trim(), required, StringComparison.Ordinal))
                return Fail(sa, $"Confirmation token mismatch — expected \"{required}\".");
            End(sa, DeploymentStageStatus.Ok, "Authorized by the user.");

            // --- 2. The phone ---
            var s2 = Begin("Identify the phone");
            var disk = (await _deploy.EnumerateDisksAsync(ct).ConfigureAwait(false)).FirstOrDefault(d => d.Number == diskNumber);
            if (disk is null) return Fail(s2, $"No disk with number {diskNumber} is connected. Put the phone in mass-storage mode.");
            if (disk.Safety != DiskSafety.PhoneInternalStorage)
                return Fail(s2, $"{disk.DisplayName} is not a phone's internal storage.");
            if (!Platform.IsElevated())
                return Fail(s2, "Finishing the deployment needs administrator rights. Restart LES as Administrator.");
            var probe = await Task.Run(() => PhysicalDiskReader.Probe(diskNumber), ct).ConfigureAwait(false);
            if (!probe.Readable || !probe.Layout.IsValid)
                return Fail(s2, "Could not read the phone's partition table: " + (probe.Error ?? probe.Layout.Error ?? "unknown error"));
            End(s2, DeploymentStageStatus.Ok, $"{disk.DisplayName} — Lumia storage, {probe.Layout.Partitions.Count} partitions.");

            // --- 3. WOA files ---
            var s3 = Begin("Check WOA files");
            var model = LumiaModelCatalog.ById(config.Model);
            var pkg = LumiaWoaPackageValidator.Validate(config.PackageFolder, model);
            result.LumiaPackage = pkg;
            foreach (var w in pkg.Warnings) result.Warnings.Add(w);
            if (!pkg.Ok) return Fail(s3, pkg.Summary + " Missing: " + string.Join("; ", pkg.Missing));
            End(s3, DeploymentStageStatus.Ok, pkg.Summary);

            // --- 4. Recognise the interrupted deployment ---
            var s4 = Begin("Recognise the prepared phone");
            var state = LumiaInPlacePlanner.AssessResume(probe.Layout, disk.SizeBytes);
            if (!state.IsValid) return Fail(s4, state.Summary);
            End(s4, DeploymentStageStatus.Ok, state.Summary);

            // --- 5. Mount SYSTEM and Windows, check the image is there ---
            var s5 = Begin("Mount SYSTEM and Windows");
            var letters = LumiaPartitionScripts.PickLetters(UsedDriveLetters(), 3);
            var espM = await MountAsync(diskNumber, state.DiskGuid, state.System!.UniqueGuid, letters[0], ct).ConfigureAwait(false);
            if (!espM.Ok) return Fail(s5, "Could not mount SYSTEM: " + espM.Error, espM.ExitCode);
            mounts.Add((state.System.UniqueGuid, espM.Letter));
            var winM = await MountAsync(diskNumber, state.DiskGuid, state.Windows!.UniqueGuid, letters[1], ct).ConfigureAwait(false);
            if (!winM.Ok) return Fail(s5, "Could not mount Windows: " + winM.Error, winM.ExitCode);
            mounts.Add((state.Windows.UniqueGuid, winM.Letter));
            char espLetter = espM.Letter, winLetter = winM.Letter;
            var kernel = $@"{winLetter}:\Windows\System32\ntoskrnl.exe";
            if (!File.Exists(kernel) || !File.Exists($@"{winLetter}:\Windows\Boot\EFI\bootmgfw.efi"))
                return Fail(s5, $"The Windows image is not on the phone ({kernel} is missing). Use Deploy to apply it.");
            End(s5, DeploymentStageStatus.Ok, $"SYSTEM at {espLetter}:, Windows at {winLetter}: — the Windows image is present.");

            // --- 6. Back up ---
            var sb = Begin("Back up partition table");
            var bplan = new LumiaDeployPlan { SectorSize = state.SectorSize, DiskGuid = state.DiskGuid, LayoutFingerprint = state.LayoutFingerprint };
            var backup = await Task.Run(() => BackupGpt(diskNumber, disk.SizeBytes, bplan, probe.Layout), ct).ConfigureAwait(false);
            if (backup.Error is not null) return Fail(sb, backup.Error);
            result.BackupFolder = backup.Folder;
            End(sb, DeploymentStageStatus.Ok, "Primary and backup GPT saved to " + backup.Folder);

            // --- 7. Windows boot files on SYSTEM (only if missing) ---
            var sw = Begin("Make Windows bootable");
            var (espOk, espMissing) = WindowsBootWriter.Validate($"{espLetter}:");
            string bootDetail, bootLog = "";
            int? bootExit = null;
            wrote = true;
            if (espOk) bootDetail = "SYSTEM already has the Windows boot files.";
            else
            {
                var boot = await _boot.WriteAsync($"{winLetter}:", $"{espLetter}:", ct).ConfigureAwait(false);
                if (!boot.Ok)
                    return Fail(sw, "The Windows boot files could not be written: " + string.Join("; ", boot.Missing), boot.BcdbootExitCode, boot.Log);
                bootExit = boot.BcdbootExitCode;
                bootLog = boot.Log;
                bootDetail = (boot.UsedManualStore
                    ? $"bcdboot failed (exit {boot.BcdbootExitCode}); boot store written by hand and verified."
                    : "bcdboot wrote the boot files; verified.") + " (Was missing: " + string.Join(", ", espMissing) + ".)";
            }
            var opts = await _boot.RunStepsAsync(LumiaBootCommands.WoaLoaderOptions($@"{espLetter}:\EFI\Microsoft\Boot\BCD"), ct).ConfigureAwait(false);
            if (!opts.Ok) return Fail(sw, $"Could not set \"{opts.FailedStep}\" in the Windows boot store.", evidence: opts.Log);
            result.BootFilesValidated = true;
            End(sw, DeploymentStageStatus.Ok, bootDetail + " Test signing enabled for the WOA drivers.", bootExit, bootLog + opts.Log);

            // --- 8. Drivers ---
            var sd = Begin("Install drivers");
            var drv = await InstallDriversAsync(pkg, winLetter, backup.Folder!, sd, progress, ct).ConfigureAwait(false);
            if (!drv.Ok) return Fail(sd, drv.Detail, drv.ExitCode, drv.Evidence);
            End(sd, DeploymentStageStatus.Ok, drv.Detail, drv.ExitCode, drv.Evidence);

            // --- 9. Phone boot chain on EFIESP ---
            var se = Begin("Configure the phone's boot menu");
            var efi = await ConfigureEfiEspAsync(diskNumber, state.DiskGuid, state.EfiEsp!.UniqueGuid, letters[2], pkg,
                config.InstallDeveloperMenu, backup.Folder!, mounts, ct).ConfigureAwait(false);
            if (!efi.Ok) return Fail(se, efi.Detail, efi.ExitCode, efi.Evidence);
            End(se, DeploymentStageStatus.Ok, efi.Detail, evidence: efi.Evidence);

            // --- 10. Tidy up ---
            var sf = Begin("Finish");
            await _ps.RunRawAsync(LumiaPartitionScripts.NoDefaultDriveLetter(diskNumber, state.Windows.UniqueGuid), timeout: TimeSpan.FromMinutes(1), ct: ct)
                .ConfigureAwait(false);
            await UnmountAllAsync(diskNumber, mounts).ConfigureAwait(false);
            End(sf, DeploymentStageStatus.Ok, "Drive letters for SYSTEM and Windows removed.");

            result.PartitionsValidated = true;
            result.Outcome = DeploymentOutcome.Succeeded;
            result.Summary = $"Deployment finished on the {model!.FriendlyName}: {pkg.DriverFolders.Count} driver packages added and verified, "
                           + "boot chain set (Lumia boot manager → BootShim → UEFI → Windows). The partition table was not changed. "
                           + "Leave mass-storage mode and restart the phone; the first boot takes several minutes. Backups: " + backup.Folder;
            _log.Info("LumiaDeploy", result.Summary);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Outcome = DeploymentOutcome.Aborted;
            result.Summary = "Continue cancelled. The partition table was not changed; you can press Continue deployment again.";
            await UnmountAllAsync(diskNumber, mounts).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            result.Outcome = DeploymentOutcome.Failed;
            result.Summary = "Continue error: " + ex.Message;
            _log.Error("LumiaDeploy", result.Summary);
            await UnmountAllAsync(diskNumber, mounts).ConfigureAwait(false);
            return result;
        }
    }

    private sealed record StageOutcome(bool Ok, string Detail, int? ExitCode = null, string? Evidence = null);

    private sealed record MountOutcome(bool Ok, char Letter, bool Added, string Error, int? ExitCode);

    private async Task<MountOutcome> MountAsync(int diskNumber, Guid diskGuid, Guid partition, char preferred, CancellationToken ct)
    {
        var m = await _ps.RunRawAsync(LumiaPartitionScripts.Mount(diskNumber, diskGuid, partition, preferred),
            timeout: TimeSpan.FromMinutes(1), ct: ct).ConfigureAwait(false);
        if (!m.Success || !LumiaPartitionScripts.TryParseMounted(m.StandardOutput, out var letter, out var existing))
            return new MountOutcome(false, '\0', false, Explain(m), m.ExitCode);
        if (!Directory.Exists($@"{letter}:\"))
            return new MountOutcome(false, letter, !existing, $"{letter}: is not accessible.", m.ExitCode);
        return new MountOutcome(true, letter, !existing, "", m.ExitCode);
    }

    /// <summary>
    /// Adds every WOA driver package with the first DISM that works (<see cref="LumiaDriverTools.DismCandidates"/>)
    /// and proves each one on the device by finding its INFs in the image's driver store.
    /// </summary>
    private async Task<StageOutcome> InstallDriversAsync(LumiaWoaPackage pkg, char winLetter, string logFolder,
        DeploymentStageResult stage, IProgress<DeploymentStageResult>? progress, CancellationToken ct)
    {
        var log = new StringBuilder();
        var candidates = LumiaDriverTools.DismCandidates(pkg.Folder, RuntimeInformation.OSArchitecture, File.Exists);
        log.AppendLine("DISM to try: " + string.Join(" | ", candidates));
        var dismLog = Path.Combine(logFolder, "dism-drivers.log");
        var store = LumiaDriverTools.DriverStorePath(winLetter);
        string? dism = null;
        int total = pkg.DriverFolders.Count;
        for (int i = 0; i < total; i++)
        {
            var folder = pkg.DriverFolders[i];
            var name = Path.GetFileName(folder);
            stage.Percent = i * 100 / Math.Max(1, total);
            stage.Detail = $"Adding {name} ({i + 1}/{total})…";
            progress?.Report(stage);

            ProcessResult? last = null;
            foreach (var exe in dism is null ? candidates : new List<string> { dism })
            {
                var cwd = Path.IsPathRooted(exe) ? Path.GetDirectoryName(exe) : null;
                var r = await _proc.RunAsync(exe, LumiaDriverTools.AddDriverArguments(winLetter, folder, dismLog), cwd,
                    TimeSpan.FromMinutes(30), ct).ConfigureAwait(false);
                log.AppendLine($"{name}: {exe} → exit {r.ExitCode}");
                last = r;
                if (r.Success) { dism = exe; break; }
                log.AppendLine("    " + Tail(r.StandardOutput, r.StandardError, 400).Replace("\n", "\n    "));
            }
            if (last is null || !last.Success)
            {
                var reasons = LumiaDriverTools.DismLogErrors(ReadShared(dismLog));
                var hint = LumiaDriverTools.ExplainDismFailure(reasons);
                return new StageOutcome(false, $"DISM could not add the driver package {name}."
                    + (reasons.Count > 0 ? " DISM log: " + reasons[^1] : "") + (hint is null ? "" : " " + hint)
                    + $" Full DISM log: {dismLog}.",
                    last?.ExitCode, log + string.Join(Environment.NewLine, reasons));
            }

            // Exit code 0 is not proof: every INF must now be in the phone's driver store.
            var infs = Directory.EnumerateFiles(folder, "*.inf", SearchOption.AllDirectories).ToList();
            var repo = Directory.Exists(store)
                ? Directory.EnumerateDirectories(store).Select(d => Path.GetFileName(d)!).ToList()
                : new List<string>();
            var missing = LumiaDriverTools.MissingFromDriverStore(infs, repo);
            if (missing.Count > 0)
                return new StageOutcome(false, $"DISM reported success for {name}, but {missing.Count} of its {infs.Count} drivers are "
                    + $"not in the phone's driver store ({string.Join(", ", missing.Take(5))}).", last.ExitCode, log.ToString());
            log.AppendLine($"    {infs.Count} driver(s) verified in {store}");
        }
        var which = dism is null || dism == LumiaDriverTools.SystemDism ? "Windows' DISM" : "WOA Deployer's DISM";
        return new StageOutcome(true, $"{total} driver packages added with {which}; every driver verified in the phone's driver store.",
            0, log.ToString());
    }

    /// <summary>Copies UEFI.elf, BootShim (and optionally the Developer Menu) to EFIESP and points the phone's boot menu at BootShim.</summary>
    private async Task<StageOutcome> ConfigureEfiEspAsync(int diskNumber, Guid diskGuid, Guid efiEspGuid, char preferredLetter,
        LumiaWoaPackage pkg, bool installDeveloperMenu, string backupFolder, List<(Guid Partition, char Letter)> mounts, CancellationToken ct)
    {
        var m = await MountAsync(diskNumber, diskGuid, efiEspGuid, preferredLetter, ct).ConfigureAwait(false);
        if (!m.Ok) return new StageOutcome(false, "Could not mount EFIESP: " + m.Error, m.ExitCode);
        if (m.Added) mounts.Add((efiEspGuid, m.Letter));

        var espRoot = $@"{m.Letter}:\";
        var efiEspStore = Path.Combine(espRoot, "EFI", "Microsoft", "Boot", "BCD");
        if (!File.Exists(efiEspStore))
            return new StageOutcome(false, $"EFIESP ({espRoot}) has no boot store at EFI\\Microsoft\\Boot\\BCD — this is not the phone's boot partition.");
        bool devMenu = installDeveloperMenu && pkg.DeveloperMenuFolder is not null;
        try
        {
            File.Copy(efiEspStore, Path.Combine(backupFolder, "EFIESP-BCD"), overwrite: true);
            CopyVerified(pkg.UefiElfPath!, Path.Combine(espRoot, "UEFI.elf"));
            CopyVerified(pkg.BootShimPath!, Path.Combine(espRoot, "EFI", "boot", "BootShim.efi"));
            if (devMenu) WindowsBootWriter.CopyTree(pkg.DeveloperMenuFolder!, Path.Combine(espRoot, "Windows", "System32", "BOOT"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new StageOutcome(false, "Copying the UEFI files to EFIESP failed: " + ex.Message);
        }
        var bcd = await _boot.RunStepsAsync(LumiaBootCommands.EfiEspCommands(efiEspStore, $"{m.Letter}:", devMenu), ct).ConfigureAwait(false);
        if (!bcd.Ok)
            return new StageOutcome(false, $"Could not update the phone's boot store at \"{bcd.FailedStep}\". The original is saved in "
                                         + backupFolder + @"\EFIESP-BCD.", Evidence: bcd.Log);
        var check = await _proc.RunAsync("bcdedit.exe", new[] { "/store", efiEspStore, "/enum", LumiaBootCommands.BootShimEntry },
            timeout: TimeSpan.FromSeconds(30), cancellationToken: ct).ConfigureAwait(false);
        if (!check.Success || !check.StandardOutput.Contains("BootShim.efi", StringComparison.OrdinalIgnoreCase))
            return new StageOutcome(false, "The phone's boot store does not point at BootShim.efi after the update.", check.ExitCode, bcd.Log);
        return new StageOutcome(true, "UEFI.elf and BootShim.efi on EFIESP; boot menu points at BootShim"
            + (devMenu ? ", Developer Menu added." : "."), Evidence: bcd.Log);
    }

    private static string? ReadShared(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task UnmountAllAsync(int diskNumber, List<(Guid Partition, char Letter)> mounts)
    {
        foreach (var (guid, letter) in mounts)
        {
            try
            {
                await _ps.RunRawAsync(LumiaPartitionScripts.Unmount(diskNumber, guid, letter), timeout: TimeSpan.FromMinutes(1))
                    .ConfigureAwait(false);
            }
            catch (Exception ex) { _log.Warn("LumiaDeploy", $"Could not remove drive letter {letter}: {ex.Message}"); }
        }
        mounts.Clear();
    }

    private sealed record BackupResult(string? Folder, string? Error);

    /// <summary>Saves LBA 0–33 (protective MBR + primary GPT) and the last 33 sectors (backup GPT), with hashes.</summary>
    private static BackupResult BackupGpt(int diskNumber, long diskBytes, LumiaDeployPlan plan, GptLayout layout)
    {
        int sector = plan.SectorSize;
        var primary = PhysicalDiskReader.ReadRange(diskNumber, 0, 34 * sector, sector);
        long backupOffset = (diskBytes / sector - 33) * sector;
        var secondary = PhysicalDiskReader.ReadRange(diskNumber, backupOffset, 33 * sector, sector);
        if (primary is null || secondary is null) return new BackupResult(null, "Could not read the partition table for the backup.");

        var folder = Path.Combine(BackupRoot, $"Lumia-disk{diskNumber}-{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "gpt-primary-lba0-33.bin"), primary);
        File.WriteAllBytes(Path.Combine(folder, $"gpt-backup-offset{backupOffset}.bin"), secondary);
        var txt = new StringBuilder()
            .AppendLine($"Disk {diskNumber}, {diskBytes} bytes, sector {sector}, disk GUID {plan.DiskGuid:B}")
            .AppendLine($"Layout fingerprint {plan.LayoutFingerprint}")
            .AppendLine($"gpt-primary sha256 {Convert.ToHexString(SHA256.HashData(primary))}")
            .AppendLine($"gpt-backup  sha256 {Convert.ToHexString(SHA256.HashData(secondary))}")
            .AppendLine();
        foreach (var p in layout.Partitions.OrderBy(p => p.FirstLba))
            txt.AppendLine($"{p.Name,-24} {p.FirstLba,12} {p.LastLba,12} type {p.TypeGuid:B} id {p.UniqueGuid:B} attr 0x{p.Attributes:X16}");
        File.WriteAllText(Path.Combine(folder, "layout.txt"), txt.ToString());
        return new BackupResult(folder, null);
    }

    private static void CopyVerified(string source, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(source, target, overwrite: true);
        using var a = File.OpenRead(source);
        using var b = File.OpenRead(target);
        if (!SHA256.HashData(a).AsSpan().SequenceEqual(SHA256.HashData(b)))
            throw new IOException($"{target} does not match {source} after copying.");
    }

    private static IEnumerable<char> UsedDriveLetters()
    {
        foreach (var d in DriveInfo.GetDrives())
            if (d.Name.Length > 0) yield return char.ToUpperInvariant(d.Name[0]);
    }

    private static string Explain(ProcessResult r) => r.ExitCode switch
    {
        LumiaPartitionScripts.ExitDiskChanged => "the disk's GPT GUID no longer matches the reviewed phone, so nothing was changed.",
        LumiaPartitionScripts.ExitNotFound => "the partition was not found.",
        LumiaPartitionScripts.ExitMismatch => "the partition's position or size differs from the plan, so it was left alone.",
        _ => r.TimedOut ? "timed out." : Tail(r.StandardOutput, r.StandardError, 300)
    };

    private static string Tail(string stdout, string stderr, int max = 600)
    {
        var text = (stdout + "\n" + stderr).Trim();
        return text.Length <= max ? text : "…" + text[^max..];
    }
}
