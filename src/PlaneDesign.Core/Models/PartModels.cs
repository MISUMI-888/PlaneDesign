using System.Collections.Immutable;
using System.Text.Json.Serialization;
using PlaneDesign.Core.Geometry;

namespace PlaneDesign.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PartKind
{
    Fuselage,
    MainWing,
    HTail,
    VTail,
    VTailAngled,
    Canard,
    Custom
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PartRole
{
    None,
    Fuselage,
    MainWing,
    HorizontalTail,
    VerticalTail,
    VTail,
    Canard,
    Auxiliary
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SpanEditMode
{
    /// <summary>上面図で投影翼幅を直接変更し、上反角に応じて展開半スパンを再計算する。</summary>
    ProjectedSpan,

    /// <summary>展開長を固定して上反角変化時に投影翼幅を再計算する。</summary>
    DevelopedSpan
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SectionPresetKind
{
    Ellipse,
    Circle,
    Rectangle,
    RoundedRectangle,
    Trapezoid,
    AsymmetricArch,
    Custom
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StationInterpolationMode
{
    Linear,
    Hermite
}

/// <summary>
/// パーツ配列の基底型。固定スロットを持たず、特殊形状機にも柔軟に対応する。
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "partType")]
[JsonDerivedType(typeof(FuselagePart), "fuselage")]
[JsonDerivedType(typeof(WingPart), "wing")]
[JsonDerivedType(typeof(CustomPart), "custom")]
public abstract record PlanePart
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required string Name { get; init; }
    public required PartKind Kind { get; init; }
    public PartRole Role { get; init; } = PartRole.None;
    public bool Symmetry { get; init; } = true;
    public Point3D Origin { get; init; } = Point3D.Zero;

    public virtual void Validate()
    {
        if (Id == Guid.Empty)
        {
            throw new ArgumentException("Part Id must not be empty.", nameof(Id));
        }

        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new ArgumentException("Part name must not be empty.", nameof(Name));
        }

        if (!Enum.IsDefined(Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "Invalid PartKind value.");
        }

        if (!Enum.IsDefined(Role))
        {
            throw new ArgumentOutOfRangeException(nameof(Role), Role, "Invalid PartRole value.");
        }

        var kindMatchesType = this switch
        {
            FuselagePart => Kind == PartKind.Fuselage,
            WingPart => Kind is PartKind.MainWing or PartKind.HTail or PartKind.VTail or PartKind.VTailAngled or PartKind.Canard,
            CustomPart => Kind == PartKind.Custom,
            _ => false
        };
        if (!kindMatchesType)
        {
            throw new ArgumentException(
                $"Part '{Name}' of type '{GetType().Name}' cannot have PartKind '{Kind}'.",
                nameof(Kind));
        }

        NumericGuards.EnsureFinite(Origin, nameof(Origin));
    }
}

public sealed record FuselageStation
{
    public FuselageStation(
        double XMm,
        SectionPresetKind Preset,
        double WidthMm,
        double TopHeightMm,
        double BottomHeightMm,
        double CornerRadiusMm = 0.0,
        double TopWidthRatio = 1.0,
        StationInterpolationMode Interpolation = StationInterpolationMode.Linear,
        IReadOnlyList<Point2D>? CustomContour = null)
    {
        this.XMm = XMm;
        this.Preset = Preset;
        this.WidthMm = WidthMm;
        this.TopHeightMm = TopHeightMm;
        this.BottomHeightMm = BottomHeightMm;
        this.CornerRadiusMm = CornerRadiusMm;
        this.TopWidthRatio = TopWidthRatio;
        this.Interpolation = Interpolation;
        _customContour = CustomContour is null ? null : ImmutableArray.CreateRange(CustomContour);
    }

    public double XMm { get; init; }
    public SectionPresetKind Preset { get; init; }
    public double WidthMm { get; init; }
    public double TopHeightMm { get; init; }
    public double BottomHeightMm { get; init; }
    public double CornerRadiusMm { get; init; }
    public double TopWidthRatio { get; init; }
    public StationInterpolationMode Interpolation { get; init; }

    private IReadOnlyList<Point2D>? _customContour;
    public IReadOnlyList<Point2D>? CustomContour
    {
        get => _customContour;
        init => _customContour = value is null ? null : ImmutableArray.CreateRange(value);
    }

