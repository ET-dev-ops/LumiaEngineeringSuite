using System.Globalization;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// PowerShell (Storage module) scripts for the in-place Lumia repartition. Pure string builders, so
/// what runs against the phone can be unit-tested. Every script first checks that disk number N still
/// carries the reviewed GPT disk GUID and exits without touching anything if it does not. The scripts
/// only ever remove a partition identified by its unique GUID <em>and</em> its exact offset and size,
/// or create a partition at an explicit offset; nothing here clears, initialises or converts a disk.
/// </summary>
public static class LumiaPartitionScripts
{
    public const int ExitDiskChanged = 5;
    public const int ExitNotFound = 3;
    public const int ExitMismatch = 4;

    private static string I(long v) => v.ToString(CultureInfo.InvariantCulture);
    private static string G(Guid g) => g.ToString("B");

    private static string Header(int diskNumber, Guid diskGuid) =>
        "$ErrorActionPreference='Stop'\n" +
        $"$d={diskNumber}\n" +
        "$disk = Get-Disk -Number $d\n" +
        $"if (-not $disk.Guid -or ([guid]$disk.Guid) -ne [guid]'{G(diskGuid)}') {{ Write-Output ('DISK CHANGED: ' + $disk.Guid); exit {ExitDiskChanged} }}\n";

    private static string FindByGuid(Guid partitionGuid) =>
        $"$p = Get-Partition -DiskNumber $d | Where-Object {{ $_.Guid -and ([guid]$_.Guid) -eq [guid]'{G(partitionGuid)}' }} | Select-Object -First 1\n";

    /// <summary>Removes one partition after confirming its GUID, offset and size match the plan.</summary>
    public static string Remove(int diskNumber, Guid diskGuid, LumiaPartitionRef part, int sectorSize)
    {
        long offset = checked((long)part.FirstLba * sectorSize);
        long size = checked((long)(part.LastLba - part.FirstLba + 1) * sectorSize);
        return Header(diskNumber, diskGuid) +
               FindByGuid(part.UniqueGuid) +
               $"if (-not $p) {{ Write-Output 'NOT FOUND'; exit {ExitNotFound} }}\n" +
               $"if ($p.Offset -ne {I(offset)} -or $p.Size -ne {I(size)}) {{ Write-Output ('MISMATCH offset=' + $p.Offset + ' size=' + $p.Size); exit {ExitMismatch} }}\n" +
               "Remove-Partition -DiskNumber $d -PartitionNumber $p.PartitionNumber -Confirm:$false\n" +
               "Write-Output ('REMOVED #' + $p.PartitionNumber)\n";
    }

    /// <summary>
    /// Creates one planned partition at its exact offset, mounts it at <paramref name="letter"/> (when
    /// given) and formats it (when the plan names a file system). Prints "CREATED &lt;number&gt; &lt;guid&gt;".
    /// </summary>
    public static string Create(int diskNumber, Guid diskGuid, LumiaNewPartition part, char? letter)
    {
        var size = part.SizeBytes > 0 ? $"-Size {I(part.SizeBytes)}" : "-UseMaximumSize";
        var script = Header(diskNumber, diskGuid) +
                     $"$p = New-Partition -DiskNumber $d -Offset {I(part.OffsetBytes)} {size} -GptType '{G(part.TypeGuid)}'\n";
        if (letter is char l)
            script += $"Add-PartitionAccessPath -DiskNumber $d -PartitionNumber $p.PartitionNumber -AccessPath '{l}:\\'\n";
        if (letter is char f && !string.IsNullOrEmpty(part.FileSystem))
        {
            var label = part.Name.Replace("'", "");
            script +=
                $"try {{ Format-Volume -DriveLetter {f} -FileSystem {part.FileSystem} -NewFileSystemLabel '{label}' -Force -Confirm:$false | Out-Null }}\n" +
                $"catch {{ & format.com {f}: /FS:{part.FileSystem} /Q /V:{label} /Y | Out-Null; if ($LASTEXITCODE -ne 0) {{ throw ('format failed: ' + $LASTEXITCODE) }} }}\n";
        }
        return script + "Write-Output ('CREATED ' + $p.PartitionNumber + ' ' + $p.Guid)\n";
    }

