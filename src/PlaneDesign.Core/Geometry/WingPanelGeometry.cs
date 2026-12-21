using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Geometry;

/// <summary>
/// 翼パーツの隣接 2 断面間にある 1 枚の翼パネルの 3D 頂点情報。
/// 前縁・後縁の座標と翼弦長、左右対称ミラー対象かどうかを保持する。
/// </summary>
public sealed record WingPanel3D(
    Point3D RootLe,
    Point3D RootTe,
    Point3D TipLe,
    Point3D TipTe,
    double RootChordMm,
    double TipChordMm,
    bool IsMirrored,
    bool IsVTail)
{
    public double RootChord => RootChordMm;
    public double TipChord => TipChordMm;
}

/// <summary>
/// 翼パーツの 3D パネル形状を算出する純粋関数群。
/// </summary>
public static class WingPanelGeometry
{
    /// <summary>
    /// 翼パーツの断面列から 3D 翼パネル列を列挙する。
    /// 通常翼・水平尾翼では上反角と取付角・ねじり下げ (実効角) を反映し、
    /// 垂直尾翼 (VTail) ではスパン方向を Z 軸として高さ方向の位置を算出する。
    /// </summary>
    public static IEnumerable<WingPanel3D> EnumeratePanels(WingPart wing)
    {
        ArgumentNullException.ThrowIfNull(wing);
        if (wing.Sections.Count < 2)
        {
            return [];
        }

        return EnumeratePanelsCore(wing);
    }

    /// <summary>
    /// 翼パーツが左右対称ミラーパネルを併せて描画すべきかを判定する。
    /// </summary>
    public static bool ShouldMirrorWing(WingPart wing)
    {
        ArgumentNullException.ThrowIfNull(wing);
        return wing.Symmetry && (wing.Kind != PartKind.VTail || Math.Abs(wing.Origin.Y) > 1e-6);
    }

    /// <summary>
    /// 指定パネルを Y 軸 (左右方向) に関してミラー反転したパネルを返す。
    /// </summary>
    public static WingPanel3D MirrorAcrossY(WingPanel3D panel) =>
        panel with
        {
            RootLe = panel.RootLe with { Y = -panel.RootLe.Y },
            RootTe = panel.RootTe with { Y = -panel.RootTe.Y },
            TipLe = panel.TipLe with { Y = -panel.TipLe.Y },
            TipTe = panel.TipTe with { Y = -panel.TipTe.Y },
            IsMirrored = false
        };

    private static IEnumerable<WingPanel3D> EnumeratePanelsCore(WingPart wing)
    {
        var origin = wing.Origin;
        var isVTail = wing.Kind == PartKind.VTail;
        var isMirrored = ShouldMirrorWing(wing);
        var curZ = isVTail ? origin.Z + wing.Sections[0].SpanPositionMm : origin.Z;

        for (var i = 0; i < wing.Sections.Count - 1; i++)
        {
            var root = wing.Sections[i];
            var tip = wing.Sections[i + 1];
            var dSpan = tip.SpanPositionMm - root.SpanPositionMm;
            var nextZ = isVTail
                ? origin.Z + tip.SpanPositionMm
                : curZ + dSpan * Math.Tan(Math.Clamp(root.DihedralDeg, -85.0, 85.0) * Math.PI / 180.0);

            var a0 = root.EffectiveAngleDeg * Math.PI / 180.0;
            var a1 = tip.EffectiveAngleDeg * Math.PI / 180.0;

            var rootLe = isVTail
                ? new Point3D(origin.X + root.XOffsetMm, origin.Y, curZ)
                : new Point3D(origin.X + root.XOffsetMm, origin.Y + root.SpanPositionMm, curZ);
            var rootTe = isVTail
                ? new Point3D(rootLe.X + root.ChordMm, rootLe.Y, rootLe.Z)
                : new Point3D(rootLe.X + root.ChordMm * Math.Cos(a0), rootLe.Y, rootLe.Z - root.ChordMm * Math.Sin(a0));

            var tipLe = isVTail
                ? new Point3D(origin.X + tip.XOffsetMm, origin.Y, nextZ)
                : new Point3D(origin.X + tip.XOffsetMm, origin.Y + tip.SpanPositionMm, nextZ);
            var tipTe = isVTail
                ? new Point3D(tipLe.X + tip.ChordMm, tipLe.Y, tipLe.Z)
                : new Point3D(tipLe.X + tip.ChordMm * Math.Cos(a1), tipLe.Y, tipLe.Z - tip.ChordMm * Math.Sin(a1));

            yield return new WingPanel3D(
                RootLe: rootLe,
                RootTe: rootTe,
                TipLe: tipLe,
                TipTe: tipTe,
                RootChordMm: root.ChordMm,
                TipChordMm: tip.ChordMm,
                IsMirrored: isMirrored,
                IsVTail: isVTail);

            curZ = nextZ;
        }
    }
}
