using System.Globalization;
using System.Text.Json;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// MCP ツールハンドラ間で共有する引数パース、モデル解決、定義スキーマ生成のヘルパー。
/// </summary>
internal static class McpArgParsers
{
    internal static McpToolExecutionResult ExecuteProjectMutation(
        McpToolContext context,
        string toolName,
        JsonElement args,
        Func<PlaneProject, JsonElement, (PlaneProject Updated, object? Details)> apply)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(apply);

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

        return context.ExecuteMutation(
            projectPath,
            expectedRevision,
            toolName,
            current => apply(current, args));
    }

    internal static PlanePart FindPartOrThrow(PlaneProject project, Guid partId)
    {
        var index = FindPartIndexOrThrow(project, partId);
        return project.Parts[index];
    }

    internal static int FindPartIndexOrThrow(PlaneProject project, Guid partId)
    {
        for (var i = 0; i < project.Parts.Count; i++)
        {
            if (project.Parts[i].Id == partId)
            {
                return i;
            }
        }

        throw new ArgumentException($"Part '{partId}' was not found in project.", "part_id");
    }

    internal static TPart FindPartOfTypeOrThrow<TPart>(PlaneProject project, Guid partId, string toolName)
        where TPart : PlanePart
    {
        var (_, typed) = FindPartIndexAndTypeOrThrow<TPart>(project, partId, toolName);
        return typed;
    }

    internal static (int Index, TPart Part) FindPartIndexAndTypeOrThrow<TPart>(
        PlaneProject project,
        Guid partId,
        string toolName)
        where TPart : PlanePart
    {
        var idx = FindPartIndexOrThrow(project, partId);
        if (project.Parts[idx] is not TPart typed)
        {
            throw new ArgumentException(
                $"Part '{project.Parts[idx].Name}' ({FormatPartKind(project.Parts[idx].Kind)}) is not a {typeof(TPart).Name} as required by '{toolName}'.",
                "part_id");
        }

        return (idx, typed);
    }

    internal static int FindPartIndexOrThrow<TPart>(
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

    internal static int FindSegmentIndexOrThrow(CustomPart custom, Guid segmentId)
    {
        for (var i = 0; i < custom.Segments.Count; i++)
        {
            if (custom.Segments[i].Id == segmentId)
            {
                return i;
            }
        }

        throw new ArgumentException($"Segment '{segmentId}' was not found in part '{custom.Name}'.", "segment_id");
    }

    internal static PlanePart[] ReplacePartAt(IReadOnlyList<PlanePart> parts, int index, PlanePart replacement)
    {
        var result = parts.ToArray();
        result[index] = replacement;
        return result;
    }

    internal static object SummarizePartBrief(PlanePart part) => part switch
    {
        FuselagePart f => new
        {
            id = f.Id,
            name = f.Name,
            kind = FormatPartKind(f.Kind),
            role = f.Role.ToString(),
            symmetry = f.Symmetry,
            origin = f.Origin,
            stationCount = f.Stations.Count,
            hollowZoneCount = f.HollowZones.Count
        },
        WingPart w => new
        {
            id = w.Id,
            name = w.Name,
            kind = FormatPartKind(w.Kind),
            role = w.Role.ToString(),
            symmetry = w.Symmetry,
            origin = w.Origin,
            sectionCount = w.Sections.Count,
            spanEditMode = w.SpanEditMode.ToString()
        },
        CustomPart c => new
        {
            id = c.Id,
            name = c.Name,
            kind = FormatPartKind(c.Kind),
            role = c.Role.ToString(),
            symmetry = c.Symmetry,
            origin = c.Origin,
            plane = c.Plane.ToString(),
            segmentCount = c.Segments.Count,
            isAuxiliary = c.IsAuxiliary,
            requireClosedLoop = c.RequireClosedLoop
        },
        _ => new
        {
            id = part.Id,
            name = part.Name,
            kind = FormatPartKind(part.Kind),
            role = part.Role.ToString(),
            symmetry = part.Symmetry,
            origin = part.Origin
        }
    };

    internal static Point3D? ParseOptionalPoint3D(JsonElement args, string name)
    {
        var prop = McpToolContext.GetOptionalProperty(args, name);
        if (!prop.HasValue)
        {
            return null;
        }

        var elem = prop.Value;
        Point3D pt;
        if (elem.ValueKind == JsonValueKind.Object)
        {
            pt = new Point3D(
                McpToolContext.GetRequiredDouble(elem, "x"),
                McpToolContext.GetRequiredDouble(elem, "y"),
                McpToolContext.GetRequiredDouble(elem, "z"));
        }
        else if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() == 3)
        {
            pt = new Point3D(
                ExtractFiniteArrayNumber(elem[0], $"{name}[0]"),
                ExtractFiniteArrayNumber(elem[1], $"{name}[1]"),
                ExtractFiniteArrayNumber(elem[2], $"{name}[2]"));
        }
        else
        {
            throw new ArgumentException($"Argument '{name}' must be a {{x, y, z}} object or a [x, y, z] array.", name);
        }

        NumericGuards.EnsureFinite(pt, name);
        return pt;
    }

    internal static Point3D ParsePoint3D(JsonElement parent, string name)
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

    internal static Point2D ReadPoint2D(JsonElement args, string nestedName, string xName, string yName)
    {
        var nested = McpToolContext.GetOptionalProperty(args, nestedName);
        if (nested.HasValue)
        {
            return ParsePoint2DElement(nested.Value, nestedName);
        }

        var pt = new Point2D(
            McpToolContext.GetRequiredDouble(args, xName),
            McpToolContext.GetRequiredDouble(args, yName));
        NumericGuards.EnsureFinite(pt, nestedName);
        return pt;
    }

    internal static Point2D ParsePoint2DElement(JsonElement elem, string name)
    {
        Point2D pt;
        if (elem.ValueKind == JsonValueKind.Object)
        {
            pt = new Point2D(
                McpToolContext.GetRequiredDouble(elem, "x"),
                McpToolContext.GetRequiredDouble(elem, "y"));
        }
        else if (elem.ValueKind == JsonValueKind.Array && elem.GetArrayLength() == 2)
        {
            pt = new Point2D(
                ExtractFiniteArrayNumber(elem[0], $"{name}[0]"),
                ExtractFiniteArrayNumber(elem[1], $"{name}[1]"));
        }
        else
        {
            throw new ArgumentException($"Point in '{name}' must be a {{x, y}} object or a [x, y] array.", name);
        }

        NumericGuards.EnsureFinite(pt, name);
        return pt;
    }

    internal static double ExtractFiniteArrayNumber(JsonElement elem, string name)
    {
        if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDouble(out var val) || !double.IsFinite(val))
        {
            throw new ArgumentException($"Coordinate '{name}' must be a finite number.", name);
        }

        return val;
    }

    internal static double ExtractFiniteNumber(JsonElement elem, string name)
    {
        if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDouble(out var value) || !double.IsFinite(value))
        {
            throw new ArgumentException($"Argument '{name}' must be a finite number.", name);
        }

        return value;
    }

    internal static string NormalizeAirfoilFormat(string format) => format.Trim().ToLowerInvariant() switch
    {
        "dat" => "dat",
        "csv" => "csv",
        _ => throw new ArgumentException($"Unsupported airfoil format '{format}'. Expected 'dat' or 'csv'.", "format")
    };

    internal static PartKind ParsePartKind(string value) => value.Trim().ToLowerInvariant() switch
    {
        "fuselage" => PartKind.Fuselage,
        "main_wing" or "mainwing" => PartKind.MainWing,
        "h_tail" or "htail" => PartKind.HTail,
        "v_tail" or "vtail" => PartKind.VTail,
        "v_tail_angled" or "vtailangled" => PartKind.VTailAngled,
        "canard" => PartKind.Canard,
        "custom" => PartKind.Custom,
        _ => throw new ArgumentException(
            $"Unsupported part kind '{value}'. Expected 'fuselage', 'main_wing', 'h_tail', 'v_tail', 'v_tail_angled', 'canard', or 'custom'.",
            "kind")
    };

    internal static string FormatPartKind(PartKind kind) => kind switch
    {
        PartKind.Fuselage => "fuselage",
        PartKind.MainWing => "main_wing",
        PartKind.HTail => "h_tail",
        PartKind.VTail => "v_tail",
        PartKind.VTailAngled => "v_tail_angled",
        PartKind.Canard => "canard",
        PartKind.Custom => "custom",
        _ => kind.ToString()
    };

    internal static PartRole DefaultRoleForKind(PartKind kind) => kind switch
    {
        PartKind.Fuselage => PartRole.Fuselage,
        PartKind.MainWing => PartRole.MainWing,
        PartKind.HTail => PartRole.HorizontalTail,
        PartKind.VTail => PartRole.VerticalTail,
        PartKind.VTailAngled => PartRole.VTail,
        PartKind.Canard => PartRole.Canard,
        _ => PartRole.None
    };

    internal static PartRole ParsePartRole(string value) => value.Trim().ToLowerInvariant() switch
    {
        "none" => PartRole.None,
        "fuselage" => PartRole.Fuselage,
        "main_wing" or "mainwing" => PartRole.MainWing,
        "horizontal_tail" or "horizontaltail" => PartRole.HorizontalTail,
        "vertical_tail" or "verticaltail" => PartRole.VerticalTail,
        "v_tail" or "vtail" => PartRole.VTail,
        "canard" => PartRole.Canard,
        "auxiliary" => PartRole.Auxiliary,
        _ => throw new ArgumentException($"Unsupported part role '{value}'.", "role")
    };

    internal static ViewPlane ParseViewPlane(string value) => value.Trim().ToLowerInvariant() switch
    {
        "top_xy" or "topxy" => ViewPlane.TopXY,
        "side_xz" or "sidexz" => ViewPlane.SideXZ,
        "front_yz" or "frontyz" => ViewPlane.FrontYZ,
        _ => throw new ArgumentException($"Unsupported view plane '{value}'. Expected 'TopXY', 'SideXZ', or 'FrontYZ'.", "plane")
    };

    internal static SectionPresetKind ParseSectionPresetKind(string value) => value.Trim().ToLowerInvariant() switch
    {
        "ellipse" => SectionPresetKind.Ellipse,
        "circle" => SectionPresetKind.Circle,
        "rectangle" => SectionPresetKind.Rectangle,
        "rounded_rectangle" or "roundedrectangle" => SectionPresetKind.RoundedRectangle,
        "trapezoid" => SectionPresetKind.Trapezoid,
        "asymmetric_arch" or "asymmetricarch" => SectionPresetKind.AsymmetricArch,
        "custom" => SectionPresetKind.Custom,
        _ => throw new ArgumentException($"Unsupported section preset '{value}'.", "preset")
    };

    internal static StationInterpolationMode ParseStationInterpolationMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "linear" => StationInterpolationMode.Linear,
        "hermite" => StationInterpolationMode.Hermite,
        _ => throw new ArgumentException($"Unsupported interpolation mode '{value}'. Expected 'linear' or 'hermite'.", "interpolation")
    };

    internal static SpanEditMode ParseSpanEditMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "projected_span" or "projectedspan" => SpanEditMode.ProjectedSpan,
        "developed_span" or "developedspan" => SpanEditMode.DevelopedSpan,
        _ => throw new ArgumentException(
            $"Unsupported span_edit_mode '{value}'. Expected 'ProjectedSpan' or 'DevelopedSpan'.",
            "span_edit_mode")
    };

    internal static PropulsionLayout ParsePropulsionLayout(string value) => value.Trim().ToLowerInvariant() switch
    {
        "single" => PropulsionLayout.Single,
        "twin_wing_mounted" or "twinwingmounted" => PropulsionLayout.TwinWingMounted,
        "twin_push_pull" or "twinpushpull" => PropulsionLayout.TwinPushPull,
        "twin_coaxial" or "twincoaxial" => PropulsionLayout.TwinCoaxial,
        _ => throw new ArgumentException(
            $"Unsupported propulsion_layout '{value}'. Expected 'Single', 'TwinWingMounted', 'TwinPushPull', or 'TwinCoaxial'.",
            "propulsion_layout")
    };

    internal static FuselageOversizeMode ParseFuselageOversizeMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "switch_to_a3" or "switchtoa3" => FuselageOversizeMode.SwitchToA3,
        "split_pages" or "splitpages" => FuselageOversizeMode.SplitPages,
        "error" => FuselageOversizeMode.Error,
        _ => throw new ArgumentException(
            $"Unsupported oversize_mode '{value}'. Expected 'SwitchToA3', 'SplitPages', or 'Error'.",
            "oversize_mode")
    };

    internal static string FormatXflr5ReLabel(double re) =>
        string.Create(CultureInfo.InvariantCulture, $"Re{re / 1_000_000.0:F2}");

    internal static ProjectAeroOptions BuildAeroOptionsFromProject(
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

    internal static McpToolExecutionResult CreateToolError(string message) =>
        new(IsError: true, Payload: new { errorCode = "TOOL_ERROR", message });

    internal static JsonElement ParseSchema(string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return doc.RootElement.Clone();
    }
}
