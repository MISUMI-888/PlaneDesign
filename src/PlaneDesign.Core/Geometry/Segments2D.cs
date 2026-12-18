using System.Text.Json.Serialization;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Geometry;

/// <summary>
/// 編集対象の 2D 幾何セグメント基底型。
/// 仕様に基づき、直線・円弧・3 次ベジェ曲線の 3 種に限定する。
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "segmentType")]
[JsonDerivedType(typeof(LineSegment2D), "line")]
[JsonDerivedType(typeof(ArcSegment2D), "arc")]
[JsonDerivedType(typeof(CubicBezierSegment2D), "cubic_bezier")]
public abstract record Segment2D
{
    public Guid Id { get; init; } = Guid.NewGuid();

    [JsonIgnore]
    public abstract Point2D StartPoint { get; }

    [JsonIgnore]
    public abstract Point2D EndPoint { get; }

    [JsonIgnore]
    public abstract Point2D MidPoint { get; }

    /// <summary>
    /// 弦誤差許容値 (mm) 以内で高精度ポリラインへ正規化する。
    /// 返却列は始点と終点を含む。
    /// </summary>
    public abstract IReadOnlyList<Point2D> Tessellate(double chordToleranceMm = 0.05);

    /// <summary>
    /// セグメントのパラメータ妥当性を検証する。
    /// </summary>
    public abstract void Validate();

    /// <summary>
    /// 始点・終点を新しい座標へ差し替えたコピーを返す。
    /// </summary>
    public abstract Segment2D WithEndpoints(Point2D newStart, Point2D newEnd);

    /// <summary>
    /// すべての制御点・端点が有限値かつ有効なセグメントをミラー反転する。
    /// </summary>
    public abstract Segment2D MirrorAcrossYAxis(double axisX = 0.0);

    public abstract Segment2D MirrorAcrossXAxis(double axisY = 0.0);
}

public sealed record LineSegment2D(Point2D Start, Point2D End) : Segment2D
{
    [JsonIgnore]
    public override Point2D StartPoint => Start;

    [JsonIgnore]
    public override Point2D EndPoint => End;

    [JsonIgnore]
    public override Point2D MidPoint => Start.MidpointTo(End);

    public double Length => Start.DistanceTo(End);

    public override IReadOnlyList<Point2D> Tessellate(double chordToleranceMm = 0.05)
    {
        NumericGuards.EnsurePositive(chordToleranceMm, nameof(chordToleranceMm));
        Validate();
        return [Start, End];
    }

    public override void Validate()
    {
        NumericGuards.EnsureFinite(Start, nameof(Start));
        NumericGuards.EnsureFinite(End, nameof(End));
    }

    public override Segment2D WithEndpoints(Point2D newStart, Point2D newEnd) =>
        this with { Start = newStart, End = newEnd };

    public override Segment2D MirrorAcrossYAxis(double axisX = 0.0) =>
        this with
        {
            Start = new Point2D(2.0 * axisX - Start.X, Start.Y),
            End = new Point2D(2.0 * axisX - End.X, End.Y)
        };

    public override Segment2D MirrorAcrossXAxis(double axisY = 0.0) =>
        this with
        {
            Start = new Point2D(Start.X, 2.0 * axisY - Start.Y),
            End = new Point2D(End.X, 2.0 * axisY - End.Y)
        };
}

