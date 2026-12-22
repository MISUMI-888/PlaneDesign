using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Sections;
using PlaneDesign.Core.Storage;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class MasterPdfTests
{
    private const double CoordinateToleranceMm = 0.05;
    private const double TightCoordinateToleranceMm = 0.005;
    private const double DiscretizedContourToleranceMm = 0.15;

    #region 1. Naca4Generator

    [Theory]
    [InlineData("0006", 0.06)]
    [InlineData("0008", 0.08)]
    [InlineData("2412", 0.12)]
    [InlineData("4412", 0.12)]
    public void Naca4Generator_ValidCodes_GeneratesSeligCcwClosedTrailingEdgeWithAccurateMaxThickness(
        string code,
        double expectedThicknessRatio)
    {
        var airfoil = Naca4Generator.Generate(code);

        Assert.Equal($"NACA {code}", airfoil.Name);
        Assert.Equal(AirfoilFormat.Naca4, airfoil.OriginalFormat);
        Assert.True(AirfoilParser.ComputeSignedArea(airfoil.Points) > 0.0,
            $"Expected Selig CCW orientation (signed area > 0) for NACA {code}.");
        Assert.True(airfoil.TrailingEdgeGap <= 1e-6,
            $"Expected closed trailing edge (<= 1e-6) for NACA {code}, got {airfoil.TrailingEdgeGap}.");

        // Selig order: TE -> upper surface -> LE -> lower surface -> TE
        var measuredMaxThickness = ComputeMaxVerticalThickness(airfoil.Points);
        var relativeError = Math.Abs(measuredMaxThickness - expectedThicknessRatio) / expectedThicknessRatio;
        Assert.True(
            relativeError <= 0.005,
            $"NACA {code}: measured max thickness={measuredMaxThickness:F6}, expected={expectedThicknessRatio:F6}, relError={relativeError:P3}.");
    }

    [Theory]
    [InlineData("123")]
    [InlineData("2400")]
    [InlineData("abcd")]
    [InlineData("2012")]
    [InlineData("0412")]
    [InlineData("")]
    public void Naca4Generator_InvalidCodes_ThrowsArgumentException(string invalidCode)
    {
        Assert.ThrowsAny<ArgumentException>(() => Naca4Generator.Generate(invalidCode));
    }

    [Fact]
    public void Naca4Generator_OpenTrailingEdge_GeneratesPositiveTrailingEdgeGap()
    {
        var airfoil = Naca4Generator.Generate("2412", closedTrailingEdge: false);

        Assert.Equal("NACA 2412", airfoil.Name);
        Assert.True(AirfoilParser.ComputeSignedArea(airfoil.Points) > 0.0);
        Assert.True(airfoil.TrailingEdgeGap > 1e-4,
            $"Expected open trailing edge (gap > 1e-4), got {airfoil.TrailingEdgeGap}.");
    }

    #endregion

    #region 2. VectorPdfDocument & PdfStreamCoordinateExtractor

    [Theory]
    [InlineData(297.0, 210.0)]
    [InlineData(420.0, 297.0)]
    public void VectorPdfDocument_A4AndA3_ProducesValidPdf14StructureAndExactMediaBox(
        double widthMm,
        double heightMm)
    {
        var doc = new VectorPdfDocument();
        var page = doc.AddPage(new PageSizeMm(widthMm, heightMm));
        page.DrawLine(new Point2D(10.0, 10.0), new Point2D(60.0, 10.0));

        var bytes = doc.BuildBytes();
        var ascii = Encoding.ASCII.GetString(bytes);

        Assert.StartsWith("%PDF-1.4", ascii, StringComparison.Ordinal);
        Assert.Contains("\nxref\n", ascii, StringComparison.Ordinal);
        Assert.Contains("\nstartxref\n", ascii, StringComparison.Ordinal);
        Assert.Contains("%%EOF", ascii, StringComparison.Ordinal);

        var extractedPages = PdfStreamCoordinateExtractor.Extract(bytes);
        var extractedPage = Assert.Single(extractedPages);
        Assert.InRange(Math.Abs(extractedPage.WidthMm - widthMm), 0.0, 0.01);
        Assert.InRange(Math.Abs(extractedPage.HeightMm - heightMm), 0.0, 0.01);
    }

    [Fact]
    public void VectorPdfDocument_LineRectPolylineAndScaleBar_ExtractWithinTightTolerance()
    {
        var doc = new VectorPdfDocument();
        var page = doc.AddPage(VectorPdfWriter.A4Landscape);

        var lineStart = new Point2D(25.0, 160.0);
        var lineEnd = new Point2D(115.0, 185.0);
        page.DrawLine(lineStart, lineEnd);

        page.DrawRect(xMm: 30.0, yMm: 90.0, widthMm: 80.0, heightMm: 45.0);

        IReadOnlyList<Point2D> triangle =
        [
            new Point2D(150.0, 90.0),
            new Point2D(210.0, 90.0),
            new Point2D(180.0, 140.0)
        ];
        page.DrawPolyline(triangle, closed: true);

        page.DrawScaleBar50mm(xMm: 12.0, yMm: 15.0);

        var bytes = doc.BuildBytes();
        var extracted = PdfStreamCoordinateExtractor.Extract(bytes);
        var extractedPage = Assert.Single(extracted);

        // All segments must have 0.35mm stroke width within 0.005mm
        Assert.All(extractedPage.Segments, seg =>
            Assert.InRange(Math.Abs(seg.StrokeWidthMm - 0.35), 0.0, TightCoordinateToleranceMm));

        // Direct line segment check
        Assert.Contains(extractedPage.Segments, seg =>
            PointsMatch(seg.StartMm, lineStart, TightCoordinateToleranceMm)
            && PointsMatch(seg.EndMm, lineEnd, TightCoordinateToleranceMm));

        // Rectangle 4 edges check
        AssertSegmentPresent(extractedPage.Segments, new Point2D(30.0, 90.0), new Point2D(110.0, 90.0), TightCoordinateToleranceMm);
        AssertSegmentPresent(extractedPage.Segments, new Point2D(110.0, 90.0), new Point2D(110.0, 135.0), TightCoordinateToleranceMm);
        AssertSegmentPresent(extractedPage.Segments, new Point2D(110.0, 135.0), new Point2D(30.0, 135.0), TightCoordinateToleranceMm);
        AssertSegmentPresent(extractedPage.Segments, new Point2D(30.0, 135.0), new Point2D(30.0, 90.0), TightCoordinateToleranceMm);

        // Closed polyline 3 edges check
        AssertSegmentPresent(extractedPage.Segments, triangle[0], triangle[1], TightCoordinateToleranceMm);
        AssertSegmentPresent(extractedPage.Segments, triangle[1], triangle[2], TightCoordinateToleranceMm);
        AssertSegmentPresent(extractedPage.Segments, triangle[2], triangle[0], TightCoordinateToleranceMm);

        // 50mm scale bar horizontal base + ticks + label check
        AssertSegmentPresent(extractedPage.Segments, new Point2D(12.0, 15.0), new Point2D(62.0, 15.0), TightCoordinateToleranceMm);
        AssertSegmentPresent(extractedPage.Segments, new Point2D(12.0, 15.0), new Point2D(12.0, 18.0), TightCoordinateToleranceMm);
        AssertSegmentPresent(extractedPage.Segments, new Point2D(62.0, 15.0), new Point2D(62.0, 18.0), TightCoordinateToleranceMm);
        Assert.Contains("50mm (Scale 1:1)", extractedPage.Texts);
    }

    [Fact]
    public void PdfStreamCoordinateExtractor_VerifyXrefTable_ReturnsTrueForValidPdfAndFalseForCorruptedXref()
    {
        var doc = new VectorPdfDocument();
        var page = doc.AddPage(VectorPdfWriter.A4Landscape);
        page.DrawLine(new Point2D(10.0, 10.0), new Point2D(60.0, 10.0));

        var validBytes = doc.BuildBytes();
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(validBytes, out var validError), validError);
        Assert.Null(validError);

        // Corrupt an object offset inside the xref table
        var corruptedText = Encoding.Latin1.GetString(validBytes)
            .Replace("00000 n \n", "99999 n \n", StringComparison.Ordinal);
        var corruptedBytes = Encoding.Latin1.GetBytes(corruptedText);

        Assert.False(PdfStreamCoordinateExtractor.VerifyXrefTable(corruptedBytes, out var corruptedError));
        Assert.False(string.IsNullOrWhiteSpace(corruptedError));
    }

    [Fact]
    public void AirfoilMasterPdfExporter_NonAsciiLabel_EmitsReplacementWarningAndDrawsFallbackAscii()
    {
        var airfoil = Naca4Generator.Generate("2412");
        var spec = new AirfoilMasterSpec(airfoil, ChordMm: 200.0, CustomLabel: "翼根");

        var result = AirfoilMasterPdfExporter.Build([spec]);

        Assert.False(result.OutputStoppedForConfirmation);
        Assert.NotNull(result.PdfBytes);
        Assert.Contains(result.Warnings, w => w.Contains("非 ASCII", StringComparison.Ordinal));

        var page = Assert.Single(PdfStreamCoordinateExtractor.Extract(result.PdfBytes!));
        Assert.Contains("??", page.Texts);
    }

    #endregion

    #region 3. FuselageMasterPdfExporter

    [Fact]
    public void FuselageMasterPdfExporter_UenoKiReferenceSection_MatchesExactDimensionsAndCenterlineDoesNotCutTabs()
    {
        // 上野機基準断面: 幅 80mm (半幅 40mm) × 高さ 60mm (半高 30mm)、壁厚 8mm、延長タブ 8mm × 8mm
        var uenoFuselage = new FuselagePart
        {
            Name = "UenoKi",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, WidthMm: 80.0, TopHeightMm: 30.0, BottomHeightMm: 30.0),
                new FuselageStation(300.0, SectionPresetKind.Ellipse, WidthMm: 80.0, TopHeightMm: 30.0, BottomHeightMm: 30.0)
            ],
            HollowZones =
            [
                new HollowZone(0.0, 300.0, WallThicknessMm: 8.0)
            ],
            FilletConfig = new FuselageFilletConfig(
                ExtensionTabWidthMm: 8.0,
                ExtensionTabLengthMm: 8.0,
                OuterTabCornerRadiusMm: 0.0)
        };

        var result = FuselageMasterPdfExporter.BuildFromFuselageStations(
            uenoFuselage,
            [150.0],
            new FuselageMasterPdfOptions(HalfSection: true, LeftHalf: true));

        Assert.Equal(VectorPdfWriter.A4Landscape, result.PageSizeUsed);
        Assert.Equal(1, result.PageCount);
        Assert.Single(result.Placements);

        var pages = PdfStreamCoordinateExtractor.Extract(result.PdfBytes);
        var page = Assert.Single(pages);

        // A4 Landscape (297 x 210 mm)
        Assert.InRange(Math.Abs(page.WidthMm - 297.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(page.HeightMm - 210.0), 0.0, CoordinateToleranceMm);

        // 50mm scale bar (bottom-left footer, y <= 20mm)
        var scaleBarBase = page.Segments.FirstOrDefault(s =>
            s.StartMm.Y < 20.0
            && Math.Abs(s.EndMm.Y - s.StartMm.Y) < CoordinateToleranceMm
            && Math.Abs(Math.Abs(s.EndMm.X - s.StartMm.X) - 50.0) <= CoordinateToleranceMm);
        Assert.NotNull(scaleBarBase);

        // Master item geometry segments (placed above footer, y > 50mm)
        var itemSegments = page.Segments.Where(s => s.StartMm.Y > 50.0 && s.EndMm.Y > 50.0).ToList();
        Assert.NotEmpty(itemSegments);

        var itemMinX = itemSegments.Min(s => Math.Min(s.StartMm.X, s.EndMm.X));
        var itemMaxX = itemSegments.Max(s => Math.Max(s.StartMm.X, s.EndMm.X));
        var itemMinY = itemSegments.Min(s => Math.Min(s.StartMm.Y, s.EndMm.Y));
        var itemMaxY = itemSegments.Max(s => Math.Max(s.StartMm.Y, s.EndMm.Y));

        // 水平全幅: 半幅 40.0mm + 延長タブ 8.0mm = 48.0mm
        var totalHorizontalSpan = itemMaxX - itemMinX;
        Assert.InRange(Math.Abs(totalHorizontalSpan - 48.0), 0.0, DiscretizedContourToleranceMm);

        // 垂直外周全高: 60.0mm
        var outerVerticalSpan = itemMaxY - itemMinY;
        Assert.InRange(Math.Abs(outerVerticalSpan - 60.0), 0.0, CoordinateToleranceMm);

        // 中心線位置 X = itemMinX + 40.0mm
        var centerlineX = itemMinX + 40.0;
        var centerlineSegments = itemSegments
            .Where(s =>
                Math.Abs(s.StartMm.X - centerlineX) <= DiscretizedContourToleranceMm
                && Math.Abs(s.EndMm.X - centerlineX) <= DiscretizedContourToleranceMm
                && Math.Abs(s.EndMm.Y - s.StartMm.Y) > 10.0)
            .ToList();
        var centerline = Assert.Single(centerlineSegments);
        var centerlineLength = Math.Abs(centerline.EndMm.Y - centerline.StartMm.Y);

        // 中心線は中空内周高さ (60 - 2*8 = 44.0mm) のみに引かれ、延長タブ (60.0mm) を切断しない
        Assert.InRange(Math.Abs(centerlineLength - 44.0), 0.0, DiscretizedContourToleranceMm);
        Assert.True(centerlineLength < 50.0, $"Centerline must not span full 60mm outer height; got {centerlineLength:F2}mm.");

        // 内周輪郭 (x < centerlineX かつ y がタブ内側帯域に収まる連続開リング): 垂直スパン 44.0mm (半幅 32.0mm)
        var innerSegments = itemSegments
            .Where(s =>
                s != centerline
                && Math.Max(s.StartMm.X, s.EndMm.X) <= centerlineX + CoordinateToleranceMm
                && Math.Min(s.StartMm.X, s.EndMm.X) >= itemMinX + 7.5
                && Math.Min(s.StartMm.Y, s.EndMm.Y) >= itemMinY + 7.5
                && Math.Max(s.StartMm.Y, s.EndMm.Y) <= itemMaxY - 7.5)
            .ToList();
        Assert.NotEmpty(innerSegments);

        var innerMinY = innerSegments.Min(s => Math.Min(s.StartMm.Y, s.EndMm.Y));
        var innerMaxY = innerSegments.Max(s => Math.Max(s.StartMm.Y, s.EndMm.Y));
        var innerMinX = innerSegments.Min(s => Math.Min(s.StartMm.X, s.EndMm.X));
        var innerMaxX = innerSegments.Max(s => Math.Max(s.StartMm.X, s.EndMm.X));

        Assert.InRange(Math.Abs((innerMaxY - innerMinY) - 44.0), 0.0, DiscretizedContourToleranceMm);
        Assert.InRange(Math.Abs((innerMaxX - innerMinX) - 32.0), 0.0, DiscretizedContourToleranceMm);
    }

    [Fact]
    public void FuselageMasterPdfExporter_SixSectionsOnA4Landscape_PacksWithoutOverlapAndRespectsSpacing()
    {
        var fuselage = new FuselagePart
        {
            Name = "SixStationFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, WidthMm: 40.0, TopHeightMm: 15.0, BottomHeightMm: 15.0),
                new FuselageStation(500.0, SectionPresetKind.Ellipse, WidthMm: 80.0, TopHeightMm: 30.0, BottomHeightMm: 30.0)
            ],
            HollowZones =
            [
                new HollowZone(50.0, 450.0, WallThicknessMm: 6.0)
            ],
            FilletConfig = new FuselageFilletConfig(ExtensionTabWidthMm: 6.0, ExtensionTabLengthMm: 6.0)
        };

        const double spacingMm = 10.0;
        var options = new FuselageMasterPdfOptions(
            HalfSection: true,
            LeftHalf: true,
            PageMarginMm: 12.0,
            ItemSpacingMm: spacingMm);

        var xStations = new[] { 50.0, 120.0, 190.0, 260.0, 330.0, 400.0 };
        var result = FuselageMasterPdfExporter.BuildFromFuselageStations(fuselage, xStations, options);

        Assert.Equal(VectorPdfWriter.A4Landscape, result.PageSizeUsed);
        Assert.Equal(6, result.Placements.Count);

        foreach (var pageGroup in result.Placements.GroupBy(p => p.PageIndex))
        {
            var items = pageGroup.ToList();
            for (var i = 0; i < items.Count; i++)
            {
                for (var j = i + 1; j < items.Count; j++)
                {
                    var a = items[i];
                    var b = items[j];

                    var separatedHorizontally =
                        b.MinXMm >= a.MaxXMm + spacingMm - CoordinateToleranceMm
                        || a.MinXMm >= b.MaxXMm + spacingMm - CoordinateToleranceMm;
                    var separatedVertically =
                        b.MinYMm >= a.MaxYMm + spacingMm - CoordinateToleranceMm
                        || a.MinYMm >= b.MaxYMm + spacingMm - CoordinateToleranceMm;

                    Assert.True(
                        separatedHorizontally || separatedVertically,
                        $"Placements '{a.Label}' ({a.MinXMm:F2},{a.MinYMm:F2})-({a.MaxXMm:F2},{a.MaxYMm:F2}) and " +
                        $"'{b.Label}' ({b.MinXMm:F2},{b.MinYMm:F2})-({b.MaxXMm:F2},{b.MaxYMm:F2}) overlap or violate spacing {spacingMm}mm.");
                }
            }
        }
    }

    [Fact]
    public void FuselageMasterPdfExporter_MultiBlockWingFilletBatchN2_Exports8EntriesWithBlockFaceSideLabels()
    {
        var airfoil = Naca4Generator.Generate("0012");
        var fuselage = new FuselagePart
        {
            Name = "FilletBatchFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, WidthMm: 80.0, TopHeightMm: 35.0, BottomHeightMm: 35.0),
                new FuselageStation(400.0, SectionPresetKind.Ellipse, WidthMm: 80.0, TopHeightMm: 35.0, BottomHeightMm: 35.0)
            ],
            HollowZones =
            [
                new HollowZone(50.0, 350.0, WallThicknessMm: 8.0)
            ],
            FilletConfig = new FuselageFilletConfig(ExtensionTabWidthMm: 8.0, ExtensionTabLengthMm: 8.0)
        };

        var wing = new WingPart
        {
            Name = "BatchMainWing",
            Kind = PartKind.MainWing,
            Symmetry = true,
            Origin = new Point3D(100.0, 0.0, 0.0),
            Sections =
            [
                new WingSection(0.0, 160.0, XOffsetMm: 0.0, DihedralDeg: 4.0, IncidenceDeg: 1.0, AirfoilId: airfoil.Id),
                new WingSection(500.0, 120.0, XOffsetMm: 20.0, DihedralDeg: 4.0, IncidenceDeg: 1.0, AirfoilId: airfoil.Id)
            ],
            WingFillet = new WingFilletConfig(Enabled: true, FilletRadiusMm: 6.0, BlockCount: 2)
        };

        var batch = WingFilletEngine.GenerateMultiBlockMasters(
            fuselage,
            wing,
            [airfoil],
            blockCount: 2,
            xStartMm: 110.0,
            xEndMm: 210.0);

        Assert.Equal(3, batch.Stations.Count);
        Assert.Equal(8, batch.BlockEntries.Count);

        var result = FuselageMasterPdfExporter.BuildFromWingFilletBatch(
            batch,
            fuselage.FilletConfig,
            wallThicknessMm: 8.0);

        Assert.Equal(8, result.Placements.Count);

        var extractedPages = PdfStreamCoordinateExtractor.Extract(result.PdfBytes);
        var allTexts = extractedPages.SelectMany(p => p.Texts).ToList();

        for (var block = 1; block <= 2; block++)
        {
            foreach (var face in new[] { "Front", "Rear" })
            {
                foreach (var side in new[] { "L", "R" })
                {
                    var expectedPrefix = $"Block {block} {face} {side}";
                    Assert.Contains(result.Placements, p => p.Label == expectedPrefix);
                    Assert.Contains(allTexts, t => t.Contains(expectedPrefix, StringComparison.Ordinal));
                }
            }
        }
    }

    [Fact]
    public void FuselageMasterPdfExporter_OversizeModes_SwitchToA3ErrorAndSplitPagesBehaveAsSpecified()
    {
        // Half-width = 300mm (+ 8mm tab = 308mm > A4 usable 273mm, < A3 usable 396mm)
        // Height = 220mm (+ 10mm header = 230mm > A4 usable 176mm, < A3 usable 263mm)
        var largeFuselage = new FuselagePart
        {
            Name = "OversizeFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, WidthMm: 600.0, TopHeightMm: 110.0, BottomHeightMm: 110.0),
                new FuselageStation(200.0, SectionPresetKind.Ellipse, WidthMm: 600.0, TopHeightMm: 110.0, BottomHeightMm: 110.0)
            ],
            FilletConfig = new FuselageFilletConfig(ExtensionTabWidthMm: 8.0, ExtensionTabLengthMm: 8.0)
        };

        // 1) SwitchToA3
        var a3Result = FuselageMasterPdfExporter.BuildFromFuselageStations(
            largeFuselage,
            [100.0],
            new FuselageMasterPdfOptions(OversizeMode: FuselageOversizeMode.SwitchToA3));

        Assert.Equal(VectorPdfWriter.A3Landscape, a3Result.PageSizeUsed);
        Assert.NotEmpty(a3Result.Warnings);
        var a3Pages = PdfStreamCoordinateExtractor.Extract(a3Result.PdfBytes);
        Assert.Single(a3Pages);
        Assert.InRange(Math.Abs(a3Pages[0].WidthMm - 420.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(a3Pages[0].HeightMm - 297.0), 0.0, CoordinateToleranceMm);

        // 2) Error
        Assert.Throws<InvalidOperationException>(() =>
            FuselageMasterPdfExporter.BuildFromFuselageStations(
                largeFuselage,
                [100.0],
                new FuselageMasterPdfOptions(OversizeMode: FuselageOversizeMode.Error)));

        // 3) SplitPages
        var splitResult = FuselageMasterPdfExporter.BuildFromFuselageStations(
            largeFuselage,
            [100.0],
            new FuselageMasterPdfOptions(OversizeMode: FuselageOversizeMode.SplitPages));

        Assert.Equal(VectorPdfWriter.A4Landscape, splitResult.PageSizeUsed);
        Assert.True(splitResult.PageCount > 1, $"Expected multiple tiled pages, got {splitResult.PageCount}.");
        Assert.Equal(splitResult.PageCount, splitResult.Placements.Count);
        Assert.NotEmpty(splitResult.Warnings);
        Assert.All(splitResult.Placements, p => Assert.Contains("[Tile R", p.Label, StringComparison.Ordinal));

        var splitPages = PdfStreamCoordinateExtractor.Extract(splitResult.PdfBytes);
        Assert.Equal(splitResult.PageCount, splitPages.Count);
        Assert.All(splitPages, p =>
        {
            Assert.InRange(Math.Abs(p.WidthMm - 297.0), 0.0, CoordinateToleranceMm);
            Assert.InRange(Math.Abs(p.HeightMm - 210.0), 0.0, CoordinateToleranceMm);
        });
    }

    [Fact]
    public void FuselageMasterPdfExporter_SplitPagesMultiRowTiling_DrawsRowAlignmentTicksAndPlacesLabelsInUpperMarginBand()
    {
        // Height = 320mm (> 176mm usable height -> 2+ rows) and half-width = 300mm (> 273mm usable width -> 2+ cols)
        var tallAndWideFuselage = new FuselagePart
        {
            Name = "MultiRowSplitFuselage",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, WidthMm: 600.0, TopHeightMm: 160.0, BottomHeightMm: 160.0),
                new FuselageStation(200.0, SectionPresetKind.Ellipse, WidthMm: 600.0, TopHeightMm: 160.0, BottomHeightMm: 160.0)
            ],
            FilletConfig = new FuselageFilletConfig(ExtensionTabWidthMm: 8.0, ExtensionTabLengthMm: 8.0)
        };

        const double pageMarginMm = 12.0;
        var result = FuselageMasterPdfExporter.BuildFromFuselageStations(
            tallAndWideFuselage,
            [100.0],
            new FuselageMasterPdfOptions(
                PageMarginMm: pageMarginMm,
                OversizeMode: FuselageOversizeMode.SplitPages));

        Assert.Equal(VectorPdfWriter.A4Landscape, result.PageSizeUsed);
        Assert.True(result.PageCount >= 4, $"Expected at least 2x2=4 tiled pages, got {result.PageCount}.");

        var extractedPages = PdfStreamCoordinateExtractor.Extract(result.PdfBytes);
        var streamTextsPerPage = ExtractTextPlacementsPerPage(result.PdfBytes);
        Assert.Equal(result.PageCount, extractedPages.Count);
        Assert.Equal(result.PageCount, streamTextsPerPage.Count);

        const double usableMaxY = 210.0 - pageMarginMm; // 198.0 mm
        const double labelHeaderHeightMm = 10.0;
        const double geomTopY = usableMaxY - labelHeaderHeightMm; // 188.0 mm

        // Verify Row 1 and Row 2 tiles exist and have row-boundary alignment ticks + labels in upper 10mm band
        var row1Found = false;
        var row2Found = false;

        for (var i = 0; i < result.PageCount; i++)
        {
            var placement = result.Placements[i];
            var page = extractedPages[i];
            var textPlacements = streamTextsPerPage[i];

            var isRow1 = placement.Label.Contains("[Tile R1C", StringComparison.Ordinal);
            var isRow2 = placement.Label.Contains("[Tile R2C", StringComparison.Ordinal);
            if (isRow1) row1Found = true;
            if (isRow2) row2Found = true;

            // Labels for the tile must sit in the upper 10mm margin band [geomTopY, usableMaxY]
            var tileHeaderTexts = textPlacements
                .Where(t => t.Text.Contains("[Tile R", StringComparison.Ordinal) || t.Text.StartsWith("X=", StringComparison.Ordinal))
                .ToList();
            Assert.Equal(2, tileHeaderTexts.Count);
            Assert.All(tileHeaderTexts, t =>
            {
                Assert.InRange(t.Y, geomTopY + 1.0, usableMaxY - 0.5);
                Assert.InRange(t.X, pageMarginMm - CoordinateToleranceMm, pageMarginMm + CoordinateToleranceMm);
            });

            // Horizontal alignment crosshairs (4mm long at x = placeMinX) exist at row boundaries
            var leftTicks = page.Segments
                .Where(s =>
                    Math.Abs(s.StartMm.Y - s.EndMm.Y) <= CoordinateToleranceMm
                    && Math.Abs(Math.Abs(s.EndMm.X - s.StartMm.X) - 4.0) <= CoordinateToleranceMm
                    && Math.Abs(0.5 * (s.StartMm.X + s.EndMm.X) - placement.MinXMm) <= CoordinateToleranceMm)
                .ToList();

            if (isRow1)
            {
                // Row 1 (row < rows - 1) has top-of-geometry alignment ticks at y = geomTopY and inner overlap tick below it
                Assert.Contains(leftTicks, t => Math.Abs(t.StartMm.Y - geomTopY) <= CoordinateToleranceMm);
                Assert.Contains(leftTicks, t => t.StartMm.Y < geomTopY - 1.0 && t.StartMm.Y > placement.MinYMm);
            }

            if (isRow2)
            {
                // Row 2 (row > 0) has bottom alignment ticks at y = placement.MinYMm and inner overlap tick above it
                Assert.Contains(leftTicks, t => Math.Abs(t.StartMm.Y - placement.MinYMm) <= CoordinateToleranceMm);
                Assert.Contains(leftTicks, t => t.StartMm.Y > placement.MinYMm + 1.0 && t.StartMm.Y < geomTopY);
            }
        }

        Assert.True(row1Found && row2Found, "Expected at least two rows of tiles.");
    }

    #endregion

    #region 4. AirfoilMasterPdfExporter

    [Fact]
    public void AirfoilMasterPdfExporter_Standard200mmNaca2412ZeroAngle_ProducesExactA3FrameLeTeAndScaleBar()
    {
        var naca2412 = Naca4Generator.Generate("2412");
        var spec = new AirfoilMasterSpec(naca2412, ChordMm: 200.0, EffectiveAngleDeg: 0.0);

        var result = AirfoilMasterPdfExporter.Build([spec]);

        Assert.False(result.OutputStoppedForConfirmation);
        Assert.Null(result.ConfirmationMessage);
        Assert.NotNull(result.PdfBytes);
        Assert.Empty(result.Warnings);
        Assert.Equal(VectorPdfWriter.A3Landscape, result.PageSizeUsed);
        Assert.Equal(1, result.PageCount);

        var placed = Assert.Single(result.Placements);
        Assert.InRange(Math.Abs(placed.FrameWidthMm - 240.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(placed.TotalHeightMm - 51.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((placed.LeXMm - placed.FrameLeftMm) - 20.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((placed.TeXMm - placed.FrameLeftMm) - 220.0), 0.0, CoordinateToleranceMm);

        var pages = PdfStreamCoordinateExtractor.Extract(result.PdfBytes!);
        var page = Assert.Single(pages);

        // A3 Landscape (420 x 297 mm)
        Assert.InRange(Math.Abs(page.WidthMm - 420.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(page.HeightMm - 297.0), 0.0, CoordinateToleranceMm);

        // HTML / Kawasaki Master 互換: 左右中央 ((420 - 240)/2 = 90mm)・上下中央 ((297 - 51)/2 = 123mm)
        Assert.InRange(Math.Abs(placed.FrameLeftMm - 90.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(placed.FrameBottomMm - 123.0), 0.0, CoordinateToleranceMm);

        // Frame + airfoil segments (y > 50mm)
        var frameAreaSegments = page.Segments.Where(s => s.StartMm.Y > 50.0 && s.EndMm.Y > 50.0).ToList();
        var minX = frameAreaSegments.Min(s => Math.Min(s.StartMm.X, s.EndMm.X));
        var maxX = frameAreaSegments.Max(s => Math.Max(s.StartMm.X, s.EndMm.X));
        var minY = frameAreaSegments.Min(s => Math.Min(s.StartMm.Y, s.EndMm.Y));
        var maxY = frameAreaSegments.Max(s => Math.Max(s.StartMm.Y, s.EndMm.Y));

        // Outer frame width = 200 + 40 = 240.0mm
        Assert.InRange(Math.Abs((maxX - minX) - 240.0), 0.0, CoordinateToleranceMm);
        // Total height = 50.0mm main frame + 1.0mm top band = 51.0mm
        Assert.InRange(Math.Abs((maxY - minY) - 51.0), 0.0, CoordinateToleranceMm);

        // Main frame bottom, main frame top (+50mm), top band top (+51mm)
        AssertSegmentPresent(frameAreaSegments, new Point2D(minX, minY), new Point2D(maxX, minY), CoordinateToleranceMm);
        AssertSegmentPresent(frameAreaSegments, new Point2D(minX, minY + 50.0), new Point2D(maxX, minY + 50.0), CoordinateToleranceMm);
        AssertSegmentPresent(frameAreaSegments, new Point2D(minX, minY + 51.0), new Point2D(maxX, minY + 51.0), CoordinateToleranceMm);

        // LE and TE vertical lines: span ONLY 50.0mm (from frameBottom to frameBottom + 50.0), NOT entering top 1mm band
        var expectedLeX = minX + 20.0;
        var expectedTeX = minX + 220.0;
        AssertVerticalLineOnly50mm(frameAreaSegments, expectedLeX, minY, minY + 50.0, "LE");
        AssertVerticalLineOnly50mm(frameAreaSegments, expectedTeX, minY, minY + 50.0, "TE");
    }

    [Fact]
    public void AirfoilMasterPdfExporter_EffectiveAngle4Deg_RotatesNoseUpAndCentersRotatedBboxIn50mmFrame()
    {
        var naca2412 = Naca4Generator.Generate("2412");
        const double chordMm = 200.0;
        const double angleDeg = 4.0;
        var spec = new AirfoilMasterSpec(naca2412, ChordMm: chordMm, EffectiveAngleDeg: angleDeg);

        var result = AirfoilMasterPdfExporter.Build([spec]);
        Assert.False(result.OutputStoppedForConfirmation);
        Assert.NotNull(result.PdfBytes);

        var placed = Assert.Single(result.Placements);
        var expectedTeOffsetX = chordMm * Math.Cos(angleDeg * Math.PI / 180.0);
        var expectedFrameWidth = expectedTeOffsetX + 40.0;
        Assert.InRange(Math.Abs(placed.FrameWidthMm - expectedFrameWidth), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((placed.TeXMm - placed.LeXMm) - expectedTeOffsetX), 0.0, CoordinateToleranceMm);

        var page = Assert.Single(PdfStreamCoordinateExtractor.Extract(result.PdfBytes!));

        // Verify extracted PDF frame width and LE/TE vertical line spacing match rotated chord projection
        var frameAreaSegments = page.Segments.Where(s => s.StartMm.Y > 50.0 && s.EndMm.Y > 50.0).ToList();
        var extractedFrameWidth = frameAreaSegments.Max(s => Math.Max(s.StartMm.X, s.EndMm.X))
            - frameAreaSegments.Min(s => Math.Min(s.StartMm.X, s.EndMm.X));
        Assert.InRange(Math.Abs(extractedFrameWidth - expectedFrameWidth), 0.0, CoordinateToleranceMm);
        AssertVerticalLineOnly50mm(frameAreaSegments, placed.LeXMm, placed.FrameBottomMm, placed.FrameBottomMm + 50.0, "LE-4deg");
        AssertVerticalLineOnly50mm(frameAreaSegments, placed.LeXMm + expectedTeOffsetX, placed.FrameBottomMm, placed.FrameBottomMm + 50.0, "TE-4deg");

        // Extract airfoil polyline segments by excluding the orthogonal frame / LE / TE segments
        var airfoilSegments = frameAreaSegments
            .Where(s => !IsOrthogonalFrameOrChordMarker(s, placed))
            .ToList();
        Assert.NotEmpty(airfoilSegments);

        var airfoilPoints = airfoilSegments.SelectMany(s => new[] { s.StartMm, s.EndMm }).ToList();
        var lePoint = airfoilPoints.OrderBy(p => p.X).First();
        var tePoint = airfoilPoints.OrderByDescending(p => p.X).First();

        // Nose-up rotation (+4 deg): TE is lower than LE by ~ chord * sin(4 deg)
        var expectedDropMm = chordMm * Math.Sin(angleDeg * Math.PI / 180.0);
        var actualDropMm = lePoint.Y - tePoint.Y;
        Assert.True(tePoint.Y < lePoint.Y, $"Expected TE ({tePoint.Y:F2}) lower than LE ({lePoint.Y:F2}) for nose-up angle.");
        Assert.InRange(Math.Abs(actualDropMm - expectedDropMm), 0.0, 0.25);

        // Vertically centered by rotated bounding box inside [FrameBottomMm, FrameBottomMm + 50.0]
        var airfoilMinY = airfoilPoints.Min(p => p.Y);
        var airfoilMaxY = airfoilPoints.Max(p => p.Y);
        var airfoilMidY = 0.5 * (airfoilMinY + airfoilMaxY);
        var frameMidY = placed.FrameBottomMm + 25.0;

        Assert.InRange(Math.Abs(airfoilMidY - frameMidY), 0.0, CoordinateToleranceMm);
    }

    [Fact]
    public void AirfoilMasterPdfExporter_PackMultipleOnPageTrueVsFalse_PacksWithoutOverlapOrSplitsPages()
    {
        var airfoilA = Naca4Generator.Generate("2412");
        var airfoilB = Naca4Generator.Generate("0008");

        // FrameWidth = 150 + 40 = 190mm each; 2 fit side by side (190 + 8 + 190 = 388 <= 410), 3rd wraps to row 2 on same A3 page
        IReadOnlyList<AirfoilMasterSpec> specs =
        [
            new AirfoilMasterSpec(airfoilA, ChordMm: 150.0, EffectiveAngleDeg: 0.0, Copies: 2, CustomLabel: "Root"),
            new AirfoilMasterSpec(airfoilB, ChordMm: 150.0, EffectiveAngleDeg: 0.0, Copies: 1, CustomLabel: "Tip")
        ];

        var packed = AirfoilMasterPdfExporter.Build(specs, new AirfoilMasterPdfOptions(PackMultipleOnPage: true));
        Assert.False(packed.OutputStoppedForConfirmation);
        Assert.Equal(1, packed.PageCount);
        Assert.Equal(3, packed.Placements.Count);

        for (var i = 0; i < packed.Placements.Count; i++)
        {
            for (var j = i + 1; j < packed.Placements.Count; j++)
            {
                var a = packed.Placements[i];
                var b = packed.Placements[j];

                var overlapsX = a.FrameLeftMm < b.FrameLeftMm + b.FrameWidthMm - CoordinateToleranceMm
                    && b.FrameLeftMm < a.FrameLeftMm + a.FrameWidthMm - CoordinateToleranceMm;
                var overlapsY = a.FrameBottomMm < b.FrameBottomMm + b.TotalHeightMm - CoordinateToleranceMm
                    && b.FrameBottomMm < a.FrameBottomMm + a.TotalHeightMm - CoordinateToleranceMm;

                Assert.False(
                    overlapsX && overlapsY,
                    $"Packed airfoil frames '{a.Label}' and '{b.Label}' overlap on page {a.PageIndex}.");
            }
        }

        var singlePerPage = AirfoilMasterPdfExporter.Build(specs, new AirfoilMasterPdfOptions(PackMultipleOnPage: false));
        Assert.False(singlePerPage.OutputStoppedForConfirmation);
        Assert.Equal(3, singlePerPage.PageCount);
        Assert.Equal(3, singlePerPage.Placements.Count);
        Assert.Equal([0, 1, 2], singlePerPage.Placements.Select(p => p.PageIndex).ToArray());
    }

    [Fact]
    public void AirfoilMasterPdfExporter_WidthOverflow390mm_StopsOutputForConfirmation()
    {
        var airfoil = Naca4Generator.Generate("2412");
        var spec = new AirfoilMasterSpec(airfoil, ChordMm: 390.0); // 390 + 40 = 430mm > 420mm

        var result = AirfoilMasterPdfExporter.Build([spec]);

        Assert.True(result.OutputStoppedForConfirmation);
        Assert.Null(result.PdfBytes);
        Assert.Equal(0, result.PageCount);
        Assert.False(string.IsNullOrWhiteSpace(result.ConfirmationMessage));
    }

    [Fact]
    public void AirfoilMasterPdfExporter_PrintableMarginWarning375mm_SucceedsWithWarning()
    {
        var airfoil = Naca4Generator.Generate("2412");
        var spec = new AirfoilMasterSpec(airfoil, ChordMm: 375.0); // 375 + 40 = 415mm (between 410mm and 420mm)

        var result = AirfoilMasterPdfExporter.Build([spec]);

        Assert.False(result.OutputStoppedForConfirmation);
        Assert.Null(result.ConfirmationMessage);
        Assert.NotNull(result.PdfBytes);
        Assert.Equal(1, result.PageCount);
        Assert.NotEmpty(result.Warnings);
    }

    [Fact]
    public void AirfoilMasterPdfExporter_HeightOverflow_StopsUnlessConfirmHeightOverrideIsTrue()
    {
        var airfoil = Naca4Generator.Generate("2412");
        // Chord 200mm with 18 deg rotation -> vertical span > 50mm while horizontal span fits in [ -20, 220 ]
        var spec = new AirfoilMasterSpec(airfoil, ChordMm: 200.0, EffectiveAngleDeg: 18.0);

        var stoppedResult = AirfoilMasterPdfExporter.Build([spec], new AirfoilMasterPdfOptions(ConfirmHeightOverride: false));
        Assert.True(stoppedResult.OutputStoppedForConfirmation);
        Assert.Null(stoppedResult.PdfBytes);
        Assert.False(string.IsNullOrWhiteSpace(stoppedResult.ConfirmationMessage));

        var overriddenResult = AirfoilMasterPdfExporter.Build([spec], new AirfoilMasterPdfOptions(ConfirmHeightOverride: true));
        Assert.False(overriddenResult.OutputStoppedForConfirmation);
        Assert.Null(overriddenResult.ConfirmationMessage);
        Assert.NotNull(overriddenResult.PdfBytes);
        Assert.Equal(1, overriddenResult.PageCount);
        Assert.NotEmpty(overriddenResult.Warnings);
    }

    [Fact]
    public void AirfoilMasterPdfExporter_ZeroAngleHighCamberAirfoil_AutoCentersWithin50mmFrameWithWarning()
    {
        // High-camber airfoil: at chord = 200mm -> upper +28mm (> +25mm half frame), lower -5mm (total span = 33mm <= 50mm)
        var highCamberPoints = new Point2D[]
        {
            new(1.0, 0.0),
            new(0.75, 0.09),
            new(0.40, 0.14),
            new(0.15, 0.10),
            new(0.0, 0.0),
            new(0.20, -0.025),
            new(0.60, -0.01),
            new(1.0, 0.0)
        };
        var highCamberAirfoil = new AirfoilData(
            Id: Guid.NewGuid(),
            Name: "HighCamberTest",
            OriginalFormat: AirfoilFormat.Selig,
            Points: highCamberPoints,
            TrailingEdgeGap: 0.0);

        var spec = new AirfoilMasterSpec(highCamberAirfoil, ChordMm: 200.0, EffectiveAngleDeg: 0.0);
        var result = AirfoilMasterPdfExporter.Build([spec]);

        Assert.False(result.OutputStoppedForConfirmation);
        Assert.NotNull(result.PdfBytes);
        Assert.Contains(result.Warnings, w => w.Contains("自動調整しました", StringComparison.Ordinal));

        var placed = Assert.Single(result.Placements);
        var page = Assert.Single(PdfStreamCoordinateExtractor.Extract(result.PdfBytes!));
        var frameAreaSegments = page.Segments.Where(s => s.StartMm.Y > 50.0 && s.EndMm.Y > 50.0).ToList();
        var airfoilSegments = frameAreaSegments
            .Where(s => !IsOrthogonalFrameOrChordMarker(s, placed))
            .ToList();
        Assert.NotEmpty(airfoilSegments);

        var airfoilPoints = airfoilSegments.SelectMany(s => new[] { s.StartMm, s.EndMm }).ToList();
        var airfoilMinY = airfoilPoints.Min(p => p.Y);
        var airfoilMaxY = airfoilPoints.Max(p => p.Y);

        // Must stay strictly inside [FrameBottomMm, FrameBottomMm + 50.0] and be centered at +25.0mm
        Assert.True(airfoilMaxY <= placed.FrameBottomMm + 50.0 + CoordinateToleranceMm,
            $"Airfoil max Y ({airfoilMaxY:F2}) exceeded 50mm frame top ({placed.FrameBottomMm + 50.0:F2}).");
        Assert.True(airfoilMinY >= placed.FrameBottomMm - CoordinateToleranceMm,
            $"Airfoil min Y ({airfoilMinY:F2}) fell below frame bottom ({placed.FrameBottomMm:F2}).");
        Assert.InRange(Math.Abs(0.5 * (airfoilMinY + airfoilMaxY) - (placed.FrameBottomMm + 25.0)), 0.0, CoordinateToleranceMm);
    }

    [Fact]
    public void AirfoilMasterPdfExporter_ShortChordWithLongCustomLabel_AccountsForLabelWidthInMultiItemPacking()
    {
        var airfoil = Naca4Generator.Generate("0008");
        var longLabel = new string('L', 60); // ~122mm estimated width > 90mm frame width (50 + 40)

        var spec = new AirfoilMasterSpec(
            airfoil,
            ChordMm: 50.0,
            EffectiveAngleDeg: 0.0,
            Copies: 4,
            CustomLabel: longLabel);

        const double itemGapMm = 8.0;
        var result = AirfoilMasterPdfExporter.Build(
            [spec],
            new AirfoilMasterPdfOptions(ItemGapMm: itemGapMm, PackMultipleOnPage: true));

        Assert.False(result.OutputStoppedForConfirmation);
        Assert.NotNull(result.PdfBytes);
        Assert.Equal(4, result.Placements.Count);

        // Without label width, 4 * 90 + 3 * 8 = 384 <= 410 would all fit on 1 row.
        // With ~122mm label width, 4 items cannot fit in one 410mm row and wrap to 2 rows;
        // items on the same row must be spaced by >= estimated label width + ItemGapMm.
        var rows = result.Placements.GroupBy(p => Math.Round(p.FrameBottomMm, 2)).ToList();
        Assert.True(rows.Count >= 2, $"Expected long labels to force row wrapping, got {rows.Count} row(s).");

        var expectedLabelWidthMm = longLabel.Length * (8.0 / VectorPdfWriter.MmToPt) * 0.72;
        foreach (var row in rows)
        {
            var ordered = row.OrderBy(p => p.FrameLeftMm).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                var horizontalStep = ordered[i].FrameLeftMm - ordered[i - 1].FrameLeftMm;
                Assert.True(
                    horizontalStep >= expectedLabelWidthMm + itemGapMm - CoordinateToleranceMm,
                    $"Expected horizontal step >= {expectedLabelWidthMm + itemGapMm:F2}mm to avoid label overlap, got {horizontalStep:F2}mm.");
            }
        }
    }

    [Fact]
    public void AirfoilMasterPdfExporter_ExtremeEffectiveAngle85Deg_ThrowsArgumentOutOfRangeException()
    {
        var airfoil = Naca4Generator.Generate("2412");
        var spec = new AirfoilMasterSpec(airfoil, ChordMm: 100.0, EffectiveAngleDeg: 85.0);

        Assert.Throws<ArgumentOutOfRangeException>(() => AirfoilMasterPdfExporter.Build([spec]));
    }

    #endregion

    #region Helpers

    private static double ComputeMaxVerticalThickness(IReadOnlyList<Point2D> seligCcwPoints)
    {
        var leIndex = 0;
        var minX = double.PositiveInfinity;
        for (var i = 0; i < seligCcwPoints.Count; i++)
        {
            if (seligCcwPoints[i].X < minX)
            {
                minX = seligCcwPoints[i].X;
                leIndex = i;
            }
        }

        // Upper surface runs from index 0 (TE) to leIndex (LE) -> reverse to ascending X
        var upper = new List<Point2D>(leIndex + 1);
        for (var i = leIndex; i >= 0; i--)
        {
            upper.Add(seligCcwPoints[i]);
        }

        // Lower surface runs from leIndex (LE) to last (TE) -> ascending X
        var lower = new List<Point2D>(seligCcwPoints.Count - leIndex);
        for (var i = leIndex; i < seligCcwPoints.Count; i++)
        {
            lower.Add(seligCcwPoints[i]);
        }

        var maxThickness = 0.0;
        const int samples = 1000;
        for (var s = 1; s < samples; s++)
        {
            var x = (double)s / samples;
            var yUp = InterpolateY(upper, x);
            var yLow = InterpolateY(lower, x);
            var thickness = yUp - yLow;
            if (thickness > maxThickness)
            {
                maxThickness = thickness;
            }
        }

        return maxThickness;
    }

    private static double InterpolateY(IReadOnlyList<Point2D> ascendingXPoints, double x)
    {
        for (var i = 1; i < ascendingXPoints.Count; i++)
        {
            var a = ascendingXPoints[i - 1];
            var b = ascendingXPoints[i];
            if (x >= a.X - 1e-12 && x <= b.X + 1e-12)
            {
                var dx = b.X - a.X;
                if (dx <= 1e-12)
                {
                    return 0.5 * (a.Y + b.Y);
                }
                var t = Math.Clamp((x - a.X) / dx, 0.0, 1.0);
                return a.Y + t * (b.Y - a.Y);
            }
        }

        return ascendingXPoints[^1].Y;
    }

    private static bool PointsMatch(Point2D a, Point2D b, double toleranceMm) =>
        Math.Abs(a.X - b.X) <= toleranceMm && Math.Abs(a.Y - b.Y) <= toleranceMm;

    private static void AssertSegmentPresent(
        IReadOnlyList<ExtractedPdfSegment> segments,
        Point2D expectedA,
        Point2D expectedB,
        double toleranceMm)
    {
        var found = segments.Any(seg =>
            (PointsMatch(seg.StartMm, expectedA, toleranceMm) && PointsMatch(seg.EndMm, expectedB, toleranceMm))
            || (PointsMatch(seg.StartMm, expectedB, toleranceMm) && PointsMatch(seg.EndMm, expectedA, toleranceMm)));

        Assert.True(
            found,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Expected segment ({expectedA.X:F3}, {expectedA.Y:F3}) <-> ({expectedB.X:F3}, {expectedB.Y:F3}) within {toleranceMm}mm."));
    }

    private static void AssertVerticalLineOnly50mm(
        IReadOnlyList<ExtractedPdfSegment> segments,
        double expectedX,
        double expectedBottomY,
        double expectedTopY,
        string label)
    {
        var matching = segments
            .Where(s =>
                Math.Abs(s.StartMm.X - expectedX) <= CoordinateToleranceMm
                && Math.Abs(s.EndMm.X - expectedX) <= CoordinateToleranceMm
                && Math.Abs(s.EndMm.Y - s.StartMm.Y) > 1.0)
            .ToList();

        var seg = Assert.Single(matching);
        var lowY = Math.Min(seg.StartMm.Y, seg.EndMm.Y);
        var highY = Math.Max(seg.StartMm.Y, seg.EndMm.Y);

        Assert.True(
            Math.Abs(lowY - expectedBottomY) <= CoordinateToleranceMm
            && Math.Abs(highY - expectedTopY) <= CoordinateToleranceMm,
            $"{label} vertical line expected [{expectedBottomY:F2}, {expectedTopY:F2}] (50mm), got [{lowY:F2}, {highY:F2}].");
    }

    private static bool IsOrthogonalFrameOrChordMarker(ExtractedPdfSegment seg, PlacedAirfoilFrame placed)
    {
        var frameRight = placed.FrameLeftMm + placed.FrameWidthMm;
        var frameTop = placed.FrameBottomMm + 50.0;
        var outerTop = placed.FrameBottomMm + placed.TotalHeightMm;

        var isVertical = Math.Abs(seg.StartMm.X - seg.EndMm.X) <= CoordinateToleranceMm;
        if (isVertical)
        {
            var x = seg.StartMm.X;
            return Math.Abs(x - placed.FrameLeftMm) <= CoordinateToleranceMm
                || Math.Abs(x - frameRight) <= CoordinateToleranceMm
                || Math.Abs(x - placed.LeXMm) <= CoordinateToleranceMm
                || Math.Abs(x - placed.TeXMm) <= CoordinateToleranceMm;
        }

        var isHorizontal = Math.Abs(seg.StartMm.Y - seg.EndMm.Y) <= CoordinateToleranceMm;
        if (isHorizontal)
        {
            var y = seg.StartMm.Y;
            return Math.Abs(y - placed.FrameBottomMm) <= CoordinateToleranceMm
                || Math.Abs(y - frameTop) <= CoordinateToleranceMm
                || Math.Abs(y - outerTop) <= CoordinateToleranceMm;
        }

        return false;
    }

    private static IReadOnlyList<IReadOnlyList<(double X, double Y, string Text)>> ExtractTextPlacementsPerPage(byte[] pdfBytes)
    {
        var latin1 = Encoding.Latin1.GetString(pdfBytes);
        var streamMatches = Regex.Matches(latin1, @"stream\r?\n(.*?)endstream", RegexOptions.Singleline);
        var textRegex = new Regex(
            @"BT\s+/F1\s+[0-9.]+\s+Tf\s+([0-9.-]+)\s+([0-9.-]+)\s+Td\s+\(([^)\\]*(?:\\.[^)\\]*)*)\)\s+Tj\s+ET",
            RegexOptions.Compiled);

        const double ptToMm = 25.4 / 72.0;
        var pages = new List<IReadOnlyList<(double X, double Y, string Text)>>(streamMatches.Count);

        foreach (Match streamMatch in streamMatches)
        {
            var content = streamMatch.Groups[1].Value;
            var entries = new List<(double X, double Y, string Text)>();
            foreach (Match m in textRegex.Matches(content))
            {
                var xMm = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * ptToMm;
                var yMm = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) * ptToMm;
                var rawText = m.Groups[3].Value
                    .Replace("\\(", "(", StringComparison.Ordinal)
                    .Replace("\\)", ")", StringComparison.Ordinal)
                    .Replace("\\\\", "\\", StringComparison.Ordinal);
                entries.Add((xMm, yMm, rawText));
            }
            pages.Add(entries);
        }

        return pages;
    }

    [Fact]
    public void AirfoilMasterPdfExporter_BuildSpecsFromWing_FormatsProjectRoleChordAndStacksVerticallyWith12mmGap()
    {
        var airfoil = Naca4Generator.Generate("2412");
        var wing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Sections =
            [
                new WingSection(0.0, 220.0, 0.0, IncidenceDeg: 2.0, WashoutDeg: 0.0, AirfoilId: airfoil.Id),
                new WingSection(380.0, 140.0, 20.0, IncidenceDeg: 2.0, WashoutDeg: 1.5, AirfoilId: airfoil.Id)
            ]
        };
        var project = PlaneProject.CreateNew("QuasarTest") with
        {
            Airfoils = [airfoil],
            Parts = [wing]
        };

        var specs = AirfoilMasterPdfExporter.BuildSpecsFromWing(project, wing, copiesPerSection: 1);
        Assert.Equal(2, specs.Count);

        var result = AirfoilMasterPdfExporter.Build(specs);
        Assert.False(result.OutputStoppedForConfirmation);
        Assert.NotNull(result.PdfBytes);
        Assert.Equal(1, result.PageCount);
        Assert.Equal(2, result.Placements.Count);

        // 縦 12.0 mm 間隔で上下中央揃え (総高 = 51 + 12 + 51 = 114 mm)
        var topFrame = result.Placements[0];
        var bottomFrame = result.Placements[1];
        Assert.InRange(Math.Abs((topFrame.FrameBottomMm - (bottomFrame.FrameBottomMm + bottomFrame.TotalHeightMm)) - 12.0), 0.0, CoordinateToleranceMm);
        Assert.Contains("QuasarTest", topFrame.Label, StringComparison.Ordinal);
        Assert.Contains("[Root]", topFrame.Label, StringComparison.Ordinal);
        Assert.Contains("C=220mm", topFrame.Label, StringComparison.Ordinal);
        Assert.Contains("QuasarTest", bottomFrame.Label, StringComparison.Ordinal);
        Assert.Contains("[Tip]", bottomFrame.Label, StringComparison.Ordinal);
        Assert.Contains("C=140mm", bottomFrame.Label, StringComparison.Ordinal);

        var page = Assert.Single(PdfStreamCoordinateExtractor.Extract(result.PdfBytes!));
        Assert.Contains(page.Texts, t => t.Contains("QuasarTest [Root] C=220mm", StringComparison.Ordinal));
        Assert.Contains(page.Texts, t => t.Contains("QuasarTest [Tip] C=140mm", StringComparison.Ordinal));
    }

    [Fact]
    public void ThreeViewPdfExporter_BuildsAlignedThreeViewPdfWithValidStructure()
    {
        var fuselage = new FuselagePart
        {
            Name = "Fuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 36.0, 20.0, 16.0),
                new FuselageStation(200.0, SectionPresetKind.RoundedRectangle, 64.0, 36.0, 28.0, CornerRadiusMm: 6.0),
                new FuselageStation(480.0, SectionPresetKind.Ellipse, 20.0, 16.0, 12.0)
            ],
            HollowZones = [new HollowZone(60.0, 320.0, WallThicknessMm: 8.0)]
        };
        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 24.0),
            Sections =
            [
                new WingSection(0.0, 160.0, 100.0, DihedralDeg: 4.0, IncidenceDeg: 2.0),
                new WingSection(380.0, 110.0, 120.0, DihedralDeg: 4.0, IncidenceDeg: 2.0, WashoutDeg: 1.0)
            ]
        };
        var project = PlaneProject.CreateNew("ThreeViewSample") with
        {
            Parts = [fuselage, mainWing]
        };

        var result = ThreeViewPdfExporter.Build(project);
        Assert.NotNull(result.PdfBytes);
        Assert.Equal(VectorPdfWriter.A3Landscape, result.PageSizeUsed);
        Assert.True(result.ScaleDenominatorUsed >= 1.0);
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(result.PdfBytes, out var xrefError), xrefError);

        var page = Assert.Single(PdfStreamCoordinateExtractor.Extract(result.PdfBytes));
        Assert.InRange(Math.Abs(page.WidthMm - 420.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(page.HeightMm - 297.0), 0.0, CoordinateToleranceMm);
        Assert.NotEmpty(page.Segments);
        Assert.Contains(page.Texts, t => t.Contains("FRONT VIEW (YZ)", StringComparison.Ordinal));
        Assert.Contains(page.Texts, t => t.Contains("TOP VIEW (XY, NOSE UP)", StringComparison.Ordinal));
        Assert.Contains(page.Texts, t => t.Contains("SIDE VIEW (XZ)", StringComparison.Ordinal));
        Assert.Contains(page.Texts, t => t.Contains("ThreeViewSample", StringComparison.Ordinal));

        // 空プロジェクトはエラー
        var emptyProject = PlaneProject.CreateNew("Empty");
        Assert.Throws<InvalidOperationException>(() => ThreeViewPdfExporter.Build(emptyProject));
    }

    [Fact]
    public void ThreeViewPdf_DrawsAerodynamicCenterWhenEnabled_AndOmitsWhenDisabled()
    {
        var fuselage = new FuselagePart
        {
            Name = "AcTestFuse",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 36.0, 20.0, 16.0),
                new FuselageStation(420.0, SectionPresetKind.Ellipse, 24.0, 16.0, 12.0)
            ]
        };
        var mainWing = new WingPart
        {
            Name = "AcTestWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 20.0),
            Sections =
            [
                new WingSection(0.0, 160.0, 100.0),
                new WingSection(360.0, 120.0, 110.0)
            ]
        };
        var project = PlaneProject.CreateNew("AcPdfTest") with
        {
            Parts = [fuselage, mainWing]
        };

        var withAc = ThreeViewPdfExporter.Build(project, new ThreeViewPdfOptions(ShowAerodynamicCenter: true));
        var withAcPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(withAc.PdfBytes));
        Assert.Contains(withAcPage.Texts, t => t.Contains("AC X=", StringComparison.Ordinal));
        Assert.Contains(withAcPage.Texts, t => t.Contains("(25%MAC)", StringComparison.Ordinal));

        // タイトル欄と図中注記の AC 数値が一致すること (書式 :0.1 による桁化けの再発防止)
        var joinedTexts = string.Join("\n", withAcPage.Texts);
        var acOverlayMatch = Regex.Match(joinedTexts, @"AC X=([0-9.]+)mm");
        var acTitleMatch = Regex.Match(joinedTexts, @"AC=([0-9.]+)mm");
        Assert.True(acOverlayMatch.Success, "上面図/側面図の AC X= 注記が見つかりません。");
        Assert.True(acTitleMatch.Success, "タイトル欄の AC= 表記が見つかりません。");
        Assert.Equal(acOverlayMatch.Groups[1].Value, acTitleMatch.Groups[1].Value);

        // 胴体ありのため断面 A-A の切断位置記号 "A" が描画される
        Assert.Contains(withAcPage.Texts, t => t == "A");

        var withoutAc = ThreeViewPdfExporter.Build(project, new ThreeViewPdfOptions(ShowAerodynamicCenter: false));
        var withoutAcPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(withoutAc.PdfBytes));
        Assert.DoesNotContain(withoutAcPage.Texts, t => t.Contains("AC X=", StringComparison.Ordinal));
        Assert.DoesNotContain(withoutAcPage.Texts, t => t.Contains("(25%MAC)", StringComparison.Ordinal));
    }

    [Fact]
    public void ThreeViewPdf_DrawsPartDimensionsWhenEnabled_AndOmitsWhenDisabled()
    {
        var fuselage = new FuselagePart
        {
            Name = "DimFuse",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 36.0, 20.0, 16.0),
                new FuselageStation(240.0, SectionPresetKind.Ellipse, 64.0, 32.0, 32.0),
                new FuselageStation(480.0, SectionPresetKind.Ellipse, 24.0, 16.0, 12.0)
            ]
        };
        var mainWing = new WingPart
        {
            Name = "DimMainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 24.0),
            Sections =
            [
                new WingSection(0.0, 160.0, 0.0),
                new WingSection(380.0, 110.0, 120.0)
            ]
        };
        var htail = new WingPart
        {
            Name = "DimHTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(400.0, 0.0, 10.0),
            Sections =
            [
                new WingSection(0.0, 70.0, 0.0),
                new WingSection(120.0, 70.0, 0.0)
            ]
        };
        var vtail = new WingPart
        {
            Name = "DimVTail",
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = true,
            Origin = new Point3D(400.0, 0.0, 10.0),
            Sections =
            [
                new WingSection(0.0, 80.0, 0.0),
                new WingSection(90.0, 50.0, 20.0)
            ]
        };
        var project = PlaneProject.CreateNew("DimTest") with
        {
            Parts = [fuselage, mainWing, htail, vtail]
        };

        var withDims = ThreeViewPdfExporter.Build(project, new ThreeViewPdfOptions(ShowDimensions: true));
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(withDims.PdfBytes, out var xrefError), xrefError);
        Assert.DoesNotContain(withDims.Warnings, w => w.Contains("ASCII", StringComparison.Ordinal));

        var withDimsPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(withDims.PdfBytes));
        Assert.Contains(withDimsPage.Texts, t => t.Contains("Unit: mm", StringComparison.Ordinal));

        // 主要寸法（全長・全幅・各コード・高さ・全高）が単独の寸法ラベルとして描画される
        foreach (var expected in new[] { "480", "760", "160", "110", "240", "70", "90", "80", "50", "64" })
        {
            Assert.Contains(withDimsPage.Texts, t => t == expected);
        }

        var withoutDims = ThreeViewPdfExporter.Build(project, new ThreeViewPdfOptions(ShowDimensions: false));
        var withoutDimsPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(withoutDims.PdfBytes));
        Assert.DoesNotContain(withoutDimsPage.Texts, t => t.Contains("Unit: mm", StringComparison.Ordinal));
        foreach (var absent in new[] { "760", "160", "240" })
        {
            Assert.DoesNotContain(withoutDimsPage.Texts, t => t == absent);
        }

        Assert.True(
            withDimsPage.Segments.Count > withoutDimsPage.Segments.Count,
            $"Expected extra dimension segments; with={withDimsPage.Segments.Count}, without={withoutDimsPage.Segments.Count}.");
    }

    [Fact]
    public void ThreeViewPdf_SampleProjectsWithDimensions_ProduceValidPdfWithinPageBounds()
    {
        var samplesDirectory = FindSamplesDirectory();
        var fileNames = new[]
        {
            "single_pusher.pdes.json",
            "twin_boom_underwing_motors.pdes.json",
            "twin_vtail_htail.pdes.json"
        };

        foreach (var fileName in fileNames)
        {
            var path = Path.Combine(samplesDirectory, fileName);
            var project = ProjectSerializer.Deserialize(File.ReadAllText(path), path).Project;

            var result = ThreeViewPdfExporter.Build(project);
            Assert.True(
                PdfStreamCoordinateExtractor.VerifyXrefTable(result.PdfBytes, out var xrefError),
                $"{fileName}: {xrefError}");

            var page = Assert.Single(PdfStreamCoordinateExtractor.Extract(result.PdfBytes));
            Assert.All(page.Segments, segment =>
            {
                AssertWithinPage(segment.StartMm, page, fileName);
                AssertWithinPage(segment.EndMm, page, fileName);
            });
        }
    }

    private static string FindSamplesDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "samples");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("samples ディレクトリが見つかりません。");
    }

    private static void AssertWithinPage(Point2D point, ExtractedPdfPage page, string label)
    {
        Assert.InRange(point.X, -0.01, page.WidthMm + 0.01);
        Assert.InRange(point.Y, -0.01, page.HeightMm + 0.01);
    }

    #endregion
}
