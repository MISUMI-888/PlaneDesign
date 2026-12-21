using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PlaneDesign.Core.Storage;

/// <summary>
/// Windows (C:\...) と WSL (/mnt/c/...) の双方向パス正規化、許可ルート検証、ロックキー生成を担う。
/// </summary>
public static partial class PathNormalizer
{
    private const int MaxSymlinkResolutionDepth = 32;

    [GeneratedRegex(@"^/mnt/([a-zA-Z])(?:/(.*))?$")]
    private static partial Regex WslMountRegex();

    [GeneratedRegex(@"^([a-zA-Z]):[\\/](.*)$")]
    private static partial Regex WindowsDriveRegex();

    /// <summary>
    /// 実行 OS (Windows / Linux) に合わせてパスを正規化し、完全パスを返す。
    /// </summary>
    public static string NormalizeToHostPath(string path, bool? forceWindowsTarget = null)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path must not be empty.", nameof(path));
        }

        var trimmed = StripExtendedPrefix(path.Trim());
        // /mnt/<drive>/.. のようなトラバーサルがドライブ変換で c:/.. へ化けるのを防ぐため、
        // ルート付きパスのドットセグメントを先に畳み込む。
        var preCollapsed = CollapseLeadingRootedPath(trimmed);
        var isWindows = forceWindowsTarget ?? OperatingSystem.IsWindows();
        var isHostOs = isWindows == OperatingSystem.IsWindows();

        string converted;
        if (isWindows)
        {
            var wslMatch = WslMountRegex().Match(preCollapsed);
            if (wslMatch.Success)
            {
                var drive = char.ToUpperInvariant(wslMatch.Groups[1].Value[0]);
                var rest = wslMatch.Groups[2].Value.Replace('/', '\\');
                converted = string.IsNullOrEmpty(rest) ? $"{drive}:\\" : $"{drive}:\\{rest}";
            }
            else
            {
                converted = preCollapsed.Replace('/', '\\');
            }

            if (!isHostOs)
            {
                return CollapseDotSegments(converted, '\\');
            }
        }
        else
        {
            var winMatch = WindowsDriveRegex().Match(preCollapsed);
            if (winMatch.Success)
            {
                var drive = char.ToLowerInvariant(winMatch.Groups[1].Value[0]);
                var rest = winMatch.Groups[2].Value.Replace('\\', '/');
                converted = string.IsNullOrEmpty(rest) ? $"/mnt/{drive}" : $"/mnt/{drive}/{rest}";
            }
            else
            {
                converted = preCollapsed.Replace('\\', '/');
            }

            if (!isHostOs)
            {
                return CollapseDotSegments(converted, '/');
            }
        }

        var full = StripExtendedPrefix(Path.GetFullPath(converted));
        return ResolveSymlinksAndReattach(full);
    }

    /// <summary>
    /// Windows / WSL どちらの表記でも同一ファイルに対して同じ比較キーを返す。
    /// </summary>
    public static string ToCanonicalComparisonKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path must not be empty.", nameof(path));
        }

        var hostPath = NormalizeToHostPath(path);
        return ToCanonicalComparisonKeyIfDrive(hostPath);
    }

    /// <summary>
    /// 指定パスが許可ルートディレクトリ配下にあることを検証する。
    /// </summary>
    public static string EnsureWithinAllowedRoot(string path, string allowedRoot)
    {
        return ResolveRealPathWithinAllowedRoot(path, allowedRoot);
    }

    /// <summary>
    /// 許可ルート内の実パスを解決して検証する。
    /// 対象や親ディレクトリが未作成の場合は、存在する最も深い祖先まで遡って
    /// シンボリックリンク (ResolveLinkTarget) を解決し、未作成部分を付加したパスを返す。
    /// 解決結果が許可ルート外を指す場合は PathAccessDeniedException を投げる。
    /// </summary>
    public static string ResolveRealPathWithinAllowedRoot(string path, string allowedRoot)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Path must not be empty.", nameof(path));
        }

        if (string.IsNullOrWhiteSpace(allowedRoot))
        {
            throw new ArgumentException("Allowed root must not be empty.", nameof(allowedRoot));
        }

        var normalizedPath = NormalizeToHostPath(path);
        var normalizedRoot = NormalizeToHostPath(allowedRoot);

        var resolvedPath = ResolveRealPathByAncestorWalk(normalizedPath);
        var resolvedRoot = ResolveRealPathByAncestorWalk(normalizedRoot);

        var targetKey = ToCanonicalComparisonKey(resolvedPath);
        var rootKey = ToCanonicalComparisonKey(resolvedRoot).TrimEnd('/');

        var isExact = string.Equals(targetKey.TrimEnd('/'), rootKey, StringComparison.Ordinal);
        var isChild = targetKey.StartsWith(rootKey + "/", StringComparison.Ordinal);

        if (!isExact && !isChild)
        {
            throw new PathAccessDeniedException(path, allowedRoot);
        }

        return resolvedPath;
    }

    /// <summary>
    /// 読み取り対象パスを許可ルート境界内で検証し、実パスを返す。
    /// ファイルの存在確認自体は呼び出し側で行う。
    /// </summary>
    public static string ResolveAndValidateForRead(string path, string allowedRoot)
    {
        return ResolveRealPathWithinAllowedRoot(path, allowedRoot);
    }

    /// <summary>
    /// 書き込み対象パスを許可ルート境界内で検証し、実パスを返す。
    /// 未作成のファイルや親ディレクトリは、存在する祖先のシンボリックリンク解決結果に付加して返す。
    /// </summary>
    public static string ResolveAndValidateForWrite(string path, string allowedRoot)
    {
        return ResolveRealPathWithinAllowedRoot(path, allowedRoot);
    }

    /// <summary>
    /// 正規化パスキーから決定論的なロック用ハッシュ (32 hex) を生成する。
    /// </summary>
    public static string ComputeLockKey(string path)
    {
        var key = ToCanonicalComparisonKey(path);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private static string StripExtendedPrefix(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"//?/UNC/", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        if (path.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"//?/", StringComparison.OrdinalIgnoreCase))
        {
            return path[4..];
        }

        return path;
    }

    private static string CollapseLeadingRootedPath(string path)
    {
        if (WindowsDriveRegex().IsMatch(path))
        {
            return CollapseDotSegments(path, '\\');
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
        {
            return CollapseUncPath(path);
        }

        if (path.StartsWith('/') || path.StartsWith('\\'))
        {
            var collapsed = CollapseForwardSlashRelative(path.Replace('\\', '/'));
            return string.IsNullOrEmpty(collapsed) ? "/" : $"/{collapsed}";
        }

        return path;
    }

    private static string CollapseUncPath(string path)
    {
        var forward = path.Replace('\\', '/').TrimStart('/');
        var parts = forward.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return path;
        }

        var server = parts[0];
        var share = parts[1];
        var rest = CollapseForwardSlashRelative(string.Join('/', parts.Skip(2)));
        return string.IsNullOrEmpty(rest)
            ? $@"\\{server}\{share}"
            : $@"\\{server}\{share}\{rest.Replace('/', '\\')}";
    }

    private static string ResolveSymlinksAndReattach(string fullPath)
    {
        var currentPath = StripExtendedPrefix(fullPath);

        for (var depth = 0; depth < MaxSymlinkResolutionDepth; depth++)
        {
            var root = Path.GetPathRoot(currentPath);
            if (string.IsNullOrEmpty(root))
            {
                return currentPath;
            }

            var remainder = currentPath[root.Length..];
            var segments = remainder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0)
            {
                return currentPath;
            }

            var built = root;
            var redirected = false;

            for (var i = 0; i < segments.Length; i++)
            {
                var candidate = Path.Combine(built, segments[i]);
                var resolvedTarget = TryResolveSingleEntryTarget(candidate, out var entryExistsOrIsLink);
                if (!entryExistsOrIsLink)
                {
                    for (var j = i; j < segments.Length; j++)
                    {
                        built = Path.Combine(built, segments[j]);
                    }
                    return StripExtendedPrefix(built);
                }

                if (resolvedTarget is not null)
                {
                    var nextPath = resolvedTarget;
                    for (var j = i + 1; j < segments.Length; j++)
                    {
                        nextPath = Path.Combine(nextPath, segments[j]);
                    }

                    currentPath = StripExtendedPrefix(Path.GetFullPath(nextPath));
                    redirected = true;
                    break;
                }

                built = candidate;
            }

            if (!redirected)
            {
                return StripExtendedPrefix(built);
            }
        }

        throw new IOException(
            $"Exceeded maximum symbolic link resolution depth ({MaxSymlinkResolutionDepth}) for path '{fullPath}'.");
    }

    private static string ResolveRealPathByAncestorWalk(string normalizedHostPath)
    {
        var fullPath = StripExtendedPrefix(Path.GetFullPath(normalizedHostPath));

        for (var depth = 0; depth < MaxSymlinkResolutionDepth; depth++)
        {
            var pendingSegments = new Stack<string>();
            var probe = fullPath;
            var redirected = false;

            while (true)
            {
                var linkTarget = TryResolveSingleEntryTarget(probe, out var entryExistsOrIsLink);
                if (entryExistsOrIsLink && linkTarget is not null)
                {
                    var rebuilt = linkTarget;
                    while (pendingSegments.Count > 0)
                    {
                        rebuilt = Path.Combine(rebuilt, pendingSegments.Pop());
                    }

                    fullPath = StripExtendedPrefix(Path.GetFullPath(rebuilt));
                    redirected = true;
                    break;
                }

                if (entryExistsOrIsLink)
                {
                    var rebuilt = probe;
                    while (pendingSegments.Count > 0)
                    {
                        rebuilt = Path.Combine(rebuilt, pendingSegments.Pop());
                    }

                    return StripExtendedPrefix(Path.GetFullPath(rebuilt));
                }

                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal))
                {
                    var rebuilt = probe;
                    while (pendingSegments.Count > 0)
                    {
                        rebuilt = Path.Combine(rebuilt, pendingSegments.Pop());
                    }

                    return StripExtendedPrefix(Path.GetFullPath(rebuilt));
                }

                pendingSegments.Push(Path.GetFileName(probe));
                probe = parent;
            }

            if (!redirected)
            {
                return fullPath;
            }
        }

        throw new IOException(
            $"Exceeded maximum symbolic link resolution depth ({MaxSymlinkResolutionDepth}) for path '{normalizedHostPath}'.");
    }

    private static string? TryResolveSingleEntryTarget(string candidate, out bool entryExistsOrIsLink)
    {
        if (Directory.Exists(candidate))
        {
            entryExistsOrIsLink = true;
            var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            return target is null ? null : StripExtendedPrefix(Path.GetFullPath(target.FullName));
        }

        if (File.Exists(candidate))
        {
            entryExistsOrIsLink = true;
            var target = new FileInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
            return target is null ? null : StripExtendedPrefix(Path.GetFullPath(target.FullName));
        }

        // Dangling symlink の場合は Exists が false になるため LinkTarget を確認する
        var fileInfo = new FileInfo(candidate);
        if (fileInfo.LinkTarget is not null)
        {
            entryExistsOrIsLink = true;
            try
            {
                var target = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null)
                {
                    return StripExtendedPrefix(Path.GetFullPath(target.FullName));
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // ターゲット不在時は LinkTarget を親ディレクトリ基準で展開する
            }

            var parent = Path.GetDirectoryName(candidate) ?? Path.GetPathRoot(candidate) ?? string.Empty;
            return StripExtendedPrefix(Path.GetFullPath(fileInfo.LinkTarget, parent));
        }

        entryExistsOrIsLink = false;
        return null;
    }

    private static string ToCanonicalComparisonKeyIfDrive(string fullPath)
    {
        var stripped = StripExtendedPrefix(fullPath);

        var wslMatch = WslMountRegex().Match(stripped);
        if (wslMatch.Success)
        {
            var drive = char.ToLowerInvariant(wslMatch.Groups[1].Value[0]);
            var rest = CollapseForwardSlashRelative(wslMatch.Groups[2].Value);
            return string.IsNullOrEmpty(rest) ? $"{drive}:/" : $"{drive}:/{rest.ToLowerInvariant()}";
        }

        var winMatch = WindowsDriveRegex().Match(stripped);
        if (winMatch.Success)
        {
            var drive = char.ToLowerInvariant(winMatch.Groups[1].Value[0]);
            var rest = CollapseForwardSlashRelative(winMatch.Groups[2].Value.Replace('\\', '/'));
            return string.IsNullOrEmpty(rest) ? $"{drive}:/" : $"{drive}:/{rest.ToLowerInvariant()}";
        }

        return stripped.Replace('\\', '/').TrimEnd('/');
    }

    private static string CollapseForwardSlashRelative(string relativePath)
    {
        var segments = new Stack<string>();
        foreach (var raw in relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw == ".")
            {
                continue;
            }
            if (raw == "..")
            {
                if (segments.Count > 0)
                {
                    segments.Pop();
                }
                continue;
            }
            segments.Push(raw);
        }

        return string.Join('/', segments.Reverse());
    }

    private static string CollapseDotSegments(string path, char separator)
    {
        var winMatch = WindowsDriveRegex().Match(path);
        if (winMatch.Success)
        {
            var drive = char.ToUpperInvariant(winMatch.Groups[1].Value[0]);
            var rest = CollapseForwardSlashRelative(winMatch.Groups[2].Value.Replace('\\', '/'));
            return string.IsNullOrEmpty(rest)
                ? $"{drive}:{separator}"
                : $"{drive}:{separator}{rest.Replace('/', separator)}";
        }

        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
        {
            var unc = CollapseUncPath(path);
            return separator == '/' ? unc.Replace('\\', '/') : unc;
        }

        var isRooted = path.StartsWith('/') || path.StartsWith('\\');
        var collapsed = CollapseForwardSlashRelative(path.Replace('\\', '/'));
        if (separator == '\\')
        {
            collapsed = collapsed.Replace('/', '\\');
        }
        return isRooted ? $"{separator}{collapsed}" : collapsed;
    }
}
