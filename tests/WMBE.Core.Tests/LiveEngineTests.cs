using Wmbe.Core.Engines;
using Wmbe.Core.Infrastructure;
using Wmbe.Core.Logging;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>
/// Integration checks that exercise the real engines against the live Windows host (no elevation
/// required for these queries). They prove the DISM/PowerShell/WMI plumbing works end to end.
/// </summary>
[Trait("Category", "Integration")]
public class LiveEngineTests
{
    private static (PowerShellRunner ps, ProcessRunner pr, IActivityLog log) Build()
    {
        var log = new ActivityLog();
        var pr = new ProcessRunner(log);
        return (new PowerShellRunner(pr, log), pr, log);
    }

    [Fact]
    public async Task EnvironmentProbe_captures_host()
    {
        var (ps, _, log) = Build();
        var env = await new EnvironmentProbe(ps, log).CaptureAsync();
        Assert.False(string.IsNullOrWhiteSpace(env.OsCaption));
        Assert.True(env.TotalRamGb > 0);
        Assert.NotEmpty(env.Disks);
        Assert.Contains(env.Tools, t => t.Name == "DISM" && t.Found);
    }

    [Fact]
    public async Task ServiceEngine_lists_services_and_preserves_core()
    {
        var (ps, _, log) = Build();
        var services = await new ServiceEngine(ps, log).GetServicesAsync();
        Assert.True(services.Count > 10);
        Assert.Contains(services, s => string.Equals(s.Name, "RpcSs", System.StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ProcessEngine_takes_snapshot()
    {
        var (ps, _, log) = Build();
        var snap = await new ProcessEngine(ps, log).SnapshotAsync(200);
        Assert.True(snap.Count > 10);
        Assert.Contains(snap, p => p.WorkingSetBytes > 0);
    }

    [Fact]
    public async Task PowerShellRunner_redirects_temp_to_the_given_directory()
    {
        // This is the mechanism that keeps DISM's large temporary files off the system drive: when a
        // tempDir is supplied, the child PowerShell's %TEMP%/%TMP% point there.
        var (ps, _, _) = Build();
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wmbe-temp-" + System.Guid.NewGuid().ToString("N"));
        try
        {
            var res = await ps.RunRawAsync("Write-Output $env:TEMP; Write-Output $env:TMP", tempDir: dir);
            Assert.True(res.Success);
            Assert.Contains(dir, res.StandardOutput);
            Assert.True(System.IO.Directory.Exists(dir)); // the runner created it
        }
        finally { try { System.IO.Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task ComponentEngine_analysis_is_failure_isolated()
    {
        // DISM -Online queries require elevation. AnalyzeAsync must stay resilient either way:
        // it returns a list (populated when elevated, empty when a sub-query is denied) and never throws.
        var (ps, _, log) = Build();
        var list = await new ComponentEngine(ps, log).AnalyzeAsync(AnalysisTarget.LiveSystem);
        Assert.NotNull(list);
        if (Platform.IsElevated())
            Assert.NotEmpty(list); // elevated: real inventory expected
    }
}
