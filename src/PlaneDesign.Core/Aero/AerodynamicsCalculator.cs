using System.Text.Json.Serialization;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Aero;

/// <summary>
/// 空力計算.xlsx と完全互換な入力パラメータ群（SI 単位: m, m^2, kg, m/s）。
/// </summary>
public sealed record XlsxAeroInput(
    double RootChordM,
    double MidChordM,
    double TipChordM,
    double InnerHalfSpanM,
    double OuterHalfSpanM,
    double FuselageWidthM,
    double RootCl,
    double MidCl,
    double TipCl,
    double HTailRootChordM,
    double HTailTipChordM,
    double HTailHalfSpanM,
    double VTailAreaM2,
    double HTailMomentArmM,
    double VTailMomentArmM,
    double AircraftMassKg,
    double DensityKgM3 = 1.205,
    double KinematicViscosityM2S = 1.512e-5,
    double? AssumedSpeedOverrideMs = null,
    double FuselageLengthM = 0.0,
    bool IsEllipticalWing = false);

/// <summary>
/// 空力計算.xlsx 互換の空力計算結果。
/// </summary>
public sealed record CompatAeroResult(
    double ExposedWingAreaM2,
    double TotalWingSpanM,
    double MeanChordCompatM,
    double AspectRatioCompat,
    double SpanWeightedCl,
    double CruiseSpeedMs,
    double ReferenceSpeedForSectionReMs,
    double RepresentativeRe,
    double RootRe,
    double MidRe,
    double TipRe,
    double FuselageRe,
    double WingLoadingKgM2,
    double WingLoadingGDm2,
    double HTailAreaM2,
    double HTailVolumeCoeffCh,
    double VTailAreaM2,
    double VTailVolumeCoeffCv,
    double? EllipticalMacPositionM,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 任意セクション数のパネル積分から求めた厳密 MAC・全翼面積ベースの空力計算結果。
/// </summary>
public sealed record ExactAeroResult(
    double TotalWingAreaM2,
    double ExposedWingAreaM2,
    double TotalWingSpanM,
    double ExactMacM,
    double MacSpanPositionM,
    double MacLeadingEdgeXMm,
    double AspectRatioExact,
    double WingLoadingKgM2,
    double WingLoadingGDm2,
    double HTailAreaM2,
    double HTailVolumeCoeffCh,
    double VTailAreaM2,
    double VTailVolumeCoeffCv,
    double CruiseSpeedMs,
    double RepresentativeRe,
    IReadOnlyList<string> Warnings)
{
    [JsonIgnore]
    public double AerodynamicCenter25XMm => MacLeadingEdgeXMm + 0.25 * ExactMacM * 1000.0;
}

/// <summary>
/// プロジェクト全体に対する大気物性・xlsx 互換値・厳密値の統合サマリー。
/// </summary>
public sealed record ProjectAeroSummary(
    AtmosphereProperties Atmosphere,
    CompatAeroResult Compat,
    ExactAeroResult Exact,
    IReadOnlyList<string> Warnings);

/// <summary>
/// プロジェクトから空力計算を実行する際のパーツ選択・計算オプション。
/// </summary>
public sealed record ProjectAeroOptions(
    Guid? MainWingPartId = null,
    Guid? HTailPartId = null,
    Guid? VTailPartId = null,
    Guid? FuselagePartId = null,
    double AircraftMassKg = 0.2,
    double DefaultCl = 1.0,
    double? HTailMomentArmOverrideMm = null,
    double? VTailMomentArmOverrideMm = null);

/// <summary>
/// 空力計算.xlsx 互換計算および厳密 MAC 積分計算を行う純粋関数群。
/// </summary>
public static class AerodynamicsCalculator
{
    public const double GravityMs2 = 9.81;

    private const double MmToM = 0.001;
    private const double Mm2ToM2 = 1e-6;
    private const double LowReCautionThreshold = 50_000.0;
    private const double LowReSeparationRiskThreshold = 28_000.0;
    private const double SpeedDifferenceToleranceMs = 1e-3;
    private const double GeometryEpsilon = 1e-9;

    private readonly record struct WingIntegrationTotals(
        double AreaMm2,
        double MacIntegralMm3,
        double SpanMomentMm3,
        double LeXMomentMm3);

    private readonly record struct WingGeometryMetrics(
        double TotalAreaM2,
        double ExposedAreaM2,
        double TotalSpanM,
        double ExactMacMm,
        double MacSpanPositionM,
        double MacLeadingEdgeXMm,
        double AerodynamicCenter25XMm);

    public static CompatAeroResult CalculateXlsxCompat(XlsxAeroInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ValidateXlsxInput(input);

        var warnings = new List<string>();
        var halfExposedSpan = input.InnerHalfSpanM + input.OuterHalfSpanM;
        var totalSpan = halfExposedSpan * 2.0 + input.FuselageWidthM;
        NumericGuards.EnsurePositive(totalSpan, nameof(totalSpan));

        double exposedArea;
        double meanChord;
        double spanWeightedCl;
        double? ellipticalMacPosition;

        if (input.IsEllipticalWing)
        {
            NumericGuards.EnsurePositive(input.RootChordM, nameof(input.RootChordM));
            exposedArea = Math.PI * totalSpan * input.RootChordM / 4.0;
            meanChord = exposedArea / totalSpan;
            ellipticalMacPosition = 4.0 * totalSpan / (3.0 * Math.PI) / 2.0;
            if (input.FuselageWidthM > GeometryEpsilon)
            {
                warnings.Add(
                    "楕円翼モードで胴体幅が指定されていますが、空力計算.xlsx と同様に胴体幅を差し引かない全面積 (π·b·c_root/4) として算出しています。");
            }

            spanWeightedCl = halfExposedSpan > 0.0
                ? ComputeSpanWeightedTrapezoidMean(
                    input.RootCl,
                    input.MidCl,
                    input.TipCl,
                    input.InnerHalfSpanM,
                    input.OuterHalfSpanM)
                : input.RootCl;
        }
        else
        {
            if (halfExposedSpan <= 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(input),
                    "InnerHalfSpanM + OuterHalfSpanM must be positive (> 0) for tapered wing calculation.");
            }

            exposedArea = (input.RootChordM + input.MidChordM) * input.InnerHalfSpanM
                + (input.MidChordM + input.TipChordM) * input.OuterHalfSpanM;
            meanChord = ComputeSpanWeightedTrapezoidMean(
                input.RootChordM,
                input.MidChordM,
                input.TipChordM,
                input.InnerHalfSpanM,
                input.OuterHalfSpanM);
            spanWeightedCl = ComputeSpanWeightedTrapezoidMean(
                input.RootCl,
                input.MidCl,
                input.TipCl,
                input.InnerHalfSpanM,
                input.OuterHalfSpanM);
            ellipticalMacPosition = null;
        }

        NumericGuards.EnsurePositive(exposedArea, "ExposedWingAreaM2");
        NumericGuards.EnsurePositive(meanChord, "MeanChordCompatM");
        NumericGuards.EnsurePositive(spanWeightedCl, "SpanWeightedCl");

        var cruiseSpeed = Math.Sqrt(
            2.0 * input.AircraftMassKg * GravityMs2 / (input.DensityKgM3 * spanWeightedCl * exposedArea));
        var referenceSpeed = input.AssumedSpeedOverrideMs ?? cruiseSpeed;

        if (input.AssumedSpeedOverrideMs.HasValue
            && Math.Abs(referenceSpeed - cruiseSpeed) > SpeedDifferenceToleranceMs)
        {
            warnings.Add(
                $"想定機速 ({referenceSpeed:F2} m/s) が定常巡航機速 ({cruiseSpeed:F2} m/s) と異なるため、各部 Re の基準速度に差異があります。");
        }

        var representativeRe = cruiseSpeed * meanChord / input.KinematicViscosityM2S;
        var rootRe = referenceSpeed * input.RootChordM / input.KinematicViscosityM2S;
        var midRe = referenceSpeed * input.MidChordM / input.KinematicViscosityM2S;
        var tipRe = referenceSpeed * input.TipChordM / input.KinematicViscosityM2S;
        var fuselageRe = referenceSpeed * input.FuselageLengthM / input.KinematicViscosityM2S;

        var wingLoadingKgM2 = input.AircraftMassKg / exposedArea;
        var wingLoadingGDm2 = wingLoadingKgM2 * 10.0;
        var aspectRatio = (totalSpan * totalSpan) / exposedArea;

        var hTailArea = (input.HTailRootChordM + input.HTailTipChordM) * input.HTailHalfSpanM;
        var hTailVolumeCoeffCh = hTailArea * input.HTailMomentArmM / (exposedArea * meanChord);
        var vTailVolumeCoeffCv = input.VTailAreaM2 * input.VTailMomentArmM / (exposedArea * totalSpan);

        AppendLowReWarnings(
            warnings,
            representativeRe,
            [
                ("翼根", rootRe),
                ("翼央", midRe),
                ("翼端", tipRe)
            ]);

        return new CompatAeroResult(
            ExposedWingAreaM2: exposedArea,
            TotalWingSpanM: totalSpan,
            MeanChordCompatM: meanChord,
            AspectRatioCompat: aspectRatio,
            SpanWeightedCl: spanWeightedCl,
            CruiseSpeedMs: cruiseSpeed,
            ReferenceSpeedForSectionReMs: referenceSpeed,
            RepresentativeRe: representativeRe,
            RootRe: rootRe,
            MidRe: midRe,
            TipRe: tipRe,
            FuselageRe: fuselageRe,
            WingLoadingKgM2: wingLoadingKgM2,
            WingLoadingGDm2: wingLoadingGDm2,
            HTailAreaM2: hTailArea,
            HTailVolumeCoeffCh: hTailVolumeCoeffCh,
            VTailAreaM2: input.VTailAreaM2,
            VTailVolumeCoeffCv: vTailVolumeCoeffCv,
            EllipticalMacPositionM: ellipticalMacPosition,
            Warnings: warnings);
    }

    public static ExactAeroResult ComputeExactWingMetrics(
        WingPart mainWing,
        double fuselageWidthMm,
        double aircraftMassKg,
        double cl,
        AtmosphereProperties atmosphere,
        WingPart? hTail = null,
        WingPart? vTail = null,
        double? hTailMomentArmOverrideMm = null,
        double? vTailMomentArmOverrideMm = null)
    {
        ArgumentNullException.ThrowIfNull(mainWing);
        ArgumentNullException.ThrowIfNull(atmosphere);
        mainWing.Validate();
        NumericGuards.EnsureNonNegative(fuselageWidthMm, nameof(fuselageWidthMm));
        NumericGuards.EnsurePositive(aircraftMassKg, nameof(aircraftMassKg));
        NumericGuards.EnsurePositive(cl, nameof(cl));
        NumericGuards.EnsurePositive(atmosphere.DensityKgM3, nameof(atmosphere.DensityKgM3));
        NumericGuards.EnsurePositive(atmosphere.KinematicViscosityM2S, nameof(atmosphere.KinematicViscosityM2S));

        if (hTailMomentArmOverrideMm.HasValue)
        {
            NumericGuards.EnsureNonNegative(hTailMomentArmOverrideMm.Value, nameof(hTailMomentArmOverrideMm));
        }

        if (vTailMomentArmOverrideMm.HasValue)
        {
            NumericGuards.EnsureNonNegative(vTailMomentArmOverrideMm.Value, nameof(vTailMomentArmOverrideMm));
        }

        if (mainWing.Sections.Count < 2)
        {
            throw new ArgumentException("Main wing must have at least 2 sections.", nameof(mainWing));
        }

        if (hTail is not null)
        {
            hTail.Validate();
            if (hTail.Sections.Count < 2)
            {
                throw new ArgumentException($"Horizontal tail '{hTail.Name}' must have at least 2 sections.", nameof(hTail));
            }
        }

        if (vTail is not null)
        {
            vTail.Validate();
            if (vTail.Sections.Count < 2)
            {
                throw new ArgumentException($"Vertical tail '{vTail.Name}' must have at least 2 sections.", nameof(vTail));
            }
        }

        var warnings = new List<string>();
        var wingMetrics = ComputePlanformMetrics(mainWing, fuselageWidthMm, extendRootToCenterline: true, warnings);

        NumericGuards.EnsurePositive(wingMetrics.TotalAreaM2, "TotalWingAreaM2");
        NumericGuards.EnsurePositive(wingMetrics.TotalSpanM, "TotalWingSpanM");
        NumericGuards.EnsurePositive(wingMetrics.ExactMacMm, "ExactMacMm");

        if (wingMetrics.ExposedAreaM2 <= GeometryEpsilon)
        {
            warnings.Add("胴体幅が主翼スパン以上であるため、露呈主翼面積が 0 になっています。");
        }

        var exactMacM = wingMetrics.ExactMacMm * MmToM;
        var aspectRatioExact = (wingMetrics.TotalSpanM * wingMetrics.TotalSpanM) / wingMetrics.TotalAreaM2;
        var wingLoadingKgM2 = aircraftMassKg / wingMetrics.TotalAreaM2;
        var wingLoadingGDm2 = wingLoadingKgM2 * 10.0;

        var cruiseSpeed = Math.Sqrt(
            2.0 * aircraftMassKg * GravityMs2 / (atmosphere.DensityKgM3 * cl * wingMetrics.TotalAreaM2));
        var representativeRe = cruiseSpeed * exactMacM / atmosphere.KinematicViscosityM2S;

        var (effectiveHTail, effectiveVTail) = ResolveTailPairWithVTailSupport(hTail, vTail);

        var hTailAreaM2 = 0.0;
        var hTailArmMm = hTailMomentArmOverrideMm ?? 0.0;
        if (effectiveHTail is not null)
        {
            var (areaM2, ac25XMm) = EvaluateTailComponent(effectiveHTail, isVerticalComponent: false, warnings);
            hTailAreaM2 = areaM2;
            hTailArmMm = hTailMomentArmOverrideMm ?? Math.Abs(ac25XMm - wingMetrics.AerodynamicCenter25XMm);
        }

        var vTailAreaM2 = 0.0;
        var vTailArmMm = vTailMomentArmOverrideMm ?? 0.0;
        if (effectiveVTail is not null)
        {
            var (areaM2, ac25XMm) = EvaluateTailComponent(effectiveVTail, isVerticalComponent: true, warnings);
            vTailAreaM2 = areaM2;
            vTailArmMm = vTailMomentArmOverrideMm ?? Math.Abs(ac25XMm - wingMetrics.AerodynamicCenter25XMm);
        }

        if (hTail is not null
            && vTail is not null
            && !ReferenceEquals(hTail, vTail)
            && hTail.Kind == PartKind.VTailAngled
            && vTail.Kind != PartKind.VTailAngled)
        {
            var (vAngledAreaM2, vAngledAc25XMm) = EvaluateTailComponent(hTail, isVerticalComponent: true, warnings);
            var vAngledArmMm = Math.Abs(vAngledAc25XMm - wingMetrics.AerodynamicCenter25XMm);
            var combinedVTailAreaM2 = vTailAreaM2 + vAngledAreaM2;

            if (!vTailMomentArmOverrideMm.HasValue && combinedVTailAreaM2 > GeometryEpsilon)
            {
                vTailArmMm = (vTailAreaM2 * vTailArmMm + vAngledAreaM2 * vAngledArmMm) / combinedVTailAreaM2;
            }

            vTailAreaM2 = combinedVTailAreaM2;
            warnings.Add(
                $"V 字尾翼 '{hTail.Name}' と垂直尾翼 '{vTail.Name}' が共存しているため、V 字尾翼の垂直投影成分 (Sv·sin²δ) と垂直尾翼面積を合算して Cv を算出しました。");
        }

        var hTailVolumeCoeffCh = hTailAreaM2 * (hTailArmMm * MmToM) / (wingMetrics.TotalAreaM2 * exactMacM);
        var vTailVolumeCoeffCv = vTailAreaM2 * (vTailArmMm * MmToM) / (wingMetrics.TotalAreaM2 * wingMetrics.TotalSpanM);

        var sectionRes = BuildExactSectionRes(mainWing, effectiveHTail, effectiveVTail, cruiseSpeed, atmosphere.KinematicViscosityM2S);
        AppendLowReWarnings(warnings, representativeRe, sectionRes);

        return new ExactAeroResult(
            TotalWingAreaM2: wingMetrics.TotalAreaM2,
            ExposedWingAreaM2: wingMetrics.ExposedAreaM2,
            TotalWingSpanM: wingMetrics.TotalSpanM,
            ExactMacM: exactMacM,
            MacSpanPositionM: wingMetrics.MacSpanPositionM,
            MacLeadingEdgeXMm: wingMetrics.MacLeadingEdgeXMm,
            AspectRatioExact: aspectRatioExact,
            WingLoadingKgM2: wingLoadingKgM2,
            WingLoadingGDm2: wingLoadingGDm2,
            HTailAreaM2: hTailAreaM2,
            HTailVolumeCoeffCh: hTailVolumeCoeffCh,
            VTailAreaM2: vTailAreaM2,
            VTailVolumeCoeffCv: vTailVolumeCoeffCv,
            CruiseSpeedMs: cruiseSpeed,
            RepresentativeRe: representativeRe,
            Warnings: warnings);
    }

    public static ProjectAeroSummary CalculateFromProject(
        PlaneProject project,
        ProjectAeroOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        project.Validate();

        options ??= new ProjectAeroOptions();
        NumericGuards.EnsurePositive(options.AircraftMassKg, nameof(options.AircraftMassKg));
        NumericGuards.EnsurePositive(options.DefaultCl, nameof(options.DefaultCl));
        if (options.HTailMomentArmOverrideMm.HasValue)
        {
            NumericGuards.EnsureNonNegative(options.HTailMomentArmOverrideMm.Value, nameof(options.HTailMomentArmOverrideMm));
        }

        if (options.VTailMomentArmOverrideMm.HasValue)
        {
            NumericGuards.EnsureNonNegative(options.VTailMomentArmOverrideMm.Value, nameof(options.VTailMomentArmOverrideMm));
        }

        var configWarnings = new List<string>();
        var atmosphere = AtmosphereModel.Compute(project.AeroSettings);

        var mainWing = ResolveMainWing(project, options.MainWingPartId, configWarnings);
        var fuselage = ResolveFuselage(project, options.FuselagePartId, configWarnings);
        var (hTail, vTail) = ResolveTails(project, options, mainWing, configWarnings);

        var fuselageLengthMm = ComputeFuselageLengthMm(fuselage);
        var fuselageWidthMm = ComputeFuselageWidthAtWingMm(fuselage, mainWing);

        var exact = ComputeExactWingMetrics(
            mainWing: mainWing,
            fuselageWidthMm: fuselageWidthMm,
            aircraftMassKg: options.AircraftMassKg,
            cl: options.DefaultCl,
            atmosphere: atmosphere,
            hTail: hTail,
            vTail: vTail,
            hTailMomentArmOverrideMm: options.HTailMomentArmOverrideMm,
            vTailMomentArmOverrideMm: options.VTailMomentArmOverrideMm);

        var (xlsxInput, hasExposedSpan) = BuildXlsxInputFromParts(
            mainWing: mainWing,
            fuselageWidthMm: fuselageWidthMm,
            fuselageLengthMm: fuselageLengthMm,
            hTail: hTail,
            vTail: vTail,
            exact: exact,
            atmosphere: atmosphere,
            options: options,
            assumedSpeedOverrideMs: project.AeroSettings.AssumedSpeedOverrideMs,
            warnings: configWarnings);

        var compat = hasExposedSpan
            ? CalculateXlsxCompat(xlsxInput)
            : BuildDegenerateCompatResult(xlsxInput, exact.TotalWingSpanM, mainWing.Name, fuselageWidthMm);

        var combinedWarnings = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var w in configWarnings.Concat(compat.Warnings).Concat(exact.Warnings))
        {
            if (seen.Add(w))
            {
                combinedWarnings.Add(w);
            }
        }

        return new ProjectAeroSummary(
            Atmosphere: atmosphere,
            Compat: compat,
            Exact: exact,
            Warnings: combinedWarnings);
    }

    private static void ValidateXlsxInput(XlsxAeroInput input)
    {
        NumericGuards.EnsureNonNegative(input.RootChordM, nameof(input.RootChordM));
        NumericGuards.EnsureNonNegative(input.MidChordM, nameof(input.MidChordM));
        NumericGuards.EnsureNonNegative(input.TipChordM, nameof(input.TipChordM));
        NumericGuards.EnsureNonNegative(input.InnerHalfSpanM, nameof(input.InnerHalfSpanM));
        NumericGuards.EnsureNonNegative(input.OuterHalfSpanM, nameof(input.OuterHalfSpanM));
        NumericGuards.EnsureNonNegative(input.FuselageWidthM, nameof(input.FuselageWidthM));
        NumericGuards.EnsureFinite(input.RootCl, nameof(input.RootCl));
        NumericGuards.EnsureFinite(input.MidCl, nameof(input.MidCl));
        NumericGuards.EnsureFinite(input.TipCl, nameof(input.TipCl));
        NumericGuards.EnsureNonNegative(input.HTailRootChordM, nameof(input.HTailRootChordM));
        NumericGuards.EnsureNonNegative(input.HTailTipChordM, nameof(input.HTailTipChordM));
        NumericGuards.EnsureNonNegative(input.HTailHalfSpanM, nameof(input.HTailHalfSpanM));
        NumericGuards.EnsureNonNegative(input.VTailAreaM2, nameof(input.VTailAreaM2));
        NumericGuards.EnsureNonNegative(input.HTailMomentArmM, nameof(input.HTailMomentArmM));
        NumericGuards.EnsureNonNegative(input.VTailMomentArmM, nameof(input.VTailMomentArmM));
        NumericGuards.EnsurePositive(input.AircraftMassKg, nameof(input.AircraftMassKg));
        NumericGuards.EnsurePositive(input.DensityKgM3, nameof(input.DensityKgM3));
        NumericGuards.EnsurePositive(input.KinematicViscosityM2S, nameof(input.KinematicViscosityM2S));
        if (input.AssumedSpeedOverrideMs.HasValue)
        {
            NumericGuards.EnsurePositive(input.AssumedSpeedOverrideMs.Value, nameof(input.AssumedSpeedOverrideMs));
        }

        NumericGuards.EnsureNonNegative(input.FuselageLengthM, nameof(input.FuselageLengthM));
    }

    private static double ComputeSpanWeightedTrapezoidMean(
        double rootValue,
        double midValue,
        double tipValue,
        double innerHalfSpan,
        double outerHalfSpan)
    {
        var totalHalfSpan = innerHalfSpan + outerHalfSpan;
        return (((rootValue + midValue) * innerHalfSpan / 2.0)
            + ((midValue + tipValue) * outerHalfSpan / 2.0)) / totalHalfSpan;
    }

    private static void AppendLowReWarnings(
        List<string> warnings,
        double representativeRe,
        IReadOnlyList<(string Label, double Re)> sectionRes)
    {
        if (representativeRe < LowReCautionThreshold)
        {
            warnings.Add(
                $"代表レイノルズ数 ({representativeRe:F0}) が 50,000 未満です。層流剥離泡の影響により空力性能と解析精度の低下に注意してください。");
        }

        var lowSectionWarnings = new List<string>();
        if (representativeRe > 0.0 && representativeRe <= LowReSeparationRiskThreshold)
        {
            lowSectionWarnings.Add($"代表 Re={representativeRe:F0}");
        }

        foreach (var (label, re) in sectionRes)
        {
            if (re > 0.0 && re <= LowReSeparationRiskThreshold)
            {
                lowSectionWarnings.Add($"{label} Re={re:F0}");
            }
        }

        if (lowSectionWarnings.Count > 0)
        {
            warnings.Add(
                $"低 Re 剥離リスク帯 (<= 28,000、23,000 近辺を含む) に該当する箇所があります: {string.Join(", ", lowSectionWarnings)}。");
        }
    }

    private static WingGeometryMetrics ComputePlanformMetrics(
        WingPart wing,
        double fuselageWidthMm,
        bool extendRootToCenterline,
        List<string> warnings)
    {
        var symmetryMultiplier = GetPlanformSymmetryMultiplier(wing, warnings);
        var halfFuselageMm = fuselageWidthMm * 0.5;
        var lateralOffsetMm = wing.Kind == PartKind.VTail ? 0.0 : Math.Abs(wing.Origin.Y);

        var totalTotals = new WingIntegrationTotals();
        var exposedTotals = new WingIntegrationTotals();

        var firstSection = wing.Sections[0];
        var firstY = lateralOffsetMm + firstSection.SpanPositionMm;
        var firstLeX = wing.Origin.X + firstSection.XOffsetMm;

        if (extendRootToCenterline && firstY > GeometryEpsilon)
        {
            totalTotals = AccumulateTrapezoidPanel(
                totalTotals,
                y0: 0.0,
                y1: firstY,
                c0: firstSection.ChordMm,
                c1: firstSection.ChordMm,
                x0: firstLeX,
                x1: firstLeX);

            if (firstY > halfFuselageMm + GeometryEpsilon)
            {
                exposedTotals = AccumulateTrapezoidPanel(
                    exposedTotals,
                    y0: halfFuselageMm,
                    y1: firstY,
                    c0: firstSection.ChordMm,
                    c1: firstSection.ChordMm,
                    x0: firstLeX,
                    x1: firstLeX);
            }
        }

        for (var i = 0; i < wing.Sections.Count - 1; i++)
        {
            var s0 = wing.Sections[i];
            var s1 = wing.Sections[i + 1];
            var y0 = lateralOffsetMm + s0.SpanPositionMm;
            var y1 = lateralOffsetMm + s1.SpanPositionMm;
            var dy = y1 - y0;
            if (dy <= GeometryEpsilon)
            {
                continue;
            }

            var x0 = wing.Origin.X + s0.XOffsetMm;
            var x1 = wing.Origin.X + s1.XOffsetMm;
            var panelDihedralDeg = wing.Kind == PartKind.VTail ? 0.0 : s0.DihedralDeg;

            totalTotals = AccumulateTrapezoidPanel(totalTotals, y0, y1, s0.ChordMm, s1.ChordMm, x0, x1, panelDihedralDeg);

            if (y1 > halfFuselageMm + GeometryEpsilon)
            {
                if (y0 >= halfFuselageMm - GeometryEpsilon)
                {
                    exposedTotals = AccumulateTrapezoidPanel(
                        exposedTotals,
                        Math.Max(y0, halfFuselageMm),
                        y1,
                        s0.ChordMm,
                        s1.ChordMm,
                        x0,
                        x1,
                        panelDihedralDeg);
                }
                else
                {
                    var t = (halfFuselageMm - y0) / dy;
                    var cClip = s0.ChordMm + (s1.ChordMm - s0.ChordMm) * t;
                    var xClip = x0 + (x1 - x0) * t;
                    exposedTotals = AccumulateTrapezoidPanel(
                        exposedTotals,
                        halfFuselageMm,
                        y1,
                        cClip,
                        s1.ChordMm,
                        xClip,
                        x1,
                        panelDihedralDeg);
                }
            }
        }

        var tipY = lateralOffsetMm + wing.Sections[^1].SpanPositionMm;
        var totalSpanMm = wing.Symmetry && wing.Kind != PartKind.VTail
            ? tipY * 2.0
            : Math.Max(0.0, tipY - firstY);

        var totalAreaM2 = totalTotals.AreaMm2 * symmetryMultiplier * Mm2ToM2;
        var exposedAreaM2 = exposedTotals.AreaMm2 * symmetryMultiplier * Mm2ToM2;

        if (totalTotals.AreaMm2 <= GeometryEpsilon)
        {
            return new WingGeometryMetrics(
                TotalAreaM2: 0.0,
                ExposedAreaM2: 0.0,
                TotalSpanM: totalSpanMm * MmToM,
                ExactMacMm: 0.0,
                MacSpanPositionM: 0.0,
                MacLeadingEdgeXMm: wing.Origin.X + firstSection.XOffsetMm,
                AerodynamicCenter25XMm: wing.Origin.X + firstSection.XOffsetMm);
        }

        var exactMacMm = totalTotals.MacIntegralMm3 / totalTotals.AreaMm2;
        var macSpanPosMm = totalTotals.SpanMomentMm3 / totalTotals.AreaMm2;
        var macLeXMm = totalTotals.LeXMomentMm3 / totalTotals.AreaMm2;
        var ac25XMm = macLeXMm + 0.25 * exactMacMm;

        return new WingGeometryMetrics(
            TotalAreaM2: totalAreaM2,
            ExposedAreaM2: exposedAreaM2,
            TotalSpanM: totalSpanMm * MmToM,
            ExactMacMm: exactMacMm,
            MacSpanPositionM: macSpanPosMm * MmToM,
            MacLeadingEdgeXMm: macLeXMm,
            AerodynamicCenter25XMm: ac25XMm);
    }

    private static WingIntegrationTotals AccumulateTrapezoidPanel(
        WingIntegrationTotals acc,
        double y0,
        double y1,
        double c0,
        double c1,
        double x0,
        double x1,
        double dihedralDeg = 0.0)
    {
        var dy = y1 - y0;
        if (dy <= GeometryEpsilon)
        {
            return acc;
        }

        var cosDelta = Math.Cos(dihedralDeg * Math.PI / 180.0);
        if (Math.Abs(cosDelta) <= 1e-4)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dihedralDeg),
                dihedralDeg,
                $"Wing section dihedral angle is too close to 90 degrees ({dihedralDeg}°).");
        }

        var panelSpan = dy / Math.Abs(cosDelta);
        var area = 0.5 * (c0 + c1) * panelSpan;
        var macIntegral = panelSpan * (c0 * c0 + c0 * c1 + c1 * c1) / 3.0;
        var spanMoment = panelSpan * (y0 * (2.0 * c0 + c1) + y1 * (c0 + 2.0 * c1)) / 6.0;
        var leXMoment = panelSpan * (x0 * (2.0 * c0 + c1) + x1 * (c0 + 2.0 * c1)) / 6.0;

        return new WingIntegrationTotals(
            AreaMm2: acc.AreaMm2 + area,
            MacIntegralMm3: acc.MacIntegralMm3 + macIntegral,
            SpanMomentMm3: acc.SpanMomentMm3 + spanMoment,
            LeXMomentMm3: acc.LeXMomentMm3 + leXMoment);
    }

    private static (WingPart? HTail, WingPart? VTail) ResolveTailPairWithVTailSupport(
        WingPart? hTail,
        WingPart? vTail)
    {
        var effectiveH = hTail ?? (vTail?.Kind == PartKind.VTailAngled ? vTail : null);
        var effectiveV = vTail ?? (hTail?.Kind == PartKind.VTailAngled ? hTail : null);
        return (effectiveH, effectiveV);
    }

    private static (double AreaM2, double Ac25XMm) EvaluateTailComponent(
        WingPart tail,
        bool isVerticalComponent,
        List<string> warnings)
    {
        if (tail.Kind != PartKind.VTailAngled)
        {
            var metrics = ComputePlanformMetrics(tail, fuselageWidthMm: 0.0, extendRootToCenterline: false, warnings);
            return (metrics.TotalAreaM2, metrics.AerodynamicCenter25XMm);
        }

        var symmetryMultiplier = GetPlanformSymmetryMultiplier(tail, warnings);
        var lateralOffsetMm = Math.Abs(tail.Origin.Y);
        var totalTotals = new WingIntegrationTotals();
        var effectiveAreaMm2 = 0.0;
        var hasZeroDihedral = false;

        for (var i = 0; i < tail.Sections.Count - 1; i++)
        {
            var s0 = tail.Sections[i];
            var s1 = tail.Sections[i + 1];
            var y0 = lateralOffsetMm + s0.SpanPositionMm;
            var y1 = lateralOffsetMm + s1.SpanPositionMm;
            var dyProj = y1 - y0;
            if (dyProj <= GeometryEpsilon)
            {
                continue;
            }

            var dihedralDeg = s0.DihedralDeg;

            if (Math.Abs(dihedralDeg) <= GeometryEpsilon)
            {
                hasZeroDihedral = true;
            }

            var dihedralRad = dihedralDeg * Math.PI / 180.0;
            var cosDelta = Math.Cos(dihedralRad);
            if (Math.Abs(cosDelta) <= 1e-4)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(tail),
                    dihedralDeg,
                    $"VTailAngled '{tail.Name}' has dihedral angle too close to 90 degrees ({dihedralDeg}°).");
            }

            var sinDelta = Math.Sin(dihedralRad);
            var projPanelArea = 0.5 * (s0.ChordMm + s1.ChordMm) * dyProj;
            var actualPanelArea = projPanelArea / Math.Abs(cosDelta);
            var factor = isVerticalComponent ? sinDelta * sinDelta : cosDelta * cosDelta;

            effectiveAreaMm2 += actualPanelArea * factor;

            var x0 = tail.Origin.X + s0.XOffsetMm;
            var x1 = tail.Origin.X + s1.XOffsetMm;
            totalTotals = AccumulateTrapezoidPanel(totalTotals, y0, y1, s0.ChordMm, s1.ChordMm, x0, x1, dihedralDeg);
        }

        if (hasZeroDihedral && !isVerticalComponent)
        {
            warnings.Add($"V 字尾翼 '{tail.Name}' の上反角が 0° のパネルが含まれています。垂直成分への寄与が 0 になります。");
        }

        if (totalTotals.AreaMm2 <= GeometryEpsilon)
        {
            return (0.0, tail.Origin.X + tail.Sections[0].XOffsetMm);
        }

        var macMm = totalTotals.MacIntegralMm3 / totalTotals.AreaMm2;
        var macLeXMm = totalTotals.LeXMomentMm3 / totalTotals.AreaMm2;
        var ac25XMm = macLeXMm + 0.25 * macMm;

        return (effectiveAreaMm2 * symmetryMultiplier * Mm2ToM2, ac25XMm);
    }

    private static double GetPlanformSymmetryMultiplier(WingPart wing, List<string> warnings)
    {
        if (wing.Kind != PartKind.VTail)
        {
            return wing.Symmetry ? 2.0 : 1.0;
        }

        if (!wing.Symmetry)
        {
            return 1.0;
        }

        if (Math.Abs(wing.Origin.Y) > GeometryEpsilon)
        {
            return 2.0;
        }

        warnings.Add(
            $"垂直尾翼 '{wing.Name}' は Symmetry=true かつ Y=0 のため、中心面上の単一垂直尾翼として面積を 1 枚分で計算しました。");
        return 1.0;
    }

    private static WingPart ResolveMainWing(
        PlaneProject project,
        Guid? mainWingPartId,
        List<string> warnings)
    {
        if (mainWingPartId.HasValue)
        {
            var matched = project.Parts.FirstOrDefault(p => p.Id == mainWingPartId.Value)
                ?? throw new ArgumentException($"Main wing part Id '{mainWingPartId.Value}' was not found in project.", nameof(mainWingPartId));

            return matched as WingPart
                ?? throw new ArgumentException($"Part '{matched.Name}' ({matched.Id}) is not a WingPart.", nameof(mainWingPartId));
        }

        var mainWings = project.Parts
            .OfType<WingPart>()
            .Where(w => w.Kind == PartKind.MainWing || w.Role == PartRole.MainWing)
            .ToArray();

        if (mainWings.Length == 0)
        {
            throw new InvalidOperationException("Project does not contain a main wing part.");
        }

        if (mainWings.Length > 1)
        {
            warnings.Add(
                $"複数の主翼パーツ ({mainWings.Length} 枚) が検出されました。'{mainWings[0].Name}' を基準主翼として計算します（複葉・タンデム干渉は簡易式に反映されません）。");
        }

        return mainWings[0];
    }

    private static FuselagePart? ResolveFuselage(
        PlaneProject project,
        Guid? fuselagePartId,
        List<string> warnings)
    {
        if (fuselagePartId.HasValue)
        {
            var matched = project.Parts.FirstOrDefault(p => p.Id == fuselagePartId.Value)
                ?? throw new ArgumentException($"Fuselage part Id '{fuselagePartId.Value}' was not found in project.", nameof(fuselagePartId));

            return matched as FuselagePart
                ?? throw new ArgumentException($"Part '{matched.Name}' ({matched.Id}) is not a FuselagePart.", nameof(fuselagePartId));
        }

        var fuselages = project.Parts.OfType<FuselagePart>().ToArray();
        if (fuselages.Length > 1)
        {
            warnings.Add(
                $"複数の胴体パーツ ({fuselages.Length} 個) が検出されました。'{fuselages[0].Name}' を基準胴体幅・長さの算出に使用します。");
        }

        return fuselages.FirstOrDefault();
    }

    private static (WingPart? HTail, WingPart? VTail) ResolveTails(
        PlaneProject project,
        ProjectAeroOptions options,
        WingPart mainWing,
        List<string> warnings)
    {
        var wingParts = project.Parts.OfType<WingPart>().ToArray();

        WingPart? hTail;
        if (options.HTailPartId.HasValue)
        {
            var matched = project.Parts.FirstOrDefault(p => p.Id == options.HTailPartId.Value)
                ?? throw new ArgumentException($"Horizontal tail part Id '{options.HTailPartId.Value}' was not found in project.", nameof(options));

            hTail = matched as WingPart
                ?? throw new ArgumentException($"Part '{matched.Name}' ({matched.Id}) is not a WingPart.", nameof(options));
        }
        else
        {
            var hTails = wingParts
                .Where(w => w.Id != mainWing.Id && (w.Kind == PartKind.HTail || w.Role == PartRole.HorizontalTail))
                .ToArray();
            var vTailAngleds = wingParts
                .Where(w => w.Id != mainWing.Id && (w.Kind == PartKind.VTailAngled || w.Role == PartRole.VTail))
                .ToArray();
            var canards = wingParts
                .Where(w => w.Id != mainWing.Id && (w.Kind == PartKind.Canard || w.Role == PartRole.Canard))
                .ToArray();

            if (hTails.Length > 0)
            {
                hTail = hTails[0];
                if (hTails.Length > 1)
                {
                    warnings.Add($"複数の水平尾翼パーツ ({hTails.Length} 枚) が検出されました。'{hTail.Name}' を使用します。");
                }

                if (canards.Length > 0)
                {
                    warnings.Add(
                        $"水平尾翼に加えてカナード翼 '{canards[0].Name}' が存在します。通常の単一水平尾翼前提の容積係数式には反映されません。");
                }
            }
            else if (vTailAngleds.Length > 0)
            {
                hTail = vTailAngleds[0];
                warnings.Add(
                    $"V 字尾翼 '{hTail.Name}' が検出されました。上反角 δ による有効投影面積（水平 Sv·cos²δ / 垂直 Sv·sin²δ）へ換算しています。");
            }
            else if (canards.Length > 0)
            {
                hTail = canards[0];
                warnings.Add(
                    $"カナード機構成（'{hTail.Name}'）が検出されました。従来の後置水平尾翼を前提とした Ch の目安はそのままでは適用できないため、全機解析で安定性を確認してください。");
            }
            else
            {
                hTail = null;
                warnings.Add(
                    "水平尾翼が見つかりません（無尾翼機または尾翼未定義）。Ch は 0 となり、通常尾翼機前提の縦安定評価は適用できません。");
            }
        }

        WingPart? vTail;
        if (options.VTailPartId.HasValue)
        {
            var matched = project.Parts.FirstOrDefault(p => p.Id == options.VTailPartId.Value)
                ?? throw new ArgumentException($"Vertical tail part Id '{options.VTailPartId.Value}' was not found in project.", nameof(options));

            vTail = matched as WingPart
                ?? throw new ArgumentException($"Part '{matched.Name}' ({matched.Id}) is not a WingPart.", nameof(options));
        }
        else
        {
            var vTails = wingParts
                .Where(w => w.Id != mainWing.Id && (w.Kind == PartKind.VTail || w.Role == PartRole.VerticalTail))
                .ToArray();
            var vTailAngleds = wingParts
                .Where(w => w.Id != mainWing.Id && (w.Kind == PartKind.VTailAngled || w.Role == PartRole.VTail))
                .ToArray();

            if (vTails.Length > 0)
            {
                vTail = vTails[0];
                var isTwinFin = vTails.Length >= 2 || (vTail.Symmetry && Math.Abs(vTail.Origin.Y) > GeometryEpsilon);
                if (isTwinFin)
                {
                    warnings.Add(
                        "双垂直尾翼構成が検出されました。単一垂直尾翼を前提とした簡易式 Cv とは有効アスペクト比や干渉が異なるため、全機解析で方向安定を確認してください。");
                }

                if (vTails.Length >= 2)
                {
                    warnings.Add(
                        $"垂直尾翼パーツが {vTails.Length} 枚あるため、代表として '{vTail.Name}' のみを Cv 計算に使用しました。");
                }

                if (vTailAngleds.Length > 0 && hTail?.Id != vTailAngleds[0].Id)
                {
                    warnings.Add(
                        $"垂直尾翼 '{vTail.Name}' に加えて V 字尾翼 '{vTailAngleds[0].Name}' が存在します。Cv 計算に未反映の垂直成分がないか確認してください。");
                }
            }
            else if (vTailAngleds.Length > 0)
            {
                vTail = vTailAngleds[0];
                if (hTail is not null && hTail.Id != vTail.Id)
                {
                    warnings.Add(
                        $"水平尾翼 '{hTail.Name}' と V 字尾翼 '{vTail.Name}' が共存しています。Ch は '{hTail.Name}' のみで算出し、'{vTail.Name}' は垂直成分 (Sv·sin²δ) のみを Cv に算入しました。");
                }
            }
            else
            {
                vTail = null;
                if (hTail is not null)
                {
                    warnings.Add("垂直尾翼が見つかりません。Cv は 0 となります。");
                }
            }
        }

        if (hTail is not null && hTail.Sections.Count < 2)
        {
            warnings.Add($"水平尾翼系パーツ '{hTail.Name}' のセクション数が 2 未満のため計算から除外しました。");
            hTail = null;
        }

        if (vTail is not null && vTail.Sections.Count < 2)
        {
            warnings.Add($"垂直尾翼系パーツ '{vTail.Name}' のセクション数が 2 未満のため計算から除外しました。");
            vTail = null;
        }

        return (hTail, vTail);
    }

    private static double ComputeFuselageLengthMm(FuselagePart? fuselage)
    {
        if (fuselage is null)
        {
            return 0.0;
        }

        if (fuselage.Stations.Count >= 2)
        {
            return Math.Max(0.0, fuselage.Stations[^1].XMm - fuselage.Stations[0].XMm);
        }

        if (fuselage.WidthProfile.Count >= 2)
        {
            return Math.Max(0.0, fuselage.WidthProfile[^1].X - fuselage.WidthProfile[0].X);
        }

        return 0.0;
    }

    private static double ComputeFuselageWidthAtWingMm(FuselagePart? fuselage, WingPart mainWing)
    {
        var rootSpanOffsetMm = mainWing.Sections.Count > 0
            ? Math.Abs(mainWing.Origin.Y) + mainWing.Sections[0].SpanPositionMm
            : Math.Abs(mainWing.Origin.Y);

        if (fuselage is null)
        {
            return rootSpanOffsetMm * 2.0;
        }

        var wingRootMidX = mainWing.Sections.Count > 0
            ? mainWing.Origin.X + mainWing.Sections[0].XOffsetMm + 0.25 * mainWing.Sections[0].ChordMm
            : mainWing.Origin.X;

        if (fuselage.Stations.Count > 0)
        {
            var localX = wingRootMidX - fuselage.Origin.X;
            var widthFromStations = InterpolateStationWidthMm(fuselage.Stations, localX);
            if (widthFromStations > GeometryEpsilon)
            {
                return Math.Max(widthFromStations, rootSpanOffsetMm * 2.0);
            }

            var maxStationWidth = fuselage.Stations.Max(s => s.WidthMm);
            return Math.Max(maxStationWidth, rootSpanOffsetMm * 2.0);
        }

        if (fuselage.WidthProfile.Count > 0)
        {
            var localX = wingRootMidX - fuselage.Origin.X;
            var widthFromProfile = InterpolateProfileY(fuselage.WidthProfile, localX);
            if (widthFromProfile > GeometryEpsilon)
            {
                return Math.Max(widthFromProfile, rootSpanOffsetMm * 2.0);
            }

            var maxProfileWidth = fuselage.WidthProfile.Max(p => p.Y);
            return Math.Max(maxProfileWidth, rootSpanOffsetMm * 2.0);
        }

        return rootSpanOffsetMm * 2.0;
    }

    private static double InterpolateStationWidthMm(IReadOnlyList<FuselageStation> stations, double xMm)
    {
        if (xMm < stations[0].XMm || xMm > stations[^1].XMm)
        {
            return 0.0;
        }

        if (stations.Count == 1)
        {
            return stations[0].WidthMm;
        }

        for (var i = 0; i < stations.Count - 1; i++)
        {
            var a = stations[i];
            var b = stations[i + 1];
            if (xMm <= b.XMm)
            {
                var dx = b.XMm - a.XMm;
                if (dx <= GeometryEpsilon)
                {
                    return b.WidthMm;
                }

                var t = Math.Clamp((xMm - a.XMm) / dx, 0.0, 1.0);
                return a.WidthMm + (b.WidthMm - a.WidthMm) * t;
            }
        }

        return stations[^1].WidthMm;
    }

    private static double InterpolateProfileY(IReadOnlyList<Point2D> profile, double xMm)
    {
        if (xMm < profile[0].X || xMm > profile[^1].X)
        {
            return 0.0;
        }

        if (profile.Count == 1)
        {
            return Math.Max(0.0, profile[0].Y);
        }

        for (var i = 0; i < profile.Count - 1; i++)
        {
            var a = profile[i];
            var b = profile[i + 1];
            if (xMm <= b.X)
            {
                var dx = b.X - a.X;
                if (dx <= GeometryEpsilon)
                {
                    return Math.Max(0.0, b.Y);
                }

                var t = Math.Clamp((xMm - a.X) / dx, 0.0, 1.0);
                return Math.Max(0.0, a.Y + (b.Y - a.Y) * t);
            }
        }

        return Math.Max(0.0, profile[^1].Y);
    }

    private static (XlsxAeroInput Input, bool HasExposedSpan) BuildXlsxInputFromParts(
        WingPart mainWing,
        double fuselageWidthMm,
        double fuselageLengthMm,
        WingPart? hTail,
        WingPart? vTail,
        ExactAeroResult exact,
        AtmosphereProperties atmosphere,
        ProjectAeroOptions options,
        double? assumedSpeedOverrideMs,
        List<string> warnings)
    {
        var exposedSections = ExtractExposedSections(mainWing, fuselageWidthMm);
        var (effectiveHTail, effectiveVTail) = ResolveTailPairWithVTailSupport(hTail, vTail);
        var (hRootM, hTipM, hHalfSpanM) = ExtractHTailCompatParams(effectiveHTail, exact.HTailAreaM2);

        var mainMetrics = ComputePlanformMetrics(mainWing, fuselageWidthMm, extendRootToCenterline: true, new List<string>());
        var hArmMm = options.HTailMomentArmOverrideMm
            ?? (effectiveHTail is not null
                ? Math.Abs(EvaluateTailComponent(effectiveHTail, isVerticalComponent: false, new List<string>()).Ac25XMm - mainMetrics.AerodynamicCenter25XMm)
                : 0.0);

        var vArmMm = options.VTailMomentArmOverrideMm
            ?? (effectiveVTail is not null
                ? Math.Abs(EvaluateTailComponent(effectiveVTail, isVerticalComponent: true, new List<string>()).Ac25XMm - mainMetrics.AerodynamicCenter25XMm)
                : 0.0);

        if (exposedSections.Count < 2
            || (exposedSections[^1].SpanY - exposedSections[0].SpanY) <= GeometryEpsilon
            || exact.ExposedWingAreaM2 <= GeometryEpsilon)
        {
            warnings.Add(
                $"主翼 '{mainWing.Name}' は胴体幅 ({fuselageWidthMm:F1} mm) の外側に露出スパンがないため（露出面積 0）、xlsx 互換値を縮退値として算出しました。");

            var degenerateInput = new XlsxAeroInput(
                RootChordM: mainWing.Sections[0].ChordMm * MmToM,
                MidChordM: 0.0,
                TipChordM: mainWing.Sections[^1].ChordMm * MmToM,
                InnerHalfSpanM: 0.0,
                OuterHalfSpanM: 0.0,
                FuselageWidthM: fuselageWidthMm * MmToM,
                RootCl: options.DefaultCl,
                MidCl: options.DefaultCl,
                TipCl: options.DefaultCl,
                HTailRootChordM: hRootM,
                HTailTipChordM: hTipM,
                HTailHalfSpanM: hHalfSpanM,
                VTailAreaM2: exact.VTailAreaM2,
                HTailMomentArmM: hArmMm * MmToM,
                VTailMomentArmM: vArmMm * MmToM,
                AircraftMassKg: options.AircraftMassKg,
                DensityKgM3: atmosphere.DensityKgM3,
                KinematicViscosityM2S: atmosphere.KinematicViscosityM2S,
                AssumedSpeedOverrideMs: assumedSpeedOverrideMs,
                FuselageLengthM: fuselageLengthMm * MmToM,
                IsEllipticalWing: false);

            return (degenerateInput, false);
        }

        double rootChordM;
        double midChordM;
        double tipChordM;
        double innerHalfSpanM;
        double outerHalfSpanM;

        if (exposedSections.Count == 2)
        {
            var s0 = exposedSections[0];
            var s1 = exposedSections[1];
            var halfSpanM = (s1.SpanY - s0.SpanY) * MmToM;
            rootChordM = s0.ChordMm * MmToM;
            tipChordM = s1.ChordMm * MmToM;
            midChordM = 0.5 * (rootChordM + tipChordM);
            innerHalfSpanM = 0.5 * halfSpanM;
            outerHalfSpanM = 0.5 * halfSpanM;
        }
        else if (exposedSections.Count == 3)
        {
            rootChordM = exposedSections[0].ChordMm * MmToM;
            midChordM = exposedSections[1].ChordMm * MmToM;
            tipChordM = exposedSections[2].ChordMm * MmToM;
            innerHalfSpanM = (exposedSections[1].SpanY - exposedSections[0].SpanY) * MmToM;
            outerHalfSpanM = (exposedSections[2].SpanY - exposedSections[1].SpanY) * MmToM;
        }
        else
        {
            warnings.Add(
                $"主翼 '{mainWing.Name}' の露呈セクション数が {exposedSections.Count} 箇所（3 段以上）のため、xlsx 互換値では面積等価の 2 段テーパー近似値を使用しています。精密評価には厳密値 (Exact) を参照してください。");

            var halfSpanM = (exposedSections[^1].SpanY - exposedSections[0].SpanY) * MmToM;
            rootChordM = exposedSections[0].ChordMm * MmToM;
            tipChordM = exposedSections[^1].ChordMm * MmToM;
            var effectiveDoubleAreaM2 = mainWing.Symmetry
                ? exact.ExposedWingAreaM2
                : 2.0 * exact.ExposedWingAreaM2;
            var areaEquivalentMidChordM = halfSpanM > GeometryEpsilon
                ? (effectiveDoubleAreaM2 / halfSpanM) - 0.5 * (rootChordM + tipChordM)
                : exposedSections[exposedSections.Count / 2].ChordMm * MmToM;

            midChordM = areaEquivalentMidChordM >= 0.0
                ? areaEquivalentMidChordM
                : exposedSections[exposedSections.Count / 2].ChordMm * MmToM;
            innerHalfSpanM = 0.5 * halfSpanM;
            outerHalfSpanM = 0.5 * halfSpanM;
        }

        if (!mainWing.Symmetry)
        {
            innerHalfSpanM *= 0.5;
            outerHalfSpanM *= 0.5;
            warnings.Add(
                $"主翼 '{mainWing.Name}' は非対称 (Symmetry=false) のため、xlsx 互換入力の半スパンを片側換算で調整しました。");
        }

        var input = new XlsxAeroInput(
            RootChordM: rootChordM,
            MidChordM: midChordM,
            TipChordM: tipChordM,
            InnerHalfSpanM: innerHalfSpanM,
            OuterHalfSpanM: outerHalfSpanM,
            FuselageWidthM: fuselageWidthMm * MmToM,
            RootCl: options.DefaultCl,
            MidCl: options.DefaultCl,
            TipCl: options.DefaultCl,
            HTailRootChordM: hRootM,
            HTailTipChordM: hTipM,
            HTailHalfSpanM: hHalfSpanM,
            VTailAreaM2: exact.VTailAreaM2,
            HTailMomentArmM: hArmMm * MmToM,
            VTailMomentArmM: vArmMm * MmToM,
            AircraftMassKg: options.AircraftMassKg,
            DensityKgM3: atmosphere.DensityKgM3,
            KinematicViscosityM2S: atmosphere.KinematicViscosityM2S,
            AssumedSpeedOverrideMs: assumedSpeedOverrideMs,
            FuselageLengthM: fuselageLengthMm * MmToM,
            IsEllipticalWing: false);

        return (input, true);
    }

    private static CompatAeroResult BuildDegenerateCompatResult(
        XlsxAeroInput input,
        double exactTotalWingSpanM,
        string mainWingName,
        double fuselageWidthMm)
    {
        var referenceSpeed = input.AssumedSpeedOverrideMs ?? 0.0;
        var rootRe = referenceSpeed * input.RootChordM / input.KinematicViscosityM2S;
        var tipRe = referenceSpeed * input.TipChordM / input.KinematicViscosityM2S;
        var fuselageRe = referenceSpeed * input.FuselageLengthM / input.KinematicViscosityM2S;
        var hTailArea = (input.HTailRootChordM + input.HTailTipChordM) * input.HTailHalfSpanM;
        var warnings = new[]
        {
            $"主翼 '{mainWingName}' は胴体幅 ({fuselageWidthMm:F1} mm) の外側に露出スパンがないため（露出面積 0）、xlsx 互換値を縮退値として算出しました。"
        };

        return new CompatAeroResult(
            ExposedWingAreaM2: 0.0,
            TotalWingSpanM: Math.Max(exactTotalWingSpanM, input.FuselageWidthM),
            MeanChordCompatM: 0.0,
            AspectRatioCompat: 0.0,
            SpanWeightedCl: input.RootCl,
            CruiseSpeedMs: 0.0,
            ReferenceSpeedForSectionReMs: referenceSpeed,
            RepresentativeRe: 0.0,
            RootRe: rootRe,
            MidRe: 0.0,
            TipRe: tipRe,
            FuselageRe: fuselageRe,
            WingLoadingKgM2: 0.0,
            WingLoadingGDm2: 0.0,
            HTailAreaM2: hTailArea,
            HTailVolumeCoeffCh: 0.0,
            VTailAreaM2: input.VTailAreaM2,
            VTailVolumeCoeffCv: 0.0,
            EllipticalMacPositionM: null,
            Warnings: warnings);
    }

    private static IReadOnlyList<(string Label, double Re)> BuildExactSectionRes(
        WingPart mainWing,
        WingPart? effectiveHTail,
        WingPart? effectiveVTail,
        double cruiseSpeedMs,
        double kinematicViscosityM2S)
    {
        var list = new List<(string Label, double Re)>(4)
        {
            ("主翼翼根", cruiseSpeedMs * (mainWing.Sections[0].ChordMm * MmToM) / kinematicViscosityM2S),
            ("主翼翼端", cruiseSpeedMs * (mainWing.Sections[^1].ChordMm * MmToM) / kinematicViscosityM2S)
        };

        if (effectiveHTail is not null && ReferenceEquals(effectiveHTail, effectiveVTail))
        {
            var minChordM = GetMinPositiveChordM(effectiveHTail);
            list.Add(("V尾翼最小翼弦", cruiseSpeedMs * minChordM / kinematicViscosityM2S));
            return list;
        }

        if (effectiveHTail is not null)
        {
            var minChordM = GetMinPositiveChordM(effectiveHTail);
            list.Add(("水平尾翼最小翼弦", cruiseSpeedMs * minChordM / kinematicViscosityM2S));
        }

        if (effectiveVTail is not null)
        {
            var minChordM = GetMinPositiveChordM(effectiveVTail);
            list.Add(("垂直尾翼最小翼弦", cruiseSpeedMs * minChordM / kinematicViscosityM2S));
        }

        return list;
    }

    private static double GetMinPositiveChordM(WingPart wing)
    {
        var minChordMm = 0.0;
        foreach (var section in wing.Sections)
        {
            if (section.ChordMm > GeometryEpsilon && (minChordMm <= 0.0 || section.ChordMm < minChordMm))
            {
                minChordMm = section.ChordMm;
            }
        }

        return minChordMm * MmToM;
    }

    private static List<(double SpanY, double ChordMm)> ExtractExposedSections(WingPart mainWing, double fuselageWidthMm)
    {
        var halfFuselageMm = fuselageWidthMm * 0.5;
        var lateralOffsetMm = Math.Abs(mainWing.Origin.Y);
        var result = new List<(double SpanY, double ChordMm)>();

        for (var i = 0; i < mainWing.Sections.Count; i++)
        {
            var current = mainWing.Sections[i];
            var yCurrent = lateralOffsetMm + current.SpanPositionMm;

            if (result.Count == 0 && yCurrent >= halfFuselageMm - GeometryEpsilon)
            {
                if (i > 0)
                {
                    var prev = mainWing.Sections[i - 1];
                    var yPrev = lateralOffsetMm + prev.SpanPositionMm;
                    var dy = yCurrent - yPrev;
                    if (yPrev < halfFuselageMm - GeometryEpsilon && dy > GeometryEpsilon)
                    {
                        var t = (halfFuselageMm - yPrev) / dy;
                        var cClip = prev.ChordMm + (current.ChordMm - prev.ChordMm) * t;
                        result.Add((halfFuselageMm, cClip));
                    }
                }

                result.Add((Math.Max(yCurrent, halfFuselageMm), current.ChordMm));
            }
            else if (result.Count > 0)
            {
                if (Math.Abs(yCurrent - result[^1].SpanY) > GeometryEpsilon)
                {
                    result.Add((yCurrent, current.ChordMm));
                }
                else
                {
                    result[^1] = (yCurrent, current.ChordMm);
                }
            }
        }

        return result;
    }

    private static (double RootChordM, double TipChordM, double HalfSpanM) ExtractHTailCompatParams(
        WingPart? hTail,
        double exactHTailAreaM2)
    {
        if (hTail is null || hTail.Sections.Count < 2 || exactHTailAreaM2 <= GeometryEpsilon)
        {
            return (0.0, 0.0, 0.0);
        }

        var rootChordM = hTail.Sections[0].ChordMm * MmToM;
        var tipChordM = hTail.Sections[^1].ChordMm * MmToM;
        var chordSum = rootChordM + tipChordM;
        if (chordSum <= GeometryEpsilon)
        {
            return (0.0, 0.0, 0.0);
        }

        var halfSpanM = exactHTailAreaM2 / chordSum;
        return (rootChordM, tipChordM, halfSpanM);
    }
}
