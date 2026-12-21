using System.Text.Json;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;
using PlaneDesign.Mcp.Protocol;

namespace PlaneDesign.Mcp.Tools;

public delegate PlaneProject ProjectMutationFunc(PlaneProject current, JsonElement arguments, out object? stepResult);

/// <summary>
/// ステートレス MCP ツールの共通実行コンテキスト。
/// 許可ルート検証、JSON 引数抽出、楽観ロック付き単一変更・読み取り・ロールバック付きバッチ実行を担う。
/// </summary>
public sealed class McpToolContext
{
    private static readonly JsonElement EmptyObjectElement = CreateEmptyObjectElement();

    public string AllowedRoot { get; }
    public ProjectRepository Repository { get; }

    public McpToolContext(string allowedRoot, int maxHistoryGenerations = ProjectRepository.DefaultMaxHistoryGenerations)
    {
        if (string.IsNullOrWhiteSpace(allowedRoot))
        {
            throw new ArgumentException("Allowed root must not be empty.", nameof(allowedRoot));
        }

        AllowedRoot = PathNormalizer.NormalizeToHostPath(allowedRoot);
        Repository = new ProjectRepository(AllowedRoot, maxHistoryGenerations);
    }

    public string EnsureAllowedPath(string path) =>
        PathNormalizer.EnsureWithinAllowedRoot(path, AllowedRoot);

    public McpToolExecutionResult ExecuteRead(Func<object> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);

