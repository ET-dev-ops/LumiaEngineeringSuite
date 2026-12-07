using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Windows ARM Deployment (module Card 2). Drives LES's own staged deployment engine. Pre-flight is
/// non-destructive (validate image, enumerate/classify disks, build and show the partition plan).
/// Execution is destructive and gated: it requires a passed pre-flight, admin rights, an eligible
/// (non-system) target, and the user typing the exact confirmation phrase. Success is reported only
/// when the engine verifies partitions and boot files on the device.
/// </summary>
public sealed class DeploymentViewModel : PageViewModel
{
    public DeploymentViewModel(AppServices s) : base(s, "Windows ARM Deployment", "")
    {
        Group = "Windows ARM Deployment";
        NavKey = "deployment";

        BrowseImageCommand = new RelayCommand(BrowseImage);
        RefreshDisksCommand = new RelayCommand(() => _ = RefreshDisksAsync(), () => !IsBusy);
        PreflightCommand = new RelayCommand(() => _ = RunAsync(DeploymentMode.Preflight),
            () => !IsBusy && !string.IsNullOrWhiteSpace(ImagePath) && SelectedDisk is not null);
        DeployCommand = new RelayCommand(() => _ = RunAsync(DeploymentMode.Execute), CanDeploy);

        SelectTabCommand = new RelayCommand(t => SelectedTab = t as string ?? "Deployment");

        RefreshActionGates();
        RecomputeSpaceAllocation();
    }

    public RelayCommand BrowseImageCommand { get; }
    public RelayCommand RefreshDisksCommand { get; }
    public RelayCommand PreflightCommand { get; }
    public RelayCommand DeployCommand { get; }
    public RelayCommand SelectTabCommand { get; }

    public ObservableCollection<PhysicalDiskInfo> Disks { get; } = new();
    public ObservableCollection<DeploymentStageResult> Stages { get; } = new();
    public ObservableCollection<PlannedPartition> PlannedPartitions { get; } = new();

    // ---- Image ----
    private string _imagePath = "";
    public string ImagePath
    {
        get => _imagePath;
        set { if (SetProperty(ref _imagePath, value)) { InvalidatePreflight(); PreflightCommand.RaiseCanExecuteChanged(); RaiseDeployState(); MaybeAutoPreflight(); } }
    }

    // ---- Target disk ----
    private PhysicalDiskInfo? _selectedDisk;
    public PhysicalDiskInfo? SelectedDisk
    {
        get => _selectedDisk;
        set
        {
            if (!SetProperty(ref _selectedDisk, value)) return;
            InvalidatePreflight();
            OnPropertyChanged(nameof(RequiredToken));
            OnPropertyChanged(nameof(SelectedDiskSafety));
            PreflightCommand.RaiseCanExecuteChanged();
            RaiseDeployState();
            RecomputeSpaceAllocation();
            MaybeAutoPreflight();
        }
    }

    public string SelectedDiskSafety => SelectedDisk is null ? "" : SelectedDisk.SafetyReason;

    // ---- Plan ----
    private PartitionPlan? _plan;
    public PartitionPlan? Plan { get => _plan; private set => SetProperty(ref _plan, value); }

    private string _planScript = "";
    public string PlanScript { get => _planScript; private set => SetProperty(ref _planScript, value); }

    public bool HasPlan => Plan is not null;

    // ---- Execute gate ----
    private bool _acknowledgeWarnings;
    public bool AcknowledgeWarnings
    {
        get => _acknowledgeWarnings;
        set { if (SetProperty(ref _acknowledgeWarnings, value)) RaiseDeployState(); }
    }

    private string _confirmationToken = "";
    public string ConfirmationToken
    {
        get => _confirmationToken;
        set { if (SetProperty(ref _confirmationToken, value)) RaiseDeployState(); }
    }

    /// <summary>The exact phrase the user must type to authorize erasing the selected disk.</summary>
    public string RequiredToken =>
        SelectedDisk is null ? "(select a disk)" : DeploymentEngine.RequiredConfirmationToken(SelectedDisk);

