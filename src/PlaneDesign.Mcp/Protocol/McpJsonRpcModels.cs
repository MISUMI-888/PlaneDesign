using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlaneDesign.Mcp.Protocol;

/// <summary>
/// MCP サーバーが公開する単一ツールの定義。
/// </summary>
public sealed record McpToolDefinition(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("inputSchema")] JsonElement InputSchema);

/// <summary>
/// ツール実行結果のペイロードとエラーフラグ。
/// </summary>
public sealed record McpToolExecutionResult(
    bool IsError,
    object Payload);

/// <summary>
/// MCP ツールの列挙および呼び出しを抽象化するディスパッチャ。
/// </summary>
public interface IMcpToolDispatcher
{
    IReadOnlyList<McpToolDefinition> ListTools();

    McpToolExecutionResult CallTool(string toolName, JsonElement arguments);
}

/// <summary>
/// JSON-RPC 2.0 エラーオブジェクト。
/// </summary>
public sealed record JsonRpcErrorObject(
    [property: JsonPropertyName("code")] int Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("data"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Data = null);

/// <summary>
/// JSON-RPC 2.0 成功レスポンス。
/// </summary>
public sealed record JsonRpcSuccessResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] JsonElement? Id,
    [property: JsonPropertyName("result")] object? Result)
{
    public static JsonRpcSuccessResponse Create(JsonElement? id, object? result) =>
        new("2.0", id, result);
}

/// <summary>
/// JSON-RPC 2.0 エラーレスポンス。
/// </summary>
public sealed record JsonRpcErrorResponse(
    [property: JsonPropertyName("jsonrpc")] string JsonRpc,
    [property: JsonPropertyName("id")] JsonElement? Id,
    [property: JsonPropertyName("error")] JsonRpcErrorObject Error)
{
    public static JsonRpcErrorResponse Create(JsonElement? id, int code, string message, object? data = null) =>
        new("2.0", id, new JsonRpcErrorObject(code, message, data));
}

internal sealed record McpServerInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

internal sealed record McpToolsCapability();

internal sealed record McpCapabilities(
    [property: JsonPropertyName("tools")] McpToolsCapability Tools);

internal sealed record McpInitializeResult(
    [property: JsonPropertyName("protocolVersion")] string ProtocolVersion,
    [property: JsonPropertyName("capabilities")] McpCapabilities Capabilities,
    [property: JsonPropertyName("serverInfo")] McpServerInfo ServerInfo);

internal sealed record McpEmptyResult();

internal sealed record McpToolsListResult(
    [property: JsonPropertyName("tools")] IReadOnlyList<McpToolDefinition> Tools);

internal sealed record McpTextContent(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text")] string Text);

internal sealed record McpToolCallResult(
    [property: JsonPropertyName("content")] IReadOnlyList<McpTextContent> Content,
    [property: JsonPropertyName("isError")] bool IsError);

internal sealed record McpToolErrorPayload(
    [property: JsonPropertyName("errorCode")] string ErrorCode,
    [property: JsonPropertyName("message")] string Message);
