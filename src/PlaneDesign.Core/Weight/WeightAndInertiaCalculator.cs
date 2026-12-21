using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;

namespace PlaneDesign.Core.Weight;

public sealed record ElectronicsPresetItem(
    string Name,
    double DefaultMassGrams,
    double MinMassGrams,
    double MaxMassGrams,
    int DefaultQuantity,
    Point3D DefaultCgMm);

public sealed record WeightBreakdownRow(
    string Name,
    string Category,
    double? VolumeCm3,
    double UnitMassGrams,
    int Quantity,
    double SubtotalGrams,
    double MinSubtotalGrams,
    double MaxSubtotalGrams,
    Point3D CenterOfGravityMm,
    bool IsEstimatedRange);

public sealed record InertiaTensorMm2G(
    double Ixx,
    double Iyy,
    double Izz,
    double Ixz);

public sealed record MassInertiaSi(
    double TotalMassKg,
    double CgXM,
    double CgYM,
    double CgZM,
    double IxxKgM2,
    double IyyKgM2,
    double IzzKgM2,
    double IxzKgM2);

public sealed record WeightCalculationOptions(
    bool UseStandardElectronicsPresets = true,
    double? PlateWingThicknessMm = null,
    int FuselageVolumeSlices = 80);

public sealed record WeightAndInertiaResult(
    IReadOnlyList<WeightBreakdownRow> Rows,
    double WingFoamMassGrams,
    double FuselageFoamMassGrams,
    double ElectronicsMassGrams,
    double CustomItemsMassGrams,
    double TotalMassGrams,
    double MinTotalMassGrams,
    double MaxTotalMassGrams,
    Point3D CenterOfGravityMm,
    InertiaTensorMm2G InertiaMm2G,
    MassInertiaSi Si,
    bool StandardElectronicsApplied,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 機体制作前提第5章・SPEC 6.2 に基づく 4 要素重量・3D 重心・概算慣性テンソル計算器。
/// 機体座標系 (mm, +X: 後方, +Y: 右翼, +Z: 上方) で集計し、XFLR5 / flow5 向け SI 単位へ変換する。
/// </summary>
public static class WeightAndInertiaCalculator
{
    public const double MinAutoPresetTotalMassGrams = 150.0;
    public const double MaxAutoPresetTotalMassGrams = 400.0;

    /// <summary>
    /// NACA 0008 の無次元断面積の近似値 (翼型未設定時のフォールバック値)。
    /// </summary>
    private const double DefaultFallbackUnitAirfoilArea = 0.0548;
    private const double DefaultFallbackCentroidX = 0.42;
    private const double DefaultFallbackVarX = 0.055;
    private const double DefaultFallbackVarZ = 0.0004;
    private const double MaxWingDihedralDeg = 89.5;
    private const double MassEpsilon = 1e-12;

    private const string WingFoamCategory = "WingFoam";
    private const string FuselageFoamCategory = "FuselageFoam";
    private const string ElectronicsCategory = "Electronics";

    // 3 点 Gauss-Legendre 求積 (区間 [0, 1] 上で 5 次以下の多項式を厳密積分)
    private static readonly (double T, double Weight)[] GaussLegendre3 =
    [
        (0.5 - 0.5 * Math.Sqrt(0.6), 5.0 / 18.0),
        (0.5, 8.0 / 18.0),
        (0.5 + 0.5 * Math.Sqrt(0.6), 5.0 / 18.0)
    ];

    public static IReadOnlyList<ElectronicsPresetItem> StandardElectronicsPresets { get; } =
    [
        new("Motor", 19.0, 18.0, 20.0, 1, Point3D.Zero),
        new("ESC", 18.0, 16.0, 20.0, 1, Point3D.Zero),
        new("2S LiPo Battery", 30.0, 20.0, 40.0, 1, Point3D.Zero),
        new("Micro Servo (Light)", 2.2, 2.2, 2.2, 2, Point3D.Zero),
        new("Micro Servo (Strong)", 3.85, 3.7, 4.0, 1, Point3D.Zero),
        new("Propeller", 3.0, 3.0, 3.0, 1, Point3D.Zero),
        new("Receiver", 6.0, 6.0, 6.0, 1, Point3D.Zero),
        new("Wiring Harness", 12.5, 10.0, 15.0, 1, Point3D.Zero)
    ];

    public static double ComputeUnitAirfoilArea(AirfoilData? airfoil)
    {
        if (airfoil is null || airfoil.Points is null || airfoil.Points.Count < 3)
        {
            return DefaultFallbackUnitAirfoilArea;
        }

        var area = Math.Abs(AirfoilParser.ComputeSignedArea(airfoil.Points));
        return area > 1e-12 ? area : DefaultFallbackUnitAirfoilArea;
    }

    public static WeightAndInertiaResult Calculate(PlaneProject project, WeightCalculationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(project.Parts);
        ArgumentNullException.ThrowIfNull(project.Airfoils);
        ArgumentNullException.ThrowIfNull(project.WeightSettings);

        options ??= new WeightCalculationOptions();
        if (options.PlateWingThicknessMm.HasValue)
        {
            NumericGuards.EnsurePositive(options.PlateWingThicknessMm.Value, nameof(options.PlateWingThicknessMm));
        }

        if (options.FuselageVolumeSlices < 4)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.FuselageVolumeSlices,
                "FuselageVolumeSlices must be >= 4.");
        }

        project.WeightSettings.Validate();

        var foamDensity = project.WeightSettings.FoamDensityGPerCm3;
        var airfoilsById = BuildAirfoilMap(project.Airfoils);
        var warnings = new List<string>();
        var rows = new List<WeightBreakdownRow>();
        var massElements = new List<MassElement>();

        var wingFoamMass = 0.0;
        var fuselageFoamMass = 0.0;

        foreach (var part in project.Parts)
        {
            ArgumentNullException.ThrowIfNull(part, nameof(project.Parts));
            part.Validate();

            switch (part)
            {
                case WingPart wing:
                {
                    var wingCalc = CalculateWingPart(
                        wing,
                        airfoilsById,
                        foamDensity,
                        options.PlateWingThicknessMm,
                        warnings);
                    rows.Add(wingCalc.Row);
                    wingFoamMass += wingCalc.Row.SubtotalGrams;
                    massElements.AddRange(wingCalc.Elements);
                    break;
                }
                case FuselagePart fuselage:
                {
                    var fuseCalc = CalculateFuselagePart(
                        fuselage,
                        foamDensity,
                        options.FuselageVolumeSlices,
                        warnings);
                    if (fuseCalc.Row is not null)
                    {
                        rows.Add(fuseCalc.Row);
                        fuselageFoamMass += fuseCalc.Row.SubtotalGrams;
                        massElements.AddRange(fuseCalc.Elements);
                    }
                    break;
                }
                case CustomPart:
                    break;
            }
        }

        var customItems = project.WeightSettings.CustomItems ?? [];
        var customElectronicsRows = new List<WeightBreakdownRow>();
        var customOtherRows = new List<WeightBreakdownRow>();
        var customElectronicsMass = 0.0;
        var customElectronicsMin = 0.0;
        var customElectronicsMax = 0.0;
        var customOtherMass = 0.0;
        var customOtherMin = 0.0;
        var customOtherMax = 0.0;
        var customElements = new List<MassElement>();

        foreach (var item in customItems)
        {
            var subtotal = item.MassGrams * item.Quantity;
            var minUnit = Math.Min(item.MassGrams, item.MinMassGrams ?? item.MassGrams);
            var maxUnit = Math.Max(item.MassGrams, item.MaxMassGrams ?? item.MassGrams);
            var minSubtotal = minUnit * item.Quantity;
            var maxSubtotal = maxUnit * item.Quantity;
            var isRange = maxSubtotal - minSubtotal > 1e-12;

            var row = new WeightBreakdownRow(
                Name: item.Name,
                Category: item.Category,
                VolumeCm3: null,
                UnitMassGrams: item.MassGrams,
                Quantity: item.Quantity,
                SubtotalGrams: subtotal,
                MinSubtotalGrams: minSubtotal,
                MaxSubtotalGrams: maxSubtotal,
                CenterOfGravityMm: item.CenterOfGravityMm,
                IsEstimatedRange: isRange);

            if (subtotal > 0.0)
            {
                customElements.Add(new MassElement(subtotal, item.CenterOfGravityMm, 0.0, 0.0, 0.0, 0.0));
            }

            if (IsElectronicsCategory(item.Category))
            {
                customElectronicsRows.Add(row);
                customElectronicsMass += subtotal;
                customElectronicsMin += minSubtotal;
                customElectronicsMax += maxSubtotal;
            }
            else
            {
                customOtherRows.Add(row);
                customOtherMass += subtotal;
                customOtherMin += minSubtotal;
                customOtherMax += maxSubtotal;
            }
        }

        var hasCustomElectronics = customElectronicsRows.Any(r => r.Quantity > 0);
        var electronicsMass = customElectronicsMass;
        var electronicsMin = customElectronicsMin;
        var electronicsMax = customElectronicsMax;
        var standardElectronicsApplied = false;

        if (hasCustomElectronics && options.UseStandardElectronicsPresets)
        {
            var enteredCount = customElectronicsRows.Count(r => r.Quantity > 0);
            if (enteredCount < StandardElectronicsPresets.Count)
            {
                warnings.Add(
                    $"CustomItems に電装品（Electronics / メカ類）が一部（{enteredCount} 項目）のみ入力されているため、未入力の標準メカ目安表項目は自動補完していません。必要な電装品がすべて計上されているか確認してください。");
            }
        }

        if (options.UseStandardElectronicsPresets && !hasCustomElectronics)
        {
            if (project.WeightSettings.EffectiveIsMultiEngine || project.WeightSettings.IsAutonomous)
            {
                var reasons = new List<string>(2);
                if (project.WeightSettings.EffectiveIsMultiEngine)
                {
                    reasons.Add("双発以上");
                }
                if (project.WeightSettings.IsAutonomous)
                {
                    reasons.Add("自動操縦機");
                }

                warnings.Add(
                    $"対象外機体（{string.Join("・", reasons)}）に該当するため、標準メカ目安表を自動適用しませんでした。仕様値または実測値を入力してください。");
            }
            else
            {
                var presetTotal = StandardElectronicsPresets.Sum(p => p.DefaultMassGrams * p.DefaultQuantity);
                var tentativeTotal = wingFoamMass + fuselageFoamMass + customOtherMass + presetTotal;

                if (tentativeTotal < MinAutoPresetTotalMassGrams || tentativeTotal > MaxAutoPresetTotalMassGrams)
                {
                    warnings.Add(
                        $"標準メカ目安表を仮適用した総重量 ({tentativeTotal:F1} g) が 150g 未満または 400g 超に該当するため、標準目安表を自動適用しませんでした。仕様値または実測値を入力してください。");
                }
                else
                {
                    standardElectronicsApplied = true;
                    warnings.Add(
                        "標準メカ目安表の各項目は仮置き重心（原点 (0, 0, 0) mm）で計算しています。正確な全機 CG および慣性モーメントには、各電装品の実配置と実測値を入力してください。");

                    foreach (var preset in StandardElectronicsPresets)
                    {
                        var subtotal = preset.DefaultMassGrams * preset.DefaultQuantity;
                        var minSubtotal = preset.MinMassGrams * preset.DefaultQuantity;
                        var maxSubtotal = preset.MaxMassGrams * preset.DefaultQuantity;
                        var isRange = maxSubtotal - minSubtotal > 1e-12;

                        rows.Add(new WeightBreakdownRow(
                            Name: preset.Name,
                            Category: ElectronicsCategory,
                            VolumeCm3: null,
                            UnitMassGrams: preset.DefaultMassGrams,
                            Quantity: preset.DefaultQuantity,
                            SubtotalGrams: subtotal,
                            MinSubtotalGrams: minSubtotal,
                            MaxSubtotalGrams: maxSubtotal,
                            CenterOfGravityMm: preset.DefaultCgMm,
                            IsEstimatedRange: isRange));

                        electronicsMass += subtotal;
                        electronicsMin += minSubtotal;
                        electronicsMax += maxSubtotal;

                        if (subtotal > 0.0)
                        {
                            massElements.Add(new MassElement(subtotal, preset.DefaultCgMm, 0.0, 0.0, 0.0, 0.0));
                        }
                    }
                }
            }
        }

        rows.AddRange(customElectronicsRows);
        rows.AddRange(customOtherRows);
        massElements.AddRange(customElements);

        var totalMassGrams = wingFoamMass + fuselageFoamMass + electronicsMass + customOtherMass;
        var minTotalMassGrams = wingFoamMass + fuselageFoamMass + electronicsMin + customOtherMin;
        var maxTotalMassGrams = wingFoamMass + fuselageFoamMass + electronicsMax + customOtherMax;

        Point3D cgMm;
        InertiaTensorMm2G inertiaMm2G;

        if (totalMassGrams > MassEpsilon)
        {
            cgMm = ComputeCenterOfGravity(massElements, totalMassGrams);
            inertiaMm2G = ComputeInertiaTensor(massElements, cgMm);
        }
        else
        {
            cgMm = Point3D.Zero;
            inertiaMm2G = new InertiaTensorMm2G(0.0, 0.0, 0.0, 0.0);
            warnings.Add("総重量が 0 g のため、全機重心および慣性テンソルは原点・ゼロとして返しました。");
        }

        var si = new MassInertiaSi(
            TotalMassKg: totalMassGrams * 1e-3,
            CgXM: cgMm.X * 1e-3,
            CgYM: cgMm.Y * 1e-3,
            CgZM: cgMm.Z * 1e-3,
            IxxKgM2: inertiaMm2G.Ixx * 1e-9,
            IyyKgM2: inertiaMm2G.Iyy * 1e-9,
            IzzKgM2: inertiaMm2G.Izz * 1e-9,
            IxzKgM2: inertiaMm2G.Ixz * 1e-9);

        return new WeightAndInertiaResult(
            Rows: rows,
            WingFoamMassGrams: wingFoamMass,
            FuselageFoamMassGrams: fuselageFoamMass,
            ElectronicsMassGrams: electronicsMass,
            CustomItemsMassGrams: customOtherMass,
            TotalMassGrams: totalMassGrams,
            MinTotalMassGrams: minTotalMassGrams,
            MaxTotalMassGrams: maxTotalMassGrams,
            CenterOfGravityMm: cgMm,
            InertiaMm2G: inertiaMm2G,
            Si: si,
            StandardElectronicsApplied: standardElectronicsApplied,
            Warnings: warnings);
    }

    private static Dictionary<Guid, AirfoilData> BuildAirfoilMap(IReadOnlyList<AirfoilData> airfoils)
    {
        var map = new Dictionary<Guid, AirfoilData>(airfoils.Count);
        foreach (var airfoil in airfoils)
        {
            ArgumentNullException.ThrowIfNull(airfoil, nameof(airfoils));
            map[airfoil.Id] = airfoil;
        }
        return map;
    }

    private static (WeightBreakdownRow Row, List<MassElement> Elements) CalculateWingPart(
        WingPart wing,
        IReadOnlyDictionary<Guid, AirfoilData> airfoilsById,
        double foamDensityGPerCm3,
        double? plateWingThicknessMm,
        List<string> warnings)
    {
        if (wing.Sections.Count < 2)
        {
            warnings.Add($"翼パーツ '{wing.Name}' のセクション数が 2 未満のため、発泡材体積を 0 cm³ としました。");
            var emptyRow = new WeightBreakdownRow(
                Name: wing.Name,
                Category: WingFoamCategory,
                VolumeCm3: 0.0,
                UnitMassGrams: 0.0,
                Quantity: 1,
                SubtotalGrams: 0.0,
                MinSubtotalGrams: 0.0,
                MaxSubtotalGrams: 0.0,
                CenterOfGravityMm: wing.Origin,
                IsEstimatedRange: false);
            return (emptyRow, []);
        }

        var isVTail = wing.Kind == PartKind.VTail;
        double[] sides;
        if (isVTail && Math.Abs(wing.Origin.Y) <= 1e-6)
        {
            if (wing.Symmetry)
            {
                warnings.Add(
                    $"垂直尾翼 '{wing.Name}' は中心面 (Origin.Y = 0 mm) 上にあり Symmetry=true が設定されていますが、単一垂直尾翼として 1 枚分のみ計上しました。");
            }

            sides = [1.0];
        }
        else
        {
            sides = wing.Symmetry ? [1.0, -1.0] : [1.0];
        }
        var elements = new List<MassElement>();
        var totalVolumeCm3 = 0.0;
        var totalMassGrams = 0.0;
        var warnedFallback = false;
        var missingAirfoilIdsWarned = new HashSet<Guid>();

        // 翼根から翼端までの Z 高さを累積 (VTail 以外の各パネルの上反角による垂直変位)
        var sectionZMm = new double[wing.Sections.Count];
        sectionZMm[0] = isVTail
            ? wing.Origin.Z + wing.Sections[0].SpanPositionMm
            : wing.Origin.Z;

        for (var i = 0; i < wing.Sections.Count - 1; i++)
        {
            var s0 = wing.Sections[i];
            var s1 = wing.Sections[i + 1];
            var dSpan = s1.SpanPositionMm - s0.SpanPositionMm;

            if (isVTail)
            {
                sectionZMm[i + 1] = wing.Origin.Z + s1.SpanPositionMm;
            }
            else
            {
                ValidateWingDihedral(s0.DihedralDeg, wing.Name, i);
                var dihedralRad = s0.DihedralDeg * Math.PI / 180.0;
                sectionZMm[i + 1] = sectionZMm[i] + dSpan * Math.Tan(dihedralRad);
            }
        }

        Guid? inheritedAirfoilId = null;

        for (var i = 0; i < wing.Sections.Count - 1; i++)
        {
            var s0 = wing.Sections[i];
            var s1 = wing.Sections[i + 1];
            if (s0.AirfoilId.HasValue)
            {
                inheritedAirfoilId = s0.AirfoilId.Value;
            }

            var dSpan = s1.SpanPositionMm - s0.SpanPositionMm;
            if (dSpan <= 0.0 || (s0.ChordMm <= 0.0 && s1.ChordMm <= 0.0))
            {
                continue;
            }

            var dihedralRad = isVTail ? 0.0 : s0.DihedralDeg * Math.PI / 180.0;
            var developedLenMm = isVTail ? dSpan : dSpan / Math.Cos(dihedralRad);
            var c0 = s0.ChordMm;
            var c1 = s1.ChordMm;

            AirfoilProps props0;
            AirfoilProps props1;
            bool sameAirfoil;
            double halfPanelVolumeCm3;

            var rootAid = s0.AirfoilId ?? inheritedAirfoilId;
            var tipAid = s1.AirfoilId ?? rootAid;
            double? panelPlateThicknessMm = plateWingThicknessMm
                ?? (rootAid is null && tipAid is null ? wing.EffectivePlateThicknessMm : null);

            if (panelPlateThicknessMm.HasValue)
            {
                var tPlate = panelPlateThicknessMm.Value;
                halfPanelVolumeCm3 = 0.5 * (c0 + c1) * developedLenMm * tPlate / 1000.0;
                props0 = new AirfoilProps(
                    UnitArea: 0.0,
                    CentroidX: 0.5,
                    CentroidZ: 0.0,
                    VarX: 1.0 / 12.0,
                    VarZ: 0.0,
                    CovXZ: 0.0);
                props1 = props0;
                sameAirfoil = true;
            }
            else
            {
                props0 = ResolveAirfoilProps(
                    rootAid,
                    airfoilsById,
                    wing.Name,
                    ref warnedFallback,
                    missingAirfoilIdsWarned,
                    warnings);

                sameAirfoil = tipAid == rootAid;
                props1 = sameAirfoil
                    ? props0
                    : ResolveAirfoilProps(
                        tipAid,
                        airfoilsById,
                        wing.Name,
                        ref warnedFallback,
                        missingAirfoilIdsWarned,
                        warnings);

                var a0 = props0.UnitArea;
                var a1 = props1.UnitArea;
                halfPanelVolumeCm3 = sameAirfoil
                    ? a0 * developedLenMm * (c0 * c0 + c0 * c1 + c1 * c1) / 3.0 / 1000.0
                    : developedLenMm * (c0 * c0 * (3.0 * a0 + a1) + 2.0 * c0 * c1 * (a0 + a1) + c1 * c1 * (a0 + 3.0 * a1)) / 12.0 / 1000.0;
            }

            var halfPanelMassGrams = halfPanelVolumeCm3 * foamDensityGPerCm3;
            if (halfPanelMassGrams <= 0.0)
            {
                continue;
            }

            totalVolumeCm3 += halfPanelVolumeCm3 * sides.Length;
            totalMassGrams += halfPanelMassGrams * sides.Length;

            // パネル内の質量重み分布を 3 点 Gauss-Legendre 求積で展開し、重心・慣性テンソルを厳密化
            var weightSum = 0.0;
            var nodeFactors = new double[GaussLegendre3.Length];
            for (var k = 0; k < GaussLegendre3.Length; k++)
            {
                var t = GaussLegendre3[k].T;
                var c = c0 + (c1 - c0) * t;
                var factor = panelPlateThicknessMm.HasValue
                    ? c
                    : (props0.UnitArea + (props1.UnitArea - props0.UnitArea) * t) * c * c;
                nodeFactors[k] = GaussLegendre3[k].Weight * factor;
                weightSum += nodeFactors[k];
            }

            if (weightSum <= MassEpsilon)
            {
                continue;
            }

            var leX0 = wing.Origin.X + s0.XOffsetMm;
            var leX1 = wing.Origin.X + s1.XOffsetMm;
            var alpha0 = s0.EffectiveAngleDeg * Math.PI / 180.0;
            var alpha1 = s1.EffectiveAngleDeg * Math.PI / 180.0;
            var z0 = sectionZMm[i];
            var z1 = sectionZMm[i + 1];

            foreach (var sideSign in sides)
            {
                for (var k = 0; k < GaussLegendre3.Length; k++)
                {
                    var nodeMass = halfPanelMassGrams * (nodeFactors[k] / weightSum);
                    if (nodeMass <= 0.0)
                    {
                        continue;
                    }

                    var t = GaussLegendre3[k].T;
                    var secProps = sameAirfoil ? props0 : LerpAirfoilProps(props0, props1, t);
                    var chord = c0 + (c1 - c0) * t;
                    var alpha = alpha0 + (alpha1 - alpha0) * t;
                    var cosA = Math.Cos(alpha);
                    var sinA = Math.Sin(alpha);

                    // WingFilletEngine と同一符号規約: rx = lx*cos + lz*sin, rz = -lx*sin + lz*cos
                    var localX = (secProps.CentroidX * cosA + secProps.CentroidZ * sinA) * chord;
                    var localThick = (-secProps.CentroidX * sinA + secProps.CentroidZ * cosA) * chord;

                    var xMm = leX0 + (leX1 - leX0) * t + localX;
                    double yMm;
                    double zMm;

                    double varX;
                    double varY;
                    double varZ;
                    double covXZ;

                    var rotVarX = chord * chord * (cosA * cosA * secProps.VarX + sinA * sinA * secProps.VarZ + 2.0 * sinA * cosA * secProps.CovXZ);
                    var rotVarT = panelPlateThicknessMm.HasValue
                        ? (panelPlateThicknessMm.Value * panelPlateThicknessMm.Value) / 12.0
                        : chord * chord * (sinA * sinA * secProps.VarX + cosA * cosA * secProps.VarZ - 2.0 * sinA * cosA * secProps.CovXZ);
                    var rotCovXT = chord * chord * ((secProps.VarZ - secProps.VarX) * sinA * cosA + secProps.CovXZ * (cosA * cosA - sinA * sinA));

                    if (isVTail)
                    {
                        yMm = sideSign * wing.Origin.Y;
                        zMm = z0 + (z1 - z0) * t;
                        varX = rotVarX;
                        varY = rotVarT;
                        varZ = 0.0;
                        covXZ = 0.0;
                    }
                    else
                    {
                        var spanY = wing.Origin.Y + s0.SpanPositionMm + dSpan * t;
                        var cosD = Math.Cos(dihedralRad);
                        var sinD = Math.Sin(dihedralRad);

                        yMm = sideSign * (spanY - localThick * sinD);
                        zMm = z0 + (z1 - z0) * t + localThick * cosD;

                        varX = rotVarX;
                        varY = sinD * sinD * rotVarT;
                        varZ = cosD * cosD * rotVarT;
                        covXZ = cosD * rotCovXT;
                    }

                    elements.Add(new MassElement(
                        MassGrams: nodeMass,
                        CgMm: new Point3D(xMm, yMm, zMm),
                        LocalIxxMm2G: nodeMass * (varY + varZ),
                        LocalIyyMm2G: nodeMass * (varX + varZ),
                        LocalIzzMm2G: nodeMass * (varX + varY),
                        LocalIxzMm2G: nodeMass * covXZ));
                }
            }
        }

        var wingCg = totalMassGrams > MassEpsilon
            ? ComputeCenterOfGravity(elements, totalMassGrams)
            : wing.Origin;

        var row = new WeightBreakdownRow(
            Name: wing.Name,
            Category: WingFoamCategory,
            VolumeCm3: totalVolumeCm3,
            UnitMassGrams: totalMassGrams,
            Quantity: 1,
            SubtotalGrams: totalMassGrams,
            MinSubtotalGrams: totalMassGrams,
            MaxSubtotalGrams: totalMassGrams,
            CenterOfGravityMm: wingCg,
            IsEstimatedRange: false);

        return (row, elements);
    }

    private static (WeightBreakdownRow? Row, List<MassElement> Elements) CalculateFuselagePart(
        FuselagePart fuselage,
        double foamDensityGPerCm3,
        int slices,
        List<string> warnings)
    {
        if (fuselage.Stations.Count < 2)
        {
            warnings.Add($"胴体パーツ '{fuselage.Name}' のステーション数が 2 未満のため、体積・重量計算をスキップしました。");
            return (null, []);
        }

        var volResult = FuselageVolumeCalculator.Calculate(fuselage, foamDensityGPerCm3, slices);
        warnings.AddRange(volResult.Warnings);

        var massGrams = volResult.FoamMassGrams;
        var volumeCm3 = volResult.NetFoamVolumeCm3;
        var xMin = fuselage.Stations[0].XMm;
        var xMax = fuselage.Stations[^1].XMm;

        // 胴体の断面輪郭（中空内周含む）から Z 重心と概算局所慣性モーメントを推定 (体積と X 重心は FuselageVolumeCalculator を正とする)
        var (cgLocalY, cgLocalZ, varX, varY, varZ, covXZ) = EstimateFuselageSpatialMoments(
            fuselage,
            xMin,
            xMax,
            volResult.CenterOfGravityXMm,
            slices);

        var cgMm = new Point3D(
            fuselage.Origin.X + volResult.CenterOfGravityXMm,
            fuselage.Origin.Y + cgLocalY,
            fuselage.Origin.Z + cgLocalZ);

        var isMirrored = fuselage.Symmetry && Math.Abs(fuselage.Origin.Y) > 1e-6;
        var elements = new List<MassElement>(isMirrored ? 2 : 1);
        if (massGrams > MassEpsilon)
        {
            var localIxx = massGrams * (varY + varZ);
            var localIyy = massGrams * (varX + varZ);
            var localIzz = massGrams * (varX + varY);
            var localIxz = massGrams * covXZ;
            elements.Add(new MassElement(
                MassGrams: massGrams,
                CgMm: cgMm,
                LocalIxxMm2G: localIxx,
                LocalIyyMm2G: localIyy,
                LocalIzzMm2G: localIzz,
                LocalIxzMm2G: localIxz));
            if (isMirrored)
            {
                elements.Add(new MassElement(
                    MassGrams: massGrams,
                    CgMm: new Point3D(cgMm.X, -cgMm.Y, cgMm.Z),
                    LocalIxxMm2G: localIxx,
                    LocalIyyMm2G: localIyy,
                    LocalIzzMm2G: localIzz,
                    LocalIxzMm2G: localIxz));
            }
        }

        var row = new WeightBreakdownRow(
            Name: fuselage.Name,
            Category: FuselageFoamCategory,
            VolumeCm3: isMirrored ? volumeCm3 * 2.0 : volumeCm3,
            UnitMassGrams: massGrams,
            Quantity: isMirrored ? 2 : 1,
            SubtotalGrams: isMirrored ? massGrams * 2.0 : massGrams,
            MinSubtotalGrams: isMirrored ? massGrams * 2.0 : massGrams,
            MaxSubtotalGrams: isMirrored ? massGrams * 2.0 : massGrams,
            CenterOfGravityMm: isMirrored ? new Point3D(cgMm.X, 0.0, cgMm.Z) : cgMm,
            IsEstimatedRange: false);

        return (row, elements);
    }

    private static (double CgY, double CgZ, double VarX, double VarY, double VarZ, double CovXZ) EstimateFuselageSpatialMoments(
        FuselagePart fuselage,
        double xMin,
        double xMax,
        double cgXMm,
        int slices)
    {
        var samples = Math.Clamp(slices, 16, 32);
        const int contourResolution = 32;
        var length = xMax - xMin;
        if (length <= 0.0)
        {
            return (0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
        }

        var sliceDx = length / samples;
        var sumArea = 0.0;
        var sumY = 0.0;
        var sumZ = 0.0;
        var sumDx = 0.0;
        var sumX2 = 0.0;
        var sumY2 = 0.0;
        var sumZ2 = 0.0;
        var sumXZ = 0.0;

        for (var i = 0; i < samples; i++)
        {
            var x = xMin + (i + 0.5) * sliceDx;
            var section = HollowSectionEngine.EvaluateAtX(fuselage, x, contourResolution);
            if (section.OuterContour.Count < 3 || section.NetAreaMm2 <= 1e-9)
            {
                continue;
            }

            var outer = ComputeRawPolygonMoments(section.OuterContour);
            var netArea = outer.Area;
            var netMy = outer.Mx;
            var netMz = outer.My;
            var netIy2 = outer.Ix2;
            var netIz2 = outer.Iy2;

            if (section.IsHollow)
            {
                if (section.InnerContour is { Count: >= 3 })
                {
                    var inner = ComputeRawPolygonMoments(section.InnerContour);
                    netArea -= inner.Area;
                    netMy -= inner.Mx;
                    netMz -= inner.My;
                    netIy2 -= inner.Ix2;
                    netIz2 -= inner.Iy2;
                }

                if (section.AdditionalInnerContours is not null)
                {
                    foreach (var extraContour in section.AdditionalInnerContours)
                    {
                        if (extraContour is { Count: >= 3 })
                        {
                            var extra = ComputeRawPolygonMoments(extraContour);
                            netArea -= extra.Area;
                            netMy -= extra.Mx;
                            netMz -= extra.My;
                            netIy2 -= extra.Ix2;
                            netIz2 -= extra.Iy2;
                        }
                    }
                }
            }

            if (netArea <= 1e-9)
            {
                continue;
            }

            var dx = x - cgXMm;
            sumArea += netArea;
            sumY += netMy;
            sumZ += netMz;
            sumDx += netArea * dx;
            sumX2 += netArea * (dx * dx + sliceDx * sliceDx / 12.0);
            sumY2 += Math.Max(0.0, netIy2);
            sumZ2 += Math.Max(0.0, netIz2);
            sumXZ += dx * netMz;
        }

        if (sumArea <= 1e-9)
        {
            return (0.0, 0.0, length * length / 12.0, 0.0, 0.0, 0.0);
        }

        var cgY = sumY / sumArea;
        var cgZ = sumZ / sumArea;
        var meanDx = sumDx / sumArea;
        var varX = Math.Max(0.0, sumX2 / sumArea);
        var varY = Math.Max(0.0, sumY2 / sumArea - cgY * cgY);
        var varZ = Math.Max(0.0, sumZ2 / sumArea - cgZ * cgZ);
        var covXZ = sumXZ / sumArea - meanDx * cgZ;

        return (cgY, cgZ, varX, varY, varZ, covXZ);
    }

    private static AirfoilProps ResolveAirfoilProps(
        Guid? airfoilId,
        IReadOnlyDictionary<Guid, AirfoilData> airfoilsById,
        string wingName,
        ref bool warnedFallback,
        HashSet<Guid> missingAirfoilIdsWarned,
        List<string> warnings)
    {
        if (airfoilId is null)
        {
            if (!warnedFallback)
            {
                warnedFallback = true;
                warnings.Add(
                    $"翼パーツ '{wingName}' に翼型が設定されていない区間があるため、NACA 0008 相当の無次元断面積 ({DefaultFallbackUnitAirfoilArea:F4}) で概算しました。");
            }

            return FallbackAirfoilProps;
        }

        if (!airfoilsById.TryGetValue(airfoilId.Value, out var airfoil) || airfoil.Points is null || airfoil.Points.Count < 3)
        {
            if (missingAirfoilIdsWarned.Add(airfoilId.Value))
            {
                warnings.Add(
                    $"翼パーツ '{wingName}' が参照する翼型 ID '{airfoilId.Value}' が見つからないため、NACA 0008 相当の無次元断面積 ({DefaultFallbackUnitAirfoilArea:F4}) で概算しました。");
            }

            return FallbackAirfoilProps;
        }

        var moments = ComputePolygonMoments(airfoil.Points);
        var area = Math.Abs(moments.Area);
        if (area <= 1e-12)
        {
            if (!warnedFallback)
            {
                warnedFallback = true;
                warnings.Add(
                    $"翼型 '{airfoil.Name}' の面積がほぼ 0 のため、NACA 0008 相当の無次元断面積 ({DefaultFallbackUnitAirfoilArea:F4}) で概算しました。");
            }

            return FallbackAirfoilProps;
        }

        return new AirfoilProps(
            UnitArea: area,
            CentroidX: moments.CentroidX,
            CentroidZ: moments.CentroidY,
            VarX: moments.VarX,
            VarZ: moments.VarY,
            CovXZ: moments.CovXY);
    }

    private static AirfoilProps FallbackAirfoilProps => new(
        UnitArea: DefaultFallbackUnitAirfoilArea,
        CentroidX: DefaultFallbackCentroidX,
        CentroidZ: 0.0,
        VarX: DefaultFallbackVarX,
        VarZ: DefaultFallbackVarZ,
        CovXZ: 0.0);

    private static AirfoilProps LerpAirfoilProps(AirfoilProps a, AirfoilProps b, double t) => new(
        UnitArea: a.UnitArea + (b.UnitArea - a.UnitArea) * t,
        CentroidX: a.CentroidX + (b.CentroidX - a.CentroidX) * t,
        CentroidZ: a.CentroidZ + (b.CentroidZ - a.CentroidZ) * t,
        VarX: a.VarX + (b.VarX - a.VarX) * t,
        VarZ: a.VarZ + (b.VarZ - a.VarZ) * t,
        CovXZ: a.CovXZ + (b.CovXZ - a.CovXZ) * t);

    private static RawPolygonMoments ComputeRawPolygonMoments(IReadOnlyList<Point2D> points)
    {
        var n = points.Count;
        if (n < 3)
        {
            return new RawPolygonMoments(0.0, 0.0, 0.0, 0.0, 0.0);
        }

        var sumCross = 0.0;
        var sumCx = 0.0;
        var sumCy = 0.0;
        var sumIx2 = 0.0;
        var sumIy2 = 0.0;

        for (var i = 0; i < n; i++)
        {
            var p0 = points[i];
            var p1 = points[(i + 1) % n];
            var cross = p0.X * p1.Y - p1.X * p0.Y;

            sumCross += cross;
            sumCx += (p0.X + p1.X) * cross;
            sumCy += (p0.Y + p1.Y) * cross;
            sumIx2 += (p0.X * p0.X + p0.X * p1.X + p1.X * p1.X) * cross;
            sumIy2 += (p0.Y * p0.Y + p0.Y * p1.Y + p1.Y * p1.Y) * cross;
        }

        var signedArea = 0.5 * sumCross;
        if (Math.Abs(signedArea) <= 1e-14)
        {
            return new RawPolygonMoments(0.0, 0.0, 0.0, 0.0, 0.0);
        }

        var sign = signedArea >= 0.0 ? 1.0 : -1.0;
        return new RawPolygonMoments(
            Area: signedArea * sign,
            Mx: (sumCx / 6.0) * sign,
            My: (sumCy / 6.0) * sign,
            Ix2: Math.Max(0.0, (sumIx2 / 12.0) * sign),
            Iy2: Math.Max(0.0, (sumIy2 / 12.0) * sign));
    }

    private static PolygonMoments ComputePolygonMoments(IReadOnlyList<Point2D> points)
    {
        var n = points.Count;
        if (n < 3)
        {
            return new PolygonMoments(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
        }

        var sumCross = 0.0;
        var sumCx = 0.0;
        var sumCy = 0.0;
        var sumIx2 = 0.0;
        var sumIy2 = 0.0;
        var sumIxy = 0.0;

        for (var i = 0; i < n; i++)
        {
            var p0 = points[i];
            var p1 = points[(i + 1) % n];
            var cross = p0.X * p1.Y - p1.X * p0.Y;

            sumCross += cross;
            sumCx += (p0.X + p1.X) * cross;
            sumCy += (p0.Y + p1.Y) * cross;
            sumIx2 += (p0.X * p0.X + p0.X * p1.X + p1.X * p1.X) * cross;
            sumIy2 += (p0.Y * p0.Y + p0.Y * p1.Y + p1.Y * p1.Y) * cross;
            sumIxy += (p0.X * p1.Y + 2.0 * p0.X * p0.Y + 2.0 * p1.X * p1.Y + p1.X * p0.Y) * cross;
        }

        var area = 0.5 * sumCross;
        if (Math.Abs(area) <= 1e-14)
        {
            return new PolygonMoments(0.0, 0.0, 0.0, 0.0, 0.0, 0.0);
        }

        var inv6A = 1.0 / (6.0 * area);
        var inv12A = 1.0 / (12.0 * area);
        var inv24A = 1.0 / (24.0 * area);

        var cx = sumCx * inv6A;
        var cy = sumCy * inv6A;
        var varX = Math.Max(0.0, sumIx2 * inv12A - cx * cx);
        var varY = Math.Max(0.0, sumIy2 * inv12A - cy * cy);
        var covXY = sumIxy * inv24A - cx * cy;

        return new PolygonMoments(area, cx, cy, varX, varY, covXY);
    }

    private static Point3D ComputeCenterOfGravity(IReadOnlyList<MassElement> elements, double totalMassGrams)
    {
        var mx = 0.0;
        var my = 0.0;
        var mz = 0.0;

        foreach (var e in elements)
        {
            mx += e.MassGrams * e.CgMm.X;
            my += e.MassGrams * e.CgMm.Y;
            mz += e.MassGrams * e.CgMm.Z;
        }

        return new Point3D(mx / totalMassGrams, my / totalMassGrams, mz / totalMassGrams);
    }

    private static InertiaTensorMm2G ComputeInertiaTensor(IReadOnlyList<MassElement> elements, Point3D cgMm)
    {
        var ixx = 0.0;
        var iyy = 0.0;
        var izz = 0.0;
        var ixz = 0.0;

        foreach (var e in elements)
        {
            var dx = e.CgMm.X - cgMm.X;
            var dy = e.CgMm.Y - cgMm.Y;
            var dz = e.CgMm.Z - cgMm.Z;

            ixx += e.LocalIxxMm2G + e.MassGrams * (dy * dy + dz * dz);
            iyy += e.LocalIyyMm2G + e.MassGrams * (dx * dx + dz * dz);
            izz += e.LocalIzzMm2G + e.MassGrams * (dx * dx + dy * dy);
            // flow5 v7.13+ / flow5ctl 規約: +sum(m * dx * dz)
            ixz += e.LocalIxzMm2G + e.MassGrams * dx * dz;
        }

        return new InertiaTensorMm2G(ixx, iyy, izz, ixz);
    }

    /// <summary>
    /// 重量内訳のカテゴリが電装品（Electronics / メカ類 / メカ）かどうかを判定する。
    /// </summary>
    public static bool IsElectronicsCategory(string? category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            return false;
        }

        var trimmed = category.Trim();
        return string.Equals(trimmed, ElectronicsCategory, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "メカ類", StringComparison.Ordinal)
            || string.Equals(trimmed, "メカ", StringComparison.Ordinal);
    }

    private static void ValidateWingDihedral(double dihedralDeg, string wingName, int sectionIndex)
    {
        NumericGuards.EnsureFinite(dihedralDeg, nameof(dihedralDeg));
        if (Math.Abs(dihedralDeg) >= MaxWingDihedralDeg)
        {
            throw new ArgumentOutOfRangeException(
                nameof(dihedralDeg),
                dihedralDeg,
                $"Wing '{wingName}' section {sectionIndex} dihedral ({dihedralDeg} deg) must be within (-89.5, 89.5) deg. Use PartKind.VTail for vertical tails.");
        }
    }

    public static IReadOnlyList<WeightItem> CreateSingleEngineElectronicsTemplate(
        Point3D motorCgMm,
        Point3D? fuselageCgMm = null)
    {
        NumericGuards.EnsureFinite(motorCgMm, nameof(motorCgMm));
        var commonCg = fuselageCgMm ?? Point3D.Zero;
        NumericGuards.EnsureFinite(commonCg, nameof(fuselageCgMm));

        var propCg = new Point3D(motorCgMm.X - 15.0, motorCgMm.Y, motorCgMm.Z);
        return
        [
            new(Guid.NewGuid(), "Motor", ElectronicsCategory, 19.0, 1, motorCgMm, 18.0, 20.0),
            new(Guid.NewGuid(), "ESC", ElectronicsCategory, 18.0, 1, commonCg, 16.0, 20.0),
            new(Guid.NewGuid(), "2S LiPo Battery", ElectronicsCategory, 30.0, 1, commonCg, 20.0, 40.0),
            new(Guid.NewGuid(), "Micro Servo (Light)", ElectronicsCategory, 2.2, 2, commonCg, 2.2, 2.2),
            new(Guid.NewGuid(), "Micro Servo (Strong)", ElectronicsCategory, 3.85, 1, commonCg, 3.7, 4.0),
            new(Guid.NewGuid(), "Propeller", ElectronicsCategory, 3.0, 1, propCg, 3.0, 3.0),
            new(Guid.NewGuid(), "Receiver", ElectronicsCategory, 6.0, 1, commonCg, 6.0, 6.0),
            new(Guid.NewGuid(), "Wiring Harness", ElectronicsCategory, 12.5, 1, commonCg, 10.0, 15.0)
        ];
    }

    public static IReadOnlyList<WeightItem> CreateTwinEngineElectronicsTemplate(
        PropulsionLayout layout,
        Point3D primaryMotorCgMm,
        Point3D? secondaryMotorCgMm = null,
        double coaxialOffsetXMm = 25.0,
        Point3D? commonCgMm = null)
    {
        if (!Enum.IsDefined(layout))
        {
            throw new ArgumentOutOfRangeException(nameof(layout), layout, "Invalid PropulsionLayout value.");
        }

        NumericGuards.EnsureFinite(primaryMotorCgMm, nameof(primaryMotorCgMm));
        var commonCg = commonCgMm ?? Point3D.Zero;
        NumericGuards.EnsureFinite(commonCg, nameof(commonCgMm));

        if (layout == PropulsionLayout.Single)
        {
            return CreateSingleEngineElectronicsTemplate(primaryMotorCgMm, commonCg);
        }

        var items = new List<WeightItem>();

        switch (layout)
        {
            case PropulsionLayout.TwinWingMounted:
            {
                var absY = Math.Abs(primaryMotorCgMm.Y);
                var leftMotor = new Point3D(primaryMotorCgMm.X, -absY, primaryMotorCgMm.Z);
                var rightMotor = new Point3D(primaryMotorCgMm.X, absY, primaryMotorCgMm.Z);
                items.Add(new(Guid.NewGuid(), "Motor (L)", ElectronicsCategory, 19.0, 1, leftMotor, 18.0, 20.0));
                items.Add(new(Guid.NewGuid(), "Motor (R)", ElectronicsCategory, 19.0, 1, rightMotor, 18.0, 20.0));
                items.Add(new(Guid.NewGuid(), "ESC (L)", ElectronicsCategory, 18.0, 1, new Point3D(leftMotor.X + 20.0, -absY, leftMotor.Z), 16.0, 20.0));
                items.Add(new(Guid.NewGuid(), "ESC (R)", ElectronicsCategory, 18.0, 1, new Point3D(rightMotor.X + 20.0, absY, rightMotor.Z), 16.0, 20.0));
                items.Add(new(Guid.NewGuid(), "Propeller (L)", ElectronicsCategory, 3.0, 1, new Point3D(leftMotor.X - 15.0, -absY, leftMotor.Z), 3.0, 3.0));
                items.Add(new(Guid.NewGuid(), "Propeller (R)", ElectronicsCategory, 3.0, 1, new Point3D(rightMotor.X - 15.0, absY, rightMotor.Z), 3.0, 3.0));
                break;
            }
            case PropulsionLayout.TwinPushPull:
            {
                var frontMotor = new Point3D(primaryMotorCgMm.X, 0.0, primaryMotorCgMm.Z);
                var rearBase = secondaryMotorCgMm ?? new Point3D(primaryMotorCgMm.X + 400.0, 0.0, primaryMotorCgMm.Z);
                NumericGuards.EnsureFinite(rearBase, nameof(secondaryMotorCgMm));
                var rearMotor = new Point3D(rearBase.X, 0.0, rearBase.Z);
                items.Add(new(Guid.NewGuid(), "Motor (Front)", ElectronicsCategory, 19.0, 1, frontMotor, 18.0, 20.0));
                items.Add(new(Guid.NewGuid(), "Motor (Rear)", ElectronicsCategory, 19.0, 1, rearMotor, 18.0, 20.0));
                items.Add(new(Guid.NewGuid(), "ESC (Front)", ElectronicsCategory, 18.0, 1, new Point3D(frontMotor.X + 25.0, 0.0, frontMotor.Z), 16.0, 20.0));
                items.Add(new(Guid.NewGuid(), "ESC (Rear)", ElectronicsCategory, 18.0, 1, new Point3D(rearMotor.X - 25.0, 0.0, rearMotor.Z), 16.0, 20.0));
                items.Add(new(Guid.NewGuid(), "Propeller (Front)", ElectronicsCategory, 3.0, 1, new Point3D(frontMotor.X - 15.0, 0.0, frontMotor.Z), 3.0, 3.0));
                items.Add(new(Guid.NewGuid(), "Propeller (Rear)", ElectronicsCategory, 3.0, 1, new Point3D(rearMotor.X + 15.0, 0.0, rearMotor.Z), 3.0, 3.0));
                break;
            }
            case PropulsionLayout.TwinCoaxial:
            {
                NumericGuards.EnsureFinite(coaxialOffsetXMm, nameof(coaxialOffsetXMm));
                var frontMotor = new Point3D(primaryMotorCgMm.X, 0.0, primaryMotorCgMm.Z);
                var rearMotor = new Point3D(primaryMotorCgMm.X + coaxialOffsetXMm, 0.0, primaryMotorCgMm.Z);
                var escCg = new Point3D(primaryMotorCgMm.X + coaxialOffsetXMm + 25.0, 0.0, primaryMotorCgMm.Z);
                items.Add(new(Guid.NewGuid(), "Motor (Front)", ElectronicsCategory, 19.0, 1, frontMotor, 18.0, 20.0));
                items.Add(new(Guid.NewGuid(), "Motor (Rear)", ElectronicsCategory, 19.0, 1, rearMotor, 18.0, 20.0));
                items.Add(new(Guid.NewGuid(), "ESC (1)", ElectronicsCategory, 18.0, 1, escCg, 16.0, 20.0));
                items.Add(new(Guid.NewGuid(), "ESC (2)", ElectronicsCategory, 18.0, 1, escCg, 16.0, 20.0));
                items.Add(new(Guid.NewGuid(), "Propeller (Front)", ElectronicsCategory, 3.0, 1, new Point3D(primaryMotorCgMm.X - 15.0, 0.0, primaryMotorCgMm.Z), 3.0, 3.0));
                items.Add(new(Guid.NewGuid(), "Propeller (Rear)", ElectronicsCategory, 3.0, 1, new Point3D(primaryMotorCgMm.X - 15.0 + coaxialOffsetXMm, 0.0, primaryMotorCgMm.Z), 3.0, 3.0));
                break;
            }
        }

        items.Add(new(Guid.NewGuid(), "2S LiPo Battery", ElectronicsCategory, 30.0, 1, commonCg, 20.0, 40.0));
        items.Add(new(Guid.NewGuid(), "Micro Servo (Light)", ElectronicsCategory, 2.2, 2, commonCg, 2.2, 2.2));
        items.Add(new(Guid.NewGuid(), "Micro Servo (Strong)", ElectronicsCategory, 3.85, 1, commonCg, 3.7, 4.0));
        items.Add(new(Guid.NewGuid(), "Receiver", ElectronicsCategory, 6.0, 1, commonCg, 6.0, 6.0));
        items.Add(new(Guid.NewGuid(), "Wiring Harness (Twin)", ElectronicsCategory, 18.0, 1, commonCg, 15.0, 22.0));

        return items;
    }

    private readonly record struct MassElement(
        double MassGrams,
        Point3D CgMm,
        double LocalIxxMm2G,
        double LocalIyyMm2G,
        double LocalIzzMm2G,
        double LocalIxzMm2G);

    private readonly record struct AirfoilProps(
        double UnitArea,
        double CentroidX,
        double CentroidZ,
        double VarX,
        double VarZ,
        double CovXZ);

    private readonly record struct PolygonMoments(
        double Area,
        double CentroidX,
        double CentroidY,
        double VarX,
        double VarY,
        double CovXY);

    private readonly record struct RawPolygonMoments(
        double Area,
        double Mx,
        double My,
        double Ix2,
        double Iy2);
}
