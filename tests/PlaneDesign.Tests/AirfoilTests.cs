using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class AirfoilTests
{
    [Fact]
    public void ParseDat_SeligFormat_ParsesCounterClockwiseWithoutReversalWarning()
    {
        const string seligDat = """
            CLARK-Y Test
             1.000000  0.000000
             0.750000  0.045000
             0.300000  0.090000
             0.000000  0.000000
             0.300000 -0.025000
             0.750000 -0.010000
             1.000000  0.000000
            """;

        var result = AirfoilParser.ParseDat(seligDat, sourcePath: "/tmp/clarky.dat");

        Assert.Equal("CLARK-Y Test", result.Airfoil.Name);
        Assert.Equal(AirfoilFormat.Selig, result.Airfoil.OriginalFormat);
        Assert.Equal("/tmp/clarky.dat", result.Airfoil.SourcePath);
        Assert.Equal(7, result.Airfoil.Points.Count);
        Assert.True(AirfoilParser.ComputeSignedArea(result.Airfoil.Points) > 0.0);
        Assert.Equal(0.0, result.Airfoil.TrailingEdgeGap, precision: 9);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ParseDat_LednicerFormat_ConvertsUpperReversedPlusLowerToCounterClockwiseSelig()
    {
        const string lednicerDat = """
            NACA 2412 Lednicer
              4.       4.

             0.000000  0.000000
             0.300000  0.075000
             0.700000  0.045000
             1.000000  0.000000

             0.000000  0.000000
             0.300000 -0.035000
             0.700000 -0.015000
             1.000000  0.000000
            """;

        var result = AirfoilParser.ParseDat(lednicerDat);

        Assert.Equal("NACA 2412 Lednicer", result.Airfoil.Name);
        Assert.Equal(AirfoilFormat.Lednicer, result.Airfoil.OriginalFormat);
        Assert.True(AirfoilParser.ComputeSignedArea(result.Airfoil.Points) > 0.0);

        // 上面反転 (TE -> LE) + 重複 LE 除去後の下面 (LE -> TE) なので 7 点になる
        Assert.Equal(7, result.Airfoil.Points.Count);
        Assert.Equal(new Point2D(1.0, 0.0), result.Airfoil.Points[0]);
        Assert.Equal(new Point2D(0.7, 0.045), result.Airfoil.Points[1]);
        Assert.Equal(new Point2D(0.3, 0.075), result.Airfoil.Points[2]);
        Assert.Equal(new Point2D(0.0, 0.0), result.Airfoil.Points[3]);
        Assert.Equal(new Point2D(0.3, -0.035), result.Airfoil.Points[4]);
        Assert.Equal(new Point2D(0.7, -0.015), result.Airfoil.Points[5]);
        Assert.Equal(new Point2D(1.0, 0.0), result.Airfoil.Points[6]);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ParseCsv_XyWithHeader_ParsesNormalizedSelig()
    {
        const string csvXy = """
            x,y
            1.0,0.0
            0.5,0.08
            0.0,0.0
            0.5,-0.02
            1.0,0.0
            """;

        var result = AirfoilParser.ParseCsv(csvXy, "TestCsv2D");

        Assert.Equal("TestCsv2D", result.Airfoil.Name);
        Assert.Equal(AirfoilFormat.Csv, result.Airfoil.OriginalFormat);
        Assert.Equal(5, result.Airfoil.Points.Count);
        Assert.True(AirfoilParser.ComputeSignedArea(result.Airfoil.Points) > 0.0);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ParseCsv_XyzWithHeader_IgnoresZAndParsesNormalizedSelig()
    {
        const string csvXyz = """
            x,y,z
            1.0,0.0,12.5
            0.5,0.08,12.5
            0.0,0.0,12.5
            0.5,-0.02,12.5
            1.0,0.0,12.5
            """;

        var result = AirfoilParser.ParseCsv(csvXyz, "TestCsv3D");

        Assert.Equal("TestCsv3D", result.Airfoil.Name);
        Assert.Equal(AirfoilFormat.Csv, result.Airfoil.OriginalFormat);
        Assert.Equal(5, result.Airfoil.Points.Count);
        Assert.Equal(new Point2D(0.5, 0.08), result.Airfoil.Points[1]);
        Assert.True(AirfoilParser.ComputeSignedArea(result.Airfoil.Points) > 0.0);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void ParseDat_ClockwiseCoordinates_AutoReversesToCounterClockwiseWithWarning()
    {
        // TE -> 下面 -> LE -> 上面 -> TE の時計回り順
        const string clockwiseDat = """
            CW Airfoil
            1.0 0.0
            0.5 -0.02
            0.0 0.0
            0.5 0.08
            1.0 0.0
            """;

        var result = AirfoilParser.ParseDat(clockwiseDat);

        Assert.True(AirfoilParser.ComputeSignedArea(result.Airfoil.Points) > 0.0);
        Assert.Equal(new Point2D(0.5, 0.08), result.Airfoil.Points[1]);
        Assert.Equal(new Point2D(0.5, -0.02), result.Airfoil.Points[3]);
        Assert.Contains(result.Warnings, w => w.Contains("時計回り", StringComparison.Ordinal));
    }

    [Fact]
    public void ParseDat_DuplicateConsecutivePointsAndTrailingEdgeGap_DeduplicatesAndClosesGapWithWarnings()
    {
        const string datWithDuplicatesAndGap = """
            GapAndDup
            1.000000  0.005000
            0.500000  0.080000
            0.500000  0.080000
            0.000000  0.000000
            0.500000 -0.020000
            1.000000 -0.005000
            """;

        var result = AirfoilParser.ParseDat(datWithDuplicatesAndGap);

        // 重複点 (0.5, 0.08) が 1 点除去され、後縁閉じで始点が末尾に追加される (6 - 1 + 1 = 6 点)
        Assert.Equal(6, result.Airfoil.Points.Count);
        Assert.Equal(0.01, result.Airfoil.TrailingEdgeGap, precision: 9);
        Assert.Equal(result.Airfoil.Points[0], result.Airfoil.Points[^1]);
        Assert.Contains(result.Warnings, w => w.Contains("連続重複点", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("後縁ギャップ", StringComparison.Ordinal));
    }

    [Fact]
    public void ParseDat_And_ParseCsv_RejectNaNAndInsufficientPoints()
    {
        const string datWithNaN = """
            BadNaN
            1.0 0.0
            NaN 0.05
            0.0 0.0
            0.5 -0.02
            """;

        const string csvWithNaN = """
            x,y
            1.0,0.0
            0.5,NaN
            0.0,0.0
            0.5,-0.02
            """;

        const string tooFewPoints = """
            TooFew
            1.0 0.0
            0.0 0.0
            0.5 -0.02
            """;

        const string tooFewAfterDedup = """
            TooFewDedup
            1.0 0.0
            1.0 0.0
            0.0 0.0
            0.5 -0.02
            """;

        Assert.Throws<FormatException>(() => AirfoilParser.ParseDat(datWithNaN));
        Assert.Throws<FormatException>(() => AirfoilParser.ParseCsv(csvWithNaN, "BadCsv"));
        Assert.Throws<FormatException>(() => AirfoilParser.ParseDat(tooFewPoints));
        Assert.Throws<FormatException>(() => AirfoilParser.ParseDat(tooFewAfterDedup));
    }

    [Fact]
    public void PlaneProject_Validate_ChecksEmbeddedAirfoilReferences()
    {
        var validAirfoil = AirfoilParser.ParseDat("""
            MH32
            1.0 0.0
            0.5 0.07
            0.0 0.0
            0.5 -0.02
            1.0 0.0
            """).Airfoil;

        var validProject = PlaneProject.CreateNew("AirfoilRefTest") with
        {
            Airfoils = [validAirfoil],
            Parts =
            [
                new WingPart
                {
                    Name = "MainWing",
                    Kind = PartKind.MainWing,
                    Sections =
                    [
                        new WingSection(0.0, 180.0, 0.0, AirfoilId: validAirfoil.Id),
                        new WingSection(500.0, 120.0, 20.0, AirfoilId: validAirfoil.Id)
                    ]
                }
            ]
        };

        validProject.Validate();

        var missingAirfoilId = Guid.NewGuid();
        var invalidProject = validProject with
        {
            Parts =
            [
                new WingPart
                {
                    Name = "MainWing",
                    Kind = PartKind.MainWing,
                    Sections =
                    [
                        new WingSection(0.0, 180.0, 0.0, AirfoilId: missingAirfoilId)
                    ]
                }
            ]
        };

        var ex = Assert.Throws<InvalidOperationException>(() => invalidProject.Validate());
        Assert.Contains(missingAirfoilId.ToString(), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseCsv_FirstRowWithNaN_ThrowsFormatExceptionInsteadOfSkippingAsHeader()
    {
        const string csvWithFirstRowNaN = """
            NaN,0.1
            1.0,0.0
            0.5,0.08
            0.0,0.0
            0.5,-0.02
            1.0,0.0
            """;

        Assert.Throws<FormatException>(() => AirfoilParser.ParseCsv(csvWithFirstRowNaN, "FirstRowNaN"));
    }

    [Fact]
    public void ParseDat_SkipsCommentLinesAndWarnsWhenCoordinatesExceedUnitRange()
    {
        const string datWithCommentsAndMmScale = """
            # Leading comment before name
            WideScaleAirfoil
            # Comment before coordinates
             100.0   0.0
              50.0   8.0
               0.0   0.0
              50.0  -2.0
             100.0   0.0
            """;

        var result = AirfoilParser.ParseDat(datWithCommentsAndMmScale);

        Assert.Equal("WideScaleAirfoil", result.Airfoil.Name);
        Assert.Equal(5, result.Airfoil.Points.Count);
        Assert.Contains(result.Warnings, w => w.Contains("正規化範囲", StringComparison.Ordinal));
    }

    [Fact]
    public void CustomPart_Validate_RequireClosedLoop_RejectsOpenContour()
    {
        var openCustomPart = new CustomPart
        {
            Name = "OpenFrame",
            Kind = PartKind.Custom,
            RequireClosedLoop = true,
            Segments =
            [
                new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(20.0, 0.0)),
                new LineSegment2D(new Point2D(20.0, 0.0), new Point2D(20.0, 10.0))
            ]
        };

        Assert.Throws<InvalidOperationException>(() => openCustomPart.Validate());
    }

    [Fact]
    public void FuselagePart_Validate_RejectsNonAscendingStationsAndOverlappingHollowZones()
    {
        var nonAscendingStations = new FuselagePart
        {
            Name = "BadStations",
            Kind = PartKind.Fuselage,
            Stations =
            [
                new FuselageStation(100.0, SectionPresetKind.Ellipse, 20.0, 10.0, 10.0),
                new FuselageStation(100.0, SectionPresetKind.Ellipse, 25.0, 12.0, 12.0)
            ]
        };
        Assert.Throws<ArgumentException>(() => nonAscendingStations.Validate());

        var overlappingHollows = new FuselagePart
        {
            Name = "BadHollows",
            Kind = PartKind.Fuselage,
            HollowZones =
            [
                new HollowZone(20.0, 80.0, WallThicknessMm: 8.0),
                new HollowZone(70.0, 120.0, WallThicknessMm: 8.0)
            ]
        };
        Assert.Throws<ArgumentException>(() => overlappingHollows.Validate());
    }

    [Theory]
    [InlineData(-273.15)]
    [InlineData(-300.0)]
    public void AeroEnvironmentSettings_Validate_RejectsAbsoluteZeroOrLowerTemperature(double temperatureC)
    {
        var settings = new AeroEnvironmentSettings(TemperatureC: temperatureC);
        Assert.Throws<ArgumentOutOfRangeException>(() => settings.Validate());
    }

    [Fact]
    public void ParseDat_XgagSeligWithUtf8Bom_ParsesNormalizedCounterClockwise()
    {
        const string xgagDat = "\uFEFFXGAGf7\r\n" +
            " 1.0  -0.0018 \r\n" +
            " 0.70  0.0372 \r\n" +
            " 0.30  0.0450 \r\n" +
            " 0.00  0.0000 \r\n" +
            " 0.30 -0.0120 \r\n" +
            " 0.70 -0.0040 \r\n" +
            " 1.0  -0.0018 \r\n";

        var result = AirfoilParser.ParseDat(xgagDat, fallbackName: "圧倒的揚力");

        Assert.Equal("XGAGf7", result.Airfoil.Name);
        Assert.Equal(AirfoilFormat.Selig, result.Airfoil.OriginalFormat);
        Assert.True(AirfoilParser.ComputeSignedArea(result.Airfoil.Points) > 0.0);
        Assert.Equal(7, result.Airfoil.Points.Count);
    }
}
