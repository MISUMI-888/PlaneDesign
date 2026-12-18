using System.Globalization;
using System.Text.Json;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Weight;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// 空力・重量計算、解析設定、マスター PDF / XFLR5 / flow5 エクスポート、
/// および履歴一覧・復元を扱う MCP ツールハンドラ。
/// </summary>
public sealed class AeroExportHistoryToolHandlers
{
    private const int MaxGeneratedPolarReCount = 1000;
    private const double DefaultFallbackMassKg = 0.2;
    private const double DefaultFallbackCruiseSpeedMs = 4.5;
    private const double LowReCautionThreshold = 50_000.0;
    private const double LowReSeparationRiskThreshold = 28_000.0;

    private readonly McpToolContext _context;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public AeroExportHistoryToolHandlers(McpToolContext context)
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
                result = ExecuteProjectMutation(toolName, args);
                return true;

            case "compute_aerodynamics":
                result = HandleComputeAerodynamics(args);
                return true;
            case "compute_weight_and_cg":
                result = HandleComputeWeightAndCg(args);
                return true;

            case "export_fuselage_master_pdf":
                result = HandleExportFuselageMasterPdf(args);
                return true;
            case "export_airfoil_master_pdf":
                result = HandleExportAirfoilMasterPdf(args);
                return true;
            case "export_xflr5_package":
                result = HandleExportXflr5Package(args);
                return true;
            case "export_flow5_design":
                result = HandleExportFlow5Design(args);
                return true;

            case "list_history":
                result = HandleListHistory(args);
                return true;
            case "restore_history":
                result = HandleRestoreHistory(args);
                return true;
            case "recover_history":
                result = HandleRecoverHistory(args);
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

    private McpToolExecutionResult ExecuteProjectMutation(string toolName, JsonElement args)
    {
        string projectPath;
        long? expectedRevision;
        try
        {
            projectPath = McpToolContext.GetRequiredString(args, "project_path");
            expectedRevision = McpToolContext.GetOptionalLong(args, "expected_revision");
        }
        catch (ArgumentException ex)
        {
            return CreateToolError(ex.Message);
        }

        return _context.ExecuteMutation(
            projectPath,
            expectedRevision,
            toolName,
            current =>
            {
                if (!TryApplyMutation(toolName, current, args, out var updated, out var details))
                {
                    throw new InvalidOperationException($"Unsupported mutation tool '{toolName}'.");
                }

                return (updated, details);
            });
    }

