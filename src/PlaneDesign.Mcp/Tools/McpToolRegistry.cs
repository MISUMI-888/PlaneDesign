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
    private readonly ProjectToolHandlers _projectHandlers;
    private readonly GeometryToolHandlers _geometryHandlers;
    private readonly SectionToolHandlers _sectionHandlers;
    private readonly AeroWeightToolHandlers _aeroWeightHandlers;
    private readonly ExportToolHandlers _exportHandlers;
    private readonly HistoryToolHandlers _historyHandlers;
    private readonly IReadOnlyList<McpToolDefinition> _allTools;

    public McpToolRegistry(
        string allowedRoot,
        int maxHistoryGenerations = ProjectRepository.DefaultMaxHistoryGenerations)
    {
        _context = new McpToolContext(allowedRoot, maxHistoryGenerations);
        _projectHandlers = new ProjectToolHandlers(_context);
        _geometryHandlers = new GeometryToolHandlers(_context);
        _sectionHandlers = new SectionToolHandlers(_context);
        _aeroWeightHandlers = new AeroWeightToolHandlers(_context);
        _exportHandlers = new ExportToolHandlers(_context);
        _historyHandlers = new HistoryToolHandlers(_context, DispatchBatchMutation);

        _allTools =
        [
            .. _projectHandlers.GetToolDefinitions(),
            .. _geometryHandlers.GetToolDefinitions(),
            .. _sectionHandlers.GetToolDefinitions(),
            .. _aeroWeightHandlers.GetToolDefinitions(),
            .. _exportHandlers.GetToolDefinitions(),
            .. _historyHandlers.GetToolDefinitions()
        ];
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

        if (_projectHandlers.TryHandle(toolName, arguments, out var projectResult))
        {
            return projectResult;
        }

        if (_geometryHandlers.TryHandle(toolName, arguments, out var geometryResult))
        {
            return geometryResult;
        }

        if (_sectionHandlers.TryHandle(toolName, arguments, out var sectionResult))
        {
            return sectionResult;
        }

        if (_aeroWeightHandlers.TryHandle(toolName, arguments, out var aeroWeightResult))
        {
            return aeroWeightResult;
        }

        if (_exportHandlers.TryHandle(toolName, arguments, out var exportResult))
        {
            return exportResult;
        }

        if (_historyHandlers.TryHandle(toolName, arguments, out var historyResult))
        {
            return historyResult;
        }

        return new McpToolExecutionResult(
            IsError: true,
            Payload: new
            {
                errorCode = "UNKNOWN_TOOL",
                message = $"Unknown tool '{toolName}'."
            });
    }

    private (bool Handled, PlaneProject Updated, object? Details) DispatchBatchMutation(
        string toolName,
        PlaneProject current,
        JsonElement args)
    {
        if (_geometryHandlers.TryApplyMutation(toolName, current, args, out var geometryUpdated, out var geometryDetails))
        {
            return (true, geometryUpdated, geometryDetails);
        }

        if (_sectionHandlers.TryApplyMutation(toolName, current, args, out var sectionUpdated, out var sectionDetails))
        {
            return (true, sectionUpdated, sectionDetails);
        }

        if (_aeroWeightHandlers.TryApplyMutation(toolName, current, args, out var aeroUpdated, out var aeroDetails))
        {
            return (true, aeroUpdated, aeroDetails);
        }

        return (false, current, null);
    }
}
