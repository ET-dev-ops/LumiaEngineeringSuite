using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Recovery Center (Module 6): a guided "fix my bricked phone" page that drives Microsoft's thor2.exe
/// (installed with Windows Device Recovery Tool) through the recipe that revived a Lumia 950 on
/// 2026-12-07 — emergency flash → FFU flash → reboot. Spec: docs/features/LUMIA_BRICK_RECOVERY.md.
/// All decisions live in Core (<see cref="RecoveryPlanner"/>, <see cref="RecoveryPackageValidator"/>,
/// <see cref="Thor2OutputParser"/>); the engine re-checks everything itself before sending anything.
/// Success is reported only when the phone boots Windows again.
/// </summary>
public sealed class RecoveryCenterViewModel : PageViewModel
{
    private CancellationTokenSource? _runCts;
    private Dictionary<RecoveryStage, int> _rowIndex = new();

    public RecoveryCenterViewModel(AppServices s) : base(s, "Recovery Center", "")
    {
        Group = "Diagnostics & Recovery";
        NavKey = "recovery";

        foreach (var m in LumiaModelCatalog.All) Models.Add(m);
        _folderPath = S.Config.RecoveryFolder;

        RefreshCommand = new RelayCommand(() => _ = RefreshAsync(), () => !IsBusy);
        ChooseThor2Command = new RelayCommand(ChooseThor2, () => !IsBusy);
        UseWdrtThor2Command = new RelayCommand(UseWdrtThor2, () => !IsBusy && Thor2?.FromOverride == true);
        BrowseFolderCommand = new RelayCommand(BrowseFolder, () => !IsBusy);
        CheckFilesCommand = new RelayCommand(() => _ = CheckFilesAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(FolderPath) && SelectedModel is not null);
        RunCommand = new RelayCommand(() => _ = RunAsync(), CanRun);
        CancelCommand = new RelayCommand(CancelBetweenStages, () => IsRunning && !CancelRequested);
        OpenLogFolderCommand = new RelayCommand(OpenLogFolder, () => !string.IsNullOrWhiteSpace(LogFolder) && Directory.Exists(LogFolder));

        // Re-plan by itself when the phone is plugged in, removed or changes mode (never during a run).
        S.Phone.Changed += () => { if (Initialized && !IsBusy && !IsRunning) _ = RefreshAsync(); };
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ChooseThor2Command { get; }
    public RelayCommand UseWdrtThor2Command { get; }
    public RelayCommand BrowseFolderCommand { get; }
    public RelayCommand CheckFilesCommand { get; }
    public RelayCommand RunCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }

    // ================================ 1. Phone status ================================
    public ObservableCollection<DetectedDevice> Devices { get; } = new();
    public bool HasDevices => Devices.Count > 0;

    private string _phoneState = "Refresh to look for the phone.";
    public string PhoneState { get => _phoneState; private set => SetProperty(ref _phoneState, value); }

    private string _manualStep = "";
    public string ManualStep { get => _manualStep; private set { SetProperty(ref _manualStep, value); OnPropertyChanged(nameof(HasManualStep)); } }
    public bool HasManualStep => !string.IsNullOrWhiteSpace(ManualStep);

    public ObservableCollection<LumiaModelDescriptor> Models { get; } = new();

    private LumiaModelDescriptor? _selectedModel;
    public LumiaModelDescriptor? SelectedModel
    {
        get => _selectedModel;
        set
        {
            if (!SetProperty(ref _selectedModel, value)) return;
            CheckFilesCommand.RaiseCanExecuteChanged();
            // The cross-checks depend on the model: re-run them (cheap; hashes are kept).
            if (Package is not null) _ = ReinspectAsync();
        }
    }

    private string _modelNote = "A phone in emergency mode can't identify itself. Choose its model.";
    public string ModelNote { get => _modelNote; private set => SetProperty(ref _modelNote, value); }

