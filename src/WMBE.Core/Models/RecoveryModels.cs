namespace Wmbe.Core.Models;

/// <summary>The stages of a thor2-driven brick recovery, in run order.</summary>
public enum RecoveryStage
{
    /// <summary>Sahara + Firehose over 9008: rewrites the boot chain and a GPT so the phone reaches flash mode.</summary>
    Emergency,
    /// <summary>Full FFU written in UEFI flash mode (device-unique data backed up to RAM and restored).</summary>
    FfuFlash,
    /// <summary>thor2 reboots the phone out of flash mode.</summary>
    Reboot,
    /// <summary>The phone must re-enumerate in normal mode — the only definition of success.</summary>
    VerifyBoot
}

/// <summary>One firmware file in a recovery package, with the facts used to cross-check it.</summary>
public sealed class RecoveryFile
{
    public string Path { get; init; } = "";
    public string Name => System.IO.Path.GetFileName(Path);
    public long Size { get; init; }
    /// <summary>Upper-case hex SHA-256, or null until hashed.</summary>
    public string? Sha256 { get; set; }

    public string SizeText => Size >= 1024L * 1024 * 1024
        ? $"{Size / (1024d * 1024 * 1024):N2} GB"
        : Size >= 1024 * 1024 ? $"{Size / (1024d * 1024):N1} MB" : $"{Size / 1024d:N0} KB";
}

/// <summary>
/// A folder of recovery files (FFU + emergency programmer + emergency payload) and the result of
/// cross-checking them against each other and the chosen model. <see cref="IsValid"/> is false when
/// any problem exists — v1 has no override.
/// </summary>
public sealed class RecoveryPackage
{
    public string Folder { get; init; } = "";

    public RecoveryFile? Ffu { get; set; }
    /// <summary>The signed Firehose emergency programmer, e.g. MPRG8992_fh.ede.</summary>
    public RecoveryFile? Programmer { get; set; }
    /// <summary>The emergency payload, e.g. RM1104_fh.edp.</summary>
    public RecoveryFile? Payload { get; set; }

    /// <summary>The FFU manifest's platform ID, e.g. "Microsoft.MSM8992.P6218".</summary>
    public string? FfuPlatformId { get; set; }
    /// <summary>SoC from the FFU platform ID, e.g. "MSM8992".</summary>
    public string? FfuSoc { get; set; }
    /// <summary>SoC from the programmer's name (MPRG8992 → "MSM8992").</summary>
    public string? ProgrammerSoc { get; set; }
    /// <summary>Product code from the FFU's name, e.g. "RM-1104".</summary>
    public string? FfuRmCode { get; set; }
    /// <summary>Product code from the payload's name, e.g. "RM-1104".</summary>
    public string? PayloadRmCode { get; set; }

    public LumiaModelId Model { get; set; } = LumiaModelId.Unknown;

    public List<string> Problems { get; } = new();
    public List<string> Checks { get; } = new();

    public bool IsValid => Problems.Count == 0 && Ffu is not null && Programmer is not null && Payload is not null;

    /// <summary>The product code the run is authorized for (the FFU's), or null if unknown.</summary>
    public string? RmCode => FfuRmCode;

    public IEnumerable<RecoveryFile> Files
    {
        get
        {
            if (Ffu is not null) yield return Ffu;
            if (Programmer is not null) yield return Programmer;
            if (Payload is not null) yield return Payload;
        }
    }
}

/// <summary>Where thor2 is, which version, and whether WDRT's emergency driver is installed.</summary>
public sealed class Thor2Install
{
    public bool Found { get; set; }
    public string? Path { get; set; }
    public string? Version { get; set; }
    public string? Error { get; set; }
    /// <summary>True when the source was the user's override rather than the WDRT install.</summary>
    public bool FromOverride { get; set; }
    /// <summary>WDRT's "Care Suite Emergency Connectivity" WinUSB driver (emergencydownload.inf); null = not checked.</summary>
    public bool? EmergencyDriverInstalled { get; set; }
}

