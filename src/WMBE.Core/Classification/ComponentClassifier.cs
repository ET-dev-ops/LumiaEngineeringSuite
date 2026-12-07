using Wmbe.Core.Models;

namespace Wmbe.Core.Classification;

/// <summary>Outcome of classifying a single component — always carries its evidence.</summary>
public readonly record struct Classification(
    ComponentCategory Category,
    RiskLevel Risk,
    Reversibility Reversible,
    SupportStatus Support,
    string Evidence);

/// <summary>
/// Evidence-based component classifier (Module B rule). It applies a curated rule set of
/// well-known Windows identifiers. Anything it does not recognise is left <c>Unknown</c> with
/// an explicit note — WMBE never guesses that an unrecognised component is safe to remove, and
/// never fabricates dependencies.
/// </summary>
public static class ComponentClassifier
{
    private sealed record Rule(string Match, ComponentCategory Category, RiskLevel Risk,
        Reversibility Reversible, SupportStatus Support, string Evidence);

    // Ordered most-specific first. Matching is case-insensitive substring on the identifier.
    private static readonly Rule[] Rules =
    {
        // --- Application platform runtime: removing these breaks native/store apps ---
        new("Microsoft.WindowsStore",        ComponentCategory.ApplicationPlatform, RiskLevel.High,     Reversibility.PartiallyReversible, SupportStatus.Unsupported,  "Microsoft Store client. Native app acquisition/update depends on it; removal is unsupported and hard to reverse."),
        new("DesktopAppInstaller",           ComponentCategory.ApplicationPlatform, RiskLevel.High,     Reversibility.Reversible,          SupportStatus.Experimental, "App Installer / winget host. Removing it breaks MSIX install flows."),
        new("VCLibs",                        ComponentCategory.ApplicationPlatform, RiskLevel.Critical, Reversibility.Reversible,          SupportStatus.Unsupported,  "Visual C++ UWP runtime framework package; many apps declare it as a dependency."),
        new("NET.Native.Framework",          ComponentCategory.ApplicationPlatform, RiskLevel.Critical, Reversibility.Reversible,          SupportStatus.Unsupported,  ".NET Native runtime framework package; depended on by UWP apps."),
        new("NET.Native.Runtime",            ComponentCategory.ApplicationPlatform, RiskLevel.Critical, Reversibility.Reversible,          SupportStatus.Unsupported,  ".NET Native runtime framework package; depended on by UWP apps."),
        new("UI.Xaml",                       ComponentCategory.ApplicationPlatform, RiskLevel.Critical, Reversibility.Reversible,          SupportStatus.Unsupported,  "WinUI (XAML) framework package; depended on by modern apps incl. the Store."),

        // --- Essential / security / core experience ---
        new("SecHealthUI",                   ComponentCategory.Essential,     RiskLevel.Critical, Reversibility.Irreversible,       SupportStatus.Unsupported,  "Windows Security UI. Security-critical; removal unsupported."),
        new("Microsoft.Windows.ShellExperienceHost", ComponentCategory.WindowsCore, RiskLevel.Critical, Reversibility.Irreversible, SupportStatus.Unsupported, "Shell experience host; core to the desktop shell."),
        new("Microsoft.Windows.StartMenuExperienceHost", ComponentCategory.WindowsCore, RiskLevel.Critical, Reversibility.Irreversible, SupportStatus.Unsupported, "Start menu host; core shell component."),
        new("Microsoft.UI.Xaml.CBS",         ComponentCategory.WindowsCore,   RiskLevel.High,     Reversibility.Reversible,         SupportStatus.Unsupported,  "Shell XAML component."),
        new("Microsoft.AAD.BrokerPlugin",    ComponentCategory.WindowsCore,   RiskLevel.High,     Reversibility.PartiallyReversible,SupportStatus.Unsupported,  "Entra/AAD auth broker; sign-in flows depend on it."),
        new("Microsoft.AccountsControl",     ComponentCategory.WindowsCore,   RiskLevel.High,     Reversibility.PartiallyReversible,SupportStatus.Unsupported,  "Account management UI used by sign-in."),
        new("Microsoft.Windows.CloudExperienceHost", ComponentCategory.WindowsCore, RiskLevel.High, Reversibility.Irreversible,    SupportStatus.Unsupported,  "OOBE/cloud experience host; needed for setup and some flows."),

        // --- Hardware dependency ---
        new("Hello.Face",                    ComponentCategory.HardwareDependency, RiskLevel.Medium, Reversibility.Reversible,     SupportStatus.Supported,    "Windows Hello face recognition; only useful with an IR camera."),

        // --- Desktop experience candidates for a mobile build ---
        new("Microsoft.Windows.Photos",      ComponentCategory.DesktopExperience, RiskLevel.Medium, Reversibility.Reversible,      SupportStatus.Supported,    "Photos app. Default image viewer; a mobile shell may substitute its own."),
        new("MicrosoftWindows.Client.WebExperience", ComponentCategory.DesktopExperience, RiskLevel.Medium, Reversibility.Reversible, SupportStatus.Experimental, "Widgets web experience; desktop-oriented."),
        new("Microsoft.WindowsTerminal",     ComponentCategory.DesktopExperience, RiskLevel.Low,    Reversibility.Reversible,      SupportStatus.Supported,    "Windows Terminal; developer/desktop tool."),
        new("Microsoft.MicrosoftEdge",       ComponentCategory.DesktopExperience, RiskLevel.High,   Reversibility.PartiallyReversible, SupportStatus.Unsupported, "Edge/WebView2; many components embed WebView2 — treat with care."),

        // --- Optional consumer apps (mobile candidates for removal) ---
        new("Xbox",                          ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Xbox/gaming consumer app; removable and reinstallable from Store."),
        new("GamingApp",                     ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Xbox gaming app; removable, reinstallable."),
        new("GameBar",                       ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Game Bar overlay; removable, reinstallable."),
        new("BingNews",                      ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Bing News consumer app."),
        new("BingWeather",                   ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Bing Weather consumer app."),
        new("BingSearch",                    ComponentCategory.Optional, RiskLevel.Medium, Reversibility.Reversible, SupportStatus.Experimental, "Web search integration; may affect Start search UX."),
        new("Clipchamp",                     ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Clipchamp video editor consumer app."),
        new("Todos",                         ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Microsoft To Do consumer app."),
        new("PowerAutomate",                 ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Power Automate Desktop consumer app."),
        new("Teams",                         ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Teams consumer client."),
        new("YourPhone",                     ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Phone Link consumer app."),
        new("Microsoft.People",              ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "People consumer app."),
        new("SolitaireCollection",           ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Solitaire consumer game."),
        new("ZuneMusic",                     ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Media Player (music) consumer app."),
        new("ZuneVideo",                     ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Movies & TV consumer app."),
        new("FeedbackHub",                   ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Feedback Hub consumer app."),
        new("GetHelp",                       ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Get Help consumer app."),
        new("Getstarted",                    ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Tips/Get Started consumer app."),
        new("MixedReality",                  ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Mixed Reality Portal; irrelevant on a phone."),
        new("StickyNotes",                   ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Sticky Notes consumer app."),
        new("OneNote",                       ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "OneNote consumer app."),
        new("SkypeApp",                      ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Skype consumer app."),
        new("WindowsMaps",                   ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Maps consumer app."),
        new("Wallet",                        ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Wallet consumer app."),
        new("QuickAssist",                   ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Quick Assist remote help capability."),
        new("OpenSSH.Client",                ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "OpenSSH client capability."),

        // --- Legacy ---
        new("SMB1Protocol",                  ComponentCategory.Legacy, RiskLevel.Low,  Reversibility.Reversible, SupportStatus.Supported,  "SMBv1 legacy protocol; deprecated and insecure."),
        new("WorkFolders-Client",            ComponentCategory.Legacy, RiskLevel.Low,  Reversibility.Reversible, SupportStatus.Supported,  "Work Folders client; enterprise legacy feature."),
        new("Internet-Explorer",             ComponentCategory.Legacy, RiskLevel.Medium,Reversibility.Reversible, SupportStatus.Supported, "Internet Explorer mode/legacy."),

        // --- Optional features commonly irrelevant to a phone ---
        new("Printing",                      ComponentCategory.Optional, RiskLevel.Low, Reversibility.Reversible, SupportStatus.Supported, "Printing feature; low value on a phone build."),
        new("MediaPlayback",                 ComponentCategory.DesktopExperience, RiskLevel.High, Reversibility.Reversible, SupportStatus.Experimental, "Media foundation/playback; many apps depend on it — evaluate carefully."),
        new("WindowsMediaPlayer",            ComponentCategory.DesktopExperience, RiskLevel.Medium, Reversibility.Reversible, SupportStatus.Supported, "Legacy Windows Media Player feature."),
        new("NetFx3",                        ComponentCategory.ApplicationPlatform, RiskLevel.Medium, Reversibility.Reversible, SupportStatus.Supported, ".NET Framework 3.5; some legacy apps depend on it."),
    };

    public static Classification Classify(string identifier, ComponentType type)
    {
        if (!string.IsNullOrWhiteSpace(identifier))
        {
            foreach (var r in Rules)
            {
                if (identifier.Contains(r.Match, StringComparison.OrdinalIgnoreCase))
                    return new Classification(r.Category, r.Risk, r.Reversible, r.Support, r.Evidence);
            }
        }

        // Unmatched — honest default.
        var note = type switch
        {
            ComponentType.OptionalFeature => "No classification rule matched this optional feature; left UNKNOWN pending evidence.",
            ComponentType.Capability      => "No classification rule matched this capability; left UNKNOWN pending evidence.",
            ComponentType.Package         => "System package with no matching rule; left UNKNOWN. Packages are frequently load-bearing — do not remove without dependency evidence.",
            _                             => "No classification rule matched; left UNKNOWN pending evidence."
        };
        return new Classification(ComponentCategory.Unknown, RiskLevel.Unknown, Reversibility.Unknown, SupportStatus.Unknown, note);
    }
}