    public void Validate()
    {
        NumericGuards.EnsureFinite(XMm, nameof(XMm));
        if (!Enum.IsDefined(Preset))
        {
            throw new ArgumentOutOfRangeException(nameof(Preset), Preset, "Invalid SectionPresetKind value.");
        }
        NumericGuards.EnsureNonNegative(WidthMm, nameof(WidthMm));
        NumericGuards.EnsureNonNegative(TopHeightMm, nameof(TopHeightMm));
        NumericGuards.EnsureNonNegative(BottomHeightMm, nameof(BottomHeightMm));
        NumericGuards.EnsureNonNegative(CornerRadiusMm, nameof(CornerRadiusMm));
        NumericGuards.EnsureNonNegative(TopWidthRatio, nameof(TopWidthRatio));
        if (!Enum.IsDefined(Interpolation))
        {
            throw new ArgumentOutOfRangeException(nameof(Interpolation), Interpolation, "Invalid StationInterpolationMode value.");
        }

        if (Preset == SectionPresetKind.Custom && CustomContour is not { Count: >= 3 })
        {
            throw new ArgumentException(
                "FuselageStation with Preset == Custom requires CustomContour with at least 3 points.",
                nameof(CustomContour));
        }

        if (CustomContour is not null)
        {
            foreach (var p in CustomContour)
            {
                NumericGuards.EnsureFinite(p, nameof(CustomContour));
            }
        }
    }
}

public sealed record HollowZone(
    double XStartMm,
    double XEndMm,
    double WallThicknessMm,
    double MinInnerRadiusMm = 0.0,
    double MinRemainingThicknessMm = 1.0,
    bool HasFrontBulkhead = true,
    bool HasRearBulkhead = true)
{
    public void Validate()
    {
        NumericGuards.EnsureFinite(XStartMm, nameof(XStartMm));
        NumericGuards.EnsureFinite(XEndMm, nameof(XEndMm));
        if (XEndMm <= XStartMm)
        {
            throw new ArgumentOutOfRangeException(nameof(XEndMm), XEndMm, "HollowZone XEndMm must be greater than XStartMm.");
        }

        NumericGuards.EnsurePositive(WallThicknessMm, nameof(WallThicknessMm));
        NumericGuards.EnsureNonNegative(MinInnerRadiusMm, nameof(MinInnerRadiusMm));
        NumericGuards.EnsurePositive(MinRemainingThicknessMm, nameof(MinRemainingThicknessMm));
    }
}

public sealed record FuselageFilletConfig(
    double ExtensionTabWidthMm = 8.0,
    double ExtensionTabLengthMm = 8.0,
    double OuterTabCornerRadiusMm = 0.0)
{
    public void Validate()
    {
        NumericGuards.EnsureNonNegative(ExtensionTabWidthMm, nameof(ExtensionTabWidthMm));
        NumericGuards.EnsureNonNegative(ExtensionTabLengthMm, nameof(ExtensionTabLengthMm));
        NumericGuards.EnsureNonNegative(OuterTabCornerRadiusMm, nameof(OuterTabCornerRadiusMm));
    }
}

public sealed record FuselagePart : PlanePart
{
    private IReadOnlyList<Point2D> _centerlineZ = ImmutableArray<Point2D>.Empty;
    private IReadOnlyList<Point2D> _widthProfile = ImmutableArray<Point2D>.Empty;
    private IReadOnlyList<Point2D> _topProfile = ImmutableArray<Point2D>.Empty;
    private IReadOnlyList<Point2D> _bottomProfile = ImmutableArray<Point2D>.Empty;
    private IReadOnlyList<FuselageStation> _stations = ImmutableArray<FuselageStation>.Empty;
    private IReadOnlyList<HollowZone> _hollowZones = ImmutableArray<HollowZone>.Empty;

