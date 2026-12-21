using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using PlaneDesign.App.Controls;
using PlaneDesign.App.ViewModels;
using PlaneDesign.Core.Models;

namespace PlaneDesign.App;

public partial class MainWindow : Window
{
    public static readonly RoutedCommand NewCommand = new(nameof(NewCommand), typeof(MainWindow));
    public static readonly RoutedCommand OpenCommand = new(nameof(OpenCommand), typeof(MainWindow));
    public static readonly RoutedCommand SaveCommand = new(nameof(SaveCommand), typeof(MainWindow));
    public static readonly RoutedCommand SaveAsCommand = new(nameof(SaveAsCommand), typeof(MainWindow));
    public static readonly RoutedCommand UndoCommand = new(nameof(UndoCommand), typeof(MainWindow));
    public static readonly RoutedCommand RedoCommand = new(nameof(RedoCommand), typeof(MainWindow));

    private static readonly SectionPresetOption[] EditableSectionPresets =
    [
        new(SectionPresetKind.Ellipse, "楕円"),
        new(SectionPresetKind.Circle, "円"),
        new(SectionPresetKind.Rectangle, "矩形"),
        new(SectionPresetKind.RoundedRectangle, "角丸矩形"),
        new(SectionPresetKind.Trapezoid, "台形"),
        new(SectionPresetKind.AsymmetricArch, "非対称アーチ")
    ];

    private static readonly string[] StandardPlateThicknesses = ["1", "2", "3", "5", "7"];

    private sealed record WingAirfoilOption(Guid? AirfoilId, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record SectionPresetOption(SectionPresetKind Kind, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly MainWindowViewModel _viewModel;
    private bool _isHandlingConflict;
    private bool _isHandlingFileIssue;
    private bool _isClosed;
    private bool _isUpdatingDimensionEditor;
    private bool _isUpdatingWeightUi;
    private Guid? _dimensionEditorPartId;
    private int _selectedFuselageStationIndex;
    private int _selectedFuselageHollowZoneIndex;
    private int _selectedWingSectionIndex;

    public MainWindow()
    {
        InitializeComponent();

        _viewModel = new MainWindowViewModel();
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.FocusRequested += OnViewModelFocusRequested;
        _viewModel.ConflictDetected += OnViewModelConflictDetected;
        _viewModel.FileIssueDetected += OnViewModelFileIssueDetected;
        Closed += OnWindowClosed;

        DataContext = _viewModel;

        var viewportSync = new CadViewportSyncContext();
        TopViewport.SyncContext = viewportSync;
        SideViewport.SyncContext = viewportSync;
        FrontViewport.SyncContext = viewportSync;

        FuselageStationPresetComboBox.ItemsSource = EditableSectionPresets;
        WingPlateThicknessComboBox.ItemsSource = StandardPlateThicknesses;

        UpdateViewportLayout();
        SyncToolButtons();
        UpdateWindowTitle();
        UpdateSelectedPartInfo();
        UpdateAnalysisDetails();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.FocusRequested -= OnViewModelFocusRequested;
        _viewModel.ConflictDetected -= OnViewModelConflictDetected;
        _viewModel.FileIssueDetected -= OnViewModelFileIssueDetected;
        Closed -= OnWindowClosed;

        TopViewport.ViewModel = null;
        TopViewport.SyncContext = null;
        SideViewport.ViewModel = null;
        SideViewport.SyncContext = null;
        FrontViewport.ViewModel = null;
        FrontViewport.SyncContext = null;
        SectionViewport.ViewModel = null;
        SectionViewport.SyncContext = null;

        _viewModel.Dispose();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainWindowViewModel.MaximizedViewport):
                UpdateViewportLayout();
                break;

            case nameof(MainWindowViewModel.ActiveTool):
                SyncToolButtons();
                break;

            case nameof(MainWindowViewModel.SelectedPart):
            case nameof(MainWindowViewModel.OpenEndpointWarnings):
                UpdateSelectedPartInfo();
                break;

            case nameof(MainWindowViewModel.Project):
            case nameof(MainWindowViewModel.StatusRevisionSyncText):
                UpdateWindowTitle();
                UpdateSelectedPartInfo();
                break;

            case nameof(MainWindowViewModel.AeroSummary):
            case nameof(MainWindowViewModel.AeroSummaryText):
            case nameof(MainWindowViewModel.WeightSummary):
            case nameof(MainWindowViewModel.WeightSummaryText):
                UpdateAnalysisDetails();
                break;

            case nameof(MainWindowViewModel.CanUndo):
            case nameof(MainWindowViewModel.CanRedo):
                CommandManager.InvalidateRequerySuggested();
                break;
        }
    }

