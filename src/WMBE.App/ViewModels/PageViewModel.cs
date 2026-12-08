using Wmbe.App.Mvvm;

namespace Wmbe.App.ViewModels;

/// <summary>Base class for every navigable page.</summary>
public abstract class PageViewModel : ObservableObject
{
    protected readonly AppServices S;

    protected PageViewModel(AppServices services, string title, string glyph)
    {
        S = services;
        Title = title;
        Glyph = glyph;
    }

    public string Title { get; }
    public string Glyph { get; }

    /// <summary>Sidebar group heading (functional area) this page appears under. Set by the shell.</summary>
    public string Group { get; set; } = "";

    /// <summary>Stable navigation key used by landing cards / hub links. Defaults to the type name.</summary>
    public string NavKey { get; set; } = "";

    /// <summary>Label in the sidebar menu (defaults to the page title).</summary>
    public string NavTitle { get => _navTitle ?? Title; set => _navTitle = value; }
    private string? _navTitle;

    private bool _isCurrent;
    /// <summary>True while this page is the one shown (drives the sidebar highlight).</summary>
    public bool IsCurrent { get => _isCurrent; set => SetProperty(ref _isCurrent, value); }

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            // Leaving the busy state clears any determinate progress so the next op starts clean.
            if (!value) ResetProgress();
            OnPropertyChanged(nameof(ShowIndeterminate));
            OnPropertyChanged(nameof(ShowDeterminate));
        }
    }

    private string _status = "";
    public string Status { get => _status; set => SetProperty(ref _status, value); }

    // ---- Progress (reusable across every page) --------------------------------------------------
    // A page shows a spinner (indeterminate) while busy, OR a percentage bar once it reports a
    // determinate percent via SetProgress. Call ResetProgress (or clear IsBusy) to return to spinner.

    private double _progress;          // 0..100
    private bool _hasProgress;         // true once a determinate percent has been reported
    private string _progressText = ""; // e.g. "Applying image — 42%"

    /// <summary>Current percentage (0–100). Only meaningful when <see cref="HasProgress"/> is true.</summary>
    public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }

    /// <summary>True when a real percentage is known (show a determinate bar instead of a spinner).</summary>
    public bool HasProgress
    {
        get => _hasProgress;
        private set
        {
            if (!SetProperty(ref _hasProgress, value)) return;
            OnPropertyChanged(nameof(ShowIndeterminate));
            OnPropertyChanged(nameof(ShowDeterminate));
        }
    }

    /// <summary>Label shown beside/!inside the progress bar.</summary>
    public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }

    /// <summary>Show the spinner: busy but no known percentage.</summary>
    public bool ShowIndeterminate => IsBusy && !HasProgress;

    /// <summary>Show the percentage bar: busy with a known percentage.</summary>
    public bool ShowDeterminate => IsBusy && HasProgress;

    /// <summary>Report a determinate percentage (0–100) and optional label. Switches the UI to a real bar.</summary>
    public void SetProgress(double percent, string? text = null)
    {
        Progress = Math.Clamp(percent, 0, 100);
        if (text is not null) ProgressText = text;
        if (!HasProgress) HasProgress = true;
    }

    /// <summary>Return to the spinner state (no known percentage).</summary>
    public void ResetProgress()
    {
        if (HasProgress) HasProgress = false;
        Progress = 0;
        ProgressText = "";
    }

    public bool Initialized { get; private set; }

    public async Task EnsureInitializedAsync()
    {
        if (Initialized) return;
        Initialized = true;
        try { await InitializeAsync(); }
        catch (Exception ex) { S.Log.Error(Title, ex.Message); Status = "Error: " + ex.Message; }
    }

    protected virtual Task InitializeAsync() => Task.CompletedTask;
}
