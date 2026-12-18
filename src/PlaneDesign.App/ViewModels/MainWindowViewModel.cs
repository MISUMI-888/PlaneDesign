using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;
using PlaneDesign.Core.Storage;
using PlaneDesign.Core.Sync;
using PlaneDesign.Core.Weight;

namespace PlaneDesign.App.ViewModels;

public enum CadToolMode
{
    Select,
    DrawLine,
    DrawArc,
    DrawBezier
}

/// <summary>
/// Phase 6 本実装メインウィンドウ ViewModel。
/// <see cref="DocumentSessionController"/> を中核に、3D 幾何編集・作図・対称描画・スナップ・
/// 未接続端点ナビゲーション・空力/重量計算・4 ビュー同期・競合/ファイル異常状態を統合管理する。
/// </summary>
public sealed class MainWindowViewModel : INotifyPropertyChanged, IDisposable
{
    public const string ViewportTopXY = ViewportConstants.ViewportTopXY;
    public const string ViewportSideXZ = ViewportConstants.ViewportSideXZ;
    public const string ViewportFrontYZ = ViewportConstants.ViewportFrontYZ;
    public const string ViewportSection = ViewportConstants.ViewportSection;

    private const double MaxDihedralDeg = 85.0;
    private const double DefaultFallbackMassKg = 0.2;
    private const int LongitudinalSubdivisionCount = 24;
    private const int CachedContourSamples = 64;

    private sealed record OpenEndpointTarget(
        ViewPlane Plane,
        Guid PartId,
        OpenEndpointWarning Warning);

    private readonly SynchronizationContext? _ownerSyncContext;
    private readonly int _ownerThreadId;
    private readonly ObservableCollection<PlanePart> _parts = [];
    private readonly HashSet<Guid> _deferredClosedLoopPartIds = [];

    private PlaneProject _currentProject;
    private PlaneProject? _previewProject;
    private CadToolMode _activeTool = CadToolMode.Select;
    private string _drawDimensionInputText = string.Empty;
    private bool _symmetryDrawEnabled;
    private SnapOptions _snapOptions = new();
    private (bool Endpoint, bool Midpoint, bool Grid) _lastEnabledSnapFlags = (true, true, true);
    private PlanePart? _selectedPart;
    private IReadOnlyList<EditableControlPoint> _controlPoints = [];
    private FuselageRenderCache _fuselageCache = new([], []);
    private IReadOnlyList<OpenEndpointWarning> _openEndpointWarnings = [];
    private IReadOnlyList<OpenEndpointTarget> _openEndpointTargets = [];
    private int _openEndpointFocusIndex = -1;
    private string? _maximizedViewport;
    private string _activeViewportKey = ViewportTopXY;
    private string? _selectedControlPointId;
    private double _previewStationXMm = 150.0;
    private HollowSectionResult? _currentSection;
    private ProjectAeroSummary? _aeroSummary;
    private WeightAndInertiaResult? _weightSummary;
    private string _aeroSummaryText = "空力計算: --";
    private string _weightSummaryText = "重量・重心: --";
    private string _statusCursorText = "座標: X=0.0, Y=0.0 mm";
    private string _statusConstraintText = "ビュー拘束: 待機";
    private string _statusSectionAreaText = "断面面積: -- mm²";
    private bool _disposed;

    public MainWindowViewModel()
        : this(CreateDefaultSession())
    {
    }

    public MainWindowViewModel(DocumentSessionController session)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
        _ownerSyncContext = SynchronizationContext.Current;
        _ownerThreadId = Environment.CurrentManagedThreadId;
        _currentProject = session.CurrentProject;

        Session.ProjectStateChanged += OnSessionProjectStateChanged;
        Session.ConflictDetected += OnSessionConflictDetected;
        Session.FileIssueDetected += OnSessionFileIssueDetected;

        RefreshFromSessionCore(raiseProjectChanged: false);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler? ProjectChanged;

    public event EventHandler<(ViewPlane Plane, Point2D TargetMm)>? FocusRequested;

    public event EventHandler<ExternalConflictInfo>? ConflictDetected;

    public event EventHandler<FileIssueInfo>? FileIssueDetected;

    public DocumentSessionController Session { get; }

    public PlaneProject Project => _previewProject ?? _currentProject;

    public bool HasUnsavedChanges => Session.HasUnsavedChanges;

    public bool CanUndo => Session.CanUndo;

    public bool CanRedo => Session.CanRedo;

