using System.Text.Json;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// 翼型の取り込み・生成・割当、胴体ステーション、中空区間、フィレット設定、
/// 断面プロファイル評価を扱う MCP ツールハンドラ。
/// </summary>
public sealed class SectionToolHandlers
{
    private readonly McpToolContext _context;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public SectionToolHandlers(McpToolContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _definitions = BuildDefinitions();
    }

    public IReadOnlyList<McpToolDefinition> GetToolDefinitions() => _definitions;

    public bool TryHandle(string toolName, JsonElement args, out McpToolExecutionResult result)
    {
        switch (toolName)
        {
            case "get_section_profile":
                result = HandleGetSectionProfile(args);
                return true;

            case "import_airfoil":
            case "generate_naca4_airfoil":
            case "assign_airfoil":
            case "set_fuselage_stations":
            case "set_hollow_zones":
            case "set_fillet_config":
                result = McpArgParsers.ExecuteProjectMutation(_context, toolName, args, (current, toolArgs) =>
                {
                    if (!TryApplyMutation(toolName, current, toolArgs, out var updated, out var details))
                    {
                        throw new InvalidOperationException($"Unsupported mutation tool '{toolName}'.");
                    }

                    return (updated, details);
                });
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
            case "import_airfoil":
                (updated, details) = ApplyImportAirfoil(current, args);
                return true;
            case "generate_naca4_airfoil":
                (updated, details) = ApplyGenerateNaca4Airfoil(current, args);
                return true;
            case "assign_airfoil":
                (updated, details) = ApplyAssignAirfoil(current, args);
                return true;
            case "set_fuselage_stations":
                (updated, details) = ApplySetFuselageStations(current, args);
                return true;
            case "set_hollow_zones":
                (updated, details) = ApplySetHollowZones(current, args);
                return true;
            case "set_fillet_config":
                (updated, details) = ApplySetFilletConfig(current, args);
                return true;
            default:
                updated = current;
                details = null;
                return false;
        }
    }

    private McpToolExecutionResult HandleGetSectionProfile(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var xMm = McpToolContext.GetRequiredDouble(args, "x_mm");
        var sampleCount = McpToolContext.GetOptionalInt(args, "sample_count") ?? CrossSectionGenerator.DefaultSampleCount;

        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);
        var fuselage = McpArgParsers.FindPartOfTypeOrThrow<FuselagePart>(loaded.Project, partId, "get_section_profile");

