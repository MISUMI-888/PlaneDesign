using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Geometry;

public sealed record EndpointRef(int SegmentIndex, Guid SegmentId, bool IsStart, Point2D Position);

public sealed record OpenEndpointWarning(
    EndpointRef Endpoint,
    EndpointRef? NearestOtherEndpoint,
    double? NearestDistanceMm,
    string Message);

public sealed record ClosedLoopValidationResult(
    bool IsClosed,
    int SegmentCount,
    double ToleranceMm,
    IReadOnlyList<OpenEndpointWarning> OpenEndpoints,
    IReadOnlyList<string> Warnings,
    int LoopCount = 0);

public static class ClosedLoopValidator
{
    public const double DefaultToleranceMm = 0.1;

    /// <summary>
    /// セグメント群が閉ループを構成しているかを検証し、許容誤差を超える開いた端点を検出する。
    /// </summary>
    public static ClosedLoopValidationResult Validate(
        IReadOnlyList<Segment2D> segments,
        double toleranceMm = DefaultToleranceMm,
        bool requireSingleLoop = true)
    {
        ArgumentNullException.ThrowIfNull(segments);
        NumericGuards.EnsureNonNegative(toleranceMm, nameof(toleranceMm));

        if (segments.Count == 0)
        {
            return new ClosedLoopValidationResult(
                IsClosed: false,
                SegmentCount: 0,
                ToleranceMm: toleranceMm,
                OpenEndpoints: [],
                Warnings: ["輪郭にセグメントが存在しません。"],
                LoopCount: 0);
        }

        var generalWarnings = new List<string>();
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            ArgumentNullException.ThrowIfNull(seg, nameof(segments));
            seg.Validate();
            if (IsZeroLengthSegment(seg))
            {
                generalWarnings.Add($"セグメント #{i} の長さが 0 に近く縮退しています。");
            }
        }

        var endpoints = new List<EndpointRef>(segments.Count * 2);
        for (var i = 0; i < segments.Count; i++)
        {
            endpoints.Add(new EndpointRef(i, segments[i].Id, true, segments[i].StartPoint));
            endpoints.Add(new EndpointRef(i, segments[i].Id, false, segments[i].EndPoint));
        }

        var loopCount = CountConnectedComponents(segments.Count, endpoints, toleranceMm);
        var openWarnings = new List<OpenEndpointWarning>();

        for (var i = 0; i < endpoints.Count; i++)
        {
            var current = endpoints[i];
            var connectedCount = 0;
            EndpointRef? nearest = null;
            var nearestDist = double.PositiveInfinity;

            for (var j = 0; j < endpoints.Count; j++)
            {
                if (i == j) continue;
                var candidate = endpoints[j];

                // 同一セグメントの反対側端点は、非縮退の自己閉合セグメント (全周円弧など) の場合のみ接続候補に含める
                if (current.SegmentIndex == candidate.SegmentIndex
                    && !IsSelfClosingCandidate(segments[current.SegmentIndex], toleranceMm))
                {
                    continue;
                }

                var dist = current.Position.DistanceTo(candidate.Position);
                if (dist < nearestDist)
                {
                    nearestDist = dist;
                    nearest = candidate;
                }

                if (dist <= toleranceMm)
                {
                    connectedCount++;
                }
            }

            if (connectedCount == 0)
            {
                var endLabel = current.IsStart ? "始点" : "終点";
                var distText = nearest is not null
                    ? $"最近傍端点との距離: {nearestDist:F3}mm (許容値: {toleranceMm:F3}mm)"
                    : "接続候補の端点なし";
                var msg = $"セグメント #{current.SegmentIndex} の{endLabel} ({current.Position.X:F2}, {current.Position.Y:F2}) が未接続です。{distText}";
                openWarnings.Add(new OpenEndpointWarning(
                    current,
                    nearest,
                    nearest is not null ? nearestDist : null,
                    msg));
                generalWarnings.Add(msg);
            }
            else if (connectedCount > 1)
            {
                var endLabel = current.IsStart ? "始点" : "終点";
                generalWarnings.Add(
                    $"セグメント #{current.SegmentIndex} の{endLabel} ({current.Position.X:F2}, {current.Position.Y:F2}) に {connectedCount + 1} 本のセグメントが集まっており、分岐しています。");
            }
        }

        if (requireSingleLoop && loopCount > 1)
        {
            generalWarnings.Add($"複数の独立したループ ({loopCount} 個) が検出されました。単一の閉ループである必要があります。");
        }