    private void OnViewModelFocusRequested(object? sender, (ViewPlane Plane, Point2D TargetMm) target)
    {
        var viewport = target.Plane switch
        {
            ViewPlane.TopXY => TopViewport,
            ViewPlane.SideXZ => SideViewport,
            ViewPlane.FrontYZ => FrontViewport,
            _ => null
        };

        if (viewport is null)
        {
            return;
        }

        if (!string.IsNullOrEmpty(_viewModel.MaximizedViewport) &&
            !string.Equals(_viewModel.MaximizedViewport, viewport.ViewportKey, StringComparison.Ordinal))
        {
            _viewModel.MaximizedViewport = viewport.ViewportKey;
        }

        viewport.FocusOnPoint(target.TargetMm);
    }

    private void UpdateViewportLayout()
    {
        var maxKey = _viewModel.MaximizedViewport;
        if (string.IsNullOrEmpty(maxKey))
        {
            TopRowDef.MinHeight = 100;
            BottomRowDef.MinHeight = 100;
            LeftColDef.MinWidth = 120;
            RightColDef.MinWidth = 120;

            TopRowDef.Height = new GridLength(1, GridUnitType.Star);
            HorizontalSplitterRowDef.Height = new GridLength(4);
            BottomRowDef.Height = new GridLength(1, GridUnitType.Star);
            LeftColDef.Width = new GridLength(1, GridUnitType.Star);
            VerticalSplitterColDef.Width = new GridLength(4);
            RightColDef.Width = new GridLength(1, GridUnitType.Star);

            ViewportHorizontalSplitter.Visibility = Visibility.Visible;
            ViewportVerticalSplitter.Visibility = Visibility.Visible;

            TopViewport.Visibility = Visibility.Visible;
            SideViewport.Visibility = Visibility.Visible;
            FrontViewport.Visibility = Visibility.Visible;
            SectionViewport.Visibility = Visibility.Visible;

            TopViewport.IsMaximized = false;
            SideViewport.IsMaximized = false;
            FrontViewport.IsMaximized = false;
            SectionViewport.IsMaximized = false;

            TopViewport.Redraw();
            SideViewport.Redraw();
            FrontViewport.Redraw();
            SectionViewport.Redraw();
        }
        else
        {
            var isTop = maxKey is MainWindowViewModel.ViewportFrontYZ or MainWindowViewModel.ViewportSection;
            var isLeft = maxKey is MainWindowViewModel.ViewportFrontYZ or MainWindowViewModel.ViewportTopXY;

            TopRowDef.MinHeight = 0;
            BottomRowDef.MinHeight = 0;
            LeftColDef.MinWidth = 0;
            RightColDef.MinWidth = 0;

            TopRowDef.Height = isTop ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            HorizontalSplitterRowDef.Height = new GridLength(0);
            BottomRowDef.Height = isTop ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            LeftColDef.Width = isLeft ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            VerticalSplitterColDef.Width = new GridLength(0);
            RightColDef.Width = isLeft ? new GridLength(0) : new GridLength(1, GridUnitType.Star);

            ViewportHorizontalSplitter.Visibility = Visibility.Collapsed;
            ViewportVerticalSplitter.Visibility = Visibility.Collapsed;

            TopViewport.Visibility = maxKey == MainWindowViewModel.ViewportTopXY ? Visibility.Visible : Visibility.Collapsed;
            SideViewport.Visibility = maxKey == MainWindowViewModel.ViewportSideXZ ? Visibility.Visible : Visibility.Collapsed;
            FrontViewport.Visibility = maxKey == MainWindowViewModel.ViewportFrontYZ ? Visibility.Visible : Visibility.Collapsed;
            SectionViewport.Visibility = maxKey == MainWindowViewModel.ViewportSection ? Visibility.Visible : Visibility.Collapsed;

            TopViewport.IsMaximized = maxKey == MainWindowViewModel.ViewportTopXY;
            SideViewport.IsMaximized = maxKey == MainWindowViewModel.ViewportSideXZ;
            FrontViewport.IsMaximized = maxKey == MainWindowViewModel.ViewportFrontYZ;
            SectionViewport.IsMaximized = maxKey == MainWindowViewModel.ViewportSection;

            if (TopViewport.Visibility == Visibility.Visible) TopViewport.Redraw();
            if (SideViewport.Visibility == Visibility.Visible) SideViewport.Redraw();
            if (FrontViewport.Visibility == Visibility.Visible) FrontViewport.Redraw();
            if (SectionViewport.Visibility == Visibility.Visible) SectionViewport.Redraw();
        }
    }

    private void SyncToolButtons()
    {
        var tool = _viewModel.ActiveTool;
        SelectToolButton.IsChecked = tool == CadToolMode.Select;
        LineToolButton.IsChecked = tool == CadToolMode.DrawLine;
        ArcToolButton.IsChecked = tool == CadToolMode.DrawArc;
        BezierToolButton.IsChecked = tool == CadToolMode.DrawBezier;
    }

    private void UpdateWindowTitle()
    {
        var fileName = _viewModel.Session.CurrentFilePath is { } path
            ? Path.GetFileName(path)
            : "無題";
        var dirtyMark = _viewModel.Session.HasUnsavedChanges ? "*" : string.Empty;
        Title = $"PlaneDesign - {_viewModel.Project.Name} [{fileName}] (rev {_viewModel.Project.Revision}{dirtyMark})";
        ProjectNameTextBox.Text = _viewModel.Project.Name;
    }