        var profile = HollowSectionEngine.EvaluateAtX(fuselage, xMm, sampleCount);
        return new
        {
            projectPath = normalizedPath,
            revision = loaded.Project.Revision,
            partId = fuselage.Id,
            partName = fuselage.Name,
            profile
        };
    });

    private (PlaneProject Updated, object? Details) ApplyImportAirfoil(PlaneProject current, JsonElement args)
    {
        var sourcePath = McpToolContext.GetOptionalString(args, "source_path");
        var content = McpToolContext.GetOptionalString(args, "content");
        var formatOpt = McpToolContext.GetOptionalString(args, "format");
        var explicitName = McpToolContext.GetOptionalString(args, "name");

        if (explicitName is not null && string.IsNullOrWhiteSpace(explicitName))
        {
            throw new ArgumentException("Argument 'name' must not be empty or whitespace when provided.", "name");
        }

        var hasSourcePath = !string.IsNullOrWhiteSpace(sourcePath);
        var hasContent = content is not null;

        if (!hasSourcePath && !hasContent)
        {
            throw new ArgumentException("Either 'source_path' or 'content' must be provided.");
        }

        if (hasSourcePath && hasContent)
        {
            throw new ArgumentException("Specify either 'source_path' or 'content', not both.");
        }

        string rawContent;
        string? normalizedSourcePath = null;
        string format;
        string? fallbackName = explicitName?.Trim();

        if (hasSourcePath)
        {
            normalizedSourcePath = _context.EnsureAllowedPath(sourcePath!);
            if (!File.Exists(normalizedSourcePath))
            {
                throw new FileNotFoundException($"Airfoil file not found: '{normalizedSourcePath}'.", normalizedSourcePath);
            }

            rawContent = File.ReadAllText(normalizedSourcePath);
            if (formatOpt is not null)
            {
                format = McpArgParsers.NormalizeAirfoilFormat(formatOpt);
            }
            else
            {
                var ext = Path.GetExtension(normalizedSourcePath).ToLowerInvariant();
                format = ext switch
                {
                    ".dat" => "dat",
                    ".csv" => "csv",
                    _ => throw new ArgumentException(
                        $"Cannot infer airfoil format from extension '{ext}'. Specify 'format' as 'dat' or 'csv'.",
                        "format")
                };
            }

            fallbackName ??= Path.GetFileNameWithoutExtension(normalizedSourcePath);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(formatOpt))
            {
                throw new ArgumentException("Argument 'format' ('dat' or 'csv') is required when importing from 'content'.", "format");
            }

            format = McpArgParsers.NormalizeAirfoilFormat(formatOpt);
            rawContent = content!;
        }

        AirfoilImportResult importResult = format switch
        {
            "dat" => AirfoilParser.ParseDat(rawContent, fallbackName, normalizedSourcePath),
            "csv" => AirfoilParser.ParseCsv(
                rawContent,
                fallbackName ?? throw new ArgumentException("Argument 'name' is required when importing CSV airfoil from 'content'.", "name"),
                normalizedSourcePath),
            _ => throw new ArgumentException($"Unsupported airfoil format '{format}'. Expected 'dat' or 'csv'.", "format")
        };

        var airfoil = explicitName is not null
            ? importResult.Airfoil with { Name = explicitName.Trim() }
            : importResult.Airfoil;
        airfoil.Validate();

        var updatedAirfoils = current.Airfoils.Append(airfoil).ToArray();
        return (current with { Airfoils = updatedAirfoils }, new
        {
            airfoilId = airfoil.Id,
            name = airfoil.Name,
            originalFormat = airfoil.OriginalFormat.ToString(),
            pointCount = airfoil.Points.Count,
            trailingEdgeGap = airfoil.TrailingEdgeGap,
            sourcePath = airfoil.SourcePath,
            warnings = importResult.Warnings
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyGenerateNaca4Airfoil(PlaneProject current, JsonElement args)
    {
        var code = McpToolContext.GetRequiredString(args, "code").Trim();
        var pointsPerSurface = McpToolContext.GetOptionalInt(args, "points_per_surface") ?? 60;
        var closedTrailingEdge = McpToolContext.GetOptionalBool(args, "closed_trailing_edge") ?? true;
        var explicitName = McpToolContext.GetOptionalString(args, "name");

        if (explicitName is not null && string.IsNullOrWhiteSpace(explicitName))
        {
            throw new ArgumentException("Argument 'name' must not be empty or whitespace when provided.", "name");
        }

        var airfoil = Naca4Generator.Generate(code, pointsPerSurface, closedTrailingEdge);
        if (explicitName is not null)
        {
            airfoil = airfoil with { Name = explicitName.Trim() };
        }
        airfoil.Validate();

        var updatedAirfoils = current.Airfoils.Append(airfoil).ToArray();
        return (current with { Airfoils = updatedAirfoils }, new
        {
            airfoilId = airfoil.Id,
            name = airfoil.Name,
            code,
            originalFormat = airfoil.OriginalFormat.ToString(),
            pointCount = airfoil.Points.Count,
            trailingEdgeGap = airfoil.TrailingEdgeGap
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyAssignAirfoil(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var airfoilId = McpToolContext.GetRequiredGuid(args, "airfoil_id");
        var sectionIndex = McpToolContext.GetOptionalInt(args, "section_index");

        if (!current.Airfoils.Any(a => a.Id == airfoilId))
        {
            throw new ArgumentException($"Airfoil '{airfoilId}' was not found in project.", "airfoil_id");
        }

        var (partIdx, wing) = McpArgParsers.FindPartIndexAndTypeOrThrow<WingPart>(current, partId, "assign_airfoil");
        if (wing.Sections.Count == 0)
        {
            throw new InvalidOperationException($"Wing '{wing.Name}' has no sections to assign an airfoil to.");
        }

        var updatedSections = wing.Sections.ToArray();
        int updatedCount;
        if (sectionIndex.HasValue)
        {
            var idx = sectionIndex.Value;
            if (idx < 0 || idx >= updatedSections.Length)
            {
                throw new ArgumentOutOfRangeException(
                    "section_index",
                    idx,
                    $"section_index ({idx}) must be between 0 and {updatedSections.Length - 1}.");
            }

            updatedSections[idx] = updatedSections[idx] with { AirfoilId = airfoilId };
            updatedCount = 1;
        }
        else
        {
            for (var i = 0; i < updatedSections.Length; i++)
            {
                updatedSections[i] = updatedSections[i] with { AirfoilId = airfoilId };
            }
            updatedCount = updatedSections.Length;
        }

        var updatedWing = wing with { Sections = updatedSections };
        updatedWing.Validate();
        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIdx, updatedWing);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedWing.Id,
            airfoilId,
            sectionIndex,
            updatedSectionCount = updatedCount
        });
    }

    private static (PlaneProject Updated, object? Details) ApplySetFuselageStations(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var stationsProp = McpToolContext.GetRequiredProperty(args, "stations");
        if (stationsProp.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("Argument 'stations' must be a JSON array.", "stations");
        }

        var (partIdx, fuselage) = McpArgParsers.FindPartIndexAndTypeOrThrow<FuselagePart>(current, partId, "set_fuselage_stations");
        var stations = new List<FuselageStation>(stationsProp.GetArrayLength());

        foreach (var item in stationsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Each station entry must be a JSON object.", "stations");
            }

            var xMm = McpToolContext.GetRequiredDouble(item, "x_mm");
            var preset = McpArgParsers.ParseSectionPresetKind(McpToolContext.GetRequiredString(item, "preset"));
            var widthMm = McpToolContext.GetRequiredDouble(item, "width_mm");
            var topHeightMm = McpToolContext.GetRequiredDouble(item, "top_height_mm");
            var bottomHeightMm = McpToolContext.GetRequiredDouble(item, "bottom_height_mm");
            var cornerRadiusMm = McpToolContext.GetOptionalDouble(item, "corner_radius_mm") ?? 0.0;
            var topWidthRatio = McpToolContext.GetOptionalDouble(item, "top_width_ratio") ?? 1.0;
            var interpStr = McpToolContext.GetOptionalString(item, "interpolation");
            var interpolation = interpStr is not null
                ? McpArgParsers.ParseStationInterpolationMode(interpStr)
                : StationInterpolationMode.Linear;

            IReadOnlyList<Point2D>? customContour = null;
            var contourProp = McpToolContext.GetOptionalProperty(item, "custom_contour");
            if (contourProp.HasValue)
            {
                if (contourProp.Value.ValueKind != JsonValueKind.Array)
                {
                    throw new ArgumentException("Station 'custom_contour' must be an array of 2D points.", "custom_contour");
                }

                var pts = new List<Point2D>(contourProp.Value.GetArrayLength());
                foreach (var ptElem in contourProp.Value.EnumerateArray())
                {
                    pts.Add(McpArgParsers.ParsePoint2DElement(ptElem, "custom_contour"));
                }
                customContour = pts;
            }

            var station = new FuselageStation(
                XMm: xMm,
                Preset: preset,
                WidthMm: widthMm,
                TopHeightMm: topHeightMm,
                BottomHeightMm: bottomHeightMm,
                CornerRadiusMm: cornerRadiusMm,
                TopWidthRatio: topWidthRatio,
                Interpolation: interpolation,
                CustomContour: customContour);
            station.Validate();
            stations.Add(station);
        }

        var updatedFuselage = fuselage with { Stations = stations };
        updatedFuselage.Validate();
        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIdx, updatedFuselage);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedFuselage.Id,
            stationCount = stations.Count
        });
    }

    private static (PlaneProject Updated, object? Details) ApplySetHollowZones(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var zonesProp = McpToolContext.GetRequiredProperty(args, "hollow_zones");
        if (zonesProp.ValueKind != JsonValueKind.Array)
        {
            throw new ArgumentException("Argument 'hollow_zones' must be a JSON array.", "hollow_zones");
        }

        var (partIdx, fuselage) = McpArgParsers.FindPartIndexAndTypeOrThrow<FuselagePart>(current, partId, "set_hollow_zones");
        var zones = new List<HollowZone>(zonesProp.GetArrayLength());

        foreach (var item in zonesProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Each hollow zone entry must be a JSON object.", "hollow_zones");
            }

            var zone = new HollowZone(
                XStartMm: McpToolContext.GetRequiredDouble(item, "x_start_mm"),
                XEndMm: McpToolContext.GetRequiredDouble(item, "x_end_mm"),
                WallThicknessMm: McpToolContext.GetRequiredDouble(item, "wall_thickness_mm"),
                MinInnerRadiusMm: McpToolContext.GetOptionalDouble(item, "min_inner_radius_mm") ?? 0.0,
                MinRemainingThicknessMm: McpToolContext.GetOptionalDouble(item, "min_remaining_thickness_mm") ?? 1.0,
                HasFrontBulkhead: McpToolContext.GetOptionalBool(item, "has_front_bulkhead") ?? true,
                HasRearBulkhead: McpToolContext.GetOptionalBool(item, "has_rear_bulkhead") ?? true);
            zone.Validate();
            zones.Add(zone);
        }

        var updatedFuselage = fuselage with { HollowZones = zones };
        updatedFuselage.Validate();
        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIdx, updatedFuselage);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedFuselage.Id,
            hollowZoneCount = zones.Count
        });
    }

    private static (PlaneProject Updated, object? Details) ApplySetFilletConfig(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var partIdx = McpArgParsers.FindPartIndexOrThrow(current, partId);
        var part = current.Parts[partIdx];

        var tabWidth = McpToolContext.GetOptionalDouble(args, "extension_tab_width_mm");
        var tabLength = McpToolContext.GetOptionalDouble(args, "extension_tab_length_mm");
        var tabRadius = McpToolContext.GetOptionalDouble(args, "outer_tab_corner_radius_mm");

        var wingEnabled = McpToolContext.GetOptionalBool(args, "enabled");
        var wingRadius = McpToolContext.GetOptionalDouble(args, "fillet_radius_mm");
        var wingBlocks = McpToolContext.GetOptionalInt(args, "block_count");

        if (part is FuselagePart fuselage)
        {
            if (wingEnabled.HasValue || wingRadius.HasValue || wingBlocks.HasValue)
            {
                throw new ArgumentException("Wing fillet arguments ('enabled', 'fillet_radius_mm', 'block_count') are not valid for a fuselage part.");
            }

            if (!tabWidth.HasValue && !tabLength.HasValue && !tabRadius.HasValue)
            {
                throw new ArgumentException("At least one of 'extension_tab_width_mm', 'extension_tab_length_mm', or 'outer_tab_corner_radius_mm' must be provided.");
            }

            var updatedConfig = fuselage.FilletConfig with
            {
                ExtensionTabWidthMm = tabWidth ?? fuselage.FilletConfig.ExtensionTabWidthMm,
                ExtensionTabLengthMm = tabLength ?? fuselage.FilletConfig.ExtensionTabLengthMm,
                OuterTabCornerRadiusMm = tabRadius ?? fuselage.FilletConfig.OuterTabCornerRadiusMm
            };
            updatedConfig.Validate();

            var updatedFuselage = fuselage with { FilletConfig = updatedConfig };
            var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIdx, updatedFuselage);
            return (current with { Parts = updatedParts }, new
            {
                partId = updatedFuselage.Id,
                partKind = McpArgParsers.FormatPartKind(updatedFuselage.Kind),
                filletConfig = updatedConfig
            });
        }

        if (part is WingPart wing)
        {
            if (tabWidth.HasValue || tabLength.HasValue || tabRadius.HasValue)
            {
                throw new ArgumentException("Fuselage fillet arguments ('extension_tab_width_mm', 'extension_tab_length_mm', 'outer_tab_corner_radius_mm') are not valid for a wing part.");
            }

            if (!wingEnabled.HasValue && !wingRadius.HasValue && !wingBlocks.HasValue)
            {
                throw new ArgumentException("At least one of 'enabled', 'fillet_radius_mm', or 'block_count' must be provided.");
            }

            var baseConfig = wing.WingFillet ?? new WingFilletConfig();
            var updatedConfig = baseConfig with
            {
                Enabled = wingEnabled ?? baseConfig.Enabled,
                FilletRadiusMm = wingRadius ?? baseConfig.FilletRadiusMm,
                BlockCount = wingBlocks ?? baseConfig.BlockCount
            };
            updatedConfig.Validate();

            var updatedWing = wing with { WingFillet = updatedConfig };
            var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIdx, updatedWing);
            return (current with { Parts = updatedParts }, new
            {
                partId = updatedWing.Id,
                partKind = McpArgParsers.FormatPartKind(updatedWing.Kind),
                wingFillet = updatedConfig
            });
        }

        throw new ArgumentException($"Part '{part.Name}' ({McpArgParsers.FormatPartKind(part.Kind)}) does not support fillet configuration.", "part_id");
    }

    private static IReadOnlyList<McpToolDefinition> BuildDefinitions() =>
    [
        new(
            "import_airfoil",
            "Import a .dat or .csv airfoil from source_path (inside allowed root) or inline content and embed it in the project.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "source_path": { "type": "string" },
                "content": { "type": "string" },
                "format": { "type": "string", "enum": ["dat", "csv"] },
                "name": { "type": "string" }
              },
              "required": ["project_path"]
            }
            """)),
        new(
            "generate_naca4_airfoil",
            "Generate a NACA 4-digit airfoil in normalized Selig CCW order and embed it in the project.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "code": { "type": "string", "description": "4-digit NACA code, e.g. '2412'." },
                "points_per_surface": { "type": "integer" },
                "closed_trailing_edge": { "type": "boolean" },
                "name": { "type": "string" }
              },
              "required": ["project_path", "code"]
            }
            """)),
        new(
            "assign_airfoil",
            "Assign an embedded airfoil to one section or all sections of a wing part.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "airfoil_id": { "type": "string", "format": "uuid" },
                "section_index": { "type": "integer" }
              },
              "required": ["project_path", "part_id", "airfoil_id"]
            }
            """)),
        new(
            "set_fuselage_stations",
            "Set ordered cross-section stations on a fuselage part.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "stations": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "x_mm": { "type": "number" },
                      "preset": { "type": "string", "enum": ["ellipse", "circle", "rectangle", "rounded_rectangle", "trapezoid", "asymmetric_arch", "custom"] },
                      "width_mm": { "type": "number" },
                      "top_height_mm": { "type": "number" },
                      "bottom_height_mm": { "type": "number" },
                      "corner_radius_mm": { "type": "number" },
                      "top_width_ratio": { "type": "number" },
                      "interpolation": { "type": "string", "enum": ["linear", "hermite"] },
                      "custom_contour": { "type": "array" }
                    },
                    "required": ["x_mm", "preset", "width_mm", "top_height_mm", "bottom_height_mm"]
                  }
                }
              },
              "required": ["project_path", "part_id", "stations"]
            }
            """)),
        new(
            "set_hollow_zones",
            "Set non-overlapping hollow zones on a fuselage part.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "hollow_zones": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "x_start_mm": { "type": "number" },
                      "x_end_mm": { "type": "number" },
                      "wall_thickness_mm": { "type": "number" },
                      "min_inner_radius_mm": { "type": "number" },
                      "min_remaining_thickness_mm": { "type": "number" },
                      "has_front_bulkhead": { "type": "boolean" },
                      "has_rear_bulkhead": { "type": "boolean" }
                    },
                    "required": ["x_start_mm", "x_end_mm", "wall_thickness_mm"]
                  }
                }
              },
              "required": ["project_path", "part_id", "hollow_zones"]
            }
            """)),
        new(
            "set_fillet_config",
            "Configure fuselage extension tab fillet settings or wing root fillet settings.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "extension_tab_width_mm": { "type": "number" },
                "extension_tab_length_mm": { "type": "number" },
                "outer_tab_corner_radius_mm": { "type": "number" },
                "enabled": { "type": "boolean" },
                "fillet_radius_mm": { "type": "number" },
                "block_count": { "type": "integer" }
              },
              "required": ["project_path", "part_id"]
            }
            """)),
        new(
            "get_section_profile",
            "Evaluate outer/inner cross-section contours, areas, and warnings at x_mm on a fuselage part.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "part_id": { "type": "string", "format": "uuid" },
                "x_mm": { "type": "number" },
                "sample_count": { "type": "integer" }
              },
              "required": ["project_path", "part_id", "x_mm"]
            }
            """))
    ];
}
