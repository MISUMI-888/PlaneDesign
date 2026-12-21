using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace PlaneDesign.Core.Storage;

/// <summary>
/// 正規化パス単位のプロセス内セマフォ + OS 共有ロックファイル (FileShare.None) による排他制御。
/// スレッドアフィニティを持たず、Windows GUI と WSL MCP サーバー間で同一ファイルをロックできる。
/// </summary>
public sealed class ProjectLock : IDisposable
{
    private const string HistoryDirectoryName = ".planedesign_history";
    private const string LockSubDirectoryName = ".locks";
    private const int InitialRetryDelayMs = 15;
    private const int MaxRetryDelayMs = 60;

    private static readonly ConcurrentDictionary<string, InProcessLockEntry> InProcessLocks = new(StringComparer.Ordinal);
    private static readonly object InProcessLocksGate = new();

    private readonly string _lockKey;
    private readonly InProcessLockEntry _entry;
    private readonly FileStream _lockFileStream;
    private int _disposed;

    public static TimeSpan DefaultStaleLockTimeout { get; } = TimeSpan.FromMinutes(5);

    public string LockName { get; }
    public bool WasAbandonedRecovered { get; }

    private ProjectLock(
        string lockKey,
        InProcessLockEntry entry,
        FileStream lockFileStream,
        string lockName,
        bool wasAbandonedRecovered)
    {
        _lockKey = lockKey;
        _entry = entry;
        _lockFileStream = lockFileStream;
        LockName = lockName;
        WasAbandonedRecovered = wasAbandonedRecovered;
    }

