using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Sections;

public sealed record WingFilletSectionResult(
    double XMm,
    IReadOnlyList<Point2D> OuterContourWithFillet,
    IReadOnlyList<Point2D>? InnerContourUnfilleted,
    bool FilletApplied,
    double AppliedFilletRadiusMm,
    double? WingUpperZMm,
    double? WingLowerZMm,
    IReadOnlyList<string> Warnings);

public sealed record BlockStationMasterEntry(
    int BlockIndex,
    string SideLabel,
    string FaceLabel,
    double XMm,
    WingFilletSectionResult Section);

public sealed record WingFilletBatchResult(
    IReadOnlyList<WingFilletSectionResult> Stations,
    IReadOnlyList<BlockStationMasterEntry> BlockEntries,
    bool IsContinuous3D,
    IReadOnlyList<string> ContinuityWarnings);

public sealed record HalfSectionWithTabs(
    double XMm,
    bool IsLeftHalf,
    IReadOnlyList<Point2D> OuterHalfContour,
    IReadOnlyList<Point2D>? InnerHalfContour,
    Point2D CenterlineStart,
    Point2D CenterlineEnd,
    bool UsedHorizontalFallback,
    IReadOnlyList<string> Warnings);

public static class WingFilletEngine
{
    private const double Epsilon = 1e-7;
    private const double CenterlineTolerance = 1e-6;
    private const double HorizontalSnapDeg = 3.0;
    private const double MaxSteepTangentDeg = 35.0;
    private const double DefaultSymmetricThicknessRatio = 0.08;

    public static WingFilletSectionResult ApplyWingFillet(
        FuselagePart fuselage,
        WingPart wing,
        IReadOnlyList<AirfoilData> airfoils,
        double xMm,
        double? filletRadiusOverrideMm = null,
        int sampleCount = CrossSectionGenerator.DefaultSampleCount)
    {
        ArgumentNullException.ThrowIfNull(fuselage);
        ArgumentNullException.ThrowIfNull(wing);
        ArgumentNullException.ThrowIfNull(airfoils);
        NumericGuards.EnsureFinite(xMm, nameof(xMm));
        if (filletRadiusOverrideMm.HasValue)
        {
            NumericGuards.EnsureNonNegative(filletRadiusOverrideMm.Value, nameof(filletRadiusOverrideMm));
        }

        var baseHollow = HollowSectionEngine.EvaluateAtX(fuselage, xMm, sampleCount);
        var warnings = new List<string>(baseHollow.Warnings);
        var baseOuter = CleanClosedPolygon(baseHollow.OuterContour);

        if (baseOuter.Count < 3)
        {
            warnings.Add($"X={xMm:F2}mm: 外周輪郭が 3 点未満のため、ウィングフィレットを適用できません。");
            return new WingFilletSectionResult(
                xMm,
                baseHollow.OuterContour,
                baseHollow.InnerContour,
                FilletApplied: false,
                AppliedFilletRadiusMm: 0.0,
                WingUpperZMm: null,
                WingLowerZMm: null,
                warnings);
        }

        var requestedRadius = filletRadiusOverrideMm
            ?? (wing.WingFillet is { Enabled: true } wf ? wf.FilletRadiusMm : 0.0);

        var worldXMm = fuselage.Origin.X + xMm;
        var wingEval = EvaluateWingRootAtX(wing, airfoils, worldXMm, fuselage.Origin.Z, warnings);
        if (!wingEval.HasOverlap || wingEval.UpperZMm is null || wingEval.LowerZMm is null)
        {
            return new WingFilletSectionResult(
                xMm,
                baseHollow.OuterContour,
                baseHollow.InnerContour,
                FilletApplied: false,
                AppliedFilletRadiusMm: 0.0,
                WingUpperZMm: null,
                WingLowerZMm: null,
                warnings);
        }

        if (requestedRadius <= Epsilon)
        {
            return new WingFilletSectionResult(
                xMm,
                baseHollow.OuterContour,
                baseHollow.InnerContour,
                FilletApplied: false,
                AppliedFilletRadiusMm: 0.0,
                WingUpperZMm: wingEval.UpperZMm,
                WingLowerZMm: wingEval.LowerZMm,
                warnings);
        }

        var taperFactor = ComputeWingTipTaperFactor(
            worldXMm,
            wingEval.LeXMm,
            wingEval.ChordMm,
            wingEval.UpperZMm.Value - wingEval.LowerZMm.Value,
            requestedRadius);

        var effectiveRequestedRadius = requestedRadius * taperFactor;
        if (effectiveRequestedRadius <= Epsilon)
        {
            return new WingFilletSectionResult(
                xMm,
                baseHollow.OuterContour,
                baseHollow.InnerContour,
                FilletApplied: false,
                AppliedFilletRadiusMm: 0.0,
                WingUpperZMm: wingEval.UpperZMm,
                WingLowerZMm: wingEval.LowerZMm,
                warnings);
        }

        var wasClockwise = ComputeSignedArea(baseOuter) < 0.0;
        var (rightHalf, leftHalf) = SplitContourIntoRightAndLeftHalves(baseOuter);
        if (rightHalf.Count < 2 || leftHalf.Count < 2)
        {
            warnings.Add($"X={xMm:F2}mm: 胴体断面を中心線 (Y=0) で左右分割できなかったため、ウィングフィレットを適用できません。");
            return new WingFilletSectionResult(
                xMm,
                baseHollow.OuterContour,
                baseHollow.InnerContour,
                FilletApplied: false,
                AppliedFilletRadiusMm: 0.0,
                WingUpperZMm: wingEval.UpperZMm,
                WingLowerZMm: wingEval.LowerZMm,
                warnings);
        }

        double[] shrinkFactors = [1.0, 0.75, 0.5, 0.25, 0.1];
        foreach (var factor in shrinkFactors)
        {
            var candidateRadius = effectiveRequestedRadius * factor;
            var attemptWarnings = new List<string>();

            var filletedRight = ApplyFilletToRightHalf(
                rightHalf,
                wingEval.UpperZMm.Value,
                wingEval.LowerZMm.Value,
                wingEval.RootY,
                wingEval.DihedralDeg,
                candidateRadius,
                attemptWarnings,
                out var rightApplied);

            var filletedLeft = leftHalf;
            var leftApplied = false;
            if (wing.Symmetry)
            {
                var mirroredLeftAsRight = MirrorPolylineAcrossY0(leftHalf);
                var mirroredFilleted = ApplyFilletToRightHalf(
                    mirroredLeftAsRight,
                    wingEval.UpperZMm.Value,
                    wingEval.LowerZMm.Value,
                    wingEval.RootY,
                    wingEval.DihedralDeg,
                    candidateRadius,
                    attemptWarnings,
                    out leftApplied);
                filletedLeft = MirrorPolylineAcrossY0(mirroredFilleted);
            }

            if (!rightApplied && !leftApplied)
            {
                warnings.AddRange(attemptWarnings.Distinct());
                return new WingFilletSectionResult(
                    xMm,
                    baseHollow.OuterContour,
                    baseHollow.InnerContour,
                    FilletApplied: false,
                    AppliedFilletRadiusMm: 0.0,
                    WingUpperZMm: wingEval.UpperZMm,
                    WingLowerZMm: wingEval.LowerZMm,
                    warnings);
            }

            var assembled = AssembleFullContour(filletedRight, filletedLeft, wasClockwise);
            if (assembled.Count >= 3
                && !CrossSectionGenerator.HasSelfIntersection(assembled)
                && CrossSectionGenerator.ComputePolygonArea(assembled) > 1e-6)
            {
                warnings.AddRange(attemptWarnings.Distinct());
                if (factor < 1.0)
                {
                    warnings.Add(
                        $"X={xMm:F2}mm: ウィングフィレット半径 {effectiveRequestedRadius:F2}mm で自己交差が発生したため、{candidateRadius:F2}mm へ縮小しました。");
                }

                return new WingFilletSectionResult(
                    xMm,
                    assembled,
                    baseHollow.InnerContour,
                    FilletApplied: true,
                    AppliedFilletRadiusMm: candidateRadius,
                    WingUpperZMm: wingEval.UpperZMm,
                    WingLowerZMm: wingEval.LowerZMm,
                    warnings);
            }
        }

        warnings.Add(
            $"X={xMm:F2}mm: ウィングフィレット半径 {effectiveRequestedRadius:F2}mm 適用時の自己交差を解消できなかったため、フィレットなしへフォールバックしました。");

        return new WingFilletSectionResult(
            xMm,
            baseHollow.OuterContour,
            baseHollow.InnerContour,
            FilletApplied: false,
            AppliedFilletRadiusMm: 0.0,
            WingUpperZMm: wingEval.UpperZMm,
            WingLowerZMm: wingEval.LowerZMm,
            warnings);
    }

