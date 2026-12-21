using System.Globalization;
using System.Text.Json;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Weight;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// 空力環境・解析設定、ポーラー Reynolds 数、翼解析パラメータ、重量設定、
/// 空力計算・重量 CG 計算を扱う MCP ツールハンドラ。
/// </summary>
public sealed class AeroWeightToolHandlers
{
    private const int MaxGeneratedPolarReCount = 1000;
    private const double DefaultFallbackMassKg = 0.2;
    private const double LowReCautionThreshold = 50_000.0;
    private const double LowReSeparationRiskThreshold = 28_000.0;

    private readonly McpToolContext _context;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public AeroWeightToolHandlers(McpToolContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _definitions = BuildDefinitions();
    }

    public IReadOnlyList<McpToolDefinition> GetToolDefinitions() => _definitions;

    public bool TryHandle(string toolName, JsonElement args, out McpToolExecutionResult result)
    {
        switch (toolName)
        {
            case "set_aero_edge_mapping":
            case "set_aero_environment":
            case "set_wing_analysis_params":
            case "set_polar_re_range":
            case "set_weight_items":
                result = McpArgParsers.ExecuteProjectMutation(_context, toolName, args, (current, toolArgs) =>
                {
                    if (!TryApplyMutation(toolName, current, toolArgs, out var updated, out var details))
                    {
                        throw new InvalidOperationException($"Unsupported mutation tool '{toolName}'.");
                    }

                    return (updated, details);
                });
                return true;

            case "compute_aerodynamics":
                result = HandleComputeAerodynamics(args);
                return true;
            case "compute_weight_and_cg":
                result = HandleComputeWeightAndCg(args);
                return true;

            default:
                result = default!;
                return false;
        }
    }

    public bool TryApplyMutation(
        string toolName,
        PlaneProject current,
        JsonElement args,
        out PlaneProject updated,
        out object? details)
    {
        ArgumentNullException.ThrowIfNull(current);

        switch (toolName)
        {
            case "set_aero_edge_mapping":
                (updated, details) = ApplySetAeroEdgeMapping(current, args);
                return true;
            case "set_aero_environment":
                (updated, details) = ApplySetAeroEnvironment(current, args);
                return true;
            case "set_wing_analysis_params":
                (updated, details) = ApplySetWingAnalysisParams(current, args);
                return true;
            case "set_polar_re_range":
                (updated, details) = ApplySetPolarReRange(current, args);
                return true;
            case "set_weight_items":
                (updated, details) = ApplySetWeightItems(current, args);
                return true;
            default:
                updated = current;
                details = null;
                return false;
        }
    }