    private void UndoCommand_CanExecute(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = _viewModel.CanUndo;

    private void UndoCommand_Executed(object sender, ExecutedRoutedEventArgs e) =>
        _viewModel.Undo();

    private void RedoCommand_CanExecute(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = _viewModel.CanRedo;

    private void RedoCommand_Executed(object sender, ExecutedRoutedEventArgs e) =>
        _viewModel.Redo();

    private void UndoButton_Click(object sender, RoutedEventArgs e) =>
        _viewModel.Undo();

    private void RedoButton_Click(object sender, RoutedEventArgs e) =>
        _viewModel.Redo();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && !IsInputControlFocused(includeComboAndSlider: true))
        {
            _viewModel.DeleteSelectedPart();
            e.Handled = true;
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.ActiveTool != CadToolMode.Select)
        {
            _viewModel.ActiveTool = CadToolMode.Select;
            _viewModel.SetConstraintHint(null);
            e.Handled = true;
        }
    }

    private static bool IsInputControlFocused(bool includeComboAndSlider)
    {
        for (var current = Keyboard.FocusedElement as DependencyObject;
             current is not null;
             current = current is Visual or Visual3D
                 ? VisualTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (current is TextBoxBase)
            {
                return true;
            }

            if (includeComboAndSlider && current is ComboBox or Slider)
            {
                return true;
            }
        }

        return false;
    }

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } && Enum.TryParse<CadToolMode>(tag, out var tool))
        {
            _viewModel.ActiveTool = tool;
        }

        SyncToolButtons();
    }

    private void CancelToSelectMenu_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.ActiveTool = CadToolMode.Select;
        _viewModel.SetConstraintHint(null);
    }

    private void FourSplitButton_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ResetFourSplit();

    private void MaximizeTopMenu_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleMaximize(MainWindowViewModel.ViewportTopXY);

    private void MaximizeSideMenu_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleMaximize(MainWindowViewModel.ViewportSideXZ);

    private void MaximizeFrontMenu_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleMaximize(MainWindowViewModel.ViewportFrontYZ);

    private void MaximizeSectionMenu_Click(object sender, RoutedEventArgs e) =>
        _viewModel.ToggleMaximize(MainWindowViewModel.ViewportSection);

    private void EvaluateSectionMenu_Click(object sender, RoutedEventArgs e) =>
        _viewModel.EvaluateCurrentSection();

    private void RecalculateAnalysis_Click(object sender, RoutedEventArgs e) =>
        _viewModel.RecalculateAnalysis();

    private void ValidateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.OpenEndpointCount > 0)
        {
            _viewModel.FocusNextOpenEndpoint();
            return;
        }

        MessageBox.Show(
            this,
            "閉ループ検証: 未接続の開いた端点は 0 件です。",
            "閉ループ検証",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    private void OpenEndpointsButton_Click(object sender, RoutedEventArgs e) =>
        _viewModel.FocusNextOpenEndpoint();

    private void RevisionSyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.Session.PendingConflict is { } pendingConflict)
        {
            HandleConflict(pendingConflict);
            return;
        }

        if (_viewModel.Session.PendingFileIssue is { } pendingIssue)
        {
            HandleFileIssue(pendingIssue);
        }
    }

    private void HelpGuideMenu_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            this,
            "PlaneDesign 操作ガイド:\n" +
            "・選択ツール: 各ビューで四角い制御点をビュー拘束付きでドラッグ編集\n" +
            "・直線 / 円弧 / ベジェ: クリックでカスタム輪郭を作図（端点/中点/グリッドスナップ対応）\n" +
            "・中ボタンドラッグ: パン / ホイール: カーソル位置中心ズーム\n" +
            "・Esc: 操作キャンセル / 選択ツールへ戻る | Delete: 選択パーツ削除\n" +
            "・ステータスバーの未接続警告をクリックすると該当端点へフォーカス移動します。",
            "PlaneDesign 操作ガイド",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    internal static string FormatPartKind(PartKind kind) => kind switch
    {
        PartKind.Fuselage => "胴体",
        PartKind.MainWing => "主翼",
        PartKind.HTail => "水平尾翼",
        PartKind.VTail => "垂直尾翼",
        PartKind.VTailAngled => "V字尾翼",
        PartKind.Canard => "カナード",
        PartKind.Custom => "カスタム",
        _ => kind.ToString()
    };
}

public sealed class PartKindDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is PartKind kind ? MainWindow.FormatPartKind(kind) : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class PositiveCountToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush WarningBrush = CreateFrozenBrush(Color.FromRgb(0xB8, 0x1D, 0x1D));
    private static readonly SolidColorBrush NormalBrush = CreateFrozenBrush(Color.FromRgb(0x00, 0x00, 0x00));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int count && count > 0 ? WarningBrush : NormalBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
