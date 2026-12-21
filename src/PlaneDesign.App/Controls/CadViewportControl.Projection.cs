using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using SkiaSharp;

namespace PlaneDesign.App.Controls;

public partial class CadViewportControl
{
    private ViewPlane? TryGetViewPlane() => Mode switch
    {
        CadViewportMode.TopXY => ViewPlane.TopXY,
        CadViewportMode.SideXZ => ViewPlane.SideXZ,
        CadViewportMode.FrontYZ => ViewPlane.FrontYZ,
        CadViewportMode.Section => null,
        _ => null
    };

    private (double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ) ComputeModelBounds3D()
    {
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;
        var hasAny = false;

        void Expand3D(double x, double y, double z)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
            {
                return;
            }

            hasAny = true;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }

        void ExpandX(double x)
        {
            if (!double.IsFinite(x)) return;
            hasAny = true;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
        }

        void ExpandY(double y)
        {
            if (!double.IsFinite(y)) return;
            hasAny = true;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        void ExpandZ(double z)
        {
            if (!double.IsFinite(z)) return;
            hasAny = true;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }

        if (ViewModel is { } vm)
        {
            var primaryFuselage = vm.GetPrimaryFuselage();
            if (primaryFuselage is not null)
            {
                var origin = primaryFuselage.Origin;
                var isPrimaryMirrored = primaryFuselage.Symmetry && Math.Abs(origin.Y) > 1e-6;
                foreach (var sample in vm.FuselageCache.LongitudinalSamples)
                {
                    Expand3D(origin.X + sample.XMm, origin.Y + sample.MinYMm, origin.Z + sample.MinZMm);
                    Expand3D(origin.X + sample.XMm, origin.Y + sample.MaxYMm, origin.Z + sample.MaxZMm);
                    if (isPrimaryMirrored)
                    {
                        Expand3D(origin.X + sample.XMm, -origin.Y - sample.MinYMm, origin.Z + sample.MinZMm);
                        Expand3D(origin.X + sample.XMm, -origin.Y - sample.MaxYMm, origin.Z + sample.MaxZMm);
                    }
                }
            }

            foreach (var fuselage in vm.Project.Parts.OfType<FuselagePart>())
            {
                var isMirrored = fuselage.Symmetry && Math.Abs(fuselage.Origin.Y) > 1e-6;
                foreach (var st in fuselage.Stations)
                {
                    Expand3D(fuselage.Origin.X + st.XMm, fuselage.Origin.Y - st.WidthMm * 0.5, fuselage.Origin.Z - st.BottomHeightMm);
                    Expand3D(fuselage.Origin.X + st.XMm, fuselage.Origin.Y + st.WidthMm * 0.5, fuselage.Origin.Z + st.TopHeightMm);
                    if (isMirrored)
                    {
                        Expand3D(fuselage.Origin.X + st.XMm, -fuselage.Origin.Y - st.WidthMm * 0.5, fuselage.Origin.Z - st.BottomHeightMm);
                        Expand3D(fuselage.Origin.X + st.XMm, -fuselage.Origin.Y + st.WidthMm * 0.5, fuselage.Origin.Z + st.TopHeightMm);
                    }
                }

                foreach (var zone in fuselage.HollowZones)
                {
                    ExpandX(fuselage.Origin.X + zone.XStartMm);
                    ExpandX(fuselage.Origin.X + zone.XEndMm);
                }
            }

            foreach (var wing in vm.Project.Parts.OfType<WingPart>())
            {
                foreach (var panel in WingPanelGeometry.EnumeratePanels(wing))
                {
                    Expand3D(panel.RootLe.X, panel.RootLe.Y, panel.RootLe.Z);
                    Expand3D(panel.RootTe.X, panel.RootTe.Y, panel.RootTe.Z);
                    Expand3D(panel.TipLe.X, panel.TipLe.Y, panel.TipLe.Z);
                    Expand3D(panel.TipTe.X, panel.TipTe.Y, panel.TipTe.Z);

                    if (panel.IsMirrored)
                    {
                        var mirrored = WingPanelGeometry.MirrorAcrossY(panel);
                        Expand3D(mirrored.RootLe.X, mirrored.RootLe.Y, mirrored.RootLe.Z);
                        Expand3D(mirrored.RootTe.X, mirrored.RootTe.Y, mirrored.RootTe.Z);
                        Expand3D(mirrored.TipLe.X, mirrored.TipLe.Y, mirrored.TipLe.Z);
                        Expand3D(mirrored.TipTe.X, mirrored.TipTe.Y, mirrored.TipTe.Z);
                    }
                }
            }

            foreach (var custom in vm.Project.Parts.OfType<CustomPart>())
            {
                foreach (var seg in custom.Segments)
                {
                    var pts = seg.Tessellate(1.0);
                    foreach (var p in pts)
                    {
                        switch (custom.Plane)
                        {
                            case ViewPlane.TopXY:
                                ExpandX(p.X);
                                ExpandY(p.Y);
                                break;
                            case ViewPlane.SideXZ:
                                ExpandX(p.X);
                                ExpandZ(p.Y);
                                break;
                            case ViewPlane.FrontYZ:
                                ExpandY(p.X);
                                ExpandZ(p.Y);
                                break;
                        }
                    }
                }
            }

            foreach (var cp in vm.ControlPoints)
            {
                Expand3D(cp.Position.X, cp.Position.Y, cp.Position.Z);
            }
        }

        if (!hasAny || !double.IsFinite(minX) || !double.IsFinite(maxX))
        {
            minX = 0.0;
            maxX = 300.0;
        }
        if (!double.IsFinite(minY) || !double.IsFinite(maxY))
        {
            minY = -150.0;
            maxY = 150.0;
        }
        if (!double.IsFinite(minZ) || !double.IsFinite(maxZ))
        {
            minZ = -50.0;
            maxZ = 50.0;
        }

        // Guarantee non-degenerate spans with proportional padding
        static (double Min, double Max) PadAxis(double min, double max, double minSpan)
        {
            var center = (min + max) * 0.5;
            var span = Math.Max(max - min, minSpan);
            var pad = Math.Max(15.0, span * 0.10);
            return (center - span * 0.5 - pad, center + span * 0.5 + pad);
        }

        var (pxMin, pxMax) = PadAxis(minX, maxX, 60.0);
        var (pyMin, pyMax) = PadAxis(minY, maxY, 60.0);
        var (pzMin, pzMax) = PadAxis(minZ, maxZ, 40.0);

        return (pxMin, pxMax, pyMin, pyMax, pzMin, pzMax);
    }

