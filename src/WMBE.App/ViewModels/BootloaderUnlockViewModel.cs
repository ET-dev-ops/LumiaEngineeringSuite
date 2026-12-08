using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Bootloader &amp; Unlocking (Module 2) — the honest front-end for <see cref="BootloaderUnlockEngine"/>
/// and <see cref="RootAccessEngine"/>. It assesses whether a specific unit's unlock prerequisites are
/// met (identified model + a model-matched signed loader + matched patch definitions) and reports the
/// risks and recovery path. LES ships none of the unlock resources (they depend on a bootloader
/// vulnerability and signed, model/firmware-specific binaries), so when anything is missing the unlock
/// is <b>blocked, not attempted blind</b>. The destructive on-device unlock runs over the USB flash
/// transport, which is not yet hardware-verified; this page prepares and authorizes it and shows the
/// exact confirmation phrase, but never claims an unlock succeeded without on-device verification.
/// </summary>
public sealed class BootloaderUnlockViewModel : PageViewModel
{
    public BootloaderUnlockViewModel(AppServices s) : base(s, "Bootloader & Unlock", "")
    {
        Group = "Bootloader & Unlock";
        NavKey = "bootloaderUnlock";

        foreach (var m in LumiaModelCatalog.All) Models.Add(m);
        // Follow the phone LES detects app-wide (950 vs 950 XL); fall back to the last-seen model, then 950 XL.
        _selectedModel = S.Phone.ConfirmedModel
            ?? LumiaModelCatalog.ByProductCode(S.Config.LastPhoneRm)
            ?? LumiaModelCatalog.Lumia950Xl;
        _deviceInFlashMode = S.Phone.FlashPhone is not null;

        BrowseLoaderCommand = new RelayCommand(BrowseLoader);
        BrowsePatchesCommand = new RelayCommand(BrowsePatches);
        AssessCommand = new RelayCommand(Assess, () => SelectedModel is not null);

        _relockFfuPath = S.Config.RelockFfuPath;
        RefreshRelockCommand = new AsyncRelayCommand(RefreshRelockAsync);
        BrowseRelockFfuCommand = new RelayCommand(BrowseRelockFfu);
        BrowseWpinternalsCommand = new RelayCommand(BrowseWpinternals);
        LaunchWpinternalsCommand = new AsyncRelayCommand(LaunchWpinternalsAsync,
            () => Relock is { CanLaunch: true } && !WpinternalsRunning);
        VerifyRelockCommand = new AsyncRelayCommand(VerifyRelockAsync, () => RelockLaunched);

        _unlockProfileFfuPath = S.Config.UnlockProfileFfuPath;
        _unlockDonorFfuPath = S.Config.UnlockDonorFfuPath;
        RefreshUnlockCommand = new AsyncRelayCommand(RefreshUnlockAsync);
        BrowseUnlockProfileCommand = new RelayCommand(BrowseUnlockProfile);
        BrowseUnlockDonorCommand = new RelayCommand(BrowseUnlockDonor);
        LaunchUnlockWpCommand = new AsyncRelayCommand(LaunchUnlockWpAsync,
            () => UnlockLaunch is { CanLaunch: true } && !WpinternalsRunning);
        VerifyUnlockCommand = new AsyncRelayCommand(VerifyUnlockAsync, () => UnlockLaunched);

        // Native unlock (LES, no WPinternals launch)
        _nativeProfileFfuPath = S.Config.UnlockProfileFfuPath;
        _nativeDonorFfuPath = S.Config.UnlockDonorFfuPath;
        AssessNativeCommand = new AsyncRelayCommand(AssessNativeAsync);
        // Enable only when the assessment says it can proceed AND the exact confirmation token is typed —
        // the same gate the engine enforces (NativeBootloaderUnlockEngine.RunAsync: CanProceed + trimmed
        // ordinal token match). AsyncRelayCommand doesn't auto-requery, so every input below raises it.
        RunNativeCommand = new AsyncRelayCommand(RunNativeAsync,
            () => NativeAssessment is { CanProceed: true }
                  && string.Equals(NativeToken?.Trim(), RequiredNativeToken, StringComparison.Ordinal));
        BrowseNativeProfileCommand = new RelayCommand(BrowseNativeProfile);
        BrowseNativeDonorCommand = new RelayCommand(BrowseNativeDonor);
        BrowseNativeEmergencyCommand = new RelayCommand(BrowseNativeEmergency);

        // Subscribe last, so every command FollowPhone touches already exists when a phone event fires.
        S.Phone.Changed += FollowPhone;
    }

