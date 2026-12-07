using System.Collections.ObjectModel;
using System.Diagnostics;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

public sealed class BuildHistoryViewModel : PageViewModel
{
    public BuildHistoryViewModel(AppServices s) : base(s, "Build History", "")
    {
        RefreshCommand = new RelayCommand(Load);
        OpenWorkspaceCommand = new RelayCommand(OpenWorkspace);
    }

    public ObservableCollection<BuildRecord> Builds { get; } = new();
    public RelayCommand RefreshCommand { get; }
    public RelayCommand OpenWorkspaceCommand { get; }

    protected override Task InitializeAsync() { Load(); return Task.CompletedTask; }

    private void Load()
    {
        Builds.Clear();
        foreach (var b in S.Database.GetBuildHistory()) Builds.Add(b);
        Status = Builds.Count == 0 ? "No builds recorded yet." : $"{Builds.Count} build(s).";
    }

    private void OpenWorkspace()
    {
        try
        {
            var path = S.Config.WorkspacePath;
            System.IO.Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Status = "Could not open workspace: " + ex.Message; }
    }
}
