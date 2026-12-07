using System.Collections.ObjectModel;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;
using Wmbe.Data;

namespace Wmbe.App.ViewModels;

public sealed class ImageManagerViewModel : PageViewModel
{
    public ImageManagerViewModel(AppServices s) : base(s, "Image Manager", "")
    {
        BrowseCommand = new RelayCommand(Browse);
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => !IsBusy && System.IO.File.Exists(SelectedImagePath));
    }

    public RelayCommand BrowseCommand { get; }
    public AsyncRelayCommand ImportCommand { get; }

    public ObservableCollection<WimEditionInfo> Editions { get; } = new();
    public ObservableCollection<ImportedImageRow> History { get; } = new();

    private string _selectedImagePath = "";
    public string SelectedImagePath
    {
        get => _selectedImagePath;
        set { if (SetProperty(ref _selectedImagePath, value)) ImportCommand.RaiseCanExecuteChanged(); }
    }

    private string _summary = "Select a Windows ISO, WIM or ESD to inspect its editions. The original file is never modified.";
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    protected override Task InitializeAsync()
    {
        LoadHistory();
        return Task.CompletedTask;
    }

    private void Browse()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select a Windows image source",
            Filter = "Windows images (*.iso;*.wim;*.esd)|*.iso;*.wim;*.esd|ISO (*.iso)|*.iso|WIM (*.wim)|*.wim|ESD (*.esd)|*.esd|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog() == true) SelectedImagePath = dlg.FileName;
    }

    private async Task ImportAsync()
    {
        IsBusy = true;
        Editions.Clear();
        Summary = $"Importing {System.IO.Path.GetFileName(SelectedImagePath)}…";
        Status = "Working…";
        try
        {
            var info = await S.ImageEngine.ImportAsync(SelectedImagePath);
            foreach (var e in info.Editions) Editions.Add(e);

            if (info.Editions.Count == 0)
            {
                Summary = info.Notes ?? "No Windows editions were found in the selected source.";
            }
            else
            {
                S.Database.AddImportedImage(info);
                LoadHistory();
                var arch = info.HasArm64Edition ? "ARM64 edition present ✓" : "No ARM64 edition found";
                Summary = $"{info.Kind} · {info.Editions.Count} edition(s) · {arch} · " +
                          $"install image: {System.IO.Path.GetFileName(info.InstallImagePath) ?? "n/a"}";
            }
            Status = "Import complete.";
        }
        catch (Exception ex)
        {
            Summary = "Import failed: " + ex.Message;
            Status = "Failed.";
        }
        finally { IsBusy = false; }
    }

    private void LoadHistory()
    {
        History.Clear();
        foreach (var r in S.Database.GetImportedImages()) History.Add(r);
    }
}
