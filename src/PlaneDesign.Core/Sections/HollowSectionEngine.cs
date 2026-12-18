using Clipper2Lib;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Sections;

public sealed record HollowSectionResult(
    double XMm,
    bool IsHollow,
    IReadOnlyList<Point2D> OuterContour,
    IReadOnlyList<Point2D>? InnerContour,
    double OuterAreaMm2,
    double InnerAreaMm2,
    double NetAreaMm2,
    double AppliedWallThicknessMm,
    double AppliedInnerFilletRadiusMm,
    bool IsBulkhead,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<IReadOnlyList<Point2D>>? AdditionalInnerContours = null);

/// <summary>
/// Clipper2 を用いた胴体断面の多区間中空化（肉抜き）、垂直隔壁判定、
/// 最小残厚チェックによる自動打ち切り、および最小肉厚優先の内周フィレット処理を行うエンジン。
/// </summary>
public static class HollowSectionEngine
{
    private const double ClipperScale = 10000.0;
    private const double BulkheadEpsilonMm = 1e-6;
    private const double MinInnerAreaMm2 = 1e-3;
    private const double OuterAreaEpsilonMm2 = 1e-6;
    private const int FilletBinarySearchIterations = 20;

    public static HollowSectionResult EvaluateAtX(
        FuselagePart fuselage,
        double xMm,
        int sampleCount = CrossSectionGenerator.DefaultSampleCount)
    {
        ArgumentNullException.ThrowIfNull(fuselage);
        NumericGuards.EnsureFinite(xMm, nameof(xMm));

        var profile = CrossSectionGenerator.GenerateAtX(fuselage, xMm, sampleCount);
        var warnings = new List<string>(profile.Warnings);

        if (!profile.IsValid)
        {
            return new HollowSectionResult(
                XMm: xMm,
                IsHollow: false,
                OuterContour: profile.OuterContour,
                InnerContour: null,
                OuterAreaMm2: profile.OuterAreaMm2,
                InnerAreaMm2: 0.0,
                NetAreaMm2: profile.OuterAreaMm2,
                AppliedWallThicknessMm: 0.0,
                AppliedInnerFilletRadiusMm: 0.0,
                IsBulkhead: false,
                Warnings: warnings);
        }

        HollowZone? matchedZone = null;
        var isBulkhead = false;

        foreach (var zone in fuselage.HollowZones)
        {
            ArgumentNullException.ThrowIfNull(zone, nameof(fuselage));
            zone.Validate();

            var inZone = xMm >= zone.XStartMm && xMm <= zone.XEndMm;
            var nearFrontBulkhead = zone.HasFrontBulkhead && Math.Abs(xMm - zone.XStartMm) <= BulkheadEpsilonMm;
            var nearRearBulkhead = zone.HasRearBulkhead && Math.Abs(xMm - zone.XEndMm) <= BulkheadEpsilonMm;

            if (nearFrontBulkhead || nearRearBulkhead)
            {
                isBulkhead = true;
            }

            if (inZone || nearFrontBulkhead || nearRearBulkhead)
            {
                matchedZone ??= zone;
            }
        }

        if (isBulkhead)
        {
            return new HollowSectionResult(
                XMm: xMm,
                IsHollow: false,
                OuterContour: profile.OuterContour,
                InnerContour: null,
                OuterAreaMm2: profile.OuterAreaMm2,
                InnerAreaMm2: 0.0,
                NetAreaMm2: profile.OuterAreaMm2,
                AppliedWallThicknessMm: 0.0,
                AppliedInnerFilletRadiusMm: 0.0,
                IsBulkhead: true,
                Warnings: warnings);
        }

        if (matchedZone is null)
        {
            return new HollowSectionResult(
                XMm: xMm,
                IsHollow: false,
                OuterContour: profile.OuterContour,
                InnerContour: null,
                OuterAreaMm2: profile.OuterAreaMm2,
                InnerAreaMm2: 0.0,
                NetAreaMm2: profile.OuterAreaMm2,
                AppliedWallThicknessMm: 0.0,
                AppliedInnerFilletRadiusMm: 0.0,
                IsBulkhead: false,
                Warnings: warnings);
        }

        var hollowResult = ApplyHollowOffset(
            profile.OuterContour,
            matchedZone.WallThicknessMm,
            matchedZone.MinInnerRadiusMm,
            matchedZone.MinRemainingThicknessMm,
            xMm);

        if (warnings.Count == 0)
        {
            return hollowResult;
        }

        var mergedWarnings = new List<string>(warnings.Count + hollowResult.Warnings.Count);
        mergedWarnings.AddRange(warnings);
        mergedWarnings.AddRange(hollowResult.Warnings);
        return hollowResult with { Warnings = mergedWarnings };
    }