    public IReadOnlyList<Point2D> CenterlineZ
    {
        get => _centerlineZ;
        init => _centerlineZ = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public IReadOnlyList<Point2D> WidthProfile
    {
        get => _widthProfile;
        init => _widthProfile = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public IReadOnlyList<Point2D> TopProfile
    {
        get => _topProfile;
        init => _topProfile = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public IReadOnlyList<Point2D> BottomProfile
    {
        get => _bottomProfile;
        init => _bottomProfile = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public IReadOnlyList<FuselageStation> Stations
    {
        get => _stations;
        init => _stations = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public IReadOnlyList<HollowZone> HollowZones
    {
        get => _hollowZones;
        init => _hollowZones = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public FuselageFilletConfig FilletConfig { get; init; } = new();

    public override void Validate()
    {
        base.Validate();
        ValidateProfile(CenterlineZ, nameof(CenterlineZ));
        ValidateProfile(WidthProfile, nameof(WidthProfile));
        ValidateProfile(TopProfile, nameof(TopProfile));
        ValidateProfile(BottomProfile, nameof(BottomProfile));

        ArgumentNullException.ThrowIfNull(Stations);
        for (var i = 0; i < Stations.Count; i++)
        {
            var station = Stations[i];
            ArgumentNullException.ThrowIfNull(station, nameof(Stations));
            station.Validate();
            if (i > 0 && station.XMm <= Stations[i - 1].XMm)
            {
                throw new ArgumentException(
                    $"Fuselage '{Name}' stations must be strictly ascending in XMm.",
                    nameof(Stations));
            }
        }

        ArgumentNullException.ThrowIfNull(HollowZones);
        foreach (var zone in HollowZones)
        {
            ArgumentNullException.ThrowIfNull(zone, nameof(HollowZones));
            zone.Validate();
        }

        if (HollowZones.Count > 1)
        {
            var sortedZones = HollowZones.OrderBy(z => z.XStartMm).ThenBy(z => z.XEndMm).ToArray();
            for (var i = 1; i < sortedZones.Length; i++)
            {
                if (sortedZones[i].XStartMm < sortedZones[i - 1].XEndMm)
                {
                    throw new ArgumentException(
                        $"Fuselage '{Name}' hollow zones must not overlap: [{sortedZones[i - 1].XStartMm}, {sortedZones[i - 1].XEndMm}] and [{sortedZones[i].XStartMm}, {sortedZones[i].XEndMm}].",
                        nameof(HollowZones));
                }
            }
        }

        ArgumentNullException.ThrowIfNull(FilletConfig);
        FilletConfig.Validate();
    }

    private static void ValidateProfile(IReadOnlyList<Point2D> profile, string name)
    {
        ArgumentNullException.ThrowIfNull(profile, name);
        for (var i = 0; i < profile.Count; i++)
        {
            var pt = profile[i];
            NumericGuards.EnsureFinite(pt, name);
            if (i > 0 && pt.X < profile[i - 1].X)
            {
                throw new ArgumentException($"Profile '{name}' must have non-decreasing X coordinates.", name);
            }
        }
    }
}

/// <summary>
/// 翼パーツの断面セクション定義。
/// </summary>
/// <param name="SpanPositionMm">
/// 投影スパン方向座標 (mm)。通常翼・水平尾翼・V尾翼では Y 座標、垂直尾翼 (VTail) では高さ Z 座標を表す。
/// </param>
public sealed record WingSection(
    double SpanPositionMm,
    double ChordMm,
    double XOffsetMm,
    double DihedralDeg = 0.0,
    double IncidenceDeg = 0.0,
    double WashoutDeg = 0.0,
    Guid? AirfoilId = null,
    int ChordPanels = 13,
    int SpanPanels = 12)
{
    [JsonIgnore]
    public double EffectiveAngleDeg => ViewProjection.ComputeEffectiveAngleDeg(IncidenceDeg, WashoutDeg);

    public void Validate()
    {
        NumericGuards.EnsureNonNegative(SpanPositionMm, nameof(SpanPositionMm));
        NumericGuards.EnsureNonNegative(ChordMm, nameof(ChordMm));
        NumericGuards.EnsureFinite(XOffsetMm, nameof(XOffsetMm));
        NumericGuards.EnsureFinite(DihedralDeg, nameof(DihedralDeg));
        if (Math.Abs(DihedralDeg) >= 89.9)
        {
            throw new ArgumentOutOfRangeException(
                nameof(DihedralDeg),
                DihedralDeg,
                "DihedralDeg must be strictly less than 89.9 degrees in absolute value.");
        }
        NumericGuards.EnsureFinite(IncidenceDeg, nameof(IncidenceDeg));
        NumericGuards.EnsureFinite(WashoutDeg, nameof(WashoutDeg));
        if (ChordPanels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(ChordPanels), ChordPanels, "ChordPanels must be >= 1.");
        }
        if (SpanPanels < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(SpanPanels), SpanPanels, "SpanPanels must be >= 1.");
        }
    }
}

public sealed record WingFilletConfig(
    bool Enabled = false,
    double FilletRadiusMm = 5.0,
    int BlockCount = 1)
{
    public void Validate()
    {
        NumericGuards.EnsureNonNegative(FilletRadiusMm, nameof(FilletRadiusMm));
        if (BlockCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(BlockCount), BlockCount, "BlockCount must be >= 1.");
        }
    }
}

public sealed record WingPart : PlanePart
{
    public const double DefaultPlateThicknessMm = 3.0;

    private IReadOnlyList<WingSection> _sections = ImmutableArray<WingSection>.Empty;

    public IReadOnlyList<WingSection> Sections
    {
        get => _sections;
        init => _sections = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public SpanEditMode SpanEditMode { get; init; } = SpanEditMode.ProjectedSpan;
    public WingFilletConfig? WingFillet { get; init; }

    /// <summary>
    /// 翼型が未選択（平板）のときに使用する板厚 (mm)。未指定時は <see cref="DefaultPlateThicknessMm"/> (3.0 mm) を適用する。
    /// </summary>
    public double? PlateThicknessMm { get; init; }

    [JsonIgnore]
    public bool IsFlatPlate => Sections.Count == 0 || Sections.All(static s => !s.AirfoilId.HasValue);

    [JsonIgnore]
    public double EffectivePlateThicknessMm => PlateThicknessMm ?? DefaultPlateThicknessMm;

    public override void Validate()
    {
        base.Validate();
        if (!Enum.IsDefined(SpanEditMode))
        {
            throw new ArgumentOutOfRangeException(nameof(SpanEditMode), SpanEditMode, "Invalid SpanEditMode value.");
        }

        if (PlateThicknessMm.HasValue)
        {
            NumericGuards.EnsurePositive(PlateThicknessMm.Value, nameof(PlateThicknessMm));
        }

        ArgumentNullException.ThrowIfNull(Sections);
        for (var i = 0; i < Sections.Count; i++)
        {
            var section = Sections[i];
            ArgumentNullException.ThrowIfNull(section, nameof(Sections));
            section.Validate();
            if (i > 0 && section.SpanPositionMm < Sections[i - 1].SpanPositionMm)
            {
                throw new ArgumentException(
                    $"Wing '{Name}' sections must be ordered by non-decreasing SpanPositionMm.",
                    nameof(Sections));
            }
        }

        WingFillet?.Validate();
    }
}

public sealed record CustomPart : PlanePart
{
    public ViewPlane Plane { get; init; } = ViewPlane.TopXY;

    private IReadOnlyList<Segment2D> _segments = ImmutableArray<Segment2D>.Empty;
    public IReadOnlyList<Segment2D> Segments
    {
        get => _segments;
        init => _segments = value is null ? null! : ImmutableArray.CreateRange(value);
    }
    public bool IsAuxiliary { get; init; }
    public bool RequireClosedLoop { get; init; }

    public override void Validate()
    {
        base.Validate();
        if (!Enum.IsDefined(Plane))
        {
            throw new ArgumentOutOfRangeException(nameof(Plane), Plane, "Invalid ViewPlane value.");
        }

        ArgumentNullException.ThrowIfNull(Segments);
        foreach (var seg in Segments)
        {
            ArgumentNullException.ThrowIfNull(seg, nameof(Segments));
            seg.Validate();
        }

        if (RequireClosedLoop)
        {
            var loopResult = ClosedLoopValidator.Validate(Segments);
            if (!loopResult.IsClosed)
            {
                var details = loopResult.Warnings.Count > 0
                    ? string.Join("; ", loopResult.Warnings)
                    : "Contour is not closed.";
                throw new InvalidOperationException(
                    $"CustomPart '{Name}' requires a closed loop, but validation failed: {details}");
            }
        }
    }
}
