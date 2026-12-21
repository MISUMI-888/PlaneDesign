using System.Text.Json;
using PlaneDesign.Core.Models;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// 履歴の一覧・復元・復旧、およびトランザクションバッチ (apply_batch) を扱う MCP ツールハンドラ。
/// </summary>
public sealed class HistoryToolHandlers
{
    private readonly McpToolContext _context;
    private readonly Func<string, PlaneProject, JsonElement, (bool Handled, PlaneProject Updated, object? Details)> _batchMutationDispatcher;
    private readonly IReadOnlyList<McpToolDefinition> _definitions;

    public HistoryToolHandlers(
        McpToolContext context,
        Func<string, PlaneProject, JsonElement, (bool Handled, PlaneProject Updated, object? Details)> batchMutationDispatcher)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _batchMutationDispatcher = batchMutationDispatcher ?? throw new ArgumentNullException(nameof(batchMutationDispatcher));
        _definitions = BuildDefinitions();
    }

    public IReadOnlyList<McpToolDefinition> GetToolDefinitions() => _definitions;

    public bool TryHandle(string toolName, JsonElement args, out McpToolExecutionResult result)
    {
        switch (toolName)
        {
            case "list_history":
                result = HandleListHistory(args);
                return true;
            case "restore_history":
                result = HandleRestoreHistory(args);
                return true;
            case "recover_history":
                result = HandleRecoverHistory(args);
                return true;
            case "apply_batch":
                result = HandleApplyBatch(args);
                return true;
            default:
                result = default!;
                return false;
        }
    }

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
            return McpArgParsers.CreateToolError(ex.Message);
        }

        return _context.ExecuteBatch(
            projectPath,
            expectedRevision,
            operations,
            (opTool, working, opArgs) =>
            {
                var (handled, updated, stepResult) = _batchMutationDispatcher(opTool, working, opArgs);
                if (handled)
                {
                    return (updated, stepResult);
                }

                throw new ArgumentException($"Tool '{opTool}' is not supported inside apply_batch.");
            });
    }

    private static IReadOnlyList<McpToolDefinition> BuildDefinitions() =>
    [
        new(
            "apply_batch",
            "Atomically execute multiple mutation operations in memory and commit once, rolling back all changes if any step fails.",
            McpArgParsers.ParseSchema("""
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
            "list_history",
            "List saved gzip history snapshots for a project file.",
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
            "restore_history",
            "Restore a project file to a previous history snapshot while monotonically incrementing revision.",
            McpArgParsers.ParseSchema("""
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
            McpArgParsers.ParseSchema("""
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