    private bool _preflightOk;
    public bool PreflightOk { get => _preflightOk; private set { if (SetProperty(ref _preflightOk, value)) RaiseDeployState(); } }

    /// <summary>
    /// Plain-language explanation of why "Erase &amp; deploy" is currently disabled, shown inline so
    /// the gate is never a mystery. Empty string means the button is ready.
    /// </summary>
    public string DeployBlockReason
    {
        get
        {
            if (IsBusy) return "Working… please wait.";
            if (SelectedDisk is null) return "Select a target disk above.";
            if (!SelectedDisk.IsDeployable) return "This disk can't be a deployment target: " + SelectedDisk.SafetyReason;
            if (!PreflightOk) return "Run a successful pre-flight first (step 3) — it validates the image, disk and plan.";
            if (SelectedDisk.Safety == DiskSafety.EligibleWithWarning && !AcknowledgeWarnings)
                return "Tick the confirmation checkbox to acknowledge the target warning.";
            if (!string.Equals(ConfirmationToken?.Trim(), RequiredToken, StringComparison.Ordinal))
                return $"Type the exact phrase “{RequiredToken}” to confirm.";
            return "";
        }
    }

    // ---- Outcome ----
    private DeploymentOutcome _outcome = DeploymentOutcome.NotRun;
    public DeploymentOutcome Outcome { get => _outcome; private set => SetProperty(ref _outcome, value); }

    private string _summary = "Select an ARM64 image and a target disk — pre-flight runs automatically. Nothing is written until you confirm.";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private string _warnings = "";
    public string Warnings { get => _warnings; private set => SetProperty(ref _warnings, value); }
    public bool HasWarnings => !string.IsNullOrWhiteSpace(Warnings);

    public bool HasStages => Stages.Count > 0;

    protected override async Task InitializeAsync() => await RefreshDisksAsync();

    private bool CanDeploy() =>
        !IsBusy && PreflightOk && SelectedDisk is not null && SelectedDisk.IsDeployable
        && string.Equals(ConfirmationToken?.Trim(), RequiredToken, StringComparison.Ordinal)
        && (SelectedDisk.Safety != DiskSafety.EligibleWithWarning || AcknowledgeWarnings);

