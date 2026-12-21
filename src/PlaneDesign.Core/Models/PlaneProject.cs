using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace PlaneDesign.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PropulsionLayout
{
    Single,
    TwinWingMounted,
    TwinPushPull,
    TwinCoaxial
}

public sealed record AeroEnvironmentSettings(
    double TemperatureC = 20.0,
    double PressureHpa = 1013.25,
    double? DensityOverrideKgM3 = null,
    double? KinematicViscosityOverrideM2S = null,
    double? AssumedSpeedOverrideMs = null)
{
    public void Validate()
    {
        NumericGuards.EnsureFinite(TemperatureC, nameof(TemperatureC));
        if (TemperatureC <= -273.15)
        {
            throw new ArgumentOutOfRangeException(
                nameof(TemperatureC),
                TemperatureC,
                "TemperatureC must be greater than absolute zero (-273.15 °C).");
        }

        NumericGuards.EnsurePositive(PressureHpa, nameof(PressureHpa));
        if (DensityOverrideKgM3.HasValue)
        {
            NumericGuards.EnsurePositive(DensityOverrideKgM3.Value, nameof(DensityOverrideKgM3));
        }
        if (KinematicViscosityOverrideM2S.HasValue)
        {
            NumericGuards.EnsurePositive(KinematicViscosityOverrideM2S.Value, nameof(KinematicViscosityOverrideM2S));
        }
        if (AssumedSpeedOverrideMs.HasValue)
        {
            NumericGuards.EnsurePositive(AssumedSpeedOverrideMs.Value, nameof(AssumedSpeedOverrideMs));
        }
    }
}

public sealed record WeightItem(
    Guid Id,
    string Name,
    string Category,
    double MassGrams,
    int Quantity,
    Point3D CenterOfGravityMm,
    double? MinMassGrams = null,
    double? MaxMassGrams = null)
{
    public void Validate()
    {
        if (Id == Guid.Empty)
        {
            throw new ArgumentException("WeightItem Id must not be empty.", nameof(Id));
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new ArgumentException("WeightItem name must not be empty.", nameof(Name));
        }
        if (string.IsNullOrWhiteSpace(Category))
        {
            throw new ArgumentException("WeightItem category must not be empty.", nameof(Category));
        }
        NumericGuards.EnsureNonNegative(MassGrams, nameof(MassGrams));
        if (Quantity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Quantity), Quantity, "Quantity must be >= 0.");
        }
        NumericGuards.EnsureFinite(CenterOfGravityMm, nameof(CenterOfGravityMm));
        if (MinMassGrams.HasValue)
        {
            NumericGuards.EnsureNonNegative(MinMassGrams.Value, nameof(MinMassGrams));
        }
        if (MaxMassGrams.HasValue)
        {
            NumericGuards.EnsureNonNegative(MaxMassGrams.Value, nameof(MaxMassGrams));
        }
        if (MinMassGrams.HasValue && MaxMassGrams.HasValue && MinMassGrams.Value > MaxMassGrams.Value)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MinMassGrams),
                MinMassGrams.Value,
                $"MinMassGrams ({MinMassGrams.Value}) must be <= MaxMassGrams ({MaxMassGrams.Value}).");
        }
    }
}

public sealed record WeightSettings
{
    public WeightSettings(
        double FoamDensityGPerCm3 = 0.0104,
        bool IsMultiEngine = false,
        bool IsAutonomous = false,
        IReadOnlyList<WeightItem>? CustomItems = null,
        PropulsionLayout PropulsionLayout = PropulsionLayout.Single)
    {
        this.FoamDensityGPerCm3 = FoamDensityGPerCm3;
        this.IsMultiEngine = IsMultiEngine;
        this.IsAutonomous = IsAutonomous;
        _customItems = CustomItems is null ? null : ImmutableArray.CreateRange(CustomItems);
        this.PropulsionLayout = PropulsionLayout;
    }

    public double FoamDensityGPerCm3 { get; init; }
    public bool IsMultiEngine { get; init; }
    public bool IsAutonomous { get; init; }

