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
    /// 1 回の検証で受け付けるセグメント数の上限。
    /// 端点探索の計算量とメモリ使用量を抑えるためのガード。
    /// </summary>
    public const int MaxSegments = 10_000;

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
        if (segments.Count > MaxSegments)
        {
            throw new ArgumentException(
                $"セグメント数 ({segments.Count}) が上限 ({MaxSegments}) を超えています。",
                nameof(segments));
        }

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

        var cellSize = ComputeGridCellSize(toleranceMm);
        var grid = BuildEndpointGrid(endpoints, cellSize);

        var loopCount = CountConnectedComponents(segments.Count, endpoints, toleranceMm, cellSize, grid);
        var openWarnings = new List<OpenEndpointWarning>();
        EndpointKdNode? nearestTree = null;

        for (var i = 0; i < endpoints.Count; i++)
        {
            var current = endpoints[i];
            var proximity = SearchWithinTolerance(endpoints, segments, i, toleranceMm, cellSize, grid);
            var connectedCount = proximity.ConnectedCount;
            var nearestIndex = proximity.NearestIndex;
            var nearestDist = proximity.NearestDistance;

            if (connectedCount == 0)
            {
                // 許容誤差内に候補がない場合は、警告メッセージ用の真の最近傍を kd-tree で求める。
                nearestTree ??= BuildEndpointKdTree(endpoints);
                var exactNearest = SearchNearestWithKdTree(nearestTree, endpoints, segments, i, toleranceMm);
                nearestIndex = exactNearest.Index;
                nearestDist = exactNearest.Distance;
            }

            if (connectedCount == 0)
            {
                var nearest = nearestIndex >= 0 ? endpoints[nearestIndex] : null;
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

    private static double ComputeGridCellSize(double toleranceMm)
    {
        if (toleranceMm <= 0.0)
        {
            // 許容誤差 0 では完全一致する端点のみが接続する。正のセル幅なら同一座標は同じセルに入る。
            return 1.0;
        }

        // 境界上 (距離 == tolerance) の点が除算の丸めで 2 セル離れて見落とされないよう、
        // セル幅を許容誤差よりごく僅かに広げる。
        var cellSize = toleranceMm * (1.0 + 1e-9);
        return double.IsFinite(cellSize) && cellSize > 0.0 ? cellSize : toleranceMm;
    }

    private static long ToCellCoordinate(double value, double cellSize)
    {
        var cell = Math.Floor(value / cellSize);
        if (double.IsNaN(cell))
        {
            return 0;
        }
        if (cell >= long.MaxValue)
        {
            return long.MaxValue;
        }
        if (cell <= long.MinValue)
        {
            return long.MinValue;
        }
        return (long)cell;
    }

    private static Dictionary<(long X, long Y), List<int>> BuildEndpointGrid(
        IReadOnlyList<EndpointRef> endpoints,
        double cellSize)
    {
        var grid = new Dictionary<(long X, long Y), List<int>>(endpoints.Count);
        for (var i = 0; i < endpoints.Count; i++)
        {
            var position = endpoints[i].Position;
            var key = (
                ToCellCoordinate(position.X, cellSize),
                ToCellCoordinate(position.Y, cellSize));
            if (!grid.TryGetValue(key, out var bucket))
            {
                bucket = [];
                grid[key] = bucket;
            }
            bucket.Add(i);
        }
        return grid;
    }

    private readonly record struct ProximitySearchResult(
        int ConnectedCount,
        int NearestIndex,
        double NearestDistance);

    private static ProximitySearchResult SearchWithinTolerance(
        IReadOnlyList<EndpointRef> endpoints,
        IReadOnlyList<Segment2D> segments,
        int endpointIndex,
        double toleranceMm,
        double cellSize,
        Dictionary<(long X, long Y), List<int>> grid)
    {
        var current = endpoints[endpointIndex];
        var cellX = ToCellCoordinate(current.Position.X, cellSize);
        var cellY = ToCellCoordinate(current.Position.Y, cellSize);
        // 同一セグメントの反対側端点は、非縮退の自己閉合セグメント (全周円弧など) の場合のみ接続候補に含める
        var selfClosing = IsSelfClosingCandidate(segments[current.SegmentIndex], toleranceMm);

        var connectedCount = 0;
        var nearestIndex = -1;
        var nearestDistance = double.PositiveInfinity;

        for (var dx = -1; dx <= 1; dx++)
        {
            for (var dy = -1; dy <= 1; dy++)
            {
                if (!grid.TryGetValue((cellX + dx, cellY + dy), out var bucket))
                {
                    continue;
                }

                foreach (var j in bucket)
                {
                    if (j == endpointIndex)
                    {
                        continue;
                    }

                    var candidate = endpoints[j];
                    if (current.SegmentIndex == candidate.SegmentIndex && !selfClosing)
                    {
                        continue;
                    }

                    var dist = current.Position.DistanceTo(candidate.Position);
                    if (dist <= toleranceMm)
                    {
                        connectedCount++;
                    }

                    if (dist < nearestDistance
                        || (dist == nearestDistance && (nearestIndex < 0 || j < nearestIndex)))
                    {
                        nearestDistance = dist;
                        nearestIndex = j;
                    }
                }
            }
        }

        return new ProximitySearchResult(connectedCount, nearestIndex, nearestDistance);
    }

    private static int CountConnectedComponents(
        int segmentCount,
        IReadOnlyList<EndpointRef> endpoints,
        double toleranceMm,
        double cellSize,
        Dictionary<(long X, long Y), List<int>> grid)
    {
        var parent = new int[segmentCount];
        for (var i = 0; i < segmentCount; i++)
        {
            parent[i] = i;
        }

        var components = segmentCount;
        for (var i = 0; i < endpoints.Count; i++)
        {
            var current = endpoints[i];
            var cellX = ToCellCoordinate(current.Position.X, cellSize);
            var cellY = ToCellCoordinate(current.Position.Y, cellSize);
            for (var dx = -1; dx <= 1; dx++)
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    if (!grid.TryGetValue((cellX + dx, cellY + dy), out var bucket))
                    {
                        continue;
                    }

                    foreach (var j in bucket)
                    {
                        if (j <= i)
                        {
                            continue;
                        }

                        var candidate = endpoints[j];
                        if (current.SegmentIndex == candidate.SegmentIndex)
                        {
                            continue;
                        }

                        if (current.Position.DistanceTo(candidate.Position) <= toleranceMm)
                        {
                            var ra = Find(parent, current.SegmentIndex);
                            var rb = Find(parent, candidate.SegmentIndex);
                            if (ra != rb)
                            {
                                parent[rb] = ra;
                                components--;
                            }
                        }
                    }
                }
            }
        }

        return components;
    }

    private static (int Index, double Distance) SearchNearestWithKdTree(
        EndpointKdNode? root,
        IReadOnlyList<EndpointRef> endpoints,
        IReadOnlyList<Segment2D> segments,
        int endpointIndex,
        double toleranceMm)
    {
        var query = endpoints[endpointIndex];
        var selfClosing = IsSelfClosingCandidate(segments[query.SegmentIndex], toleranceMm);
        var bestIndex = -1;
        var bestDistance = double.PositiveInfinity;

        Visit(root);

        return (bestIndex, bestDistance);

        void Visit(EndpointKdNode? node)
        {
            if (node is null)
            {
                return;
            }

            if (bestIndex >= 0)
            {
                var margin = Math.Max(1e-9, bestDistance * 1e-12);
                if (MinDistanceToBounds(node, query.Position) > bestDistance + margin)
                {
                    return;
                }
            }

            var candidateIndex = node.EndpointIndex;
            if (candidateIndex != endpointIndex)
            {
                var candidate = endpoints[candidateIndex];
                if (candidate.SegmentIndex != query.SegmentIndex || selfClosing)
                {
                    var dist = query.Position.DistanceTo(candidate.Position);
                    if (dist < bestDistance
                        || (dist == bestDistance && (bestIndex < 0 || candidateIndex < bestIndex)))
                    {
                        bestDistance = dist;
                        bestIndex = candidateIndex;
                    }
                }
            }

            var left = node.Left;
            var right = node.Right;
            if (left is not null && right is not null)
            {
                var leftLower = MinDistanceToBounds(left, query.Position);
                var rightLower = MinDistanceToBounds(right, query.Position);
                if (leftLower <= rightLower)
                {
                    Visit(left);
                    Visit(right);
                }
                else
                {
                    Visit(right);
                    Visit(left);
                }
            }
            else
            {
                Visit(left);
                Visit(right);
            }
        }
    }

    private static double MinDistanceToBounds(EndpointKdNode node, Point2D point)
    {
        var dx = point.X < node.MinX ? node.MinX - point.X
            : point.X > node.MaxX ? point.X - node.MaxX
            : 0.0;
        var dy = point.Y < node.MinY ? node.MinY - point.Y
            : point.Y > node.MaxY ? point.Y - node.MaxY
            : 0.0;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static EndpointKdNode? BuildEndpointKdTree(IReadOnlyList<EndpointRef> endpoints)
    {
        if (endpoints.Count == 0)
        {
            return null;
        }

        var indices = new int[endpoints.Count];
        for (var i = 0; i < indices.Length; i++)
        {
            indices[i] = i;
        }

        var comparerX = new EndpointCoordinateComparer(endpoints, useX: true);
        var comparerY = new EndpointCoordinateComparer(endpoints, useX: false);
        return BuildEndpointKdNode(endpoints, indices, 0, endpoints.Count, comparerX, comparerY);
    }

    private static EndpointKdNode? BuildEndpointKdNode(
        IReadOnlyList<EndpointRef> endpoints,
        int[] indices,
        int start,
        int count,
        IComparer<int> comparerX,
        IComparer<int> comparerY)
    {
        if (count <= 0)
        {
            return null;
        }

        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        for (var k = start; k < start + count; k++)
        {
            var position = endpoints[indices[k]].Position;
            if (position.X < minX) minX = position.X;
            if (position.X > maxX) maxX = position.X;
            if (position.Y < minY) minY = position.Y;
            if (position.Y > maxY) maxY = position.Y;
        }

        var useX = maxX - minX >= maxY - minY;
        Array.Sort(indices, start, count, useX ? comparerX : comparerY);

        var mid = start + count / 2;
        var endpointIndex = indices[mid];
        var leftCount = mid - start;
        var left = BuildEndpointKdNode(endpoints, indices, start, leftCount, comparerX, comparerY);
        var rightStart = mid + 1;
        var right = BuildEndpointKdNode(endpoints, indices, rightStart, start + count - rightStart, comparerX, comparerY);

        return new EndpointKdNode(endpointIndex, left, right, minX, maxX, minY, maxY);
    }

    private sealed record EndpointKdNode(
        int EndpointIndex,
        EndpointKdNode? Left,
        EndpointKdNode? Right,
        double MinX,
        double MaxX,
        double MinY,
        double MaxY);

    private sealed class EndpointCoordinateComparer(IReadOnlyList<EndpointRef> endpoints, bool useX) : IComparer<int>
    {
        public int Compare(int a, int b)
        {
            var pa = endpoints[a].Position;
            var pb = endpoints[b].Position;
            if (useX)
            {
                var cmpX = pa.X.CompareTo(pb.X);
                return cmpX != 0 ? cmpX : pa.Y.CompareTo(pb.Y);
            }
            var cmpY = pa.Y.CompareTo(pb.Y);
            return cmpY != 0 ? cmpY : pa.X.CompareTo(pb.X);
        }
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
