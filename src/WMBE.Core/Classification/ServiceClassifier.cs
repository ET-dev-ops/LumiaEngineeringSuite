using Wmbe.Core.Models;

namespace Wmbe.Core.Classification;

/// <summary>
/// Baseline, evidence-based service recommendation (Module C). It is deliberately
/// conservative: graphics, audio, networking, Plug and Play, power, security and app-compat
/// services are preserved, per the project brief. Anything not on a curated list defaults to
/// <c>Investigate</c> — never to a removal recommendation.
/// </summary>
public static class ServiceClassifier
{
    // Services whose loss breaks core OS functionality. Always preserved.
    private static readonly HashSet<string> Essential = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs","RpcEptMapper","DcomLaunch","LSM","BrokerInfrastructure","SystemEventsBroker",
        "CoreMessagingRegistrar","Power","PlugPlay","Winmgmt","EventLog","ProfSvc","gpsvc",
        "Schedule","SamSs","CryptSvc","Dcomlaunch","UserManager","Themes","TimeBrokerSvc",
        "nsi","Dhcp","Dnscache","NlaSvc","netprofm","Netman","DPS","StateRepository",
        "TextInputManagement","WpnService","SystemEventsBroker","Appinfo"
    };

    // Security services. Always preserved.
    private static readonly HashSet<string> Security = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend","SecurityHealthService","wscsvc","mpssvc","BFE","SgrmBroker","Sense","wuauserv"
    };

    // Hardware-functionality services. Preserved, and flagged HardwareRelated.
    private static readonly HashSet<string> Hardware = new(StringComparer.OrdinalIgnoreCase)
    {
        "Audiosrv","AudioEndpointBuilder","BthAvctpSvc","bthserv","BluetoothUserService",
        "Wlansvc","WwanSvc","PhoneSvc","CellularTime","WpcMonSvc","SensorService",
        "SensrSvc","SensorDataService","DeviceAssociationService","DeviceInstall","DsmSvc",
        "UmRdpService","HidServe","hidserv","GraphicsPerfSvc","FrameServer","DisplayEnhancementService",
        "StorSvc","UserDataSvc","UnistoreSvc","WpnUserService","WwanSvc"
    };

    // Known-optional services a lightweight/mobile build may test disabling. Never auto-disabled.
    private static readonly Dictionary<string, string> Optional = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DiagTrack"]        = "Connected User Experiences and Telemetry. Disabling reduces background telemetry.",
        ["dmwappushservice"] = "WAP Push message routing used by telemetry/MDM. Often disabled on lean builds.",
        ["XblAuthManager"]   = "Xbox Live auth; irrelevant without Xbox apps.",
        ["XblGameSave"]      = "Xbox Live game save; irrelevant without Xbox apps.",
        ["XboxGipSvc"]       = "Xbox accessory management; irrelevant on a phone.",
        ["XboxNetApiSvc"]    = "Xbox Live networking; irrelevant without Xbox apps.",
        ["MapsBroker"]       = "Downloaded Maps manager; only needed by the Maps app.",
        ["RetailDemo"]       = "Retail demo mode; never needed on a real device.",
        ["Fax"]              = "Fax service; irrelevant on a phone.",
        ["RemoteRegistry"]   = "Remote registry access; off by default, keep disabled.",
        ["WSearch"]          = "Windows Search indexer; desktop-oriented, costs RAM/IO. Evaluate for mobile.",
        ["SysMain"]          = "SysMain (prefetch/superfetch). Debated on low-RAM devices; test both ways.",
        ["PrintNotify"]      = "Printer notifications; low value on a phone.",
        ["Spooler"]          = "Print spooler; printing is low value on a phone (but some apps probe it).",
        ["WbioSrvc"]         = "Biometric service; only if biometric hardware is unused.",
        ["lfsvc"]            = "Geolocation service; disable only if location is not required.",
        ["WalletService"]    = "Wallet; only needed by the Wallet app.",
    };

    public static (bool hardwareRelated, RecommendationAction action, RiskLevel risk, string reason) Classify(string serviceName)
    {
        if (Essential.Contains(serviceName))
            return (false, RecommendationAction.Preserve, RiskLevel.Critical,
                "Core operating-system service; removing/disabling it destabilises Windows.");

        if (Security.Contains(serviceName))
            return (false, RecommendationAction.Preserve, RiskLevel.Critical,
                "Security-related service; preserved to avoid weakening protections.");

        if (Hardware.Contains(serviceName))
            return (true, RecommendationAction.Preserve, RiskLevel.High,
                "Backs hardware functionality (audio/display/radio/sensor/storage); preserved per hardware-safety policy.");

        if (Optional.TryGetValue(serviceName, out var reason))
            return (false, RecommendationAction.DisableUnderTesting, RiskLevel.Low, reason);

        return (false, RecommendationAction.Investigate, RiskLevel.Unknown,
            "No classification rule matched; investigate dependencies before any change.");
    }
}
