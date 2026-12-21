using System.Text;
using System.Text.Json;

namespace PlaneDesign.Mcp.Protocol;

/// <summary>
/// MCP (Model Context Protocol) JSON-RPC 2.0 stdio サーバー。
/// </summary>
public sealed class McpStdioServer
{
    public const int MaxLineBytes = 16 * 1024 * 1024;
    private const int ReadBufferChars = 8192;
    private const string DefaultProtocolVersion = "2024-11-05";
    private static readonly HashSet<string> SupportedProtocolVersions = new(StringComparer.Ordinal)
    {
        "2024-11-05",
        "2025-03-26"
    };

    private const int ParseErrorCode = -32700;
    private const int InvalidRequestCode = -32600;
    private const int MethodNotFoundCode = -32601;
    private const int InvalidParamsCode = -32602;
    private const int InternalErrorCode = -32603;

    private static readonly JsonSerializerOptions WireJsonOptions = CreateWireJsonOptions();
    private static readonly JsonElement EmptyObjectElement = CreateEmptyObjectElement();

    private readonly IMcpToolDispatcher _dispatcher;
    private readonly string _serverName;
    private readonly string _serverVersion;
    private readonly int _maxLineBytes;

    public McpStdioServer(
        IMcpToolDispatcher dispatcher,
        string serverName = "PlaneDesign.Mcp",
        string serverVersion = "0.1.0",
        int maxLineBytes = MaxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverVersion);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxLineBytes);

        _dispatcher = dispatcher;
        _serverName = serverName;
        _serverVersion = serverVersion;
        _maxLineBytes = maxLineBytes;
    }

    /// <summary>
    /// 単一行の JSON-RPC 2.0 リクエスト／通知を処理し、レスポンス JSON 行（通知等で不要な場合は null）を返す。
    /// </summary>
    public string? HandleJsonLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);

        if (line.Length > _maxLineBytes || Encoding.UTF8.GetByteCount(line) > _maxLineBytes)
        {
            return CreateLineTooLargeError();
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            return SerializeError(null, ParseErrorCode, "Parse error", ex.Message);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return SerializeError(null, InvalidRequestCode, "Invalid Request", "Root JSON value must be an object.");
            }

            if (!TryExtractRequestId(root, out var hasId, out var id, out var idError))
            {
                return SerializeError(null, InvalidRequestCode, "Invalid Request", idError);
            }

            if (!root.TryGetProperty("jsonrpc", out var jsonRpcElement)
                || jsonRpcElement.ValueKind != JsonValueKind.String
                || !string.Equals(jsonRpcElement.GetString(), "2.0", StringComparison.Ordinal))
            {
                return SerializeError(id, InvalidRequestCode, "Invalid Request", "Field 'jsonrpc' must be '2.0'.");
            }

            if (!root.TryGetProperty("method", out var methodElement)
                || methodElement.ValueKind != JsonValueKind.String)
            {
                return SerializeError(id, InvalidRequestCode, "Invalid Request", "Field 'method' must be a non-empty string.");
            }

            var method = methodElement.GetString();
            if (string.IsNullOrWhiteSpace(method))
            {
                return SerializeError(id, InvalidRequestCode, "Invalid Request", "Field 'method' must be a non-empty string.");
            }

            var hasParams = root.TryGetProperty("params", out var paramsElement);
            return DispatchMethod(method, hasId, id, hasParams, paramsElement);
        }
    }

    /// <summary>
    /// 入力ストリームから行単位で JSON-RPC メッセージを読み取り、EOF またはキャンセルまで処理する。
    /// 1 行が上限サイズを超える場合はバッファ蓄積を打ち切り、改行まで読み飛ばした上で JSON-RPC エラーを返す。
    /// </summary>
    public async Task RunAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var readBuffer = new char[ReadBufferChars];
        var lineBuilder = new StringBuilder();
        var currentUtf8Bytes = 0L;
        var skippingOversized = false;
        var pendingCr = false;
        var pendingHighSurrogate = false;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var readCount = await input.ReadAsync(readBuffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (readCount == 0)
                {
                    if (skippingOversized)
                    {
                        await WriteResponseAsync(output, CreateLineTooLargeError(), cancellationToken).ConfigureAwait(false);
                    }
                    else if (lineBuilder.Length > 0)
                    {
                        var tailLine = lineBuilder.ToString();
                        if (!string.IsNullOrWhiteSpace(tailLine))
                        {
                            var response = HandleJsonLine(tailLine);
                            if (response is not null)
                            {
                                await WriteResponseAsync(output, response, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }

                    break;
                }

                for (var i = 0; i < readCount; i++)
                {
                    var ch = readBuffer[i];

                    if (pendingCr)
                    {
                        pendingCr = false;
                        if (ch == '\n')
                        {
                            continue;
                        }
                    }

                    if (ch == '\r' || ch == '\n')
                    {
                        pendingCr = ch == '\r';
                        pendingHighSurrogate = false;

                        if (skippingOversized)
                        {
                            skippingOversized = false;
                            currentUtf8Bytes = 0;
                            await WriteResponseAsync(output, CreateLineTooLargeError(), cancellationToken).ConfigureAwait(false);
                        }
                        else if (lineBuilder.Length > 0)
                        {
                            var line = lineBuilder.ToString();
                            lineBuilder.Clear();
                            currentUtf8Bytes = 0;

                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                var response = HandleJsonLine(line);
                                if (response is not null)
                                {
                                    await WriteResponseAsync(output, response, cancellationToken).ConfigureAwait(false);
                                }
                            }
                        }
                        else
                        {
                            currentUtf8Bytes = 0;
                        }

                        continue;
                    }

                    if (skippingOversized)
                    {
                        continue;
                    }

                    currentUtf8Bytes += EstimateUtf8Bytes(ch, ref pendingHighSurrogate);
                    if (currentUtf8Bytes > _maxLineBytes)
                    {
                        // 巨大行のバッファを即座に破棄して OOM を防ぎ、改行または EOF まで読み飛ばす
                        lineBuilder = new StringBuilder();
                        currentUtf8Bytes = 0;
                        pendingHighSurrogate = false;
                        skippingOversized = true;
                        continue;
                    }

                    lineBuilder.Append(ch);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Graceful shutdown requested via cancellationToken.
        }
    }

    private string CreateLineTooLargeError() =>
        SerializeError(
            null,
            InvalidRequestCode,
            "Invalid Request",
            $"Request line exceeds maximum allowed size of {_maxLineBytes} bytes.");

    private static async Task WriteResponseAsync(
        TextWriter output,
        string response,
        CancellationToken cancellationToken)
    {
        await output.WriteLineAsync(response.AsMemory(), cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int EstimateUtf8Bytes(char ch, ref bool pendingHighSurrogate)
    {
        if (pendingHighSurrogate)
        {
            pendingHighSurrogate = false;
            if (char.IsLowSurrogate(ch))
            {
                // 先行するハイサロゲート分の 3 バイトを差し引いて 4 バイトに補正 (+1)
                return 1;
            }
        }

        if (ch <= 0x7F)
        {
            return 1;
        }

        if (ch <= 0x7FF)
        {
            return 2;
        }

        if (char.IsHighSurrogate(ch))
        {
            pendingHighSurrogate = true;
        }

        return 3;
    }

    private string? DispatchMethod(
        string method,
        bool hasId,
        JsonElement? id,
        bool hasParams,
        JsonElement paramsElement)
    {
        switch (method)
        {
            case "notifications/initialized":
                return hasId
                    ? SerializeError(id, InvalidRequestCode, "Invalid Request", "Method 'notifications/initialized' is a notification and must not include 'id'.")
                    : null;

            case "initialize":
                if (!hasId)
                {
                    return null;
                }

                if (HasInvalidOptionalObjectParams(hasParams, paramsElement))
                {
                    return SerializeError(id, InvalidParamsCode, "Invalid params", "Field 'params' must be a JSON object or null.");
                }

                var negotiatedProtocolVersion = ResolveProtocolVersion(hasParams, paramsElement);
                var initResult = new McpInitializeResult(
                    negotiatedProtocolVersion,
                    new McpCapabilities(new McpToolsCapability()),
                    new McpServerInfo(_serverName, _serverVersion));
                return SerializeSuccess(id, initResult);

            case "ping":
                if (!hasId)
                {
                    return null;
                }

                if (HasInvalidOptionalObjectParams(hasParams, paramsElement))
                {
                    return SerializeError(id, InvalidParamsCode, "Invalid params", "Field 'params' must be a JSON object or null.");
                }

                return SerializeSuccess(id, new McpEmptyResult());

            case "tools/list":
                if (!hasId)
                {
                    return null;
                }

                if (HasInvalidOptionalObjectParams(hasParams, paramsElement))
                {
                    return SerializeError(id, InvalidParamsCode, "Invalid params", "Field 'params' must be a JSON object or null.");
                }

                try
                {
                    var tools = _dispatcher.ListTools();
                    return SerializeSuccess(id, new McpToolsListResult(tools));
                }
                catch (Exception ex)
                {
                    return SerializeError(id, InternalErrorCode, "Internal error", ex.Message);
                }

            case "tools/call":
                return HandleToolsCall(hasId, id, hasParams, paramsElement);

            default:
                return hasId
                    ? SerializeError(id, MethodNotFoundCode, "Method not found", $"Unknown method '{method}'.")
                    : null;
        }
    }

    private static bool HasInvalidOptionalObjectParams(bool hasParams, JsonElement paramsElement) =>
        hasParams && paramsElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null);

    private static string ResolveProtocolVersion(bool hasParams, JsonElement paramsElement)
    {
        if (!hasParams || paramsElement.ValueKind != JsonValueKind.Object)
        {
            return DefaultProtocolVersion;
        }

        if (paramsElement.TryGetProperty("protocolVersion", out var versionElement)
            && versionElement.ValueKind == JsonValueKind.String)
        {
            var requested = versionElement.GetString();
            if (requested is not null && SupportedProtocolVersions.Contains(requested))
            {
                return requested;
            }
        }

        return DefaultProtocolVersion;
    }

    private string? HandleToolsCall(
        bool hasId,
        JsonElement? id,
        bool hasParams,
        JsonElement paramsElement)
    {
        if (!hasParams || paramsElement.ValueKind != JsonValueKind.Object)
        {
            return hasId
                ? SerializeError(id, InvalidParamsCode, "Invalid params", "Field 'params' must be a JSON object.")
                : null;
        }

        if (!paramsElement.TryGetProperty("name", out var nameElement)
            || nameElement.ValueKind != JsonValueKind.String)
        {
            return hasId
                ? SerializeError(id, InvalidParamsCode, "Invalid params", "Field 'params.name' must be a non-empty string.")
                : null;
        }

        var toolName = nameElement.GetString();
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return hasId
                ? SerializeError(id, InvalidParamsCode, "Invalid params", "Field 'params.name' must be a non-empty string.")
                : null;
        }

        JsonElement arguments;
        if (!paramsElement.TryGetProperty("arguments", out var rawArguments)
            || rawArguments.ValueKind == JsonValueKind.Null
            || rawArguments.ValueKind == JsonValueKind.Undefined)
        {
            arguments = EmptyObjectElement;
        }
        else if (rawArguments.ValueKind == JsonValueKind.Object)
        {
            arguments = rawArguments.Clone();
        }
        else
        {
            return hasId
                ? SerializeError(id, InvalidParamsCode, "Invalid params", "Field 'params.arguments' must be a JSON object.")
                : null;
        }

        McpToolExecutionResult executionResult;
        try
        {
            executionResult = _dispatcher.CallTool(toolName, arguments);
        }
        catch (Exception ex)
        {
            executionResult = new McpToolExecutionResult(
                IsError: true,
                Payload: new McpToolErrorPayload(ex.GetType().Name, ex.Message));
        }

        if (!hasId)
        {
            return null;
        }

        var callResult = WrapToolResult(executionResult);
        return SerializeSuccess(id, callResult);
    }

    private static McpToolCallResult WrapToolResult(McpToolExecutionResult executionResult)
    {
        string serializedPayload;
        var isError = executionResult.IsError;

        try
        {
            serializedPayload = JsonSerializer.Serialize(
                executionResult.Payload ?? new McpEmptyResult(),
                WireJsonOptions);
        }
        catch (Exception ex)
        {
            isError = true;
            serializedPayload = JsonSerializer.Serialize(
                new McpToolErrorPayload(ex.GetType().Name, ex.Message),
                WireJsonOptions);
        }

        return new McpToolCallResult(
            [new McpTextContent("text", serializedPayload)],
            isError);
    }

    private static bool TryExtractRequestId(
        JsonElement root,
        out bool hasId,
        out JsonElement? id,
        out string? errorDetail)
    {
        if (!root.TryGetProperty("id", out var rawId))
        {
            hasId = false;
            id = null;
            errorDetail = null;
            return true;
        }

        if (rawId.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.Null)
        {
            hasId = true;
            id = rawId.Clone();
            errorDetail = null;
            return true;
        }

        hasId = false;
        id = null;
        errorDetail = "Field 'id' must be a string, number, or null.";
        return false;
    }

    private static string SerializeSuccess(JsonElement? id, object result)
    {
        var response = JsonRpcSuccessResponse.Create(id, result);
        return JsonSerializer.Serialize(response, WireJsonOptions);
    }

    private static string SerializeError(JsonElement? id, int code, string message, object? data = null)
    {
        var response = JsonRpcErrorResponse.Create(id, code, message, data);
        return JsonSerializer.Serialize(response, WireJsonOptions);
    }

    private static JsonSerializerOptions CreateWireJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private static JsonElement CreateEmptyObjectElement()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }
}
