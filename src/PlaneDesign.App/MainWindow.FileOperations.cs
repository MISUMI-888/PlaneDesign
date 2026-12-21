using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using PlaneDesign.App.Dialogs;
using PlaneDesign.Core.Storage;
using PlaneDesign.Core.Sync;

namespace PlaneDesign.App;

public partial class MainWindow
{
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || !_viewModel.HasUnsavedChanges)
        {
            return;
        }

        var result = MessageBox.Show(
            this,
            "未保存の変更があります。閉じる前に保存しますか？",
            "終了確認",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question);

        switch (result)
        {
            case MessageBoxResult.Yes:
                if (!TrySaveProject())
                {
                    e.Cancel = true;
                }
                break;

            case MessageBoxResult.No:
                break;

            case MessageBoxResult.Cancel:
            default:
                e.Cancel = true;
                break;
        }
    }

    private void OnViewModelConflictDetected(object? sender, ExternalConflictInfo conflict)
    {
        if (_isClosed)
        {
            return;
        }

        HandleConflict(conflict);
    }

    private void HandleConflict(ExternalConflictInfo conflict)
    {
        if (_isClosed ||
            _isHandlingConflict ||
            _viewModel.Session.PendingConflict is not { } pendingConflict ||
            pendingConflict.ConflictId != conflict.ConflictId)
        {
            return;
        }

        _isHandlingConflict = true;
        try
        {
            var dialog = new ConflictResolutionDialog(conflict, _viewModel.Session.CurrentFilePath)
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true && dialog.SelectedChoice is { } choice)
            {
                _viewModel.Session.ResolveConflict(
                    choice,
                    dialog.SelectedSaveAsPath,
                    overwrite: true,
                    expectedConflictId: conflict.ConflictId);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"外部競合の解決に失敗しました:\n{ex.Message}",
                "競合解決エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _isHandlingConflict = false;
        }
    }

    private void OnViewModelFileIssueDetected(object? sender, FileIssueInfo issue)
    {
        if (_isClosed)
        {
            return;
        }

        HandleFileIssue(issue);
    }

    private void HandleFileIssue(FileIssueInfo issue)
    {
        if (_isClosed || _isHandlingFileIssue)
        {
            return;
        }

        _isHandlingFileIssue = true;
        try
        {
            if (issue.RecoverableHistory.Count > 0 && issue.DiscoveredProjectId is { } projectId)
            {
                var confirm = MessageBox.Show(
                    this,
                    $"{issue.Message}\n\n履歴スナップショット ({issue.RecoverableHistory.Count} 件) から復旧しますか？",
                    "プロジェクトファイル異常検知",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }

                var dialog = new HistoryDialog(
                    issue.RecoverableHistory,
                    title: "ファイル異常からの履歴復旧",
                    headerMessage: issue.Message)
                {
                    Owner = this
                };

                if (dialog.ShowDialog() == true && dialog.SelectedEntryId is { } entryId)
                {
                    _viewModel.Session.RecoverFromHistory(dialog.SelectedProjectId ?? projectId, entryId);
                }
            }
            else
            {
                MessageBox.Show(
                    this,
                    $"{issue.Message}\n\n利用可能な履歴スナップショットが見つかりません。「名前を付けて保存」で現在の設計を別ファイルへ保存してください。",
                    "プロジェクトファイル異常検知",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"履歴からの復旧に失敗しました:\n{ex.Message}",
                "復旧エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _isHandlingFileIssue = false;
        }
    }

    private void NewCommand_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (_viewModel.Session.HasUnsavedChanges)
        {
            var res = MessageBox.Show(
                this,
                "未保存の変更があります。破棄して新規プロジェクトを作成しますか？",
                "新規作成の確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                return;
            }
        }

        _viewModel.NewEmptyProject();
    }

    private void OpenCommand_Executed(object sender, ExecutedRoutedEventArgs e)
    {
        if (_viewModel.Session.HasUnsavedChanges)
        {
            var res = MessageBox.Show(
                this,
                "未保存の変更があります。破棄して別のプロジェクトを開きますか？",
                "開く確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (res != MessageBoxResult.Yes)
            {
                return;
            }
        }

        var dialog = new OpenFileDialog
        {
            Title = "プロジェクトを開く",
            Filter = "PlaneDesign プロジェクト (*.pdes.json)|*.pdes.json|JSON ファイル (*.json)|*.json|すべてのファイル (*.*)|*.*"
        };

        if (TryResolveDialogPath(_viewModel.Session.CurrentFilePath, out var initialDirectory, out _))
        {
            dialog.InitialDirectory = initialDirectory;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            _viewModel.Session.Open(dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"プロジェクトを開けませんでした:\n{ex.Message}",
                "開くエラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void SaveCommand_Executed(object sender, ExecutedRoutedEventArgs e) =>
        TrySaveProject();

    private void SaveAsCommand_Executed(object sender, ExecutedRoutedEventArgs e) =>
        TrySaveProjectAs();

    private bool TrySaveProject()
    {
        if (_viewModel.Session.CurrentFilePath is null)
        {
            return TrySaveProjectAs();
        }

        try
        {
            _viewModel.Session.Save();
            return true;
        }
        catch (RevisionConflictException ex)
        {
            MessageBox.Show(
                this,
                $"ディスク上のファイルが外部更新されています。\n期待 rev: {ex.ExpectedRevision} / 現在 rev: {ex.CurrentRevision}\n「名前を付けて保存」または競合解決を行ってください。",
                "保存競合",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return false;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"保存に失敗しました:\n{ex.Message}",
                "保存エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return false;
        }
    }

    private bool TrySaveProjectAs()
    {
        var dialog = new SaveFileDialog
        {
            Title = "名前を付けて保存",
            Filter = "PlaneDesign プロジェクト (*.pdes.json)|*.pdes.json|JSON ファイル (*.json)|*.json",
            DefaultExt = ".pdes.json",
            AddExtension = true
        };

        if (TryResolveDialogPath(_viewModel.Session.CurrentFilePath, out var initialDirectory, out var fileName))
        {
            dialog.InitialDirectory = initialDirectory;
            dialog.FileName = fileName;
        }
        else
        {
            dialog.FileName = $"{_viewModel.Project.Name}.pdes.json";
        }

        if (dialog.ShowDialog(this) != true)
        {
            return false;
        }

        try
        {
            _viewModel.Session.SaveAs(dialog.FileName, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"名前を付けて保存に失敗しました:\n{ex.Message}",
                "保存エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return false;
        }
    }

    private static bool TryResolveDialogPath(string? rawPath, out string directory, out string fileName)
    {
        directory = string.Empty;
        fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        try
        {
            var fullPath = Path.GetFullPath(rawPath);
            directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
            fileName = Path.GetFileName(fullPath);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private void HistoryMenu_Click(object sender, RoutedEventArgs e)
    {
        var filePath = _viewModel.Session.CurrentFilePath;
        if (string.IsNullOrWhiteSpace(filePath))
        {
            MessageBox.Show(
                this,
                "履歴を表示・復元するには、先にプロジェクトをファイルへ保存してください。",
                "履歴・復元",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        try
        {
            IReadOnlyList<HistoryEntryMetadata> entries;
            var mainFileHealthy = true;

            try
            {
                entries = _viewModel.ListHistory(filePath);
            }
            catch (Exception ex) when (ex is ProjectCorruptedException
                                       or FileNotFoundException
                                       or DirectoryNotFoundException
                                       or UnsupportedSchemaVersionException)
            {
                mainFileHealthy = false;
                entries = _viewModel.ListHistoryByProjectId(filePath, _viewModel.Project.ProjectId).Entries;
            }

            var dialog = new HistoryDialog(entries)
            {
                Owner = this
            };

            if (dialog.ShowDialog() == true && dialog.SelectedEntryId is { } entryId)
            {
                if (mainFileHealthy)
                {
                    _viewModel.Session.RestoreHistoryEntry(entryId);
                }
                else
                {
                    _viewModel.Session.RecoverFromHistory(dialog.SelectedProjectId ?? _viewModel.Project.ProjectId, entryId);
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"履歴の読み込みまたは復元に失敗しました:\n{ex.Message}",
                "履歴エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ExportMenu_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ExportDialog(_viewModel.Project, _viewModel.Session.CurrentFilePath, currentRevisionProvider: () => _viewModel.Project.Revision)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private void ResetSampleMenu_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            this,
            "現在の形状を破棄し、サンプル形状にリセットしますか？",
            "サンプル形状のリセット確認",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        _viewModel.ResetSampleProject();
    }

    private void ExitMenu_Click(object sender, RoutedEventArgs e) =>
        Close();
}