        var isClosed = openWarnings.Count == 0 && generalWarnings.Count == 0;
        return new ClosedLoopValidationResult(
            IsClosed: isClosed,
            SegmentCount: segments.Count,
            ToleranceMm: toleranceMm,
            OpenEndpoints: openWarnings,
            Warnings: generalWarnings,
            LoopCount: loopCount);
    }

    /// <summary>
    /// 指定された 2 つの端点を中点へ引き寄せて接続した新しいセグメント列を返す。
    /// </summary>
    public static IReadOnlyList<Segment2D> JoinEndpoints(
        IReadOnlyList<Segment2D> segments,
        EndpointRef first,
        EndpointRef second,
        Point2D? targetPoint = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.SegmentIndex < 0 || first.SegmentIndex >= segments.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(first), "SegmentIndex is out of range.");
        }
        if (second.SegmentIndex < 0 || second.SegmentIndex >= segments.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(second), "SegmentIndex is out of range.");
        }
        if (segments[first.SegmentIndex].Id != first.SegmentId)
        {
            throw new ArgumentException("first.SegmentId does not match segments[first.SegmentIndex].Id.", nameof(first));
        }
        if (segments[second.SegmentIndex].Id != second.SegmentId)
        {
            throw new ArgumentException("second.SegmentId does not match segments[second.SegmentIndex].Id.", nameof(second));
        }
        if (first.SegmentIndex == second.SegmentIndex && first.IsStart == second.IsStart)
        {
            throw new ArgumentException("Cannot join an endpoint to itself.", nameof(second));
        }

        var joinPos = targetPoint ?? first.Position.MidpointTo(second.Position);
        NumericGuards.EnsureFinite(joinPos, nameof(targetPoint));

        var result = segments.ToArray();

        if (first.SegmentIndex == second.SegmentIndex)
        {
            var seg = result[first.SegmentIndex];
            var newStart = first.IsStart || second.IsStart ? joinPos : seg.StartPoint;
            var newEnd = !first.IsStart || !second.IsStart ? joinPos : seg.EndPoint;
            result[first.SegmentIndex] = seg.WithEndpoints(newStart, newEnd);
            return result;
        }

        result[first.SegmentIndex] = UpdateSingleEndpoint(result[first.SegmentIndex], first.IsStart, joinPos);
        result[second.SegmentIndex] = UpdateSingleEndpoint(result[second.SegmentIndex], second.IsStart, joinPos);
        return result;
    }

    private static Segment2D UpdateSingleEndpoint(Segment2D segment, bool isStart, Point2D newPoint) =>
        isStart
            ? segment.WithEndpoints(newPoint, segment.EndPoint)
            : segment.WithEndpoints(segment.StartPoint, newPoint);

    private static bool IsZeroLengthSegment(Segment2D segment) => segment switch
    {
        LineSegment2D line => line.Length <= 1e-9,
        ArcSegment2D arc => arc.ArcLength <= 1e-9,
        CubicBezierSegment2D bez =>
            bez.P0.DistanceTo(bez.P1) + bez.P1.DistanceTo(bez.P2) + bez.P2.DistanceTo(bez.P3) <= 1e-9,
        _ => segment.StartPoint.DistanceTo(segment.EndPoint) <= 1e-9
    };

    private static bool IsSelfClosingCandidate(Segment2D segment, double toleranceMm) => segment switch
    {
        LineSegment2D => false,
        ArcSegment2D arc => arc.ArcLength > Math.Max(toleranceMm, 1e-9),
        CubicBezierSegment2D bez =>
            (bez.P0.DistanceTo(bez.P1) + bez.P1.DistanceTo(bez.P2) + bez.P2.DistanceTo(bez.P3)) > Math.Max(toleranceMm, 1e-9),
        _ => false
    };

    private static int CountConnectedComponents(
        int segmentCount,
        IReadOnlyList<EndpointRef> endpoints,
        double toleranceMm)
    {
        var parent = new int[segmentCount];
        for (var i = 0; i < segmentCount; i++)
        {
            parent[i] = i;
        }

        var components = segmentCount;
        for (var i = 0; i < endpoints.Count; i++)
        {
            for (var j = i + 1; j < endpoints.Count; j++)
            {
                if (endpoints[i].SegmentIndex == endpoints[j].SegmentIndex)
                {
                    continue;
                }

                if (endpoints[i].Position.DistanceTo(endpoints[j].Position) <= toleranceMm)
                {
                    var ra = Find(parent, endpoints[i].SegmentIndex);
                    var rb = Find(parent, endpoints[j].SegmentIndex);
                    if (ra != rb)
                    {
                        parent[rb] = ra;
                        components--;
                    }
                }
            }
        }

        return components;
    }

    private static int Find(int[] parent, int x)
    {
        while (parent[x] != x)
        {
            parent[x] = parent[parent[x]];
            x = parent[x];
        }
        return x;
    }
}
