namespace Wmbe.Core.Infrastructure;

/// <summary>
/// Canonical application paths. Application data is kept under %LOCALAPPDATA% so it is separate
/// from the install location; the image workspace defaults under it but is relocatable (ARM64
/// images and working copies can be very large — see the environment report's disk warning).
/// </summary>
public static class AppPaths
{
    public const string ProductFolder = "Windows11MobileBuildEngine";

    public static string LocalAppData { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ProductFolder);

    public static string ConfigDir => Path.Combine(LocalAppData, "config");
    public static string LogsDir => Path.Combine(LocalAppData, "logs");
    public static string DatabasePath => Path.Combine(LocalAppData, "wmbe.db");
    public static string DefaultWorkspace => Path.Combine(LocalAppData, "Workspace");

    /// <summary>Workspace configuration JSON — independent of the install directory and of any drive letter.</summary>
    public static string WorkspaceConfigPath => Path.Combine(ConfigDir, "workspace.json");

    public static string NewSessionLogPath() =>
        Path.Combine(LogsDir, $"wmbe-{DateTime.Now:yyyyMMdd-HHmmss}.log");

    /// <summary>Creates the standard application-data directories. Safe to call repeatedly.</summary>
    public static void EnsureBaseDirectories()
    {
        Directory.CreateDirectory(LocalAppData);
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(LogsDir);
    }
}