    public static HollowSectionResult ApplyHollowOffset(
        IReadOnlyList<Point2D> outerContour,
        double wallThicknessMm,
        double minInnerRadiusMm = 0.0,
        double minRemainingThicknessMm = 1.0,
        double xMm = 0.0)
    {
        ArgumentNullException.ThrowIfNull(outerContour);
        NumericGuards.EnsurePositive(wallThicknessMm, nameof(wallThicknessMm));
        NumericGuards.EnsureNonNegative(minInnerRadiusMm, nameof(minInnerRadiusMm));
        NumericGuards.EnsurePositive(minRemainingThicknessMm, nameof(minRemainingThicknessMm));
        NumericGuards.EnsureFinite(xMm, nameof(xMm));

        foreach (var pt in outerContour)
        {
            NumericGuards.EnsureFinite(pt, nameof(outerContour));
        }

        var outerAreaMm2 = CrossSectionGenerator.ComputePolygonArea(outerContour);
        var warnings = new List<string>();

        if (outerContour.Count < 3 || outerAreaMm2 <= OuterAreaEpsilonMm2 || CrossSectionGenerator.HasSelfIntersection(outerContour))
        {
            warnings.Add($"X={xMm:F2}mm の外周輪郭が縮退または自己交差しているため、中空化を中止し中実断面として扱います。");
            return CreateSolidResult(xMm, outerContour, outerAreaMm2, warnings);
        }

        var outerPath = ToClipperPositivePath(outerContour);
        if (outerPath.Count < 3 || Clipper.Area(outerPath) <= OuterAreaEpsilonMm2 * ClipperScale * ClipperScale)
        {
            warnings.Add($"X={xMm:F2}mm の外周輪郭から有効な閉領域を構成できないため、中空化を中止しました。");
            return CreateSolidResult(xMm, outerContour, outerAreaMm2, warnings);
        }

        var baseInnerLoops = InflatePositiveLoops([outerPath], -wallThicknessMm * ClipperScale);
        var validBaseLoops = new List<(Path64 Loop, double Area)>();
        var firstInvalidReason = string.Empty;

        foreach (var loop in baseInnerLoops)
        {
            if (IsValidInnerLoop(loop, outerContour, wallThicknessMm, minRemainingThicknessMm, out var reason))
            {
                validBaseLoops.Add((loop, Clipper.Area(loop)));
            }
            else if (string.IsNullOrEmpty(firstInvalidReason))
            {
                firstInvalidReason = reason;
            }
        }

        if (validBaseLoops.Count == 0)
        {
            var reasonDetail = baseInnerLoops.Count == 0
                ? "閉じた内周ループが残らない"
                : firstInvalidReason;
            warnings.Add(
                $"X={xMm:F2}mm では肉厚 {wallThicknessMm:F2}mm のオフセット後に{reasonDetail}ため（最小残厚 {minRemainingThicknessMm:F2}mm 未満）、中空化を自動打ち切りにしました。");
            return CreateSolidResult(xMm, outerContour, outerAreaMm2, warnings);
        }

        validBaseLoops.Sort((a, b) => b.Area.CompareTo(a.Area));

        if (baseInnerLoops.Count > 1)
        {
            warnings.Add(
                $"X={xMm:F2}mm では中空内周が複数領域に分裂しました（有効ポケット {validBaseLoops.Count} 個 / 検出ループ {baseInnerLoops.Count} 個）。");
        }

        var largestBase = validBaseLoops[0].Loop;
        var chosenPrimaryPath = largestBase;
        var appliedRadiusMm = 0.0;

        if (minInnerRadiusMm > 1e-6)
        {
            if (TryApplyMorphologicalOpening(
                largestBase,
                outerContour,
                wallThicknessMm,
                minInnerRadiusMm,
                minRemainingThicknessMm,
                out var fullOpened))
            {
                chosenPrimaryPath = fullOpened!;
                appliedRadiusMm = minInnerRadiusMm;
            }
            else
            {
                var low = 0.0;
                var high = minInnerRadiusMm;
                var bestPath = largestBase;
                var bestRadius = 0.0;

                for (var iter = 0; iter < FilletBinarySearchIterations; iter++)
                {
                    var mid = 0.5 * (low + high);
                    if (TryApplyMorphologicalOpening(
                        largestBase,
                        outerContour,
                        wallThicknessMm,
                        mid,
                        minRemainingThicknessMm,
                        out var candidate))
                    {
                        bestRadius = mid;
                        bestPath = candidate!;
                        low = mid;
                    }
                    else
                    {
                        high = mid;
                    }
                }

                chosenPrimaryPath = bestPath;
                appliedRadiusMm = bestRadius;
                warnings.Add(
                    $"X={xMm:F2}mm では最小肉厚 ({wallThicknessMm:F2}mm) および最小残厚 ({minRemainingThicknessMm:F2}mm) の確保を最優先するため、内周最小フィレット半径を {minInnerRadiusMm:F2}mm から {appliedRadiusMm:F2}mm へ縮小しました。");
            }
        }

        var primaryPoints = FromClipperPath(chosenPrimaryPath);
        if (primaryPoints.Count < 3)
        {
            warnings.Add($"X={xMm:F2}mm の内周輪郭が有効な閉ループを維持できないため、中空化を自動打ち切りにしました。");
            return CreateSolidResult(xMm, outerContour, outerAreaMm2, warnings);
        }

        var innerContour = CrossSectionGenerator.OrientClockwiseFromTop(primaryPoints);
        var totalInnerAreaMm2 = CrossSectionGenerator.ComputePolygonArea(innerContour);
        if (totalInnerAreaMm2 <= MinInnerAreaMm2)
        {
            warnings.Add($"X={xMm:F2}mm の内周断面積が {MinInnerAreaMm2:F3}mm^2 以下のため、中空化を自動打ち切りにしました。");
            return CreateSolidResult(xMm, outerContour, outerAreaMm2, warnings);
        }

        List<IReadOnlyList<Point2D>>? additionalContours = null;
        if (validBaseLoops.Count > 1)
        {
            additionalContours = new List<IReadOnlyList<Point2D>>(validBaseLoops.Count - 1);
            for (var i = 1; i < validBaseLoops.Count; i++)
            {
                var secondaryLoop = validBaseLoops[i].Loop;
                var chosenSecondary = secondaryLoop;

                if (appliedRadiusMm > 1e-6
                    && TryApplyMorphologicalOpening(
                        secondaryLoop,
                        outerContour,
                        wallThicknessMm,
                        appliedRadiusMm,
                        minRemainingThicknessMm,
                        out var openedSecondary))
                {
                    chosenSecondary = openedSecondary!;
                }

                var secPoints = FromClipperPath(chosenSecondary);
                if (secPoints.Count >= 3)
                {
                    var orderedSec = CrossSectionGenerator.OrientClockwiseFromTop(secPoints);
                    var secArea = CrossSectionGenerator.ComputePolygonArea(orderedSec);
                    if (secArea > MinInnerAreaMm2)
                    {
                        additionalContours.Add(orderedSec);
                        totalInnerAreaMm2 += secArea;
                    }
                }
            }

            if (additionalContours.Count == 0)
            {
                additionalContours = null;
            }
        }

        var netAreaMm2 = Math.Max(0.0, outerAreaMm2 - totalInnerAreaMm2);

        return new HollowSectionResult(
            XMm: xMm,
            IsHollow: true,
            OuterContour: outerContour,
            InnerContour: innerContour,
            OuterAreaMm2: outerAreaMm2,
            InnerAreaMm2: totalInnerAreaMm2,
            NetAreaMm2: netAreaMm2,
            AppliedWallThicknessMm: wallThicknessMm,
            AppliedInnerFilletRadiusMm: appliedRadiusMm,
            IsBulkhead: false,
            Warnings: warnings,
            AdditionalInnerContours: additionalContours);
    }