    private IReadOnlyList<WeightItem>? _customItems;
    public IReadOnlyList<WeightItem>? CustomItems
    {
        get => _customItems;
        init => _customItems = value is null ? null : ImmutableArray.CreateRange(value);
    }

    public PropulsionLayout PropulsionLayout { get; init; }

    [JsonIgnore]
    public bool EffectiveIsMultiEngine => IsMultiEngine || PropulsionLayout != PropulsionLayout.Single;

    public void Validate()
    {
        NumericGuards.EnsurePositive(FoamDensityGPerCm3, nameof(FoamDensityGPerCm3));
        if (!Enum.IsDefined(PropulsionLayout))
        {
            throw new ArgumentOutOfRangeException(
                nameof(PropulsionLayout),
                PropulsionLayout,
                "Invalid PropulsionLayout value.");
        }

        if (CustomItems is not null)
        {
            foreach (var item in CustomItems)
            {
                ArgumentNullException.ThrowIfNull(item, nameof(CustomItems));
                item.Validate();
            }
        }
    }
}

public sealed record AeroEdgeMappingConfig(
    Guid? MainWingId = null,
    Guid? HTailId = null,
    Guid? VTailId = null,
    Guid? FuselageId = null,
    double? HTailMomentArmOverrideMm = null,
    double? VTailMomentArmOverrideMm = null)
{
    public void Validate()
    {
        if (MainWingId == Guid.Empty)
        {
            throw new ArgumentException("MainWingId must not be empty when specified.", nameof(MainWingId));
        }

        if (HTailId == Guid.Empty)
        {
            throw new ArgumentException("HTailId must not be empty when specified.", nameof(HTailId));
        }

        if (VTailId == Guid.Empty)
        {
            throw new ArgumentException("VTailId must not be empty when specified.", nameof(VTailId));
        }

        if (FuselageId == Guid.Empty)
        {
            throw new ArgumentException("FuselageId must not be empty when specified.", nameof(FuselageId));
        }

        if (HTailMomentArmOverrideMm.HasValue)
        {
            NumericGuards.EnsurePositive(HTailMomentArmOverrideMm.Value, nameof(HTailMomentArmOverrideMm));
        }

        if (VTailMomentArmOverrideMm.HasValue)
        {
            NumericGuards.EnsurePositive(VTailMomentArmOverrideMm.Value, nameof(VTailMomentArmOverrideMm));
        }
    }
}

