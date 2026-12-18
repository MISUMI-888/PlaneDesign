using System.Globalization;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Geometry;

/// <summary>
/// CAD 作図時の数値指定（直線長さ・円弧半径）に関する純粋な幾何計算ヘルパー。
/// </summary>
public static class DrawingGeometryHelper
{
    private const double MinLengthMm = 1e-6;
    private const double MaxRadiusMm = 1e7;

    /// <summary>
    /// 始点から目標点方向へ指定長さ (mm) だけ進んだ終点を算出する。
    /// </summary>
    public static bool TryComputeEndpointAtLength(
        Point2D start,
        Point2D directionTarget,
        double lengthMm,
        bool constrainOrtho,
        out Point2D endPoint,
        out string? errorMessage)
    {
        endPoint = start;
        errorMessage = null;

        if (!double.IsFinite(start.X) || !double.IsFinite(start.Y) ||
            !double.IsFinite(directionTarget.X) || !double.IsFinite(directionTarget.Y))
        {
            errorMessage = "座標が不正です";
            return false;
        }

        if (!double.IsFinite(lengthMm) || lengthMm <= MinLengthMm)
        {
            errorMessage = "長さは 0 より大きい数値を入力してください";
            return false;
        }

        var dx = directionTarget.X - start.X;
        var dy = directionTarget.Y - start.Y;

        if (constrainOrtho)
        {
            if (Math.Abs(dx) >= Math.Abs(dy))
            {
                dy = 0.0;
            }
            else
            {
                dx = 0.0;
            }
        }

        var dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist <= 1e-9)
        {
            errorMessage = "方向を決めるため始点からカーソルを少し動かしてください";
            return false;
        }

        endPoint = new Point2D(
            start.X + (dx / dist) * lengthMm,
            start.Y + (dy / dist) * lengthMm);
        return true;
    }

    /// <summary>
    /// 始点・終点・膨らみ側の参照点・半径 (mm) から劣弧（半円以下）の円弧セグメントを算出する。
    /// </summary>
    public static bool TryCreateArcFromEndpointsAndRadius(
        Point2D start,
        Point2D end,
        Point2D sideReference,
        double radiusMm,
        out ArcSegment2D? arc,
        out string? errorMessage)
    {
        arc = null;
        errorMessage = null;

        if (!double.IsFinite(start.X) || !double.IsFinite(start.Y) ||
            !double.IsFinite(end.X) || !double.IsFinite(end.Y) ||
            !double.IsFinite(sideReference.X) || !double.IsFinite(sideReference.Y))
        {
            errorMessage = "座標が不正です";
            return false;
        }

        if (!double.IsFinite(radiusMm) || radiusMm <= MinLengthMm || radiusMm > MaxRadiusMm)
        {
            errorMessage = "半径は 0 より大きい有効な数値を入力してください";
            return false;
        }

        var chordDx = end.X - start.X;
        var chordDy = end.Y - start.Y;
        var chordLength = Math.Sqrt(chordDx * chordDx + chordDy * chordDy);
        if (chordLength <= MinLengthMm)
        {
            errorMessage = "始点と終点が近すぎます";
            return false;
        }

        var halfChord = chordLength * 0.5;
        if (radiusMm < halfChord - 1e-6)
        {
            errorMessage = string.Create(
                CultureInfo.InvariantCulture,
                $"半径は始点〜終点距離の半分 ({halfChord:F2} mm) 以上を指定してください");
            return false;
        }

        var effectiveRadius = Math.Max(radiusMm, halfChord);
        var centerOffset = Math.Sqrt(Math.Max(0.0, effectiveRadius * effectiveRadius - halfChord * halfChord));

        var tx = chordDx / chordLength;
        var ty = chordDy / chordLength;
        var nx = -ty;
        var ny = tx;

        var cross = chordDx * (sideReference.Y - start.Y) - chordDy * (sideReference.X - start.X);
        var bulgeSign = cross < -1e-9 ? -1.0 : 1.0;

        var midX = (start.X + end.X) * 0.5;
        var midY = (start.Y + end.Y) * 0.5;
        var center = new Point2D(
            midX - bulgeSign * centerOffset * nx,
            midY - bulgeSign * centerOffset * ny);

        var startAngle = Math.Atan2(start.Y - center.Y, start.X - center.X);
        var halfAngle = Math.Asin(Math.Clamp(halfChord / effectiveRadius, 0.0, 1.0));
        var sweepAngle = -bulgeSign * 2.0 * halfAngle;

        if (Math.Abs(sweepAngle) <= 1e-9)
        {
            errorMessage = "有効な円弧を生成できませんでした";
            return false;
        }

        var candidate = new ArcSegment2D(center, effectiveRadius, startAngle, sweepAngle);
        candidate.Validate();
        arc = candidate;
        return true;
    }
}
