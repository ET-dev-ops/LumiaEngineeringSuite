using System.Collections.ObjectModel;
using Wmbe.App.Mvvm;

namespace Wmbe.App.ViewModels;

/// <summary>One large card on the startup landing page.</summary>
public sealed class LandingCard
{
    public LandingCard(string title, string glyph, string description, string features,
                       string navKey, Action<string> navigate)
    {
        Title = title;
        Glyph = glyph;
        Description = description;
        Features = features;
        OpenCommand = new RelayCommand(() => navigate(navKey));
    }

    public string Title { get; }
    public string Glyph { get; }
    public string Description { get; }
    public string Features { get; }
    public RelayCommand OpenCommand { get; }
}

/// <summary>
/// Startup landing page: six large cards dividing the suite into its major engineering areas.
/// The user chooses what to do first rather than being dropped into a dense dashboard.
/// </summary>
public sealed class LandingViewModel : PageViewModel
{
    public LandingViewModel(AppServices s) : base(s, "Home", "")
    {
        NavKey = "home";
        Group = "Home";

        void Go(string key) => S.NavigateToKey?.Invoke(key);

        Cards = new ObservableCollection<LandingCard>
        {
            new("Lumia Device Management", "",
                "Connect, inspect, manage and recover Lumia devices.",
                "Detect devices · model / RM / firmware · connection & bootloader state · device info · recovery",
                "devices", Go),

            new("Windows ARM Deployment", "",
                "Deploy Windows on ARM to compatible Lumia hardware.",
                "Guided workflow · storage & partition inspection · staged deploy · boot config · validation",
                "deployment", Go),

            new("Windows Image Engineering", "",
                "Build and customize Windows ARM64 images for Windows 11 Mobile.",
                "Import ISO/WIM · analyze components, services, drivers · optimize · integrate · build & export",
                "imageEngineering", Go),

            new("Driver Management", "",
                "Manage, inspect, analyze and integrate Lumia ARM64 drivers.",
                "Choose driver source · scan INF/SYS · ARM64 & hardware IDs · compatibility · integration manifest",
                "drivers", Go),

            new("Reverse Engineering Lab", "",
                "Investigate Lumia firmware, Windows drivers and hardware implementations.",
                "FFU explorer · PE / INF / SYS analysis · ARM64 detection · binary compare · tool integration",
                "relab", Go),

            new("Device Diagnostics & Recovery", "",
                "Diagnose deployment problems and recover Lumia devices.",
                "Deployment log viewer · boot-failure analysis · partition inspection · compare runs · recovery",
                "diagnostics", Go),

            new("Recover a Bricked Phone", "",
                "Bring a dead or boot-looping Lumia 950 / 950 XL back to Windows 10 Mobile.",
                "Emergency (9008) or flash mode · firmware cross-checks · thor2 emergency + FFU flash · boot verified",
                "recovery", Go),
        };
    }

    public ObservableCollection<LandingCard> Cards { get; }
}
