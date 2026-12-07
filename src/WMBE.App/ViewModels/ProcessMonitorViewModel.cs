using System.Collections.ObjectModel;
using System.Windows.Threading;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>A top-consumer bar row (memory), with a 0..1 ratio for bar width.</summary>
public sealed class ConsumerBar
{
    public string Name { get; init; } = "";
    public double ValueMb { get; init; }
    public double Ratio { get; init; }
}

public sealed class ProcessMonitorViewModel : PageViewModel
{
    private readonly DispatcherTimer _timer;

    public ProcessMonitorViewModel(AppServices s) : base(s, "Process Monitor", "")
    {
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        ToggleLiveCommand = new RelayCommand(ToggleLive);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timer.Tick += async (_, _) => await RefreshAsync();
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public RelayCommand ToggleLiveCommand { get; }

    public ObservableCollection<ProcessInfo> Processes { get; } = new();
    public ObservableCollection<ConsumerBar> TopMemory { get; } = new();

    private bool _live;
    public bool Live { get => _live; private set => SetProperty(ref _live, value); }
    public string LiveLabel => Live ? "Stop live" : "Start live";

    private string _summary = "Take a snapshot to see what is consuming RAM and CPU.";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    protected override Task InitializeAsync() => RefreshAsync();

    private void ToggleLive()
    {
        Live = !Live;
        OnPropertyChanged(nameof(LiveLabel));
        if (Live) _timer.Start(); else _timer.Stop();
    }

    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            var snap = await S.ProcessEngine.SnapshotAsync(400);
            Processes.Clear();
            foreach (var p in snap) Processes.Add(p);

            var top = snap.Take(12).ToList();
            var max = top.Count > 0 ? top.Max(p => p.WorkingSetMb) : 1;
            TopMemory.Clear();
            foreach (var p in top)
                TopMemory.Add(new ConsumerBar { Name = p.Name, ValueMb = p.WorkingSetMb, Ratio = max > 0 ? p.WorkingSetMb / max : 0 });

            var totalMb = snap.Sum(p => p.WorkingSetMb);
            Summary = $"{snap.Count} processes · total working set {totalMb:N0} MB · " +
                      $"top: {string.Join(", ", top.Take(3).Select(p => $"{p.Name} {p.WorkingSetMb:N0}MB"))}";
            Status = $"Snapshot at {DateTime.Now:T}.";
        }
        catch (Exception ex) { Status = "Snapshot failed: " + ex.Message; }
        finally { IsBusy = false; }
    }
}
