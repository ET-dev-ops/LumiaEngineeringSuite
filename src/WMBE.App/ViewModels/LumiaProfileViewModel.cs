using System.Collections.ObjectModel;
using System.Text.Json;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

public sealed class LumiaProfileViewModel : PageViewModel
{
    private const string StateKey = "lumia-hwstate";

    public LumiaProfileViewModel(AppServices s) : base(s, "Lumia 950 XL Profile", "")
    {
        Profile = DeviceProfiles.Lumia950Xl();
        States = new ObservableCollection<HardwareState>(Enum.GetValues<HardwareState>());
        SaveCommand = new RelayCommand(Save);
        LoadStates();
        foreach (var h in Profile.HardwareChecklist) Checklist.Add(h);
    }

    public DeviceProfile Profile { get; }
    public ObservableCollection<HardwareComponentStatus> Checklist { get; } = new();
    public ObservableCollection<HardwareState> States { get; }
    public RelayCommand SaveCommand { get; }

    public string Specs =>
        $"SoC: {Profile.Soc}   ·   RAM: {Profile.RamGb:N0} GB   ·   Storage: {Profile.StorageGb:N0} GB   ·   Display: {Profile.Display}   ·   Arch: {Profile.Architecture}";

    private string _status2 = "Set each component's real state as WOA bring-up progresses, then Save. Nothing here is assumed working.";
    public string Note { get => _status2; private set => SetProperty(ref _status2, value); }

    private void LoadStates()
    {
        try
        {
            var json = S.Database.GetSetting(StateKey);
            if (string.IsNullOrEmpty(json)) return;
            var map = JsonSerializer.Deserialize<Dictionary<string, HardwareState>>(json);
            if (map is null) return;
            foreach (var h in Profile.HardwareChecklist)
                if (map.TryGetValue(h.Component, out var st)) h.State = st;
        }
        catch { /* ignore corrupt persisted state */ }
    }

    private void Save()
    {
        try
        {
            var map = Checklist.ToDictionary(h => h.Component, h => h.State);
            S.Database.SetSetting(StateKey, JsonSerializer.Serialize(map));
            var working = Checklist.Count(h => h.State == HardwareState.Working);
            Note = $"Saved. {working}/{Checklist.Count} components marked working.";
        }
        catch (Exception ex) { Note = "Save failed: " + ex.Message; }
    }
}
