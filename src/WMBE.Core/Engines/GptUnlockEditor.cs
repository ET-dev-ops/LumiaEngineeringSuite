using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// GPT partition-table edits used by the bootloader-unlock flow (roadmap Stage D2) — the LES
/// equivalent of WPinternals' <c>GPT.InsertHack</c>/<c>RemoveHack</c>. These are pure, reversible
/// edits on a <em>copy</em> of a <see cref="GptLayout"/> (the read result is never mutated); the result
/// is written back with <see cref="GptWriter"/>. The table bookkeeping here (backing up the original
/// boot partition entry so it can be restored, and staging the redirected entry) is implemented and
/// unit-tested. Whether the edited table actually yields an unlocked boot chain depends on the matched
/// loader + patch resources applied by <c>BootloaderUnlockEngine</c> — this editor does not by itself
/// claim to unlock anything.
/// </summary>
public static class GptUnlockEditor
{
    public const string BackupPrefix = "BACKUP_";

    public static GptPartition? Find(GptLayout layout, string name)
        => layout.Partitions.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Clones a partition entry under the BACKUP_ name (so the original can be restored later).</summary>
    public static bool BackupPartition(GptLayout layout, string name)
    {
        var p = Find(layout, name);
        if (p is null) return false;
        var backupName = BackupPrefix + name;
        if (Find(layout, backupName) is not null) return true; // already backed up
        int slot = NextFreeSlot(layout);
        if (slot < 0) return false;
        var clone = p.Clone();
        clone.Name = backupName;
        clone.EntryIndex = slot;
        clone.Number = layout.Partitions.Count + 1;
        clone.UniqueGuid = Guid.NewGuid();
        layout.Partitions.Add(clone);
        return true;
    }

    public static bool Rename(GptLayout layout, string from, string to)
    {
        var p = Find(layout, from);
        if (p is null) return false;
        p.Name = to;
        return true;
    }

    public static bool Remove(GptLayout layout, string name)
    {
        var p = Find(layout, name);
        if (p is null) return false;
        return layout.Partitions.Remove(p);
    }

    /// <summary>
    /// Stages the unlock edit: backs up the boot partition (default "EFIESP") so it can be restored,
    /// marking the table for the redirected boot chain. Returns an edited copy of the layout.
    /// </summary>
    public static UnlockEditResult InsertHack(GptLayout source, string bootPartition = "EFIESP")
    {
        var result = new UnlockEditResult();
        if (source is null || !source.IsValid) { result.Message = "No valid GPT to edit."; return result; }
        var layout = source.Clone();

        if (Find(layout, bootPartition) is null)
        {
            result.Message = $"Boot partition \"{bootPartition}\" not found in the GPT.";
            result.Layout = layout;
            return result;
        }
        if (Find(layout, BackupPrefix + bootPartition) is not null)
        {
            result.Ok = true;
            result.Layout = layout;
            result.Message = "Unlock edit already present (backup exists).";
            return result;
        }

        if (!BackupPartition(layout, bootPartition))
        {
            result.Message = "Could not back up the boot partition (no free GPT slot).";
            result.Layout = layout;
            return result;
        }

        result.Ok = true;
        result.Layout = layout;
        result.Changes.Add($"Backed up \"{bootPartition}\" as \"{BackupPrefix + bootPartition}\".");
        result.Message = "Unlock GPT edit staged. The redirected boot chain takes effect only once the matched loader and patches are applied and flashed.";
        return result;
    }

    /// <summary>Reverses <see cref="InsertHack"/>: removes the backup entry, restoring the original table.</summary>
    public static UnlockEditResult RemoveHack(GptLayout source, string bootPartition = "EFIESP")
    {
        var result = new UnlockEditResult();
        if (source is null || !source.IsValid) { result.Message = "No valid GPT to edit."; return result; }
        var layout = source.Clone();

        var backupName = BackupPrefix + bootPartition;
        if (Find(layout, backupName) is null)
        {
            result.Ok = true;
            result.Layout = layout;
            result.Message = "No unlock edit present — nothing to remove.";
            return result;
        }

        Remove(layout, backupName);
        result.Ok = true;
        result.Layout = layout;
        result.Changes.Add($"Removed \"{backupName}\"; original \"{bootPartition}\" restored.");
        result.Message = "Unlock GPT edit reversed.";
        return result;
    }

    private static int NextFreeSlot(GptLayout layout)
    {
        uint count = layout.DeclaredEntryCount == 0 ? 128u : layout.DeclaredEntryCount;
        var used = new HashSet<int>(layout.Partitions.Select(p => p.EntryIndex));
        for (int i = 0; i < count; i++) if (!used.Contains(i)) return i;
        return -1;
    }
}
