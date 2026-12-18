using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.App.Dialogs;

public partial class HistoryDialog : Window
{
    public sealed record HistoryRowItem(
        HistoryEntryMetadata Metadata,
        string RevisionDisplay,
        string TimestampDisplay,
        string OperationSource,
        string FileName);

    public HistoryDialog(
        IReadOnlyList<HistoryEntryMetadata> entries,
        string? title = null,
        string? headerMessage = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        InitializeComponent();

        if (!string.IsNullOrWhiteSpace(title))
        {
            Title = title;
        }

        if (!string.IsNullOrWhiteSpace(headerMessage))
        {
            HeaderSummaryText.Text = headerMessage;
        }
        else
        {
            HeaderSummaryText.Text = $"保存済み履歴スナップショット ({entries.Count} 件) を選択して復元できます。";
        }

        var rows = entries
            .Select(static e => new HistoryRowItem(
                Metadata: e,
                RevisionDisplay: $"rev {e.Revision}",
                TimestampDisplay: e.TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                OperationSource: e.OperationSource,
                FileName: e.FileName))
            .ToArray();

        HistoryListView.ItemsSource = rows;
        if (rows.Length > 0)
        {
            HistoryListView.SelectedIndex = 0;
        }
        else
        {
            SelectionInfoText.Text = "利用可能な履歴スナップショットがありません。";
        }
    }

    public string? SelectedEntryId { get; private set; }

    public Guid? SelectedProjectId { get; private set; }

    private void HistoryListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistoryListView.SelectedItem is HistoryRowItem row)
        {
            RestoreButton.IsEnabled = true;
            SelectionInfoText.Text =
                $"選択中: {row.RevisionDisplay} | {row.TimestampDisplay} | {row.OperationSource} (ID: {row.Metadata.EntryId})";
        }
        else
        {
            RestoreButton.IsEnabled = false;
            SelectionInfoText.Text = "復元する履歴エントリを選択してください。";
        }
    }

    private void HistoryListView_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source
            && FindAncestor<ListViewItem>(source) is not null
            && HistoryListView.SelectedItem is HistoryRowItem)
        {
            ConfirmSelection();
        }
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        var node = current;
        while (node is not null)
        {
            if (node is T match)
            {
                return match;
            }

            node = node is Visual or Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return null;
    }

    private void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        ConfirmSelection();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedEntryId = null;
        SelectedProjectId = null;
        DialogResult = false;
        Close();
    }

    private void ConfirmSelection()
    {
        if (HistoryListView.SelectedItem is not HistoryRowItem row)
        {
            return;
        }

        SelectedEntryId = row.Metadata.EntryId;
        SelectedProjectId = row.Metadata.ProjectId;
        DialogResult = true;
        Close();
    }
}