    public CadToolMode ActiveTool
    {
        get => _activeTool;
        set
        {
            if (_activeTool == value)
            {
                return;
            }

            _activeTool = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DrawDimensionLabel));
            OnPropertyChanged(nameof(IsDrawDimensionSupported));
        }
    }

    public string DrawDimensionInputText
    {
        get => _drawDimensionInputText;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_drawDimensionInputText, next, StringComparison.Ordinal))
            {
                return;
            }

            _drawDimensionInputText = next;
            OnPropertyChanged();
        }
    }

    public string DrawDimensionLabel => ActiveTool == CadToolMode.DrawArc ? "半径:" : "長さ:";

    public bool IsDrawDimensionSupported => ActiveTool is CadToolMode.DrawLine or CadToolMode.DrawArc;

    public bool TryGetDrawDimensionMm(out double valueMm)
    {
        valueMm = 0.0;
        var trimmed = _drawDimensionInputText.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out valueMm)
               && double.IsFinite(valueMm)
               && valueMm > 1e-6;
    }

    public bool SymmetryDrawEnabled
    {
        get => _symmetryDrawEnabled;
        set
        {
            if (_symmetryDrawEnabled == value)
            {
                return;
            }

            _symmetryDrawEnabled = value;
            OnPropertyChanged();
        }
    }

    public SnapOptions SnapOptions
    {
        get => _snapOptions;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (Equals(_snapOptions, value))
            {
                return;
            }

            _snapOptions = value;
            if (value.EnableEndpoint || value.EnableMidpoint || value.EnableGrid)
            {
                _lastEnabledSnapFlags = (value.EnableEndpoint, value.EnableMidpoint, value.EnableGrid);
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(IsSnapEnabled));
            OnPropertyChanged(nameof(EnableGrid));
            OnPropertyChanged(nameof(EnableEndpoint));
            OnPropertyChanged(nameof(EnableMidpoint));
            OnPropertyChanged(nameof(GridSizeMm));
            OnPropertyChanged(nameof(StatusSnapText));
        }
    }

    public bool IsSnapEnabled
    {
        get => _snapOptions.EnableEndpoint || _snapOptions.EnableMidpoint || _snapOptions.EnableGrid;
        set
        {
            if (IsSnapEnabled == value)
            {
                return;
            }

            if (!value)
            {
                _lastEnabledSnapFlags = (_snapOptions.EnableEndpoint, _snapOptions.EnableMidpoint, _snapOptions.EnableGrid);
                SnapOptions = _snapOptions with
                {
                    EnableEndpoint = false,
                    EnableMidpoint = false,
                    EnableGrid = false
                };
            }
            else
            {
                var restoreAny = _lastEnabledSnapFlags.Endpoint || _lastEnabledSnapFlags.Midpoint || _lastEnabledSnapFlags.Grid;
                SnapOptions = _snapOptions with
                {
                    EnableEndpoint = !restoreAny || _lastEnabledSnapFlags.Endpoint,
                    EnableMidpoint = !restoreAny || _lastEnabledSnapFlags.Midpoint,
                    EnableGrid = !restoreAny || _lastEnabledSnapFlags.Grid
                };
            }
        }
    }

    public bool EnableGrid
    {
        get => _snapOptions.EnableGrid;
        set => SnapOptions = _snapOptions with { EnableGrid = value };
    }

    public bool EnableEndpoint
    {
        get => _snapOptions.EnableEndpoint;
        set => SnapOptions = _snapOptions with { EnableEndpoint = value };
    }

    public bool EnableMidpoint
    {
        get => _snapOptions.EnableMidpoint;
        set => SnapOptions = _snapOptions with { EnableMidpoint = value };
    }

    public double GridSizeMm
    {
        get => _snapOptions.GridSizeMm;
        set
        {
            NumericGuards.EnsurePositive(value, nameof(value));
            SnapOptions = _snapOptions with { GridSizeMm = value };
        }
    }

    public ObservableCollection<PlanePart> Parts => _parts;

    public PlanePart? SelectedPart
    {
        get => _selectedPart;
        set
        {
            if (ReferenceEquals(_selectedPart, value))
            {
                return;
            }

            _selectedPart = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<EditableControlPoint> ControlPoints => _controlPoints;

    public FuselageRenderCache FuselageCache => _fuselageCache;

    public IReadOnlyList<OpenEndpointWarning> OpenEndpointWarnings => _openEndpointWarnings;

    public int OpenEndpointCount => _openEndpointWarnings.Count;

    public ProjectAeroSummary? AeroSummary => _aeroSummary;

    public WeightAndInertiaResult? WeightSummary => _weightSummary;

    public string AeroSummaryText => _aeroSummaryText;

    public string WeightSummaryText => _weightSummaryText;

    public string? MaximizedViewport
    {
        get => _maximizedViewport;
        set
        {
            if (_maximizedViewport == value)
            {
                return;
            }

            _maximizedViewport = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsFourSplit));
            OnPropertyChanged(nameof(IsTopMaximized));
            OnPropertyChanged(nameof(IsSideMaximized));
            OnPropertyChanged(nameof(IsFrontMaximized));
            OnPropertyChanged(nameof(IsSectionMaximized));
        }
    }

    public bool IsFourSplit => MaximizedViewport is null;

    public bool IsTopMaximized => MaximizedViewport == ViewportTopXY;

    public bool IsSideMaximized => MaximizedViewport == ViewportSideXZ;

    public bool IsFrontMaximized => MaximizedViewport == ViewportFrontYZ;

    public bool IsSectionMaximized => MaximizedViewport == ViewportSection;

    public string ActiveViewportKey
    {
        get => _activeViewportKey;
        set
        {
            if (_activeViewportKey == value)
            {
                return;
            }

            _activeViewportKey = value;
            OnPropertyChanged();
        }
    }

    public string? SelectedControlPointId
    {
        get => _selectedControlPointId;
        set
        {
            if (_selectedControlPointId == value)
            {
                return;
            }

            _selectedControlPointId = value;
            OnPropertyChanged();
        }
    }

    public double MaxStationXMm =>
        Math.Max(100.0, GetPrimaryFuselage()?.Stations.LastOrDefault()?.XMm ?? 450.0);

    public double PreviewStationXMm
    {
        get => _previewStationXMm;
        set
        {
            if (!double.IsFinite(value))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "PreviewStationXMm must be finite.");
            }

            var clamped = Math.Clamp(value, 0.0, MaxStationXMm);
            if (Math.Abs(_previewStationXMm - clamped) < 1e-9)
            {
                return;
            }

            _previewStationXMm = clamped;
            OnPropertyChanged();
            EvaluateCurrentSectionCore(notify: true);
            ProjectChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public HollowSectionResult? CurrentSection => _currentSection;

    public string StatusCursorText
    {
        get => _statusCursorText;
        set
        {
            if (_statusCursorText == value)
            {
                return;
            }

            _statusCursorText = value;
            OnPropertyChanged();
        }
    }

    public string StatusConstraintText
    {
        get => _statusConstraintText;
        private set
        {
            if (_statusConstraintText == value)
            {
                return;
            }

            _statusConstraintText = value;
            OnPropertyChanged();
        }
    }

    public string StatusSectionAreaText
    {
        get => _statusSectionAreaText;
        private set
        {
            if (_statusSectionAreaText == value)
            {
                return;
            }

            _statusSectionAreaText = value;
            OnPropertyChanged();
        }
    }

    public string StatusSnapText
    {
        get
        {
            var activeModes = new List<string>(3);
            if (_snapOptions.EnableEndpoint) activeModes.Add("端点");
            if (_snapOptions.EnableMidpoint) activeModes.Add("中点");
            if (_snapOptions.EnableGrid)
            {
                activeModes.Add(string.Create(CultureInfo.InvariantCulture, $"グリッド({_snapOptions.GridSizeMm:0.##}mm)"));
            }

            return activeModes.Count == 0
                ? "スナップ: OFF"
                : $"スナップ: {string.Join("/", activeModes)}";
        }
    }

    public string StatusOpenEndpointsText => $"未接続 {OpenEndpointCount}";

    public string StatusRevisionSyncText
    {
        get
        {
            var rev = Session.CurrentFilePath is not null ? Session.LastSyncedRevision : Project.Revision;
            return Session.State switch
            {
                SyncState.ExternalConflict => $"rev {rev} | 競合検知",
                SyncState.FileCorrupted => $"rev {rev} | 破損検知",
                SyncState.FileDeleted => $"rev {rev} | ファイル消失",
                _ when Session.HasUnsavedChanges => $"rev {rev}* | 未保存",
                _ when Session.CurrentFilePath is null => $"rev {rev} | メモリ",
                _ => $"rev {rev} | 同期済み"
            };
        }
    }

    public void ToggleMaximize(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Viewport key must not be empty.", nameof(key));
        }

        ActiveViewportKey = key;
        MaximizedViewport = MaximizedViewport == key ? null : key;
    }

    public void ResetFourSplit()
    {
        MaximizedViewport = null;
    }

    public void NewEmptyProject()
    {
        _previewProject = null;
        Session.NewInMemory(PlaneProject.CreateNew("Untitled"));
    }

    public void ResetSampleProject()
    {
        _previewProject = null;
        Session.NewInMemory(CreateSampleProject());
    }

    public bool Undo()
    {
        _previewProject = null;
        return Session.Undo();
    }

    public bool Redo()
    {
        _previewProject = null;
        return Session.Redo();
    }

    public void UpdateCursorCoordinates(ViewPlane view, Point2D modelPoint)
    {
        StatusCursorText = view switch
        {
            ViewPlane.TopXY => $"上面図 XY: X={modelPoint.X:F1} mm, Y={modelPoint.Y:F1} mm",
            ViewPlane.SideXZ => $"側面図 XZ: X={modelPoint.X:F1} mm, Z={modelPoint.Y:F1} mm",
            ViewPlane.FrontYZ => $"正面図 YZ: Y={modelPoint.X:F1} mm, Z={modelPoint.Y:F1} mm",
            _ => $"座標: ({modelPoint.X:F1}, {modelPoint.Y:F1}) mm"
        };
    }

    public void SetConstraintHint(ViewPlane? activeView, string? controlPointLabel = null)
    {
        if (activeView is null)
        {
            StatusConstraintText = "ビュー拘束: 待機";
            return;
        }

        var axisRule = activeView.Value switch
        {
            ViewPlane.TopXY => "TopXY (X,Y編集 / Z不変)",
            ViewPlane.SideXZ => "SideXZ (X,Z編集 / Y不変)",
            ViewPlane.FrontYZ => "FrontYZ (Y,Z編集 / X不変)",
            _ => activeView.Value.ToString()
        };

        StatusConstraintText = string.IsNullOrEmpty(controlPointLabel)
            ? $"ビュー拘束: {axisRule}"
            : $"ビュー拘束: {axisRule} [{controlPointLabel}]";
    }

    public SnapResult SnapPoint(ViewPlane view, Point2D cursorMm)
    {
        NumericGuards.EnsureFinite(cursorMm, nameof(cursorMm));
        var segments = Project.Parts
            .OfType<CustomPart>()
            .Where(p => p.Plane == view)
            .SelectMany(p => p.Segments)
            .ToArray();

        return SnapEngine.SnapPoint(cursorMm, _snapOptions, segments);
    }

    public void FocusNextOpenEndpoint()
    {
        if (_openEndpointTargets.Count == 0)
        {
            return;
        }

        _openEndpointFocusIndex = (_openEndpointFocusIndex + 1) % _openEndpointTargets.Count;
        var target = _openEndpointTargets[_openEndpointFocusIndex];

        var matchingPart = Project.Parts.FirstOrDefault(p => p.Id == target.PartId);
        if (matchingPart is not null)
        {
            SelectedPart = matchingPart;
        }

        ActiveViewportKey = target.Plane switch
        {
            ViewPlane.TopXY => ViewportTopXY,
            ViewPlane.SideXZ => ViewportSideXZ,
            ViewPlane.FrontYZ => ViewportFrontYZ,
            _ => ActiveViewportKey
        };

        FocusRequested?.Invoke(this, (target.Plane, target.Warning.Endpoint.Position));
    }

    public static string GetDefaultPartName(PartKind kind) => kind switch
    {
        PartKind.Fuselage => "Fuselage",
        PartKind.MainWing => "MainWing",
        PartKind.HTail => "HTail",
        PartKind.VTail => "VTail",
        PartKind.VTailAngled => "VTailAngled",
        PartKind.Canard => "Canard",
        PartKind.Custom => "Custom",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported PartKind.")
    };

    public void AddPart(PartKind kind, string? name = null)
    {
        var trimmedName = string.IsNullOrWhiteSpace(name)
            ? GetDefaultPartName(kind)
            : name.Trim();
        PlanePart newPart = kind switch
        {
            PartKind.Fuselage => new FuselagePart
            {
                Name = trimmedName,
                Kind = PartKind.Fuselage,
                Role = PartRole.Fuselage,
                Symmetry = true,
                Origin = Point3D.Zero,
                Stations =
                [
                    new FuselageStation(0.0, SectionPresetKind.Ellipse, 30.0, 18.0, 16.0),
                    new FuselageStation(150.0, SectionPresetKind.RoundedRectangle, 60.0, 36.0, 28.0, CornerRadiusMm: 6.0),
                    new FuselageStation(420.0, SectionPresetKind.Ellipse, 20.0, 16.0, 12.0)
                ]
            },
            PartKind.MainWing => new WingPart
            {
                Name = trimmedName,
                Kind = PartKind.MainWing,
                Role = PartRole.MainWing,
                Symmetry = true,
                Origin = new Point3D(0.0, 0.0, 25.0),
                PlateThicknessMm = WingPart.DefaultPlateThicknessMm,
                Sections =
                [
                    new WingSection(0.0, 150.0, 100.0, DihedralDeg: 4.0, IncidenceDeg: 2.0),
                    new WingSection(350.0, 100.0, 120.0, DihedralDeg: 4.0, IncidenceDeg: 2.0, WashoutDeg: 1.0)
                ]
            },
            PartKind.HTail => new WingPart
            {
                Name = trimmedName,
                Kind = PartKind.HTail,
                Role = PartRole.HorizontalTail,
                Symmetry = true,
                Origin = new Point3D(360.0, 0.0, 12.0),
                PlateThicknessMm = WingPart.DefaultPlateThicknessMm,
                Sections =
                [
                    new WingSection(0.0, 75.0, 0.0),
                    new WingSection(130.0, 50.0, 15.0)
                ]
            },
            PartKind.VTail => new WingPart
            {
                Name = trimmedName,
                Kind = PartKind.VTail,
                Role = PartRole.VerticalTail,
                Symmetry = false,
                Origin = new Point3D(365.0, 0.0, 12.0),
                PlateThicknessMm = WingPart.DefaultPlateThicknessMm,
                Sections =
                [
                    new WingSection(0.0, 80.0, 0.0),
                    new WingSection(100.0, 50.0, 20.0)
                ]
            },
            PartKind.VTailAngled => new WingPart
            {
                Name = trimmedName,
                Kind = PartKind.VTailAngled,
                Role = PartRole.VTail,
                Symmetry = true,
                Origin = new Point3D(360.0, 0.0, 12.0),
                PlateThicknessMm = WingPart.DefaultPlateThicknessMm,
                Sections =
                [
                    new WingSection(0.0, 75.0, 0.0, DihedralDeg: 35.0),
                    new WingSection(120.0, 50.0, 15.0, DihedralDeg: 35.0)
                ]
            },
            PartKind.Canard => new WingPart
            {
                Name = trimmedName,
                Kind = PartKind.Canard,
                Role = PartRole.Canard,
                Symmetry = true,
                Origin = new Point3D(30.0, 0.0, 18.0),
                PlateThicknessMm = WingPart.DefaultPlateThicknessMm,
                Sections =
                [
                    new WingSection(0.0, 65.0, 0.0),
                    new WingSection(120.0, 45.0, 10.0)
                ]
            },
            PartKind.Custom => new CustomPart
            {
                Name = trimmedName,
                Kind = PartKind.Custom,
                Role = PartRole.None,
                Symmetry = _symmetryDrawEnabled,
                Plane = ViewPlane.TopXY,
                Segments = []
            },
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported PartKind.")
        };

        newPart.Validate();

        var baseProject = Session.CurrentProject;
        var updatedProject = baseProject with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = [.. baseProject.Parts, newPart]
        };
        updatedProject.Validate();

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"パーツ追加: {trimmedName}");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == newPart.Id);
    }

    public void DeleteSelectedPart()
    {
        var target = SelectedPart;
        if (target is null)
        {
            return;
        }

        var baseProject = Session.CurrentProject;
        var remainingParts = baseProject.Parts.Where(p => p.Id != target.Id).ToArray();
        if (remainingParts.Length == baseProject.Parts.Count)
        {
            return;
        }

        var mapping = baseProject.AeroEdgeMapping;
        if (mapping is not null)
        {
            mapping = mapping with
            {
                MainWingId = mapping.MainWingId == target.Id ? null : mapping.MainWingId,
                HTailId = mapping.HTailId == target.Id ? null : mapping.HTailId,
                VTailId = mapping.VTailId == target.Id ? null : mapping.VTailId,
                FuselageId = mapping.FuselageId == target.Id ? null : mapping.FuselageId
            };
        }

        var updatedProject = baseProject with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = remainingParts,
            AeroEdgeMapping = mapping
        };
        updatedProject.Validate();

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"パーツ削除: {target.Name}");
    }

    public int UpdateFuselageOriginAndStation(
        Guid partId,
        Point3D newOrigin,
        int stationIndex,
        FuselageStation updatedStation)
    {
        var updatedProject = PartDimensionEditor.UpdateFuselageOriginAndStation(
            Session.CurrentProject,
            partId,
            newOrigin,
            stationIndex,
            updatedStation,
            out var resolvedIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "胴体寸法編集");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
        return resolvedIndex;
    }

    public int AddFuselageStation(Guid partId, int afterIndex)
    {
        var updatedProject = PartDimensionEditor.AddFuselageStation(
            Session.CurrentProject,
            partId,
            afterIndex,
            out var addedIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "胴体ステーション追加");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
        return addedIndex;
    }

    public void RemoveFuselageStation(Guid partId, int stationIndex)
    {
        var updatedProject = PartDimensionEditor.RemoveFuselageStation(
            Session.CurrentProject,
            partId,
            stationIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "胴体ステーション削除");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
    }

    public int AddFuselageHollowZone(Guid partId)
    {
        var updatedProject = PartDimensionEditor.AddFuselageHollowZone(
            Session.CurrentProject,
            partId,
            out var addedIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "胴体中抜き区間追加");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
        return addedIndex;
    }

    public int UpdateFuselageHollowZone(Guid partId, int zoneIndex, HollowZone updatedZone)
    {
        var updatedProject = PartDimensionEditor.UpdateFuselageHollowZone(
            Session.CurrentProject,
            partId,
            zoneIndex,
            updatedZone,
            out var resolvedIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "胴体中抜き区間編集");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
        return resolvedIndex;
    }

    public void RemoveFuselageHollowZone(Guid partId, int zoneIndex)
    {
        var updatedProject = PartDimensionEditor.RemoveFuselageHollowZone(
            Session.CurrentProject,
            partId,
            zoneIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "胴体中抜き区間削除");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
    }

    public int UpdateWingOriginAndSection(
        Guid partId,
        Point3D newOrigin,
        int sectionIndex,
        WingSection updatedSection)
    {
        var updatedProject = PartDimensionEditor.UpdateWingOriginAndSection(
            Session.CurrentProject,
            partId,
            newOrigin,
            sectionIndex,
            updatedSection,
            out var resolvedIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "翼寸法編集");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
        return resolvedIndex;
    }

    public int AddWingSection(Guid partId, int afterIndex)
    {
        var updatedProject = PartDimensionEditor.AddWingSection(
            Session.CurrentProject,
            partId,
            afterIndex,
            out var addedIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "翼セクション追加");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
        return addedIndex;
    }

    public void RemoveWingSection(Guid partId, int sectionIndex)
    {
        var updatedProject = PartDimensionEditor.RemoveWingSection(
            Session.CurrentProject,
            partId,
            sectionIndex);

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, "翼セクション削除");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
    }

    public void AddSegmentToSelectedOrNewCustomPart(ViewPlane view, Segment2D segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (!Enum.IsDefined(view))
        {
            throw new ArgumentOutOfRangeException(nameof(view), view, "Invalid ViewPlane.");
        }

        segment.Validate();

        var segmentsToAdd = new List<Segment2D>(2) { segment };
        if (SymmetryDrawEnabled && view != ViewPlane.SideXZ && !IsOnSymmetryAxis(view, segment))
        {
            var mirrored = SnapEngine.MirrorSegmentsForView([segment], view, symmetryAxis: 0.0);
            segmentsToAdd.AddRange(mirrored);
        }

        var baseProject = Session.CurrentProject;
        CustomPart? existingTarget = SelectedPart is CustomPart selectedCustom && selectedCustom.Plane == view
            ? baseProject.Parts.OfType<CustomPart>().FirstOrDefault(p => p.Id == selectedCustom.Id)
            : null;

        PlanePart[] updatedParts;
        Guid targetPartId;
        var deferredOpenLoopWarning = false;

        if (existingTarget is not null)
        {
            var updatedSegments = new Segment2D[existingTarget.Segments.Count + segmentsToAdd.Count];
            for (var i = 0; i < existingTarget.Segments.Count; i++)
            {
                updatedSegments[i] = existingTarget.Segments[i];
            }
            for (var i = 0; i < segmentsToAdd.Count; i++)
            {
                updatedSegments[existingTarget.Segments.Count + i] = segmentsToAdd[i];
            }

            var enforceClosedLoop = existingTarget.RequireClosedLoop || _deferredClosedLoopPartIds.Contains(existingTarget.Id);
            var effectiveRequireClosedLoop = enforceClosedLoop;
            if (enforceClosedLoop)
            {
                var loopValidation = ClosedLoopValidator.Validate(updatedSegments);
                if (loopValidation.IsClosed)
                {
                    _deferredClosedLoopPartIds.Remove(existingTarget.Id);
                }
                else
                {
                    _deferredClosedLoopPartIds.Add(existingTarget.Id);
                    effectiveRequireClosedLoop = false;
                    deferredOpenLoopWarning = true;
                }
            }

            var updatedCustom = existingTarget with
            {
                Segments = updatedSegments,
                RequireClosedLoop = effectiveRequireClosedLoop
            };
            updatedCustom.Validate();
            targetPartId = updatedCustom.Id;
            updatedParts = baseProject.Parts
                .Select(p => p.Id == updatedCustom.Id ? updatedCustom : p)
                .ToArray();
        }
        else
        {
            var customName = $"Sketch_{view}";
            var createdCustom = new CustomPart
            {
                Name = customName,
                Kind = PartKind.Custom,
                Role = PartRole.None,
                Symmetry = SymmetryDrawEnabled,
                Plane = view,
                Segments = segmentsToAdd.ToArray()
            };
            createdCustom.Validate();
            targetPartId = createdCustom.Id;
            updatedParts = [.. baseProject.Parts, createdCustom];
        }

        var updatedProject = baseProject with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = updatedParts
        };
        updatedProject.Validate();

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"セグメント追加 ({view})");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == targetPartId);

        if (deferredOpenLoopWarning && existingTarget is not null)
        {
            StatusConstraintText = $"警告: '{existingTarget.Name}' は閉ループ未閉合です（作図継続中）";
        }
    }

    /// <summary>
    /// 指定ビュー上で制御点をドラッグし、第3軸を厳密に不変に保ったまま 3D モデルを更新してセッションへコミットする。
    /// </summary>
    public Point3D DragControlPoint(ViewPlane view, string pointId, Point2D newViewPos) =>
        DragControlPointCore(view, pointId, newViewPos, commitToSession: true);

    /// <summary>
    /// マウスドラッグ中のライブプレビュー用（Undo スタックへ積まずに表示のみ更新し、終了時に <see cref="CommitPendingDrag"/> で確定する）。
    /// </summary>
    public Point3D PreviewDragControlPoint(ViewPlane view, string pointId, Point2D newViewPos) =>
        DragControlPointCore(view, pointId, newViewPos, commitToSession: false);

    public void CommitPendingDrag(string description = "制御点ドラッグ")
    {
        if (_previewProject is null)
        {
            return;
        }

        var finalProject = _previewProject;
        _previewProject = null;
        Session.ApplyLocalEdit(finalProject, description);
    }

    public void CancelPendingDrag()
    {
        if (_previewProject is null)
        {
            return;
        }

        _previewProject = null;
        RefreshFromSessionCore(raiseProjectChanged: true);
    }

    private Point3D DragControlPointCore(ViewPlane view, string pointId, Point2D newViewPos, bool commitToSession)
    {
        NumericGuards.EnsureFinite(newViewPos, nameof(newViewPos));
        if (string.IsNullOrWhiteSpace(pointId))
        {
            throw new ArgumentException("Control point id must not be empty.", nameof(pointId));
        }

        var sourceProject = _previewProject ?? _currentProject;
        var sourcePoints = BuildControlPoints(sourceProject);
        var existing = sourcePoints.FirstOrDefault(p => p.Id == pointId);
        if (existing is null)
        {
            if (!commitToSession)
            {
                CancelPendingDrag();
                return Point3D.Zero;
            }

            throw new KeyNotFoundException($"Control point '{pointId}' was not found.");
        }

        // ViewProjection.SetViewCoordinates により第3軸を厳密に保持する
        var rawProjected = ViewProjection.SetViewCoordinates(existing.Position, view, newViewPos);
        var constrained = ApplyDomainClamping(sourceProject, pointId, existing.Position, view, rawProjected);

        var updatedProject = ApplyControlPointToProject(sourceProject, pointId, constrained, sourceProject.Revision);
        updatedProject.Validate();

        _selectedControlPointId = pointId;
        SetConstraintHint(view, existing.Label);

        if (commitToSession)
        {
            _previewProject = null;
            Session.ApplyLocalEdit(updatedProject, $"制御点移動 ({existing.Label})");
            OnPropertyChanged(nameof(SelectedControlPointId));
        }
        else
        {
            _previewProject = updatedProject;
            RefreshPreviewFromProject(updatedProject, raiseProjectChanged: true);
            OnPropertyChanged(nameof(SelectedControlPointId));
        }

        return constrained;
    }

    public void GenerateAndAssignNaca4(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("NACA 4-digit code must not be empty.", nameof(code));
        }

        var trimmed = code.Trim();
        var airfoil = Naca4Generator.Generate(trimmed);
        var baseProject = Session.CurrentProject;

        var targetWing = SelectedPart as WingPart ?? GetPrimaryWing();
        PlanePart[] updatedParts;
        if (targetWing is not null)
        {
            var updatedSections = targetWing.Sections
                .Select(sec => sec with { AirfoilId = airfoil.Id })
                .ToArray();
            var updatedWing = targetWing with { Sections = updatedSections };
            updatedWing.Validate();
            updatedParts = baseProject.Parts
                .Select(p => p.Id == updatedWing.Id ? updatedWing : p)
                .ToArray();
        }
        else
        {
            updatedParts = baseProject.Parts.ToArray();
        }

        var updatedProject = baseProject with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Airfoils = [.. baseProject.Airfoils, airfoil],
            Parts = updatedParts
        };
        updatedProject.Validate();

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"NACA {trimmed} 生成・割当");
    }

    public AirfoilImportResult ImportAndAssignAirfoil(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("翼型ファイルパスを指定してください。", nameof(filePath));
        }

        if (!System.IO.File.Exists(filePath))
        {
            throw new System.IO.FileNotFoundException("指定された翼型ファイルが見つかりません。", filePath);
        }

        var content = System.IO.File.ReadAllText(filePath);
        var fallbackName = System.IO.Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(fallbackName))
        {
            fallbackName = "ImportedAirfoil";
        }

        var ext = System.IO.Path.GetExtension(filePath);
        var result = string.Equals(ext, ".csv", StringComparison.OrdinalIgnoreCase)
            ? AirfoilParser.ParseCsv(content, fallbackName, filePath)
            : AirfoilParser.ParseDat(content, fallbackName, filePath);

        var airfoil = result.Airfoil;
        var baseProject = Session.CurrentProject;
        var targetWing = SelectedPart as WingPart ?? GetPrimaryWing();
        PlanePart[] updatedParts;
        if (targetWing is not null)
        {
            var updatedSections = targetWing.Sections
                .Select(sec => sec with { AirfoilId = airfoil.Id })
                .ToArray();
            var updatedWing = targetWing with { Sections = updatedSections };
            updatedWing.Validate();
            updatedParts = baseProject.Parts
                .Select(p => p.Id == updatedWing.Id ? updatedWing : p)
                .ToArray();
        }
        else
        {
            updatedParts = baseProject.Parts.ToArray();
        }

        var updatedProject = baseProject with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Airfoils = [.. baseProject.Airfoils, airfoil],
            Parts = updatedParts
        };
        updatedProject.Validate();

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"翼型読込・割当: {airfoil.Name}");
        if (targetWing is not null)
        {
            SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == targetWing.Id);
        }

        return result;
    }

    public void SetWingAirfoilAndPlateThickness(Guid wingPartId, Guid? airfoilId, double? plateThicknessMm)
    {
        var updatedProject = PartDimensionEditor.SetWingAirfoilAndPlateThickness(
            Session.CurrentProject,
            wingPartId,
            airfoilId,
            plateThicknessMm);

        _previewProject = null;
        var description = airfoilId.HasValue ? "翼型割当変更" : "平板設定変更";
        Session.ApplyLocalEdit(updatedProject, description);
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == wingPartId);
    }

    public void RecalculateAnalysis()
    {
        RecalculateAnalysisCore(Project, notify: true);
    }

    public HollowSectionResult? EvaluateCurrentSection()
    {
        var result = EvaluateCurrentSectionCore(notify: true);
        ProjectChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public FuselagePart? GetPrimaryFuselage() =>
        Project.Parts.OfType<FuselagePart>().FirstOrDefault();

    public WingPart? GetPrimaryWing() =>
        Project.Parts.OfType<WingPart>().FirstOrDefault(static w => w.Kind == PartKind.MainWing || w.Role == PartRole.MainWing)
        ?? Project.Parts.OfType<WingPart>().FirstOrDefault();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Session.ProjectStateChanged -= OnSessionProjectStateChanged;
        Session.ConflictDetected -= OnSessionConflictDetected;
        Session.FileIssueDetected -= OnSessionFileIssueDetected;
        Session.Dispose();
    }

    private void OnSessionProjectStateChanged(object? sender, EventArgs e)
    {
        RunOnOwnerContext(() =>
        {
            _previewProject = null;
            RefreshFromSessionCore(raiseProjectChanged: true);
        });
    }

    private void OnSessionConflictDetected(object? sender, ExternalConflictInfo e)
    {
        RunOnOwnerContext(() =>
        {
            OnPropertyChanged(nameof(StatusRevisionSyncText));
            ConflictDetected?.Invoke(this, e);
        });
    }

    private void OnSessionFileIssueDetected(object? sender, FileIssueInfo e)
    {
        RunOnOwnerContext(() =>
        {
            OnPropertyChanged(nameof(StatusRevisionSyncText));
            FileIssueDetected?.Invoke(this, e);
        });
    }

    private static bool IsOnSymmetryAxis(ViewPlane view, Segment2D segment)
    {
        const double eps = 1e-6;
        static bool IsZeroCoord(ViewPlane v, Point2D pt) => v switch
        {
            ViewPlane.TopXY => Math.Abs(pt.Y) <= eps,
            ViewPlane.FrontYZ => Math.Abs(pt.X) <= eps,
            _ => false
        };

        if (!IsZeroCoord(view, segment.StartPoint)
            || !IsZeroCoord(view, segment.EndPoint)
            || !IsZeroCoord(view, segment.MidPoint))
        {
            return false;
        }

        if (segment is CubicBezierSegment2D bez)
        {
            return IsZeroCoord(view, bez.P1) && IsZeroCoord(view, bez.P2);
        }

        return true;
    }

    private void RunOnOwnerContext(Action action)
    {
        if (_ownerSyncContext is not null)
        {
            if (Environment.CurrentManagedThreadId == _ownerThreadId)
            {
                action();
                return;
            }

            _ownerSyncContext.Post(_ =>
            {
                if (!_disposed)
                {
                    action();
                }
            }, null);
            return;
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
            return;
        }

        action();
    }

    private void RefreshFromSessionCore(bool raiseProjectChanged)
    {
        _currentProject = Session.CurrentProject;
        RefreshFromProject(_currentProject, raiseProjectChanged);
    }

    private void RefreshPreviewFromProject(PlaneProject project, bool raiseProjectChanged)
    {
        _controlPoints = BuildControlPoints(project);
        var selectionCleared = false;
        if (_selectedControlPointId is not null &&
            !_controlPoints.Any(cp => string.Equals(cp.Id, _selectedControlPointId, StringComparison.Ordinal)))
        {
            _selectedControlPointId = null;
            selectionCleared = true;
        }

        var primaryFuselage = project.Parts.OfType<FuselagePart>().FirstOrDefault();
        _fuselageCache = BuildFuselageRenderCache(primaryFuselage);

        var maxStationX = Math.Max(100.0, primaryFuselage?.Stations.LastOrDefault()?.XMm ?? 450.0);
        var previewXChanged = false;
        if (_previewStationXMm > maxStationX)
        {
            _previewStationXMm = maxStationX;
            previewXChanged = true;
        }

        EvaluateCurrentSectionCore(notify: false);

        OnPropertyChanged(nameof(Project));
        OnPropertyChanged(nameof(ControlPoints));
        if (selectionCleared)
        {
            OnPropertyChanged(nameof(SelectedControlPointId));
        }
        OnPropertyChanged(nameof(FuselageCache));
        OnPropertyChanged(nameof(MaxStationXMm));
        if (previewXChanged)
        {
            OnPropertyChanged(nameof(PreviewStationXMm));
        }
        OnPropertyChanged(nameof(CurrentSection));
        OnPropertyChanged(nameof(StatusSectionAreaText));

        if (raiseProjectChanged)
        {
            ProjectChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RefreshFromProject(PlaneProject project, bool raiseProjectChanged)
    {
        if (_deferredClosedLoopPartIds.Count > 0)
        {
            var customById = project.Parts.OfType<CustomPart>().ToDictionary(static p => p.Id);
            _deferredClosedLoopPartIds.RemoveWhere(id =>
                !customById.TryGetValue(id, out var custom) || custom.RequireClosedLoop);
        }

        var previousSelectedId = _selectedPart?.Id;
        _parts.Clear();
        foreach (var part in project.Parts)
        {
            _parts.Add(part);
        }

        var nextSelected = previousSelectedId.HasValue
            ? _parts.FirstOrDefault(p => p.Id == previousSelectedId.Value) ?? _parts.FirstOrDefault()
            : _parts.FirstOrDefault();
        _selectedPart = nextSelected;

        _controlPoints = BuildControlPoints(project);
        var selectionCleared = false;
        if (_selectedControlPointId is not null &&
            !_controlPoints.Any(cp => string.Equals(cp.Id, _selectedControlPointId, StringComparison.Ordinal)))
        {
            _selectedControlPointId = null;
            selectionCleared = true;
        }
        var primaryFuselage = project.Parts.OfType<FuselagePart>().FirstOrDefault();
        _fuselageCache = BuildFuselageRenderCache(primaryFuselage);

        var maxStationX = Math.Max(100.0, primaryFuselage?.Stations.LastOrDefault()?.XMm ?? 450.0);
        if (_previewStationXMm > maxStationX)
        {
            _previewStationXMm = maxStationX;
        }

        RebuildOpenEndpoints(project);
        EvaluateCurrentSectionCore(notify: false);
        RecalculateAnalysisCore(project, notify: false);

        OnPropertyChanged(nameof(Project));
        OnPropertyChanged(nameof(SelectedPart));
        OnPropertyChanged(nameof(ControlPoints));
        if (selectionCleared)
        {
            OnPropertyChanged(nameof(SelectedControlPointId));
        }
        OnPropertyChanged(nameof(FuselageCache));
        OnPropertyChanged(nameof(OpenEndpointWarnings));
        OnPropertyChanged(nameof(OpenEndpointCount));
        OnPropertyChanged(nameof(StatusOpenEndpointsText));
        OnPropertyChanged(nameof(MaxStationXMm));
        OnPropertyChanged(nameof(PreviewStationXMm));
        OnPropertyChanged(nameof(CurrentSection));
        OnPropertyChanged(nameof(StatusSectionAreaText));
        OnPropertyChanged(nameof(AeroSummary));
        OnPropertyChanged(nameof(WeightSummary));
        OnPropertyChanged(nameof(AeroSummaryText));
        OnPropertyChanged(nameof(WeightSummaryText));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(StatusRevisionSyncText));

        if (raiseProjectChanged)
        {
            ProjectChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RebuildOpenEndpoints(PlaneProject project)
    {
        var targets = new List<OpenEndpointTarget>();
        foreach (var custom in project.Parts.OfType<CustomPart>())
        {
            if (custom.Segments.Count == 0)
            {
                continue;
            }

            var validation = ClosedLoopValidator.Validate(custom.Segments);
            foreach (var warning in validation.OpenEndpoints)
            {
                targets.Add(new OpenEndpointTarget(custom.Plane, custom.Id, warning));
            }
        }

        _openEndpointTargets = targets;
        _openEndpointWarnings = targets.Select(static t => t.Warning).ToArray();
        if (_openEndpointTargets.Count == 0)
        {
            _openEndpointFocusIndex = -1;
        }
        else if (_openEndpointFocusIndex >= _openEndpointTargets.Count)
        {
            _openEndpointFocusIndex = -1;
        }
    }

    private HollowSectionResult? EvaluateCurrentSectionCore(bool notify)
    {
        var fuselage = GetPrimaryFuselage();
        if (fuselage is null || fuselage.Stations.Count == 0)
        {
            _currentSection = null;
            _statusSectionAreaText = "断面面積: 胴体なし";
            if (notify)
            {
                OnPropertyChanged(nameof(CurrentSection));
                OnPropertyChanged(nameof(StatusSectionAreaText));
            }
            return null;
        }

        var result = HollowSectionEngine.EvaluateAtX(fuselage, _previewStationXMm);
        _currentSection = result;

        var modeText = result.IsBulkhead ? "隔壁" : result.IsHollow ? "中空" : "中実";
        var warnSuffix = result.Warnings.Count > 0 ? $" [警告 {result.Warnings.Count}件]" : string.Empty;
        _statusSectionAreaText = $"X={_previewStationXMm:F1}mm 断面面積: {result.NetAreaMm2:F1} mm² ({modeText}){warnSuffix}";

        if (notify)
        {
            OnPropertyChanged(nameof(CurrentSection));
            OnPropertyChanged(nameof(StatusSectionAreaText));
        }

        return result;
    }

    private void RecalculateAnalysisCore(PlaneProject project, bool notify)
    {
        try
        {
            _weightSummary = WeightAndInertiaCalculator.Calculate(project);
            var w = _weightSummary;
            _weightSummaryText = string.Create(
                CultureInfo.InvariantCulture,
                $"総重量: {w.TotalMassGrams:F1} g (範囲 {w.MinTotalMassGrams:F1}–{w.MaxTotalMassGrams:F1} g) | CG: ({w.CenterOfGravityMm.X:F1}, {w.CenterOfGravityMm.Y:F1}, {w.CenterOfGravityMm.Z:F1}) mm");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _weightSummary = null;
            _weightSummaryText = $"重量計算不可: {ex.Message}";
        }

        try
        {
            var massKg = _weightSummary is not null && _weightSummary.Si.TotalMassKg > 0.0
                ? _weightSummary.Si.TotalMassKg
                : DefaultFallbackMassKg;

            var mapping = project.AeroEdgeMapping;
            var partIds = project.Parts.Select(static p => p.Id).ToHashSet();
            Guid? ResolveId(Guid? mappedId) =>
                mappedId.HasValue && partIds.Contains(mappedId.Value) ? mappedId : null;

            var aeroOptions = new ProjectAeroOptions(
                MainWingPartId: ResolveId(mapping?.MainWingId),
                HTailPartId: ResolveId(mapping?.HTailId),
                VTailPartId: ResolveId(mapping?.VTailId),
                FuselagePartId: ResolveId(mapping?.FuselageId),
                AircraftMassKg: massKg,
                HTailMomentArmOverrideMm: mapping?.HTailMomentArmOverrideMm,
                VTailMomentArmOverrideMm: mapping?.VTailMomentArmOverrideMm);

            _aeroSummary = AerodynamicsCalculator.CalculateFromProject(project, aeroOptions);
            var exact = _aeroSummary.Exact;
            _aeroSummaryText = string.Create(
                CultureInfo.InvariantCulture,
                $"V={exact.CruiseSpeedMs:F2} m/s | Re={exact.RepresentativeRe:F0} | S={exact.TotalWingAreaM2:F4} m² | AR={exact.AspectRatioExact:F2} | MAC={exact.ExactMacM * 1000.0:F1} mm | Ch={exact.HTailVolumeCoeffCh:F3} | Cv={exact.VTailVolumeCoeffCv:F3}");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            _aeroSummary = null;
            _aeroSummaryText = $"空力計算: {ex.Message}";
        }

        if (notify)
        {
            OnPropertyChanged(nameof(WeightSummary));
            OnPropertyChanged(nameof(WeightSummaryText));
            OnPropertyChanged(nameof(AeroSummary));
            OnPropertyChanged(nameof(AeroSummaryText));
        }
    }

    private static Point3D ApplyDomainClamping(
        PlaneProject project,
        string pointId,
        Point3D existingPosition,
        ViewPlane view,
        Point3D candidate)
    {
        if (TryParseFuselagePointId(pointId, out var fuselageId, out var stationIndex))
        {
            var fuselage = project.Parts.OfType<FuselagePart>().FirstOrDefault(p => p.Id == fuselageId);
            if (fuselage is not null && stationIndex >= 0 && stationIndex < fuselage.Stations.Count)
            {
                var stations = fuselage.Stations;
                var strictMinX = stationIndex == 0 ? 0.0 : stations[stationIndex - 1].XMm + 1e-3;
                var strictMaxX = stationIndex == stations.Count - 1
                    ? Math.Max(900.0, stations[stationIndex].XMm + 100.0)
                    : stations[stationIndex + 1].XMm - 1e-3;

                var preferredMinX = stationIndex == 0 ? 0.0 : stations[stationIndex - 1].XMm + 5.0;
                var preferredMaxX = stationIndex == stations.Count - 1
                    ? Math.Max(900.0, stations[stationIndex].XMm + 100.0)
                    : stations[stationIndex + 1].XMm - 5.0;

                double clampedX;
                if (view is ViewPlane.TopXY or ViewPlane.SideXZ)
                {
                    if (preferredMinX <= preferredMaxX)
                    {
                        clampedX = Math.Clamp(candidate.X, preferredMinX, preferredMaxX);
                    }
                    else if (strictMinX <= strictMaxX)
                    {
                        clampedX = Math.Clamp(candidate.X, strictMinX, strictMaxX);
                    }
                    else
                    {
                        clampedX = existingPosition.X;
                    }
                }
                else
                {
                    clampedX = candidate.X;
                }

                var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                    ? Math.Max(2.0, candidate.Y)
                    : candidate.Y;
                var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                    ? Math.Max(2.0, candidate.Z)
                    : candidate.Z;
                return new Point3D(clampedX, y, z);
            }
        }

        if (TryParseWingPointId(pointId, out var wingId, out var element))
        {
            var wing = project.Parts.OfType<WingPart>().FirstOrDefault(p => p.Id == wingId);
            if (wing is not null && wing.Sections.Count >= 2)
            {
                var root = wing.Sections[0];
                var tip = wing.Sections[1];
                var origin = wing.Origin;

                if (wing.Kind == PartKind.VTail)
                {
                    var maxTipZ = wing.Sections.Count >= 3
                        ? origin.Z + wing.Sections[2].SpanPositionMm
                        : double.PositiveInfinity;

                    switch (element)
                    {
                        case "root-le":
                        {
                            var rootTeX = origin.X + root.XOffsetMm + root.ChordMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Min(candidate.X, rootTeX - 10.0)
                                : candidate.X;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Z, origin.Z, origin.Z + tip.SpanPositionMm - 10.0, origin.Z, origin.Z + tip.SpanPositionMm, existingPosition.Z)
                                : candidate.Z;
                            return new Point3D(x, candidate.Y, z);
                        }
                        case "root-te":
                        {
                            var rootLeX = origin.X + root.XOffsetMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Max(candidate.X, rootLeX + 10.0)
                                : candidate.X;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Z, origin.Z, origin.Z + tip.SpanPositionMm - 10.0, origin.Z, origin.Z + tip.SpanPositionMm, existingPosition.Z)
                                : candidate.Z;
                            return new Point3D(x, candidate.Y, z);
                        }
                        case "tip-le":
                        {
                            var tipTeX = origin.X + tip.XOffsetMm + tip.ChordMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Min(candidate.X, tipTeX - 10.0)
                                : candidate.X;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Z, origin.Z + root.SpanPositionMm + 10.0, maxTipZ, origin.Z + root.SpanPositionMm, maxTipZ, existingPosition.Z)
                                : candidate.Z;
                            return new Point3D(x, candidate.Y, z);
                        }
                        case "tip-te":
                        {
                            var tipLeX = origin.X + tip.XOffsetMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Max(candidate.X, tipLeX + 10.0)
                                : candidate.X;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Z, origin.Z + root.SpanPositionMm + 10.0, maxTipZ, origin.Z + root.SpanPositionMm, maxTipZ, existingPosition.Z)
                                : candidate.Z;
                            return new Point3D(x, candidate.Y, z);
                        }
                    }
                }
                else
                {
                    var maxTan = Math.Tan(MaxDihedralDeg * Math.PI / 180.0);
                    var maxTipY = wing.Sections.Count >= 3
                        ? origin.Y + wing.Sections[2].SpanPositionMm
                        : double.PositiveInfinity;

                    switch (element)
                    {
                        case "root-le":
                        {
                            var rootTeX = origin.X + root.XOffsetMm + root.ChordMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Min(candidate.X, rootTeX - 10.0)
                                : candidate.X;
                            var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Y, origin.Y, origin.Y + tip.SpanPositionMm - 10.0, origin.Y, origin.Y + tip.SpanPositionMm, existingPosition.Y)
                                : candidate.Y;
                            return new Point3D(x, y, candidate.Z);
                        }
                        case "root-te":
                        {
                            var rootLeX = origin.X + root.XOffsetMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Max(candidate.X, rootLeX + 10.0)
                                : candidate.X;
                            var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Y, origin.Y, origin.Y + tip.SpanPositionMm - 10.0, origin.Y, origin.Y + tip.SpanPositionMm, existingPosition.Y)
                                : candidate.Y;
                            return new Point3D(x, y, candidate.Z);
                        }
                        case "tip-le":
                        {
                            var tipTeX = origin.X + tip.XOffsetMm + tip.ChordMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Min(candidate.X, tipTeX - 10.0)
                                : candidate.X;
                            var minYForDihedral = view == ViewPlane.TopXY
                                ? origin.Y + root.SpanPositionMm + Math.Max(10.0, Math.Abs(existingPosition.Z - origin.Z) / maxTan)
                                : origin.Y + root.SpanPositionMm + 10.0;
                            var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Y, minYForDihedral, maxTipY, origin.Y + root.SpanPositionMm, maxTipY, existingPosition.Y)
                                : candidate.Y;
                            var dy = Math.Max(10.0, (y - origin.Y) - root.SpanPositionMm);
                            var maxDz = dy * maxTan;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? Math.Clamp(candidate.Z, origin.Z - maxDz, origin.Z + maxDz)
                                : candidate.Z;
                            return new Point3D(x, y, z);
                        }
                        case "tip-te":
                        {
                            var tipLeX = origin.X + tip.XOffsetMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Max(candidate.X, tipLeX + 10.0)
                                : candidate.X;
                            var minYForDihedral = view == ViewPlane.TopXY
                                ? origin.Y + root.SpanPositionMm + Math.Max(10.0, Math.Abs(existingPosition.Z - origin.Z) / maxTan)
                                : origin.Y + root.SpanPositionMm + 10.0;
                            var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Y, minYForDihedral, maxTipY, origin.Y + root.SpanPositionMm, maxTipY, existingPosition.Y)
                                : candidate.Y;
                            var dy = Math.Max(10.0, (y - origin.Y) - root.SpanPositionMm);
                            var maxDz = dy * maxTan;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? Math.Clamp(candidate.Z, origin.Z - maxDz, origin.Z + maxDz)
                                : candidate.Z;
                            return new Point3D(x, y, z);
                        }
                    }
                }
            }
        }

        return candidate;
    }

    private static double ClampWithStrictFallback(
        double value,
        double preferredMin,
        double preferredMax,
        double strictMin,
        double strictMax,
        double existingValue)
    {
        if (preferredMin <= preferredMax)
        {
            return ClampSafe(value, preferredMin, preferredMax);
        }

        if (strictMin <= strictMax)
        {
            return ClampSafe(value, strictMin, strictMax);
        }

        return existingValue;
    }

    private static double ClampSafe(double value, double min, double max)
    {
        if (min > max)
        {
            return max;
        }
        return Math.Clamp(value, min, max);
    }

    private static PlaneProject ApplyControlPointToProject(
        PlaneProject project,
        string pointId,
        Point3D newPosition,
        long nextRevision)
    {
        if (TryParseFuselagePointId(pointId, out var fuselageId, out var stationIndex))
        {
            var updatedParts = project.Parts.Select(part =>
                part is FuselagePart fuselage && fuselage.Id == fuselageId
                    ? UpdateFuselageStation(fuselage, stationIndex, newPosition)
                    : part).ToArray();

            return project with
            {
                Revision = nextRevision,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Parts = updatedParts
            };
        }

        if (TryParseWingPointId(pointId, out var wingId, out var element))
        {
            var updatedParts = project.Parts.Select(part =>
                part is WingPart wing && wing.Id == wingId
                    ? UpdateWingSection(wing, element, newPosition)
                    : part).ToArray();

            return project with
            {
                Revision = nextRevision,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Parts = updatedParts
            };
        }

        return project;
    }

    private static FuselagePart UpdateFuselageStation(FuselagePart fuselage, int index, Point3D newPosition)
    {
        if (index < 0 || index >= fuselage.Stations.Count)
        {
            return fuselage;
        }

        var updatedStations = fuselage.Stations.Select((station, i) =>
            i == index
                ? station with
                {
                    XMm = newPosition.X,
                    WidthMm = newPosition.Y * 2.0,
                    TopHeightMm = newPosition.Z
                }
                : station).ToArray();

        return fuselage with { Stations = updatedStations };
    }

    private static WingPart UpdateWingSection(WingPart wing, string element, Point3D newPosition)
    {
        if (wing.Sections.Count < 2)
        {
            return wing;
        }

        var origin = wing.Origin;
        var root = wing.Sections[0];
        var tip = wing.Sections[1];
        var sections = wing.Sections.ToArray();

        if (wing.Kind == PartKind.VTail)
        {
            switch (element)
            {
                case "root-le":
                {
                    var oldTeX = origin.X + root.XOffsetMm + root.ChordMm;
                    var newXOffset = newPosition.X - origin.X;
                    var newChord = Math.Max(10.0, oldTeX - newPosition.X);
                    var newSpanPos = Math.Max(0.0, newPosition.Z - origin.Z);
                    var newOrigin = origin with { Y = newPosition.Y };
                    sections[0] = root with
                    {
                        XOffsetMm = newXOffset,
                        ChordMm = newChord,
                        SpanPositionMm = newSpanPos
                    };
                    return wing with { Origin = newOrigin, Sections = sections };
                }
                case "root-te":
                {
                    var newChord = Math.Max(10.0, newPosition.X - (origin.X + root.XOffsetMm));
                    var newSpanPos = Math.Max(0.0, newPosition.Z - origin.Z);
                    var newOrigin = origin with { Y = newPosition.Y };
                    sections[0] = root with
                    {
                        ChordMm = newChord,
                        SpanPositionMm = newSpanPos
                    };
                    return wing with { Origin = newOrigin, Sections = sections };
                }
                case "tip-le":
                {
                    var oldTeX = origin.X + tip.XOffsetMm + tip.ChordMm;
                    var newXOffset = newPosition.X - origin.X;
                    var newChord = Math.Max(10.0, oldTeX - newPosition.X);
                    var maxSpanPos = sections.Length >= 3 ? sections[2].SpanPositionMm : double.PositiveInfinity;
                    var minSpanPos = Math.Min(root.SpanPositionMm + 10.0, maxSpanPos);
                    var newSpanPos = ClampSafe(newPosition.Z - origin.Z, Math.Max(root.SpanPositionMm, minSpanPos), maxSpanPos);
                    sections[1] = tip with
                    {
                        XOffsetMm = newXOffset,
                        ChordMm = newChord,
                        SpanPositionMm = newSpanPos
                    };
                    return wing with { Sections = sections };
                }
                case "tip-te":
                {
                    var newChord = Math.Max(10.0, newPosition.X - (origin.X + tip.XOffsetMm));
                    var maxSpanPos = sections.Length >= 3 ? sections[2].SpanPositionMm : double.PositiveInfinity;
                    var minSpanPos = Math.Min(root.SpanPositionMm + 10.0, maxSpanPos);
                    var newSpanPos = ClampSafe(newPosition.Z - origin.Z, Math.Max(root.SpanPositionMm, minSpanPos), maxSpanPos);
                    sections[1] = tip with
                    {
                        ChordMm = newChord,
                        SpanPositionMm = newSpanPos
                    };
                    return wing with { Sections = sections };
                }
                default:
                    return wing;
            }
        }

        switch (element)
        {
            case "root-le":
            {
                var oldTeX = origin.X + root.XOffsetMm + root.ChordMm;
                var newXOffset = newPosition.X - origin.X;
                var newChord = Math.Max(10.0, oldTeX - newPosition.X);
                var newSpanPos = Math.Max(0.0, newPosition.Y - origin.Y);
                var newOrigin = origin with { Z = newPosition.Z };
                sections[0] = root with
                {
                    XOffsetMm = newXOffset,
                    ChordMm = newChord,
                    SpanPositionMm = newSpanPos
                };
                return wing with
                {
                    Origin = newOrigin,
                    Sections = sections
                };
            }
            case "root-te":
            {
                var newChord = Math.Max(10.0, newPosition.X - (origin.X + root.XOffsetMm));
                var newSpanPos = Math.Max(0.0, newPosition.Y - origin.Y);
                var newOrigin = origin with { Z = newPosition.Z };
                sections[0] = root with
                {
                    ChordMm = newChord,
                    SpanPositionMm = newSpanPos
                };
                return wing with
                {
                    Origin = newOrigin,
                    Sections = sections
                };
            }
            case "tip-le":
            {
                var oldTeX = origin.X + tip.XOffsetMm + tip.ChordMm;
                var newXOffset = newPosition.X - origin.X;
                var newChord = Math.Max(10.0, oldTeX - newPosition.X);
                var maxSpanPos = sections.Length >= 3 ? sections[2].SpanPositionMm : double.PositiveInfinity;
                var minSpanPos = Math.Min(root.SpanPositionMm + 10.0, maxSpanPos);
                var newSpanPos = ClampSafe(newPosition.Y - origin.Y, Math.Max(root.SpanPositionMm, minSpanPos), maxSpanPos);
                var dy = newSpanPos - root.SpanPositionMm;
                var newDihedralDeg = dy > 1e-6
                    ? Math.Clamp(
                        Math.Atan2(newPosition.Z - origin.Z, dy) * 180.0 / Math.PI,
                        -MaxDihedralDeg,
                        MaxDihedralDeg)
                    : root.DihedralDeg;
                sections[0] = root with { DihedralDeg = newDihedralDeg };
                sections[1] = tip with
                {
                    XOffsetMm = newXOffset,
                    ChordMm = newChord,
                    SpanPositionMm = newSpanPos,
                    DihedralDeg = newDihedralDeg
                };
                return wing with
                {
                    Sections = sections
                };
            }
            case "tip-te":
            {
                var newChord = Math.Max(10.0, newPosition.X - (origin.X + tip.XOffsetMm));
                var maxSpanPos = sections.Length >= 3 ? sections[2].SpanPositionMm : double.PositiveInfinity;
                var minSpanPos = Math.Min(root.SpanPositionMm + 10.0, maxSpanPos);
                var newSpanPos = ClampSafe(newPosition.Y - origin.Y, Math.Max(root.SpanPositionMm, minSpanPos), maxSpanPos);
                var dy = newSpanPos - root.SpanPositionMm;
                var newDihedralDeg = dy > 1e-6
                    ? Math.Clamp(
                        Math.Atan2(newPosition.Z - origin.Z, dy) * 180.0 / Math.PI,
                        -MaxDihedralDeg,
                        MaxDihedralDeg)
                    : root.DihedralDeg;
                sections[0] = root with { DihedralDeg = newDihedralDeg };
                sections[1] = tip with
                {
                    ChordMm = newChord,
                    SpanPositionMm = newSpanPos,
                    DihedralDeg = newDihedralDeg
                };
                return wing with
                {
                    Sections = sections
                };
            }
            default:
                return wing;
        }
    }

    private static IReadOnlyList<EditableControlPoint> BuildControlPoints(PlaneProject project)
    {
        var points = new List<EditableControlPoint>();

        foreach (var fuselage in project.Parts.OfType<FuselagePart>())
        {
            string[] stationLabels = ["胴体 機首", "胴体 中央", "胴体 尾部"];
            for (var i = 0; i < fuselage.Stations.Count; i++)
            {
                var st = fuselage.Stations[i];
                var label = i < stationLabels.Length ? stationLabels[i] : $"{fuselage.Name} St{i}";
                points.Add(new EditableControlPoint(
                    FormatFuselagePointId(fuselage.Id, i),
                    label,
                    new Point3D(st.XMm, st.WidthMm * 0.5, st.TopHeightMm)));
            }
        }

        foreach (var wing in project.Parts.OfType<WingPart>())
        {
            if (wing.Sections.Count < 2)
            {
                continue;
            }

            var origin = wing.Origin;
            var root = wing.Sections[0];
            var tip = wing.Sections[1];

            if (wing.Kind == PartKind.VTail)
            {
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "root-le"),
                    $"{wing.Name} 翼根前縁",
                    new Point3D(origin.X + root.XOffsetMm, origin.Y, origin.Z + root.SpanPositionMm)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "root-te"),
                    $"{wing.Name} 翼根後縁",
                    new Point3D(origin.X + root.XOffsetMm + root.ChordMm, origin.Y, origin.Z + root.SpanPositionMm)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "tip-le"),
                    $"{wing.Name} 翼端前縁",
                    new Point3D(origin.X + tip.XOffsetMm, origin.Y, origin.Z + tip.SpanPositionMm)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "tip-te"),
                    $"{wing.Name} 翼端後縁",
                    new Point3D(origin.X + tip.XOffsetMm + tip.ChordMm, origin.Y, origin.Z + tip.SpanPositionMm)));
            }
            else
            {
                var dy = tip.SpanPositionMm - root.SpanPositionMm;
                var tipZ = origin.Z + dy * Math.Tan(root.DihedralDeg * Math.PI / 180.0);

                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "root-le"),
                    $"{wing.Name} 翼根前縁",
                    new Point3D(origin.X + root.XOffsetMm, origin.Y + root.SpanPositionMm, origin.Z)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "root-te"),
                    $"{wing.Name} 翼根後縁",
                    new Point3D(origin.X + root.XOffsetMm + root.ChordMm, origin.Y + root.SpanPositionMm, origin.Z)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "tip-le"),
                    $"{wing.Name} 翼端前縁",
                    new Point3D(origin.X + tip.XOffsetMm, origin.Y + tip.SpanPositionMm, tipZ)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "tip-te"),
                    $"{wing.Name} 翼端後縁",
                    new Point3D(origin.X + tip.XOffsetMm + tip.ChordMm, origin.Y + tip.SpanPositionMm, tipZ)));
            }
        }

        return points;
    }

    private static FuselageRenderCache BuildFuselageRenderCache(FuselagePart? fuselage)
    {
        if (fuselage is null || fuselage.Stations.Count == 0)
        {
            return new FuselageRenderCache([], []);
        }

        var stations = fuselage.Stations;
        var xValues = new List<double>(stations.Count + LongitudinalSubdivisionCount + 1);
        foreach (var st in stations)
        {
            xValues.Add(st.XMm);
        }

        var firstX = stations[0].XMm;
        var lastX = stations[^1].XMm;
        if (lastX > firstX)
        {
            for (var i = 1; i < LongitudinalSubdivisionCount; i++)
            {
                xValues.Add(firstX + (lastX - firstX) * i / LongitudinalSubdivisionCount);
            }
        }

        xValues.Sort();
        var uniqueX = new List<double>(xValues.Count);
        foreach (var x in xValues)
        {
            if (uniqueX.Count == 0 || Math.Abs(x - uniqueX[^1]) > 1e-4)
            {
                uniqueX.Add(x);
            }
        }

        var longitudinalSamples = new List<FuselageLongitudinalSample>(uniqueX.Count);
        var contourByX = new Dictionary<double, IReadOnlyList<Point2D>>(uniqueX.Count);

        foreach (var x in uniqueX)
        {
            var profile = CrossSectionGenerator.GenerateAtX(fuselage, x, CachedContourSamples);
            var contour = profile.OuterContour;
            contourByX[x] = contour;

            if (contour.Count == 0)
            {
                longitudinalSamples.Add(new FuselageLongitudinalSample(x, 0.0, 0.0, 0.0, 0.0));
                continue;
            }

            var minY = double.PositiveInfinity;
            var maxY = double.NegativeInfinity;
            var minZ = double.PositiveInfinity;
            var maxZ = double.NegativeInfinity;
            foreach (var p in contour)
            {
                if (p.X < minY) minY = p.X;
                if (p.X > maxY) maxY = p.X;
                if (p.Y < minZ) minZ = p.Y;
                if (p.Y > maxZ) maxZ = p.Y;
            }

            longitudinalSamples.Add(new FuselageLongitudinalSample(x, minY, maxY, minZ, maxZ));
        }

        var stationContours = new List<IReadOnlyList<Point2D>>(stations.Count);
        foreach (var st in stations)
        {
            var matched = contourByX
                .FirstOrDefault(kvp => Math.Abs(kvp.Key - st.XMm) <= 1e-4)
                .Value;
            stationContours.Add(matched ?? CrossSectionGenerator.GenerateAtX(fuselage, st.XMm, CachedContourSamples).OuterContour);
        }

        return new FuselageRenderCache(longitudinalSamples, stationContours);
    }

    private static string FormatFuselagePointId(Guid partId, int stationIndex) =>
        $"fuselage:{partId:N}:st:{stationIndex}";

    private static string FormatWingPointId(Guid partId, string element) =>
        $"wing:{partId:N}:{element}";

    private static bool TryParseFuselagePointId(string pointId, out Guid partId, out int stationIndex)
    {
        partId = Guid.Empty;
        stationIndex = -1;
        var parts = pointId.Split(':');
        return parts.Length == 4
               && parts[0] == "fuselage"
               && parts[2] == "st"
               && Guid.TryParseExact(parts[1], "N", out partId)
               && int.TryParse(parts[3], out stationIndex);
    }

    private static bool TryParseWingPointId(string pointId, out Guid partId, out string element)
    {
        partId = Guid.Empty;
        element = string.Empty;
        var parts = pointId.Split(':');
        if (parts.Length == 3 && parts[0] == "wing" && Guid.TryParseExact(parts[1], "N", out partId))
        {
            element = parts[2];
            return true;
        }
        return false;
    }

    private static DocumentSessionController CreateDefaultSession()
    {
        var controller = new DocumentSessionController(new ProjectRepository());
        controller.NewInMemory(PlaneProject.CreateNew("Untitled"));
        return controller;
    }

    public static PlaneProject BuildDefaultSampleProject() => CreateSampleProject();

    private static PlaneProject CreateSampleProject()
    {
        var fuselage = new FuselagePart
        {
            Name = "Fuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Symmetry = true,
            Origin = Point3D.Zero,
            Stations =
            [
                new FuselageStation(
                    XMm: 0.0,
                    Preset: SectionPresetKind.Ellipse,
                    WidthMm: 36.0,
                    TopHeightMm: 22.0,
                    BottomHeightMm: 18.0),
                new FuselageStation(
                    XMm: 150.0,
                    Preset: SectionPresetKind.RoundedRectangle,
                    WidthMm: 68.0,
                    TopHeightMm: 42.0,
                    BottomHeightMm: 32.0,
                    CornerRadiusMm: 8.0),
                new FuselageStation(
                    XMm: 450.0,
                    Preset: SectionPresetKind.Ellipse,
                    WidthMm: 24.0,
                    TopHeightMm: 20.0,
                    BottomHeightMm: 14.0)
            ],
            HollowZones =
            [
                new HollowZone(
                    XStartMm: 60.0,
                    XEndMm: 300.0,
                    WallThicknessMm: 8.0,
                    MinInnerRadiusMm: 2.5,
                    MinRemainingThicknessMm: 1.0)
            ]
        };

        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 28.0),
            Sections =
            [
                new WingSection(
                    SpanPositionMm: 0.0,
                    ChordMm: 160.0,
                    XOffsetMm: 100.0,
                    DihedralDeg: 4.0,
                    IncidenceDeg: 2.0,
                    WashoutDeg: 0.0),
                new WingSection(
                    SpanPositionMm: 380.0,
                    ChordMm: 105.0,
                    XOffsetMm: 125.0,
                    DihedralDeg: 4.0,
                    IncidenceDeg: 2.0,
                    WashoutDeg: 1.5)
            ]
        };

        var project = PlaneProject.CreateNew("SampleFoamPlane") with
        {
            Parts = [fuselage, mainWing]
        };
        project.Validate();
        return project;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
