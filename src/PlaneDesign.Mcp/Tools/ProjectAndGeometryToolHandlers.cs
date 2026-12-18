using System.Text.Json;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// プロジェクト読み取り・検証、パーツ/2D 幾何編集、翼型・胴体断面・中空・フィレット、
/// およびトランザクションバッチ (apply_batch) を扱う MCP ツールハンドラ。
/// </summary>
public sealed class ProjectAndGeometryToolHandlers
{
    private readonly McpToolContext _context;
    private readonly Func<string, PlaneProject, JsonElement, (bool Handled, PlaneProject Updated, object? Details)>? _additionalMutationDispatcher;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public ProjectAndGeometryToolHandlers(
        McpToolContext context,
        Func<string, PlaneProject, JsonElement, (bool Handled, PlaneProject Updated, object? Details)>? additionalMutationDispatcher = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _additionalMutationDispatcher = additionalMutationDispatcher;
        _definitions = BuildDefinitions();
    }

    public IReadOnlyList<McpToolDefinition> GetToolDefinitions() => _definitions;

    public bool TryHandle(string toolName, JsonElement args, out McpToolExecutionResult result)
    {
        switch (toolName)
        {
            case "create_project":
                result = HandleCreateProject(args);
                return true;
            case "get_project_summary":
                result = HandleGetProjectSummary(args);
                return true;
            case "list_parts":
                result = HandleListParts(args);
                return true;
            case "get_part":
                result = HandleGetPart(args);
                return true;
            case "validate_closed_loops":
                result = HandleValidateClosedLoops(args);
                return true;
            case "preflight_aero_export":
                result = HandlePreflightAeroExport(args);
                return true;
            case "get_section_profile":
                result = HandleGetSectionProfile(args);
                return true;
            case "apply_batch":
                result = HandleApplyBatch(args);
                return true;

            case "add_part":
            case "delete_part":
            case "update_part_transform":
            case "add_segment":
            case "move_control_point":
            case "delete_segment":
            case "join_endpoints":
            case "import_airfoil":
            case "generate_naca4_airfoil":
            case "assign_airfoil":
            case "set_fuselage_stations":
            case "set_hollow_zones":
            case "set_fillet_config":
                result = ExecuteProjectMutation(toolName, args);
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

    private McpToolExecutionResult HandleApplyBatch(JsonElement args)
    {
        string projectPath;
        long? expectedRevision;
        JsonElement operations;
        try
        {
            projectPath = McpToolContext.GetRequiredString(args, "project_path");
            expectedRevision = McpToolContext.GetOptionalLong(args, "expected_revision");
            operations = McpToolContext.GetRequiredProperty(args, "operations");
        }
        catch (ArgumentException ex)
        {
            return CreateToolError(ex.Message);
        }

        return _context.ExecuteBatch(
            projectPath,
            expectedRevision,
            operations,
            (opTool, working, opArgs) =>
            {
                if (TryApplyMutation(opTool, working, opArgs, out var updated, out var stepResult))
                {
                    return (updated, stepResult);
                }

                if (_additionalMutationDispatcher is not null)
                {
                    var (handled, extraUpdated, extraResult) = _additionalMutationDispatcher(opTool, working, opArgs);
                    if (handled)
                    {
                        return (extraUpdated, extraResult);
                    }
                }

                throw new ArgumentException($"Tool '{opTool}' is not supported inside apply_batch.");
            });
    }

    private McpToolExecutionResult HandleCreateProject(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var name = McpToolContext.GetRequiredString(args, "name");
        var notes = McpToolContext.GetOptionalString(args, "notes");

        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var project = PlaneProject.CreateNew(name);
        if (notes is not null)
        {
            project = project with { Notes = notes };
        }

        var saved = _context.Repository.Create(normalizedPath, project, "MCP:create_project");
        return new
        {
            projectPath = normalizedPath,
            projectId = saved.SavedProject.ProjectId,
            revision = saved.SavedProject.Revision,
            schemaVersion = saved.SavedProject.SchemaVersion,
            name = saved.SavedProject.Name,
            notes = saved.SavedProject.Notes,
            contentSha256 = saved.ContentSha256,
            warnings = saved.Warnings
        };
    });

    private McpToolExecutionResult HandleGetProjectSummary(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);
        var p = loaded.Project;

        return new
        {
            projectPath = normalizedPath,
            projectId = p.ProjectId,
            schemaVersion = p.SchemaVersion,
            revision = p.Revision,
            name = p.Name,
            notes = p.Notes,
            updatedAtUtc = p.UpdatedAtUtc,
            migrated = loaded.Migrated,
            migrationBackupPath = loaded.MigrationBackupPath,
            contentSha256 = loaded.ContentSha256,
            partCount = p.Parts.Count,
            airfoilCount = p.Airfoils.Count,
            parts = p.Parts.Select(SummarizePartBrief).ToArray(),
            airfoils = p.Airfoils.Select(static a => new
            {
                id = a.Id,
                name = a.Name,
                originalFormat = a.OriginalFormat.ToString(),
                pointCount = a.Points.Count,
                trailingEdgeGap = a.TrailingEdgeGap,
                sourcePath = a.SourcePath
            }).ToArray(),
            aeroSettings = p.AeroSettings,
            weightSettings = new
            {
                p.WeightSettings.FoamDensityGPerCm3,
                p.WeightSettings.IsMultiEngine,
                p.WeightSettings.IsAutonomous,
                customItemCount = p.WeightSettings.CustomItems?.Count ?? 0
            }
        };
    });

    private McpToolExecutionResult HandleListParts(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);

        return new
        {
            projectPath = normalizedPath,
            projectId = loaded.Project.ProjectId,
            revision = loaded.Project.Revision,
            parts = loaded.Project.Parts.Select(SummarizePartBrief).ToArray()
        };
    });

    private McpToolExecutionResult HandleGetPart(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);

        var part = FindPartOrThrow(loaded.Project, partId);
        return new
        {
            projectPath = normalizedPath,
            projectId = loaded.Project.ProjectId,
            revision = loaded.Project.Revision,
            part
        };
    });

    private McpToolExecutionResult HandleValidateClosedLoops(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var toleranceMm = McpToolContext.GetOptionalDouble(args, "tolerance_mm") ?? ClosedLoopValidator.DefaultToleranceMm;
        var requireSingleLoop = McpToolContext.GetOptionalBool(args, "require_single_loop") ?? true;

        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);
        var customPart = FindPartOfTypeOrThrow<CustomPart>(loaded.Project, partId, "validate_closed_loops");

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

    private McpToolExecutionResult HandleGetSectionProfile(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var xMm = McpToolContext.GetRequiredDouble(args, "x_mm");
        var sampleCount = McpToolContext.GetOptionalInt(args, "sample_count") ?? CrossSectionGenerator.DefaultSampleCount;

        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);
        var fuselage = FindPartOfTypeOrThrow<FuselagePart>(loaded.Project, partId, "get_section_profile");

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

    private static (PlaneProject Updated, object? Details) ApplyAddPart(PlaneProject current, JsonElement args)
    {
        var kind = ParsePartKind(McpToolContext.GetRequiredString(args, "kind"));
        var name = McpToolContext.GetRequiredString(args, "name").Trim();
        var origin = ParseOptionalPoint3D(args, "origin") ?? Point3D.Zero;
        var symmetry = McpToolContext.GetOptionalBool(args, "symmetry") ?? true;
        var roleStr = McpToolContext.GetOptionalString(args, "role");
        var role = roleStr is not null ? ParsePartRole(roleStr) : DefaultRoleForKind(kind);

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
                Plane = planeStr is not null ? ParseViewPlane(planeStr) : ViewPlane.TopXY,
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
            kind = FormatPartKind(newPart.Kind),
            role = newPart.Role.ToString(),
            symmetry = newPart.Symmetry,
            origin = newPart.Origin
        };
        return (updatedProject, details);
    }

    private static (PlaneProject Updated, object? Details) ApplyDeletePart(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var index = FindPartIndexOrThrow(current, partId);
        var deleted = current.Parts[index];

        var updatedParts = current.Parts.Where((_, i) => i != index).ToArray();
        var updatedProject = current with { Parts = updatedParts };

        return (updatedProject, new
        {
            deletedPartId = deleted.Id,
            deletedPartName = deleted.Name,
            remainingPartCount = updatedParts.Length
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyUpdatePartTransform(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var origin = ParseOptionalPoint3D(args, "origin");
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

        var index = FindPartIndexOrThrow(current, partId);
        var existing = current.Parts[index];
        var updatedPart = existing with
        {
            Origin = origin ?? existing.Origin,
            Symmetry = symmetry ?? existing.Symmetry,
            Name = name is not null ? name.Trim() : existing.Name
        };

        if (updatedPart is CustomPart customPart && customPart.RequireClosedLoop)
        {
            (customPart with { RequireClosedLoop = false }).Validate();
        }
        else
        {
            updatedPart.Validate();
        }

        var updatedParts = ReplacePartAt(current.Parts, index, updatedPart);
        return (current with { Parts = updatedParts }, new
        {
            partId = updatedPart.Id,
            name = updatedPart.Name,
            origin = updatedPart.Origin,
            symmetry = updatedPart.Symmetry
        });
    }

    private static (PlaneProject Updated, object? Details) ApplyAddSegment(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var segmentType = McpToolContext.GetRequiredString(args, "segment_type").Trim().ToLowerInvariant();
        var (index, custom) = FindPartIndexAndTypeOrThrow<CustomPart>(current, partId, "add_segment");

        Segment2D newSegment = segmentType switch
        {
            "line" => new LineSegment2D(
                ReadPoint2D(args, "start", "start_x", "start_y"),
                ReadPoint2D(args, "end", "end_x", "end_y")),
            "arc" => new ArcSegment2D(
                ReadPoint2D(args, "center", "center_x", "center_y"),
                McpToolContext.GetRequiredDouble(args, "radius"),
                McpToolContext.GetRequiredDouble(args, "start_angle_rad"),
                McpToolContext.GetRequiredDouble(args, "sweep_angle_rad")),
            "cubic_bezier" => new CubicBezierSegment2D(
                ReadPoint2D(args, "p0", "p0_x", "p0_y"),
                ReadPoint2D(args, "p1", "p1_x", "p1_y"),
                ReadPoint2D(args, "p2", "p2_x", "p2_y"),
                ReadPoint2D(args, "p3", "p3_x", "p3_y")),
            _ => throw new ArgumentException(
                $"Unsupported segment_type '{segmentType}'. Expected 'line', 'arc', or 'cubic_bezier'.",
                "segment_type")
        };

        newSegment.Validate();

        var updatedSegments = custom.Segments.Append(newSegment).ToArray();
        var updatedPart = custom with { Segments = updatedSegments };
        var updatedParts = ReplacePartAt(current.Parts, index, updatedPart);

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

        var (partIdx, custom) = FindPartIndexAndTypeOrThrow<CustomPart>(current, partId, "move_control_point");
        var segIdx = FindSegmentIndexOrThrow(custom, segmentId);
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
        var updatedParts = ReplacePartAt(current.Parts, partIdx, updatedPart);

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

        var (partIdx, custom) = FindPartIndexAndTypeOrThrow<CustomPart>(current, partId, "delete_segment");
        var segIdx = FindSegmentIndexOrThrow(custom, segmentId);

        var updatedSegments = custom.Segments.Where((_, i) => i != segIdx).ToArray();
        var updatedPart = custom with { Segments = updatedSegments };
        var updatedParts = ReplacePartAt(current.Parts, partIdx, updatedPart);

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

        var (partIdx, custom) = FindPartIndexAndTypeOrThrow<CustomPart>(current, partId, "join_endpoints");
        var firstIdx = FindSegmentIndexOrThrow(custom, firstSegmentId);
        var secondIdx = FindSegmentIndexOrThrow(custom, secondSegmentId);

        var firstPos = firstIsStart ? custom.Segments[firstIdx].StartPoint : custom.Segments[firstIdx].EndPoint;
        var secondPos = secondIsStart ? custom.Segments[secondIdx].StartPoint : custom.Segments[secondIdx].EndPoint;

        var joinedSegments = ClosedLoopValidator.JoinEndpoints(
            custom.Segments,
            new EndpointRef(firstIdx, firstSegmentId, firstIsStart, firstPos),
            new EndpointRef(secondIdx, secondSegmentId, secondIsStart, secondPos),
            targetPoint);

        var updatedPart = custom with { Segments = joinedSegments };
        var updatedParts = ReplacePartAt(current.Parts, partIdx, updatedPart);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedPart.Id,
            firstSegmentId,
            secondSegmentId,
            joinedPosition = targetPoint ?? firstPos.MidpointTo(secondPos)
        });
    }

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
                format = NormalizeAirfoilFormat(formatOpt);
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

            format = NormalizeAirfoilFormat(formatOpt);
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

        var (partIdx, wing) = FindPartIndexAndTypeOrThrow<WingPart>(current, partId, "assign_airfoil");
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
        var updatedParts = ReplacePartAt(current.Parts, partIdx, updatedWing);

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

        var (partIdx, fuselage) = FindPartIndexAndTypeOrThrow<FuselagePart>(current, partId, "set_fuselage_stations");
        var stations = new List<FuselageStation>(stationsProp.GetArrayLength());

        foreach (var item in stationsProp.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Each station entry must be a JSON object.", "stations");
            }

            var xMm = McpToolContext.GetRequiredDouble(item, "x_mm");
            var preset = ParseSectionPresetKind(McpToolContext.GetRequiredString(item, "preset"));
            var widthMm = McpToolContext.GetRequiredDouble(item, "width_mm");
            var topHeightMm = McpToolContext.GetRequiredDouble(item, "top_height_mm");
            var bottomHeightMm = McpToolContext.GetRequiredDouble(item, "bottom_height_mm");
            var cornerRadiusMm = McpToolContext.GetOptionalDouble(item, "corner_radius_mm") ?? 0.0;
            var topWidthRatio = McpToolContext.GetOptionalDouble(item, "top_width_ratio") ?? 1.0;
            var interpStr = McpToolContext.GetOptionalString(item, "interpolation");
            var interpolation = interpStr is not null
                ? ParseStationInterpolationMode(interpStr)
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
                    pts.Add(ParsePoint2DElement(ptElem, "custom_contour"));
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
        var updatedParts = ReplacePartAt(current.Parts, partIdx, updatedFuselage);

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

        var (partIdx, fuselage) = FindPartIndexAndTypeOrThrow<FuselagePart>(current, partId, "set_hollow_zones");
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
        var updatedParts = ReplacePartAt(current.Parts, partIdx, updatedFuselage);

        return (current with { Parts = updatedParts }, new
        {
            partId = updatedFuselage.Id,
            hollowZoneCount = zones.Count
        });
    }

    private static (PlaneProject Updated, object? Details) ApplySetFilletConfig(PlaneProject current, JsonElement args)
    {
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var partIdx = FindPartIndexOrThrow(current, partId);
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
            var updatedParts = ReplacePartAt(current.Parts, partIdx, updatedFuselage);
            return (current with { Parts = updatedParts }, new
            {
                partId = updatedFuselage.Id,
                partKind = FormatPartKind(updatedFuselage.Kind),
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
            var updatedParts = ReplacePartAt(current.Parts, partIdx, updatedWing);
            return (current with { Parts = updatedParts }, new
            {
                partId = updatedWing.Id,
                partKind = FormatPartKind(updatedWing.Kind),
                wingFillet = updatedConfig
            });
        }

        throw new ArgumentException($"Part '{part.Name}' ({FormatPartKind(part.Kind)}) does not support fillet configuration.", "part_id");
    }

    private static PlanePart FindPartOrThrow(PlaneProject project, Guid partId)
    {
        var index = FindPartIndexOrThrow(project, partId);
        return project.Parts[index];
    }

    private static int FindPartIndexOrThrow(PlaneProject project, Guid partId)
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

    private static TPart FindPartOfTypeOrThrow<TPart>(PlaneProject project, Guid partId, string toolName)
        where TPart : PlanePart
    {
        var (_, typed) = FindPartIndexAndTypeOrThrow<TPart>(project, partId, toolName);
        return typed;
    }

    private static (int Index, TPart Part) FindPartIndexAndTypeOrThrow<TPart>(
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

    private static int FindSegmentIndexOrThrow(CustomPart custom, Guid segmentId)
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

    private static PlanePart[] ReplacePartAt(IReadOnlyList<PlanePart> parts, int index, PlanePart replacement)
    {
        var result = parts.ToArray();
        result[index] = replacement;
        return result;
    }

    private static object SummarizePartBrief(PlanePart part) => part switch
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

    private static Point3D? ParseOptionalPoint3D(JsonElement args, string name)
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

    private static Point2D ReadPoint2D(JsonElement args, string nestedName, string xName, string yName)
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

    private static Point2D ParsePoint2DElement(JsonElement elem, string name)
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

    private static double ExtractFiniteArrayNumber(JsonElement elem, string name)
    {
        if (elem.ValueKind != JsonValueKind.Number || !elem.TryGetDouble(out var val) || !double.IsFinite(val))
        {
            throw new ArgumentException($"Coordinate '{name}' must be a finite number.", name);
        }

        return val;
    }

    private static string NormalizeAirfoilFormat(string format) => format.Trim().ToLowerInvariant() switch
    {
        "dat" => "dat",
        "csv" => "csv",
        _ => throw new ArgumentException($"Unsupported airfoil format '{format}'. Expected 'dat' or 'csv'.", "format")
    };

    private static PartKind ParsePartKind(string value) => value.Trim().ToLowerInvariant() switch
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

    private static string FormatPartKind(PartKind kind) => kind switch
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

    private static PartRole DefaultRoleForKind(PartKind kind) => kind switch
    {
        PartKind.Fuselage => PartRole.Fuselage,
        PartKind.MainWing => PartRole.MainWing,
        PartKind.HTail => PartRole.HorizontalTail,
        PartKind.VTail => PartRole.VerticalTail,
        PartKind.VTailAngled => PartRole.VTail,
        PartKind.Canard => PartRole.Canard,
        _ => PartRole.None
    };

    private static PartRole ParsePartRole(string value) => value.Trim().ToLowerInvariant() switch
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

    private static ViewPlane ParseViewPlane(string value) => value.Trim().ToLowerInvariant() switch
    {
        "top_xy" or "topxy" => ViewPlane.TopXY,
        "side_xz" or "sidexz" => ViewPlane.SideXZ,
        "front_yz" or "frontyz" => ViewPlane.FrontYZ,
        _ => throw new ArgumentException($"Unsupported view plane '{value}'. Expected 'TopXY', 'SideXZ', or 'FrontYZ'.", "plane")
    };

    private static SectionPresetKind ParseSectionPresetKind(string value) => value.Trim().ToLowerInvariant() switch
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

    private static StationInterpolationMode ParseStationInterpolationMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "linear" => StationInterpolationMode.Linear,
        "hermite" => StationInterpolationMode.Hermite,
        _ => throw new ArgumentException($"Unsupported interpolation mode '{value}'. Expected 'linear' or 'hermite'.", "interpolation")
    };

    private static McpToolExecutionResult CreateToolError(string message) =>
        new(IsError: true, Payload: new { errorCode = "TOOL_ERROR", message });

    private static JsonElement ParseSchema(string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return doc.RootElement.Clone();
    }

    private static IReadOnlyList<McpToolDefinition> BuildDefinitions() =>
    [
        new(
            "create_project",
            "Create a new .pdes.json project file inside the allowed root directory.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string", "description": "Target .pdes.json path (Windows or WSL)." },
                "name": { "type": "string", "description": "Project name." },
                "notes": { "type": "string", "description": "Optional project notes." }
              },
              "required": ["project_path", "name"]
            }
            """)),
        new(
            "get_project_summary",
            "Read project metadata, parts summary, airfoils summary, and environment/weight settings.",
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
            "list_parts",
            "List all parts in the project with their IDs, kinds, roles, origins, and counts.",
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
            "get_part",
            "Get full details of a specific part by part_id.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "part_id": { "type": "string", "format": "uuid" }
              },
              "required": ["project_path", "part_id"]
            }
            """)),
        new(
            "validate_closed_loops",
            "Validate closed-loop connectivity for a custom part's 2D segments.",
            ParseSchema("""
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
            "preflight_aero_export",
            "Run low-Reynolds aerodynamic export preflight checks (ASCII paths/names, airfoil winding, Re rounding, tail overlap).",
            ParseSchema("""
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
            "add_part",
            "Add a fuselage, wing, tail, canard, or custom part to the project.",
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            """)),
        new(
            "apply_batch",
            "Atomically execute multiple mutation operations in memory and commit once, rolling back all changes if any step fails.",
            ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "expected_revision": { "type": "integer" },
                "operations": {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "properties": {
                      "tool": { "type": "string" },
                      "arguments": { "type": "object" }
                    },
                    "required": ["tool"]
                  }
                }
              },
              "required": ["project_path", "operations"]
            }
            """)),
        new(
            "import_airfoil",
            "Import a .dat or .csv airfoil from source_path (inside allowed root) or inline content and embed it in the project.",
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
            ParseSchema("""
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
