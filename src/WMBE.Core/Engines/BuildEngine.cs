using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Module H — ARM64 Image Builder pipeline. Orchestrates: validate → working copy → (mount →
/// analyze → apply profile → integrate drivers → configure → validate → commit → export).
///
/// Safety model:
///  • The original source image is never written to — a working copy is always made first.
///  • Non-destructive steps (validate, free-space check, working copy, checkpoints) run for real.
///  • Servicing steps that mount and modify an image require <see cref="BuildPlan.AllowServicing"/>,
///    elevation and (in the UI) explicit confirmation. Without them the build completes as
///    <see cref="BuildStatus.CompletedAnalysisOnly"/> and records what it WOULD have done — it
///    never fabricates results.
/// </summary>
public sealed class BuildEngine
{
    private readonly ImageEngine _image;
    private readonly ComponentEngine _components;
    private readonly DriverEngine _drivers;
    private readonly RegistryEngine _registry;
    private readonly StorageEngine _storage;
    private readonly IActivityLog _log;
    private int _buildCounter;

    public BuildEngine(ImageEngine image, ComponentEngine components, DriverEngine drivers, RegistryEngine registry, StorageEngine storage, IActivityLog log)
    {
        _image = image;
        _components = components;
        _drivers = drivers;
        _registry = registry;
        _storage = storage;
        _log = log;
    }

    public async Task<BuildRecord> RunAsync(BuildPlan plan, IProgress<BuildStep>? progress = null, CancellationToken ct = default)
    {
        var record = new BuildRecord
        {
            BuildNumber = System.Threading.Interlocked.Increment(ref _buildCounter),
            Profile = plan.Profile,
            DeviceProfileId = plan.DeviceProfileId,
            IntegratedDrivers = new List<string>(plan.DriversToIntegrate),
            Status = BuildStatus.Running,
        };
        record.Steps.AddRange(new[]
        {
            Step("Validate source image"),
            Step("Check workspace free space"),
            Step("Create working copy (original preserved)"),
            Step("Checkpoint: pre-servicing"),
            Step("Mount working image"),
            Step("Analyze components (offline)"),
            Step("Apply optimization profile"),
            Step("Integrate ARM64 drivers"),
            Step("Apply mobile configuration"),
            Step("Validate resulting image"),
            Step("Commit changes"),
            Step("Export final image / build history"),
        });

        // Paths are computed up front so the finally block can clean up a mount after any failure.
        // Everything (working copy, mount, DISM scratch/temp) lives under the user-selected workspace
        // layout — never the install directory and never the system drive by default.
        var layout = new WorkspaceLayout(plan.WorkspaceRoot);
        var buildId = $"build-{record.BuildNumber:D4}";
        var workingImage = Path.Combine(layout.Builds, buildId, Path.GetFileName(plan.SourceImagePath));
        var mountDir = Path.Combine(layout.Mounts, buildId);
        var scratchDir = Path.Combine(layout.Scratch, buildId);
        var mounted = false;

        try
        {
            // 1. Validate source
            var edition = await RunStep(record, 0, progress, async () =>
            {
                if (!File.Exists(plan.SourceImagePath))
                    throw new FileNotFoundException("Source image not found.", plan.SourceImagePath);
                var det = await _image.GetEditionDetailAsync(plan.SourceImagePath, plan.EditionIndex, ct).ConfigureAwait(false)
                          ?? throw new InvalidOperationException($"Edition index {plan.EditionIndex} not found in source.");
                record.WindowsVersion = det.Version ?? "";
                record.Architecture = det.Architecture;
                if (det.Architecture != TargetArchitecture.Arm64)
                    _log.Warn("Build", $"Selected edition is {det.Architecture}, not ARM64 — proceeding, but the Lumia target needs ARM64.");
                return $"{det.Name} ({det.Architecture}, {det.Version})";
            }).ConfigureAwait(false);

            // 2. Free-space check (enforced against the SELECTED workspace drive, not assumed).
            await RunStep(record, 1, progress, () =>
            {
                layout.EnsureAll();
                var src = new FileInfo(plan.SourceImagePath).Length;
                var required = _storage.EstimateRequiredGb(ImageOperation.FullBuild, src);
                var a = _storage.Assess(plan.WorkspaceRoot, required, plan.MinimumFreeSpaceGB);
                if (!a.CanProceed)
                    throw new IOException(
                        $"{a.Message} Choose a workspace on a drive with more space (Dashboard → Manage Workspace, or the Workspace page).");
                return Task.FromResult(a.Message);
            }).ConfigureAwait(false);

            // 3. Working copy — never touch the original
            await RunStep(record, 2, progress, async () =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(workingImage)!);
                _log.Info("Build", $"Copying source → working copy: {workingImage}");
                await CopyFileAsync(plan.SourceImagePath, workingImage, ct).ConfigureAwait(false);
                record.WorkingImagePath = workingImage;
                return $"Working copy at {workingImage}";
            }).ConfigureAwait(false);

            // 4. Checkpoint
            await RunStep(record, 3, progress, () =>
            {
                var cp = workingImage + ".checkpoint.json";
                File.WriteAllText(cp, $"{{\"build\":{record.BuildNumber},\"source\":\"{plan.SourceImagePath.Replace("\\", "\\\\")}\",\"created\":\"{DateTimeOffset.Now:o}\"}}");
                return Task.FromResult($"Checkpoint written: {Path.GetFileName(cp)}");
            }).ConfigureAwait(false);

            // 5-12: offline servicing — gated on AllowServicing + elevation. When the gate is closed
            // every servicing step is SKIPPED (never faked); the build completes as analysis-only.
            var canService = plan.AllowServicing && Platform.IsElevated();
            var gateReason = !plan.AllowServicing
                ? "AllowServicing is off (confirm destructive servicing to enable)."
                : "Not elevated — servicing requires administrator.";

            if (!canService)
                _log.Warn("Build", $"Servicing steps will be skipped: {gateReason}");

            // 5. Mount the WORKING image (never the original) read/write.
            await RunStep(record, 4, progress, async () =>
            {
                if (!canService) { record.Steps[4].Status = BuildStepStatus.Skipped; return $"SKIPPED — {gateReason}"; }
                EnsureWorkspaceOnline(plan.WorkspaceRoot, "before mounting");
                await _image.MountImageAsync(workingImage, plan.EditionIndex, mountDir, readOnly: false, ct, scratchDir).ConfigureAwait(false);
                mounted = true;
                return $"Mounted index {plan.EditionIndex} → {mountDir}";
            }).ConfigureAwait(false);

            // 6. Offline component inventory (informational; drives nothing automatically).
            await RunStep(record, 5, progress, async () =>
            {
                if (!canService) { record.Steps[5].Status = BuildStepStatus.Skipped; return $"SKIPPED — {gateReason}"; }
                var comps = await _components.AnalyzeAsync(AnalysisTarget.Offline(mountDir), ct).ConfigureAwait(false);
                return $"{comps.Count} component(s) inventoried from the offline image.";
            }).ConfigureAwait(false);

            // 7. Apply ONLY the approved optimizations carried in the plan (user opted in per item).
            await RunStep(record, 6, progress, async () =>
            {
                if (!canService) { record.Steps[6].Status = BuildStepStatus.Skipped; return $"SKIPPED — {gateReason}"; }
                int applied = 0, deferred = 0, failed = 0;
                foreach (var rec in plan.Optimizations)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        // Per-item resilience: a single item that isn't present in THIS image (removals are
                        // generated from the live system) must not abort the whole build — log and continue.
                        var did = await _components.ApplyRecommendationAsync(mountDir, rec, ct, scratchDir).ConfigureAwait(false);
                        if (did) { applied++; record.AppliedOptimizations.Add($"{rec.Category}: {rec.TargetName}"); }
                        else deferred++; // service start-type items are applied via the registry step
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failed++;
                        _log.Warn("Build", $"Optimization skipped ({rec.Category} '{rec.TargetName}'): {ex.Message}");
                    }
                }
                return plan.Optimizations.Count == 0
                    ? "No optimizations approved."
                    : $"Applied {applied} component change(s); {deferred} deferred to registry; {failed} not applicable to this image.";
            }).ConfigureAwait(false);

            // 8. Integrate ARM64 / Lumia WOA drivers (working copy only).
            await RunStep(record, 7, progress, async () =>
            {
                if (!canService) { record.Steps[7].Status = BuildStepStatus.Skipped; return $"SKIPPED — {gateReason}"; }
                if (plan.DriversToIntegrate.Count == 0) return "No drivers specified.";
                foreach (var d in plan.DriversToIntegrate)
                {
                    ct.ThrowIfCancellationRequested();
                    await _drivers.AddDriverAsync(mountDir, d, recurse: true, forceUnsigned: true, ct, scratchDir).ConfigureAwait(false);
                }
                return $"Integrated {plan.DriversToIntegrate.Count} driver path(s).";
            }).ConfigureAwait(false);

            // 9. Apply approved registry configuration into the offline hives.
            await RunStep(record, 8, progress, async () =>
            {
                if (!canService) { record.Steps[8].Status = BuildStepStatus.Skipped; return $"SKIPPED — {gateReason}"; }
                if (plan.RegistryChanges.Count == 0) return "No registry changes specified.";
                var n = await _registry.ApplyOfflineChangesAsync(mountDir, plan.RegistryChanges, ct).ConfigureAwait(false);
                record.AppliedOptimizations.Add($"Registry: {n} change(s)");
                return $"Applied {n} registry change(s) to the offline hives.";
            }).ConfigureAwait(false);

            // 10. Validate the serviced image structure (honest, lightweight — full validation needs hardware).
            await RunStep(record, 9, progress, () =>
            {
                if (!canService) { record.Steps[9].Status = BuildStepStatus.Skipped; return Task.FromResult($"SKIPPED — {gateReason}"); }
                var sys32 = Path.Combine(mountDir, "Windows", "System32");
                if (!Directory.Exists(sys32))
                    throw new InvalidOperationException(@"Validation failed: mounted image has no \Windows\System32.");
                record.ValidationResults = @"Offline structure validated (\Windows\System32 present). Boot validation requires target hardware.";
                return Task.FromResult("Image structure validated.");
            }).ConfigureAwait(false);

            // 11. Commit — dismount with -Save. After this the working image carries the changes.
            await RunStep(record, 10, progress, async () =>
            {
                if (!canService) { record.Steps[10].Status = BuildStepStatus.Skipped; return $"SKIPPED — {gateReason}"; }
                // Never commit to a drive that vanished mid-build (external-drive protection).
                EnsureWorkspaceOnline(plan.WorkspaceRoot, "before committing changes");
                await _image.DismountImageAsync(mountDir, commit: true, ct, scratchDir).ConfigureAwait(false);
                mounted = false;
                return "Changes committed (Dismount-WindowsImage -Save).";
            }).ConfigureAwait(false);

            // 12. Export final image (optional) + finalize build record.
            await RunStep(record, 11, progress, async () =>
            {
                if (canService && !string.IsNullOrWhiteSpace(plan.ExportImagePath))
                {
                    await _image.ExportImageAsync(workingImage, plan.EditionIndex, plan.ExportImagePath!, plan.ExportCompression, ct, scratchDir).ConfigureAwait(false);
                    record.WorkingImagePath = plan.ExportImagePath;
                    return $"Exported final image → {plan.ExportImagePath}";
                }
                if (!canService)
                {
                    record.AppliedOptimizations.Add($"Profile planned: {plan.Profile}");
                    record.ValidationResults = "Analysis-only build; no image modifications were made.";
                    return "Build recorded (analysis-only).";
                }
                return "Committed working image retained (no separate export requested).";
            }).ConfigureAwait(false);

            record.Status = canService ? BuildStatus.Completed : BuildStatus.CompletedAnalysisOnly;
            _log.Info("Build", $"Build #{record.BuildNumber} finished: {record.Status}.");
        }
        catch (OperationCanceledException)
        {
            record.Status = BuildStatus.Cancelled;
            _log.Warn("Build", $"Build #{record.BuildNumber} cancelled. Working copy preserved for inspection.");
        }
        catch (Exception ex)
        {
            record.Status = BuildStatus.Failed;
            _log.Error("Build", $"Build #{record.BuildNumber} failed: {ex.Message}");
        }
        finally
        {
            // Never leave an image mounted after an incomplete build; discard so nothing half-serviced
            // is committed. The working copy and the untouched original both remain.
            if (mounted)
            {
                try
                {
                    _log.Warn("Build", "Discarding mount after incomplete build (working copy preserved; original untouched).");
                    await _image.DismountImageAsync(mountDir, commit: false, CancellationToken.None, scratchDir).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Error("Build", $"Mount cleanup failed — run 'Dismount-WindowsImage -Path \"{mountDir}\" -Discard' manually: {ex.Message}");
                }
            }
        }

        return record;
    }

    private static BuildStep Step(string name) => new() { Name = name };

    /// <summary>
    /// Active-operation protection: throws with recovery guidance if the workspace drive is no longer
    /// available (e.g. an external drive was unplugged). Called before mounting and before committing
    /// so a half-serviced image is never saved.
    /// </summary>
    private static void EnsureWorkspaceOnline(string workspaceRoot, string phase)
    {
        string? root = null;
        try { root = Path.GetPathRoot(Path.GetFullPath(workspaceRoot)); }
        catch { return; } // unusual path shapes: let the operation itself surface the real error
        if (string.IsNullOrEmpty(root)) return;
        if (!new DriveInfo(root).IsReady)
            throw new IOException(
                $"Workspace drive {root} is not available ({phase}). If this is an external drive it may have been disconnected. " +
                "Reconnect it and restart the build. No incomplete changes were committed; if a mount remains, discard it with " +
                "'Dismount-WindowsImage -Discard'.");
    }

    private async Task<string> RunStep(BuildRecord record, int index, IProgress<BuildStep>? progress, Func<Task<string>> body)
    {
        var step = record.Steps[index];
        step.Status = BuildStepStatus.Running;
        step.StartedAt = DateTimeOffset.Now;
        progress?.Report(step);
        try
        {
            var detail = await body().ConfigureAwait(false);
            step.Detail = detail;
            if (step.Status != BuildStepStatus.Skipped)
                step.Status = BuildStepStatus.Succeeded;
            step.FinishedAt = DateTimeOffset.Now;
            progress?.Report(step);
            return detail;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            step.Status = BuildStepStatus.Failed;
            step.Detail = ex.Message;
            step.FinishedAt = DateTimeOffset.Now;
            progress?.Report(step);
            throw;
        }
    }

    private static async Task CopyFileAsync(string src, string dst, CancellationToken ct)
    {
        const int bufferSize = 1024 * 1024;
        await using var source = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, useAsync: true);
        await using var dest = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);
        await source.CopyToAsync(dest, bufferSize, ct).ConfigureAwait(false);
    }
}
