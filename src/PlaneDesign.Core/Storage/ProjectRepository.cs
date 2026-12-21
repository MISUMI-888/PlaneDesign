using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Storage;

public sealed record HistoryEntryMetadata(
    string EntryId,
    Guid ProjectId,
    long Revision,
    DateTimeOffset TimestampUtc,
    string OperationSource,
    string FileName);

public sealed record HistoryListResult(
    IReadOnlyList<HistoryEntryMetadata> Entries,
    IReadOnlyList<string> Warnings);

public sealed record SaveResult(
    PlaneProject SavedProject,
    string? HistoryEntryId,
    string ContentSha256,
    IReadOnlyList<string> Warnings);

public sealed record LoadResult(
    PlaneProject Project,
    bool Migrated,
    string? MigrationBackupPath,
    string ContentSha256);

/// <summary>
/// プロジェクトファイル (.pdes.json) の排他制御付き永続化、アトミック置換、楽観ロック、
/// および gzip 圧縮履歴スナップショットの管理を担う。
/// </summary>
public sealed partial class ProjectRepository
{
    public const int DefaultMaxHistoryGenerations = 200;

    private const string HistoryDirectoryName = ".planedesign_history";
    private const string HistoryFileExtension = ".json.gz";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string? _allowedRoot;
    private readonly int _maxHistoryGenerations;

    [GeneratedRegex(@"rev(\d+)_", RegexOptions.Compiled)]
    private static partial Regex HistoryFileRevisionRegex();

    private sealed record HistorySnapshotEnvelope(
        string EntryId,
        Guid ProjectId,
        long Revision,
        DateTimeOffset TimestampUtc,
        string OperationSource,
        PlaneProject Project);

    private sealed record TrimCandidate(
        string FilePath,
        string FileName,
        long Revision,
        DateTimeOffset TimestampUtc,
        bool IsValid);

