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
public sealed partial class MainWindowViewModel : INotifyPropertyChanged, IDisposable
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
    private ProjectRepository? _historyRepository;

    private PlaneProject _currentProject;
    private PlaneProject? _previewProject;
    private CadToolMode _activeTool = CadToolMode.Select;
    private string _drawDimensionInputText = string.Empty;
    private bool _symmetryDrawEnabled;
    private bool _showAerodynamicCenter = true;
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
        : this(CreateDefaultSession(out var repository))
    {
        _historyRepository = repository;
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

    public bool ShowAerodynamicCenter
    {
        get => _showAerodynamicCenter;
        set
        {
            if (_showAerodynamicCenter == value)
            {
                return;
            }

            _showAerodynamicCenter = value;
            OnPropertyChanged();
        }
    }

    public string AerodynamicCenterReadoutText =>
        AeroSummary is { Exact: { } ex } && double.IsFinite(ex.AerodynamicCenter25XMm)
            ? string.Create(CultureInfo.InvariantCulture, $"X = {ex.AerodynamicCenter25XMm:F1} mm (25% MAC)")
            : "未計算";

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

    public void AddSymmetricNacelleOrBoom(string? name = null)
    {
        var count = Project.Parts.Count(static p => p is FuselagePart f && f.Role == PartRole.Auxiliary);
        var trimmedName = string.IsNullOrWhiteSpace(name)
            ? (count == 0 ? "Nacelle" : $"Nacelle {count + 1}")
            : name.Trim();

        var newPart = new FuselagePart
        {
            Name = trimmedName,
            Kind = PartKind.Fuselage,
            Role = PartRole.Auxiliary,
            Symmetry = true,
            Origin = new Point3D(120.0, 150.0, 0.0),
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 24.0, 12.0, 12.0),
                new FuselageStation(40.0, SectionPresetKind.Circle, 30.0, 15.0, 15.0),
                new FuselageStation(180.0, SectionPresetKind.Circle, 20.0, 10.0, 10.0)
            ]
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
        Session.ApplyLocalEdit(updatedProject, $"ナセル/ブーム追加: {trimmedName}");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == newPart.Id);
    }

    public void AddTwinVTail(string? name = null)
    {
        var count = Project.Parts.Count(static p => p is WingPart w && w.Kind == PartKind.VTail && w.Symmetry && Math.Abs(w.Origin.Y) > 1e-6);
        var trimmedName = string.IsNullOrWhiteSpace(name)
            ? (count == 0 ? "TwinVTail" : $"TwinVTail {count + 1}")
            : name.Trim();

        var newPart = new WingPart
        {
            Name = trimmedName,
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = true,
            Origin = new Point3D(365.0, 130.0, 12.0),
            PlateThicknessMm = WingPart.DefaultPlateThicknessMm,
            Sections =
            [
                new WingSection(0.0, 80.0, 0.0),
                new WingSection(100.0, 50.0, 20.0)
            ]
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
        Session.ApplyLocalEdit(updatedProject, $"双尾翼追加: {trimmedName}");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == newPart.Id);
    }

    public void SetPartSymmetry(Guid partId, bool symmetry)
    {
        var baseProject = Session.CurrentProject;
        var idx = -1;
        for (var i = 0; i < baseProject.Parts.Count; i++)
        {
            if (baseProject.Parts[i].Id == partId)
            {
                idx = i;
                break;
            }
        }

        if (idx < 0)
        {
            return;
        }

        var target = baseProject.Parts[idx];
        if (target.Symmetry == symmetry)
        {
            return;
        }

        PlanePart updatedPart = target switch
        {
            FuselagePart fuselage => fuselage with { Symmetry = symmetry },
            WingPart wing => wing with { Symmetry = symmetry },
            CustomPart custom => custom with { Symmetry = symmetry },
            _ => target
        };
        updatedPart.Validate();

        var parts = baseProject.Parts.ToArray();
        parts[idx] = updatedPart;
        var updatedProject = baseProject with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = parts
        };
        updatedProject.Validate();

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"左右対称を変更: {target.Name}");
    }

    public void UpdateWeightSettings(WeightSettings newSettings, string description = "重量・推進設定を更新")
    {
        ArgumentNullException.ThrowIfNull(newSettings);
        newSettings.Validate();

        var baseProject = Session.CurrentProject;
        var updatedProject = baseProject with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            WeightSettings = newSettings
        };
        updatedProject.Validate();

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, description);
    }

    public void RenameProject(string newName)
    {
        var baseProject = Session.CurrentProject;
        var trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("プロジェクト名は空にできません。", nameof(newName));
        }

        if (string.Equals(baseProject.Name, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        var updatedProject = PartDimensionEditor.RenameProject(baseProject, trimmed);
        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"プロジェクト名変更: {baseProject.Name} → {trimmed}");
    }

    public void RenamePart(Guid partId, string newName)
    {
        var baseProject = Session.CurrentProject;
        var target = baseProject.Parts.FirstOrDefault(p => p.Id == partId)
            ?? throw new KeyNotFoundException($"パーツ (ID: {partId}) が見つかりません。");

        var trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            throw new ArgumentException("パーツ名は空にできません。", nameof(newName));
        }

        if (string.Equals(target.Name, trimmed, StringComparison.Ordinal))
        {
            return;
        }

        var updatedProject = PartDimensionEditor.RenamePart(baseProject, partId, trimmed);
        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"パーツ名変更: {target.Name} → {trimmed}");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == partId);
    }

    public IReadOnlyList<HistoryEntryMetadata> ListHistory(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _historyRepository ??= new ProjectRepository();
        return _historyRepository.ListHistory(filePath);
    }

    public HistoryListResult ListHistoryByProjectId(string filePath, Guid projectId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _historyRepository ??= new ProjectRepository();
        return _historyRepository.ListHistoryByProjectId(filePath, projectId);
    }

    public void DeleteSelectedPart()
    {
        var target = SelectedPart;
        if (target is null)
        {
            return;
        }

        var baseProject = Session.CurrentProject;
        if (!baseProject.Parts.Any(p => p.Id == target.Id))
        {
            return;
        }

        var updatedProject = PartDimensionEditor.DeletePart(baseProject, target.Id);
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

    public int UpdateWingDimensions(
        Guid partId,
        Point3D newOrigin,
        int sectionIndex,
        WingSection updatedSection,
        Guid? airfoilId = null,
        double? plateThicknessMm = null,
        bool updateAirfoilAndThickness = false,
        WingFilletConfig? wingFillet = null,
        bool updateWingFillet = false)
    {
        ArgumentNullException.ThrowIfNull(updatedSection);

        var updatedProject = PartDimensionEditor.UpdateWingOriginAndSection(
            Session.CurrentProject,
            partId,
            newOrigin,
            sectionIndex,
            updatedSection,
            out var resolvedIndex);

        if (updateAirfoilAndThickness)
        {
            updatedProject = PartDimensionEditor.SetWingAirfoilAndPlateThickness(
                updatedProject,
                partId,
                airfoilId,
                plateThicknessMm);
        }

        if (updateWingFillet)
        {
            wingFillet?.Validate();
            var wingIndex = -1;
            WingPart? targetWing = null;
            for (var i = 0; i < updatedProject.Parts.Count; i++)
            {
                if (updatedProject.Parts[i].Id == partId)
                {
                    wingIndex = i;
                    targetWing = updatedProject.Parts[i] as WingPart;
                    break;
                }
            }

            if (wingIndex < 0 || targetWing is null)
            {
                throw new InvalidOperationException("指定されたパーツは WingPart ではありません。");
            }

            var updatedWing = targetWing with { WingFillet = wingFillet };
            updatedWing.Validate();
            var parts = updatedProject.Parts.ToArray();
            parts[wingIndex] = updatedWing;
            updatedProject = updatedProject with
            {
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Parts = parts
            };
            updatedProject.Validate();
        }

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
        OnPropertyChanged(nameof(AerodynamicCenterReadoutText));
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
            OnPropertyChanged(nameof(AerodynamicCenterReadoutText));
            OnPropertyChanged(nameof(AeroSummaryText));
        }
    }

    private static DocumentSessionController CreateDefaultSession(out ProjectRepository repository)
    {
        repository = new ProjectRepository();
        var controller = new DocumentSessionController(repository);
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
