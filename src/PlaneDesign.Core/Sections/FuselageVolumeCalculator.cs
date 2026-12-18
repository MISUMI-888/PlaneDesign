using System.Text.RegularExpressions;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Sections;

public sealed record FuselageVolumeResult(
    double GrossVolumeCm3,
    double HollowVolumeCm3,
    double NetFoamVolumeCm3,
    double CenterOfGravityXMm,
    double FoamMassGrams,
    int SampleSlices,
    IReadOnlyList<string> Warnings);

public static partial class FuselageVolumeCalculator
{
    private const double BoundaryOffsetMm = 1e-4;
    private const double DeduplicationEpsilonMm = 1e-8;
    private const int DiscontinuityBisectionSteps = 6;

    [GeneratedRegex(@"X=-?\d+(?:\.\d+)?mm", RegexOptions.CultureInvariant)]
    private static partial Regex XCoordinatePattern();

    public static FuselageVolumeResult Calculate(
        FuselagePart fuselage,
        double foamDensityGPerCm3 = 0.0104,
        int slices = 100)
    {
        ArgumentNullException.ThrowIfNull(fuselage);
        fuselage.Validate();

        if (fuselage.Stations.Count < 2)
        {
            throw new ArgumentException(
                "Fuselage must have at least 2 stations to calculate volume.",
                nameof(fuselage));
        }

        NumericGuards.EnsurePositive(foamDensityGPerCm3, nameof(foamDensityGPerCm3));
        if (slices < 4)
        {
            throw new ArgumentOutOfRangeException(nameof(slices), slices, "slices must be >= 4.");
        }

        var xMin = fuselage.Stations[0].XMm;
        var xMax = fuselage.Stations[^1].XMm;
        if (xMax <= xMin)
        {
            throw new ArgumentException(
                $"Fuselage station X range [{xMin}, {xMax}] must have positive length.",
                nameof(fuselage));
        }

        var warningAggregator = new WarningAggregator();
        var cachedFuselage = BuildStationCachedFuselage(fuselage);
        var evalCache = new Dictionary<double, HollowSectionResult>();

        HollowSectionResult EvaluateCached(double x)
        {
            if (evalCache.TryGetValue(x, out var existing))
            {
                return existing;
            }

            var evaluated = HollowSectionEngine.EvaluateAtX(cachedFuselage, x);
            evalCache[x] = evaluated;
            foreach (var w in evaluated.Warnings)
            {
                warningAggregator.Add(w, x);
            }

            return evaluated;
        }

        var breakpoints = BuildBreakpoints(fuselage, xMin, xMax, warningAggregator.AddGeneral);
        var grid = BuildSubdividedGrid(breakpoints, slices);

        var samples = new List<(double X, HollowSectionResult Section)>(grid.Count);
        for (var i = 0; i < grid.Count; i++)
        {
            var x = grid[i];
            samples.Add((x, EvaluateCached(x)));
        }

        // 中空自動打ち切り等で隣接点間の IsHollow が切り替わる区間を二分探索で細分割し積分誤差を抑える
        var refinedSamples = RefineHollowDiscontinuities(samples, EvaluateCached);

        var grossMm3 = 0.0;
        var hollowMm3 = 0.0;
        var netMm3 = 0.0;
        var momentMm4 = 0.0;

        for (var i = 0; i < refinedSamples.Count - 1; i++)
        {
            var (x0, s0) = refinedSamples[i];
            var (x1, s1) = refinedSamples[i + 1];
            var dx = x1 - x0;
            if (dx <= 0.0)
            {
                continue;
            }

            var outer0 = Math.Max(0.0, s0.OuterAreaMm2);
            var outer1 = Math.Max(0.0, s1.OuterAreaMm2);
            var inner0 = Math.Max(0.0, s0.InnerAreaMm2);
            var inner1 = Math.Max(0.0, s1.InnerAreaMm2);
            var net0 = Math.Max(0.0, s0.NetAreaMm2);
            var net1 = Math.Max(0.0, s1.NetAreaMm2);

            grossMm3 += 0.5 * (outer0 + outer1) * dx;
            hollowMm3 += 0.5 * (inner0 + inner1) * dx;
            netMm3 += 0.5 * (net0 + net1) * dx;
            momentMm4 += 0.5 * (x0 * net0 + x1 * net1) * dx;
        }

        var grossVolumeCm3 = grossMm3 / 1000.0;
        var hollowVolumeCm3 = hollowMm3 / 1000.0;
        var netFoamVolumeCm3 = netMm3 / 1000.0;
        var foamMassGrams = netFoamVolumeCm3 * foamDensityGPerCm3;

        double cgXMm;
        if (netMm3 > 1e-12)
        {
            cgXMm = momentMm4 / netMm3;
        }
        else
        {
            cgXMm = 0.5 * (xMin + xMax);
            warningAggregator.AddGeneral("正味発泡材体積が 0 のため、重心 X 座標には全長の中点を返しました。");
        }

        return new FuselageVolumeResult(
            GrossVolumeCm3: grossVolumeCm3,
            HollowVolumeCm3: hollowVolumeCm3,
            NetFoamVolumeCm3: netFoamVolumeCm3,
            CenterOfGravityXMm: cgXMm,
            FoamMassGrams: foamMassGrams,
            SampleSlices: Math.Max(1, refinedSamples.Count - 1),
            Warnings: warningAggregator.BuildMessages());
    }