    public ProjectRepository(
        string? allowedRoot = null,
        int maxHistoryGenerations = DefaultMaxHistoryGenerations)
    {
        if (allowedRoot is not null && string.IsNullOrWhiteSpace(allowedRoot))
        {
            throw new ArgumentException("Allowed root must not be whitespace when specified.", nameof(allowedRoot));
        }

        if (maxHistoryGenerations < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxHistoryGenerations),
                maxHistoryGenerations,
                "maxHistoryGenerations must be >= 1.");
        }

        _allowedRoot = allowedRoot is null ? null : PathNormalizer.NormalizeToHostPath(allowedRoot);
        _maxHistoryGenerations = maxHistoryGenerations;
    }

    public SaveResult Create(
        string path,
        PlaneProject initialProject,
        string operationSource = "GUI:Create")
    {
        ArgumentNullException.ThrowIfNull(initialProject);

        var normalizedPath = ResolvePath(path);
        var effectiveSource = NormalizeOperationSource(operationSource);

        using var projectLock = ProjectLock.Acquire(normalizedPath);

        if (File.Exists(normalizedPath))
        {
            throw new IOException($"Project file already exists: '{normalizedPath}'.");
        }

        var normalizedProject = initialProject with
        {
            SchemaVersion = PlaneProject.CurrentSchemaVersion,
            Revision = 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        normalizedProject.Validate();

        var utf8Bytes = SerializeToUtf8Bytes(normalizedProject);
        var contentSha256 = ComputeSha256Hex(utf8Bytes);

        _ = GetHistoryDirectory(normalizedPath, normalizedProject.ProjectId);

        EnsureParentDirectoryExists(normalizedPath);
        AtomicFileWriter.WriteNewFileAtomically(normalizedPath, utf8Bytes);

        var warnings = new List<string>();
        var entryId = RecordHistoryAndTrim(normalizedPath, normalizedProject, effectiveSource, warnings);

        return new SaveResult(normalizedProject, entryId, contentSha256, warnings);
    }

    public LoadResult Load(string path)
    {
        var normalizedPath = ResolvePath(path);
        using var projectLock = ProjectLock.Acquire(normalizedPath);

        if (!File.Exists(normalizedPath))
        {
            throw new FileNotFoundException($"Project file not found: '{normalizedPath}'.", normalizedPath);
        }

        var bytes = File.ReadAllBytes(normalizedPath);
        var json = DecodeUtf8(bytes, normalizedPath);
        var deserialized = ProjectSerializer.Deserialize(json, normalizedPath);

        string? migrationBackupPath = null;
        var currentBytes = bytes;

        if (deserialized.Migrated)
        {
            migrationBackupPath = CreateMigrationBackup(normalizedPath, deserialized.OriginalSchemaVersion);
            currentBytes = SerializeToUtf8Bytes(deserialized.Project);
            AtomicFileWriter.ReplaceExistingFileAtomically(normalizedPath, currentBytes);
        }

        var contentSha256 = ComputeSha256Hex(currentBytes);
        return new LoadResult(deserialized.Project, deserialized.Migrated, migrationBackupPath, contentSha256);
    }

    public SaveResult Save(
        string path,
        PlaneProject updatedProject,
        long expectedRevision,
        string operationSource = "GUI:Save",
        bool allowRecreateIfDeleted = false)
    {
        ArgumentNullException.ThrowIfNull(updatedProject);

        var normalizedPath = ResolvePath(path);
        var effectiveSource = NormalizeOperationSource(operationSource);

        using var projectLock = ProjectLock.Acquire(normalizedPath);

        var fileExists = File.Exists(normalizedPath);
        if (!fileExists && !allowRecreateIfDeleted)
        {
            // allowRecreateIfDeleted が false のときの既存動作 (FileNotFoundException) を維持
            throw new FileNotFoundException($"Project file not found: '{normalizedPath}'.", normalizedPath);
        }

        PlaneProject projectToSave;
        if (fileExists)
        {
            var current = ReadAndDeserializeUnderLock(normalizedPath);
            if (current.Project.Revision != expectedRevision)
            {
                throw new RevisionConflictException(
                    expectedRevision,
                    current.Project.Revision,
                    GetLastModifiedUtc(normalizedPath));
            }

            projectToSave = updatedProject with
            {
                SchemaVersion = PlaneProject.CurrentSchemaVersion,
                ProjectId = current.Project.ProjectId,
                Revision = current.Project.Revision + 1,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
        }
        else
        {
            projectToSave = updatedProject with
            {
                SchemaVersion = PlaneProject.CurrentSchemaVersion,
                ProjectId = updatedProject.ProjectId,
                Revision = expectedRevision + 1,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };
        }

        projectToSave.Validate();

        var utf8Bytes = SerializeToUtf8Bytes(projectToSave);
        var contentSha256 = ComputeSha256Hex(utf8Bytes);

        _ = GetHistoryDirectory(normalizedPath, projectToSave.ProjectId);

        if (fileExists)
        {
            AtomicFileWriter.ReplaceExistingFileAtomically(normalizedPath, utf8Bytes);
        }
        else
        {
            EnsureParentDirectoryExists(normalizedPath);
            AtomicFileWriter.WriteNewFileAtomically(normalizedPath, utf8Bytes);
        }

        var warnings = new List<string>();
        var entryId = RecordHistoryAndTrim(normalizedPath, projectToSave, effectiveSource, warnings);

        return new SaveResult(projectToSave, entryId, contentSha256, warnings);
    }

    public SaveResult Update(
        string path,
        long? expectedRevision,
        string operationSource,
        Func<PlaneProject, PlaneProject> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);

        var normalizedPath = ResolvePath(path);
        var effectiveSource = NormalizeOperationSource(operationSource);

        using var projectLock = ProjectLock.Acquire(normalizedPath);

        var deserialized = ReadAndDeserializeUnderLock(normalizedPath);
        var current = deserialized.Project;

        if (expectedRevision.HasValue && current.Revision != expectedRevision.Value)
        {
            throw new RevisionConflictException(
                expectedRevision.Value,
                current.Revision,
                GetLastModifiedUtc(normalizedPath));
        }

        if (deserialized.Migrated)
        {
            CreateMigrationBackup(normalizedPath, deserialized.OriginalSchemaVersion);
        }

        var updated = mutator(current)
            ?? throw new InvalidOperationException("Project mutator must not return null.");

        var projectToSave = updated with
        {
            SchemaVersion = PlaneProject.CurrentSchemaVersion,
            ProjectId = current.ProjectId,
            Revision = current.Revision + 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        projectToSave.Validate();

        var utf8Bytes = SerializeToUtf8Bytes(projectToSave);
        var contentSha256 = ComputeSha256Hex(utf8Bytes);

        _ = GetHistoryDirectory(normalizedPath, projectToSave.ProjectId);
        AtomicFileWriter.ReplaceExistingFileAtomically(normalizedPath, utf8Bytes);

        var warnings = new List<string>();
        var entryId = RecordHistoryAndTrim(normalizedPath, projectToSave, effectiveSource, warnings);

        return new SaveResult(projectToSave, entryId, contentSha256, warnings);
    }

    public SaveResult SaveAs(
        string newPath,
        PlaneProject project,
        string operationSource = "GUI:SaveAs",
        bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(project);

        var normalizedNewPath = ResolvePath(newPath);
        var effectiveSource = NormalizeOperationSource(operationSource);

        using var projectLock = ProjectLock.Acquire(normalizedNewPath);

        if (!overwrite && File.Exists(normalizedNewPath))
        {
            throw new IOException($"Target project file already exists: '{normalizedNewPath}'.");
        }

        var projectToSave = project with
        {
            SchemaVersion = PlaneProject.CurrentSchemaVersion,
            ProjectId = Guid.NewGuid(),
            Revision = 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        projectToSave.Validate();

        var utf8Bytes = SerializeToUtf8Bytes(projectToSave);
        var contentSha256 = ComputeSha256Hex(utf8Bytes);

        _ = GetHistoryDirectory(normalizedNewPath, projectToSave.ProjectId);

        EnsureParentDirectoryExists(normalizedNewPath);
        if (File.Exists(normalizedNewPath))
        {
            AtomicFileWriter.ReplaceExistingFileAtomically(normalizedNewPath, utf8Bytes);
        }
        else
        {
            AtomicFileWriter.WriteNewFileAtomically(normalizedNewPath, utf8Bytes);
        }

        var warnings = new List<string>();
        var entryId = RecordHistoryAndTrim(normalizedNewPath, projectToSave, effectiveSource, warnings);

        return new SaveResult(projectToSave, entryId, contentSha256, warnings);
    }

    public IReadOnlyList<HistoryEntryMetadata> ListHistory(string path)
    {
        var normalizedPath = ResolvePath(path);
        using var projectLock = ProjectLock.Acquire(normalizedPath);

        var current = ReadAndDeserializeUnderLock(normalizedPath);
        return ListHistoryByProjectIdUnderLock(normalizedPath, current.Project.ProjectId).Entries;
    }

    public HistoryListResult ListHistoryByProjectId(string projectPath, Guid projectId)
    {
        if (projectId == Guid.Empty)
        {
            throw new ArgumentException("ProjectId must not be empty.", nameof(projectId));
        }

        var normalizedPath = ResolvePath(projectPath);
        using var projectLock = ProjectLock.Acquire(normalizedPath);

        return ListHistoryByProjectIdUnderLock(normalizedPath, projectId);
    }

    public IReadOnlyList<HistoryEntryMetadata> ListHistoryByProjectId(
        string projectPath,
        Guid projectId,
        out IReadOnlyList<string> warnings)
    {
        var result = ListHistoryByProjectId(projectPath, projectId);
        warnings = result.Warnings;
        return result.Entries;
    }

    public IReadOnlyList<Guid> DiscoverHistoryProjectIds(string projectPath)
    {
        var normalizedPath = ResolvePath(projectPath);
        var projectDir = GetDirectoryOrThrow(normalizedPath);
        var historyRoot = Path.Combine(projectDir, HistoryDirectoryName);
        if (_allowedRoot is not null)
        {
            historyRoot = PathNormalizer.EnsureWithinAllowedRoot(historyRoot, _allowedRoot);
        }

        if (!Directory.Exists(historyRoot))
        {
            return Array.Empty<Guid>();
        }

        var discovered = new List<Guid>();
        foreach (var subDir in Directory.GetDirectories(historyRoot))
        {
            var dirName = Path.GetFileName(subDir);
            if (Guid.TryParse(dirName, out var projectId) && projectId != Guid.Empty)
            {
                discovered.Add(projectId);
            }
        }

        return discovered
            .Distinct()
            .OrderBy(id => id)
            .ToList();
    }

    public SaveResult RestoreHistory(
        string path,
        string entryId,
        long expectedRevision,
        string operationSource = "GUI:RestoreHistory")
    {
        return RestoreHistory(path, entryId, (long?)expectedRevision, operationSource);
    }

    public SaveResult RestoreHistory(
        string path,
        string entryId,
        long? expectedRevision,
        string operationSource = "GUI:RestoreHistory")
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            throw new ArgumentException("History entryId must not be empty.", nameof(entryId));
        }

        var normalizedPath = ResolvePath(path);
        var effectiveSource = NormalizeOperationSource(operationSource);

        using var projectLock = ProjectLock.Acquire(normalizedPath);

        var current = ReadAndDeserializeUnderLock(normalizedPath);
        if (expectedRevision.HasValue && current.Project.Revision != expectedRevision.Value)
        {
            throw new RevisionConflictException(
                expectedRevision.Value,
                current.Project.Revision,
                GetLastModifiedUtc(normalizedPath));
        }

        var warnings = new List<string>();
        var historyDir = GetHistoryDirectory(normalizedPath, current.Project.ProjectId);
        var targetEnvelope = FindHistorySnapshot(historyDir, entryId, current.Project.ProjectId, warnings);

        var restoredProject = targetEnvelope.Project with
        {
            SchemaVersion = PlaneProject.CurrentSchemaVersion,
            ProjectId = current.Project.ProjectId,
            Revision = current.Project.Revision + 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        restoredProject.Validate();

        var utf8Bytes = SerializeToUtf8Bytes(restoredProject);
        var contentSha256 = ComputeSha256Hex(utf8Bytes);

        AtomicFileWriter.ReplaceExistingFileAtomically(normalizedPath, utf8Bytes);

        var newEntryId = RecordHistoryAndTrim(normalizedPath, restoredProject, effectiveSource, warnings);

        return new SaveResult(restoredProject, newEntryId, contentSha256, warnings);
    }

    public SaveResult RecoverFromHistory(
        string projectPath,
        Guid projectId,
        string entryId,
        string operationSource = "GUI:RecoverHistory")
    {
        if (projectId == Guid.Empty)
        {
            throw new ArgumentException("ProjectId must not be empty.", nameof(projectId));
        }

        if (string.IsNullOrWhiteSpace(entryId))
        {
            throw new ArgumentException("History entryId must not be empty.", nameof(entryId));
        }

        var normalizedPath = ResolvePath(projectPath);
        var effectiveSource = NormalizeOperationSource(operationSource);

        using var projectLock = ProjectLock.Acquire(normalizedPath);

        var historyDir = GetHistoryDirectory(normalizedPath, projectId);
        if (!Directory.Exists(historyDir))
        {
            throw new FileNotFoundException(
                $"History entry '{entryId}' was not found because history directory '{historyDir}' does not exist.");
        }

        var warnings = new List<string>();
        HistorySnapshotEnvelope? targetEnvelope = null;
        long maxKnownRevision = 0;

        var snapshotFiles = Directory.GetFiles(historyDir, $"*{HistoryFileExtension}", SearchOption.TopDirectoryOnly);
        foreach (var filePath in snapshotFiles)
        {
            try
            {
                var envelope = ReadHistorySnapshot(filePath);
                if (envelope.ProjectId != projectId)
                {
                    warnings.Add(
                        $"Skipped history snapshot '{Path.GetFileName(filePath)}' because its projectId '{envelope.ProjectId}' does not match '{projectId}'.");
                    continue;
                }

                maxKnownRevision = Math.Max(maxKnownRevision, Math.Max(envelope.Revision, envelope.Project.Revision));

                if (string.Equals(envelope.EntryId, entryId, StringComparison.OrdinalIgnoreCase))
                {
                    targetEnvelope = envelope;
                }
            }
            catch (ProjectCorruptedException ex)
            {
                warnings.Add($"Skipped corrupted history snapshot '{Path.GetFileName(filePath)}': {ex.Message}");
            }
        }

        if (targetEnvelope is null)
        {
            throw new FileNotFoundException(
                $"History entry '{entryId}' was not found for project '{projectId}'.");
        }

        if (File.Exists(normalizedPath))
        {
            try
            {
                var existingMain = ReadAndDeserializeUnderLock(normalizedPath);
                if (existingMain.Project.ProjectId == projectId)
                {
                    maxKnownRevision = Math.Max(maxKnownRevision, existingMain.Project.Revision);
                }
            }
            catch (Exception ex) when (ex is ProjectCorruptedException or IOException or UnsupportedSchemaVersionException)
            {
                // 本体ファイルが破損・読み取り不能でも履歴側からの復旧を続行する
            }
        }

        var recoveredProject = targetEnvelope.Project with
        {
            SchemaVersion = PlaneProject.CurrentSchemaVersion,
            ProjectId = projectId,
            Revision = maxKnownRevision + 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        };
        recoveredProject.Validate();

        var utf8Bytes = SerializeToUtf8Bytes(recoveredProject);
        var contentSha256 = ComputeSha256Hex(utf8Bytes);

        EnsureParentDirectoryExists(normalizedPath);
        if (File.Exists(normalizedPath))
        {
            AtomicFileWriter.ReplaceExistingFileAtomically(normalizedPath, utf8Bytes);
        }
        else
        {
            AtomicFileWriter.WriteNewFileAtomically(normalizedPath, utf8Bytes);
        }

        var newEntryId = RecordHistoryAndTrim(normalizedPath, recoveredProject, effectiveSource, warnings);

        return new SaveResult(recoveredProject, newEntryId, contentSha256, warnings);
    }

    private string ResolvePath(string path)
    {
        return _allowedRoot is not null
            ? PathNormalizer.EnsureWithinAllowedRoot(path, _allowedRoot)
            : PathNormalizer.NormalizeToHostPath(path);
    }

    private static string NormalizeOperationSource(string operationSource)
    {
        return string.IsNullOrWhiteSpace(operationSource) ? "Unknown" : operationSource.Trim();
    }

    private static DeserializedProjectResult ReadAndDeserializeUnderLock(string normalizedPath)
    {
        if (!File.Exists(normalizedPath))
        {
            throw new FileNotFoundException($"Project file not found: '{normalizedPath}'.", normalizedPath);
        }

        var bytes = File.ReadAllBytes(normalizedPath);
        var json = DecodeUtf8(bytes, normalizedPath);
        return ProjectSerializer.Deserialize(json, normalizedPath);
    }

    private HistoryListResult ListHistoryByProjectIdUnderLock(string normalizedPath, Guid projectId)
    {
        var historyDir = GetHistoryDirectory(normalizedPath, projectId);
        if (!Directory.Exists(historyDir))
        {
            return new HistoryListResult(Array.Empty<HistoryEntryMetadata>(), Array.Empty<string>());
        }

        var entries = new List<HistoryEntryMetadata>();
        var warnings = new List<string>();
        var snapshotFiles = Directory.GetFiles(historyDir, $"*{HistoryFileExtension}", SearchOption.TopDirectoryOnly);

        foreach (var filePath in snapshotFiles)
        {
            try
            {
                var metadata = ReadHistoryMetadataOnly(filePath);
                if (metadata.ProjectId != projectId)
                {
                    warnings.Add(
                        $"Skipped history snapshot '{Path.GetFileName(filePath)}' because its projectId '{metadata.ProjectId}' does not match '{projectId}'.");
                    continue;
                }

                entries.Add(metadata);
            }
            catch (ProjectCorruptedException ex)
            {
                warnings.Add($"Skipped corrupted history snapshot '{Path.GetFileName(filePath)}': {ex.Message}");
            }
        }

        var ordered = entries
            .OrderByDescending(e => e.Revision)
            .ThenByDescending(e => e.TimestampUtc)
            .ThenByDescending(e => e.FileName, StringComparer.Ordinal)
            .ToList();

        return new HistoryListResult(ordered, warnings);
    }

    private static DateTimeOffset GetLastModifiedUtc(string normalizedPath)
    {
        var utc = File.GetLastWriteTimeUtc(normalizedPath);
        return new DateTimeOffset(utc, TimeSpan.Zero);
    }

    private static byte[] SerializeToUtf8Bytes(PlaneProject project)
    {
        var json = ProjectSerializer.Serialize(project);
        return Utf8NoBom.GetBytes(json);
    }

    private static string DecodeUtf8(byte[] bytes, string filePathForErrors)
    {
        try
        {
            var text = Utf8NoBom.GetString(bytes);
            return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        }
        catch (DecoderFallbackException ex)
        {
            throw new ProjectCorruptedException(
                filePathForErrors,
                $"Project file contains invalid UTF-8 byte sequence: {ex.Message}",
                ex);
        }
    }

    private static string ComputeSha256Hex(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string GetDirectoryOrThrow(string filePath)
    {
        return Path.GetDirectoryName(filePath)
            ?? throw new InvalidOperationException($"Could not determine parent directory for '{filePath}'.");
    }

    private static void EnsureParentDirectoryExists(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static string CreateMigrationBackup(string normalizedPath, int originalSchemaVersion)
    {
        var utcTimestamp = DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ", CultureInfo.InvariantCulture);
        var basePath = $"{normalizedPath}.v{originalSchemaVersion}.{utcTimestamp}";
        var backupPath = $"{basePath}.bak";
        var suffix = 1;
        while (File.Exists(backupPath))
        {
            backupPath = $"{basePath}.{suffix}.bak";
            suffix++;
        }

        File.Copy(normalizedPath, backupPath, overwrite: false);
        return backupPath;
    }

    private string GetHistoryDirectory(string projectPath, Guid projectId)
    {
        var projectDir = GetDirectoryOrThrow(projectPath);
        var historyDir = Path.Combine(projectDir, HistoryDirectoryName, projectId.ToString("D"));
        return _allowedRoot is not null
            ? PathNormalizer.EnsureWithinAllowedRoot(historyDir, _allowedRoot)
            : historyDir;
    }

    private string? RecordHistoryAndTrim(
        string projectPath,
        PlaneProject project,
        string operationSource,
        List<string> warnings)
    {
        string? tempSnapshotPath = null;
        try
        {
            var historyDir = GetHistoryDirectory(projectPath, project.ProjectId);
            Directory.CreateDirectory(historyDir);
            if (_allowedRoot is not null)
            {
                historyDir = PathNormalizer.EnsureWithinAllowedRoot(historyDir, _allowedRoot);
            }

            var timestampUtc = DateTimeOffset.UtcNow;
            var entryId = Guid.NewGuid().ToString("N");
            var shortId = entryId[..12];
            var fileName = $"rev{project.Revision:D10}_{shortId}{HistoryFileExtension}";
            var snapshotPath = Path.Combine(historyDir, fileName);
            tempSnapshotPath = Path.Combine(historyDir, $".{entryId}.tmp");

            var envelope = new HistorySnapshotEnvelope(
                entryId,
                project.ProjectId,
                project.Revision,
                timestampUtc,
                operationSource,
                project);

            var envelopeBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(envelope, ProjectSerializer.DefaultOptions));

            using (var fs = new FileStream(tempSnapshotPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var gzip = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: true))
                {
                    gzip.Write(envelopeBytes);
                }
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempSnapshotPath, snapshotPath, overwrite: false);

            TrimOldHistoryFiles(historyDir, warnings);
            return entryId;
        }
        catch (PathAccessDeniedException)
        {
            throw;
        }
        catch (Exception ex)
        {
            warnings.Add($"Main project file was saved, but recording history snapshot failed: {ex.Message}");
            return null;
        }
        finally
        {
            if (tempSnapshotPath is not null)
            {
                AtomicFileWriter.TryDeleteFile(tempSnapshotPath);
            }
        }
    }

    private void TrimOldHistoryFiles(string historyDir, List<string> warnings)
    {
        try
        {
            var files = Directory.GetFiles(historyDir, $"*{HistoryFileExtension}", SearchOption.TopDirectoryOnly);
            if (files.Length <= _maxHistoryGenerations)
            {
                return;
            }

            var candidates = new List<TrimCandidate>(files.Length);
            foreach (var filePath in files)
            {
                var fileName = Path.GetFileName(filePath);
                try
                {
                    var metadata = ReadHistoryMetadataOnly(filePath);
                    candidates.Add(new TrimCandidate(
                        filePath,
                        fileName,
                        metadata.Revision,
                        metadata.TimestampUtc,
                        IsValid: true));
                }
                catch (ProjectCorruptedException ex)
                {
                    warnings.Add($"Corrupted history snapshot '{fileName}' encountered during trimming: {ex.Message}");
                    candidates.Add(new TrimCandidate(
                        filePath,
                        fileName,
                        TryParseRevisionFromFileName(fileName) ?? -1,
                        GetLastModifiedUtc(filePath),
                        IsValid: false));
                }
            }

            var toDelete = candidates
                .OrderByDescending(c => c.IsValid)
                .ThenByDescending(c => c.Revision)
                .ThenByDescending(c => c.TimestampUtc)
                .ThenByDescending(c => c.FileName, StringComparer.Ordinal)
                .Skip(_maxHistoryGenerations);

            foreach (var candidate in toDelete)
            {
                try
                {
                    File.Delete(candidate.FilePath);
                }
                catch (Exception ex)
                {
                    warnings.Add($"Failed to trim old history snapshot '{candidate.FileName}': {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"Failed to enumerate history directory '{historyDir}' for trimming: {ex.Message}");
        }
    }

    private static long? TryParseRevisionFromFileName(string fileName)
    {
        var match = HistoryFileRevisionRegex().Match(fileName);
        if (match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var rev))
        {
            return rev;
        }
        return null;
    }

    private static HistorySnapshotEnvelope FindHistorySnapshot(
        string historyDir,
        string entryId,
        Guid expectedProjectId,
        List<string> warnings)
    {
        if (!Directory.Exists(historyDir))
        {
            throw new FileNotFoundException(
                $"History entry '{entryId}' was not found because history directory '{historyDir}' does not exist.");
        }

        var snapshotFiles = Directory.GetFiles(historyDir, $"*{HistoryFileExtension}", SearchOption.TopDirectoryOnly);
        foreach (var filePath in snapshotFiles)
        {
            HistoryEntryMetadata metadata;
            try
            {
                metadata = ReadHistoryMetadataOnly(filePath);
            }
            catch (ProjectCorruptedException ex)
            {
                warnings.Add($"Skipped corrupted history snapshot '{Path.GetFileName(filePath)}': {ex.Message}");
                continue;
            }

            if (!string.Equals(metadata.EntryId, entryId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            HistorySnapshotEnvelope envelope;
            try
            {
                envelope = ReadHistorySnapshot(filePath);
            }
            catch (ProjectCorruptedException ex)
            {
                warnings.Add($"Skipped corrupted history snapshot '{Path.GetFileName(filePath)}': {ex.Message}");
                continue;
            }

            if (envelope.ProjectId != expectedProjectId)
            {
                throw new ProjectCorruptedException(
                    filePath,
                    $"History snapshot belongs to project '{envelope.ProjectId}', expected '{expectedProjectId}'.");
            }

            return envelope;
        }

        throw new FileNotFoundException(
            $"History entry '{entryId}' was not found for project '{expectedProjectId}'.");
    }

    /// <summary>
    /// 履歴スナップショット (.json.gz) から "project" オブジェクトをスキップし、
    /// メタデータヘッダ (entryId, projectId, revision, timestampUtc, operationSource) のみを読み取る。
    /// </summary>
    public static HistoryEntryMetadata ReadHistoryMetadataOnly(string snapshotPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotPath);

        var header = ReadHistoryMetadataHeader(snapshotPath);
        return new HistoryEntryMetadata(
            header.EntryId,
            header.ProjectId,
            header.Revision,
            header.TimestampUtc,
            header.OperationSource,
            Path.GetFileName(snapshotPath));
    }

    private static HistoryMetadataHeader ReadHistoryMetadataHeader(string snapshotPath)
    {
        try
        {
            using var fs = new FileStream(snapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var gzip = new GZipStream(fs, CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            gzip.CopyTo(buffer);

            if (!buffer.TryGetBuffer(out var segment))
            {
                segment = new ArraySegment<byte>(buffer.ToArray());
            }

            return ParseHistoryMetadata(segment.AsSpan(), snapshotPath);
        }
        catch (ProjectCorruptedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException
            or InvalidDataException
            or NotSupportedException
            or DecoderFallbackException
            or FormatException
            or InvalidOperationException)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                $"History snapshot '{Path.GetFileName(snapshotPath)}' is corrupted: {ex.Message}",
                ex);
        }
    }

    private static HistoryMetadataHeader ParseHistoryMetadata(ReadOnlySpan<byte> utf8Json, string snapshotPath)
    {
        var reader = new Utf8JsonReader(utf8Json);
        if (!reader.Read())
        {
            throw new ProjectCorruptedException(snapshotPath, "History snapshot payload is empty.");
        }

        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                "History snapshot root JSON value must be an object.");
        }

        string? entryId = null;
        Guid? projectId = null;
        long? revision = null;
        DateTimeOffset? timestampUtc = null;
        string? operationSource = null;
        var sawEntryId = false;
        var sawProjectId = false;
        var sawRevision = false;
        var sawTimestamp = false;
        var sawOperationSource = false;
        var sawProject = false;
        var reachedEnd = false;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                reachedEnd = true;
                break;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new ProjectCorruptedException(
                    snapshotPath,
                    "History snapshot metadata contains an unexpected JSON token.");
            }

            var propertyName = reader.GetString();
            if (string.Equals(propertyName, "entryId", StringComparison.OrdinalIgnoreCase))
            {
                sawEntryId = true;
                entryId = ReadMetadataString(ref reader, snapshotPath, "entryId");
            }
            else if (string.Equals(propertyName, "projectId", StringComparison.OrdinalIgnoreCase))
            {
                sawProjectId = true;
                projectId = ReadMetadataGuid(ref reader, snapshotPath, "projectId");
            }
            else if (string.Equals(propertyName, "revision", StringComparison.OrdinalIgnoreCase))
            {
                sawRevision = true;
                revision = ReadMetadataInt64(ref reader, snapshotPath, "revision");
            }
            else if (string.Equals(propertyName, "timestampUtc", StringComparison.OrdinalIgnoreCase))
            {
                sawTimestamp = true;
                timestampUtc = ReadMetadataTimestamp(ref reader, snapshotPath, "timestampUtc");
            }
            else if (string.Equals(propertyName, "operationSource", StringComparison.OrdinalIgnoreCase))
            {
                sawOperationSource = true;
                operationSource = ReadMetadataString(ref reader, snapshotPath, "operationSource");
            }
            else if (string.Equals(propertyName, "project", StringComparison.OrdinalIgnoreCase))
            {
                if (!reader.Read())
                {
                    throw new ProjectCorruptedException(
                        snapshotPath,
                        "History snapshot JSON is incomplete.");
                }

                if (reader.TokenType != JsonTokenType.StartObject)
                {
                    throw new ProjectCorruptedException(
                        snapshotPath,
                        "History snapshot property 'project' must be a JSON object.");
                }

                // 巨大な project オブジェクトはデシリアライズせずトークン単位でスキップする
                reader.Skip();
                sawProject = true;
            }
            else
            {
                if (!reader.Read())
                {
                    throw new ProjectCorruptedException(
                        snapshotPath,
                        "History snapshot JSON is incomplete.");
                }

                reader.Skip();
            }
        }

        if (!reachedEnd)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                "History snapshot JSON ended before the root object was closed.");
        }

        if (!sawProject)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                "History snapshot is missing required 'project' property.");
        }

        if (!sawEntryId || entryId is null)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                "History snapshot metadata is missing required 'entryId' property.");
        }

        if (!sawProjectId || projectId is null)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                "History snapshot metadata is missing required 'projectId' property.");
        }

        if (!sawRevision || revision is null)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                "History snapshot metadata is missing required 'revision' property.");
        }

        if (!sawTimestamp || timestampUtc is null)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                "History snapshot metadata is missing required 'timestampUtc' property.");
        }

        if (!sawOperationSource || operationSource is null)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                "History snapshot metadata is missing required 'operationSource' property.");
        }

        return new HistoryMetadataHeader(
            entryId,
            projectId.Value,
            revision.Value,
            timestampUtc.Value,
            operationSource);
    }

    private static string ReadMetadataString(
        ref Utf8JsonReader reader,
        string snapshotPath,
        string propertyName)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.String)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                $"History snapshot metadata property '{propertyName}' must be a string.");
        }

        return reader.GetString()
            ?? throw new ProjectCorruptedException(
                snapshotPath,
                $"History snapshot metadata property '{propertyName}' must not be null.");
    }

    private static Guid ReadMetadataGuid(
        ref Utf8JsonReader reader,
        string snapshotPath,
        string propertyName)
    {
        var text = ReadMetadataString(ref reader, snapshotPath, propertyName);
        if (!Guid.TryParse(text, out var value))
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                $"History snapshot metadata property '{propertyName}' is not a valid GUID.");
        }

        return value;
    }

    private static long ReadMetadataInt64(
        ref Utf8JsonReader reader,
        string snapshotPath,
        string propertyName)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var value))
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                $"History snapshot metadata property '{propertyName}' must be a 64-bit integer.");
        }

        return value;
    }

    private static DateTimeOffset ReadMetadataTimestamp(
        ref Utf8JsonReader reader,
        string snapshotPath,
        string propertyName)
    {
        if (!reader.Read()
            || reader.TokenType != JsonTokenType.String
            || !reader.TryGetDateTimeOffset(out var value))
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                $"History snapshot metadata property '{propertyName}' must be an ISO 8601 timestamp.");
        }

        return value;
    }

    private sealed record HistoryMetadataHeader(
        string EntryId,
        Guid ProjectId,
        long Revision,
        DateTimeOffset TimestampUtc,
        string OperationSource);

    private static HistorySnapshotEnvelope ReadHistorySnapshot(string snapshotPath)
    {
        try
        {
            using var fs = new FileStream(snapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var gzip = new GZipStream(fs, CompressionMode.Decompress);
            var envelope = JsonSerializer.Deserialize<HistorySnapshotEnvelope>(gzip, ProjectSerializer.DefaultOptions);
            if (envelope is null || envelope.Project is null)
            {
                throw new ProjectCorruptedException(snapshotPath, "History snapshot payload is empty.");
            }

            return envelope;
        }
        catch (ProjectCorruptedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or NotSupportedException or DecoderFallbackException)
        {
            throw new ProjectCorruptedException(
                snapshotPath,
                $"History snapshot '{Path.GetFileName(snapshotPath)}' is corrupted: {ex.Message}",
                ex);
        }
    }
}
