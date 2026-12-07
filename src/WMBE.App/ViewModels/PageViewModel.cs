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

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set => SetProperty(ref _isBusy, value); }

    private string _status = "";
    public string Status { get => _status; set => SetProperty(ref _status, value); }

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
