namespace Wmbe.Core.Infrastructure;

/// <summary>
/// The standard on-disk layout of a WMBE workspace. All large image files live under these
/// subfolders, wherever the user puts the workspace root — never under the install directory and
/// never hardcoded to C:. <see cref="Scratch"/> is where DISM temporary files are directed so they
/// do not land on the system drive.
/// </summary>
public sealed class WorkspaceLayout
{
    public string Root { get; }

    public WorkspaceLayout(string root) => Root = root;

    public static readonly string[] SubfolderNames =
        { "Images", "Source", "Working", "Drivers", "Mounts", "Builds", "Backups", "Logs", "Reports" };

    public string Images => Sub("Images");
    public string Source => Sub("Source");
    public string Working => Sub("Working");
    public string Drivers => Sub("Drivers");
    public string Mounts => Sub("Mounts");
    public string Builds => Sub("Builds");
    public string Backups => Sub("Backups");
    public string Logs => Sub("Logs");
    public string Reports => Sub("Reports");

    /// <summary>DISM scratch + redirected %TEMP% for servicing, kept on the workspace drive.</summary>
    public string Scratch => Path.Combine(Mounts, "scratch");

    private string Sub(string name) => Path.Combine(Root, name);

    /// <summary>Creates the root and every standard subfolder. Safe to call repeatedly; never deletes.</summary>
    public void EnsureAll()
    {
        Directory.CreateDirectory(Root);
        foreach (var n in SubfolderNames) Directory.CreateDirectory(Sub(n));
        Directory.CreateDirectory(Scratch);
    }
}