    private static FuselagePart BuildStationCachedFuselage(FuselagePart fuselage)
    {
        var cachedStations = new FuselageStation[fuselage.Stations.Count];
        for (var i = 0; i < fuselage.Stations.Count; i++)
        {
            var st = fuselage.Stations[i];
            var contour = CrossSectionGenerator.GenerateStationContour(st, CrossSectionGenerator.DefaultSampleCount);
            cachedStations[i] = st with
            {
                Preset = SectionPresetKind.Custom,
                CustomContour = contour
            };
        }

        return fuselage with { Stations = cachedStations };
    }

    private static List<(double X, HollowSectionResult Section)> RefineHollowDiscontinuities(
        List<(double X, HollowSectionResult Section)> samples,
        Func<double, HollowSectionResult> evaluateAtX)
    {
        var refined = new List<(double X, HollowSectionResult Section)>(samples.Count + 16);

        for (var i = 0; i < samples.Count - 1; i++)
        {
            var left = samples[i];
            var right = samples[i + 1];
            refined.Add(left);

            var span = right.X - left.X;
            if (left.Section.IsHollow != right.Section.IsHollow
                && !left.Section.IsBulkhead
                && !right.Section.IsBulkhead
                && span > 1e-3)
            {
                var lo = left.X;
                var hi = right.X;
                var loIsHollow = left.Section.IsHollow;
                var interior = new List<(double X, HollowSectionResult Section)>(DiscontinuityBisectionSteps);

                for (var iter = 0; iter < DiscontinuityBisectionSteps; iter++)
                {
                    var mid = 0.5 * (lo + hi);
                    if (mid <= lo || mid >= hi)
                    {
                        break;
                    }

                    var midSec = evaluateAtX(mid);
                    interior.Add((mid, midSec));

                    if (midSec.IsHollow == loIsHollow)
                    {
                        lo = mid;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                if (interior.Count > 0)
                {
                    interior.Sort((a, b) => a.X.CompareTo(b.X));
                    foreach (var pt in interior)
                    {
                        if (pt.X > refined[^1].X && pt.X < right.X)
                        {
                            refined.Add(pt);
                        }
                    }
                }
            }
        }

        refined.Add(samples[^1]);
        return refined;
    }

    private static List<double> BuildBreakpoints(
        FuselagePart fuselage,
        double xMin,
        double xMax,
        Action<string> addWarning)
    {
        var profileCount = fuselage.WidthProfile.Count
            + fuselage.TopProfile.Count
            + fuselage.BottomProfile.Count
            + fuselage.CenterlineZ.Count;

        var raw = new List<double>(fuselage.Stations.Count + fuselage.HollowZones.Count * 6 + profileCount + 2)
        {
            xMin,
            xMax
        };

        foreach (var station in fuselage.Stations)
        {
            raw.Add(station.XMm);
        }

        AddProfileBreakpoints(raw, fuselage.WidthProfile, xMin, xMax);
        AddProfileBreakpoints(raw, fuselage.TopProfile, xMin, xMax);
        AddProfileBreakpoints(raw, fuselage.BottomProfile, xMin, xMax);
        AddProfileBreakpoints(raw, fuselage.CenterlineZ, xMin, xMax);

        var totalLen = xMax - xMin;
        foreach (var zone in fuselage.HollowZones)
        {
            if (zone.XEndMm <= xMin || zone.XStartMm >= xMax)
            {
                addWarning(
                    $"中空区間 [{zone.XStartMm:F2}, {zone.XEndMm:F2}] mm は胴体範囲 [{xMin:F2}, {xMax:F2}] mm の外側にあるため無視されました。");
                continue;
            }

            if (zone.XStartMm < xMin || zone.XEndMm > xMax)
            {
                addWarning(
                    $"中空区間 [{zone.XStartMm:F2}, {zone.XEndMm:F2}] mm の一部が胴体範囲 [{xMin:F2}, {xMax:F2}] mm を超えているためクリップしました。");
            }

            var zStart = Math.Clamp(zone.XStartMm, xMin, xMax);
            var zEnd = Math.Clamp(zone.XEndMm, xMin, xMax);
            var span = zEnd - zStart;
            if (span <= 0.0)
            {
                continue;
            }

            var eps = Math.Min(BoundaryOffsetMm, Math.Min(span, totalLen) * 0.1);
            raw.Add(zStart);
            raw.Add(zEnd);

            if (eps > 0.0)
            {
                if (zStart - eps > xMin)
                {
                    raw.Add(zStart - eps);
                }
                if (zStart + eps < zEnd)
                {
                    raw.Add(zStart + eps);
                }
                if (zEnd - eps > zStart)
                {
                    raw.Add(zEnd - eps);
                }
                if (zEnd + eps < xMax)
                {
                    raw.Add(zEnd + eps);
                }
            }
        }

        raw.Sort();

        // 超短胴体 (totalLen <= DeduplicationEpsilonMm) でも開始・終了の 2 点を必ず保持する
        var dedupEps = Math.Min(DeduplicationEpsilonMm, totalLen * 1e-4);
        var unique = new List<double>(raw.Count) { xMin };
        for (var i = 0; i < raw.Count; i++)
        {
            var val = raw[i];
            if (val > xMin && val < xMax && val - unique[^1] > dedupEps)
            {
                unique.Add(val);
            }
        }

        if (unique.Count >= 2 && xMax - unique[^1] <= dedupEps)
        {
            unique[^1] = xMax;
        }
        else
        {
            unique.Add(xMax);
        }

        return unique;
    }

    private static void AddProfileBreakpoints(
        List<double> raw,
        IReadOnlyList<Point2D> profile,
        double xMin,
        double xMax)
    {
        foreach (var pt in profile)
        {
            if (pt.X > xMin && pt.X < xMax)
            {
                raw.Add(pt.X);
            }
        }
    }

    private static List<double> BuildSubdividedGrid(IReadOnlyList<double> breakpoints, int targetSlices)
    {
        var intervalCount = breakpoints.Count - 1;
        var counts = new int[intervalCount];
        for (var i = 0; i < intervalCount; i++)
        {
            counts[i] = 1;
        }

        var remaining = targetSlices - intervalCount;
        if (remaining > 0)
        {
            var lengths = new double[intervalCount];
            var eligible = new bool[intervalCount];
            var totalEligibleLen = 0.0;

            for (var i = 0; i < intervalCount; i++)
            {
                lengths[i] = breakpoints[i + 1] - breakpoints[i];
                if (lengths[i] > BoundaryOffsetMm * 5.0)
                {
                    eligible[i] = true;
                    totalEligibleLen += lengths[i];
                }
            }

            if (totalEligibleLen <= 0.0)
            {
                for (var i = 0; i < intervalCount; i++)
                {
                    eligible[i] = true;
                    totalEligibleLen += lengths[i];
                }
            }

            var remainders = new (int Index, double Fraction)[intervalCount];
            var allocated = 0;

            for (var i = 0; i < intervalCount; i++)
            {
                if (!eligible[i] || totalEligibleLen <= 0.0)
                {
                    remainders[i] = (i, 0.0);
                    continue;
                }

                var exact = remaining * (lengths[i] / totalEligibleLen);
                var whole = (int)Math.Floor(exact);
                counts[i] += whole;
                allocated += whole;
                remainders[i] = (i, exact - whole);
            }

            var leftover = remaining - allocated;
            if (leftover > 0)
            {
                Array.Sort(remainders, (a, b) => b.Fraction.CompareTo(a.Fraction));
                for (var k = 0; k < leftover && k < remainders.Length; k++)
                {
                    counts[remainders[k].Index]++;
                }
            }
        }

        var totalSubdivisions = counts.Sum();
        var grid = new List<double>(totalSubdivisions + 1) { breakpoints[0] };

        for (var i = 0; i < intervalCount; i++)
        {
            var a = breakpoints[i];
            var b = breakpoints[i + 1];
            var n = counts[i];
            for (var step = 1; step <= n; step++)
            {
                var x = step == n ? b : a + (b - a) * step / n;
                grid.Add(x);
            }
        }

        return grid;
    }

    private sealed class WarningAggregator
    {
        private sealed class Bucket
        {
            public required string RepresentativeMessage { get; init; }
            public int Count { get; set; }
            public double MinX { get; set; }
            public double MaxX { get; set; }
            public bool HasXRange { get; init; }
        }

        private readonly Dictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);
        private readonly List<string> _order = [];

        public void AddGeneral(string message)
        {
            var key = $"general:{message}";
            if (_buckets.ContainsKey(key))
            {
                return;
            }

            _buckets[key] = new Bucket
            {
                RepresentativeMessage = message,
                Count = 1,
                HasXRange = false
            };
            _order.Add(key);
        }

        public void Add(string message, double xMm)
        {
            var key = ClassifyWarningKey(message);
            if (_buckets.TryGetValue(key, out var bucket))
            {
                bucket.Count++;
                if (xMm < bucket.MinX) bucket.MinX = xMm;
                if (xMm > bucket.MaxX) bucket.MaxX = xMm;
                return;
            }

            _buckets[key] = new Bucket
            {
                RepresentativeMessage = message,
                Count = 1,
                MinX = xMm,
                MaxX = xMm,
                HasXRange = true
            };
            _order.Add(key);
        }

        public IReadOnlyList<string> BuildMessages()
        {
            var list = new List<string>(_order.Count);
            foreach (var key in _order)
            {
                var b = _buckets[key];
                if (!b.HasXRange || b.Count == 1)
                {
                    list.Add(b.RepresentativeMessage);
                }
                else
                {
                    list.Add($"{b.RepresentativeMessage}（計 {b.Count} 断面: X={b.MinX:F2}〜{b.MaxX:F2}mm）");
                }
            }
            return list;
        }

        private static string ClassifyWarningKey(string message)
        {
            if (message.Contains("中空化を自動打ち切り", StringComparison.Ordinal)
                || message.Contains("中空化を中止", StringComparison.Ordinal))
            {
                return "category:hollow_cutoff";
            }

            if (message.Contains("内周最小フィレット半径を", StringComparison.Ordinal))
            {
                return "category:inner_fillet_shrink";
            }

            if (message.Contains("自己交差", StringComparison.Ordinal))
            {
                return "category:self_intersection";
            }

            if (message.Contains("面積がほぼ 0", StringComparison.Ordinal))
            {
                return "category:zero_area";
            }

            if (message.Contains("ステーション範囲", StringComparison.Ordinal))
            {
                return "category:out_of_range";
            }

            return $"normalized:{XCoordinatePattern().Replace(message, "X=*mm")}";
        }
    }
}
