using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Geometry;

/// <summary>
/// 三面図の投影およびビュー別編集拘束を扱う純粋関数群。
/// </summary>
public static class ViewProjection
{
    public static Point2D Project(Point3D point, ViewPlane view)
    {
        NumericGuards.EnsureFinite(point, nameof(point));
        return view switch
        {
            ViewPlane.TopXY => new Point2D(point.X, point.Y),
            ViewPlane.SideXZ => new Point2D(point.X, point.Z),
            ViewPlane.FrontYZ => new Point2D(point.Y, point.Z),
            _ => throw new ArgumentOutOfRangeException(nameof(view), view, "Unsupported view plane.")
        };
    }

    /// <summary>
    /// ビュー別編集拘束: 各ビューで許可された 2 軸のみを更新し、第 3 軸は必ず不変に保つ。
    /// </summary>
    public static Point3D ApplyViewDelta(Point3D point, ViewPlane view, double deltaU, double deltaV)
    {
        NumericGuards.EnsureFinite(point, nameof(point));
        NumericGuards.EnsureFinite(deltaU, nameof(deltaU));
        NumericGuards.EnsureFinite(deltaV, nameof(deltaV));

        return view switch
        {
            ViewPlane.TopXY => new Point3D(point.X + deltaU, point.Y + deltaV, point.Z),
            ViewPlane.SideXZ => new Point3D(point.X + deltaU, point.Y, point.Z + deltaV),
            ViewPlane.FrontYZ => new Point3D(point.X, point.Y + deltaU, point.Z + deltaV),
            _ => throw new ArgumentOutOfRangeException(nameof(view), view, "Unsupported view plane.")
        };
    }

    /// <summary>
    /// ビュー上の絶対座標を 3D 点へ反映する (第 3 軸は既存値を保持)。
    /// </summary>
    public static Point3D SetViewCoordinates(Point3D existing, ViewPlane view, Point2D viewCoords)
    {
        NumericGuards.EnsureFinite(existing, nameof(existing));
        NumericGuards.EnsureFinite(viewCoords, nameof(viewCoords));

        return view switch
        {
            ViewPlane.TopXY => new Point3D(viewCoords.X, viewCoords.Y, existing.Z),
            ViewPlane.SideXZ => new Point3D(viewCoords.X, existing.Y, viewCoords.Y),
            ViewPlane.FrontYZ => new Point3D(existing.X, viewCoords.X, viewCoords.Y),
            _ => throw new ArgumentOutOfRangeException(nameof(view), view, "Unsupported view plane.")
        };
    }

    /// <summary>
    /// 上面図で投影半スパンを編集した際、上反角 (deg) から展開半スパンを再計算する。
    /// </summary>
    public static double ComputeDevelopedHalfSpan(double projectedHalfSpanMm, double dihedralDeg)
    {
        NumericGuards.EnsureNonNegative(projectedHalfSpanMm, nameof(projectedHalfSpanMm));
        ValidateDihedralDeg(dihedralDeg);

        var cos = Math.Cos(dihedralDeg * Math.PI / 180.0);
        return projectedHalfSpanMm / cos;
    }

    /// <summary>
    /// 展開半スパンと上反角 (deg) から上面図の投影半スパンを算出する。
    /// </summary>
    public static double ComputeProjectedHalfSpan(double developedHalfSpanMm, double dihedralDeg)
    {
        NumericGuards.EnsureNonNegative(developedHalfSpanMm, nameof(developedHalfSpanMm));
        ValidateDihedralDeg(dihedralDeg);

        var cos = Math.Cos(dihedralDeg * Math.PI / 180.0);
        return developedHalfSpanMm * cos;
    }

    private static void ValidateDihedralDeg(double dihedralDeg)
    {
        NumericGuards.EnsureFinite(dihedralDeg, nameof(dihedralDeg));
        if (Math.Abs(dihedralDeg) >= 89.5)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dihedralDeg),
                dihedralDeg,
                "Dihedral angle must be within (-89.5, 89.5) degrees for span projection.");
        }
    }

    /// <summary>
    /// 実効角 (deg) = 取付角 (機首上げ正) - ねじり下げ (翼端前縁下げ正)。
    /// </summary>
    public static double ComputeEffectiveAngleDeg(double incidenceDeg, double washoutDeg)
    {
        NumericGuards.EnsureFinite(incidenceDeg, nameof(incidenceDeg));
        NumericGuards.EnsureFinite(washoutDeg, nameof(washoutDeg));
        return incidenceDeg - washoutDeg;
    }
}