/// <summary>
/// PlaneDesign プロジェクトファイル (.pdes.json) のルートモデル。
/// </summary>
public sealed record PlaneProject
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;
    public Guid ProjectId { get; init; } = Guid.NewGuid();
    public long Revision { get; init; } = 1;
    public required string Name { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    private IReadOnlyList<PlanePart> _parts = ImmutableArray<PlanePart>.Empty;
    public IReadOnlyList<PlanePart> Parts
    {
        get => _parts;
        init => _parts = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    private IReadOnlyList<AirfoilData> _airfoils = ImmutableArray<AirfoilData>.Empty;
    public IReadOnlyList<AirfoilData> Airfoils
    {
        get => _airfoils;
        init => _airfoils = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public AeroEnvironmentSettings AeroSettings { get; init; } = new();
    public WeightSettings WeightSettings { get; init; } = new();
    public AeroEdgeMappingConfig? AeroEdgeMapping { get; init; }

    private IReadOnlyList<double>? _polarReynolds;
    public IReadOnlyList<double>? PolarReynolds
    {
        get => _polarReynolds;
        init => _polarReynolds = value is null ? null : ImmutableArray.CreateRange(value);
    }

    public string Notes { get; init; } = string.Empty;

    public static PlaneProject CreateNew(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Project name must not be empty.", nameof(name));
        }

        return new PlaneProject
        {
            SchemaVersion = CurrentSchemaVersion,
            ProjectId = Guid.NewGuid(),
            Revision = 1,
            Name = name.Trim(),
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = [],
            Airfoils = [],
            AeroSettings = new AeroEnvironmentSettings(),
            WeightSettings = new WeightSettings()
        };
    }

    public void Validate()
    {
        if (SchemaVersion < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(SchemaVersion), SchemaVersion, "SchemaVersion must be >= 1.");
        }
        if (ProjectId == Guid.Empty)
        {
            throw new ArgumentException("ProjectId must not be empty.", nameof(ProjectId));
        }
        if (Revision < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Revision), Revision, "Revision must be >= 1.");
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new ArgumentException("Project name must not be empty.", nameof(Name));
        }

        ArgumentNullException.ThrowIfNull(Airfoils);
        ArgumentNullException.ThrowIfNull(Parts);
        ArgumentNullException.ThrowIfNull(AeroSettings);
        ArgumentNullException.ThrowIfNull(WeightSettings);

        var airfoilIds = new HashSet<Guid>();
        foreach (var airfoil in Airfoils)
        {
            ArgumentNullException.ThrowIfNull(airfoil, nameof(Airfoils));
            airfoil.Validate();
            if (!airfoilIds.Add(airfoil.Id))
            {
                throw new InvalidOperationException($"Duplicate airfoil Id detected: {airfoil.Id}");
            }
        }

        var partIds = new HashSet<Guid>();
        foreach (var part in Parts)
        {
            ArgumentNullException.ThrowIfNull(part, nameof(Parts));
            part.Validate();
            if (!partIds.Add(part.Id))
            {
                throw new InvalidOperationException($"Duplicate part Id detected: {part.Id}");
            }

            if (part is WingPart wing)
            {
                foreach (var sec in wing.Sections)
                {
                    if (sec.AirfoilId.HasValue && !airfoilIds.Contains(sec.AirfoilId.Value))
                    {
                        throw new InvalidOperationException(
                            $"Wing '{wing.Name}' references missing embedded airfoil Id '{sec.AirfoilId.Value}'.");
                    }
                }
            }
        }

        AeroSettings.Validate();
        WeightSettings.Validate();
        AeroEdgeMapping?.Validate();
        if (AeroEdgeMapping is { } mapping)
        {
            ValidateMappingReference(
                Parts,
                mapping.MainWingId,
                nameof(AeroEdgeMappingConfig.MainWingId),
                static part => part is WingPart wing && wing.Kind == PartKind.MainWing,
                "MainWing");
            ValidateMappingReference(
                Parts,
                mapping.HTailId,
                nameof(AeroEdgeMappingConfig.HTailId),
                static part => part is WingPart wing && wing.Kind is PartKind.HTail or PartKind.VTailAngled or PartKind.Canard,
                "HTail");
            ValidateMappingReference(
                Parts,
                mapping.VTailId,
                nameof(AeroEdgeMappingConfig.VTailId),
                static part => part is WingPart wing && wing.Kind is PartKind.VTail or PartKind.VTailAngled,
                "VTail");
            ValidateMappingReference(
                Parts,
                mapping.FuselageId,
                nameof(AeroEdgeMappingConfig.FuselageId),
                static part => part is FuselagePart,
                "Fuselage");
        }
        if (PolarReynolds is not null)
        {
            foreach (var reynolds in PolarReynolds)
            {
                NumericGuards.EnsurePositive(reynolds, nameof(PolarReynolds));
            }
        }
    }

    private static void ValidateMappingReference(
        IReadOnlyList<PlanePart> parts,
        Guid? partId,
        string fieldName,
        Func<PlanePart, bool> kindMatches,
        string expectedLabel)
    {
        if (!partId.HasValue)
        {
            return;
        }

        PlanePart? target = null;
        foreach (var part in parts)
        {
            if (part.Id == partId.Value)
            {
                target = part;
                break;
            }
        }

        if (target is null)
        {
            throw new InvalidOperationException(
                $"AeroEdgeMapping.{fieldName} references missing part Id '{partId.Value}'.");
        }

        if (!kindMatches(target))
        {
            throw new InvalidOperationException(
                $"AeroEdgeMapping.{fieldName} references part '{target.Name}' (Id: {target.Id}, Kind: {target.Kind}), which is not a valid {expectedLabel} part.");
        }
    }
}
