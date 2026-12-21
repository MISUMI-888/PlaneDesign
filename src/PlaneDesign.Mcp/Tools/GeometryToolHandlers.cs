using System.Text.Json;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// パーツの追加・削除・変形、2D セグメント編集、端点結合、閉ループ検証を扱う MCP ツールハンドラ。
/// </summary>
public sealed class GeometryToolHandlers
{
    private readonly McpToolContext _context;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public GeometryToolHandlers(McpToolContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _definitions = BuildDefinitions();
    }

    public IReadOnlyList<McpToolDefinition> GetToolDefinitions() => _definitions;

    public bool TryHandle(string toolName, JsonElement args, out McpToolExecutionResult result)
    {
        switch (toolName)
        {
            case "validate_closed_loops":
                result = HandleValidateClosedLoops(args);
                return true;

            case "add_part":
            case "delete_part":
            case "update_part_transform":
            case "add_segment":
            case "move_control_point":
            case "delete_segment":
            case "join_endpoints":
                result = McpArgParsers.ExecuteProjectMutation(_context, toolName, args, ApplyMutationOrThrow(toolName));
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
            case "add_part":
                (updated, details) = ApplyAddPart(current, args);
                return true;
            case "delete_part":
                (updated, details) = ApplyDeletePart(current, args);
                return true;
            case "update_part_transform":
                (updated, details) = ApplyUpdatePartTransform(current, args);
                return true;
            case "add_segment":
                (updated, details) = ApplyAddSegment(current, args);
                return true;
            case "move_control_point":
                (updated, details) = ApplyMoveControlPoint(current, args);
                return true;
            case "delete_segment":
                (updated, details) = ApplyDeleteSegment(current, args);
                return true;
            case "join_endpoints":
                (updated, details) = ApplyJoinEndpoints(current, args);
                return true;
            default:
                updated = current;
                details = null;
                return false;
        }
    }

    private Func<PlaneProject, JsonElement, (PlaneProject Updated, object? Details)> ApplyMutationOrThrow(string toolName) =>
        (current, args) =>
        {
            if (!TryApplyMutation(toolName, current, args, out var updated, out var details))
            {
                throw new InvalidOperationException($"Unsupported mutation tool '{toolName}'.");
            }

            return (updated, details);
        };

    private McpToolExecutionResult HandleValidateClosedLoops(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var toleranceMm = McpToolContext.GetOptionalDouble(args, "tolerance_mm") ?? ClosedLoopValidator.DefaultToleranceMm;
        var requireSingleLoop = McpToolContext.GetOptionalBool(args, "require_single_loop") ?? true;

        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);
        var customPart = McpArgParsers.FindPartOfTypeOrThrow<CustomPart>(loaded.Project, partId, "validate_closed_loops");

