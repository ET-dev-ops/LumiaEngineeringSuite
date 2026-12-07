using Wmbe.Core.Logging;
using Wmbe.Core.Models;

namespace Wmbe.Core.Engines;

/// <summary>
/// Parses PE (Portable Executable) headers to report an image's target architecture, bitness,
/// subsystem and basic shape — header inspection only, no code is executed and the file is never
/// modified. This is a focused, built-in helper for the Reverse Engineering Lab (e.g. confirming a
/// WOA driver set is ARM64); it does not duplicate full disassemblers such as Ghidra or WinDbg.
/// </summary>
public sealed class PeAnalyzer
{
    private readonly IActivityLog _log;

    public PeAnalyzer(IActivityLog log) => _log = log;

    /// <summary>Analyzes a single PE file from disk.</summary>
    public PeAnalysis Analyze(string path)
    {
        var a = new PeAnalysis { FilePath = path, FileName = Path.GetFileName(path) };
        try
        {
            if (!File.Exists(path)) { a.Error = "File not found."; return a; }
            var fi = new FileInfo(path);
            a.FileSize = fi.Length;

            // We only need the headers; read a bounded prefix.
            int want = (int)Math.Min(fi.Length, 4096);
            var buf = new byte[want];
            using (var fs = File.OpenRead(path))
            {
                int read = 0;
                while (read < want)
                {
                    int n = fs.Read(buf, read, want - read);
                    if (n <= 0) break;
                    read += n;
                }
            }
            AnalyzeBytes(buf, a);
        }
        catch (Exception ex)
        {
            a.Error = ex.Message;
            _log.Error("PeAnalyzer", $"{a.FileName}: {ex.Message}");
        }
        return a;
    }

    /// <summary>
    /// Analyzes PE headers from an in-memory buffer (at least the DOS + COFF + optional header
    /// prefix). Pure — no I/O — so it is unit-testable with crafted byte arrays.
    /// </summary>
    public static PeAnalysis AnalyzeBytes(byte[] data, PeAnalysis? into = null)
    {
        var a = into ?? new PeAnalysis();

        if (data.Length < 0x40 || data[0] != (byte)'M' || data[1] != (byte)'Z')
        {
            a.Error ??= "Missing MZ (DOS) signature — not a PE image.";
            return a;
        }

        int peOff = ReadI32(data, 0x3C);
        if (peOff <= 0 || peOff + 24 > data.Length)
        {
            a.Error ??= "Invalid PE header offset.";
            return a;
        }

        if (!(data[peOff] == 'P' && data[peOff + 1] == 'E' && data[peOff + 2] == 0 && data[peOff + 3] == 0))
        {
            a.Error ??= "Missing PE\\0\\0 signature.";
            return a;
        }

        int coff = peOff + 4; // COFF file header
        ushort machine = ReadU16(data, coff + 0);
        a.NumberOfSections = ReadU16(data, coff + 2);
        uint timestamp = ReadU32(data, coff + 4);
        ushort sizeOfOptional = ReadU16(data, coff + 16);
        ushort characteristics = ReadU16(data, coff + 18);

        a.Machine = MapMachine(machine);
        a.IsDll = (characteristics & 0x2000) != 0;              // IMAGE_FILE_DLL
        a.IsExecutableImage = (characteristics & 0x0002) != 0;  // IMAGE_FILE_EXECUTABLE_IMAGE

        // TimeDateStamp: seconds since 1970. Accept only plausible values (ignore 0 / reproducible-build hashes far in the future).
        if (timestamp != 0)
        {
            var ts = DateTimeOffset.FromUnixTimeSeconds(timestamp);
            if (ts.Year is >= 1993 and <= 2100) a.TimestampUtc = ts;
        }

        int opt = coff + 20; // optional header start
        if (sizeOfOptional >= 70 && opt + 70 <= data.Length)
        {
            ushort magic = ReadU16(data, opt + 0);
            a.Is64Bit = magic == 0x20B;                         // PE32+
            a.Subsystem = ReadU16(data, opt + 68);              // Subsystem is at offset 68 for PE32 and PE32+
        }

        a.IsValidPe = true;
        a.Error = null;
        return a;
    }

    /// <summary>Scans a folder (recursively) for PE binaries and analyzes each.</summary>
    public List<PeAnalysis> AnalyzeFolder(string root, CancellationToken ct = default)
    {
        var list = new List<PeAnalysis>();
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return list;

        string[] files;
        try
        {
            files = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(f => IsPeExtension(Path.GetExtension(f)))
                .ToArray();
        }
        catch (Exception ex)
        {
            _log.Warn("PeAnalyzer", $"Folder scan failed: {ex.Message}");
            return list;
        }

        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            list.Add(Analyze(f));
        }
        _log.Info("PeAnalyzer", $"Analyzed {list.Count} PE file(s) under {root}.");
        return list;
    }

    private static bool IsPeExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".sys" or ".dll" or ".exe" or ".efi" or ".mui" or ".ocx" or ".cpl" or ".drv" => true,
        _ => false
    };

    private static PeMachine MapMachine(ushort m) => m switch
    {
        0x014C => PeMachine.X86,
        0x8664 => PeMachine.X64,
        0x01C0 or 0x01C2 or 0x01C4 => PeMachine.Arm, // ARM / THUMB / ARMNT
        0xAA64 => PeMachine.Arm64,
        0x0200 => PeMachine.Ia64,
        _ => PeMachine.Unknown
    };

    private static ushort ReadU16(byte[] d, int o) => (ushort)(d[o] | (d[o + 1] << 8));
    private static int ReadI32(byte[] d, int o) => d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24);
    private static uint ReadU32(byte[] d, int o) => (uint)ReadI32(d, o);
}
