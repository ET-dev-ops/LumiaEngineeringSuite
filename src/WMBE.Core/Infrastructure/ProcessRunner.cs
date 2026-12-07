using System.Diagnostics;
using System.Text;
using Wmbe.Core.Logging;

namespace Wmbe.Core.Infrastructure;

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError, bool TimedOut)
{
    public bool Success => !TimedOut && ExitCode == 0;
}

/// <summary>
/// Robust asynchronous external-process runner with cancellation and timeout.
/// Used as the single choke-point for invoking dism.exe, powershell.exe, reg.exe, etc.
/// </summary>
public sealed class ProcessRunner
{
    private readonly IActivityLog _log;

    public ProcessRunner(IActivityLog log) => _log = log;

    public Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in arguments)
            psi.ArgumentList.Add(a);
        if (!string.IsNullOrEmpty(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        return RunCoreAsync(psi, timeout, cancellationToken);
    }

    private async Task<ProcessResult> RunCoreAsync(ProcessStartInfo psi, TimeSpan? timeout, CancellationToken ct)
    {
        var argPreview = string.Join(' ', psi.ArgumentList);
        _log.Debug("Process", $"Run: {psi.FileName} {Truncate(argPreview, 300)}");

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var outDone = new SemaphoreSlim(0, 1);
        using var errDone = new SemaphoreSlim(0, 1);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) outDone.Release();
            else stdout.AppendLine(e.Data);
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) errDone.Release();
            else stderr.AppendLine(e.Data);
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            _log.Error("Process", $"Failed to start {psi.FileName}: {ex.Message}");
            return new ProcessResult(-1, string.Empty, ex.Message, false);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t)
            linked.CancelAfter(t);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            // Drain remaining async output.
            await outDone.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            await errDone.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeout is not null && !ct.IsCancellationRequested;
            TryKill(process);
            if (ct.IsCancellationRequested)
            {
                _log.Warn("Process", $"Cancelled: {psi.FileName}");
                throw;
            }
            _log.Warn("Process", $"Timed out after {timeout}: {psi.FileName}");
        }

        var exit = -1;
        try { exit = process.HasExited ? process.ExitCode : -1; } catch { /* ignore */ }

        return new ProcessResult(exit, stdout.ToString(), stderr.ToString(), timedOut);
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* ignore */ }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
