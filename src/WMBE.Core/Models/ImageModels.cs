namespace Wmbe.Core.Models;

/// <summary>A single Windows edition/index inside a WIM or ESD (Module A).</summary>
public sealed class WimEditionInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string? Edition { get; set; }
    public string? Description { get; set; }
    public TargetArchitecture Architecture { get; set; } = TargetArchitecture.Unknown;
    public string? ArchitectureRaw { get; set; }
    public string? Version { get; set; }
    public string? Build { get; set; }
    public string? InstallationType { get; set; }
    public long SizeBytes { get; set; }
    public string? DefaultLanguage { get; set; }
    public DateTimeOffset? CreatedTime { get; set; }
    public DateTimeOffset? ModifiedTime { get; set; }

    public double SizeGb => SizeBytes / 1024.0 / 1024.0 / 1024.0;
}

/// <summary>
/// An imported Windows image source (ISO/WIM/ESD) and the editions discovered inside it.
/// The original source file is never modified; see <c>ImageEngine</c>.
/// </summary>
public sealed class WindowsImageInfo
{
    public string SourcePath { get; set; } = "";
    public ImageSourceKind Kind { get; set; } = ImageSourceKind.Unknown;
    public long SourceSizeBytes { get; set; }

    /// <summary>When Kind == Iso, the path to install.wim/install.esd located inside the extracted/mounted ISO.</summary>
    public string? InstallImagePath { get; set; }
    public ImageSourceKind InstallImageKind { get; set; } = ImageSourceKind.Unknown;

    public List<WimEditionInfo> Editions { get; set; } = new();

    public DateTimeOffset ImportedAt { get; set; } = DateTimeOffset.Now;
    public string? Notes { get; set; }

    public bool HasArm64Edition => Editions.Any(e => e.Architecture == TargetArchitecture.Arm64);
}

/// <summary>Represents a currently mounted WIM image (Module A / H).</summary>
public sealed class MountedImage
{
    public string ImagePath { get; set; } = "";
    public int Index { get; set; }
    public string MountPath { get; set; } = "";
    public bool ReadOnly { get; set; }
    public DateTimeOffset MountedAt { get; set; } = DateTimeOffset.Now;
}
