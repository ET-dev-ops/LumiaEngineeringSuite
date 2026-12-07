using System.Collections.ObjectModel;
using System.Text.Json;
using Wmbe.App.Mvvm;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Hardware profile and WOA bring-up checklist for the connected Lumia. Follows the phone LES detects
/// (950 or 950 XL); with no identified phone the user can pick which profile to view.
/// </summary>
public sealed class LumiaProfileViewModel : PageViewModel
{
    public LumiaProfileViewModel(AppServices s) : base(s, "Lumia Profile", "")
    {
        States = new ObservableCollection<HardwareState>(Enum.GetValues<HardwareState>());
        SaveCommand = new RelayCommand(Save);
        S.Phone.Changed += FollowPhone;
        _model = S.Phone.ConfirmedModel ?? LumiaModelCatalog.ByProductCode(S.Config.LastPhoneRm) ?? LumiaModelCatalog.Lumia950;
        LoadProfile();
    }

    public IReadOnlyList<LumiaModelDescriptor> Models => LumiaModelCatalog.All;
    public ObservableCollection<HardwareComponentStatus> Checklist { get; } = new();
    public ObservableCollection<HardwareState> States { get; }
    public RelayCommand SaveCommand { get; }

    private DeviceProfile _profile = DeviceProfiles.Lumia950();
    public DeviceProfile Profile { get => _profile; private set => SetProperty(ref _profile, value); }

    private LumiaModelDescriptor _model;
    /// <summary>The model shown. Set automatically from the connected phone; selectable when none is identified.</summary>
    public LumiaModelDescriptor SelectedModel
    {
        get => _model;
        set { if (value is not null && SetProperty(ref _model, value)) LoadProfile(); }
    }

    /// <summary>True when the profile follows a phone that named its model (the picker is hidden).</summary>
    public bool FollowsPhone => S.Phone.ConfirmedModel is not null;
    public bool CanChooseModel => !FollowsPhone;

    public string SourceText => S.Phone.ConfirmedModel is { } m
        ? $"Showing the connected phone: {S.Phone.Primary?.Headline}."
        : S.Phone.HasPhone ? "The connected phone hasn't named its model in this mode — choose the profile to view."
        : "No phone connected — choose the profile to view.";

    public string Specs =>
        $"{_model.Codename} · SoC: {Profile.Soc}   ·   RAM: {Profile.RamGb:N0} GB   ·   Storage: {Profile.StorageGb:N0} GB   ·   Display: {Profile.Display}   ·   Arch: {Profile.Architecture}";

    private string _note = "Set each component's real state as WOA bring-up progresses, then Save. Nothing here is assumed working.";
    public string Note { get => _note; private set => SetProperty(ref _note, value); }

    // The 950 XL keeps the original key so states saved before the 950 profile existed still load.
    private string StateKey => _model.Id == LumiaModelId.Lumia950Xl ? "lumia-hwstate" : "lumia-hwstate-950";

    private void FollowPhone()
    {
        if (S.Phone.ConfirmedModel is { } m && m.Id != _model.Id) SelectedModel = m;
        OnPropertyChanged(nameof(FollowsPhone));
        OnPropertyChanged(nameof(CanChooseModel));
        OnPropertyChanged(nameof(SourceText));
    }

    private void LoadProfile()
    {
        Profile = DeviceProfiles.For(_model.Id);
        try
        {
            var json = S.Database.GetSetting(StateKey);
            var map = string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<Dictionary<string, HardwareState>>(json);
            if (map is not null)
                foreach (var h in Profile.HardwareChecklist)
                    if (map.TryGetValue(h.Component, out var st)) h.State = st;
        }
        catch { /* ignore corrupt persisted state */ }
        Checklist.Clear();
        foreach (var h in Profile.HardwareChecklist) Checklist.Add(h);
        OnPropertyChanged(nameof(Specs));
        OnPropertyChanged(nameof(SourceText));
    }

    private void Save()
    {
        try
        {
            var map = Checklist.ToDictionary(h => h.Component, h => h.State);
            S.Database.SetSetting(StateKey, JsonSerializer.Serialize(map));
            var working = Checklist.Count(h => h.State == HardwareState.Working);
            Note = $"Saved for the {_model.FriendlyName}. {working}/{Checklist.Count} components marked working.";
        }
        catch (Exception ex) { Note = "Save failed: " + ex.Message; }
    }
}