    public static ProjectLock Acquire(
        string projectPath,
        TimeSpan? timeout = null,
        TimeSpan? staleLockTimeout = null)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(10);
        if (effectiveTimeout < TimeSpan.Zero && effectiveTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                "Lock timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        var effectiveStaleTimeout = staleLockTimeout ?? DefaultStaleLockTimeout;
        if (effectiveStaleTimeout < TimeSpan.Zero && effectiveStaleTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(staleLockTimeout),
                staleLockTimeout,
                "Stale lock timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        var normalizedPath = PathNormalizer.NormalizeToHostPath(projectPath);
        var key = PathNormalizer.ComputeLockKey(normalizedPath);
        var lockName = $"PlaneDesign_{key}";
        var lockFilePath = ResolveLockFilePath(normalizedPath, key);

        var entry = AcquireInProcessEntry(key);
        var stopwatch = Stopwatch.StartNew();
        var semaphoreAcquired = false;
        try
        {
            semaphoreAcquired = entry.Semaphore.Wait(effectiveTimeout);
            if (!semaphoreAcquired)
            {
                throw new TimeoutException(
                    $"Timed out after {effectiveTimeout.TotalSeconds:F1}s waiting for in-process project lock '{lockName}' on '{projectPath}'.");
            }

            var acquisition = AcquireFileLockWithRetry(
                lockFilePath,
                lockName,
                projectPath,
                effectiveTimeout,
                stopwatch,
                effectiveStaleTimeout);

            var projectLock = new ProjectLock(
                key,
                entry,
                acquisition.Stream,
                lockName,
                acquisition.WasAbandonedRecovered);
            semaphoreAcquired = false;
            return projectLock;
        }
        catch
        {
            if (semaphoreAcquired)
            {
                entry.Semaphore.Release();
            }

            ReleaseInProcessEntry(key, entry);
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _lockFileStream.Dispose();
        }
        finally
        {
            try
            {
                _entry.Semaphore.Release();
            }
            finally
            {
                ReleaseInProcessEntry(_lockKey, _entry);
            }
        }
    }

    private static InProcessLockEntry AcquireInProcessEntry(string key)
    {
        lock (InProcessLocksGate)
        {
            if (!InProcessLocks.TryGetValue(key, out var existing))
            {
                existing = new InProcessLockEntry();
                InProcessLocks[key] = existing;
            }

            existing.RefCount++;
            return existing;
        }
    }

    private static void ReleaseInProcessEntry(string key, InProcessLockEntry entry)
    {
        SemaphoreSlim? semaphoreToDispose = null;
        lock (InProcessLocksGate)
        {
            entry.RefCount--;
            if (entry.RefCount <= 0)
            {
                InProcessLocks.TryRemove(key, out _);
                semaphoreToDispose = entry.Semaphore;
            }
        }

        semaphoreToDispose?.Dispose();
    }

    private static string ResolveLockFilePath(string normalizedProjectPath, string lockKey)
    {
        var projectDir = Path.GetDirectoryName(normalizedProjectPath);
        var lockDir = !string.IsNullOrEmpty(projectDir)
            ? Path.Combine(projectDir, HistoryDirectoryName, LockSubDirectoryName)
            : Path.Combine(Path.GetTempPath(), "PlaneDesignLocks");

        Directory.CreateDirectory(lockDir);
        return Path.Combine(lockDir, $"{lockKey}.lock");
    }

    private static LockFileAcquisition AcquireFileLockWithRetry(
        string lockFilePath,
        string lockName,
        string originalProjectPath,
        TimeSpan totalTimeout,
        Stopwatch stopwatch,
        TimeSpan staleLockTimeout)
    {
        var delayMs = InitialRetryDelayMs;

        while (true)
        {
            try
            {
                return AcquireFileLockOnce(lockFilePath, staleLockTimeout);
            }
            catch (IOException ex) when (IsLockContentionIOException(ex))
            {
                if (totalTimeout != Timeout.InfiniteTimeSpan && stopwatch.Elapsed >= totalTimeout)
                {
                    throw new TimeoutException(
                        $"Timed out after {totalTimeout.TotalSeconds:F1}s waiting for project lock '{lockName}' on '{originalProjectPath}'.",
                        ex);
                }

                if (totalTimeout != Timeout.InfiniteTimeSpan)
                {
                    var remainingMs = (int)Math.Ceiling((totalTimeout - stopwatch.Elapsed).TotalMilliseconds);
                    if (remainingMs <= 0)
                    {
                        throw new TimeoutException(
                            $"Timed out after {totalTimeout.TotalSeconds:F1}s waiting for project lock '{lockName}' on '{originalProjectPath}'.",
                            ex);
                    }

                    Thread.Sleep(Math.Min(delayMs, remainingMs));
                }
                else
                {
                    Thread.Sleep(delayMs);
                }

                delayMs = Math.Min(MaxRetryDelayMs, delayMs * 2);
            }
        }
    }

    private static LockFileAcquisition AcquireFileLockOnce(string lockFilePath, TimeSpan staleLockTimeout)
    {
        var existedBeforeOpen = File.Exists(lockFilePath);
        var stream = new FileStream(
            lockFilePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.None,
            bufferSize: 1,
            FileOptions.None);

        try
        {
            var now = DateTimeOffset.UtcNow;
            var wasAbandonedRecovered = false;
            if (existedBeforeOpen && staleLockTimeout != Timeout.InfiniteTimeSpan)
            {
                var lastWriteUtc = File.GetLastWriteTimeUtc(lockFilePath);
                if (lastWriteUtc != DateTime.MinValue && now.UtcDateTime - lastWriteUtc > staleLockTimeout)
                {
                    wasAbandonedRecovered = true;
                }
            }

            WriteLockLeaseStamp(stream, now);
            return new LockFileAcquisition(stream, wasAbandonedRecovered);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void WriteLockLeaseStamp(FileStream stream, DateTimeOffset timestampUtc)
    {
        var stamp = Encoding.UTF8.GetBytes(
            $"acquiredUtc={timestampUtc.UtcDateTime:O};pid={Environment.ProcessId}\n");
        stream.SetLength(0);
        stream.Position = 0;
        stream.Write(stamp, 0, stamp.Length);
        stream.Flush(flushToDisk: true);
    }

    private static bool IsLockContentionIOException(IOException ex)
    {
        var hresult = ex.HResult;
        return hresult == 32
            || hresult == 33
            || hresult == 11
            || hresult == 35
            || hresult == 16
            || hresult == unchecked((int)0x80070020)
            || hresult == unchecked((int)0x80070021)
            || hresult == unchecked((int)0x8007000B)
            || hresult == unchecked((int)0x80070023)
            || hresult == unchecked((int)0x80070010);
    }

    private sealed class InProcessLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private sealed record LockFileAcquisition(FileStream Stream, bool WasAbandonedRecovered);
}
