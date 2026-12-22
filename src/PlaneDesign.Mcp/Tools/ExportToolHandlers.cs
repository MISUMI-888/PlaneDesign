using System.Text.Json;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Sections;
using PlaneDesign.Core.Weight;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// 空力エクスポートのプリフライト検査、胴体・翼型マスター PDF 出力、
/// および XFLR5 / flow5 パッケージ出力を扱う MCP ツールハンドラ。
/// </summary>
public sealed class ExportToolHandlers
{
    private const double DefaultFallbackMassKg = 0.2;
    private const double DefaultFallbackCruiseSpeedMs = 4.5;

    private readonly McpToolContext _context;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public ExportToolHandlers(McpToolContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _definitions = BuildDefinitions();
    }

    public IReadOnlyList<McpToolDefinition> GetToolDefinitions() => _definitions;

    public bool TryHandle(string toolName, JsonElement args, out McpToolExecutionResult result)
    {
        switch (toolName)
        {
            case "preflight_aero_export":
                result = HandlePreflightAeroExport(args);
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
            default:
                result = default!;
                return false;
        }
    }

    private McpToolExecutionResult HandlePreflightAeroExport(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var outputDir = McpToolContext.GetRequiredString(args, "output_dir");
        var polarReProp = McpToolContext.GetOptionalProperty(args, "polar_reynolds");

        IReadOnlyList<double>? polarReynolds = null;
        if (polarReProp.HasValue)
        {
            if (polarReProp.Value.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("Argument 'polar_reynolds' must be an array of positive finite numbers.", "polar_reynolds");
            }

            var list = new List<double>(polarReProp.Value.GetArrayLength());
            foreach (var elem in polarReProp.Value.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDouble(out var re) || !double.IsFinite(re) || re <= 0.0)
                {
                    throw new ArgumentException("Every element in 'polar_reynolds' must be a positive finite number.", "polar_reynolds");
                }
                list.Add(re);
            }
            polarReynolds = list;
        }

        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var normalizedOutputDir = _context.EnsureAllowedPath(outputDir);
        var loaded = _context.Repository.Load(normalizedPath);
        var effectivePolarReynolds = polarReynolds ?? loaded.Project.PolarReynolds;
        var preflight = AeroPreflightChecker.Check(loaded.Project, normalizedOutputDir, effectivePolarReynolds);

