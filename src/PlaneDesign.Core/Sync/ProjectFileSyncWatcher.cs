using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Sync;

public enum FileSyncEventKind
{
    Modified,
    Deleted,
    Renamed,
    Error
}

public sealed record FileSyncEvent(
    FileSyncEventKind Kind,
    string FilePath,
    DateTimeOffset TimestampUtc,
    string? ErrorMessage = null);

/// <summary>
/// プロジェクトファイル専用のファイル監視・デバウンス・一時ファイル除外を担う。
/// </summary>
public sealed class ProjectFileSyncWatcher : IDisposable
{
    private readonly string _targetFilePath;
    private readonly string _directoryPath;
    private readonly string _targetFileName;
    private readonly int _debounceMs;
    private readonly StringComparison _pathComparison;
    private readonly object _gate = new();

    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private FileSyncEvent? _pendingEvent;
    private bool _isRunning;
    private bool _disposed;

    public ProjectFileSyncWatcher(string filePath, int debounceMs = 200)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("File path must not be empty.", nameof(filePath));
        }

        if (debounceMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceMs), debounceMs, "debounceMs must be >= 0.");
        }

        _targetFilePath = PathNormalizer.NormalizeToHostPath(filePath);
        _directoryPath = Path.GetDirectoryName(_targetFilePath)
            ?? throw new ArgumentException($"Could not determine directory for '{_targetFilePath}'.", nameof(filePath));
        _targetFileName = Path.GetFileName(_targetFilePath);
        if (string.IsNullOrEmpty(_targetFileName))
        {
            throw new ArgumentException($"Could not determine file name for '{_targetFilePath}'.", nameof(filePath));
        }

        _debounceMs = debounceMs;
        _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }

    public event EventHandler<FileSyncEvent>? FileChanged;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_isRunning)
            {
                return;
            }

            if (!Directory.Exists(_directoryPath))
            {
                throw new DirectoryNotFoundException($"Watch directory does not exist: '{_directoryPath}'.");
            }

            var watcher = new FileSystemWatcher(_directoryPath)
            {
                Filter = "*",
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName
                    | NotifyFilters.LastWrite
                    | NotifyFilters.Size
                    | NotifyFilters.CreationTime
            };

            watcher.Changed += OnWatcherChanged;
            watcher.Created += OnWatcherCreated;
            watcher.Deleted += OnWatcherDeleted;
            watcher.Renamed += OnWatcherRenamed;
            watcher.Error += OnWatcherError;

            _debounceTimer ??= new Timer(OnDebounceTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
            _watcher = watcher;
            _isRunning = true;
            watcher.EnableRaisingEvents = true;
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopLocked();

            if (_debounceTimer is not null)
            {
                try
                {
                    _debounceTimer.Dispose();
                }
                catch
                {
                    // Dispose 時は例外を送出しない
                }

                _debounceTimer = null;
            }
        }
    }

    private void StopLocked()
    {
        _isRunning = false;
        _pendingEvent = null;

        if (_debounceTimer is not null)
        {
            try
            {
                _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            catch
            {
                // タイマー停止時の競合は無視する
            }
        }

        if (_watcher is not null)
        {
            var watcher = _watcher;
            _watcher = null;

            try
            {
                watcher.EnableRaisingEvents = false;
            }
            catch
            {
                // 既に破棄済みまたは監視ディレクトリ消失時は無視する
            }

            watcher.Changed -= OnWatcherChanged;
            watcher.Created -= OnWatcherCreated;
            watcher.Deleted -= OnWatcherDeleted;
            watcher.Renamed -= OnWatcherRenamed;
            watcher.Error -= OnWatcherError;

            try
            {
                watcher.Dispose();
            }
            catch
            {
                // Dispose 時は例外を送出しない
            }
        }
    }

    private void OnWatcherChanged(object sender, FileSystemEventArgs e)
    {
        if (IsTargetEventPath(e.FullPath))
        {
            EnqueueEvent(FileSyncEventKind.Modified);
        }
    }

    private void OnWatcherCreated(object sender, FileSystemEventArgs e)
    {
        if (IsTargetEventPath(e.FullPath))
        {
            EnqueueEvent(FileSyncEventKind.Modified);
        }
    }

    private void OnWatcherDeleted(object sender, FileSystemEventArgs e)
    {
        if (IsTargetEventPath(e.FullPath))
        {
            EnqueueEvent(FileSyncEventKind.Deleted);
        }
    }

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        // File.Replace / File.Move による一時ファイルからのアトミック置換は Modified として扱う
        if (IsTargetEventPath(e.FullPath))
        {
            EnqueueEvent(FileSyncEventKind.Modified);
            return;
        }

        // 監視対象ファイルがリネームされた場合:
        // 一時/バックアップ名への退避 (File.Replace 等) は Deleted としてキューし、
        // デバウンス後に File.Exists で実在確認する（直後に新ファイルが配置されれば Modified に昇格）。
        if (IsTargetEventPath(e.OldFullPath))
        {
            EnqueueEvent(IsIgnoredPath(e.FullPath) ? FileSyncEventKind.Deleted : FileSyncEventKind.Renamed);
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed || !_isRunning)
            {
                return;
            }
        }

        var message = e.GetException()?.Message ?? "Unknown file watcher error.";
        TryRaiseFileChanged(new FileSyncEvent(FileSyncEventKind.Error, _targetFilePath, DateTimeOffset.UtcNow, message));
    }

    private void EnqueueEvent(FileSyncEventKind kind)
    {
        lock (_gate)
        {
            if (_disposed || !_isRunning)
            {
                return;
            }

            _pendingEvent = new FileSyncEvent(kind, _targetFilePath, DateTimeOffset.UtcNow);
            _debounceTimer?.Change(_debounceMs, Timeout.Infinite);
        }
    }

    private void OnDebounceTimerElapsed(object? state)
    {
        FileSyncEvent? ev;
        lock (_gate)
        {
            if (_disposed || !_isRunning || _pendingEvent is null)
            {
                return;
            }

            ev = _pendingEvent;
            _pendingEvent = null;
        }

        try
        {
            if (ev.Kind is FileSyncEventKind.Deleted or FileSyncEventKind.Renamed && File.Exists(_targetFilePath))
            {
                ev = ev with { Kind = FileSyncEventKind.Modified };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ev = new FileSyncEvent(FileSyncEventKind.Error, _targetFilePath, DateTimeOffset.UtcNow, ex.Message);
        }

        TryRaiseFileChanged(ev);
    }

    private void TryRaiseFileChanged(FileSyncEvent ev)
    {
        var handler = FileChanged;
        if (handler is null)
        {
            return;
        }

        try
        {
            handler.Invoke(this, ev);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ev.Kind == FileSyncEventKind.Error)
            {
                return;
            }

            try
            {
                handler.Invoke(
                    this,
                    new FileSyncEvent(FileSyncEventKind.Error, _targetFilePath, DateTimeOffset.UtcNow, ex.Message));
            }
            catch
            {
                // タイマー/ウォッチャコールバック境界からの未処理例外によるプロセス停止を防ぐ
            }
        }
        catch (ObjectDisposedException)
        {
            // Dispose 競合時のバックグラウンドスレッド停止を防ぐ
        }
    }

    private bool IsTargetEventPath(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath) || IsIgnoredPath(fullPath))
        {
            return false;
        }

        var fileName = Path.GetFileName(fullPath);
        if (!string.Equals(fileName, _targetFileName, _pathComparison))
        {
            return false;
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        return string.Equals(
            Path.TrimEndingDirectorySeparator(directory),
            Path.TrimEndingDirectorySeparator(_directoryPath),
            _pathComparison);
    }

    private static bool IsIgnoredPath(string fullPath)
    {
        var segments = fullPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            if (string.Equals(segment, ".planedesign_history", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segment, ".locks", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(fileName))
        {
            return true;
        }

        return fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith('~')
            || fileName.StartsWith('~');
    }
}
