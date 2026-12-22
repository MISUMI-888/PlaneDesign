using System.Globalization;
using System.Xml.Linq;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Sections;
using PlaneDesign.Core.Weight;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class WeightAndExportTests : IDisposable
{
    private readonly string _tempDir;

    public WeightAndExportTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PlaneDesignPhase3Tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // テスト後始末のため失敗時は無視
        }
    }

    [Fact]
    public void WeightAndInertiaCalculator_RealAirfoilVsPlateMode_ComputesExactWingFoamMass()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var unitArea = WeightAndInertiaCalculator.ComputeUnitAirfoilArea(airfoil);
        const double foamDensity = 0.0104;
        const double rootChordMm = 200.0;
        const double tipChordMm = 120.0;
        const double spanMm = 500.0;
        const double plateThicknessMm = 6.0;

        var wing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = Point3D.Zero,
            Sections =
            [
                new WingSection(0.0, rootChordMm, 0.0, AirfoilId: airfoil.Id),
                new WingSection(spanMm, tipChordMm, 20.0, AirfoilId: airfoil.Id)
            ]
        };

        var project = PlaneProject.CreateNew("WingFoamComparison") with
        {
            Airfoils = [airfoil],
            Parts = [wing],
            WeightSettings = new WeightSettings(FoamDensityGPerCm3: foamDensity)
        };

        var realResult = WeightAndInertiaCalculator.Calculate(
            project,
            new WeightCalculationOptions(UseStandardElectronicsPresets: false, PlateWingThicknessMm: null));

        var plateResult = WeightAndInertiaCalculator.Calculate(
            project,
            new WeightCalculationOptions(UseStandardElectronicsPresets: false, PlateWingThicknessMm: plateThicknessMm));

        var expectedRealVolumeCm3 = 2.0 * unitArea * spanMm
            * (rootChordMm * rootChordMm + rootChordMm * tipChordMm + tipChordMm * tipChordMm)
            / 3.0 / 1000.0;
        var expectedRealMassG = expectedRealVolumeCm3 * foamDensity;

        var expectedPlateVolumeCm3 = 2.0 * 0.5 * (rootChordMm + tipChordMm) * spanMm * plateThicknessMm / 1000.0;
        var expectedPlateMassG = expectedPlateVolumeCm3 * foamDensity;

        Assert.InRange(Math.Abs(realResult.WingFoamMassGrams - expectedRealMassG), 0.0, 1e-6);
        Assert.InRange(Math.Abs(plateResult.WingFoamMassGrams - expectedPlateMassG), 0.0, 1e-6);
        Assert.NotEqual(realResult.WingFoamMassGrams, plateResult.WingFoamMassGrams);
    }

    [Fact]
    public void WeightAndInertiaCalculator_200gClassPlane_ComputesFourElementsPresetsInertiaAndSiConversions()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var fuselage = new FuselagePart
        {
            Name = "Fuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Origin = Point3D.Zero,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 30.0, 20.0, 20.0),
                new FuselageStation(150.0, SectionPresetKind.Ellipse, 70.0, 45.0, 40.0),
                new FuselageStation(650.0, SectionPresetKind.Ellipse, 40.0, 25.0, 25.0)
            ],
            HollowZones =
            [
                new HollowZone(80.0, 400.0, WallThicknessMm: 8.0, MinInnerRadiusMm: 2.0)
            ]
        };

        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(180.0, 0.0, 25.0),
            Sections =
            [
                new WingSection(0.0, 240.0, 0.0, DihedralDeg: 5.0, AirfoilId: airfoil.Id),
                new WingSection(550.0, 160.0, 25.0, DihedralDeg: 5.0, AirfoilId: airfoil.Id)
            ]
        };

        var hTail = new WingPart
        {
            Name = "HTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(580.0, 0.0, 10.0),
            Sections =
            [
                new WingSection(0.0, 100.0, 0.0, AirfoilId: airfoil.Id),
                new WingSection(170.0, 65.0, 10.0, AirfoilId: airfoil.Id)
            ]
        };

        var hardware = new WeightItem(
            Id: Guid.NewGuid(),
            Name: "CarbonSparAndLinkage",
            Category: "Hardware",
            MassGrams: 12.0,
            Quantity: 1,
            CenterOfGravityMm: new Point3D(240.0, 0.0, 20.0));

        var project = PlaneProject.CreateNew("200gClassPlane") with
        {
            Airfoils = [airfoil],
            Parts = [fuselage, mainWing, hTail],
            WeightSettings = new WeightSettings(
                FoamDensityGPerCm3: 0.015,
                CustomItems: [hardware])
        };

        var result = WeightAndInertiaCalculator.Calculate(project);

        Assert.True(result.StandardElectronicsApplied);
        Assert.True(result.WingFoamMassGrams > 0.0);
        Assert.True(result.FuselageFoamMassGrams > 0.0);
        Assert.True(result.ElectronicsMassGrams > 0.0);
        Assert.Equal(12.0, result.CustomItemsMassGrams, precision: 9);

        var expectedTotal = result.WingFoamMassGrams
            + result.FuselageFoamMassGrams
            + result.ElectronicsMassGrams
            + result.CustomItemsMassGrams;
        Assert.Equal(expectedTotal, result.TotalMassGrams, precision: 9);
        Assert.InRange(
            result.TotalMassGrams,
            WeightAndInertiaCalculator.MinAutoPresetTotalMassGrams,
            WeightAndInertiaCalculator.MaxAutoPresetTotalMassGrams);
        Assert.True(result.MinTotalMassGrams < result.TotalMassGrams);
        Assert.True(result.MaxTotalMassGrams > result.TotalMassGrams);

        Assert.True(result.InertiaMm2G.Ixx > 0.0);
        Assert.True(result.InertiaMm2G.Iyy > 0.0);
        Assert.True(result.InertiaMm2G.Izz > 0.0);

        Assert.Equal(result.TotalMassGrams * 1e-3, result.Si.TotalMassKg, precision: 12);
        Assert.Equal(result.CenterOfGravityMm.X * 1e-3, result.Si.CgXM, precision: 12);
        Assert.Equal(result.CenterOfGravityMm.Y * 1e-3, result.Si.CgYM, precision: 12);
        Assert.Equal(result.CenterOfGravityMm.Z * 1e-3, result.Si.CgZM, precision: 12);
        Assert.Equal(result.InertiaMm2G.Ixx * 1e-9, result.Si.IxxKgM2, precision: 15);
        Assert.Equal(result.InertiaMm2G.Iyy * 1e-9, result.Si.IyyKgM2, precision: 15);
        Assert.Equal(result.InertiaMm2G.Izz * 1e-9, result.Si.IzzKgM2, precision: 15);
        Assert.Equal(result.InertiaMm2G.Ixz * 1e-9, result.Si.IxzKgM2, precision: 15);
    }

    [Theory]
    [InlineData("UltraLight", 0.0, false, false, "150g 未満")]
    [InlineData("Heavy", 320.0, false, false, "400g 超")]
    [InlineData("MultiEngine", 80.0, true, false, "双発以上")]
    [InlineData("Autonomous", 80.0, false, true, "自動操縦機")]
    public void WeightAndInertiaCalculator_PresetGuards_DoNotApplyStandardPresetsAndEmitWarning(
        string _,
        double extraHardwareGrams,
        bool isMultiEngine,
        bool isAutonomous,
        string expectedWarningFragment)
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var smallWing = new WingPart
        {
            Name = "Wing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = Point3D.Zero,
            Sections =
            [
                new WingSection(0.0, 150.0, 0.0, AirfoilId: airfoil.Id),
                new WingSection(350.0, 100.0, 10.0, AirfoilId: airfoil.Id)
            ]
        };

        var customItems = extraHardwareGrams > 0.0
            ? new[]
            {
                new WeightItem(Guid.NewGuid(), "Payload", "Hardware", extraHardwareGrams, 1, Point3D.Zero)
            }
            : Array.Empty<WeightItem>();

        var project = PlaneProject.CreateNew("GuardCheck") with
        {
            Airfoils = [airfoil],
            Parts = [smallWing],
            WeightSettings = new WeightSettings(
                FoamDensityGPerCm3: 0.0104,
                IsMultiEngine: isMultiEngine,
                IsAutonomous: isAutonomous,
                CustomItems: customItems)
        };

        var result = WeightAndInertiaCalculator.Calculate(project);

        Assert.False(result.StandardElectronicsApplied);
        Assert.Equal(0.0, result.ElectronicsMassGrams, precision: 9);
        Assert.Contains(result.Warnings, w => w.Contains(expectedWarningFragment, StringComparison.Ordinal));
    }

    [Fact]
    public void AeroPreflightChecker_ValidAsciiCcwProject_AllowsExport()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var project = CreateTwoTailProject("CleanProject", airfoil, hTailZ: 0.0, vTailZ: 10.0);
        var outDir = Path.Combine(_tempDir, "clean_export");

        var result = AeroPreflightChecker.Check(project, outDir, [30_000.0, 60_000.0]);

        Assert.True(result.CanExport);
        Assert.Empty(result.Issues);
    }

    [Fact]
    public void AeroPreflightChecker_NonAsciiPathBlocksAndNonAsciiAirfoilNameWarns()
    {
        var asciiFoil = CreateNaca0012Airfoil("NACA0012");
        var cleanProject = CreateTwoTailProject("AsciiPlane", asciiFoil, hTailZ: 0.0, vTailZ: 10.0);
        var nonAsciiPath = Path.Combine(_tempDir, "日本語出力");

        var pathResult = AeroPreflightChecker.Check(cleanProject, nonAsciiPath);
        Assert.False(pathResult.CanExport);
        Assert.Contains(
            pathResult.Issues,
            i => i.Severity == PreflightSeverity.Error && i.Code == "NON_ASCII_PATH_OR_NAME");

        var nonAsciiFoil = CreateNaca0012Airfoil("主翼用翼型");
        var foilProject = CreateTwoTailProject("AsciiPlane", nonAsciiFoil, hTailZ: 0.0, vTailZ: 10.0);
        var asciiPath = Path.Combine(_tempDir, "ascii_out");

        var foilResult = AeroPreflightChecker.Check(foilProject, asciiPath);
        Assert.True(foilResult.CanExport);
        Assert.Contains(
            foilResult.Issues,
            i => i.Severity == PreflightSeverity.Warning && i.Code == "NON_ASCII_NAME_AUTO_SANITIZED");
    }

    [Fact]
    public void Export_NonAsciiNames_AutoSanitizesWithoutMutatingProject()
    {
        var japaneseFoil = CreateNaca0012Airfoil("主翼用翼型");
        var project = PlaneProject.CreateNew("試作機") with
        {
            Notes = "日本語メモ",
            Airfoils = [japaneseFoil],
            Parts =
            [
                new FuselagePart
                {
                    Name = "胴体",
                    Kind = PartKind.Fuselage,
                    Role = PartRole.Fuselage,
                    Symmetry = true,
                    Stations =
                    [
                        new FuselageStation(0.0, SectionPresetKind.Ellipse, 40.0, 20.0, 20.0),
                        new FuselageStation(300.0, SectionPresetKind.Ellipse, 40.0, 20.0, 20.0)
                    ]
                },
                new WingPart
                {
                    Name = "主翼",
                    Kind = PartKind.MainWing,
                    Role = PartRole.MainWing,
                    Symmetry = true,
                    Origin = new Point3D(0.0, 0.0, 10.0),
                    Sections =
                    [
                        new WingSection(0.0, 200.0, 60.0, AirfoilId: japaneseFoil.Id),
                        new WingSection(500.0, 150.0, 80.0, AirfoilId: japaneseFoil.Id)
                    ]
                },
                new WingPart
                {
                    Name = "水平尾翼",
                    Kind = PartKind.HTail,
                    Role = PartRole.HorizontalTail,
                    Symmetry = true,
                    Origin = new Point3D(0.0, 0.0, 20.0),
                    Sections =
                    [
                        new WingSection(0.0, 100.0, 260.0, AirfoilId: null),
                        new WingSection(150.0, 100.0, 260.0, AirfoilId: null)
                    ]
                },
                new WingPart
                {
                    Name = "垂直尾翼",
                    Kind = PartKind.VTail,
                    Role = PartRole.VerticalTail,
                    Symmetry = false,
                    Origin = new Point3D(0.0, 0.0, 25.0),
                    Sections =
                    [
                        new WingSection(0.0, 100.0, 260.0, AirfoilId: null),
                        new WingSection(120.0, 80.0, 270.0, AirfoilId: null)
                    ]
                }
            ]
        };

        var xflr5Dir = Path.Combine(_tempDir, "ja_xflr5");
        var flow5Dir = Path.Combine(_tempDir, "ja_flow5");

        var preflight = AeroPreflightChecker.Check(project, xflr5Dir);
        Assert.True(preflight.CanExport);
        Assert.Contains(
            preflight.Issues,
            i => i.Severity == PreflightSeverity.Warning && i.Code == "NON_ASCII_NAME_AUTO_SANITIZED");

        var xflr5Result = Xflr5Exporter.ExportPackage(project, xflr5Dir, new Xflr5ExportOptions(IncludeBody: true));
        Assert.NotEmpty(xflr5Result.Warnings);
        Assert.DoesNotContain(File.ReadAllText(xflr5Result.PlaneXmlPath), static c => !char.IsAscii(c));
        foreach (var polarPath in xflr5Result.PolarXmlPaths)
        {
            Assert.DoesNotContain(Path.GetFileName(polarPath), static c => !char.IsAscii(c));
            Assert.DoesNotContain(File.ReadAllText(polarPath), static c => !char.IsAscii(c));
        }

        foreach (var datPath in xflr5Result.AirfoilDatPaths)
        {
            Assert.DoesNotContain(Path.GetFileName(datPath), static c => !char.IsAscii(c));
            Assert.DoesNotContain(File.ReadAllText(datPath), static c => !char.IsAscii(c));
        }

        var flow5Result = Flow5Exporter.ExportDesign(project, flow5Dir);
        Assert.NotEmpty(flow5Result.Warnings);
        Assert.DoesNotContain(File.ReadAllText(flow5Result.DesignYamlPath), static c => !char.IsAscii(c));
        foreach (var datPath in flow5Result.AirfoilDatPaths)
        {
            Assert.DoesNotContain(Path.GetFileName(datPath), static c => !char.IsAscii(c));
            Assert.DoesNotContain(File.ReadAllText(datPath), static c => !char.IsAscii(c));
        }

        Assert.Equal("試作機", project.Name);
        Assert.Equal("胴体", project.Parts[0].Name);
        Assert.Equal("主翼", project.Parts[1].Name);
        Assert.Equal("水平尾翼", project.Parts[2].Name);
        Assert.Equal("垂直尾翼", project.Parts[3].Name);
        Assert.Equal("主翼用翼型", project.Airfoils[0].Name);
    }

    [Fact]
    public void AeroPreflightChecker_DuplicateRoundedReynolds_EmitsWarning()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var project = CreateTwoTailProject("ReCollision", airfoil, hTailZ: 0.0, vTailZ: 10.0);
        var outDir = Path.Combine(_tempDir, "re_collision");

        var result = AeroPreflightChecker.Check(project, outDir, [28_000.0, 31_000.0]);

        Assert.True(result.CanExport);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(PreflightSeverity.Warning, issue.Severity);
        Assert.Equal("DUPLICATE_ROUNDED_RE", issue.Code);
        Assert.Contains("Re0.03", issue.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AeroPreflightChecker_TailZOverlap_EmitsWarning()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var project = CreateTwoTailProject("TailOverlap", airfoil, hTailZ: 15.0, vTailZ: 15.0);
        var outDir = Path.Combine(_tempDir, "tail_overlap");

        var result = AeroPreflightChecker.Check(project, outDir);

        Assert.True(result.CanExport);
        var issue = Assert.Single(result.Issues);
        Assert.Equal(PreflightSeverity.Warning, issue.Severity);
        Assert.Equal("TAIL_Z_OVERLAP", issue.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Xflr5Exporter_ExportsValidXmlsAndDat_WithRootYZeroAndSynchronizedBodyFlags(bool includeBody)
    {
        var airfoil = CreateNaca0012Airfoil("AG25_Custom");
        var fuselage = new FuselagePart
        {
            Name = "Fuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Origin = Point3D.Zero,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 20.0, 12.0, 12.0),
                new FuselageStation(200.0, SectionPresetKind.Ellipse, 60.0, 30.0, 30.0),
                new FuselageStation(600.0, SectionPresetKind.Ellipse, 20.0, 12.0, 12.0)
            ]
        };

        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(120.0, 0.0, 10.0),
            Sections =
            [
                new WingSection(40.0, 220.0, 0.0, DihedralDeg: 4.0, AirfoilId: airfoil.Id),
                new WingSection(500.0, 140.0, 20.0, DihedralDeg: 4.0, AirfoilId: airfoil.Id)
            ]
        };

        var hTail = new WingPart
        {
            Name = "HTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(550.0, 0.0, 5.0),
            Sections =
            [
                new WingSection(0.0, 100.0, 0.0, AirfoilId: airfoil.Id),
                new WingSection(170.0, 60.0, 10.0, AirfoilId: airfoil.Id)
            ]
        };

        var vTail = new WingPart
        {
            Name = "VTail",
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = false,
            Origin = new Point3D(550.0, 0.0, 15.0),
            Sections =
            [
                new WingSection(0.0, 110.0, 0.0, AirfoilId: airfoil.Id),
                new WingSection(120.0, 60.0, 15.0, AirfoilId: airfoil.Id)
            ]
        };

        var project = PlaneProject.CreateNew("Xflr5TestPlane") with
        {
            Airfoils = [airfoil],
            Parts = [fuselage, mainWing, hTail, vTail]
        };

        var exportDir = Path.Combine(_tempDir, $"xflr5_body_{includeBody}");
        var result = Xflr5Exporter.ExportPackage(
            project,
            exportDir,
            new Xflr5ExportOptions(
                IncludeBody: includeBody,
                TotalMassKg: 0.2,
                CogM: [0.18, 0.0, 0.01],
                InertiaKgM2: [0.002, 0.004, 0.005, 0.0001]));

        Assert.True(File.Exists(result.PlaneXmlPath));
        Assert.Equal("plane.xml", Path.GetFileName(result.PlaneXmlPath));
        Assert.Equal(3, result.PolarXmlPaths.Count);
        Assert.Contains(result.PolarXmlPaths, p => Path.GetFileName(p) == "polar_T1.xml");
        Assert.Contains(result.PolarXmlPaths, p => Path.GetFileName(p) == "polar_T2.xml");
        Assert.Contains(result.PolarXmlPaths, p => Path.GetFileName(p) == "polar_T7.xml");
        Assert.Single(result.AirfoilDatPaths);
        Assert.True(File.Exists(result.AirfoilDatPaths[0]));

        var planeDoc = XDocument.Load(result.PlaneXmlPath);
        var planeElem = planeDoc.Root!.Element("Plane")!;
        var expectedHasBody = includeBody ? "true" : "false";
        var expectedIgnoreBody = includeBody ? "false" : "true";

        Assert.Equal(expectedHasBody, planeElem.Element("has_body")!.Value);
        if (includeBody)
        {
            Assert.NotNull(planeElem.Element("body"));
        }
        else
        {
            Assert.Null(planeElem.Element("body"));
        }

        var mainWingElem = planeElem.Elements("wing").First(w => w.Element("Type")!.Value == "MAINWING");
        var sections = mainWingElem.Element("Sections")!.Elements("Section").ToList();
        Assert.Equal(3, sections.Count);

        var firstY = double.Parse(sections[0].Element("y_position")!.Value, CultureInfo.InvariantCulture);
        var secondY = double.Parse(sections[1].Element("y_position")!.Value, CultureInfo.InvariantCulture);
        Assert.Equal(0.0, firstY, precision: 6);
        Assert.Equal(0.04, secondY, precision: 6);

        var datFirstLine = File.ReadLines(result.AirfoilDatPaths[0]).First();
        foreach (var sec in sections)
        {
            Assert.Equal(datFirstLine, sec.Element("Left_Side_FoilName")!.Value);
            Assert.Equal(datFirstLine, sec.Element("Right_Side_FoilName")!.Value);
        }

        foreach (var polarPath in result.PolarXmlPaths)
        {
            Assert.True(File.Exists(polarPath));
            var polarDoc = XDocument.Load(polarPath);
            var polarElem = polarDoc.Root!.Element("Polar")!;
            Assert.Equal(expectedIgnoreBody, polarElem.Element("Ignore_Body_Panels")!.Value);
        }
    }

    [Fact]
    public void Flow5Exporter_ExportsDesignYamlAndAirfoils_WithSchemaSiUnitsWingTailAndAirfoils()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(100.0, 0.0, 20.0),
            Sections =
            [
                new WingSection(0.0, 220.0, 0.0, DihedralDeg: 5.0, IncidenceDeg: 2.0, AirfoilId: airfoil.Id),
                new WingSection(500.0, 140.0, 20.0, DihedralDeg: 5.0, IncidenceDeg: 2.0, WashoutDeg: 1.5, AirfoilId: airfoil.Id)
            ]
        };

        var hTail = new WingPart
        {
            Name = "HTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(550.0, 0.0, 5.0),
            Sections =
            [
                new WingSection(0.0, 100.0, 0.0, AirfoilId: airfoil.Id),
                new WingSection(170.0, 60.0, 10.0, AirfoilId: airfoil.Id)
            ]
        };

        var vTail = new WingPart
        {
            Name = "VTail",
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = false,
            Origin = new Point3D(550.0, 0.0, 15.0),
            Sections =
            [
                new WingSection(0.0, 110.0, 0.0, AirfoilId: airfoil.Id),
                new WingSection(120.0, 60.0, 15.0, AirfoilId: airfoil.Id)
            ]
        };

        var project = PlaneProject.CreateNew("Flow5TestPlane") with
        {
            Airfoils = [airfoil],
            Parts = [mainWing, hTail, vTail]
        };

        var exportDir = Path.Combine(_tempDir, "flow5_export");
        var result = Flow5Exporter.ExportDesign(
            project,
            exportDir,
            new Flow5ExportOptions(
                DensityKgM3: 1.205,
                ViscosityM2S: 1.512e-5,
                CruiseSpeedMs: 4.1,
                TotalMassKg: 0.22,
                CogM: [0.16, 0.0, 0.01],
                PolarReynolds: [35_000.0, 55_000.0]));

        Assert.True(File.Exists(result.DesignYamlPath));
        Assert.Equal("design.yaml", Path.GetFileName(result.DesignYamlPath));
        Assert.Single(result.AirfoilDatPaths);
        Assert.True(File.Exists(result.AirfoilDatPaths[0]));
        Assert.Equal("airfoils", Path.GetFileName(Path.GetDirectoryName(result.AirfoilDatPaths[0])!));

        var yaml = File.ReadAllText(result.DesignYamlPath);
        Assert.Contains("schema: flow5ctl/design/1", yaml, StringComparison.Ordinal);
        Assert.Contains("units:\n  length: m\n  mass: kg\n  speed: m/s\n  angle: deg", yaml, StringComparison.Ordinal);
        Assert.Contains("total: 0.22", yaml, StringComparison.Ordinal);
        Assert.Contains("airfoils:", yaml, StringComparison.Ordinal);
        Assert.Contains("source: file:airfoils/NACA0012.dat", yaml, StringComparison.Ordinal);
        Assert.Contains("wing:", yaml, StringComparison.Ordinal);
        Assert.Contains("position: [0.1, 0.0, 0.02]", yaml, StringComparison.Ordinal);
        Assert.Contains("chord: 0.22", yaml, StringComparison.Ordinal);
        Assert.Contains("y: 0.5", yaml, StringComparison.Ordinal);
        Assert.Contains("tail:\n  type: conventional", yaml, StringComparison.Ordinal);
        Assert.Contains("elevator:", yaml, StringComparison.Ordinal);
        Assert.Contains("fin:", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void WeightAndInertiaCalculator_CenterlineVTailWithSymmetryTrue_CountsSingleSurfaceOnly()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");

        static PlaneProject BuildVTailProject(AirfoilData foil, bool symmetry) =>
            PlaneProject.CreateNew($"VTailSym_{symmetry}") with
            {
                Airfoils = [foil],
                Parts =
                [
                    new WingPart
                    {
                        Name = "CenterVTail",
                        Kind = PartKind.VTail,
                        Role = PartRole.VerticalTail,
                        Symmetry = symmetry,
                        Origin = new Point3D(500.0, 0.0, 10.0),
                        Sections =
                        [
                            new WingSection(0.0, 120.0, 0.0, AirfoilId: foil.Id),
                            new WingSection(130.0, 65.0, 15.0, AirfoilId: foil.Id)
                        ]
                    }
                ]
            };

        var options = new WeightCalculationOptions(UseStandardElectronicsPresets: false);
        var symTrueResult = WeightAndInertiaCalculator.Calculate(BuildVTailProject(airfoil, symmetry: true), options);
        var symFalseResult = WeightAndInertiaCalculator.Calculate(BuildVTailProject(airfoil, symmetry: false), options);

        Assert.Equal(symFalseResult.WingFoamMassGrams, symTrueResult.WingFoamMassGrams, precision: 12);
        Assert.Equal(symFalseResult.Rows[0].VolumeCm3!.Value, symTrueResult.Rows[0].VolumeCm3!.Value, precision: 12);
        Assert.Contains(symTrueResult.Warnings, w => w.Contains("1 枚分のみ計上", StringComparison.Ordinal));
    }

    [Fact]
    public void WeightAndInertiaCalculator_HollowFuselage_UpdatesRadiusOfGyrationAndIxx()
    {
        static PlaneProject BuildFuselageProject(IReadOnlyList<HollowZone> hollowZones) =>
            PlaneProject.CreateNew("FuselageInertia") with
            {
                Parts =
                [
                    new FuselagePart
                    {
                        Name = "Fuselage",
                        Kind = PartKind.Fuselage,
                        Role = PartRole.Fuselage,
                        Stations =
                        [
                            new FuselageStation(0.0, SectionPresetKind.Ellipse, 100.0, 60.0, 60.0),
                            new FuselageStation(400.0, SectionPresetKind.Ellipse, 100.0, 60.0, 60.0)
                        ],
                        HollowZones = hollowZones
                    }
                ],
                WeightSettings = new WeightSettings(FoamDensityGPerCm3: 0.015)
            };

        var options = new WeightCalculationOptions(UseStandardElectronicsPresets: false);
        var solidResult = WeightAndInertiaCalculator.Calculate(BuildFuselageProject([]), options);
        var hollowResult = WeightAndInertiaCalculator.Calculate(
            BuildFuselageProject([new HollowZone(40.0, 360.0, WallThicknessMm: 8.0, MinInnerRadiusMm: 2.0)]),
            options);

        Assert.True(hollowResult.FuselageFoamMassGrams < solidResult.FuselageFoamMassGrams);
        Assert.NotEqual(solidResult.InertiaMm2G.Ixx, hollowResult.InertiaMm2G.Ixx);

        // 中空断面は質量が外周寄りに分布するため、単位質量あたりの Ixx (回転半径の2乗) が中実断面より大きくなる
        var solidRgSquared = solidResult.InertiaMm2G.Ixx / solidResult.TotalMassGrams;
        var hollowRgSquared = hollowResult.InertiaMm2G.Ixx / hollowResult.TotalMassGrams;
        Assert.True(
            hollowRgSquared > solidRgSquared,
            $"Expected hollow Rg^2 ({hollowRgSquared:F2}) > solid Rg^2 ({solidRgSquared:F2}).");
    }

    [Fact]
    public void Xflr5Exporter_ExplicitInertia_SetsUsePlaneInertiaFalseAndNegatesIxz()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var project = CreateTwoTailProject("ExplicitInertiaPlane", airfoil, hTailZ: 5.0, vTailZ: 15.0);
        var exportDir = Path.Combine(_tempDir, "xflr5_explicit_inertia");

        var result = Xflr5Exporter.ExportPackage(
            project,
            exportDir,
            new Xflr5ExportOptions(
                IncludeBody: false,
                TotalMassKg: 0.25,
                CogM: [0.18, 0.0, 0.01],
                InertiaKgM2: [0.002, 0.004, 0.005, 0.00035]));

        Assert.Equal(3, result.PolarXmlPaths.Count);
        foreach (var polarPath in result.PolarXmlPaths)
        {
            var polarDoc = XDocument.Load(polarPath);
            var polarElem = polarDoc.Root!.Element("Polar")!;
            Assert.Equal("false", polarElem.Element("Use_Plane_Inertia")!.Value);

            var inertiaElem = polarElem.Element("Inertia_Value")!;
            Assert.Equal("0.00200000", inertiaElem.Element("CoG_Ixx")!.Value);
            Assert.Equal("0.00400000", inertiaElem.Element("CoG_Iyy")!.Value);
            Assert.Equal("0.00500000", inertiaElem.Element("CoG_Izz")!.Value);
            Assert.Equal("-0.00035000", inertiaElem.Element("CoG_Ixz")!.Value);
        }
    }

    [Fact]
    public void Xflr5Exporter_IncludeBodyTrueWithoutFuselage_KeepsHasBodyFalseAndIgnoreBodyPanelsTrue()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var project = CreateTwoTailProject("NoFuselagePlane", airfoil, hTailZ: 5.0, vTailZ: 15.0);
        var exportDir = Path.Combine(_tempDir, "xflr5_no_fuselage");

        var result = Xflr5Exporter.ExportPackage(
            project,
            exportDir,
            new Xflr5ExportOptions(IncludeBody: true));

        var planeDoc = XDocument.Load(result.PlaneXmlPath);
        var planeElem = planeDoc.Root!.Element("Plane")!;
        Assert.Equal("false", planeElem.Element("has_body")!.Value);
        Assert.Null(planeElem.Element("body"));

        foreach (var polarPath in result.PolarXmlPaths)
        {
            var polarDoc = XDocument.Load(polarPath);
            var polarElem = polarDoc.Root!.Element("Polar")!;
            Assert.Equal("true", polarElem.Element("Ignore_Body_Panels")!.Value);
        }

        Assert.Contains(result.Warnings, w => w.Contains("no FuselagePart", StringComparison.Ordinal));
    }

    [Fact]
    public void Flow5Exporter_MassComponentsAndDihedralWing_OutputsComponentsAndDevelopedSpanY()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        const double dihedralDeg = 30.0;

        var mainWing = new WingPart
        {
            Name = "DihedralWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(100.0, 0.0, 20.0),
            Sections =
            [
                new WingSection(0.0, 200.0, 0.0, DihedralDeg: dihedralDeg, AirfoilId: airfoil.Id),
                new WingSection(500.0, 140.0, 20.0, DihedralDeg: dihedralDeg, AirfoilId: airfoil.Id)
            ]
        };

        var project = PlaneProject.CreateNew("Flow5ComponentsAndDihedral") with
        {
            Airfoils = [airfoil],
            Parts = [mainWing]
        };

        var yaml = Flow5Exporter.BuildDesignYaml(
            project,
            new Flow5ExportOptions(
                TotalMassKg: 0.2,
                MassComponents:
                [
                    new Flow5MassComponent("Motor", 0.019, [0.05, 0.0, 0.0]),
                    new Flow5MassComponent("Battery", 0.030, [0.12, 0.0, -0.01])
                ]));

        Assert.Contains("mass:\n  components:\n    - tag: Motor\n      mass: 0.019\n      at: [0.05, 0.0, 0.0]", yaml, StringComparison.Ordinal);
        Assert.Contains("    - tag: Battery\n      mass: 0.03\n      at: [0.12, 0.0, -0.01]", yaml, StringComparison.Ordinal);

        var expectedDevelopedYM = Math.Round(0.5 / Math.Cos(dihedralDeg * Math.PI / 180.0), 6)
            .ToString("0.0#####", CultureInfo.InvariantCulture);
        Assert.Contains($"y: {expectedDevelopedYM}", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void AeroPreflightChecker_NonAsciiPartNameAndDuplicateAirfoilNames_ReportExpectedIssues()
    {
        var foil1 = CreateNaca0012Airfoil("NACA0012");
        var foil2 = CreateNaca0012Airfoil("NACA0012");
        var outDir = Path.Combine(_tempDir, "preflight_parts");

        var nonAsciiPartProject = PlaneProject.CreateNew("ValidProject") with
        {
            Airfoils = [foil1],
            Parts =
            [
                new WingPart
                {
                    Name = "主翼",
                    Kind = PartKind.MainWing,
                    Role = PartRole.MainWing,
                    Symmetry = true,
                    Sections =
                    [
                        new WingSection(0.0, 200.0, 0.0, AirfoilId: foil1.Id),
                        new WingSection(500.0, 140.0, 15.0, AirfoilId: foil1.Id)
                    ]
                }
            ]
        };

        var nonAsciiResult = AeroPreflightChecker.Check(nonAsciiPartProject, outDir);
        Assert.True(nonAsciiResult.CanExport);
        Assert.Contains(
            nonAsciiResult.Issues,
            i => i.Severity == PreflightSeverity.Warning && i.Code == "NON_ASCII_NAME_AUTO_SANITIZED");

        var duplicateFoilProject = CreateTwoTailProject("DuplicateFoilPlane", foil1, hTailZ: 0.0, vTailZ: 10.0) with
        {
            Airfoils = [foil1, foil2]
        };

        var dupResult = AeroPreflightChecker.Check(duplicateFoilProject, outDir);
        Assert.True(dupResult.CanExport);
        var dupIssue = Assert.Single(dupResult.Issues);
        Assert.Equal(PreflightSeverity.Warning, dupIssue.Severity);
        Assert.Equal("DUPLICATE_AIRFOIL_NAME", dupIssue.Code);
    }

    private static PlaneProject CreateTwoTailProject(string name, AirfoilData airfoil, double hTailZ, double vTailZ) =>
        PlaneProject.CreateNew(name) with
        {
            Airfoils = [airfoil],
            Parts =
            [
                new WingPart
                {
                    Name = "MainWing",
                    Kind = PartKind.MainWing,
                    Role = PartRole.MainWing,
                    Symmetry = true,
                    Origin = new Point3D(100.0, 0.0, 0.0),
                    Sections =
                    [
                        new WingSection(0.0, 200.0, 0.0, AirfoilId: airfoil.Id, SpanPanels: 24),
                        new WingSection(500.0, 140.0, 15.0, AirfoilId: airfoil.Id)
                    ]
                },
                new WingPart
                {
                    Name = "HTail",
                    Kind = PartKind.HTail,
                    Role = PartRole.HorizontalTail,
                    Symmetry = true,
                    Origin = new Point3D(550.0, 0.0, hTailZ),
                    Sections =
                    [
                        new WingSection(0.0, 100.0, 0.0, AirfoilId: airfoil.Id),
                        new WingSection(170.0, 60.0, 10.0, AirfoilId: airfoil.Id)
                    ]
                },
                new WingPart
                {
                    Name = "VTail",
                    Kind = PartKind.VTail,
                    Role = PartRole.VerticalTail,
                    Symmetry = false,
                    Origin = new Point3D(550.0, 0.0, vTailZ),
                    Sections =
                    [
                        new WingSection(0.0, 110.0, 0.0, AirfoilId: airfoil.Id),
                        new WingSection(120.0, 60.0, 15.0, AirfoilId: airfoil.Id)
                    ]
                }
            ]
        };

    private static AirfoilData CreateNaca0012Airfoil(string name)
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
            Name: name,
            OriginalFormat: AirfoilFormat.Naca4,
            Points: points,
            TrailingEdgeGap: 0.0);
    }

    [Fact]
    public void WingWithoutAirfoil_UsesWingPlateThicknessForVolumeAndWeight()
    {
        var wing3mm = new WingPart
        {
            Name = "PlateWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(0.0, 200.0, 0.0),
                new WingSection(300.0, 100.0, 20.0)
            ]
        };

        var project3mm = PlaneProject.CreateNew("FlatPlateTest") with
        {
            Parts = [wing3mm]
        };

        var result3mm = WeightAndInertiaCalculator.Calculate(
            project3mm,
            new WeightCalculationOptions(UseStandardElectronicsPresets: false));

        // 片翼面積 = 0.5 * (200 + 100) * 300 = 45,000 mm^2、両翼 = 90,000 mm^2
        // 厚さ 3 mm => 体積 = 270,000 mm^3 = 270 cm^3
        Assert.True(wing3mm.IsFlatPlate);
        Assert.Equal(270.0, result3mm.Rows[0].VolumeCm3!.Value, precision: 6);
        Assert.Equal(270.0 * project3mm.WeightSettings.FoamDensityGPerCm3, result3mm.WingFoamMassGrams, precision: 6);

        var project5mm = PartDimensionEditor.SetWingAirfoilAndPlateThickness(
            project3mm,
            wing3mm.Id,
            airfoilId: null,
            plateThicknessMm: 5.0);

        var result5mm = WeightAndInertiaCalculator.Calculate(
            project5mm,
            new WeightCalculationOptions(UseStandardElectronicsPresets: false));

        // 厚さ 5 mm => 体積 = 450 cm^3
        Assert.Equal(450.0, result5mm.Rows[0].VolumeCm3!.Value, precision: 6);
    }

    [Fact]
    public void TwinEngineTemplates_WingMounted_PushPull_Coaxial_ComputeExpectedMassAndInertia()
    {
        var baseWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(0.0, 160.0, 100.0),
                new WingSection(350.0, 110.0, 120.0)
            ]
        };

        var wingMountedItems = WeightAndInertiaCalculator.CreateTwinEngineElectronicsTemplate(
            PropulsionLayout.TwinWingMounted,
            primaryMotorCgMm: new Point3D(100.0, 150.0, 0.0),
            commonCgMm: new Point3D(160.0, 0.0, 0.0));
        var pushPullItems = WeightAndInertiaCalculator.CreateTwinEngineElectronicsTemplate(
            PropulsionLayout.TwinPushPull,
            primaryMotorCgMm: new Point3D(20.0, 0.0, 0.0),
            secondaryMotorCgMm: new Point3D(420.0, 0.0, 0.0),
            commonCgMm: new Point3D(160.0, 0.0, 0.0));
        var coaxialItems = WeightAndInertiaCalculator.CreateTwinEngineElectronicsTemplate(
            PropulsionLayout.TwinCoaxial,
            primaryMotorCgMm: new Point3D(40.0, 0.0, 0.0),
            coaxialOffsetXMm: 25.0,
            commonCgMm: new Point3D(160.0, 0.0, 0.0));

        var projWing = PlaneProject.CreateNew("TwinWing") with
        {
            Parts = [baseWing],
            WeightSettings = new WeightSettings(PropulsionLayout: PropulsionLayout.TwinWingMounted, CustomItems: wingMountedItems)
        };
        var projPushPull = PlaneProject.CreateNew("TwinPushPull") with
        {
            Parts = [baseWing],
            WeightSettings = new WeightSettings(PropulsionLayout: PropulsionLayout.TwinPushPull, CustomItems: pushPullItems)
        };
        var projCoaxial = PlaneProject.CreateNew("TwinCoaxial") with
        {
            Parts = [baseWing],
            WeightSettings = new WeightSettings(PropulsionLayout: PropulsionLayout.TwinCoaxial, CustomItems: coaxialItems)
        };

        var rWing = WeightAndInertiaCalculator.Calculate(projWing);
        var rPushPull = WeightAndInertiaCalculator.Calculate(projPushPull);
        var rCoaxial = WeightAndInertiaCalculator.Calculate(projCoaxial);

        Assert.Equal(rWing.ElectronicsMassGrams, rPushPull.ElectronicsMassGrams, precision: 6);
        Assert.Equal(rWing.ElectronicsMassGrams, rCoaxial.ElectronicsMassGrams, precision: 6);
        Assert.False(rWing.StandardElectronicsApplied);
        Assert.Equal(0.0, rWing.CenterOfGravityMm.Y, precision: 6);
        Assert.True(rWing.InertiaMm2G.Ixx > rCoaxial.InertiaMm2G.Ixx);
        Assert.True(rWing.InertiaMm2G.Izz > rCoaxial.InertiaMm2G.Izz);
        Assert.True(rPushPull.InertiaMm2G.Iyy > rCoaxial.InertiaMm2G.Iyy);
        Assert.True(rCoaxial.CenterOfGravityMm.X < rPushPull.CenterOfGravityMm.X);

        // PropulsionLayout だけ双発指定かつ未入力でも標準単発目安表は適用せず警告
        var projNoItems = PlaneProject.CreateNew("TwinNoItems") with
        {
            Parts = [baseWing],
            WeightSettings = new WeightSettings(PropulsionLayout: PropulsionLayout.TwinCoaxial)
        };
        var rNoItems = WeightAndInertiaCalculator.Calculate(projNoItems);
        Assert.False(rNoItems.StandardElectronicsApplied);
        Assert.Contains(rNoItems.Warnings, w => w.Contains("双発以上", StringComparison.Ordinal));
    }

    [Fact]
    public void SymmetricNacelleOrBoom_DoublesMassAndCentersY()
    {
        var singleBoom = new FuselagePart
        {
            Name = "SingleBoom",
            Kind = PartKind.Fuselage,
            Role = PartRole.Auxiliary,
            Symmetry = false,
            Origin = new Point3D(100.0, 150.0, 0.0),
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Circle, 24.0, 12.0, 12.0),
                new FuselageStation(200.0, SectionPresetKind.Circle, 24.0, 12.0, 12.0)
            ]
        };
        var symBoom = singleBoom with { Name = "TwinBoom", Symmetry = true };

        var rSingle = WeightAndInertiaCalculator.Calculate(
            PlaneProject.CreateNew("SingleBoom") with { Parts = [singleBoom] },
            new WeightCalculationOptions(UseStandardElectronicsPresets: false));
        var rSym = WeightAndInertiaCalculator.Calculate(
            PlaneProject.CreateNew("SymBoom") with { Parts = [symBoom] },
            new WeightCalculationOptions(UseStandardElectronicsPresets: false));

        var symRow = Assert.Single(rSym.Rows);
        Assert.Equal(2, symRow.Quantity);
        Assert.Equal(rSingle.FuselageFoamMassGrams * 2.0, rSym.FuselageFoamMassGrams, precision: 6);
        Assert.Equal(0.0, rSym.CenterOfGravityMm.Y, precision: 6);
        Assert.True(rSym.InertiaMm2G.Ixx > rSingle.InertiaMm2G.Ixx);
        Assert.True(rSym.InertiaMm2G.Izz > rSingle.InertiaMm2G.Izz);
    }

    [Fact]
    public void SingleMotorPusher_ComputesRearwardCgAndExportsThreeView()
    {
        var fuselage = new FuselagePart
        {
            Name = "PusherFuse",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 36.0, 20.0, 16.0),
                new FuselageStation(180.0, SectionPresetKind.RoundedRectangle, 60.0, 32.0, 24.0, CornerRadiusMm: 5.0),
                new FuselageStation(420.0, SectionPresetKind.Ellipse, 24.0, 16.0, 12.0)
            ]
        };
        var wing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 22.0),
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(0.0, 150.0, 140.0),
                new WingSection(320.0, 100.0, 160.0)
            ]
        };
        var hTail = new WingPart
        {
            Name = "HTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(370.0, 0.0, 10.0),
            PlateThicknessMm = 3.0,
            Sections = [new WingSection(0.0, 65.0, 0.0), new WingSection(110.0, 45.0, 10.0)]
        };

        var tractorItems = WeightAndInertiaCalculator.CreateSingleEngineElectronicsTemplate(
            motorCgMm: new Point3D(10.0, 0.0, 0.0),
            fuselageCgMm: new Point3D(160.0, 0.0, 0.0));
        var pusherItems = WeightAndInertiaCalculator.CreateSingleEngineElectronicsTemplate(
            motorCgMm: new Point3D(410.0, 0.0, 10.0),
            fuselageCgMm: new Point3D(160.0, 0.0, 0.0));

        var projTractor = PlaneProject.CreateNew("Tractor") with
        {
            Parts = [fuselage, wing, hTail],
            WeightSettings = new WeightSettings(PropulsionLayout: PropulsionLayout.Single, CustomItems: tractorItems)
        };
        var projPusher = PlaneProject.CreateNew("Pusher") with
        {
            Parts = [fuselage, wing, hTail],
            WeightSettings = new WeightSettings(PropulsionLayout: PropulsionLayout.Single, CustomItems: pusherItems)
        };

        var rTractor = WeightAndInertiaCalculator.Calculate(projTractor);
        var rPusher = WeightAndInertiaCalculator.Calculate(projPusher);
        Assert.True(rPusher.CenterOfGravityMm.X > rTractor.CenterOfGravityMm.X);

        var aero = AerodynamicsCalculator.CalculateFromProject(projPusher, new ProjectAeroOptions(AircraftMassKg: rPusher.Si.TotalMassKg));
        Assert.True(aero.Exact.AerodynamicCenter25XMm > 140.0);

        var pdf = ThreeViewPdfExporter.Build(projPusher);
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(pdf.PdfBytes, out var err), err);
    }

    [Fact]
    public void TwinBoomOnly_TwoUnderWingMotors_ComputesWeightAeroAndThreeView()
    {
        var booms = new FuselagePart
        {
            Name = "TwinBoom",
            Kind = PartKind.Fuselage,
            Role = PartRole.Auxiliary,
            Symmetry = true,
            Origin = new Point3D(120.0, 150.0, 0.0),
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Circle, 24.0, 12.0, 12.0),
                new FuselageStation(340.0, SectionPresetKind.Circle, 18.0, 9.0, 9.0)
            ]
        };
        var wing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 18.0),
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(0.0, 170.0, 80.0),
                new WingSection(420.0, 120.0, 100.0)
            ]
        };
        var hTail = new WingPart
        {
            Name = "HTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(420.0, 0.0, 20.0),
            PlateThicknessMm = 3.0,
            Sections = [new WingSection(0.0, 75.0, 0.0), new WingSection(150.0, 75.0, 0.0)]
        };
        var vTail = new WingPart
        {
            Name = "VTailBoom",
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = true,
            Origin = new Point3D(420.0, 150.0, 0.0),
            PlateThicknessMm = 3.0,
            Sections = [new WingSection(0.0, 80.0, 0.0), new WingSection(90.0, 50.0, 15.0)]
        };

        var items = WeightAndInertiaCalculator.CreateTwinEngineElectronicsTemplate(
            PropulsionLayout.TwinWingMounted,
            primaryMotorCgMm: new Point3D(75.0, 120.0, -18.0),
            commonCgMm: new Point3D(140.0, 0.0, 10.0));

        var project = PlaneProject.CreateNew("TwinBoomUnderWing") with
        {
            Parts = [booms, wing, hTail, vTail],
            WeightSettings = new WeightSettings(
                IsMultiEngine: true,
                PropulsionLayout: PropulsionLayout.TwinWingMounted,
                CustomItems: items)
        };

        var weight = WeightAndInertiaCalculator.Calculate(project);
        Assert.Equal(2, weight.Rows.First(r => r.Name == "TwinBoom").Quantity);
        Assert.Equal(0.0, weight.CenterOfGravityMm.Y, precision: 6);
        Assert.True(weight.TotalMassGrams > 100.0);

        var aero = AerodynamicsCalculator.CalculateFromProject(project, new ProjectAeroOptions(AircraftMassKg: weight.Si.TotalMassKg));
        Assert.True(aero.Exact.AerodynamicCenter25XMm > 80.0);

        var pdf = ThreeViewPdfExporter.Build(project, new ThreeViewPdfOptions(ShowAerodynamicCenter: true));
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(pdf.PdfBytes, out var err), err);
        var page = Assert.Single(PdfStreamCoordinateExtractor.Extract(pdf.PdfBytes));
        Assert.Contains(page.Texts, t => t.Contains("AC X=", StringComparison.Ordinal));
    }

    [Fact]
    public void TwinVTail_HTailOnSingleFuselage_ComputesDoubleFinAeroWeightAndMirroredThreeView()
    {
        var fuselage = new FuselagePart
        {
            Name = "Fuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Symmetry = true,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 36.0, 20.0, 16.0),
                new FuselageStation(180.0, SectionPresetKind.RoundedRectangle, 60.0, 32.0, 24.0, CornerRadiusMm: 5.0),
                new FuselageStation(420.0, SectionPresetKind.Ellipse, 24.0, 16.0, 12.0)
            ]
        };
        var wing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 22.0),
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(0.0, 160.0, 100.0),
                new WingSection(350.0, 110.0, 120.0)
            ]
        };
        var hTail = new WingPart
        {
            Name = "HTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(370.0, 0.0, 10.0),
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(0.0, 75.0, 0.0),
                new WingSection(120.0, 75.0, 0.0)
            ]
        };
        var singleFin = new WingPart
        {
            Name = "VTail",
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = false,
            Origin = new Point3D(370.0, 120.0, 10.0),
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(0.0, 80.0, 0.0),
                new WingSection(100.0, 50.0, 20.0)
            ]
        };
        var twinFin = singleFin with { Symmetry = true };

        var projSingle = PlaneProject.CreateNew("SingleFinOffset") with
        {
            Parts = [fuselage, wing, hTail, singleFin]
        };
        var projTwin = PlaneProject.CreateNew("TwinVTailHTailSample") with
        {
            Parts = [fuselage, wing, hTail, twinFin]
        };

        var wSingle = WeightAndInertiaCalculator.Calculate(projSingle, new WeightCalculationOptions(UseStandardElectronicsPresets: false));
        var wTwin = WeightAndInertiaCalculator.Calculate(projTwin, new WeightCalculationOptions(UseStandardElectronicsPresets: false));

        var singleFinMass = wSingle.Rows.First(r => r.Name == "VTail").SubtotalGrams;
        var twinFinMass = wTwin.Rows.First(r => r.Name == "VTail").SubtotalGrams;
        Assert.Equal(singleFinMass * 2.0, twinFinMass, precision: 6);
        Assert.Equal(0.0, wTwin.CenterOfGravityMm.Y, precision: 6);
        Assert.True(wTwin.InertiaMm2G.Ixx > wSingle.InertiaMm2G.Ixx);
        Assert.True(wTwin.InertiaMm2G.Izz > wSingle.InertiaMm2G.Izz);

        var aSingle = AerodynamicsCalculator.CalculateFromProject(projSingle, new ProjectAeroOptions(AircraftMassKg: wSingle.Si.TotalMassKg));
        var aTwin = AerodynamicsCalculator.CalculateFromProject(projTwin, new ProjectAeroOptions(AircraftMassKg: wTwin.Si.TotalMassKg));
        Assert.Equal(aSingle.Exact.VTailAreaM2 * 2.0, aTwin.Exact.VTailAreaM2, precision: 6);
        Assert.Equal(aSingle.Exact.VTailVolumeCoeffCv * 2.0, aTwin.Exact.VTailVolumeCoeffCv, precision: 6);

        var pdfSingle = ThreeViewPdfExporter.Build(projSingle, new ThreeViewPdfOptions(ShowAerodynamicCenter: true));
        var pdfTwin = ThreeViewPdfExporter.Build(projTwin, new ThreeViewPdfOptions(ShowAerodynamicCenter: true));
        Assert.True(PdfStreamCoordinateExtractor.VerifyXrefTable(pdfTwin.PdfBytes, out var err), err);

        var singlePage = Assert.Single(PdfStreamCoordinateExtractor.Extract(pdfSingle.PdfBytes));
        var twinPage = Assert.Single(PdfStreamCoordinateExtractor.Extract(pdfTwin.PdfBytes));
        Assert.Contains(twinPage.Texts, t => t.Contains("AC X=", StringComparison.Ordinal));
        // 双尾翼ミラー分だけ線分が増え、中心線に対して左右対称に配置される
        Assert.True(twinPage.Segments.Count > singlePage.Segments.Count);
    }

    [Fact]
    public void XfoilExporter_FormatSeligDat_StripsClosingDuplicatePointOnOpenTrailingEdge()
    {
        var openTeDat = string.Join('\n',
            "OpenTE",
            "1.000000 0.002000",
            "0.500000 0.050000",
            "0.000000 0.000000",
            "0.500000 -0.050000",
            "1.000000 -0.002000");

        var parsed = AirfoilParser.ParseDat(openTeDat, "OpenTE");
        // AirfoilData.Points は CAD/PDF 用に始点が末尾へ複製されて閉ループになっている
        Assert.Equal(6, parsed.Airfoil.Points.Count);
        Assert.True(parsed.Airfoil.Points[^1].DistanceTo(parsed.Airfoil.Points[0]) <= 1e-9);

        var formatted = XfoilExporter.FormatSeligDat(parsed.Airfoil);
        var lines = formatted.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // ヘッダ 1 行 + 座標 5 行（末尾の閉鎖重複 1 行は除去される）
        Assert.Equal(6, lines.Length);
        Assert.Equal("OpenTE", lines[0]);
        Assert.Equal("1.000000 0.002000", lines[1]);
        Assert.Equal("1.000000 -0.002000", lines[^1]);
    }

    [Fact]
    public void XfoilExporter_FormatSeligDat_PreservesClosedTrailingEdgeEndpoint()
    {
        var foil = Naca4Generator.Generate("0005");
        var formatted = XfoilExporter.FormatSeligDat(foil);
        var lines = formatted.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(foil.Points.Count + 1, lines.Length);
        Assert.Equal("1.000000 0.000000", lines[1]);
        Assert.Equal("1.000000 0.000000", lines[^1]);
    }

    [Fact]
    public void EquivalentInertiaPointMasses_RoundsTinyFloatingPointNoiseToZero()
    {
        var pms = EquivalentInertiaPointMasses.Build(
            totalMassKg: 0.1511,
            cogM: [0.10355, 2.915304e-18, 0.021094],
            ixxKgM2: 0.00452825,
            iyyKgM2: 0.00533435,
            izzKgM2: 0.00925996,
            ixzSumDxDzKgM2: 0.00041524);

        var xzMasses = pms.Where(static p => p.Tag.StartsWith("Inertia_XZ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(4, xzMasses.Length);
        Assert.All(xzMasses, static p => Assert.Equal(0.0, p.Ym));
    }

    [Fact]
    public void Xflr5Exporter_UsesDevelopedSpanForPlanformRefDim_AndCosineSpanDistribution()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(80.0, 0.0, 25.0),
            Sections =
            [
                new WingSection(0.0, 270.0, 0.0, DihedralDeg: 0.0, AirfoilId: airfoil.Id, SpanPanels: 4),
                new WingSection(30.0, 270.0, 0.0, DihedralDeg: 12.0, AirfoilId: airfoil.Id, SpanPanels: 36),
                new WingSection(670.0, 220.0, 0.0, DihedralDeg: 12.0, AirfoilId: airfoil.Id)
            ]
        };
        var project = PlaneProject.CreateNew("PlanformRefTest") with
        {
            Airfoils = [airfoil],
            Parts = [mainWing]
        };

        var outDir = Path.Combine(_tempDir, "planform_ref_xflr5");
        var res = Xflr5Exporter.ExportPackage(project, outDir);
        var planeDoc = XDocument.Load(res.PlaneXmlPath);
        var yDists = planeDoc.Descendants("y_panel_distribution").Select(static e => e.Value).ToArray();
        Assert.NotEmpty(yDists);
        Assert.All(yDists, static d => Assert.Equal("COSINE", d));

        var polarDoc = XDocument.Load(res.PolarXmlPaths.First());
        var refDims = polarDoc.Descendants("Reference_Dimensions").Single().Value;
        var refSpan = double.Parse(polarDoc.Descendants("Reference_Span_Length").Single().Value, CultureInfo.InvariantCulture);
        Assert.Equal("PLANFORMREFDIM", refDims);
        var expectedDevelopedSpan = 2.0 * (0.03 + 0.64 / Math.Cos(12.0 * Math.PI / 180.0));
        Assert.Equal(expectedDevelopedSpan, refSpan, precision: 5);
    }

    [Fact]
    public void Exporters_NormalizeRootXOffsetIntoPositionX_PreservingWorldCoordinates()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 25.0),
            Sections =
            [
                new WingSection(0.0, 270.0, 80.0, AirfoilId: airfoil.Id, SpanPanels: 24),
                new WingSection(680.0, 220.0, 100.0, AirfoilId: airfoil.Id)
            ]
        };
        var hTail = new WingPart
        {
            Name = "HTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(0.0, 0.0, 30.0),
            Sections =
            [
                new WingSection(0.0, 130.0, 590.0, AirfoilId: airfoil.Id),
                new WingSection(170.0, 130.0, 590.0, AirfoilId: airfoil.Id)
            ]
        };
        var project = PlaneProject.CreateNew("OffsetNormTest") with
        {
            Airfoils = [airfoil],
            Parts = [mainWing, hTail]
        };

        var xflrDir = Path.Combine(_tempDir, "offset_norm_xflr5");
        var xflrResult = Xflr5Exporter.ExportPackage(project, xflrDir);
        var planeDoc = XDocument.Load(xflrResult.PlaneXmlPath);
        var wings = planeDoc.Root!.Element("Plane")!.Elements("wing").ToArray();

        var xmlMain = wings.Single(w => w.Element("Name")!.Value == "MainWing");
        Assert.StartsWith("0.080000,", xmlMain.Element("Position")!.Value, StringComparison.Ordinal);
        var xmlMainSecs = xmlMain.Element("Sections")!.Elements("Section").ToArray();
        Assert.Equal("0.000000", xmlMainSecs[0].Element("xOffset")!.Value);
        Assert.Equal("0.020000", xmlMainSecs[1].Element("xOffset")!.Value);

        var xmlHTail = wings.Single(w => w.Element("Name")!.Value == "HTail");
        Assert.StartsWith("0.590000,", xmlHTail.Element("Position")!.Value, StringComparison.Ordinal);
        var xmlHTailSecs = xmlHTail.Element("Sections")!.Elements("Section").ToArray();
        Assert.Equal("0.000000", xmlHTailSecs[0].Element("xOffset")!.Value);
        Assert.Equal("0.000000", xmlHTailSecs[1].Element("xOffset")!.Value);

        var yaml = Flow5Exporter.BuildDesignYaml(project);
        Assert.Contains("position: [0.08, 0.0, 0.025]", yaml, StringComparison.Ordinal);
        Assert.Contains("position: [0.59, 0.0, 0.03]", yaml, StringComparison.Ordinal);
        Assert.Contains("offset: 0.02", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("offset: 0.08", yaml, StringComparison.Ordinal);
        Assert.DoesNotContain("offset: 0.59", yaml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-0.00041524)]
    [InlineData(0.00041524)]
    public void EquivalentInertiaPointMasses_ReproducesMassCgAndFullInertiaTensor(double ixzSumDxDz)
    {
        const double totalMass = 0.1511;
        double[] cog = [0.10355, 0.0, 0.021094];
        const double ixx = 0.00452825;
        const double iyy = 0.00533435;
        const double izz = 0.00925996;

        var pms = EquivalentInertiaPointMasses.Build(totalMass, cog, ixx, iyy, izz, ixzSumDxDz);
        Assert.Equal(6, pms.Count);

        var sumM = pms.Sum(static p => p.MassKg);
        var cgX = pms.Sum(static p => p.MassKg * p.Xm) / sumM;
        var cgY = pms.Sum(static p => p.MassKg * p.Ym) / sumM;
        var cgZ = pms.Sum(static p => p.MassKg * p.Zm) / sumM;

        Assert.Equal(totalMass, sumM, precision: 10);
        Assert.Equal(cog[0], cgX, precision: 10);
        Assert.Equal(cog[1], cgY, precision: 10);
        Assert.Equal(cog[2], cgZ, precision: 10);

        double recIxx = 0, recIyy = 0, recIzz = 0, recIxz = 0;
        foreach (var p in pms)
        {
            var dx = p.Xm - cgX;
            var dy = p.Ym - cgY;
            var dz = p.Zm - cgZ;
            recIxx += p.MassKg * (dy * dy + dz * dz);
            recIyy += p.MassKg * (dx * dx + dz * dz);
            recIzz += p.MassKg * (dx * dx + dy * dy);
            recIxz += p.MassKg * dx * dz;
        }

        Assert.InRange(Math.Abs(recIxx - ixx), 0.0, 1e-10);
        Assert.InRange(Math.Abs(recIyy - iyy), 0.0, 1e-10);
        Assert.InRange(Math.Abs(recIzz - izz), 0.0, 1e-10);
        Assert.InRange(Math.Abs(recIxz - ixzSumDxDz), 0.0, 1e-10);

        // XFLR5 plane.xml にも 6 質点が出力され、flow5 design.yaml にも components として出力される
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var project = CreateTwoTailProject("InertiaExport", airfoil, hTailZ: 0.0, vTailZ: 10.0);
        var xflrDir = Path.Combine(_tempDir, $"inertia_xflr5_{(ixzSumDxDz < 0 ? "neg" : "pos")}");
        var xflrRes = Xflr5Exporter.ExportPackage(
            project,
            xflrDir,
            new Xflr5ExportOptions(TotalMassKg: totalMass, CogM: cog, InertiaKgM2: [ixx, iyy, izz, ixzSumDxDz]));
        var planeDoc = XDocument.Load(xflrRes.PlaneXmlPath);
        var xmlPms = planeDoc.Root!.Element("Plane")!.Element("Inertia")!.Elements("Point_Mass").ToArray();
        Assert.Equal(6, xmlPms.Length);

        var yaml = Flow5Exporter.BuildDesignYaml(
            project,
            new Flow5ExportOptions(TotalMassKg: totalMass, CogM: cog, InertiaKgM2: [ixx, iyy, izz, ixzSumDxDz]));
        Assert.Contains("components:", yaml, StringComparison.Ordinal);
        Assert.Contains("Inertia_XZ1_P", yaml, StringComparison.Ordinal);
    }

    [Fact]
    public void Flow5Exporter_AutoGeneratesCollisionFreeReList_AndWarnsOnReRoundingCollision()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var project = CreateTwoTailProject("AutoReTest", airfoil, hTailZ: 0.0, vTailZ: 10.0);

        // CreateTwoTailProject の最小翼弦は 0.06 m。V=2.7 m/s では minRe≈10,757 < 20,000 なので 10000.0 を含む。
        var autoLowReYaml = Flow5Exporter.BuildDesignYaml(
            project,
            new Flow5ExportOptions(CruiseSpeedMs: 2.7, ViscosityM2S: 1.506045e-5, PolarReynolds: null));
        Assert.Contains("reynolds: [", autoLowReYaml, StringComparison.Ordinal);
        Assert.Contains("10000.0", autoLowReYaml, StringComparison.Ordinal);
        Assert.Contains("20000.0", autoLowReYaml, StringComparison.Ordinal);
        Assert.Contains("100000.0", autoLowReYaml, StringComparison.Ordinal);

        // V=5.5 m/s では minRe≈21,912 >= 20,000 なので極低 Re の 10000.0 を含めない。
        var autoYaml = Flow5Exporter.BuildDesignYaml(
            project,
            new Flow5ExportOptions(CruiseSpeedMs: 5.5, ViscosityM2S: 1.506045e-5, PolarReynolds: null));
        Assert.Contains("reynolds: [20000.0,", autoYaml, StringComparison.Ordinal);
        Assert.DoesNotContain("10000.0", autoYaml, StringComparison.Ordinal);

        var collisionDir = Path.Combine(_tempDir, "re_collision_flow5");
        var collisionRes = Flow5Exporter.ExportDesign(
            project,
            collisionDir,
            new Flow5ExportOptions(PolarReynolds: [35_000.0, 45_000.0]));
        Assert.Contains(collisionRes.Warnings, w => w.Contains("T1_Re0.04", StringComparison.Ordinal));
    }

    [Fact]
    public void AeroPreflightChecker_CoarseMainWingSpanPanels_EmitsWarning()
    {
        var airfoil = CreateNaca0012Airfoil("NACA0012");
        var coarseWing = new WingPart
        {
            Name = "CoarseMain",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Sections =
            [
                new WingSection(0.0, 200.0, 0.0, AirfoilId: airfoil.Id, SpanPanels: 12),
                new WingSection(500.0, 140.0, 15.0, AirfoilId: airfoil.Id)
            ]
        };
        var project = PlaneProject.CreateNew("CoarsePanels") with
        {
            Airfoils = [airfoil],
            Parts = [coarseWing]
        };

        var result = AeroPreflightChecker.Check(project, Path.Combine(_tempDir, "coarse_out"));
        Assert.True(result.CanExport);
        Assert.Contains(result.Issues, i => i.Severity == PreflightSeverity.Warning && i.Code == "COARSE_SPAN_PANELS");
    }
}
