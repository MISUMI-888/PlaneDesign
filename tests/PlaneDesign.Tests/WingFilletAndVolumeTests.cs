using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class WingFilletAndVolumeTests
{
    [Fact]
    public void ApplyWingFillet_OverlappingStation_AppliesFilletWithoutSelfIntersectionAndKeepsInnerContourUnfilleted()
    {
        var fuselage = CreateStandardEllipticalFuselage(
            xStart: 0.0,
            xEnd: 400.0,
            widthMm: 80.0,
            topHeightMm: 40.0,
            bottomHeightMm: 40.0,
            hollowZones: [new HollowZone(50.0, 350.0, WallThicknessMm: 8.0, MinInnerRadiusMm: 2.0, MinRemainingThicknessMm: 1.0)]);

        var airfoil = CreateNaca0012Airfoil();
        var wing = CreateMainWing(
            originX: 100.0,
            originZ: 0.0,
            rootChordMm: 160.0,
            dihedralDeg: 5.0,
            incidenceDeg: 1.5,
            airfoilId: airfoil.Id,
            filletRadiusMm: 8.0,
            blockCount: 3);

        const double queryX = 150.0;
        var baseHollow = HollowSectionEngine.EvaluateAtX(fuselage, queryX);
        var result = WingFilletEngine.ApplyWingFillet(fuselage, wing, [airfoil], queryX);

        Assert.True(result.FilletApplied);
        Assert.True(result.AppliedFilletRadiusMm > 0.0);
        Assert.NotNull(result.WingUpperZMm);
        Assert.NotNull(result.WingLowerZMm);
        Assert.False(CrossSectionGenerator.HasSelfIntersection(result.OuterContourWithFillet));

        var filletedOuterArea = CrossSectionGenerator.ComputePolygonArea(result.OuterContourWithFillet);
        Assert.True(
            filletedOuterArea > baseHollow.OuterAreaMm2,
            $"Expected filleted outer area ({filletedOuterArea:F2}) > unfilleted outer area ({baseHollow.OuterAreaMm2:F2}).");

        // フィレット領域は中実フォームとして残るため、内周輪郭はフィレット適用前と一致する
        Assert.NotNull(baseHollow.InnerContour);
        Assert.NotNull(result.InnerContourUnfilleted);
        Assert.Equal(baseHollow.InnerContour!.Count, result.InnerContourUnfilleted!.Count);
        for (var i = 0; i < baseHollow.InnerContour.Count; i++)
        {
            Assert.InRange(result.InnerContourUnfilleted[i].DistanceTo(baseHollow.InnerContour[i]), 0.0, 1e-9);
        }
    }

    [Fact]
    public void ApplyWingFillet_StationOutsideWingXRange_ReturnsFilletAppliedFalse()
    {
        var fuselage = CreateStandardEllipticalFuselage(
            xStart: 0.0,
            xEnd: 400.0,
            widthMm: 80.0,
            topHeightMm: 40.0,
            bottomHeightMm: 40.0);

        var airfoil = CreateNaca0012Airfoil();
        var wing = CreateMainWing(
            originX: 100.0,
            originZ: 0.0,
            rootChordMm: 160.0,
            dihedralDeg: 5.0,
            incidenceDeg: 0.0,
            airfoilId: airfoil.Id,
            filletRadiusMm: 8.0,
            blockCount: 3);

        foreach (var outsideX in new[] { 50.0, 300.0 })
        {
            var result = WingFilletEngine.ApplyWingFillet(fuselage, wing, [airfoil], outsideX);

            Assert.False(result.FilletApplied);
            Assert.Equal(0.0, result.AppliedFilletRadiusMm, precision: 9);
            Assert.Null(result.WingUpperZMm);
            Assert.Null(result.WingLowerZMm);
        }
    }

    [Fact]
    public void GenerateMultiBlockMasters_SmoothGeometryWith3Blocks_Returns4StationsAnd12ContinuousEntries()
    {
        var fuselage = CreateStandardEllipticalFuselage(
            xStart: 0.0,
            xEnd: 400.0,
            widthMm: 80.0,
            topHeightMm: 40.0,
            bottomHeightMm: 40.0,
            hollowZones: [new HollowZone(50.0, 350.0, WallThicknessMm: 8.0)]);

        var airfoil = CreateNaca0012Airfoil();
        var wing = CreateMainWing(
            originX: 100.0,
            originZ: 0.0,
            rootChordMm: 160.0,
            dihedralDeg: 4.0,
            incidenceDeg: 1.0,
            airfoilId: airfoil.Id,
            filletRadiusMm: 6.0,
            blockCount: 3);

        var batch = WingFilletEngine.GenerateMultiBlockMasters(
            fuselage,
            wing,
            [airfoil],
            blockCount: 3,
            xStartMm: 110.0,
            xEndMm: 230.0);

        Assert.Equal(4, batch.Stations.Count);
        Assert.Equal(12, batch.BlockEntries.Count);
        Assert.True(batch.IsContinuous3D);
        Assert.Empty(batch.ContinuityWarnings);

        // 各ブロック (1..3) に L/R × Front/Rear の 4 エントリが揃っていること
        for (var blockIdx = 1; blockIdx <= 3; blockIdx++)
        {
            var blockEntries = batch.BlockEntries.Where(e => e.BlockIndex == blockIdx).ToList();
            Assert.Equal(4, blockEntries.Count);
            Assert.Contains(blockEntries, e => e is { SideLabel: "L", FaceLabel: "Front" });
            Assert.Contains(blockEntries, e => e is { SideLabel: "L", FaceLabel: "Rear" });
            Assert.Contains(blockEntries, e => e is { SideLabel: "R", FaceLabel: "Front" });
            Assert.Contains(blockEntries, e => e is { SideLabel: "R", FaceLabel: "Rear" });
        }
    }

    [Fact]
    public void GenerateMultiBlockMasters_AbruptAreaJump_FlagsIsContinuous3DFalseWithWarnings()
    {
        var jumpingFuselage = new FuselagePart
        {
            Name = "AbruptJumpFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 40.0, 20.0, 20.0),
                new FuselageStation(100.0, SectionPresetKind.Ellipse, 40.0, 20.0, 20.0),
                new FuselageStation(105.0, SectionPresetKind.Ellipse, 160.0, 80.0, 80.0),
                new FuselageStation(300.0, SectionPresetKind.Ellipse, 160.0, 80.0, 80.0)
            ]
        };

        var airfoil = CreateNaca0012Airfoil();
        var wing = CreateMainWing(
            originX: 50.0,
            originZ: 0.0,
            rootChordMm: 200.0,
            dihedralDeg: 0.0,
            incidenceDeg: 0.0,
            airfoilId: airfoil.Id,
            filletRadiusMm: 5.0,
            blockCount: 3);

        var batch = WingFilletEngine.GenerateMultiBlockMasters(
            jumpingFuselage,
            wing,
            [airfoil],
            blockCount: 3,
            xStartMm: 0.0,
            xEndMm: 300.0);

        Assert.Equal(4, batch.Stations.Count);
        Assert.Equal(12, batch.BlockEntries.Count);
        Assert.False(batch.IsContinuous3D);
        Assert.NotEmpty(batch.ContinuityWarnings);
    }

    [Fact]
    public void BuildHalfSectionWithTabs_LeftHalfHollowSection_AddsGuideSideTabsAndInnerOnlyCenterline()
    {
        var fuselage = CreateStandardEllipticalFuselage(
            xStart: 0.0,
            xEnd: 300.0,
            widthMm: 80.0,
            topHeightMm: 30.0,
            bottomHeightMm: 30.0,
            hollowZones: [new HollowZone(50.0, 250.0, WallThicknessMm: 8.0)]);

        var hollow = HollowSectionEngine.EvaluateAtX(fuselage, 150.0);
        Assert.True(hollow.IsHollow);
        Assert.NotNull(hollow.InnerContour);

        var filletConfig = new FuselageFilletConfig(
            ExtensionTabWidthMm: 8.0,
            ExtensionTabLengthMm: 8.0,
            OuterTabCornerRadiusMm: 0.0);

        var half = WingFilletEngine.BuildHalfSectionWithTabs(
            hollow.OuterContour,
            hollow.InnerContour,
            filletConfig,
            xMm: 150.0,
            isLeftHalf: true);

        Assert.True(half.IsLeftHalf);
        Assert.False(half.UsedHorizontalFallback);
        Assert.NotNull(half.InnerHalfContour);

        // 左半断面は -Y 側に胴体本体 (Y ≈ -40) があり、8mm×8mm 延長タブのみ +Y 側 (Y ≈ +8) へ張り出す
        Assert.True(half.OuterHalfContour.Min(p => p.X) <= -39.5);
        Assert.InRange(half.OuterHalfContour.Max(p => p.X), 7.9, 8.1);
        Assert.All(half.InnerHalfContour!, pt => Assert.True(pt.X <= 1e-9));

        // 中空断面の中心線 (Y=0) は内周輪郭の上下端のみを結ぶ
        var outerTopZ = hollow.OuterContour.Max(p => p.Y);
        var outerBotZ = hollow.OuterContour.Min(p => p.Y);
        var innerTopZ = half.InnerHalfContour![0].Y;
        var innerBotZ = half.InnerHalfContour![^1].Y;

        Assert.Equal(0.0, half.CenterlineStart.X, precision: 9);
        Assert.Equal(0.0, half.CenterlineEnd.X, precision: 9);
        Assert.Equal(innerTopZ, half.CenterlineStart.Y, precision: 9);
        Assert.Equal(innerBotZ, half.CenterlineEnd.Y, precision: 9);
        Assert.True(half.CenterlineStart.Y < outerTopZ - 1.0);
        Assert.True(half.CenterlineEnd.Y > outerBotZ + 1.0);
    }

    [Fact]
    public void BuildHalfSectionWithTabs_SteeplySlopedCustomContour_UsesHorizontalFallbackWithWarning()
    {
        // Y=0 端点の接線が水平から atan2(40, 20) ≈ 63.4° (> 35°) のひし形断面
        IReadOnlyList<Point2D> steepDiamond =
        [
            new Point2D(0.0, 40.0),
            new Point2D(20.0, 0.0),
            new Point2D(0.0, -40.0),
            new Point2D(-20.0, 0.0)
        ];

        var filletConfig = new FuselageFilletConfig(
            ExtensionTabWidthMm: 8.0,
            ExtensionTabLengthMm: 8.0,
            OuterTabCornerRadiusMm: 0.0);

        var half = WingFilletEngine.BuildHalfSectionWithTabs(
            steepDiamond,
            innerContour: null,
            filletConfig,
            xMm: 100.0,
            isLeftHalf: true);

        Assert.True(half.UsedHorizontalFallback);
        Assert.NotEmpty(half.Warnings);
        Assert.Contains(half.Warnings, w => w.Contains("水平延長タブ", StringComparison.Ordinal));
        Assert.Contains(half.OuterHalfContour, p => Math.Abs(p.X - 8.0) <= 1e-6 && Math.Abs(p.Y - 40.0) <= 1e-6);
        Assert.Contains(half.OuterHalfContour, p => Math.Abs(p.X - 8.0) <= 1e-6 && Math.Abs(p.Y + 40.0) <= 1e-6);
    }

    [Fact]
    public void FuselageVolumeCalculator_SolidEllipticalCylinder_MatchesAnalyticalVolumeWithinOnePercent()
    {
        const double widthMm = 80.0;
        const double topHeightMm = 30.0;
        const double bottomHeightMm = 30.0;
        const double lengthMm = 300.0;
        const double a = widthMm * 0.5;
        const double b = (topHeightMm + bottomHeightMm) * 0.5;

        var fuselage = CreateStandardEllipticalFuselage(
            xStart: 0.0,
            xEnd: lengthMm,
            widthMm: widthMm,
            topHeightMm: topHeightMm,
            bottomHeightMm: bottomHeightMm);

        var result = FuselageVolumeCalculator.Calculate(fuselage);

        var expectedCm3 = Math.PI * a * b * lengthMm / 1000.0;
        var relError = Math.Abs(result.GrossVolumeCm3 - expectedCm3) / expectedCm3;

        Assert.True(relError <= 0.01, $"Expected volume {expectedCm3:F3} cm^3, got {result.GrossVolumeCm3:F3} cm^3 (error {relError:P3}).");
        Assert.Equal(0.0, result.HollowVolumeCm3, precision: 9);
        Assert.Equal(result.GrossVolumeCm3, result.NetFoamVolumeCm3, precision: 9);
        Assert.Equal(result.NetFoamVolumeCm3 * 0.0104, result.FoamMassGrams, precision: 9);
        Assert.InRange(result.CenterOfGravityXMm, 149.9, 150.1);
    }

    [Fact]
    public void FuselageVolumeCalculator_MultiZoneHollowFuselage_SatisfiesVolumeMassAndCgInvariants()
    {
        const double xMin = 0.0;
        const double xMax = 400.0;

        var fuselage = new FuselagePart
        {
            Name = "MultiZoneVolumeFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(xMin, SectionPresetKind.Ellipse, 80.0, 30.0, 30.0),
                new FuselageStation(200.0, SectionPresetKind.Ellipse, 90.0, 35.0, 35.0),
                new FuselageStation(xMax, SectionPresetKind.Ellipse, 60.0, 25.0, 25.0)
            ],
            HollowZones =
            [
                new HollowZone(40.0, 140.0, WallThicknessMm: 8.0, MinInnerRadiusMm: 2.0, MinRemainingThicknessMm: 1.0),
                new HollowZone(200.0, 320.0, WallThicknessMm: 6.0, MinInnerRadiusMm: 2.0, MinRemainingThicknessMm: 1.0)
            ]
        };

        var result = FuselageVolumeCalculator.Calculate(fuselage);

        Assert.True(result.GrossVolumeCm3 > 0.0);
        Assert.True(result.HollowVolumeCm3 > 0.0);
        Assert.True(result.NetFoamVolumeCm3 > 0.0);
        Assert.InRange(
            Math.Abs(result.NetFoamVolumeCm3 - (result.GrossVolumeCm3 - result.HollowVolumeCm3)),
            0.0,
            1e-6);
        Assert.Equal(result.NetFoamVolumeCm3 * 0.0104, result.FoamMassGrams, precision: 9);
        Assert.InRange(result.CenterOfGravityXMm, xMin + 1e-6, xMax - 1e-6);
    }

    [Fact]
    public void ApplyWingFillet_NearLeadingAndTrailingEdges_TapersSmoothlyWithoutStepProtrusions()
    {
        var fuselage = CreateStandardEllipticalFuselage(
            xStart: 0.0,
            xEnd: 400.0,
            widthMm: 80.0,
            topHeightMm: 40.0,
            bottomHeightMm: 40.0);

        var airfoil = CreateNaca0012Airfoil();
        const double leX = 100.0;
        const double chord = 160.0;
        var wing = CreateMainWing(
            originX: leX,
            originZ: 0.0,
            rootChordMm: chord,
            dihedralDeg: 4.0,
            incidenceDeg: 0.0,
            airfoilId: airfoil.Id,
            filletRadiusMm: 8.0,
            blockCount: 3);

        // 前縁・後縁ちょうど（翼厚 0 近傍）では段差突起が出ずフィレットなしに滑らかに帰着する
        foreach (var tipX in new[] { leX, leX + chord })
        {
            var tipResult = WingFilletEngine.ApplyWingFillet(fuselage, wing, [airfoil], tipX);
            var baseSection = HollowSectionEngine.EvaluateAtX(fuselage, tipX);

            Assert.False(tipResult.FilletApplied);
            Assert.Equal(0.0, tipResult.AppliedFilletRadiusMm, precision: 9);
            Assert.Equal(baseSection.OuterAreaMm2, CrossSectionGenerator.ComputePolygonArea(tipResult.OuterContourWithFillet), precision: 6);
        }

        // 後縁に向かって単調にフィレット半径・増加面積が漸減し、自己交差も生じないこと
        double[] sampleChords = [0.75, 0.90, 0.96, 0.985, 0.995];
        var prevRadius = double.PositiveInfinity;
        var prevAddedArea = double.PositiveInfinity;

        foreach (var cRatio in sampleChords)
        {
            var x = leX + chord * cRatio;
            var res = WingFilletEngine.ApplyWingFillet(fuselage, wing, [airfoil], x);
            var baseSec = HollowSectionEngine.EvaluateAtX(fuselage, x);
            var addedArea = CrossSectionGenerator.ComputePolygonArea(res.OuterContourWithFillet) - baseSec.OuterAreaMm2;

            Assert.False(CrossSectionGenerator.HasSelfIntersection(res.OuterContourWithFillet));
            Assert.True(res.AppliedFilletRadiusMm <= prevRadius + 1e-9, $"Radius did not taper monotonically at chord={cRatio}: {res.AppliedFilletRadiusMm} > {prevRadius}");
            Assert.True(addedArea <= prevAddedArea + 1e-6, $"Added area did not taper monotonically at chord={cRatio}: {addedArea} > {prevAddedArea}");
            Assert.True(addedArea >= -1e-6);

            prevRadius = res.AppliedFilletRadiusMm;
            prevAddedArea = addedArea;
        }
    }

    [Fact]
    public void GenerateMultiBlockMasters_AsymmetricFuselage_GeneratesBothLeftAndRightEntries()
    {
        var asymmetricFuselage = new FuselagePart
        {
            Name = "AsymmetricFuselage",
            Kind = PartKind.Fuselage,
            Symmetry = false,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 80.0, 40.0, 40.0),
                new FuselageStation(400.0, SectionPresetKind.Ellipse, 80.0, 40.0, 40.0)
            ]
        };

        var airfoil = CreateNaca0012Airfoil();
        var wing = CreateMainWing(
            originX: 100.0,
            originZ: 0.0,
            rootChordMm: 160.0,
            dihedralDeg: 4.0,
            incidenceDeg: 0.0,
            airfoilId: airfoil.Id,
            filletRadiusMm: 6.0,
            blockCount: 2);

        var batch = WingFilletEngine.GenerateMultiBlockMasters(
            asymmetricFuselage,
            wing,
            [airfoil],
            blockCount: 2,
            xStartMm: 110.0,
            xEndMm: 210.0);

        Assert.Equal(3, batch.Stations.Count);
        Assert.Equal(8, batch.BlockEntries.Count);

        for (var blockIdx = 1; blockIdx <= 2; blockIdx++)
        {
            var blockEntries = batch.BlockEntries.Where(e => e.BlockIndex == blockIdx).ToList();
            Assert.Equal(4, blockEntries.Count);
            Assert.Contains(blockEntries, e => e is { SideLabel: "L", FaceLabel: "Front" });
            Assert.Contains(blockEntries, e => e is { SideLabel: "L", FaceLabel: "Rear" });
            Assert.Contains(blockEntries, e => e is { SideLabel: "R", FaceLabel: "Front" });
            Assert.Contains(blockEntries, e => e is { SideLabel: "R", FaceLabel: "Rear" });
        }
    }

    [Fact]
    public void BuildHalfSectionWithTabs_TabWidthDifferentFromWallThickness_ConnectsSeamlesslyToInnerCenterline()
    {
        var fuselage = CreateStandardEllipticalFuselage(
            xStart: 0.0,
            xEnd: 300.0,
            widthMm: 80.0,
            topHeightMm: 30.0,
            bottomHeightMm: 30.0,
            hollowZones: [new HollowZone(50.0, 250.0, WallThicknessMm: 8.0)]);

        var hollow = HollowSectionEngine.EvaluateAtX(fuselage, 150.0);
        Assert.True(hollow.IsHollow);
        Assert.NotNull(hollow.InnerContour);

        // ExtensionTabWidthMm (4.0) != WallThicknessMm (8.0)
        var filletConfig = new FuselageFilletConfig(
            ExtensionTabWidthMm: 4.0,
            ExtensionTabLengthMm: 10.0,
            OuterTabCornerRadiusMm: 1.5);

        var half = WingFilletEngine.BuildHalfSectionWithTabs(
            hollow.OuterContour,
            hollow.InnerContour,
            filletConfig,
            xMm: 150.0,
            isLeftHalf: true);

        Assert.NotNull(half.InnerHalfContour);
        Assert.InRange(half.OuterHalfContour[0].DistanceTo(half.CenterlineStart), 0.0, 1e-9);
        Assert.InRange(half.OuterHalfContour[^1].DistanceTo(half.CenterlineEnd), 0.0, 1e-9);
        Assert.InRange(half.CenterlineStart.DistanceTo(half.InnerHalfContour![0]), 0.0, 1e-9);
        Assert.InRange(half.CenterlineEnd.DistanceTo(half.InnerHalfContour![^1]), 0.0, 1e-9);

        // 外周タブ輪郭と内周半断面を連結した閉ループに自己交差や隙間がないこと
        var closedLoop = new List<Point2D>(half.OuterHalfContour);
        for (var i = half.InnerHalfContour.Count - 2; i >= 1; i--)
        {
            closedLoop.Add(half.InnerHalfContour[i]);
        }

        Assert.False(CrossSectionGenerator.HasSelfIntersection(closedLoop));
    }

    [Fact]
    public void FuselageVolumeCalculator_TaperedFuselageWithAutomaticHollowCutoff_AggregatesWarningsAndComputesValidMass()
    {
        // 後端に向けて先細りし、後部で中空自動打ち切りが多数スライス発生する胴体
        var taperedFuselage = new FuselagePart
        {
            Name = "TaperedCutoffFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 80.0, 30.0, 30.0),
                new FuselageStation(400.0, SectionPresetKind.Ellipse, 10.0, 4.0, 4.0)
            ],
            HollowZones =
            [
                new HollowZone(20.0, 380.0, WallThicknessMm: 8.0, MinInnerRadiusMm: 1.0, MinRemainingThicknessMm: 2.0)
            ]
        };

        var result = FuselageVolumeCalculator.Calculate(taperedFuselage, slices: 100);

        var cutoffWarnings = result.Warnings
            .Where(w => w.Contains("自動打ち切り", StringComparison.Ordinal))
            .ToList();

        Assert.Single(cutoffWarnings);
        Assert.Contains("計", cutoffWarnings[0], StringComparison.Ordinal);
        Assert.Contains("〜", cutoffWarnings[0], StringComparison.Ordinal);

        Assert.True(result.GrossVolumeCm3 > 0.0);
        Assert.True(result.HollowVolumeCm3 > 0.0);
        Assert.True(result.NetFoamVolumeCm3 > 0.0);
        Assert.InRange(
            Math.Abs(result.NetFoamVolumeCm3 - (result.GrossVolumeCm3 - result.HollowVolumeCm3)),
            0.0,
            1e-6);
        Assert.Equal(result.NetFoamVolumeCm3 * 0.0104, result.FoamMassGrams, precision: 9);
        Assert.InRange(result.CenterOfGravityXMm, 1e-6, 400.0 - 1e-6);
    }

    private static FuselagePart CreateStandardEllipticalFuselage(
        double xStart,
        double xEnd,
        double widthMm,
        double topHeightMm,
        double bottomHeightMm,
        IReadOnlyList<HollowZone>? hollowZones = null) =>
        new()
        {
            Name = "TestEllipticalFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(xStart, SectionPresetKind.Ellipse, widthMm, topHeightMm, bottomHeightMm),
                new FuselageStation(xEnd, SectionPresetKind.Ellipse, widthMm, topHeightMm, bottomHeightMm)
            ],
            HollowZones = hollowZones ?? []
        };

    private static WingPart CreateMainWing(
        double originX,
        double originZ,
        double rootChordMm,
        double dihedralDeg,
        double incidenceDeg,
        Guid airfoilId,
        double filletRadiusMm,
        int blockCount) =>
        new()
        {
            Name = "TestMainWing",
            Kind = PartKind.MainWing,
            Symmetry = true,
            Origin = new Point3D(originX, 0.0, originZ),
            Sections =
            [
                new WingSection(0.0, rootChordMm, XOffsetMm: 0.0, DihedralDeg: dihedralDeg, IncidenceDeg: incidenceDeg, AirfoilId: airfoilId),
                new WingSection(500.0, rootChordMm * 0.75, XOffsetMm: 20.0, DihedralDeg: dihedralDeg, IncidenceDeg: incidenceDeg, AirfoilId: airfoilId)
            ],
            WingFillet = new WingFilletConfig(Enabled: true, FilletRadiusMm: filletRadiusMm, BlockCount: blockCount)
        };

    private static AirfoilData CreateNaca0012Airfoil()
    {
        const int halfSamples = 32;
        const double t = 0.12;
        var points = new List<Point2D>(halfSamples * 2 + 1);

        static double HalfThickness(double x, double thickness)
        {
            var xc = Math.Clamp(x, 0.0, 1.0);
            return 5.0 * thickness * (0.2969 * Math.Sqrt(xc)
                - 0.1260 * xc
                - 0.3516 * xc * xc
                + 0.2843 * xc * xc * xc
                - 0.1036 * xc * xc * xc * xc);
        }

        for (var i = 0; i <= halfSamples; i++)
        {
            var beta = Math.PI * i / halfSamples;
            var x = 0.5 * (1.0 + Math.Cos(beta));
            points.Add(new Point2D(x, HalfThickness(x, t)));
        }

        for (var i = 1; i <= halfSamples; i++)
        {
            var beta = Math.PI * i / halfSamples;
            var x = 0.5 * (1.0 - Math.Cos(beta));
            points.Add(new Point2D(x, -HalfThickness(x, t)));
        }

        return new AirfoilData(
            Id: Guid.NewGuid(),
            Name: "NACA 0012",
            OriginalFormat: AirfoilFormat.Naca4,
            Points: points,
            TrailingEdgeGap: 0.0);
    }
}
