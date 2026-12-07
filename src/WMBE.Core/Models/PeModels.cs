namespace Wmbe.Core.Models;

/// <summary>Target machine of a PE (Portable Executable) image, from the COFF Machine field.</summary>
public enum PeMachine { Unknown, X86, X64, Arm, Arm64, Ia64 }

/// <summary>
/// Static analysis of a PE image (.sys / .dll / .exe / .efi) from its headers only. No code is
/// executed. Used by the Reverse Engineering Lab to confirm driver/boot-file architecture (the
/// Lumia target is ARM64) and basic image shape.
/// </summary>
public sealed class PeAnalysis
{
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public long FileSize { get; set; }

    public bool IsValidPe { get; set; }
    public string? Error { get; set; }

    public PeMachine Machine { get; set; }
    public bool Is64Bit { get; set; }           // PE32+ optional-header magic (0x20B).
    public bool IsDll { get; set; }             // IMAGE_FILE_DLL characteristic.
    public bool IsExecutableImage { get; set; } // IMAGE_FILE_EXECUTABLE_IMAGE characteristic.
    public int Subsystem { get; set; }
    public int NumberOfSections { get; set; }
    public DateTimeOffset? TimestampUtc { get; set; }

    public bool TargetsArm64 => Machine == PeMachine.Arm64;
    public bool IsNativeDriver => Subsystem == 1;      // IMAGE_SUBSYSTEM_NATIVE
    public bool IsEfiImage => Subsystem is >= 10 and <= 13;

    public string MachineText => Machine switch
    {
        PeMachine.X86 => "x86 (0x14C)",
        PeMachine.X64 => "x64 (0x8664)",
        PeMachine.Arm => "ARM (0x1C0)",
        PeMachine.Arm64 => "ARM64 (0xAA64)",
        PeMachine.Ia64 => "IA64 (0x200)",
        _ => "Unknown"
    };

    public string SubsystemText => Subsystem switch
    {
        1 => "Native (driver)",
        2 => "Windows GUI",
        3 => "Windows console",
        10 => "EFI application",
        11 => "EFI boot-service driver",
        12 => "EFI runtime driver",
        13 => "EFI ROM",
        14 => "Xbox",
        16 => "Boot application",
        _ => Subsystem == 0 ? "Unknown" : $"Subsystem {Subsystem}"
    };

    /// <summary>Human kind label (Driver / DLL / EFI application / Executable).</summary>
    public string KindText
    {
        get
        {
            if (!IsValidPe) return "Not a PE image";
            if (IsEfiImage) return SubsystemText;
            if (IsNativeDriver) return "Kernel driver (.sys)";
            if (IsDll) return "DLL";
            return "Executable";
        }
    }
}
