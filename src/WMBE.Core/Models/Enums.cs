namespace Wmbe.Core.Models;

/// <summary>Classification buckets required by the Component Analyzer (Module B).</summary>
public enum ComponentCategory
{
    Unknown = 0,
    Essential,
    HardwareDependency,
    WindowsCore,
    ApplicationPlatform,
    MobileCandidate,
    DesktopExperience,
    Optional,
    Legacy
}

/// <summary>The kind of artifact a component represents.</summary>
public enum ComponentType
{
    Unknown = 0,
    Package,            // Get-WindowsPackage
    ProvisionedApp,     // Get-AppxProvisionedPackage
    OptionalFeature,    // Get-WindowsOptionalFeature
    Capability,         // Get-WindowsCapability
    SystemApp,
    BackgroundApp,
    Service,
    ScheduledTask,
    StartupApp,
    Driver,
    KernelComponent,
    Subsystem
}

/// <summary>Whether a component/feature is currently installed/enabled.</summary>
public enum InstallStatus
{
    Unknown = 0,
    Installed,
    NotInstalled,
    Staged,
    PartiallyInstalled,
    Enabled,
    Disabled,
    DisabledWithPayloadRemoved
}

/// <summary>Risk of removing or disabling a component. Never "safe" without evidence.</summary>
public enum RiskLevel
{
    Unknown = 0,
    Low,
    Medium,
    High,
    Critical
}

/// <summary>Service / component optimization recommendation (Module C).</summary>
public enum RecommendationAction
{
    Unknown = 0,
    Preserve,
    Investigate,
    DisableUnderTesting,
    PotentialRemovalCandidate
}

/// <summary>Whether an action can be undone, as far as WMBE can determine.</summary>
public enum Reversibility
{
    Unknown = 0,
    Reversible,
    PartiallyReversible,
    Irreversible
}

/// <summary>Whether Microsoft documents the removal/disable as supported.</summary>
public enum SupportStatus
{
    Unknown = 0,
    Supported,
    Unsupported,
    Experimental
}

/// <summary>Optimization / service profiles (Modules C & F).</summary>
public enum ProfileKind
{
    Standard = 0,
    Lightweight,
    Mobile,
    Continuum,
    Diagnostic
}

/// <summary>Source/provenance of a driver, important for the Lumia RE workflow (Module E).</summary>
public enum DriverSource
{
    Unknown = 0,
    IncludedInWindows,     // inbox
    WindowsTenMobile,      // extracted from Windows 10 Mobile
    Woa,                   // Windows-on-ARM community driver
    CustomDeveloped
}

/// <summary>Live state of a hardware component on the target device.</summary>
public enum HardwareState
{
    Unknown = 0,
    NotStarted,
    NotWorking,
    Partial,
    Working
}

/// <summary>Container format of an imported image source (Module A).</summary>
public enum ImageSourceKind
{
    Unknown = 0,
    Iso,
    Wim,
    Esd,
    Vhd,
    MountedFolder
}

/// <summary>Processor architecture of an image or driver.</summary>
public enum TargetArchitecture
{
    Unknown = 0,
    X86,
    X64,
    Arm,
    Arm64
}
