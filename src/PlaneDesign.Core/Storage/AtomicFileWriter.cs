using System.Text;

namespace PlaneDesign.Core.Storage;

/// <summary>
/// 一時ファイル作成、Flush(flushToDisk: true)、および File.Replace（非対応時はリトライ付き File.Move）による
/// 原子的ファイル書き込みユーティリティ。
/// </summary>
public static class AtomicFileWriter
{
    private static readonly int[] ReplaceRetryDelaysMs = [20, 35, 50, 65, 80];
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static void WriteBytesAtomically(string targetPath, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(bytes);

        var fullPath = Path.GetFullPath(targetPath);
        var directory = EnsureParentDirectoryExists(fullPath);
        var fileName = Path.GetFileName(fullPath);
        var tempPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
        var replaceBackupPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.replace.bak");

        try
        {
            WriteTempFile(tempPath, bytes);

            if (File.Exists(fullPath))
            {
                ReplaceWithFallbackAndRetry(tempPath, fullPath, replaceBackupPath, allowMissingFallback: true);
            }
            else
            {
                MoveWithRetry(tempPath, fullPath, overwrite: true);
            }
        }
        finally
        {
            TryDeleteFile(replaceBackupPath);
            TryDeleteFile(tempPath);
        }
    }

    public static void WriteTextAtomically(string targetPath, string content, Encoding? encoding = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(content);

        var effectiveEncoding = encoding ?? Utf8NoBom;
        var bytes = effectiveEncoding.GetBytes(content);
        WriteBytesAtomically(targetPath, bytes);
    }

    internal static void WriteNewFileAtomically(string targetPath, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(bytes);

        var fullPath = Path.GetFullPath(targetPath);
        var directory = EnsureParentDirectoryExists(fullPath);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            WriteTempFile(tempPath, bytes);
            File.Move(tempPath, fullPath, overwrite: false);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    internal static void ReplaceExistingFileAtomically(string targetPath, byte[] bytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(bytes);

        var fullPath = Path.GetFullPath(targetPath);
        var directory = GetDirectoryOrThrow(fullPath);
        var fileName = Path.GetFileName(fullPath);
        var tempPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
        var replaceBackupPath = Path.Combine(directory, $".{fileName}.{Guid.NewGuid():N}.replace.bak");

        try
        {
            WriteTempFile(tempPath, bytes);
            ReplaceWithFallbackAndRetry(tempPath, fullPath, replaceBackupPath, allowMissingFallback: false);
        }
        finally
        {
            TryDeleteFile(replaceBackupPath);
            TryDeleteFile(tempPath);
        }
    }

    internal static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 一時ファイルの掃除失敗は本処理を妨げない
        }
    }

    private static void ReplaceWithFallbackAndRetry(
        string tempPath,
        string fullPath,
        string replaceBackupPath,
        bool allowMissingFallback)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Replace(tempPath, fullPath, replaceBackupPath, ignoreMetadataErrors: true);
                break;
            }
            catch (FileNotFoundException)
            {
                if (!allowMissingFallback)
                {
                    throw;
                }

                MoveWithRetry(tempPath, fullPath, overwrite: true);
                break;
            }
            catch (DirectoryNotFoundException)
            {
                throw;
            }
            catch (PlatformNotSupportedException)
            {
                if (!allowMissingFallback && !File.Exists(fullPath))
                {
                    throw new FileNotFoundException($"Project file not found: '{fullPath}'.", fullPath);
                }

                MoveWithRetry(tempPath, fullPath, overwrite: true);
                break;
            }
            catch (IOException) when (attempt < ReplaceRetryDelaysMs.Length)
            {
                Thread.Sleep(ReplaceRetryDelaysMs[attempt]);
            }
        }
    }

    private static void MoveWithRetry(string sourcePath, string destinationPath, bool overwrite)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(sourcePath, destinationPath, overwrite);
                break;
            }
            catch (IOException) when (attempt < ReplaceRetryDelaysMs.Length)
            {
                Thread.Sleep(ReplaceRetryDelaysMs[attempt]);
            }
        }
    }

    private static void WriteTempFile(string tempPath, byte[] bytes)
    {
        using var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    private static string GetDirectoryOrThrow(string fullPath)
    {
        return Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException($"Could not determine parent directory for '{fullPath}'.");
    }

    private static string EnsureParentDirectoryExists(string fullPath)
    {
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
        {
            return ".";
        }

        Directory.CreateDirectory(directory);
        return directory;
    }
}
