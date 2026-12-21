using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Storage;
using PlaneDesign.Core.Sync;
using PlaneDesign.Mcp.Protocol;
using PlaneDesign.Mcp.Tools;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class ReviewFixesTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _allowedDir;
    private readonly string _outsideDir;
    private readonly List<IDisposable> _disposables = [];

    public ReviewFixesTests()
    {
        _tempRoot = Path.Combine(
            Path.GetTempPath(),
            "PlaneDesignReviewFixesTests",
            Guid.NewGuid().ToString("N"));
        _allowedDir = Path.Combine(_tempRoot, "allowed");
        _outsideDir = Path.Combine(_tempRoot, "outside");
        Directory.CreateDirectory(_allowedDir);
        Directory.CreateDirectory(_outsideDir);
    }

    public void Dispose()
    {
        for (var i = _disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                _disposables[i].Dispose();
            }
            catch
            {
                // Cleanup errors should not mask test results
            }
        }

        _disposables.Clear();

        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Cleanup errors should not mask test results
        }
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private static PlaneProject CreateMappedAircraftProject(
        out FuselagePart fuselage,
        out WingPart mainWing,
        out WingPart hTail,
        out WingPart vTail)
    {
        fuselage = new FuselagePart
        {
            Name = "Fuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Origin = Point3D.Zero,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 24.0, 16.0, 14.0),
                new FuselageStation(120.0, SectionPresetKind.Ellipse, 52.0, 30.0, 24.0),
                new FuselageStation(360.0, SectionPresetKind.Ellipse, 16.0, 12.0, 10.0)
            ],
            CenterlineZ = [new Point2D(0.0, 0.0), new Point2D(360.0, 2.0)],
            WidthProfile = [new Point2D(0.0, 24.0), new Point2D(360.0, 16.0)],
            TopProfile = [new Point2D(0.0, 16.0), new Point2D(360.0, 12.0)],
            BottomProfile = [new Point2D(0.0, 14.0), new Point2D(360.0, 10.0)]
        };

        mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(90.0, 0.0, 20.0),
            Sections =
            [
                new WingSection(0.0, 140.0, 0.0, DihedralDeg: 4.0, IncidenceDeg: 2.0),
                new WingSection(300.0, 100.0, 15.0, DihedralDeg: 4.0, IncidenceDeg: 2.0, WashoutDeg: 1.0)
            ]
        };

        hTail = new WingPart
        {
            Name = "HTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(300.0, 0.0, 18.0),
            Sections =
            [
                new WingSection(0.0, 70.0, 0.0),
                new WingSection(110.0, 50.0, 10.0)
            ]
        };

        vTail = new WingPart
        {
            Name = "VTail",
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = false,
            Origin = new Point3D(305.0, 0.0, 24.0),
            Sections =
            [
                new WingSection(0.0, 70.0, 0.0),
                new WingSection(85.0, 40.0, 15.0)
            ]
        };

        var project = PlaneProject.CreateNew("ReviewFixesAircraft") with
        {
            Parts = [fuselage, mainWing, hTail, vTail],
            AeroEdgeMapping = new AeroEdgeMappingConfig(
                MainWingId: mainWing.Id,
                HTailId: hTail.Id,
                VTailId: vTail.Id,
                FuselageId: fuselage.Id)
        };
        project.Validate();
        return project;
    }

    private static PlaneProject CreateCamberedMainWingFlatTailProject(
        out AirfoilData mainFoil,
        double hTailRootSpanMm = 0.0,
        double hTailTipSpanMm = 120.0)
    {
        mainFoil = Naca4Generator.Generate("4412") with { Name = "CamberMain4412" };

        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(100.0, 0.0, 20.0),
            Sections =
            [
                new WingSection(0.0, 150.0, 0.0, DihedralDeg: 3.0, AirfoilId: mainFoil.Id),
                new WingSection(300.0, 110.0, 10.0, DihedralDeg: 3.0, AirfoilId: mainFoil.Id)
            ]
        };

        var hTail = new WingPart
        {
            Name = "FlatHTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(340.0, 0.0, 15.0),
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(hTailRootSpanMm, 80.0, 0.0, AirfoilId: null),
                new WingSection(hTailTipSpanMm, 55.0, 8.0, AirfoilId: null)
            ]
        };

        var vTail = new WingPart
        {
            Name = "FlatVTail",
            Kind = PartKind.VTail,
            Role = PartRole.VerticalTail,
            Symmetry = false,
            Origin = new Point3D(345.0, 0.0, 25.0),
            PlateThicknessMm = 3.0,
            Sections =
            [
                new WingSection(0.0, 75.0, 0.0, AirfoilId: null),
                new WingSection(80.0, 45.0, 12.0, AirfoilId: null)
            ]
        };

        var project = PlaneProject.CreateNew("FlatTailCheck") with
        {
            Airfoils = [mainFoil],
            Parts = [mainWing, hTail, vTail],
            AeroEdgeMapping = new AeroEdgeMappingConfig(
                MainWingId: mainWing.Id,
                HTailId: hTail.Id,
                VTailId: vTail.Id)
        };
        project.Validate();
        return project;
    }

    private static JsonElement ToJsonElement(object payload) =>
        JsonSerializer.SerializeToElement(payload);

    private static McpToolExecutionResult CallMcpToolOk(
        McpToolRegistry registry,
        string toolName,
        object arguments)
    {
        var result = registry.CallTool(toolName, ToJsonElement(arguments));
        Assert.False(result.IsError, $"Tool '{toolName}' failed: {JsonSerializer.Serialize(result.Payload)}");
        return result;
    }

    private static async Task<T> AwaitWithTimeoutAsync<T>(
        Task<T> task,
        int timeoutMs,
        string description)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            return await task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new TimeoutException($"Timed out after {timeoutMs}ms waiting for: {description}.", ex);
        }
    }

    #region 1. PartDimensionEditor

    [Fact]
    public void PartDimensionEditor_DeletePart_RemovesPartAndClearsMatchingAeroEdgeMapping()
    {
        var project = CreateMappedAircraftProject(out var fuselage, out var mainWing, out var hTail, out var vTail);

        var afterMain = PartDimensionEditor.DeletePart(project, mainWing.Id);
        Assert.DoesNotContain(afterMain.Parts, p => p.Id == mainWing.Id);
        Assert.Null(afterMain.AeroEdgeMapping!.MainWingId);
        Assert.Equal(hTail.Id, afterMain.AeroEdgeMapping.HTailId);
        Assert.Equal(vTail.Id, afterMain.AeroEdgeMapping.VTailId);
        Assert.Equal(fuselage.Id, afterMain.AeroEdgeMapping.FuselageId);

        var afterHTail = PartDimensionEditor.DeletePart(afterMain, hTail.Id);
        Assert.Null(afterHTail.AeroEdgeMapping!.HTailId);
        Assert.Equal(vTail.Id, afterHTail.AeroEdgeMapping.VTailId);

        var afterVTail = PartDimensionEditor.DeletePart(afterHTail, vTail.Id);
        Assert.Null(afterVTail.AeroEdgeMapping!.VTailId);
        Assert.Equal(fuselage.Id, afterVTail.AeroEdgeMapping.FuselageId);

        var afterFuselage = PartDimensionEditor.DeletePart(afterVTail, fuselage.Id);
        Assert.Empty(afterFuselage.Parts);
        Assert.Null(afterFuselage.AeroEdgeMapping!.FuselageId);

        Assert.Throws<KeyNotFoundException>(() => PartDimensionEditor.DeletePart(project, Guid.NewGuid()));
    }

    [Fact]
    public void PartDimensionEditor_RenamePartAndRenameProject_ValidateAndUpdateNames()
    {
        var project = CreateMappedAircraftProject(out var fuselage, out _, out _, out _);

        var renamedPart = PartDimensionEditor.RenamePart(project, fuselage.Id, "  SlimBody  ");
        Assert.Equal("SlimBody", renamedPart.Parts.Single(p => p.Id == fuselage.Id).Name);
        Assert.Equal(project.Revision + 1, renamedPart.Revision);

        Assert.Throws<ArgumentException>(() => PartDimensionEditor.RenamePart(project, fuselage.Id, ""));
        Assert.Throws<ArgumentException>(() => PartDimensionEditor.RenamePart(project, fuselage.Id, "   "));
        Assert.Throws<KeyNotFoundException>(() => PartDimensionEditor.RenamePart(project, Guid.NewGuid(), "Missing"));

        var renamedProject = PartDimensionEditor.RenameProject(project, "  NewPlane  ");
        Assert.Equal("NewPlane", renamedProject.Name);
        Assert.Equal(project.Revision + 1, renamedProject.Revision);

        Assert.Throws<ArgumentException>(() => PartDimensionEditor.RenameProject(project, ""));
        Assert.Throws<ArgumentException>(() => PartDimensionEditor.RenameProject(project, "\t "));
    }

    [Fact]
    public void PartDimensionEditor_UpdateFuselageOriginAndStation_ClearsDerivedProfiles()
    {
        var project = CreateMappedAircraftProject(out var fuselage, out _, out _, out _);
        Assert.NotEmpty(fuselage.CenterlineZ);
        Assert.NotEmpty(fuselage.WidthProfile);
        Assert.NotEmpty(fuselage.TopProfile);
        Assert.NotEmpty(fuselage.BottomProfile);

        var updatedStation = fuselage.Stations[1] with { WidthMm = 58.0 };
        var updated = PartDimensionEditor.UpdateFuselageOriginAndStation(
            project,
            fuselage.Id,
            new Point3D(1.0, 0.0, 2.0),
            stationIndex: 1,
            updatedStation,
            out var resolvedIdx);

        Assert.Equal(1, resolvedIdx);
        var updatedFuselage = Assert.IsType<FuselagePart>(updated.Parts.Single(p => p.Id == fuselage.Id));
        Assert.Empty(updatedFuselage.CenterlineZ);
        Assert.Empty(updatedFuselage.WidthProfile);
        Assert.Empty(updatedFuselage.TopProfile);
        Assert.Empty(updatedFuselage.BottomProfile);
    }

    #endregion

    #region 2. GeometryPrimitives

    [Fact]
    public void GeometryPrimitives_Point2DAndPoint3D_DoNotSerializeIsFinite()
    {
        var p2 = new Point2D(12.5, -3.25);
        var p3 = new Point3D(1.0, 2.0, 3.0);

        var json2 = JsonSerializer.Serialize(p2, ProjectSerializer.DefaultOptions);
        var json3 = JsonSerializer.Serialize(p3, ProjectSerializer.DefaultOptions);

        Assert.DoesNotContain("isFinite", json2, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("isFinite", json3, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region 3. PlaneProject / PartModels

    [Fact]
    public void Models_CollectionProperties_DefensivelyCopySourceArraysAndLists()
    {
        var airfoil = Naca4Generator.Generate("0012");
        var customContour = new List<Point2D>
        {
            new(0.0, 10.0),
            new(10.0, 0.0),
            new(-10.0, 0.0)
        };
        var stations = new[]
        {
            new FuselageStation(0.0, SectionPresetKind.Custom, 20.0, 10.0, 0.0, CustomContour: customContour),
            new FuselageStation(100.0, SectionPresetKind.Ellipse, 20.0, 10.0, 10.0)
        };
        var centerline = new List<Point2D> { new(0.0, 0.0), new(100.0, 0.0) };
        var widthProfile = new List<Point2D> { new(0.0, 20.0), new(100.0, 20.0) };
        var topProfile = new List<Point2D> { new(0.0, 10.0), new(100.0, 10.0) };
        var bottomProfile = new List<Point2D> { new(0.0, 10.0), new(100.0, 10.0) };
        var hollowZones = new List<HollowZone> { new(20.0, 80.0, 5.0) };

        var fuselage = new FuselagePart
        {
            Name = "Body",
            Kind = PartKind.Fuselage,
            Stations = stations,
            CenterlineZ = centerline,
            WidthProfile = widthProfile,
            TopProfile = topProfile,
            BottomProfile = bottomProfile,
            HollowZones = hollowZones
        };

        var sections = new[]
        {
            new WingSection(0.0, 100.0, 0.0, AirfoilId: airfoil.Id),
            new WingSection(200.0, 80.0, 10.0, AirfoilId: airfoil.Id)
        };
        var wing = new WingPart
        {
            Name = "Wing",
            Kind = PartKind.MainWing,
            Sections = sections
        };

        var segments = new List<Segment2D>
        {
            new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(10.0, 0.0))
        };
        var custom = new CustomPart
        {
            Name = "Cutout",
            Kind = PartKind.Custom,
            Segments = segments
        };

        var parts = new PlanePart[] { fuselage, wing, custom };
        var airfoils = new[] { airfoil };
        var polarRe = new[] { 30000.0, 60000.0 };
        var weightItems = new List<WeightItem>
        {
            new(Guid.NewGuid(), "Battery", "Power", 40.0, 1, new Point3D(80.0, 0.0, 0.0))
        };

        var project = PlaneProject.CreateNew("ImmutableTest") with
        {
            Parts = parts,
            Airfoils = airfoils,
            PolarReynolds = polarRe,
            WeightSettings = new WeightSettings(CustomItems: weightItems)
        };

        // Mutate every original source collection
        customContour[0] = new Point2D(999.0, 999.0);
        stations[0] = new FuselageStation(5.0, SectionPresetKind.Circle, 50.0, 25.0, 25.0);
        centerline.Add(new Point2D(200.0, 5.0));
        widthProfile.Clear();
        topProfile.Clear();
        bottomProfile.Clear();
        hollowZones.Clear();
        sections[0] = new WingSection(0.0, 999.0, 0.0);
        segments.Clear();
        parts[0] = wing;
        airfoils[0] = Naca4Generator.Generate("2412");
        polarRe[0] = 999999.0;
        weightItems.Clear();

        Assert.Equal(3, project.Parts.Count);
        var storedFuselage = Assert.IsType<FuselagePart>(project.Parts[0]);
        Assert.Equal(0.0, storedFuselage.Stations[0].XMm, precision: 9);
        Assert.Equal(new Point2D(0.0, 10.0), storedFuselage.Stations[0].CustomContour![0]);
        Assert.Equal(2, storedFuselage.CenterlineZ.Count);
        Assert.Equal(2, storedFuselage.WidthProfile.Count);
        Assert.Equal(2, storedFuselage.TopProfile.Count);
        Assert.Equal(2, storedFuselage.BottomProfile.Count);
        Assert.Single(storedFuselage.HollowZones);

        var storedWing = Assert.IsType<WingPart>(project.Parts[1]);
        Assert.Equal(100.0, storedWing.Sections[0].ChordMm, precision: 9);

        var storedCustom = Assert.IsType<CustomPart>(project.Parts[2]);
        Assert.Single(storedCustom.Segments);

        Assert.Equal(airfoil.Id, project.Airfoils[0].Id);
        Assert.Equal(30000.0, project.PolarReynolds![0], precision: 9);
        Assert.Single(project.WeightSettings.CustomItems!);
    }

    [Fact]
    public void PlaneProject_Validate_RejectsOrphanAndMismatchedAeroEdgeMapping()
    {
        var baseProject = CreateMappedAircraftProject(out var fuselage, out var mainWing, out var hTail, out var vTail);
        var missingId = Guid.NewGuid();

        // Orphan GUIDs
        Assert.Throws<InvalidOperationException>(() =>
            (baseProject with { AeroEdgeMapping = new AeroEdgeMappingConfig(MainWingId: missingId) }).Validate());
        Assert.Throws<InvalidOperationException>(() =>
            (baseProject with { AeroEdgeMapping = new AeroEdgeMappingConfig(HTailId: missingId) }).Validate());
        Assert.Throws<InvalidOperationException>(() =>
            (baseProject with { AeroEdgeMapping = new AeroEdgeMappingConfig(VTailId: missingId) }).Validate());
        Assert.Throws<InvalidOperationException>(() =>
            (baseProject with { AeroEdgeMapping = new AeroEdgeMappingConfig(FuselageId: missingId) }).Validate());

        // Kind mismatches
        Assert.Throws<InvalidOperationException>(() =>
            (baseProject with { AeroEdgeMapping = new AeroEdgeMappingConfig(MainWingId: hTail.Id) }).Validate());
        Assert.Throws<InvalidOperationException>(() =>
            (baseProject with { AeroEdgeMapping = new AeroEdgeMappingConfig(HTailId: mainWing.Id) }).Validate());
        Assert.Throws<InvalidOperationException>(() =>
            (baseProject with { AeroEdgeMapping = new AeroEdgeMappingConfig(VTailId: hTail.Id) }).Validate());
        Assert.Throws<InvalidOperationException>(() =>
            (baseProject with { AeroEdgeMapping = new AeroEdgeMappingConfig(FuselageId: mainWing.Id) }).Validate());

        // Sanity check: referencing the correct fuselage/wing ids passes
        (baseProject with
        {
            AeroEdgeMapping = new AeroEdgeMappingConfig(
                MainWingId: mainWing.Id,
                HTailId: hTail.Id,
                VTailId: vTail.Id,
                FuselageId: fuselage.Id)
        }).Validate();
    }

    #endregion

    #region 4. WingPanelGeometry

    [Fact]
    public void WingPanelGeometry_NonZeroEffectiveAngle_RotatesTrailingEdgeAndMirrorsSymmetricPanel()
    {
        const double rootChord = 100.0;
        const double tipChord = 80.0;
        const double rootIncidence = 10.0;
        const double tipIncidence = 10.0;
        const double tipWashout = 4.0;

        var wing = new WingPart
        {
            Name = "RotatedWing",
            Kind = PartKind.MainWing,
            Symmetry = true,
            Origin = new Point3D(50.0, 0.0, 20.0),
            Sections =
            [
                new WingSection(0.0, rootChord, 0.0, DihedralDeg: 5.0, IncidenceDeg: rootIncidence, WashoutDeg: 0.0),
                new WingSection(200.0, tipChord, 10.0, DihedralDeg: 5.0, IncidenceDeg: tipIncidence, WashoutDeg: tipWashout)
            ]
        };

        var panel = Assert.Single(WingPanelGeometry.EnumeratePanels(wing));
        var rootAngleRad = wing.Sections[0].EffectiveAngleDeg * Math.PI / 180.0;
        var tipAngleRad = wing.Sections[1].EffectiveAngleDeg * Math.PI / 180.0;

        Assert.NotEqual(0.0, wing.Sections[0].EffectiveAngleDeg);
        Assert.Equal(panel.RootLe.X + rootChord * Math.Cos(rootAngleRad), panel.RootTe.X, precision: 6);
        Assert.Equal(panel.RootLe.Z - rootChord * Math.Sin(rootAngleRad), panel.RootTe.Z, precision: 6);
        Assert.Equal(panel.TipLe.X + tipChord * Math.Cos(tipAngleRad), panel.TipTe.X, precision: 6);
        Assert.Equal(panel.TipLe.Z - tipChord * Math.Sin(tipAngleRad), panel.TipTe.Z, precision: 6);
        Assert.True(panel.RootTe.X < panel.RootLe.X + rootChord);
        Assert.True(panel.RootTe.Z < panel.RootLe.Z);

        Assert.True(panel.IsMirrored);
        var mirrored = WingPanelGeometry.MirrorAcrossY(panel);
        Assert.False(mirrored.IsMirrored);
        Assert.Equal(-panel.RootLe.Y, mirrored.RootLe.Y, precision: 9);
        Assert.Equal(-panel.RootTe.Y, mirrored.RootTe.Y, precision: 9);
        Assert.Equal(-panel.TipLe.Y, mirrored.TipLe.Y, precision: 9);
        Assert.Equal(-panel.TipTe.Y, mirrored.TipTe.Y, precision: 9);
        Assert.Equal(panel.TipTe.Z, mirrored.TipTe.Z, precision: 9);
    }

    #endregion

    #region 5. ClosedLoopValidator

    [Fact]
    public void ClosedLoopValidator_SpatialHashToleranceBoundaryAndMaxSegmentsGuard()
    {
        const double tolerance = 0.1;

        // Exactly at tolerance boundary across grid cell boundary (x = 0.1)
        var atBoundary = new Segment2D[]
        {
            new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(1.0, 0.0)),
            new LineSegment2D(new Point2D(1.0, 0.0), new Point2D(1.0, 1.0)),
            new LineSegment2D(new Point2D(1.0, 1.0), new Point2D(0.0, 1.0)),
            new LineSegment2D(new Point2D(0.0, 1.0), new Point2D(0.1, 0.0))
        };
        var closedResult = ClosedLoopValidator.Validate(atBoundary, toleranceMm: tolerance);
        Assert.True(closedResult.IsClosed);
        Assert.Equal(1, closedResult.LoopCount);
        Assert.Empty(closedResult.OpenEndpoints);

        // Slightly outside tolerance boundary (gap = 0.1001 > 0.1)
        var outsideBoundary = new Segment2D[]
        {
            new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(1.0, 0.0)),
            new LineSegment2D(new Point2D(1.0, 0.0), new Point2D(1.0, 1.0)),
            new LineSegment2D(new Point2D(1.0, 1.0), new Point2D(0.0, 1.0)),
            new LineSegment2D(new Point2D(0.0, 1.0), new Point2D(0.1001, 0.0))
        };
        var openResult = ClosedLoopValidator.Validate(outsideBoundary, toleranceMm: tolerance);
        Assert.False(openResult.IsClosed);
        Assert.Equal(2, openResult.OpenEndpoints.Count);

        // Exceeding MaxSegments throws ArgumentException
        var tooMany = new Segment2D[ClosedLoopValidator.MaxSegments + 1];
        var dummy = new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(1.0, 0.0));
        Array.Fill(tooMany, dummy);
        Assert.Throws<ArgumentException>(() => ClosedLoopValidator.Validate(tooMany));
    }

    #endregion

    #region 6. PathNormalizer / ProjectLock / ProjectRepository

    [Fact]
    public void PathNormalizer_ResolveRealPathWithinAllowedRoot_RejectsTraversalAndOutsideSymlink()
    {
        var traversalPath = Path.Combine(_allowedDir, "..", "outside", "secret.pdes.json");
        Assert.Throws<PathAccessDeniedException>(() =>
            PathNormalizer.ResolveRealPathWithinAllowedRoot(traversalPath, _allowedDir));

        var outsideTarget = Path.Combine(_outsideDir, "target.pdes.json");
        File.WriteAllText(outsideTarget, "{}");
        var symlinkPath = Path.Combine(_allowedDir, "escape.pdes.json");
        File.CreateSymbolicLink(symlinkPath, outsideTarget);

        Assert.Throws<PathAccessDeniedException>(() =>
            PathNormalizer.ResolveRealPathWithinAllowedRoot(symlinkPath, _allowedDir));

        var dirLinkPath = Path.Combine(_allowedDir, "linked_outside");
        Directory.CreateSymbolicLink(dirLinkPath, _outsideDir);
        var nestedThroughLink = Path.Combine(dirLinkPath, "future.pdes.json");
        Assert.Throws<PathAccessDeniedException>(() =>
            PathNormalizer.ResolveRealPathWithinAllowedRoot(nestedThroughLink, _allowedDir));
    }

    [Fact]
    public void ProjectLock_ExpiredLockFile_SetsWasAbandonedRecovered()
    {
        var projectPath = Path.Combine(_allowedDir, "stale_lock.pdes.json");
        var key = PathNormalizer.ComputeLockKey(projectPath);
        var lockDir = Path.Combine(_allowedDir, ".planedesign_history", ".locks");
        Directory.CreateDirectory(lockDir);
        var lockFile = Path.Combine(lockDir, $"{key}.lock");
        File.WriteAllText(lockFile, "stale");
        File.SetLastWriteTimeUtc(lockFile, DateTime.UtcNow - TimeSpan.FromMinutes(10));

        using var recovered = ProjectLock.Acquire(
            projectPath,
            timeout: TimeSpan.FromSeconds(2),
            staleLockTimeout: TimeSpan.FromMinutes(1));
        Assert.True(recovered.WasAbandonedRecovered);
    }

    [Fact]
    public void ProjectRepository_ReadHistoryMetadataOnly_ReturnsMetadataAndRejectsCorruptedFile()
    {
        var repo = new ProjectRepository(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "history_meta.pdes.json");
        var project = PlaneProject.CreateNew("HistoryMeta");
        var created = repo.Create(projectPath, project, "Test:CreateMeta");

        var historyDir = Path.Combine(_allowedDir, ".planedesign_history", created.SavedProject.ProjectId.ToString("D"));
        var snapshotPath = Assert.Single(Directory.GetFiles(historyDir, "*.json.gz"));

        var metadata = ProjectRepository.ReadHistoryMetadataOnly(snapshotPath);
        Assert.Equal(created.HistoryEntryId, metadata.EntryId);
        Assert.Equal(created.SavedProject.ProjectId, metadata.ProjectId);
        Assert.Equal(1, metadata.Revision);
        Assert.Equal("Test:CreateMeta", metadata.OperationSource);
        Assert.Equal(Path.GetFileName(snapshotPath), metadata.FileName);

        var corruptPath = Path.Combine(historyDir, "rev0000000099_corrupt.json.gz");
        File.WriteAllBytes(corruptPath, Encoding.UTF8.GetBytes("not a valid gzip file"));
        Assert.Throws<ProjectCorruptedException>(() => ProjectRepository.ReadHistoryMetadataOnly(corruptPath));
    }

    [Fact]
    public void ProjectRepository_Save_AllowRecreateIfDeletedBehavior()
    {
        var repo = new ProjectRepository(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "recreate.pdes.json");
        var created = repo.Create(projectPath, PlaneProject.CreateNew("RecreateTest"));

        File.Delete(projectPath);
        Assert.False(File.Exists(projectPath));

        var edited = created.SavedProject with { Name = "RecreateTestEdited" };
        Assert.Throws<FileNotFoundException>(() =>
            repo.Save(projectPath, edited, expectedRevision: created.SavedProject.Revision, allowRecreateIfDeleted: false));

        var recreated = repo.Save(projectPath, edited, expectedRevision: created.SavedProject.Revision, allowRecreateIfDeleted: true);
        Assert.True(File.Exists(projectPath));
        Assert.Equal(created.SavedProject.Revision + 1, recreated.SavedProject.Revision);

        var reloaded = repo.Load(projectPath);
        Assert.Equal("RecreateTestEdited", reloaded.Project.Name);
        Assert.Equal(created.SavedProject.ProjectId, reloaded.Project.ProjectId);
    }

    #endregion

    #region 7. DocumentSessionController / ProjectFileSyncWatcher

    [Fact]
    public async Task DocumentSessionController_KeepLocalThenUndo_StaysDirtyWithUnsavedChanges()
    {
        var repo = new ProjectRepository(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "conflict_undo.pdes.json");
        var created = repo.Create(projectPath, PlaneProject.CreateNew("Initial"));

        var controller = Track(new DocumentSessionController(repo, debounceMs: 50));
        controller.Open(projectPath);

        // Make a local edit (undo stack now contains rev 1)
        controller.ApplyLocalEdit(controller.CurrentProject with { Name = "LocalEdit" }, "Local");

        // External write increments disk revision to 2
        var externalSaved = repo.Update(projectPath, expectedRevision: created.SavedProject.Revision, "External",
            p => p with { Name = "ExternalEdit" });

        var conflictTcs = new TaskCompletionSource<ExternalConflictInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.ConflictDetected += (_, info) => conflictTcs.TrySetResult(info);
        controller.ProcessExternalFileEvent(new FileSyncEvent(FileSyncEventKind.Modified, projectPath, DateTimeOffset.UtcNow));

        var conflict = await AwaitWithTimeoutAsync(conflictTcs.Task, 3000, "conflict detected");
        Assert.Equal(externalSaved.SavedProject.Revision, conflict.DiskRevision);

        controller.ResolveConflict(ConflictResolutionChoice.KeepLocalAndOverwriteOnNextSave);
        Assert.True(controller.HasUnsavedChanges);
        Assert.Equal(SyncState.Dirty, controller.State);

        var undone = controller.Undo();
        Assert.True(undone);
        Assert.Equal("Initial", controller.CurrentProject.Name);
        Assert.True(controller.HasUnsavedChanges);
        Assert.Equal(SyncState.Dirty, controller.State);
    }

    [Fact]
    public async Task DocumentSessionController_SaveFromFileDeleted_RecreatesFileAndReturnsClean()
    {
        var repo = new ProjectRepository(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "deleted_save.pdes.json");
        repo.Create(projectPath, PlaneProject.CreateNew("BeforeDelete"));

        var controller = Track(new DocumentSessionController(repo, debounceMs: 50));
        controller.Open(projectPath);
        controller.ApplyLocalEdit(controller.CurrentProject with { Name = "AfterDeleteSave" }, "Edit");

        var issueTcs = new TaskCompletionSource<FileIssueInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        controller.FileIssueDetected += (_, info) => issueTcs.TrySetResult(info);

        File.Delete(projectPath);
        controller.ProcessExternalFileEvent(new FileSyncEvent(FileSyncEventKind.Deleted, projectPath, DateTimeOffset.UtcNow));

        var issue = await AwaitWithTimeoutAsync(issueTcs.Task, 3000, "file deleted issue");
        Assert.Equal(SyncState.FileDeleted, issue.IssueKind);
        Assert.Equal(SyncState.FileDeleted, controller.State);

        var saved = controller.Save("GUI:SaveAfterDelete");
        Assert.True(File.Exists(projectPath));
        Assert.Equal(SyncState.Clean, controller.State);
        Assert.False(controller.HasUnsavedChanges);
        Assert.Equal("AfterDeleteSave", saved.SavedProject.Name);
    }

    [Fact]
    public async Task ProjectFileSyncWatcher_WhenFirstSubscriberThrows_SecondSubscriberStillInvoked()
    {
        var targetFile = Path.Combine(_allowedDir, "watcher_isolation.pdes.json");
        File.WriteAllText(targetFile, "v1");

        using var watcher = new ProjectFileSyncWatcher(targetFile, debounceMs: 30);
        var firstCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCalled = new TaskCompletionSource<FileSyncEvent>(TaskCreationOptions.RunContinuationsAsynchronously);

        watcher.FileChanged += (_, _) =>
        {
            firstCalled.TrySetResult(true);
            throw new InvalidOperationException("Boom from first subscriber");
        };
        watcher.FileChanged += (_, ev) => secondCalled.TrySetResult(ev);

        watcher.Start();
        await Task.Delay(50);
        File.WriteAllText(targetFile, "v2");

        Assert.True(await AwaitWithTimeoutAsync(firstCalled.Task, 4000, "first subscriber"));
        var ev = await AwaitWithTimeoutAsync(secondCalled.Task, 4000, "second subscriber");
        Assert.Equal(FileSyncEventKind.Modified, ev.Kind);
    }

    #endregion

    #region 8. AeroPreflightChecker / Xflr5Exporter / Flow5Exporter

    [Fact]
    public void AeroPreflightChecker_FlatPlateWing_ReturnsWarningAndCanExportTrue()
    {
        var project = CreateMappedAircraftProject(out _, out _, out _, out _);
        var outDir = Path.Combine(_allowedDir, "preflight_out");

        var result = AeroPreflightChecker.Check(project, outDir);
        Assert.True(result.CanExport);
        Assert.Contains(result.Issues, i => i.Severity == PreflightSeverity.Warning && i.Code == "FLAT_PLATE_AUTO_AIRFOIL");
    }

    [Fact]
    public void Xflr5AndFlow5Exporters_FlatPlateTail_SynthesizesSymmetricAirfoilInsteadOfMainWingFoil()
    {
        var project = CreateCamberedMainWingFlatTailProject(out var mainFoil);

        var xflrDir = Path.Combine(_allowedDir, "xflr_flat_tail");
        var xflrResult = Xflr5Exporter.ExportPackage(project, xflrDir);
        Assert.Contains(xflrResult.Warnings, w => w.Contains("FlatHTail", StringComparison.Ordinal) && w.Contains("synthesized symmetric thin airfoil", StringComparison.Ordinal));
        Assert.Contains(xflrResult.Warnings, w => w.Contains("FlatVTail", StringComparison.Ordinal) && w.Contains("synthesized symmetric thin airfoil", StringComparison.Ordinal));

        var xDoc = XDocument.Load(xflrResult.PlaneXmlPath);
        var xTailWing = xDoc.Descendants("wing").Single(w => (string?)w.Element("Name") == "FlatHTail");
        var xTailFoils = xTailWing.Descendants("Left_Side_FoilName").Select(e => e.Value).ToArray();
        Assert.NotEmpty(xTailFoils);
        Assert.DoesNotContain(mainFoil.Name, xTailFoils);
        Assert.All(xTailFoils, f => Assert.StartsWith("PLATE", f, StringComparison.Ordinal));
        var xTailDatPaths = xflrResult.AirfoilDatPaths
            .Where(p => Path.GetFileNameWithoutExtension(p).StartsWith("PLATE", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(xTailDatPaths);
        Assert.All(xTailDatPaths, datPath =>
        {
            var dat = AirfoilParser.ParseDat(File.ReadAllText(datPath), sourcePath: datPath).Airfoil;
            Assert.InRange(Math.Abs(dat.Points.Max(p => p.Y) + dat.Points.Min(p => p.Y)), 0.0, 1e-6);
        });

        var flow5Dir = Path.Combine(_allowedDir, "flow5_flat_tail");
        var flow5Result = Flow5Exporter.ExportDesign(project, flow5Dir);
        Assert.Contains(flow5Result.Warnings, w => w.Contains("FlatHTail", StringComparison.Ordinal) && w.Contains("synthesized symmetric thin airfoil", StringComparison.Ordinal));
        Assert.Contains(flow5Result.Warnings, w => w.Contains("FlatVTail", StringComparison.Ordinal) && w.Contains("synthesized symmetric thin airfoil", StringComparison.Ordinal));

        var yaml = File.ReadAllText(flow5Result.DesignYamlPath);
        var elevatorIdx = yaml.IndexOf("elevator:", StringComparison.Ordinal);
        Assert.True(elevatorIdx >= 0, "Expected elevator surface in design.yaml.");
        var finIdx = yaml.IndexOf("fin:", elevatorIdx, StringComparison.Ordinal);
        var elevatorBlock = finIdx > elevatorIdx ? yaml[elevatorIdx..finIdx] : yaml[elevatorIdx..];
        Assert.DoesNotContain(mainFoil.Name, elevatorBlock, StringComparison.Ordinal);
        Assert.Contains("PLATE", elevatorBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void Xflr5AndFlow5Exporters_SymmetricNonMainWingWithSpanOffset_PreservesTipSpan()
    {
        const double rootSpanMm = 20.0;
        const double tipSpanMm = 140.0;
        var project = CreateCamberedMainWingFlatTailProject(out _, hTailRootSpanMm: rootSpanMm, hTailTipSpanMm: tipSpanMm);

        var xflrDir = Path.Combine(_allowedDir, "xflr_htail_offset");
        var xflrResult = Xflr5Exporter.ExportPackage(project, xflrDir);
        var xDoc = XDocument.Load(xflrResult.PlaneXmlPath);
        var xHTail = xDoc.Descendants("wing").Single(w => (string?)w.Element("Name") == "FlatHTail");
        var xYPositions = xHTail.Descendants("y_position")
            .Select(e => double.Parse(e.Value, CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(rootSpanMm / 1000.0, xYPositions[0], precision: 5);
        Assert.Equal(tipSpanMm / 1000.0, xYPositions[^1], precision: 5);

        var flow5Dir = Path.Combine(_allowedDir, "flow5_htail_offset");
        var flow5Result = Flow5Exporter.ExportDesign(project, flow5Dir);
        var yaml = File.ReadAllText(flow5Result.DesignYamlPath);
        var elevatorIdx = yaml.IndexOf("elevator:", StringComparison.Ordinal);
        var finIdx = yaml.IndexOf("fin:", elevatorIdx, StringComparison.Ordinal);
        var elevatorBlock = finIdx > elevatorIdx ? yaml[elevatorIdx..finIdx] : yaml[elevatorIdx..];
        var yLines = elevatorBlock.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("- y:", StringComparison.Ordinal))
            .Select(l => double.Parse(l["- y:".Length..].Trim(), CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(rootSpanMm / 1000.0, yLines[0], precision: 5);
        Assert.Equal(tipSpanMm / 1000.0, yLines[^1], precision: 5);
    }

    #endregion

    #region 9. PDF Exporters (Non-ASCII Warning)

    [Fact]
    public void PdfExporters_NonAsciiNames_EmitReplacementWarnings()
    {
        var project = CreateMappedAircraftProject(out var fuselage, out _, out _, out _) with
        {
            Name = "試作機 Alpha"
        };

        var threeViewResult = ThreeViewPdfExporter.Build(project);
        Assert.Contains(threeViewResult.Warnings, w => w.Contains('?', StringComparison.Ordinal));

        var jpFuselage = fuselage with { Name = "胴体パーツ" };
        var fuselageResult = FuselageMasterPdfExporter.BuildFromFuselageStations(jpFuselage, [0.0, 120.0]);
        Assert.Contains(fuselageResult.Warnings, w => w.Contains('?', StringComparison.Ordinal));

        var foil = Naca4Generator.Generate("2412") with { Name = "主翼翼型" };
        var airfoilResult = AirfoilMasterPdfExporter.Build(
            [new AirfoilMasterSpec(foil, ChordMm: 120.0, CustomLabel: "日本語ラベル")]);
        Assert.Contains(airfoilResult.Warnings, w => w.Contains('?', StringComparison.Ordinal));
    }

    #endregion

    #region 10. MCP Server

    [Fact]
    public void McpProtocol_Initialize_NegotiatesSupportedVersionAndFallsBackForUnknown()
    {
        var server = new McpStdioServer(new McpToolRegistry(_allowedDir));

        var supportedLine = server.HandleJsonLine(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""");
        using (var doc = JsonDocument.Parse(supportedLine!))
        {
            Assert.Equal("2025-03-26", doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        }

        var unknownLine = server.HandleJsonLine(
            """{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"1999-01-01"}}""");
        using (var doc = JsonDocument.Parse(unknownLine!))
        {
            Assert.Equal("2024-11-05", doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        }
    }

    [Fact]
    public void McpTools_DeletePart_ClearsAeroEdgeMappingReference()
    {
        var registry = new McpToolRegistry(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "mcp_delete_mapping.pdes.json");

        CallMcpToolOk(registry, "create_project", new { project_path = projectPath, name = "DeleteMapping" });
        var addWing = CallMcpToolOk(registry, "add_part", new { project_path = projectPath, kind = "main_wing", name = "Wing" });
        var wingId = ToJsonElement(addWing.Payload).GetProperty("details").GetProperty("partId").GetGuid();

        CallMcpToolOk(registry, "set_aero_edge_mapping", new { project_path = projectPath, main_wing_id = wingId });
        CallMcpToolOk(registry, "delete_part", new { project_path = projectPath, part_id = wingId });

        var loaded = new ProjectRepository(_allowedDir).Load(projectPath).Project;
        Assert.Empty(loaded.Parts);
        Assert.NotNull(loaded.AeroEdgeMapping);
        Assert.Null(loaded.AeroEdgeMapping!.MainWingId);
    }

    [Fact]
    public void McpTools_UpdatePartTransform_OptionalNameRenamesPart()
    {
        var registry = new McpToolRegistry(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "mcp_rename_part.pdes.json");

        CallMcpToolOk(registry, "create_project", new { project_path = projectPath, name = "RenameTest" });
        var addResult = CallMcpToolOk(registry, "add_part", new { project_path = projectPath, kind = "fuselage", name = "OldBody" });
        var partId = ToJsonElement(addResult.Payload).GetProperty("details").GetProperty("partId").GetGuid();

        var updateResult = CallMcpToolOk(registry, "update_part_transform", new
        {
            project_path = projectPath,
            part_id = partId,
            name = "NewBody"
        });
        Assert.Equal("NewBody", ToJsonElement(updateResult.Payload).GetProperty("details").GetProperty("name").GetString());

        var loaded = new ProjectRepository(_allowedDir).Load(projectPath).Project;
        Assert.Equal("NewBody", loaded.Parts.Single(p => p.Id == partId).Name);
    }

    [Fact]
    public void McpTools_SetWeightItems_PreservesAndUpdatesPropulsionLayoutAndSummaryExposesIt()
    {
        var registry = new McpToolRegistry(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "mcp_propulsion.pdes.json");

        CallMcpToolOk(registry, "create_project", new { project_path = projectPath, name = "PropulsionTest" });

        CallMcpToolOk(registry, "set_weight_items", new
        {
            project_path = projectPath,
            propulsion_layout = "TwinWingMounted"
        });

        // Update unrelated field without propulsion_layout -> must preserve TwinWingMounted
        CallMcpToolOk(registry, "set_weight_items", new
        {
            project_path = projectPath,
            foam_density_g_per_cm3 = 0.012
        });

        var summaryAfterPreserve = CallMcpToolOk(registry, "get_project_summary", new { project_path = projectPath });
        Assert.Equal(
            "TwinWingMounted",
            ToJsonElement(summaryAfterPreserve.Payload)
                .GetProperty("weightSettings")
                .GetProperty("propulsionLayout")
                .GetString());

        // Explicitly change propulsion_layout
        CallMcpToolOk(registry, "set_weight_items", new
        {
            project_path = projectPath,
            propulsion_layout = "TwinPushPull"
        });

        var summaryAfterUpdate = CallMcpToolOk(registry, "get_project_summary", new { project_path = projectPath });
        Assert.Equal(
            "TwinPushPull",
            ToJsonElement(summaryAfterUpdate.Payload)
                .GetProperty("weightSettings")
                .GetProperty("propulsionLayout")
                .GetString());
    }

    [Fact]
    public void McpTools_ApplyBatch_KeyNotFoundRollsBackWithBatchRolledBack()
    {
        var registry = new McpToolRegistry(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "mcp_batch_rollback.pdes.json");

        var created = CallMcpToolOk(registry, "create_project", new { project_path = projectPath, name = "RollbackTest" });
        var initialRevision = ToJsonElement(created.Payload).GetProperty("revision").GetInt64();

        var batchResult = registry.CallTool("apply_batch", ToJsonElement(new
        {
            project_path = projectPath,
            operations = new object[]
            {
                new
                {
                    tool = "add_part",
                    arguments = new { kind = "fuselage", name = "TempBody" }
                },
                new
                {
                    tool = "delete_part",
                    arguments = new { part_id = Guid.NewGuid() }
                }
            }
        }));

        Assert.True(batchResult.IsError);
        var payload = ToJsonElement(batchResult.Payload);
        Assert.Equal("BATCH_ROLLED_BACK", payload.GetProperty("errorCode").GetString());
        Assert.Equal(1, payload.GetProperty("failedStepIndex").GetInt32());

        var loaded = new ProjectRepository(_allowedDir).Load(projectPath).Project;
        Assert.Equal(initialRevision, loaded.Revision);
        Assert.Empty(loaded.Parts);
    }

    [Fact]
    public void McpTools_ExportFuselageMasterPdf_WithWingFilletAndMultiBlock_GeneratesPdf()
    {
        var repo = new ProjectRepository(_allowedDir);
        var projectPath = Path.Combine(_allowedDir, "mcp_fillet_pdf.pdes.json");
        var pdfPath = Path.Combine(_allowedDir, "fuselage_fillet_multiblock.pdf");

        var foil = Naca4Generator.Generate("2412");
        var fuselage = new FuselagePart
        {
            Name = "FilletBody",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Origin = Point3D.Zero,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 30.0, 20.0, 20.0),
                new FuselageStation(100.0, SectionPresetKind.Ellipse, 60.0, 35.0, 35.0),
                new FuselageStation(240.0, SectionPresetKind.Ellipse, 40.0, 24.0, 24.0)
            ]
        };
        var wing = new WingPart
        {
            Name = "FilletWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(60.0, 0.0, 10.0),
            WingFillet = new WingFilletConfig(Enabled: true, FilletRadiusMm: 5.0, BlockCount: 2),
            Sections =
            [
                new WingSection(0.0, 120.0, 0.0, AirfoilId: foil.Id),
                new WingSection(250.0, 90.0, 10.0, AirfoilId: foil.Id)
            ]
        };

        var project = PlaneProject.CreateNew("FilletPdfTest") with
        {
            Airfoils = [foil],
            Parts = [fuselage, wing],
            AeroEdgeMapping = new AeroEdgeMappingConfig(MainWingId: wing.Id, FuselageId: fuselage.Id)
        };
        repo.Create(projectPath, project, "Test:SetupFilletPdf");

        var registry = new McpToolRegistry(_allowedDir);
        var result = CallMcpToolOk(registry, "export_fuselage_master_pdf", new
        {
            project_path = projectPath,
            part_id = fuselage.Id,
            output_path = pdfPath,
            x_positions_mm = new[] { 60.0, 180.0 },
            apply_wing_fillet = true,
            multi_block = true,
            wing_part_id = wing.Id,
            block_count = 2,
            fillet_radius_mm = 5.0
        });

        var payload = ToJsonElement(result.Payload);
        Assert.True(payload.GetProperty("applyWingFillet").GetBoolean());
        Assert.True(payload.GetProperty("multiBlock").GetBoolean());
        Assert.True(payload.GetProperty("byteCount").GetInt32() > 0);
        Assert.True(File.Exists(pdfPath));
        var header = Encoding.ASCII.GetString(File.ReadAllBytes(pdfPath), 0, 5);
        Assert.Equal("%PDF-", header);
    }

    #endregion
}
