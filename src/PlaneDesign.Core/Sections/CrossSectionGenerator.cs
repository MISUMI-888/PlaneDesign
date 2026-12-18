using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Sections;

public sealed record CrossSectionProfile(
    double XMm,
    IReadOnlyList<Point2D> OuterContour,
    double OuterAreaMm2,
    bool IsValid,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 胴体断面プリセットの生成、12時始点・時計回りの正規化弧長リサンプリング、
/// ステーション間補間、および無効形状（面積ゼロ・自己交差）検出を行う純粋関数群。
/// 断面平面座標系は Point2D(Y, Z) とし、+Y が右、+Z が上を表す。
/// </summary>
public static class CrossSectionGenerator
{
    public const int DefaultSampleCount = 128;

    private const double AreaEpsilon = 1e-6;
    private const double GeometryEpsilon = 1e-9;

    public static IReadOnlyList<Point2D> GenerateStationContour(
        FuselageStation station,
        int sampleCount = DefaultSampleCount)
    {
        ArgumentNullException.ThrowIfNull(station);
        station.Validate();
        ValidateSampleCount(sampleCount);

        if (station.Preset != SectionPresetKind.Custom
            && station.WidthMm <= 1e-12
            && station.TopHeightMm + station.BottomHeightMm <= 1e-12)
        {
            return CreateCollapsedRing(new Point2D(0.0, 0.0), sampleCount);
        }

        IReadOnlyList<Point2D> raw = station.Preset switch
        {
            SectionPresetKind.Ellipse => BuildEllipse(station, sampleCount),
            SectionPresetKind.Circle => BuildCircle(station, sampleCount),
            SectionPresetKind.Rectangle => BuildRectangle(station),
            SectionPresetKind.RoundedRectangle => BuildRoundedRectangle(station, sampleCount),
            SectionPresetKind.Trapezoid => BuildTrapezoid(station),
            SectionPresetKind.AsymmetricArch => BuildAsymmetricArch(station, sampleCount),
            SectionPresetKind.Custom => station.CustomContour
                ?? throw new ArgumentException("Custom contour must not be null.", nameof(station)),
            _ => throw new ArgumentOutOfRangeException(nameof(station), station.Preset, "Unsupported SectionPresetKind.")
        };

        return ResampleClockwiseFromTop(raw, sampleCount);
    }

    public static IReadOnlyList<Point2D> ResampleClockwiseFromTop(
        IReadOnlyList<Point2D> polygon,
        int sampleCount = DefaultSampleCount)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        ValidateSampleCount(sampleCount);

        var oriented = OrientClockwiseFromTop(polygon);
        var cumulative = new double[oriented.Count + 1];
        for (var i = 0; i < oriented.Count; i++)
        {
            var next = oriented[(i + 1) % oriented.Count];
            cumulative[i + 1] = cumulative[i] + oriented[i].DistanceTo(next);
        }

        var perimeter = cumulative[^1];
        if (perimeter <= 1e-12)
        {
            return CreateCollapsedRing(oriented[0], sampleCount);
        }

        var result = new Point2D[sampleCount];
        result[0] = oriented[0];

        var edgeIndex = 0;
        var edgeCount = oriented.Count;

        for (var k = 1; k < sampleCount; k++)
        {
            var targetDist = perimeter * k / sampleCount;
            while (edgeIndex < edgeCount - 1 && cumulative[edgeIndex + 1] < targetDist)
            {
                edgeIndex++;
            }

            var segStart = oriented[edgeIndex];
            var segEnd = oriented[(edgeIndex + 1) % edgeCount];
            var segLen = cumulative[edgeIndex + 1] - cumulative[edgeIndex];
            if (segLen <= 1e-12)
            {
                result[k] = segStart;
            }
            else
            {
                var alpha = Math.Clamp((targetDist - cumulative[edgeIndex]) / segLen, 0.0, 1.0);
                result[k] = new Point2D(
                    segStart.X + (segEnd.X - segStart.X) * alpha,
                    segStart.Y + (segEnd.Y - segStart.Y) * alpha);
            }
        }

        return result;
    }

    public static CrossSectionProfile GenerateAtX(
        FuselagePart fuselage,
        double xMm,
        int sampleCount = DefaultSampleCount)
    {
        ArgumentNullException.ThrowIfNull(fuselage);
        NumericGuards.EnsureFinite(xMm, nameof(xMm));
        ValidateSampleCount(sampleCount);

        if (fuselage.Stations is not { Count: >= 1 })
        {
            throw new ArgumentException("Fuselage must contain at least one station.", nameof(fuselage));
        }

        var stations = fuselage.Stations;
        for (var i = 0; i < stations.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(stations[i], nameof(fuselage));
            stations[i].Validate();
            if (i > 0 && stations[i].XMm <= stations[i - 1].XMm)
            {
                throw new ArgumentException(
                    $"Fuselage '{fuselage.Name}' stations must be strictly ascending in XMm.",
                    nameof(fuselage));
            }
        }

        var warnings = new List<string>();
        var firstX = stations[0].XMm;
        var lastX = stations[^1].XMm;
        var clampedX = xMm;

        if (xMm < firstX - GeometryEpsilon)
        {
            clampedX = firstX;
            warnings.Add(
                $"指定位置 X={xMm:F2}mm はステーション範囲 [{firstX:F2}, {lastX:F2}]mm より前方の範囲外のため、先頭ステーション ({firstX:F2}mm) にクランプしました。");
        }
        else if (xMm > lastX + GeometryEpsilon)
        {
            clampedX = lastX;
            warnings.Add(
                $"指定位置 X={xMm:F2}mm はステーション範囲 [{firstX:F2}, {lastX:F2}]mm より後方の範囲外のため、末尾ステーション ({lastX:F2}mm) にクランプしました。");
        }

        var contour = InterpolateStations(stations, clampedX, sampleCount);
        contour = ApplyEnvelopeProfiles(fuselage, stations, contour, clampedX, sampleCount);

        var area = ComputePolygonArea(contour);
        var selfIntersecting = HasSelfIntersection(contour);
        var isValid = true;

        if (area <= AreaEpsilon)
        {
            isValid = false;
            warnings.Add($"X={xMm:F2}mm の断面は面積がほぼ 0（{area:F6} mm^2）のため無効な形状です。");
        }

        if (selfIntersecting)
        {
            isValid = false;
            warnings.Add($"X={xMm:F2}mm の断面輪郭に自己交差が検出されたため無効な形状です。");
        }

        return new CrossSectionProfile(
            XMm: xMm,
            OuterContour: contour,
            OuterAreaMm2: area,
            IsValid: isValid,
            Warnings: warnings);
    }

    public static double ComputePolygonArea(IReadOnlyList<Point2D> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        if (polygon.Count < 3)
        {
            return 0.0;
        }

        return 0.5 * Math.Abs(ComputeSignedAreaDoubled(polygon));
    }

    public static bool HasSelfIntersection(IReadOnlyList<Point2D> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        foreach (var pt in polygon)
        {
            NumericGuards.EnsureFinite(pt, nameof(polygon));
        }

        var vertices = StripClosingAndDuplicates(polygon);
        var n = vertices.Count;
        if (n < 3)
        {
            return false;
        }

        // 隣接辺の 180° 折り返し重なり（同一直線上で逆向きに重複する辺）を検出する
        for (var i = 0; i < n; i++)
        {
            var prev = vertices[(i - 1 + n) % n];
            var curr = vertices[i];
            var next = vertices[(i + 1) % n];

            var ux = curr.X - prev.X;
            var uy = curr.Y - prev.Y;
            var vx = next.X - curr.X;
            var vy = next.Y - curr.Y;
            var lenU = Math.Sqrt(ux * ux + uy * uy);
            var lenV = Math.Sqrt(vx * vx + vy * vy);

            if (lenU <= GeometryEpsilon || lenV <= GeometryEpsilon)
            {
                continue;
            }

            var invU = 1.0 / lenU;
            var invV = 1.0 / lenV;
            var crossUnit = (ux * vy - uy * vx) * invU * invV;
            var dotUnit = (ux * vx + uy * vy) * invU * invV;

            if (Math.Abs(crossUnit) <= 1e-7 && dotUnit <= -1.0 + 1e-6)
            {
                return true;
            }
        }

        if (n < 4)
        {
            return false;
        }

        for (var i = 0; i < n; i++)
        {
            var a1 = vertices[i];
            var a2 = vertices[(i + 1) % n];
            if (a1.DistanceTo(a2) <= GeometryEpsilon)
            {
                continue;
            }

            for (var j = i + 2; j < n; j++)
            {
                if (i == 0 && j == n - 1)
                {
                    continue;
                }

                var b1 = vertices[j];
                var b2 = vertices[(j + 1) % n];
                if (b1.DistanceTo(b2) <= GeometryEpsilon)
                {
                    continue;
                }

                if (SegmentsIntersect(a1, a2, b1, b2))
                {
                    return true;
                }
            }
        }

        return false;
    }

    internal static IReadOnlyList<Point2D> OrientClockwiseFromTop(IReadOnlyList<Point2D> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        if (polygon.Count < 3)
        {
            throw new ArgumentException("Polygon must contain at least 3 points.", nameof(polygon));
        }

        foreach (var pt in polygon)
        {
            NumericGuards.EnsureFinite(pt, nameof(polygon));
        }

        var cleaned = StripClosingAndDuplicates(polygon);
        if (cleaned.Count == 0)
        {
            return [polygon[0]];
        }

        if (cleaned.Count < 3)
        {
            // 縮退線分・点の場合はそのまま返す
            return cleaned;
        }

        // (Y, Z) 右手系では時計回り輪郭の符号付き面積は負になる
        if (ComputeSignedAreaDoubled(cleaned) > 0.0)
        {
            cleaned.Reverse();
        }

        var n = cleaned.Count;
        var hasZeroYCrossing = false;
        var bestEdge = 0;
        var bestT = 0.0;
        var bestPoint = cleaned[0];
        var bestZ = double.NegativeInfinity;

        for (var i = 0; i < n; i++)
        {
            var a = cleaned[i];
            var b = cleaned[(i + 1) % n];

            if (Math.Abs(a.X) <= GeometryEpsilon)
            {
                if (!hasZeroYCrossing || a.Y > bestZ + GeometryEpsilon)
                {
                    hasZeroYCrossing = true;
                    bestEdge = i;
                    bestT = 0.0;
                    bestPoint = a;
                    bestZ = a.Y;
                }
            }

            if ((a.X < -GeometryEpsilon && b.X > GeometryEpsilon)
                || (a.X > GeometryEpsilon && b.X < -GeometryEpsilon))
            {
                var t = -a.X / (b.X - a.X);
                var z = a.Y + (b.Y - a.Y) * t;
                if (!hasZeroYCrossing || z > bestZ + GeometryEpsilon)
                {
                    hasZeroYCrossing = true;
                    bestEdge = i;
                    bestT = t;
                    bestPoint = new Point2D(0.0, z);
                    bestZ = z;
                }
            }
        }

        if (!hasZeroYCrossing)
        {
            var maxZ = cleaned.Max(p => p.Y);
            var target = new Point2D(0.0, maxZ);
            var minDist = double.PositiveInfinity;

            for (var i = 0; i < n; i++)
            {
                var a = cleaned[i];
                var b = cleaned[(i + 1) % n];
                var abx = b.X - a.X;
                var aby = b.Y - a.Y;
                var lenSq = abx * abx + aby * aby;
                var t = lenSq <= 1e-18
                    ? 0.0
                    : Math.Clamp(((target.X - a.X) * abx + (target.Y - a.Y) * aby) / lenSq, 0.0, 1.0);
                var proj = new Point2D(a.X + abx * t, a.Y + aby * t);
                var dist = proj.DistanceTo(target);
                if (dist < minDist - GeometryEpsilon)
                {
                    minDist = dist;
                    bestEdge = i;
                    bestT = t;
                    bestPoint = proj;
                }
            }
        }

        var rotated = new List<Point2D>(n + 1);
        if (bestT <= GeometryEpsilon)
        {
            for (var k = 0; k < n; k++)
            {
                rotated.Add(cleaned[(bestEdge + k) % n]);
            }
        }
        else if (bestT >= 1.0 - GeometryEpsilon)
        {
            var startIdx = (bestEdge + 1) % n;
            for (var k = 0; k < n; k++)
            {
                rotated.Add(cleaned[(startIdx + k) % n]);
            }
        }
        else
        {
            rotated.Add(bestPoint);
            for (var k = 1; k <= n; k++)
            {
                rotated.Add(cleaned[(bestEdge + k) % n]);
            }
        }

        return rotated;
    }

    private static IReadOnlyList<Point2D> InterpolateStations(
        IReadOnlyList<FuselageStation> stations,
        double xMm,
        int sampleCount)
    {
        if (stations.Count == 1 || xMm <= stations[0].XMm + GeometryEpsilon)
        {
            return GenerateStationContour(stations[0], sampleCount);
        }

        if (xMm >= stations[^1].XMm - GeometryEpsilon)
        {
            return GenerateStationContour(stations[^1], sampleCount);
        }

        for (var i = 0; i < stations.Count; i++)
        {
            if (Math.Abs(xMm - stations[i].XMm) <= GeometryEpsilon)
            {
                return GenerateStationContour(stations[i], sampleCount);
            }
        }

        var idx = 0;
        for (var i = 0; i < stations.Count - 1; i++)
        {
            if (xMm >= stations[i].XMm && xMm <= stations[i + 1].XMm)
            {
                idx = i;
                break;
            }
        }

        var s1 = stations[idx];
        var s2 = stations[idx + 1];
        var c1 = GenerateStationContour(s1, sampleCount);
        var c2 = GenerateStationContour(s2, sampleCount);

        var h = s2.XMm - s1.XMm;
        var t = Math.Clamp((xMm - s1.XMm) / h, 0.0, 1.0);

        var useHermite = s1.Interpolation == StationInterpolationMode.Hermite
            || s2.Interpolation == StationInterpolationMode.Hermite;

        var result = new Point2D[sampleCount];
        if (!useHermite)
        {
            for (var k = 0; k < sampleCount; k++)
            {
                result[k] = new Point2D(
                    c1[k].X + (c2[k].X - c1[k].X) * t,
                    c1[k].Y + (c2[k].Y - c1[k].Y) * t);
            }

            return result;
        }

        var hasPrev = idx > 0;
        var hasNext = idx + 2 < stations.Count;
        var c0 = hasPrev ? GenerateStationContour(stations[idx - 1], sampleCount) : null;
        var c3 = hasNext ? GenerateStationContour(stations[idx + 2], sampleCount) : null;
        var x0 = hasPrev ? stations[idx - 1].XMm : s1.XMm;
        var x3 = hasNext ? stations[idx + 2].XMm : s2.XMm;

        var prevIsLinear = hasPrev
            && stations[idx - 1].Interpolation == StationInterpolationMode.Linear
            && s1.Interpolation == StationInterpolationMode.Linear;
        var nextIsLinear = hasNext
            && s2.Interpolation == StationInterpolationMode.Linear
            && stations[idx + 2].Interpolation == StationInterpolationMode.Linear;

        var t2 = t * t;
        var t3 = t2 * t;
        var h00 = 2.0 * t3 - 3.0 * t2 + 1.0;
        var h10 = t3 - 2.0 * t2 + t;
        var h01 = -2.0 * t3 + 3.0 * t2;
        var h11 = t3 - t2;

        for (var k = 0; k < sampleCount; k++)
        {
            var m1 = !hasPrev
                ? new Point2D(
                    (c2[k].X - c1[k].X) / h,
                    (c2[k].Y - c1[k].Y) / h)
                : prevIsLinear
                    ? new Point2D(
                        (c1[k].X - c0![k].X) / (s1.XMm - x0),
                        (c1[k].Y - c0![k].Y) / (s1.XMm - x0))
                    : new Point2D(
                        (c2[k].X - c0![k].X) / (s2.XMm - x0),
                        (c2[k].Y - c0![k].Y) / (s2.XMm - x0));

            var m2 = !hasNext
                ? new Point2D(
                    (c2[k].X - c1[k].X) / h,
                    (c2[k].Y - c1[k].Y) / h)
                : nextIsLinear
                    ? new Point2D(
                        (c3![k].X - c2[k].X) / (x3 - s2.XMm),
                        (c3![k].Y - c2[k].Y) / (x3 - s2.XMm))
                    : new Point2D(
                        (c3![k].X - c1[k].X) / (x3 - s1.XMm),
                        (c3![k].Y - c1[k].Y) / (x3 - s1.XMm));

            var y = h00 * c1[k].X + h10 * (h * m1.X) + h01 * c2[k].X + h11 * (h * m2.X);
            var z = h00 * c1[k].Y + h10 * (h * m1.Y) + h01 * c2[k].Y + h11 * (h * m2.Y);
            result[k] = new Point2D(y, z);
        }

        return result;
    }

    private static IReadOnlyList<Point2D> ApplyEnvelopeProfiles(
        FuselagePart fuselage,
        IReadOnlyList<FuselageStation> stations,
        IReadOnlyList<Point2D> contour,
        double xMm,
        int sampleCount)
    {
        var hasWidth = fuselage.WidthProfile.Count > 0;
        var hasTop = fuselage.TopProfile.Count > 0;
        var hasBottom = fuselage.BottomProfile.Count > 0;
        var hasCenter = fuselage.CenterlineZ.Count > 0;

        if (!hasWidth && !hasTop && !hasBottom && !hasCenter)
        {
            return contour;
        }

        ComputeBounds(contour, out var minY, out var maxY, out var minZ, out var maxZ);
        var currentWidth = maxY - minY;
        var currentHeight = maxZ - minZ;

        var targetWidth = hasWidth ? Math.Max(0.0, EvaluateProfile(fuselage.WidthProfile, xMm)) : currentWidth;
        var targetTop = hasTop ? Math.Max(0.0, EvaluateProfile(fuselage.TopProfile, xMm)) : maxZ;
        var targetBottomDepth = hasBottom ? Math.Abs(EvaluateProfile(fuselage.BottomProfile, xMm)) : -minZ;

        // ゼロ幅またはゼロ高さステーションであっても、プロファイルが非ゼロ寸法を与える場合はプリセット単位形状から展開する
        var needsWidthFallback = hasWidth && currentWidth <= GeometryEpsilon && targetWidth > GeometryEpsilon;
        var needsHeightFallback = (hasTop || hasBottom)
            && currentHeight <= GeometryEpsilon
            && (targetTop > GeometryEpsilon || targetBottomDepth > GeometryEpsilon);

        if (needsWidthFallback || needsHeightFallback)
        {
            var refStation = FindNearestStation(stations, xMm);
            var templatePreset = refStation.Preset == SectionPresetKind.Custom
                ? SectionPresetKind.Ellipse
                : refStation.Preset;
            var templateStation = refStation with
            {
                Preset = templatePreset,
                CustomContour = null,
                WidthMm = currentWidth > GeometryEpsilon ? currentWidth : 2.0,
                TopHeightMm = currentHeight > GeometryEpsilon ? Math.Max(maxZ, 1.0) : 1.0,
                BottomHeightMm = currentHeight > GeometryEpsilon ? Math.Max(-minZ, 1.0) : 1.0
            };
            contour = GenerateStationContour(templateStation, sampleCount);
            ComputeBounds(contour, out minY, out maxY, out minZ, out maxZ);
            currentWidth = maxY - minY;
            currentHeight = maxZ - minZ;
        }

        var centerY = 0.5 * (minY + maxY);
        var centerZ = 0.5 * (minZ + maxZ);
        var halfZ = 0.5 * currentHeight;

        var scaleY = hasWidth && currentWidth > GeometryEpsilon
            ? targetWidth / currentWidth
            : 1.0;

        var newMaxZ = hasTop ? targetTop : maxZ;
        var newMinZ = hasBottom ? -targetBottomDepth : minZ;
        var zShift = hasCenter ? EvaluateProfile(fuselage.CenterlineZ, xMm) : 0.0;

        var anchorAtCenterZ = newMaxZ >= centerZ - GeometryEpsilon && newMinZ <= centerZ + GeometryEpsilon;
        var scaleTop = halfZ > GeometryEpsilon ? Math.Max(0.0, newMaxZ - centerZ) / halfZ : 1.0;
        var scaleBottom = halfZ > GeometryEpsilon ? Math.Max(0.0, centerZ - newMinZ) / halfZ : 1.0;
        var uniformNewCenterZ = 0.5 * (newMinZ + newMaxZ);
        var uniformScaleZ = currentHeight > GeometryEpsilon ? (newMaxZ - newMinZ) / currentHeight : 1.0;

        var transformed = new Point2D[contour.Count];
        for (var i = 0; i < contour.Count; i++)
        {
            var p = contour[i];
            var y = hasWidth
                ? centerY + (p.X - centerY) * scaleY
                : p.X;

            double zLocal;
            if (!hasTop && !hasBottom)
            {
                zLocal = p.Y;
            }
            else if (anchorAtCenterZ)
            {
                zLocal = p.Y >= centerZ
                    ? centerZ + (p.Y - centerZ) * scaleTop
                    : centerZ + (p.Y - centerZ) * scaleBottom;
            }
            else
            {
                zLocal = uniformNewCenterZ + (p.Y - centerZ) * uniformScaleZ;
            }

            transformed[i] = new Point2D(y, zLocal + zShift);
        }

        return transformed;
    }

    private static void ComputeBounds(
        IReadOnlyList<Point2D> contour,
        out double minY,
        out double maxY,
        out double minZ,
        out double maxZ)
    {
        minY = double.PositiveInfinity;
        maxY = double.NegativeInfinity;
        minZ = double.PositiveInfinity;
        maxZ = double.NegativeInfinity;

        for (var i = 0; i < contour.Count; i++)
        {
            var pt = contour[i];
            if (pt.X < minY) minY = pt.X;
            if (pt.X > maxY) maxY = pt.X;
            if (pt.Y < minZ) minZ = pt.Y;
            if (pt.Y > maxZ) maxZ = pt.Y;
        }
    }

    private static FuselageStation FindNearestStation(IReadOnlyList<FuselageStation> stations, double xMm)
    {
        var best = stations[0];
        var bestDist = Math.Abs(xMm - best.XMm);
        for (var i = 1; i < stations.Count; i++)
        {
            var dist = Math.Abs(xMm - stations[i].XMm);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = stations[i];
            }
        }

        return best;
    }

    private static double EvaluateProfile(IReadOnlyList<Point2D> profile, double xMm)
    {
        if (profile.Count == 1 || xMm <= profile[0].X)
        {
            return profile[0].Y;
        }

        if (xMm >= profile[^1].X)
        {
            return profile[^1].Y;
        }

        for (var i = 0; i < profile.Count - 1; i++)
        {
            var p0 = profile[i];
            var p1 = profile[i + 1];
            if (xMm <= p1.X)
            {
                var dx = p1.X - p0.X;
                if (dx <= GeometryEpsilon)
                {
                    return p0.Y;
                }

                var t = (xMm - p0.X) / dx;
                return p0.Y + (p1.Y - p0.Y) * t;
            }
        }

        return profile[^1].Y;
    }

    private static IReadOnlyList<Point2D> BuildEllipse(FuselageStation station, int sampleCount)
    {
        var halfW = station.WidthMm * 0.5;
        var halfH = (station.TopHeightMm + station.BottomHeightMm) * 0.5;
        var zCenter = (station.TopHeightMm - station.BottomHeightMm) * 0.5;

        var steps = Math.Max(sampleCount * 4, 512);
        var pts = new Point2D[steps];
        for (var i = 0; i < steps; i++)
        {
            var theta = 2.0 * Math.PI * i / steps;
            pts[i] = new Point2D(
                halfW * Math.Sin(theta),
                zCenter + halfH * Math.Cos(theta));
        }

        return pts;
    }

    private static IReadOnlyList<Point2D> BuildCircle(FuselageStation station, int sampleCount)
    {
        var radius = station.WidthMm > 0.0
            ? station.WidthMm * 0.5
            : (station.TopHeightMm + station.BottomHeightMm) * 0.5;
        var zCenter = (station.TopHeightMm == 0.0 && station.BottomHeightMm == 0.0)
            ? 0.0
            : (station.TopHeightMm - station.BottomHeightMm) * 0.5;

        var steps = Math.Max(sampleCount * 2, 256);
        var pts = new Point2D[steps];
        for (var i = 0; i < steps; i++)
        {
            var theta = 2.0 * Math.PI * i / steps;
            pts[i] = new Point2D(
                radius * Math.Sin(theta),
                zCenter + radius * Math.Cos(theta));
        }

        return pts;
    }

    private static IReadOnlyList<Point2D> BuildRectangle(FuselageStation station)
    {
        var hw = station.WidthMm * 0.5;
        var zTop = station.TopHeightMm;
        var zBot = -station.BottomHeightMm;
        return
        [
            new Point2D(hw, zTop),
            new Point2D(hw, zBot),
            new Point2D(-hw, zBot),
            new Point2D(-hw, zTop)
        ];
    }

    private static IReadOnlyList<Point2D> BuildRoundedRectangle(FuselageStation station, int sampleCount)
    {
        var hw = station.WidthMm * 0.5;
        var zTop = station.TopHeightMm;
        var zBot = -station.BottomHeightMm;
        var hh = (zTop - zBot) * 0.5;
        var r = Math.Clamp(station.CornerRadiusMm, 0.0, Math.Min(hw, hh));

        if (r <= GeometryEpsilon)
        {
            return BuildRectangle(station);
        }

        var cornerSteps = Math.Max(sampleCount / 4, 24);
        var pts = new List<Point2D>(cornerSteps * 4 + 4);

        // 右上角: pi/2 -> 0
        AppendArc(pts, hw - r, zTop - r, r, Math.PI * 0.5, 0.0, cornerSteps);
        // 右下角: 0 -> -pi/2
        AppendArc(pts, hw - r, zBot + r, r, 0.0, -Math.PI * 0.5, cornerSteps);
        // 左下角: -pi/2 -> -pi
        AppendArc(pts, -hw + r, zBot + r, r, -Math.PI * 0.5, -Math.PI, cornerSteps);
        // 左上角: pi -> pi/2
        AppendArc(pts, -hw + r, zTop - r, r, Math.PI, Math.PI * 0.5, cornerSteps);

        return pts;
    }

    private static IReadOnlyList<Point2D> BuildTrapezoid(FuselageStation station)
    {
        var hb = station.WidthMm * 0.5;
        var ht = station.WidthMm * station.TopWidthRatio * 0.5;
        var zTop = station.TopHeightMm;
        var zBot = -station.BottomHeightMm;

        if (ht <= GeometryEpsilon)
        {
            return
            [
                new Point2D(0.0, zTop),
                new Point2D(hb, zBot),
                new Point2D(-hb, zBot)
            ];
        }

        return
        [
            new Point2D(ht, zTop),
            new Point2D(hb, zBot),
            new Point2D(-hb, zBot),
            new Point2D(-ht, zTop)
        ];
    }

    private static IReadOnlyList<Point2D> BuildAsymmetricArch(FuselageStation station, int sampleCount)
    {
        var hw = station.WidthMm * 0.5;
        var topH = station.TopHeightMm;
        var botH = station.BottomHeightMm;

        var halfSteps = Math.Max(sampleCount, 128);
        var pts = new List<Point2D>(halfSteps * 2 + 4);

        // 上側半楕円（右側: 12時 -> 3時）
        for (var i = 0; i <= halfSteps; i++)
        {
            var alpha = Math.PI * 0.5 * (1.0 - (double)i / halfSteps);
            pts.Add(new Point2D(hw * Math.Cos(alpha), topH * Math.Sin(alpha)));
        }

        // 下側（フラットまたは浅いアーチ: 3時 -> 6時 -> 9時）
        if (botH > GeometryEpsilon)
        {
            var botSteps = halfSteps * 2;
            for (var i = 1; i <= botSteps; i++)
            {
                var beta = Math.PI * i / botSteps;
                pts.Add(new Point2D(hw * Math.Cos(beta), -botH * Math.Sin(beta)));
            }
        }
        else
        {
            pts.Add(new Point2D(-hw, 0.0));
        }

        // 上側半楕円（左側: 9時 -> 12時）
        for (var i = 1; i < halfSteps; i++)
        {
            var alpha = Math.PI - Math.PI * 0.5 * i / halfSteps;
            pts.Add(new Point2D(hw * Math.Cos(alpha), topH * Math.Sin(alpha)));
        }

        return pts;
    }

    private static void AppendArc(
        List<Point2D> dst,
        double cx,
        double cz,
        double radius,
        double startRad,
        double endRad,
        int steps)
    {
        for (var i = 0; i <= steps; i++)
        {
            var angle = startRad + (endRad - startRad) * i / steps;
            dst.Add(new Point2D(cx + radius * Math.Cos(angle), cz + radius * Math.Sin(angle)));
        }
    }

    private static List<Point2D> StripClosingAndDuplicates(IReadOnlyList<Point2D> polygon)
    {
        var result = new List<Point2D>(polygon.Count);
        for (var i = 0; i < polygon.Count; i++)
        {
            var pt = polygon[i];
            if (result.Count == 0 || result[^1].DistanceTo(pt) > GeometryEpsilon)
            {
                result.Add(pt);
            }
        }

        if (result.Count > 1 && result[^1].DistanceTo(result[0]) <= GeometryEpsilon)
        {
            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    private static double ComputeSignedAreaDoubled(IReadOnlyList<Point2D> polygon)
    {
        double sum = 0.0;
        var n = polygon.Count;
        for (var i = 0; i < n; i++)
        {
            var p1 = polygon[i];
            var p2 = polygon[(i + 1) % n];
            sum += p1.X * p2.Y - p2.X * p1.Y;
        }

        return sum;
    }

    private static bool SegmentsIntersect(Point2D a1, Point2D a2, Point2D b1, Point2D b2)
    {
        var minAx = Math.Min(a1.X, a2.X);
        var maxAx = Math.Max(a1.X, a2.X);
        var minAy = Math.Min(a1.Y, a2.Y);
        var maxAy = Math.Max(a1.Y, a2.Y);
        var minBx = Math.Min(b1.X, b2.X);
        var maxBx = Math.Max(b1.X, b2.X);
        var minBy = Math.Min(b1.Y, b2.Y);
        var maxBy = Math.Max(b1.Y, b2.Y);

        if (maxAx < minBx - GeometryEpsilon || maxBx < minAx - GeometryEpsilon
            || maxAy < minBy - GeometryEpsilon || maxBy < minAy - GeometryEpsilon)
        {
            return false;
        }

        var d1 = Cross(b1, b2, a1);
        var d2 = Cross(b1, b2, a2);
        var d3 = Cross(a1, a2, b1);
        var d4 = Cross(a1, a2, b2);

        if (((d1 > GeometryEpsilon && d2 < -GeometryEpsilon) || (d1 < -GeometryEpsilon && d2 > GeometryEpsilon))
            && ((d3 > GeometryEpsilon && d4 < -GeometryEpsilon) || (d3 < -GeometryEpsilon && d4 > GeometryEpsilon)))
        {
            return true;
        }

        if (Math.Abs(d1) <= GeometryEpsilon && OnSegment(b1, b2, a1)) return true;
        if (Math.Abs(d2) <= GeometryEpsilon && OnSegment(b1, b2, a2)) return true;
        if (Math.Abs(d3) <= GeometryEpsilon && OnSegment(a1, a2, b1)) return true;
        if (Math.Abs(d4) <= GeometryEpsilon && OnSegment(a1, a2, b2)) return true;

        return false;
    }

    private static double Cross(Point2D a, Point2D b, Point2D c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static bool OnSegment(Point2D a, Point2D b, Point2D p)
        => p.X >= Math.Min(a.X, b.X) - GeometryEpsilon
        && p.X <= Math.Max(a.X, b.X) + GeometryEpsilon
        && p.Y >= Math.Min(a.Y, b.Y) - GeometryEpsilon
        && p.Y <= Math.Max(a.Y, b.Y) + GeometryEpsilon;

    private static Point2D[] CreateCollapsedRing(Point2D pt, int sampleCount)
    {
        var ring = new Point2D[sampleCount];
        Array.Fill(ring, pt);
        return ring;
    }

    private static void ValidateSampleCount(int sampleCount)
    {
        if (sampleCount < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleCount), sampleCount, "sampleCount must be >= 3.");
        }
    }
}
