using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

public sealed class DriverAnalyzerViewModel : PageViewModel
{
    private readonly ObservableCollection<DriverInfo> _all = new();

    public DriverAnalyzerViewModel(AppServices s) : base(s, "Driver Analyzer", "")
    {
        Items = new ListCollectionView(_all) { Filter = FilterPredicate };
        Items.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DriverInfo.HardwareCategory)));
        ScanLiveCommand = new AsyncRelayCommand(() => ScanAsync(AnalysisTarget.LiveSystem), () => !IsBusy);
        ScanOfflineCommand = new AsyncRelayCommand(ScanOfflineAsync, () => !IsBusy);
    }

    public ICollectionView Items { get; }
    public AsyncRelayCommand ScanLiveCommand { get; }
    public AsyncRelayCommand ScanOfflineCommand { get; }

    private string _offlinePath = "";
    public string OfflinePath { get => _offlinePath; set => SetProperty(ref _offlinePath, value); }

    private string _search = "";
    public string Search { get => _search; set { if (SetProperty(ref _search, value)) Items.Refresh(); } }

    private string _summary = "Scan live drivers, or point at a mounted offline image. Static INF data is metadata only — it does not prove runtime compatibility on the Lumia 950 XL.";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    private bool FilterPredicate(object o)
    {
        if (o is not DriverInfo d) return false;
        if (string.IsNullOrWhiteSpace(Search)) return true;
        var q = Search.Trim();
        return (d.PublishedName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (d.Provider?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (d.ClassName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
            || (d.OriginalFileName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private async Task ScanOfflineAsync()
    {
        if (!System.IO.Directory.Exists(OfflinePath))
        {
            Status = "Enter a valid mounted-image directory.";
            return;
        }
        await ScanAsync(AnalysisTarget.Offline(OfflinePath));
    }

    private async Task ScanAsync(AnalysisTarget target)
    {
        IsBusy = true;
        Status = $"Enumerating drivers — {target}…";
        try
        {
            var list = await S.DriverEngine.GetDriversAsync(target);
            _all.Clear();
            foreach (var d in list) _all.Add(d);
            Items.Refresh();

            var arm64 = list.Count(d => d.Architecture == TargetArchitecture.Arm64);
            var byCat = list.GroupBy(d => d.HardwareCategory).OrderByDescending(g => g.Count()).Take(6);
            Summary = $"{list.Count} driver packages · ARM64 {arm64} · inbox {list.Count(d => d.Source == DriverSource.IncludedInWindows)} · " +
                      string.Join(" · ", byCat.Select(g => $"{g.Key} {g.Count()}"));
            Status = "Driver scan complete.";
        }
        catch (Exception ex) { Status = "Driver scan failed: " + ex.Message; }
        finally { IsBusy = false; }
    }
}