    private static (PlaneProject Updated, object? Details) ApplySetAeroEdgeMapping(PlaneProject current, JsonElement args)
    {
        var mainWingId = McpToolContext.GetOptionalGuid(args, "main_wing_id");
        var hTailId = McpToolContext.GetOptionalGuid(args, "h_tail_id");
        var vTailId = McpToolContext.GetOptionalGuid(args, "v_tail_id");
        var fuselageId = McpToolContext.GetOptionalGuid(args, "fuselage_id");
        var hTailArmOverrideMm = McpToolContext.GetOptionalDouble(args, "h_tail_moment_arm_override_mm");
        var vTailArmOverrideMm = McpToolContext.GetOptionalDouble(args, "v_tail_moment_arm_override_mm");
        var hasPersistentArg = mainWingId is not null
            || hTailId is not null
            || vTailId is not null
            || fuselageId is not null
            || hTailArmOverrideMm is not null
            || vTailArmOverrideMm is not null;

        if (!hasPersistentArg)
        {
            if (McpToolContext.GetOptionalProperty(args, "edge_mapping").HasValue)
            {
                throw new ArgumentException(
                    "Argument 'edge_mapping' is not supported because generic edge mappings are not persisted. Provide 'main_wing_id', 'h_tail_id', 'v_tail_id', 'fuselage_id', 'h_tail_moment_arm_override_mm', or 'v_tail_moment_arm_override_mm'.",
                    "edge_mapping");
            }

            throw new ArgumentException(
                "At least one of 'main_wing_id', 'h_tail_id', 'v_tail_id', 'fuselage_id', 'h_tail_moment_arm_override_mm', or 'v_tail_moment_arm_override_mm' must be provided.");
        }

        if (hTailArmOverrideMm.HasValue)
        {
            NumericGuards.EnsurePositive(hTailArmOverrideMm.Value, "h_tail_moment_arm_override_mm");
        }
        if (vTailArmOverrideMm.HasValue)
        {
            NumericGuards.EnsurePositive(vTailArmOverrideMm.Value, "v_tail_moment_arm_override_mm");
        }

        var parts = current.Parts.ToArray();

        if (mainWingId.HasValue)
        {
            var idx = McpArgParsers.FindPartIndexOrThrow<WingPart>(parts, mainWingId.Value, "main_wing_id");
            ClearConflictingRole(parts, idx, PartRole.MainWing);
            parts[idx] = parts[idx] with { Role = PartRole.MainWing };
        }

        if (hTailId.HasValue && vTailId.HasValue && hTailId.Value == vTailId.Value)
        {
            var idx = McpArgParsers.FindPartIndexOrThrow<WingPart>(parts, hTailId.Value, "h_tail_id");
            var role = parts[idx].Kind == PartKind.VTailAngled ? PartRole.VTail : PartRole.HorizontalTail;
            ClearConflictingRole(parts, idx, role);
            parts[idx] = parts[idx] with { Role = role };
        }
        else
        {
            if (hTailId.HasValue)
            {
                var idx = McpArgParsers.FindPartIndexOrThrow<WingPart>(parts, hTailId.Value, "h_tail_id");
                ClearConflictingRole(parts, idx, PartRole.HorizontalTail);
                parts[idx] = parts[idx] with { Role = PartRole.HorizontalTail };
            }

            if (vTailId.HasValue)
            {
                var idx = McpArgParsers.FindPartIndexOrThrow<WingPart>(parts, vTailId.Value, "v_tail_id");
                ClearConflictingRole(parts, idx, PartRole.VerticalTail);
                parts[idx] = parts[idx] with { Role = PartRole.VerticalTail };
            }
        }

        if (fuselageId.HasValue)
        {
            var idx = McpArgParsers.FindPartIndexOrThrow<FuselagePart>(parts, fuselageId.Value, "fuselage_id");
            ClearConflictingRole(parts, idx, PartRole.Fuselage);
            parts[idx] = parts[idx] with { Role = PartRole.Fuselage };
        }

        var existingMapping = current.AeroEdgeMapping;
        var mergedMapping = new AeroEdgeMappingConfig(
            MainWingId: mainWingId ?? existingMapping?.MainWingId,
            HTailId: hTailId ?? existingMapping?.HTailId,
            VTailId: vTailId ?? existingMapping?.VTailId,
            FuselageId: fuselageId ?? existingMapping?.FuselageId,
            HTailMomentArmOverrideMm: hTailArmOverrideMm ?? existingMapping?.HTailMomentArmOverrideMm,
            VTailMomentArmOverrideMm: vTailArmOverrideMm ?? existingMapping?.VTailMomentArmOverrideMm);
        mergedMapping.Validate();

        var updatedProject = current with
        {
            Parts = parts,
            AeroEdgeMapping = mergedMapping
        };

        var details = new
        {
            mainWingId = mergedMapping.MainWingId,
            hTailId = mergedMapping.HTailId,
            vTailId = mergedMapping.VTailId,
            fuselageId = mergedMapping.FuselageId,
            hTailMomentArmOverrideMm = mergedMapping.HTailMomentArmOverrideMm,
            vTailMomentArmOverrideMm = mergedMapping.VTailMomentArmOverrideMm,
            updatedPartRoles = parts
                .Where(static p => p.Role != PartRole.None)
                .Select(static p => new { partId = p.Id, name = p.Name, kind = p.Kind.ToString(), role = p.Role.ToString() })
                .ToArray()
        };

        return (updatedProject, details);
    }

    private static (PlaneProject Updated, object? Details) ApplySetAeroEnvironment(PlaneProject current, JsonElement args)
    {
        var temperatureC = McpToolContext.GetRequiredDouble(args, "temperature_c");
        var pressureHpa = McpToolContext.GetRequiredDouble(args, "pressure_hpa");
        var densityOverride = McpToolContext.GetOptionalDouble(args, "density_override");
        var viscosityOverride = McpToolContext.GetOptionalDouble(args, "viscosity_override");
        var speedOverrideMs = McpToolContext.GetOptionalDouble(args, "speed_override_ms");

        var settings = new AeroEnvironmentSettings(
            TemperatureC: temperatureC,
            PressureHpa: pressureHpa,
            DensityOverrideKgM3: densityOverride,
            KinematicViscosityOverrideM2S: viscosityOverride,
            AssumedSpeedOverrideMs: speedOverrideMs);
        settings.Validate();

        var atmosphere = AtmosphereModel.Compute(settings);
        var updatedProject = current with { AeroSettings = settings };

        return (updatedProject, new
        {
            aeroSettings = settings,
            atmosphere
        });
    }

