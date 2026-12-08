using System.Collections.ObjectModel;
using System.IO;
using Microsoft.Win32;
using Wmbe.App.Mvvm;
using Wmbe.Core.Engines;
using Wmbe.Core.Models;

namespace Wmbe.App.ViewModels;

/// <summary>
/// Root access (Module 2) — enables / disables root on a phone whose bootloader is <b>already unlocked</b>,
/// in mass-storage mode, by applying WPinternals' named patch sets to the mounted MainOS (and, on older
/// bootloaders, EFIESP) volumes. This needs no bootloader exploit (see <c>docs/features/LUMIA_UNLOCK.md</c>).
/// LES ships no patch database — the user points at one (e.g. from their own WPinternals install). Every
/// write is hash-verified by <see cref="LumiaPatchEngine"/>; behaviour is confirmed on the phone after a
/// reboot. Destructive and <b>not hardware-tested</b>: admin + a typed confirmation are required.
/// </summary>
public sealed class RootAccessViewModel : PageViewModel
{
    public RootAccessViewModel(AppServices s) : base(s, "Root Access", "")
    {
        Group = "Bootloader & Unlock";
        NavKey = "rootAccess";

        BrowseDbCommand = new RelayCommand(BrowseDb);
        BrowseMainOsCommand = new RelayCommand(BrowseMainOs);
        BrowseEfiespCommand = new RelayCommand(BrowseEfiesp);
        EnableCommand = new AsyncRelayCommand(() => RunAsync(enable: true), () => CanRun(EnableToken));
        DisableCommand = new AsyncRelayCommand(() => RunAsync(enable: false), () => CanRun(DisableToken));
    }

    public const string EnableToken = "ENABLE ROOT";
    public const string DisableToken = "DISABLE ROOT";

    private string _patchDbPath = "";
    public string PatchDbPath { get => _patchDbPath; set { if (SetProperty(ref _patchDbPath, value)) RaiseCans(); } }

    private string _mainOsPath = "";
    public string MainOsPath { get => _mainOsPath; set { if (SetProperty(ref _mainOsPath, value)) RaiseCans(); } }

    private string _efiespPath = "";
    public string EfiespPath { get => _efiespPath; set => SetProperty(ref _efiespPath, value); }

    private bool _isNewBootloader = true;
    /// <summary>950 / 950 XL (Spec B) have the new bootloader; then only MainOS is patched and EFIESP isn't needed.</summary>
    public bool IsNewBootloader { get => _isNewBootloader; set => SetProperty(ref _isNewBootloader, value); }

    private bool _unlockedAsserted;
    /// <summary>The user confirms the phone is already bootloader-unlocked and in mass-storage mode (LES can't grant this).</summary>
    public bool UnlockedAsserted { get => _unlockedAsserted; set { if (SetProperty(ref _unlockedAsserted, value)) RaiseCans(); } }

    private string _token = "";
    public string Token { get => _token; set { if (SetProperty(ref _token, value)) RaiseCans(); } }

    public bool IsElevated => S.IsElevated;

    public ObservableCollection<string> Steps { get; } = new();
    public ObservableCollection<string> Problems { get; } = new();

    private RootPatchResult? _result;
    public RootPatchResult? Result { get => _result; private set { SetProperty(ref _result, value); OnPropertyChanged(nameof(HasResult)); OnPropertyChanged(nameof(ResultOk)); } }
    public bool HasResult => Result is not null;
    public bool ResultOk => Result is { Ok: true };

    public RelayCommand BrowseDbCommand { get; }
    public RelayCommand BrowseMainOsCommand { get; }
    public RelayCommand BrowseEfiespCommand { get; }
    public AsyncRelayCommand EnableCommand { get; }
    public AsyncRelayCommand DisableCommand { get; }

    private bool CanRun(string expectedToken) =>
        !IsBusy && S.IsElevated && UnlockedAsserted &&
        !string.IsNullOrWhiteSpace(PatchDbPath) && File.Exists(PatchDbPath) &&
        !string.IsNullOrWhiteSpace(MainOsPath) && Directory.Exists(MainOsPath) &&
        string.Equals(Token.Trim(), expectedToken, StringComparison.Ordinal);

    private void RaiseCans() { EnableCommand.RaiseCanExecuteChanged(); DisableCommand.RaiseCanExecuteChanged(); }

    private void BrowseDb()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select the patch database (PatchDefinitions.xml, read-only)",
            Filter = "Patch definitions (*.xml)|*.xml|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true) PatchDbPath = dlg.FileName;
    }

    private void BrowseMainOs()
    {
        var dlg = new OpenFolderDialog { Title = "Select the phone's mounted MainOS volume (its root)" };
        if (dlg.ShowDialog() == true) MainOsPath = dlg.FolderName;
    }

    private void BrowseEfiesp()
    {
        var dlg = new OpenFolderDialog { Title = "Select the phone's mounted EFIESP volume (older bootloaders only)" };
        if (dlg.ShowDialog() == true) EfiespPath = dlg.FolderName;
    }

    private async Task RunAsync(bool enable)
    {
        var expected = enable ? EnableToken : DisableToken;
        if (!CanRun(expected)) return;

        IsBusy = true; Result = null; Steps.Clear(); Problems.Clear();
        Status = enable ? "Enabling root…" : "Disabling root…";
        try
        {
            PatchDefinitionSet defs;
            try { defs = LumiaPatchEngine.Parse(File.ReadAllText(PatchDbPath)); }
            catch (Exception ex) { Status = "Couldn't read the patch database: " + ex.Message; Problems.Add(ex.Message); return; }

            var mainStore = new DirectoryPatchStore(MainOsPath);
            IPatchFileStore? efi = string.IsNullOrWhiteSpace(EfiespPath) ? null : new DirectoryPatchStore(EfiespPath);

            var res = await Task.Run(() => enable
                ? RootAccessPatcher.Enable(defs, mainStore, efi, IsNewBootloader, IsNewBootloader)
                : RootAccessPatcher.Disable(defs, mainStore, efi, IsNewBootloader, IsNewBootloader));

            Result = res;
            foreach (var s in res.Steps) Steps.Add(s);
            foreach (var p in res.Problems) Problems.Add(p);
            Status = res.Ok
                ? res.Message + " Reboot the phone and confirm the behaviour on the device — LES verified the file patches, not the running OS."
                : res.Message;
            S.Log.Info("Root", (enable ? "Enable" : "Disable") + " root: " + (res.Ok ? "patches written (" + res.FilesChanged.Count + " file(s))" : "failed — " + res.Message));
        }
        catch (Exception ex)
        {
            Status = "Error: " + ex.Message;
            Problems.Add(ex.Message);
            S.Log.Error("Root", ex.ToString());
        }
        finally { IsBusy = false; Token = ""; RaiseCans(); }
    }
}
