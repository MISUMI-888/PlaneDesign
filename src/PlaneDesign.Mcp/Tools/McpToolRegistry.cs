using System.Text.Json;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

/// <summary>
/// 全 MCP ツールハンドラを統合し、tools/list および tools/call（apply_batch 横断合成を含む）を振り分けるレジストリ。
/// </summary>
public sealed class McpToolRegistry : IMcpToolDispatcher
{
    private readonly McpToolContext _context;
    private readonly ProjectAndGeometryToolHandlers _projectAndGeometryHandlers;
    private readonly AeroExportHistoryToolHandlers _aeroExportHistoryHandlers;
    private readonly IReadOnlyList<McpToolDefinition> _allTools;

    public McpToolRegistry(
        string allowedRoot,
        int maxHistoryGenerations = ProjectRepository.DefaultMaxHistoryGenerations)
    {
        _context = new McpToolContext(allowedRoot, maxHistoryGenerations);
        _aeroExportHistoryHandlers = new AeroExportHistoryToolHandlers(_context);
        _projectAndGeometryHandlers = new ProjectAndGeometryToolHandlers(
            _context,
            DispatchAdditionalBatchMutation);

        _allTools = _projectAndGeometryHandlers
            .GetToolDefinitions()
            .Concat(_aeroExportHistoryHandlers.GetToolDefinitions())
            .ToArray();
    }

    public IReadOnlyList<McpToolDefinition> ListTools() => _allTools;

    public McpToolExecutionResult CallTool(string toolName, JsonElement arguments)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return new McpToolExecutionResult(
                IsError: true,
                Payload: new
                {
                    errorCode = "UNKNOWN_TOOL",
                    message = "Tool name must not be empty."
                });
        }

        if (_projectAndGeometryHandlers.TryHandle(toolName, arguments, out var projectResult))
        {
            return projectResult;
        }

        if (_aeroExportHistoryHandlers.TryHandle(toolName, arguments, out var aeroResult))
        {
            return aeroResult;
        }

        return new McpToolExecutionResult(
            IsError: true,
            Payload: new
            {
                errorCode = "UNKNOWN_TOOL",
                message = $"Unknown tool '{toolName}'."
            });
    }

    private (bool Handled, PlaneProject Updated, object? Details) DispatchAdditionalBatchMutation(
        string toolName,
        PlaneProject current,
        JsonElement args)
    {
        var handled = _aeroExportHistoryHandlers.TryApplyMutation(
            toolName,
            current,
            args,
            out var updated,
            out var details);
        return (handled, updated, details);
    }
}
