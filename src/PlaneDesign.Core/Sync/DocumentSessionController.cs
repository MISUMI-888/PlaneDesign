using System.Security.Cryptography;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Sync;

public enum SyncState
{
    Clean,
    Dirty,
    ExternalConflict,
    FileDeleted,
    FileCorrupted
}

public enum ConflictResolutionChoice
{
    LoadExternal,
    KeepLocalAndOverwriteOnNextSave,
    SaveAsNewFile
}

public sealed record ExternalConflictInfo(
    long LocalBaseRevision,
    long DiskRevision,
    PlaneProject DiskProject,
    DateTimeOffset DetectedAtUtc,
    Guid ConflictId = default);

public sealed record FileIssueInfo(
    SyncState IssueKind,
    string Message,
    IReadOnlyList<HistoryEntryMetadata> RecoverableHistory,
    Guid? DiscoveredProjectId);

/// <summary>
/// ドキュメントセッション、メモリ上 Undo/Redo スタック、FileSystemWatcher 同期、
/// 自己書き込み識別、および競合・欠損・破損復旧を統合管理する。
/// </summary>
public sealed class DocumentSessionController : IDisposable
{
    private const int MaxFileReadRetries = 5;
    private const int FileReadRetryDelayMs = 30;
    private const int MaxPartialWriteRetries = 2;
    private const int PartialWriteRetryDelayMs = 40;

    private readonly ProjectRepository _repository;
    private readonly int _debounceMs;
    private readonly int _maxUndoDepth;
    private readonly object _sessionGate = new();
    private readonly LinkedList<PlaneProject> _undoStack = new();
    private readonly LinkedList<PlaneProject> _redoStack = new();

    private ProjectFileSyncWatcher? _watcher;
    private PlaneProject _currentProject;
    private PlaneProject _cleanProjectReference;
    private string? _currentFilePath;
    private long _lastSyncedRevision;
    private string? _lastKnownSha256;
    private bool _hasUnsavedChanges;
    private SyncState _state;
    private ExternalConflictInfo? _pendingConflict;
    private FileIssueInfo? _pendingFileIssue;
    private int _externalReloadCount;
    private int _ignoredSelfWriteCount;
    private string? _pendingConflictDiskSha256;
    private long _sessionGeneration;
    private bool _disposed;

