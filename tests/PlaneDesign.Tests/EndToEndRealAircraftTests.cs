using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Storage;
using PlaneDesign.Core.Weight;
using PlaneDesign.Mcp.Protocol;
using PlaneDesign.Mcp.Tools;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class EndToEndRealAircraftTests : IDisposable
{
    private const double CoordinateToleranceMm = 0.05;
    private const double A4LandscapeWidthMm = 297.0;
    private const double A4LandscapeHeightMm = 210.0;

    private readonly string _tempDir;

    public EndToEndRealAircraftTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PlaneDesignPhase7E2ETests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempDir))
        {
            return;
        }

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < maxAttempts)
                {
                    Thread.Sleep(25);
                    continue;
                }

                Debug.WriteLine(
                    $"[EndToEndRealAircraftTests] Failed to clean up temporary directory '{_tempDir}': {ex}");
            }
        }
    }

    [Fact]
    public void FuselageMasterPdf_MatchesA4DimensionsAndStructure_InHalfFullAndPackedModes()
    {
        const double sectionWidthMm = 60.0;
        const double halfWidthMm = sectionWidthMm * 0.5; // 30.0 mm
        const double topHeightMm = 40.0;
        const double bottomHeightMm = 40.0;
        const double outerHeightMm = topHeightMm + bottomHeightMm; // 80.0 mm
        const double wallThicknessMm = 8.0;
        const double tabWidthMm = 8.0;
        const double tabLengthMm = 8.0;
        const double expectedInnerHeightMm = outerHeightMm - 2.0 * wallThicknessMm; // 64.0 mm
        const double expectedInnerHalfWidthMm = halfWidthMm - wallThicknessMm; // 22.0 mm
        const double expectedInnerFullWidthMm = sectionWidthMm - 2.0 * wallThicknessMm; // 44.0 mm

        var fuselage = new FuselagePart
        {
            Name = "SampleFuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Origin = Point3D.Zero,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, WidthMm: 24.0, TopHeightMm: 16.0, BottomHeightMm: 16.0),
                new FuselageStation(60.0, SectionPresetKind.Ellipse, WidthMm: sectionWidthMm, TopHeightMm: topHeightMm, BottomHeightMm: bottomHeightMm),
                new FuselageStation(300.0, SectionPresetKind.Ellipse, WidthMm: sectionWidthMm, TopHeightMm: topHeightMm, BottomHeightMm: bottomHeightMm),
                new FuselageStation(520.0, SectionPresetKind.Ellipse, WidthMm: 20.0, TopHeightMm: 14.0, BottomHeightMm: 14.0)
            ],
            HollowZones =
            [
                new HollowZone(
                    XStartMm: 60.0,
                    XEndMm: 300.0,
                    WallThicknessMm: wallThicknessMm,
                    MinInnerRadiusMm: 2.0,
                    MinRemainingThicknessMm: 1.0,
                    HasFrontBulkhead: true,
                    HasRearBulkhead: true)
            ],
            FilletConfig = new FuselageFilletConfig(
                ExtensionTabWidthMm: tabWidthMm,
                ExtensionTabLengthMm: tabLengthMm,
                OuterTabCornerRadiusMm: 0.0)
        };

        // 1. 左半面・単一中空断面 (X=180.0mm) を A4 横 1:1 で生成し実寸構造を検証
        var leftHalfResult = FuselageMasterPdfExporter.BuildFromFuselageStations(
            fuselage,
            [180.0],
            new FuselageMasterPdfOptions(HalfSection: true, LeftHalf: true));

        Assert.Equal(VectorPdfWriter.A4Landscape, leftHalfResult.PageSizeUsed);
        Assert.Equal(1, leftHalfResult.PageCount);
        Assert.Single(leftHalfResult.Placements);
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(leftHalfResult.PdfBytes, out var xrefError), xrefError);

        var leftPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(leftHalfResult.PdfBytes));
        Assert.InRange(Math.Abs(leftPage.WidthMm - A4LandscapeWidthMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(leftPage.HeightMm - A4LandscapeHeightMm), 0.0, CoordinateToleranceMm);

        VerifyHalfSectionGeometry(
            leftPage.Segments,
            isLeftHalf: true,
            halfWidthMm,
            outerHeightMm,
            wallThicknessMm,
            tabWidthMm,
            expectedInnerHalfWidthMm,
            expectedInnerHeightMm);

        // 2. 右半面モード (中心線・内壁・非切断タブを含む構造検証)
        var rightHalfResult = FuselageMasterPdfExporter.BuildFromFuselageStations(
            fuselage,
            [180.0],
            new FuselageMasterPdfOptions(HalfSection: true, LeftHalf: false));
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(rightHalfResult.PdfBytes, out var rightXrefErr), rightXrefErr);

        var rightPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(rightHalfResult.PdfBytes));
        Assert.InRange(Math.Abs(rightPage.WidthMm - A4LandscapeWidthMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(rightPage.HeightMm - A4LandscapeHeightMm), 0.0, CoordinateToleranceMm);

        VerifyHalfSectionGeometry(
            rightPage.Segments,
            isLeftHalf: false,
            halfWidthMm,
            outerHeightMm,
            wallThicknessMm,
            tabWidthMm,
            expectedInnerHalfWidthMm,
            expectedInnerHeightMm);

        // 3. 全面モード (HalfSection: false; 外周・内壁・中心線を含む構造検証)
        var fullResult = FuselageMasterPdfExporter.BuildFromFuselageStations(
            fuselage,
            [180.0],
            new FuselageMasterPdfOptions(HalfSection: false));
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(fullResult.PdfBytes, out var fullXrefErr), fullXrefErr);

        var fullPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(fullResult.PdfBytes));
        var fullSegs = fullPage.Segments.Where(s => s.StartMm.Y > 50.0 && s.EndMm.Y > 50.0).ToList();
        Assert.NotEmpty(fullSegs);

        var fullMinX = fullSegs.Min(s => Math.Min(s.StartMm.X, s.EndMm.X));
        var fullMaxX = fullSegs.Max(s => Math.Max(s.StartMm.X, s.EndMm.X));
        var fullMinY = fullSegs.Min(s => Math.Min(s.StartMm.Y, s.EndMm.Y));
        var fullMaxY = fullSegs.Max(s => Math.Max(s.StartMm.Y, s.EndMm.Y));
        Assert.InRange(Math.Abs((fullMaxX - fullMinX) - sectionWidthMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((fullMaxY - fullMinY) - outerHeightMm), 0.0, CoordinateToleranceMm);

        var fullCenterlineX = fullMinX + halfWidthMm;
        var fullCenterline = Assert.Single(fullSegs, s =>
            Math.Abs(s.StartMm.X - fullCenterlineX) <= CoordinateToleranceMm
            && Math.Abs(s.EndMm.X - fullCenterlineX) <= CoordinateToleranceMm
            && Math.Abs(s.EndMm.Y - s.StartMm.Y) > 10.0);
        Assert.InRange(Math.Abs(Math.Abs(fullCenterline.EndMm.Y - fullCenterline.StartMm.Y) - outerHeightMm), 0.0, CoordinateToleranceMm);

        var fullInnerSegs = fullSegs
            .Where(s =>
                s != fullCenterline
                && Math.Min(s.StartMm.X, s.EndMm.X) >= fullMinX + wallThicknessMm - CoordinateToleranceMm
                && Math.Max(s.StartMm.X, s.EndMm.X) <= fullMaxX - wallThicknessMm + CoordinateToleranceMm
                && Math.Min(s.StartMm.Y, s.EndMm.Y) >= fullMinY + wallThicknessMm - CoordinateToleranceMm
                && Math.Max(s.StartMm.Y, s.EndMm.Y) <= fullMaxY - wallThicknessMm + CoordinateToleranceMm)
            .ToList();
        Assert.NotEmpty(fullInnerSegs);

        var fullInnerMinX = fullInnerSegs.Min(s => Math.Min(s.StartMm.X, s.EndMm.X));
        var fullInnerMaxX = fullInnerSegs.Max(s => Math.Max(s.StartMm.X, s.EndMm.X));
        var fullInnerMinY = fullInnerSegs.Min(s => Math.Min(s.StartMm.Y, s.EndMm.Y));
        var fullInnerMaxY = fullInnerSegs.Max(s => Math.Max(s.StartMm.Y, s.EndMm.Y));

        Assert.InRange(Math.Abs((fullInnerMaxX - fullInnerMinX) - expectedInnerFullWidthMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((fullInnerMaxY - fullInnerMinY) - expectedInnerHeightMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((fullInnerMinX - fullMinX) - wallThicknessMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((fullMaxX - fullInnerMaxX) - wallThicknessMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((fullInnerMinY - fullMinY) - wallThicknessMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((fullMaxY - fullInnerMaxY) - wallThicknessMm), 0.0, CoordinateToleranceMm);

        // 4. 中実・中空混在の複数ステーション配置モード (実描画座標抽出による A4 境界・非重複・10mm 間隔検証)
        const double pageMarginMm = 12.0;
        const double itemSpacingMm = 10.0;
        double[] multiStations = [30.0, 100.0, 180.0, 260.0, 360.0, 460.0];
        var packedResult = FuselageMasterPdfExporter.BuildFromFuselageStations(
            fuselage,
            multiStations,
            new FuselageMasterPdfOptions(
                HalfSection: true,
                LeftHalf: true,
                PageMarginMm: pageMarginMm,
                ItemSpacingMm: itemSpacingMm));

        Assert.Equal(VectorPdfWriter.A4Landscape, packedResult.PageSizeUsed);
        Assert.Equal(multiStations.Length, packedResult.Placements.Count);
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(packedResult.PdfBytes, out var packedXrefErr), packedXrefErr);

        var packedPages = PdfStreamCoordinateExtractor.Extract(packedResult.PdfBytes);
        Assert.Equal(packedResult.PageCount, packedPages.Count);

        foreach (var extractedPage in packedPages)
        {
            Assert.InRange(Math.Abs(extractedPage.WidthMm - A4LandscapeWidthMm), 0.0, CoordinateToleranceMm);
            Assert.InRange(Math.Abs(extractedPage.HeightMm - A4LandscapeHeightMm), 0.0, CoordinateToleranceMm);
        }

        const double usableMinX = pageMarginMm;
        const double usableMaxX = A4LandscapeWidthMm - pageMarginMm;
        const double usableMinY = pageMarginMm + 10.0;
        const double usableMaxY = A4LandscapeHeightMm - pageMarginMm;

        foreach (var pageGroup in packedResult.Placements.GroupBy(p => p.PageIndex))
        {
            var extractedPage = packedPages[pageGroup.Key];
            var itemSegmentsOnPage = extractedPage.Segments
                .Where(s => s.StartMm.Y > 20.0 && s.EndMm.Y > 20.0)
                .ToList();
            Assert.NotEmpty(itemSegmentsOnPage);

            // ページ上の全描画図形が A4 有効境界内に収まること
            foreach (var seg in itemSegmentsOnPage)
            {
                Assert.InRange(seg.StartMm.X, usableMinX - CoordinateToleranceMm, usableMaxX + CoordinateToleranceMm);
                Assert.InRange(seg.EndMm.X, usableMinX - CoordinateToleranceMm, usableMaxX + CoordinateToleranceMm);
                Assert.InRange(seg.StartMm.Y, usableMinY - CoordinateToleranceMm, usableMaxY + CoordinateToleranceMm);
                Assert.InRange(seg.EndMm.Y, usableMinY - CoordinateToleranceMm, usableMaxY + CoordinateToleranceMm);
            }

            var drawnBoundsList = new List<(string Label, double MinX, double MinY, double MaxX, double MaxY)>();
            var placements = pageGroup.ToList();
            foreach (var p in placements)
            {
                Assert.InRange(p.MinXMm, usableMinX - CoordinateToleranceMm, usableMaxX + CoordinateToleranceMm);
                Assert.InRange(p.MaxXMm, usableMinX - CoordinateToleranceMm, usableMaxX + CoordinateToleranceMm);
                Assert.InRange(p.MinYMm, usableMinY - CoordinateToleranceMm, usableMaxY + CoordinateToleranceMm);
                Assert.InRange(p.MaxYMm, usableMinY - CoordinateToleranceMm, usableMaxY + CoordinateToleranceMm);

                var segsInPlacement = itemSegmentsOnPage
                    .Where(s =>
                        Math.Min(s.StartMm.X, s.EndMm.X) >= p.MinXMm - CoordinateToleranceMm
                        && Math.Max(s.StartMm.X, s.EndMm.X) <= p.MaxXMm + CoordinateToleranceMm
                        && Math.Min(s.StartMm.Y, s.EndMm.Y) >= p.MinYMm - CoordinateToleranceMm
                        && Math.Max(s.StartMm.Y, s.EndMm.Y) <= p.MaxYMm + CoordinateToleranceMm)
                    .ToList();
                Assert.NotEmpty(segsInPlacement);

                drawnBoundsList.Add((
                    p.Label,
                    segsInPlacement.Min(s => Math.Min(s.StartMm.X, s.EndMm.X)),
                    segsInPlacement.Min(s => Math.Min(s.StartMm.Y, s.EndMm.Y)),
                    segsInPlacement.Max(s => Math.Max(s.StartMm.X, s.EndMm.X)),
                    segsInPlacement.Max(s => Math.Max(s.StartMm.Y, s.EndMm.Y))));
            }

            for (var i = 0; i < placements.Count; i++)
            {
                for (var j = i + 1; j < placements.Count; j++)
                {
                    var a = placements[i];
                    var b = placements[j];
                    var placementSeparated =
                        b.MinXMm >= a.MaxXMm + itemSpacingMm - CoordinateToleranceMm
                        || a.MinXMm >= b.MaxXMm + itemSpacingMm - CoordinateToleranceMm
                        || b.MinYMm >= a.MaxYMm + itemSpacingMm - CoordinateToleranceMm
                        || a.MinYMm >= b.MaxYMm + itemSpacingMm - CoordinateToleranceMm;
                    Assert.True(
                        placementSeparated,
                        $"Packed placements '{a.Label}' and '{b.Label}' overlap or violate {itemSpacingMm}mm spacing.");

                    var da = drawnBoundsList[i];
                    var db = drawnBoundsList[j];
                    var drawnSeparated =
                        db.MinX >= da.MaxX + itemSpacingMm - CoordinateToleranceMm
                        || da.MinX >= db.MaxX + itemSpacingMm - CoordinateToleranceMm
                        || db.MinY >= da.MaxY + itemSpacingMm - CoordinateToleranceMm
                        || da.MinY >= db.MaxY + itemSpacingMm - CoordinateToleranceMm;
                    Assert.True(
                        drawnSeparated,
                        $"Extracted PDF geometry for '{da.Label}' and '{db.Label}' overlap or violate {itemSpacingMm}mm spacing.");
                }
            }
        }
    }

    [Fact]
    public void SampleIndoorGlider_FullDesignAnalysisPdfAndAeroExportWorkflow_Succeeds()
    {
        // 1. コード内生成の汎用翼型 (NACA 4412 / NACA 0006)
        var mainAirfoil = Naca4Generator.Generate("4412", pointsPerSurface: 60, closedTrailingEdge: true) with
        {
            Name = "NACA4412"
        };
        var tailAirfoil = Naca4Generator.Generate("0006", pointsPerSurface: 60, closedTrailingEdge: true) with
        {
            Name = "NACA0006"
        };

        // 2. 汎用室内グライダー形状の構築 (mm)
        var mainWing = new WingPart
        {
            Name = "Main Wing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(80.0, 0.0, 70.0),
            Sections =
            [
                new WingSection(0.0, 270.0, 0.0, DihedralDeg: 0.0, IncidenceDeg: 3.0, WashoutDeg: 0.0, AirfoilId: mainAirfoil.Id, ChordPanels: 13, SpanPanels: 2),
                new WingSection(30.0, 270.0, 0.0, DihedralDeg: 3.0, IncidenceDeg: 3.0, WashoutDeg: 0.0, AirfoilId: mainAirfoil.Id, ChordPanels: 13, SpanPanels: 40),
                new WingSection(590.0, 220.0, 0.0, DihedralDeg: 0.0, IncidenceDeg: 3.0, WashoutDeg: 0.0, AirfoilId: mainAirfoil.Id, ChordPanels: 13, SpanPanels: 1)
            ]
        };

        var elevator = new WingPart
        {
            Name = "Elevator",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(590.0, 0.0, 45.0),
            Sections =
            [
                new WingSection(0.0, 130.0, 0.0, DihedralDeg: 0.0, IncidenceDeg: 0.0, WashoutDeg: 0.0, AirfoilId: tailAirfoil.Id, ChordPanels: 9, SpanPanels: 20),
                new WingSection(185.0, 130.0, 0.0, DihedralDeg: 0.0, IncidenceDeg: 0.0, WashoutDeg: 0.0, AirfoilId: tailAirfoil.Id, ChordPanels: 9, SpanPanels: 1)
            ]
        };

        var fin = new WingPart
        {
            Name = "Fin",
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = false,
            Origin = new Point3D(620.0, 0.0, 45.0),
            Sections =
            [
                new WingSection(0.0, 160.0, 0.0, DihedralDeg: 0.0, IncidenceDeg: 0.0, WashoutDeg: 0.0, AirfoilId: tailAirfoil.Id, ChordPanels: 9, SpanPanels: 15),
                new WingSection(160.0, 140.0, 20.0, DihedralDeg: 0.0, IncidenceDeg: 0.0, WashoutDeg: 0.0, AirfoilId: tailAirfoil.Id, ChordPanels: 9, SpanPanels: 1)
            ]
        };

        var sampleProject = PlaneProject.CreateNew("sample_glider") with
        {
            Notes = "Sample indoor glider E2E verification project",
            Airfoils = [mainAirfoil, tailAirfoil],
            Parts = [mainWing, elevator, fin],
            AeroSettings = new AeroEnvironmentSettings(
                TemperatureC: 20.0,
                PressureHpa: 1013.25,
                DensityOverrideKgM3: 1.205,
                KinematicViscosityOverrideM2S: 1.512e-5,
                AssumedSpeedOverrideMs: 3.1),
            WeightSettings = new WeightSettings(
                FoamDensityGPerCm3: 0.0104,
                CustomItems: []),
            PolarReynolds = [45_400.0, 56_000.0]
        };

        // a. ProjectRepository で保存 → 更新保存 → 再読込し、スキーマ・全パーツ・履歴を検証
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var projectPath = Path.Combine(_tempDir, "sample_glider.pdes.json");

        var created = repo.Create(projectPath, sampleProject, "E2E:Create");
        Assert.Equal(PlaneProject.CurrentSchemaVersion, created.SavedProject.SchemaVersion);
        Assert.Equal(1L, created.SavedProject.Revision);

        var updated = repo.Save(
            projectPath,
            created.SavedProject with { Notes = "Sample indoor glider E2E verified" },
            expectedRevision: 1L,
            operationSource: "E2E:UpdateNotes");
        Assert.Equal(2L, updated.SavedProject.Revision);

        var loaded = repo.Load(projectPath);
        Assert.Equal(PlaneProject.CurrentSchemaVersion, loaded.Project.SchemaVersion);
        Assert.Equal(2L, loaded.Project.Revision);
        Assert.Equal(3, loaded.Project.Parts.Count);
        Assert.Equal(2, loaded.Project.Airfoils.Count);

        var history = repo.ListHistory(projectPath);
        Assert.Equal(2, history.Count);
        Assert.Equal([2L, 1L], history.Select(h => h.Revision).ToArray());

        // b. AerodynamicsCalculator で空力計算を検証
        const double targetMassKg = 0.15;
        const double targetCruiseSpeedMs = 3.1;
        const double expectedAreaM2 = 2.0 * (0.03 * 0.27 + 0.56 * 0.5 * (0.27 + 0.22)); // 0.2906 m^2
        var cruiseCl = 2.0 * targetMassKg * AerodynamicsCalculator.GravityMs2
            / (1.205 * expectedAreaM2 * targetCruiseSpeedMs * targetCruiseSpeedMs);
        Assert.InRange(cruiseCl, 0.7, 1.1);

        var aeroSummary = AerodynamicsCalculator.CalculateFromProject(
            loaded.Project,
            new ProjectAeroOptions(
                AircraftMassKg: targetMassKg,
                DefaultCl: cruiseCl));

        Assert.InRange(aeroSummary.Exact.TotalWingAreaM2, 0.289, 0.293);
        Assert.InRange(aeroSummary.Exact.AspectRatioExact, 4.6, 5.0);
        Assert.InRange(aeroSummary.Exact.ExactMacM, 0.240, 0.255);
        Assert.InRange(aeroSummary.Exact.CruiseSpeedMs, 3.05, 3.15);
        Assert.InRange(aeroSummary.Exact.RepresentativeRe, 30_000.0, 75_000.0);
        Assert.InRange(aeroSummary.Compat.RootRe, 30_000.0, 75_000.0);
        Assert.InRange(aeroSummary.Compat.TipRe, 30_000.0, 75_000.0);
        Assert.InRange(aeroSummary.Exact.HTailVolumeCoeffCh, 0.20, 0.50);
        Assert.InRange(aeroSummary.Exact.VTailVolumeCoeffCv, 0.02, 0.08);

        // c. WeightAndInertiaCalculator (SPEC.md:146 規定密度 0.0104 g/cm^3):
        //    c-1: 電装品未入力時に標準メカ目安表が自動適用され仮置き重心警告が出ること
        var weightWithStandardPresets = WeightAndInertiaCalculator.Calculate(loaded.Project);
        Assert.True(weightWithStandardPresets.StandardElectronicsApplied);
        Assert.Contains(weightWithStandardPresets.Warnings, w => w.Contains("仮置き重心", StringComparison.Ordinal));
        Assert.InRange(weightWithStandardPresets.WingFoamMassGrams, 58.0, 72.0);
        Assert.Equal(0.0, weightWithStandardPresets.FuselageFoamMassGrams);
        Assert.Equal(96.75, weightWithStandardPresets.ElectronicsMassGrams, precision: 6);
        Assert.InRange(weightWithStandardPresets.TotalMassGrams, 154.0, 170.0);
        Assert.True(double.IsFinite(weightWithStandardPresets.CenterOfGravityMm.X));
        Assert.InRange(Math.Abs(weightWithStandardPresets.CenterOfGravityMm.Y), 0.0, 1e-6);
        Assert.True(weightWithStandardPresets.InertiaMm2G.Ixx > 0.0);
        Assert.True(weightWithStandardPresets.InertiaMm2G.Iyy > 0.0);
        Assert.True(weightWithStandardPresets.InertiaMm2G.Izz > 0.0);

        //    c-2: 板翼厚 3mm 指定時は仮適用総重量が 150g 未満となり自動適用停止・警告が出ること
        var weightBelowThreshold = WeightAndInertiaCalculator.Calculate(
            loaded.Project,
            new WeightCalculationOptions(PlateWingThicknessMm: 3.0));
        Assert.False(weightBelowThreshold.StandardElectronicsApplied);
        Assert.Contains(weightBelowThreshold.Warnings, w => w.Contains("150g 未満", StringComparison.Ordinal));
        Assert.InRange(weightBelowThreshold.WingFoamMassGrams, 8.0, 16.0);
        Assert.Equal(0.0, weightBelowThreshold.FuselageFoamMassGrams);
        Assert.Equal(0.0, weightBelowThreshold.ElectronicsMassGrams);
        Assert.InRange(weightBelowThreshold.TotalMassGrams, 8.0, 16.0);
        Assert.InRange(weightBelowThreshold.CenterOfGravityMm.X, 140.0, 320.0);
        Assert.InRange(Math.Abs(weightBelowThreshold.CenterOfGravityMm.Y), 0.0, 1e-6);
        Assert.InRange(weightBelowThreshold.CenterOfGravityMm.Z, 50.0, 85.0);

        //    c-3: 電装品・構造材を入力した 150g 構成の総重量・CG・慣性テンソル・一部入力警告を検証
        var projectWithComponents = loaded.Project with
        {
            WeightSettings = new WeightSettings(
                FoamDensityGPerCm3: 0.0104,
                CustomItems:
                [
                    new WeightItem(Guid.NewGuid(), "PowertrainAndRadio", "Electronics", 62.0, 1, new Point3D(65.0, 0.0, 70.0)),
                    new WeightItem(Guid.NewGuid(), "CarbonBoomAndSpar", "Structure", 16.0, 1, new Point3D(260.0, 0.0, 65.0)),
                    new WeightItem(Guid.NewGuid(), "LinkageAndTape", "Hardware", 6.0, 1, new Point3D(350.0, 0.0, 55.0))
                ])
        };
        var weightResult = WeightAndInertiaCalculator.Calculate(projectWithComponents);
        Assert.False(weightResult.StandardElectronicsApplied);
        Assert.Contains(weightResult.Warnings, w => w.Contains("一部（1 項目）のみ入力", StringComparison.Ordinal));
        Assert.InRange(weightResult.TotalMassGrams, 145.0, 155.0);
        Assert.InRange(weightResult.WingFoamMassGrams, 58.0, 72.0);
        Assert.Equal(62.0, weightResult.ElectronicsMassGrams, precision: 6);
        Assert.Equal(22.0, weightResult.CustomItemsMassGrams, precision: 6);
        Assert.InRange(weightResult.CenterOfGravityMm.X, 100.0, 180.0);
        Assert.InRange(Math.Abs(weightResult.CenterOfGravityMm.Y), 0.0, 1e-6);
        Assert.InRange(weightResult.CenterOfGravityMm.Z, 55.0, 80.0);
        Assert.True(weightResult.InertiaMm2G.Ixx > 0.0);
        Assert.True(weightResult.InertiaMm2G.Iyy > 0.0);
        Assert.True(weightResult.InertiaMm2G.Izz > 0.0);
        Assert.True(weightResult.Si.IxxKgM2 > 0.0);
        Assert.True(weightResult.Si.IyyKgM2 > 0.0);
        Assert.True(weightResult.Si.IzzKgM2 > 0.0);

        // d. AirfoilMasterPdfExporter で 翼根 270mm (a=2deg) x2 / 翼端 220mm (a=0deg) x2 マスター PDF (A3 横 1:1) を検証
        var rootSpec = new AirfoilMasterSpec(mainAirfoil, ChordMm: 270.0, EffectiveAngleDeg: 2.0, Copies: 2, CustomLabel: "Sample Root 270mm a2deg");
        var tipSpec = new AirfoilMasterSpec(mainAirfoil, ChordMm: 220.0, EffectiveAngleDeg: 0.0, Copies: 2, CustomLabel: "Sample Tip 220mm a0deg");
        var airfoilPdfPath = Path.Combine(_tempDir, "sample_airfoil_master_A3.pdf");

        var airfoilPdfResult = AirfoilMasterPdfExporter.ExportToFile(
            airfoilPdfPath,
            [rootSpec, tipSpec],
            new AirfoilMasterPdfOptions(PackMultipleOnPage: true));

        Assert.False(airfoilPdfResult.OutputStoppedForConfirmation);
        Assert.NotNull(airfoilPdfResult.PdfBytes);
        Assert.True(File.Exists(airfoilPdfPath));
        Assert.Equal(VectorPdfWriter.A3Landscape, airfoilPdfResult.PageSizeUsed);
        Assert.Equal(1, airfoilPdfResult.PageCount);
        Assert.Equal(4, airfoilPdfResult.Placements.Count);
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(airfoilPdfResult.PdfBytes!, out var airfoilXrefErr), airfoilXrefErr);

        var airfoilPdfPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(airfoilPdfResult.PdfBytes!));
        Assert.InRange(Math.Abs(airfoilPdfPage.WidthMm - 420.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(airfoilPdfPage.HeightMm - 297.0), 0.0, CoordinateToleranceMm);

        // 4 配置が互いに重ならないことを確認
        for (var i = 0; i < airfoilPdfResult.Placements.Count; i++)
        {
            for (var j = i + 1; j < airfoilPdfResult.Placements.Count; j++)
            {
                var a = airfoilPdfResult.Placements[i];
                var b = airfoilPdfResult.Placements[j];
                var overlapsX = a.FrameLeftMm < b.FrameLeftMm + b.FrameWidthMm - CoordinateToleranceMm
                    && b.FrameLeftMm < a.FrameLeftMm + a.FrameWidthMm - CoordinateToleranceMm;
                var overlapsY = a.FrameBottomMm < b.FrameBottomMm + b.TotalHeightMm - CoordinateToleranceMm
                    && b.FrameBottomMm < a.FrameBottomMm + a.TotalHeightMm - CoordinateToleranceMm;
                Assert.False(overlapsX && overlapsY, $"Airfoil placements '{a.Label}' and '{b.Label}' overlap.");
            }
        }

        // a=2.0 deg (270mm x2) および a=0.0 deg (220mm x2) の外枠・LE/TE・翼型輪郭実座標を検証
        VerifyAirfoilMasterPlacementAndContour(airfoilPdfPage.Segments, airfoilPdfResult.Placements[0], mainAirfoil, expectedChordMm: 270.0, effectiveAngleDeg: 2.0);
        VerifyAirfoilMasterPlacementAndContour(airfoilPdfPage.Segments, airfoilPdfResult.Placements[1], mainAirfoil, expectedChordMm: 270.0, effectiveAngleDeg: 2.0);
        VerifyAirfoilMasterPlacementAndContour(airfoilPdfPage.Segments, airfoilPdfResult.Placements[2], mainAirfoil, expectedChordMm: 220.0, effectiveAngleDeg: 0.0);
        VerifyAirfoilMasterPlacementAndContour(airfoilPdfPage.Segments, airfoilPdfResult.Placements[3], mainAirfoil, expectedChordMm: 220.0, effectiveAngleDeg: 0.0);

        // e. AeroPreflightChecker → Xflr5Exporter → Flow5Exporter
        var xflr5Dir = Path.Combine(_tempDir, "export_xflr5");
        var flow5Dir = Path.Combine(_tempDir, "export_flow5");

        var preflight = AeroPreflightChecker.Check(loaded.Project, xflr5Dir, loaded.Project.PolarReynolds);
        Assert.True(preflight.CanExport);
        Assert.DoesNotContain(preflight.Issues, i => i.Severity == PreflightSeverity.Error);

        const double testIxzKgM2 = 0.00018;
        var xflr5Result = Xflr5Exporter.ExportPackage(
            loaded.Project,
            xflr5Dir,
            new Xflr5ExportOptions(
                IncludeBody: false,
                DensityKgM3: aeroSummary.Atmosphere.DensityKgM3,
                ViscosityM2S: aeroSummary.Atmosphere.KinematicViscosityM2S,
                CruiseSpeedMs: targetCruiseSpeedMs,
                TotalMassKg: targetMassKg,
                CogM: [0.1294, 0.0, 0.07],
                InertiaKgM2:
                [
                    weightResult.Si.IxxKgM2,
                    weightResult.Si.IyyKgM2,
                    weightResult.Si.IzzKgM2,
                    testIxzKgM2
                ]));

        Assert.True(File.Exists(xflr5Result.PlaneXmlPath));
        Assert.Equal(3, xflr5Result.PolarXmlPaths.Count);
        Assert.Equal(2, xflr5Result.AirfoilDatPaths.Count);
        Assert.All(xflr5Result.AirfoilDatPaths, p => Assert.True(File.Exists(p)));

        var planeDoc = XDocument.Load(xflr5Result.PlaneXmlPath);
        var planeElem = planeDoc.Root!.Element("Plane")!;
        Assert.Equal("false", planeElem.Element("has_body")!.Value);

        var wings = planeElem.Elements("wing").ToList();
        Assert.Equal(3, wings.Count);

        var xflr5MainWing = Assert.Single(wings, w => w.Element("Type")?.Value == "MAINWING");
        var mainSections = xflr5MainWing.Element("Sections")!.Elements("Section").ToList();
        Assert.Equal(3, mainSections.Count);
        var yPositions = mainSections
            .Select(s => double.Parse(s.Element("y_position")!.Value, CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(0.0, yPositions[0], precision: 6);
        Assert.Equal(0.03, yPositions[1], precision: 6);
        var expectedDevelopedTipY = 0.03 + 0.56 / Math.Cos(3.0 * Math.PI / 180.0);
        Assert.InRange(Math.Abs(yPositions[2] - expectedDevelopedTipY), 0.0, 1e-4);

        // .dat 1 行目と XML 翼型名の厳密一致
        var datHeaderNames = xflr5Result.AirfoilDatPaths
            .Select(p => File.ReadLines(p).First().Trim())
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(["NACA0006", "NACA4412"], datHeaderNames.OrderBy(static n => n, StringComparer.Ordinal).ToArray());

        var xmlFoilNames = wings
            .SelectMany(w => w.Element("Sections")!.Elements("Section"))
            .SelectMany(s => new[]
            {
                s.Element("Left_Side_FoilName")!.Value.Trim(),
                s.Element("Right_Side_FoilName")!.Value.Trim()
            })
            .ToHashSet(StringComparer.Ordinal);
        Assert.Equal(datHeaderNames, xmlFoilNames);

        var observedPolarTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var polarPath in xflr5Result.PolarXmlPaths)
        {
            var polarDoc = XDocument.Load(polarPath);
            var polarElem = polarDoc.Root!.Element("Polar")!;
            observedPolarTypes.Add(polarElem.Element("Type")!.Value);
            Assert.Equal("true", polarElem.Element("Ignore_Body_Panels")!.Value);
            Assert.Equal("false", polarElem.Element("Use_Plane_Inertia")!.Value);

            var inertiaElem = polarElem.Element("Inertia_Value")!;
            Assert.Equal("-0.00018000", inertiaElem.Element("CoG_Ixz")!.Value);
        }
        Assert.Equal(["FIXEDLIFTPOLAR", "FIXEDSPEEDPOLAR", "STABILITYPOLAR"], observedPolarTypes.OrderBy(static t => t, StringComparer.Ordinal).ToArray());

        var flow5Result = Flow5Exporter.ExportDesign(
            loaded.Project,
            flow5Dir,
            new Flow5ExportOptions(
                DensityKgM3: 1.205,
                ViscosityM2S: 1.512e-5,
                CruiseSpeedMs: targetCruiseSpeedMs,
                TotalMassKg: targetMassKg,
                CogM: [0.1294, 0.0, 0.07],
                PolarReynolds: loaded.Project.PolarReynolds));

        Assert.True(File.Exists(flow5Result.DesignYamlPath));
        Assert.Equal(2, flow5Result.AirfoilDatPaths.Count);
        Assert.All(flow5Result.AirfoilDatPaths, p => Assert.True(File.Exists(p)));

        var flow5DatHeaders = flow5Result.AirfoilDatPaths
            .Select(p => File.ReadLines(p).First().Trim())
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["NACA0006", "NACA4412"], flow5DatHeaders);

        var exportedYaml = File.ReadAllText(flow5Result.DesignYamlPath);
        Assert.Contains("schema: flow5ctl/design/1", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("atmosphere:\n  density: 1.205\n  kinematic_viscosity: 1.512e-5", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("requirements:\n  cruise_speed: 3.1\n  total_mass: 0.15", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("- name: NACA4412\n    source: file:airfoils/NACA4412.dat", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("reynolds: [45400.0, 56000.0]", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("- name: NACA0006\n    source: file:airfoils/NACA0006.dat", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("name: Main Wing", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("  panels:\n    chordwise: 13\n    spanwise: 42\n    chord_distribution: COSINE\n    span_distribution: COSINE", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("    airfoil: NACA4412", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("tail:\n  type: conventional", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("name: Elevator", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("    panels:\n      chordwise: 9\n      spanwise: 20", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("name: Fin", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("    panels:\n      chordwise: 9\n      spanwise: 15", exportedYaml, StringComparison.Ordinal);
        Assert.Contains("fuselage:\n  type: none", exportedYaml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpStdioServer_InMemoryStreamRoundTrip_ExecutesSampleAircraftWorkflowAndGeneratesOutputs()
    {
        var generatedMainAirfoil = Naca4Generator.Generate("4412", pointsPerSurface: 60, closedTrailingEdge: true) with
        {
            Name = "NACA4412"
        };
        var stagedInputsDir = Path.Combine(_tempDir, "inputs");
        Directory.CreateDirectory(stagedInputsDir);
        var stagedAirfoilPath = Path.Combine(stagedInputsDir, "naca4412.dat");
        File.WriteAllText(
            stagedAirfoilPath,
            XfoilExporter.FormatSeligDat(generatedMainAirfoil),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var registry = new McpToolRegistry(_tempDir);
        var server = new McpStdioServer(registry, "PlaneDesign.Mcp", "0.1.0");

        var projectPath = Path.Combine(_tempDir, "sample_glider_mcp.pdes.json");
        var fuselagePdfPath = Path.Combine(_tempDir, "exports", "sample_fuselage_master.pdf");
        var airfoilPdfPath = Path.Combine(_tempDir, "exports", "sample_root_master.pdf");
        var xflr5Dir = Path.Combine(_tempDir, "exports", "xflr5_mcp");
        var flow5Dir = Path.Combine(_tempDir, "exports", "flow5_mcp");

        // Phase 1: initialize + create_project + import_airfoil(naca4412.dat) + 機体パーツ生成
        var setupRequests = new[]
        {
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05"}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            SerializeToolCall(2, "create_project", new
            {
                project_path = projectPath,
                name = "SampleGliderMcpE2E",
                notes = "MCP stdio stream E2E"
            }),
            SerializeToolCall(3, "import_airfoil", new
            {
                project_path = projectPath,
                source_path = stagedAirfoilPath,
                format = "dat",
                name = "NACA4412"
            }),
            SerializeToolCall(4, "generate_naca4_airfoil", new
            {
                project_path = projectPath,
                code = "0006",
                points_per_surface = 40,
                closed_trailing_edge = true,
                name = "NACA0006"
            }),
            SerializeToolCall(5, "add_part", new
            {
                project_path = projectPath,
                kind = "main_wing",
                name = "Main Wing",
                origin = new[] { 80.0, 0.0, 70.0 },
                symmetry = true
            }),
            SerializeToolCall(6, "add_part", new
            {
                project_path = projectPath,
                kind = "h_tail",
                name = "Elevator",
                origin = new[] { 590.0, 0.0, 45.0 },
                symmetry = true
            }),
            SerializeToolCall(7, "add_part", new
            {
                project_path = projectPath,
                kind = "v_tail",
                name = "Fin",
                origin = new[] { 620.0, 0.0, 45.0 },
                symmetry = false
            }),
            SerializeToolCall(8, "add_part", new
            {
                project_path = projectPath,
                kind = "fuselage",
                name = "SampleFuselage",
                origin = new[] { 0.0, 0.0, 0.0 },
                symmetry = true
            }),
            SerializeToolCall(9, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 20.0,
                pressure_hpa = 1013.25,
                density_override = 1.205,
                viscosity_override = 1.512e-5,
                speed_override_ms = 3.1
            })
        };

        var setupResponses = await RunStdioRoundTripAsync(server, setupRequests);
        AssertJsonRpcResponseIds(setupResponses, [1, 2, 3, 4, 5, 6, 7, 8, 9]);

        using (var initDoc = JsonDocument.Parse(setupResponses[0]))
        {
            Assert.Equal("PlaneDesign.Mcp", initDoc.RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString());
        }

        var mainAirfoilId = ExtractToolSuccessPayload(setupResponses[2]).GetProperty("details").GetProperty("airfoilId").GetGuid();
        var tailAirfoilId = ExtractToolSuccessPayload(setupResponses[3]).GetProperty("details").GetProperty("airfoilId").GetGuid();
        var mainWingId = ExtractToolSuccessPayload(setupResponses[4]).GetProperty("details").GetProperty("partId").GetGuid();
        var hTailId = ExtractToolSuccessPayload(setupResponses[5]).GetProperty("details").GetProperty("partId").GetGuid();
        var vTailId = ExtractToolSuccessPayload(setupResponses[6]).GetProperty("details").GetProperty("partId").GetGuid();
        var fuselageId = ExtractToolSuccessPayload(setupResponses[7]).GetProperty("details").GetProperty("partId").GetGuid();

        // Phase 2: 翼・胴体パラメータ設定 → compute_aerodynamics → compute_weight_and_cg
        var analysisRequests = new[]
        {
            SerializeToolCall(10, "set_wing_analysis_params", new
            {
                project_path = projectPath,
                part_id = mainWingId,
                sections = new object[]
                {
                    new { span_position_mm = 0.0, chord_mm = 270.0, x_offset_mm = 0.0, dihedral_deg = 0.0, incidence_deg = 3.0, airfoil_id = mainAirfoilId, chord_panels = 13, span_panels = 2 },
                    new { span_position_mm = 30.0, chord_mm = 270.0, x_offset_mm = 0.0, dihedral_deg = 3.0, incidence_deg = 3.0, airfoil_id = mainAirfoilId, chord_panels = 13, span_panels = 40 },
                    new { span_position_mm = 590.0, chord_mm = 220.0, x_offset_mm = 0.0, dihedral_deg = 0.0, incidence_deg = 3.0, airfoil_id = mainAirfoilId, chord_panels = 13, span_panels = 1 }
                }
            }),
            SerializeToolCall(11, "set_wing_analysis_params", new
            {
                project_path = projectPath,
                part_id = hTailId,
                sections = new object[]
                {
                    new { span_position_mm = 0.0, chord_mm = 130.0, x_offset_mm = 0.0, airfoil_id = tailAirfoilId, chord_panels = 9, span_panels = 20 },
                    new { span_position_mm = 185.0, chord_mm = 130.0, x_offset_mm = 0.0, airfoil_id = tailAirfoilId, chord_panels = 9, span_panels = 1 }
                }
            }),
            SerializeToolCall(12, "set_wing_analysis_params", new
            {
                project_path = projectPath,
                part_id = vTailId,
                sections = new object[]
                {
                    new { span_position_mm = 0.0, chord_mm = 160.0, x_offset_mm = 0.0, airfoil_id = tailAirfoilId, chord_panels = 9, span_panels = 15 },
                    new { span_position_mm = 160.0, chord_mm = 140.0, x_offset_mm = 20.0, airfoil_id = tailAirfoilId, chord_panels = 9, span_panels = 1 }
                }
            }),
            SerializeToolCall(13, "set_fuselage_stations", new
            {
                project_path = projectPath,
                part_id = fuselageId,
                stations = new object[]
                {
                    new { x_mm = 0.0, preset = "ellipse", width_mm = 24.0, top_height_mm = 16.0, bottom_height_mm = 16.0 },
                    new { x_mm = 60.0, preset = "ellipse", width_mm = 60.0, top_height_mm = 40.0, bottom_height_mm = 40.0 },
                    new { x_mm = 300.0, preset = "ellipse", width_mm = 60.0, top_height_mm = 40.0, bottom_height_mm = 40.0 },
                    new { x_mm = 520.0, preset = "ellipse", width_mm = 20.0, top_height_mm = 14.0, bottom_height_mm = 14.0 }
                }
            }),
            SerializeToolCall(14, "set_hollow_zones", new
            {
                project_path = projectPath,
                part_id = fuselageId,
                hollow_zones = new object[]
                {
                    new { x_start_mm = 60.0, x_end_mm = 300.0, wall_thickness_mm = 8.0, min_inner_radius_mm = 2.0, min_remaining_thickness_mm = 1.0 }
                }
            }),
            SerializeToolCall(15, "set_fillet_config", new
            {
                project_path = projectPath,
                part_id = fuselageId,
                extension_tab_width_mm = 8.0,
                extension_tab_length_mm = 8.0,
                outer_tab_corner_radius_mm = 0.0
            }),
            SerializeToolCall(16, "compute_aerodynamics", new
            {
                project_path = projectPath,
                aircraft_mass_kg = 0.15,
                default_cl = 0.875
            }),
            SerializeToolCall(17, "compute_weight_and_cg", new
            {
                project_path = projectPath
            })
        };

        var analysisResponses = await RunStdioRoundTripAsync(server, analysisRequests);
        AssertJsonRpcResponseIds(analysisResponses, [10, 11, 12, 13, 14, 15, 16, 17]);

        var aeroPayload = ExtractToolSuccessPayload(analysisResponses[6]);
        var exactAero = aeroPayload.GetProperty("summary").GetProperty("exact");
        Assert.InRange(exactAero.GetProperty("totalWingAreaM2").GetDouble(), 0.289, 0.293);
        Assert.InRange(exactAero.GetProperty("representativeRe").GetDouble(), 30_000.0, 75_000.0);
        var computedCruiseSpeedMs = exactAero.GetProperty("cruiseSpeedMs").GetDouble();
        Assert.InRange(computedCruiseSpeedMs, 3.05, 3.15);

        var weightPayload = ExtractToolSuccessPayload(analysisResponses[7]);
        var weightResultJson = weightPayload.GetProperty("result");
        Assert.True(weightResultJson.GetProperty("wingFoamMassGrams").GetDouble() > 0.0);
        Assert.True(weightResultJson.GetProperty("fuselageFoamMassGrams").GetDouble() > 0.0);
        Assert.True(weightResultJson.GetProperty("totalMassGrams").GetDouble() > 0.0);
        Assert.True(double.IsFinite(weightResultJson.GetProperty("centerOfGravityMm").GetProperty("x").GetDouble()));
        Assert.True(weightResultJson.GetProperty("inertiaMm2G").GetProperty("ixx").GetDouble() > 0.0);
        Assert.True(weightResultJson.GetProperty("si").GetProperty("ixxKgM2").GetDouble() > 0.0);

        // Phase 3: 前段の計算結果 (computedCruiseSpeedMs) を下流のエクスポートツールへ渡す
        var exportRequests = new[]
        {
            SerializeToolCall(20, "export_fuselage_master_pdf", new
            {
                project_path = projectPath,
                part_id = fuselageId,
                output_path = fuselagePdfPath,
                x_positions_mm = new[] { 180.0 },
                half_section = true,
                left_half = true
            }),
            SerializeToolCall(21, "export_airfoil_master_pdf", new
            {
                project_path = projectPath,
                output_path = airfoilPdfPath,
                airfoil_id = mainAirfoilId,
                chord_mm = 270.0,
                effective_angle_deg = 2.0,
                copies = 1
            }),
            SerializeToolCall(22, "export_xflr5_package", new
            {
                project_path = projectPath,
                output_dir = xflr5Dir,
                include_body = false,
                cruise_speed_ms = computedCruiseSpeedMs
            }),
            SerializeToolCall(23, "export_flow5_design", new
            {
                project_path = projectPath,
                output_dir = flow5Dir,
                cruise_speed_ms = computedCruiseSpeedMs,
                polar_reynolds = new[] { 45400.0, 56000.0 }
            }),
            SerializeToolCall(24, "list_history", new
            {
                project_path = projectPath
            })
        };

        var exportResponses = await RunStdioRoundTripAsync(server, exportRequests);
        AssertJsonRpcResponseIds(exportResponses, [20, 21, 22, 23, 24]);

        var fuselagePdfPayload = ExtractToolSuccessPayload(exportResponses[0]);
        Assert.True(fuselagePdfPayload.GetProperty("byteCount").GetInt32() > 0);
        Assert.True(File.Exists(fuselagePdfPath));
        var fuselagePdfBytes = File.ReadAllBytes(fuselagePdfPath);
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(fuselagePdfBytes, out var fusePdfErr), fusePdfErr);
        var fuselagePdfPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(fuselagePdfBytes));
        VerifyHalfSectionGeometry(
            fuselagePdfPage.Segments,
            isLeftHalf: true,
            halfWidthMm: 30.0,
            outerHeightMm: 80.0,
            wallThicknessMm: 8.0,
            tabWidthMm: 8.0,
            expectedInnerHalfWidthMm: 22.0,
            expectedInnerHeightMm: 64.0);

        var airfoilPdfPayload = ExtractToolSuccessPayload(exportResponses[1]);
        Assert.True(airfoilPdfPayload.GetProperty("exported").GetBoolean());
        Assert.True(File.Exists(airfoilPdfPath));
        var airfoilPdfBytes = File.ReadAllBytes(airfoilPdfPath);
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(airfoilPdfBytes, out var pdfErr), pdfErr);
        var airfoilPdfPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(airfoilPdfBytes));
        Assert.InRange(Math.Abs(airfoilPdfPage.WidthMm - 420.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(airfoilPdfPage.HeightMm - 297.0), 0.0, CoordinateToleranceMm);

        var xflr5Payload = ExtractToolSuccessPayload(exportResponses[2]);
        Assert.Equal(computedCruiseSpeedMs, xflr5Payload.GetProperty("cruiseSpeedMsUsed").GetDouble(), precision: 6);
        var planeXmlPath = xflr5Payload.GetProperty("planeXmlPath").GetString()!;
        Assert.True(File.Exists(planeXmlPath));
        var polarT1Path = Path.Combine(xflr5Dir, "polar_T1.xml");
        Assert.True(File.Exists(polarT1Path));
        var polarT1Doc = XDocument.Load(polarT1Path);
        var polarT1Elem = polarT1Doc.Root!.Element("Polar")!;
        Assert.Equal("true", polarT1Elem.Element("Ignore_Body_Panels")!.Value);
        Assert.Equal("false", polarT1Elem.Element("Use_Plane_Inertia")!.Value);
        var exportedSpeed = double.Parse(polarT1Elem.Element("Fixed_Velocity")!.Value, CultureInfo.InvariantCulture);
        Assert.InRange(Math.Abs(exportedSpeed - computedCruiseSpeedMs), 0.0, 1e-3);

        var flow5Payload = ExtractToolSuccessPayload(exportResponses[3]);
        var designYamlPath = flow5Payload.GetProperty("designYamlPath").GetString()!;
        Assert.True(File.Exists(designYamlPath));
        var yamlText = File.ReadAllText(designYamlPath);
        Assert.Contains("schema: flow5ctl/design/1", yamlText, StringComparison.Ordinal);
        Assert.Contains("name: Main Wing", yamlText, StringComparison.Ordinal);
        Assert.Contains("name: Elevator", yamlText, StringComparison.Ordinal);
        Assert.Contains("name: Fin", yamlText, StringComparison.Ordinal);
        Assert.Contains("airfoil: NACA4412", yamlText, StringComparison.Ordinal);

        var historyPayload = ExtractToolSuccessPayload(exportResponses[4]);
        Assert.True(historyPayload.GetProperty("count").GetInt32() >= 12);
        Assert.True(File.Exists(projectPath));
    }

    private static void VerifyHalfSectionGeometry(
        IReadOnlyList<ExtractedPdfSegment> pageSegments,
        bool isLeftHalf,
        double halfWidthMm,
        double outerHeightMm,
        double wallThicknessMm,
        double tabWidthMm,
        double expectedInnerHalfWidthMm,
        double expectedInnerHeightMm)
    {
        // フッターの 50mm スケールバーを除いた描画図形セグメント (y > 50mm) を抽出
        var itemSegments = pageSegments.Where(s => s.StartMm.Y > 50.0 && s.EndMm.Y > 50.0).ToList();
        Assert.NotEmpty(itemSegments);

        var itemMinX = itemSegments.Min(s => Math.Min(s.StartMm.X, s.EndMm.X));
        var itemMaxX = itemSegments.Max(s => Math.Max(s.StartMm.X, s.EndMm.X));
        var itemMinY = itemSegments.Min(s => Math.Min(s.StartMm.Y, s.EndMm.Y));
        var itemMaxY = itemSegments.Max(s => Math.Max(s.StartMm.Y, s.EndMm.Y));

        // バウンディングボックス: 半幅 30mm + 延長タブ 8mm = 38.0mm、高さ 80.0mm
        Assert.InRange(Math.Abs((itemMaxX - itemMinX) - (halfWidthMm + tabWidthMm)), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((itemMaxY - itemMinY) - outerHeightMm), 0.0, CoordinateToleranceMm);

        // 基準中心線 (左半面: itemMinX + halfWidthMm、右半面: itemMaxX - halfWidthMm)
        // 内壁高さ (80 - 2*8 = 64.0mm) に一致しタブを貫通しないこと
        var centerlineX = isLeftHalf ? itemMinX + halfWidthMm : itemMaxX - halfWidthMm;
        var centerline = Assert.Single(itemSegments, s =>
            Math.Abs(s.StartMm.X - centerlineX) <= CoordinateToleranceMm
            && Math.Abs(s.EndMm.X - centerlineX) <= CoordinateToleranceMm
            && Math.Abs(s.EndMm.Y - s.StartMm.Y) > 10.0);
        Assert.InRange(Math.Abs(Math.Abs(centerline.EndMm.Y - centerline.StartMm.Y) - expectedInnerHeightMm), 0.0, CoordinateToleranceMm);

        var centerlineMinY = Math.Min(centerline.StartMm.Y, centerline.EndMm.Y);
        var centerlineMaxY = Math.Max(centerline.StartMm.Y, centerline.EndMm.Y);
        Assert.InRange(Math.Abs((centerlineMinY - itemMinY) - wallThicknessMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((itemMaxY - centerlineMaxY) - wallThicknessMm), 0.0, CoordinateToleranceMm);

        // 内壁輪郭: 外壁から上下・外側面方向に正確に wallThicknessMm (8.0mm) 内側にあること
        var innerSegments = itemSegments
            .Where(s =>
                s != centerline
                && (isLeftHalf
                    ? Math.Max(s.StartMm.X, s.EndMm.X) <= centerlineX + CoordinateToleranceMm
                      && Math.Min(s.StartMm.X, s.EndMm.X) >= itemMinX + wallThicknessMm - CoordinateToleranceMm
                    : Math.Min(s.StartMm.X, s.EndMm.X) >= centerlineX - CoordinateToleranceMm
                      && Math.Max(s.StartMm.X, s.EndMm.X) <= itemMaxX - wallThicknessMm + CoordinateToleranceMm)
                && Math.Min(s.StartMm.Y, s.EndMm.Y) >= itemMinY + wallThicknessMm - CoordinateToleranceMm
                && Math.Max(s.StartMm.Y, s.EndMm.Y) <= itemMaxY - wallThicknessMm + CoordinateToleranceMm)
            .ToList();
        Assert.NotEmpty(innerSegments);

        var innerMinX = innerSegments.Min(s => Math.Min(s.StartMm.X, s.EndMm.X));
        var innerMaxX = innerSegments.Max(s => Math.Max(s.StartMm.X, s.EndMm.X));
        var innerMinY = innerSegments.Min(s => Math.Min(s.StartMm.Y, s.EndMm.Y));
        var innerMaxY = innerSegments.Max(s => Math.Max(s.StartMm.Y, s.EndMm.Y));

        Assert.InRange(Math.Abs((innerMaxY - innerMinY) - expectedInnerHeightMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((innerMaxX - innerMinX) - expectedInnerHalfWidthMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((innerMinY - itemMinY) - wallThicknessMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((itemMaxY - innerMaxY) - wallThicknessMm), 0.0, CoordinateToleranceMm);
        if (isLeftHalf)
        {
            Assert.InRange(Math.Abs((innerMinX - itemMinX) - wallThicknessMm), 0.0, CoordinateToleranceMm);
        }
        else
        {
            Assert.InRange(Math.Abs((itemMaxX - innerMaxX) - wallThicknessMm), 0.0, CoordinateToleranceMm);
        }
    }

    private static void VerifyAirfoilMasterPlacementAndContour(
        IReadOnlyList<ExtractedPdfSegment> allSegments,
        PlacedAirfoilFrame placed,
        AirfoilData airfoil,
        double expectedChordMm,
        double effectiveAngleDeg)
    {
        var angleRad = effectiveAngleDeg * Math.PI / 180.0;
        var expectedTeOffsetX = expectedChordMm * Math.Cos(angleRad);
        var expectedFrameWidthMm = expectedTeOffsetX + 40.0;

        Assert.InRange(Math.Abs(placed.FrameWidthMm - expectedFrameWidthMm), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs(placed.TotalHeightMm - 51.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((placed.LeXMm - placed.FrameLeftMm) - 20.0), 0.0, CoordinateToleranceMm);
        Assert.InRange(Math.Abs((placed.TeXMm - placed.LeXMm) - expectedTeOffsetX), 0.0, CoordinateToleranceMm);

        var left = placed.FrameLeftMm;
        var right = placed.FrameLeftMm + placed.FrameWidthMm;
        var bottom = placed.FrameBottomMm;
        var top50 = bottom + 50.0;
        var top51 = bottom + 51.0;

        // 外枠 (chord*cos(a) + 40 mm x 50 mm) + 上端 1 mm 帯
        AssertSegmentPresent(allSegments, new Point2D(left, bottom), new Point2D(right, bottom));
        AssertSegmentPresent(allSegments, new Point2D(left, top50), new Point2D(right, top50));
        AssertSegmentPresent(allSegments, new Point2D(left, top51), new Point2D(right, top51));
        AssertSegmentPresent(allSegments, new Point2D(left, bottom), new Point2D(left, top51));
        AssertSegmentPresent(allSegments, new Point2D(right, bottom), new Point2D(right, top51));

        // 前縁 (LE = left + 20mm)・後縁 (TE = left + 20mm + chord*cos(a)) の 50mm 縦線
        AssertSegmentPresent(allSegments, new Point2D(placed.LeXMm, bottom), new Point2D(placed.LeXMm, top50));
        AssertSegmentPresent(allSegments, new Point2D(placed.TeXMm, bottom), new Point2D(placed.TeXMm, top50));

        // 当該配置枠内の翼型輪郭セグメントを抽出 (外枠・LE/TE 縦線を除外)
        var frameSegments = allSegments
            .Where(s =>
                Math.Min(s.StartMm.X, s.EndMm.X) >= left - CoordinateToleranceMm
                && Math.Max(s.StartMm.X, s.EndMm.X) <= right + CoordinateToleranceMm
                && Math.Min(s.StartMm.Y, s.EndMm.Y) >= bottom - CoordinateToleranceMm
                && Math.Max(s.StartMm.Y, s.EndMm.Y) <= top51 + CoordinateToleranceMm)
            .ToList();

        var airfoilSegments = frameSegments
            .Where(s => !IsOrthogonalFrameOrChordMarker(s, placed))
            .ToList();
        Assert.True(
            airfoilSegments.Count >= airfoil.Points.Count - 2,
            $"Expected airfoil contour segments >= {airfoil.Points.Count - 2}, got {airfoilSegments.Count}.");

        var airfoilPoints = airfoilSegments.SelectMany(s => new[] { s.StartMm, s.EndMm }).ToList();
        var airfoilMinX = airfoilPoints.Min(p => p.X);
        var airfoilMaxX = airfoilPoints.Max(p => p.X);
        var airfoilMinY = airfoilPoints.Min(p => p.Y);
        var airfoilMaxY = airfoilPoints.Max(p => p.Y);

        // 翼型輪郭全体が 50mm 主外枠と前後 20mm 余白の内側に収まっていること
        Assert.InRange(airfoilMinX, left + 19.5, right - 20.0);
        Assert.InRange(airfoilMaxX, left + 20.0, right - 19.5);
        Assert.InRange(airfoilMinY, bottom, top50);
        Assert.InRange(airfoilMaxY, bottom, top50);

        // 投影弦長の一致確認
        Assert.InRange(Math.Abs((airfoilMaxX - airfoilMinX) - expectedTeOffsetX), 0.0, 0.15);

        if (Math.Abs(effectiveAngleDeg) > 1e-6)
        {
            var lePoint = airfoilPoints.OrderBy(p => Math.Abs(p.X - placed.LeXMm)).First();
            var tePoint = airfoilPoints.OrderBy(p => Math.Abs(p.X - placed.TeXMm)).First();
            var expectedDropMm = expectedChordMm * Math.Sin(angleRad);
            Assert.InRange(Math.Abs(lePoint.X - placed.LeXMm), 0.0, CoordinateToleranceMm);
            Assert.InRange(Math.Abs(tePoint.X - placed.TeXMm), 0.0, CoordinateToleranceMm);
            Assert.True(tePoint.Y < lePoint.Y, $"Expected TE ({tePoint.Y:F2}) lower than LE ({lePoint.Y:F2}) for nose-up angle {effectiveAngleDeg}deg.");
            Assert.InRange(Math.Abs((lePoint.Y - tePoint.Y) - expectedDropMm), 0.0, CoordinateToleranceMm);

            var airfoilMidY = 0.5 * (airfoilMinY + airfoilMaxY);
            Assert.InRange(Math.Abs(airfoilMidY - (bottom + 25.0)), 0.0, CoordinateToleranceMm);
        }
        else
        {
            Assert.InRange(Math.Abs(airfoilMinX - placed.LeXMm), 0.0, CoordinateToleranceMm);
            Assert.InRange(Math.Abs(airfoilMaxX - placed.TeXMm), 0.0, CoordinateToleranceMm);
            var expectedHeightMm = expectedChordMm * (airfoil.Points.Max(p => p.Y) - airfoil.Points.Min(p => p.Y));
            Assert.InRange(Math.Abs((airfoilMaxY - airfoilMinY) - expectedHeightMm), 0.0, 0.10);
        }
    }

    private static bool IsOrthogonalFrameOrChordMarker(ExtractedPdfSegment seg, PlacedAirfoilFrame placed)
    {
        var frameRight = placed.FrameLeftMm + placed.FrameWidthMm;
        var frameTop = placed.FrameBottomMm + 50.0;
        var outerTop = placed.FrameBottomMm + placed.TotalHeightMm;

        if (Math.Abs(seg.StartMm.X - seg.EndMm.X) <= CoordinateToleranceMm
            && Math.Abs(seg.EndMm.Y - seg.StartMm.Y) >= 50.0 - CoordinateToleranceMm)
        {
            var x = seg.StartMm.X;
            return Math.Abs(x - placed.FrameLeftMm) <= CoordinateToleranceMm
                || Math.Abs(x - frameRight) <= CoordinateToleranceMm
                || Math.Abs(x - placed.LeXMm) <= CoordinateToleranceMm
                || Math.Abs(x - placed.TeXMm) <= CoordinateToleranceMm;
        }

        if (Math.Abs(seg.StartMm.Y - seg.EndMm.Y) <= CoordinateToleranceMm
            && Math.Abs(seg.EndMm.X - seg.StartMm.X) >= placed.FrameWidthMm - CoordinateToleranceMm)
        {
            var y = seg.StartMm.Y;
            return Math.Abs(y - placed.FrameBottomMm) <= CoordinateToleranceMm
                || Math.Abs(y - frameTop) <= CoordinateToleranceMm
                || Math.Abs(y - outerTop) <= CoordinateToleranceMm;
        }

        return false;
    }

    private static void AssertSegmentPresent(
        IReadOnlyList<ExtractedPdfSegment> segments,
        Point2D expectedA,
        Point2D expectedB)
    {
        static bool Match(Point2D a, Point2D b) =>
            Math.Abs(a.X - b.X) <= CoordinateToleranceMm && Math.Abs(a.Y - b.Y) <= CoordinateToleranceMm;

        var found = segments.Any(seg =>
            (Match(seg.StartMm, expectedA) && Match(seg.EndMm, expectedB))
            || (Match(seg.StartMm, expectedB) && Match(seg.EndMm, expectedA)));

        Assert.True(
            found,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Expected segment ({expectedA.X:F3}, {expectedA.Y:F3}) <-> ({expectedB.X:F3}, {expectedB.Y:F3}) within {CoordinateToleranceMm}mm."));
    }

    private static string SerializeToolCall(int id, string toolName, object arguments) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "tools/call",
            @params = new
            {
                name = toolName,
                arguments
            }
        });

    private static async Task<IReadOnlyList<string>> RunStdioRoundTripAsync(
        McpStdioServer server,
        IReadOnlyList<string> requestLines)
    {
        var payloadText = string.Join("\n", requestLines) + "\n";
        using var inputStream = new MemoryStream(Encoding.UTF8.GetBytes(payloadText));
        using var outputStream = new MemoryStream();
        using var reader = new StreamReader(inputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        using var writer = new StreamWriter(outputStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true);

        await server.RunAsync(reader, writer);
        await writer.FlushAsync();

        outputStream.Position = 0;
        using var outputReader = new StreamReader(outputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var resultText = await outputReader.ReadToEndAsync();
        return resultText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    }

    private static void AssertJsonRpcResponseIds(IReadOnlyList<string> responseLines, IReadOnlyList<int> expectedIds)
    {
        Assert.Equal(expectedIds.Count, responseLines.Count);
        for (var i = 0; i < expectedIds.Count; i++)
        {
            using var doc = JsonDocument.Parse(responseLines[i]);
            var root = doc.RootElement;
            Assert.True(root.TryGetProperty("id", out var idProp), $"Response[{i}] missing 'id': {responseLines[i]}");
            Assert.Equal(expectedIds[i], idProp.GetInt32());
        }
    }

    private static JsonElement ExtractToolSuccessPayload(string responseLine)
    {
        using var responseDoc = JsonDocument.Parse(responseLine);
        var root = responseDoc.RootElement;
        Assert.False(root.TryGetProperty("error", out _), $"Unexpected JSON-RPC error: {responseLine}");

        var result = root.GetProperty("result");
        var isError = result.GetProperty("isError").GetBoolean();
        var text = result.GetProperty("content")[0].GetProperty("text").GetString();
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.False(isError, $"Expected tool success, got error payload: {text}");

        using var payloadDoc = JsonDocument.Parse(text!);
        return payloadDoc.RootElement.Clone();
    }
}
