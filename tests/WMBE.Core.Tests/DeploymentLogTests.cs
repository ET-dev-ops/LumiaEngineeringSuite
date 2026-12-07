using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Xunit;

namespace Wmbe.Core.Tests;

/// <summary>Tests for the WOA deployment-log analyzer (Diagnostics module), modelled on real logs.</summary>
public class DeploymentLogTests
{
    private const string BcdbootFailLog = @"
2026-11-28 10:42:30.070 +02:00 [Information] # Starting deployment...
2026-11-28 10:42:56.462 +02:00 [Verbose] Creating partitions
2026-11-28 10:42:58.810 +02:00 [Debug] GPT changes committed successfully
2026-11-28 10:42:59.913 +02:00 [Information] Formatting partitions
2026-11-28 10:43:32.698 +02:00 [Information] Applying Windows Image
2026-11-28 10:43:35.039 +02:00 [Debug] Running process: { Command: ""Core\Tools\X86\DISM\DISM.exe"", Arguments: ""/Apply-Image /compact /ImageFile:C:\wim_out\install.wim /Index:1 /ApplyDir:E:\"" }
2026-11-28 11:41:25.927 +02:00 [Debug] End of process. Execution summary: { ExitCode: 0, OutputOutput: """", ErrorOutput: """" }
2026-11-28 11:41:25.939 +02:00 [Information] Making Installation bootable
2026-11-28 11:41:30.201 +02:00 [Debug] Running process: { Command: ""C:\WINDOWS\SysNative\bcdboot.exe"", Arguments: ""E:\Windows /f UEFI /s D:\ /l en-us"" }
2026-11-28 11:41:30.280 +02:00 [Debug] End of process. Execution summary: { ExitCode: 193, OutputOutput: """", ErrorOutput: """" }
2026-11-28 11:41:30.281 +02:00 [Debug] Running process: { Command: ""C:\WINDOWS\SysNative\bcdedit.exe"", Arguments: ""/STORE D:\EFI\Microsoft\Boot\BCD /set {default} testsigning on"" }
2026-11-28 11:41:30.335 +02:00 [Debug] End of process. Execution summary: { ExitCode: 1, OutputOutput: """", ErrorOutput: """" }
2026-11-28 11:46:06.343 +02:00 [Information] Deployment successful
";

    private const string HealthyLog = @"
2026-11-28 10:42:30.070 +02:00 [Information] # Starting deployment...
2026-11-28 10:42:56.462 +02:00 [Verbose] Creating partitions
2026-11-28 10:42:58.810 +02:00 [Debug] GPT changes committed successfully
2026-11-28 10:42:59.913 +02:00 [Information] Formatting partitions
2026-11-28 10:43:32.698 +02:00 [Information] Applying Windows Image
2026-11-28 10:43:35.039 +02:00 [Debug] Running process: { Command: ""DISM.exe"", Arguments: ""/Apply-Image /ApplyDir:E:\"" }
2026-11-28 11:41:25.927 +02:00 [Debug] End of process. Execution summary: { ExitCode: 0 }
2026-11-28 11:41:25.939 +02:00 [Information] Making Installation bootable
2026-11-28 11:41:30.201 +02:00 [Debug] Running process: { Command: ""C:\WINDOWS\SysNative\bcdboot.exe"", Arguments: ""E:\Windows /f UEFI /s D:\ /l en-us"" }
2026-11-28 11:41:30.280 +02:00 [Debug] End of process. Execution summary: { ExitCode: 0 }
2026-11-28 11:46:06.343 +02:00 [Information] Deployment successful
";

    private const string EarlyFailLog = @"
2026-11-28 10:41:07.741 +02:00 [Information] # Starting deployment...
2026-11-28 10:41:22.876 +02:00 [Error] An error has occurred
Deployer.Exceptions.PhoneDiskNotFoundException: Cannot get the Phone Disk. Please, verify that the Phone is in Mass Storage Mode.
";

    [Fact]
    public void Detects_bcdboot_193_boot_failure()
    {
        var a = DeploymentLogAnalyzer.AnalyzeText(BcdbootFailLog);
        Assert.Equal(DeploymentVerdict.BootConfigFailed, a.Verdict);
        Assert.True(a.PartitionsCreated);
        Assert.True(a.ImageApplied);
        Assert.Equal(193, a.BcdbootExit);
        Assert.True(a.ReportedSuccess);
        Assert.True(a.IsFalseSuccess);
        Assert.Contains(a.Findings, f => f.Severity == FindingSeverity.Critical && f.Title.Contains("193"));
        Assert.Contains(a.Findings, f => f.Title.Contains("False success"));
        Assert.True(a.CriticalCount >= 2);
    }

    [Fact]
    public void Healthy_log_is_succeeded()
    {
        var a = DeploymentLogAnalyzer.AnalyzeText(HealthyLog);
        Assert.Equal(DeploymentVerdict.Succeeded, a.Verdict);
        Assert.Equal(0, a.BcdbootExit);
        Assert.False(a.IsFalseSuccess);
        Assert.DoesNotContain(a.Findings, f => f.Severity == FindingSeverity.Critical);
    }

    [Fact]
    public void Phone_not_in_mass_storage_is_early_failure()
    {
        var a = DeploymentLogAnalyzer.AnalyzeText(EarlyFailLog);
        Assert.Equal(DeploymentVerdict.FailedEarly, a.Verdict);
        Assert.False(a.PartitionsCreated);
        Assert.Contains(a.Findings, f => f.Title.Contains("Mass Storage"));
    }

    [Fact]
    public void Parses_deployer_version()
    {
        var a = DeploymentLogAnalyzer.AnalyzeText("2026-11-27 20:00:45 +02:00 [Verbose] Started WOA Deployer for Lumia v2.7.1");
        Assert.Equal("2.7.1", a.DeployerVersion);
    }
}
