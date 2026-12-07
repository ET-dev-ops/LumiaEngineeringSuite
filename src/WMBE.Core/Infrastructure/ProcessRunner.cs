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

    /// <summary>
    /// Like <see cref="RunAsync"/> but reads standard output live and invokes <paramref name="onOutputSegment"/>
    /// for each carriage-return/newline-delimited segment as it arrives. This is what makes a long tool's
    /// progress visible: DISM, bcdboot and driver (pnputil/DISM /Add-Driver) all redraw a progress line with
    /// '\r', which the ordinary line-buffered reader would not surface until the very end. The full captured
    /// stdout is still returned in the result.
    /// </summary>
    public async Task<ProcessResult> RunWithProgressAsync(
        string fileName,
        IEnumerable<string> arguments,
        Action<string>? onOutputSegment,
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
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        if (!string.IsNullOrEmpty(workingDirectory)) psi.WorkingDirectory = workingDirectory;

        _log.Debug("Process", $"Run (progress): {psi.FileName} {Truncate(string.Join(' ', psi.ArgumentList), 300)}");

        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var errDone = new SemaphoreSlim(0, 1);

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) errDone.Release();
            else stderr.AppendLine(e.Data);
        };

        try { process.Start(); }
        catch (Exception ex)
        {
            _log.Error("Process", $"Failed to start {psi.FileName}: {ex.Message}");
            return new ProcessResult(-1, string.Empty, ex.Message, false);
        }

        process.BeginErrorReadLine();

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } t) linked.CancelAfter(t);

        var timedOut = false;
        try
        {
            var reader = process.StandardOutput;
            var buffer = new char[1024];
            var segment = new StringBuilder();
            while (true)
            {
                int n = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), linked.Token).ConfigureAwait(false);
                if (n == 0) break;
                for (int i = 0; i < n; i++)
                {
                    char c = buffer[i];
                    stdout.Append(c);
                    if (c is '\r' or '\n')
                    {
                        if (segment.Length > 0)
                        {
                            try { onOutputSegment?.Invoke(segment.ToString()); } catch { /* UI callback must not kill the run */ }
                            segment.Clear();
                        }
                    }
                    else if (c != '\b') // ignore backspaces used by some tools' progress redraw
                    {
                        segment.Append(c);
                    }
                }
            }
            if (segment.Length > 0)
            {
                try { onOutputSegment?.Invoke(segment.ToString()); } catch { }
            }

            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            await errDone.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = timeout is not null && !cancellationToken.IsCancellationRequested;
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                _log.Warn("Process", $"Cancelled: {psi.FileName}");
                throw;
            }
            _log.Warn("Process", $"Timed out after {timeout}: {psi.FileName}");
        }

        var exit = -1;
        try { exit = process.HasExited ? process.ExitCode : -1; } catch { }
        return new ProcessResult(exit, stdout.ToString(), stderr.ToString(), timedOut);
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
