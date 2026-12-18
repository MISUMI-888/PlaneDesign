using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using PlaneDesign.App.ViewModels;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace PlaneDesign.App.Controls;

public enum CadViewportMode
{
    TopXY,
    SideXZ,
    FrontYZ,
    Section
}

/// <summary>
/// TopXY / SideXZ / FrontYZ の 3 ビュー間で最小フィット縮尺と軸連動パン・ズームを共有するための同期コンテキスト。
/// </summary>
public sealed class CadViewportSyncContext
{
    private const double MinZoomFactor = 0.25;
    private const double MaxZoomFactor = 64.0;

    private readonly List<WeakReference<CadViewportControl>> _viewports = [];
    private bool _isSyncEnabled = true;

    public bool IsSyncEnabled
    {
        get => _isSyncEnabled;
        set
        {
            if (_isSyncEnabled == value)
            {
                return;
            }

            _isSyncEnabled = value;
            SyncStateChanged?.Invoke(this, EventArgs.Empty);
            NotifyRedraw(exclude: null);
        }
    }

    public double ZoomFactor { get; private set; } = 1.0;

    public double PanOffsetXMm { get; private set; }

    public double PanOffsetYMm { get; private set; }

    public double PanOffsetZMm { get; private set; }

    public event EventHandler? SyncStateChanged;

    internal void Register(CadViewportControl viewport)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        PruneDeadReferences();

        foreach (var weak in _viewports)
        {
            if (weak.TryGetTarget(out var existing) && ReferenceEquals(existing, viewport))
            {
                return;
            }
        }

        _viewports.Add(new WeakReference<CadViewportControl>(viewport));
    }

    internal void Unregister(CadViewportControl viewport)
    {
        for (var i = _viewports.Count - 1; i >= 0; i--)
        {
            if (!_viewports[i].TryGetTarget(out var existing) || ReferenceEquals(existing, viewport))
            {
                _viewports.RemoveAt(i);
            }
        }
    }

    internal double GetCommonMinFitScale(CadViewportControl requester, double requesterLocalFitScale)
    {
        PruneDeadReferences();
        var minScale = requesterLocalFitScale;

        foreach (var weak in _viewports)
        {
            if (!weak.TryGetTarget(out var viewport) || ReferenceEquals(viewport, requester))
            {
                continue;
            }

            if (!viewport.IsParticipatingInThreeViewSync)
            {
                continue;
            }

            if (viewport.TryComputeLocalFitScale(out var otherScale) && otherScale > 0.0 && otherScale < minScale)
            {
                minScale = otherScale;
            }
        }

        return minScale;
    }

    public (double PanU, double PanV) GetPanForPlane(ViewPlane plane) => plane switch
    {
        ViewPlane.TopXY => (PanOffsetXMm, PanOffsetYMm),
        ViewPlane.SideXZ => (PanOffsetXMm, PanOffsetZMm),
        ViewPlane.FrontYZ => (PanOffsetYMm, PanOffsetZMm),
        _ => (0.0, 0.0)
    };

    public void SetZoomAndPanForPlane(
        ViewPlane plane,
        double zoomFactor,
        double panU,
        double panV,
        CadViewportControl? source = null)
    {
        var clampedZoom = Math.Clamp(zoomFactor, MinZoomFactor, MaxZoomFactor);
        ZoomFactor = clampedZoom;

        switch (plane)
        {
            case ViewPlane.TopXY:
                PanOffsetXMm = panU;
                PanOffsetYMm = panV;
                break;
            case ViewPlane.SideXZ:
                PanOffsetXMm = panU;
                PanOffsetZMm = panV;
                break;
            case ViewPlane.FrontYZ:
                PanOffsetYMm = panU;
                PanOffsetZMm = panV;
                break;
        }

        SyncStateChanged?.Invoke(this, EventArgs.Empty);
        NotifyRedraw(exclude: source);
    }

    public void ResetView(CadViewportControl? source = null)
    {
        ZoomFactor = 1.0;
        PanOffsetXMm = 0.0;
        PanOffsetYMm = 0.0;
        PanOffsetZMm = 0.0;
        SyncStateChanged?.Invoke(this, EventArgs.Empty);
        NotifyRedraw(exclude: source);
    }

    internal void NotifyRedraw(CadViewportControl? exclude)
    {
        PruneDeadReferences();
        foreach (var weak in _viewports)
        {
            if (weak.TryGetTarget(out var viewport) &&
                !ReferenceEquals(viewport, exclude) &&
                viewport.Mode != CadViewportMode.Section)
            {
                viewport.Redraw();
            }
        }
    }

    private void PruneDeadReferences()
    {
        for (var i = _viewports.Count - 1; i >= 0; i--)
        {
            if (!_viewports[i].TryGetTarget(out _))
            {
                _viewports.RemoveAt(i);
            }
        }
    }
}