    private static HollowSectionResult CreateSolidResult(
        double xMm,
        IReadOnlyList<Point2D> outerContour,
        double outerAreaMm2,
        IReadOnlyList<string> warnings) =>
        new(
            XMm: xMm,
            IsHollow: false,
            OuterContour: outerContour,
            InnerContour: null,
            OuterAreaMm2: outerAreaMm2,
            InnerAreaMm2: 0.0,
            NetAreaMm2: outerAreaMm2,
            AppliedWallThicknessMm: 0.0,
            AppliedInnerFilletRadiusMm: 0.0,
            IsBulkhead: false,
            Warnings: warnings);

    private static bool TryApplyMorphologicalOpening(
        Path64 baseInnerLoop,
        IReadOnlyList<Point2D> outerContour,
        double wallThicknessMm,
        double radiusMm,
        double minRemainingThicknessMm,
        out Path64? openedLoop)
    {
        if (radiusMm <= 1e-6)
        {
            openedLoop = baseInnerLoop;
            return true;
        }

        var radiusScaled = radiusMm * ClipperScale;
        var eroded = InflatePositiveLoops([baseInnerLoop], -radiusScaled);
        if (eroded.Count != 1)
        {
            openedLoop = null;
            return false;
        }

        var dilated = InflatePositiveLoops(eroded, radiusScaled);
        if (dilated.Count == 0)
        {
            openedLoop = null;
            return false;
        }

        // 整数丸めによる最小肉厚の微小な侵害も防ぐため、元の -wallThickness 領域との積集合を取る
        var clipped = Clipper.Intersect(dilated, [baseInnerLoop], FillRule.NonZero);
        var positiveClipped = FilterPositiveLoops(clipped);
        if (positiveClipped.Count != 1)
        {
            openedLoop = null;
            return false;
        }

        var candidate = positiveClipped[0];
        var baseArea = Clipper.Area(baseInnerLoop);
        var openedArea = Clipper.Area(candidate);
        if (baseArea > 0.0 && openedArea < baseArea * 0.70)
        {
            openedLoop = null;
            return false;
        }

        if (!IsValidInnerLoop(candidate, outerContour, wallThicknessMm, minRemainingThicknessMm, out _))
        {
            openedLoop = null;
            return false;
        }

        // 細長い突出枝（面積比が小さくても長さが大きい枝）がオープニングで欠落していないか検証する
        var basePoints = FromClipperPath(baseInnerLoop);
        var candidatePoints = FromClipperPath(candidate);
        var maxAllowedCornerPullback = 3.5 * radiusMm + 0.1;
        if (ComputeMaxVertexToBoundaryDistance(basePoints, candidatePoints) > maxAllowedCornerPullback)
        {
            openedLoop = null;
            return false;
        }

        openedLoop = candidate;
        return true;
    }

