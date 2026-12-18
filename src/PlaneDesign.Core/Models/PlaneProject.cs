namespace PlaneDesign.Core.Models;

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

public sealed record WeightSettings(
    double FoamDensityGPerCm3 = 0.0104,
    bool IsMultiEngine = false,
    bool IsAutonomous = false,
    IReadOnlyList<WeightItem>? CustomItems = null)
{
    public void Validate()
    {
        NumericGuards.EnsurePositive(FoamDensityGPerCm3, nameof(FoamDensityGPerCm3));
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
    public IReadOnlyList<PlanePart> Parts { get; init; } = [];
    public IReadOnlyList<AirfoilData> Airfoils { get; init; } = [];
    public AeroEnvironmentSettings AeroSettings { get; init; } = new();
    public WeightSettings WeightSettings { get; init; } = new();
    public AeroEdgeMappingConfig? AeroEdgeMapping { get; init; }
    public IReadOnlyList<double>? PolarReynolds { get; init; }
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
        if (PolarReynolds is not null)
        {
            foreach (var reynolds in PolarReynolds)
            {
                NumericGuards.EnsurePositive(reynolds, nameof(PolarReynolds));
            }
        }
    }
}
