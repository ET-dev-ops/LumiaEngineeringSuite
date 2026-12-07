using Wmbe.Core.Logging;

namespace Wmbe.Core.Infrastructure;

/// <summary>
/// Polls the current workspace drive and raises <see cref="AvailabilityChanged"/> when it is
/// connected or disconnected. Lightweight (a timer + a DriveInfo check) so it is safe to run for the
/// app's lifetime; it is how WMBE notices an external workspace drive being unplugged or reconnected.
/// </summary>
public sealed class DriveWatcher : IDisposable
{
    private readonly Func<string> _workspaceRoot;
    private readonly IActivityLog _log;
    private readonly System.Threading.Timer _timer;
    private bool? _lastAvailable;

    /// <summary>Raised (with the new availability) whenever the workspace drive connects or disconnects.</summary>
    public event Action<bool>? AvailabilityChanged;

    public bool IsAvailable => _lastAvailable ?? CheckNow();

    public DriveWatcher(Func<string> workspaceRootProvider, IActivityLog log, TimeSpan? interval = null)
    {
        _workspaceRoot = workspaceRootProvider;
        _log = log;
        var iv = interval ?? TimeSpan.FromSeconds(5);
        _timer = new System.Threading.Timer(_ => Poll(), null, iv, iv);
    }

    private bool CheckNow()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_workspaceRoot()));
            return !string.IsNullOrEmpty(root) && new DriveInfo(root).IsReady;
        }
        catch { return false; }
    }

    private void Poll()
    {
        var available = CheckNow();
        if (_lastAvailable == available) return;
        var isFirst = _lastAvailable is null;
        _lastAvailable = available;
        if (!isFirst)
            _log.Warn("Storage", available ? "Workspace drive reconnected." : "Workspace drive disconnected — large operations are paused until it returns.");
        AvailabilityChanged?.Invoke(available);
    }

    public void Dispose() => _timer.Dispose();
}