    private static (PlaneProject Updated, object? Details) ApplySetWingAnalysisParams(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var sectionsElem = McpToolContext.GetRequiredProperty(args, "sections");
        var spanEditModeStr = McpToolContext.GetOptionalString(args, "span_edit_mode");

        if (sectionsElem.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("Argument 'sections' must be a JSON array.", "sections");
        }

        var sectionCount = sectionsElem.GetArrayLength();
        if (sectionCount == 0)
        {
            throw new ArgumentException("Argument 'sections' must contain at least one section.", "sections");
        }

        var partIndex = McpArgParsers.FindPartIndexOrThrow<WingPart>(current.Parts, partId, "part_id");
        var existingWing = (WingPart)current.Parts[partIndex];
        var airfoilIds = current.Airfoils.Select(static a => a.Id).ToHashSet();

        var sections = new List<WingSection>(sectionCount);
        for (var i = 0; i < sectionCount; i++)
        {
            var secElem = sectionsElem[i];
            if (secElem.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException($"Section at index {i} must be a JSON object.", "sections");
            }

            var spanPosMm = McpToolContext.GetRequiredDouble(secElem, "span_position_mm");
            var chordMm = McpToolContext.GetRequiredDouble(secElem, "chord_mm");
            var xOffsetMm = McpToolContext.GetRequiredDouble(secElem, "x_offset_mm");
            var dihedralDeg = McpToolContext.GetOptionalDouble(secElem, "dihedral_deg") ?? 0.0;
            var incidenceDeg = McpToolContext.GetOptionalDouble(secElem, "incidence_deg") ?? 0.0;
            var washoutDeg = McpToolContext.GetOptionalDouble(secElem, "washout_deg") ?? 0.0;
            var chordPanels = McpToolContext.GetOptionalInt(secElem, "chord_panels") ?? 13;
            var spanPanels = McpToolContext.GetOptionalInt(secElem, "span_panels") ?? 12;
            var airfoilId = McpToolContext.GetOptionalGuid(secElem, "airfoil_id");

            if (airfoilId.HasValue && !airfoilIds.Contains(airfoilId.Value))
            {
                throw new ArgumentException(
                    $"Section {i} references missing embedded airfoil Id '{airfoilId.Value}'.",
                    "sections");
            }

            var section = new WingSection(
                SpanPositionMm: spanPosMm,
                ChordMm: chordMm,
                XOffsetMm: xOffsetMm,
                DihedralDeg: dihedralDeg,
                IncidenceDeg: incidenceDeg,
                WashoutDeg: washoutDeg,
                AirfoilId: airfoilId,
                ChordPanels: chordPanels,
                SpanPanels: spanPanels);
            section.Validate();
            sections.Add(section);
        }

        var spanEditMode = spanEditModeStr is not null
            ? McpArgParsers.ParseSpanEditMode(spanEditModeStr)
            : existingWing.SpanEditMode;

        var updatedWing = existingWing with
        {
            Sections = sections,
            SpanEditMode = spanEditMode
        };
        updatedWing.Validate();

        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIndex, updatedWing);
        var updatedProject = current with { Parts = updatedParts };