        var validation = ClosedLoopValidator.Validate(customPart.Segments, toleranceMm, requireSingleLoop);
        return new
        {
            projectPath = normalizedPath,
            revision = loaded.Project.Revision,
            partId = customPart.Id,
            partName = customPart.Name,
            isClosed = validation.IsClosed,
            segmentCount = validation.SegmentCount,
            toleranceMm = validation.ToleranceMm,
            loopCount = validation.LoopCount,
            openEndpoints = validation.OpenEndpoints,
            warnings = validation.Warnings
        };
    });

    private static (PlaneProject Updated, object? Details) ApplyAddPart(PlaneProject current, JsonElement args)
    {
        var kind = McpArgParsers.ParsePartKind(McpToolContext.GetRequiredString(args, "kind"));
        var name = McpToolContext.GetRequiredString(args, "name").Trim();
        var origin = McpArgParsers.ParseOptionalPoint3D(args, "origin") ?? Point3D.Zero;
        var symmetry = McpToolContext.GetOptionalBool(args, "symmetry") ?? true;
        var roleStr = McpToolContext.GetOptionalString(args, "role");
        var role = roleStr is not null ? McpArgParsers.ParsePartRole(roleStr) : McpArgParsers.DefaultRoleForKind(kind);

        var planeStr = McpToolContext.GetOptionalString(args, "plane");
        var requireClosedLoopOpt = McpToolContext.GetOptionalBool(args, "require_closed_loop");
        var isAuxiliaryOpt = McpToolContext.GetOptionalBool(args, "is_auxiliary");

        if (kind != PartKind.Custom && (planeStr is not null || requireClosedLoopOpt.HasValue || isAuxiliaryOpt.HasValue))
        {
            throw new ArgumentException("'plane', 'require_closed_loop', and 'is_auxiliary' are only applicable when kind is 'custom'.");
        }

        PlanePart newPart = kind switch
        {
            PartKind.Fuselage => new FuselagePart
            {
                Id = Guid.NewGuid(),
                Name = name,
                Kind = kind,
                Role = role,
                Symmetry = symmetry,
                Origin = origin
            },
            PartKind.MainWing or PartKind.HTail or PartKind.VTail or PartKind.VTailAngled or PartKind.Canard => new WingPart
            {
                Id = Guid.NewGuid(),
                Name = name,
                Kind = kind,
                Role = role,
                Symmetry = symmetry,
                Origin = origin
            },
            PartKind.Custom => new CustomPart
            {
                Id = Guid.NewGuid(),
                Name = name,
                Kind = kind,
                Role = role,
                Symmetry = symmetry,
                Origin = origin,
                Plane = planeStr is not null ? McpArgParsers.ParseViewPlane(planeStr) : ViewPlane.TopXY,
                RequireClosedLoop = requireClosedLoopOpt ?? false,
                IsAuxiliary = isAuxiliaryOpt ?? false
            },
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported PartKind.")
        };

        // CustomPart with RequireClosedLoop=true may be populated by subsequent add_segment calls inside apply_batch.
        // Validate base invariants immediately; full project validation (including closed loop) runs on commit.
        if (newPart is CustomPart customPart && customPart.RequireClosedLoop)
        {
            (customPart with { RequireClosedLoop = false }).Validate();
        }
        else
        {
            newPart.Validate();
        }

        var updatedParts = current.Parts.Append(newPart).ToArray();
        var updatedProject = current with { Parts = updatedParts };
        var details = new
        {
            partId = newPart.Id,
            name = newPart.Name,
            kind = McpArgParsers.FormatPartKind(newPart.Kind),
            role = newPart.Role.ToString(),
            symmetry = newPart.Symmetry,
            origin = newPart.Origin
        };
        return (updatedProject, details);
    }

    private static (PlaneProject Updated, object? Details) ApplyDeletePart(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var updatedProject = PartDimensionEditor.DeletePart(current, partId);
        var deleted = current.Parts.First(p => p.Id == partId);

        return (updatedProject, new
        {
            deletedPartId = deleted.Id,
            deletedPartName = deleted.Name,
            remainingPartCount = updatedProject.Parts.Count
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyUpdatePartTransform(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var origin = McpArgParsers.ParseOptionalPoint3D(args, "origin");
        var symmetry = McpToolContext.GetOptionalBool(args, "symmetry");
        var name = McpToolContext.GetOptionalString(args, "name");

        if (origin is null && symmetry is null && name is null)
        {
            throw new ArgumentException("At least one of 'origin', 'symmetry', or 'name' must be provided.");
        }

        if (name is not null && string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Argument 'name' must not be empty or whitespace.", "name");
        }

        var index = McpArgParsers.FindPartIndexOrThrow(current, partId);
        var existing = current.Parts[index];
        var updatedPart = existing with
        {
            Origin = origin ?? existing.Origin,
            Symmetry = symmetry ?? existing.Symmetry
        };

        if (updatedPart is CustomPart customPart && customPart.RequireClosedLoop)
        {
            (customPart with { RequireClosedLoop = false }).Validate();
        }
        else
        {
            updatedPart.Validate();
        }

        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, index, updatedPart);
        var updatedProject = current with { Parts = updatedParts };

        if (name is not null)
        {
            updatedProject = PartDimensionEditor.RenamePart(updatedProject, partId, name);
        }

        var finalPart = McpArgParsers.FindPartOrThrow(updatedProject, partId);
        return (updatedProject, new
        {
            partId = finalPart.Id,
            name = finalPart.Name,
            origin = finalPart.Origin,
            symmetry = finalPart.Symmetry
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyAddSegment(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var segmentType = McpToolContext.GetRequiredString(args, "segment_type").Trim().ToLowerInvariant();
        var (index, custom) = McpArgParsers.FindPartIndexAndTypeOrThrow<CustomPart>(current, partId, "add_segment");

        Segment2D newSegment = segmentType switch
        {
            "line" => new LineSegment2D(
                McpArgParsers.ReadPoint2D(args, "start", "start_x", "start_y"),
                McpArgParsers.ReadPoint2D(args, "end", "end_x", "end_y")),
            "arc" => new ArcSegment2D(
                McpArgParsers.ReadPoint2D(args, "center", "center_x", "center_y"),
                McpToolContext.GetRequiredDouble(args, "radius"),
                McpToolContext.GetRequiredDouble(args, "start_angle_rad"),
                McpToolContext.GetRequiredDouble(args, "sweep_angle_rad")),
            "cubic_bezier" => new CubicBezierSegment2D(
                McpArgParsers.ReadPoint2D(args, "p0", "p0_x", "p0_y"),
                McpArgParsers.ReadPoint2D(args, "p1", "p1_x", "p1_y"),
                McpArgParsers.ReadPoint2D(args, "p2", "p2_x", "p2_y"),
                McpArgParsers.ReadPoint2D(args, "p3", "p3_x", "p3_y")),
            _ => throw new ArgumentException(
                $"Unsupported segment_type '{segmentType}'. Expected 'line', 'arc', or 'cubic_bezier'.",
                "segment_type")
        };

        newSegment.Validate();

        var updatedSegments = custom.Segments.Append(newSegment).ToArray();
        var updatedPart = custom with { Segments = updatedSegments };
        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, index, updatedPart);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedPart.Id,
            segmentId = newSegment.Id,
            segmentType,
            startPoint = newSegment.StartPoint,
            endPoint = newSegment.EndPoint,
            segmentCount = updatedSegments.Length
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyMoveControlPoint(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var segmentId = McpToolContext.GetRequiredGuid(args, "segment_id");
        var pointRole = McpToolContext.GetRequiredString(args, "point_role").Trim().ToLowerInvariant();
        var x = McpToolContext.GetRequiredDouble(args, "x");
        var y = McpToolContext.GetRequiredDouble(args, "y");
        var target = new Point2D(x, y);

        var (partIdx, custom) = McpArgParsers.FindPartIndexAndTypeOrThrow<CustomPart>(current, partId, "move_control_point");
        var segIdx = McpArgParsers.FindSegmentIndexOrThrow(custom, segmentId);
        var existingSeg = custom.Segments[segIdx];

        Segment2D updatedSeg = pointRole switch
        {
            "start" => existingSeg.WithEndpoints(target, existingSeg.EndPoint),
            "end" => existingSeg.WithEndpoints(existingSeg.StartPoint, target),
            "p1" => existingSeg is CubicBezierSegment2D bez1
                ? bez1 with { P1 = target }
                : throw new ArgumentException($"Point role 'p1' is only valid for 'cubic_bezier' segments, not '{existingSeg.GetType().Name}'.", "point_role"),
            "p2" => existingSeg is CubicBezierSegment2D bez2
                ? bez2 with { P2 = target }
                : throw new ArgumentException($"Point role 'p2' is only valid for 'cubic_bezier' segments, not '{existingSeg.GetType().Name}'.", "point_role"),
            _ => throw new ArgumentException(
                $"Unsupported point_role '{pointRole}'. Expected 'start', 'end', 'p1', or 'p2'.",
                "point_role")
        };

        updatedSeg.Validate();

        var updatedSegments = custom.Segments.ToArray();
        updatedSegments[segIdx] = updatedSeg;
        var updatedPart = custom with { Segments = updatedSegments };
        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIdx, updatedPart);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedPart.Id,
            segmentId = updatedSeg.Id,
            pointRole,
            startPoint = updatedSeg.StartPoint,
            endPoint = updatedSeg.EndPoint
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyDeleteSegment(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var segmentId = McpToolContext.GetRequiredGuid(args, "segment_id");

        var (partIdx, custom) = McpArgParsers.FindPartIndexAndTypeOrThrow<CustomPart>(current, partId, "delete_segment");
        var segIdx = McpArgParsers.FindSegmentIndexOrThrow(custom, segmentId);

        var updatedSegments = custom.Segments.Where((_, i) => i != segIdx).ToArray();
        var updatedPart = custom with { Segments = updatedSegments };
        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIdx, updatedPart);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedPart.Id,
            deletedSegmentId = segmentId,
            remainingSegmentCount = updatedSegments.Length
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyJoinEndpoints(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var firstSegmentId = McpToolContext.GetRequiredGuid(args, "first_segment_id");
        var firstIsStart = McpToolContext.GetRequiredBool(args, "first_is_start");
        var secondSegmentId = McpToolContext.GetRequiredGuid(args, "second_segment_id");
        var secondIsStart = McpToolContext.GetRequiredBool(args, "second_is_start");
        var targetX = McpToolContext.GetOptionalDouble(args, "target_x");
        var targetY = McpToolContext.GetOptionalDouble(args, "target_y");

        if (targetX.HasValue != targetY.HasValue)
        {
            throw new ArgumentException("Both 'target_x' and 'target_y' must be provided together when specifying a target position.");
        }

        Point2D? targetPoint = targetX.HasValue ? new Point2D(targetX.Value, targetY!.Value) : null;

        var (partIdx, custom) = McpArgParsers.FindPartIndexAndTypeOrThrow<CustomPart>(current, partId, "join_endpoints");
        var firstIdx = McpArgParsers.FindSegmentIndexOrThrow(custom, firstSegmentId);
        var secondIdx = McpArgParsers.FindSegmentIndexOrThrow(custom, secondSegmentId);

        var firstPos = firstIsStart ? custom.Segments[firstIdx].StartPoint : custom.Segments[firstIdx].EndPoint;
        var secondPos = secondIsStart ? custom.Segments[secondIdx].StartPoint : custom.Segments[secondIdx].EndPoint;

        var joinedSegments = ClosedLoopValidator.JoinEndpoints(
            custom.Segments,
            new EndpointRef(firstIdx, firstSegmentId, firstIsStart, firstPos),
            new EndpointRef(secondIdx, secondSegmentId, secondIsStart, secondPos),
            targetPoint);

        var updatedPart = custom with { Segments = joinedSegments };
        var updatedParts = McpArgParsers.ReplacePartAt(current.Parts, partIdx, updatedPart);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedPart.Id,
            firstSegmentId,
            secondSegmentId,
            joinedPosition = targetPoint ?? firstPos.MidpointTo(secondPos)
        });
    }

    private static IReadOnlyList<McpToolDefinition> BuildDefinitions() =>
    [
        new(
            "validate_closed_loops",
            "Validate closed-loop connectivity for a custom part's 2D segments.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "part_id": { "type": "string", "format": "uuid" },
                "tolerance_mm": { "type": "number" },
                "require_single_loop": { "type": "boolean" }
              },
              "required": ["project_path", "part_id"]
            }
            """)),
        new(
            "add_part",
            "Add a fuselage, wing, tail, canard, or custom part to the project.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "kind": { "type": "string", "enum": ["fuselage", "main_wing", "h_tail", "v_tail", "v_tail_angled", "canard", "custom"] },
                "name": { "type": "string" },
                "origin": { "description": "{x, y, z} object or [x, y, z] array in mm." },
                "symmetry": { "type": "boolean" },
                "role": { "type": "string" },
                "plane": { "type": "string", "enum": ["TopXY", "SideXZ", "FrontYZ", "top_xy", "side_xz", "front_yz"] },
                "require_closed_loop": { "type": "boolean" },
                "is_auxiliary": { "type": "boolean" }
              },
              "required": ["project_path", "kind", "name"]
            }
            """)),
        new(
            "delete_part",
            "Delete a part from the project by part_id.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" }
              },
              "required": ["project_path", "part_id"]
            }
            """)),
        new(
            "update_part_transform",
            "Update a part's origin, symmetry, and/or name.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "origin": { "description": "{x, y, z} object or [x, y, z] array in mm." },
                "symmetry": { "type": "boolean" },
                "name": { "type": "string" }
              },
              "required": ["project_path", "part_id"]
            }
            """)),
        new(
            "add_segment",
            "Add a line, arc, or cubic_bezier segment to a custom part.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "segment_type": { "type": "string", "enum": ["line", "arc", "cubic_bezier"] },
                "start_x": { "type": "number" }, "start_y": { "type": "number" },
                "end_x": { "type": "number" }, "end_y": { "type": "number" },
                "center_x": { "type": "number" }, "center_y": { "type": "number" },
                "radius": { "type": "number" },
                "start_angle_rad": { "type": "number" }, "sweep_angle_rad": { "type": "number" },
                "p0_x": { "type": "number" }, "p0_y": { "type": "number" },
                "p1_x": { "type": "number" }, "p1_y": { "type": "number" },
                "p2_x": { "type": "number" }, "p2_y": { "type": "number" },
                "p3_x": { "type": "number" }, "p3_y": { "type": "number" }
              },
              "required": ["project_path", "part_id", "segment_type"]
            }
            """)),
        new(
            "move_control_point",
            "Move start, end, p1, or p2 of a 2D segment in a custom part.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "segment_id": { "type": "string", "format": "uuid" },
                "point_role": { "type": "string", "enum": ["start", "end", "p1", "p2"] },
                "x": { "type": "number" },
                "y": { "type": "number" }
              },
              "required": ["project_path", "part_id", "segment_id", "point_role", "x", "y"]
            }
            """)),
        new(
            "delete_segment",
            "Delete a 2D segment from a custom part.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "segment_id": { "type": "string", "format": "uuid" }
              },
              "required": ["project_path", "part_id", "segment_id"]
            }
            """)),
        new(
            "join_endpoints",
            "Join two segment endpoints in a custom part at their midpoint or an explicit target coordinate.",
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "part_id": { "type": "string", "format": "uuid" },
                "first_segment_id": { "type": "string", "format": "uuid" },
                "first_is_start": { "type": "boolean" },
                "second_segment_id": { "type": "string", "format": "uuid" },
                "second_is_start": { "type": "boolean" },
                "target_x": { "type": "number" },
                "target_y": { "type": "number" }
              },
              "required": ["project_path", "part_id", "first_segment_id", "first_is_start", "second_segment_id", "second_is_start"]
            }
            """))
    ];
}