        try
        {
            var payload = reader();
            return new McpToolExecutionResult(IsError: false, Payload: payload);
        }
        catch (Exception ex) when (IsHandledToolException(ex))
        {
            return MapExceptionToResult(ex);
        }
    }

    public McpToolExecutionResult ExecuteMutation(
        string projectPath,
        long? expectedRevision,
        string toolName,
        Func<PlaneProject, (PlaneProject Updated, object? Details)> mutator)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            throw new ArgumentException("Tool name must not be empty.", nameof(toolName));
        }
        ArgumentNullException.ThrowIfNull(mutator);

        try
        {
            var normalizedPath = EnsureAllowedPath(projectPath);
            object? details = null;

            var saved = Repository.Update(
                normalizedPath,
                expectedRevision,
                $"MCP:{toolName}",
                current =>
                {
                    var (updated, mutationDetails) = mutator(current);
                    ArgumentNullException.ThrowIfNull(updated);
                    details = mutationDetails;
                    return updated;
                });

            return new McpToolExecutionResult(
                IsError: false,
                Payload: new
                {
                    projectPath = normalizedPath,
                    projectId = saved.SavedProject.ProjectId,
                    revision = saved.SavedProject.Revision,
                    contentSha256 = saved.ContentSha256,
                    warnings = saved.Warnings,
                    details
                });
        }
        catch (Exception ex) when (IsHandledToolException(ex))
        {
            return MapExceptionToResult(ex);
        }
    }

    public McpToolExecutionResult ExecuteBatch(
        string projectPath,
        long? expectedRevision,
        JsonElement operationsArray,
        Func<string, PlaneProject, JsonElement, (PlaneProject Updated, object? StepResult)> singleOpExecutor)
    {
        ArgumentNullException.ThrowIfNull(singleOpExecutor);

        try
        {
            if (operationsArray.ValueKind != JsonValueKind.Array)
            {
                throw new ArgumentException("Argument 'operations' must be a JSON array.", nameof(operationsArray));
            }

            var operationCount = operationsArray.GetArrayLength();
            if (operationCount == 0)
            {
                throw new ArgumentException("Argument 'operations' must contain at least one operation.", nameof(operationsArray));
            }

            var normalizedPath = EnsureAllowedPath(projectPath);
            var stepResults = new List<object>(operationCount);

            var saved = Repository.Update(
                normalizedPath,
                expectedRevision,
                "MCP:apply_batch",
                current =>
                {
                    stepResults.Clear();
                    var working = current;

                    for (var i = 0; i < operationCount; i++)
                    {
                        var opElement = operationsArray[i];
                        var opTool = "<unknown>";

                        try
                        {
                            if (opElement.ValueKind != JsonValueKind.Object)
                            {
                                throw new ArgumentException($"Batch operation at index {i} must be a JSON object.");
                            }

                            opTool = GetRequiredString(opElement, "tool");
                            var opArgs = GetOptionalProperty(opElement, "arguments") ?? EmptyObjectElement;
                            if (opArgs.ValueKind != JsonValueKind.Object)
                            {
                                throw new ArgumentException($"Batch operation '{opTool}' at index {i} must have an object 'arguments' field.");
                            }

                            var (nextProject, stepResult) = singleOpExecutor(opTool, working, opArgs);
                            ArgumentNullException.ThrowIfNull(nextProject);
                            working = nextProject;

                            stepResults.Add(new
                            {
                                stepIndex = i,
                                tool = opTool,
                                result = stepResult
                            });
                        }
                        catch (PathAccessDeniedException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (IsHandledToolException(ex))
                        {
                            throw new BatchStepFailedException(i, opTool, ex.Message, ex);
                        }
                    }

                    try
                    {
                        working.Validate();
                    }
                    catch (Exception ex) when (IsHandledToolException(ex))
                    {
                        throw new BatchStepFailedException(-1, "commit_validate", ex.Message, ex);
                    }

                    return working;
                });

            return new McpToolExecutionResult(
                IsError: false,
                Payload: new
                {
                    projectPath = normalizedPath,
                    projectId = saved.SavedProject.ProjectId,
                    revision = saved.SavedProject.Revision,
                    contentSha256 = saved.ContentSha256,
                    warnings = saved.Warnings,
                    details = new
                    {
                        operationCount = stepResults.Count,
                        steps = stepResults
                    }
                });
        }
        catch (BatchStepFailedException batchFailed)
        {
            return new McpToolExecutionResult(
                IsError: true,
                Payload: new
                {
                    errorCode = "BATCH_ROLLED_BACK",
                    failedStepIndex = batchFailed.FailedStepIndex,
                    failedTool = batchFailed.FailedTool,
                    message = batchFailed.Message
                });
        }
        catch (Exception ex) when (IsHandledToolException(ex))
        {
            return MapExceptionToResult(ex);
        }
    }

    public static JsonElement? GetOptionalProperty(JsonElement args, string name)
    {
        EnsureObjectOrEmpty(args);
        if (args.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (!args.TryGetProperty(name, out var prop)
            || prop.ValueKind == JsonValueKind.Null
            || prop.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        return prop;
    }

    public static JsonElement GetRequiredProperty(JsonElement args, string name) =>
        GetOptionalProperty(args, name)
        ?? throw new ArgumentException($"Missing required argument '{name}'.", name);

    public static string GetRequiredString(JsonElement args, string name)
    {
        var prop = GetRequiredProperty(args, name);
        if (prop.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"Argument '{name}' must be a string.", name);
        }

        var value = prop.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"Argument '{name}' must not be empty or whitespace.", name);
        }

        return value;
    }

    public static string? GetOptionalString(JsonElement args, string name)
    {
        var prop = GetOptionalProperty(args, name);
        if (!prop.HasValue)
        {
            return null;
        }

        if (prop.Value.ValueKind != JsonValueKind.String)
        {
            throw new ArgumentException($"Argument '{name}' must be a string.", name);
        }

        return prop.Value.GetString();
    }

    public static double GetRequiredDouble(JsonElement args, string name)
    {
        var prop = GetRequiredProperty(args, name);
        return ExtractFiniteDouble(prop, name);
    }

    public static double? GetOptionalDouble(JsonElement args, string name)
    {
        var prop = GetOptionalProperty(args, name);
        return prop.HasValue ? ExtractFiniteDouble(prop.Value, name) : null;
    }

    public static int GetRequiredInt(JsonElement args, string name)
    {
        var prop = GetRequiredProperty(args, name);
        return ExtractInt32(prop, name);
    }

    public static int? GetOptionalInt(JsonElement args, string name)
    {
        var prop = GetOptionalProperty(args, name);
        return prop.HasValue ? ExtractInt32(prop.Value, name) : null;
    }

    public static long? GetOptionalLong(JsonElement args, string name)
    {
        var prop = GetOptionalProperty(args, name);
        if (!prop.HasValue)
        {
            return null;
        }

        if (prop.Value.ValueKind != JsonValueKind.Number || !prop.Value.TryGetInt64(out var value))
        {
            throw new ArgumentException($"Argument '{name}' must be a 64-bit integer.", name);
        }

        return value;
    }

    public static bool GetRequiredBool(JsonElement args, string name)
    {
        var prop = GetRequiredProperty(args, name);
        return ExtractBool(prop, name);
    }

    public static bool? GetOptionalBool(JsonElement args, string name)
    {
        var prop = GetOptionalProperty(args, name);
        return prop.HasValue ? ExtractBool(prop.Value, name) : null;
    }

    public static Guid GetRequiredGuid(JsonElement args, string name)
    {
        var prop = GetRequiredProperty(args, name);
        return ExtractGuid(prop, name);
    }

    public static Guid? GetOptionalGuid(JsonElement args, string name)
    {
        var prop = GetOptionalProperty(args, name);
        return prop.HasValue ? ExtractGuid(prop.Value, name) : null;
    }

    private static void EnsureObjectOrEmpty(JsonElement args)
    {
        if (args.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined or JsonValueKind.Null))
        {
            throw new ArgumentException("Tool arguments must be a JSON object.");
        }
    }

    private static double ExtractFiniteDouble(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetDouble(out var value)
            || !double.IsFinite(value))
        {
            throw new ArgumentException($"Argument '{name}' must be a finite number.", name);
        }

        return value;
    }

    private static int ExtractInt32(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out var value))
        {
            throw new ArgumentException($"Argument '{name}' must be a 32-bit integer.", name);
        }

        return value;
    }

    private static bool ExtractBool(JsonElement element, string name) => element.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw new ArgumentException($"Argument '{name}' must be a boolean.", name)
    };

    private static Guid ExtractGuid(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.String
            || !Guid.TryParse(element.GetString(), out var guid)
            || guid == Guid.Empty)
        {
            throw new ArgumentException($"Argument '{name}' must be a non-empty valid GUID.", name);
        }

        return guid;
    }

    private static bool IsHandledToolException(Exception ex) => ex is
        RevisionConflictException
        or PathAccessDeniedException
        or UnsupportedSchemaVersionException
        or ProjectCorruptedException
        or KeyNotFoundException
        or ArgumentException
        or FormatException
        or InvalidOperationException
        or IOException
        or UnauthorizedAccessException
        or TimeoutException;

    private static McpToolExecutionResult MapExceptionToResult(Exception ex) => ex switch
    {
        RevisionConflictException conflict => new McpToolExecutionResult(
            IsError: true,
            Payload: new
            {
                errorCode = "REVISION_CONFLICT",
                expectedRevision = conflict.ExpectedRevision,
                currentRevision = conflict.CurrentRevision,
                lastModifiedUtc = conflict.LastModifiedUtc,
                message = conflict.Message
            }),

        PathAccessDeniedException denied => new McpToolExecutionResult(
            IsError: true,
            Payload: new
            {
                errorCode = "PATH_ACCESS_DENIED",
                requestedPath = denied.RequestedPath,
                allowedRoot = denied.AllowedRoot,
                message = denied.Message
            }),

        UnsupportedSchemaVersionException unsupported => new McpToolExecutionResult(
            IsError: true,
            Payload: new
            {
                errorCode = "UNSUPPORTED_SCHEMA_VERSION",
                foundVersion = unsupported.FoundVersion,
                maxSupportedVersion = unsupported.MaxSupportedVersion,
                message = unsupported.Message
            }),

        ProjectCorruptedException corrupted => new McpToolExecutionResult(
            IsError: true,
            Payload: new
            {
                errorCode = "PROJECT_CORRUPTED",
                filePath = corrupted.FilePath,
                message = corrupted.Message
            }),

        _ => new McpToolExecutionResult(
            IsError: true,
            Payload: new
            {
                errorCode = "TOOL_ERROR",
                message = ex.Message
            })
    };

    private static JsonElement CreateEmptyObjectElement()
    {
        using var doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }
}

internal sealed class BatchStepFailedException(
    int failedStepIndex,
    string failedTool,
    string message,
    Exception? innerException = null)
    : Exception(message, innerException)
{
    public int FailedStepIndex { get; } = failedStepIndex;
    public string FailedTool { get; } = failedTool;
}
