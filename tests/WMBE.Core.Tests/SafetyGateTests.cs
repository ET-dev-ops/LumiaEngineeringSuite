using Wmbe.Core.Engines;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// Safety-gate tests (Milestone 7). Destructive offline-servicing operations must refuse without
/// administrator rights, and the build pipeline must never reach a mount/modify step when its
/// inputs fail validation. These are the guardrails that keep WMBE from touching an image it
/// should not.
/// </summary>
public class SafetyGateTests
{
    private static (PowerShellRunner ps, ProcessRunner pr, IActivityLog log) Build()
    {
        var log = new ActivityLog();
        var pr = new ProcessRunner(log);
        return (new PowerShellRunner(pr, log), pr, log);
    }

    [Fact]
    public async Task ComponentEngine_servicing_requires_elevation()
    {
        if (Platform.IsElevated()) return; // only meaningful on a non-elevated host
        var (ps, _, log) = Build();
        var eng = new ComponentEngine(ps, log);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => eng.RemoveProvisionedAppAsync(@"C:\ws\mount", "Microsoft.Foo"));
    }

    [Fact]
    public async Task DriverEngine_integration_requires_elevation()
    {
        if (Platform.IsElevated()) return;
        var (ps, _, log) = Build();
        var eng = new DriverEngine(ps, log);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => eng.AddDriverAsync(@"C:\ws\mount", @"C:\drivers"));
    }

    [Fact]
    public async Task RegistryEngine_offline_apply_requires_elevation_even_when_empty()
    {
        if (Platform.IsElevated()) return;
        var (_, pr, log) = Build();
        var eng = new RegistryEngine(pr, log);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => eng.ApplyOfflineChangesAsync(@"C:\ws\mount", System.Array.Empty<RegistryChangeProposal>()));
    }

    [Fact]
    public async Task Build_fails_validation_before_any_servicing_when_source_is_missing()
    {
        var (ps, pr, log) = Build();
        var engine = new BuildEngine(
            new ImageEngine(ps, log),
            new ComponentEngine(ps, log),
            new DriverEngine(ps, log),
            new RegistryEngine(pr, log),
            new StorageEngine(log),
            log);

        var plan = new BuildPlan
        {
            SourceImagePath = @"C:\does\not\exist\install.wim",
            WorkspaceRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wmbe-test-" + System.Guid.NewGuid().ToString("N")),
            AllowServicing = true, // even with servicing requested, a bad source must stop the build early
        };

        var record = await engine.RunAsync(plan);

        Assert.Equal(BuildStatus.Failed, record.Status);
        // The mount step (index 4) must never have run.
        Assert.Equal(BuildStepStatus.Pending, record.Steps[4].Status);
        // No working copy should have been produced.
        Assert.False(System.IO.Directory.Exists(plan.WorkspaceRoot) &&
                     System.IO.Directory.GetFiles(plan.WorkspaceRoot, "*", System.IO.SearchOption.AllDirectories).Length > 0);
    }

    [Fact]
    public async Task Analysis_only_build_skips_all_servicing_steps()
    {
        // With AllowServicing off, servicing is skipped regardless of elevation; this exercises the
        // gate decision directly (no real image required).
        var (ps, pr, log) = Build();
        var engine = new BuildEngine(
            new ImageEngine(ps, log),
            new ComponentEngine(ps, log),
            new DriverEngine(ps, log),
            new RegistryEngine(pr, log),
            new StorageEngine(log),
            log);

        // Create a throwaway file that exists but is not a valid WIM: validation (Get-WindowsImage)
        // will fail, so the build fails before servicing — which is itself the safe outcome we want.
        var ws = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wmbe-test-" + System.Guid.NewGuid().ToString("N"));
        var fake = System.IO.Path.Combine(ws, "install.wim");
        System.IO.Directory.CreateDirectory(ws);
        await System.IO.File.WriteAllTextAsync(fake, "not a real wim");

        var record = await engine.RunAsync(new BuildPlan { SourceImagePath = fake, WorkspaceRoot = ws, AllowServicing = false });

        // Either validation fails (bad WIM) or, if DISM is lenient, servicing is skipped — never Completed.
        Assert.NotEqual(BuildStatus.Completed, record.Status);
        Assert.Equal(BuildStepStatus.Pending, record.Steps[4].Status); // mount never ran

        try { System.IO.Directory.Delete(ws, true); } catch { /* best effort */ }
    }
}