    private (double MinU, double MaxU, double MinV, double MaxV) ComputeBaseBounds()
    {
        if (Mode == CadViewportMode.Section)
        {
            return ComputeSectionBounds();
        }

        var (minX, maxX, minY, maxY, minZ, maxZ) = ComputeModelBounds3D();
        return Mode switch
        {
            CadViewportMode.TopXY => (minX, maxX, minY, maxY),
            CadViewportMode.SideXZ => (minX, maxX, minZ, maxZ),
            CadViewportMode.FrontYZ => (minY, maxY, minZ, maxZ),
            _ => (-100.0, 100.0, -100.0, 100.0)
        };
    }

    internal bool TryComputeLocalFitScale(out double localFitScale)
    {
        var widthDip = (float)SkCanvas.ActualWidth;
        var heightDip = (float)SkCanvas.ActualHeight;
        if (widthDip <= 1f || heightDip <= 1f)
        {
            localFitScale = 0.0;
            return false;
        }

        var availW = Math.Max(20f, widthDip - ViewportMarginDip * 2f);
        var availH = Math.Max(20f, heightDip - ViewportMarginDip * 2f);
        var (minU, maxU, minV, maxV) = ComputeBaseBounds();
        var spanU = Math.Max(10.0, maxU - minU);
        var spanV = Math.Max(10.0, maxV - minV);
        var isSwapped = Mode is CadViewportMode.TopXY or CadViewportMode.SideXZ;
        var spanHorizontal = isSwapped ? spanV : spanU;
        var spanVertical = isSwapped ? spanU : spanV;
        localFitScale = Math.Min(availW / spanHorizontal, availH / spanVertical);
        return localFitScale > 0.0 && double.IsFinite(localFitScale);
    }

    private ViewportTransform ComputeTransform(float widthDip, float heightDip)
    {
        var safeW = Math.Max(40f, widthDip);
        var safeH = Math.Max(40f, heightDip);
        var availW = Math.Max(20f, safeW - ViewportMarginDip * 2f);
        var availH = Math.Max(20f, safeH - ViewportMarginDip * 2f);

        var (minU, maxU, minV, maxV) = ComputeBaseBounds();
        var spanU = Math.Max(10.0, maxU - minU);
        var spanV = Math.Max(10.0, maxV - minV);
        var isSwapped = Mode is CadViewportMode.TopXY or CadViewportMode.SideXZ;
        var spanHorizontal = isSwapped ? spanV : spanU;
        var spanVertical = isSwapped ? spanU : spanV;
        var localFitScale = Math.Min(availW / spanHorizontal, availH / spanVertical);

        double baseScale;
        double zoomFactor;
        double panU;
        double panV;

        if (TryGetActiveSync(out var sync, out var viewPlane))
        {
            baseScale = sync.GetCommonMinFitScale(this, localFitScale);
            zoomFactor = sync.ZoomFactor;
            (panU, panV) = sync.GetPanForPlane(viewPlane);
        }
        else
        {
            baseScale = localFitScale;
            zoomFactor = _zoomFactor;
            panU = _panOffsetU;
            panV = _panOffsetV;
        }

        var scale = (float)(baseScale * zoomFactor);
        var centerU = (minU + maxU) * 0.5 + panU;
        var centerV = (minV + maxV) * 0.5 + panV;

        return new ViewportTransform(safeW * 0.5f, safeH * 0.5f, centerU, centerV, scale, Mode);
    }

