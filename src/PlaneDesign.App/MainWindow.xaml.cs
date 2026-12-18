using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Microsoft.Win32;
using PlaneDesign.App.Controls;
using PlaneDesign.App.Dialogs;
using PlaneDesign.App.ViewModels;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;
using PlaneDesign.Core.Sync;
using PlaneDesign.Core.Weight;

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
            var isTop = maxKey is MainWindowViewModel.ViewportTopXY or MainWindowViewModel.ViewportSideXZ;
            var isLeft = maxKey is MainWindowViewModel.ViewportTopXY or MainWindowViewModel.ViewportFrontYZ;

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
    }

    private void UpdateSelectedPartInfo()
    {
        var part = _viewModel.SelectedPart;
        if (part is null)
        {
            SelectedPartInfoText.Text = "パーツ未選択";
            UpdatePartDimensionEditor();
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"名称: {part.Name}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"種別: {FormatPartKind(part.Kind)} ({part.Role})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"対称: {(part.Symmetry ? "ON" : "OFF")} | 原点: ({part.Origin.X:F1}, {part.Origin.Y:F1}, {part.Origin.Z:F1}) mm");

        switch (part)
        {
            case FuselagePart fuselage:
                sb.AppendLine(CultureInfo.InvariantCulture, $"ステーション: {fuselage.Stations.Count} 個 | 中空区間: {fuselage.HollowZones.Count} 個");
                if (fuselage.Stations.Count > 0)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"X範囲: {fuselage.Stations[0].XMm:F1}–{fuselage.Stations[^1].XMm:F1} mm");
                }
                break;

            case WingPart wing:
                sb.AppendLine(CultureInfo.InvariantCulture, $"セクション: {wing.Sections.Count} 個 | 編集: {wing.SpanEditMode}");
                if (wing.Sections.Count >= 2)
                {
                    var root = wing.Sections[0];
                    var tip = wing.Sections[^1];
                    sb.AppendLine(CultureInfo.InvariantCulture, $"翼根弦: {root.ChordMm:F1} mm / 翼端弦: {tip.ChordMm:F1} mm / 上反角: {root.DihedralDeg:F1}°");
                }

                var assignedAirfoilId = wing.Sections.Select(static s => s.AirfoilId).FirstOrDefault(static id => id.HasValue);
                if (assignedAirfoilId.HasValue)
                {
                    var foilName = _viewModel.Project.Airfoils.FirstOrDefault(a => a.Id == assignedAirfoilId.Value)?.Name ?? "(不明)";
                    sb.AppendLine(CultureInfo.InvariantCulture, $"翼型: {foilName}");
                }
                else
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"断面: 平板 (板厚 {wing.EffectivePlateThicknessMm:0.##} mm)");
                }
                break;

            case CustomPart custom:
                var validation = custom.Segments.Count > 0
                    ? ClosedLoopValidator.Validate(custom.Segments)
                    : null;
                var loopStatus = validation is null
                    ? "セグメントなし"
                    : validation.IsClosed
                        ? "閉ループ OK"
                        : $"未接続 {validation.OpenEndpoints.Count} 箇所";
                sb.AppendLine(CultureInfo.InvariantCulture, $"平面: {custom.Plane} | セグメント: {custom.Segments.Count} 本 ({loopStatus})");
                break;
        }

        SelectedPartInfoText.Text = sb.ToString().TrimEnd();
        UpdatePartDimensionEditor();
    }

    private void UpdatePartDimensionEditor()
    {
        _isUpdatingDimensionEditor = true;
        try
        {
            var part = _viewModel.SelectedPart;
            if (part is not (FuselagePart or WingPart))
            {
                PartDimensionsGroupBox.Visibility = Visibility.Collapsed;
                FuselageDimensionPanel.Visibility = Visibility.Collapsed;
                WingDimensionPanel.Visibility = Visibility.Collapsed;
                _dimensionEditorPartId = null;
                return;
            }

            var partChanged = _dimensionEditorPartId != part.Id;
            _dimensionEditorPartId = part.Id;

            PartDimensionsGroupBox.Visibility = Visibility.Visible;
            PartOriginXTextBox.Text = FormatDimension(part.Origin.X);
            PartOriginYTextBox.Text = FormatDimension(part.Origin.Y);
            PartOriginZTextBox.Text = FormatDimension(part.Origin.Z);

            switch (part)
            {
                case FuselagePart fuselage:
                    FuselageDimensionPanel.Visibility = Visibility.Visible;
                    WingDimensionPanel.Visibility = Visibility.Collapsed;

                    if (partChanged)
                    {
                        _selectedFuselageStationIndex = 0;
                        _selectedFuselageHollowZoneIndex = 0;
                    }

                    var stationItems = fuselage.Stations
                        .Select((st, idx) => string.Create(CultureInfo.InvariantCulture, $"#{idx + 1} (X={st.XMm:0.##} mm)"))
                        .ToArray();
                    FuselageStationComboBox.ItemsSource = stationItems;

                    if (fuselage.Stations.Count > 0)
                    {
                        _selectedFuselageStationIndex = Math.Clamp(_selectedFuselageStationIndex, 0, fuselage.Stations.Count - 1);
                        FuselageStationComboBox.SelectedIndex = _selectedFuselageStationIndex;
                        PopulateFuselageStationFields(fuselage.Stations[_selectedFuselageStationIndex]);
                    }
                    else
                    {
                        FuselageStationComboBox.SelectedIndex = -1;
                    }

                    UpdateFuselageHollowZoneEditor(fuselage);
                    break;

                case WingPart wing:
                    FuselageDimensionPanel.Visibility = Visibility.Collapsed;
                    WingDimensionPanel.Visibility = Visibility.Visible;
                    WingSpanPositionLabel.Text = wing.Kind == PartKind.VTail ? "高さ:" : "スパン:";

                    var airfoilOptions = new List<WingAirfoilOption>(_viewModel.Project.Airfoils.Count + 1)
                    {
                        new(null, "なし (平板)")
                    };
                    foreach (var foil in _viewModel.Project.Airfoils)
                    {
                        airfoilOptions.Add(new WingAirfoilOption(foil.Id, foil.Name));
                    }

                    WingAirfoilComboBox.ItemsSource = airfoilOptions;
                    var currentAirfoilId = wing.Sections.Select(static s => s.AirfoilId).FirstOrDefault(static id => id.HasValue);
                    var selectedOption = airfoilOptions.FirstOrDefault(opt => opt.AirfoilId == currentAirfoilId) ?? airfoilOptions[0];
                    WingAirfoilComboBox.SelectedItem = selectedOption;
                    WingPlateThicknessComboBox.Text = FormatDimension(wing.EffectivePlateThicknessMm);
                    UpdateWingPlateThicknessControlState(selectedOption.AirfoilId is null);

                    if (partChanged)
                    {
                        _selectedWingSectionIndex = 0;
                    }

                    var axisLabel = wing.Kind == PartKind.VTail ? "Z" : "Y";
                    var sectionItems = wing.Sections
                        .Select((sec, idx) => string.Create(CultureInfo.InvariantCulture, $"#{idx + 1} ({axisLabel}={sec.SpanPositionMm:0.##} mm)"))
                        .ToArray();
                    WingSectionComboBox.ItemsSource = sectionItems;

                    if (wing.Sections.Count > 0)
                    {
                        _selectedWingSectionIndex = Math.Clamp(_selectedWingSectionIndex, 0, wing.Sections.Count - 1);
                        WingSectionComboBox.SelectedIndex = _selectedWingSectionIndex;
                        PopulateWingSectionFields(wing.Sections[_selectedWingSectionIndex]);
                    }
                    else
                    {
                        WingSectionComboBox.SelectedIndex = -1;
                    }
                    break;
            }
        }
        finally
        {
            _isUpdatingDimensionEditor = false;
        }
    }

    private void PopulateFuselageStationFields(FuselageStation station)
    {
        FuselageStationXTextBox.Text = FormatDimension(station.XMm);
        FuselageStationWidthTextBox.Text = FormatDimension(station.WidthMm);
        FuselageStationTopTextBox.Text = FormatDimension(station.TopHeightMm);
        FuselageStationBottomTextBox.Text = FormatDimension(station.BottomHeightMm);
        FuselageStationCornerRTextBox.Text = FormatDimension(station.CornerRadiusMm);

        var presetOption = EditableSectionPresets.FirstOrDefault(opt => opt.Kind == station.Preset);
        FuselageStationPresetComboBox.SelectedItem = presetOption;
    }

    private void PopulateWingSectionFields(WingSection section)
    {
        WingSectionSpanTextBox.Text = FormatDimension(section.SpanPositionMm);
        WingSectionChordTextBox.Text = FormatDimension(section.ChordMm);
        WingSectionXOffsetTextBox.Text = FormatDimension(section.XOffsetMm);
        WingSectionDihedralTextBox.Text = FormatDimension(section.DihedralDeg);
        WingSectionIncidenceTextBox.Text = FormatDimension(section.IncidenceDeg);
        WingSectionWashoutTextBox.Text = FormatDimension(section.WashoutDeg);
    }

    private static string FormatDimension(double value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value:0.##}");

    private static bool TryParseDimension(TextBox textBox, string fieldName, out double value, out string error)
    {
        var raw = textBox.Text.Trim();
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value))
        {
            error = string.Empty;
            return true;
        }

        error = $"「{fieldName}」に有効な数値を入力してください。";
        return false;
    }

    private void FuselageStationComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        var idx = FuselageStationComboBox.SelectedIndex;
        if (idx < 0 || idx >= fuselage.Stations.Count)
        {
            return;
        }

        _selectedFuselageStationIndex = idx;
        _isUpdatingDimensionEditor = true;
        try
        {
            PopulateFuselageStationFields(fuselage.Stations[idx]);
        }
        finally
        {
            _isUpdatingDimensionEditor = false;
        }
    }

    private void WingSectionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        var idx = WingSectionComboBox.SelectedIndex;
        if (idx < 0 || idx >= wing.Sections.Count)
        {
            return;
        }

        _selectedWingSectionIndex = idx;
        _isUpdatingDimensionEditor = true;
        try
        {
            PopulateWingSectionFields(wing.Sections[idx]);
        }
        finally
        {
            _isUpdatingDimensionEditor = false;
        }
    }

    private void DimensionTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyPartDimensions();
            e.Handled = true;
        }
    }

    private void ApplyPartDimensionsButton_Click(object sender, RoutedEventArgs e) =>
        ApplyPartDimensions();

    private void ApplyPartDimensions()
    {
        var part = _viewModel.SelectedPart;
        if (part is not (FuselagePart or WingPart))
        {
            return;
        }

        if (!TryParseDimension(PartOriginXTextBox, "原点X", out var originX, out var err) ||
            !TryParseDimension(PartOriginYTextBox, "原点Y", out var originY, out err) ||
            !TryParseDimension(PartOriginZTextBox, "原点Z", out var originZ, out err))
        {
            MessageBox.Show(this, err, "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var newOrigin = new PlaneDesign.Core.Models.Point3D(originX, originY, originZ);

        try
        {
            switch (part)
            {
                case FuselagePart fuselage:
                {
                    var idx = Math.Clamp(_selectedFuselageStationIndex, 0, Math.Max(0, fuselage.Stations.Count - 1));
                    if (fuselage.Stations.Count == 0)
                    {
                        return;
                    }

                    if (!TryParseDimension(FuselageStationXTextBox, "X(mm)", out var xMm, out err) ||
                        !TryParseDimension(FuselageStationWidthTextBox, "幅(mm)", out var widthMm, out err) ||
                        !TryParseDimension(FuselageStationTopTextBox, "上高", out var topMm, out err) ||
                        !TryParseDimension(FuselageStationBottomTextBox, "下高", out var bottomMm, out err) ||
                        !TryParseDimension(FuselageStationCornerRTextBox, "角R", out var cornerRMm, out err))
                    {
                        MessageBox.Show(this, err, "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var current = fuselage.Stations[idx];
                    var preset = FuselageStationPresetComboBox.SelectedItem is SectionPresetOption opt
                        ? opt.Kind
                        : current.Preset;
                    var updatedStation = current with
                    {
                        XMm = xMm,
                        Preset = preset,
                        WidthMm = widthMm,
                        TopHeightMm = topMm,
                        BottomHeightMm = bottomMm,
                        CornerRadiusMm = cornerRMm,
                        CustomContour = preset == SectionPresetKind.Custom ? current.CustomContour : null
                    };

                    _selectedFuselageStationIndex = _viewModel.UpdateFuselageOriginAndStation(
                        fuselage.Id,
                        newOrigin,
                        idx,
                        updatedStation);
                    UpdatePartDimensionEditor();
                    break;
                }

                case WingPart wing:
                {
                    var idx = Math.Clamp(_selectedWingSectionIndex, 0, Math.Max(0, wing.Sections.Count - 1));
                    if (wing.Sections.Count == 0)
                    {
                        return;
                    }

                    var spanLabel = wing.Kind == PartKind.VTail ? "高さ" : "スパン";
                    if (!TryParseDimension(WingSectionSpanTextBox, spanLabel, out var spanMm, out err) ||
                        !TryParseDimension(WingSectionChordTextBox, "翼弦長", out var chordMm, out err) ||
                        !TryParseDimension(WingSectionXOffsetTextBox, "X位置", out var xOffsetMm, out err) ||
                        !TryParseDimension(WingSectionDihedralTextBox, "上反角", out var dihedralDeg, out err) ||
                        !TryParseDimension(WingSectionIncidenceTextBox, "取付角", out var incidenceDeg, out err) ||
                        !TryParseDimension(WingSectionWashoutTextBox, "ねじり下げ", out var washoutDeg, out err))
                    {
                        MessageBox.Show(this, err, "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var current = wing.Sections[idx];
                    var selectedAirfoilId = WingAirfoilComboBox.SelectedItem is WingAirfoilOption airfoilOpt
                        ? airfoilOpt.AirfoilId
                        : current.AirfoilId;
                    double? plateThicknessToApply = null;
                    if (selectedAirfoilId is null)
                    {
                        var rawThickness = WingPlateThicknessComboBox.Text.Trim();
                        if (!double.TryParse(rawThickness, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedThickness) ||
                            !double.IsFinite(parsedThickness) ||
                            parsedThickness <= 0.0)
                        {
                            MessageBox.Show(this, "「板厚(mm)」に 0 より大きい数値を入力してください。", "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }
                        plateThicknessToApply = parsedThickness;
                    }

                    var updatedSection = current with
                    {
                        SpanPositionMm = spanMm,
                        ChordMm = chordMm,
                        XOffsetMm = xOffsetMm,
                        DihedralDeg = dihedralDeg,
                        IncidenceDeg = incidenceDeg,
                        WashoutDeg = washoutDeg
                    };

                    _selectedWingSectionIndex = _viewModel.UpdateWingOriginAndSection(
                        wing.Id,
                        newOrigin,
                        idx,
                        updatedSection);

                    if (selectedAirfoilId is null &&
                        plateThicknessToApply.HasValue &&
                        Math.Abs(wing.EffectivePlateThicknessMm - plateThicknessToApply.Value) > 1e-6)
                    {
                        _viewModel.SetWingAirfoilAndPlateThickness(wing.Id, null, plateThicknessToApply.Value);
                    }

                    UpdatePartDimensionEditor();
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"寸法の適用に失敗しました:\n{ex.Message}", "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddFuselageStationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        try
        {
            _selectedFuselageStationIndex = _viewModel.AddFuselageStation(fuselage.Id, _selectedFuselageStationIndex);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"ステーションの追加に失敗しました:\n{ex.Message}", "寸法編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RemoveFuselageStationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        try
        {
            _viewModel.RemoveFuselageStation(fuselage.Id, _selectedFuselageStationIndex);
            _selectedFuselageStationIndex = Math.Max(0, _selectedFuselageStationIndex - 1);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"ステーションの削除に失敗しました:\n{ex.Message}", "寸法編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateFuselageHollowZoneEditor(FuselagePart fuselage)
    {
        var zoneItems = fuselage.HollowZones
            .Select((z, idx) => string.Create(CultureInfo.InvariantCulture, $"#{idx + 1} (X={z.XStartMm:0.##}–{z.XEndMm:0.##} mm)"))
            .ToArray();

        if (zoneItems.Length == 0)
        {
            FuselageHollowZoneComboBox.ItemsSource = new[] { "(中抜きなし)" };
            FuselageHollowZoneComboBox.SelectedIndex = 0;
            FuselageHollowZoneComboBox.IsEnabled = false;
            RemoveHollowZoneButton.IsEnabled = false;
            FuselageHollowZoneEditPanel.Visibility = Visibility.Collapsed;
            return;
        }

        FuselageHollowZoneComboBox.ItemsSource = zoneItems;
        FuselageHollowZoneComboBox.IsEnabled = true;
        RemoveHollowZoneButton.IsEnabled = true;
        FuselageHollowZoneEditPanel.Visibility = Visibility.Visible;

        _selectedFuselageHollowZoneIndex = Math.Clamp(_selectedFuselageHollowZoneIndex, 0, fuselage.HollowZones.Count - 1);
        FuselageHollowZoneComboBox.SelectedIndex = _selectedFuselageHollowZoneIndex;
        PopulateHollowZoneFields(fuselage.HollowZones[_selectedFuselageHollowZoneIndex]);
    }

    private void PopulateHollowZoneFields(HollowZone zone)
    {
        HollowStartXTextBox.Text = FormatDimension(zone.XStartMm);
        HollowEndXTextBox.Text = FormatDimension(zone.XEndMm);
        HollowWallThicknessTextBox.Text = FormatDimension(zone.WallThicknessMm);
        HollowMinInnerRadiusTextBox.Text = FormatDimension(zone.MinInnerRadiusMm);
        HollowFrontBulkheadCheckBox.IsChecked = zone.HasFrontBulkhead;
        HollowRearBulkheadCheckBox.IsChecked = zone.HasRearBulkhead;
    }

    private void FuselageHollowZoneComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        var idx = FuselageHollowZoneComboBox.SelectedIndex;
        if (idx < 0 || idx >= fuselage.HollowZones.Count)
        {
            return;
        }

        _selectedFuselageHollowZoneIndex = idx;
        _isUpdatingDimensionEditor = true;
        try
        {
            PopulateHollowZoneFields(fuselage.HollowZones[idx]);
        }
        finally
        {
            _isUpdatingDimensionEditor = false;
        }
    }

    private void AddHollowZoneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        try
        {
            _selectedFuselageHollowZoneIndex = _viewModel.AddFuselageHollowZone(fuselage.Id);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"中抜き区間の追加に失敗しました:\n{ex.Message}", "中抜き編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RemoveHollowZoneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage || fuselage.HollowZones.Count == 0)
        {
            return;
        }

        try
        {
            _viewModel.RemoveFuselageHollowZone(fuselage.Id, _selectedFuselageHollowZoneIndex);
            _selectedFuselageHollowZoneIndex = Math.Max(0, _selectedFuselageHollowZoneIndex - 1);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"中抜き区間の削除に失敗しました:\n{ex.Message}", "中抜き編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void HollowDimensionTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyFuselageHollowZone();
            e.Handled = true;
        }
    }

    private void HollowBulkheadCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_isUpdatingDimensionEditor)
        {
            ApplyFuselageHollowZone();
        }
    }

    private void ApplyHollowZoneButton_Click(object sender, RoutedEventArgs e) =>
        ApplyFuselageHollowZone();

    private void ApplyFuselageHollowZone()
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage || fuselage.HollowZones.Count == 0)
        {
            return;
        }

        if (!TryParseDimension(HollowStartXTextBox, "開始X", out var startX, out var err) ||
            !TryParseDimension(HollowEndXTextBox, "終了X", out var endX, out err) ||
            !TryParseDimension(HollowWallThicknessTextBox, "肉厚", out var wallThickness, out err) ||
            !TryParseDimension(HollowMinInnerRadiusTextBox, "内壁R", out var minInnerRadius, out err))
        {
            MessageBox.Show(this, err, "中抜き入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var idx = Math.Clamp(_selectedFuselageHollowZoneIndex, 0, fuselage.HollowZones.Count - 1);
        var current = fuselage.HollowZones[idx];
        var updatedZone = current with
        {
            XStartMm = startX,
            XEndMm = endX,
            WallThicknessMm = wallThickness,
            MinInnerRadiusMm = minInnerRadius,
            HasFrontBulkhead = HollowFrontBulkheadCheckBox.IsChecked == true,
            HasRearBulkhead = HollowRearBulkheadCheckBox.IsChecked == true
        };

        try
        {
            _selectedFuselageHollowZoneIndex = _viewModel.UpdateFuselageHollowZone(fuselage.Id, idx, updatedZone);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"中抜き区間の適用に失敗しました:\n{ex.Message}", "中抜き入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddWingSectionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        try
        {
            _selectedWingSectionIndex = _viewModel.AddWingSection(wing.Id, _selectedWingSectionIndex);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"セクションの追加に失敗しました:\n{ex.Message}", "寸法編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RemoveWingSectionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        try
        {
            _viewModel.RemoveWingSection(wing.Id, _selectedWingSectionIndex);
            _selectedWingSectionIndex = Math.Max(0, _selectedWingSectionIndex - 1);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"セクションの削除に失敗しました:\n{ex.Message}", "寸法編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateAnalysisDetails()
    {
        AeroDetailsTextBox.Text = BuildAeroDetailsText(_viewModel.AeroSummary, _viewModel.AeroSummaryText);
        WeightDetailsTextBox.Text = BuildWeightDetailsText(_viewModel.WeightSummary, _viewModel.WeightSummaryText);
    }

    private static string BuildAeroDetailsText(ProjectAeroSummary? aero, string summaryText)
    {
        if (aero is null)
        {
            return string.IsNullOrWhiteSpace(summaryText)
                ? "空力計算を実行できません（主翼など必要パーツを確認してください）。"
                : $"{summaryText}\n\n空力計算を実行できません（主翼など必要パーツを確認してください）。";
        }

        var sb = new StringBuilder();
        var ex = aero.Exact;
        var cm = aero.Compat;

        sb.AppendLine("[概要]");
        sb.AppendLine($"  {summaryText}");
        sb.AppendLine();
        sb.AppendLine("[厳密 MAC / 全翼面積]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  全翼面積 S       : {ex.TotalWingAreaM2:F4} m² (露呈 {ex.ExposedWingAreaM2:F4} m²)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  翼幅 b           : {ex.TotalWingSpanM:F3} m");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  厳密 MAC         : {ex.ExactMacM * 1000.0:F1} mm (Y={ex.MacSpanPositionM * 1000.0:F1} mm)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  アスペクト比 AR  : {ex.AspectRatioExact:F2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  翼面荷重         : {ex.WingLoadingKgM2:F2} kg/m² ({ex.WingLoadingGDm2:F2} g/dm²)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  巡航機速 V       : {ex.CruiseSpeedMs:F2} m/s | 代表 Re: {ex.RepresentativeRe:F0}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  水平尾翼 Sh/Ch   : {ex.HTailAreaM2:F4} m² / Ch={ex.HTailVolumeCoeffCh:F3}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  垂直尾翼 Sv/Cv   : {ex.VTailAreaM2:F4} m² / Cv={ex.VTailVolumeCoeffCv:F3}");

        sb.AppendLine();
        sb.AppendLine("[空力計算.xlsx 互換値]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  露呈主翼面積     : {cm.ExposedWingAreaM2:F4} m² | 平均翼弦: {cm.MeanChordCompatM * 1000.0:F1} mm");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Re (根/央/端)    : {cm.RootRe:F0} / {cm.MidRe:F0} / {cm.TipRe:F0}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Re (胴体)        : {cm.FuselageRe:F0} | Ch={cm.HTailVolumeCoeffCh:F3}, Cv={cm.VTailVolumeCoeffCv:F3}");

        if (aero.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[警告]");
            foreach (var warning in aero.Warnings)
            {
                sb.AppendLine($"  ! {warning}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildWeightDetailsText(WeightAndInertiaResult? weight, string summaryText)
    {
        if (weight is null)
        {
            return string.IsNullOrWhiteSpace(summaryText)
                ? "重量・重心計算結果がありません。"
                : $"{summaryText}\n\n重量・重心計算結果がありません。";
        }

        var sb = new StringBuilder();
        sb.AppendLine("[概要]");
        sb.AppendLine($"  {summaryText}");
        sb.AppendLine();
        sb.AppendLine("[4要素内訳]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  主尾翼発泡材 : {weight.WingFoamMassGrams:F1} g");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  胴体発泡材   : {weight.FuselageFoamMassGrams:F1} g");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  メカ類       : {weight.ElectronicsMassGrams:F1} g");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  追加部品等   : {weight.CustomItemsMassGrams:F1} g");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  総重量       : {weight.TotalMassGrams:F1} g (最小 {weight.MinTotalMassGrams:F1} g – 最大 {weight.MaxTotalMassGrams:F1} g)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  全機 CG (mm) : ({weight.CenterOfGravityMm.X:F1}, {weight.CenterOfGravityMm.Y:F1}, {weight.CenterOfGravityMm.Z:F1})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  SI 慣性(kg·m²): Ixx={weight.Si.IxxKgM2:E3}, Iyy={weight.Si.IyyKgM2:E3}, Izz={weight.Si.IzzKgM2:E3}");

        if (weight.Rows.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[部品詳細]");
            foreach (var row in weight.Rows)
            {
                var volText = row.VolumeCm3.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $" ({row.VolumeCm3.Value:F1} cm³)")
                    : string.Empty;
                sb.AppendLine(CultureInfo.InvariantCulture, $"  - {row.Name} [{row.Category}] x{row.Quantity}: {row.SubtotalGrams:F1} g{volText}");
            }
        }

        if (weight.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[警告]");
            foreach (var warning in weight.Warnings)
            {
                sb.AppendLine($"  ! {warning}");
            }
        }

        return sb.ToString().TrimEnd();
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

    private void AddPartWithDefaultName(PartKind kind)
    {
        var baseLabel = FormatPartKind(kind);
        var count = _viewModel.Project.Parts.Count(p => p.Kind == kind);
        var name = count == 0 ? baseLabel : $"{baseLabel} {count + 1}";

        try
        {
            _viewModel.AddPart(kind, name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"パーツの追加に失敗しました:\n{ex.Message}",
                "パーツ追加エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void AddFuselageMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.Fuselage);
    private void AddMainWingMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.MainWing);
    private void AddHTailMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.HTail);
    private void AddVTailMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.VTail);
    private void AddVTailAngledMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.VTailAngled);
    private void AddCanardMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.Canard);
    private void AddCustomMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.Custom);

    private void DeleteSelectedPart_Click(object sender, RoutedEventArgs e) =>
        _viewModel.DeleteSelectedPart();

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

    private void UpdateWingPlateThicknessControlState(bool isFlatPlate)
    {
        WingPlateThicknessLabel.IsEnabled = isFlatPlate;
        WingPlateThicknessComboBox.IsEnabled = isFlatPlate;
    }

    private void WingAirfoilComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        if (WingAirfoilComboBox.SelectedItem is not WingAirfoilOption option)
        {
            return;
        }

        UpdateWingPlateThicknessControlState(option.AirfoilId is null);

        double? plateThickness = null;
        if (option.AirfoilId is null &&
            double.TryParse(WingPlateThicknessComboBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed) &&
            parsed > 0.0)
        {
            plateThickness = parsed;
        }

        try
        {
            _viewModel.SetWingAirfoilAndPlateThickness(wing.Id, option.AirfoilId, plateThickness);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"翼型設定の適用に失敗しました:\n{ex.Message}", "翼型設定エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void WingPlateThicknessComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        if (WingAirfoilComboBox.SelectedItem is WingAirfoilOption { AirfoilId: not null })
        {
            return;
        }

        if (WingPlateThicknessComboBox.SelectedItem is not string raw ||
            !double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var thicknessMm) ||
            !double.IsFinite(thicknessMm) ||
            thicknessMm <= 0.0)
        {
            return;
        }

        try
        {
            _viewModel.SetWingAirfoilAndPlateThickness(wing.Id, null, thicknessMm);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"板厚の適用に失敗しました:\n{ex.Message}", "板厚設定エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportAirfoilButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "翼型ファイルを開く (XGAG / Selig / Lednicer / CSV)",
            Filter = "翼型ファイル (*.dat;*.csv;*.txt)|*.dat;*.csv;*.txt|すべてのファイル (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var result = _viewModel.ImportAndAssignAirfoil(dialog.FileName);
            if (result.Warnings.Count > 0)
            {
                var warningsText = string.Join("\n・", result.Warnings);
                MessageBox.Show(
                    this,
                    $"翼型「{result.Airfoil.Name}」を読み込みました（注意点あり）:\n・{warningsText}",
                    "翼型読み込み完了",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"翼型ファイルの読み込みに失敗しました:\n{ex.Message}",
                "翼型読み込みエラー",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void GenerateNaca4Button_Click(object sender, RoutedEventArgs e)
    {
        var code = NacaCodeTextBox.Text.Trim();
        try
        {
            _viewModel.GenerateAndAssignNaca4(code);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"NACA 4桁翼型の生成に失敗しました:\n{ex.Message}",
                "NACA 生成エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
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
            var repo = new ProjectRepository();
            IReadOnlyList<HistoryEntryMetadata> entries;
            var mainFileHealthy = true;

            try
            {
                entries = repo.ListHistory(filePath);
            }
            catch (Exception ex) when (ex is ProjectCorruptedException
                                       or FileNotFoundException
                                       or DirectoryNotFoundException
                                       or UnsupportedSchemaVersionException)
            {
                mainFileHealthy = false;
                entries = repo.ListHistoryByProjectId(filePath, _viewModel.Project.ProjectId).Entries;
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
        var dialog = new ExportDialog(_viewModel.Project, _viewModel.Session.CurrentFilePath)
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

    private void ExitMenu_Click(object sender, RoutedEventArgs e) =>
        Close();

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
