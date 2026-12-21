using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace PlaneDesign.Core.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AirfoilFormat
{
    Selig,
    Lednicer,
    Csv,
    Naca4
}

/// <summary>
/// プロジェクトファイル (.pdes.json) 内に埋め込まれる正規化済み翼型データ。
/// 座標は常に Selig 反時計回り (TE -> 上面 -> LE -> 下面 -> TE) で保持する。
/// </summary>
public sealed record AirfoilData
{
    public AirfoilData(
        Guid Id,
        string Name,
        AirfoilFormat OriginalFormat,
        IReadOnlyList<Point2D> Points,
        double TrailingEdgeGap,
        string? SourcePath = null)
    {
        this.Id = Id;
        this.Name = Name;
        this.OriginalFormat = OriginalFormat;
        _points = Points is null ? null! : ImmutableArray.CreateRange(Points);
        this.TrailingEdgeGap = TrailingEdgeGap;
        this.SourcePath = SourcePath;
    }

    public Guid Id { get; init; }
    public string Name { get; init; }
    public AirfoilFormat OriginalFormat { get; init; }

    private IReadOnlyList<Point2D> _points;
    public IReadOnlyList<Point2D> Points
    {
        get => _points;
        init => _points = value is null ? null! : ImmutableArray.CreateRange(value);
    }

    public double TrailingEdgeGap { get; init; }
    public string? SourcePath { get; init; }

    public void Validate()
    {
        if (Id == Guid.Empty)
        {
            throw new ArgumentException("Airfoil Id must not be empty.", nameof(Id));
        }

        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new ArgumentException("Airfoil name must not be empty.", nameof(Name));
        }

        if (!Enum.IsDefined(OriginalFormat))
        {
            throw new ArgumentOutOfRangeException(nameof(OriginalFormat), OriginalFormat, "Invalid AirfoilFormat value.");
        }

        if (Points is null || Points.Count < 4)
        {
            throw new ArgumentException("Airfoil must contain at least 4 points.", nameof(Points));
        }

        foreach (var p in Points)
        {
            NumericGuards.EnsureFinite(p, nameof(Points));
        }

        NumericGuards.EnsureNonNegative(TrailingEdgeGap, nameof(TrailingEdgeGap));

        if (AirfoilParser.ComputeSignedArea(Points) <= 0.0)
        {
            throw new ArgumentException(
                "Airfoil points must be ordered counter-clockwise (Selig CCW with positive signed area).",
                nameof(Points));
        }
    }
}

public sealed record AirfoilImportResult
{
    public AirfoilImportResult(AirfoilData Airfoil, IReadOnlyList<string> Warnings)
    {
        this.Airfoil = Airfoil;
        _warnings = Warnings is null ? null! : ImmutableArray.CreateRange(Warnings);
    }

    public AirfoilData Airfoil { get; init; }

    private IReadOnlyList<string> _warnings;
    public IReadOnlyList<string> Warnings
    {
        get => _warnings;
        init => _warnings = value is null ? null! : ImmutableArray.CreateRange(value);
    }
}

public static class AirfoilParser
{
    private const double DuplicatePointEpsilon = 1e-9;
    private const double ClosedGapEpsilon = 1e-6;

    /// <summary>
    /// .dat ファイル (Selig / Lednicer 自動判別) を読み込み、正規化済み Selig 反時計回り座標へ変換する。
    /// </summary>
    public static AirfoilImportResult ParseDat(
        string content,
        string? fallbackName = null,
        string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new FormatException("Airfoil .dat content is empty.");
        }

        var normalizedContent = content.TrimStart('\uFEFF');
        var rawLines = normalizedContent.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var warnings = new List<string>();

        var firstNonEmptyIdx = Array.FindIndex(rawLines, IsContentLine);
        if (firstNonEmptyIdx < 0)
        {
            throw new FormatException("Airfoil .dat content has no non-empty lines.");
        }

        string name;
        int dataStartIdx;

        if (TryParseTwoNumbers(rawLines[firstNonEmptyIdx], out _, out _))
        {
            name = string.IsNullOrWhiteSpace(fallbackName) ? "UnnamedAirfoil" : fallbackName.Trim();
            dataStartIdx = firstNonEmptyIdx;
        }
        else
        {
            name = rawLines[firstNonEmptyIdx].Trim();
            dataStartIdx = firstNonEmptyIdx + 1;
        }

        // 最初の数値行が Lednicer のカウント行 (例: 33. 33. や 65 65) かつ有効な座標ブロックが続くか判定
        var dataLines = rawLines.Skip(dataStartIdx).ToList();
        var firstDataLineIdx = dataLines.FindIndex(IsContentLine);
        if (firstDataLineIdx < 0)
        {
            throw new FormatException($"Airfoil '{name}' contains no coordinate data.");
        }

