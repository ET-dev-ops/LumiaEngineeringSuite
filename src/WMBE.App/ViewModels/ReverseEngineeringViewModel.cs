using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Reverse Engineering Lab (module Card 5). Built-in static helpers — PE header analysis of a single
/// binary and an architecture scan of a driver/firmware folder — plus detected integration points for
/// the external tools (Ghidra, WinDbg, REA) rather than duplicating them. Strictly read-only: it reads
/// headers only, never executes the binaries and never modifies any file.
/// </summary>
public sealed class ReverseEngineeringViewModel : PageViewModel
{
    public ReverseEngineeringViewModel(AppServices s) : base(s, "Reverse Engineering Lab", "\uE950")
    {
        Group = "Reverse Engineering";
        NavKey = "relab";

        BrowseFileCommand = new RelayCommand(BrowseFile);
        AnalyzeFileCommand = new RelayCommand(() => _ = AnalyzeFileAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(FilePath));
        BrowseFolderCommand = new RelayCommand(BrowseFolder);
        ScanFolderCommand = new RelayCommand(() => _ = ScanFolderAsync(), () => !IsBusy && !string.IsNullOrWhiteSpace(FolderPath));

        _folderPath = FirstExisting(
            @"C:\Users\USER\Desktop\Lumia\WOA.Deployer\Downloaded",
            @"C:\Users\USER\Desktop\woa\MainOS-drivers") ?? "";
    }

    public RelayCommand BrowseFileCommand { get; }
    public RelayCommand AnalyzeFileCommand { get; }
    public RelayCommand BrowseFolderCommand { get; }
    public RelayCommand ScanFolderCommand { get; }

    // ---- Single-file PE analysis ----
    private string _filePath = "";
    public string FilePath
    {
        get => _filePath;
        set { if (SetProperty(ref _filePath, value)) AnalyzeFileCommand.RaiseCanExecuteChanged(); }
    }

    private PeAnalysis? _analysis;
    public PeAnalysis? Analysis { get => _analysis; private set => SetProperty(ref _analysis, value); }
    public bool HasAnalysis => Analysis is not null;

    // ---- Folder architecture scan ----
    private string _folderPath;
    public string FolderPath
    {
        get => _folderPath;
        set { if (SetProperty(ref _folderPath, value)) ScanFolderCommand.RaiseCanExecuteChanged(); }
    }

    public ObservableCollection<PeAnalysis> FolderResults { get; } = new();
    public bool HasFolderResults => FolderResults.Count > 0;

    private string _folderSummary = "Scan a driver/firmware folder to check that every binary is ARM64.";
    public string FolderSummary { get => _folderSummary; private set => SetProperty(ref _folderSummary, value); }

    // ---- External tool integration ----
    public ObservableCollection<ExternalToolStatus> Tools { get; } = new();

    protected override Task InitializeAsync()
    {
        DetectTools();
        return Task.CompletedTask;
    }

    private void DetectTools()
    {
        Tools.Clear();
        Tools.Add(Probe("Ghidra", "Interactive decompiler for deep static analysis.",
            FirstExisting(PathWith("ghidraRun.bat"), PathWith("ghidraRun"))
            ?? EnvDir("GHIDRA_INSTALL_DIR")));
        Tools.Add(Probe("WinDbg", "Kernel/user debugger for drivers and crash dumps.",
            FirstExisting(PathWith("windbg.exe"), PathWith("windbgx.exe"),
                @"C:\Program Files (x86)\Windows Kits\10\Debuggers\arm64\windbg.exe",
                @"C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\windbg.exe")));
        Tools.Add(Probe("REA", "Reverse Engineering Assistant (MCP) for guided RE workflows.",
            FirstExisting(PathWith("rea.exe"), PathWith("rea"))));
    }

    private static ExternalToolStatus Probe(string name, string purpose, string? path)
        => new()
        {
            Name = name,
            Purpose = purpose,
            Found = path is not null,
            Detail = path ?? "Not detected on this system — install it, then its features integrate here."
        };