        return new
        {
            projectPath = normalizedPath,
            outputDir = normalizedOutputDir,
            revision = loaded.Project.Revision,
            canExport = preflight.CanExport,
            issues = preflight.Issues.Select(static i => new
            {
                severity = i.Severity.ToString(),
                code = i.Code,
                message = i.Message
            }).ToArray()
        };
    });

    private McpToolExecutionResult HandleExportFuselageMasterPdf(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var outputPath = McpToolContext.GetRequiredString(args, "output_path");
        var xPositionsElem = McpToolContext.GetRequiredProperty(args, "x_positions_mm");
        var halfSection = McpToolContext.GetOptionalBool(args, "half_section") ?? true;
        var leftHalf = McpToolContext.GetOptionalBool(args, "left_half") ?? true;
        var oversizeModeStr = McpToolContext.GetOptionalString(args, "oversize_mode");

        var applyWingFillet = McpToolContext.GetOptionalBool(args, "apply_wing_fillet") ?? false;
        var multiBlock = McpToolContext.GetOptionalBool(args, "multi_block") ?? false;
        var wingPartId = McpToolContext.GetOptionalGuid(args, "wing_part_id");
        var blockCountOpt = McpToolContext.GetOptionalInt(args, "block_count");
        var filletRadiusOverride = McpToolContext.GetOptionalDouble(args, "fillet_radius_mm");

        if (filletRadiusOverride.HasValue)
        {
            NumericGuards.EnsureNonNegative(filletRadiusOverride.Value, "fillet_radius_mm");
        }

        if (blockCountOpt.HasValue && blockCountOpt.Value < 1)
        {
            throw new ArgumentOutOfRangeException("block_count", blockCountOpt.Value, "block_count must be >= 1.");
        }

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
            ? McpArgParsers.ParseFuselageOversizeMode(oversizeModeStr)
            : FuselageOversizeMode.SwitchToA3;

        var loaded = _context.Repository.Load(normalizedProjectPath);
        var project = loaded.Project;
        var partIndex = McpArgParsers.FindPartIndexOrThrow<FuselagePart>(project.Parts, partId, "part_id");
        var fuselage = (FuselagePart)project.Parts[partIndex];

        var pdfOptions = new FuselageMasterPdfOptions(
            HalfSection: halfSection,
            LeftHalf: leftHalf,
            OversizeMode: oversizeMode);

        if (!applyWingFillet && !multiBlock)
        {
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
        }

        var wing = ResolveWingForFillet(project, wingPartId);
        if (multiBlock)
        {
            if (xPositions.Count < 2)
            {
                throw new ArgumentException(
                    "Argument 'x_positions_mm' must contain at least 2 distinct values (start and end X) when 'multi_block' is true.",
                    "x_positions_mm");
            }

            var xStart = xPositions.Min();
            var xEnd = xPositions.Max();
            if (xEnd <= xStart)
            {
                throw new ArgumentException(
                    "Argument 'x_positions_mm' must span a positive X range (max > min) when 'multi_block' is true.",
                    "x_positions_mm");
            }

            var blockCount = blockCountOpt ?? wing.WingFillet?.BlockCount ?? 1;
            var effectiveWing = filletRadiusOverride.HasValue
                ? wing with
                {
                    WingFillet = (wing.WingFillet ?? new WingFilletConfig()) with
                    {
                        Enabled = true,
                        FilletRadiusMm = filletRadiusOverride.Value,
                        BlockCount = blockCount
                    }
                }
                : wing;

            var batch = WingFilletEngine.GenerateMultiBlockMasters(
                fuselage,
                effectiveWing,
                project.Airfoils,
                blockCount,
                xStart,
                xEnd);

            var wallThicknessMm = ResolveRepresentativeWallThicknessMm(fuselage, batch.Stations);
            var pdfResult = FuselageMasterPdfExporter.BuildFromWingFilletBatch(
                batch,
                fuselage.FilletConfig,
                wallThicknessMm,
                pdfOptions);
            VectorPdfWriter.WriteFileAtomically(normalizedOutputPath, pdfResult.PdfBytes);

            return (object)new
            {
                projectPath = normalizedProjectPath,
                outputPath = normalizedOutputPath,
                partId = fuselage.Id,
                partName = fuselage.Name,
                wingPartId = wing.Id,
                applyWingFillet,
                multiBlock = true,
                blockCount,
                isContinuous3D = batch.IsContinuous3D,
                byteCount = pdfResult.PdfBytes.Length,
                pageSizeUsed = pdfResult.PageSizeUsed,
                pageCount = pdfResult.PageCount,
                placements = pdfResult.Placements,
                warnings = pdfResult.Warnings
            };
        }
        else
        {
            var filletWarnings = new List<string>();
            var items = new List<FuselageMasterItem>(xPositions.Count);
            foreach (var xMm in xPositions)
            {
                var sectionResult = WingFilletEngine.ApplyWingFillet(
                    fuselage,
                    wing,
                    project.Airfoils,
                    xMm,
                    filletRadiusOverride);
                filletWarnings.AddRange(sectionResult.Warnings);

                var isHollow = sectionResult.InnerContourUnfilleted is not null;
                var wallThicknessMm = isHollow
                    ? HollowSectionEngine.EvaluateAtX(fuselage, xMm).AppliedWallThicknessMm
                    : 0.0;

                var label = $"{fuselage.Name} X={xMm.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}mm";
                items.Add(new FuselageMasterItem(
                    Label: label,
                    XMm: xMm,
                    OuterContour: sectionResult.OuterContourWithFillet,
                    InnerContour: sectionResult.InnerContourUnfilleted,
                    WallThicknessMm: wallThicknessMm,
                    FilletConfig: fuselage.FilletConfig,
                    IsHalfSection: pdfOptions.HalfSection,
                    IsLeftHalf: pdfOptions.LeftHalf));
            }

            var pdfResult = FuselageMasterPdfExporter.BuildFromItems(items, pdfOptions);
            VectorPdfWriter.WriteFileAtomically(normalizedOutputPath, pdfResult.PdfBytes);

            var mergedWarnings = filletWarnings
                .Concat(pdfResult.Warnings)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            return new
            {
                projectPath = normalizedProjectPath,
                outputPath = normalizedOutputPath,
                partId = fuselage.Id,
                partName = fuselage.Name,
                wingPartId = wing.Id,
                applyWingFillet = true,
                multiBlock = false,
                byteCount = pdfResult.PdfBytes.Length,
                pageSizeUsed = pdfResult.PageSizeUsed,
                pageCount = pdfResult.PageCount,
                placements = pdfResult.Placements,
                warnings = mergedWarnings
            };
        }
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
                PolarReynolds: polarReynolds,
                InertiaKgM2: [weight.Si.IxxKgM2, weight.Si.IyyKgM2, weight.Si.IzzKgM2, weight.Si.IxzKgM2]);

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

    private static WingPart ResolveWingForFillet(PlaneProject project, Guid? explicitWingPartId)
    {
        if (explicitWingPartId.HasValue)
        {
            return McpArgParsers.FindPartOfTypeOrThrow<WingPart>(
                project,
                explicitWingPartId.Value,
                "export_fuselage_master_pdf");
        }

        if (project.AeroEdgeMapping?.MainWingId is { } mappedId
            && project.Parts.FirstOrDefault(p => p.Id == mappedId) is WingPart mapped)
        {
            return mapped;
        }

        var byRole = project.Parts.OfType<WingPart>().FirstOrDefault(static w => w.Role == PartRole.MainWing);
        if (byRole is not null)
        {
            return byRole;
        }

        var byKind = project.Parts.OfType<WingPart>().FirstOrDefault(static w => w.Kind == PartKind.MainWing);
        if (byKind is not null)
        {
            return byKind;
        }

        throw new ArgumentException(
            "No main wing part found for wing fillet export. Provide 'wing_part_id'.",
            "wing_part_id");
    }

    private static double ResolveRepresentativeWallThicknessMm(
        FuselagePart fuselage,
        IReadOnlyList<WingFilletSectionResult> stations)
    {
        foreach (var station in stations)
        {
            if (station.InnerContourUnfilleted is not null)
            {
                var eval = HollowSectionEngine.EvaluateAtX(fuselage, station.XMm);
                if (eval.AppliedWallThicknessMm > 0.0)
                {
                    return eval.AppliedWallThicknessMm;
                }
            }
        }

        return 0.0;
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
                McpArgParsers.BuildAeroOptionsFromProject(project, aircraftMassKg: massKg));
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

    private static IReadOnlyList<McpToolDefinition> BuildDefinitions() =>
    [
        new(
            "preflight_aero_export",
            "Run low-Reynolds aerodynamic export preflight checks (ASCII paths/names, airfoil winding, Re rounding, tail overlap).",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "output_dir": { "type": "string" },
                "polar_reynolds": { "type": "array", "items": { "type": "number" } }
              },
              "required": ["project_path", "output_dir"]
            }
            """)),
        new(
            "export_fuselage_master_pdf",
            "Export 1:1 scale fuselage cross-section master PDF at specified X stations, optionally applying wing root fillets or multi-block slicing.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "part_id": { "type": "string", "format": "uuid" },
                "output_path": { "type": "string" },
                "x_positions_mm": { "type": "array", "items": { "type": "number" } },
                "half_section": { "type": "boolean" },
                "left_half": { "type": "boolean" },
                "oversize_mode": { "type": "string", "enum": ["SwitchToA3", "SplitPages", "Error", "switch_to_a3", "split_pages", "error"] },
                "apply_wing_fillet": { "type": "boolean" },
                "multi_block": { "type": "boolean" },
                "wing_part_id": { "type": "string", "format": "uuid" },
                "block_count": { "type": "integer", "minimum": 1 },
                "fillet_radius_mm": { "type": "number", "minimum": 0 }
              },
              "required": ["project_path", "part_id", "output_path", "x_positions_mm"]
            }
            """)),
        new(
            "export_airfoil_master_pdf",
            "Export 1:1 scale A3 airfoil master template PDF with 20mm fore/aft margins and 50mm frame.",
            McpArgParsers.ParseSchema("""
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
            McpArgParsers.ParseSchema("""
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
            McpArgParsers.ParseSchema("""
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
            """))
    ];
}
