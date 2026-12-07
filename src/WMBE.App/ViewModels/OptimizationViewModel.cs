using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;
using Wmbe.Core.Profiles;

namespace Wmbe.App.ViewModels;

public sealed class OptimizationViewModel : PageViewModel
{
    public OptimizationViewModel(AppServices s) : base(s, "Optimization Engine", "")
    {
        Profiles = new ObservableCollection<OptimizationProfile>(ProfileCatalog.BuiltIn);
        _selectedProfile = Profiles.First(p => p.Kind == ProfileKind.Mobile);
        GenerateCommand = new AsyncRelayCommand(GenerateAsync, () => !IsBusy);
        ExportPlanCommand = new AsyncRelayCommand(ExportPlanAsync, () => Recommendations.Count > 0 && !IsBusy);
        AddToBuildCommand = new RelayCommand(AddToBuild, () => Recommendations.Count > 0);
    }

    public ObservableCollection<OptimizationProfile> Profiles { get; }
    public ObservableCollection<OptimizationRecommendation> Recommendations { get; } = new();
    public AsyncRelayCommand GenerateCommand { get; }
    public AsyncRelayCommand ExportPlanCommand { get; }
    public RelayCommand AddToBuildCommand { get; }

    private OptimizationProfile _selectedProfile;
    public OptimizationProfile SelectedProfile { get => _selectedProfile; set => SetProperty(ref _selectedProfile, value); }

    private string _summary = "Choose a profile and generate recommendations. Nothing is applied — every item is reviewable and reversible.";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private async Task GenerateAsync()
    {
        IsBusy = true;
        Status = "Collecting components and services (live)…";
        Recommendations.Clear();
        try
        {
            var comps = await S.ComponentEngine.AnalyzeAsync(AnalysisTarget.LiveSystem);
            var svcs = await S.ServiceEngine.GetServicesAsync();
            var report = S.OptimizationEngine.GenerateReport(SelectedProfile, comps, svcs);

            foreach (var r in report.Recommendations) Recommendations.Add(r);
            ExportPlanCommand.RaiseCanExecuteChanged();
            AddToBuildCommand.RaiseCanExecuteChanged();

            Summary = $"Profile '{SelectedProfile.Name}': {report.Recommendations.Count} recommendation(s) · " +
                      $"preserve {report.PreserveCount} · investigate {report.InvestigateCount}. None applied.";
            Status = "Recommendations generated.";
        }
        catch (Exception ex) { Status = "Generation failed: " + ex.Message; }
        finally { IsBusy = false; }
    }

    private void AddToBuild()
    {
        var selected = Recommendations.Where(r => r.Selected).ToList();
        if (selected.Count == 0)
        {
            Status = "Tick the items you want to apply, then add them to the build.";
            return;
        }

        // Replace the basket with the current selection so the build applies exactly what is ticked.
        S.BuildBasket.Clear();
        foreach (var r in selected) S.BuildBasket.Add(r);

        var components = selected.Count(r => r.Id.StartsWith("cmp:", StringComparison.Ordinal));
        var services = selected.Count - components;
        Status = services == 0
            ? $"Queued {components} component change(s) for the next build. Open ARM64 Image Builder to run it."
            : $"Queued {components} component change(s) for the next build; {services} service item(s) are deferred to offline registry config (not applied by DISM).";
    }

    private async Task ExportPlanAsync()
    {
        IsBusy = true;
        try
        {
            var selected = Recommendations.Where(r => r.Selected).ToList();
            if (selected.Count == 0) selected = Recommendations.ToList();
            var dir = Path.Combine(S.Config.WorkspacePath, "optimization-plans");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"plan-{SelectedProfile.Kind}-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(selected, new JsonSerializerOptions { WriteIndented = true }));
            Status = $"Plan exported ({selected.Count} items) → {file}";
        }
        catch (Exception ex) { Status = "Export failed: " + ex.Message; }
        finally { IsBusy = false; }
    }
}