    // ================================ 2. Recovery tool ===============================
    private Thor2Install? _thor2;
    public Thor2Install? Thor2
    {
        get => _thor2;
        private set
        {
            SetProperty(ref _thor2, value);
            OnPropertyChanged(nameof(Thor2Text));
            OnPropertyChanged(nameof(Thor2Found));
            OnPropertyChanged(nameof(DriverText));
            UseWdrtThor2Command.RaiseCanExecuteChanged();
        }
    }
    public bool Thor2Found => Thor2?.Found == true;
    public string Thor2Text => Thor2 is null ? "Not checked yet."
        : Thor2.Found ? $"thor2 {Thor2.Version} — {Thor2.Path}{(Thor2.FromOverride ? " (your choice)" : "")}"
        : Thor2.Error ?? "thor2.exe not found.";
    public string DriverText => Thor2?.EmergencyDriverInstalled switch
    {
        true => "WDRT emergency driver (emergencydownload.inf) is installed.",
        false => "WDRT emergency driver (emergencydownload.inf) is NOT installed.",
        _ => "Could not check for WDRT's emergency driver."
    };

    public ObservableCollection<RecoveryBlocker> Blockers { get; } = new();
    public bool HasBlockers => Blockers.Count > 0;

    // ================================ 3. Firmware files ==============================
    private string _folderPath;
    public string FolderPath
    {
        get => _folderPath;
        set { if (SetProperty(ref _folderPath, value)) CheckFilesCommand.RaiseCanExecuteChanged(); }
    }

    private RecoveryPackage? _package;
    public RecoveryPackage? Package
    {
        get => _package;
        private set { SetProperty(ref _package, value); OnPropertyChanged(nameof(HasPackage)); OnPropertyChanged(nameof(PackageVerdict)); OnPropertyChanged(nameof(PackageValid)); }
    }
    public bool HasPackage => Package is not null;
    public bool PackageValid => Package?.IsValid == true;
    public string PackageVerdict => Package is null ? ""
        : Package.IsValid ? $"These files match each other and the {SelectedModel?.FriendlyName}."
        : "These files can't be used — the run is blocked:";

    public ObservableCollection<RecoveryFile> Files { get; } = new();
    public ObservableCollection<string> Checks { get; } = new();
    public ObservableCollection<string> Problems { get; } = new();

    // ===================================== 4. Plan ===================================
    private RecoveryPlan? _plan;
    public RecoveryPlan? Plan
    {
        get => _plan;
        private set
        {
            SetProperty(ref _plan, value);
            OnPropertyChanged(nameof(HasPlanSteps));
            OnPropertyChanged(nameof(PlanVerdict));
            OnPropertyChanged(nameof(PlanCanRun));
            OnPropertyChanged(nameof(RequiredToken));
            RunCommand.RaiseCanExecuteChanged();
        }
    }
    public ObservableCollection<Thor2Step> PlanSteps { get; } = new();
    public ObservableCollection<string> Warnings { get; } = new();
    public bool HasPlanSteps => PlanSteps.Count > 0;
    public bool PlanCanRun => Plan?.CanRun == true;
    public string PlanVerdict => Plan is null ? "Refresh, then check the firmware files, to see the plan."
        : Plan.CanRun ? $"Ready. The run starts at: {StageName(Plan.StartStage)}."
        : Plan.Refusal ?? "The recovery can't start yet.";
    public string RequiredToken => Plan?.RequiredToken ?? "";

    // ====================================== 5. Run ===================================
    private string _token = "";
    public string Token { get => _token; set { if (SetProperty(ref _token, value)) RunCommand.RaiseCanExecuteChanged(); } }

    public ObservableCollection<DeploymentStageResult> Stages { get; } = new();
    public bool HasStages => Stages.Count > 0;

    private bool _isRunning;
    public bool IsRunning { get => _isRunning; private set { SetProperty(ref _isRunning, value); CancelCommand.RaiseCanExecuteChanged(); } }

    private bool _cancelRequested;
    public bool CancelRequested { get => _cancelRequested; private set { SetProperty(ref _cancelRequested, value); CancelCommand.RaiseCanExecuteChanged(); } }