    public static WingFilletBatchResult GenerateMultiBlockMasters(
        FuselagePart fuselage,
        WingPart wing,
        IReadOnlyList<AirfoilData> airfoils,
        int blockCount,
        double xStartMm,
        double xEndMm)
    {
        ArgumentNullException.ThrowIfNull(fuselage);
        ArgumentNullException.ThrowIfNull(wing);
        ArgumentNullException.ThrowIfNull(airfoils);
        if (blockCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(blockCount), blockCount, "blockCount must be >= 1.");
        }
        NumericGuards.EnsureFinite(xStartMm, nameof(xStartMm));
        NumericGuards.EnsureFinite(xEndMm, nameof(xEndMm));
        if (xEndMm <= xStartMm)
        {
            throw new ArgumentOutOfRangeException(nameof(xEndMm), xEndMm, "xEndMm must be greater than xStartMm.");
        }

        var stations = new List<WingFilletSectionResult>(blockCount + 1);
        for (var i = 0; i <= blockCount; i++)
        {
            var xMm = i == blockCount
                ? xEndMm
                : xStartMm + (xEndMm - xStartMm) * i / blockCount;
            stations.Add(ApplyWingFillet(fuselage, wing, airfoils, xMm));
        }

        // 左右対称・非対称を問わず、各ブロックに対して L/R × Front/Rear の 4 面を出力する
        var entries = new List<BlockStationMasterEntry>(blockCount * 4);
        for (var blockIndex = 1; blockIndex <= blockCount; blockIndex++)
        {
            var front = stations[blockIndex - 1];
            var rear = stations[blockIndex];

            entries.Add(new BlockStationMasterEntry(blockIndex, "L", "Front", front.XMm, front));
            entries.Add(new BlockStationMasterEntry(blockIndex, "L", "Rear", rear.XMm, rear));
            entries.Add(new BlockStationMasterEntry(blockIndex, "R", "Front", front.XMm, front));
            entries.Add(new BlockStationMasterEntry(blockIndex, "R", "Rear", rear.XMm, rear));
        }

        var continuityWarnings = new List<string>();
        var isContinuous3D = true;
        var stationAreas = new double[stations.Count];
        var resampledContours = new IReadOnlyList<Point2D>?[stations.Count];

        for (var i = 0; i < stations.Count; i++)
        {
            var st = stations[i];
            if (CrossSectionGenerator.HasSelfIntersection(st.OuterContourWithFillet))
            {
                isContinuous3D = false;
                continuityWarnings.Add($"ステーション #{i} (X={st.XMm:F2}mm) の外周輪郭に自己交差が検出されました。");
            }

            stationAreas[i] = st.OuterContourWithFillet.Count >= 3
                ? CrossSectionGenerator.ComputePolygonArea(st.OuterContourWithFillet)
                : 0.0;

            if (stationAreas[i] <= 0.0)
            {
                isContinuous3D = false;
                continuityWarnings.Add($"ステーション #{i} (X={st.XMm:F2}mm) の外周断面積が 0 以下です。");
            }
            else if (st.OuterContourWithFillet.Count >= 3)
            {
                resampledContours[i] = CrossSectionGenerator.ResampleClockwiseFromTop(
                    st.OuterContourWithFillet,
                    CrossSectionGenerator.DefaultSampleCount);
            }
        }

        for (var i = 1; i < stations.Count; i++)
        {
            var prev = stations[i - 1];
            var curr = stations[i];
            var prevArea = stationAreas[i - 1];
            var currArea = stationAreas[i];

            if (prevArea > 1.0 && currArea > 1.0)
            {
                var ratio = currArea / prevArea;
                if (ratio > 2.5 || ratio < 0.4)
                {
                    isContinuous3D = false;
                    continuityWarnings.Add(
                        $"ステーション #{i - 1} (X={prev.XMm:F2}mm) -> #{i} (X={curr.XMm:F2}mm) 間で断面積が急変しています (比率: {ratio:F2}x)。");
                }
            }

            if (prev.FilletApplied != curr.FilletApplied)
            {
                isContinuous3D = false;
                continuityWarnings.Add(
                    $"ステーション #{i - 1} (X={prev.XMm:F2}mm) -> #{i} (X={curr.XMm:F2}mm) 間でフィレット適用状態が急変しています ({prev.FilletApplied} -> {curr.FilletApplied})。");
            }
            else if (prev.FilletApplied && curr.FilletApplied && prev.AppliedFilletRadiusMm > 1e-6)
            {
                var radiusRatio = curr.AppliedFilletRadiusMm / prev.AppliedFilletRadiusMm;
                if (radiusRatio < 0.5 || radiusRatio > 2.0)
                {
                    isContinuous3D = false;
                    continuityWarnings.Add(
                        $"ステーション #{i - 1} (X={prev.XMm:F2}mm) -> #{i} (X={curr.XMm:F2}mm) 間で適用フィレット半径が急変しました ({prev.AppliedFilletRadiusMm:F2}mm -> {curr.AppliedFilletRadiusMm:F2}mm)。");
                }
            }

            var radius = Math.Max(prev.AppliedFilletRadiusMm, curr.AppliedFilletRadiusMm);
            var maxZJump = Math.Max(15.0, 2.0 * radius);

            if (prev.WingUpperZMm is { } u0 && curr.WingUpperZMm is { } u1 && Math.Abs(u1 - u0) > maxZJump)
            {
                isContinuous3D = false;
                continuityWarnings.Add(
                    $"ステーション #{i - 1} -> #{i} 間で翼上面交点 Z が不連続に変化しました ({u0:F2}mm -> {u1:F2}mm, 許容差: {maxZJump:F2}mm)。");
            }

            if (prev.WingLowerZMm is { } l0 && curr.WingLowerZMm is { } l1 && Math.Abs(l1 - l0) > maxZJump)
            {
                isContinuous3D = false;
                continuityWarnings.Add(
                    $"ステーション #{i - 1} -> #{i} 間で翼下面交点 Z が不連続に変化しました ({l0:F2}mm -> {l1:F2}mm, 許容差: {maxZJump:F2}mm)。");
            }

            if (resampledContours[i - 1] is { } c0 && resampledContours[i] is { } c1)
            {
                var maxDisp = ComputeMaxCorrespondingPointDisplacement(c0, c1);
                var dx = curr.XMm - prev.XMm;
                var maxAllowedDisp = Math.Max(20.0, Math.Max(0.5 * dx, 2.5 * radius));
                if (maxDisp > maxAllowedDisp)
                {
                    isContinuous3D = false;
                    continuityWarnings.Add(
                        $"ステーション #{i - 1} (X={prev.XMm:F2}mm) -> #{i} (X={curr.XMm:F2}mm) 間で対応輪郭点の変位が大きすぎます ({maxDisp:F2}mm > 許容値 {maxAllowedDisp:F2}mm)。");
                }
            }
        }