/// <summary>A reason the run cannot start, with the plain fix shown to the user.</summary>
public sealed record RecoveryBlocker(string Problem, string Fix)
{
    public override string ToString() => $"{Problem} {Fix}";
}

/// <summary>One thor2 invocation in a plan.</summary>
public sealed class Thor2Step
{
    public RecoveryStage Stage { get; init; }
    public string Title { get; init; } = "";
    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();
    public string LogFile { get; init; } = "";
    public TimeSpan Expected { get; init; }

    public string ExpectedText => Expected.TotalMinutes >= 1
        ? $"about {(int)Expected.TotalMinutes} min {Expected.Seconds:00} s"
        : $"about {Expected.TotalSeconds:0} s";

    /// <summary>For display only — never executed as a string (arguments go through ArgumentList).</summary>
    public string CommandLine => "thor2 " + string.Join(' ', Arguments.Select(Quote));

    private static string Quote(string a) => a.Contains(' ') ? $"\"{a}\"" : a;
}

/// <summary>
/// The decision for a run: where it starts (from the phone's mode), the exact thor2 commands, the
/// warnings, and — when it cannot run — the refusal or the manual step the user must take first.
/// </summary>
public sealed class RecoveryPlan
{
    /// <summary>True only when the run may start (after the typed confirmation).</summary>
    public bool CanRun { get; set; }
    public RecoveryStage? StartStage { get; set; }

    /// <summary>Why the run cannot start (no phone, two phones, bad package, blockers…).</summary>
    public string? Refusal { get; set; }
    /// <summary>A manual step the user must take before LES can continue (e.g. "boot into flash mode").</summary>
    public string? ManualStep { get; set; }

    public string PhoneState { get; set; } = "";
    public List<Thor2Step> Steps { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<RecoveryBlocker> Blockers { get; } = new();

    /// <summary>The exact phrase required to start, e.g. "RECOVER RM-1104".</summary>
    public string RequiredToken { get; set; } = "";
}

/// <summary>What a thor2 log or console transcript says happened.</summary>
public sealed class Thor2Outcome
{
    public bool ExitedWithSuccess { get; set; }
    /// <summary>The last "[THOR2_flash_state] …" text, e.g. "Device programming started".</summary>
    public string? StateLine { get; set; }
    public int? Percent { get; set; }

    // Emergency markers
    public bool EmergencyStarted { get; set; }
    public bool SaharaDone { get; set; }
    public bool FirehoseConfigured { get; set; }
    public bool EmergencyEnded { get; set; }

    // FFU flash markers
    public string? DeviceRkh { get; set; }
    public bool RkhMatched { get; set; }
    public bool FlashCompleted { get; set; }
    public bool BackupToRam { get; set; }
    public bool RestoreFromRam { get; set; }
    public int? NviUpdateResult { get; set; }

    public long? EmmcSectors { get; set; }
    public string? PlatformId { get; set; }

    /// <summary>D_ERR lines other than the ones known to be harmless. Informational; not the verdict.</summary>
    public List<string> Errors { get; } = new();

    /// <summary>An RKH was read from the device but the FFU match line never appeared.</summary>
    public bool RkhMismatch => DeviceRkh is not null && !RkhMatched;
}

/// <summary>Result of a recovery run. <see cref="Succeeded"/> means the phone booted, nothing less.</summary>
public sealed class RecoveryRunResult
{
    public bool Succeeded { get; set; }
    public string Summary { get; set; } = "";
    public string? WhatNext { get; set; }
    public string? LogFolder { get; set; }
    public List<DeploymentStageResult> Stages { get; } = new();
    /// <summary>The tail of the failing stage's log, plus likely causes.</summary>
    public List<string> Diagnostics { get; } = new();
}

/// <summary>Live progress of a recovery run.</summary>
public sealed class RecoveryProgress
{
    public RecoveryStage Stage { get; init; }
    public DeploymentStageStatus Status { get; init; } = DeploymentStageStatus.Running;
    public string Message { get; init; } = "";
    public int? Percent { get; init; }
    public TimeSpan Elapsed { get; init; }
    public TimeSpan Expected { get; init; }
}
