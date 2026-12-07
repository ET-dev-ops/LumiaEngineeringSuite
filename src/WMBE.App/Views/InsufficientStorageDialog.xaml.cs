using System.Collections.Generic;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Wmbe.Core.Models;

namespace Wmbe.App.Views;

/// <summary>
/// Shown when the selected workspace cannot host an operation. Offers the user a drive with enough
/// space or a folder of their choosing. WMBE never picks a drive automatically — the user confirms.
/// On confirm, <see cref="ChosenWorkspacePath"/> holds the selected location.
/// </summary>
public partial class InsufficientStorageDialog : Window
{
    public string? ChosenWorkspacePath { get; private set; }

    public InsufficientStorageDialog(StorageAssessment assessment, IReadOnlyList<DriveCandidate> suitable)
    {
        InitializeComponent();
        DataContext = new
        {
            Summary = $"Your current workspace ({assessment.DriveRoot}) does not have enough space for this build. " +
                      "Choose a drive or folder with more room, or cancel.",
            RequiredText = $"{assessment.RequiredGb:N1} GB",
            AvailableText = $"{assessment.AvailableGb:N1} GB",
            Suitable = suitable
        };
    }

    private void UseSelectedDrive_Click(object sender, RoutedEventArgs e)
    {
        if (DrivesList.SelectedItem is DriveCandidate d)
            SetChoice(Path.Combine(d.Root, "Windows11MobileWorkspace"));
        else
            ChoiceText.Text = "Select a drive from the list first, or browse for a folder.";
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose a workspace folder with enough space" };
        if (dlg.ShowDialog() == true) SetChoice(dlg.FolderName);
    }

    private void SetChoice(string path)
    {
        ChosenWorkspacePath = path;
        ChoiceText.Text = "New workspace: " + path;
        ConfirmButton.IsEnabled = true;
    }

    private void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ChosenWorkspacePath)) return;
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
