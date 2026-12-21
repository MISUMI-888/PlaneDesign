using System.Text.Json;
using PlaneDesign.Core.Models;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// プロジェクトの作成・要約・一覧・単体取得を扱う MCP ツールハンドラ。
/// </summary>
public sealed class ProjectToolHandlers
{
    private readonly McpToolContext _context;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public ProjectToolHandlers(McpToolContext context)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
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
            default:
                result = default!;
                return false;
        }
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
            parts = p.Parts.Select(McpArgParsers.SummarizePartBrief).ToArray(),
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
                propulsionLayout = p.WeightSettings.PropulsionLayout.ToString(),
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
            parts = loaded.Project.Parts.Select(McpArgParsers.SummarizePartBrief).ToArray()
        };
    });

    private McpToolExecutionResult HandleGetPart(JsonElement args) => _context.ExecuteRead(() =>
    {
        var projectPath = McpToolContext.GetRequiredString(args, "project_path");
        var partId = McpToolContext.GetRequiredGuid(args, "part_id");
        var normalizedPath = _context.EnsureAllowedPath(projectPath);
        var loaded = _context.Repository.Load(normalizedPath);

        var part = McpArgParsers.FindPartOrThrow(loaded.Project, partId);
        return new
        {
            projectPath = normalizedPath,
            projectId = loaded.Project.ProjectId,
            revision = loaded.Project.Revision,
            part
        };
    });

    private static IReadOnlyList<McpToolDefinition> BuildDefinitions() =>
    [
        new(
            "create_project",
            "Create a new .pdes.json project file inside the allowed root directory.",
            McpArgParsers.ParseSchema("""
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
            McpArgParsers.ParseSchema("""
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
            McpArgParsers.ParseSchema("""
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
            McpArgParsers.ParseSchema("""
            {
              "type": "object",
              "properties": {
                "project_path": { "type": "string" },
                "part_id": { "type": "string", "format": "uuid" }
              },
              "required": ["project_path", "part_id"]
            }
            """))
    ];
}