        return new WingFilletBatchResult(stations, entries, isContinuous3D, continuityWarnings);
    }

    public static HalfSectionWithTabs BuildHalfSectionWithTabs(
        IReadOnlyList<Point2D> outerContour,
        IReadOnlyList<Point2D>? innerContour,
        FuselageFilletConfig filletConfig,
        double xMm,
        bool isLeftHalf = true)
    {
        ArgumentNullException.ThrowIfNull(outerContour);
        ArgumentNullException.ThrowIfNull(filletConfig);
        NumericGuards.EnsureFinite(xMm, nameof(xMm));
        filletConfig.Validate();

        var cleanedOuter = CleanClosedPolygon(outerContour);
        if (cleanedOuter.Count < 3)
        {
            throw new ArgumentException("outerContour must contain at least 3 distinct points.", nameof(outerContour));
        }

        var warnings = new List<string>();
        var outerHalf = ClipHalfPlaneOpenChain(cleanedOuter, isLeftHalf);
        if (outerHalf.Count < 2)
        {
            warnings.Add($"X={xMm:F2}mm: 外周輪郭の{(isLeftHalf ? "左" : "右")}半断面を抽出できませんでした。");
            return new HalfSectionWithTabs(
                xMm,
                isLeftHalf,
                [],
                null,
                new Point2D(0.0, 0.0),
                new Point2D(0.0, 0.0),
                UsedHorizontalFallback: false,
                warnings);
        }

        List<Point2D>? innerHalf = null;
        var innerCrossesCenterline = false;
        if (innerContour is not null)
        {
            var cleanedInner = CleanClosedPolygon(innerContour);
            if (cleanedInner.Count < 3)
            {
                throw new ArgumentException("innerContour must contain at least 3 distinct points when non-null.", nameof(innerContour));
            }

            var clippedInner = ClipHalfPlaneOpenChain(cleanedInner, isLeftHalf);
            if (clippedInner.Count >= 2)
            {
                innerHalf = clippedInner;
                innerCrossesCenterline = true;
            }
            else if (TryExtractSingleSideContainedPocket(cleanedInner, isLeftHalf, out var containedPocketLoop))
            {
                innerHalf = containedPocketLoop;
                innerCrossesCenterline = false;
            }
            else
            {
                warnings.Add($"X={xMm:F2}mm: 内周輪郭の{(isLeftHalf ? "左" : "右")}半断面を抽出できなかったため、中実として処理します。");
            }
        }

        var topOuter = outerHalf[0];
        var botOuter = outerHalf[^1];
        var totalHeight = topOuter.Y - botOuter.Y;

        var tabLength = filletConfig.ExtensionTabLengthMm;
        var tabWidth = filletConfig.ExtensionTabWidthMm;
        if (tabLength <= Epsilon || tabWidth <= Epsilon)
        {
            var clStart = innerCrossesCenterline && innerHalf is not null ? innerHalf[0] : topOuter;
            var clEnd = innerCrossesCenterline && innerHalf is not null ? innerHalf[^1] : botOuter;
            return new HalfSectionWithTabs(
                xMm,
                isLeftHalf,
                outerHalf,
                innerHalf,
                clStart,
                clEnd,
                UsedHorizontalFallback: false,
                warnings);
        }

        if (2.0 * tabWidth >= totalHeight - 1e-3)
        {
            var clampedWidth = Math.Max(0.0, totalHeight * 0.45);
            warnings.Add(
                $"X={xMm:F2}mm: 断面高さ ({totalHeight:F2}mm) に対して延長タブ幅 ({tabWidth:F2}mm) が過大なため、{clampedWidth:F2}mm へ縮小しました。");
            tabWidth = clampedWidth;
        }

        if (tabWidth <= Epsilon)
        {
            var clStart = innerCrossesCenterline && innerHalf is not null ? innerHalf[0] : topOuter;
            var clEnd = innerCrossesCenterline && innerHalf is not null ? innerHalf[^1] : botOuter;
            return new HalfSectionWithTabs(
                xMm,
                isLeftHalf,
                outerHalf,
                innerHalf,
                clStart,
                clEnd,
                UsedHorizontalFallback: false,
                warnings);
        }

        var guideDir = isLeftHalf ? 1.0 : -1.0;

        var topTangentDeg = ComputeEndpointAngleFromHorizontalDeg(outerHalf, isTop: true);
        var botTangentDeg = ComputeEndpointAngleFromHorizontalDeg(outerHalf, isTop: false);

        var usedFallback = false;
        Point2D topDir;
        Point2D botDir;

        if (topTangentDeg > MaxSteepTangentDeg || botTangentDeg > MaxSteepTangentDeg)
        {
            usedFallback = true;
            topDir = new Point2D(guideDir, 0.0);
            botDir = new Point2D(guideDir, 0.0);
            warnings.Add(
                $"X={xMm:F2}mm: 端面角度 (上={topTangentDeg:F1}°, 下={botTangentDeg:F1}°) が {MaxSteepTangentDeg:F0}° を超えるため、水平延長タブへフォールバックしました。");
        }
        else
        {
            topDir = ComputeEndpointOutwardDirection(outerHalf, isTop: true, guideDir);
            botDir = ComputeEndpointOutwardDirection(outerHalf, isTop: false, guideDir);
        }

        var centerlineInnerHalf = innerCrossesCenterline ? innerHalf : null;
        var candidateContour = ConstructTabbedOuterHalfContour(
            outerHalf,
            centerlineInnerHalf,
            topDir,
            botDir,
            tabLength,
            tabWidth,
            filletConfig.OuterTabCornerRadiusMm,
            guideDir,
            out var topTabInnerY,
            out var botTabInnerY,
            out var tabGeometryValid);

        if (!usedFallback && (!tabGeometryValid || topTabInnerY <= botTabInnerY + 1e-3 || HasTabSelfIntersection(candidateContour)))
        {
            usedFallback = true;
            topDir = new Point2D(guideDir, 0.0);
            botDir = new Point2D(guideDir, 0.0);
            candidateContour = ConstructTabbedOuterHalfContour(
                outerHalf,
                centerlineInnerHalf,
                topDir,
                botDir,
                tabLength,
                tabWidth,
                filletConfig.OuterTabCornerRadiusMm,
                guideDir,
                out topTabInnerY,
                out botTabInnerY,
                out _);
            warnings.Add(
                $"X={xMm:F2}mm: 接線延長タブが自己交差または重複したため、水平延長タブへフォールバックしました。");
        }

        var centerlineStart = centerlineInnerHalf is not null
            ? centerlineInnerHalf[0]
            : new Point2D(0.0, topTabInnerY);
        var centerlineEnd = centerlineInnerHalf is not null
            ? centerlineInnerHalf[^1]
            : new Point2D(0.0, botTabInnerY);

        return new HalfSectionWithTabs(
            xMm,
            isLeftHalf,
            candidateContour,
            innerHalf,
            centerlineStart,
            centerlineEnd,
            usedFallback,
            warnings);
    }

    private sealed record WingRootEvalResult(
        bool HasOverlap,
        double? UpperZMm,
        double? LowerZMm,
        double DihedralDeg,
        double RootY,
        double LeXMm,
        double ChordMm);

    private static WingRootEvalResult EvaluateWingRootAtX(
        WingPart wing,
        IReadOnlyList<AirfoilData> airfoils,
        double worldXMm,
        double fuselageOriginZMm,
        List<string> warnings)
    {
        if (wing.Sections.Count == 0)
        {
            return new WingRootEvalResult(false, null, null, 0.0, 0.0, 0.0, 0.0);
        }

        var rootSection = wing.Sections[0];
        var leX = wing.Origin.X + rootSection.XOffsetMm;
        var chord = rootSection.ChordMm;
        var rootY = Math.Max(0.0, wing.Origin.Y + rootSection.SpanPositionMm);

        if (chord <= 1e-6 || worldXMm < leX - 1e-6 || worldXMm > leX + chord + 1e-6)
        {
            return new WingRootEvalResult(false, null, null, rootSection.DihedralDeg, rootY, leX, chord);
        }

        IReadOnlyList<Point2D> normAirfoil;
        if (rootSection.AirfoilId is { } airfoilId)
        {
            var matched = airfoils.FirstOrDefault(a => a.Id == airfoilId);
            if (matched is not null && matched.Points.Count >= 4)
            {
                normAirfoil = matched.Points;
            }
            else
            {
                warnings.Add(
                    $"翼型 ID '{airfoilId}' が見つからないため、対称 {DefaultSymmetricThicknessRatio * 100:F0}% 厚み翼型で近似しました。");
                normAirfoil = BuildSymmetricNacaPoints(DefaultSymmetricThicknessRatio);
            }
        }
        else
        {
            normAirfoil = BuildSymmetricNacaPoints(DefaultSymmetricThicknessRatio);
        }

        var (upperZ, lowerZ) = SampleAirfoilPolygonZ(
            normAirfoil,
            leX,
            wing.Origin.Z - fuselageOriginZMm,
            chord,
            rootSection.EffectiveAngleDeg,
            worldXMm);

        return new WingRootEvalResult(true, upperZ, lowerZ, rootSection.DihedralDeg, rootY, leX, chord);
    }

    private static double ComputeWingTipTaperFactor(
        double xMm,
        double leXMm,
        double chordMm,
        double localThicknessMm,
        double requestedRadiusMm)
    {
        if (localThicknessMm <= 1e-3 || chordMm <= 1e-6)
        {
            return 0.0;
        }

        var distFromEdge = Math.Max(0.0, Math.Min(xMm - leXMm, (leXMm + chordMm) - xMm));
        if (distFromEdge <= 1e-4)
        {
            return 0.0;
        }

        var edgeFadeLen = Math.Min(chordMm * 0.05, Math.Max(2.0, requestedRadiusMm));
        var edgeRatio = edgeFadeLen > 1e-6 ? Math.Clamp(distFromEdge / edgeFadeLen, 0.0, 1.0) : 1.0;

        var thicknessThreshold = Math.Max(1.0, requestedRadiusMm * 0.5);
        var thickRatio = Math.Clamp(localThicknessMm / thicknessThreshold, 0.0, 1.0);

        var t = Math.Min(edgeRatio, thickRatio);
        return t * t * (3.0 - 2.0 * t);
    }

    private static IReadOnlyList<Point2D> BuildSymmetricNacaPoints(double thicknessRatio, int halfSamples = 32)
    {
        var points = new List<Point2D>(halfSamples * 2 + 1);
        for (var i = 0; i <= halfSamples; i++)
        {
            var beta = Math.PI * i / halfSamples;
            var x = 0.5 * (1.0 + Math.Cos(beta));
            var yt = SymmetricNacaHalfThickness(x, thicknessRatio);
            points.Add(new Point2D(x, yt));
        }

        for (var i = 1; i <= halfSamples; i++)
        {
            var beta = Math.PI * i / halfSamples;
            var x = 0.5 * (1.0 - Math.Cos(beta));
            var yt = SymmetricNacaHalfThickness(x, thicknessRatio);
            points.Add(new Point2D(x, -yt));
        }

        return points;
    }

    private static double SymmetricNacaHalfThickness(double x, double t)
    {
        var xc = Math.Clamp(x, 0.0, 1.0);
        return 5.0 * t * (0.2969 * Math.Sqrt(xc)
            - 0.1260 * xc
            - 0.3516 * xc * xc
            + 0.2843 * xc * xc * xc
            - 0.1036 * xc * xc * xc * xc);
    }

    private static (double UpperZ, double LowerZ) SampleAirfoilPolygonZ(
        IReadOnlyList<Point2D> normPoints,
        double leX,
        double wingOriginZ,
        double chordMm,
        double effectiveAngleDeg,
        double xMm)
    {
        var angleRad = effectiveAngleDeg * Math.PI / 180.0;
        var cos = Math.Cos(angleRad);
        var sin = Math.Sin(angleRad);

        var worldPts = new List<Point2D>(normPoints.Count);
        var minWorldX = double.PositiveInfinity;
        var maxWorldX = double.NegativeInfinity;

        foreach (var p in normPoints)
        {
            var lx = p.X * chordMm;
            var lz = p.Y * chordMm;
            var rx = lx * cos + lz * sin;
            var rz = -lx * sin + lz * cos;
            var wx = leX + rx;
            var wz = wingOriginZ + rz;
            worldPts.Add(new Point2D(wx, wz));
            if (wx < minWorldX) minWorldX = wx;
            if (wx > maxWorldX) maxWorldX = wx;
        }

        var queryX = Math.Clamp(xMm, minWorldX, maxWorldX);
        var zHits = new List<double>();

        for (var i = 0; i < worldPts.Count; i++)
        {
            var a = worldPts[i];
            var b = worldPts[(i + 1) % worldPts.Count];
            var dx = b.X - a.X;

            if (Math.Abs(dx) <= 1e-12)
            {
                if (Math.Abs(queryX - a.X) <= 1e-7)
                {
                    zHits.Add(a.Y);
                    zHits.Add(b.Y);
                }
                continue;
            }

            if ((a.X <= queryX + 1e-9 && b.X >= queryX - 1e-9)
                || (b.X <= queryX + 1e-9 && a.X >= queryX - 1e-9))
            {
                var t = Math.Clamp((queryX - a.X) / dx, 0.0, 1.0);
                zHits.Add(a.Y + t * (b.Y - a.Y));
            }
        }

        if (zHits.Count == 0)
        {
            return (wingOriginZ, wingOriginZ);
        }

        return (zHits.Max(), zHits.Min());
    }

    private static List<Point2D> ApplyFilletToRightHalf(
        IReadOnlyList<Point2D> rightHalfTopToBottom,
        double wingUpperZRoot,
        double wingLowerZRoot,
        double rootY,
        double dihedralDeg,
        double filletRadius,
        List<string> warnings,
        out bool applied)
    {
        applied = false;
        if (rightHalfTopToBottom.Count < 2 || filletRadius <= Epsilon)
        {
            return [.. rightHalfTopToBottom];
        }

        var clampedDihedral = Math.Clamp(dihedralDeg, -80.0, 80.0);
        if (Math.Abs(dihedralDeg) > 80.0)
        {
            warnings.Add($"上反角 {dihedralDeg:F1}° が大きいため、フィレット計算上 ±80° として扱います。");
        }

        var dihedralRad = clampedDihedral * Math.PI / 180.0;
        var slope = Math.Tan(dihedralRad);
        var wingOutDir = new Point2D(Math.Cos(dihedralRad), Math.Sin(dihedralRad));

        var upperHit = FindOutermostRayIntersection(rightHalfTopToBottom, rootY, wingUpperZRoot, slope);
        var lowerHit = FindOutermostRayIntersection(rightHalfTopToBottom, rootY, wingLowerZRoot, slope);

        if (upperHit is null || lowerHit is null)
        {
            warnings.Add("主翼の上下面と胴体外周の交点を両方取得できなかったため、フィレットを適用しません。");
            return [.. rightHalfTopToBottom];
        }

        var arcLengths = ComputeCumulativeArcLengths(rightHalfTopToBottom);
        var totalArc = arcLengths[^1];
        var sPu = arcLengths[upperHit.Value.SegmentIndex]
            + upperHit.Value.T * rightHalfTopToBottom[upperHit.Value.SegmentIndex].DistanceTo(rightHalfTopToBottom[upperHit.Value.SegmentIndex + 1]);
        var sPl = arcLengths[lowerHit.Value.SegmentIndex]
            + lowerHit.Value.T * rightHalfTopToBottom[lowerHit.Value.SegmentIndex].DistanceTo(rightHalfTopToBottom[lowerHit.Value.SegmentIndex + 1]);

        if (sPl < sPu)
        {
            warnings.Add("翼上面と下面の胴体交点順序が逆転しているため、フィレットを適用しません。");
            return [.. rightHalfTopToBottom];
        }

        var pU = upperHit.Value.Point;
        var pL = lowerHit.Value.Point;
        var localWallThickness = pU.DistanceTo(pL);
        if (localWallThickness <= 1e-3)
        {
            return [.. rightHalfTopToBottom];
        }

        var thicknessScale = Math.Clamp(localWallThickness / Math.Max(1.0, filletRadius * 0.5), 0.0, 1.0);
        var effectiveRadius = filletRadius * thicknessScale;
        if (effectiveRadius <= Epsilon)
        {
            return [.. rightHalfTopToBottom];
        }

        var tFuseUp = EstimateTangentAtArcLength(rightHalfTopToBottom, arcLengths, sPu, forward: false);
        var tFuseDown = EstimateTangentAtArcLength(rightHalfTopToBottom, arcLengths, sPl, forward: true);

        var thetaU = AngleBetween(tFuseUp, wingOutDir);
        var thetaL = AngleBetween(tFuseDown, wingOutDir);

        var dTanU = ComputeTangentDistance(effectiveRadius, thetaU);
        var dTanL = ComputeTangentDistance(effectiveRadius, thetaL);

        // 上端・下端の除外幅は周長比例の微小値に抑え、高翼・低翼配置でもフィレット成立を許容する
        var endMargin = Math.Min(0.1, totalArc * 0.002);
        var maxAbove = Math.Max(0.0, sPu - endMargin);
        var maxBelow = Math.Max(0.0, totalArc - sPl - endMargin);
        if (maxAbove <= 1e-4 || maxBelow <= 1e-4)
        {
            warnings.Add("翼交点が胴体上下端に近接しているため、ウィングフィレットを適用できません。");
            return [.. rightHalfTopToBottom];
        }

        var sAu = Math.Max(endMargin, sPu - Math.Min(dTanU, maxAbove));
        var sAl = Math.Min(totalArc - endMargin, sPl + Math.Min(dTanL, maxBelow));
        var actualDU = sPu - sAu;
        var actualDL = sAl - sPl;

        // 上下 bU / bL の翼側張り出し量を揃えて段差をなくす
        var sharedWingFlare = Math.Clamp(
            0.5 * (actualDU + actualDL),
            Math.Min(actualDU, actualDL),
            effectiveRadius);
        if (sharedWingFlare <= 1e-4)
        {
            return [.. rightHalfTopToBottom];
        }

        var aU = SamplePointAtArcLength(rightHalfTopToBottom, arcLengths, sAu);
        var aL = SamplePointAtArcLength(rightHalfTopToBottom, arcLengths, sAl);
        var tAuDown = EstimateTangentAtArcLength(rightHalfTopToBottom, arcLengths, sAu, forward: true);
        var tAlDown = EstimateTangentAtArcLength(rightHalfTopToBottom, arcLengths, sAl, forward: true);

        var bU = pU + wingOutDir * sharedWingFlare;
        var bL = pL + wingOutDir * sharedWingFlare;

        var upperArc = BuildFilletCurve(aU, tAuDown, bU, wingOutDir, effectiveRadius, thetaU);
        var lowerArc = BuildFilletCurve(bL, wingOutDir * -1.0, aL, tAlDown, effectiveRadius, thetaL);

        var result = new List<Point2D>();
        AppendPolylinePrefix(result, rightHalfTopToBottom, arcLengths, sAu);
        AppendUniquePoints(result, upperArc);
        if (bU.DistanceTo(bL) > 1e-4)
        {
            AppendUniquePoint(result, bL);
        }
        AppendUniquePoints(result, lowerArc);
        AppendPolylineSuffix(result, rightHalfTopToBottom, arcLengths, sAl);

        applied = true;
        return result;
    }

    private static List<Point2D> BuildFilletCurve(
        Point2D start,
        Point2D startTangent,
        Point2D end,
        Point2D endTangent,
        double radius,
        double cornerAngleRad)
    {
        var dist = start.DistanceTo(end);
        if (dist <= 1e-5)
        {
            return [start, end];
        }

        var turnAngle = Math.Clamp(Math.PI - cornerAngleRad, 0.05, Math.PI - 0.05);
        var kRaw = (4.0 / 3.0) * Math.Tan(turnAngle * 0.25) * radius;
        var k = Math.Clamp(kRaw, 0.05 * dist, 0.52 * dist);

        var p1 = start + startTangent * k;
        var p2 = end - endTangent * k;
        var bezier = new CubicBezierSegment2D(start, p1, p2, end);
        var tessellated = bezier.Tessellate(chordToleranceMm: 0.05);
        return [.. tessellated];
    }

    private static double ComputeTangentDistance(double radius, double cornerAngleRad)
    {
        if (cornerAngleRad >= Math.PI - 0.05)
        {
            return 0.1 * radius;
        }

        var clamped = Math.Clamp(cornerAngleRad, 0.2, Math.PI - 0.05);
        var cotHalf = 1.0 / Math.Tan(clamped * 0.5);
        return Math.Clamp(radius * cotHalf, 0.1 * radius, 2.5 * radius);
    }

    private static (int SegmentIndex, double T, Point2D Point)? FindOutermostRayIntersection(
        IReadOnlyList<Point2D> polyline,
        double yRoot,
        double zRoot,
        double slope)
    {
        (int SegmentIndex, double T, Point2D Point)? best = null;
        var bestY = double.NegativeInfinity;

        for (var i = 0; i < polyline.Count - 1; i++)
        {
            var a = polyline[i];
            var b = polyline[i + 1];

            var fa = a.Y - (zRoot + (a.X - yRoot) * slope);
            var fb = b.Y - (zRoot + (b.X - yRoot) * slope);

            if (Math.Abs(fa) <= 1e-9 && Math.Abs(fb) <= 1e-9)
            {
                var pt = a.X >= b.X ? a : b;
                var tFlat = a.X >= b.X ? 0.0 : 1.0;
                if (pt.X >= yRoot - 1e-6 && pt.X > bestY)
                {
                    bestY = pt.X;
                    best = (i, tFlat, pt);
                }
                continue;
            }

            if ((fa <= 1e-9 && fb >= -1e-9) || (fa >= -1e-9 && fb <= 1e-9))
            {
                var denom = fa - fb;
                if (Math.Abs(denom) <= 1e-12)
                {
                    continue;
                }

                var t = Math.Clamp(fa / denom, 0.0, 1.0);
                var pt = new Point2D(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y));
                if (pt.X >= yRoot - 1e-6 && pt.X > bestY)
                {
                    bestY = pt.X;
                    best = (i, t, pt);
                }
            }
        }

        return best;
    }

    private static double ComputeMaxCorrespondingPointDisplacement(
        IReadOnlyList<Point2D> a,
        IReadOnlyList<Point2D> b)
    {
        var count = Math.Min(a.Count, b.Count);
        var maxDist = 0.0;
        for (var i = 0; i < count; i++)
        {
            var d = a[i].DistanceTo(b[i]);
            if (d > maxDist)
            {
                maxDist = d;
            }
        }
        return maxDist;
    }

    private static double[] ComputeCumulativeArcLengths(IReadOnlyList<Point2D> polyline)
    {
        var lengths = new double[polyline.Count];
        for (var i = 1; i < polyline.Count; i++)
        {
            lengths[i] = lengths[i - 1] + polyline[i - 1].DistanceTo(polyline[i]);
        }
        return lengths;
    }

    private static Point2D SamplePointAtArcLength(IReadOnlyList<Point2D> polyline, double[] arcLengths, double s)
    {
        if (s <= 0.0) return polyline[0];
        if (s >= arcLengths[^1]) return polyline[^1];

        for (var i = 0; i < polyline.Count - 1; i++)
        {
            if (s <= arcLengths[i + 1])
            {
                var segLen = arcLengths[i + 1] - arcLengths[i];
                if (segLen <= 1e-12) return polyline[i];
                var t = (s - arcLengths[i]) / segLen;
                return new Point2D(
                    polyline[i].X + t * (polyline[i + 1].X - polyline[i].X),
                    polyline[i].Y + t * (polyline[i + 1].Y - polyline[i].Y));
            }
        }

        return polyline[^1];
    }

    private static Point2D EstimateTangentAtArcLength(
        IReadOnlyList<Point2D> polyline,
        double[] arcLengths,
        double s,
        bool forward)
    {
        var delta = Math.Min(0.5, arcLengths[^1] * 0.05);
        var p0 = SamplePointAtArcLength(polyline, arcLengths, Math.Max(0.0, s - delta));
        var p1 = SamplePointAtArcLength(polyline, arcLengths, Math.Min(arcLengths[^1], s + delta));
        var dir = forward ? p1 - p0 : p0 - p1;
        return NormalizeOrFallback(dir, forward ? new Point2D(0.0, -1.0) : new Point2D(0.0, 1.0));
    }

    private static void AppendPolylinePrefix(List<Point2D> target, IReadOnlyList<Point2D> source, double[] arcLengths, double sEnd)
    {
        for (var i = 0; i < source.Count; i++)
        {
            if (arcLengths[i] < sEnd - 1e-6)
            {
                AppendUniquePoint(target, source[i]);
            }
            else
            {
                break;
            }
        }
    }

    private static void AppendPolylineSuffix(List<Point2D> target, IReadOnlyList<Point2D> source, double[] arcLengths, double sStart)
    {
        for (var i = 0; i < source.Count; i++)
        {
            if (arcLengths[i] > sStart + 1e-6)
            {
                AppendUniquePoint(target, source[i]);
            }
        }
    }

    private static (List<Point2D> RightTopToBottom, List<Point2D> LeftTopToBottom) SplitContourIntoRightAndLeftHalves(
        IReadOnlyList<Point2D> closedPolygon)
    {
        var right = ClipHalfPlaneOpenChain(closedPolygon, isLeftHalf: false);
        var left = ClipHalfPlaneOpenChain(closedPolygon, isLeftHalf: true);
        return (right, left);
    }

    private static List<Point2D> AssembleFullContour(
        IReadOnlyList<Point2D> rightTopToBottom,
        IReadOnlyList<Point2D> leftTopToBottom,
        bool clockwise)
    {
        var assembled = new List<Point2D>(rightTopToBottom.Count + leftTopToBottom.Count);
        AppendUniquePoints(assembled, rightTopToBottom);
        for (var i = leftTopToBottom.Count - 1; i >= 0; i--)
        {
            AppendUniquePoint(assembled, leftTopToBottom[i]);
        }

        if (assembled.Count >= 2 && assembled[0].DistanceTo(assembled[^1]) <= Epsilon)
        {
            assembled.RemoveAt(assembled.Count - 1);
        }

        if (!clockwise && assembled.Count >= 3)
        {
            assembled.Reverse();
        }

        return assembled;
    }

    private static List<Point2D> MirrorPolylineAcrossY0(IReadOnlyList<Point2D> polyline)
    {
        var mirrored = new List<Point2D>(polyline.Count);
        foreach (var p in polyline)
        {
            mirrored.Add(new Point2D(-p.X, p.Y));
        }
        return mirrored;
    }

    private static bool TryExtractSingleSideContainedPocket(
        IReadOnlyList<Point2D> cleanedPolygon,
        bool isLeftHalf,
        out List<Point2D> closedLoop)
    {
        closedLoop = [];
        if (cleanedPolygon.Count < 3)
        {
            return false;
        }

        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        foreach (var pt in cleanedPolygon)
        {
            if (pt.X < minX) minX = pt.X;
            if (pt.X > maxX) maxX = pt.X;
        }

        var containedOnTargetSide = isLeftHalf
            ? maxX <= CenterlineTolerance && minX < -CenterlineTolerance
            : minX >= -CenterlineTolerance && maxX > CenterlineTolerance;

        if (!containedOnTargetSide || CrossSectionGenerator.ComputePolygonArea(cleanedPolygon) <= Epsilon)
        {
            return false;
        }

        closedLoop = new List<Point2D>(cleanedPolygon.Count + 1);
        foreach (var pt in cleanedPolygon)
        {
            closedLoop.Add(SnapCenterline(pt));
        }

        if (closedLoop[0].DistanceTo(closedLoop[^1]) > Epsilon)
        {
            closedLoop.Add(closedLoop[0]);
        }

        return closedLoop.Count >= 4;
    }

    private static List<Point2D> ClipHalfPlaneOpenChain(IReadOnlyList<Point2D> polygon, bool isLeftHalf)
    {
        bool IsInside(Point2D p) => isLeftHalf ? p.X <= 1e-9 : p.X >= -1e-9;

        var clipped = new List<Point2D>(polygon.Count + 4);
        for (var i = 0; i < polygon.Count; i++)
        {
            var curr = SnapCenterline(polygon[i]);
            var next = SnapCenterline(polygon[(i + 1) % polygon.Count]);
            var currIn = IsInside(curr);
            var nextIn = IsInside(next);

            if (currIn && nextIn)
            {
                AppendUniquePoint(clipped, next);
            }
            else if (currIn && !nextIn)
            {
                AppendUniquePoint(clipped, IntersectWithY0(curr, next));
            }
            else if (!currIn && nextIn)
            {
                AppendUniquePoint(clipped, IntersectWithY0(curr, next));
                AppendUniquePoint(clipped, next);
            }
        }

        if (clipped.Count >= 2 && clipped[0].DistanceTo(clipped[^1]) <= Epsilon)
        {
            clipped.RemoveAt(clipped.Count - 1);
        }

        if (clipped.Count < 3)
        {
            return [];
        }

        var topIdx = -1;
        var botIdx = -1;
        var maxZ = double.NegativeInfinity;
        var minZ = double.PositiveInfinity;

        for (var i = 0; i < clipped.Count; i++)
        {
            var p = clipped[i];
            if (Math.Abs(p.X) <= CenterlineTolerance)
            {
                if (p.Y > maxZ)
                {
                    maxZ = p.Y;
                    topIdx = i;
                }

                if (p.Y < minZ)
                {
                    minZ = p.Y;
                    botIdx = i;
                }
            }
        }

        if (topIdx < 0 || botIdx < 0 || topIdx == botIdx)
        {
            return [];
        }

        var forwardChain = ExtractChain(clipped, topIdx, botIdx, step: 1);
        var backwardChain = ExtractChain(clipped, topIdx, botIdx, step: -1);

        var forwardScore = forwardChain.Max(p => Math.Abs(p.X));
        var backwardScore = backwardChain.Max(p => Math.Abs(p.X));

        var chosen = forwardScore >= backwardScore ? forwardChain : backwardChain;
        chosen[0] = new Point2D(0.0, chosen[0].Y);
        chosen[^1] = new Point2D(0.0, chosen[^1].Y);
        return chosen;
    }

    private static List<Point2D> ExtractChain(IReadOnlyList<Point2D> loop, int startIdx, int endIdx, int step)
    {
        var chain = new List<Point2D>();
        var n = loop.Count;
        var idx = startIdx;
        for (var guard = 0; guard <= n; guard++)
        {
            chain.Add(loop[idx]);
            if (idx == endIdx)
            {
                break;
            }
            idx = (idx + step + n) % n;
        }
        return chain;
    }

    private static Point2D SnapCenterline(Point2D p) =>
        Math.Abs(p.X) <= CenterlineTolerance ? new Point2D(0.0, p.Y) : p;

    private static Point2D IntersectWithY0(Point2D a, Point2D b)
    {
        var denom = b.X - a.X;
        if (Math.Abs(denom) <= 1e-12)
        {
            return new Point2D(0.0, a.Y);
        }

        var t = Math.Clamp(-a.X / denom, 0.0, 1.0);
        return new Point2D(0.0, a.Y + t * (b.Y - a.Y));
    }

    private static double ComputeEndpointAngleFromHorizontalDeg(IReadOnlyList<Point2D> halfContour, bool isTop)
    {
        var endpoint = isTop ? halfContour[0] : halfContour[^1];
        Point2D neighbor = endpoint;

        if (isTop)
        {
            for (var i = 1; i < halfContour.Count; i++)
            {
                if (endpoint.DistanceTo(halfContour[i]) > 1e-4)
                {
                    neighbor = halfContour[i];
                    break;
                }
            }
        }
        else
        {
            for (var i = halfContour.Count - 2; i >= 0; i--)
            {
                if (endpoint.DistanceTo(halfContour[i]) > 1e-4)
                {
                    neighbor = halfContour[i];
                    break;
                }
            }
        }

        var v = endpoint - neighbor;
        if (v.DistanceTo(new Point2D(0.0, 0.0)) <= 1e-9)
        {
            return 0.0;
        }

        return Math.Atan2(Math.Abs(v.Y), Math.Abs(v.X)) * 180.0 / Math.PI;
    }

    private static Point2D ComputeEndpointOutwardDirection(
        IReadOnlyList<Point2D> halfContour,
        bool isTop,
        double guideDir)
    {
        var endpoint = isTop ? halfContour[0] : halfContour[^1];
        var neighbor = endpoint;

        if (isTop)
        {
            for (var i = 1; i < halfContour.Count; i++)
            {
                if (endpoint.DistanceTo(halfContour[i]) > 1e-4)
                {
                    neighbor = halfContour[i];
                    break;
                }
            }
        }
        else
        {
            for (var i = halfContour.Count - 2; i >= 0; i--)
            {
                if (endpoint.DistanceTo(halfContour[i]) > 1e-4)
                {
                    neighbor = halfContour[i];
                    break;
                }
            }
        }

        var v = endpoint - neighbor;
        if (v.X * guideDir < 0.0)
        {
            v = new Point2D(-v.X, -v.Y);
        }

        var normalized = NormalizeOrFallback(v, new Point2D(guideDir, 0.0));
        var angleFromHorizontalDeg = Math.Atan2(Math.Abs(normalized.Y), Math.Abs(normalized.X)) * 180.0 / Math.PI;
        if (angleFromHorizontalDeg <= HorizontalSnapDeg)
        {
            return new Point2D(guideDir, 0.0);
        }

        return normalized;
    }

    private static List<Point2D> ConstructTabbedOuterHalfContour(
        IReadOnlyList<Point2D> outerHalf,
        IReadOnlyList<Point2D>? innerHalf,
        Point2D topDir,
        Point2D botDir,
        double tabLength,
        double tabWidth,
        double outerCornerRadius,
        double guideDir,
        out double topTabInnerY,
        out double botTabInnerY,
        out bool isGeometryValid)
    {
        var topOuter = outerHalf[0];
        var botOuter = outerHalf[^1];

        // 接線方向に対して法線方向オフセットで実厚 tabWidth を維持する
        var topInwardNormal = NormalizeOrFallback(
            new Point2D(guideDir * topDir.Y, -guideDir * topDir.X),
            new Point2D(0.0, -1.0));
        var botInwardNormal = NormalizeOrFallback(
            new Point2D(-guideDir * botDir.Y, guideDir * botDir.X),
            new Point2D(0.0, 1.0));

        var topTipOuter = topOuter + topDir * tabLength;
        var topTipInner = topTipOuter + topInwardNormal * tabWidth;
        var botTipOuter = botOuter + botDir * tabLength;
        var botTipInner = botTipOuter + botInwardNormal * tabWidth;

        isGeometryValid = topTipInner.X * guideDir > 1e-4
            && botTipInner.X * guideDir > 1e-4
            && topTipInner.Y > botTipInner.Y + 1e-3;

        Point2D topTabInner;
        Point2D botTabInner;
        if (innerHalf is not null)
        {
            // 中空断面では ExtensionTabWidthMm != WallThicknessMm の場合でも Y=0 で内周端へ隙間・交差なく直結する
            topTabInner = innerHalf[0];
            botTabInner = innerHalf[^1];
        }
        else
        {
            var topSlopeYPerX = Math.Abs(topDir.X) > 1e-6 ? topDir.Y / topDir.X : 0.0;
            var botSlopeYPerX = Math.Abs(botDir.X) > 1e-6 ? botDir.Y / botDir.X : 0.0;
            topTabInner = new Point2D(0.0, topTipInner.Y - topSlopeYPerX * topTipInner.X);
            botTabInner = new Point2D(0.0, botTipInner.Y - botSlopeYPerX * botTipInner.X);
        }

        topTabInnerY = topTabInner.Y;
        botTabInnerY = botTabInner.Y;

        var topTabPoints = BuildRoundedOuterTabCornerPoints(
            topTabInner,
            topTipInner,
            topTipOuter,
            topOuter,
            outerCornerRadius);

        var botTabPoints = BuildRoundedOuterTabCornerPoints(
            botOuter,
            botTipOuter,
            botTipInner,
            botTabInner,
            outerCornerRadius);

        var result = new List<Point2D>(topTabPoints.Count + outerHalf.Count + botTabPoints.Count);
        AppendUniquePoints(result, topTabPoints);
        for (var i = 1; i < outerHalf.Count - 1; i++)
        {
            AppendUniquePoint(result, outerHalf[i]);
        }
        AppendUniquePoints(result, botTabPoints);

        return result;
    }

    private static List<Point2D> BuildRoundedOuterTabCornerPoints(
        Point2D p0,
        Point2D p1,
        Point2D p2,
        Point2D p3,
        double requestedRadius)
    {
        if (requestedRadius <= Epsilon)
        {
            return [p0, p1, p2, p3];
        }

        var len01 = p0.DistanceTo(p1);
        var len12 = p1.DistanceTo(p2);
        var len23 = p2.DistanceTo(p3);
        var maxR = Math.Min(Math.Min(len01, len23) * 0.45, len12 * 0.45);
        var r = Math.Min(requestedRadius, maxR);
        if (r <= Epsilon)
        {
            return [p0, p1, p2, p3];
        }

        var result = new List<Point2D> { p0 };
        AppendRoundedCorner(result, p0, p1, p2, r);
        AppendRoundedCorner(result, p1, p2, p3, r);
        AppendUniquePoint(result, p3);
        return result;
    }

    private static void AppendRoundedCorner(
        List<Point2D> output,
        Point2D prev,
        Point2D corner,
        Point2D next,
        double radius)
    {
        var d1 = NormalizeOrFallback(prev - corner, new Point2D(-1.0, 0.0));
        var d2 = NormalizeOrFallback(next - corner, new Point2D(0.0, 1.0));
        var angle = AngleBetween(d1, d2);
        if (angle <= 0.05 || angle >= Math.PI - 0.05)
        {
            AppendUniquePoint(output, corner);
            return;
        }

        var halfAngleTan = Math.Tan(angle * 0.5);
        var tanDist = Math.Min(
            radius / halfAngleTan,
            Math.Min(prev.DistanceTo(corner), next.DistanceTo(corner)) * 0.45);

        // tanDist 制限後の実効半径からベジェ制御点距離を算出する
        var effectiveRadius = tanDist * halfAngleTan;
        var entry = corner + d1 * tanDist;
        var exit = corner + d2 * tanDist;
        var turnAngle = Math.PI - angle;
        var handle = (4.0 / 3.0) * Math.Tan(turnAngle * 0.25) * effectiveRadius;
        handle = Math.Clamp(handle, 0.05 * entry.DistanceTo(exit), 0.52 * entry.DistanceTo(exit));

        var bezier = new CubicBezierSegment2D(
            entry,
            entry - d1 * handle,
            exit - d2 * handle,
            exit);
        AppendUniquePoints(output, bezier.Tessellate(chordToleranceMm: 0.05));
    }

    private static bool HasTabSelfIntersection(IReadOnlyList<Point2D> openTabbedContour)
    {
        if (openTabbedContour.Count < 4)
        {
            return false;
        }

        var closed = new List<Point2D>(openTabbedContour);
        if (closed[0].DistanceTo(closed[^1]) <= Epsilon)
        {
            closed.RemoveAt(closed.Count - 1);
        }

        return closed.Count >= 3 && CrossSectionGenerator.HasSelfIntersection(closed);
    }

    private static List<Point2D> CleanClosedPolygon(IReadOnlyList<Point2D> points)
    {
        var cleaned = new List<Point2D>(points.Count);
        foreach (var p in points)
        {
            AppendUniquePoint(cleaned, p);
        }

        if (cleaned.Count >= 2 && cleaned[0].DistanceTo(cleaned[^1]) <= Epsilon)
        {
            cleaned.RemoveAt(cleaned.Count - 1);
        }

        return cleaned;
    }

    private static double ComputeSignedArea(IReadOnlyList<Point2D> polygon)
    {
        var sum = 0.0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return sum * 0.5;
    }

    private static double AngleBetween(Point2D a, Point2D b)
    {
        var dot = Math.Clamp(a.X * b.X + a.Y * b.Y, -1.0, 1.0);
        return Math.Acos(dot);
    }

    private static Point2D NormalizeOrFallback(Point2D v, Point2D fallback)
    {
        var len = Math.Sqrt(v.X * v.X + v.Y * v.Y);
        return len > 1e-12 ? new Point2D(v.X / len, v.Y / len) : fallback;
    }

    private static void AppendUniquePoint(List<Point2D> list, Point2D pt)
    {
        if (list.Count == 0 || list[^1].DistanceTo(pt) > Epsilon)
        {
            list.Add(pt);
        }
    }

    private static void AppendUniquePoints(List<Point2D> list, IEnumerable<Point2D> pts)
    {
        foreach (var pt in pts)
        {
            AppendUniquePoint(list, pt);
        }
    }
}
