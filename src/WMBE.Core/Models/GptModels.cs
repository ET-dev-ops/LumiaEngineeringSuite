namespace Wmbe.Core.Models;

/// <summary>
/// Well-known GPT partition type GUIDs relevant to Windows ARM64 / Lumia storage. Most Lumia
/// partitions (MainOS, EFIESP, Data, SBL1, UEFI, TZ, MODEM_FS*, …) are identified by their
/// partition <em>name</em>, not by a distinct type GUID, so <see cref="FriendlyType"/> covers the
/// standard Windows/UEFI types and otherwise returns the raw GUID — the name carries the identity.
/// </summary>
public static class GptTypes
{
    public static readonly Guid Unused = Guid.Empty;
    public static readonly Guid Esp = Guid.Parse("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
    public static readonly Guid MicrosoftReserved = Guid.Parse("e3c9e316-0b5c-4db8-817d-f92df00215ae");
    public static readonly Guid BasicData = Guid.Parse("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7");
    public static readonly Guid WindowsRecovery = Guid.Parse("de94bba4-06d1-4d40-a16a-bfd50179d6ac");

    /// <summary>Human label for a partition type GUID; falls back to the raw GUID string.</summary>
    public static string FriendlyType(Guid typeGuid)
    {
        if (typeGuid == Unused) return "(unused)";
        if (typeGuid == Esp) return "EFI System Partition";
        if (typeGuid == MicrosoftReserved) return "Microsoft Reserved";
        if (typeGuid == BasicData) return "Basic data";
        if (typeGuid == WindowsRecovery) return "Windows Recovery";
        return typeGuid.ToString();
    }
}

/// <summary>One partition entry read from a GPT. Read-only; describes layout, never modifies it.</summary>
public sealed class GptPartition
{
    /// <summary>1-based position among the non-empty entries (the usual "partition number").</summary>
    public int Number { get; set; }
    /// <summary>0-based slot in the on-disk partition-entry array.</summary>
    public int EntryIndex { get; set; }

    public Guid TypeGuid { get; set; }
    public Guid UniqueGuid { get; set; }
    public ulong FirstLba { get; set; }
    public ulong LastLba { get; set; }
    public ulong Attributes { get; set; }
    public string Name { get; set; } = "";

    /// <summary>Size in bytes = (LastLba - FirstLba + 1) × sector size, computed at read time.</summary>
    public long SizeBytes { get; set; }

    public string TypeName => GptTypes.FriendlyType(TypeGuid);

    /// <summary>GPT attribute bit 0 — "required/system" partition (do not reformat/delete).</summary>
    public bool IsRequiredPartition => (Attributes & 0x1UL) != 0;
    /// <summary>GPT attribute bit 60 — read-only.</summary>
    public bool IsReadOnly => (Attributes & (1UL << 60)) != 0;

    public string SizeText => SizeBytes >= 1024L * 1024 * 1024
        ? $"{SizeBytes / (1024d * 1024 * 1024):N2} GB"
        : $"{SizeBytes / (1024d * 1024):N1} MB";

    /// <summary>A shallow value-copy — used by the GPT editor so edits don't mutate the read result.</summary>
    public GptPartition Clone() => new()
    {
        Number = Number,
        EntryIndex = EntryIndex,
        TypeGuid = TypeGuid,
        UniqueGuid = UniqueGuid,
        FirstLba = FirstLba,
        LastLba = LastLba,
        Attributes = Attributes,
        Name = Name,
        SizeBytes = SizeBytes
    };
}

/// <summary>
/// The parsed GUID Partition Table of a disk, dump, or full-disk image. Produced by
/// <c>GptReader</c>. CRC validity of the header and the entry array are reported separately so the
/// UI can warn on a corrupt-but-parseable table rather than hiding the partitions outright.
/// </summary>
public sealed class GptLayout
{
    public bool IsValid { get; set; }
    public string? Error { get; set; }

    public int SectorSize { get; set; }
    public Guid DiskGuid { get; set; }
    public uint Revision { get; set; }

    public ulong FirstUsableLba { get; set; }
    public ulong LastUsableLba { get; set; }
    public ulong PartitionEntryLba { get; set; }

    /// <summary>Declared capacity of the entry array (NumberOfPartitionEntries), usually 128.</summary>
    public uint DeclaredEntryCount { get; set; }
    public uint EntrySize { get; set; }

    public bool HeaderCrcValid { get; set; }
    public bool EntriesCrcValid { get; set; }

    public List<GptPartition> Partitions { get; set; } = new();

    /// <summary>True when both CRC checks passed — the table is structurally intact.</summary>
    public bool CrcIntact => HeaderCrcValid && EntriesCrcValid;

    /// <summary>A deep copy (partitions cloned) so an editor can stage changes safely.</summary>
    public GptLayout Clone() => new()
    {
        IsValid = IsValid,
        Error = Error,
        SectorSize = SectorSize,
        DiskGuid = DiskGuid,
        Revision = Revision,
        FirstUsableLba = FirstUsableLba,
        LastUsableLba = LastUsableLba,
        PartitionEntryLba = PartitionEntryLba,
        DeclaredEntryCount = DeclaredEntryCount,
        EntrySize = EntrySize,
        HeaderCrcValid = HeaderCrcValid,
        EntriesCrcValid = EntriesCrcValid,
        Partitions = Partitions.Select(p => p.Clone()).ToList()
    };
}
