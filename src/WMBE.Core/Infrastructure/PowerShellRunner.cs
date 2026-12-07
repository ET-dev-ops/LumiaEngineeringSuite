using System.Text;
using System.Text.Json;
using Wmbe.Core.Logging;

namespace Wmbe.Core.Infrastructure;

/// <summary>
/// Thin wrapper around the inbox Windows PowerShell (powershell.exe, 5.1) used to query
/// the DISM PowerShell module, CIM/WMI and other providers, returning structured JSON.
///
/// Scripts are passed via -EncodedCommand (base64 UTF-16LE) to avoid all shell-quoting
/// problems. Results are requested as JSON and deserialized with System.Text.Json.
/// </summary>
public sealed class PowerShellRunner
{
    private readonly ProcessRunner _runner;
    private readonly IActivityLog _log;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    public PowerShellRunner(ProcessRunner runner, IActivityLog log)
    {
        _runner = runner;
        _log = log;
    }

    /// <summary>
    /// Runs a raw script and returns the completed <see cref="ProcessResult"/>. When
    /// <paramref name="tempDir"/> is supplied, the child PowerShell's %TEMP%/%TMP% are redirected
    /// there so DISM (and anything else) writes large temporary files to the workspace drive instead
    /// of the system drive.
    /// </summary>
    public Task<ProcessResult> RunRawAsync(string script, TimeSpan? timeout = null, CancellationToken ct = default, string? tempDir = null)
    {
        if (!string.IsNullOrWhiteSpace(tempDir))
        {
            var q = "'" + tempDir!.Replace("'", "''") + "'";
            script = $"[System.IO.Directory]::CreateDirectory({q}) | Out-Null; " +
                     $"$env:TEMP={q}; $env:TMP={q}; " + script;
        }
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var args = new[]
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
            "-OutputFormat", "Text", "-EncodedCommand", encoded
        };
        return _runner.RunAsync("powershell.exe", args, timeout: timeout ?? TimeSpan.FromMinutes(5), cancellationToken: ct);
    }

    /// <summary>
    /// Wraps <paramref name="pipeline"/> so its output is coerced to an array and emitted as
    /// JSON, then deserializes to a list of <typeparamref name="T"/>. Returns an empty list on
    /// no output. Throws <see cref="PowerShellException"/> on a non-zero exit with no usable JSON.
    /// </summary>
    public async Task<List<T>> QueryListAsync<T>(string pipeline, int depth = 4, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        // @() forces array semantics; ConvertTo-Json -Compress keeps output small.
        var script = $"$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " +
                     $"@({pipeline}) | ConvertTo-Json -Depth {depth} -Compress";
        var result = await RunRawAsync(script, timeout, ct).ConfigureAwait(false);
        var json = result.StandardOutput.Trim();

        if (string.IsNullOrWhiteSpace(json))
        {
            if (!result.Success)
                throw new PowerShellException(pipeline, result);
            return new List<T>();
        }

        // ConvertTo-Json emits a bare object (not an array) for a single element; normalize.
        if (!json.StartsWith('['))
            json = "[" + json + "]";

        try
        {
            return JsonSerializer.Deserialize<List<T>>(json, JsonOptions) ?? new List<T>();
        }
        catch (JsonException ex)
        {
            _log.Error("PowerShell", $"JSON parse failed for pipeline '{Short(pipeline)}': {ex.Message}");
            throw new PowerShellException(pipeline, result, ex);
        }
    }

    /// <summary>As <see cref="QueryListAsync{T}"/> but returns the raw <see cref="JsonElement"/> array.</summary>
    public async Task<JsonElement> QueryRawJsonAsync(string pipeline, int depth = 4, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var script = $"$ErrorActionPreference='Stop'; $ProgressPreference='SilentlyContinue'; " +
                     $"@({pipeline}) | ConvertTo-Json -Depth {depth} -Compress";
        var result = await RunRawAsync(script, timeout, ct).ConfigureAwait(false);
        var json = result.StandardOutput.Trim();
        if (string.IsNullOrWhiteSpace(json))
        {
            if (!result.Success) throw new PowerShellException(pipeline, result);
            return JsonDocument.Parse("[]").RootElement.Clone();
        }
        if (!json.StartsWith('[')) json = "[" + json + "]";
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static string Short(string s) => s.Length <= 120 ? s : s[..120] + "…";
}

public sealed class PowerShellException : Exception
{
    public string Pipeline { get; }
    public ProcessResult Result { get; }

    public PowerShellException(string pipeline, ProcessResult result, Exception? inner = null)
        : base($"PowerShell query failed (exit {result.ExitCode}): {ExtractError(result.StandardError)}", inner)
    {
        Pipeline = pipeline;
        Result = result;
    }

    /// <summary>
    /// powershell.exe serializes its error stream to stderr as CLIXML when run as a child process.
    /// Pull the human-readable message(s) out of it; fall back to the first plain line.
    /// </summary>
    internal static string ExtractError(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "(no error text)";

        if (stderr.Contains("CLIXML", StringComparison.Ordinal))
        {
            var matches = System.Text.RegularExpressions.Regex.Matches(stderr, "<S[^>]*>(.*?)</S>");
            var text = string.Join(" ", matches.Select(m => Decode(m.Groups[1].Value)))
                .Replace("  ", " ").Trim();
            if (!string.IsNullOrWhiteSpace(text))
                return text.Length > 300 ? text[..300] + "…" : text;
            return "command failed (administrator rights may be required for this operation).";
        }

        var line = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(line) ? "(no error text)" : line;
    }

    private static string Decode(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s, "_x([0-9A-Fa-f]{4})_",
            m => ((char)System.Convert.ToInt32(m.Groups[1].Value, 16)).ToString())
            .Replace("\r", " ").Replace("\n", " ");
}
