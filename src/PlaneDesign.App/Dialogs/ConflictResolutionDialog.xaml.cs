using System.IO;
using System.Windows;
using Microsoft.Win32;
using PlaneDesign.Core.Sync;

namespace PlaneDesign.App.Dialogs;

public partial class ConflictResolutionDialog : Window
{
    private readonly ExternalConflictInfo _conflict;
    private readonly string? _currentFilePath;

    public ConflictResolutionDialog(ExternalConflictInfo conflict, string? currentFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        _conflict = conflict;
        _currentFilePath = currentFilePath;

        InitializeComponent();

        LocalRevisionText.Text = $"rev {conflict.LocalBaseRevision}";
        DiskRevisionText.Text = $"rev {conflict.DiskRevision} ({conflict.DiskProject.Name})";
        DetectedAtText.Text = conflict.DetectedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    }

    public ConflictResolutionChoice? SelectedChoice { get; private set; }

    public string? SelectedSaveAsPath { get; private set; }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        if (LoadExternalRadio.IsChecked == true)
        {
            SelectedChoice = ConflictResolutionChoice.LoadExternal;
            SelectedSaveAsPath = null;
            DialogResult = true;
            Close();
            return;
        }

        if (KeepLocalRadio.IsChecked == true)
        {
            SelectedChoice = ConflictResolutionChoice.KeepLocalAndOverwriteOnNextSave;
            SelectedSaveAsPath = null;
            DialogResult = true;
            Close();
            return;
        }

        if (SaveAsRadio.IsChecked == true)
        {
            var savePath = PromptSaveAsPath();
            if (savePath is null)
            {
                return;
            }

            SelectedChoice = ConflictResolutionChoice.SaveAsNewFile;
            SelectedSaveAsPath = savePath;
            DialogResult = true;
            Close();
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedChoice = null;
        SelectedSaveAsPath = null;
        DialogResult = false;
        Close();
    }

    private string? PromptSaveAsPath()
    {
        var dialog = new SaveFileDialog
        {
            Title = "別名でプロジェクトを保存",
            Filter = "PlaneDesign プロジェクト (*.pdes.json)|*.pdes.json|JSON ファイル (*.json)|*.json",
            DefaultExt = ".pdes.json",
            AddExtension = true
        };

        if (!string.IsNullOrWhiteSpace(_currentFilePath))
        {
            try
            {
                var fullPath = Path.GetFullPath(_currentFilePath);
                dialog.InitialDirectory = Path.GetDirectoryName(fullPath) ?? string.Empty;
                var stem = Path.GetFileName(fullPath);
                if (stem.EndsWith(".pdes.json", StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem[..^".pdes.json".Length];
                }
                else
                {
                    stem = Path.GetFileNameWithoutExtension(stem);
                }

                dialog.FileName = $"{SanitizeFileStem(stem)}_local.pdes.json";
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                dialog.FileName = $"{SanitizeFileStem(_conflict.DiskProject.Name)}_local.pdes.json";
            }
        }
        else
        {
            dialog.FileName = $"{SanitizeFileStem(_conflict.DiskProject.Name)}_local.pdes.json";
        }

        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private static string SanitizeFileStem(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "project" : cleaned;
    }
}