    /// <summary>
    /// 全ステーション断面の最大外形から断面プレビュー用の固定境界を算出する（X スライダー移動で縮尺が変わらない）。
    /// </summary>
    private (double MinU, double MaxU, double MinV, double MaxV) ComputeSectionBounds()
    {
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;
        var hasAny = false;

        void ExpandPoint(double y, double z)
        {
            if (!double.IsFinite(y) || !double.IsFinite(z))
            {
                return;
            }

            hasAny = true;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            if (z < minZ) minZ = z;
            if (z > maxZ) maxZ = z;
        }

        if (ViewModel is { } vm)
        {
            foreach (var contour in vm.FuselageCache.StationContours)
            {
                foreach (var p in contour)
                {
                    ExpandPoint(p.X, p.Y);
                }
            }

            foreach (var sample in vm.FuselageCache.LongitudinalSamples)
            {
                ExpandPoint(sample.MinYMm, sample.MinZMm);
                ExpandPoint(sample.MaxYMm, sample.MaxZMm);
            }

            if (!hasAny && vm.CurrentSection?.OuterContour is { Count: > 0 } currentContour)
            {
                foreach (var p in currentContour)
                {
                    ExpandPoint(p.X, p.Y);
                }
            }
        }

        if (!hasAny)
        {
            return (-60.0, 60.0, -60.0, 60.0);
        }

        var centerU = (minY + maxY) * 0.5;
        var centerV = (minZ + maxZ) * 0.5;
        var halfU = Math.Max((maxY - minY) * 0.5, 10.0);
        var halfV = Math.Max((maxZ - minZ) * 0.5, 10.0);
        var halfExtent = Math.Max(Math.Max(halfU, halfV) * 1.35, 25.0);

        return (centerU - halfExtent, centerU + halfExtent, centerV - halfExtent, centerV + halfExtent);
    }

    private readonly record struct ViewportTransform(
        float OriginScreenX,
        float OriginScreenY,
        double CenterModelU,
        double CenterModelV,
        float Scale,
        CadViewportMode Mode)
    {
        public bool IsUvSwapped => Mode is CadViewportMode.TopXY or CadViewportMode.SideXZ;

        public float ModelToScreenX(double u) => OriginScreenX + (float)((u - CenterModelU) * Scale);
        public float ModelToScreenY(double v) => OriginScreenY - (float)((v - CenterModelV) * Scale);

        public SKPoint ModelToScreen(double u, double v) => Mode switch
        {
            CadViewportMode.TopXY => new SKPoint(
                OriginScreenX + (float)((v - CenterModelV) * Scale),
                OriginScreenY + (float)((u - CenterModelU) * Scale)),
            CadViewportMode.SideXZ => new SKPoint(
                OriginScreenX - (float)((v - CenterModelV) * Scale),
                OriginScreenY + (float)((u - CenterModelU) * Scale)),
            _ => new SKPoint(
                OriginScreenX + (float)((u - CenterModelU) * Scale),
                OriginScreenY - (float)((v - CenterModelV) * Scale))
        };

        public Point2D ScreenToModel(float sx, float sy) => Mode switch
        {
            CadViewportMode.TopXY => new Point2D(
                CenterModelU + (sy - OriginScreenY) / Scale,
                CenterModelV + (sx - OriginScreenX) / Scale),
            CadViewportMode.SideXZ => new Point2D(
                CenterModelU + (sy - OriginScreenY) / Scale,
                CenterModelV - (sx - OriginScreenX) / Scale),
            _ => new Point2D(
                CenterModelU + (sx - OriginScreenX) / Scale,
                CenterModelV - (sy - OriginScreenY) / Scale)
        };

        public (double DeltaU, double DeltaV) ScreenPanDeltaToModelDelta(double dx, double dy) => Mode switch
        {
            CadViewportMode.TopXY => (-dy / Scale, -dx / Scale),
            CadViewportMode.SideXZ => (-dy / Scale, dx / Scale),
            _ => (-dx / Scale, dy / Scale)
        };
    }
}
