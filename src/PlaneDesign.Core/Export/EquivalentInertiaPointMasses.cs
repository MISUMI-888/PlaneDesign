using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Export;

/// <summary>
/// 等価慣性テンソルを再現する単一質点。座標は機体座標系 (m)。
/// </summary>
public sealed record EquivalentPointMass(
    string Tag,
    double MassKg,
    double Xm,
    double Ym,
    double Zm);

/// <summary>
/// 全備質量・CG・慣性テンソル (Ixx, Iyy, Izz, Ixz = +Σm·dx·dz) を厳密再現する
/// 等価 6 質点 (各 M/6) を生成する純粋関数群。
/// </summary>
public static class EquivalentInertiaPointMasses
{
    private const double InertiaZeroEpsilon = 1e-12;

    /// <summary>
    /// 指定された質量・重心・慣性成分から等価 6 質点を返す。
    /// 対角成分がすべてほぼ 0 の場合は重心上の単一質点 (TotalMass) へフォールバックする。
    /// </summary>
    /// <param name="ixzSumDxDzKgM2">
    /// WeightAndInertiaCalculator / flow5 規約の +Σ(m_i * dx_i * dz_i)。
    /// XFLR5 の CoG_Ixz とは符号が逆になる点に注意する。
    /// </param>
    public static IReadOnlyList<EquivalentPointMass> Build(
        double totalMassKg,
        double[] cogM,
        double ixxKgM2,
        double iyyKgM2,
        double izzKgM2,
        double ixzSumDxDzKgM2)
    {
        NumericGuards.EnsurePositive(totalMassKg, nameof(totalMassKg));
        ArgumentNullException.ThrowIfNull(cogM);
        if (cogM.Length != 3)
        {
            throw new ArgumentException("cogM must have exactly 3 elements [x, y, z].", nameof(cogM));
        }
        for (var i = 0; i < 3; i++)
        {
            NumericGuards.EnsureFinite(cogM[i], nameof(cogM));
        }

        NumericGuards.EnsureNonNegative(ixxKgM2, nameof(ixxKgM2));
        NumericGuards.EnsureNonNegative(iyyKgM2, nameof(iyyKgM2));
        NumericGuards.EnsureNonNegative(izzKgM2, nameof(izzKgM2));
        NumericGuards.EnsureFinite(ixzSumDxDzKgM2, nameof(ixzSumDxDzKgM2));

        var cx = cogM[0];
        var cy = cogM[1];
        var cz = cogM[2];

        if (ixxKgM2 <= InertiaZeroEpsilon && iyyKgM2 <= InertiaZeroEpsilon && izzKgM2 <= InertiaZeroEpsilon)
        {
            return [new EquivalentPointMass("TotalMass", totalMassKg, cx, cy, cz)];
        }

        // Second-moment sums around CG: Sxx = Σm*dx², Syy = Σm*dy², Szz = Σm*dz², Sxz = Σm*dx*dz
        var sxx = 0.5 * (iyyKgM2 + izzKgM2 - ixxKgM2);
        var syy = 0.5 * (ixxKgM2 + izzKgM2 - iyyKgM2);
        var szz = 0.5 * (ixxKgM2 + iyyKgM2 - izzKgM2);
        var sxz = ixzSumDxDzKgM2;

        // Diagonalize 2x2 symmetric matrix [[sxx, sxz], [sxz, szz]]
        var avg = 0.5 * (sxx + szz);
        var diff = 0.5 * (sxx - szz);
        var rad = Math.Sqrt(diff * diff + sxz * sxz);

        var lam1 = Math.Max(0.0, avg + rad);
        var lam2 = Math.Max(0.0, avg - rad);
        var lamY = Math.Max(0.0, syy);

        var theta = 0.5 * Math.Atan2(2.0 * sxz, sxx - szz);
        var cosT = Math.Cos(theta);
        var sinT = Math.Sin(theta);

        var m = totalMassKg / 6.0;
        var a = Math.Sqrt(3.0 * lam1 / totalMassKg);
        var b = Math.Sqrt(3.0 * lam2 / totalMassKg);
        var c = Math.Sqrt(3.0 * lamY / totalMassKg);

        var e1x = cosT;
        var e1z = sinT;
        var e2x = -sinT;
        var e2z = cosT;

        return
        [
            new EquivalentPointMass("Inertia_XZ1_P", m, CleanZero(cx + a * e1x), CleanZero(cy), CleanZero(cz + a * e1z)),
            new EquivalentPointMass("Inertia_XZ1_N", m, CleanZero(cx - a * e1x), CleanZero(cy), CleanZero(cz - a * e1z)),
            new EquivalentPointMass("Inertia_XZ2_P", m, CleanZero(cx + b * e2x), CleanZero(cy), CleanZero(cz + b * e2z)),
            new EquivalentPointMass("Inertia_XZ2_N", m, CleanZero(cx - b * e2x), CleanZero(cy), CleanZero(cz - b * e2z)),
            new EquivalentPointMass("Inertia_Y_P", m, CleanZero(cx), CleanZero(cy + c), CleanZero(cz)),
            new EquivalentPointMass("Inertia_Y_N", m, CleanZero(cx), CleanZero(cy - c), CleanZero(cz))
        ];
    }

    private static double CleanZero(double value) => Math.Abs(value) < InertiaZeroEpsilon ? 0.0 : value;

    public static bool HasNonZeroDiagonalInertia(double[]? inertiaKgM2) =>
        inertiaKgM2 is { Length: >= 3 }
        && (inertiaKgM2[0] > InertiaZeroEpsilon
            || inertiaKgM2[1] > InertiaZeroEpsilon
            || inertiaKgM2[2] > InertiaZeroEpsilon);
}
