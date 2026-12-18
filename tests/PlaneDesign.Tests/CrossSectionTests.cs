using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class CrossSectionTests
{
    [Theory]
    [MemberData(nameof(GetAllPresetCases))]
    public void GenerateStationContour_AllPresets_Returns128PointClockwiseTopStartOpenRingWithAccurateArea(
        FuselageStation station,
        double expectedAreaMm2)
    {
        var contour = CrossSectionGenerator.GenerateStationContour(station);

        Assert.Equal(CrossSectionGenerator.DefaultSampleCount, contour.Count);
        Assert.False(CrossSectionGenerator.HasSelfIntersection(contour));

        // 始点と終点が重複しない開リングであること
        Assert.True(contour[0].DistanceTo(contour[^1]) > 1e-3);

        // 時計回り（(Y, Z) 右手系で符号付き面積が負）であること
        var signedAreaDoubled = ComputeSignedAreaDoubled(contour);
        Assert.True(signedAreaDoubled < 0.0, $"Expected clockwise orientation (negative signed area), got {signedAreaDoubled}.");

        // 12時位置（Y ≈ 0 かつ Z が最大付近）から開始すること
        var maxZ = contour.Max(p => p.Y);
        Assert.InRange(Math.Abs(contour[0].X), 0.0, 1e-6);
        Assert.InRange(contour[0].Y, maxZ - 1e-6, maxZ + 1e-6);

        // 面積が理論値と 1% 以内で一致すること
        var actualArea = CrossSectionGenerator.ComputePolygonArea(contour);
        var relError = Math.Abs(actualArea - expectedAreaMm2) / expectedAreaMm2;
        Assert.True(
            relError <= 0.01,
            $"Preset {station.Preset}: actualArea={actualArea:F3}, expected={expectedAreaMm2:F3}, relError={relError:P3}");
    }

    public static IEnumerable<object[]> GetAllPresetCases()
    {
        // Ellipse: W=80, Htop=30, Hbot=30 -> pi * 40 * 30
        yield return
        [
            new FuselageStation(0.0, SectionPresetKind.Ellipse, 80.0, 30.0, 30.0),
            Math.PI * 40.0 * 30.0
        ];

        // Circle: W=60 -> pi * 30^2
        yield return
        [
            new FuselageStation(0.0, SectionPresetKind.Circle, 60.0, 30.0, 30.0),
            Math.PI * 30.0 * 30.0
        ];

        // Rectangle: W=50, Htop=20, Hbot=15 -> 50 * 35
        yield return
        [
            new FuselageStation(0.0, SectionPresetKind.Rectangle, 50.0, 20.0, 15.0),
            50.0 * 35.0
        ];

        // RoundedRectangle: W=60, Htop=25, Hbot=25, r=8 -> 60*50 - (4 - pi)*8^2
        yield return
        [
            new FuselageStation(0.0, SectionPresetKind.RoundedRectangle, 60.0, 25.0, 25.0, CornerRadiusMm: 8.0),
            60.0 * 50.0 - (4.0 - Math.PI) * 8.0 * 8.0
        ];

        // Trapezoid: W=60, TopWidthRatio=0.5 (top=30), Htop=25, Hbot=15 -> 0.5 * (60 + 30) * 40
        yield return
        [
            new FuselageStation(0.0, SectionPresetKind.Trapezoid, 60.0, 25.0, 15.0, TopWidthRatio: 0.5),
            0.5 * (60.0 + 30.0) * 40.0
        ];

        // AsymmetricArch: W=70, Htop=35, Hbot=15 -> 0.5 * pi * 35 * (35 + 15)
        yield return
        [
            new FuselageStation(0.0, SectionPresetKind.AsymmetricArch, 70.0, 35.0, 15.0),
            0.5 * Math.PI * 35.0 * (35.0 + 15.0)
        ];

        // Custom: 正八角形に近い対称六角形（逆回り入力でも 12時始点・時計回りに正規化される）
        IReadOnlyList<Point2D> customHex =
        [
            new Point2D(0.0, 30.0),
            new Point2D(-30.0, 10.0),
            new Point2D(-20.0, -25.0),
            new Point2D(0.0, -30.0),
            new Point2D(20.0, -25.0),
            new Point2D(30.0, 10.0)
        ];
        // 左右対称多角形の厳密面積 = 2 * (0.5*(30+0)*20 + 0.5*(30+20)*35 + 0.5*(20+0)*5) = 2 * (300 + 875 + 50) = 2450
        yield return
        [
            new FuselageStation(0.0, SectionPresetKind.Custom, 60.0, 30.0, 30.0, CustomContour: customHex),
            2450.0
        ];
    }

    [Fact]
    public void GenerateAtX_LinearInterpolationBetweenEllipseAndRoundedRectangle_ProducesExactPointwiseMidpoint()
    {
        var s0 = new FuselageStation(
            0.0,
            SectionPresetKind.Ellipse,
            WidthMm: 80.0,
            TopHeightMm: 30.0,
            BottomHeightMm: 30.0,
            Interpolation: StationInterpolationMode.Linear);
        var s1 = new FuselageStation(
            100.0,
            SectionPresetKind.RoundedRectangle,
            WidthMm: 60.0,
            TopHeightMm: 25.0,
            BottomHeightMm: 25.0,
            CornerRadiusMm: 8.0,
            Interpolation: StationInterpolationMode.Linear);

        var fuselage = new FuselagePart
        {
            Name = "LinearTestFuselage",
            Kind = PartKind.Fuselage,
            Stations = [s0, s1]
        };

        var c0 = CrossSectionGenerator.GenerateStationContour(s0);
        var c1 = CrossSectionGenerator.GenerateStationContour(s1);
        var mid = CrossSectionGenerator.GenerateAtX(fuselage, 50.0);

        Assert.True(mid.IsValid);
        Assert.Empty(mid.Warnings);
        Assert.Equal(CrossSectionGenerator.DefaultSampleCount, mid.OuterContour.Count);
        Assert.False(CrossSectionGenerator.HasSelfIntersection(mid.OuterContour));

        for (var i = 0; i < mid.OuterContour.Count; i++)
        {
            var expected = c0[i].MidpointTo(c1[i]);
            Assert.InRange(mid.OuterContour[i].DistanceTo(expected), 0.0, 1e-9);
        }
    }

    [Fact]
    public void GenerateAtX_HermiteInterpolationBetweenPresets_ProducesSmoothValidTransitionDistinctFromLinear()
    {
        var stationsHermite = new[]
        {
            new FuselageStation(0.0, SectionPresetKind.Ellipse, 20.0, 10.0, 10.0, Interpolation: StationInterpolationMode.Hermite),
            new FuselageStation(100.0, SectionPresetKind.Ellipse, 80.0, 30.0, 30.0, Interpolation: StationInterpolationMode.Hermite),
            new FuselageStation(200.0, SectionPresetKind.RoundedRectangle, 90.0, 35.0, 35.0, CornerRadiusMm: 10.0, Interpolation: StationInterpolationMode.Hermite),
            new FuselageStation(300.0, SectionPresetKind.RoundedRectangle, 40.0, 15.0, 15.0, CornerRadiusMm: 5.0, Interpolation: StationInterpolationMode.Hermite)
        };

        var stationsLinear = stationsHermite
            .Select(s => s with { Interpolation = StationInterpolationMode.Linear })
            .ToArray();

        var hermiteFuselage = new FuselagePart
        {
            Name = "HermiteFuselage",
            Kind = PartKind.Fuselage,
            Stations = stationsHermite
        };
        var linearFuselage = new FuselagePart
        {
            Name = "LinearFuselage",
            Kind = PartKind.Fuselage,
            Stations = stationsLinear
        };

        var hermiteMid = CrossSectionGenerator.GenerateAtX(hermiteFuselage, 150.0);
        var linearMid = CrossSectionGenerator.GenerateAtX(linearFuselage, 150.0);

        Assert.True(hermiteMid.IsValid);
        Assert.Empty(hermiteMid.Warnings);
        Assert.Equal(CrossSectionGenerator.DefaultSampleCount, hermiteMid.OuterContour.Count);
        Assert.False(CrossSectionGenerator.HasSelfIntersection(hermiteMid.OuterContour));

        // 隣接ステーションの傾きにより Hermite 補間は膨らみ、Linear 補間と有意に異なる輪郭・面積になる
        Assert.True(hermiteMid.OuterAreaMm2 > linearMid.OuterAreaMm2 + 50.0);
    }

    [Fact]
    public void GenerateAtX_OutOfRangeX_ClampsToBoundaryStationWithWarning()
    {
        var s0 = new FuselageStation(10.0, SectionPresetKind.Ellipse, 40.0, 20.0, 20.0);
        var s1 = new FuselageStation(200.0, SectionPresetKind.RoundedRectangle, 80.0, 30.0, 30.0, CornerRadiusMm: 8.0);
        var fuselage = new FuselagePart
        {
            Name = "ClampTestFuselage",
            Kind = PartKind.Fuselage,
            Stations = [s0, s1]
        };

        var frontExpected = CrossSectionGenerator.GenerateAtX(fuselage, 10.0);
        var frontClamped = CrossSectionGenerator.GenerateAtX(fuselage, -25.0);

        Assert.True(frontClamped.IsValid);
        Assert.NotEmpty(frontClamped.Warnings);
        Assert.Contains(frontClamped.Warnings, w => w.Contains("クランプ", StringComparison.Ordinal));
        Assert.Equal(frontExpected.OuterAreaMm2, frontClamped.OuterAreaMm2, precision: 6);
        for (var i = 0; i < frontExpected.OuterContour.Count; i++)
        {
            Assert.InRange(frontClamped.OuterContour[i].DistanceTo(frontExpected.OuterContour[i]), 0.0, 1e-9);
        }

        var rearExpected = CrossSectionGenerator.GenerateAtX(fuselage, 200.0);
        var rearClamped = CrossSectionGenerator.GenerateAtX(fuselage, 260.0);

        Assert.True(rearClamped.IsValid);
        Assert.NotEmpty(rearClamped.Warnings);
        Assert.Contains(rearClamped.Warnings, w => w.Contains("クランプ", StringComparison.Ordinal));
        Assert.Equal(rearExpected.OuterAreaMm2, rearClamped.OuterAreaMm2, precision: 6);
        for (var i = 0; i < rearExpected.OuterContour.Count; i++)
        {
            Assert.InRange(rearClamped.OuterContour[i].DistanceTo(rearExpected.OuterContour[i]), 0.0, 1e-9);
        }
    }

    [Fact]
    public void GenerateAtX_SelfIntersectingBowtieCustomContour_ReturnsInvalidWithWarning()
    {
        IReadOnlyList<Point2D> bowtie =
        [
            new Point2D(-20.0, 20.0),
            new Point2D(20.0, -20.0),
            new Point2D(20.0, 20.0),
            new Point2D(-20.0, -20.0)
        ];

        Assert.True(CrossSectionGenerator.HasSelfIntersection(bowtie));

        var fuselage = new FuselagePart
        {
            Name = "InvalidBowtieFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Custom, 40.0, 20.0, 20.0, CustomContour: bowtie),
                new FuselageStation(100.0, SectionPresetKind.Custom, 40.0, 20.0, 20.0, CustomContour: bowtie)
            ]
        };

        var profile = CrossSectionGenerator.GenerateAtX(fuselage, 50.0);

        Assert.False(profile.IsValid);
        Assert.NotEmpty(profile.Warnings);
    }

    [Fact]
    public void HollowSectionEngine_MultiZoneWithVerticalEndBulkheads_EvaluatesBulkheadsHollowAndSolidRegions()
    {
        var fuselage = new FuselagePart
        {
            Name = "MultiZoneFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 80.0, 30.0, 30.0),
                new FuselageStation(400.0, SectionPresetKind.Ellipse, 80.0, 30.0, 30.0)
            ],
            HollowZones =
            [
                // 前部バッテリー室
                new HollowZone(50.0, 150.0, WallThicknessMm: 8.0, MinInnerRadiusMm: 2.0, MinRemainingThicknessMm: 1.0, HasFrontBulkhead: true, HasRearBulkhead: true),
                // 後部サーボ室
                new HollowZone(220.0, 320.0, WallThicknessMm: 6.0, MinInnerRadiusMm: 2.0, MinRemainingThicknessMm: 1.0, HasFrontBulkhead: true, HasRearBulkhead: true)
            ]
        };

        // 垂直隔壁位置 (XStartMm / XEndMm)
        foreach (var bulkheadX in new[] { 50.0, 150.0, 220.0, 320.0 })
        {
            var bulkhead = HollowSectionEngine.EvaluateAtX(fuselage, bulkheadX);
            Assert.True(bulkhead.IsBulkhead, $"Expected IsBulkhead=true at X={bulkheadX}");
            Assert.False(bulkhead.IsHollow, $"Expected IsHollow=false at bulkhead X={bulkheadX}");
            Assert.Null(bulkhead.InnerContour);
            Assert.Equal(bulkhead.OuterAreaMm2, bulkhead.NetAreaMm2, precision: 6);
        }

        // 各ゾーン内部は中空化される
        foreach (var hollowX in new[] { 100.0, 270.0 })
        {
            var hollow = HollowSectionEngine.EvaluateAtX(fuselage, hollowX);
            Assert.False(hollow.IsBulkhead);
            Assert.True(hollow.IsHollow);
            Assert.NotNull(hollow.InnerContour);
            Assert.True(hollow.InnerAreaMm2 > 0.0);
            Assert.Equal(hollow.OuterAreaMm2 - hollow.InnerAreaMm2, hollow.NetAreaMm2, precision: 6);
        }

        // ゾーン外の中実領域
        foreach (var solidX in new[] { 20.0, 185.0, 360.0 })
        {
            var solid = HollowSectionEngine.EvaluateAtX(fuselage, solidX);
            Assert.False(solid.IsBulkhead);
            Assert.False(solid.IsHollow);
            Assert.Null(solid.InnerContour);
            Assert.Equal(0.0, solid.InnerAreaMm2, precision: 6);
        }
    }

    [Fact]
    public void HollowSectionEngine_UenokiReferenceDimensions_ProducesExpectedInnerWidthAndHeight()
    {
        var fuselage = new FuselagePart
        {
            Name = "UenokiReference",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, WidthMm: 80.0, TopHeightMm: 30.0, BottomHeightMm: 30.0),
                new FuselageStation(300.0, SectionPresetKind.Ellipse, WidthMm: 80.0, TopHeightMm: 30.0, BottomHeightMm: 30.0)
            ],
            HollowZones =
            [
                new HollowZone(40.0, 260.0, WallThicknessMm: 8.0, MinInnerRadiusMm: 0.0, MinRemainingThicknessMm: 1.0)
            ]
        };

        var result = HollowSectionEngine.EvaluateAtX(fuselage, 150.0);

        Assert.True(result.IsHollow);
        Assert.NotNull(result.InnerContour);

        var inner = result.InnerContour!;
        var innerWidth = inner.Max(p => p.X) - inner.Min(p => p.X);
        var innerHeight = inner.Max(p => p.Y) - inner.Min(p => p.Y);

        Assert.InRange(Math.Abs(innerWidth - 64.0), 0.0, 0.3);
        Assert.InRange(Math.Abs(innerHeight - 44.0), 0.0, 0.3);
    }

    [Fact]
    public void HollowSectionEngine_NarrowRoundedRectangleWithLargeRequestedFillet_ReducesRadiusWithWarningAndPreservesMinWallThickness()
    {
        const double wallThickness = 5.0;
        const double requestedInnerFillet = 12.0;
        const double minRemainingThickness = 2.0;

        var station = new FuselageStation(
            0.0,
            SectionPresetKind.RoundedRectangle,
            WidthMm: 26.0,
            TopHeightMm: 20.0,
            BottomHeightMm: 20.0,
            CornerRadiusMm: 4.0);
        var outerContour = CrossSectionGenerator.GenerateStationContour(station);

        var result = HollowSectionEngine.ApplyHollowOffset(
            outerContour,
            wallThicknessMm: wallThickness,
            minInnerRadiusMm: requestedInnerFillet,
            minRemainingThicknessMm: minRemainingThickness,
            xMm: 100.0);

        Assert.True(result.IsHollow);
        Assert.NotNull(result.InnerContour);
        Assert.True(
            result.AppliedInnerFilletRadiusMm < requestedInnerFillet,
            $"Expected AppliedInnerFilletRadiusMm ({result.AppliedInnerFilletRadiusMm:F3}) < requested ({requestedInnerFillet:F3}).");
        Assert.NotEmpty(result.Warnings);
        Assert.Contains(result.Warnings, w => w.Contains("縮小", StringComparison.Ordinal));

        // すべての内周点から外周境界への最短距離が最小肉厚を割り込まないこと
        var minWallObserved = result.InnerContour!.Min(pt => MinDistanceToPolygonEdges(pt, result.OuterContour));
        Assert.True(
            minWallObserved >= wallThickness - 0.05,
            $"Minimum wall thickness violated: observed={minWallObserved:F4}mm, required>={wallThickness:F2}mm.");
    }

    [Fact]
    public void HollowSectionEngine_VeryThinCrossSectionBelowMinRemainingThickness_TriggersAutomaticCutoffWithWarning()
    {
        var station = new FuselageStation(
            0.0,
            SectionPresetKind.RoundedRectangle,
            WidthMm: 16.0,
            TopHeightMm: 12.0,
            BottomHeightMm: 12.0,
            CornerRadiusMm: 2.0);
        var outerContour = CrossSectionGenerator.GenerateStationContour(station);

        // 幅 16mm から両側 7mm ずつオフセットすると残幅 2mm < minRemainingThickness (4mm)
        var result = HollowSectionEngine.ApplyHollowOffset(
            outerContour,
            wallThicknessMm: 7.0,
            minInnerRadiusMm: 1.0,
            minRemainingThicknessMm: 4.0,
            xMm: 250.0);

        Assert.False(result.IsHollow);
        Assert.Null(result.InnerContour);
        Assert.Equal(0.0, result.InnerAreaMm2, precision: 6);
        Assert.Equal(result.OuterAreaMm2, result.NetAreaMm2, precision: 6);
        Assert.NotEmpty(result.Warnings);
        Assert.Contains(result.Warnings, w => w.Contains("自動打ち切り", StringComparison.Ordinal));
    }

    [Fact]
    public void HasSelfIntersection_NaNCoordinate_ThrowsArgumentOutOfRangeException()
    {
        IReadOnlyList<Point2D> polygonWithNaN =
        [
            new Point2D(0.0, 10.0),
            new Point2D(10.0, 0.0),
            new Point2D(double.NaN, -10.0),
            new Point2D(-10.0, 0.0)
        ];

        Assert.Throws<ArgumentOutOfRangeException>(() => CrossSectionGenerator.HasSelfIntersection(polygonWithNaN));
    }

    [Fact]
    public void HasSelfIntersection_180DegreeFoldbackAdjacentEdges_ReturnsTrue()
    {
        // (10,0) -> (20,0) -> (10,0) で 180° 折り返し重なりが発生するポリゴン
        IReadOnlyList<Point2D> foldbackPolygon =
        [
            new Point2D(0.0, 10.0),
            new Point2D(10.0, 0.0),
            new Point2D(20.0, 0.0),
            new Point2D(10.0, 0.0),
            new Point2D(0.0, -10.0),
            new Point2D(-10.0, 0.0)
        ];

        Assert.True(CrossSectionGenerator.HasSelfIntersection(foldbackPolygon));
    }

    [Fact]
    public void HollowSectionEngine_TouchingZonesWithRearFalseAndFrontTrueBulkhead_AppliesBulkheadAtSharedBoundary()
    {
        var zoneA = new HollowZone(
            50.0,
            150.0,
            WallThicknessMm: 8.0,
            HasFrontBulkhead: true,
            HasRearBulkhead: false);
        var zoneB = new HollowZone(
            150.0,
            250.0,
            WallThicknessMm: 6.0,
            HasFrontBulkhead: true,
            HasRearBulkhead: true);

        var fuselage = new FuselagePart
        {
            Name = "TouchingZonesFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 80.0, 30.0, 30.0),
                new FuselageStation(300.0, SectionPresetKind.Ellipse, 80.0, 30.0, 30.0)
            ],
            HollowZones = [zoneA, zoneB]
        };
        fuselage.Validate();

        var boundary = HollowSectionEngine.EvaluateAtX(fuselage, 150.0);
        Assert.True(boundary.IsBulkhead);
        Assert.False(boundary.IsHollow);
        Assert.Null(boundary.InnerContour);
        Assert.Equal(boundary.OuterAreaMm2, boundary.NetAreaMm2, precision: 6);

        var insideA = HollowSectionEngine.EvaluateAtX(fuselage, 120.0);
        Assert.True(insideA.IsHollow);
        Assert.False(insideA.IsBulkhead);
        Assert.Equal(8.0, insideA.AppliedWallThicknessMm, precision: 6);

        var insideB = HollowSectionEngine.EvaluateAtX(fuselage, 180.0);
        Assert.True(insideB.IsHollow);
        Assert.False(insideB.IsBulkhead);
        Assert.Equal(6.0, insideB.AppliedWallThicknessMm, precision: 6);
    }

    [Fact]
    public void HollowSectionEngine_PinchedDumbbellContourSplittingIntoMultiplePockets_RetainsAdditionalInnerContoursWithWarning()
    {
        // 中央くびれ部 (高さ 10mm) により肉厚 7mm オフセット時に左右 2 つの独立した中空ポケットへ分裂するダンベル形状
        IReadOnlyList<Point2D> dumbbell =
        [
            new Point2D(-65.0, 22.0),
            new Point2D(-15.0, 22.0),
            new Point2D(-15.0, 5.0),
            new Point2D(15.0, 5.0),
            new Point2D(15.0, 20.0),
            new Point2D(60.0, 20.0),
            new Point2D(60.0, -20.0),
            new Point2D(15.0, -20.0),
            new Point2D(15.0, -5.0),
            new Point2D(-15.0, -5.0),
            new Point2D(-15.0, -22.0),
            new Point2D(-65.0, -22.0)
        ];

        var result = HollowSectionEngine.ApplyHollowOffset(
            dumbbell,
            wallThicknessMm: 7.0,
            minInnerRadiusMm: 1.0,
            minRemainingThicknessMm: 2.0,
            xMm: 100.0);

        Assert.True(result.IsHollow);
        Assert.NotNull(result.InnerContour);
        Assert.NotNull(result.AdditionalInnerContours);
        Assert.Single(result.AdditionalInnerContours!);
        Assert.Contains(result.Warnings, w => w.Contains("複数領域に分裂", StringComparison.Ordinal));

        var primaryArea = CrossSectionGenerator.ComputePolygonArea(result.InnerContour!);
        var secondaryArea = CrossSectionGenerator.ComputePolygonArea(result.AdditionalInnerContours![0]);
        Assert.True(primaryArea >= secondaryArea);
        Assert.Equal(primaryArea + secondaryArea, result.InnerAreaMm2, precision: 6);
        Assert.Equal(result.OuterAreaMm2 - result.InnerAreaMm2, result.NetAreaMm2, precision: 6);
    }

    private static double ComputeSignedAreaDoubled(IReadOnlyList<Point2D> polygon)
    {
        double sum = 0.0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var p1 = polygon[i];
            var p2 = polygon[(i + 1) % polygon.Count];
            sum += p1.X * p2.Y - p2.X * p1.Y;
        }
        return sum;
    }

    private static double MinDistanceToPolygonEdges(Point2D pt, IReadOnlyList<Point2D> polygon)
    {
        var minDist = double.PositiveInfinity;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            var d = DistanceToSegment(pt, a, b);
            if (d < minDist)
            {
                minDist = d;
            }
        }
        return minDist;
    }

    private static double DistanceToSegment(Point2D p, Point2D a, Point2D b)
    {
        var abx = b.X - a.X;
        var aby = b.Y - a.Y;
        var lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-18)
        {
            return p.DistanceTo(a);
        }

        var t = Math.Clamp(((p.X - a.X) * abx + (p.Y - a.Y) * aby) / lenSq, 0.0, 1.0);
        var proj = new Point2D(a.X + abx * t, a.Y + aby * t);
        return p.DistanceTo(proj);
    }
}
