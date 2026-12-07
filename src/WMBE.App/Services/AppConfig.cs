using System.IO;
using Wmbe.Core.Engines;
using Wmbe.Data;

namespace Wmbe.App.Services;

/// <summary>
/// Application configuration. Theme lives in the SQLite settings table; the workspace location is
/// owned by <see cref="WorkspaceManager"/> (JSON config, independent of the install directory), and
/// this type simply delegates to it so there is a single source of truth.
/// </summary>
public sealed class AppConfig
{
    private readonly WmbeDatabase _db;
    private readonly WorkspaceManager _workspace;

    public AppConfig(WmbeDatabase db, WorkspaceManager workspace)
    {
        _db = db;
        _workspace = workspace;
    }

    public string WorkspacePath
    {
        get => _workspace.Location;
        set => _workspace.SetLocation(value);
    }

    public string Theme
    {
        get => _db.GetSetting("theme") is { Length: > 0 } t ? t : "Dark";
        set => _db.SetSetting("theme", value);
    }

    public void EnsureWorkspace() => _workspace.EnsureLayout();
}
