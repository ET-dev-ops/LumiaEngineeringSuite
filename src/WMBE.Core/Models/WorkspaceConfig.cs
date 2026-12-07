namespace Wmbe.Core.Models;

/// <summary>
/// Workspace configuration, persisted as JSON independently of the application install directory
/// (under %LOCALAPPDATA%). No drive letter is hardcoded — the location is whatever the user chose.
/// </summary>
public sealed class WorkspaceConfig
{
    public string Location { get; set; } = "";
    public string StorageType { get; set; } = nameof(WorkspaceStorageKind.Internal);
    public string PreferredFilesystem { get; set; } = "NTFS";
    public bool AutomaticSpaceChecks { get; set; } = true;
    public int MinimumFreeSpaceGB { get; set; } = 15;
    public bool PreserveSourceImages { get; set; } = true;
}