    private string _liveText = "";
    public string LiveText { get => _liveText; private set => SetProperty(ref _liveText, value); }

    // ===================================== 6. Result =================================
    private RecoveryRunResult? _result;
    public RecoveryRunResult? Result
    {
        get => _result;
        private set { SetProperty(ref _result, value); OnPropertyChanged(nameof(HasResult)); }
    }
    public bool HasResult => Result is not null;
    public ObservableCollection<string> Diagnostics { get; } = new();

    private string _logFolder = "";
    public string LogFolder { get => _logFolder; private set { SetProperty(ref _logFolder, value); OpenLogFolderCommand.RaiseCanExecuteChanged(); } }

    // =================================================================================

    protected override async Task InitializeAsync() => await RefreshAsync();

    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true; RaiseAll();
        Status = "Looking for the phone and thor2…";
        try
        {
            var thor2 = Thor2Locator.Locate(S.Config.Thor2OverridePath);
            if (thor2.Found) thor2.EmergencyDriverInstalled = await Thor2Locator.CheckEmergencyDriverAsync(S.ProcessRunner);
            Thor2 = thor2;
            await ReplanAsync();
            Status = "Up to date.";
        }
        catch (Exception ex) { Status = "Refresh failed: " + ex.Message; S.Log.Error("Recovery", ex.Message); }
        finally { IsBusy = false; RaiseAll(); }
    }

    /// <summary>Re-detects the phone and rebuilds the plan (read-only).</summary>
    private async Task ReplanAsync()
    {
        if (Thor2 is null) return;
        var (plan, detected) = await S.BrickRecovery.PlanAsync(Package, Thor2, BrickRecoveryEngine.NewLogFolder(Package?.RmCode));

        Devices.Clear();
        foreach (var d in detected.Devices) Devices.Add(d);
        OnPropertyChanged(nameof(HasDevices));

        // Pre-select the model when the phone names it (normal mode shows its RM code); in flash/EDL mode offer
        // the last model LES identified, clearly labelled — the firmware cross-checks still have to pass.
        var named = detected.Devices.Select(d => LumiaModelCatalog.ByProductCode(d.Name)).FirstOrDefault(m => m is not null);
        var lastSeen = LumiaModelCatalog.ByProductCode(S.Config.LastPhoneRm);
        var flash = S.Phone.FlashPhone is { ModelConfirmed: true, Model: { } fm } fp ? (fp, fm) : default;
        if (named is not null)
        {
            ModelNote = $"The phone reports itself as a {named.FriendlyName}.";
            if (SelectedModel is null) SelectedModel = Models.First(m => m.Id == named.Id);
        }
        else if (flash.fm is not null)
        {
            ModelNote = flash.fp.ModelSource == PhoneModelSource.PhoneInfoApp
                ? $"The phone's phone-info app reports {flash.fp.RmCode} ({flash.fm.FriendlyName})."
                : $"The phone's flash app reports a {flash.fm.FriendlyName} chipset ({flash.fp.Uefi?.Soc}). Single or dual SIM isn't reported in flash mode; the package check uses the files' RM code.";
            if (SelectedModel is null) SelectedModel = Models.First(m => m.Id == flash.fm.Id);
        }
        else if (lastSeen is not null && detected.DeviceCount > 0)
        {
            ModelNote = $"A phone in emergency or flash mode can't identify itself. The last phone LES identified was a {lastSeen.FriendlyName} ({S.Config.LastPhoneRm}) — change this if it's a different phone.";
            if (SelectedModel is null) SelectedModel = Models.First(m => m.Id == lastSeen.Id);
        }
        else ModelNote = "A phone in emergency or flash mode can't identify itself. Choose its model.";

        PhoneState = plan.PhoneState;
        ManualStep = plan.ManualStep ?? "";

        Blockers.Clear();
        foreach (var b in plan.Blockers) Blockers.Add(b);
        OnPropertyChanged(nameof(HasBlockers));

        PlanSteps.Clear();
        foreach (var st in plan.Steps) PlanSteps.Add(st);
        Warnings.Clear();
        foreach (var w in plan.Warnings) Warnings.Add(w);
        Plan = plan;
    }

    private void ChooseThor2()
    {
        var dlg = new OpenFileDialog { Title = "Choose thor2.exe", Filter = "thor2.exe|thor2.exe|Programs (*.exe)|*.exe" };
        if (dlg.ShowDialog() != true) return;
        var chosen = Thor2Locator.Inspect(dlg.FileName);
        if (!chosen.Found) { Status = chosen.Error ?? "That file is not thor2."; return; }
        S.Config.Thor2OverridePath = dlg.FileName;
        _ = RefreshAsync();
    }

    private void UseWdrtThor2()
    {
        S.Config.Thor2OverridePath = "";
        _ = RefreshAsync();
    }

    private void BrowseFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Choose the folder with the .ffu, .ede and .edp files" };
        if (Directory.Exists(FolderPath)) dlg.InitialDirectory = FolderPath;
        if (dlg.ShowDialog() == true) FolderPath = dlg.FolderName;
    }

    private async Task CheckFilesAsync()
    {
        if (IsBusy || SelectedModel is null) return;
        IsBusy = true; RaiseAll();
        try
        {
            S.Config.RecoveryFolder = FolderPath;
            Status = "Reading the firmware files…";
            var folder = FolderPath; var model = SelectedModel;
            var pkg = await Task.Run(() => RecoveryPackageValidator.Inspect(folder, model));
            if (pkg.Files.Any())
            {
                var hashProgress = new Progress<string>(m => Status = m);
                await Task.Run(() => RecoveryPackageValidator.HashAll(pkg, hashProgress));
            }
            ShowPackage(pkg);
            await ReplanAsync();
            Status = pkg.IsValid ? "Firmware files checked." : "The firmware files have problems.";
        }
        catch (Exception ex) { Status = "Check failed: " + ex.Message; S.Log.Error("Recovery", ex.Message); }
        finally { IsBusy = false; RaiseAll(); }
    }

    /// <summary>Re-runs the cross-checks after a model change, keeping the hashes already computed.</summary>
    private async Task ReinspectAsync()
    {
        if (IsBusy || Package is null) return;
        var hashes = Package.Files.Where(f => f.Sha256 is not null).ToDictionary(f => (f.Path, f.Size), f => f.Sha256);
        var folder = Package.Folder; var model = SelectedModel;
        var pkg = await Task.Run(() => RecoveryPackageValidator.Inspect(folder, model));
        foreach (var f in pkg.Files)
            if (hashes.TryGetValue((f.Path, f.Size), out var h)) f.Sha256 = h;
        ShowPackage(pkg);
        if (Thor2 is not null) await ReplanAsync();
    }

    private void ShowPackage(RecoveryPackage pkg)
    {
        Package = pkg;
        Files.Clear(); foreach (var f in pkg.Files) Files.Add(f);
        Checks.Clear(); foreach (var c in pkg.Checks) Checks.Add(c);
        Problems.Clear(); foreach (var p in pkg.Problems) Problems.Add(p);
    }

    // ===================================== Run =======================================

    private bool CanRun() =>
        !IsBusy && Plan?.CanRun == true && Package?.IsValid == true && Thor2?.Found == true &&
        string.Equals(Token.Trim(), Plan.RequiredToken, StringComparison.Ordinal);

    private async Task RunAsync()
    {
        if (!CanRun() || Package is null || Thor2 is null || Plan is null) return;
        IsBusy = true; IsRunning = true; CancelRequested = false; RaiseAll();
        Result = null; Diagnostics.Clear(); LogFolder = "";
        _runCts = new CancellationTokenSource();

        // Timeline rows from the plan; the engine's result replaces them at the end.
        Stages.Clear();
        _rowIndex = new Dictionary<RecoveryStage, int>();
        foreach (var st in Plan.Steps) { _rowIndex[st.Stage] = Stages.Count; Stages.Add(new DeploymentStageResult { Name = st.Title }); }
        _rowIndex[RecoveryStage.VerifyBoot] = Stages.Count;
        Stages.Add(new DeploymentStageResult { Name = "Phone boots Windows" });
        OnPropertyChanged(nameof(HasStages));

        Status = "Recovering — do not unplug the phone or close LES.";
        var progress = new Progress<RecoveryProgress>(OnProgress);
        // thor2 owns the phone for the whole run: LES's own flash-mode queries stop, and any that's
        // mid-exchange gets a moment to let go of the USB handle first.
        S.LumiaUefi.Suspended = true;
        for (int i = 0; i < 50 && S.LumiaUefi.IsBusy; i++) await Task.Delay(100);
        try
        {
            if (S.LumiaUefi.IsBusy)
                throw new InvalidOperationException("Another action on Phone Info is still talking to the phone. Wait for it to finish, then start the recovery again.");
            var result = await S.BrickRecovery.RunAsync(Package, Thor2, Token, progress, _runCts.Token);
            Result = result;
            LogFolder = result.LogFolder ?? "";
            foreach (var d in result.Diagnostics) Diagnostics.Add(d);
            if (result.Stages.Count > 0)
            {
                Stages.Clear();
                foreach (var st in result.Stages) Stages.Add(st);
            }
            Status = result.Succeeded ? "Recovered." : "Recovery did not complete.";
        }
        catch (Exception ex)
        {
            Result = new RecoveryRunResult { Summary = "Error: " + ex.Message };
            Status = "Recovery failed.";
            S.Log.Error("Recovery", ex.ToString());
        }
        finally
        {
            S.LumiaUefi.Suspended = false;
            _runCts.Dispose(); _runCts = null;
            IsRunning = false; LiveText = "";
            IsBusy = false;
            Token = "";
            RaiseAll();
        }
        await RefreshAsync();
    }

    private void OnProgress(RecoveryProgress p)
    {
        if (_rowIndex.TryGetValue(p.Stage, out var i) && i < Stages.Count)
        {
            var old = Stages[i];
            Stages[i] = new DeploymentStageResult
            {
                Name = old.Name, Status = p.Status, Detail = p.Message, ExitCode = old.ExitCode, Evidence = old.Evidence,
                Percent = p.Percent
            };
        }

        var clock = p.Expected > TimeSpan.Zero && p.Elapsed > TimeSpan.Zero
            ? $"  ·  {Fmt(p.Elapsed)} of about {Fmt(p.Expected)}" : p.Elapsed > TimeSpan.Zero ? $"  ·  {Fmt(p.Elapsed)}" : "";
        LiveText = $"{StageName(p.Stage)}: {p.Message}{clock}";

        if (p.Status == DeploymentStageStatus.Running && p.Percent is int pct) SetProgress(pct, LiveText);
        else ResetProgress();
    }

    private void CancelBetweenStages()
    {
        _runCts?.Cancel();
        CancelRequested = true;
        Status = "Will stop after the current stage. thor2 is never stopped mid-flash.";
    }

    private void OpenLogFolder()
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{LogFolder}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Status = "Could not open the log folder: " + ex.Message; }
    }

    private void RaiseAll()
    {
        RefreshCommand.RaiseCanExecuteChanged();
        ChooseThor2Command.RaiseCanExecuteChanged();
        UseWdrtThor2Command.RaiseCanExecuteChanged();
        BrowseFolderCommand.RaiseCanExecuteChanged();
        CheckFilesCommand.RaiseCanExecuteChanged();
        RunCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        OpenLogFolderCommand.RaiseCanExecuteChanged();
    }

    private static string StageName(RecoveryStage? s) => s switch
    {
        RecoveryStage.Emergency => "Emergency flash",
        RecoveryStage.FfuFlash => "FFU flash",
        RecoveryStage.Reboot => "Reboot",
        RecoveryStage.VerifyBoot => "Boot check",
        _ => "—"
    };

    private static string Fmt(TimeSpan t) => t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds:00} s" : $"{t.TotalSeconds:0} s";
}
