namespace PlaneDesign.Core.Models;

/// <summary>
/// NACA 4 桁翼型ジェネレータ。
/// コサイン分割および標準 NACA 4 桁厚み分布・キャンバー線から、
/// 正規化済み Selig 反時計回り座標 (TE -> 上面 -> LE -> 下面 -> TE) を生成する。
/// </summary>
public static class Naca4Generator
{
    private const double A0 = 0.2969;
    private const double A1 = -0.1260;
    private const double A2 = -0.3516;
    private const double A3 = 0.2843;
    private const double A4Closed = -0.1036;
    private const double A4Open = -0.1015;

    public static AirfoilData Generate(
        string fourDigitCode,
        int pointsPerSurface = 60,
        bool closedTrailingEdge = true)
    {
        if (string.IsNullOrEmpty(fourDigitCode) || fourDigitCode.Length != 4)
        {
            throw new ArgumentException(
                "NACA 4-digit code must be exactly 4 ASCII digits (e.g. \"2412\").",
                nameof(fourDigitCode));
        }

        for (var i = 0; i < 4; i++)
        {
            if (!char.IsAsciiDigit(fourDigitCode[i]))
            {
                throw new ArgumentException(
                    $"NACA 4-digit code '{fourDigitCode}' must contain only ASCII digits '0'-'9'.",
                    nameof(fourDigitCode));
            }
        }

        if (pointsPerSurface < 10)
        {
            throw new ArgumentOutOfRangeException(
                nameof(pointsPerSurface),
                pointsPerSurface,
                "pointsPerSurface must be >= 10.");
        }

        var d1 = fourDigitCode[0] - '0';
        var d2 = fourDigitCode[1] - '0';
        var d3 = fourDigitCode[2] - '0';
        var d4 = fourDigitCode[3] - '0';

        var m = d1 / 100.0;
        var p = d2 / 10.0;
        var t = (d3 * 10 + d4) / 100.0;

        if (t <= 0.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(fourDigitCode),
                fourDigitCode,
                $"NACA 4-digit thickness ratio must be positive (> 0), got '{fourDigitCode}'.");
        }

        if (d1 == 0 && d2 != 0)
        {
            throw new ArgumentException(
                $"NACA 4-digit camber position must be 0 when camber is 0, got '{fourDigitCode}'.",
                nameof(fourDigitCode));
        }

        if (m > 0.0 && p <= 0.0)
        {
            throw new ArgumentException(
                $"NACA 4-digit camber position must be > 0 when camber is non-zero, got '{fourDigitCode}'.",
                nameof(fourDigitCode));
        }

        var a4 = closedTrailingEdge ? A4Closed : A4Open;
        var upper = new Point2D[pointsPerSurface];
        var lower = new Point2D[pointsPerSurface];

        for (var i = 0; i < pointsPerSurface; i++)
        {
            var beta = Math.PI * i / (pointsPerSurface - 1);
            var x = 0.5 * (1.0 - Math.Cos(beta));

            var yt = (closedTrailingEdge && i == pointsPerSurface - 1)
                ? 0.0
                : 5.0 * t * (
                    A0 * Math.Sqrt(x)
                    + A1 * x
                    + A2 * x * x
                    + A3 * x * x * x
                    + a4 * x * x * x * x);

            double yc;
            double dycDx;
            if (m == 0.0)
            {
                yc = 0.0;
                dycDx = 0.0;
            }
            else if (x < p)
            {
                yc = (m / (p * p)) * (2.0 * p * x - x * x);
                dycDx = (2.0 * m / (p * p)) * (p - x);
            }
            else
            {
                var oneMinusP = 1.0 - p;
                var denom = oneMinusP * oneMinusP;
                yc = (m / denom) * ((1.0 - 2.0 * p) + 2.0 * p * x - x * x);
                dycDx = (2.0 * m / denom) * (p - x);
            }

            var theta = Math.Atan(dycDx);
            var sinTheta = Math.Sin(theta);
            var cosTheta = Math.Cos(theta);

            upper[i] = new Point2D(x - yt * sinTheta, yc + yt * cosTheta);
            lower[i] = new Point2D(x + yt * sinTheta, yc - yt * cosTheta);
        }

        // Selig 反時計回り順: TE -> 上面 (TE->LE) -> LE (重複なし) -> 下面 (LE->TE) -> TE
        var points = new List<Point2D>(pointsPerSurface * 2 - 1);
        for (var i = pointsPerSurface - 1; i >= 0; i--)
        {
            points.Add(upper[i]);
        }

        for (var i = 1; i < pointsPerSurface; i++)
        {
            points.Add(lower[i]);
        }

        var trailingEdgeGap = points[0].DistanceTo(points[^1]);
        var airfoil = new AirfoilData(
            Id: Guid.NewGuid(),
            Name: $"NACA {fourDigitCode}",
            OriginalFormat: AirfoilFormat.Naca4,
            Points: points.AsReadOnly(),
            TrailingEdgeGap: trailingEdgeGap,
            SourcePath: null);

        airfoil.Validate();
        return airfoil;
    }
}
