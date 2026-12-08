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

    /// <summary>A thor2.exe the user chose instead of WDRT's copy; empty = use WDRT's install.</summary>
    public string Thor2OverridePath
    {
        get => _db.GetSetting("thor2Path") ?? "";
        set => _db.SetSetting("thor2Path", value ?? "");
    }

    /// <summary>A WPinternals.exe the user chose; empty = look in the default locations (Desktop, Downloads, …).</summary>
    public string WpinternalsOverridePath
    {
        get => _db.GetSetting("wpinternalsPath") ?? "";
        set => _db.SetSetting("wpinternalsPath", value ?? "");
    }

    /// <summary>The FFU last used to point WPinternals' relock at.</summary>
    public string RelockFfuPath
    {
        get => _db.GetSetting("relockFfu") ?? "";
        set => _db.SetSetting("relockFfu", value ?? "");
    }

    /// <summary>The phone's own stock/profile FFU to point WPinternals' unlock at.</summary>
    public string UnlockProfileFfuPath
    {
        get => _db.GetSetting("unlockProfileFfu") ?? "";
        set => _db.SetSetting("unlockProfileFfu", value ?? "");
    }

    /// <summary>A donor FFU (supported OS build) for WPinternals' unlock when the phone's own build isn't supported.</summary>
    public string UnlockDonorFfuPath
    {
        get => _db.GetSetting("unlockDonorFfu") ?? "";
        set => _db.SetSetting("unlockDonorFfu", value ?? "");
    }

    /// <summary>The last firmware folder used for brick recovery.</summary>
    public string RecoveryFolder
    {
        get => _db.GetSetting("recoveryFolder") ?? "";
        set => _db.SetSetting("recoveryFolder", value ?? "");
    }

    /// <summary>Where the WOA drivers/UEFI packages are. Empty = LES's own download folder.</summary>
    public string DriversFolder
    {
        get => _db.GetSetting("driversFolder") is { Length: > 0 } f ? f : WoaDownloadEngine.DefaultFolder;
        set => _db.SetSetting("driversFolder", value ?? "");
    }

    /// <summary>A WOA Deployer "Core\Developer Menu" folder seen earlier, used to copy the Developer Menu.</summary>
    public string DeveloperMenuSource
    {
        get => _db.GetSetting("devMenuSource") ?? "";
        set => _db.SetSetting("devMenuSource", value ?? "");
    }

    /// <summary>RM code of the last phone LES identified (a hint for flash/EDL mode, which don't name the model).</summary>
    public string LastPhoneRm
    {
        get => _db.GetSetting("lastPhoneRm") ?? "";
        set => _db.SetSetting("lastPhoneRm", value ?? "");
    }

    public void EnsureWorkspace() => _workspace.EnsureLayout();
}