/// <summary>
/// 円弧セグメント。角度はラジアン、反時計回りを正とする。
/// </summary>
public sealed record ArcSegment2D(
    Point2D Center,
    double Radius,
    double StartAngleRad,
    double SweepAngleRad) : Segment2D
{
    [JsonIgnore]
    public override Point2D StartPoint => PointAtAngle(StartAngleRad);

    [JsonIgnore]
    public override Point2D EndPoint => PointAtAngle(StartAngleRad + SweepAngleRad);

    [JsonIgnore]
    public override Point2D MidPoint => PointAtAngle(StartAngleRad + SweepAngleRad * 0.5);

    public double ArcLength => Radius * Math.Abs(SweepAngleRad);

    public Point2D PointAtAngle(double angleRad) =>
        new(Center.X + Radius * Math.Cos(angleRad), Center.Y + Radius * Math.Sin(angleRad));

    public override IReadOnlyList<Point2D> Tessellate(double chordToleranceMm = 0.05)
    {
        NumericGuards.EnsurePositive(chordToleranceMm, nameof(chordToleranceMm));
        Validate();

        var absSweep = Math.Abs(SweepAngleRad);
        if (absSweep < 1e-12)
        {
            return [StartPoint, EndPoint];
        }

        // 弦誤差 e = R * (1 - cos(dTheta / 2)) = 2 * R * sin^2(dTheta / 4) <= chordToleranceMm
        const int maxSegments = 65536;
        double maxStepAngle;
        if (chordToleranceMm >= Radius)
        {
            maxStepAngle = Math.PI * 0.25;
        }
        else
        {
            var halfStepAngle = 2.0 * Math.Asin(Math.Sqrt(Math.Clamp(0.5 * chordToleranceMm / Radius, 0.0, 1.0)));
            maxStepAngle = Math.Min(2.0 * halfStepAngle, Math.PI * 0.25);
        }

        var requiredDouble = maxStepAngle > 0.0
            ? Math.Ceiling(absSweep / maxStepAngle)
            : double.PositiveInfinity;

        int segments;
        if (requiredDouble > maxSegments)
        {
            var actualQuarterStep = absSweep / (4.0 * maxSegments);
            var sinQuarter = Math.Sin(actualQuarterStep);
            var actualChordError = 2.0 * Radius * sinQuarter * sinQuarter;
            if (actualChordError > chordToleranceMm)
            {
                throw new InvalidOperationException(
                    $"Arc tessellation requires {requiredDouble} segments to satisfy chordToleranceMm ({chordToleranceMm}), exceeding maximum of {maxSegments} (actual chord error: {actualChordError:G6} mm).");
            }
            segments = maxSegments;
        }
        else
        {
            segments = Math.Max(2, (int)requiredDouble);
        }

        var points = new List<Point2D>(segments + 1);
        for (var i = 0; i <= segments; i++)
        {
            var t = (double)i / segments;
            points.Add(PointAtAngle(StartAngleRad + SweepAngleRad * t));
        }

        return points;
    }

    public override void Validate()
    {
        NumericGuards.EnsureFinite(Center, nameof(Center));
        NumericGuards.EnsurePositive(Radius, nameof(Radius));
        NumericGuards.EnsureFinite(StartAngleRad, nameof(StartAngleRad));
        NumericGuards.EnsureFinite(SweepAngleRad, nameof(SweepAngleRad));
        if (Math.Abs(SweepAngleRad) > 2.0 * Math.PI + 1e-9)
        {
            throw new ArgumentOutOfRangeException(nameof(SweepAngleRad), SweepAngleRad, "SweepAngleRad must be within [-2π, 2π].");
        }
    }

    public override Segment2D WithEndpoints(Point2D newStart, Point2D newEnd)
    {
        Validate();
        NumericGuards.EnsureFinite(newStart, nameof(newStart));
        NumericGuards.EnsureFinite(newEnd, nameof(newEnd));

        var chordX = newEnd.X - newStart.X;
        var chordY = newEnd.Y - newStart.Y;
        var chordLen = Math.Sqrt(chordX * chordX + chordY * chordY);
        if (chordLen <= 1e-9)
        {
            throw new ArgumentException("Arc endpoints must not be degenerate (newStart.DistanceTo(newEnd) <= 1e-9).", nameof(newEnd));
        }

        if (Math.Abs(SweepAngleRad) <= 1e-12 || Math.Abs(SweepAngleRad) >= 2.0 * Math.PI - 1e-9)
        {
            throw new InvalidOperationException(
                $"Cannot update arc endpoints while preserving sweep angle {SweepAngleRad} rad.");
        }

        // 元の符号付きバルジ (tan(SweepAngleRad / 4)) を保持し、新弦の垂直二等分線上に中心を再配置する
        var bulge = Math.Tan(SweepAngleRad * 0.25);
        var cotHalf = (1.0 - bulge * bulge) / (2.0 * bulge);
        var mid = newStart.MidpointTo(newEnd);
        var nx = -chordY / chordLen;
        var ny = chordX / chordLen;
        var offset = 0.5 * chordLen * cotHalf;

        var newCenter = new Point2D(mid.X + offset * nx, mid.Y + offset * ny);
        var newRadius = (newCenter.DistanceTo(newStart) + newCenter.DistanceTo(newEnd)) * 0.5;
        if (!double.IsFinite(newRadius) || newRadius <= 1e-9)
        {
            throw new InvalidOperationException("Cannot update arc endpoints because recomputed arc radius would be zero or non-finite.");
        }

        var startAngle = Math.Atan2(newStart.Y - newCenter.Y, newStart.X - newCenter.X);
        var endAngle = Math.Atan2(newEnd.Y - newCenter.Y, newEnd.X - newCenter.X);
        var sweep = NormalizeSweepWithDirection(startAngle, endAngle, SweepAngleRad >= 0.0);

        return this with
        {
            Center = newCenter,
            Radius = newRadius,
            StartAngleRad = startAngle,
            SweepAngleRad = sweep
        };
    }

    public override Segment2D MirrorAcrossYAxis(double axisX = 0.0)
    {
        var mirroredCenter = new Point2D(2.0 * axisX - Center.X, Center.Y);
        var mirroredStart = Math.PI - StartAngleRad;
        var mirroredSweep = -SweepAngleRad;
        return this with
        {
            Center = mirroredCenter,
            StartAngleRad = NormalizeAngle(mirroredStart),
            SweepAngleRad = mirroredSweep
        };
    }

    public override Segment2D MirrorAcrossXAxis(double axisY = 0.0)
    {
        var mirroredCenter = new Point2D(Center.X, 2.0 * axisY - Center.Y);
        var mirroredStart = -StartAngleRad;
        var mirroredSweep = -SweepAngleRad;
        return this with
        {
            Center = mirroredCenter,
            StartAngleRad = NormalizeAngle(mirroredStart),
            SweepAngleRad = mirroredSweep
        };
    }

    private static double NormalizeAngle(double angle)
    {
        var result = angle % (2.0 * Math.PI);
        if (result <= -Math.PI) result += 2.0 * Math.PI;
        if (result > Math.PI) result -= 2.0 * Math.PI;
        return result;
    }

    private static double NormalizeSweepWithDirection(double startAngle, double endAngle, bool counterClockwise)
    {
        var delta = endAngle - startAngle;
        if (counterClockwise)
        {
            while (delta <= 0.0) delta += 2.0 * Math.PI;
            while (delta > 2.0 * Math.PI) delta -= 2.0 * Math.PI;
        }
        else
        {
            while (delta >= 0.0) delta -= 2.0 * Math.PI;
            while (delta < -2.0 * Math.PI) delta += 2.0 * Math.PI;
        }
        return delta;
    }
}