        if (TryParseTwoNumbers(dataLines[firstDataLineIdx], out var c1, out var c2)
            && IsLednicerCountPair(c1, c2))
        {
            var upperCount = (int)Math.Round(c1);
            var lowerCount = (int)Math.Round(c2);
            var coordLines = dataLines.Skip(firstDataLineIdx + 1).ToList();
            if (TryParseLednicerBlocks(coordLines, upperCount, lowerCount, warnings, out var lednicerPoints))
            {
                var normalized = NormalizeSeligContour(lednicerPoints, name, AirfoilFormat.Lednicer, sourcePath, warnings);
                return new AirfoilImportResult(normalized, warnings);
            }
        }

        // Selig 形式としてパース
        var seligPoints = ParsePointLines(dataLines, isCsv: false, name);
        var normalizedSelig = NormalizeSeligContour(seligPoints, name, AirfoilFormat.Selig, sourcePath, warnings);
        return new AirfoilImportResult(normalizedSelig, warnings);
    }

    /// <summary>
    /// .csv ファイル (x,y または x,y,z) を読み込み、正規化済み Selig 反時計回り座標へ変換する。
    /// </summary>
    public static AirfoilImportResult ParseCsv(
        string content,
        string name,
        string? sourcePath = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new FormatException("Airfoil .csv content is empty.");
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Airfoil name must not be empty.", nameof(name));
        }

        var normalizedContent = content.TrimStart('\uFEFF');
        var rawLines = normalizedContent.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var warnings = new List<string>();
        var points = ParsePointLines(rawLines, isCsv: true, name);
        var normalized = NormalizeSeligContour(points, name.Trim(), AirfoilFormat.Csv, sourcePath, warnings);
        return new AirfoilImportResult(normalized, warnings);
    }

    private static bool IsLednicerCountPair(double a, double b)
    {
        var aIsInt = Math.Abs(a - Math.Round(a)) < 1e-6;
        var bIsInt = Math.Abs(b - Math.Round(b)) < 1e-6;
        return aIsInt && bIsInt && a >= 2.0 && b >= 2.0 && a <= 10000.0 && b <= 10000.0;
    }

    private static bool IsContentLine(string line)
    {
        var trimmed = line.Trim();
        return !string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith('#');
    }

    private static bool TryParseLednicerBlocks(
        List<string> lines,
        int expectedUpper,
        int expectedLower,
        List<string> warnings,
        out List<Point2D> combinedPoints)
    {
        combinedPoints = [];
        var blocks = new List<List<Point2D>>();
        var current = new List<Point2D>();

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.StartsWith('#'))
            {
                continue;
            }

            if (string.IsNullOrEmpty(trimmed))
            {
                if (current.Count > 0)
                {
                    blocks.Add(current);
                    current = [];
                }
                continue;
            }

            if (!TryParseTwoNumbers(trimmed, out var x, out var y))
            {
                return false;
            }

            current.Add(new Point2D(x, y));
        }

        if (current.Count > 0)
        {
            blocks.Add(current);
        }

        List<Point2D> upper;
        List<Point2D> lower;

        if (blocks.Count >= 2)
        {
            if (blocks.Count > 2)
            {
                warnings.Add($"Lednicer 形式で 2 ブロックを超える {blocks.Count} ブロックが検出されました。先頭 2 ブロックのみを使用します。");
            }
            upper = blocks[0];
            lower = blocks[1];
        }
        else if (blocks.Count == 1 && blocks[0].Count >= expectedUpper + expectedLower)
        {
            upper = blocks[0].Take(expectedUpper).ToList();
            lower = blocks[0].Skip(expectedUpper).Take(expectedLower).ToList();
        }
        else
        {
            return false;
        }

        if (upper.Count != expectedUpper || lower.Count != expectedLower)
        {
            warnings.Add(
                $"Lednicer ヘッダの点数 ({expectedUpper}, {expectedLower}) と実データ点数 ({upper.Count}, {lower.Count}) が一致しません。実データ点数で変換します。");
        }

        // Lednicer は上面 (LE->TE) と下面 (LE->TE) の順。
        // Selig 反時計回りにするため、上面を反転 (TE->LE) し、下面 (LE->TE) を接続する。
        upper.Reverse();
        var combined = new List<Point2D>(upper.Count + lower.Count);
        combined.AddRange(upper);

        var startLowerIdx = 0;
        if (upper.Count > 0 && lower.Count > 0 && upper[^1].DistanceTo(lower[0]) <= DuplicatePointEpsilon)
        {
            startLowerIdx = 1;
        }

        for (var i = startLowerIdx; i < lower.Count; i++)
        {
            combined.Add(lower[i]);
        }

        combinedPoints = combined;
        return true;
    }

    private static List<Point2D> ParsePointLines(IEnumerable<string> lines, bool isCsv, string name)
    {
        var points = new List<Point2D>();
        var firstLine = true;

        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (isCsv)
            {
                var parts = trimmed.Split(',', StringSplitOptions.TrimEntries);
                if (firstLine && IsAlphabeticHeaderRow(parts))
                {
                    firstLine = false;
                    continue;
                }

                if (parts.Length < 2 || parts.Length > 3)
                {
                    throw new FormatException($"Invalid CSV line in airfoil '{name}': '{trimmed}'");
                }

                if (!TryParseFiniteDouble(parts[0], out var x) || !TryParseFiniteDouble(parts[1], out var y))
                {
                    throw new FormatException($"Non-numeric or non-finite coordinate in CSV airfoil '{name}': '{trimmed}'");
                }

                if (parts.Length == 3 && !TryParseFiniteDouble(parts[2], out _))
                {
                    throw new FormatException($"Non-numeric or non-finite Z value in CSV airfoil '{name}': '{trimmed}'");
                }

                firstLine = false;
                points.Add(new Point2D(x, y));
            }
            else
            {
                if (!TryParseTwoNumbers(trimmed, out var x, out var y))
                {
                    throw new FormatException($"Invalid coordinate line in airfoil '{name}': '{trimmed}'");
                }

                firstLine = false;
                points.Add(new Point2D(x, y));
            }
        }

        return points;
    }

    private static bool IsAlphabeticHeaderRow(string[] parts)
    {
        if (parts.Length < 2 || parts.Length > 3)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                return false;
            }

            if (part.Equals("NaN", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Infinity", StringComparison.OrdinalIgnoreCase)
                || part.Equals("+Infinity", StringComparison.OrdinalIgnoreCase)
                || part.Equals("-Infinity", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Inf", StringComparison.OrdinalIgnoreCase)
                || part.Equals("+Inf", StringComparison.OrdinalIgnoreCase)
                || part.Equals("-Inf", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!part.Any(char.IsLetter))
            {
                return false;
            }

            if (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                return false;
            }
        }

        return true;
    }

    private static AirfoilData NormalizeSeligContour(
        List<Point2D> rawPoints,
        string name,
        AirfoilFormat originalFormat,
        string? sourcePath,
        List<string> warnings)
    {
        if (rawPoints.Count < 4)
        {
            throw new FormatException($"Airfoil '{name}' must have at least 4 points, found {rawPoints.Count}.");
        }

        // 連続重複点を除去
        var deduped = new List<Point2D>(rawPoints.Count) { rawPoints[0] };
        var removedDuplicates = 0;
        for (var i = 1; i < rawPoints.Count; i++)
        {
            if (rawPoints[i].DistanceTo(deduped[^1]) <= DuplicatePointEpsilon)
            {
                removedDuplicates++;
                continue;
            }
            deduped.Add(rawPoints[i]);
        }

        if (removedDuplicates > 0)
        {
            warnings.Add($"連続重複点を {removedDuplicates} 点除去しました。");
        }

        if (deduped.Count < 4)
        {
            throw new FormatException($"Airfoil '{name}' has fewer than 4 unique points after deduplication.");
        }

        // 反時計回りチェック (Selig: TE -> 上面 -> LE -> 下面 -> TE は符号付き面積 > 0)
        var signedArea = ComputeSignedArea(deduped);
        if (Math.Abs(signedArea) <= 1e-12)
        {
            throw new FormatException($"Airfoil '{name}' has zero enclosed area (degenerate or collinear points).");
        }

        if (signedArea < 0.0)
        {
            deduped.Reverse();
            warnings.Add("翼型座標の点順序が時計回りだったため、Selig 反時計回りへ反転しました。");
        }

        var minX = deduped.Min(p => p.X);
        var maxX = deduped.Max(p => p.X);
        if (minX < -0.05 || maxX > 1.05)
        {
            warnings.Add(
                $"翼型の X 座標範囲 [{minX:F4}, {maxX:F4}] が正規化範囲 [0, 1] から大きく外れています。実寸 (mm) 等で入力されている可能性があります。");
        }

        // 後縁ギャップの算出と直線閉じ
        var teGap = deduped[0].DistanceTo(deduped[^1]);
        if (teGap > ClosedGapEpsilon)
        {
            deduped.Add(deduped[0]);
            warnings.Add($"後縁ギャップ ({teGap:F6}) を検出したため、始点と終点を直線で閉じました。");
        }

        return new AirfoilData(
            Id: Guid.NewGuid(),
            Name: name,
            OriginalFormat: originalFormat,
            Points: deduped,
            TrailingEdgeGap: teGap,
            SourcePath: sourcePath);
    }

    public static double ComputeSignedArea(IReadOnlyList<Point2D> points)
    {
        var sum = 0.0;
        for (var i = 0; i < points.Count; i++)
        {
            var p0 = points[i];
            var p1 = points[(i + 1) % points.Count];
            sum += p0.X * p1.Y - p1.X * p0.Y;
        }
        return sum * 0.5;
    }

    private static bool TryParseTwoNumbers(string line, out double first, out double second)
    {
        first = 0.0;
        second = 0.0;
        var hashIndex = line.IndexOf('#');
        var effective = hashIndex >= 0 ? line[..hashIndex] : line;
        var tokens = effective.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length != 2 && effective.Contains(','))
        {
            tokens = effective.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }
        if (tokens.Length != 2)
        {
            return false;
        }

        return TryParseFiniteDouble(tokens[0], out first)
            && TryParseFiniteDouble(tokens[1], out second);
    }

    private static bool TryParseFiniteDouble(string token, out double value)
    {
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value))
        {
            return true;
        }

        value = 0.0;
        return false;
    }
}