    /// <summary>
    /// Mounts an existing partition (found by unique GUID) at <paramref name="letter"/> unless it already
    /// has a drive letter. Prints "LETTER &lt;x&gt; ADDED" or "LETTER &lt;x&gt; EXISTING".
    /// </summary>
    public static string Mount(int diskNumber, Guid diskGuid, Guid partitionGuid, char letter) =>
        Header(diskNumber, diskGuid) +
        FindByGuid(partitionGuid) +
        $"if (-not $p) {{ Write-Output 'NOT FOUND'; exit {ExitNotFound} }}\n" +
        "$cur = [string]$p.DriveLetter\n" +
        "if ($cur -and $cur.Trim([char]0).Length -eq 1) { Write-Output ('LETTER ' + $cur + ' EXISTING'); exit 0 }\n" +
        $"Add-PartitionAccessPath -DiskNumber $d -PartitionNumber $p.PartitionNumber -AccessPath '{letter}:\\'\n" +
        $"Write-Output 'LETTER {letter} ADDED'\n";

    /// <summary>Removes a drive letter LES added (best effort; never touches data).</summary>
    public static string Unmount(int diskNumber, Guid partitionGuid, char letter) =>
        "$ErrorActionPreference='SilentlyContinue'\n" +
        $"$d={diskNumber}\n" +
        FindByGuid(partitionGuid) +
        $"if ($p) {{ Remove-PartitionAccessPath -DiskNumber $d -PartitionNumber $p.PartitionNumber -AccessPath '{letter}:\\' }}\n";

    /// <summary>Stops Windows auto-mounting the phone's Windows partition when it is plugged in later.</summary>
    public static string NoDefaultDriveLetter(int diskNumber, Guid partitionGuid) =>
        "$ErrorActionPreference='SilentlyContinue'\n" +
        $"$d={diskNumber}\n" +
        FindByGuid(partitionGuid) +
        "if ($p) { Set-Partition -DiskNumber $d -PartitionNumber $p.PartitionNumber -NoDefaultDriveLetter $true }\n";

    /// <summary>Parses "CREATED &lt;number&gt; &lt;guid&gt;" from a create script's output.</summary>
    public static bool TryParseCreated(string output, out int partitionNumber, out Guid partitionGuid)
    {
        partitionNumber = 0;
        partitionGuid = Guid.Empty;
        foreach (var line in (output ?? "").Split('\n'))
        {
            var t = line.Trim();
            if (!t.StartsWith("CREATED ", StringComparison.Ordinal)) continue;
            var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length >= 3
                   && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out partitionNumber)
                   && Guid.TryParse(parts[2], out partitionGuid);
        }
        return false;
    }

    /// <summary>Parses "LETTER &lt;x&gt; ADDED|EXISTING" from a <see cref="Mount"/> script's output.</summary>
    public static bool TryParseMounted(string output, out char letter, out bool existing)
    {
        letter = '\0';
        existing = false;
        foreach (var line in (output ?? "").Split('\n'))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3 || parts[0] != "LETTER" || parts[1].Length != 1 || !char.IsAsciiLetter(parts[1][0])) continue;
            if (parts[2] != "ADDED" && parts[2] != "EXISTING") continue;
            letter = char.ToUpperInvariant(parts[1][0]);
            existing = parts[2] == "EXISTING";
            return true;
        }
        return false;
    }

    /// <summary>
    /// Picks free drive letters for temporary mounts, preferring <paramref name="preferred"/> in order and
    /// then Z down to D. Never returns A, B, C or a letter in <paramref name="used"/>.
    /// </summary>
    public static List<char> PickLetters(IEnumerable<char> used, int count, string preferred = "SWE")
    {
        var taken = new HashSet<char>(used.Select(char.ToUpperInvariant)) { 'A', 'B', 'C' };
        var order = preferred.ToUpperInvariant().Concat(Enumerable.Range(0, 23).Select(i => (char)('Z' - i)));
        var picked = new List<char>();
        foreach (var c in order)
        {
            if (picked.Count == count) break;
            if (taken.Add(c)) picked.Add(c);
        }
        if (picked.Count < count) throw new InvalidOperationException("Not enough free drive letters.");
        return picked;
    }
}