    private void BrowseFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a binary to analyze (read-only)",
            Filter = "Binaries (*.sys;*.dll;*.exe;*.efi)|*.sys;*.dll;*.exe;*.efi|All files (*.*)|*.*"
        };
        if (!string.IsNullOrWhiteSpace(FilePath) && File.Exists(FilePath))
            dlg.InitialDirectory = Path.GetDirectoryName(FilePath);
        if (dlg.ShowDialog() == true) FilePath = dlg.FileName;
    }

    private async Task AnalyzeFileAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        AnalyzeFileCommand.RaiseCanExecuteChanged();
        Status = "Analyzing…";
        var path = FilePath;
        try
        {
            Analysis = await Task.Run(() => S.PeAnalyzer.Analyze(path));
            OnPropertyChanged(nameof(HasAnalysis));
            Status = Analysis?.IsValidPe == true ? "Analysis complete." : (Analysis?.Error ?? "Not a PE image.");
        }
        catch (Exception ex)
        {
            Status = "Analysis failed: " + ex.Message;
            S.Log.Error("ReLab", ex.Message);
        }
        finally
        {
            IsBusy = false;
            AnalyzeFileCommand.RaiseCanExecuteChanged();
        }
    }

    private void BrowseFolder()
    {
        var dlg = new OpenFolderDialog { Title = "Select a folder to scan (read-only)" };
        if (!string.IsNullOrWhiteSpace(FolderPath) && Directory.Exists(FolderPath))
            dlg.InitialDirectory = FolderPath;
        if (dlg.ShowDialog() == true) FolderPath = dlg.FolderName;
    }

    private async Task ScanFolderAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        ScanFolderCommand.RaiseCanExecuteChanged();
        Status = "Scanning folder…";
        FolderResults.Clear();
        var path = FolderPath;
        try
        {
            var results = await Task.Run(() => S.PeAnalyzer.AnalyzeFolder(path));
            foreach (var r in results
                         .OrderByDescending(r => r.TargetsArm64)
                         .ThenBy(r => r.FileName))
                FolderResults.Add(r);

            int valid = results.Count(r => r.IsValidPe);
            int arm64 = results.Count(r => r.Machine == PeMachine.Arm64);
            int other = valid - arm64;
            FolderSummary = results.Count == 0
                ? "No PE binaries found in this folder."
                : $"{valid} PE binary(ies) · {arm64} ARM64 · {other} non-ARM64"
                  + (other > 0 ? " — non-ARM64 binaries will not run on the Lumia target." : " — all ARM64.");
            OnPropertyChanged(nameof(HasFolderResults));
            Status = "Scan complete.";
        }
        catch (Exception ex)
        {
            Status = "Scan failed: " + ex.Message;
            S.Log.Error("ReLab", ex.Message);
        }
        finally
        {
            IsBusy = false;
            ScanFolderCommand.RaiseCanExecuteChanged();
        }
    }

    // ---- helpers ----
    private static string? FirstExisting(params string?[] paths)
        => paths.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)));

    private static string? EnvDir(string var)
    {
        var v = Environment.GetEnvironmentVariable(var);
        return !string.IsNullOrWhiteSpace(v) && Directory.Exists(v) ? v : null;
    }

    /// <summary>Resolves an executable name against the PATH directories (first match), or null.</summary>
    private static string? PathWith(string exe)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var dir in path.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            try
            {
                var full = Path.Combine(dir.Trim(), exe);
                if (File.Exists(full)) return full;
            }
            catch { /* skip malformed PATH entries */ }
        }
        return null;
    }
}

/// <summary>Detected status of an external reverse-engineering tool (integration point, not a copy).</summary>
public sealed class ExternalToolStatus
{
    public string Name { get; set; } = "";
    public string Purpose { get; set; } = "";
    public bool Found { get; set; }
    public string Detail { get; set; } = "";
    public string StatusText => Found ? "Detected" : "Not detected";
}
