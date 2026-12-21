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
using PlaneDesign.Core.Sections;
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
    private static readonly SKColor ColorAcOverlay = new(0xC0, 0x39, 0x2B); // #C0392B

    // Cached native SkiaSharp resources (zero per-frame allocations / native leaks)
    private static readonly SKPathEffect AcDashEffect = SKPathEffect.CreateDash([6f, 4f], 0f);
    private static readonly SKPathEffect StationDashEffect = SKPathEffect.CreateDash([3f, 3f], 0f);
    private static readonly SKPathEffect HollowDashEffect = SKPathEffect.CreateDash([5f, 3f], 0f);
    private static readonly SKPathEffect MirrorWingDashEffect = SKPathEffect.CreateDash([4f, 3f], 0f);
    private static readonly SKPathEffect SparDashEffect = SKPathEffect.CreateDash([6f, 3f], 0f);
    private static readonly SKPathEffect SectionDashDotEffect = SKPathEffect.CreateDash([10f, 3f, 2f, 3f], 0f);
    private static readonly SKPathEffect CenterlineDashDotEffect = SKPathEffect.CreateDash([12f, 3f, 2f, 3f], 0f);
    private static readonly SKPathEffect RubberBandDashEffect = SKPathEffect.CreateDash([5f, 3f], 0f);
    private static readonly SKPathEffect AuxiliaryDashEffect = SKPathEffect.CreateDash([4f, 4f], 0f);
    private static readonly SKPathEffect SectionHatchEffect = CreateSectionHatchEffect();
    private static readonly SKTypeface UiTypeface = ResolveJapaneseUiTypeface();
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
                 or nameof(MainWindowViewModel.ShowAerodynamicCenter)
                 or nameof(MainWindowViewModel.AeroSummary)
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
}
