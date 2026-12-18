using System.Text.Json;
using System.Text.Json.Nodes;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Storage;

public sealed record DeserializedProjectResult(
    PlaneProject Project,
    bool Migrated,
    int OriginalSchemaVersion);

/// <summary>
/// PlaneProject (.pdes.json) の JSON シリアライズ・デシリアライズおよびスキーマバージョン検証を担う。
/// </summary>
public static class ProjectSerializer
{
    public static JsonSerializerOptions DefaultOptions { get; } = CreateDefaultOptions();

    private static JsonSerializerOptions CreateDefaultOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    public static string Serialize(PlaneProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return JsonSerializer.Serialize(project, DefaultOptions);
    }

    public static DeserializedProjectResult Deserialize(string json, string filePathForErrors)
    {
        var safeFilePath = filePathForErrors ?? string.Empty;

        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ProjectCorruptedException(safeFilePath, "Project JSON content is empty.");
        }

        var originalSchemaVersion = ParseSchemaVersion(json, safeFilePath);

        if (originalSchemaVersion > PlaneProject.CurrentSchemaVersion)
        {
            throw new UnsupportedSchemaVersionException(
                originalSchemaVersion,
                PlaneProject.CurrentSchemaVersion);
        }

        if (originalSchemaVersion < 1)
        {
            throw new ProjectCorruptedException(
                safeFilePath,
                $"Invalid schemaVersion {originalSchemaVersion}. SchemaVersion must be >= 1.");
        }

        var migrated = originalSchemaVersion < PlaneProject.CurrentSchemaVersion;
        PlaneProject? project;
        try
        {
            if (migrated)
            {
                var node = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true });
                if (node is not JsonObject rootObject)
                {
                    throw new ProjectCorruptedException(safeFilePath, "Root JSON value must be an object.");
                }

                MigrateJsonNodeIfNeeded(rootObject, originalSchemaVersion);
                project = rootObject.Deserialize<PlaneProject>(DefaultOptions);
            }
            else
            {
                project = JsonSerializer.Deserialize<PlaneProject>(json, DefaultOptions);
            }
        }
        catch (ProjectCorruptedException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new ProjectCorruptedException(
                safeFilePath,
                $"Failed to deserialize project JSON: {ex.Message}",
                ex);
        }
        catch (NotSupportedException ex)
        {
            throw new ProjectCorruptedException(
                safeFilePath,
                $"Unsupported project JSON structure: {ex.Message}",
                ex);
        }
        catch (ArgumentException ex)
        {
            throw new ProjectCorruptedException(
                safeFilePath,
                $"Failed to parse project JSON structure: {ex.Message}",
                ex);
        }

        if (project is null)
        {
            throw new ProjectCorruptedException(safeFilePath, "Deserialized project was null.");
        }

        try
        {
            project.Validate();
        }
        catch (Exception ex) when (ex is NullReferenceException or ArgumentException or InvalidOperationException)
        {
            throw new ProjectCorruptedException(
                safeFilePath,
                $"Project validation failed: {ex.Message}",
                ex);
        }

        return new DeserializedProjectResult(project, migrated, originalSchemaVersion);
    }

    private static int ParseSchemaVersion(string json, string filePathForErrors)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ProjectCorruptedException(
                    filePathForErrors,
                    "Root JSON value must be an object.");
            }

            // System.Text.Json の重複キー規約（後勝ち）に合わせるため全プロパティを走査する
            JsonProperty? lastSchemaVersionProperty = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "schemaVersion", StringComparison.OrdinalIgnoreCase))
                {
                    lastSchemaVersionProperty = property;
                }
            }

            if (lastSchemaVersionProperty is null)
            {
                throw new ProjectCorruptedException(
                    filePathForErrors,
                    "Missing required 'schemaVersion' property.");
            }

            var value = lastSchemaVersionProperty.Value.Value;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var version))
            {
                throw new ProjectCorruptedException(
                    filePathForErrors,
                    "Property 'schemaVersion' must be a 32-bit integer.");
            }

            return version;
        }
        catch (JsonException ex)
        {
            throw new ProjectCorruptedException(
                filePathForErrors,
                $"Invalid JSON syntax: {ex.Message}",
                ex);
        }
    }

    private static void MigrateJsonNodeIfNeeded(JsonObject rootObject, int fromSchemaVersion)
    {
        if (fromSchemaVersion >= PlaneProject.CurrentSchemaVersion)
        {
            return;
        }

        // CurrentSchemaVersion == 1 のため現時点では将来のデシリアライズ前マイグレーション用フックのみ用意
        rootObject["schemaVersion"] = PlaneProject.CurrentSchemaVersion;
    }
}