public partial class CadViewportControl : UserControl
{
    public static readonly DependencyProperty ViewportKeyProperty =
        DependencyProperty.Register(
            nameof(ViewportKey),
            typeof(string),
            typeof(CadViewportControl),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(
            nameof(Title),
            typeof(string),
            typeof(CadViewportControl),
            new PropertyMetadata("Viewport", OnTitleChanged));

    public static readonly DependencyProperty ModeProperty =
        DependencyProperty.Register(
            nameof(Mode),
            typeof(CadViewportMode),
            typeof(CadViewportControl),
            new PropertyMetadata(CadViewportMode.TopXY, OnModeChanged));

    public static readonly DependencyProperty IsMaximizedProperty =
        DependencyProperty.Register(
            nameof(IsMaximized),
            typeof(bool),
            typeof(CadViewportControl),
            new PropertyMetadata(false, OnIsMaximizedChanged));

    public static readonly DependencyProperty IsActiveViewportProperty =
        DependencyProperty.Register(
            nameof(IsActiveViewport),
            typeof(bool),
            typeof(CadViewportControl),
            new PropertyMetadata(false, OnIsActiveViewportChanged));

    public static readonly DependencyProperty ViewModelProperty =
        DependencyProperty.Register(
            nameof(ViewModel),
            typeof(MainWindowViewModel),
            typeof(CadViewportControl),
            new PropertyMetadata(null, OnViewModelChanged));

    public static readonly DependencyProperty SyncContextProperty =
        DependencyProperty.Register(
            nameof(SyncContext),
            typeof(CadViewportSyncContext),
            typeof(CadViewportControl),
            new PropertyMetadata(null, OnSyncContextChanged));

    public static readonly DependencyProperty IsViewSyncEnabledProperty =
        DependencyProperty.Register(
            nameof(IsViewSyncEnabled),
            typeof(bool),
            typeof(CadViewportControl),
            new PropertyMetadata(true, OnIsViewSyncEnabledChanged));

    public static readonly DependencyProperty ShowSurfaceFillProperty =
        DependencyProperty.Register(
            nameof(ShowSurfaceFill),
            typeof(bool),
            typeof(CadViewportControl),
            new PropertyMetadata(false, OnShowSurfaceFillChanged));

    private const float HandleHitRadiusDip = 10f;
    private const float SegmentHitRadiusDip = 4f;
    private const float GripHalfSizeDip = 3f; // 6px x 6px square grip
    private const float ViewportMarginDip = 28f;
    private const double MinZoomFactor = 0.25;
    private const double MaxZoomFactor = 64.0;

    // Win16 strict semantic colors
    private static readonly SKColor ColorFuselageOutline = new(0x00, 0x00, 0x00); // #000000
    private static readonly SKColor ColorWingOutline = new(0x00, 0x00, 0x80); // #000080
    private static readonly SKColor ColorCustomPart = new(0x00, 0x80, 0x00); // #008000
    private static readonly SKColor ColorAuxiliary = new(0x80, 0x80, 0x80); // #808080
    private static readonly SKColor ColorAuxiliaryLight = new(0xA0, 0xA0, 0xA0); // #A0A0A0
    private static readonly SKColor ColorFrontStation = new(0xC0, 0xC0, 0xC0); // #C0C0C0
    private static readonly SKColor ColorHollowHidden = new(0x80, 0x00, 0x80); // #800080
    private static readonly SKColor ColorSectionLine = new(0x80, 0x80, 0x00); // #808000
    private static readonly SKColor ColorSelectionPreview = new(0x00, 0x00, 0xFF); // #0000FF
    private static readonly SKColor ColorWarning = new(0xFF, 0x00, 0x00); // #FF0000
    private static readonly SKColor ColorHoverHighlight = new(0xFF, 0xFF, 0xE1); // #FFFFE1
    private static readonly SKColor ColorSnapIndicator = new(0x00, 0x80, 0x80); // #008080
    private static readonly SKColor ColorGridMinor = new(0xE0, 0xE0, 0xE0); // #E0E0E0
    private static readonly SKColor ColorGridMajor = new(0xC0, 0xC0, 0xC0); // #C0C0C0
    private static readonly SKColor ColorAxis = new(0x80, 0x80, 0x80); // #808080

    // Cached native SkiaSharp resources (zero per-frame allocations / native leaks)
    private static readonly SKPathEffect StationDashEffect = SKPathEffect.CreateDash([3f, 3f], 0f);
    private static readonly SKPathEffect HollowDashEffect = SKPathEffect.CreateDash([5f, 3f], 0f);
    private static readonly SKPathEffect MirrorWingDashEffect = SKPathEffect.CreateDash([4f, 3f], 0f);
    private static readonly SKPathEffect SparDashEffect = SKPathEffect.CreateDash([6f, 3f], 0f);
    private static readonly SKPathEffect SectionDashDotEffect = SKPathEffect.CreateDash([10f, 3f, 2f, 3f], 0f);
    private static readonly SKPathEffect CenterlineDashDotEffect = SKPathEffect.CreateDash([12f, 3f, 2f, 3f], 0f);
    private static readonly SKPathEffect RubberBandDashEffect = SKPathEffect.CreateDash([5f, 3f], 0f);
    private static readonly SKPathEffect AuxiliaryDashEffect = SKPathEffect.CreateDash([4f, 4f], 0f);
    private static readonly SKPathEffect SectionHatchEffect = CreateSectionHatchEffect();
    private static readonly SKTypeface UiTypeface = SKTypeface.FromFamilyName("MS UI Gothic");
    private static readonly SKFont UiFont12 = new(UiTypeface, 12f) { Edging = SKFontEdging.Alias };

    private static readonly ConditionalWeakTable<MainWindowViewModel, CadViewportSyncContext> DefaultSyncContextsByVm = new();
    private static readonly ConditionalWeakTable<Window, CadViewportSyncContext> DefaultSyncContextsByWindow = new();

    private MainWindowViewModel? _subscribedViewModel;
    private CadViewportSyncContext? _registeredSyncContext;

    private string? _draggingPointId;
    private bool _isDragThresholdExceeded;
    private Point _dragStartMouseDip;
    private Point2D _dragGrabOffsetModel;
    private Point2D _dragOriginModelPos;

    private string? _hoveredPointId;
    private Guid? _hoveredCustomPartId;

    private bool _isPanning;
    private MouseButton _panButton;
    private bool _isReleasingCaptureIntentionally;
    private bool _suppressNextContextMenu;
    private Point _lastPanMouseDip;

    private double _zoomFactor = 1.0;
    private double _panOffsetU;
    private double _panOffsetV;

    private readonly List<Point2D> _drawPoints = [];
    private Point2D? _drawPreviewPoint;
    private SnapResult? _currentSnapResult;
    private string _directDimensionInput = string.Empty;

    private MenuItem? _syncToggleMenuItem;
    private MenuItem? _fillToggleMenuItem;

    public CadViewportControl()
    {
        InitializeComponent();
        InitializeCanvasContextMenu();
        UpdateTitleBarAppearance();
        UpdateMaximizeButtonAppearance();
        UpdateHeaderTitle();
        Loaded += OnControlLoaded;
        Unloaded += OnControlUnloaded;
        SkCanvas.SizeChanged += OnCanvasSizeChanged;
    }

    public event EventHandler? MaximizeRequested;

    public string ViewportKey
    {
        get => (string)GetValue(ViewportKeyProperty);
        set => SetValue(ViewportKeyProperty, value);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public CadViewportMode Mode
    {
        get => (CadViewportMode)GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    public bool IsMaximized
    {
        get => (bool)GetValue(IsMaximizedProperty);
        set => SetValue(IsMaximizedProperty, value);
    }

    public bool IsActiveViewport
    {
        get => (bool)GetValue(IsActiveViewportProperty);
        set => SetValue(IsActiveViewportProperty, value);
    }

    public MainWindowViewModel? ViewModel
    {
        get => (MainWindowViewModel?)GetValue(ViewModelProperty);
        set => SetValue(ViewModelProperty, value);
    }

    public CadViewportSyncContext? SyncContext
    {
        get => (CadViewportSyncContext?)GetValue(SyncContextProperty);
        set => SetValue(SyncContextProperty, value);
    }

    public bool IsViewSyncEnabled
    {
        get => (bool)GetValue(IsViewSyncEnabledProperty);
        set => SetValue(IsViewSyncEnabledProperty, value);
    }

    public bool ShowSurfaceFill
    {
        get => (bool)GetValue(ShowSurfaceFillProperty);
        set => SetValue(ShowSurfaceFillProperty, value);
    }

    internal bool IsParticipatingInThreeViewSync =>
        Mode != CadViewportMode.Section &&
        IsViewSyncEnabled &&
        Visibility == Visibility.Visible &&
        SkCanvas.ActualWidth > 1 &&
        SkCanvas.ActualHeight > 1;

    public void Redraw()
    {
        if (Visibility != Visibility.Visible)
        {
            return;
        }

        SkCanvas.InvalidateVisual();
    }

    public void FocusOnPoint(Point2D modelPoint)
    {
        NumericGuards.EnsureFinite(modelPoint, nameof(modelPoint));

        var (minU, maxU, minV, maxV) = ComputeBaseBounds();
        var baseCenterU = (minU + maxU) * 0.5;
        var baseCenterV = (minV + maxV) * 0.5;
        var panU = modelPoint.X - baseCenterU;
        var panV = modelPoint.Y - baseCenterV;

        if (TryGetActiveSync(out var sync, out var viewPlane))
        {
            sync.SetZoomAndPanForPlane(viewPlane, sync.ZoomFactor, panU, panV, source: this);
        }
        else
        {
            _panOffsetU = panU;
            _panOffsetV = panV;
        }

        Redraw();
    }

    public void ResetView()
    {
        if (TryGetActiveSync(out var sync, out _))
        {
            sync.ResetView(source: this);
        }
        else
        {
            _zoomFactor = 1.0;
            _panOffsetU = 0.0;
            _panOffsetV = 0.0;
        }

        Redraw();
    }

    private static SKPathEffect CreateSectionHatchEffect()
    {
        var scale = SKMatrix.CreateScale(4f, 4f);
        var rotate = SKMatrix.CreateRotationDegrees(-45f);
        var matrix = SKMatrix.Concat(rotate, scale);
        return SKPathEffect.Create2DLine(1f, matrix);
    }

    private void InitializeCanvasContextMenu()
    {
        var resetItem = new MenuItem { Header = "全体表示 (_Home)" };
        resetItem.Click += (_, _) => ResetView();

        _syncToggleMenuItem = new MenuItem
        {
            Header = "3ビュー連動ズーム/パン",
            IsCheckable = true,
            IsChecked = true
        };
        _syncToggleMenuItem.Click += (_, _) =>
        {
            var sync = GetEffectiveSyncContext();
            if (sync is not null && _syncToggleMenuItem is not null)
            {
                sync.IsSyncEnabled = _syncToggleMenuItem.IsChecked;
                IsViewSyncEnabled = _syncToggleMenuItem.IsChecked;
            }
        };

        _fillToggleMenuItem = new MenuItem
        {
            Header = "サーフェス塗りつぶし表示",
            IsCheckable = true,
            IsChecked = ShowSurfaceFill
        };
        _fillToggleMenuItem.Click += (_, _) =>
        {
            if (_fillToggleMenuItem is not null)
            {
                ShowSurfaceFill = _fillToggleMenuItem.IsChecked;
            }
        };

        var menu = new ContextMenu();
        menu.Items.Add(resetItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(_syncToggleMenuItem);
        menu.Items.Add(_fillToggleMenuItem);

        SkCanvas.ContextMenu = menu;
        SkCanvas.ContextMenuOpening += SkCanvas_ContextMenuOpening;
    }

    private void SkCanvas_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_suppressNextContextMenu || _drawPoints.Count > 0 || _draggingPointId is not null || _isPanning)
        {
            _suppressNextContextMenu = false;
            e.Handled = true;
            return;
        }

        if (_syncToggleMenuItem is not null)
        {
            var isOrtho = Mode != CadViewportMode.Section;
            _syncToggleMenuItem.IsEnabled = isOrtho;
            var sync = GetEffectiveSyncContext();
            _syncToggleMenuItem.IsChecked = isOrtho && IsViewSyncEnabled && (sync?.IsSyncEnabled ?? false);
        }

        if (_fillToggleMenuItem is not null)
        {
            _fillToggleMenuItem.IsEnabled = Mode != CadViewportMode.Section;
            _fillToggleMenuItem.IsChecked = ShowSurfaceFill;
        }
    }

    private CadViewportSyncContext? GetEffectiveSyncContext()
    {
        if (SyncContext is not null)
        {
            return SyncContext;
        }

        if (ViewModel is not null)
        {
            return DefaultSyncContextsByVm.GetValue(ViewModel, static _ => new CadViewportSyncContext());
        }

        if (Window.GetWindow(this) is { } ownerWindow)
        {
            return DefaultSyncContextsByWindow.GetValue(ownerWindow, static _ => new CadViewportSyncContext());
        }

        return null;
    }

    private bool TryGetActiveSync(out CadViewportSyncContext sync, out ViewPlane viewPlane)
    {
        if (Mode != CadViewportMode.Section &&
            IsViewSyncEnabled &&
            TryGetViewPlane() is { } plane &&
            GetEffectiveSyncContext() is { IsSyncEnabled: true } effectiveSync)
        {
            sync = effectiveSync;
            viewPlane = plane;
            return true;
        }

        sync = null!;
        viewPlane = default;
        return false;
    }

    private void UpdateSyncContextRegistration()
    {
        var target = Mode == CadViewportMode.Section || !IsLoaded
            ? null
            : GetEffectiveSyncContext();

        if (ReferenceEquals(_registeredSyncContext, target))
        {
            return;
        }

        if (_registeredSyncContext is not null)
        {
            _registeredSyncContext.SyncStateChanged -= OnSyncContextStateChanged;
            _registeredSyncContext.Unregister(this);
            _registeredSyncContext = null;
        }

        if (target is not null)
        {
            target.Register(this);
            target.SyncStateChanged += OnSyncContextStateChanged;
            _registeredSyncContext = target;
        }
    }

    private void OnSyncContextStateChanged(object? sender, EventArgs e)
    {
        Redraw();
    }

    private void OnControlLoaded(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not null)
        {
            SubscribeViewModel(ViewModel);
            SyncActiveStateFromViewModel(ViewModel);
        }

        UpdateSyncContextRegistration();
        UpdateHeaderTitle();
        Redraw();
    }

    private void OnControlUnloaded(object sender, RoutedEventArgs e)
    {
        CancelAllInteractions(notifyRedraw: false);
        UnsubscribeViewModel();
        UpdateSyncContextRegistration();
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (IsParticipatingInThreeViewSync && GetEffectiveSyncContext() is { IsSyncEnabled: true } sync)
        {
            sync.NotifyRedraw(exclude: this);
        }
    }

    private void SubscribeViewModel(MainWindowViewModel vm)
    {
        if (ReferenceEquals(_subscribedViewModel, vm))
        {
            return;
        }

        UnsubscribeViewModel();
        vm.ProjectChanged += OnViewModelProjectChanged;
        vm.PropertyChanged += OnViewModelPropertyChanged;
        _subscribedViewModel = vm;
    }

    private void UnsubscribeViewModel()
    {
        if (_subscribedViewModel is null)
        {
            return;
        }

        _subscribedViewModel.ProjectChanged -= OnViewModelProjectChanged;
        _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _subscribedViewModel = null;
    }

    private static void OnTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CadViewportControl control)
        {
            control.UpdateHeaderTitle();
        }
    }

    private static void OnModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CadViewportControl control)
        {
            control._zoomFactor = 1.0;
            control._panOffsetU = 0.0;
            control._panOffsetV = 0.0;
            if (control._draggingPointId is not null && e.OldValue is MainWindowViewModel oldVm)
        {
            oldVm.CancelPendingDrag();
        }

        control.CancelAllInteractions(notifyRedraw: false);
            control.UpdateSyncContextRegistration();
            control.UpdateHeaderTitle();
            control.Redraw();
        }
    }

    private static void OnIsMaximizedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CadViewportControl control)
        {
            control.UpdateMaximizeButtonAppearance();
        }
    }

    private static void OnIsActiveViewportChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CadViewportControl control)
        {
            control.UpdateTitleBarAppearance();
        }
    }

    private static void OnViewModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not CadViewportControl control)
        {
            return;
        }

        if (control._draggingPointId is not null && e.OldValue is MainWindowViewModel oldVm)
        {
            oldVm.CancelPendingDrag();
        }

        control.CancelAllInteractions(notifyRedraw: false);
        control.UnsubscribeViewModel();

        if (e.NewValue is MainWindowViewModel newVm)
        {
            if (control.IsLoaded)
            {
                control.SubscribeViewModel(newVm);
            }

            control.SyncActiveStateFromViewModel(newVm);
        }

        control.UpdateSyncContextRegistration();
        control.UpdateHeaderTitle();
        control.Redraw();
    }

    private static void OnSyncContextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CadViewportControl control)
        {
            control.UpdateSyncContextRegistration();
            control.Redraw();
        }
    }

    private static void OnIsViewSyncEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not CadViewportControl control)
        {
            return;
        }

        var enabled = (bool)e.NewValue;
        if (!enabled && control.Mode != CadViewportMode.Section && control.TryGetViewPlane() is { } plane)
        {
            var sync = control.GetEffectiveSyncContext();
            if (sync is not null)
            {
                control._zoomFactor = sync.ZoomFactor;
                var (panU, panV) = sync.GetPanForPlane(plane);
                control._panOffsetU = panU;
                control._panOffsetV = panV;
            }
        }

        control.GetEffectiveSyncContext()?.NotifyRedraw(exclude: null);
        control.Redraw();
    }

    private static void OnShowSurfaceFillChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CadViewportControl control)
        {
            control.Redraw();
        }
    }

    private void OnViewModelProjectChanged(object? sender, EventArgs e)
    {
        if (_draggingPointId is not null &&
            (ViewModel is null || !ViewModel.ControlPoints.Any(cp => string.Equals(cp.Id, _draggingPointId, StringComparison.Ordinal))))
        {
            _draggingPointId = null;
            _isDragThresholdExceeded = false;
            ReleaseMouseCaptureIntentionally();
            ViewModel?.CancelPendingDrag();
            ViewModel?.SetConstraintHint(null);
            SkCanvas.Cursor = Cursors.Cross;
        }

        UpdateHeaderTitle();
        Redraw();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (ViewModel is null)
        {
            return;
        }

        if (e.PropertyName is nameof(MainWindowViewModel.ActiveViewportKey))
        {
            SyncActiveStateFromViewModel(ViewModel);
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.ActiveTool))
        {
            CancelAllInteractions(notifyRedraw: false);
            UpdateHoverCursor();
            Redraw();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.PreviewStationXMm)
                 or nameof(MainWindowViewModel.CurrentSection))
        {
            UpdateHeaderTitle();
            Redraw();
        }
        else if (e.PropertyName is nameof(MainWindowViewModel.SelectedControlPointId)
                 or nameof(MainWindowViewModel.SelectedPart)
                 or nameof(MainWindowViewModel.SymmetryDrawEnabled)
                 or nameof(MainWindowViewModel.OpenEndpointWarnings)
                 or nameof(MainWindowViewModel.SnapOptions)
                 or nameof(MainWindowViewModel.DrawDimensionInputText))
        {
            Redraw();
        }
    }

    private void SyncActiveStateFromViewModel(MainWindowViewModel vm)
    {
        var key = string.IsNullOrEmpty(ViewportKey) ? Mode.ToString() : ViewportKey;
        IsActiveViewport = string.Equals(vm.ActiveViewportKey, key, StringComparison.Ordinal);
    }

    private void UpdateMaximizeButtonAppearance()
    {
        var maximized = IsMaximized;
        MaximizeButton.Content = maximized ? "2" : "1";
        MaximizeButton.ToolTip = maximized ? "4分割に戻す" : "このビューを最大化";
    }

    private void UpdateHeaderTitle()
    {
        var baseTitle = Title ?? string.Empty;
        if (Mode == CadViewportMode.Section && ViewModel?.CurrentSection is { } section)
        {
            var stateLabel = section.IsBulkhead ? "隔壁" : section.IsHollow ? "中空" : "中実";
            var warnSuffix = section.Warnings.Count > 0 ? " [!]" : string.Empty;
            TitleTextBlock.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"{baseTitle} — X={ViewModel.PreviewStationXMm:F1} mm {stateLabel} 正味 {section.NetAreaMm2:F1} mm²{warnSuffix}");
        }
        else
        {
            TitleTextBlock.Text = baseTitle;
        }
    }

    private void UpdateTitleBarAppearance()
    {
        var styleKey = IsActiveViewport ? "Win2kTitleBarStyle" : "Win2kInactiveTitleBarStyle";
        var textBrushKey = IsActiveViewport ? "Win2kTitleTextBrush" : "Win2kTitleInactiveTextBrush";

        if (TryFindResource(styleKey) is Style barStyle)
        {
            TitleBarBorder.Style = barStyle;
        }

        if (TryFindResource(textBrushKey) is Brush textBrush)
        {
            TitleTextBlock.Foreground = textBrush;
        }
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        var key = string.IsNullOrEmpty(ViewportKey) ? Mode.ToString() : ViewportKey;
        ViewModel?.ToggleMaximize(key);
        MaximizeRequested?.Invoke(this, EventArgs.Empty);
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var key = string.IsNullOrEmpty(ViewportKey) ? Mode.ToString() : ViewportKey;
        if (ViewModel is not null)
        {
            ViewModel.ActiveViewportKey = key;
        }

        if (e.ClickCount == 2)
        {
            ViewModel?.ToggleMaximize(key);
            MaximizeRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private ViewPlane? TryGetViewPlane() => Mode switch
    {
        CadViewportMode.TopXY => ViewPlane.TopXY,
        CadViewportMode.SideXZ => ViewPlane.SideXZ,
        CadViewportMode.FrontYZ => ViewPlane.FrontYZ,
        CadViewportMode.Section => null,
        _ => null
    };

    private (double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ) ComputeModelBounds3D()
    {
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;
        var hasAny = false;

        void Expand3D(double x, double y, double z)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
            {
                return;
            }

            hasAny = true;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }

        void ExpandX(double x)
        {
            if (!double.IsFinite(x)) return;
            hasAny = true;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
        }

        void ExpandY(double y)
        {
            if (!double.IsFinite(y)) return;
            hasAny = true;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        void ExpandZ(double z)
        {
            if (!double.IsFinite(z)) return;
            hasAny = true;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }

        if (ViewModel is { } vm)
        {
            foreach (var sample in vm.FuselageCache.LongitudinalSamples)
            {
                Expand3D(sample.XMm, sample.MinYMm, sample.MinZMm);
                Expand3D(sample.XMm, sample.MaxYMm, sample.MaxZMm);
            }

            foreach (var fuselage in vm.Project.Parts.OfType<FuselagePart>())
            {
                foreach (var st in fuselage.Stations)
                {
                    Expand3D(st.XMm, -st.WidthMm * 0.5, -st.BottomHeightMm);
                    Expand3D(st.XMm, st.WidthMm * 0.5, st.TopHeightMm);
                }

                foreach (var zone in fuselage.HollowZones)
                {
                    ExpandX(zone.XStartMm);
                    ExpandX(zone.XEndMm);
                }
            }

            foreach (var wing in vm.Project.Parts.OfType<WingPart>())
            {
                foreach (var (rootLe, rootTe, tipLe, tipTe, _, _) in EnumerateWingPanels(wing))
                {
                    Expand3D(rootLe.X, rootLe.Y, rootLe.Z);
                    Expand3D(rootTe.X, rootTe.Y, rootTe.Z);
                    Expand3D(tipLe.X, tipLe.Y, tipLe.Z);
                    Expand3D(tipTe.X, tipTe.Y, tipTe.Z);

                    if (wing.Symmetry && wing.Kind != PartKind.VTail)
                    {
                        Expand3D(rootLe.X, -rootLe.Y, rootLe.Z);
                        Expand3D(rootTe.X, -rootTe.Y, rootTe.Z);
                        Expand3D(tipLe.X, -tipLe.Y, tipLe.Z);
                        Expand3D(tipTe.X, -tipTe.Y, tipTe.Z);
                    }
                }
            }

            foreach (var custom in vm.Project.Parts.OfType<CustomPart>())
            {
                foreach (var seg in custom.Segments)
                {
                    var pts = seg.Tessellate(1.0);
                    foreach (var p in pts)
                    {
                        switch (custom.Plane)
                        {
                            case ViewPlane.TopXY:
                                ExpandX(p.X);
                                ExpandY(p.Y);
                                break;
                            case ViewPlane.SideXZ:
                                ExpandX(p.X);
                                ExpandZ(p.Y);
                                break;
                            case ViewPlane.FrontYZ:
                                ExpandY(p.X);
                                ExpandZ(p.Y);
                                break;
                        }
                    }
                }
            }

            foreach (var cp in vm.ControlPoints)
            {
                Expand3D(cp.Position.X, cp.Position.Y, cp.Position.Z);
            }
        }

        if (!hasAny || !double.IsFinite(minX) || !double.IsFinite(maxX))
        {
            minX = 0.0;
            maxX = 300.0;
        }
        if (!double.IsFinite(minY) || !double.IsFinite(maxY))
        {
            minY = -150.0;
            maxY = 150.0;
        }
        if (!double.IsFinite(minZ) || !double.IsFinite(maxZ))
        {
            minZ = -50.0;
            maxZ = 50.0;
        }

        // Guarantee non-degenerate spans with proportional padding
        static (double Min, double Max) PadAxis(double min, double max, double minSpan)
        {
            var center = (min + max) * 0.5;
            var span = Math.Max(max - min, minSpan);
            var pad = Math.Max(15.0, span * 0.10);
            return (center - span * 0.5 - pad, center + span * 0.5 + pad);
        }

        var (pxMin, pxMax) = PadAxis(minX, maxX, 60.0);
        var (pyMin, pyMax) = PadAxis(minY, maxY, 60.0);
        var (pzMin, pzMax) = PadAxis(minZ, maxZ, 40.0);

        return (pxMin, pxMax, pyMin, pyMax, pzMin, pzMax);
    }

    private (double MinU, double MaxU, double MinV, double MaxV) ComputeBaseBounds()
    {
        if (Mode == CadViewportMode.Section)
        {
            return ComputeSectionBounds();
        }

        var (minX, maxX, minY, maxY, minZ, maxZ) = ComputeModelBounds3D();
        return Mode switch
        {
            CadViewportMode.TopXY => (minX, maxX, minY, maxY),
            CadViewportMode.SideXZ => (minX, maxX, minZ, maxZ),
            CadViewportMode.FrontYZ => (minY, maxY, minZ, maxZ),
            _ => (-100.0, 100.0, -100.0, 100.0)
        };
    }

    internal bool TryComputeLocalFitScale(out double localFitScale)
    {
        var widthDip = (float)SkCanvas.ActualWidth;
        var heightDip = (float)SkCanvas.ActualHeight;
        if (widthDip <= 1f || heightDip <= 1f)
        {
            localFitScale = 0.0;
            return false;
        }

        var availW = Math.Max(20f, widthDip - ViewportMarginDip * 2f);
        var availH = Math.Max(20f, heightDip - ViewportMarginDip * 2f);
        var (minU, maxU, minV, maxV) = ComputeBaseBounds();
        var spanU = Math.Max(10.0, maxU - minU);
        var spanV = Math.Max(10.0, maxV - minV);
        localFitScale = Math.Min(availW / spanU, availH / spanV);
        return localFitScale > 0.0 && double.IsFinite(localFitScale);
    }

    private ViewportTransform ComputeTransform(float widthDip, float heightDip)
    {
        var safeW = Math.Max(40f, widthDip);
        var safeH = Math.Max(40f, heightDip);
        var availW = Math.Max(20f, safeW - ViewportMarginDip * 2f);
        var availH = Math.Max(20f, safeH - ViewportMarginDip * 2f);

        var (minU, maxU, minV, maxV) = ComputeBaseBounds();
        var spanU = Math.Max(10.0, maxU - minU);
        var spanV = Math.Max(10.0, maxV - minV);
        var localFitScale = Math.Min(availW / spanU, availH / spanV);

        double baseScale;
        double zoomFactor;
        double panU;
        double panV;

        if (TryGetActiveSync(out var sync, out var viewPlane))
        {
            baseScale = sync.GetCommonMinFitScale(this, localFitScale);
            zoomFactor = sync.ZoomFactor;
            (panU, panV) = sync.GetPanForPlane(viewPlane);
        }
        else
        {
            baseScale = localFitScale;
            zoomFactor = _zoomFactor;
            panU = _panOffsetU;
            panV = _panOffsetV;
        }

        var scale = (float)(baseScale * zoomFactor);
        var centerU = (minU + maxU) * 0.5 + panU;
        var centerV = (minV + maxV) * 0.5 + panV;

        return new ViewportTransform(safeW * 0.5f, safeH * 0.5f, centerU, centerV, scale);
    }

    /// <summary>
    /// 全ステーション断面の最大外形から断面プレビュー用の固定境界を算出する（X スライダー移動で縮尺が変わらない）。
    /// </summary>
    private (double MinU, double MaxU, double MinV, double MaxV) ComputeSectionBounds()
    {
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;
        var hasAny = false;

        void ExpandPoint(double y, double z)
        {
            if (!double.IsFinite(y) || !double.IsFinite(z))
            {
                return;
            }

            hasAny = true;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }

        if (ViewModel is { } vm)
        {
            foreach (var contour in vm.FuselageCache.StationContours)
            {
                foreach (var p in contour)
                {
                    ExpandPoint(p.X, p.Y);
                }
            }

            foreach (var sample in vm.FuselageCache.LongitudinalSamples)
            {
                ExpandPoint(sample.MinYMm, sample.MinZMm);
                ExpandPoint(sample.MaxYMm, sample.MaxZMm);
            }

            if (!hasAny && vm.CurrentSection?.OuterContour is { Count: > 0 } currentContour)
            {
                foreach (var p in currentContour)
                {
                    ExpandPoint(p.X, p.Y);
                }
            }
        }

        if (!hasAny)
        {
            return (-60.0, 60.0, -60.0, 60.0);
        }

        var centerU = (minY + maxY) * 0.5;
        var centerV = (minZ + maxZ) * 0.5;
        var halfU = Math.Max((maxY - minY) * 0.5, 10.0);
        var halfV = Math.Max((maxZ - minZ) * 0.5, 10.0);
        var halfExtent = Math.Max(Math.Max(halfU, halfV) * 1.35, 25.0);

        return (centerU - halfExtent, centerU + halfExtent, centerV - halfExtent, centerV + halfExtent);
    }

    private void SkCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        if (e.Info.Width <= 0 || e.Info.Height <= 0)
        {
            return;
        }

        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.White);

        var widthDip = SkCanvas.ActualWidth > 0 ? (float)SkCanvas.ActualWidth : e.Info.Width;
        var heightDip = SkCanvas.ActualHeight > 0 ? (float)SkCanvas.ActualHeight : e.Info.Height;
        if (widthDip <= 1f || heightDip <= 1f)
        {
            return;
        }

        var dpiScaleX = e.Info.Width / widthDip;
        var dpiScaleY = e.Info.Height / heightDip;

        canvas.Save();
        canvas.Scale(dpiScaleX, dpiScaleY);

        var transform = ComputeTransform(widthDip, heightDip);
        var gridStepMm = DrawGridAndAxes(canvas, widthDip, heightDip, dpiScaleX, dpiScaleY, transform);

        if (ViewModel is not null)
        {
            if (Mode == CadViewportMode.Section)
            {
                DrawSectionPreview(canvas, transform, ViewModel);
            }
            else if (TryGetViewPlane() is { } viewPlane)
            {
                // Layer 1: Optional surface fill (wireframe by default)
                if (ShowSurfaceFill)
                {
                    DrawProjectedSurfaceFills(canvas, transform, ViewModel, viewPlane);
                }

                // Layer 2: Outlines
                DrawProjectedOutlines(canvas, transform, ViewModel, viewPlane);

                // Layer 3: Auxiliary lines (stations, hollow boundaries/hidden lines, section cut, 25% MAC)
                DrawProjectedAuxiliaries(canvas, transform, ViewModel, viewPlane);

                // Layer 4: Custom parts + active drawing preview
                DrawCustomParts(canvas, transform, ViewModel, viewPlane);
                DrawDrawingPreview(canvas, transform, ViewModel, viewPlane);

                // Layer 5: Open endpoint warnings (suppressed at snap & active drawing points)
                DrawOpenEndpointWarnings(canvas, transform, ViewModel, viewPlane);

                // Layer 6: Control point handles
                DrawControlPoints(canvas, transform, ViewModel, viewPlane);

                // Layer 7: Snap indicator (during drawing or control point drag)
                if (_currentSnapResult is { Kind: not SnapKind.None } snap)
                {
                    DrawSnapIndicator(canvas, transform, snap);
                }
            }
        }

        DrawViewportCornerBadge(canvas, heightDip, dpiScaleX, dpiScaleY, gridStepMm);
        canvas.Restore();
    }

    private static float AlignToDevicePixel(float dip, float dpiScale) =>
        (MathF.Round(dip * dpiScale) + 0.5f) / dpiScale;

    private double DrawGridAndAxes(
        SKCanvas canvas,
        float widthDip,
        float heightDip,
        float dpiScaleX,
        float dpiScaleY,
        ViewportTransform transform)
    {
        var (minorStepMm, majorMultiplier) = ChooseGridStepMm(transform.Scale);

        var topLeftModel = transform.ScreenToModel(0f, 0f);
        var bottomRightModel = transform.ScreenToModel(widthDip, heightDip);
        var minU = Math.Min(topLeftModel.X, bottomRightModel.X);
        var maxU = Math.Max(topLeftModel.X, bottomRightModel.X);
        var minV = Math.Min(topLeftModel.Y, bottomRightModel.Y);
        var maxV = Math.Max(topLeftModel.Y, bottomRightModel.Y);

        using var minorPaint = new SKPaint
        {
            Color = ColorGridMinor,
            StrokeWidth = 0f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var majorPaint = new SKPaint
        {
            Color = ColorGridMajor,
            StrokeWidth = 0f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var axisPaint = new SKPaint
        {
            Color = ColorAxis,
            StrokeWidth = 1f / MathF.Max(dpiScaleX, 1f),
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var axisVerticalPaint = new SKPaint
        {
            Color = ColorAxis,
            StrokeWidth = 1f / MathF.Max(dpiScaleY, 1f),
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };

        var startIdxU = (long)Math.Floor(minU / minorStepMm);
        var endIdxU = (long)Math.Ceiling(maxU / minorStepMm);
        if (endIdxU - startIdxU <= 4000)
        {
            for (var idx = startIdxU; idx <= endIdxU; idx++)
            {
                var u = idx * minorStepMm;
                var sx = AlignToDevicePixel(transform.ModelToScreenX(u), dpiScaleX);
                var isMajor = (idx % majorMultiplier) == 0;
                canvas.DrawLine(sx, 0f, sx, heightDip, isMajor ? majorPaint : minorPaint);
            }
        }

        var startIdxV = (long)Math.Floor(minV / minorStepMm);
        var endIdxV = (long)Math.Ceiling(maxV / minorStepMm);
        if (endIdxV - startIdxV <= 4000)
        {
            for (var idx = startIdxV; idx <= endIdxV; idx++)
            {
                var v = idx * minorStepMm;
                var sy = AlignToDevicePixel(transform.ModelToScreenY(v), dpiScaleY);
                var isMajor = (idx % majorMultiplier) == 0;
                canvas.DrawLine(0f, sy, widthDip, sy, isMajor ? majorPaint : minorPaint);
            }
        }

        var originX = AlignToDevicePixel(transform.ModelToScreenX(0.0), dpiScaleX);
        if (originX >= 0f && originX <= widthDip)
        {
            canvas.DrawLine(originX, 0f, originX, heightDip, axisPaint);
        }

        var originY = AlignToDevicePixel(transform.ModelToScreenY(0.0), dpiScaleY);
        if (originY >= 0f && originY <= heightDip)
        {
            if (Mode == CadViewportMode.TopXY)
            {
                using var centerlinePaint = new SKPaint
                {
                    Color = ColorAxis,
                    StrokeWidth = 1f / MathF.Max(dpiScaleY, 1f),
                    Style = SKPaintStyle.Stroke,
                    PathEffect = CenterlineDashDotEffect,
                    IsAntialias = false
                };
                canvas.DrawLine(0f, originY, widthDip, originY, centerlinePaint);
            }
            else
            {
                canvas.DrawLine(0f, originY, widthDip, originY, axisVerticalPaint);
            }
        }

        return minorStepMm;
    }

    private static void DrawProjectedSurfaceFills(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        var fuselage = vm.GetPrimaryFuselage();
        if (fuselage is not null && fuselage.Stations.Count > 0)
        {
            var cache = vm.FuselageCache;
            using var fuselageFill = new SKPaint
            {
                Color = new SKColor(0xE8, 0xE8, 0xE8, 0x60),
                Style = SKPaintStyle.Fill,
                IsAntialias = true
            };

            if (viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ && cache.LongitudinalSamples.Count > 0)
            {
                using var outline = BuildFuselageLongitudinalPath(transform, cache.LongitudinalSamples, viewPlane);
                canvas.DrawPath(outline, fuselageFill);
            }
            else if (viewPlane == ViewPlane.FrontYZ && cache.StationContours.Count > 0)
            {
                var envelope = ComputeFrontOuterEnvelope(cache.StationContours);
                if (envelope.Count >= 3)
                {
                    DrawContourPolyline(canvas, transform, envelope, stroke: null, fuselageFill);
                }
            }
        }

        using var wingFill = new SKPaint
        {
            Color = new SKColor(0xE0, 0xE8, 0xF8, 0x45),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        foreach (var wing in vm.Project.Parts.OfType<WingPart>())
        {
            foreach (var (rootLe, rootTe, tipLe, tipTe, _, _) in EnumerateWingPanels(wing))
            {
                DrawWingQuad(canvas, transform, viewPlane, rootLe, rootTe, tipTe, tipLe, stroke: null, wingFill);

                if (viewPlane != ViewPlane.SideXZ && wing.Symmetry && wing.Kind != PartKind.VTail)
                {
                    DrawWingQuad(
                        canvas,
                        transform,
                        viewPlane,
                        rootLe with { Y = -rootLe.Y },
                        rootTe with { Y = -rootTe.Y },
                        tipTe with { Y = -tipTe.Y },
                        tipLe with { Y = -tipLe.Y },
                        stroke: null,
                        wingFill);
                }
            }
        }
    }

    private static void DrawProjectedOutlines(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        var fuselage = vm.GetPrimaryFuselage();
        if (fuselage is not null && fuselage.Stations.Count > 0)
        {
            var cache = vm.FuselageCache;
            using var fuselageStroke = new SKPaint
            {
                Color = ColorFuselageOutline,
                StrokeWidth = 1f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };

            if (viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ && cache.LongitudinalSamples.Count > 0)
            {
                using var outline = BuildFuselageLongitudinalPath(transform, cache.LongitudinalSamples, viewPlane);
                canvas.DrawPath(outline, fuselageStroke);
            }
            else if (viewPlane == ViewPlane.FrontYZ && cache.StationContours.Count > 0)
            {
                var envelope = ComputeFrontOuterEnvelope(cache.StationContours);
                if (envelope.Count >= 2)
                {
                    DrawContourPolyline(canvas, transform, envelope, fuselageStroke, fill: null);
                }
            }
        }

        using var wingStroke = new SKPaint
        {
            Color = ColorWingOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var mirrorStroke = new SKPaint
        {
            Color = ColorWingOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = MirrorWingDashEffect,
            IsAntialias = true
        };

        foreach (var wing in vm.Project.Parts.OfType<WingPart>())
        {
            var drawPlateThickness = wing.IsFlatPlate && wing.EffectivePlateThicknessMm > 1e-6;
            var halfT = drawPlateThickness ? wing.EffectivePlateThicknessMm * 0.5 : 0.0;

            foreach (var (rootLe, rootTe, tipLe, tipTe, _, _) in EnumerateWingPanels(wing))
            {
                if (drawPlateThickness && wing.Kind != PartKind.VTail && viewPlane is ViewPlane.SideXZ or ViewPlane.FrontYZ)
                {
                    DrawWingQuad(
                        canvas, transform, viewPlane,
                        rootLe with { Z = rootLe.Z + halfT },
                        rootTe with { Z = rootTe.Z + halfT },
                        tipTe with { Z = tipTe.Z + halfT },
                        tipLe with { Z = tipLe.Z + halfT },
                        wingStroke, fill: null);
                    DrawWingQuad(
                        canvas, transform, viewPlane,
                        rootLe with { Z = rootLe.Z - halfT },
                        rootTe with { Z = rootTe.Z - halfT },
                        tipTe with { Z = tipTe.Z - halfT },
                        tipLe with { Z = tipLe.Z - halfT },
                        wingStroke, fill: null);

                    if (viewPlane == ViewPlane.FrontYZ && wing.Symmetry)
                    {
                        DrawWingQuad(
                            canvas, transform, viewPlane,
                            rootLe with { Y = -rootLe.Y, Z = rootLe.Z + halfT },
                            rootTe with { Y = -rootTe.Y, Z = rootTe.Z + halfT },
                            tipTe with { Y = -tipTe.Y, Z = tipTe.Z + halfT },
                            tipLe with { Y = -tipLe.Y, Z = tipLe.Z + halfT },
                            mirrorStroke, fill: null);
                        DrawWingQuad(
                            canvas, transform, viewPlane,
                            rootLe with { Y = -rootLe.Y, Z = rootLe.Z - halfT },
                            rootTe with { Y = -rootTe.Y, Z = rootTe.Z - halfT },
                            tipTe with { Y = -tipTe.Y, Z = tipTe.Z - halfT },
                            tipLe with { Y = -tipLe.Y, Z = tipLe.Z - halfT },
                            mirrorStroke, fill: null);
                    }
                    continue;
                }

                if (drawPlateThickness && wing.Kind == PartKind.VTail && viewPlane is ViewPlane.TopXY or ViewPlane.FrontYZ)
                {
                    DrawWingQuad(
                        canvas, transform, viewPlane,
                        rootLe with { Y = rootLe.Y + halfT },
                        rootTe with { Y = rootTe.Y + halfT },
                        tipTe with { Y = tipTe.Y + halfT },
                        tipLe with { Y = tipLe.Y + halfT },
                        wingStroke, fill: null);
                    DrawWingQuad(
                        canvas, transform, viewPlane,
                        rootLe with { Y = rootLe.Y - halfT },
                        rootTe with { Y = rootTe.Y - halfT },
                        tipTe with { Y = tipTe.Y - halfT },
                        tipLe with { Y = tipLe.Y - halfT },
                        wingStroke, fill: null);
                    continue;
                }

                DrawWingQuad(canvas, transform, viewPlane, rootLe, rootTe, tipTe, tipLe, wingStroke, fill: null);

                if (viewPlane != ViewPlane.SideXZ && wing.Symmetry && wing.Kind != PartKind.VTail)
                {
                    DrawWingQuad(
                        canvas,
                        transform,
                        viewPlane,
                        rootLe with { Y = -rootLe.Y },
                        rootTe with { Y = -rootTe.Y },
                        tipTe with { Y = -tipTe.Y },
                        tipLe with { Y = -tipLe.Y },
                        mirrorStroke,
                        fill: null);
                }
            }
        }
    }

    private static void DrawProjectedAuxiliaries(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        var fuselage = vm.GetPrimaryFuselage();
        if (fuselage is not null && fuselage.Stations.Count > 0)
        {
            var cache = vm.FuselageCache;

            using var stationLinePaint = new SKPaint
            {
                Color = viewPlane == ViewPlane.FrontYZ ? ColorFrontStation : ColorAuxiliaryLight,
                StrokeWidth = 1f,
                Style = SKPaintStyle.Stroke,
                PathEffect = StationDashEffect,
                IsAntialias = viewPlane == ViewPlane.FrontYZ
            };
            using var hollowZonePaint = new SKPaint
            {
                Color = ColorHollowHidden,
                StrokeWidth = 1f,
                Style = SKPaintStyle.Stroke,
                PathEffect = HollowDashEffect,
                IsAntialias = true
            };
            using var sectionPlanePaint = new SKPaint
            {
                Color = ColorSectionLine,
                StrokeWidth = 1.2f,
                Style = SKPaintStyle.Stroke,
                PathEffect = SectionDashDotEffect,
                IsAntialias = false
            };

            if (viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ && cache.LongitudinalSamples.Count > 0)
            {
                var samples = cache.LongitudinalSamples;

                foreach (var st in fuselage.Stations)
                {
                    var sample = FindNearestSample(samples, st.XMm);
                    var upperV = viewPlane == ViewPlane.TopXY ? sample.MaxYMm : sample.MaxZMm;
                    var lowerV = viewPlane == ViewPlane.TopXY ? sample.MinYMm : sample.MinZMm;
                    canvas.DrawLine(
                        transform.ModelToScreen(st.XMm, upperV),
                        transform.ModelToScreen(st.XMm, lowerV),
                        stationLinePaint);
                }

                foreach (var zone in fuselage.HollowZones)
                {
                    DrawHollowBoundaryLine(canvas, transform, samples, viewPlane, zone.XStartMm, hollowZonePaint);
                    DrawHollowBoundaryLine(canvas, transform, samples, viewPlane, zone.XEndMm, hollowZonePaint);
                }

                var maxUpper = samples.Max(s => viewPlane == ViewPlane.TopXY ? s.MaxYMm : s.MaxZMm);
                var minLower = samples.Min(s => viewPlane == ViewPlane.TopXY ? s.MinYMm : s.MinZMm);
                DrawSectionCuttingLine(canvas, transform, vm.PreviewStationXMm, maxUpper, minLower, sectionPlanePaint);
            }
            else if (viewPlane == ViewPlane.FrontYZ)
            {
                foreach (var stationContour in cache.StationContours)
                {
                    DrawContourPolyline(canvas, transform, stationContour, stationLinePaint, fill: null);
                }

                var previewSection = vm.CurrentSection;
                if (previewSection is not null)
                {
                    using var sectionCutPaint = new SKPaint
                    {
                        Color = ColorSectionLine,
                        StrokeWidth = 1f,
                        Style = SKPaintStyle.Stroke,
                        PathEffect = SectionDashDotEffect,
                        IsAntialias = true
                    };
                    DrawContourPolyline(canvas, transform, previewSection.OuterContour, sectionCutPaint, fill: null);

                    if (previewSection.IsHollow && previewSection.InnerContour is not null)
                    {
                        DrawContourPolyline(canvas, transform, previewSection.InnerContour, hollowZonePaint, fill: null);
                        if (previewSection.AdditionalInnerContours is { Count: > 0 } extraContours)
                        {
                            foreach (var extra in extraContours)
                            {
                                DrawContourPolyline(canvas, transform, extra, hollowZonePaint, fill: null);
                            }
                        }
                    }
                }
            }
        }

        using var sparPaint = new SKPaint
        {
            Color = ColorAuxiliaryLight,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = SparDashEffect,
            IsAntialias = true
        };

        foreach (var wing in vm.Project.Parts.OfType<WingPart>())
        {
            foreach (var (rootLe, _, tipLe, _, rootChord, tipChord) in EnumerateWingPanels(wing))
            {
                var root25 = new Point3D(rootLe.X + rootChord * 0.25, rootLe.Y, rootLe.Z);
                var tip25 = new Point3D(tipLe.X + tipChord * 0.25, tipLe.Y, tipLe.Z);
                var pRoot25 = ViewProjection.Project(root25, viewPlane);
                var pTip25 = ViewProjection.Project(tip25, viewPlane);
                canvas.DrawLine(
                    transform.ModelToScreen(pRoot25.X, pRoot25.Y),
                    transform.ModelToScreen(pTip25.X, pTip25.Y),
                    sparPaint);

                if (viewPlane != ViewPlane.SideXZ && wing.Symmetry && wing.Kind != PartKind.VTail)
                {
                    var mRoot25 = ViewProjection.Project(root25 with { Y = -root25.Y }, viewPlane);
                    var mTip25 = ViewProjection.Project(tip25 with { Y = -tip25.Y }, viewPlane);
                    canvas.DrawLine(
                        transform.ModelToScreen(mRoot25.X, mRoot25.Y),
                        transform.ModelToScreen(mTip25.X, mTip25.Y),
                        sparPaint);
                }
            }
        }
    }

    private static void DrawHollowBoundaryLine(
        SKCanvas canvas,
        ViewportTransform transform,
        IReadOnlyList<FuselageLongitudinalSample> samples,
        ViewPlane viewPlane,
        double xMm,
        SKPaint paint)
    {
        var sample = FindNearestSample(samples, xMm);
        var upperV = viewPlane == ViewPlane.TopXY ? sample.MaxYMm : sample.MaxZMm;
        var lowerV = viewPlane == ViewPlane.TopXY ? sample.MinYMm : sample.MinZMm;
        var sx = transform.ModelToScreenX(xMm);
        var syTop = transform.ModelToScreenY(upperV) - 4f;
        var syBot = transform.ModelToScreenY(lowerV) + 4f;
        canvas.DrawLine(sx, syTop, sx, syBot, paint);
    }

    private static void DrawSectionCuttingLine(
        SKCanvas canvas,
        ViewportTransform transform,
        double xMm,
        double maxUpperMm,
        double minLowerMm,
        SKPaint linePaint)
    {
        var px = transform.ModelToScreenX(xMm);
        var pyTop = transform.ModelToScreenY(maxUpperMm) - 18f;
        var pyBot = transform.ModelToScreenY(minLowerMm) + 18f;
        canvas.DrawLine(px, pyTop, px, pyBot, linePaint);

        using var arrowLinePaint = new SKPaint
        {
            Color = ColorSectionLine,
            StrokeWidth = 1.2f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var arrowFillPaint = new SKPaint
        {
            Color = ColorSectionLine,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        DrawSectionEndArrowAndLabel(canvas, px, pyTop, arrowLinePaint, arrowFillPaint);
        DrawSectionEndArrowAndLabel(canvas, px, pyBot, arrowLinePaint, arrowFillPaint);
    }

    private static void DrawSectionEndArrowAndLabel(
        SKCanvas canvas,
        float x,
        float y,
        SKPaint stemPaint,
        SKPaint arrowFill)
    {
        const float stemLen = 10f;
        const float arrowLen = 6f;
        const float arrowHalfH = 3f;

        var tipX = x - stemLen;
        canvas.DrawLine(x, y, tipX, y, stemPaint);

        using var arrow = new SKPath();
        arrow.MoveTo(tipX - arrowLen, y);
        arrow.LineTo(tipX, y - arrowHalfH);
        arrow.LineTo(tipX, y + arrowHalfH);
        arrow.Close();
        canvas.DrawPath(arrow, arrowFill);

        DrawTextWithHalo(canvas, "A", tipX - arrowLen - 11f, y + 4f, ColorSectionLine);
    }

    private static SKPath BuildFuselageLongitudinalPath(
        ViewportTransform transform,
        IReadOnlyList<FuselageLongitudinalSample> samples,
        ViewPlane viewPlane)
    {
        var outline = new SKPath();
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            var upperV = viewPlane == ViewPlane.TopXY ? sample.MaxYMm : sample.MaxZMm;
            var pt = transform.ModelToScreen(sample.XMm, upperV);
            if (i == 0)
            {
                outline.MoveTo(pt);
            }
            else
            {
                outline.LineTo(pt);
            }
        }

        for (var i = samples.Count - 1; i >= 0; i--)
        {
            var sample = samples[i];
            var lowerV = viewPlane == ViewPlane.TopXY ? sample.MinYMm : sample.MinZMm;
            outline.LineTo(transform.ModelToScreen(sample.XMm, lowerV));
        }

        outline.Close();
        return outline;
    }

    private static IReadOnlyList<Point2D> ComputeFrontOuterEnvelope(IReadOnlyList<IReadOnlyList<Point2D>> contours)
    {
        if (contours.Count == 1)
        {
            return contours[0];
        }

        var points = new List<Point2D>();
        foreach (var contour in contours)
        {
            foreach (var p in contour)
            {
                if (double.IsFinite(p.X) && double.IsFinite(p.Y))
                {
                    points.Add(p);
                }
            }
        }

        if (points.Count < 3)
        {
            return contours.FirstOrDefault() ?? [];
        }

        points.Sort(static (a, b) =>
        {
            var cmpX = a.X.CompareTo(b.X);
            return cmpX != 0 ? cmpX : a.Y.CompareTo(b.Y);
        });

        // Deduplicate near-identical points
        var unique = new List<Point2D>(points.Count);
        foreach (var p in points)
        {
            if (unique.Count == 0 || unique[^1].DistanceTo(p) > 1e-5)
            {
                unique.Add(p);
            }
        }

        if (unique.Count < 3)
        {
            return unique;
        }

        static double Cross(Point2D o, Point2D a, Point2D b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<Point2D>();
        foreach (var p in unique)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0.0)
            {
                lower.RemoveAt(lower.Count - 1);
            }
            lower.Add(p);
        }

        var upper = new List<Point2D>();
        for (var i = unique.Count - 1; i >= 0; i--)
        {
            var p = unique[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0.0)
            {
                upper.RemoveAt(upper.Count - 1);
            }
            upper.Add(p);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    private static IEnumerable<(Point3D RootLe, Point3D RootTe, Point3D TipLe, Point3D TipTe, double RootChord, double TipChord)> EnumerateWingPanels(WingPart wing)
    {
        if (wing.Sections.Count < 2)
        {
            yield break;
        }

        var origin = wing.Origin;
        if (wing.Kind == PartKind.VTail)
        {
            for (var i = 0; i < wing.Sections.Count - 1; i++)
            {
                var root = wing.Sections[i];
                var tip = wing.Sections[i + 1];
                var rootLe = new Point3D(origin.X + root.XOffsetMm, origin.Y, origin.Z + root.SpanPositionMm);
                var rootTe = new Point3D(origin.X + root.XOffsetMm + root.ChordMm, origin.Y, origin.Z + root.SpanPositionMm);
                var tipLe = new Point3D(origin.X + tip.XOffsetMm, origin.Y, origin.Z + tip.SpanPositionMm);
                var tipTe = new Point3D(origin.X + tip.XOffsetMm + tip.ChordMm, origin.Y, origin.Z + tip.SpanPositionMm);
                yield return (rootLe, rootTe, tipLe, tipTe, root.ChordMm, tip.ChordMm);
            }
        }
        else
        {
            var curZ = origin.Z;
            for (var i = 0; i < wing.Sections.Count - 1; i++)
            {
                var root = wing.Sections[i];
                var tip = wing.Sections[i + 1];
                var dy = tip.SpanPositionMm - root.SpanPositionMm;
                var nextZ = curZ + dy * Math.Tan(root.DihedralDeg * Math.PI / 180.0);

                var rootLe = new Point3D(origin.X + root.XOffsetMm, origin.Y + root.SpanPositionMm, curZ);
                var rootTe = new Point3D(origin.X + root.XOffsetMm + root.ChordMm, origin.Y + root.SpanPositionMm, curZ);
                var tipLe = new Point3D(origin.X + tip.XOffsetMm, origin.Y + tip.SpanPositionMm, nextZ);
                var tipTe = new Point3D(origin.X + tip.XOffsetMm + tip.ChordMm, origin.Y + tip.SpanPositionMm, nextZ);
                yield return (rootLe, rootTe, tipLe, tipTe, root.ChordMm, tip.ChordMm);

                curZ = nextZ;
            }
        }
    }

    private static FuselageLongitudinalSample FindNearestSample(
        IReadOnlyList<FuselageLongitudinalSample> samples,
        double xMm)
    {
        var best = samples[0];
        var bestDist = Math.Abs(best.XMm - xMm);
        for (var i = 1; i < samples.Count; i++)
        {
            var dist = Math.Abs(samples[i].XMm - xMm);
            if (dist < bestDist)
            {
                best = samples[i];
                bestDist = dist;
            }
        }
        return best;
    }

    private static void DrawWingQuad(
        SKCanvas canvas,
        ViewportTransform transform,
        ViewPlane viewPlane,
        Point3D p0,
        Point3D p1,
        Point3D p2,
        Point3D p3,
        SKPaint? stroke,
        SKPaint? fill)
    {
        var q0 = ViewProjection.Project(p0, viewPlane);
        var q1 = ViewProjection.Project(p1, viewPlane);
        var q2 = ViewProjection.Project(p2, viewPlane);
        var q3 = ViewProjection.Project(p3, viewPlane);

        using var path = new SKPath();
        path.MoveTo(transform.ModelToScreen(q0.X, q0.Y));
        path.LineTo(transform.ModelToScreen(q1.X, q1.Y));
        path.LineTo(transform.ModelToScreen(q2.X, q2.Y));
        path.LineTo(transform.ModelToScreen(q3.X, q3.Y));
        path.Close();

        if (fill is not null)
        {
            canvas.DrawPath(path, fill);
        }

        if (stroke is not null)
        {
            canvas.DrawPath(path, stroke);
        }
    }

    private void DrawCustomParts(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        var customParts = vm.Project.Parts.OfType<CustomPart>().Where(p => p.Plane == viewPlane).ToArray();
        if (customParts.Length == 0)
        {
            return;
        }

        using var selectedPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 2f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var hoverHaloPaint = new SKPaint
        {
            Color = ColorHoverHighlight,
            StrokeWidth = 4f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var normalPaint = new SKPaint
        {
            Color = ColorCustomPart,
            StrokeWidth = 1.2f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var auxiliaryPaint = new SKPaint
        {
            Color = ColorAuxiliary,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = AuxiliaryDashEffect,
            IsAntialias = true
        };
        using var gripFillPaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Fill
        };
        using var gripBorderPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };

        foreach (var part in customParts)
        {
            var isSelected = vm.SelectedPart?.Id == part.Id;
            var isHovered = _hoveredCustomPartId == part.Id;
            var stroke = isSelected
                ? selectedPaint
                : part.IsAuxiliary ? auxiliaryPaint : normalPaint;

            foreach (var seg in part.Segments)
            {
                if (isHovered && !isSelected)
                {
                    DrawSegment2D(canvas, transform, seg, hoverHaloPaint);
                }

                DrawSegment2D(canvas, transform, seg, stroke);
            }

            if (isSelected)
            {
                foreach (var seg in part.Segments)
                {
                    DrawSquareGrip(canvas, transform.ModelToScreen(seg.StartPoint.X, seg.StartPoint.Y), gripFillPaint, gripBorderPaint);
                    DrawSquareGrip(canvas, transform.ModelToScreen(seg.EndPoint.X, seg.EndPoint.Y), gripFillPaint, gripBorderPaint);

                    if (seg is CubicBezierSegment2D bez)
                    {
                        DrawSquareGrip(canvas, transform.ModelToScreen(bez.P1.X, bez.P1.Y), gripFillPaint, gripBorderPaint);
                        DrawSquareGrip(canvas, transform.ModelToScreen(bez.P2.X, bez.P2.Y), gripFillPaint, gripBorderPaint);
                    }
                }
            }
        }
    }

    private static void DrawSquareGrip(SKCanvas canvas, SKPoint center, SKPaint fill, SKPaint border)
    {
        var rect = new SKRect(
            center.X - GripHalfSizeDip,
            center.Y - GripHalfSizeDip,
            center.X + GripHalfSizeDip,
            center.Y + GripHalfSizeDip);
        canvas.DrawRect(rect, fill);
        canvas.DrawRect(rect, border);
    }

    private void DrawOpenEndpointWarnings(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        if (vm.OpenEndpointWarnings.Count == 0)
        {
            return;
        }

        var planeSegmentIds = vm.Project.Parts
            .OfType<CustomPart>()
            .Where(p => p.Plane == viewPlane)
            .SelectMany(p => p.Segments)
            .Select(s => s.Id)
            .ToHashSet();

        if (planeSegmentIds.Count == 0)
        {
            return;
        }

        using var ringPaint = new SKPaint
        {
            Color = ColorWarning,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };

        foreach (var warning in vm.OpenEndpointWarnings)
        {
            if (!planeSegmentIds.Contains(warning.Endpoint.SegmentId))
            {
                continue;
            }

            if (ShouldSuppressWarningAtPoint(warning.Endpoint.Position))
            {
                continue;
            }

            var pt = transform.ModelToScreen(warning.Endpoint.Position.X, warning.Endpoint.Position.Y);
            canvas.DrawCircle(pt, 5f, ringPaint);
        }
    }

    private bool ShouldSuppressWarningAtPoint(Point2D modelPoint)
    {
        const double matchToleranceMm = 1e-3;

        if (_currentSnapResult is { Kind: not SnapKind.None } snap &&
            modelPoint.DistanceTo(snap.Point) <= matchToleranceMm)
        {
            return true;
        }

        if (_drawPoints.Count > 0)
        {
            foreach (var pt in _drawPoints)
            {
                if (modelPoint.DistanceTo(pt) <= matchToleranceMm)
                {
                    return true;
                }
            }

            if (_drawPreviewPoint is { } previewPt &&
                modelPoint.DistanceTo(previewPt) <= matchToleranceMm)
            {
                return true;
            }
        }

        return false;
    }

    private void DrawDrawingPreview(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        if (vm.ActiveTool == CadToolMode.Select || _drawPoints.Count == 0 || _drawPreviewPoint is not { } previewPt)
        {
            return;
        }

        using var previewPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 1.5f,
            Style = SKPaintStyle.Stroke,
            PathEffect = RubberBandDashEffect,
            IsAntialias = true
        };
        using var mirrorPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = MirrorWingDashEffect,
            IsAntialias = true
        };
        using var controlPolyPaint = new SKPaint
        {
            Color = ColorAuxiliary,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = StationDashEffect,
            IsAntialias = true
        };
        using var anchorFillPaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Fill
        };
        using var anchorBorderPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };

        Segment2D? previewSegment = null;
        string? dimensionLabel = null;
        SKPoint? dimensionLabelAnchor = null;
        var dimensionLabelColor = ColorSelectionPreview;
        var isShiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        switch (vm.ActiveTool)
        {
            case CadToolMode.DrawLine:
            {
                var p0 = _drawPoints[^1];
                if (TryResolveLineEndpoint(vm, p0, previewPt, isShiftDown, out var resolvedEnd, out var lineError) &&
                    p0.DistanceTo(resolvedEnd) > 1e-6)
                {
                    previewSegment = new LineSegment2D(p0, resolvedEnd);
                    var mid = p0.MidpointTo(resolvedEnd);
                    dimensionLabelAnchor = transform.ModelToScreen(mid.X, mid.Y);
                    dimensionLabel = _directDimensionInput.Length > 0
                        ? $"L = {_directDimensionInput}_ mm"
                        : string.Create(CultureInfo.InvariantCulture, $"L = {p0.DistanceTo(resolvedEnd):F1} mm");
                }
                else if (!string.IsNullOrEmpty(lineError))
                {
                    dimensionLabelAnchor = transform.ModelToScreen(previewPt.X, previewPt.Y);
                    dimensionLabel = _directDimensionInput.Length > 0
                        ? $"L = {_directDimensionInput}_ mm ({lineError})"
                        : lineError;
                    dimensionLabelColor = ColorWarning;
                }
                break;
            }
            case CadToolMode.DrawArc:
            {
                if (_drawPoints.Count == 1)
                {
                    if (_drawPoints[0].DistanceTo(previewPt) > 1e-6)
                    {
                        previewSegment = new LineSegment2D(_drawPoints[0], previewPt);
                        var mid = _drawPoints[0].MidpointTo(previewPt);
                        dimensionLabelAnchor = transform.ModelToScreen(mid.X, mid.Y);
                        dimensionLabel = string.Create(CultureInfo.InvariantCulture, $"弦 = {_drawPoints[0].DistanceTo(previewPt):F1} mm");
                    }
                }
                else if (_drawPoints.Count >= 2)
                {
                    if (TryResolveArcSegment(vm, _drawPoints[0], _drawPoints[1], previewPt, out var arc, out var arcError) &&
                        arc is not null)
                    {
                        previewSegment = arc;
                        var mid = arc.MidPoint;
                        dimensionLabelAnchor = transform.ModelToScreen(mid.X, mid.Y);
                        dimensionLabel = _directDimensionInput.Length > 0
                            ? $"R = {_directDimensionInput}_ mm"
                            : string.Create(CultureInfo.InvariantCulture, $"R = {arc.Radius:F1} mm");
                    }
                    else if (_drawPoints[0].DistanceTo(_drawPoints[1]) > 1e-6)
                    {
                        previewSegment = new LineSegment2D(_drawPoints[0], _drawPoints[1]);
                        if (!string.IsNullOrEmpty(arcError))
                        {
                            var mid = _drawPoints[0].MidpointTo(_drawPoints[1]);
                            dimensionLabelAnchor = transform.ModelToScreen(mid.X, mid.Y);
                            dimensionLabel = _directDimensionInput.Length > 0
                                ? $"R = {_directDimensionInput}_ mm ({arcError})"
                                : arcError;
                            dimensionLabelColor = ColorWarning;
                        }
                    }
                }
                break;
            }
            case CadToolMode.DrawBezier:
            {
                for (var i = 0; i < _drawPoints.Count - 1; i++)
                {
                    canvas.DrawLine(
                        transform.ModelToScreen(_drawPoints[i].X, _drawPoints[i].Y),
                        transform.ModelToScreen(_drawPoints[i + 1].X, _drawPoints[i + 1].Y),
                        controlPolyPaint);
                }
                canvas.DrawLine(
                    transform.ModelToScreen(_drawPoints[^1].X, _drawPoints[^1].Y),
                    transform.ModelToScreen(previewPt.X, previewPt.Y),
                    controlPolyPaint);

                if (_drawPoints.Count == 1)
                {
                    if (_drawPoints[0].DistanceTo(previewPt) > 1e-6)
                    {
                        previewSegment = new LineSegment2D(_drawPoints[0], previewPt);
                    }
                }
                else if (_drawPoints.Count == 2)
                {
                    previewSegment = new CubicBezierSegment2D(_drawPoints[0], _drawPoints[1], previewPt, previewPt);
                }
                else if (_drawPoints.Count >= 3)
                {
                    previewSegment = new CubicBezierSegment2D(_drawPoints[0], _drawPoints[1], _drawPoints[2], previewPt);
                }
                break;
            }
        }

        if (previewSegment is not null)
        {
            DrawSegment2D(canvas, transform, previewSegment, previewPaint);

            if (vm.SymmetryDrawEnabled && viewPlane != ViewPlane.SideXZ)
            {
                var mirrored = SnapEngine.MirrorSegmentsForView([previewSegment], viewPlane, symmetryAxis: 0.0);
                foreach (var mSeg in mirrored)
                {
                    DrawSegment2D(canvas, transform, mSeg, mirrorPaint);
                }
            }
        }

        foreach (var anchor in _drawPoints)
        {
            DrawSquareGrip(canvas, transform.ModelToScreen(anchor.X, anchor.Y), anchorFillPaint, anchorBorderPaint);
        }

        if (!string.IsNullOrEmpty(dimensionLabel) && dimensionLabelAnchor is { } labelPt)
        {
            DrawTextWithHalo(canvas, dimensionLabel, labelPt.X + 8f, labelPt.Y - 8f, dimensionLabelColor);
        }
    }

    private static void DrawSnapIndicator(SKCanvas canvas, ViewportTransform transform, SnapResult snap)
    {
        var screen = transform.ModelToScreen(snap.Point.X, snap.Point.Y);

        using var strokePaint = new SKPaint
        {
            Color = ColorSnapIndicator,
            StrokeWidth = 1.5f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = snap.Kind == SnapKind.Midpoint
        };
        using var dotPaint = new SKPaint
        {
            Color = ColorSnapIndicator,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        switch (snap.Kind)
        {
            case SnapKind.Endpoint:
                canvas.DrawRect(new SKRect(screen.X - 4f, screen.Y - 4f, screen.X + 4f, screen.Y + 4f), strokePaint);
                break;
            case SnapKind.Midpoint:
            {
                using var diamond = new SKPath();
                diamond.MoveTo(screen.X, screen.Y - 5f);
                diamond.LineTo(screen.X + 5f, screen.Y);
                diamond.LineTo(screen.X, screen.Y + 5f);
                diamond.LineTo(screen.X - 5f, screen.Y);
                diamond.Close();
                canvas.DrawPath(diamond, strokePaint);
                break;
            }
            case SnapKind.Grid:
                canvas.DrawCircle(screen, 1.5f, dotPaint);
                break;
        }
    }

    private static void DrawSegment2D(
        SKCanvas canvas,
        ViewportTransform transform,
        Segment2D segment,
        SKPaint stroke)
    {
        var points = segment.Tessellate(0.05);
        if (points.Count < 2)
        {
            return;
        }

        using var path = new SKPath();
        for (var i = 0; i < points.Count; i++)
        {
            var pt = transform.ModelToScreen(points[i].X, points[i].Y);
            if (i == 0)
            {
                path.MoveTo(pt);
            }
            else
            {
                path.LineTo(pt);
            }
        }

        canvas.DrawPath(path, stroke);
    }

    private static void DrawSectionPreview(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm)
    {
        var result = vm.CurrentSection;
        if (result is null || result.OuterContour.Count < 3)
        {
            return;
        }

        using var regionPath = new SKPath { FillType = SKPathFillType.EvenOdd };
        AppendContourToPath(regionPath, transform, result.OuterContour);
        if (result.IsHollow && result.InnerContour is { Count: >= 3 })
        {
            AppendContourToPath(regionPath, transform, result.InnerContour);
        }
        if (result.IsHollow && result.AdditionalInnerContours is { Count: > 0 } extraContours)
        {
            foreach (var extra in extraContours)
            {
                if (extra.Count >= 3)
                {
                    AppendContourToPath(regionPath, transform, extra);
                }
            }
        }

        using var hatchPaint = new SKPaint
        {
            Color = ColorAuxiliary,
            Style = SKPaintStyle.Fill,
            PathEffect = SectionHatchEffect,
            IsAntialias = true
        };
        canvas.Save();
        canvas.ClipPath(regionPath, SKClipOperation.Intersect, antialias: false);
        var hatchBounds = regionPath.Bounds;
        hatchBounds.Inflate(4f, 4f);
        canvas.DrawRect(hatchBounds, hatchPaint);
        canvas.Restore();

        using var solidOutlinePaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            StrokeWidth = 1.2f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };

        DrawContourPolyline(canvas, transform, result.OuterContour, solidOutlinePaint, fill: null);
        if (result.IsHollow && result.InnerContour is { Count: >= 3 })
        {
            DrawContourPolyline(canvas, transform, result.InnerContour, solidOutlinePaint, fill: null);
        }
        if (result.IsHollow && result.AdditionalInnerContours is { Count: > 0 } extraStrokes)
        {
            foreach (var extra in extraStrokes)
            {
                if (extra.Count >= 3)
                {
                    DrawContourPolyline(canvas, transform, extra, solidOutlinePaint, fill: null);
                }
            }
        }

        DrawSectionDimensions(canvas, transform, result.OuterContour);

        if (result.Warnings.Count > 0)
        {
            var y = 16f;
            foreach (var warning in result.Warnings.Take(2))
            {
                DrawTextWithHalo(canvas, $"! {warning}", 8f, y, ColorWarning);
                y += 15f;
            }
        }
    }

    private static void DrawSectionDimensions(
        SKCanvas canvas,
        ViewportTransform transform,
        IReadOnlyList<Point2D> outerContour)
    {
        var minY = outerContour.Min(p => p.X);
        var maxY = outerContour.Max(p => p.X);
        var minZ = outerContour.Min(p => p.Y);
        var maxZ = outerContour.Max(p => p.Y);

        var widthMm = maxY - minY;
        var heightMm = maxZ - minZ;

        var left = transform.ModelToScreenX(minY);
        var right = transform.ModelToScreenX(maxY);
        var top = transform.ModelToScreenY(maxZ);
        var bottom = transform.ModelToScreenY(minZ);

        using var dimLinePaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var tickFillPaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        // Width dimension below contour
        if (right - left >= 8f)
        {
            var dimY = bottom + 16f;
            canvas.DrawLine(left, bottom + 3f, left, dimY + 4f, dimLinePaint);
            canvas.DrawLine(right, bottom + 3f, right, dimY + 4f, dimLinePaint);
            canvas.DrawLine(left, dimY, right, dimY, dimLinePaint);

            DrawDimensionArrow(canvas, left, dimY, dx: 1f, dy: 0f, tickFillPaint);
            DrawDimensionArrow(canvas, right, dimY, dx: -1f, dy: 0f, tickFillPaint);

            var widthText = string.Create(CultureInfo.InvariantCulture, $"{widthMm:F1} mm");
            using var measurePaint = new SKPaint(UiFont12);
            var textWidth = measurePaint.MeasureText(widthText);
            DrawTextWithHalo(canvas, widthText, (left + right - textWidth) * 0.5f, dimY + 13f, ColorFuselageOutline);
        }

        // Height dimension to the right of contour
        if (bottom - top >= 8f)
        {
            var dimX = right + 16f;
            canvas.DrawLine(right + 3f, top, dimX + 4f, top, dimLinePaint);
            canvas.DrawLine(right + 3f, bottom, dimX + 4f, bottom, dimLinePaint);
            canvas.DrawLine(dimX, top, dimX, bottom, dimLinePaint);

            DrawDimensionArrow(canvas, dimX, top, dx: 0f, dy: 1f, tickFillPaint);
            DrawDimensionArrow(canvas, dimX, bottom, dx: 0f, dy: -1f, tickFillPaint);

            var heightText = string.Create(CultureInfo.InvariantCulture, $"{heightMm:F1} mm");
            DrawTextWithHalo(canvas, heightText, dimX + 5f, (top + bottom) * 0.5f + 4f, ColorFuselageOutline);
        }
    }

    private static void DrawDimensionArrow(SKCanvas canvas, float tipX, float tipY, float dx, float dy, SKPaint fill)
    {
        const float len = 5f;
        const float halfW = 2f;
        var baseX = tipX + dx * len;
        var baseY = tipY + dy * len;
        var px = -dy * halfW;
        var py = dx * halfW;

        using var path = new SKPath();
        path.MoveTo(tipX, tipY);
        path.LineTo(baseX + px, baseY + py);
        path.LineTo(baseX - px, baseY - py);
        path.Close();
        canvas.DrawPath(path, fill);
    }

    private static void AppendContourToPath(SKPath path, ViewportTransform transform, IReadOnlyList<Point2D> contour)
    {
        for (var i = 0; i < contour.Count; i++)
        {
            var pt = transform.ModelToScreen(contour[i].X, contour[i].Y);
            if (i == 0)
            {
                path.MoveTo(pt);
            }
            else
            {
                path.LineTo(pt);
            }
        }
        path.Close();
    }

    private static void DrawContourPolyline(
        SKCanvas canvas,
        ViewportTransform transform,
        IReadOnlyList<Point2D> contour,
        SKPaint? stroke,
        SKPaint? fill)
    {
        if (contour.Count < 2)
        {
            return;
        }

        using var path = new SKPath();
        AppendContourToPath(path, transform, contour);

        if (fill is not null)
        {
            canvas.DrawPath(path, fill);
        }

        if (stroke is not null)
        {
            canvas.DrawPath(path, stroke);
        }
    }

    private void DrawControlPoints(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        using var normalFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var normalBorder = new SKPaint { Color = ColorFuselageOutline, StrokeWidth = 1f, Style = SKPaintStyle.Stroke, IsAntialias = false };
        using var hoverFill = new SKPaint { Color = ColorHoverHighlight, Style = SKPaintStyle.Fill };
        using var accentBorder = new SKPaint { Color = ColorSelectionPreview, StrokeWidth = 2f, Style = SKPaintStyle.Stroke, IsAntialias = false };

        foreach (var cp in vm.ControlPoints)
        {
            var projected = ViewProjection.Project(cp.Position, viewPlane);
            var screen = transform.ModelToScreen(projected.X, projected.Y);

            var isDragging = string.Equals(_draggingPointId, cp.Id, StringComparison.Ordinal);
            var isSelected = string.Equals(vm.SelectedControlPointId, cp.Id, StringComparison.Ordinal);
            var isHovered = string.Equals(_hoveredPointId, cp.Id, StringComparison.Ordinal);

            var fillPaint = isHovered && !(isDragging || isSelected) ? hoverFill : normalFill;
            var borderPaint = (isDragging || isSelected || isHovered) ? accentBorder : normalBorder;

            DrawSquareGrip(canvas, screen, fillPaint, borderPaint);

            if (isDragging || isSelected || isHovered)
            {
                DrawTextWithHalo(canvas, cp.Label, screen.X + 7f, screen.Y - 6f, ColorFuselageOutline);
            }
        }
    }

    private void DrawViewportCornerBadge(
        SKCanvas canvas,
        float heightDip,
        float dpiScaleX,
        float dpiScaleY,
        double gridStepMm)
    {
        var (axisU, axisV) = Mode switch
        {
            CadViewportMode.TopXY => ("X", "Y"),
            CadViewportMode.SideXZ => ("X", "Z"),
            CadViewportMode.FrontYZ => ("Y", "Z"),
            CadViewportMode.Section => ("Y", "Z"),
            _ => ("U", "V")
        };

        var ox = AlignToDevicePixel(14f, dpiScaleX);
        var oy = AlignToDevicePixel(heightDip - 12f, dpiScaleY);
        const float axisLen = 20f;

        using var axisPaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var arrowPaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        // Horizontal axis (+U ->)
        var endX = ox + axisLen;
        canvas.DrawLine(ox, oy, endX, oy, axisPaint);
        DrawDimensionArrow(canvas, endX, oy, dx: -1f, dy: 0f, arrowPaint);
        DrawTextWithHalo(canvas, axisU, endX + 3f, oy + 4f, ColorFuselageOutline);

        // Vertical axis (+V ^)
        var endY = oy - axisLen;
        canvas.DrawLine(ox, oy, ox, endY, axisPaint);
        DrawDimensionArrow(canvas, ox, endY, dx: 0f, dy: 1f, arrowPaint);
        DrawTextWithHalo(canvas, axisV, ox - 3f, endY - 3f, ColorFuselageOutline);

        var gridLabel = string.Create(CultureInfo.InvariantCulture, $"グリッド {gridStepMm:0.##} mm");
        DrawTextWithHalo(canvas, gridLabel, ox + axisLen + 18f, oy + 4f, ColorFuselageOutline);
    }

    private static void DrawTextWithHalo(SKCanvas canvas, string text, float x, float y, SKColor textColor)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        using var haloPaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3f,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = false
        };
        using var fillPaint = new SKPaint
        {
            Color = textColor,
            Style = SKPaintStyle.Fill,
            IsAntialias = false
        };

        canvas.DrawText(text, x, y, UiFont12, haloPaint);
        canvas.DrawText(text, x, y, UiFont12, fillPaint);
    }

    private static (double MinorStepMm, int MajorMultiplier) ChooseGridStepMm(float scalePxPerMm)
    {
        (double Step, int MajorMult)[] candidates =
        [
            (1.0, 10),
            (2.0, 5),
            (5.0, 2),
            (10.0, 10),
            (20.0, 5),
            (50.0, 2),
            (100.0, 10),
            (200.0, 5),
            (500.0, 2)
        ];

        foreach (var candidate in candidates)
        {
            if (candidate.Step * scalePxPerMm >= 16.0)
            {
                return candidate;
            }
        }

        return (500.0, 2);
    }

    private EditableControlPoint? HitTestControlPoint(Point mouseDip, ViewportTransform transform, ViewPlane viewPlane)
    {
        if (ViewModel is null)
        {
            return null;
        }

        EditableControlPoint? best = null;
        var bestDistSq = HandleHitRadiusDip * HandleHitRadiusDip;

        foreach (var cp in ViewModel.ControlPoints)
        {
            var proj = ViewProjection.Project(cp.Position, viewPlane);
            var screen = transform.ModelToScreen(proj.X, proj.Y);
            var dx = (float)mouseDip.X - screen.X;
            var dy = (float)mouseDip.Y - screen.Y;
            var distSq = dx * dx + dy * dy;
            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                best = cp;
            }
        }

        return best;
    }

    private CustomPart? HitTestCustomPart(Point mouseDip, ViewportTransform transform, ViewPlane viewPlane)
    {
        if (ViewModel is null)
        {
            return null;
        }

        CustomPart? bestPart = null;
        var bestDistSq = SegmentHitRadiusDip * SegmentHitRadiusDip;
        var px = (float)mouseDip.X;
        var py = (float)mouseDip.Y;

        foreach (var part in ViewModel.Project.Parts.OfType<CustomPart>())
        {
            if (part.Plane != viewPlane)
            {
                continue;
            }

            foreach (var seg in part.Segments)
            {
                var pts = seg.Tessellate(0.05);
                if (pts.Count < 2)
                {
                    continue;
                }

                var prev = transform.ModelToScreen(pts[0].X, pts[0].Y);
                for (var i = 1; i < pts.Count; i++)
                {
                    var curr = transform.ModelToScreen(pts[i].X, pts[i].Y);
                    var distSq = PointToSegmentDistanceSq(px, py, prev.X, prev.Y, curr.X, curr.Y);
                    if (distSq <= bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestPart = part;
                    }
                    prev = curr;
                }
            }
        }

        return bestPart;
    }

    private static float PointToSegmentDistanceSq(float px, float py, float ax, float ay, float bx, float by)
    {
        var abx = bx - ax;
        var aby = by - ay;
        var lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-6f)
        {
            var dx = px - ax;
            var dy = py - ay;
            return dx * dx + dy * dy;
        }

        var t = Math.Clamp(((px - ax) * abx + (py - ay) * aby) / lenSq, 0f, 1f);
        var projX = ax + t * abx;
        var projY = ay + t * aby;
        var dpx = px - projX;
        var dpy = py - projY;
        return dpx * dpx + dpy * dpy;
    }

    private static IReadOnlyList<Segment2D> GetExistingSegmentsForPlane(MainWindowViewModel vm, ViewPlane viewPlane) =>
        vm.Project.Parts
            .OfType<CustomPart>()
            .Where(p => p.Plane == viewPlane)
            .SelectMany(p => p.Segments)
            .ToArray();

    private static SnapResult SnapModelPoint(
        MainWindowViewModel vm,
        Point2D modelPt,
        float scalePxPerMm,
        IReadOnlyList<Segment2D> existingSegments)
    {
        var effectiveOptions = vm.SnapOptions with
        {
            SnapRadiusMm = Math.Max(vm.SnapOptions.SnapRadiusMm, 10.0 / Math.Max(scalePxPerMm, 0.05))
        };
        return SnapEngine.SnapPoint(modelPt, effectiveOptions, existingSegments);
    }

    private static bool TryCreateArcFromThreePoints(
        Point2D pStart,
        Point2D pEnd,
        Point2D pThrough,
        out ArcSegment2D? arc)
    {
        arc = null;

        var bx = pThrough.X - pStart.X;
        var by = pThrough.Y - pStart.Y;
        var cx = pEnd.X - pStart.X;
        var cy = pEnd.Y - pStart.Y;

        var lenAB = Math.Sqrt(bx * bx + by * by);
        var lenAC = Math.Sqrt(cx * cx + cy * cy);
        var lenBC = pThrough.DistanceTo(pEnd);
        var maxEdge = Math.Max(lenAB, Math.Max(lenAC, lenBC));
        if (maxEdge <= 1e-6 || lenAB <= 1e-6 || lenAC <= 1e-6 || lenBC <= 1e-6)
        {
            return false;
        }

        var cross = bx * cy - by * cx;
        var d = 2.0 * cross;
        if (Math.Abs(cross) <= 1e-6 * maxEdge * maxEdge)
        {
            return false;
        }

        var bSq = bx * bx + by * by;
        var cSq = cx * cx + cy * cy;

        var ux = (bSq * cy - cSq * by) / d;
        var uy = (bx * cSq - cx * bSq) / d;

        var center = new Point2D(pStart.X + ux, pStart.Y + uy);
        var radius = Math.Sqrt(ux * ux + uy * uy);
        if (!double.IsFinite(radius) || radius <= 1e-6 || radius > 1e7)
        {
            return false;
        }

        var startAngle = Math.Atan2(pStart.Y - center.Y, pStart.X - center.X);
        var throughAngle = Math.Atan2(pThrough.Y - center.Y, pThrough.X - center.X);
        var endAngle = Math.Atan2(pEnd.Y - center.Y, pEnd.X - center.X);

        const double twoPi = 2.0 * Math.PI;
        var dThrough = PositiveMod(throughAngle - startAngle, twoPi);
        var dEnd = PositiveMod(endAngle - startAngle, twoPi);
        if (dEnd <= 1e-9 || dEnd >= twoPi - 1e-9)
        {
            return false;
        }

        var sweep = dThrough < dEnd ? dEnd : dEnd - twoPi;
        if (Math.Abs(sweep) <= 1e-6 || Math.Abs(sweep) > twoPi + 1e-9)
        {
            return false;
        }

        arc = new ArcSegment2D(center, radius, startAngle, sweep);
        arc.Validate();
        return true;
    }

    private static double PositiveMod(double value, double modulus)
    {
        var result = value % modulus;
        if (result < 0.0)
        {
            result += modulus;
        }

        return result >= modulus ? 0.0 : result;
    }

    private void ReleaseMouseCaptureIntentionally()
    {
        if (!SkCanvas.IsMouseCaptured)
        {
            return;
        }

        _isReleasingCaptureIntentionally = true;
        try
        {
            SkCanvas.ReleaseMouseCapture();
        }
        finally
        {
            _isReleasingCaptureIntentionally = false;
        }
    }

    private void UpdateHoverCursor()
    {
        if (_isPanning || Keyboard.IsKeyDown(Key.Space))
        {
            SkCanvas.Cursor = Cursors.SizeAll;
            return;
        }

        if (ViewModel?.ActiveTool == CadToolMode.Select)
        {
            if (_hoveredPointId is not null)
            {
                SkCanvas.Cursor = Cursors.SizeAll;
                return;
            }

            if (_hoveredCustomPartId is not null)
            {
                SkCanvas.Cursor = Cursors.Hand;
                return;
            }
        }

        SkCanvas.Cursor = Cursors.Cross;
    }

    private void CancelAllInteractions(bool notifyRedraw = true)
    {
        var wasDragging = _draggingPointId is not null;
        var wasDrawing = _drawPoints.Count > 0 || _drawPreviewPoint.HasValue || _directDimensionInput.Length > 0;
        var wasPanning = _isPanning;
        var hadSnap = _currentSnapResult is not null;

        _draggingPointId = null;
        _isDragThresholdExceeded = false;
        _isPanning = false;
        _drawPoints.Clear();
        _drawPreviewPoint = null;
        _currentSnapResult = null;
        _directDimensionInput = string.Empty;

        ReleaseMouseCaptureIntentionally();

        if (wasDragging)
        {
            ViewModel?.CancelPendingDrag();
        }

        if (wasDragging || wasDrawing || wasPanning || hadSnap)
        {
            UpdateHoverCursor();
            ViewModel?.SetConstraintHint(null);
            if (notifyRedraw)
            {
                Redraw();
            }
        }
    }

    private void FinishDrawingStroke(bool notifyRedraw = true)
    {
        if (_drawPoints.Count == 0 && !_drawPreviewPoint.HasValue && _directDimensionInput.Length == 0)
        {
            return;
        }

        _drawPoints.Clear();
        _drawPreviewPoint = null;
        _currentSnapResult = null;
        _directDimensionInput = string.Empty;

        if (ViewModel is not null && TryGetViewPlane() is { } viewPlane)
        {
            var idleHint = ViewModel.ActiveTool switch
            {
                CadToolMode.DrawLine => "直線: 始点をクリック",
                CadToolMode.DrawArc => "円弧: 始点をクリック",
                CadToolMode.DrawBezier => "ベジェ: 始点をクリック",
                _ => null
            };
            ViewModel.SetConstraintHint(idleHint is not null ? viewPlane : null, idleHint);
        }

        if (notifyRedraw)
        {
            Redraw();
        }
    }

    private void ActivateViewport()
    {
        if (ViewModel is null)
        {
            return;
        }

        var key = string.IsNullOrEmpty(ViewportKey) ? Mode.ToString() : ViewportKey;
        ViewModel.ActiveViewportKey = key;
        SkCanvas.Focus();
    }

    private void BeginPanning(Point mouseDip, MouseButton button)
    {
        _isPanning = true;
        _panButton = button;
        _lastPanMouseDip = mouseDip;
        SkCanvas.Cursor = Cursors.SizeAll;
        SkCanvas.CaptureMouse();
    }

    private void SkCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _draggingPointId is not null)
        {
            return;
        }

        ActivateViewport();

        if (e.ClickCount == 2)
        {
            ResetView();
            e.Handled = true;
            return;
        }

        BeginPanning(e.GetPosition(SkCanvas), MouseButton.Middle);
        e.Handled = true;
    }

    private void SkCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_isPanning || _panButton != MouseButton.Middle)
        {
            return;
        }

        _isPanning = false;
        ReleaseMouseCaptureIntentionally();
        UpdateHoverCursor();
        e.Handled = true;
    }

    private void SkCanvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_drawPoints.Count > 0 || _drawPreviewPoint.HasValue)
        {
            _suppressNextContextMenu = true;
            FinishDrawingStroke();
            e.Handled = true;
        }
    }

    private void SkCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is null || _isPanning)
        {
            return;
        }

        ActivateViewport();

        if (Keyboard.IsKeyDown(Key.Space) && _draggingPointId is null)
        {
            BeginPanning(e.GetPosition(SkCanvas), MouseButton.Left);
            e.Handled = true;
            return;
        }

        if (TryGetViewPlane() is not { } viewPlane)
        {
            return;
        }

        var pos = e.GetPosition(SkCanvas);
        var transform = ComputeTransform((float)SkCanvas.ActualWidth, (float)SkCanvas.ActualHeight);
        var modelPt = transform.ScreenToModel((float)pos.X, (float)pos.Y);

        if (ViewModel.ActiveTool == CadToolMode.Select)
        {
            var hitPoint = HitTestControlPoint(pos, transform, viewPlane);
            if (hitPoint is not null)
            {
                var proj = ViewProjection.Project(hitPoint.Position, viewPlane);
                _draggingPointId = hitPoint.Id;
                _isDragThresholdExceeded = false;
                _dragStartMouseDip = pos;
                _dragGrabOffsetModel = new Point2D(proj.X - modelPt.X, proj.Y - modelPt.Y);
                _dragOriginModelPos = proj;

                ViewModel.SelectedControlPointId = hitPoint.Id;
                ViewModel.SetConstraintHint(viewPlane, hitPoint.Label);
                SkCanvas.CaptureMouse();
                Redraw();
                return;
            }

            var hitPart = HitTestCustomPart(pos, transform, viewPlane);
            if (hitPart is not null)
            {
                ViewModel.SelectedControlPointId = null;
                ViewModel.SelectedPart = hitPart;
                Redraw();
                return;
            }

            ViewModel.SelectedControlPointId = null;
            if (ViewModel.SelectedPart is CustomPart)
            {
                ViewModel.SelectedPart = null;
            }
            Redraw();
            return;
        }

        var existingSegments = GetExistingSegmentsForPlane(ViewModel, viewPlane);
        var snap = SnapModelPoint(ViewModel, modelPt, transform.Scale, existingSegments);
        _currentSnapResult = snap;
        var pt = snap.Point;
        ViewModel.UpdateCursorCoordinates(viewPlane, pt);

        switch (ViewModel.ActiveTool)
        {
            case CadToolMode.DrawLine:
                if (_drawPoints.Count == 0)
                {
                    _directDimensionInput = string.Empty;
                    _drawPoints.Add(pt);
                    _drawPreviewPoint = pt;
                    ViewModel.SetConstraintHint(viewPlane, "直線: 次の点をクリック、または長さ(mm)を入力してEnter (右クリックで終了)");
                }
                else
                {
                    CommitLinePoint(viewPlane, pt, clearDirectInput: true);
                }
                break;

            case CadToolMode.DrawArc:
                if (_drawPoints.Count == 0)
                {
                    _directDimensionInput = string.Empty;
                    _drawPoints.Add(pt);
                    _drawPreviewPoint = pt;
                    ViewModel.SetConstraintHint(viewPlane, "円弧 (1/3): 終点をクリック");
                }
                else if (_drawPoints.Count == 1)
                {
                    if (_drawPoints[0].DistanceTo(pt) > 1e-6)
                    {
                        _directDimensionInput = string.Empty;
                        _drawPoints.Add(pt);
                        _drawPreviewPoint = pt;
                        ViewModel.SetConstraintHint(viewPlane, "円弧 (2/3): 通過点をクリック、または半径(mm)を入力してEnter");
                    }
                }
                else
                {
                    CommitArcWithReference(viewPlane, pt, clearDirectInput: true);
                }
                break;

            case CadToolMode.DrawBezier:
                _drawPoints.Add(pt);
                _drawPreviewPoint = pt;
                if (_drawPoints.Count == 1)
                {
                    ViewModel.SetConstraintHint(viewPlane, "ベジェ (1/4): 制御点1をクリック");
                }
                else if (_drawPoints.Count == 2)
                {
                    ViewModel.SetConstraintHint(viewPlane, "ベジェ (2/4): 制御点2をクリック");
                }
                else if (_drawPoints.Count == 3)
                {
                    ViewModel.SetConstraintHint(viewPlane, "ベジェ (3/4): 終点をクリック");
                }
                else
                {
                    var bez = new CubicBezierSegment2D(_drawPoints[0], _drawPoints[1], _drawPoints[2], _drawPoints[3]);
                    var polyLen = bez.P0.DistanceTo(bez.P1) + bez.P1.DistanceTo(bez.P2) + bez.P2.DistanceTo(bez.P3);
                    var added = true;
                    var hasOpenLoopWarning = false;
                    if (polyLen > 1e-6)
                    {
                        added = TryAddDrawnSegment(viewPlane, bez, out hasOpenLoopWarning);
                    }

                    if (added)
                    {
                        _drawPoints.Clear();
                        _drawPreviewPoint = null;
                        var hint = hasOpenLoopWarning
                            ? "ベジェ: 始点をクリック (未閉合・継続作図中)"
                            : "ベジェ: 始点をクリック";
                        ViewModel.SetConstraintHint(viewPlane, hint);
                    }
                }
                break;
        }

        Redraw();
    }

    private bool TryAddDrawnSegment(ViewPlane viewPlane, Segment2D segment, out bool hasOpenLoopWarning)
    {
        hasOpenLoopWarning = false;
        if (ViewModel is null)
        {
            return false;
        }

        try
        {
            ViewModel.AddSegmentToSelectedOrNewCustomPart(viewPlane, segment);
            hasOpenLoopWarning = ViewModel.StatusConstraintText.StartsWith("警告:", StringComparison.Ordinal);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            HandleDrawSegmentError(viewPlane, ex);
            return false;
        }
    }

    private void HandleDrawSegmentError(ViewPlane viewPlane, Exception ex)
    {
        _drawPoints.Clear();
        _drawPreviewPoint = null;
        _currentSnapResult = null;
        _directDimensionInput = string.Empty;
        ViewModel?.SetConstraintHint(viewPlane, $"作図エラー: {ex.Message}");
    }

    private bool TryGetEffectiveDimensionMm(MainWindowViewModel vm, out double dimensionMm, out bool hasSpecifiedText)
    {
        dimensionMm = 0.0;
        if (_directDimensionInput.Length > 0)
        {
            hasSpecifiedText = true;
            return double.TryParse(_directDimensionInput, NumberStyles.Float, CultureInfo.InvariantCulture, out dimensionMm)
                   && double.IsFinite(dimensionMm)
                   && dimensionMm > 1e-6;
        }

        if (!string.IsNullOrWhiteSpace(vm.DrawDimensionInputText))
        {
            hasSpecifiedText = true;
            return vm.TryGetDrawDimensionMm(out dimensionMm);
        }

        hasSpecifiedText = false;
        return false;
    }

    private bool TryResolveLineEndpoint(
        MainWindowViewModel vm,
        Point2D start,
        Point2D rawTarget,
        bool constrainOrtho,
        out Point2D resolvedEnd,
        out string? errorMessage)
    {
        errorMessage = null;
        if (TryGetEffectiveDimensionMm(vm, out var lengthMm, out var hasSpecifiedText))
        {
            return DrawingGeometryHelper.TryComputeEndpointAtLength(
                start,
                rawTarget,
                lengthMm,
                constrainOrtho,
                out resolvedEnd,
                out errorMessage);
        }

        if (hasSpecifiedText)
        {
            resolvedEnd = start;
            errorMessage = "長さは 0 より大きい数値を入力してください";
            return false;
        }

        if (constrainOrtho)
        {
            var dx = Math.Abs(rawTarget.X - start.X);
            var dy = Math.Abs(rawTarget.Y - start.Y);
            resolvedEnd = dx >= dy
                ? new Point2D(rawTarget.X, start.Y)
                : new Point2D(start.X, rawTarget.Y);
            return true;
        }

        resolvedEnd = rawTarget;
        return true;
    }

    private bool TryResolveArcSegment(
        MainWindowViewModel vm,
        Point2D start,
        Point2D end,
        Point2D referencePoint,
        out ArcSegment2D? arc,
        out string? errorMessage)
    {
        arc = null;
        errorMessage = null;

        if (TryGetEffectiveDimensionMm(vm, out var radiusMm, out var hasSpecifiedText))
        {
            return DrawingGeometryHelper.TryCreateArcFromEndpointsAndRadius(
                start,
                end,
                referencePoint,
                radiusMm,
                out arc,
                out errorMessage);
        }

        if (hasSpecifiedText)
        {
            errorMessage = "半径は 0 より大きい数値を入力してください";
            return false;
        }

        if (TryCreateArcFromThreePoints(start, end, referencePoint, out arc) && arc is not null)
        {
            return true;
        }

        errorMessage = "同一直線上でない通過点をクリック";
        return false;
    }

    private void CommitLinePoint(ViewPlane viewPlane, Point2D rawTarget, bool clearDirectInput)
    {
        if (ViewModel is null || _drawPoints.Count == 0)
        {
            return;
        }

        var p0 = _drawPoints[^1];
        var isShiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (!TryResolveLineEndpoint(ViewModel, p0, rawTarget, isShiftDown, out var endPt, out var errorMessage))
        {
            ViewModel.SetConstraintHint(viewPlane, $"直線: {errorMessage}");
            return;
        }

        var added = true;
        var hasOpenLoopWarning = false;
        if (p0.DistanceTo(endPt) > 1e-6)
        {
            added = TryAddDrawnSegment(viewPlane, new LineSegment2D(p0, endPt), out hasOpenLoopWarning);
        }

        if (added)
        {
            if (clearDirectInput)
            {
                _directDimensionInput = string.Empty;
            }

            _drawPoints.Clear();
            _drawPoints.Add(endPt);
            _drawPreviewPoint = endPt;
            var hint = hasOpenLoopWarning
                ? "直線: 次の点をクリック (未閉合・継続作図中)"
                : "直線: 次の点をクリック、または長さ(mm)を入力してEnter (右クリックで終了)";
            ViewModel.SetConstraintHint(viewPlane, hint);
        }
    }

    private void CommitArcWithReference(ViewPlane viewPlane, Point2D referencePoint, bool clearDirectInput)
    {
        if (ViewModel is null || _drawPoints.Count < 2)
        {
            return;
        }

        try
        {
            if (TryResolveArcSegment(ViewModel, _drawPoints[0], _drawPoints[1], referencePoint, out var arc, out var errorMessage) &&
                arc is not null)
            {
                if (TryAddDrawnSegment(viewPlane, arc, out var hasOpenLoopWarning))
                {
                    if (clearDirectInput)
                    {
                        _directDimensionInput = string.Empty;
                    }

                    _drawPoints.Clear();
                    _drawPreviewPoint = null;
                    var hint = hasOpenLoopWarning
                        ? "円弧: 始点をクリック (未閉合・継続作図中)"
                        : "円弧: 始点をクリック";
                    ViewModel.SetConstraintHint(viewPlane, hint);
                }
            }
            else if (!string.IsNullOrEmpty(errorMessage))
            {
                ViewModel.SetConstraintHint(viewPlane, $"円弧: {errorMessage}");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            HandleDrawSegmentError(viewPlane, ex);
        }
    }

    private bool IsAcceptingDirectDimensionInput() =>
        ViewModel is not null &&
        ((ViewModel.ActiveTool == CadToolMode.DrawLine && _drawPoints.Count > 0) ||
         (ViewModel.ActiveTool == CadToolMode.DrawArc && _drawPoints.Count == 2));

    private bool TryHandleDirectDimensionKey(Key key)
    {
        if (!IsAcceptingDirectDimensionInput() || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            return false;
        }

        char? ch = key switch
        {
            >= Key.D0 and <= Key.D9 => (char)('0' + (key - Key.D0)),
            >= Key.NumPad0 and <= Key.NumPad9 => (char)('0' + (key - Key.NumPad0)),
            Key.OemPeriod or Key.Decimal => '.',
            _ => null
        };

        if (ch is { } digit)
        {
            if (digit == '.' && _directDimensionInput.Contains('.'))
            {
                return true;
            }

            if (_directDimensionInput.Length < 12)
            {
                _directDimensionInput += digit;
            }

            UpdateDirectDimensionHint();
            Redraw();
            return true;
        }

        if (key == Key.Back && _directDimensionInput.Length > 0)
        {
            _directDimensionInput = _directDimensionInput[..^1];
            UpdateDirectDimensionHint();
            Redraw();
            return true;
        }

        return false;
    }

    private void UpdateDirectDimensionHint()
    {
        if (ViewModel is null || TryGetViewPlane() is not { } viewPlane)
        {
            return;
        }

        if (ViewModel.ActiveTool == CadToolMode.DrawLine)
        {
            var hint = _directDimensionInput.Length > 0
                ? $"直線: 長さ入力 = {_directDimensionInput} mm (Enterで確定, Escでクリア)"
                : "直線: 次の点をクリック、または長さ(mm)を入力してEnter (右クリックで終了)";
            ViewModel.SetConstraintHint(viewPlane, hint);
        }
        else if (ViewModel.ActiveTool == CadToolMode.DrawArc)
        {
            var hint = _directDimensionInput.Length > 0
                ? $"円弧: 半径入力 = {_directDimensionInput} mm (Enterで確定, Escでクリア)"
                : "円弧 (2/3): 通過点をクリック、または半径(mm)を入力してEnter";
            ViewModel.SetConstraintHint(viewPlane, hint);
        }
    }

    private void SkCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(SkCanvas);
        var transform = ComputeTransform((float)SkCanvas.ActualWidth, (float)SkCanvas.ActualHeight);

        var panButtonPressed = (_panButton == MouseButton.Middle && e.MiddleButton == MouseButtonState.Pressed) ||
                               (_panButton == MouseButton.Left && e.LeftButton == MouseButtonState.Pressed);
        if (_isPanning && panButtonPressed)
        {
            var dx = pos.X - _lastPanMouseDip.X;
            var dy = pos.Y - _lastPanMouseDip.Y;
            var deltaU = -dx / transform.Scale;
            var deltaV = dy / transform.Scale;

            if (TryGetActiveSync(out var sync, out var syncPlane))
            {
                var (curU, curV) = sync.GetPanForPlane(syncPlane);
                sync.SetZoomAndPanForPlane(syncPlane, sync.ZoomFactor, curU + deltaU, curV + deltaV, source: this);
            }
            else
            {
                _panOffsetU += deltaU;
                _panOffsetV += deltaV;
            }

            _lastPanMouseDip = pos;
            Redraw();
            return;
        }

        if (ViewModel is null || TryGetViewPlane() is not { } viewPlane)
        {
            return;
        }

        var modelPt = transform.ScreenToModel((float)pos.X, (float)pos.Y);

        if (ViewModel.ActiveTool != CadToolMode.Select)
        {
            var existingSegments = GetExistingSegmentsForPlane(ViewModel, viewPlane);
            var snap = SnapModelPoint(ViewModel, modelPt, transform.Scale, existingSegments);
            _currentSnapResult = snap;
            _drawPreviewPoint = snap.Point;
            ViewModel.UpdateCursorCoordinates(viewPlane, snap.Point);
            UpdateHoverCursor();
            Redraw();
            return;
        }

        _drawPreviewPoint = null;

        if (_draggingPointId is not null && e.LeftButton == MouseButtonState.Pressed)
        {
            if (!ViewModel.ControlPoints.Any(cp => string.Equals(cp.Id, _draggingPointId, StringComparison.Ordinal)))
            {
                CancelAllInteractions();
                return;
            }

            if (!_isDragThresholdExceeded)
            {
                if (Math.Abs(pos.X - _dragStartMouseDip.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(pos.Y - _dragStartMouseDip.Y) < SystemParameters.MinimumVerticalDragDistance)
                {
                    return;
                }

                _isDragThresholdExceeded = true;
            }

            var rawTarget = new Point2D(
                modelPt.X + _dragGrabOffsetModel.X,
                modelPt.Y + _dragGrabOffsetModel.Y);

            var existingSegments = GetExistingSegmentsForPlane(ViewModel, viewPlane);
            var snap = SnapModelPoint(ViewModel, rawTarget, transform.Scale, existingSegments);
            _currentSnapResult = snap;
            var target = snap.Point;

            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                var dx = Math.Abs(target.X - _dragOriginModelPos.X);
                var dy = Math.Abs(target.Y - _dragOriginModelPos.Y);
                target = dx >= dy
                    ? new Point2D(target.X, _dragOriginModelPos.Y)
                    : new Point2D(_dragOriginModelPos.X, target.Y);
            }

            ViewModel.UpdateCursorCoordinates(viewPlane, target);
            ViewModel.PreviewDragControlPoint(viewPlane, _draggingPointId, target);
            return;
        }

        _currentSnapResult = null;
        ViewModel.UpdateCursorCoordinates(viewPlane, modelPt);

        var hitPoint = HitTestControlPoint(pos, transform, viewPlane);
        var nextHoverPoint = hitPoint?.Id;
        var nextHoverPart = nextHoverPoint is null
            ? HitTestCustomPart(pos, transform, viewPlane)?.Id
            : null;

        if (!string.Equals(_hoveredPointId, nextHoverPoint, StringComparison.Ordinal) ||
            _hoveredCustomPartId != nextHoverPart)
        {
            _hoveredPointId = nextHoverPoint;
            _hoveredCustomPartId = nextHoverPart;
            UpdateHoverCursor();
            Redraw();
        }
        else
        {
            UpdateHoverCursor();
        }
    }

    private void SkCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning && _panButton == MouseButton.Left)
        {
            _isPanning = false;
            ReleaseMouseCaptureIntentionally();
            UpdateHoverCursor();
            e.Handled = true;
            return;
        }

        if (_draggingPointId is null)
        {
            return;
        }

        var committed = _isDragThresholdExceeded;
        _draggingPointId = null;
        _isDragThresholdExceeded = false;
        _currentSnapResult = null;
        ReleaseMouseCaptureIntentionally();

        if (committed)
        {
            ViewModel?.CommitPendingDrag();
        }
        else
        {
            ViewModel?.CancelPendingDrag();
        }

        ViewModel?.SetConstraintHint(null);
        UpdateHoverCursor();
        Redraw();
    }

    private void SkCanvas_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isReleasingCaptureIntentionally)
        {
            return;
        }

        CancelAllInteractions();
    }

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TryHandleDirectDimensionKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.LeftShift:
            case Key.RightShift:
                if (ViewModel?.ActiveTool == CadToolMode.DrawLine && _drawPoints.Count > 0)
                {
                    Redraw();
                }
                break;

            case Key.Space:
                if (_draggingPointId is null && !_isPanning)
                {
                    SkCanvas.Cursor = Cursors.SizeAll;
                }
                break;

            case Key.Home:
                ResetView();
                e.Handled = true;
                break;

            case Key.Enter:
                if (ViewModel is not null && TryGetViewPlane() is { } enterPlane)
                {
                    if (ViewModel.ActiveTool == CadToolMode.DrawLine && _drawPoints.Count > 0)
                    {
                        if (TryGetEffectiveDimensionMm(ViewModel, out _, out var hasSpecifiedText) || hasSpecifiedText)
                        {
                            var refPt = _drawPreviewPoint ?? _drawPoints[^1];
                            CommitLinePoint(enterPlane, refPt, clearDirectInput: true);
                            Redraw();
                        }
                        else
                        {
                            FinishDrawingStroke();
                        }

                        e.Handled = true;
                    }
                    else if (ViewModel.ActiveTool == CadToolMode.DrawArc && _drawPoints.Count == 2)
                    {
                        if (TryGetEffectiveDimensionMm(ViewModel, out _, out var hasSpecifiedText) || hasSpecifiedText)
                        {
                            var refPt = _drawPreviewPoint ?? _drawPoints[1];
                            CommitArcWithReference(enterPlane, refPt, clearDirectInput: true);
                            Redraw();
                            e.Handled = true;
                        }
                    }
                }
                break;

            case Key.Escape:
                if (_draggingPointId is not null || _isPanning)
                {
                    CancelAllInteractions();
                    e.Handled = true;
                }
                else if (_directDimensionInput.Length > 0)
                {
                    _directDimensionInput = string.Empty;
                    UpdateDirectDimensionHint();
                    Redraw();
                    e.Handled = true;
                }
                else if (_drawPoints.Count > 0)
                {
                    // Stage 1 Esc: cancel active drawing points while keeping current tool
                    FinishDrawingStroke();
                    e.Handled = true;
                }
                else if (ViewModel is not null && ViewModel.ActiveTool != CadToolMode.Select)
                {
                    // Stage 2 Esc: return to Select tool
                    ViewModel.ActiveTool = CadToolMode.Select;
                    ViewModel.SetConstraintHint(null);
                    e.Handled = true;
                }
                break;
        }
    }

    private void UserControl_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && !_isPanning)
        {
            UpdateHoverCursor();
        }
        else if (e.Key is Key.LeftShift or Key.RightShift &&
                 ViewModel?.ActiveTool == CadToolMode.DrawLine &&
                 _drawPoints.Count > 0)
        {
            Redraw();
        }
    }

    private void SkCanvas_MouseLeave(object sender, MouseEventArgs e)
    {
        var needsRedraw = false;
        if (_draggingPointId is null && (_hoveredPointId is not null || _hoveredCustomPartId is not null))
        {
            _hoveredPointId = null;
            _hoveredCustomPartId = null;
            needsRedraw = true;
        }

        if (_drawPoints.Count == 0 && (_currentSnapResult is not null || _drawPreviewPoint.HasValue))
        {
            _currentSnapResult = null;
            _drawPreviewPoint = null;
            needsRedraw = true;
        }

        if (needsRedraw)
        {
            Redraw();
        }
    }

    private void SkCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var widthDip = (float)SkCanvas.ActualWidth;
        var heightDip = (float)SkCanvas.ActualHeight;
        if (widthDip <= 1f || heightDip <= 1f)
        {
            return;
        }

        var pos = e.GetPosition(SkCanvas);

        var beforeTransform = ComputeTransform(widthDip, heightDip);
        var beforeModel = beforeTransform.ScreenToModel((float)pos.X, (float)pos.Y);

        var factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;

        if (TryGetActiveSync(out var sync, out var syncPlane))
        {
            var prevZoom = sync.ZoomFactor;
            var nextZoom = Math.Clamp(prevZoom * factor, MinZoomFactor, MaxZoomFactor);
            var newScale = beforeTransform.Scale * (float)(nextZoom / prevZoom);
            var afterModelX = beforeTransform.CenterModelU + ((float)pos.X - beforeTransform.OriginScreenX) / newScale;
            var afterModelY = beforeTransform.CenterModelV - ((float)pos.Y - beforeTransform.OriginScreenY) / newScale;
            var (curU, curV) = sync.GetPanForPlane(syncPlane);
            sync.SetZoomAndPanForPlane(
                syncPlane,
                nextZoom,
                curU + (beforeModel.X - afterModelX),
                curV + (beforeModel.Y - afterModelY),
                source: this);
        }
        else
        {
            _zoomFactor = Math.Clamp(_zoomFactor * factor, MinZoomFactor, MaxZoomFactor);
            var afterTransform = ComputeTransform(widthDip, heightDip);
            var afterModel = afterTransform.ScreenToModel((float)pos.X, (float)pos.Y);
            _panOffsetU += beforeModel.X - afterModel.X;
            _panOffsetV += beforeModel.Y - afterModel.Y;
        }

        Redraw();
    }

    private readonly record struct ViewportTransform(
        float OriginScreenX,
        float OriginScreenY,
        double CenterModelU,
        double CenterModelV,
        float Scale)
    {
        public float ModelToScreenX(double u) => OriginScreenX + (float)((u - CenterModelU) * Scale);
        public float ModelToScreenY(double v) => OriginScreenY - (float)((v - CenterModelV) * Scale);
        public SKPoint ModelToScreen(double u, double v) => new(ModelToScreenX(u), ModelToScreenY(v));

        public Point2D ScreenToModel(float sx, float sy)
        {
            var u = CenterModelU + (sx - OriginScreenX) / Scale;
            var v = CenterModelV - (sy - OriginScreenY) / Scale;
            return new Point2D(u, v);
        }
    }
}
