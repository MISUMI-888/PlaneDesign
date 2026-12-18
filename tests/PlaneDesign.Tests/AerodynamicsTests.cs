using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Models;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class AerodynamicsTests
{
    private const double DefaultTolerance = 1e-4;

    [Theory]
    [InlineData(0.0, 1.293, 1.333e-5)]
    [InlineData(10.0, 1.247, 1.421e-5)]
    [InlineData(20.0, 1.205, 1.512e-5)]
    [InlineData(30.0, 1.165, 1.604e-5)]
    public void AtmosphereModel_MatchesXlsxTableWithinHalfPercent(
        double temperatureC,
        double expectedRho,
        double expectedNu)
    {
        var settings = new AeroEnvironmentSettings(TemperatureC: temperatureC, PressureHpa: 1013.25);

        var props = AtmosphereModel.Compute(settings);

        Assert.False(props.IsDensityOverridden);
        Assert.False(props.IsViscosityOverridden);

        var rhoRelError = Math.Abs(props.DensityKgM3 - expectedRho) / expectedRho;
        var nuRelError = Math.Abs(props.KinematicViscosityM2S - expectedNu) / expectedNu;

        Assert.True(rhoRelError <= 0.005, $"Density relative error {rhoRelError:P4} exceeded 0.5% at {temperatureC}°C.");
        Assert.True(nuRelError <= 0.005, $"Viscosity relative error {nuRelError:P4} exceeded 0.5% at {temperatureC}°C.");
    }

    [Fact]
    public void AtmosphereModel_OverridesAreRespected()
    {
        var densityOnly = AtmosphereModel.Compute(new AeroEnvironmentSettings(
            TemperatureC: 20.0,
            PressureHpa: 1013.25,
            DensityOverrideKgM3: 1.25));

        Assert.True(densityOnly.IsDensityOverridden);
        Assert.False(densityOnly.IsViscosityOverridden);
        Assert.Equal(1.25, densityOnly.DensityKgM3, precision: 12);

        var baseline = AtmosphereModel.Compute(new AeroEnvironmentSettings(TemperatureC: 20.0, PressureHpa: 1013.25));
        Assert.NotEqual(baseline.KinematicViscosityM2S, densityOnly.KinematicViscosityM2S);

        var bothOverridden = AtmosphereModel.Compute(new AeroEnvironmentSettings(
            TemperatureC: 20.0,
            PressureHpa: 1013.25,
            DensityOverrideKgM3: 1.18,
            KinematicViscosityOverrideM2S: 1.55e-5));

        Assert.True(bothOverridden.IsDensityOverridden);
        Assert.True(bothOverridden.IsViscosityOverridden);
        Assert.Equal(1.18, bothOverridden.DensityKgM3, precision: 12);
        Assert.Equal(1.55e-5, bothOverridden.KinematicViscosityM2S, precision: 12);
    }

    [Fact]
    public void CalculateXlsxCompat_MainSheetRegression_MatchesExactValues()
    {
        var input = new XlsxAeroInput(
            RootChordM: 0.23,
            MidChordM: 0.23,
            TipChordM: 0.155,
            InnerHalfSpanM: 0.05,
            OuterHalfSpanM: 0.45,
            FuselageWidthM: 0.08,
            RootCl: 1.0,
            MidCl: 1.0,
            TipCl: 1.0,
            HTailRootChordM: 0.1,
            HTailTipChordM: 0.06,
            HTailHalfSpanM: 0.17,
            VTailAreaM2: 0.01225,
            HTailMomentArmM: 0.515,
            VTailMomentArmM: 0.546,
            AircraftMassKg: 0.2,
            DensityKgM3: 1.205,
            KinematicViscosityM2S: 1.512e-5);

        var result = AerodynamicsCalculator.CalculateXlsxCompat(input);

        Assert.InRange(Math.Abs(result.ExposedWingAreaM2 - 0.19625), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.TotalWingSpanM - 1.08), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.MeanChordCompatM - 0.19625), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.AspectRatioCompat - 5.94343949), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.CruiseSpeedMs - 4.07348520), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.RepresentativeRe - 52871.7904), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.WingLoadingKgM2 - 1.01910828), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.WingLoadingGDm2 - 10.1910828), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.HTailAreaM2 - 0.0272), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.HTailVolumeCoeffCh - 0.36371131), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.VTailVolumeCoeffCv - 0.03155697), 0.0, DefaultTolerance);
        Assert.Empty(result.Warnings);
    }

    // メモ蘭シートには P-51 の入力欄 D4=0.5 と貼付済み出力欄 (c_root=0.26 相当) の差異や、
    // E-767 の揚力係数欄省略（貼付値は spanWeightedCl=28/27 すなわち RootCl=1.3 相当）がある。
    // ここでは貼付済みリファレンス値の完全回帰検証を行い、c_root=0.5 / CL=1.0 の数式一致も別テストで検証する。
    [Theory]
    [InlineData("P-51 (ref c_root=0.26)", 0.26, 0.225, 0.13, 0.1, 0.42, 0.1, 1.0, 0.18, 0.06, 0.21, 0.02, 0.435, 0.45, 0.2, 0.1976, 1.14, 0.19, 51012.82, 1.012146, 0.0504, 0.583955, 0.039953, 4.059546)]
    [InlineData("P-40", 0.2, 0.1, 0.0, 0.35, 0.0, 0.1, 1.0, 0.16, 0.05, 0.135, 0.015, 0.385, 0.385, 0.2, 0.105, 0.8, 0.15, 55247.90, 1.904762, 0.02835, 0.693, 0.06875, 5.568989)]
    [InlineData("E-767 (ref CL_root=1.3)", 0.42, 0.3, 0.1, 0.2, 0.61, 0.2, 1.3, 0.2, 0.06, 0.315, 0.0715, 0.385, 0.385, 0.4, 0.388, 1.82, 0.239506, 63729.12, 1.030928, 0.0819, 0.339310, 0.038982, 4.023213)]
    [InlineData("P-51 egg", 0.17, 0.085, 0.0, 0.2, 0.0, 0.16, 1.0, 0.1, 0.05, 0.15, 0.014, 0.202, 0.26, 0.15, 0.051, 0.56, 0.1275, 58354.58, 2.941176, 0.0225, 0.698962, 0.127451, 6.920166)]
    public void CalculateXlsxCompat_MemoSheetAircraft_MatchesExactValues(
        string _,
        double cRoot,
        double cMid,
        double cTip,
        double bIn,
        double bOut,
        double wFuse,
        double rootCl,
        double chRoot,
        double chTip,
        double bh,
        double sv,
        double lh,
        double lv,
        double massKg,
        double expectedS,
        double expectedB,
        double expectedCMean,
        double expectedRe,
        double expectedWl,
        double expectedSh,
        double expectedCh,
        double expectedCv,
        double expectedV)
    {
        var input = new XlsxAeroInput(
            RootChordM: cRoot,
            MidChordM: cMid,
            TipChordM: cTip,
            InnerHalfSpanM: bIn,
            OuterHalfSpanM: bOut,
            FuselageWidthM: wFuse,
            RootCl: rootCl,
            MidCl: 1.0,
            TipCl: 1.0,
            HTailRootChordM: chRoot,
            HTailTipChordM: chTip,
            HTailHalfSpanM: bh,
            VTailAreaM2: sv,
            HTailMomentArmM: lh,
            VTailMomentArmM: lv,
            AircraftMassKg: massKg);

        var result = AerodynamicsCalculator.CalculateXlsxCompat(input);

        Assert.InRange(Math.Abs(result.ExposedWingAreaM2 - expectedS), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.TotalWingSpanM - expectedB), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.MeanChordCompatM - expectedCMean), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.RepresentativeRe - expectedRe), 0.0, 0.01);
        Assert.InRange(Math.Abs(result.WingLoadingKgM2 - expectedWl), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.HTailAreaM2 - expectedSh), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.HTailVolumeCoeffCh - expectedCh), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.VTailVolumeCoeffCv - expectedCv), 0.0, DefaultTolerance);
        Assert.InRange(Math.Abs(result.CruiseSpeedMs - expectedV), 0.0, DefaultTolerance);
    }

    [Fact]
    public void CalculateXlsxCompat_MemoSheetE767WithUniformCl1_ComputesConsistentSpeedAndRe()
    {
        var input = new XlsxAeroInput(
            RootChordM: 0.42,
            MidChordM: 0.3,
            TipChordM: 0.1,
            InnerHalfSpanM: 0.2,
            OuterHalfSpanM: 0.61,
            FuselageWidthM: 0.2,
            RootCl: 1.0,
            MidCl: 1.0,
            TipCl: 1.0,
            HTailRootChordM: 0.2,
            HTailTipChordM: 0.06,
            HTailHalfSpanM: 0.315,
            VTailAreaM2: 0.0715,
            HTailMomentArmM: 0.385,
            VTailMomentArmM: 0.385,
            AircraftMassKg: 0.4);

        var result = AerodynamicsCalculator.CalculateXlsxCompat(input);

        const double expectedS = 0.388;
        const double expectedCMean = 0.194 / 0.81;
        var expectedV = Math.Sqrt(2.0 * 0.4 * AerodynamicsCalculator.GravityMs2 / (1.205 * expectedS));
        var expectedRe = expectedV * expectedCMean / 1.512e-5;

        Assert.InRange(Math.Abs(result.ExposedWingAreaM2 - expectedS), 0.0, 1e-6);
        Assert.InRange(Math.Abs(result.TotalWingSpanM - 1.82), 0.0, 1e-6);
        Assert.InRange(Math.Abs(result.MeanChordCompatM - expectedCMean), 0.0, 1e-6);
        Assert.InRange(Math.Abs(result.CruiseSpeedMs - expectedV), 0.0, 1e-6);
        Assert.InRange(Math.Abs(result.RepresentativeRe - expectedRe), 0.0, 1e-3);
    }

    [Fact]
    public void CalculateXlsxCompat_MemoSheetP51WithRootChord050_ComputesConsistentAreaAndCoefficients()
    {
        var input = new XlsxAeroInput(
            RootChordM: 0.5,
            MidChordM: 0.225,
            TipChordM: 0.13,
            InnerHalfSpanM: 0.1,
            OuterHalfSpanM: 0.42,
            FuselageWidthM: 0.1,
            RootCl: 1.0,
            MidCl: 1.0,
            TipCl: 1.0,
            HTailRootChordM: 0.18,
            HTailTipChordM: 0.06,
            HTailHalfSpanM: 0.21,
            VTailAreaM2: 0.02,
            HTailMomentArmM: 0.435,
            VTailMomentArmM: 0.45,
            AircraftMassKg: 0.2);

        var result = AerodynamicsCalculator.CalculateXlsxCompat(input);

        const double expectedS = 0.2216;
        const double expectedB = 1.14;
        const double expectedCMean = 0.1108 / 0.52;
        var expectedV = Math.Sqrt(2.0 * 0.2 * AerodynamicsCalculator.GravityMs2 / (1.205 * expectedS));
        var expectedRe = expectedV * expectedCMean / 1.512e-5;

        Assert.InRange(Math.Abs(result.ExposedWingAreaM2 - expectedS), 0.0, 1e-6);
        Assert.InRange(Math.Abs(result.TotalWingSpanM - expectedB), 0.0, 1e-6);
        Assert.InRange(Math.Abs(result.MeanChordCompatM - expectedCMean), 0.0, 1e-6);
        Assert.InRange(Math.Abs(result.CruiseSpeedMs - expectedV), 0.0, 1e-6);
        Assert.InRange(Math.Abs(result.RepresentativeRe - expectedRe), 0.0, 1e-3);
    }

    [Fact]
    public void CalculateXlsxCompat_EllipticalWing_MatchesAreaAndMacPosition()
    {
        var input = new XlsxAeroInput(
            RootChordM: 0.15,
            MidChordM: 0.12,
            TipChordM: 0.0,
            InnerHalfSpanM: 0.45,
            OuterHalfSpanM: 0.0,
            FuselageWidthM: 0.0,
            RootCl: 1.0,
            MidCl: 1.0,
            TipCl: 1.0,
            HTailRootChordM: 0.1,
            HTailTipChordM: 0.06,
            HTailHalfSpanM: 0.15,
            VTailAreaM2: 0.01,
            HTailMomentArmM: 0.45,
            VTailMomentArmM: 0.45,
            AircraftMassKg: 0.15,
            IsEllipticalWing: true);

        var result = AerodynamicsCalculator.CalculateXlsxCompat(input);

        Assert.InRange(Math.Abs(result.TotalWingSpanM - 0.9), 0.0, 1e-8);
        Assert.InRange(Math.Abs(result.ExposedWingAreaM2 - 0.10602875), 0.0, 1e-6);
        Assert.NotNull(result.EllipticalMacPositionM);
        Assert.InRange(Math.Abs(result.EllipticalMacPositionM!.Value - 0.19098593), 0.0, 1e-6);
    }

    [Fact]
    public void ComputeExactWingMetrics_ThreePanelWing_IntegratesExactMacAndSpanPosition()
    {
        var wing = new WingPart
        {
            Name = "ThreePanelMain",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(100.0, 0.0, 0.0),
            Sections =
            [
                new WingSection(0.0, 240.0, 0.0),
                new WingSection(150.0, 200.0, 10.0),
                new WingSection(350.0, 160.0, 30.0),
                new WingSection(500.0, 100.0, 60.0)
            ]
        };

        var atmosphere = AtmosphereModel.Compute(new AeroEnvironmentSettings(TemperatureC: 20.0, PressureHpa: 1013.25));
        var result = AerodynamicsCalculator.ComputeExactWingMetrics(
            mainWing: wing,
            fuselageWidthMm: 80.0,
            aircraftMassKg: 0.25,
            cl: 1.0,
            atmosphere: atmosphere);

        // 各パネルの厳密解析積分値 (片翼 mm^2 / mm^3)
        static (double Area, double MacInt, double SpanMom, double LeXMom) Panel(
            double y0, double y1, double c0, double c1, double x0, double x1)
        {
            var dy = y1 - y0;
            return (
                0.5 * (c0 + c1) * dy,
                dy * (c0 * c0 + c0 * c1 + c1 * c1) / 3.0,
                dy * (y0 * (2.0 * c0 + c1) + y1 * (c0 + 2.0 * c1)) / 6.0,
                dy * (x0 * (2.0 * c0 + c1) + x1 * (c0 + 2.0 * c1)) / 6.0);
        }

        var p1 = Panel(0.0, 150.0, 240.0, 200.0, 100.0, 110.0);
        var p2 = Panel(150.0, 350.0, 200.0, 160.0, 110.0, 130.0);
        var p3 = Panel(350.0, 500.0, 160.0, 100.0, 130.0, 160.0);

        var halfAreaMm2 = p1.Area + p2.Area + p3.Area;
        var expectedTotalAreaM2 = 2.0 * halfAreaMm2 * 1e-6;
        var expectedMacM = ((p1.MacInt + p2.MacInt + p3.MacInt) / halfAreaMm2) * 1e-3;
        var expectedMacSpanM = ((p1.SpanMom + p2.SpanMom + p3.SpanMom) / halfAreaMm2) * 1e-3;
        var expectedMacLeXMm = (p1.LeXMom + p2.LeXMom + p3.LeXMom) / halfAreaMm2;

        // 胴体幅 80mm (片側 40mm) 外側の露呈面積
        var tClip = (40.0 - 0.0) / 150.0;
        var cAt40 = 240.0 + (200.0 - 240.0) * tClip;
        var exposedP1 = 0.5 * (cAt40 + 200.0) * (150.0 - 40.0);
        var expectedExposedAreaM2 = 2.0 * (exposedP1 + p2.Area + p3.Area) * 1e-6;

        Assert.InRange(Math.Abs(result.TotalWingAreaM2 - expectedTotalAreaM2), 0.0, 1e-9);
        Assert.InRange(Math.Abs(result.ExposedWingAreaM2 - expectedExposedAreaM2), 0.0, 1e-9);
        Assert.InRange(Math.Abs(result.TotalWingSpanM - 1.0), 0.0, 1e-9);
        Assert.InRange(Math.Abs(result.ExactMacM - expectedMacM), 0.0, 1e-9);
        Assert.InRange(Math.Abs(result.MacSpanPositionM - expectedMacSpanM), 0.0, 1e-9);
        Assert.InRange(Math.Abs(result.MacLeadingEdgeXMm - expectedMacLeXMm), 0.0, 1e-9);
    }

    [Fact]
    public void ComputeExactWingMetrics_VTailAngled_ProjectsHorizontalCos2AndVerticalSin2()
    {
        const double dihedralDeg = 35.0;
        var dihedralRad = dihedralDeg * Math.PI / 180.0;

        var mainWing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = Point3D.Zero,
            Sections =
            [
                new WingSection(0.0, 200.0, 0.0),
                new WingSection(500.0, 150.0, 15.0)
            ]
        };

        var vTailAngled = new WingPart
        {
            Name = "VTail",
            Kind = PartKind.VTailAngled,
            Role = PartRole.VTail,
            Symmetry = true,
            Origin = new Point3D(500.0, 0.0, 20.0),
            Sections =
            [
                new WingSection(0.0, 100.0, 0.0, DihedralDeg: dihedralDeg),
                new WingSection(150.0, 60.0, 15.0, DihedralDeg: dihedralDeg)
            ]
        };

        var atmosphere = AtmosphereModel.Compute(new AeroEnvironmentSettings());
        var result = AerodynamicsCalculator.ComputeExactWingMetrics(
            mainWing: mainWing,
            fuselageWidthMm: 60.0,
            aircraftMassKg: 0.2,
            cl: 1.0,
            atmosphere: atmosphere,
            hTail: vTailAngled,
            vTail: null);

        // 投影面積 (両翼): 2 * 0.5 * (0.10 + 0.06) * 0.15 = 0.024 m^2
        // 実面積 Sv = ProjectedArea / cos(delta)
        var projectedAreaM2 = 2.0 * 0.5 * (0.10 + 0.06) * 0.15;
        var actualAreaSvM2 = projectedAreaM2 / Math.Cos(dihedralRad);
        var expectedH = actualAreaSvM2 * Math.Pow(Math.Cos(dihedralRad), 2);
        var expectedV = actualAreaSvM2 * Math.Pow(Math.Sin(dihedralRad), 2);

        Assert.InRange(Math.Abs(result.HTailAreaM2 - expectedH), 0.0, 1e-9);
        Assert.InRange(Math.Abs(result.VTailAreaM2 - expectedV), 0.0, 1e-9);
        Assert.InRange(Math.Abs((result.HTailAreaM2 + result.VTailAreaM2) - actualAreaSvM2), 0.0, 1e-9);
        Assert.True(result.HTailVolumeCoeffCh > 0.0);
        Assert.True(result.VTailVolumeCoeffCv > 0.0);
    }

    [Fact]
    public void CalculateXlsxCompat_LowReThresholds_EmitsCautionAndSeparationRiskWarnings()
    {
        // 代表 Re < 50,000 かつ翼端 Re > 28,000 のケース
        var below50kOnly = new XlsxAeroInput(
            RootChordM: 0.18,
            MidChordM: 0.16,
            TipChordM: 0.12,
            InnerHalfSpanM: 0.15,
            OuterHalfSpanM: 0.30,
            FuselageWidthM: 0.06,
            RootCl: 1.0,
            MidCl: 1.0,
            TipCl: 1.0,
            HTailRootChordM: 0.09,
            HTailTipChordM: 0.06,
            HTailHalfSpanM: 0.15,
            VTailAreaM2: 0.012,
            HTailMomentArmM: 0.45,
            VTailMomentArmM: 0.45,
            AircraftMassKg: 0.18);

        var resCaution = AerodynamicsCalculator.CalculateXlsxCompat(below50kOnly);
        Assert.True(resCaution.RepresentativeRe < 50_000.0);
        Assert.True(resCaution.TipRe > 28_000.0);
        Assert.Contains(resCaution.Warnings, w => w.Contains("50,000 未満", StringComparison.Ordinal));
        Assert.DoesNotContain(resCaution.Warnings, w => w.Contains("<= 28,000", StringComparison.Ordinal));

        // 翼端 Re <= 28,000 かつ代表 Re <= 28,000 のケース
        var separationRisk = below50kOnly with
        {
            RootChordM = 0.09,
            MidChordM = 0.08,
            TipChordM = 0.05,
            AircraftMassKg = 0.05
        };

        var resRisk = AerodynamicsCalculator.CalculateXlsxCompat(separationRisk);
        Assert.True(resRisk.RepresentativeRe <= 28_000.0);
        Assert.True(resRisk.TipRe <= 28_000.0);
        Assert.Contains(resRisk.Warnings, w => w.Contains("50,000 未満", StringComparison.Ordinal));
        Assert.Contains(resRisk.Warnings, w => w.Contains("<= 28,000", StringComparison.Ordinal));
        Assert.Contains(resRisk.Warnings, w => w.Contains("翼端", StringComparison.Ordinal));
    }

    [Fact]
    public void CalculateXlsxCompat_SpeedOverrideDiscrepancy_EmitsWarningAndUsesOverrideForSections()
    {
        var input = new XlsxAeroInput(
            RootChordM: 0.23,
            MidChordM: 0.23,
            TipChordM: 0.155,
            InnerHalfSpanM: 0.05,
            OuterHalfSpanM: 0.45,
            FuselageWidthM: 0.08,
            RootCl: 1.0,
            MidCl: 1.0,
            TipCl: 1.0,
            HTailRootChordM: 0.1,
            HTailTipChordM: 0.06,
            HTailHalfSpanM: 0.17,
            VTailAreaM2: 0.01225,
            HTailMomentArmM: 0.515,
            VTailMomentArmM: 0.546,
            AircraftMassKg: 0.2,
            AssumedSpeedOverrideMs: 8.0);

        var result = AerodynamicsCalculator.CalculateXlsxCompat(input);

        Assert.Equal(8.0, result.ReferenceSpeedForSectionReMs, precision: 9);
        Assert.True(Math.Abs(result.CruiseSpeedMs - 4.07348520) < 1e-4);
        Assert.Equal(8.0 * 0.23 / 1.512e-5, result.RootRe, precision: 4);
        Assert.Contains(result.Warnings, w => w.Contains("想定機速", StringComparison.Ordinal) && w.Contains("差異", StringComparison.Ordinal));
    }

    [Fact]
    public void CalculateFromProject_CanardConfiguration_EmitsCanardWarning()
    {
        var mainWing = CreateSimpleWing("MainWing", PartKind.MainWing, PartRole.MainWing, originX: 300.0, originY: 0.0, spanMm: 450.0, chordMm: 180.0);
        var canard = CreateSimpleWing("Canard", PartKind.Canard, PartRole.Canard, originX: 50.0, originY: 0.0, spanMm: 150.0, chordMm: 90.0);
        var vTail = CreateSimpleWing("Fin", PartKind.VTail, PartRole.VerticalTail, originX: 480.0, originY: 0.0, spanMm: 110.0, chordMm: 100.0);

        var project = PlaneProject.CreateNew("CanardTest") with
        {
            Parts = [mainWing, canard, vTail]
        };

        var summary = AerodynamicsCalculator.CalculateFromProject(project, new ProjectAeroOptions(AircraftMassKg: 0.22));

        Assert.True(summary.Exact.HTailAreaM2 > 0.0);
        Assert.Contains(summary.Warnings, w => w.Contains("カナード機構成", StringComparison.Ordinal));
    }

    [Fact]
    public void CalculateFromProject_TaillessConfiguration_EmitsTaillessWarningAndZeroTailCoefficients()
    {
        var mainWing = CreateSimpleWing("FlyingWing", PartKind.MainWing, PartRole.MainWing, originX: 100.0, originY: 0.0, spanMm: 500.0, chordMm: 200.0);
        var project = PlaneProject.CreateNew("TaillessTest") with
        {
            Parts = [mainWing]
        };

        var summary = AerodynamicsCalculator.CalculateFromProject(project, new ProjectAeroOptions(AircraftMassKg: 0.2));

        Assert.Equal(0.0, summary.Exact.HTailAreaM2, precision: 9);
        Assert.Equal(0.0, summary.Exact.VTailAreaM2, precision: 9);
        Assert.Equal(0.0, summary.Exact.HTailVolumeCoeffCh, precision: 9);
        Assert.Equal(0.0, summary.Exact.VTailVolumeCoeffCv, precision: 9);
        Assert.Contains(summary.Warnings, w => w.Contains("無尾翼機", StringComparison.Ordinal));
    }

    [Fact]
    public void CalculateFromProject_TwinFinConfiguration_EmitsTwinFinWarning()
    {
        var mainWing = CreateSimpleWing("MainWing", PartKind.MainWing, PartRole.MainWing, originX: 150.0, originY: 0.0, spanMm: 500.0, chordMm: 200.0);
        var hTail = CreateSimpleWing("HTail", PartKind.HTail, PartRole.HorizontalTail, originX: 600.0, originY: 0.0, spanMm: 160.0, chordMm: 90.0);
        var twinFin = CreateSimpleWing("TwinFin", PartKind.VTail, PartRole.VerticalTail, originX: 600.0, originY: 160.0, spanMm: 95.0, chordMm: 90.0, symmetry: true);

        var project = PlaneProject.CreateNew("TwinFinTest") with
        {
            Parts = [mainWing, hTail, twinFin]
        };

        var summary = AerodynamicsCalculator.CalculateFromProject(project, new ProjectAeroOptions(AircraftMassKg: 0.25));

        Assert.True(summary.Exact.VTailAreaM2 > 0.0);
        Assert.Contains(summary.Warnings, w => w.Contains("双垂直尾翼構成", StringComparison.Ordinal));
    }

    [Fact]
    public void ComputeExactWingMetrics_WingWithDihedral_ReflectsDevelopedPanelLengthInArea()
    {
        const double dihedralDeg = 30.0;
        var flatWing = new WingPart
        {
            Name = "FlatWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = Point3D.Zero,
            Sections =
            [
                new WingSection(0.0, 200.0, 0.0, DihedralDeg: 0.0),
                new WingSection(500.0, 200.0, 0.0, DihedralDeg: 0.0)
            ]
        };

        var dihedralWing = new WingPart
        {
            Name = "DihedralWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = Point3D.Zero,
            Sections =
            [
                new WingSection(0.0, 200.0, 0.0, DihedralDeg: dihedralDeg),
                new WingSection(500.0, 200.0, 0.0, DihedralDeg: dihedralDeg)
            ]
        };

        var atmosphere = AtmosphereModel.Compute(new AeroEnvironmentSettings());
        var flatResult = AerodynamicsCalculator.ComputeExactWingMetrics(
            flatWing, fuselageWidthMm: 0.0, aircraftMassKg: 0.2, cl: 1.0, atmosphere: atmosphere);
        var dihedralResult = AerodynamicsCalculator.ComputeExactWingMetrics(
            dihedralWing, fuselageWidthMm: 0.0, aircraftMassKg: 0.2, cl: 1.0, atmosphere: atmosphere);

        var expectedDevelopedAreaM2 = 2.0 * 0.2 * (0.5 / Math.Cos(dihedralDeg * Math.PI / 180.0));
        Assert.InRange(Math.Abs(flatResult.TotalWingAreaM2 - 0.2), 0.0, 1e-9);
        Assert.InRange(Math.Abs(dihedralResult.TotalWingAreaM2 - expectedDevelopedAreaM2), 0.0, 1e-9);
        Assert.InRange(Math.Abs(dihedralResult.ExposedWingAreaM2 - expectedDevelopedAreaM2), 0.0, 1e-9);
        Assert.True(dihedralResult.TotalWingAreaM2 > flatResult.TotalWingAreaM2);
    }

    [Fact]
    public void CalculateFromProject_ZeroExposedWingAreaInsideFuselage_ReturnsDegenerateCompatWithoutThrowing()
    {
        var fuselage = new FuselagePart
        {
            Name = "WideFuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 200.0, 50.0, 50.0),
                new FuselageStation(500.0, SectionPresetKind.Ellipse, 200.0, 50.0, 50.0)
            ]
        };

        var buriedWing = CreateSimpleWing(
            "BuriedWing",
            PartKind.MainWing,
            PartRole.MainWing,
            originX: 120.0,
            originY: 0.0,
            spanMm: 80.0,
            chordMm: 150.0);

        var project = PlaneProject.CreateNew("ZeroExposedArea") with
        {
            Parts = [fuselage, buriedWing]
        };

        var summary = AerodynamicsCalculator.CalculateFromProject(project, new ProjectAeroOptions(AircraftMassKg: 0.2));

        Assert.Equal(0.0, summary.Exact.ExposedWingAreaM2, precision: 9);
        Assert.Equal(0.0, summary.Compat.ExposedWingAreaM2, precision: 9);
        Assert.Equal(0.0, summary.Compat.CruiseSpeedMs, precision: 9);
        Assert.Equal(0.0, summary.Compat.RepresentativeRe, precision: 9);
        Assert.Contains(summary.Warnings, w => w.Contains("露呈主翼面積が 0", StringComparison.Ordinal));
        Assert.Contains(summary.Warnings, w => w.Contains("露出面積 0", StringComparison.Ordinal));
    }

    [Fact]
    public void ComputeExactWingMetrics_LowReTipAndTail_EmitsSectionLowReWarningsIndependently()
    {
        var mainWing = new WingPart
        {
            Name = "TaperedWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Symmetry = true,
            Origin = new Point3D(100.0, 0.0, 0.0),
            Sections =
            [
                new WingSection(0.0, 300.0, 0.0),
                new WingSection(500.0, 40.0, 50.0)
            ]
        };

        var hTail = new WingPart
        {
            Name = "SmallHTail",
            Kind = PartKind.HTail,
            Role = PartRole.HorizontalTail,
            Symmetry = true,
            Origin = new Point3D(550.0, 0.0, 0.0),
            Sections =
            [
                new WingSection(0.0, 60.0, 0.0),
                new WingSection(150.0, 35.0, 10.0)
            ]
        };

        var atmosphere = AtmosphereModel.Compute(new AeroEnvironmentSettings());
        var result = AerodynamicsCalculator.ComputeExactWingMetrics(
            mainWing: mainWing,
            fuselageWidthMm: 60.0,
            aircraftMassKg: 0.35,
            cl: 1.0,
            atmosphere: atmosphere,
            hTail: hTail);

        Assert.True(result.RepresentativeRe >= 50_000.0);
        Assert.Contains(result.Warnings, w => w.Contains("<= 28,000", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("主翼翼端", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("水平尾翼最小翼弦", StringComparison.Ordinal));
    }

    private static WingPart CreateSimpleWing(
        string name,
        PartKind kind,
        PartRole role,
        double originX,
        double originY,
        double spanMm,
        double chordMm,
        bool symmetry = true) =>
        new()
        {
            Name = name,
            Kind = kind,
            Role = role,
            Symmetry = symmetry,
            Origin = new Point3D(originX, originY, 0.0),
            Sections =
            [
                new WingSection(0.0, chordMm, 0.0),
                new WingSection(spanMm, chordMm * 0.7, 10.0)
            ]
        };
}
