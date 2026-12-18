using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Geometry;

public enum SnapKind
{
    None,
    Grid,
    Endpoint,
    Midpoint
}

public sealed record SnapOptions(
    bool EnableGrid = true,
    double GridSizeMm = 1.0,
    bool EnableEndpoint = true,
    bool EnableMidpoint = true,
    double SnapRadiusMm = 2.0);

public sealed record SnapResult(
    Point2D Point,
    SnapKind Kind,
    Guid? SourceSegmentId = null);

public static class SnapEngine
{
    /// <summary>
    /// 優先順位 (端点 > 中点 > グリッド) に従ってカーソル座標をスナップする。
    /// </summary>
    public static SnapResult SnapPoint(
        Point2D cursor,
        SnapOptions options,
        IReadOnlyList<Segment2D> segments)
    {
        NumericGuards.EnsureFinite(cursor, nameof(cursor));
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(segments);
        NumericGuards.EnsureNonNegative(options.SnapRadiusMm, nameof(options.SnapRadiusMm));

        if (options.EnableEndpoint && segments.Count > 0)
        {
            var bestDist = double.PositiveInfinity;
            Point2D? bestPoint = null;
            Guid? bestSegId = null;

            foreach (var seg in segments)
            {
                var dStart = cursor.DistanceTo(seg.StartPoint);
                if (dStart <= options.SnapRadiusMm && dStart < bestDist)
                {
                    bestDist = dStart;
                    bestPoint = seg.StartPoint;
                    bestSegId = seg.Id;
                }

                var dEnd = cursor.DistanceTo(seg.EndPoint);
                if (dEnd <= options.SnapRadiusMm && dEnd < bestDist)
                {
                    bestDist = dEnd;
                    bestPoint = seg.EndPoint;
                    bestSegId = seg.Id;
                }
            }

            if (bestPoint.HasValue)
            {
                return new SnapResult(bestPoint.Value, SnapKind.Endpoint, bestSegId);
            }
        }

        if (options.EnableMidpoint && segments.Count > 0)
        {
            var bestDist = double.PositiveInfinity;
            Point2D? bestPoint = null;
            Guid? bestSegId = null;

            foreach (var seg in segments)
            {
                var mid = seg.MidPoint;
                var dMid = cursor.DistanceTo(mid);
                if (dMid <= options.SnapRadiusMm && dMid < bestDist)
                {
                    bestDist = dMid;
                    bestPoint = mid;
                    bestSegId = seg.Id;
                }
            }

            if (bestPoint.HasValue)
            {
                return new SnapResult(bestPoint.Value, SnapKind.Midpoint, bestSegId);
            }
        }

        if (options.EnableGrid)
        {
            NumericGuards.EnsurePositive(options.GridSizeMm, nameof(options.GridSizeMm));
            var gx = cursor.X / options.GridSizeMm;
            var gy = cursor.Y / options.GridSizeMm;
            if (!double.IsFinite(gx) || !double.IsFinite(gy))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    options.GridSizeMm,
                    "GridSizeMm is too small relative to cursor coordinates and caused floating-point overflow.");
            }

            var snapped = new Point2D(
                Math.Round(gx, MidpointRounding.AwayFromZero) * options.GridSizeMm,
                Math.Round(gy, MidpointRounding.AwayFromZero) * options.GridSizeMm);
            if (!snapped.IsFinite)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    options.GridSizeMm,
                    "Grid snapping produced non-finite coordinates.");
            }

            return new SnapResult(snapped, SnapKind.Grid);
        }

        return new SnapResult(cursor, SnapKind.None);
    }

    public static IReadOnlyList<Segment2D> MirrorSegmentsAcrossYAxis(
        IReadOnlyList<Segment2D> segments,
        double axisX = 0.0)
    {
        ArgumentNullException.ThrowIfNull(segments);
        NumericGuards.EnsureFinite(axisX, nameof(axisX));
        return segments.Select(s => s.MirrorAcrossYAxis(axisX) with { Id = Guid.NewGuid() }).ToArray();
    }

    public static IReadOnlyList<Segment2D> MirrorSegmentsAcrossXAxis(
        IReadOnlyList<Segment2D> segments,
        double axisY = 0.0)
    {
        ArgumentNullException.ThrowIfNull(segments);
        NumericGuards.EnsureFinite(axisY, nameof(axisY));
        return segments.Select(s => s.MirrorAcrossXAxis(axisY) with { Id = Guid.NewGuid() }).ToArray();
    }

    /// <summary>
    /// 指定されたビュー平面の左右対称軸 (Y = symmetryAxis) に従ってセグメント群をミラー反転する。
    /// SideXZ には左右対称軸が存在しないため ArgumentException を送出する。
    /// </summary>
    public static IReadOnlyList<Segment2D> MirrorSegmentsForView(
        IReadOnlyList<Segment2D> segments,
        ViewPlane view,
        double symmetryAxis = 0.0)
    {
        ArgumentNullException.ThrowIfNull(segments);
        NumericGuards.EnsureFinite(symmetryAxis, nameof(symmetryAxis));

        return view switch
        {
            ViewPlane.TopXY => MirrorSegmentsAcrossXAxis(segments, axisY: symmetryAxis),
            ViewPlane.FrontYZ => MirrorSegmentsAcrossYAxis(segments, axisX: symmetryAxis),
            ViewPlane.SideXZ => throw new ArgumentException("SideXZ view does not have a left-right symmetry axis.", nameof(view)),
            _ => throw new ArgumentOutOfRangeException(nameof(view), view, "Unsupported view plane.")
        };
    }
}
