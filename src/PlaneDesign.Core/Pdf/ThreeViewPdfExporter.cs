using System.Globalization;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Pdf;

/// <summary>
/// 三面図 PDF 出力オプション。
/// 左上: 正面図 (YZ)、右上: 断面 A-A・タイトル欄、左下: 上面図 (XY, 機首上)、右下: 側面図 (XZ, 機首上・垂直尾翼左)。
/// </summary>
public sealed record ThreeViewPdfOptions(
    PageSizeMm? PageSize = null,
    double? ScaleDenominator = null,
    double? SectionXMm = null,
    double BorderMarginMm = 12.0,
    double ViewGapMm = 18.0,
    double StrokeWidthMm = 0.28,
    bool ShowStationsAndHollow = true,
    bool ShowAerodynamicCenter = true);

public sealed record ThreeViewPdfResult(
    byte[] PdfBytes,
    PageSizeMm PageSizeUsed,
    double ScaleDenominatorUsed,
    double ModelLengthMm,
    double ModelSpanMm,
    double ModelHeightMm,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 機体プロジェクトから正投影三面図（正面・上面・側面＋断面 A-A・諸元欄）のベクター PDF を生成するエクスポーター。
/// </summary>
public static class ThreeViewPdfExporter
{
    private static readonly double[] StandardScaleDenominators =
        [1.0, 1.5, 2.0, 2.5, 3.0, 4.0, 5.0, 6.0, 8.0, 10.0, 12.0, 15.0, 20.0, 25.0, 30.0, 40.0, 50.0, 100.0];

    private const int FuselageLongitudinalSamples = 32;
    private const int SectionContourSamples = 48;
    private const double TitleBarReservedHeightMm = 14.0;
    private const double ViewLabelHeightMm = 6.0;

    public static ThreeViewPdfResult Build(PlaneProject project, ThreeViewPdfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.Parts.Count == 0)
        {
            throw new InvalidOperationException("三面図を出力するパーツがありません。");
        }

        options ??= new ThreeViewPdfOptions();
        var pageSize = options.PageSize ?? VectorPdfWriter.A3Landscape;
        NumericGuards.EnsurePositive(pageSize.WidthMm, nameof(pageSize));
        NumericGuards.EnsurePositive(pageSize.HeightMm, nameof(pageSize));
        NumericGuards.EnsureNonNegative(options.BorderMarginMm, nameof(options.BorderMarginMm));
        NumericGuards.EnsureNonNegative(options.ViewGapMm, nameof(options.ViewGapMm));
        NumericGuards.EnsurePositive(options.StrokeWidthMm, nameof(options.StrokeWidthMm));
        if (options.ScaleDenominator.HasValue)
        {
            NumericGuards.EnsurePositive(options.ScaleDenominator.Value, nameof(options.ScaleDenominator));
        }

        var warnings = new List<string>();
        var fuselageSamples = BuildFuselageSamples(project);
        var bounds = ComputeBounds3D(project, fuselageSamples);
        var spanX = Math.Max(10.0, bounds.MaxX - bounds.MinX);
        var spanY = Math.Max(10.0, bounds.MaxY - bounds.MinY);
        var spanZ = Math.Max(10.0, bounds.MaxZ - bounds.MinZ);

        var innerLeft = options.BorderMarginMm;
        var innerRight = pageSize.WidthMm - options.BorderMarginMm;
        var innerBottom = options.BorderMarginMm + TitleBarReservedHeightMm;
        var innerTop = pageSize.HeightMm - options.BorderMarginMm;

        var availW = Math.Max(40.0, innerRight - innerLeft - 16.0);
        var availH = Math.Max(40.0, innerTop - innerBottom - 2.0 * ViewLabelHeightMm - 10.0);

        var totalModelW = spanY + spanZ;
        var totalModelH = spanZ + spanX;
        var maxScaleW = (availW - options.ViewGapMm) / totalModelW;
        var maxScaleH = (availH - options.ViewGapMm) / totalModelH;
        var fitScale = Math.Min(maxScaleW, maxScaleH);
        if (!double.IsFinite(fitScale) || fitScale <= 1e-6)
        {
            fitScale = 0.1;
        }

        double scaleDenominator;
        double scale;
        if (options.ScaleDenominator.HasValue)
        {
            scaleDenominator = options.ScaleDenominator.Value;
            scale = 1.0 / scaleDenominator;
            if (scale > fitScale * 1.001)
            {
                warnings.Add(
                    $"指定縮尺 1:{scaleDenominator:0.##} では図面が用紙枠に収まりきりません（自動フィット目安 1:{1.0 / fitScale:0.#} 以上）。");
            }
        }
        else
        {
            scaleDenominator = ChooseNiceScaleDenominator(fitScale);
            scale = 1.0 / scaleDenominator;
        }

        var scaledY = spanY * scale;
        var scaledZ = spanZ * scale;
        var scaledX = spanX * scale;

        var groupW = scaledY + options.ViewGapMm + scaledZ;
        var groupH = scaledZ + options.ViewGapMm + scaledX;

        var groupLeft = (innerLeft + innerRight - groupW) * 0.5;
        var groupBottom = (innerBottom + innerTop - ViewLabelHeightMm - groupH) * 0.5;

        // 投影整列された基準原点 (mm on PDF)
        // 左列 (FrontYZ & TopXY): Y座標の投影範囲 [groupLeft, groupLeft + scaledY]
        // 右列 (Section & SideXZ): Z座標の投影範囲 [sideLeft, sideLeft + scaledZ]
        // 下段 (TopXY & SideXZ): X座標の投影範囲 [groupBottom, groupBottom + scaledX] (上が MinX=機首, 下が MaxX=機尾)
        // 上段 (FrontYZ): Z座標の投影範囲 [frontBottom, frontBottom + scaledZ]
        var leftColOriginX = groupLeft - bounds.MinY * scale;
        var sideLeft = groupLeft + scaledY + options.ViewGapMm;
        // SideXZ: +Z が左、-Z が右 => px = sideLeft + (MaxZ - z) * scale
        var sideOriginX = sideLeft + bounds.MaxZ * scale;

        // TopXY & SideXZ: MinX(機首) が上 (groupBottom + scaledX), MaxX(機尾) が下 (groupBottom)
        // => py = groupBottom + (MaxX - x) * scale
        var bottomRowOriginY = groupBottom + bounds.MaxX * scale;

        // FrontYZ: MinZ が下 (frontBottom), MaxZ が上 (frontBottom + scaledZ)
        var frontBottom = groupBottom + scaledX + options.ViewGapMm;
        var frontOriginY = frontBottom - bounds.MinZ * scale;

        Point2D ProjectFront(Point3D p) => new(leftColOriginX + p.Y * scale, frontOriginY + p.Z * scale);
        Point2D ProjectTop(Point3D p) => new(leftColOriginX + p.Y * scale, bottomRowOriginY - p.X * scale);
        Point2D ProjectSide(Point3D p) => new(sideOriginX - p.Z * scale, bottomRowOriginY - p.X * scale);

        var doc = new VectorPdfDocument();
        var page = doc.AddPage(pageSize);
        page.SetRoundLineCapAndJoin();

        // 図枠
        page.SetStrokeGray(0.0);
        page.DrawRect(options.BorderMarginMm, options.BorderMarginMm,
            pageSize.WidthMm - 2.0 * options.BorderMarginMm,
            pageSize.HeightMm - 2.0 * options.BorderMarginMm,
            strokeWidthMm: 0.35);

        // タイトル・諸元帯 (図枠下端)
        var titleBarTopY = options.BorderMarginMm + TitleBarReservedHeightMm;
        page.DrawLine(
            new Point2D(options.BorderMarginMm, titleBarTopY),
            new Point2D(pageSize.WidthMm - options.BorderMarginMm, titleBarTopY),
            0.25);

        // 投影中心線（薄い破線）
        page.SetStrokeGray(0.6);
        page.SetDashPattern(3.0, 2.0);
        if (bounds.MinY <= 0.0 && bounds.MaxY >= 0.0)
        {
            var centerYLineX = leftColOriginX;
            page.DrawLine(new Point2D(centerYLineX, groupBottom - 4.0), new Point2D(centerYLineX, groupBottom + scaledX + 4.0), 0.15);
            page.DrawLine(new Point2D(centerYLineX, frontBottom - 4.0), new Point2D(centerYLineX, frontBottom + scaledZ + 4.0), 0.15);
        }
        page.ClearDashPattern();
        page.SetStrokeGray(0.0);

        // 3 ビュー描画
        DrawProjectInView(page, project, fuselageSamples, ViewPlane.FrontYZ, ProjectFront, options);
        DrawProjectInView(page, project, fuselageSamples, ViewPlane.TopXY, ProjectTop, options);
        DrawProjectInView(page, project, fuselageSamples, ViewPlane.SideXZ, ProjectSide, options);

        // 空力中心 (25% MAC) 描画
        double? aerodynamicCenterXMm = null;
        if (options.ShowAerodynamicCenter)
        {
            var mainWing = project.Parts
                .OfType<WingPart>()
                .FirstOrDefault(static w => w.Kind == PartKind.MainWing || w.Role == PartRole.MainWing);
            if (mainWing is not null)
            {
                try
                {
                    var mapping = project.AeroEdgeMapping;
                    var aero = AerodynamicsCalculator.CalculateFromProject(
                        project,
                        new ProjectAeroOptions(
                            MainWingPartId: mapping?.MainWingId ?? mainWing.Id,
                            HTailPartId: mapping?.HTailId,
                            VTailPartId: mapping?.VTailId,
                            FuselagePartId: mapping?.FuselageId,
                            AircraftMassKg: 0.2,
                            HTailMomentArmOverrideMm: mapping?.HTailMomentArmOverrideMm,
                            VTailMomentArmOverrideMm: mapping?.VTailMomentArmOverrideMm));
                    var acXMm = aero.Exact.AerodynamicCenter25XMm;
                    if (double.IsFinite(acXMm))
                    {
                        aerodynamicCenterXMm = acXMm;
                        DrawAerodynamicCenterOverlay(
                            page,
                            acXMm,
                            mainWing.Origin.Z,
                            groupLeft,
                            scaledY,
                            sideLeft,
                            scaledZ,
                            ProjectTop,
                            ProjectSide);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    warnings.Add($"空力中心 (25% MAC) を計算できませんでした: {ex.Message}");
                }
            }
        }

        // ビュー見出し
        page.DrawText("FRONT VIEW (YZ)", groupLeft, frontBottom + scaledZ + 3.0, 7.5);
        page.DrawText("TOP VIEW (XY)", groupLeft, groupBottom + scaledX + 3.0, 7.5);
        page.DrawText("SIDE VIEW (XZ)", sideLeft, groupBottom + scaledX + 3.0, 7.5);

        // 右上エリア: 胴体断面 A-A プレビュー (胴体が存在する場合)
        var primaryFuselage = project.Parts.OfType<FuselagePart>().FirstOrDefault(static f => f.Stations.Count > 0);
        if (primaryFuselage is not null)
        {
            var sectionX = options.SectionXMm ?? (primaryFuselage.Stations[0].XMm + primaryFuselage.Stations[^1].XMm) * 0.5;
            sectionX = Math.Clamp(sectionX, primaryFuselage.Stations[0].XMm, primaryFuselage.Stations[^1].XMm);
            var sectionBoxW = Math.Max(30.0, innerRight - sideLeft - 6.0);
            var sectionBoxH = Math.Max(30.0, innerTop - frontBottom - ViewLabelHeightMm - 4.0);
            DrawSectionInset(page, primaryFuselage, sectionX, sideLeft, frontBottom, sectionBoxW, sectionBoxH, options.StrokeWidthMm);
        }

        // 下端タイトルブロック＋スケールバー
        DrawTitleBlockAndScaleBar(page, project, pageSize, options.BorderMarginMm, scaleDenominator, spanX, spanY, spanZ, aerodynamicCenterXMm);

        var pdfBytes = doc.BuildBytes();

        if (doc.HasNonAsciiSubstitutions)
        {
            warnings.Add("標準フォント非対応文字（非ASCII等）が '?' に置換されました。");
        }

        return new ThreeViewPdfResult(
            PdfBytes: pdfBytes,
            PageSizeUsed: pageSize,
            ScaleDenominatorUsed: scaleDenominator,
            ModelLengthMm: spanX,
            ModelSpanMm: spanY,
            ModelHeightMm: spanZ,
            Warnings: warnings);
    }

    public static ThreeViewPdfResult ExportToFile(
        string outputPath,
        PlaneProject project,
        ThreeViewPdfOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var result = Build(project, options);
        AtomicFileWriter.WriteBytesAtomically(outputPath, result.PdfBytes);
        return result;
    }

    private sealed record LongitudinalSample(double XMm, double MinY, double MaxY, double MinZ, double MaxZ);

    private readonly record struct Bounds3D(
        double MinX, double MaxX,
        double MinY, double MaxY,
        double MinZ, double MaxZ);

    private static Dictionary<Guid, IReadOnlyList<LongitudinalSample>> BuildFuselageSamples(PlaneProject project)
    {
        var map = new Dictionary<Guid, IReadOnlyList<LongitudinalSample>>();
        foreach (var fuselage in project.Parts.OfType<FuselagePart>())
        {
            if (fuselage.Stations.Count == 0)
            {
                map[fuselage.Id] = [];
                continue;
            }

            var xSet = new SortedSet<double>();
            var minX = fuselage.Stations[0].XMm;
            var maxX = fuselage.Stations[^1].XMm;
            foreach (var st in fuselage.Stations)
            {
                xSet.Add(st.XMm);
            }
            for (var i = 0; i <= FuselageLongitudinalSamples; i++)
            {
                xSet.Add(minX + (maxX - minX) * i / FuselageLongitudinalSamples);
            }

            var samples = new List<LongitudinalSample>(xSet.Count);
            foreach (var x in xSet)
            {
                var profile = CrossSectionGenerator.GenerateAtX(fuselage, x, SectionContourSamples);
                if (profile.OuterContour.Count == 0)
                {
                    samples.Add(new LongitudinalSample(x, 0, 0, 0, 0));
                    continue;
                }

                var minY = double.PositiveInfinity;
                var maxY = double.NegativeInfinity;
                var minZ = double.PositiveInfinity;
                var maxZ = double.NegativeInfinity;
                foreach (var p in profile.OuterContour)
                {
                    if (p.X < minY) minY = p.X;
                    if (p.X > maxY) maxY = p.X;
                    if (p.Y < minZ) minZ = p.Y;
                    if (p.Y > maxZ) maxZ = p.Y;
                }
                samples.Add(new LongitudinalSample(x, minY, maxY, minZ, maxZ));
            }
            map[fuselage.Id] = samples;
        }
        return map;
    }

    private static Bounds3D ComputeBounds3D(
        PlaneProject project,
        Dictionary<Guid, IReadOnlyList<LongitudinalSample>> fuselageSamples)
    {
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;

        void Expand(double x, double y, double z)
        {
            if (double.IsFinite(x)) { if (x < minX) minX = x; if (x > maxX) maxX = x; }
            if (double.IsFinite(y)) { if (y < minY) minY = y; if (y > maxY) maxY = y; }
            if (double.IsFinite(z)) { if (z < minZ) minZ = z; if (z > maxZ) maxZ = z; }
        }

        foreach (var fuselage in project.Parts.OfType<FuselagePart>())
        {
            if (fuselageSamples.TryGetValue(fuselage.Id, out var samples))
            {
                var isMirrored = IsMirroredFuselage(fuselage);
                foreach (var s in samples)
                {
                    Expand(fuselage.Origin.X + s.XMm, fuselage.Origin.Y + s.MinY, fuselage.Origin.Z + s.MinZ);
                    Expand(fuselage.Origin.X + s.XMm, fuselage.Origin.Y + s.MaxY, fuselage.Origin.Z + s.MaxZ);
                    if (isMirrored)
                    {
                        Expand(fuselage.Origin.X + s.XMm, -fuselage.Origin.Y - s.MaxY, fuselage.Origin.Z + s.MinZ);
                        Expand(fuselage.Origin.X + s.XMm, -fuselage.Origin.Y - s.MinY, fuselage.Origin.Z + s.MaxZ);
                    }
                }
            }
        }

        foreach (var wing in project.Parts.OfType<WingPart>())
        {
            foreach (var panel in WingPanelGeometry.EnumeratePanels(wing))
            {
                var (rootLe, rootTe, tipLe, tipTe) = (panel.RootLe, panel.RootTe, panel.TipLe, panel.TipTe);

                Expand(rootLe.X, rootLe.Y, rootLe.Z);
                Expand(rootTe.X, rootTe.Y, rootTe.Z);
                Expand(tipLe.X, tipLe.Y, tipLe.Z);
                Expand(tipTe.X, tipTe.Y, tipTe.Z);

                if (ShouldMirrorWing(wing))
                {
                    Expand(rootLe.X, -rootLe.Y, rootLe.Z);
                    Expand(rootTe.X, -rootTe.Y, rootTe.Z);
                    Expand(tipLe.X, -tipLe.Y, tipLe.Z);
                    Expand(tipTe.X, -tipTe.Y, tipTe.Z);
                }
            }
        }

        foreach (var custom in project.Parts.OfType<CustomPart>())
        {
            foreach (var seg in custom.Segments)
            {
                foreach (var p in seg.Tessellate(0.5))
                {
                    switch (custom.Plane)
                    {
                        case ViewPlane.TopXY:
                            Expand(p.X, p.Y, 0.0);
                            break;
                        case ViewPlane.SideXZ:
                            Expand(p.X, 0.0, p.Y);
                            break;
                        case ViewPlane.FrontYZ:
                            Expand(0.0, p.X, p.Y);
                            break;
                    }
                }
            }
        }

        if (!double.IsFinite(minX)) { minX = 0.0; maxX = 300.0; }
        if (!double.IsFinite(minY)) { minY = -150.0; maxY = 150.0; }
        if (!double.IsFinite(minZ)) { minZ = -50.0; maxZ = 50.0; }

        return new Bounds3D(minX, maxX, minY, maxY, minZ, maxZ);
    }

    private static void DrawProjectInView(
        PdfPageBuilder page,
        PlaneProject project,
        Dictionary<Guid, IReadOnlyList<LongitudinalSample>> fuselageSamples,
        ViewPlane viewPlane,
        Func<Point3D, Point2D> project3D,
        ThreeViewPdfOptions options)
    {
        var stroke = options.StrokeWidthMm;

        // 1. 胴体
        foreach (var fuselage in project.Parts.OfType<FuselagePart>())
        {
            if (!fuselageSamples.TryGetValue(fuselage.Id, out var samples) || samples.Count < 2)
            {
                continue;
            }

            var isMirrored = IsMirroredFuselage(fuselage);
            var ySigns = viewPlane != ViewPlane.SideXZ && isMirrored ? new[] { 1.0, -1.0 } : new[] { 1.0 };

            foreach (var ySign in ySigns)
            {
                var originY = ySign * fuselage.Origin.Y;
                if (viewPlane == ViewPlane.FrontYZ)
                {
                    page.SetStrokeGray(0.45);
                    foreach (var st in fuselage.Stations)
                    {
                        var contour = CrossSectionGenerator.GenerateAtX(fuselage, st.XMm, SectionContourSamples).OuterContour;
                        if (contour.Count >= 3)
                        {
                            var pts = contour.Select(p => project3D(new Point3D(
                                fuselage.Origin.X + st.XMm,
                                originY + ySign * p.X,
                                fuselage.Origin.Z + p.Y))).ToArray();
                            page.DrawPolyline(pts, closed: true, stroke * 0.75);
                        }
                    }
                    page.SetStrokeGray(0.0);
                }
                else
                {
                    var outline = new List<Point2D>(samples.Count * 2);
                    for (var i = 0; i < samples.Count; i++)
                    {
                        var s = samples[i];
                        var p = viewPlane == ViewPlane.TopXY
                            ? new Point3D(fuselage.Origin.X + s.XMm, originY + ySign * s.MaxY, fuselage.Origin.Z)
                            : new Point3D(fuselage.Origin.X + s.XMm, fuselage.Origin.Y, fuselage.Origin.Z + s.MaxZ);
                        outline.Add(project3D(p));
                    }
                    for (var i = samples.Count - 1; i >= 0; i--)
                    {
                        var s = samples[i];
                        var p = viewPlane == ViewPlane.TopXY
                            ? new Point3D(fuselage.Origin.X + s.XMm, originY + ySign * s.MinY, fuselage.Origin.Z)
                            : new Point3D(fuselage.Origin.X + s.XMm, fuselage.Origin.Y, fuselage.Origin.Z + s.MinZ);
                        outline.Add(project3D(p));
                    }

                    page.DrawPolyline(outline, closed: true, stroke);

                    if (options.ShowStationsAndHollow)
                    {
                        page.SetStrokeGray(0.55);
                        page.SetDashPattern(1.8, 1.5);
                        foreach (var st in fuselage.Stations)
                        {
                            var nearest = FindNearestSample(samples, st.XMm);
                            var pA = viewPlane == ViewPlane.TopXY
                                ? new Point3D(fuselage.Origin.X + st.XMm, originY + ySign * nearest.MaxY, fuselage.Origin.Z)
                                : new Point3D(fuselage.Origin.X + st.XMm, fuselage.Origin.Y, fuselage.Origin.Z + nearest.MaxZ);
                            var pB = viewPlane == ViewPlane.TopXY
                                ? new Point3D(fuselage.Origin.X + st.XMm, originY + ySign * nearest.MinY, fuselage.Origin.Z)
                                : new Point3D(fuselage.Origin.X + st.XMm, fuselage.Origin.Y, fuselage.Origin.Z + nearest.MinZ);
                            page.DrawLine(project3D(pA), project3D(pB), stroke * 0.6);
                        }

                        page.SetStrokeGray(0.35);
                        page.SetDashPattern(3.0, 2.0);
                        foreach (var zone in fuselage.HollowZones)
                        {
                            foreach (var hx in new[] { zone.XStartMm, zone.XEndMm })
                            {
                                var nearest = FindNearestSample(samples, hx);
                                var pA = viewPlane == ViewPlane.TopXY
                                    ? new Point3D(fuselage.Origin.X + hx, originY + ySign * nearest.MaxY, fuselage.Origin.Z)
                                    : new Point3D(fuselage.Origin.X + hx, fuselage.Origin.Y, fuselage.Origin.Z + nearest.MaxZ);
                                var pB = viewPlane == ViewPlane.TopXY
                                    ? new Point3D(fuselage.Origin.X + hx, originY + ySign * nearest.MinY, fuselage.Origin.Z)
                                    : new Point3D(fuselage.Origin.X + hx, fuselage.Origin.Y, fuselage.Origin.Z + nearest.MinZ);
                                page.DrawLine(project3D(pA), project3D(pB), stroke * 0.65);
                            }
                        }

                        page.ClearDashPattern();
                        page.SetStrokeGray(0.0);
                    }
                }
            }
        }

        // 2. 翼パーツ
        foreach (var wing in project.Parts.OfType<WingPart>())
        {
            var isPlate = wing.IsFlatPlate && wing.EffectivePlateThicknessMm > 1e-6;
            var halfT = isPlate ? wing.EffectivePlateThicknessMm * 0.5 : 0.0;

            foreach (var panel in WingPanelGeometry.EnumeratePanels(wing))
            {
                var (rootLe, rootTe, tipLe, tipTe) = (panel.RootLe, panel.RootTe, panel.TipLe, panel.TipTe);

                if (isPlate && wing.Kind != PartKind.VTail && viewPlane is ViewPlane.SideXZ or ViewPlane.FrontYZ)
                {
                    DrawQuad(page, project3D,
                        rootLe with { Z = rootLe.Z + halfT }, rootTe with { Z = rootTe.Z + halfT },
                        tipTe with { Z = tipTe.Z + halfT }, tipLe with { Z = tipLe.Z + halfT }, stroke);
                    DrawQuad(page, project3D,
                        rootLe with { Z = rootLe.Z - halfT }, rootTe with { Z = rootTe.Z - halfT },
                        tipTe with { Z = tipTe.Z - halfT }, tipLe with { Z = tipLe.Z - halfT }, stroke);
                    if (viewPlane == ViewPlane.FrontYZ && wing.Symmetry)
                    {
                        DrawQuad(page, project3D,
                            rootLe with { Y = -rootLe.Y, Z = rootLe.Z + halfT }, rootTe with { Y = -rootTe.Y, Z = rootTe.Z + halfT },
                            tipTe with { Y = -tipTe.Y, Z = tipTe.Z + halfT }, tipLe with { Y = -tipLe.Y, Z = tipLe.Z + halfT }, stroke);
                        DrawQuad(page, project3D,
                            rootLe with { Y = -rootLe.Y, Z = rootLe.Z - halfT }, rootTe with { Y = -rootTe.Y, Z = rootTe.Z - halfT },
                            tipTe with { Y = -tipTe.Y, Z = tipTe.Z - halfT }, tipLe with { Y = -tipLe.Y, Z = tipLe.Z - halfT }, stroke);
                    }
                    continue;
                }

                if (isPlate && wing.Kind == PartKind.VTail && viewPlane is ViewPlane.TopXY or ViewPlane.FrontYZ)
                {
                    DrawQuad(page, project3D,
                        rootLe with { Y = rootLe.Y + halfT }, rootTe with { Y = rootTe.Y + halfT },
                        tipTe with { Y = tipTe.Y + halfT }, tipLe with { Y = tipLe.Y + halfT }, stroke);
                    DrawQuad(page, project3D,
                        rootLe with { Y = rootLe.Y - halfT }, rootTe with { Y = rootTe.Y - halfT },
                        tipTe with { Y = tipTe.Y - halfT }, tipLe with { Y = tipLe.Y - halfT }, stroke);
                    if (ShouldMirrorWing(wing))
                    {
                        DrawQuad(page, project3D,
                            rootLe with { Y = -rootLe.Y + halfT }, rootTe with { Y = -rootTe.Y + halfT },
                            tipTe with { Y = -tipTe.Y + halfT }, tipLe with { Y = -tipLe.Y + halfT }, stroke);
                        DrawQuad(page, project3D,
                            rootLe with { Y = -rootLe.Y - halfT }, rootTe with { Y = -rootTe.Y - halfT },
                            tipTe with { Y = -tipTe.Y - halfT }, tipLe with { Y = -tipLe.Y - halfT }, stroke);
                    }
                    continue;
                }

                DrawQuad(page, project3D, rootLe, rootTe, tipTe, tipLe, stroke);
                if (viewPlane != ViewPlane.SideXZ && ShouldMirrorWing(wing))
                {
                    DrawQuad(page, project3D,
                        rootLe with { Y = -rootLe.Y },
                        rootTe with { Y = -rootTe.Y },
                        tipTe with { Y = -tipTe.Y },
                        tipLe with { Y = -tipLe.Y },
                        stroke);
                }
            }
        }

        // 3. カスタムパーツ
        foreach (var custom in project.Parts.OfType<CustomPart>().Where(p => p.Plane == viewPlane))
        {
            foreach (var seg in custom.Segments)
            {
                var pts2D = seg.Tessellate(0.2);
                if (pts2D.Count < 2)
                {
                    continue;
                }

                var mapped = pts2D.Select(p => viewPlane switch
                {
                    ViewPlane.TopXY => project3D(new Point3D(p.X, p.Y, 0.0)),
                    ViewPlane.SideXZ => project3D(new Point3D(p.X, 0.0, p.Y)),
                    _ => project3D(new Point3D(0.0, p.X, p.Y))
                }).ToArray();
                page.DrawPolyline(mapped, closed: false, stroke);
            }
        }
    }

    private static void DrawQuad(
        PdfPageBuilder page,
        Func<Point3D, Point2D> project3D,
        Point3D a, Point3D b, Point3D c, Point3D d,
        double strokeWidthMm)
    {
        page.DrawPolyline([project3D(a), project3D(b), project3D(c), project3D(d)], closed: true, strokeWidthMm);
    }

    private static void DrawSectionInset(
        PdfPageBuilder page,
        FuselagePart fuselage,
        double sectionXMm,
        double boxLeft,
        double boxBottom,
        double boxWidth,
        double boxHeight,
        double strokeWidthMm)
    {
        var section = HollowSectionEngine.EvaluateAtX(fuselage, sectionXMm, SectionContourSamples);
        if (section.OuterContour.Count < 3)
        {
            return;
        }

        var minY = section.OuterContour.Min(static p => p.X);
        var maxY = section.OuterContour.Max(static p => p.X);
        var minZ = section.OuterContour.Min(static p => p.Y);
        var maxZ = section.OuterContour.Max(static p => p.Y);
        var w = Math.Max(1.0, maxY - minY);
        var h = Math.Max(1.0, maxZ - minZ);

        var pad = 6.0;
        var availW = Math.Max(10.0, boxWidth - 2.0 * pad);
        var availH = Math.Max(10.0, boxHeight - 2.0 * pad - 8.0);
        var insetScale = Math.Min(1.0, Math.Min(availW / w, availH / h));
        var cx = boxLeft + boxWidth * 0.5;
        var cy = boxBottom + (boxHeight - 6.0) * 0.5;
        var midY = (minY + maxY) * 0.5;
        var midZ = (minZ + maxZ) * 0.5;

        Point2D Map(Point2D p) => new(cx + (p.X - midY) * insetScale, cy + (p.Y - midZ) * insetScale);

        page.DrawText(
            string.Create(CultureInfo.InvariantCulture, $"SECTION A-A (X={sectionXMm:0.#}mm, 1:{1.0 / insetScale:0.##})"),
            boxLeft,
            boxBottom + boxHeight - 3.0,
            7.0);

        page.DrawPolyline(section.OuterContour.Select(Map).ToArray(), closed: true, strokeWidthMm);
        if (section.InnerContour is { Count: >= 3 })
        {
            page.SetDashPattern(2.0, 1.5);
            page.DrawPolyline(section.InnerContour.Select(Map).ToArray(), closed: true, strokeWidthMm * 0.85);
            page.ClearDashPattern();
        }
    }

    private static bool IsMirroredFuselage(FuselagePart fuselage) =>
        fuselage.Symmetry && Math.Abs(fuselage.Origin.Y) > 1e-6;

    private static bool ShouldMirrorWing(WingPart wing) =>
        wing.Symmetry && (wing.Kind != PartKind.VTail || Math.Abs(wing.Origin.Y) > 1e-6);

    private static void DrawAerodynamicCenterOverlay(
        PdfPageBuilder page,
        double acXMm,
        double mainWingOriginZMm,
        double topLeft,
        double topWidth,
        double sideLeft,
        double sideWidth,
        Func<Point3D, Point2D> projectTop,
        Func<Point3D, Point2D> projectSide)
    {
        var topMarker = projectTop(new Point3D(acXMm, 0.0, 0.0));
        var sideMarker = projectSide(new Point3D(acXMm, 0.0, mainWingOriginZMm));

        page.SetStrokeGray(0.25);
        page.SetDashPattern(2.5, 1.5);
        page.DrawLine(new Point2D(topLeft - 3.0, topMarker.Y), new Point2D(topLeft + topWidth + 3.0, topMarker.Y), 0.22);
        page.DrawLine(new Point2D(sideLeft - 3.0, sideMarker.Y), new Point2D(sideLeft + sideWidth + 3.0, sideMarker.Y), 0.22);
        page.ClearDashPattern();

        page.SetStrokeGray(0.0);
        DrawAcMarker(page, topMarker, radiusMm: 1.8);
        DrawAcMarker(page, sideMarker, radiusMm: 1.8);

        page.DrawText(
            string.Create(CultureInfo.InvariantCulture, $"AC X={acXMm:0.#}mm"),
            topLeft + topWidth + 3.5,
            topMarker.Y - 1.2,
            6.5);
        page.DrawText(
            "AC",
            sideLeft + sideWidth + 3.5,
            sideMarker.Y - 1.2,
            6.5);
    }

    private static void DrawAcMarker(PdfPageBuilder page, Point2D center, double radiusMm)
    {
        const int segments = 24;
        var circle = new Point2D[segments];
        for (var i = 0; i < segments; i++)
        {
            var angle = 2.0 * Math.PI * i / segments;
            circle[i] = new Point2D(center.X + radiusMm * Math.Cos(angle), center.Y + radiusMm * Math.Sin(angle));
        }

        page.DrawPolyline(circle, closed: true, 0.25);
        var cross = radiusMm * 1.45;
        page.DrawLine(new Point2D(center.X - cross, center.Y), new Point2D(center.X + cross, center.Y), 0.22);
        page.DrawLine(new Point2D(center.X, center.Y - cross), new Point2D(center.X, center.Y + cross), 0.22);
    }

    private static void DrawTitleBlockAndScaleBar(
        PdfPageBuilder page,
        PlaneProject project,
        PageSizeMm pageSize,
        double borderMarginMm,
        double scaleDenominator,
        double lengthMm,
        double spanMm,
        double heightMm,
        double? aerodynamicCenterXMm)
    {
        var yBase = borderMarginMm + 4.5;
        var leftX = borderMarginMm + 4.0;
        var projectTitle = string.IsNullOrWhiteSpace(project.Name) ? "PlaneDesign" : project.Name.Trim();
        var acSegment = aerodynamicCenterXMm.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"  |  AC={aerodynamicCenterXMm.Value:0.1}mm (25%MAC)")
            : string.Empty;

        var info = string.Create(
            CultureInfo.InvariantCulture,
            $"{projectTitle}  |  Scale 1:{scaleDenominator:0.##}  |  L={lengthMm:0.#}mm  B={spanMm:0.#}mm  H={heightMm:0.#}mm{acSegment}  |  {pageSize.WidthMm:0}x{pageSize.HeightMm:0}mm");
        page.DrawText(info, leftX, yBase, 8.0);

        // 右端に縮尺スケールバー (図面上の長さ 30〜60 mm 程度になるきりの良い実寸)
        double[] barRealLengths = [50.0, 100.0, 200.0, 250.0, 500.0, 1000.0];
        var chosenRealMm = barRealLengths[0];
        foreach (var candidate in barRealLengths)
        {
            var drawnLen = candidate / scaleDenominator;
            if (drawnLen >= 25.0 && drawnLen <= 70.0)
            {
                chosenRealMm = candidate;
                break;
            }
        }

        var drawnBarMm = chosenRealMm / scaleDenominator;
        var barRight = pageSize.WidthMm - borderMarginMm - 6.0;
        var barLeft = barRight - drawnBarMm;
        if (barLeft > leftX + 120.0)
        {
            var barY = borderMarginMm + 3.5;
            page.DrawLine(new Point2D(barLeft, barY), new Point2D(barRight, barY), 0.3);
            page.DrawLine(new Point2D(barLeft, barY), new Point2D(barLeft, barY + 2.5), 0.3);
            page.DrawLine(new Point2D(barRight, barY), new Point2D(barRight, barY + 2.5), 0.3);
            page.DrawText(
                string.Create(CultureInfo.InvariantCulture, $"{chosenRealMm:0}mm"),
                barLeft,
                barY + 3.8,
                7.0);
        }
    }

    private static double ChooseNiceScaleDenominator(double fitScale)
    {
        foreach (var d in StandardScaleDenominators)
        {
            if (1.0 / d <= fitScale + 1e-9)
            {
                return d;
            }
        }
        return Math.Ceiling((1.0 / fitScale) * 10.0) / 10.0;
    }

    private static LongitudinalSample FindNearestSample(IReadOnlyList<LongitudinalSample> samples, double xMm)
    {
        var best = samples[0];
        var bestDist = Math.Abs(best.XMm - xMm);
        for (var i = 1; i < samples.Count; i++)
        {
            var d = Math.Abs(samples[i].XMm - xMm);
            if (d < bestDist)
            {
                best = samples[i];
                bestDist = d;
            }
        }
        return best;
    }
}
