using System.Text;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Export;

/// <summary>
/// 外部空力解析ツール（XFOIL / XFLR5 / flow5）向けに、
/// 日本語などの非 ASCII 識別子・ファイル名を安全な ASCII 文字列へ変換するヘルパー。
/// </summary>
public static class AeroAsciiSanitizer
{
    private static readonly HashSet<char> InvalidFileChars =
        [.. Path.GetInvalidFileNameChars(), '<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static bool ContainsNonAscii(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAscii(ch))
            {
                return true;
            }
        }

        return false;
    }

    public static string SanitizeIdentifier(string? rawName, string fallback, out bool wasSanitized)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            wasSanitized = false;
            return fallback;
        }

        var normalized = rawName.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var needsSanitize = false;
        foreach (var ch in normalized)
        {
            if (!char.IsAscii(ch) || char.IsControl(ch))
            {
                needsSanitize = true;
                break;
            }
        }

        if (!needsSanitize)
        {
            wasSanitized = false;
            return normalized;
        }

        var sb = new StringBuilder(normalized.Length);
        var hasAlphaNum = false;
        var pendingSeparator = false;
        char lastSeparator = '_';

        foreach (var ch in normalized)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                if (pendingSeparator && sb.Length > 0)
                {
                    sb.Append(lastSeparator);
                }

                sb.Append(ch);
                hasAlphaNum = true;
                pendingSeparator = false;
            }
            else if (ch is '-' or '_' or '.')
            {
                if (sb.Length > 0)
                {
                    if (!pendingSeparator || lastSeparator == ' ')
                    {
                        lastSeparator = ch;
                    }

                    pendingSeparator = true;
                }
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0 && !pendingSeparator)
                {
                    lastSeparator = ' ';
                    pendingSeparator = true;
                }
            }
            else
            {
                // 非 ASCII 文字やその他の記号・制御文字は区切りとして除去する
                if (sb.Length > 0 && !pendingSeparator)
                {
                    lastSeparator = '_';
                    pendingSeparator = true;
                }
            }
        }

        var cleaned = sb.ToString().Trim(' ', '_', '.');
        wasSanitized = true;
        return hasAlphaNum && cleaned.Length > 0 ? cleaned : fallback;
    }

    public static string SanitizeFileName(string? rawName, string fallback = "airfoil")
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return fallback;
        }

        var trimmed = rawName.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var sb = new StringBuilder(trimmed.Length);
        var lastWasUnderscore = false;

        foreach (var ch in trimmed)
        {
            if (char.IsAscii(ch)
                && !InvalidFileChars.Contains(ch)
                && !char.IsWhiteSpace(ch)
                && !char.IsControl(ch))
            {
                sb.Append(ch);
                lastWasUnderscore = false;
            }
            else if (!lastWasUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                lastWasUnderscore = true;
            }
        }

        var result = sb.ToString().Trim('_', '.');
        return string.IsNullOrEmpty(result) ? fallback : result;
    }

    public static string GetPartFallbackName(PartKind kind, PartRole role) =>
        kind switch
        {
            PartKind.Fuselage => "Fuselage",
            PartKind.MainWing => "MainWing",
            PartKind.HTail => "HTail",
            PartKind.VTail => "VTail",
            PartKind.VTailAngled => "VTail",
            PartKind.Canard => "Canard",
            _ => role switch
            {
                PartRole.Fuselage => "Fuselage",
                PartRole.MainWing => "MainWing",
                PartRole.HorizontalTail => "HTail",
                PartRole.VerticalTail => "VTail",
                PartRole.VTail => "VTail",
                PartRole.Canard => "Canard",
                _ => "Part"
            }
        };

    public static string MakeUnique(string baseName, ISet<string> usedNames)
    {
        var candidate = baseName;
        var suffix = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = $"{baseName}_{suffix}";
            suffix++;
        }

        return candidate;
    }
}