        return (updatedProject, new
        {
            partId = updatedWing.Id,
            name = updatedWing.Name,
            spanEditMode = updatedWing.SpanEditMode.ToString(),
            sectionCount = updatedWing.Sections.Count,
            sections = updatedWing.Sections
        });
    }

    private static (PlaneProject Updated, object? Details) ApplySetPolarReRange(PlaneProject current, JsonElement args)
    {
        var reListElem = McpToolContext.GetOptionalProperty(args, "re_list");
        var reMin = McpToolContext.GetOptionalDouble(args, "re_min");
        var reMax = McpToolContext.GetOptionalDouble(args, "re_max");
        var reStep = McpToolContext.GetOptionalDouble(args, "re_step");

        var hasRangeArg = reMin.HasValue || reMax.HasValue || reStep.HasValue;
        if (reListElem.HasValue && hasRangeArg)
        {
            throw new ArgumentException("Specify either 're_list' or ('re_min', 're_max', 're_step'), not both.");
        }

        var warnings = new List<string>();
        List<double> reValues;

        if (reListElem.HasValue)
        {
            if (reListElem.Value.ValueKind != JsonValueKind.Array || reListElem.Value.GetArrayLength() == 0)
            {
                throw new ArgumentException("Argument 're_list' must be a non-empty JSON array of positive numbers.", "re_list");
            }

            var rawList = new List<double>(reListElem.Value.GetArrayLength());
            for (var i = 0; i < reListElem.Value.GetArrayLength(); i++)
            {
                var elem = reListElem.Value[i];
                if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDouble(out var re))
                {
                    throw new ArgumentException($"Element re_list[{i}] must be a finite positive number.", "re_list");
                }

                NumericGuards.EnsurePositive(re, $"re_list[{i}]");
                rawList.Add(re);
            }

            reValues = rawList;
        }
        else if (reMin.HasValue && reMax.HasValue && reStep.HasValue)
        {
            NumericGuards.EnsurePositive(reMin.Value, "re_min");
            NumericGuards.EnsurePositive(reMax.Value, "re_max");
            NumericGuards.EnsurePositive(reStep.Value, "re_step");

            if (reMin.Value > reMax.Value)
            {
                throw new ArgumentOutOfRangeException(
                    "re_min",
                    reMin.Value,
                    $"re_min ({reMin.Value}) must be <= re_max ({reMax.Value}).");
            }

            var estimatedCount = (reMax.Value - reMin.Value) / reStep.Value + 1.0;
            if (estimatedCount > MaxGeneratedPolarReCount)
            {
                throw new ArgumentOutOfRangeException(
                    "re_step",
                    reStep.Value,
                    $"Re range would generate more than {MaxGeneratedPolarReCount} entries; increase 're_step'.");
            }

            reValues = [];
            var stepEpsilon = reStep.Value * 1e-9;
            for (var i = 0; i < MaxGeneratedPolarReCount; i++)
            {
                var candidate = reMin.Value + i * reStep.Value;
                if (candidate > reMax.Value + stepEpsilon)
                {
                    break;
                }

                reValues.Add(Math.Round(Math.Min(candidate, reMax.Value), 6));
            }
        }
        else
        {
            throw new ArgumentException("Provide either 're_list' or all three of 're_min', 're_max', and 're_step'.");
        }

        // XFLR5 丸め値 (Re0.03 等) 衝突および低 Re 注意帯の検証
        var roundedGroups = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var roundedLabels = new List<object>(reValues.Count);
        var exactDuplicates = new HashSet<double>();
        var seenExact = new HashSet<double>();

        foreach (var re in reValues)
        {
            if (!seenExact.Add(re))
            {
                exactDuplicates.Add(re);
            }

            var label = McpArgParsers.FormatXflr5ReLabel(re);
            roundedLabels.Add(new { re, xflr5Label = label });

            if (!roundedGroups.TryGetValue(label, out var bucket))
            {
                bucket = [];
                roundedGroups[label] = bucket;
            }

            if (!bucket.Any(existing => Math.Abs(existing - re) <= 1e-6))
            {
                bucket.Add(re);
            }
        }

        if (exactDuplicates.Count > 0)
        {
            warnings.Add(
                $"Exact duplicate Reynolds numbers detected: {string.Join(", ", exactDuplicates.OrderBy(static v => v).Select(static v => v.ToString("0.##", CultureInfo.InvariantCulture)))}.");
        }

        var hasRoundedCollisions = false;
        foreach (var (label, bucket) in roundedGroups)
        {
            if (bucket.Count > 1)
            {
                hasRoundedCollisions = true;
                var formatted = string.Join(", ", bucket.Select(static v => v.ToString("0.##", CultureInfo.InvariantCulture)));
                warnings.Add(
                    $"DUPLICATE_ROUNDED_RE: Distinct Reynolds numbers ({formatted}) round to the same XFLR5 label '{label}'.");
            }
        }

        if (reValues.Any(static re => re <= LowReSeparationRiskThreshold))
        {
            warnings.Add(
                $"低 Re 剥離リスク帯 (<= {LowReSeparationRiskThreshold:N0}) のレイノルズ数が含まれています。XFOIL / XFLR5 の収束性と層流剥離に注意してください。");
        }
        else if (reValues.Any(static re => re < LowReCautionThreshold))
        {
            warnings.Add(
                $"Re < {LowReCautionThreshold:N0} の低レイノルズ数領域が含まれています。層流剥離泡の影響に注意してください。");
        }

        var reList = reValues.ToArray();
        var updatedProject = current with { PolarReynolds = reList };

        return (updatedProject, new
        {
            reynoldsNumbers = reList,
            roundedLabels,
            hasRoundedCollisions,
            warnings
        });
    }

    private static (PlaneProject Updated, object? Details) ApplySetWeightItems(PlaneProject current, JsonElement args)
    {
        var foamDensity = McpToolContext.GetOptionalDouble(args, "foam_density_g_per_cm3");
        var isMultiEngine = McpToolContext.GetOptionalBool(args, "is_multi_engine");
        var isAutonomous = McpToolContext.GetOptionalBool(args, "is_autonomous");
        var propulsionLayoutStr = McpToolContext.GetOptionalString(args, "propulsion_layout");
        var customItemsElem = McpToolContext.GetOptionalProperty(args, "custom_items");

        if (foamDensity is null
            && isMultiEngine is null
            && isAutonomous is null
            && propulsionLayoutStr is null
            && !customItemsElem.HasValue)
        {
            throw new ArgumentException(
                "At least one of 'foam_density_g_per_cm3', 'is_multi_engine', 'is_autonomous', 'propulsion_layout', or 'custom_items' must be provided.");
        }

        var propulsionLayout = propulsionLayoutStr is not null
            ? McpArgParsers.ParsePropulsionLayout(propulsionLayoutStr)
            : (PropulsionLayout?)null;

        IReadOnlyList<WeightItem>? updatedCustomItems = current.WeightSettings.CustomItems;
        if (customItemsElem.HasValue)
        {
            if (customItemsElem.Value.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("Argument 'custom_items' must be a JSON array.", "custom_items");
            }

            var parsed = new List<WeightItem>(customItemsElem.Value.GetArrayLength());
            for (var i = 0; i < customItemsElem.Value.GetArrayLength(); i++)
            {
                var itemElem = customItemsElem.Value[i];
                if (itemElem.ValueKind != JsonValueKind.Object)
                {
                    throw new ArgumentException($"Weight item at index {i} must be a JSON object.", "custom_items");
                }

                var id = McpToolContext.GetOptionalGuid(itemElem, "id") ?? Guid.NewGuid();
                var name = McpToolContext.GetRequiredString(itemElem, "name").Trim();
                var category = McpToolContext.GetRequiredString(itemElem, "category").Trim();
                var massGrams = McpToolContext.GetRequiredDouble(itemElem, "mass_grams");
                var quantity = McpToolContext.GetRequiredInt(itemElem, "quantity");
                var cg = McpArgParsers.ParsePoint3D(itemElem, "cg");
                var minMassGrams = McpToolContext.GetOptionalDouble(itemElem, "min_mass_grams");
                var maxMassGrams = McpToolContext.GetOptionalDouble(itemElem, "max_mass_grams");

                var item = new WeightItem(
                    Id: id,
                    Name: name,
                    Category: category,
                    MassGrams: massGrams,
                    Quantity: quantity,
                    CenterOfGravityMm: cg,
                    MinMassGrams: minMassGrams,
                    MaxMassGrams: maxMassGrams);
                item.Validate();
                parsed.Add(item);
            }

            updatedCustomItems = parsed;
        }

        var updatedSettings = current.WeightSettings with
        {
            FoamDensityGPerCm3 = foamDensity ?? current.WeightSettings.FoamDensityGPerCm3,
            IsMultiEngine = isMultiEngine ?? current.WeightSettings.IsMultiEngine,
            IsAutonomous = isAutonomous ?? current.WeightSettings.IsAutonomous,
            CustomItems = updatedCustomItems,
            PropulsionLayout = propulsionLayout ?? current.WeightSettings.PropulsionLayout
        };
        updatedSettings.Validate();

        var updatedProject = current with { WeightSettings = updatedSettings };
        return (updatedProject, new
        {
            weightSettings = updatedSettings,
            customItemCount = updatedSettings.CustomItems?.Count ?? 0,
            propulsionLayout = updatedSettings.PropulsionLayout.ToString()
        });
    }

    private McpToolExecutionResult HandleComputeAerodynamics(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var explicitMassKg = McpToolContext.GetOptionalDouble(args, "aircraft_mass_kg");
        var defaultCl = McpToolContext.GetOptionalDouble(args, "default_cl") ?? 1.0;
        var explicitMainWingId = McpToolContext.GetOptionalGuid(args, "main_wing_id");
        var explicitHTailId = McpToolContext.GetOptionalGuid(args, "h_tail_id");
        var explicitVTailId = McpToolContext.GetOptionalGuid(args, "v_tail_id");
        var explicitFuselageId = McpToolContext.GetOptionalGuid(args, "fuselage_id");
        var explicitHArmOverride = McpToolContext.GetOptionalDouble(args, "h_tail_moment_arm_override_mm");
        var explicitVArmOverride = McpToolContext.GetOptionalDouble(args, "v_tail_moment_arm_override_mm");

        if (explicitHArmOverride.HasValue)
        {
            NumericGuards.EnsurePositive(explicitHArmOverride.Value, "h_tail_moment_arm_override_mm");
        }
        if (explicitVArmOverride.HasValue)
        {
            NumericGuards.EnsurePositive(explicitVArmOverride.Value, "v_tail_moment_arm_override_mm");
        }

        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);
        var project = loaded.Project;

        double aircraftMassKg;
        string massSource;
        if (explicitMassKg.HasValue)
        {
            NumericGuards.EnsurePositive(explicitMassKg.Value, "aircraft_mass_kg");
            aircraftMassKg = explicitMassKg.Value;
            massSource = "explicit";
        }
        else
        {
            var weightResult = WeightAndInertiaCalculator.Calculate(project);
            if (weightResult.Si.TotalMassKg > 0.0)
            {
                aircraftMassKg = weightResult.Si.TotalMassKg;
                massSource = "computed_weight";
            }
            else
            {
                aircraftMassKg = DefaultFallbackMassKg;
                massSource = "default_fallback_0.2kg";
            }
        }

        var options = McpArgParsers.BuildAeroOptionsFromProject(
            project,
            aircraftMassKg: aircraftMassKg,
            defaultCl: defaultCl,
            explicitMainWingId: explicitMainWingId,
            explicitHTailId: explicitHTailId,
            explicitVTailId: explicitVTailId,
            explicitFuselageId: explicitFuselageId,
            explicitHArmOverrideMm: explicitHArmOverride,
            explicitVArmOverrideMm: explicitVArmOverride);

        var summary = AerodynamicsCalculator.CalculateFromProject(project, options);
        return new
        {
            projectPath = normalizedPath,
            revision = project.Revision,
            aircraftMassKgUsed = aircraftMassKg,
            massSource,
            defaultCl,
            summary
        };
    });

    private McpToolExecutionResult HandleComputeWeightAndCg(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var usePresets = McpToolContext.GetOptionalBool(args, "use_standard_electronics_presets") ?? true;
        var plateThicknessMm = McpToolContext.GetOptionalDouble(args, "plate_wing_thickness_mm");
        var fuselageSlices = McpToolContext.GetOptionalInt(args, "fuselage_volume_slices") ?? 80;

        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);
        var project = loaded.Project;

        var options = new WeightCalculationOptions(
            UseStandardElectronicsPresets: usePresets,
            PlateWingThicknessMm: plateThicknessMm,
            FuselageVolumeSlices: fuselageSlices);

        var result = WeightAndInertiaCalculator.Calculate(project, options);
        return new
        {
            projectPath = normalizedPath,
            revision = project.Revision,
            result
        };
    });

    private static void ClearConflictingRole(PlanePart[] parts, int targetIndex, PartRole role)
    {
        for (var i = 0; i < parts.Length; i++)
        {
            if (i != targetIndex && parts[i].Role == role)
            {
                parts[i] = parts[i] with { Role = PartRole.None };
            }
        }
    }

    private static IReadOnlyList<McpToolDefinition> BuildDefinitions() =>
    [
        new(
            "set_aero_edge_mapping",
            "Assign aerodynamic part roles (main_wing_id, h_tail_id, v_tail_id, fuselage_id) and optional moment-arm overrides.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "main_wing_id": { "type": "string", "format": "uuid" },
                "h_tail_id": { "type": "string", "format": "uuid" },
                "v_tail_id": { "type": "string", "format": "uuid" },
                "fuselage_id": { "type": "string", "format": "uuid" },
                "h_tail_moment_arm_override_mm": { "type": "number" },
                "v_tail_moment_arm_override_mm": { "type": "number" }
              },
              "required": ["project_path"]
            }
            """)),
        new(
            "set_aero_environment",
            "Configure aerodynamic environment settings (temperature, pressure, optional density/viscosity/speed overrides).",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "temperature_c": { "type": "number" },
                "pressure_hpa": { "type": "number" },
                "density_override": { "type": "number" },
                "viscosity_override": { "type": "number" },
                "speed_override_ms": { "type": "number" }
              },
              "required": ["project_path", "temperature_c", "pressure_hpa"]
            }
            """)),
        new(
            "set_wing_analysis_params",
            "Set 3D wing sections and panel discretization parameters (span_position_mm, chord_mm, x_offset_mm, dihedral_deg, incidence_deg, washout_deg, chord_panels, span_panels, airfoil_id) on a wing part.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "span_edit_mode": { "type": "string", "enum": ["ProjectedSpan", "DevelopedSpan", "projected_span", "developed_span"] },
                "sections": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "span_position_mm": { "type": "number" },
                      "chord_mm": { "type": "number" },
                      "x_offset_mm": { "type": "number" },
                      "dihedral_deg": { "type": "number" },
                      "incidence_deg": { "type": "number" },
                      "washout_deg": { "type": "number" },
                      "chord_panels": { "type": "integer" },
                      "span_panels": { "type": "integer" },
                      "airfoil_id": { "type": "string", "format": "uuid" }
                    },
                    "required": ["span_position_mm", "chord_mm", "x_offset_mm"]
                  }
                }
              },
              "required": ["project_path", "part_id", "sections"]
            }
            """)),
        new(
            "set_polar_re_range",
            "Set polar Reynolds number list from (re_min, re_max, re_step) or explicit re_list, validating positive finite values and checking XFLR5 rounded Re collisions.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "re_min": { "type": "number" },
                "re_max": { "type": "number" },
                "re_step": { "type": "number" },
                "re_list": { "type": "array", "items": { "type": "number" } }
              },
              "required": ["project_path"]
            }
            """)),
        new(
            "set_weight_items",
            "Configure foam density, aircraft preset eligibility flags (is_multi_engine, is_autonomous), propulsion layout, and custom weight items with 3D CG coordinates.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "foam_density_g_per_cm3": { "type": "number" },
                "is_multi_engine": { "type": "boolean" },
                "is_autonomous": { "type": "boolean" },
                "propulsion_layout": { "type": "string", "enum": ["Single", "TwinWingMounted", "TwinPushPull", "TwinCoaxial"] },
                "custom_items": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "id": { "type": "string", "format": "uuid" },
                      "name": { "type": "string" },
                      "category": { "type": "string" },
                      "mass_grams": { "type": "number" },
                      "quantity": { "type": "integer" },
                      "cg": { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 },
                      "min_mass_grams": { "type": "number" },
                      "max_mass_grams": { "type": "number" }
                    },
                    "required": ["name", "category", "mass_grams", "quantity", "cg"]
                  }
                }
              },
              "required": ["project_path"]
            }
            """)),
        new(
            "compute_aerodynamics",
            "Compute atmosphere properties, xlsx-compatible aerodynamic metrics, and exact MAC aerodynamic metrics for the project.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "aircraft_mass_kg": { "type": "number" },
                "default_cl": { "type": "number" },
                "main_wing_id": { "type": "string", "format": "uuid" },
                "h_tail_id": { "type": "string", "format": "uuid" },
                "v_tail_id": { "type": "string", "format": "uuid" },
                "fuselage_id": { "type": "string", "format": "uuid" },
                "h_tail_moment_arm_override_mm": { "type": "number" },
                "v_tail_moment_arm_override_mm": { "type": "number" }
              },
              "required": ["project_path"]
            }
            """)),
        new(
            "compute_weight_and_cg",
            "Compute 4-element aircraft weight breakdown, 3D center of gravity, inertia tensor, and SI outputs.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "use_standard_electronics_presets": { "type": "boolean" },
                "plate_wing_thickness_mm": { "type": "number" },
                "fuselage_volume_slices": { "type": "integer" }
              },
              "required": ["project_path"]
            }
            """))
    ];
}
