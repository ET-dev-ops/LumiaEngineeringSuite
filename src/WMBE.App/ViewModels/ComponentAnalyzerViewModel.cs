using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

public sealed class ComponentAnalyzerViewModel : PageViewModel
{
    private readonly ObservableCollection<ComponentInfo> _all = new();

    public ComponentAnalyzerViewModel(AppServices s) : base(s, "Component Analyzer", "")
    {
        Items = new ListCollectionView(_all) { Filter = FilterPredicate };
        ScanLiveCommand = new AsyncRelayCommand(() => ScanAsync(AnalysisTarget.LiveSystem), () => !IsBusy);
        ScanOfflineCommand = new AsyncRelayCommand(ScanOfflineAsync, () => !IsBusy);

        Categories = new ObservableCollection<string> { "All" };
        foreach (var c in Enum.GetNames<ComponentCategory>()) Categories.Add(c);
        _categoryFilter = "All";
    }

    public ICollectionView Items { get; }
    public ObservableCollection<string> Categories { get; }
    public AsyncRelayCommand ScanLiveCommand { get; }
    public AsyncRelayCommand ScanOfflineCommand { get; }

    private string _categoryFilter;
    public string CategoryFilter { get => _categoryFilter; set { if (SetProperty(ref _categoryFilter, value)) Items.Refresh(); } }

    private string _search = "";
    public string Search { get => _search; set { if (SetProperty(ref _search, value)) Items.Refresh(); } }

    private string _offlinePath = "";
    public string OfflinePath { get => _offlinePath; set => SetProperty(ref _offlinePath, value); }

    private string _summary = "";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    public string ElevationNote => S.IsElevated
        ? ""
        : "Not running as administrator — online provisioned-app and package inventories usually require elevation and may return nothing.";

    private bool FilterPredicate(object o)
    {
        if (o is not ComponentInfo c) return false;
        if (CategoryFilter != "All" && c.Category.ToString() != CategoryFilter) return false;
        if (!string.IsNullOrWhiteSpace(Search))
        {
            var s = Search.Trim();
            if (!(c.Name.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                  c.Id.Contains(s, StringComparison.OrdinalIgnoreCase))) return false;
        }
        return true;
    }

    private async Task ScanOfflineAsync()
    {
        if (!System.IO.Directory.Exists(OfflinePath))
        {
            Status = "Enter a valid mounted-image directory to analyze offline.";
            return;
        }
        await ScanAsync(AnalysisTarget.Offline(OfflinePath));
    }

    private async Task ScanAsync(AnalysisTarget target)
    {
        IsBusy = true;
        Status = $"Analyzing components — {target}…";
        try
        {
            var list = await S.ComponentEngine.AnalyzeAsync(target);
            _all.Clear();
            foreach (var c in list) _all.Add(c);
            Items.Refresh();

            var byCat = list.GroupBy(c => c.Category).OrderByDescending(g => g.Count());
            Summary = $"{list.Count} components · " + string.Join(" · ", byCat.Select(g => $"{g.Key} {g.Count()}"));
            Status = "Analysis complete.";
        }
        catch (Exception ex)
        {
            Status = "Analysis failed: " + ex.Message;
        }
        finally { IsBusy = false; }
    }
}