    /// <summary>Follows the phone LES detects app-wide. When the phone names its model (950 vs 950 XL, from the
    /// flash app's platform ID in flash mode), every card and the native confirmation token track it.</summary>
    private void FollowPhone()
    {
        if (S.Phone.ConfirmedModel is { } m)
        {
            var match = Models.FirstOrDefault(x => x.Id == m.Id);
            if (match is not null && !ReferenceEquals(SelectedModel, match)) SelectedModel = match;
        }
        DeviceInFlashMode = S.Phone.FlashPhone is not null;
        OnPropertyChanged(nameof(DetectedPhoneText));
        OnPropertyChanged(nameof(RequiredNativeToken));
        RunNativeCommand.RaiseCanExecuteChanged();
    }

    /// <summary>The phone LES detects app-wide right now, shown on this page so it's clear which unit the
    /// cards and the confirmation token refer to.</summary>
    public string DetectedPhoneText => S.Phone.Primary is { } p
        ? $"{p.Headline} — {p.ModeText}"
        : S.Phone.HasPhone ? "Several phones connected — connect one at a time to identify it."
        : "No phone connected.";

    public ObservableCollection<LumiaModelDescriptor> Models { get; } = new();

    private LumiaModelDescriptor? _selectedModel;
    public LumiaModelDescriptor? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (!SetProperty(ref _selectedModel, value)) return;
            AssessCommand.RaiseCanExecuteChanged();
            OnPropertyChanged(nameof(RequiredUnlockToken));
            Report = null; OnPropertyChanged(nameof(HasReport));
        }
    }

    /// <summary>Whether a phone is currently readable in flash mode. Without a live readout this is a
    /// user-asserted precondition; the real readout happens on the connected device.</summary>
    private bool _deviceInFlashMode;
    public bool DeviceInFlashMode
    {
        get => _deviceInFlashMode;
        set => SetProperty(ref _deviceInFlashMode, value);
    }

    private string _loaderPath = "";
    public string LoaderPath { get => _loaderPath; set => SetProperty(ref _loaderPath, value); }

    private string _patchesPath = "";
    public string PatchesPath { get => _patchesPath; set => SetProperty(ref _patchesPath, value); }

    public RelayCommand BrowseLoaderCommand { get; }
    public RelayCommand BrowsePatchesCommand { get; }
    public RelayCommand AssessCommand { get; }

    private UnlockRequirementsReport? _report;
    public UnlockRequirementsReport? Report { get => _report; private set => SetProperty(ref _report, value); }
    public bool HasReport => Report is not null;

    public ObservableCollection<string> Satisfied { get; } = new();
    public ObservableCollection<string> Missing { get; } = new();
    public ObservableCollection<string> Risks { get; } = new();
    public ObservableCollection<string> Recovery { get; } = new();

    public string RequiredUnlockToken => SelectedModel is null
        ? ""
        : UnlockRunResult.RequiredConfirmationToken(SelectedModel.Id);

    private void BrowseLoader()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the model-matched signed unlock/engineering loader (read-only)",
            Filter = "Loader / boot images (*.bin;*.mbn;*.ffu;*.img)|*.bin;*.mbn;*.ffu;*.img|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) LoaderPath = dlg.FileName;
    }

    private void BrowsePatches()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the model/firmware-matched patch definitions (read-only)",
            Filter = "Patch definitions (*.json;*.xml;*.txt)|*.json;*.xml;*.txt|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) PatchesPath = dlg.FileName;
    }

    private void Assess()
    {
        if (SelectedModel is null) return;

        var device = new FlashDeviceInfo
        {
            Ok = DeviceInFlashMode,
            Error = DeviceInFlashMode ? null : "No phone asserted to be in flash mode.",
            GuessedModel = DeviceInFlashMode ? SelectedModel.Id : LumiaModelId.Unknown,
            ProductCode = DeviceInFlashMode ? SelectedModel.ProductCodes.FirstOrDefault() : null
        };

        var resources = new UnlockResourceSet
        {
            LoaderPath = string.IsNullOrWhiteSpace(LoaderPath) ? null : LoaderPath,
            PatchDefinitionsPath = string.IsNullOrWhiteSpace(PatchesPath) ? null : PatchesPath,
            // LES ships no validator for third-party loaders, so validation is never asserted here — the
            // report will correctly list it as a missing prerequisite.
            LoaderValidated = false
        };

        var report = BootloaderUnlockEngine.AssessRequirements(device, resources);
        Report = report;

        Fill(Satisfied, report.Satisfied);
        Fill(Missing, report.Missing);
        Fill(Risks, report.Risks);
        Fill(Recovery, report.Recovery);

        OnPropertyChanged(nameof(HasReport));
        Status = report.Summary;
        S.Log.Info("Unlock", report.CanProceed
            ? "Unlock prerequisites satisfied (still gated by on-device verification)."
            : $"Unlock blocked — {report.Missing.Count} prerequisite(s) missing.");
    }

    private static void Fill(ObservableCollection<string> target, IEnumerable<string> source)
    {
        target.Clear();
        foreach (var s in source) target.Add(s);
    }

    // ===================================== Relock (via WPinternals) =======================================
    //
    // LES does not relock the phone itself — WPinternals' relock writes partitions through its Spec B
    // custom-flash exploit, which LES does not reproduce (docs/features/LUMIA_RELOCK.md). This section reads
    // the phone's current lock state, launches WPinternals' own relock, and then verifies the result on the
    // device. While WPinternals runs, LES stops talking to the phone (LumiaUefi.Suspended), and LES never
    // closes WPinternals for the user.

    private RelockAssessment? _relock;
    public RelockAssessment? Relock { get => _relock; private set { SetProperty(ref _relock, value); OnPropertyChanged(nameof(HasRelock)); } }
    public bool HasRelock => Relock is not null;

    public ObservableCollection<string> RelockSteps { get; } = new();
    public ObservableCollection<string> RelockBlockers { get; } = new();

    private string _relockFfuPath;
    public string RelockFfuPath
    {
        get => _relockFfuPath;
        set
        {
            if (!SetProperty(ref _relockFfuPath, value)) return;
            S.Config.RelockFfuPath = value ?? "";
            RebuildRelock();
        }
    }

    private string _relockStatus = "";
    public string RelockStatus { get => _relockStatus; private set => SetProperty(ref _relockStatus, value); }

    private bool _wpinternalsRunning;
    public bool WpinternalsRunning { get => _wpinternalsRunning; private set { if (SetProperty(ref _wpinternalsRunning, value)) LaunchWpinternalsCommand.RaiseCanExecuteChanged(); } }

    private bool _relockLaunched;
    public bool RelockLaunched { get => _relockLaunched; private set { if (SetProperty(ref _relockLaunched, value)) VerifyRelockCommand.RaiseCanExecuteChanged(); } }

    private RelockVerdict? _verdict;
    public RelockVerdict? Verdict { get => _verdict; private set { SetProperty(ref _verdict, value); OnPropertyChanged(nameof(HasVerdict)); } }
    public bool HasVerdict => Verdict is not null;

    public AsyncRelayCommand RefreshRelockCommand { get; }
    public RelayCommand BrowseRelockFfuCommand { get; }
    public RelayCommand BrowseWpinternalsCommand { get; }
    public AsyncRelayCommand LaunchWpinternalsCommand { get; }
    public AsyncRelayCommand VerifyRelockCommand { get; }

    // What the last read saw, so the FFU/path can be re-rendered without poking the phone again.
    private LumiaUefiInfo? _lastInfo;
    private bool _lastConnected;

    /// <summary>Reads the phone's current state and whether WPinternals is available, and builds the plan.</summary>
    private async Task RefreshRelockAsync()
    {
        // If WPinternals has closed, release the phone again so LES can read it.
        if (!WpinternalsLocator.IsRunning(Thor2Locator.RunningProcessNames()) && S.LumiaUefi.Suspended)
            S.LumiaUefi.Suspended = false;

        RelockStatus = "Reading the phone…";
        _lastInfo = await S.LumiaUefi.ReadInfoAsync();
        _lastConnected = S.Phone.HasPhone;
        RebuildRelock();
        RelockStatus = Relock?.Headline ?? "";
    }

    /// <summary>Rebuilds the assessment from the last read plus the current FFU/WPinternals paths (no USB I/O).</summary>
    private void RebuildRelock()
    {
        var wp = WpinternalsLocator.Locate(S.Config.WpinternalsOverridePath);
        var running = Thor2Locator.RunningProcessNames();
        WpinternalsRunning = WpinternalsLocator.IsRunning(running);

        var info = _lastInfo is { Ok: true } ? _lastInfo : null;
        var assessment = RelockPlanner.Assess(info, _lastConnected, wp, running,
            string.IsNullOrWhiteSpace(RelockFfuPath) ? null : RelockFfuPath);

        Relock = assessment;
        Fill(RelockSteps, assessment.Steps);
        Fill(RelockBlockers, assessment.Blockers);
        LaunchWpinternalsCommand.RaiseCanExecuteChanged();
    }

    private void BrowseRelockFfu()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the phone's stock/profile FFU (read-only)",
            Filter = "Full flash update (*.ffu)|*.ffu|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) RelockFfuPath = dlg.FileName;
    }

    private void BrowseWpinternals()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select WPinternals.exe",
            Filter = "WPinternals (WPinternals.exe)|WPinternals.exe;WPInternals.exe|Executables (*.exe)|*.exe"
        };
        if (dlg.ShowDialog() == true)
        {
            S.Config.WpinternalsOverridePath = dlg.FileName;
            RebuildRelock();
        }
    }

    /// <summary>Launches WPinternals (its relock is GUI-only) after LES lets go of the phone. Never kills it.</summary>
    private async Task LaunchWpinternalsAsync()
    {
        var wp = Relock?.Wpinternals;
        if (Relock is not { CanLaunch: true } || wp?.Path is null) return;

        // Hand the phone to WPinternals: stop LES's own queries and let any in-flight one release the USB handle.
        S.LumiaUefi.Suspended = true;
        for (int i = 0; i < 50 && S.LumiaUefi.IsBusy; i++) await Task.Delay(100);
        if (S.LumiaUefi.IsBusy)
        {
            S.LumiaUefi.Suspended = false;
            RelockStatus = "Phone Info is still talking to the phone. Wait a moment and try again.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(wp.Path) { UseShellExecute = true });
            RelockLaunched = true;
            WpinternalsRunning = true;
            Verdict = null;
            RelockStatus = "WPinternals launched. Do the relock there, then close WPinternals and click \"Verify on phone\".";
            S.Log.Info("Relock", $"Launched WPinternals ({wp.Version}) for a relock; LES suspended its phone access.");
        }
        catch (Exception ex)
        {
            S.LumiaUefi.Suspended = false;
            RelockStatus = "Couldn't launch WPinternals: " + ex.Message;
            S.Log.Error("Relock", "Launch failed: " + ex.Message);
        }
    }

    /// <summary>After the user relocks in WPinternals and closes it, re-reads the phone and judges the result.</summary>
    private async Task VerifyRelockAsync()
    {
        if (WpinternalsLocator.IsRunning(Thor2Locator.RunningProcessNames()))
        {
            RelockStatus = "WPinternals is still running. Finish the relock and close it, then verify (LES won't close it for you).";
            return;
        }

        S.LumiaUefi.Suspended = false;      // take the phone back
        RelockStatus = "Checking the phone…";
        await S.Phone.RefreshAsync();

        var runningWindows = S.Phone.Phones.Any(p => p.Mode == LumiaConnectionMode.Normal);
        LumiaUefiInfo? flash = null;
        bool stillInFlash = S.Phone.FlashPhone is not null;
        if (stillInFlash)
        {
            flash = await S.LumiaUefi.ReadInfoAsync();
            if (flash is { Ok: true, App: LumiaUefiApp.FlashApp }) { } else flash = null;
        }

        var verdict = RelockPlanner.Verify(flash, runningWindows, stillInFlash);
        Verdict = verdict;
        RelockStatus = verdict.Headline;
        S.Log.Info("Relock", verdict.Ok
            ? "Relock verified on device: " + verdict.Headline
            : "Relock not confirmed: " + verdict.Headline);

        _lastInfo = flash;
        _lastConnected = S.Phone.HasPhone;
        RebuildRelock();
    }

    // ===================================== Unlock (via WPinternals) =======================================
    //
    // LES drives the flow natively but does NOT perform the unlock write itself. On a locked phone that
    // write is WPinternals' UEFI flash-app memory-corruption exploit (docs/features/LUMIA_UNLOCK.md layer 3),
    // which LES does not reproduce — it's device-specific, unreliable, and crashes the phone into EDL
    // between attempts. LES reads the phone's lock state, launches WPinternals' own unlock for that step
    // (suspending its own phone access, never closing WPinternals), and verifies the result on the device.

    private UnlockLaunchAssessment? _unlockLaunch;
    public UnlockLaunchAssessment? UnlockLaunch { get => _unlockLaunch; private set { SetProperty(ref _unlockLaunch, value); OnPropertyChanged(nameof(HasUnlockLaunch)); } }
    public bool HasUnlockLaunch => UnlockLaunch is not null;

    public ObservableCollection<string> UnlockSteps { get; } = new();
    public ObservableCollection<string> UnlockBlockers { get; } = new();

    private string _unlockProfileFfuPath;
    public string UnlockProfileFfuPath
    {
        get => _unlockProfileFfuPath;
        set { if (SetProperty(ref _unlockProfileFfuPath, value)) { S.Config.UnlockProfileFfuPath = value ?? ""; RebuildUnlock(); } }
    }

    private string _unlockDonorFfuPath;
    public string UnlockDonorFfuPath
    {
        get => _unlockDonorFfuPath;
        set { if (SetProperty(ref _unlockDonorFfuPath, value)) { S.Config.UnlockDonorFfuPath = value ?? ""; RebuildUnlock(); } }
    }

    private string _unlockStatus = "";
    public string UnlockStatus { get => _unlockStatus; private set => SetProperty(ref _unlockStatus, value); }

    private bool _unlockLaunched;
    public bool UnlockLaunched { get => _unlockLaunched; private set { if (SetProperty(ref _unlockLaunched, value)) VerifyUnlockCommand.RaiseCanExecuteChanged(); } }

    private UnlockVerdict? _unlockVerdict;
    public UnlockVerdict? UnlockVerdict { get => _unlockVerdict; private set { SetProperty(ref _unlockVerdict, value); OnPropertyChanged(nameof(HasUnlockVerdict)); } }
    public bool HasUnlockVerdict => UnlockVerdict is not null;

    public AsyncRelayCommand RefreshUnlockCommand { get; }
    public RelayCommand BrowseUnlockProfileCommand { get; }
    public RelayCommand BrowseUnlockDonorCommand { get; }
    public AsyncRelayCommand LaunchUnlockWpCommand { get; }
    public AsyncRelayCommand VerifyUnlockCommand { get; }

    /// <summary>Reads the phone's current state and whether WPinternals is available, and builds the unlock plan.</summary>
    private async Task RefreshUnlockAsync()
    {
        if (!WpinternalsLocator.IsRunning(Thor2Locator.RunningProcessNames()) && S.LumiaUefi.Suspended)
            S.LumiaUefi.Suspended = false;

        UnlockStatus = "Reading the phone…";
        _lastInfo = await S.LumiaUefi.ReadInfoAsync();
        _lastConnected = S.Phone.HasPhone;
        RebuildUnlock();
        RebuildRelock(); // keep the relock card consistent with the same read
        UnlockStatus = UnlockLaunch?.Headline ?? "";
    }

    /// <summary>Rebuilds the unlock assessment from the last read plus the current FFU/WPinternals paths (no USB I/O).</summary>
    private void RebuildUnlock()
    {
        var wp = WpinternalsLocator.Locate(S.Config.WpinternalsOverridePath);
        var running = Thor2Locator.RunningProcessNames();
        WpinternalsRunning = WpinternalsLocator.IsRunning(running);

        var info = _lastInfo is { Ok: true } ? _lastInfo : null;
        var assessment = UnlockLaunchPlanner.Assess(info, _lastConnected, wp, running,
            string.IsNullOrWhiteSpace(UnlockProfileFfuPath) ? null : UnlockProfileFfuPath,
            string.IsNullOrWhiteSpace(UnlockDonorFfuPath) ? null : UnlockDonorFfuPath);

        UnlockLaunch = assessment;
        Fill(UnlockSteps, assessment.Steps);
        Fill(UnlockBlockers, assessment.Blockers);
        LaunchUnlockWpCommand.RaiseCanExecuteChanged();
    }

    private void BrowseUnlockProfile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the phone's own stock/profile FFU (read-only)",
            Filter = "Full flash update (*.ffu)|*.ffu|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) UnlockProfileFfuPath = dlg.FileName;
    }

    private void BrowseUnlockDonor()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a donor FFU with a WPinternals-supported OS build (read-only)",
            Filter = "Full flash update (*.ffu)|*.ffu|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) UnlockDonorFfuPath = dlg.FileName;
    }

    /// <summary>Launches WPinternals (its unlock is GUI-only) after LES lets go of the phone. Never kills it.</summary>
    private async Task LaunchUnlockWpAsync()
    {
        var wp = UnlockLaunch?.Wpinternals;
        if (UnlockLaunch is not { CanLaunch: true } || wp?.Path is null) return;

        // Hand the phone to WPinternals: stop LES's own queries and let any in-flight one release the USB handle.
        S.LumiaUefi.Suspended = true;
        for (int i = 0; i < 50 && S.LumiaUefi.IsBusy; i++) await Task.Delay(100);
        if (S.LumiaUefi.IsBusy)
        {
            S.LumiaUefi.Suspended = false;
            UnlockStatus = "Phone Info is still talking to the phone. Wait a moment and try again.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(wp.Path) { UseShellExecute = true });
            UnlockLaunched = true;
            WpinternalsRunning = true;
            UnlockVerdict = null;
            UnlockStatus = "WPinternals launched. Do the unlock there, then close WPinternals and click \"Verify on phone\".";
            S.Log.Info("Unlock", $"Launched WPinternals ({wp.Version}) for an unlock; LES suspended its phone access.");
        }
        catch (Exception ex)
        {
            S.LumiaUefi.Suspended = false;
            UnlockStatus = "Couldn't launch WPinternals: " + ex.Message;
            S.Log.Error("Unlock", "Launch failed: " + ex.Message);
        }
    }

    /// <summary>After the user unlocks in WPinternals and closes it, re-reads the phone and judges the result.</summary>
    private async Task VerifyUnlockAsync()
    {
        if (WpinternalsLocator.IsRunning(Thor2Locator.RunningProcessNames()))
        {
            UnlockStatus = "WPinternals is still running. Finish the unlock and close it, then verify (LES won't close it for you).";
            return;
        }

        S.LumiaUefi.Suspended = false;      // take the phone back
        UnlockStatus = "Checking the phone…";
        await S.Phone.RefreshAsync();

        var runningWindows = S.Phone.Phones.Any(p => p.Mode == LumiaConnectionMode.Normal);
        LumiaUefiInfo? flash = null;
        bool stillInFlash = S.Phone.FlashPhone is not null;
        if (stillInFlash)
        {
            flash = await S.LumiaUefi.ReadInfoAsync();
            if (flash is { Ok: true, App: LumiaUefiApp.FlashApp }) { } else flash = null;
        }

        var verdict = UnlockLaunchPlanner.Verify(flash, runningWindows, stillInFlash);
        UnlockVerdict = verdict;
        UnlockStatus = verdict.Headline;
        S.Log.Info("Unlock", verdict.Ok
            ? "Unlock verified on device: " + verdict.Headline
            : "Unlock not confirmed: " + verdict.Headline);

        _lastInfo = flash;
        _lastConnected = S.Phone.HasPhone;
        RebuildUnlock();
    }

    // ===================================== NATIVE unlock (LES, no WPinternals launch) ======================
    //
    // Reproduces WPinternals' Spec B bootloader unlock from reverse engineering (docs/features/LUMIA_UNLOCK.md).
    // The full exploit+GPT+patch flow runs natively over the USB flash transport; LES never launches WPinternals
    // for this path, though its assets (SB NV image + PatchDefinitions.xml) are read from the user's install.

    /// <summary>The device view from the last "Check phone &amp; assets" read, reused for the run's pre-flight
    /// so the run assesses the same phone the UI showed (the UEFI read fully parses the NOKV readout).</summary>
    private FlashDeviceInfo? _lastNativeDevice;

    private NativeUnlockAssessment? _nativeAssessment;
    public NativeUnlockAssessment? NativeAssessment { get => _nativeAssessment; private set { SetProperty(ref _nativeAssessment, value); OnPropertyChanged(nameof(HasNativeAssessment)); OnPropertyChanged(nameof(RequiredNativeToken)); RunNativeCommand.RaiseCanExecuteChanged(); } }
    public bool HasNativeAssessment => NativeAssessment is not null;

    private NativeUnlockRunResult? _nativeResult;
    public NativeUnlockRunResult? NativeResult { get => _nativeResult; private set { SetProperty(ref _nativeResult, value); OnPropertyChanged(nameof(HasNativeResult)); } }
    public bool HasNativeResult => NativeResult is not null;

    private string _nativeProfileFfuPath = "";
    public string NativeProfileFfuPath
    {
        get => _nativeProfileFfuPath;
        set { if (SetProperty(ref _nativeProfileFfuPath, value)) S.Config.UnlockProfileFfuPath = value ?? ""; }
    }

    private string _nativeDonorFfuPath = "";
    public string NativeDonorFfuPath
    {
        get => _nativeDonorFfuPath;
        set { if (SetProperty(ref _nativeDonorFfuPath, value)) S.Config.UnlockDonorFfuPath = value ?? ""; }
    }

    private string _nativeEmergencyPath = "";
    public string NativeEmergencyPath
    {
        get => _nativeEmergencyPath;
        set => SetProperty(ref _nativeEmergencyPath, value);
    }

    private string _nativeToken = "";
    public string NativeToken
    {
        get => _nativeToken;
        set { if (SetProperty(ref _nativeToken, value)) RunNativeCommand.RaiseCanExecuteChanged(); }
    }

    private string _nativeStatus = "";
    public string NativeStatus { get => _nativeStatus; private set => SetProperty(ref _nativeStatus, value); }

    public ObservableCollection<string> NativeSatisfied { get; } = new();
    public ObservableCollection<string> NativeMissing { get; } = new();
    public ObservableCollection<string> NativeRisks { get; } = new();
    public ObservableCollection<string> NativeBlockers { get; } = new();
    public ObservableCollection<string> NativeRecovery { get; } = new();

    /// <summary>The exact confirmation phrase for the phone LES detects: the completed assessment's model
    /// first (the fresh on-device read), then the app-wide detected model, then the manual selection.</summary>
    public string RequiredNativeToken
    {
        get
        {
            var model = NativeAssessment?.Model is { } m && m != LumiaModelId.Unknown ? m
                : S.Phone.ConfirmedModel?.Id ?? SelectedModel?.Id ?? LumiaModelId.Unknown;
            return model == LumiaModelId.Unknown ? "" : NativeUnlockRunResult.RequiredConfirmationToken(model);
        }
    }

    public AsyncRelayCommand AssessNativeCommand { get; }
    public AsyncRelayCommand RunNativeCommand { get; }
    public RelayCommand BrowseNativeProfileCommand { get; }
    public RelayCommand BrowseNativeDonorCommand { get; }
    public RelayCommand BrowseNativeEmergencyCommand { get; }

    /// <summary>Builds the native-unlock device view from the UEFI engine's fully-parsed NOKV read: the model
    /// from the chipset/platform ID, the flash-app protocol version, and the bootloader security flags.</summary>
    private static FlashDeviceInfo BuildNativeDevice(LumiaUefiInfo uefiInfo) => new()
    {
        Ok = uefiInfo.Ok,
        ProductCode = uefiInfo.PlatformId,
        GuessedModel = uefiInfo.Model?.Id ?? LumiaModelId.Unknown,
        SecureBootEnabled = uefiInfo.Security?.BootloaderSecure,
        FlashAppProtocolMajor = uefiInfo.ProtocolMajor > 0 ? uefiInfo.ProtocolMajor : null,
        FlashAppProtocolMinor = uefiInfo.ProtocolMajor > 0 ? uefiInfo.ProtocolMinor : null,
        ProtocolVersion = uefiInfo.VersionText
    };

    /// <summary>
    /// Reads the native-unlock assets (the SB secure-boot NV image + PatchDefinitions.xml) from the user's own
    /// WPinternals install, located read-only. LES never <b>launches</b> WPinternals for the native path — it only
    /// reads the asset bytes out of the file. Never throws: when the install (or an asset inside it) can't be read,
    /// the assessment just lists the assets as a missing prerequisite instead of failing outright.
    /// </summary>
    private WpinternalsAssets? TryReadNativeAssets()
    {
        try
        {
            var wp = WpinternalsLocator.Locate(S.Config.WpinternalsOverridePath);
            if (!wp.Found || string.IsNullOrEmpty(wp.Path))
            {
                S.Log.Info("NativeUnlock", "WPinternals install not found — its unlock assets are listed as a prerequisite. LES does not launch WPinternals for the native path.");
                return null;
            }
            var assets = WpinternalsAssetSource.Read(wp.Path);
            S.Log.Info("NativeUnlock", $"Read unlock assets from {wp.Path} (read-only; WPinternals is not launched).");
            return assets;
        }
        catch (Exception ex)
        {
            S.Log.Warn("NativeUnlock", "Couldn't read the WPinternals unlock assets: " + ex.Message);
            return null;
        }
    }

    private async Task AssessNativeAsync()
    {
        NativeStatus = "Reading the phone…";
        try
        {
            var uefiInfo = await S.LumiaUefi.ReadInfoAsync();
            if (uefiInfo is null)
            {
                NativeStatus = "Couldn't read the phone over UEFI — connect it in flash mode and try again.";
                return;
            }
            // Build the device view from the UEFI engine's fully-parsed NOKV read (model from the
            // chipset/platform ID, the flash-app protocol version, and the security flags).
            var device = BuildNativeDevice(uefiInfo);
            _lastNativeDevice = device;
            var assets = TryReadNativeAssets();
            var assessment = NativeBootloaderUnlockEngine.Assess(device, S.Phone.HasPhone, assets,
                string.IsNullOrWhiteSpace(NativeProfileFfuPath) ? null : NativeProfileFfuPath,
                string.IsNullOrWhiteSpace(NativeDonorFfuPath) ? null : NativeDonorFfuPath,
                string.IsNullOrWhiteSpace(NativeEmergencyPath) ? null : NativeEmergencyPath);
            NativeAssessment = assessment;
            Fill(NativeSatisfied, assessment.Satisfied);
            Fill(NativeMissing, assessment.Missing);
            Fill(NativeRisks, assessment.Risks);
            Fill(NativeBlockers, assessment.Blockers);
            Fill(NativeRecovery, assessment.Recovery);
            NativeStatus = assessment.Summary;
            S.Log.Info("NativeUnlock", assessment.CanProceed
                ? "Native unlock prerequisites satisfied."
                : $"Native unlock blocked — {assessment.Missing.Count} missing, {assessment.Blockers.Count} blocker(s).");
        }
        catch (Exception ex)
        {
            NativeStatus = "Native assessment failed: " + ex.Message;
            S.Log.Error("NativeUnlock", "Assessment failed: " + ex.Message);
        }
    }

    private async Task RunNativeAsync()
    {
        NativeStatus = "Running native unlock (HIGH RISK — not hardware-tested)…";
        try
        {
            var (protocol, device, error) = S.OpenFlashProtocol();
            if (protocol is null)
            {
                NativeStatus = "Couldn't open the flash protocol: " + error;
                return;
            }
            var assets = TryReadNativeAssets();
            var engine = new NativeBootloaderUnlockEngine(S.Log);
            var cfg = new NativeUnlockConfig
            {
                Mode = DeviceWriteMode.Execute,
                ConfirmationToken = NativeToken,
                Assets = assets,
                ProfileFfuPath = string.IsNullOrWhiteSpace(NativeProfileFfuPath) ? null : NativeProfileFfuPath,
                DonorFfuPath = string.IsNullOrWhiteSpace(NativeDonorFfuPath) ? null : NativeDonorFfuPath,
                EmergencyPath = string.IsNullOrWhiteSpace(NativeEmergencyPath) ? null : NativeEmergencyPath,
                PreReadDevice = _lastNativeDevice
            };
            var result = await engine.RunAsync(protocol, cfg);
            NativeResult = result;
            NativeStatus = result.Summary;
            S.Log.Info("NativeUnlock", result.Summary);
        }
        catch (Exception ex)
        {
            NativeStatus = "Native unlock failed: " + ex.Message;
            S.Log.Error("NativeUnlock", "Run failed: " + ex.Message);
        }
    }

    private void BrowseNativeProfile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the phone's stock/profile FFU (read-only)",
            Filter = "Full flash update (*.ffu)|*.ffu|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) NativeProfileFfuPath = dlg.FileName;
    }

    private void BrowseNativeDonor()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a donor FFU with a WPinternals-supported OS build (read-only)",
            Filter = "Full flash update (*.ffu)|*.ffu|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) NativeDonorFfuPath = dlg.FileName;
    }

    private void BrowseNativeEmergency()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the emergency programmer (.ede) for this phone (read-only)",
            Filter = "Emergency programmer (*.ede;*.edp)|*.ede;*.edp|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) NativeEmergencyPath = dlg.FileName;
    }
}