    private static bool IsValidInnerLoop(
        Path64 loop,
        IReadOnlyList<Point2D> outerContour,
        double wallThicknessMm,
        double minRemainingThicknessMm,
        out string reason)
    {
        var areaMm2 = Clipper.Area(loop) / (ClipperScale * ClipperScale);
        if (areaMm2 <= MinInnerAreaMm2)
        {
            reason = $"内周面積 ({areaMm2:F4}mm^2) が下限値以下になる";
            return false;
        }

        var bounds = Clipper.GetBounds(loop);
        var widthMm = bounds.Width / ClipperScale;
        var heightMm = bounds.Height / ClipperScale;
        if (widthMm < minRemainingThicknessMm - 1e-6 || heightMm < minRemainingThicknessMm - 1e-6)
        {
            reason = $"内周幅・高さ ({widthMm:F2}mm × {heightMm:F2}mm) が最小残厚を下回る";
            return false;
        }

        // 回転した細長断面や斜め方向の狭小部も検出するため、内接円半径 (minRemainingThickness / 2) で収縮検証する
        var probeDeltaScaled = 0.499 * minRemainingThicknessMm * ClipperScale;
        if (probeDeltaScaled >= 1.0)
        {
            var spanCheck = InflatePositiveLoops([loop], -probeDeltaScaled);
            if (spanCheck.Count == 0)
            {
                reason = "内周の最小内接スパンが最小残厚を下回る";
                return false;
            }
        }

        var minWallRequired = Math.Max(0.0, wallThicknessMm - 0.05);
        if (minWallRequired > 0.0)
        {
            var innerPoints = FromClipperPath(loop);
            var minDist = ComputeMinBoundaryDistance(innerPoints, outerContour);
            if (minDist < minWallRequired)
            {
                reason = $"局所肉厚 ({minDist:F3}mm) が目標肉厚許容値 ({minWallRequired:F3}mm) を下回る";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    private static double ComputeMinBoundaryDistance(
        IReadOnlyList<Point2D> polyA,
        IReadOnlyList<Point2D> polyB)
    {
        var minDistSq = double.PositiveInfinity;

        for (var i = 0; i < polyA.Count; i++)
        {
            var distSq = PointToPolygonBoundaryDistanceSq(polyA[i], polyB);
            if (distSq < minDistSq)
            {
                minDistSq = distSq;
            }
        }

        for (var i = 0; i < polyB.Count; i++)
        {
            var distSq = PointToPolygonBoundaryDistanceSq(polyB[i], polyA);
            if (distSq < minDistSq)
            {
                minDistSq = distSq;
            }
        }

        return Math.Sqrt(minDistSq);
    }

    private static double ComputeMaxVertexToBoundaryDistance(
        IReadOnlyList<Point2D> sourceVertices,
        IReadOnlyList<Point2D> targetPolygon)
    {
        var maxDistSq = 0.0;
        for (var i = 0; i < sourceVertices.Count; i++)
        {
            var distSq = PointToPolygonBoundaryDistanceSq(sourceVertices[i], targetPolygon);
            if (distSq > maxDistSq)
            {
                maxDistSq = distSq;
            }
        }

        return Math.Sqrt(maxDistSq);
    }

    private static double PointToPolygonBoundaryDistanceSq(Point2D pt, IReadOnlyList<Point2D> polygon)
    {
        var minDistSq = double.PositiveInfinity;
        var count = polygon.Count;
        for (var i = 0; i < count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % count];
            var abx = b.X - a.X;
            var aby = b.Y - a.Y;
            var lenSq = abx * abx + aby * aby;
            var t = lenSq <= 1e-18
                ? 0.0
                : Math.Clamp(((pt.X - a.X) * abx + (pt.Y - a.Y) * aby) / lenSq, 0.0, 1.0);
            var dx = pt.X - (a.X + abx * t);
            var dy = pt.Y - (a.Y + aby * t);
            var dSq = dx * dx + dy * dy;
            if (dSq < minDistSq)
            {
                minDistSq = dSq;
            }
        }

        return minDistSq;
    }

    private static Paths64 InflatePositiveLoops(Paths64 paths, double deltaScaled)
    {
        var inflated = Clipper.InflatePaths(
            paths,
            deltaScaled,
            JoinType.Round,
            EndType.Polygon);

        return FilterPositiveLoops(inflated);
    }

    private static Paths64 FilterPositiveLoops(Paths64 paths)
    {
        var result = new Paths64();
        foreach (var path in paths)
        {
            if (path.Count >= 3 && Clipper.Area(path) > 0.0)
            {
                result.Add(path);
            }
        }

        return result;
    }

    private static Path64 ToClipperPositivePath(IReadOnlyList<Point2D> contour)
    {
        var path = new Path64(contour.Count);
        foreach (var pt in contour)
        {
            var x = (long)Math.Round(pt.X * ClipperScale);
            var y = (long)Math.Round(pt.Y * ClipperScale);
            var p64 = new Point64(x, y);
            if (path.Count == 0 || path[^1] != p64)
            {
                path.Add(p64);
            }
        }

        if (path.Count > 1 && path[^1] == path[0])
        {
            path.RemoveAt(path.Count - 1);
        }

        if (path.Count >= 3 && Clipper.Area(path) < 0.0)
        {
            path.Reverse();
        }

        return path;
    }

    private static List<Point2D> FromClipperPath(Path64 path)
    {
        var points = new List<Point2D>(path.Count);
        foreach (var p64 in path)
        {
            points.Add(new Point2D(p64.X / ClipperScale, p64.Y / ClipperScale));
        }

        return points;
    }
}
