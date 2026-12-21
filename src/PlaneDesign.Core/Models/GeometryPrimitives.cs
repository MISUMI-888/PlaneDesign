using System.Text.Json.Serialization;

namespace PlaneDesign.Core.Models;

/// <summary>
/// 2D 座標 (単位: mm)。
/// </summary>
public readonly record struct Point2D(double X, double Y)
{
    [JsonIgnore]
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y);

    public double DistanceTo(Point2D other)
    {
        var dx = X - other.X;
        var dy = Y - other.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public Point2D MidpointTo(Point2D other) => new((X + other.X) * 0.5, (Y + other.Y) * 0.5);

    public static Point2D operator +(Point2D a, Point2D b) => new(a.X + b.X, a.Y + b.Y);
    public static Point2D operator -(Point2D a, Point2D b) => new(a.X - b.X, a.Y - b.Y);
    public static Point2D operator *(Point2D p, double scalar) => new(p.X * scalar, p.Y * scalar);
}

/// <summary>
/// 機体基準 3D 座標 (単位: mm)。
/// +X: 後方 (機首 -> 尾部), +Y: 右翼方向, +Z: 上方。
/// </summary>
public readonly record struct Point3D(double X, double Y, double Z)
{
    [JsonIgnore]
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);

    public static Point3D Zero => new(0.0, 0.0, 0.0);

    public static Point3D operator +(Point3D a, Point3D b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static Point3D operator -(Point3D a, Point3D b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
}

/// <summary>
/// 三面図の投影平面。各ビューで直接編集できる座標軸を規定する。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ViewPlane
{
    TopXY,
    SideXZ,
    FrontYZ
}

public static class NumericGuards
{
    public static void EnsureFinite(double value, string paramName)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be a finite number.");
        }
    }

    public static void EnsurePositive(double value, string paramName)
    {
        EnsureFinite(value, paramName);
        if (value <= 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be positive (> 0).");
        }
    }

    public static void EnsureNonNegative(double value, string paramName)
    {
        EnsureFinite(value, paramName);
        if (value < 0.0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"{paramName} must be non-negative (>= 0).");
        }
    }

    public static void EnsureFinite(Point2D point, string paramName)
    {
        if (!point.IsFinite)
        {
            throw new ArgumentOutOfRangeException(paramName, point, $"{paramName} must contain only finite coordinates.");
        }
    }

    public static void EnsureFinite(Point3D point, string paramName)
    {
        if (!point.IsFinite)
        {
            throw new ArgumentOutOfRangeException(paramName, point, $"{paramName} must contain only finite coordinates.");
        }
    }
}
