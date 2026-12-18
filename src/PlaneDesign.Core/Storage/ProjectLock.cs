using System.Collections.Concurrent;
using System.Diagnostics;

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

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InProcessLocks = new(StringComparer.Ordinal);

    private readonly SemaphoreSlim _semaphore;
    private readonly FileStream _lockFileStream;
    private int _disposed;

    public string LockName { get; }
    public bool WasAbandonedRecovered { get; }

    private ProjectLock(
        SemaphoreSlim semaphore,
        FileStream lockFileStream,
        string lockName,
        bool wasAbandonedRecovered)
    {
        _semaphore = semaphore;
        _lockFileStream = lockFileStream;
        LockName = lockName;
        WasAbandonedRecovered = wasAbandonedRecovered;
    }

    public static ProjectLock Acquire(string projectPath, TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(10);
        if (effectiveTimeout < TimeSpan.Zero && effectiveTimeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                "Lock timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        var normalizedPath = PathNormalizer.NormalizeToHostPath(projectPath);
        var key = PathNormalizer.ComputeLockKey(normalizedPath);
        var lockName = $"PlaneDesign_{key}";
        var lockFilePath = ResolveLockFilePath(normalizedPath, key);

        var semaphore = InProcessLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        var stopwatch = Stopwatch.StartNew();

        var semaphoreAcquired = semaphore.Wait(effectiveTimeout);
        if (!semaphoreAcquired)
        {
            throw new TimeoutException(
                $"Timed out after {effectiveTimeout.TotalSeconds:F1}s waiting for in-process project lock '{lockName}' on '{projectPath}'.");
        }

        FileStream? lockStream = null;
        try
        {
            lockStream = AcquireFileLockWithRetry(lockFilePath, lockName, projectPath, effectiveTimeout, stopwatch);
            return new ProjectLock(semaphore, lockStream, lockName, wasAbandonedRecovered: false);
        }
        catch
        {
            lockStream?.Dispose();
            semaphore.Release();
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
            _semaphore.Release();
        }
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

    private static FileStream AcquireFileLockWithRetry(
        string lockFilePath,
        string lockName,
        string originalProjectPath,
        TimeSpan totalTimeout,
        Stopwatch stopwatch)
    {
        var delayMs = InitialRetryDelayMs;

        while (true)
        {
            try
            {
                return new FileStream(
                    lockFilePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException)
            {
                if (totalTimeout != Timeout.InfiniteTimeSpan && stopwatch.Elapsed >= totalTimeout)
                {
                    throw new TimeoutException(
                        $"Timed out after {totalTimeout.TotalSeconds:F1}s waiting for project lock '{lockName}' on '{originalProjectPath}'.");
                }

                if (totalTimeout != Timeout.InfiniteTimeSpan)
                {
                    var remainingMs = (int)Math.Ceiling((totalTimeout - stopwatch.Elapsed).TotalMilliseconds);
                    if (remainingMs <= 0)
                    {
                        throw new TimeoutException(
                            $"Timed out after {totalTimeout.TotalSeconds:F1}s waiting for project lock '{lockName}' on '{originalProjectPath}'.");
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
}
