using System.Collections.ObjectModel;
using System.IO;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;

namespace Wmbe.App.ViewModels;

public sealed class RegistryAnalyzerViewModel : PageViewModel
{
    public RegistryAnalyzerViewModel(AppServices s) : base(s, "Registry Analyzer", "")
    {
        ReadLiveCommand = new RelayCommand(ReadLive);
        ExportKeyCommand = new AsyncRelayCommand(ExportKeyAsync, () => !IsBusy);
        LoadProposals();
    }

    public RelayCommand ReadLiveCommand { get; }
    public AsyncRelayCommand ExportKeyCommand { get; }

    public ObservableCollection<RegistryChangeProposal> Proposals { get; } = new();

    // Live read inputs
    public string ReadHive { get; set; } = "HKLM";
    public string ReadSubKey { get; set; } = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    public string ReadValueName { get; set; } = "ProductName";

    private string _readResult = "";
    public string ReadResult { get => _readResult; private set => SetProperty(ref _readResult, value); }

    // Export inputs
    public string ExportKeyPath { get; set; } = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies";

    public string Note =>
        "This module reads and exports registry data and proposes changes with purpose + rollback. " +
        "It never applies a change automatically. Offline SOFTWARE/SYSTEM hive editing and hive loading require administrator rights.";

    private void ReadLive()
    {
        try
        {
            var v = S.RegistryEngine.ReadLiveValue(ReadHive, ReadSubKey, ReadValueName);
            ReadResult = v is null ? "(value not found)" : v.ToString() ?? "(null)";
            Status = "Read OK.";
        }
        catch (Exception ex) { ReadResult = "Error: " + ex.Message; Status = "Read failed."; }
    }

    private async Task ExportKeyAsync()
    {
        IsBusy = true;
        try
        {
            var outFile = Path.Combine(S.Config.WorkspacePath, "registry-exports",
                $"export-{DateTime.Now:yyyyMMdd-HHmmss}.reg");
            await S.RegistryEngine.ExportKeyAsync(ExportKeyPath, outFile);
            Status = $"Exported to {outFile}";
        }
        catch (Exception ex) { Status = "Export failed: " + ex.Message; }
        finally { IsBusy = false; }
    }

    private void LoadProposals()
    {
        // Documented, reviewable proposals — NOT applied. Shown with purpose + rollback.
        Proposals.Add(new RegistryChangeProposal
        {
            KeyPath = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection",
            ValueName = "AllowTelemetry", ValueKind = "REG_DWORD",
            ProposedValue = "0 (Security)",
            Purpose = "Reduce diagnostic data to the minimum level on the built image.",
            RollbackProcedure = "Delete the AllowTelemetry value (or set to 1) to restore defaults.",
            Experimental = false
        });
        Proposals.Add(new RegistryChangeProposal
        {
            KeyPath = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\CloudContent",
            ValueName = "DisableWindowsConsumerFeatures", ValueKind = "REG_DWORD",
            ProposedValue = "1",
            Purpose = "Stop silent install of suggested consumer apps on a lean mobile image.",
            RollbackProcedure = "Set to 0 or delete the value.",
            Experimental = false
        });
        Proposals.Add(new RegistryChangeProposal
        {
            KeyPath = @"HKLM\SYSTEM\CurrentControlSet\Control\Power",
            ValueName = "HiberbootEnabled", ValueKind = "REG_DWORD",
            ProposedValue = "0",
            Purpose = "Disable fast startup — behaviour differs on ARM/mobile power paths; test boot reliability.",
            RollbackProcedure = "Set back to 1.",
            Experimental = true
        });
    }
}