/// <summary>
/// 3 次ベジェ曲線セグメント。
/// </summary>
public sealed record CubicBezierSegment2D(
    Point2D P0,
    Point2D P1,
    Point2D P2,
    Point2D P3) : Segment2D
{
    [JsonIgnore]
    public override Point2D StartPoint => P0;

    [JsonIgnore]
    public override Point2D EndPoint => P3;

    [JsonIgnore]
    public override Point2D MidPoint => Evaluate(0.5);

    public Point2D Evaluate(double t)
    {
        var u = 1.0 - t;
        var tt = t * t;
        var uu = u * u;
        var uuu = uu * u;
        var ttt = tt * t;

        var x = uuu * P0.X + 3.0 * uu * t * P1.X + 3.0 * u * tt * P2.X + ttt * P3.X;
        var y = uuu * P0.Y + 3.0 * uu * t * P1.Y + 3.0 * u * tt * P2.Y + ttt * P3.Y;
        return new Point2D(x, y);
    }

    public override IReadOnlyList<Point2D> Tessellate(double chordToleranceMm = 0.05)
    {
        NumericGuards.EnsurePositive(chordToleranceMm, nameof(chordToleranceMm));
        Validate();

        var points = new List<Point2D> { P0 };
        Subdivide(P0, P1, P2, P3, chordToleranceMm, points, depth: 0, maxDepth: 16);
        return points;
    }

    public override void Validate()
    {
        NumericGuards.EnsureFinite(P0, nameof(P0));
        NumericGuards.EnsureFinite(P1, nameof(P1));
        NumericGuards.EnsureFinite(P2, nameof(P2));
        NumericGuards.EnsureFinite(P3, nameof(P3));
    }

    public override Segment2D WithEndpoints(Point2D newStart, Point2D newEnd) =>
        this with { P0 = newStart, P3 = newEnd };

    public override Segment2D MirrorAcrossYAxis(double axisX = 0.0) =>
        this with
        {
            P0 = new Point2D(2.0 * axisX - P0.X, P0.Y),
            P1 = new Point2D(2.0 * axisX - P1.X, P1.Y),
            P2 = new Point2D(2.0 * axisX - P2.X, P2.Y),
            P3 = new Point2D(2.0 * axisX - P3.X, P3.Y)
        };

    public override Segment2D MirrorAcrossXAxis(double axisY = 0.0) =>
        this with
        {
            P0 = new Point2D(P0.X, 2.0 * axisY - P0.Y),
            P1 = new Point2D(P1.X, 2.0 * axisY - P1.Y),
            P2 = new Point2D(P2.X, 2.0 * axisY - P2.Y),
            P3 = new Point2D(P3.X, 2.0 * axisY - P3.Y)
        };

    private static void Subdivide(
        Point2D p0, Point2D p1, Point2D p2, Point2D p3,
        double tolerance, List<Point2D> output, int depth, int maxDepth)
    {
        if (IsFlatEnough(p0, p1, p2, p3, tolerance))
        {
            output.Add(p3);
            return;
        }

        if (depth >= maxDepth)
        {
            throw new InvalidOperationException(
                $"Cubic Bezier tessellation exceeded maximum subdivision depth ({maxDepth}) without satisfying chordToleranceMm ({tolerance}).");
        }

        // De Casteljau 分割
        var p01 = p0.MidpointTo(p1);
        var p12 = p1.MidpointTo(p2);
        var p23 = p2.MidpointTo(p3);
        var p012 = p01.MidpointTo(p12);
        var p123 = p12.MidpointTo(p23);
        var p0123 = p012.MidpointTo(p123);

        Subdivide(p0, p01, p012, p0123, tolerance, output, depth + 1, maxDepth);
        Subdivide(p0123, p123, p23, p3, tolerance, output, depth + 1, maxDepth);
    }

    private static bool IsFlatEnough(Point2D p0, Point2D p1, Point2D p2, Point2D p3, double tolerance)
    {
        // 3 次ベジェ曲線の弦 P0-P3 からの最大逸脱上界:
        // max(|3*p1 - 2*p0 - p3|, |3*p2 - p0 - 2*p3|) <= 4 * tolerance (=> maxSq <= 16 * tolerance^2)
        var ux = 3.0 * p1.X - 2.0 * p0.X - p3.X;
        var uy = 3.0 * p1.Y - 2.0 * p0.Y - p3.Y;
        var vx = 3.0 * p2.X - p0.X - 2.0 * p3.X;
        var vy = 3.0 * p2.Y - p0.Y - 2.0 * p3.Y;

        var maxSq = Math.Max(ux * ux + uy * uy, vx * vx + vy * vy);
        var limit = 4.0 * tolerance;
        return maxSq <= limit * limit;
    }
}