    /// <summary>Re-evaluates the deploy button's enabled state and its inline reason together.</summary>
    private void RaiseDeployState()
    {
        DeployCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(DeployBlockReason));
    }

    private void InvalidatePreflight()
    {
        if (PreflightOk) PreflightOk = false;
    }

    /// <summary>Automatically runs pre-flight once a valid image file and a target disk are both set.</summary>
    private void MaybeAutoPreflight()
    {
        if (IsBusy || SelectedDisk is null) return;
        var p = ImagePath;
        if (string.IsNullOrWhiteSpace(p)) return;
        var ext = Path.GetExtension(p).ToLowerInvariant();
        if (ext is not (".wim" or ".esd" or ".swm")) return;
        if (!File.Exists(p)) return;
        _ = RunAsync(DeploymentMode.Preflight);
    }

    private void BrowseImage()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a Windows ARM64 image",
            Filter = "Windows images (*.wim;*.esd;*.swm)|*.wim;*.esd;*.swm|All files (*.*)|*.*"
        };
        if (!string.IsNullOrWhiteSpace(ImagePath) && File.Exists(ImagePath))
            dlg.InitialDirectory = Path.GetDirectoryName(ImagePath);
        if (dlg.ShowDialog() == true) ImagePath = dlg.FileName;
    }

    private async Task RefreshDisksAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        RefreshDisksCommand.RaiseCanExecuteChanged();
        PreflightCommand.RaiseCanExecuteChanged();
        RaiseDeployState();
        Status = "Enumerating disks…";
        try
        {
            var disks = await S.Deployment.EnumerateDisksAsync();
            var keep = SelectedDisk?.Number;
            Disks.Clear();
            foreach (var d in disks) Disks.Add(d);
            SelectedDisk = Disks.FirstOrDefault(d => d.Number == keep)
                           ?? Disks.FirstOrDefault(d => d.Safety == DiskSafety.EligibleTarget);
            Status = $"{Disks.Count} disk(s) found.";
        }
        catch (Exception ex)
        {
            Status = "Disk enumeration failed: " + ex.Message;
            S.Log.Error("Deploy", ex.Message);
        }
        finally
        {
            IsBusy = false;
            RefreshDisksCommand.RaiseCanExecuteChanged();
            PreflightCommand.RaiseCanExecuteChanged();
            RaiseDeployState();
        }
    }

    private async Task RunAsync(DeploymentMode mode)
    {
        if (IsBusy || SelectedDisk is null) return;
        IsBusy = true;
        PreflightCommand.RaiseCanExecuteChanged();
        RefreshDisksCommand.RaiseCanExecuteChanged();
        RaiseDeployState();
        Stages.Clear();
        OnPropertyChanged(nameof(HasStages));
        Status = mode == DeploymentMode.Execute ? "Deploying…" : "Running pre-flight…";

        var config = new DeploymentConfig
        {
            ImagePath = ImagePath,
            TargetDiskNumber = SelectedDisk.Number,
            Mode = mode,
            Compact = UseCompactDeployment,
            AcknowledgeWarnings = AcknowledgeWarnings,
            ConfirmationToken = ConfirmationToken
        };

        var progress = new Progress<DeploymentStageResult>(UpsertStage);

        try
        {
            var result = await S.Deployment.RunAsync(config, progress);

            // Reconcile final stage states (in case the last report raced the await).
            Stages.Clear();
            foreach (var st in result.Stages) Stages.Add(st);
            OnPropertyChanged(nameof(HasStages));

            Outcome = result.Outcome;
            Summary = result.Summary;
            Warnings = string.Join(Environment.NewLine, result.Warnings);
            OnPropertyChanged(nameof(HasWarnings));

            if (result.Plan is not null)
            {
                Plan = result.Plan;
                PlanScript = result.Plan.DiskPartScript;
                PlannedPartitions.Clear();
                foreach (var p in result.Plan.Partitions) PlannedPartitions.Add(p);
                OnPropertyChanged(nameof(HasPlan));
            }

            PreflightOk = result.Outcome == DeploymentOutcome.Preflighted;
            Status = result.Outcome switch
            {
                DeploymentOutcome.Preflighted => "Pre-flight passed.",
                DeploymentOutcome.Succeeded => "Deployment verified.",
                DeploymentOutcome.Failed => "Deployment failed.",
                DeploymentOutcome.Aborted => "Cancelled.",
                _ => "Done."
            };
        }
        catch (Exception ex)
        {
            Outcome = DeploymentOutcome.Failed;
            Summary = "Error: " + ex.Message;
            Status = "Error.";
            S.Log.Error("Deploy", ex.Message);
        }
        finally
        {
            IsBusy = false;
            PreflightCommand.RaiseCanExecuteChanged();
            RefreshDisksCommand.RaiseCanExecuteChanged();
            RaiseDeployState();
        }
    }

    private void UpsertStage(DeploymentStageResult stage)
    {
        var existing = Stages.FirstOrDefault(s => s.Name == stage.Name);
        if (existing is null) { Stages.Add(stage); OnPropertyChanged(nameof(HasStages)); }
        else
        {
            var i = Stages.IndexOf(existing);
            Stages[i] = stage; // replace so the UI refreshes (DeploymentStageResult isn't observable)
        }

        // Reflect the active stage into the page-level progress indicator: a real percentage bar for a
        // long stage that reports one (e.g. DISM apply), otherwise the spinner with the stage name.
        if (stage.Status == DeploymentStageStatus.Running && stage.HasPercent && stage.Percent is int p)
            SetProgress(p, $"{stage.Name} — {p}%");
        else if (stage.Status == DeploymentStageStatus.Running)
        {
            ResetProgress();
            Status = stage.Name + "…";
        }
    }

    // ===================================================================================
    //  Tabs — Deployment · Dual Boot · Advanced (WOA-Deployer parity)
    // ===================================================================================

    private string _selectedTab = "Deployment";
    public string SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (!SetProperty(ref _selectedTab, value)) return;
            OnPropertyChanged(nameof(IsDeploymentTab));
            OnPropertyChanged(nameof(IsDualBootTab));
            OnPropertyChanged(nameof(IsAdvancedTab));
        }
    }

    public bool IsDeploymentTab => SelectedTab == "Deployment";
    public bool IsDualBootTab => SelectedTab == "DualBoot";
    public bool IsAdvancedTab => SelectedTab == "Advanced";

    // ---------------------------------------------------------------------------------
    //  Dual Boot
    // ---------------------------------------------------------------------------------
    //  Dual boot switches the phone between Windows 10 Mobile and Windows-on-ARM. It needs a
    //  connected, unlocked phone in mass-storage mode to read status and to apply changes — neither
    //  the live status read nor the apply is wired to a device yet, so those controls are disabled
    //  with a stated reason. The enable/disable *plans* (steps + safety warnings) are pure logic and
    //  are shown for review so the tab is informative, not a dead end.

    public ObservableCollection<string> DualBootEnableSteps { get; } = new();
    public ObservableCollection<string> DualBootEnableWarnings { get; } = new();
    public ObservableCollection<string> DualBootDisableSteps { get; } = new();

    private DeviceActionGate _checkStatusGate = DeviceActionGateEngine.Evaluate(DeviceActionKind.DualBootCheckStatus, new DeviceActionContext());
    public DeviceActionGate CheckStatusGate { get => _checkStatusGate; private set => SetProperty(ref _checkStatusGate, value); }

    private DualBootStatus _dualBootStatus = DualBootStatus.NotChecked();
    public DualBootStatus DualBootStatus { get => _dualBootStatus; private set => SetProperty(ref _dualBootStatus, value); }

    public string DualBootIntro =>
        "Dual boot lets the phone start either Windows 10 Mobile or Windows-on-ARM. It requires both "
        + "operating systems present on the device and a connected, unlocked phone in mass-storage mode. "
        + "Live status and apply require an on-device connection (staged — see below); the plans show exactly "
        + "what each change does.";

    // ---------------------------------------------------------------------------------
    //  Advanced — deployment options, WOA partition maintenance, misc
    // ---------------------------------------------------------------------------------

    private bool _useCompactDeployment = true;
    public bool UseCompactDeployment
    {
        get => _useCompactDeployment;
        set { if (SetProperty(ref _useCompactDeployment, value)) RecomputeSpaceAllocation(); }
    }

    private bool _cleanDownloadedBeforeDeployment;
    public bool CleanDownloadedBeforeDeployment
    {
        get => _cleanDownloadedBeforeDeployment;
        set => SetProperty(ref _cleanDownloadedBeforeDeployment, value);
    }

    private SpaceAllocationMode _spaceAllocation = SpaceAllocationMode.WipeMobile;
    public SpaceAllocationMode SpaceAllocation
    {
        get => _spaceAllocation;
        set
        {
            if (!SetProperty(ref _spaceAllocation, value)) return;
            OnPropertyChanged(nameof(IsKeepMobile));
            OnPropertyChanged(nameof(SpaceAllocationIndex));
            RecomputeSpaceAllocation();
        }
    }

    public bool IsKeepMobile => SpaceAllocation == SpaceAllocationMode.KeepMobile;

    /// <summary>ComboBox adapter for <see cref="SpaceAllocation"/> (0 = Wipe, 1 = Keep).</summary>
    public int SpaceAllocationIndex
    {
        get => (int)SpaceAllocation;
        set => SpaceAllocation = value == 1 ? SpaceAllocationMode.KeepMobile : SpaceAllocationMode.WipeMobile;
    }

    private double _sizeReservedForWindowsGb = 20;
    public double SizeReservedForWindowsGb
    {
        get => _sizeReservedForWindowsGb;
        set { if (SetProperty(ref _sizeReservedForWindowsGb, value)) RecomputeSpaceAllocation(); }
    }

    private string _spaceAllocationSummary = "";
    public string SpaceAllocationSummary { get => _spaceAllocationSummary; private set => SetProperty(ref _spaceAllocationSummary, value); }

    private bool _spaceAllocationFeasible = true;
    public bool SpaceAllocationFeasible { get => _spaceAllocationFeasible; private set => SetProperty(ref _spaceAllocationFeasible, value); }

    /// <summary>The on-device / maintenance / misc action buttons with their enabled state and reason.</summary>
    public ObservableCollection<DeviceActionGate> MaintenanceActions { get; } = new();
    public ObservableCollection<DeviceActionGate> MiscActions { get; } = new();

    /// <summary>
    /// Builds the current device-action context. There is no live Lumia-MSC connection path and no
    /// on-device write transport yet (Stage A/B of the roadmap is read-before-write), so both are false —
    /// the on-device actions correctly present as disabled with a reason.
    /// </summary>
    private static DeviceActionContext BuildActionContext() => new()
    {
        PhoneInMassStorage = false,
        OnDeviceTransportReady = false,
        DownloadedFolderExists = false
    };

    private void RefreshActionGates()
    {
        var ctx = BuildActionContext();

        CheckStatusGate = DeviceActionGateEngine.Evaluate(DeviceActionKind.DualBootCheckStatus, ctx);

        // Preview plans (pure) so the Dual Boot tab is informative without a device.
        var previewStatus = DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Present, OsPresence.Absent);
        var enable = DualBootPlanner.PlanEnable(previewStatus);
        var disable = DualBootPlanner.PlanDisable(
            DualBootPlanner.EvaluateStatus(OsPresence.Present, OsPresence.Present, OsPresence.Present));

        DualBootEnableSteps.Clear();
        foreach (var s in enable.Steps) DualBootEnableSteps.Add(s);
        DualBootEnableWarnings.Clear();
        foreach (var w in enable.Warnings) DualBootEnableWarnings.Add(w);
        DualBootDisableSteps.Clear();
        foreach (var s in disable.Steps) DualBootDisableSteps.Add(s);

        MaintenanceActions.Clear();
        foreach (var k in new[] { DeviceActionKind.WoaBackup, DeviceActionKind.WoaRestore })
            MaintenanceActions.Add(DeviceActionGateEngine.Evaluate(k, ctx));

        MiscActions.Clear();
        foreach (var k in new[] { DeviceActionKind.DeleteDownloadedFolder, DeviceActionKind.ForceDualBoot,
                                  DeviceActionKind.CollectPhoneLogs, DeviceActionKind.ForceSingleBoot })
            MiscActions.Add(DeviceActionGateEngine.Evaluate(k, ctx));
    }

    /// <summary>
    /// Recomputes the SPACE ALLOCATION preview from the selected disk's size. This is an estimate shown
    /// before any disk is touched; for the "Keep Windows 10 Mobile" option the exact split depends on the
    /// phone's live partition layout (read once an on-device connection exists).
    /// </summary>
    private void RecomputeSpaceAllocation()
    {
        var opts = new AdvancedDeploymentOptions
        {
            UseCompactDeployment = UseCompactDeployment,
            CleanDownloadedBeforeDeployment = CleanDownloadedBeforeDeployment,
            SpaceAllocation = SpaceAllocation,
            SizeReservedForWindowsGb = SizeReservedForWindowsGb
        };

        long disk = SelectedDisk?.SizeBytes ?? 0;
        // Approximate the reclaimable mobile region by the selected disk size for preview purposes.
        var plan = SpaceAllocationPlanner.Plan(opts, disk, disk);
        SpaceAllocationSummary = SelectedDisk is null
            ? "Select a target disk (Deployment tab) to preview the space allocation."
            : plan.Summary;
        SpaceAllocationFeasible = SelectedDisk is null || plan.Feasible;
    }
}
