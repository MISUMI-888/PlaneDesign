using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class GeometryTests
{
    private const double Eps = 1e-9;

    [Fact]
    public void LineSegment_Tessellation_PreservesEndpointsAndMidpoint()
    {
        var start = new Point2D(10.0, -5.0);
        var end = new Point2D(40.0, 15.0);
        var line = new LineSegment2D(start, end);

        var points = line.Tessellate(0.05);

        Assert.Equal(2, points.Count);
        Assert.Equal(start, points[0]);
        Assert.Equal(end, points[^1]);
        Assert.Equal(new Point2D(25.0, 5.0), line.MidPoint);
        Assert.Equal(Math.Sqrt(30.0 * 30.0 + 20.0 * 20.0), line.Length, precision: 9);
    }

    [Fact]
    public void ArcSegment_Tessellation_PreservesEndpointsAndChordTolerance()
    {
        var center = new Point2D(5.0, -3.0);
        const double radius = 50.0;
        const double startAngle = 0.25;
        const double sweep = Math.PI * 0.75;
        const double tolerance = 0.05;

        var arc = new ArcSegment2D(center, radius, startAngle, sweep);
        var points = arc.Tessellate(tolerance);

        Assert.True(points.Count >= 3);
        Assert.True(points[0].DistanceTo(arc.StartPoint) < Eps);
        Assert.True(points[^1].DistanceTo(arc.EndPoint) < Eps);

        // すべてのサンプル点が円弧半径上にあり、各弦の中点から円弧までの矢高が許容誤差以内であること
        foreach (var pt in points)
        {
            Assert.InRange(Math.Abs(pt.DistanceTo(center) - radius), 0.0, 1e-9);
        }

        for (var i = 0; i < points.Count - 1; i++)
        {
            var chordMid = points[i].MidpointTo(points[i + 1]);
            var sagitta = radius - chordMid.DistanceTo(center);
            Assert.InRange(sagitta, 0.0, tolerance + 1e-9);
        }
    }

    [Fact]
    public void CubicBezierSegment_Tessellation_PreservesEndpointsAndApproximatesCurveWithinTolerance()
    {
        var p0 = new Point2D(0.0, 0.0);
        var p1 = new Point2D(20.0, 60.0);
        var p2 = new Point2D(80.0, -40.0);
        var p3 = new Point2D(100.0, 10.0);
        const double tolerance = 0.05;

        var bezier = new CubicBezierSegment2D(p0, p1, p2, p3);
        var points = bezier.Tessellate(tolerance);

        Assert.True(points.Count > 4);
        Assert.Equal(p0, points[0]);
        Assert.Equal(p3, points[^1]);
        Assert.Equal(bezier.Evaluate(0.5), bezier.MidPoint);

        // 高密度サンプリング点がテッセレーション済みポリラインから許容誤差以内にあることを検証
        const int denseSamples = 400;
        for (var i = 0; i <= denseSamples; i++)
        {
            var sample = bezier.Evaluate((double)i / denseSamples);
            var minDist = DistanceToPolyline(sample, points);
            Assert.InRange(minDist, 0.0, tolerance + 1e-6);
        }
    }

    [Fact]
    public void ClosedLoopValidator_ClosedRectangle_Passes()
    {
        var segments = CreateOpenGapRectangle(gapMm: 0.0);

        var result = ClosedLoopValidator.Validate(segments);

        Assert.True(result.IsClosed);
        Assert.Equal(4, result.SegmentCount);
        Assert.Empty(result.OpenEndpoints);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ClosedLoopValidator_OpenGapGreaterThanTolerance_FailsWithOpenEndpoints()
    {
        var segments = CreateOpenGapRectangle(gapMm: 0.25);

        var result = ClosedLoopValidator.Validate(segments, toleranceMm: 0.1);

        Assert.False(result.IsClosed);
        Assert.Equal(2, result.OpenEndpoints.Count);
        Assert.All(result.OpenEndpoints, w =>
        {
            Assert.NotNull(w.NearestOtherEndpoint);
            Assert.NotNull(w.NearestDistanceMm);
            Assert.InRange(w.NearestDistanceMm!.Value, 0.249, 0.251);
        });
    }

    [Fact]
    public void ClosedLoopValidator_GapWithinTolerance_Passes()
    {
        var segments = CreateOpenGapRectangle(gapMm: 0.08);

        var result = ClosedLoopValidator.Validate(segments, toleranceMm: 0.1);

        Assert.True(result.IsClosed);
        Assert.Empty(result.OpenEndpoints);
    }

    [Fact]
    public void ClosedLoopValidator_BranchingVertex_DetectsBranchingAndFails()
    {
        var segments = new Segment2D[]
        {
            new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(10.0, 0.0)),
            new LineSegment2D(new Point2D(10.0, 0.0), new Point2D(10.0, 10.0)),
            new LineSegment2D(new Point2D(10.0, 10.0), new Point2D(0.0, 0.0)),
            // (10, 0) から 3 本目の分岐を追加
            new LineSegment2D(new Point2D(10.0, 0.0), new Point2D(20.0, 0.0))
        };

        var result = ClosedLoopValidator.Validate(segments);

        Assert.False(result.IsClosed);
        Assert.Contains(result.Warnings, w => w.Contains("分岐", StringComparison.Ordinal));
    }

    [Fact]
    public void ClosedLoopValidator_JoinEndpoints_ClosesOpenGap()
    {
        var openSegments = CreateOpenGapRectangle(gapMm: 1.5);
        var before = ClosedLoopValidator.Validate(openSegments);
        Assert.False(before.IsClosed);
        Assert.Equal(2, before.OpenEndpoints.Count);

        var joined = ClosedLoopValidator.JoinEndpoints(
            openSegments,
            before.OpenEndpoints[0].Endpoint,
            before.OpenEndpoints[1].Endpoint);

        var after = ClosedLoopValidator.Validate(joined);
        Assert.True(after.IsClosed);
        Assert.Empty(after.OpenEndpoints);
        Assert.Equal(new Point2D(0.0, 0.75), joined[0].StartPoint);
        Assert.Equal(new Point2D(0.0, 0.75), joined[3].EndPoint);
    }

    [Fact]
    public void SnapEngine_SnapPoint_PrioritizesEndpointOverMidpointOverGrid()
    {
        var segment = new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(3.0, 0.0));
        var segments = new Segment2D[] { segment };
        var options = new SnapOptions(
            EnableGrid: true,
            GridSizeMm: 1.0,
            EnableEndpoint: true,
            EnableMidpoint: true,
            SnapRadiusMm: 2.0);

        // 端点 (0, 0) と中点 (1.5, 0) の両方が半径 2.0mm 以内にあるカーソル (0.9, 0.1) -> Endpoint 優先
        var endpointSnap = SnapEngine.SnapPoint(new Point2D(0.9, 0.1), options, segments);
        Assert.Equal(SnapKind.Endpoint, endpointSnap.Kind);
        Assert.Equal(segment.StartPoint, endpointSnap.Point);
        Assert.Equal(segment.Id, endpointSnap.SourceSegmentId);

        // 中点 (1.5, 0) のみスナップ圏内にする (端点からは > 2.0mm 離した長い線分)
        var longSegment = new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(10.0, 0.0));
        var midpointSnap = SnapEngine.SnapPoint(new Point2D(5.2, 0.4), options, [longSegment]);
        Assert.Equal(SnapKind.Midpoint, midpointSnap.Kind);
        Assert.Equal(longSegment.MidPoint, midpointSnap.Point);
        Assert.Equal(longSegment.Id, midpointSnap.SourceSegmentId);

        // 端点からも中点からも半径外 -> Grid スナップ
        var gridSnap = SnapEngine.SnapPoint(new Point2D(2.6, 4.4), options, [longSegment]);
        Assert.Equal(SnapKind.Grid, gridSnap.Kind);
        Assert.Equal(new Point2D(3.0, 4.0), gridSnap.Point);
        Assert.Null(gridSnap.SourceSegmentId);

        // すべて無効 -> None
        var noSnapOptions = new SnapOptions(EnableGrid: false, EnableEndpoint: false, EnableMidpoint: false);
        var raw = new Point2D(2.6, 4.4);
        var noneSnap = SnapEngine.SnapPoint(raw, noSnapOptions, [longSegment]);
        Assert.Equal(SnapKind.None, noneSnap.Kind);
        Assert.Equal(raw, noneSnap.Point);
    }

    [Fact]
    public void SnapEngine_MirrorSegmentsAcrossYAxis_MirrorsLineArcAndBezierAndAssignsNewIds()
    {
        var line = new LineSegment2D(new Point2D(10.0, 0.0), new Point2D(20.0, 5.0));
        var arc = new ArcSegment2D(new Point2D(15.0, 10.0), Radius: 5.0, StartAngleRad: 0.0, SweepAngleRad: Math.PI * 0.5);
        var bezier = new CubicBezierSegment2D(
            new Point2D(5.0, 0.0),
            new Point2D(10.0, 10.0),
            new Point2D(15.0, 10.0),
            new Point2D(20.0, 0.0));

        var originals = new Segment2D[] { line, arc, bezier };
        var mirrored = SnapEngine.MirrorSegmentsAcrossYAxis(originals, axisX: 0.0);

        Assert.Equal(originals.Length, mirrored.Count);
        for (var i = 0; i < originals.Length; i++)
        {
            Assert.NotEqual(originals[i].Id, mirrored[i].Id);
            Assert.True(mirrored[i].StartPoint.DistanceTo(new Point2D(-originals[i].StartPoint.X, originals[i].StartPoint.Y)) < Eps);
            Assert.True(mirrored[i].EndPoint.DistanceTo(new Point2D(-originals[i].EndPoint.X, originals[i].EndPoint.Y)) < Eps);
            Assert.True(mirrored[i].MidPoint.DistanceTo(new Point2D(-originals[i].MidPoint.X, originals[i].MidPoint.Y)) < Eps);
        }

        // axisX != 0 のミラーも検証
        var mirroredOffset = SnapEngine.MirrorSegmentsAcrossYAxis([line], axisX: 5.0);
        Assert.Equal(new Point2D(0.0, 0.0), mirroredOffset[0].StartPoint);
        Assert.Equal(new Point2D(-10.0, 5.0), mirroredOffset[0].EndPoint);
    }

    [Fact]
    public void ViewProjection_ApplyViewDeltaAndSetViewCoordinates_KeepThirdAxisImmutable()
    {
        var initial = new Point3D(100.0, 200.0, 300.0);

        // TopXY: X, Y 更新、Z 不変
        var topDelta = ViewProjection.ApplyViewDelta(initial, ViewPlane.TopXY, 15.0, -25.0);
        Assert.Equal(new Point3D(115.0, 175.0, 300.0), topDelta);
        var topSet = ViewProjection.SetViewCoordinates(initial, ViewPlane.TopXY, new Point2D(10.0, 20.0));
        Assert.Equal(new Point3D(10.0, 20.0, 300.0), topSet);
        Assert.Equal(new Point2D(100.0, 200.0), ViewProjection.Project(initial, ViewPlane.TopXY));

        // SideXZ: X, Z 更新、Y 不変
        var sideDelta = ViewProjection.ApplyViewDelta(initial, ViewPlane.SideXZ, 15.0, -25.0);
        Assert.Equal(new Point3D(115.0, 200.0, 275.0), sideDelta);
        var sideSet = ViewProjection.SetViewCoordinates(initial, ViewPlane.SideXZ, new Point2D(10.0, 20.0));
        Assert.Equal(new Point3D(10.0, 200.0, 20.0), sideSet);
        Assert.Equal(new Point2D(100.0, 300.0), ViewProjection.Project(initial, ViewPlane.SideXZ));

        // FrontYZ: Y, Z 更新、X 不変
        var frontDelta = ViewProjection.ApplyViewDelta(initial, ViewPlane.FrontYZ, 15.0, -25.0);
        Assert.Equal(new Point3D(100.0, 215.0, 275.0), frontDelta);
        var frontSet = ViewProjection.SetViewCoordinates(initial, ViewPlane.FrontYZ, new Point2D(10.0, 20.0));
        Assert.Equal(new Point3D(100.0, 10.0, 20.0), frontSet);
        Assert.Equal(new Point2D(200.0, 300.0), ViewProjection.Project(initial, ViewPlane.FrontYZ));
    }

    [Theory]
    [InlineData(500.0, 0.0)]
    [InlineData(500.0, 7.5)]
    [InlineData(350.0, 30.0)]
    [InlineData(420.0, -12.0)]
    public void ViewProjection_DevelopedAndProjectedHalfSpan_RoundTrip(double projectedHalfSpan, double dihedralDeg)
    {
        var developed = ViewProjection.ComputeDevelopedHalfSpan(projectedHalfSpan, dihedralDeg);
        var roundTripped = ViewProjection.ComputeProjectedHalfSpan(developed, dihedralDeg);

        Assert.True(developed >= projectedHalfSpan - Eps);
        Assert.Equal(projectedHalfSpan, roundTripped, precision: 9);
    }

    [Fact]
    public void ViewProjection_DevelopedHalfSpan_NearVerticalDihedral_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewProjection.ComputeDevelopedHalfSpan(100.0, 89.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewProjection.ComputeDevelopedHalfSpan(100.0, -90.0));
    }

    [Theory]
    [InlineData(3.0, 1.5, 1.5)]
    [InlineData(2.0, 0.0, 2.0)]
    [InlineData(1.0, 2.5, -1.5)]
    public void ViewProjection_ComputeEffectiveAngleDeg_MatchesIncidenceMinusWashout(
        double incidence,
        double washout,
        double expected)
    {
        var effective = ViewProjection.ComputeEffectiveAngleDeg(incidence, washout);
        Assert.Equal(expected, effective, precision: 9);

        var section = new WingSection(
            SpanPositionMm: 0.0,
            ChordMm: 150.0,
            XOffsetMm: 0.0,
            DihedralDeg: 5.0,
            IncidenceDeg: incidence,
            WashoutDeg: washout);
        Assert.Equal(expected, section.EffectiveAngleDeg, precision: 9);
    }

    [Fact]
    public void ArcSegment_WithEndpoints_PreservesSpecifiedEndpointsAndRejectsDegenerate()
    {
        var arc = new ArcSegment2D(
            Center: new Point2D(0.0, 0.0),
            Radius: 10.0,
            StartAngleRad: 0.0,
            SweepAngleRad: Math.PI * 0.5);

        var newStart = new Point2D(20.0, 5.0);
        var newEnd = new Point2D(10.0, 25.0);

        var updated = Assert.IsType<ArcSegment2D>(arc.WithEndpoints(newStart, newEnd));
        Assert.True(updated.StartPoint.DistanceTo(newStart) < Eps);
        Assert.True(updated.EndPoint.DistanceTo(newEnd) < Eps);
        Assert.Equal(arc.SweepAngleRad, updated.SweepAngleRad, precision: 9);

        Assert.Throws<ArgumentException>(() => arc.WithEndpoints(newStart, newStart));
    }

    [Fact]
    public void ClosedLoopValidator_MultipleClosedLoops_RespectsRequireSingleLoop()
    {
        var twoLoops = CreateRectangle(0.0, 0.0, 20.0, 10.0)
            .Concat(CreateRectangle(50.0, 0.0, 70.0, 10.0))
            .ToArray();

        var singleRequired = ClosedLoopValidator.Validate(twoLoops, requireSingleLoop: true);
        Assert.Equal(2, singleRequired.LoopCount);
        Assert.False(singleRequired.IsClosed);
        Assert.Contains(singleRequired.Warnings, w => w.Contains("2 個", StringComparison.Ordinal));

        var multiAllowed = ClosedLoopValidator.Validate(twoLoops, requireSingleLoop: false);
        Assert.Equal(2, multiAllowed.LoopCount);
        Assert.True(multiAllowed.IsClosed);
        Assert.Empty(multiAllowed.Warnings);
    }

    [Fact]
    public void ClosedLoopValidator_ZeroLengthSegment_DetectedAsInvalid()
    {
        var segments = new Segment2D[]
        {
            new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(20.0, 0.0)),
            new LineSegment2D(new Point2D(20.0, 0.0), new Point2D(20.0, 0.0)),
            new LineSegment2D(new Point2D(20.0, 0.0), new Point2D(0.0, 0.0))
        };

        var result = ClosedLoopValidator.Validate(segments);

        Assert.False(result.IsClosed);
        Assert.Contains(result.Warnings, w => w.Contains("縮退", StringComparison.Ordinal));
    }

    [Fact]
    public void ClosedLoopValidator_JoinEndpoints_RejectsMismatchedSegmentIdAndSelfJoin()
    {
        var segments = CreateOpenGapRectangle(gapMm: 1.0);
        var validStart = new EndpointRef(0, segments[0].Id, IsStart: true, segments[0].StartPoint);
        var mismatchedId = new EndpointRef(3, Guid.NewGuid(), IsStart: false, segments[3].EndPoint);

        Assert.Throws<ArgumentException>(() =>
            ClosedLoopValidator.JoinEndpoints(segments, validStart, mismatchedId));

        Assert.Throws<ArgumentException>(() =>
            ClosedLoopValidator.JoinEndpoints(segments, validStart, validStart));
    }

    [Fact]
    public void SnapEngine_MirrorSegmentsForView_MirrorsTopAndFrontAndRejectsSide()
    {
        var line = new LineSegment2D(new Point2D(10.0, 5.0), new Point2D(20.0, 15.0));

        // TopXY: Y 軸 (=第 2 成分) の左右対称 -> X 軸反転
        var topMirrored = SnapEngine.MirrorSegmentsForView([line], ViewPlane.TopXY, symmetryAxis: 0.0);
        Assert.Equal(new Point2D(10.0, -5.0), topMirrored[0].StartPoint);
        Assert.Equal(new Point2D(20.0, -15.0), topMirrored[0].EndPoint);

        // FrontYZ: 水平成分 Y の左右対称 -> Y 軸反転
        var frontMirrored = SnapEngine.MirrorSegmentsForView([line], ViewPlane.FrontYZ, symmetryAxis: 2.0);
        Assert.Equal(new Point2D(-6.0, 5.0), frontMirrored[0].StartPoint);
        Assert.Equal(new Point2D(-16.0, 15.0), frontMirrored[0].EndPoint);

        // SideXZ: 左右対称軸がないため ArgumentException
        Assert.Throws<ArgumentException>(() =>
            SnapEngine.MirrorSegmentsForView([line], ViewPlane.SideXZ));
    }

    [Fact]
    public void ViewProjection_ProjectedHalfSpan_NearVerticalDihedral_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewProjection.ComputeProjectedHalfSpan(100.0, 89.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewProjection.ComputeProjectedHalfSpan(100.0, -89.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => ViewProjection.ComputeProjectedHalfSpan(100.0, 90.0));
    }

    [Fact]
    public void DrawingGeometryHelper_ComputeEndpointAtLength_PreservesDirectionAndOrthoConstraint()
    {
        var start = new Point2D(10.0, 20.0);
        var target = new Point2D(13.0, 24.0); // (3, 4) -> unit (0.6, 0.8)

        var ok = DrawingGeometryHelper.TryComputeEndpointAtLength(
            start,
            target,
            lengthMm: 50.0,
            constrainOrtho: false,
            out var endPoint,
            out var err);

        Assert.True(ok);
        Assert.Null(err);
        Assert.Equal(40.0, endPoint.X, precision: 9);
        Assert.Equal(60.0, endPoint.Y, precision: 9);
        Assert.Equal(50.0, start.DistanceTo(endPoint), precision: 9);

        var okOrtho = DrawingGeometryHelper.TryComputeEndpointAtLength(
            start,
            new Point2D(11.0, 35.0),
            lengthMm: 25.0,
            constrainOrtho: true,
            out var orthoEnd,
            out var orthoErr);

        Assert.True(okOrtho);
        Assert.Null(orthoErr);
        Assert.Equal(10.0, orthoEnd.X, precision: 9);
        Assert.Equal(45.0, orthoEnd.Y, precision: 9);

        Assert.False(DrawingGeometryHelper.TryComputeEndpointAtLength(start, start, 10.0, false, out _, out var samePtErr));
        Assert.False(string.IsNullOrWhiteSpace(samePtErr));
        Assert.False(DrawingGeometryHelper.TryComputeEndpointAtLength(start, target, 0.0, false, out _, out var zeroLenErr));
        Assert.False(string.IsNullOrWhiteSpace(zeroLenErr));
    }

    [Fact]
    public void DrawingGeometryHelper_CreateArcFromEndpointsAndRadius_BulgesTowardReferenceSide()
    {
        var start = new Point2D(0.0, 0.0);
        var end = new Point2D(100.0, 0.0);

        // 上側 (+Y) へ膨らむ半径 100mm の劣弧
        var okUpper = DrawingGeometryHelper.TryCreateArcFromEndpointsAndRadius(
            start,
            end,
            sideReference: new Point2D(50.0, 30.0),
            radiusMm: 100.0,
            out var upperArc,
            out var upperErr);

        Assert.True(okUpper);
        Assert.Null(upperErr);
        Assert.NotNull(upperArc);
        Assert.Equal(100.0, upperArc!.Radius, precision: 9);
        Assert.True(upperArc.StartPoint.DistanceTo(start) < 1e-6);
        Assert.True(upperArc.EndPoint.DistanceTo(end) < 1e-6);
        Assert.True(upperArc.MidPoint.Y > 0.0);
        Assert.Equal(50.0, upperArc.MidPoint.X, precision: 6);

        // 下側 (-Y) へ膨らむ半円 (R = 50mm)
        var okLowerSemi = DrawingGeometryHelper.TryCreateArcFromEndpointsAndRadius(
            start,
            end,
            sideReference: new Point2D(50.0, -20.0),
            radiusMm: 50.0,
            out var lowerArc,
            out var lowerErr);

        Assert.True(okLowerSemi);
        Assert.Null(lowerErr);
        Assert.NotNull(lowerArc);
        Assert.Equal(50.0, lowerArc!.Radius, precision: 9);
        Assert.True(lowerArc.StartPoint.DistanceTo(start) < 1e-6);
        Assert.True(lowerArc.EndPoint.DistanceTo(end) < 1e-6);
        Assert.Equal(-50.0, lowerArc.MidPoint.Y, precision: 6);

        // 半弦長 (50mm) 未満の半径はエラー
        var okTooSmall = DrawingGeometryHelper.TryCreateArcFromEndpointsAndRadius(
            start,
            end,
            sideReference: new Point2D(50.0, 20.0),
            radiusMm: 49.0,
            out var invalidArc,
            out var smallErr);

        Assert.False(okTooSmall);
        Assert.Null(invalidArc);
        Assert.False(string.IsNullOrWhiteSpace(smallErr));
    }

    private static IReadOnlyList<Segment2D> CreateRectangle(double minX, double minY, double maxX, double maxY) =>
    [
        new LineSegment2D(new Point2D(minX, minY), new Point2D(maxX, minY)),
        new LineSegment2D(new Point2D(maxX, minY), new Point2D(maxX, maxY)),
        new LineSegment2D(new Point2D(maxX, maxY), new Point2D(minX, maxY)),
        new LineSegment2D(new Point2D(minX, maxY), new Point2D(minX, minY))
    ];

    private static IReadOnlyList<Segment2D> CreateOpenGapRectangle(double gapMm) =>
    [
        new LineSegment2D(new Point2D(0.0, gapMm), new Point2D(50.0, 0.0)),
        new LineSegment2D(new Point2D(50.0, 0.0), new Point2D(50.0, 20.0)),
        new LineSegment2D(new Point2D(50.0, 20.0), new Point2D(0.0, 20.0)),
        new LineSegment2D(new Point2D(0.0, 20.0), new Point2D(0.0, 0.0))
    ];

    private static double DistanceToPolyline(Point2D p, IReadOnlyList<Point2D> polyline)
    {
        var best = double.PositiveInfinity;
        for (var i = 0; i < polyline.Count - 1; i++)
        {
            var d = DistancePointToSegment(p, polyline[i], polyline[i + 1]);
            if (d < best)
            {
                best = d;
            }
        }
        return best;
    }

    private static double DistancePointToSegment(Point2D p, Point2D a, Point2D b)
    {
        var abx = b.X - a.X;
        var aby = b.Y - a.Y;
        var lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-18)
        {
            return p.DistanceTo(a);
        }

        var t = Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lenSq, 0.0, 1.0);
        var proj = new Point2D(a.X + t * abx, a.Y + t * aby);
        return p.DistanceTo(proj);
    }
}