    public DocumentSessionController(
        ProjectRepository repository,
        int debounceMs = 200,
        int maxUndoDepth = 100)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (debounceMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceMs), debounceMs, "debounceMs must be >= 0.");
        }

        if (maxUndoDepth < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxUndoDepth), maxUndoDepth, "maxUndoDepth must be >= 1.");
        }

        _repository = repository;
        _debounceMs = debounceMs;
        _maxUndoDepth = maxUndoDepth;

        var initialProject = PlaneProject.CreateNew("Untitled");
        _currentProject = initialProject;
        _cleanProjectReference = initialProject;
        _state = SyncState.Clean;
    }

    public PlaneProject CurrentProject
    {
        get
        {
            lock (_sessionGate)
            {
                return _currentProject;
            }
        }
    }

    public string? CurrentFilePath
    {
        get
        {
            lock (_sessionGate)
            {
                return _currentFilePath;
            }
        }
    }

    public long LastSyncedRevision
    {
        get
        {
            lock (_sessionGate)
            {
                return _lastSyncedRevision;
            }
        }
    }

    public string? LastKnownSha256
    {
        get
        {
            lock (_sessionGate)
            {
                return _lastKnownSha256;
            }
        }
    }

    public bool HasUnsavedChanges
    {
        get
        {
            lock (_sessionGate)
            {
                return _hasUnsavedChanges;
            }
        }
    }

    public SyncState State
    {
        get
        {
            lock (_sessionGate)
            {
                return _state;
            }
        }
    }

    public bool CanUndo
    {
        get
        {
            lock (_sessionGate)
            {
                return _undoStack.Count > 0;
            }
        }
    }

    public bool CanRedo
    {
        get
        {
            lock (_sessionGate)
            {
                return _redoStack.Count > 0;
            }
        }
    }

    public ExternalConflictInfo? PendingConflict
    {
        get
        {
            lock (_sessionGate)
            {
                return _pendingConflict;
            }
        }
    }

    public FileIssueInfo? PendingFileIssue
    {
        get
        {
            lock (_sessionGate)
            {
                return _pendingFileIssue;
            }
        }
    }

    public int ExternalReloadCount
    {
        get
        {
            lock (_sessionGate)
            {
                return _externalReloadCount;
            }
        }
    }

    public int IgnoredSelfWriteCount
    {
        get
        {
            lock (_sessionGate)
            {
                return _ignoredSelfWriteCount;
            }
        }
    }

    public event EventHandler? ProjectStateChanged;
    public event EventHandler<ExternalConflictInfo>? ConflictDetected;
    public event EventHandler<FileIssueInfo>? FileIssueDetected;

    public void NewInMemory(PlaneProject project)
    {
        ArgumentNullException.ThrowIfNull(project);

        lock (_sessionGate)
        {
            ThrowIfDisposed();
            StopAndDisposeWatcherLocked();
            _sessionGeneration++;

            _undoStack.Clear();
            _redoStack.Clear();

            _currentProject = project;
            _cleanProjectReference = project;
            _currentFilePath = null;
            _lastSyncedRevision = 0;
            _lastKnownSha256 = null;
            _hasUnsavedChanges = false;
            _pendingConflict = null;
            _pendingConflictDiskSha256 = null;
            _pendingFileIssue = null;
            _state = SyncState.Clean;
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public LoadResult Open(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        LoadResult result;
        lock (_sessionGate)
        {
            ThrowIfDisposed();

            var normalizedPath = PathNormalizer.NormalizeToHostPath(filePath);
            result = _repository.Load(filePath);

            StopAndDisposeWatcherLocked();
            _sessionGeneration++;
            _undoStack.Clear();
            _redoStack.Clear();

            _currentFilePath = normalizedPath;
            _currentProject = result.Project;
            _cleanProjectReference = result.Project;
            _lastSyncedRevision = result.Project.Revision;
            _lastKnownSha256 = result.ContentSha256;
            _hasUnsavedChanges = false;
            _pendingConflict = null;
            _pendingConflictDiskSha256 = null;
            _pendingFileIssue = null;
            _state = SyncState.Clean;

            AttachWatcherLocked(normalizedPath);
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public SaveResult Save(string operationSource = "GUI:Save")
    {
        SaveResult result;
        lock (_sessionGate)
        {
            ThrowIfDisposed();

            if (_currentFilePath is null)
            {
                throw new InvalidOperationException("Cannot save an in-memory project without a file path. Use SaveAs instead.");
            }

            var allowRecreateIfDeleted = _state == SyncState.FileDeleted || !File.Exists(_currentFilePath);
            result = _repository.Save(
                _currentFilePath,
                _currentProject,
                expectedRevision: _lastSyncedRevision,
                operationSource,
                allowRecreateIfDeleted: allowRecreateIfDeleted);

            ApplyCleanSaveResultLocked(result);
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public SaveResult SaveAs(string newFilePath, bool overwrite = false)
    {
        if (string.IsNullOrWhiteSpace(newFilePath))
        {
            throw new ArgumentException("New file path must not be empty.", nameof(newFilePath));
        }

        SaveResult result;
        lock (_sessionGate)
        {
            ThrowIfDisposed();
            result = SaveAsLocked(newFilePath, overwrite);
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void ApplyLocalEdit(PlaneProject updatedProject, string editDescription = "Edit")
    {
        ArgumentNullException.ThrowIfNull(updatedProject);
        _ = editDescription;

        lock (_sessionGate)
        {
            ThrowIfDisposed();

            PushUndoLocked(_currentProject);
            _redoStack.Clear();

            _currentProject = updatedProject;
            _hasUnsavedChanges = true;
            if (_state == SyncState.Clean)
            {
                _state = SyncState.Dirty;
            }
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool Undo()
    {
        lock (_sessionGate)
        {
            ThrowIfDisposed();

            if (_undoStack.Count == 0)
            {
                return false;
            }

            var previous = _undoStack.Last!.Value;
            _undoStack.RemoveLast();
            _redoStack.AddLast(_currentProject);

            _currentProject = previous;
            var isCleanSnapshot = ReferenceEquals(previous, _cleanProjectReference);
            _hasUnsavedChanges = !isCleanSnapshot;
            if (_state is SyncState.Clean or SyncState.Dirty)
            {
                _state = isCleanSnapshot ? SyncState.Clean : SyncState.Dirty;
            }
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public bool Redo()
    {
        lock (_sessionGate)
        {
            ThrowIfDisposed();

            if (_redoStack.Count == 0)
            {
                return false;
            }

            var next = _redoStack.Last!.Value;
            _redoStack.RemoveLast();
            PushUndoLocked(_currentProject);

            _currentProject = next;
            var isCleanSnapshot = ReferenceEquals(next, _cleanProjectReference);
            _hasUnsavedChanges = !isCleanSnapshot;
            if (_state is SyncState.Clean or SyncState.Dirty)
            {
                _state = isCleanSnapshot ? SyncState.Clean : SyncState.Dirty;
            }
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void ResolveConflict(
        ConflictResolutionChoice choice,
        string? saveAsPath = null,
        bool overwrite = false,
        Guid? expectedConflictId = null)
    {
        lock (_sessionGate)
        {
            ThrowIfDisposed();

            if (expectedConflictId.HasValue)
            {
                if (_pendingConflict is null || _pendingConflict.ConflictId != expectedConflictId.Value)
                {
                    return;
                }
            }
            else if (_pendingConflict is null)
            {
                throw new InvalidOperationException("There is no pending external conflict to resolve.");
            }

            switch (choice)
            {
                case ConflictResolutionChoice.LoadExternal:
                    PushUndoLocked(_currentProject);
                    _redoStack.Clear();

                    _currentProject = _pendingConflict!.DiskProject;
                    _cleanProjectReference = _pendingConflict.DiskProject;
                    _lastSyncedRevision = _pendingConflict.DiskRevision;
                    _lastKnownSha256 = _pendingConflictDiskSha256;
                    _hasUnsavedChanges = false;
                    _pendingConflict = null;
                    _pendingConflictDiskSha256 = null;
                    _pendingFileIssue = null;
                    _state = SyncState.Clean;
                    break;

                case ConflictResolutionChoice.KeepLocalAndOverwriteOnNextSave:
                    _cleanProjectReference = _pendingConflict!.DiskProject;
                    _lastSyncedRevision = _pendingConflict.DiskRevision;
                    _hasUnsavedChanges = true;
                    if (_pendingConflictDiskSha256 is not null)
                    {
                        _lastKnownSha256 = _pendingConflictDiskSha256;
                    }

                    _pendingConflict = null;
                    _pendingConflictDiskSha256 = null;
                    _pendingFileIssue = null;
                    _state = SyncState.Dirty;
                    break;

                case ConflictResolutionChoice.SaveAsNewFile:
                    if (string.IsNullOrWhiteSpace(saveAsPath))
                    {
                        throw new ArgumentException(
                            "A target file path must be provided when resolving a conflict with SaveAsNewFile.",
                            nameof(saveAsPath));
                    }

                    _ = SaveAsLocked(saveAsPath, overwrite);
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(choice), choice, "Unsupported conflict resolution choice.");
            }
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public SaveResult RestoreHistoryEntry(string entryId)
    {
        if (string.IsNullOrWhiteSpace(entryId))
        {
            throw new ArgumentException("History entryId must not be empty.", nameof(entryId));
        }

        SaveResult result;
        lock (_sessionGate)
        {
            ThrowIfDisposed();

            if (_currentFilePath is null)
            {
                throw new InvalidOperationException("Cannot restore history without an opened project file.");
            }

            result = _repository.RestoreHistory(
                _currentFilePath,
                entryId,
                expectedRevision: _lastSyncedRevision,
                operationSource: "GUI:RestoreHistory");

            PushUndoLocked(_currentProject);
            _redoStack.Clear();
            ApplyCleanSaveResultLocked(result);
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public SaveResult RecoverFromHistory(Guid projectId, string entryId)
    {
        if (projectId == Guid.Empty)
        {
            throw new ArgumentException("ProjectId must not be empty.", nameof(projectId));
        }

        if (string.IsNullOrWhiteSpace(entryId))
        {
            throw new ArgumentException("History entryId must not be empty.", nameof(entryId));
        }

        SaveResult result;
        lock (_sessionGate)
        {
            ThrowIfDisposed();

            if (_currentFilePath is null)
            {
                throw new InvalidOperationException("Cannot recover history without an opened project file.");
            }

            result = _repository.RecoverFromHistory(
                _currentFilePath,
                projectId,
                entryId,
                operationSource: "GUI:RecoverHistory");

            if (TryValidateProject(_currentProject))
            {
                PushUndoLocked(_currentProject);
                _redoStack.Clear();
            }

            ApplyCleanSaveResultLocked(result);
        }

        ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public void ProcessExternalFileEvent(FileSyncEvent ev)
    {
        ArgumentNullException.ThrowIfNull(ev);

        long startGeneration;
        string targetFilePath;
        string? expectedSha256;
        SyncState startState;
        Guid preferredProjectId;

        lock (_sessionGate)
        {
            if (_disposed || _currentFilePath is null)
            {
                return;
            }

            if (!IsSameProjectPath(ev.FilePath, _currentFilePath))
            {
                return;
            }

            startGeneration = _sessionGeneration;
            targetFilePath = _currentFilePath;
            expectedSha256 = _lastKnownSha256;
            startState = _state;
            preferredProjectId = _currentProject.ProjectId;
        }

        switch (ev.Kind)
        {
            case FileSyncEventKind.Deleted:
            case FileSyncEventKind.Renamed:
                HandleDeletedOrRenamedOutsideLock(startGeneration, targetFilePath, preferredProjectId, ev.Kind);
                return;

            case FileSyncEventKind.Modified:
            case FileSyncEventKind.Error:
                HandleModifiedOrErrorOutsideLock(
                    startGeneration,
                    targetFilePath,
                    expectedSha256,
                    startState,
                    preferredProjectId,
                    countSelfWrite: ev.Kind == FileSyncEventKind.Modified,
                    fallbackErrorMessage: ev.ErrorMessage);
                return;

            default:
                throw new ArgumentOutOfRangeException(nameof(ev), ev.Kind, "Unsupported FileSyncEventKind.");
        }
    }

    public void Dispose()
    {
        lock (_sessionGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _sessionGeneration++;
            StopAndDisposeWatcherLocked();
        }
    }

    private void HandleDeletedOrRenamedOutsideLock(
        long startGeneration,
        string targetFilePath,
        Guid preferredProjectId,
        FileSyncEventKind eventKind)
    {
        var (discoveredId, history) = DiscoverRecoverableHistory(targetFilePath, preferredProjectId);

        FileIssueInfo? issueToRaise = null;
        var raiseStateChanged = false;

        lock (_sessionGate)
        {
            if (!IsSessionStillValidLocked(startGeneration, targetFilePath))
            {
                return;
            }

            issueToRaise = SetFileDeletedIssueLocked(targetFilePath, eventKind, discoveredId, history);
            raiseStateChanged = true;
        }

        RaisePendingNotifications(raiseStateChanged, conflictToRaise: null, issueToRaise);
    }

    private void HandleModifiedOrErrorOutsideLock(
        long startGeneration,
        string targetFilePath,
        string? expectedSha256,
        SyncState startState,
        Guid preferredProjectId,
        bool countSelfWrite,
        string? fallbackErrorMessage)
    {
        byte[] diskBytes;
        try
        {
            diskBytes = ReadBytesWithSharingRetry(targetFilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            HandleDeletedOrRenamedOutsideLock(startGeneration, targetFilePath, preferredProjectId, FileSyncEventKind.Deleted);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var message = string.IsNullOrWhiteSpace(fallbackErrorMessage) ? ex.Message : fallbackErrorMessage;
            CommitCorruptedIssueOutsideLock(startGeneration, targetFilePath, preferredProjectId, message);
            return;
        }

        var diskSha256 = ComputeSha256Hex(diskBytes);
        if (startState is SyncState.Clean or SyncState.Dirty &&
            expectedSha256 is not null &&
            string.Equals(diskSha256, expectedSha256, StringComparison.Ordinal))
        {
            var skipMatched = false;
            lock (_sessionGate)
            {
                if (!IsSessionStillValidLocked(startGeneration, targetFilePath))
                {
                    return;
                }

                if (_state is SyncState.Clean or SyncState.Dirty &&
                    _lastKnownSha256 is not null &&
                    string.Equals(diskSha256, _lastKnownSha256, StringComparison.Ordinal))
                {
                    if (countSelfWrite)
                    {
                        _ignoredSelfWriteCount++;
                    }

                    skipMatched = true;
                }
            }

            if (skipMatched)
            {
                return;
            }
        }

        LoadResult loadResult;
        try
        {
            loadResult = LoadWithSharingAndPartialWriteRetry(targetFilePath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            HandleDeletedOrRenamedOutsideLock(startGeneration, targetFilePath, preferredProjectId, FileSyncEventKind.Deleted);
            return;
        }
        catch (Exception ex) when (ex is ProjectCorruptedException or UnsupportedSchemaVersionException)
        {
            CommitCorruptedIssueOutsideLock(startGeneration, targetFilePath, preferredProjectId, ex.Message);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var message = string.IsNullOrWhiteSpace(fallbackErrorMessage) ? ex.Message : fallbackErrorMessage;
            CommitCorruptedIssueOutsideLock(startGeneration, targetFilePath, preferredProjectId, message);
            return;
        }

        var raiseStateChanged = false;
        ExternalConflictInfo? conflictToRaise = null;

        lock (_sessionGate)
        {
            if (!IsSessionStillValidLocked(startGeneration, targetFilePath))
            {
                return;
            }

            if (_state is SyncState.Clean or SyncState.Dirty &&
                _lastKnownSha256 is not null &&
                string.Equals(loadResult.ContentSha256, _lastKnownSha256, StringComparison.Ordinal))
            {
                if (countSelfWrite)
                {
                    _ignoredSelfWriteCount++;
                }

                return;
            }

            if (_state is SyncState.Clean or SyncState.Dirty &&
                _lastKnownSha256 != expectedSha256 &&
                loadResult.Project.Revision <= _lastSyncedRevision)
            {
                // 読み取り中に別スレッドの Save 等で新しいリビジョンが確定したため古い結果を破棄
                return;
            }

            if (!_hasUnsavedChanges)
            {
                PushUndoLocked(_currentProject);
                _redoStack.Clear();

                _currentProject = loadResult.Project;
                _cleanProjectReference = loadResult.Project;
                _lastSyncedRevision = loadResult.Project.Revision;
                _lastKnownSha256 = loadResult.ContentSha256;
                _pendingConflict = null;
                _pendingConflictDiskSha256 = null;
                _pendingFileIssue = null;
                _state = SyncState.Clean;
                _externalReloadCount++;
                raiseStateChanged = true;
            }
            else if (_state is SyncState.FileDeleted or SyncState.FileCorrupted &&
                     _lastKnownSha256 is not null &&
                     string.Equals(loadResult.ContentSha256, _lastKnownSha256, StringComparison.Ordinal))
            {
                // 異常状態から元の正常ファイルが復元されたため、未保存編集を維持したまま Dirty へ復帰
                _pendingFileIssue = null;
                _pendingConflict = null;
                _pendingConflictDiskSha256 = null;
                _state = SyncState.Dirty;
                raiseStateChanged = true;
            }
            else
            {
                var conflict = new ExternalConflictInfo(
                    _lastSyncedRevision,
                    loadResult.Project.Revision,
                    loadResult.Project,
                    DateTimeOffset.UtcNow,
                    ConflictId: Guid.NewGuid());

                _pendingConflict = conflict;
                _pendingConflictDiskSha256 = loadResult.ContentSha256;
                _pendingFileIssue = null;
                _state = SyncState.ExternalConflict;
                raiseStateChanged = true;
                conflictToRaise = conflict;
            }
        }

        RaisePendingNotifications(raiseStateChanged, conflictToRaise, issueToRaise: null);
    }

    private void CommitCorruptedIssueOutsideLock(
        long startGeneration,
        string targetFilePath,
        Guid preferredProjectId,
        string detailMessage)
    {
        var (discoveredId, history) = DiscoverRecoverableHistory(targetFilePath, preferredProjectId);

        FileIssueInfo? issueToRaise = null;
        var raiseStateChanged = false;

        lock (_sessionGate)
        {
            if (!IsSessionStillValidLocked(startGeneration, targetFilePath))
            {
                return;
            }

            issueToRaise = SetFileCorruptedIssueLocked(detailMessage, discoveredId, history);
            raiseStateChanged = true;
        }

        RaisePendingNotifications(raiseStateChanged, conflictToRaise: null, issueToRaise);
    }

    private void RaisePendingNotifications(
        bool raiseStateChanged,
        ExternalConflictInfo? conflictToRaise,
        FileIssueInfo? issueToRaise)
    {
        if (raiseStateChanged)
        {
            ProjectStateChanged?.Invoke(this, EventArgs.Empty);
        }

        if (conflictToRaise is not null)
        {
            ConflictDetected?.Invoke(this, conflictToRaise);
        }

        if (issueToRaise is not null)
        {
            FileIssueDetected?.Invoke(this, issueToRaise);
        }
    }

    private SaveResult SaveAsLocked(string newFilePath, bool overwrite)
    {
        var normalizedNewPath = PathNormalizer.NormalizeToHostPath(newFilePath);
        var result = _repository.SaveAs(normalizedNewPath, _currentProject, "GUI:SaveAs", overwrite);

        StopAndDisposeWatcherLocked();
        _sessionGeneration++;
        _undoStack.Clear();
        _redoStack.Clear();

        _currentFilePath = normalizedNewPath;
        ApplyCleanSaveResultLocked(result);
        AttachWatcherLocked(normalizedNewPath);

        return result;
    }

    private void ApplyCleanSaveResultLocked(SaveResult result)
    {
        _currentProject = result.SavedProject;
        _cleanProjectReference = result.SavedProject;
        _lastSyncedRevision = result.SavedProject.Revision;
        _lastKnownSha256 = result.ContentSha256;
        _hasUnsavedChanges = false;
        _pendingConflict = null;
        _pendingConflictDiskSha256 = null;
        _pendingFileIssue = null;
        _state = SyncState.Clean;
    }

    private bool IsSessionStillValidLocked(long startGeneration, string targetFilePath)
    {
        return !_disposed
            && _sessionGeneration == startGeneration
            && _currentFilePath is not null
            && IsSameProjectPath(targetFilePath, _currentFilePath);
    }

    private FileIssueInfo SetFileDeletedIssueLocked(
        string filePath,
        FileSyncEventKind eventKind,
        Guid? discoveredId,
        IReadOnlyList<HistoryEntryMetadata> history)
    {
        var action = eventKind == FileSyncEventKind.Renamed ? "renamed or moved" : "deleted";
        var issue = new FileIssueInfo(
            SyncState.FileDeleted,
            $"Project file '{filePath}' was {action} externally.",
            history,
            discoveredId);

        _pendingConflict = null;
        _pendingConflictDiskSha256 = null;
        _pendingFileIssue = issue;
        _state = SyncState.FileDeleted;
        return issue;
    }

    private FileIssueInfo SetFileCorruptedIssueLocked(
        string detailMessage,
        Guid? discoveredId,
        IReadOnlyList<HistoryEntryMetadata> history)
    {
        var issue = new FileIssueInfo(
            SyncState.FileCorrupted,
            detailMessage,
            history,
            discoveredId);

        _pendingConflict = null;
        _pendingConflictDiskSha256 = null;
        _pendingFileIssue = issue;
        _state = SyncState.FileCorrupted;
        return issue;
    }

    private (Guid? ProjectId, IReadOnlyList<HistoryEntryMetadata> Entries) DiscoverRecoverableHistory(
        string filePath,
        Guid preferredProjectId)
    {
        try
        {
            var discoveredIds = _repository.DiscoverHistoryProjectIds(filePath);
            if (discoveredIds.Count == 0)
            {
                return (null, Array.Empty<HistoryEntryMetadata>());
            }

            if (preferredProjectId != Guid.Empty && discoveredIds.Contains(preferredProjectId))
            {
                var currentEntries = _repository.ListHistoryByProjectId(filePath, preferredProjectId).Entries;
                return (preferredProjectId, currentEntries);
            }

            Guid? bestProjectId = discoveredIds[0];
            IReadOnlyList<HistoryEntryMetadata> bestEntries = Array.Empty<HistoryEntryMetadata>();

            foreach (var candidateId in discoveredIds)
            {
                var entries = _repository.ListHistoryByProjectId(filePath, candidateId).Entries;
                if (entries.Count == 0)
                {
                    continue;
                }

                if (bestEntries.Count == 0 ||
                    entries[0].Revision > bestEntries[0].Revision ||
                    (entries[0].Revision == bestEntries[0].Revision &&
                     entries[0].TimestampUtc > bestEntries[0].TimestampUtc))
                {
                    bestProjectId = candidateId;
                    bestEntries = entries;
                }
            }

            return (bestProjectId, bestEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Array.Empty<HistoryEntryMetadata>());
        }
    }

    private LoadResult LoadWithSharingAndPartialWriteRetry(string filePath)
    {
        for (var partialAttempt = 0; ; partialAttempt++)
        {
            try
            {
                return LoadWithSharingRetry(filePath);
            }
            catch (ProjectCorruptedException) when (partialAttempt < MaxPartialWriteRetries)
            {
                Thread.Sleep(PartialWriteRetryDelayMs);
            }
        }
    }

    private LoadResult LoadWithSharingRetry(string filePath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return _repository.Load(filePath);
            }
            catch (IOException ex) when (
                ex is not FileNotFoundException
                and not DirectoryNotFoundException
                and not ProjectCorruptedException
                && attempt < MaxFileReadRetries)
            {
                Thread.Sleep(FileReadRetryDelayMs);
            }
        }
    }

    private static byte[] ReadBytesWithSharingRetry(string filePath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var ms = new MemoryStream();
                fs.CopyTo(ms);
                return ms.ToArray();
            }
            catch (IOException ex) when (
                ex is not FileNotFoundException
                and not DirectoryNotFoundException
                && attempt < MaxFileReadRetries)
            {
                Thread.Sleep(FileReadRetryDelayMs);
            }
        }
    }

    private static string ComputeSha256Hex(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private void PushUndoLocked(PlaneProject snapshot)
    {
        _undoStack.AddLast(snapshot);
        while (_undoStack.Count > _maxUndoDepth)
        {
            _undoStack.RemoveFirst();
        }
    }

    private void AttachWatcherLocked(string normalizedFilePath)
    {
        var watcher = new ProjectFileSyncWatcher(normalizedFilePath, _debounceMs);
        watcher.FileChanged += OnWatcherFileChanged;
        _watcher = watcher;
        watcher.Start();
    }

    private void StopAndDisposeWatcherLocked()
    {
        if (_watcher is null)
        {
            return;
        }

        var watcher = _watcher;
        _watcher = null;
        watcher.FileChanged -= OnWatcherFileChanged;
        watcher.Dispose();
    }

    private void OnWatcherFileChanged(object? sender, FileSyncEvent ev)
    {
        long startGeneration;
        string? targetFilePath;
        Guid preferredProjectId;

        lock (_sessionGate)
        {
            if (_disposed || !ReferenceEquals(sender, _watcher) || _currentFilePath is null)
            {
                return;
            }

            startGeneration = _sessionGeneration;
            targetFilePath = _currentFilePath;
            preferredProjectId = _currentProject.ProjectId;
        }

        try
        {
            ProcessExternalFileEvent(ev);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CommitCorruptedIssueOutsideLock(startGeneration, targetFilePath, preferredProjectId, ex.Message);
        }
    }

    private static bool IsSameProjectPath(string candidatePath, string currentFilePath)
    {
        try
        {
            return string.Equals(
                PathNormalizer.ToCanonicalComparisonKey(candidatePath),
                PathNormalizer.ToCanonicalComparisonKey(currentFilePath),
                StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool TryValidateProject(PlaneProject project)
    {
        try
        {
            project.Validate();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}
