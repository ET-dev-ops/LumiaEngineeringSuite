using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Device Diagnostics &amp; Recovery (module Card 6). Loads a WOA deployment log and produces an
/// evidence-based analysis. First diagnostic case: the boot-configuration failure (bcdboot exit 193
/// / missing BCD reported as success) that leaves a partitioned, imaged device unable to boot.
/// Read-only — it never modifies logs or devices.
/// </summary>
public sealed class DiagnosticsViewModel : PageViewModel
{
    public DiagnosticsViewModel(AppServices s) : base(s, "Diagnostics & Recovery", "\uE9D9")
    {
        Group = "Diagnostics & Recovery";
        NavKey = "diagnostics";

        BrowseCommand = new RelayCommand(Browse);
        AnalyzeCommand = new RelayCommand(() => _ = AnalyzeAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(LogPath));

        _logPath = NewestWoaLog() ?? "";
    }

    public RelayCommand BrowseCommand { get; }
    public RelayCommand AnalyzeCommand { get; }

    public ObservableCollection<DiagnosticFinding> Findings { get; } = new();
    public ObservableCollection<DeploymentStage> Timeline { get; } = new();

    private string _logPath;
    public string LogPath
    {
        get => _logPath;
        set { if (SetProperty(ref _logPath, value)) AnalyzeCommand.RaiseCanExecuteChanged(); }
    }

    private DeploymentLogAnalysis? _analysis;
    public DeploymentLogAnalysis? Analysis { get => _analysis; private set => SetProperty(ref _analysis, value); }

    private string _verdictText = "Load a WOA deployment log to analyze it.";
    public string VerdictText { get => _verdictText; private set => SetProperty(ref _verdictText, value); }

    private DeploymentVerdict _verdict = DeploymentVerdict.Unknown;
    public DeploymentVerdict Verdict { get => _verdict; private set => SetProperty(ref _verdict, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    public bool HasAnalysis => Analysis is not null;

    /// <summary>Most recent WOA Deployer log, if the default folder exists (editable default, not a lock-in).</summary>
    private static string? NewestWoaLog()
    {
        try
        {
            var dir = @"C:\Users\USER\Desktop\Lumia\WOA.Deployer\Logs";
            if (!Directory.Exists(dir)) return null;
            return new DirectoryInfo(dir).GetFiles("*.txt")
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        }
        catch { return null; }
    }

    private void Browse()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a deployment log",
            Filter = "Log files (*.txt;*.log)|*.txt;*.log|All files (*.*)|*.*"
        };
        if (!string.IsNullOrWhiteSpace(LogPath) && File.Exists(LogPath))
            dlg.InitialDirectory = Path.GetDirectoryName(LogPath);
        if (dlg.ShowDialog() == true) LogPath = dlg.FileName;
    }

    private async Task AnalyzeAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        AnalyzeCommand.RaiseCanExecuteChanged();
        Status = "Analyzing…";
        Findings.Clear();
        Timeline.Clear();

        var path = LogPath;
        try
        {
            if (!File.Exists(path))
            {
                VerdictText = "Log file not found.";
                Verdict = DeploymentVerdict.Unknown;
                Status = "Not found.";
                return;
            }

            var result = await Task.Run(() => S.DeploymentLog.Analyze(path));
            Analysis = result;
            Verdict = result.Verdict;
            VerdictText = result.VerdictText;
            foreach (var st in result.Timeline) Timeline.Add(st);
            foreach (var f in result.Findings
                         .OrderByDescending(f => f.Severity)) Findings.Add(f);

            var ver = result.DeployerVersion is null ? "" : $" · WOA Deployer v{result.DeployerVersion}";
            Summary = $"{result.AttemptCount} attempt(s){ver} · {result.CriticalCount} critical finding(s)";
            OnPropertyChanged(nameof(HasAnalysis));
            Status = "Analysis complete.";
        }
        catch (Exception ex)
        {
            VerdictText = "Analysis failed: " + ex.Message;
            Status = "Error.";
            S.Log.Error("Diagnostics", ex.Message);
        }
        finally
        {
            IsBusy = false;
            AnalyzeCommand.RaiseCanExecuteChanged();
        }
    }
}