    #region Mutation Implementations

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
            var idx = FindPartIndexOrThrow<WingPart>(parts, mainWingId.Value, "main_wing_id");
            ClearConflictingRole(parts, idx, PartRole.MainWing);
            parts[idx] = parts[idx] with { Role = PartRole.MainWing };
        }

        if (hTailId.HasValue && vTailId.HasValue && hTailId.Value == vTailId.Value)
        {
            var idx = FindPartIndexOrThrow<WingPart>(parts, hTailId.Value, "h_tail_id");
            var role = parts[idx].Kind == PartKind.VTailAngled ? PartRole.VTail : PartRole.HorizontalTail;
            ClearConflictingRole(parts, idx, role);
            parts[idx] = parts[idx] with { Role = role };
        }
        else
        {
            if (hTailId.HasValue)
            {
                var idx = FindPartIndexOrThrow<WingPart>(parts, hTailId.Value, "h_tail_id");
                ClearConflictingRole(parts, idx, PartRole.HorizontalTail);
                parts[idx] = parts[idx] with { Role = PartRole.HorizontalTail };
            }

            if (vTailId.HasValue)
            {
                var idx = FindPartIndexOrThrow<WingPart>(parts, vTailId.Value, "v_tail_id");
                ClearConflictingRole(parts, idx, PartRole.VerticalTail);
                parts[idx] = parts[idx] with { Role = PartRole.VerticalTail };
            }
        }

        if (fuselageId.HasValue)
        {
            var idx = FindPartIndexOrThrow<FuselagePart>(parts, fuselageId.Value, "fuselage_id");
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

        var partIndex = FindPartIndexOrThrow<WingPart>(current.Parts, partId, "part_id");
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
            ? ParseSpanEditMode(spanEditModeStr)
            : existingWing.SpanEditMode;

        var updatedWing = existingWing with
        {
            Sections = sections,
            SpanEditMode = spanEditMode
        };
        updatedWing.Validate();

        var updatedParts = ReplacePartAt(current.Parts, partIndex, updatedWing);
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

            var label = FormatXflr5ReLabel(re);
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
        var customItemsElem = McpToolContext.GetOptionalProperty(args, "custom_items");

        if (foamDensity is null && isMultiEngine is null && isAutonomous is null && !customItemsElem.HasValue)
        {
            throw new ArgumentException(
                "At least one of 'foam_density_g_per_cm3', 'is_multi_engine', 'is_autonomous', or 'custom_items' must be provided.");
        }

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
                var cg = ParsePoint3D(itemElem, "cg");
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

        var updatedSettings = new WeightSettings(
            FoamDensityGPerCm3: foamDensity ?? current.WeightSettings.FoamDensityGPerCm3,
            IsMultiEngine: isMultiEngine ?? current.WeightSettings.IsMultiEngine,
            IsAutonomous: isAutonomous ?? current.WeightSettings.IsAutonomous,
            CustomItems: updatedCustomItems);
        updatedSettings.Validate();

        var updatedProject = current with { WeightSettings = updatedSettings };
        return (updatedProject, new
        {
            weightSettings = updatedSettings,
            customItemCount = updatedSettings.CustomItems?.Count ?? 0
        });
    }

    #endregion

    #region Read-Only Computations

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

        var options = BuildAeroOptionsFromProject(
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

    #endregion

    #region Exports

    private McpToolExecutionResult HandleExportFuselageMasterPdf(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var outputPath = McpToolContext.GetRequiredString(args, "output_path");
        var xPositionsElem = McpToolContext.GetRequiredProperty(args, "x_positions_mm");
        var halfSection = McpToolContext.GetOptionalBool(args, "half_section") ?? true;
        var leftHalf = McpToolContext.GetOptionalBool(args, "left_half") ?? true;
        var oversizeModeStr = McpToolContext.GetOptionalString(args, "oversize_mode");

        var normalizedProjectPath = _context.EnsureAllowedPath(projectPath);
        var normalizedOutputPath = _context.EnsureAllowedPath(outputPath);

        if (xPositionsElem.ValueKind != JsonValueKind.Array || xPositionsElem.GetArrayLength() == 0)
        {
            throw new ArgumentException("Argument 'x_positions_mm' must be a non-empty array of numbers.", "x_positions_mm");
        }

        var xPositions = new List<double>(xPositionsElem.GetArrayLength());
        for (var i = 0; i < xPositionsElem.GetArrayLength(); i++)
        {
            var elem = xPositionsElem[i];
            if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDouble(out var xVal) || !double.IsFinite(xVal))
            {
                throw new ArgumentException($"Element x_positions_mm[{i}] must be a finite number.", "x_positions_mm");
            }

            xPositions.Add(xVal);
        }

        var oversizeMode = oversizeModeStr is not null
            ? ParseFuselageOversizeMode(oversizeModeStr)
            : FuselageOversizeMode.SwitchToA3;

        var loaded = _context.Repository.Load(normalizedProjectPath);
        var project = loaded.Project;
        var partIndex = FindPartIndexOrThrow<FuselagePart>(project.Parts, partId, "part_id");
        var fuselage = (FuselagePart)project.Parts[partIndex];

        var pdfOptions = new FuselageMasterPdfOptions(
            HalfSection: halfSection,
            LeftHalf: leftHalf,
            OversizeMode: oversizeMode);

        var pdfResult = FuselageMasterPdfExporter.BuildFromFuselageStations(fuselage, xPositions, pdfOptions);
        VectorPdfWriter.WriteFileAtomically(normalizedOutputPath, pdfResult.PdfBytes);

        return new
        {
            projectPath = normalizedProjectPath,
            outputPath = normalizedOutputPath,
            partId = fuselage.Id,
            partName = fuselage.Name,
            byteCount = pdfResult.PdfBytes.Length,
            pageSizeUsed = pdfResult.PageSizeUsed,
            pageCount = pdfResult.PageCount,
            placements = pdfResult.Placements,
            warnings = pdfResult.Warnings
        };
    });

    private McpToolExecutionResult HandleExportAirfoilMasterPdf(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var outputPath = McpToolContext.GetRequiredString(args, "output_path");
        var airfoilId = McpToolContext.GetRequiredGuid(args, "airfoil_id");
        var chordMm = McpToolContext.GetRequiredDouble(args, "chord_mm");
        var effectiveAngleDeg = McpToolContext.GetOptionalDouble(args, "effective_angle_deg") ?? 0.0;
        var copies = McpToolContext.GetOptionalInt(args, "copies") ?? 1;
        var packMultipleOnPage = McpToolContext.GetOptionalBool(args, "pack_multiple_on_page") ?? true;
        var confirmHeightOverride = McpToolContext.GetOptionalBool(args, "confirm_height_override") ?? false;
        var customLabel = McpToolContext.GetOptionalString(args, "custom_label");

        var normalizedProjectPath = _context.EnsureAllowedPath(projectPath);
        var normalizedOutputPath = _context.EnsureAllowedPath(outputPath);

        var loaded = _context.Repository.Load(normalizedProjectPath);
        var project = loaded.Project;

        var airfoil = project.Airfoils.FirstOrDefault(a => a.Id == airfoilId)
            ?? throw new ArgumentException($"Airfoil '{airfoilId}' was not found in project.", "airfoil_id");

        var spec = new AirfoilMasterSpec(
            Airfoil: airfoil,
            ChordMm: chordMm,
            EffectiveAngleDeg: effectiveAngleDeg,
            Copies: copies,
            CustomLabel: customLabel);

        var options = new AirfoilMasterPdfOptions(
            PackMultipleOnPage: packMultipleOnPage,
            ConfirmHeightOverride: confirmHeightOverride);

        var pdfResult = AirfoilMasterPdfExporter.ExportToFile(normalizedOutputPath, [spec], options);

        return new
        {
            projectPath = normalizedProjectPath,
            outputPath = pdfResult.OutputStoppedForConfirmation ? null : normalizedOutputPath,
            exported = !pdfResult.OutputStoppedForConfirmation && pdfResult.PdfBytes is not null,
            outputStoppedForConfirmation = pdfResult.OutputStoppedForConfirmation,
            confirmationMessage = pdfResult.ConfirmationMessage,
            byteCount = pdfResult.PdfBytes?.Length ?? 0,
            pageSizeUsed = pdfResult.PageSizeUsed,
            pageCount = pdfResult.PageCount,
            placements = pdfResult.Placements,
            warnings = pdfResult.Warnings
        };
    });

    private McpToolExecutionResult HandleExportXflr5Package(JsonElement args)
    {
        McpToolExecutionResult? preflightError = null;
        var readResult = _context.ExecuteRead(() =>
        {
            var projectPath = McpToolContext.GetRequiredString(args, "project_path");
            var outputDir = McpToolContext.GetRequiredString(args, "output_dir");
            var includeBody = McpToolContext.GetOptionalBool(args, "include_body") ?? false;
            var explicitCruiseSpeedMs = McpToolContext.GetOptionalDouble(args, "cruise_speed_ms");
            var useComputedInertia = McpToolContext.GetOptionalBool(args, "use_computed_inertia") ?? true;

            var normalizedProjectPath = _context.EnsureAllowedPath(projectPath);
            var normalizedOutputDir = _context.EnsureAllowedPath(outputDir);

            var loaded = _context.Repository.Load(normalizedProjectPath);
            var project = loaded.Project;

            var atmosphere = AtmosphereModel.Compute(project.AeroSettings);
            var weight = WeightAndInertiaCalculator.Calculate(project);
            var totalMassKg = weight.Si.TotalMassKg > 0.0 ? weight.Si.TotalMassKg : DefaultFallbackMassKg;
            var (cruiseSpeedMs, speedWarnings) = ResolveCruiseSpeedMs(project, explicitCruiseSpeedMs, totalMassKg);

            double[] cogM = [weight.Si.CgXM, weight.Si.CgYM, weight.Si.CgZM];
            double[]? inertiaKgM2 = useComputedInertia
                ? [weight.Si.IxxKgM2, weight.Si.IyyKgM2, weight.Si.IzzKgM2, weight.Si.IxzKgM2]
                : null;

            var exportOptions = new Xflr5ExportOptions(
                IncludeBody: includeBody,
                DensityKgM3: atmosphere.DensityKgM3,
                ViscosityM2S: atmosphere.KinematicViscosityM2S,
                CruiseSpeedMs: cruiseSpeedMs,
                TotalMassKg: totalMassKg,
                CogM: cogM,
                InertiaKgM2: inertiaKgM2);

            var preflight = AeroPreflightChecker.Check(project, normalizedOutputDir, project.PolarReynolds);
            if (!preflight.CanExport)
            {
                preflightError = new McpToolExecutionResult(
                    IsError: true,
                    Payload: new
                    {
                        errorCode = "PREFLIGHT_FAILED",
                        message = "Aero preflight check failed with errors. Export aborted.",
                        preflight
                    });
                return preflightError;
            }

            var exportResult = Xflr5Exporter.ExportPackage(project, normalizedOutputDir, exportOptions);

            var combinedWarnings = weight.Warnings
                .Concat(speedWarnings)
                .Concat(exportResult.Warnings)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            return (object)new
            {
                projectPath = normalizedProjectPath,
                outputDir = normalizedOutputDir,
                planeXmlPath = exportResult.PlaneXmlPath,
                polarXmlPaths = exportResult.PolarXmlPaths,
                airfoilDatPaths = exportResult.AirfoilDatPaths,
                cruiseSpeedMsUsed = cruiseSpeedMs,
                useComputedInertia,
                atmosphere,
                massAndInertiaSi = weight.Si,
                preflight,
                warnings = combinedWarnings
            };
        });

        return preflightError ?? readResult;
    }

    private McpToolExecutionResult HandleExportFlow5Design(JsonElement args)
    {
        McpToolExecutionResult? preflightError = null;
        var readResult = _context.ExecuteRead(() =>
        {
            var projectPath = McpToolContext.GetRequiredString(args, "project_path");
            var outputDir = McpToolContext.GetRequiredString(args, "output_dir");
            var explicitCruiseSpeedMs = McpToolContext.GetOptionalDouble(args, "cruise_speed_ms");
            var polarReynoldsElem = McpToolContext.GetOptionalProperty(args, "polar_reynolds");

            var normalizedProjectPath = _context.EnsureAllowedPath(projectPath);
            var normalizedOutputDir = _context.EnsureAllowedPath(outputDir);
            _ = _context.EnsureAllowedPath(Path.Combine(outputDir, "airfoils"));

            IReadOnlyList<double>? explicitPolarRe = null;
            if (polarReynoldsElem.HasValue)
            {
                if (polarReynoldsElem.Value.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException("Argument 'polar_reynolds' must be a JSON array of numbers.", "polar_reynolds");
                }

                var list = new List<double>(polarReynoldsElem.Value.GetArrayLength());
                for (var i = 0; i < polarReynoldsElem.Value.GetArrayLength(); i++)
                {
                    var elem = polarReynoldsElem.Value[i];
                    if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDouble(out var re))
                    {
                        throw new ArgumentException($"Element polar_reynolds[{i}] must be a finite positive number.", "polar_reynolds");
                    }

                    NumericGuards.EnsurePositive(re, $"polar_reynolds[{i}]");
                    list.Add(re);
                }

                explicitPolarRe = list;
            }

            var loaded = _context.Repository.Load(normalizedProjectPath);
            var project = loaded.Project;

            var atmosphere = AtmosphereModel.Compute(project.AeroSettings);
            var weight = WeightAndInertiaCalculator.Calculate(project);
            var extraWarnings = new List<string>(weight.Warnings);

            var totalMassKg = weight.Si.TotalMassKg;
            if (totalMassKg <= 0.0)
            {
                totalMassKg = DefaultFallbackMassKg;
                extraWarnings.Add(
                    $"Computed total mass is 0 kg; falling back to {DefaultFallbackMassKg:F3} kg for flow5ctl positive-mass requirement.");
            }

            var (cruiseSpeedMs, speedWarnings) = ResolveCruiseSpeedMs(project, explicitCruiseSpeedMs, totalMassKg);
            extraWarnings.AddRange(speedWarnings);

            var polarReynolds = explicitPolarRe ?? project.PolarReynolds;

            var exportOptions = new Flow5ExportOptions(
                DensityKgM3: atmosphere.DensityKgM3,
                ViscosityM2S: atmosphere.KinematicViscosityM2S,
                CruiseSpeedMs: cruiseSpeedMs,
                TotalMassKg: totalMassKg,
                CogM: [weight.Si.CgXM, weight.Si.CgYM, weight.Si.CgZM],
                PolarReynolds: polarReynolds);

            var preflight = AeroPreflightChecker.Check(project, normalizedOutputDir, polarReynolds);
            if (!preflight.CanExport)
            {
                preflightError = new McpToolExecutionResult(
                    IsError: true,
                    Payload: new
                    {
                        errorCode = "PREFLIGHT_FAILED",
                        message = "Aero preflight check failed with errors. Export aborted.",
                        preflight
                    });
                return preflightError;
            }

            var exportResult = Flow5Exporter.ExportDesign(project, normalizedOutputDir, exportOptions);

            var combinedWarnings = extraWarnings
                .Concat(exportResult.Warnings)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            return (object)new
            {
                projectPath = normalizedProjectPath,
                outputDir = normalizedOutputDir,
                designYamlPath = exportResult.DesignYamlPath,
                airfoilDatPaths = exportResult.AirfoilDatPaths,
                cruiseSpeedMsUsed = cruiseSpeedMs,
                totalMassKgUsed = totalMassKg,
                polarReynoldsUsed = polarReynolds,
                atmosphere,
                massAndInertiaSi = weight.Si,
                preflight,
                warnings = combinedWarnings
            };
        });

        return preflightError ?? readResult;
    }

    #endregion

    #region History

    private McpToolExecutionResult HandleListHistory(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var normalizedPath = _context.EnsureAllowedPath(projectPath);

        var entries = _context.Repository.ListHistory(normalizedPath);
        return new
        {
            projectPath = normalizedPath,
            count = entries.Count,
            entries
        };
    });

    private McpToolExecutionResult HandleRestoreHistory(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var entryId = McpToolContext.GetRequiredString(args, "entry_id");
        var expectedRevision = McpToolContext.GetOptionalLong(args, "expected_revision");

        var normalizedPath = _context.EnsureAllowedPath(projectPath);

        var saved = _context.Repository.RestoreHistory(
            normalizedPath,
            entryId,
            expectedRevision,
            operationSource: "MCP:restore_history");

        if (expectedRevision.HasValue && saved.SavedProject.Revision <= expectedRevision.Value)
        {
            throw new InvalidOperationException(
                $"Monotonic revision invariant violated after restore_history: expected > {expectedRevision.Value}, got {saved.SavedProject.Revision}.");
        }

        return new
        {
            projectPath = normalizedPath,
            projectId = saved.SavedProject.ProjectId,
            revision = saved.SavedProject.Revision,
            restoredFromEntryId = entryId,
            historyEntryId = saved.HistoryEntryId,
            contentSha256 = saved.ContentSha256,
            warnings = saved.Warnings
        };
    });

    private McpToolExecutionResult HandleRecoverHistory(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var projectId = McpToolContext.GetOptionalGuid(args, "project_id");
        var entryId = McpToolContext.GetOptionalString(args, "entry_id");

        if (entryId is not null && string.IsNullOrWhiteSpace(entryId))
        {
            throw new ArgumentException("Argument 'entry_id' must not be empty or whitespace when provided.", "entry_id");
        }

        var normalizedPath = _context.EnsureAllowedPath(projectPath);

        if (entryId is null)
        {
            var discoveredProjectIds = _context.Repository.DiscoverHistoryProjectIds(normalizedPath);
            IReadOnlyList<Guid> targetProjectIds = projectId.HasValue
                ? [projectId.Value]
                : discoveredProjectIds;

            var projects = new List<object>(targetProjectIds.Count);
            foreach (var pid in targetProjectIds)
            {
                var history = _context.Repository.ListHistoryByProjectId(normalizedPath, pid);
                projects.Add(new
                {
                    projectId = pid,
                    count = history.Entries.Count,
                    entries = history.Entries,
                    warnings = history.Warnings
                });
            }

            return (object)new
            {
                mode = "list",
                projectPath = normalizedPath,
                discoveredProjectIds,
                projectCount = projects.Count,
                projects
            };
        }

        var trimmedEntryId = entryId.Trim();
        Guid targetProjectId;
        if (projectId.HasValue)
        {
            targetProjectId = projectId.Value;
        }
        else
        {
            var discovered = _context.Repository.DiscoverHistoryProjectIds(normalizedPath);
            if (discovered.Count == 0)
            {
                throw new FileNotFoundException(
                    $"No recoverable history snapshots were found for project '{normalizedPath}'.");
            }

            if (discovered.Count > 1)
            {
                throw new ArgumentException(
                    $"Multiple history projectIds were discovered ({string.Join(", ", discovered)}). Specify 'project_id' to select which project to recover.",
                    "project_id");
            }

            targetProjectId = discovered[0];
        }

        var saved = _context.Repository.RecoverFromHistory(
            normalizedPath,
            targetProjectId,
            trimmedEntryId,
            operationSource: "MCP:recover_history");

        return new
        {
            mode = "recovered",
            projectPath = normalizedPath,
            projectId = saved.SavedProject.ProjectId,
            revision = saved.SavedProject.Revision,
            recoveredFromEntryId = trimmedEntryId,
            historyEntryId = saved.HistoryEntryId,
            contentSha256 = saved.ContentSha256,
            warnings = saved.Warnings
        };
    });

    #endregion

    #region Helpers

    private static ProjectAeroOptions BuildAeroOptionsFromProject(
        PlaneProject project,
        double aircraftMassKg,
        double defaultCl = 1.0,
        Guid? explicitMainWingId = null,
        Guid? explicitHTailId = null,
        Guid? explicitVTailId = null,
        Guid? explicitFuselageId = null,
        double? explicitHArmOverrideMm = null,
        double? explicitVArmOverrideMm = null)
    {
        var mapping = project.AeroEdgeMapping;
        var partIds = project.Parts.Select(static p => p.Id).ToHashSet();

        Guid? ResolveId(Guid? explicitId, Guid? mappedId) =>
            explicitId ?? (mappedId.HasValue && partIds.Contains(mappedId.Value) ? mappedId : null);

        return new ProjectAeroOptions(
            MainWingPartId: ResolveId(explicitMainWingId, mapping?.MainWingId),
            HTailPartId: ResolveId(explicitHTailId, mapping?.HTailId),
            VTailPartId: ResolveId(explicitVTailId, mapping?.VTailId),
            FuselagePartId: ResolveId(explicitFuselageId, mapping?.FuselageId),
            AircraftMassKg: aircraftMassKg,
            DefaultCl: defaultCl,
            HTailMomentArmOverrideMm: explicitHArmOverrideMm ?? mapping?.HTailMomentArmOverrideMm,
            VTailMomentArmOverrideMm: explicitVArmOverrideMm ?? mapping?.VTailMomentArmOverrideMm);
    }

    private (double CruiseSpeedMs, IReadOnlyList<string> Warnings) ResolveCruiseSpeedMs(
        PlaneProject project,
        double? explicitCruiseSpeedMs,
        double weightTotalMassKg)
    {
        if (explicitCruiseSpeedMs.HasValue)
        {
            NumericGuards.EnsurePositive(explicitCruiseSpeedMs.Value, "cruise_speed_ms");
            return (explicitCruiseSpeedMs.Value, []);
        }

        if (project.AeroSettings.AssumedSpeedOverrideMs.HasValue)
        {
            return (project.AeroSettings.AssumedSpeedOverrideMs.Value, []);
        }

        var massKg = weightTotalMassKg > 0.0 ? weightTotalMassKg : DefaultFallbackMassKg;
        try
        {
            var aero = AerodynamicsCalculator.CalculateFromProject(
                project,
                BuildAeroOptionsFromProject(project, aircraftMassKg: massKg));
            if (double.IsFinite(aero.Exact.CruiseSpeedMs) && aero.Exact.CruiseSpeedMs > 0.0)
            {
                return (aero.Exact.CruiseSpeedMs, []);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return (
                DefaultFallbackCruiseSpeedMs,
                [$"Could not auto-compute cruise speed ({ex.Message}); fell back to {DefaultFallbackCruiseSpeedMs:F2} m/s."]);
        }

        return (
            DefaultFallbackCruiseSpeedMs,
            [$"Auto-computed cruise speed was non-positive; fell back to {DefaultFallbackCruiseSpeedMs:F2} m/s."]);
    }

    private static int FindPartIndexOrThrow<TPart>(
        IReadOnlyList<PlanePart> parts,
        Guid partId,
        string paramName)
        where TPart : PlanePart
    {
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].Id == partId)
            {
                if (parts[i] is not TPart)
                {
                    throw new ArgumentException(
                        $"Part '{parts[i].Name}' ({partId}) is '{parts[i].GetType().Name}', expected '{typeof(TPart).Name}'.",
                        paramName);
                }

                return i;
            }
        }

        throw new ArgumentException($"Part '{partId}' was not found in project.", paramName);
    }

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

    private static PlanePart[] ReplacePartAt(IReadOnlyList<PlanePart> parts, int index, PlanePart replacement)
    {
        var copy = parts.ToArray();
        copy[index] = replacement;
        return copy;
    }

    private static Point3D ParsePoint3D(JsonElement parent, string name)
    {
        var elem = McpToolContext.GetRequiredProperty(parent, name);
        Point3D pt;
        if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() == 3)
        {
            pt = new Point3D(
                ExtractFiniteNumber(elem[0], $"{name}[0]"),
                ExtractFiniteNumber(elem[1], $"{name}[1]"),
                ExtractFiniteNumber(elem[2], $"{name}[2]"));
        }
        else if (elem.ValueKind == JsonValueKind.Object)
        {
            pt = new Point3D(
                McpToolContext.GetRequiredDouble(elem, "x"),
                McpToolContext.GetRequiredDouble(elem, "y"),
                McpToolContext.GetRequiredDouble(elem, "z"));
        }
        else
        {
            throw new ArgumentException($"Argument '{name}' must be a [x, y, z] array or {{x, y, z}} object.", name);
        }

        NumericGuards.EnsureFinite(pt, name);
        return pt;
    }

    private static double ExtractFiniteNumber(JsonElement elem, string name)
    {
        if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDouble(out var value) || !double.IsFinite(value))
        {
            throw new ArgumentException($"Argument '{name}' must be a finite number.", name);
        }

        return value;
    }

    private static SpanEditMode ParseSpanEditMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "projected_span" or "projectedspan" => SpanEditMode.ProjectedSpan,
        "developed_span" or "developedspan" => SpanEditMode.DevelopedSpan,
        _ => throw new ArgumentException(
            $"Unsupported span_edit_mode '{value}'. Expected 'ProjectedSpan' or 'DevelopedSpan'.",
            "span_edit_mode")
    };

    private static FuselageOversizeMode ParseFuselageOversizeMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "switch_to_a3" or "switchtoa3" => FuselageOversizeMode.SwitchToA3,
        "split_pages" or "splitpages" => FuselageOversizeMode.SplitPages,
        "error" => FuselageOversizeMode.Error,
        _ => throw new ArgumentException(
            $"Unsupported oversize_mode '{value}'. Expected 'SwitchToA3', 'SplitPages', or 'Error'.",
            "oversize_mode")
    };

    private static string FormatXflr5ReLabel(double re) =>
        string.Create(CultureInfo.InvariantCulture, $"Re{re / 1_000_000.0:F2}");

    private static McpToolExecutionResult CreateToolError(string message) =>
        new(IsError: true, Payload: new { errorCode = "TOOL_ERROR", message });

    private static JsonElement ParseSchema(string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return doc.RootElement.Clone();
    }

    #endregion

    private static IReadOnlyList<McpToolDefinition> BuildDefinitions() =>
    [
        new(
            "set_aero_edge_mapping",
            "Assign aerodynamic part roles (main_wing_id, h_tail_id, v_tail_id, fuselage_id) and optional moment-arm overrides.",
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            "Configure foam density, aircraft preset eligibility flags (is_multi_engine, is_autonomous), and custom weight items with 3D CG coordinates.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "foam_density_g_per_cm3": { "type": "number" },
                "is_multi_engine": { "type": "boolean" },
                "is_autonomous": { "type": "boolean" },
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
            ParseSchema("""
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
            ParseSchema("""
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
            """)),
        new(
            "export_fuselage_master_pdf",
            "Export 1:1 scale fuselage cross-section master PDF at specified X stations.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "part_id": { "type": "string", "format": "uuid" },
                "output_path": { "type": "string" },
                "x_positions_mm": { "type": "array", "items": { "type": "number" } },
                "half_section": { "type": "boolean" },
                "left_half": { "type": "boolean" },
                "oversize_mode": { "type": "string", "enum": ["SwitchToA3", "SplitPages", "Error", "switch_to_a3", "split_pages", "error"] }
              },
              "required": ["project_path", "part_id", "output_path", "x_positions_mm"]
            }
            """)),
        new(
            "export_airfoil_master_pdf",
            "Export 1:1 scale A3 airfoil master template PDF with 20mm fore/aft margins and 50mm frame.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "output_path": { "type": "string" },
                "airfoil_id": { "type": "string", "format": "uuid" },
                "chord_mm": { "type": "number" },
                "effective_angle_deg": { "type": "number" },
                "copies": { "type": "integer" },
                "pack_multiple_on_page": { "type": "boolean" },
                "confirm_height_override": { "type": "boolean" },
                "custom_label": { "type": "string" }
              },
              "required": ["project_path", "output_path", "airfoil_id", "chord_mm"]
            }
            """)),
        new(
            "export_xflr5_package",
            "Export XFLR5 v6.62 package (plane.xml, polar_T*.xml, airfoil .dat files) with computed atmosphere, CG, and inertia.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "output_dir": { "type": "string" },
                "include_body": { "type": "boolean" },
                "cruise_speed_ms": { "type": "number" },
                "use_computed_inertia": { "type": "boolean" }
              },
              "required": ["project_path", "output_dir"]
            }
            """)),
        new(
            "export_flow5_design",
            "Export flow5ctl design.yaml and airfoils/*.dat with computed atmosphere and SI mass/CG.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "output_dir": { "type": "string" },
                "cruise_speed_ms": { "type": "number" },
                "polar_reynolds": { "type": "array", "items": { "type": "number" } }
              },
              "required": ["project_path", "output_dir"]
            }
            """)),
        new(
            "list_history",
            "List saved gzip history snapshots for a project file.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" }
              },
              "required": ["project_path"]
            }
            """)),
        new(
            "restore_history",
            "Restore a project file to a previous history snapshot while monotonically incrementing revision.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "entry_id": { "type": "string" },
                "expected_revision": { "type": "integer" }
              },
              "required": ["project_path", "entry_id"]
            }
            """)),
        new(
            "recover_history",
            "Inspect or recover history snapshots for a project file even when the main .pdes.json file is missing or corrupted. Omit entry_id to discover project IDs and list snapshots; provide entry_id (and project_id if multiple exist) to recover.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "project_id": { "type": "string", "format": "uuid" },
                "entry_id": { "type": "string" }
              },
              "required": ["project_path"]
            }
            """))
    ];
}
