using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

public sealed class ServiceAnalyzerViewModel : PageViewModel
{
    private readonly ObservableCollection<ServiceInfo> _all = new();

    public ServiceAnalyzerViewModel(AppServices s) : base(s, "Service Analyzer", "")
    {
        Items = new ListCollectionView(_all) { Filter = FilterPredicate };
        ScanCommand = new AsyncRelayCommand(ScanAsync, () => !IsBusy);
        Filters = new ObservableCollection<string> { "All" };
        foreach (var r in Enum.GetNames<RecommendationAction>()) Filters.Add(r);
        _filter = "All";
    }

    public ICollectionView Items { get; }
    public ObservableCollection<string> Filters { get; }
    public AsyncRelayCommand ScanCommand { get; }

    private string _filter;
    public string Filter { get => _filter; set { if (SetProperty(ref _filter, value)) Items.Refresh(); } }

    private string _search = "";
    public string Search { get => _search; set { if (SetProperty(ref _search, value)) Items.Refresh(); } }

    private bool _hardwareOnly;
    public bool HardwareOnly { get => _hardwareOnly; set { if (SetProperty(ref _hardwareOnly, value)) Items.Refresh(); } }

    private string _summary = "";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private bool FilterPredicate(object o)
    {
        if (o is not ServiceInfo s) return false;
        if (Filter != "All" && s.Recommendation.ToString() != Filter) return false;
        if (HardwareOnly && !s.HardwareRelated) return false;
        if (!string.IsNullOrWhiteSpace(Search))
        {
            var q = Search.Trim();
            if (!(s.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                  s.Name.Contains(q, StringComparison.OrdinalIgnoreCase))) return false;
        }
        return true;
    }

    private async Task ScanAsync()
    {
        IsBusy = true;
        Status = "Enumerating services…";
        try
        {
            var list = await S.ServiceEngine.GetServicesAsync();
            _all.Clear();
            foreach (var s in list) _all.Add(s);
            Items.Refresh();

            Summary = $"{list.Count} services · preserve {list.Count(x => x.Recommendation == RecommendationAction.Preserve)} · " +
                      $"investigate {list.Count(x => x.Recommendation == RecommendationAction.Investigate)} · " +
                      $"test-disable {list.Count(x => x.Recommendation == RecommendationAction.DisableUnderTesting)} · " +
                      $"hardware {list.Count(x => x.HardwareRelated)}";
            Status = "Scan complete. Nothing was changed.";
        }
        catch (Exception ex) { Status = "Scan failed: " + ex.Message; }
        finally { IsBusy = false; }
    }
}
