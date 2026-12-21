using System.Globalization;
using System.Windows.Input;
using PlaneDesign.App.ViewModels;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;
using SkiaSharp;
using SkiaSharp.Views.Desktop;

namespace PlaneDesign.App.Controls;

public partial class CadViewportControl
{
    private static SKPathEffect CreateSectionHatchEffect()
    {
        var scale = SKMatrix.CreateScale(4f, 4f);
        var rotate = SKMatrix.CreateRotationDegrees(-45f);
        var matrix = SKMatrix.Concat(rotate, scale);
        return SKPathEffect.Create2DLine(1f, matrix);
    }

    private static SKTypeface ResolveJapaneseUiTypeface()
    {
        string[] candidates = ["MS UI Gothic", "Meiryo", "Yu Gothic UI"];
        foreach (var family in candidates)
        {
            var typeface = SKTypeface.FromFamilyName(family);
            if (typeface is null)
            {
                continue;
            }

            if (string.Equals(typeface.FamilyName, family, StringComparison.OrdinalIgnoreCase) &&
                typeface.ContainsGlyph('あ'))
            {
                return typeface;
            }

            typeface.Dispose();
        }

        return SKFontManager.Default.MatchCharacter('あ') ?? SKTypeface.Default;
    }

    private void SkCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        if (e.Info.Width <= 0 || e.Info.Height <= 0)
        {
            return;
        }

        var canvas = e.Surface.Canvas;
        canvas.Clear(SKColors.White);

        var widthDip = SkCanvas.ActualWidth > 0 ? (float)SkCanvas.ActualWidth : e.Info.Width;
        var heightDip = SkCanvas.ActualHeight > 0 ? (float)SkCanvas.ActualHeight : e.Info.Height;
        if (widthDip <= 1f || heightDip <= 1f)
        {
            return;
        }

        var dpiScaleX = e.Info.Width / widthDip;
        var dpiScaleY = e.Info.Height / heightDip;

        canvas.Save();
        canvas.Scale(dpiScaleX, dpiScaleY);

        var transform = ComputeTransform(widthDip, heightDip);
        var gridStepMm = DrawGridAndAxes(canvas, widthDip, heightDip, dpiScaleX, dpiScaleY, transform);

        if (ViewModel is not null)
        {
            if (Mode == CadViewportMode.Section)
            {
                DrawSectionPreview(canvas, transform, ViewModel);
            }
            else if (TryGetViewPlane() is { } viewPlane)
            {
                // Layer 1: Optional surface fill (wireframe by default)
                if (ShowSurfaceFill)
                {
                    DrawProjectedSurfaceFills(canvas, transform, ViewModel, viewPlane);
                }

                // Layer 2: Outlines
                DrawProjectedOutlines(canvas, transform, ViewModel, viewPlane);

                // Layer 3: Auxiliary lines (stations, hollow boundaries/hidden lines, section cut, 25% MAC, AC)
                DrawProjectedAuxiliaries(canvas, transform, ViewModel, viewPlane, widthDip);

                // Layer 4: Custom parts + active drawing preview
                DrawCustomParts(canvas, transform, ViewModel, viewPlane);
                DrawDrawingPreview(canvas, transform, ViewModel, viewPlane);

                // Layer 5: Open endpoint warnings (suppressed at snap & active drawing points)
                DrawOpenEndpointWarnings(canvas, transform, ViewModel, viewPlane);

                // Layer 6: Control point handles
                DrawControlPoints(canvas, transform, ViewModel, viewPlane);

                // Layer 7: Snap indicator (during drawing or control point drag)
                if (_currentSnapResult is { Kind: not SnapKind.None } snap)
                {
                    DrawSnapIndicator(canvas, transform, snap);
                }
            }
        }

        DrawViewportCornerBadge(canvas, heightDip, dpiScaleX, dpiScaleY, gridStepMm);
        canvas.Restore();
    }

    private static float AlignToDevicePixel(float dip, float dpiScale) =>
        (MathF.Round(dip * dpiScale) + 0.5f) / dpiScale;

    private double DrawGridAndAxes(
        SKCanvas canvas,
        float widthDip,
        float heightDip,
        float dpiScaleX,
        float dpiScaleY,
        ViewportTransform transform)
    {
        var (minorStepMm, majorMultiplier) = ChooseGridStepMm(transform.Scale);

        var topLeftModel = transform.ScreenToModel(0f, 0f);
        var bottomRightModel = transform.ScreenToModel(widthDip, heightDip);
        var minU = Math.Min(topLeftModel.X, bottomRightModel.X);
        var maxU = Math.Max(topLeftModel.X, bottomRightModel.X);
        var minV = Math.Min(topLeftModel.Y, bottomRightModel.Y);
        var maxV = Math.Max(topLeftModel.Y, bottomRightModel.Y);

        using var minorPaint = new SKPaint
        {
            Color = ColorGridMinor,
            StrokeWidth = 0f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var majorPaint = new SKPaint
        {
            Color = ColorGridMajor,
            StrokeWidth = 0f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var axisPaint = new SKPaint
        {
            Color = ColorAxis,
            StrokeWidth = 1f / MathF.Max(dpiScaleX, 1f),
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var axisVerticalPaint = new SKPaint
        {
            Color = ColorAxis,
            StrokeWidth = 1f / MathF.Max(dpiScaleY, 1f),
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };

        var startIdxU = (long)Math.Floor(minU / minorStepMm);
        var endIdxU = (long)Math.Ceiling(maxU / minorStepMm);
        if (endIdxU - startIdxU <= 4000)
        {
            for (var idx = startIdxU; idx <= endIdxU; idx++)
            {
                var u = idx * minorStepMm;
                var isMajor = (idx % majorMultiplier) == 0;
                if (transform.IsUvSwapped)
                {
                    var sy = AlignToDevicePixel(transform.ModelToScreen(u, 0.0).Y, dpiScaleY);
                    canvas.DrawLine(0f, sy, widthDip, sy, isMajor ? majorPaint : minorPaint);
                }
                else
                {
                    var sx = AlignToDevicePixel(transform.ModelToScreen(u, 0.0).X, dpiScaleX);
                    canvas.DrawLine(sx, 0f, sx, heightDip, isMajor ? majorPaint : minorPaint);
                }
            }
        }

        var startIdxV = (long)Math.Floor(minV / minorStepMm);
        var endIdxV = (long)Math.Ceiling(maxV / minorStepMm);
        if (endIdxV - startIdxV <= 4000)
        {
            for (var idx = startIdxV; idx <= endIdxV; idx++)
            {
                var v = idx * minorStepMm;
                var isMajor = (idx % majorMultiplier) == 0;
                if (transform.IsUvSwapped)
                {
                    var sx = AlignToDevicePixel(transform.ModelToScreen(0.0, v).X, dpiScaleX);
                    canvas.DrawLine(sx, 0f, sx, heightDip, isMajor ? majorPaint : minorPaint);
                }
                else
                {
                    var sy = AlignToDevicePixel(transform.ModelToScreen(0.0, v).Y, dpiScaleY);
                    canvas.DrawLine(0f, sy, widthDip, sy, isMajor ? majorPaint : minorPaint);
                }
            }
        }

        var originPt = transform.ModelToScreen(0.0, 0.0);
        var originX = AlignToDevicePixel(originPt.X, dpiScaleX);
        if (originX >= 0f && originX <= widthDip)
        {
            if (Mode == CadViewportMode.TopXY)
            {
                using var centerlinePaint = new SKPaint
                {
                    Color = ColorAxis,
                    StrokeWidth = 1f / MathF.Max(dpiScaleX, 1f),
                    Style = SKPaintStyle.Stroke,
                    PathEffect = CenterlineDashDotEffect,
                    IsAntialias = false
                };
                canvas.DrawLine(originX, 0f, originX, heightDip, centerlinePaint);
            }
            else
            {
                canvas.DrawLine(originX, 0f, originX, heightDip, axisPaint);
            }
        }

        var originY = AlignToDevicePixel(originPt.Y, dpiScaleY);
        if (originY >= 0f && originY <= heightDip)
        {
            canvas.DrawLine(0f, originY, widthDip, originY, axisVerticalPaint);
        }

        return minorStepMm;
    }

    private static void DrawProjectedSurfaceFills(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        var primaryFuselage = vm.GetPrimaryFuselage();
        using var fuselageFill = new SKPaint
        {
            Color = new SKColor(0xE8, 0xE8, 0xE8, 0x60),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        foreach (var fuselage in vm.Project.Parts.OfType<FuselagePart>())
        {
            if (fuselage.Stations.Count == 0)
            {
                continue;
            }

            var isPrimary = primaryFuselage is not null && fuselage.Id == primaryFuselage.Id;
            var isMirrored = fuselage.Symmetry && Math.Abs(fuselage.Origin.Y) > 1e-6;
            var ySigns = viewPlane != ViewPlane.SideXZ && isMirrored ? new[] { 1.0, -1.0 } : new[] { 1.0 };

            foreach (var ySign in ySigns)
            {
                var useCache = isPrimary &&
                               ySign > 0.0 &&
                               Math.Abs(fuselage.Origin.X) <= 1e-6 &&
                               Math.Abs(fuselage.Origin.Y) <= 1e-6 &&
                               Math.Abs(fuselage.Origin.Z) <= 1e-6;

                if (useCache)
                {
                    var cache = vm.FuselageCache;
                    if (viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ && cache.LongitudinalSamples.Count > 0)
                    {
                        using var outline = BuildFuselageLongitudinalPath(transform, cache.LongitudinalSamples, viewPlane);
                        canvas.DrawPath(outline, fuselageFill);
                    }
                    else if (viewPlane == ViewPlane.FrontYZ && cache.StationContours.Count > 0)
                    {
                        var envelope = ComputeFrontOuterEnvelope(cache.StationContours);
                        if (envelope.Count >= 3)
                        {
                            DrawContourPolyline(canvas, transform, envelope, stroke: null, fuselageFill);
                        }
                    }
                }
                else
                {
                    var (samples, contours) = BuildTransformedFuselagePreview(fuselage, ySign);
                    if (viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ && samples.Count > 0)
                    {
                        using var outline = BuildFuselageLongitudinalPath(transform, samples, viewPlane);
                        canvas.DrawPath(outline, fuselageFill);
                    }
                    else if (viewPlane == ViewPlane.FrontYZ && contours.Count > 0)
                    {
                        var envelope = ComputeFrontOuterEnvelope(contours);
                        if (envelope.Count >= 3)
                        {
                            DrawContourPolyline(canvas, transform, envelope, stroke: null, fuselageFill);
                        }
                    }
                }
            }
        }

        using var wingFill = new SKPaint
        {
            Color = new SKColor(0xE0, 0xE8, 0xF8, 0x45),
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        foreach (var wing in vm.Project.Parts.OfType<WingPart>())
        {
            foreach (var panel in WingPanelGeometry.EnumeratePanels(wing))
            {
                DrawWingQuad(canvas, transform, viewPlane, panel.RootLe, panel.RootTe, panel.TipTe, panel.TipLe, stroke: null, wingFill);

                if (viewPlane != ViewPlane.SideXZ && panel.IsMirrored)
                {
                    var mirrored = WingPanelGeometry.MirrorAcrossY(panel);
                    DrawWingQuad(
                        canvas,
                        transform,
                        viewPlane,
                        mirrored.RootLe,
                        mirrored.RootTe,
                        mirrored.TipTe,
                        mirrored.TipLe,
                        stroke: null,
                        wingFill);
                }
            }
        }
    }

    private static void DrawProjectedOutlines(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        var primaryFuselage = vm.GetPrimaryFuselage();
        using var fuselageStroke = new SKPaint
        {
            Color = ColorFuselageOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };

        foreach (var fuselage in vm.Project.Parts.OfType<FuselagePart>())
        {
            if (fuselage.Stations.Count == 0)
            {
                continue;
            }

            var isPrimary = primaryFuselage is not null && fuselage.Id == primaryFuselage.Id;
            var isMirrored = fuselage.Symmetry && Math.Abs(fuselage.Origin.Y) > 1e-6;
            var ySigns = viewPlane != ViewPlane.SideXZ && isMirrored ? new[] { 1.0, -1.0 } : new[] { 1.0 };

            foreach (var ySign in ySigns)
            {
                var useCache = isPrimary &&
                               ySign > 0.0 &&
                               Math.Abs(fuselage.Origin.X) <= 1e-6 &&
                               Math.Abs(fuselage.Origin.Y) <= 1e-6 &&
                               Math.Abs(fuselage.Origin.Z) <= 1e-6;

                if (useCache)
                {
                    var cache = vm.FuselageCache;
                    if (viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ && cache.LongitudinalSamples.Count > 0)
                    {
                        using var outline = BuildFuselageLongitudinalPath(transform, cache.LongitudinalSamples, viewPlane);
                        canvas.DrawPath(outline, fuselageStroke);
                    }
                    else if (viewPlane == ViewPlane.FrontYZ && cache.StationContours.Count > 0)
                    {
                        var envelope = ComputeFrontOuterEnvelope(cache.StationContours);
                        if (envelope.Count >= 2)
                        {
                            DrawContourPolyline(canvas, transform, envelope, fuselageStroke, fill: null);
                        }
                    }
                }
                else
                {
                    var (samples, contours) = BuildTransformedFuselagePreview(fuselage, ySign);
                    if (viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ && samples.Count > 0)
                    {
                        using var outline = BuildFuselageLongitudinalPath(transform, samples, viewPlane);
                        canvas.DrawPath(outline, fuselageStroke);
                    }
                    else if (viewPlane == ViewPlane.FrontYZ && contours.Count > 0)
                    {
                        var envelope = ComputeFrontOuterEnvelope(contours);
                        if (envelope.Count >= 2)
                        {
                            DrawContourPolyline(canvas, transform, envelope, fuselageStroke, fill: null);
                        }
                    }
                }
            }
        }

        using var wingStroke = new SKPaint
        {
            Color = ColorWingOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var mirrorStroke = new SKPaint
        {
            Color = ColorWingOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = MirrorWingDashEffect,
            IsAntialias = true
        };

        foreach (var wing in vm.Project.Parts.OfType<WingPart>())
        {
            var drawPlateThickness = wing.IsFlatPlate && wing.EffectivePlateThicknessMm > 1e-6;
            var halfT = drawPlateThickness ? wing.EffectivePlateThicknessMm * 0.5 : 0.0;

            foreach (var panel in WingPanelGeometry.EnumeratePanels(wing))
            {
                var (rootLe, rootTe, tipLe, tipTe) = (panel.RootLe, panel.RootTe, panel.TipLe, panel.TipTe);
                if (drawPlateThickness && !panel.IsVTail && viewPlane is ViewPlane.SideXZ or ViewPlane.FrontYZ)
                {
                    DrawWingQuad(
                        canvas, transform, viewPlane,
                        rootLe with { Z = rootLe.Z + halfT },
                        rootTe with { Z = rootTe.Z + halfT },
                        tipTe with { Z = tipTe.Z + halfT },
                        tipLe with { Z = tipLe.Z + halfT },
                        wingStroke, fill: null);
                    DrawWingQuad(
                        canvas, transform, viewPlane,
                        rootLe with { Z = rootLe.Z - halfT },
                        rootTe with { Z = rootTe.Z - halfT },
                        tipTe with { Z = tipTe.Z - halfT },
                        tipLe with { Z = tipLe.Z - halfT },
                        wingStroke, fill: null);

                    if (viewPlane == ViewPlane.FrontYZ && panel.IsMirrored)
                    {
                        var mirrored = WingPanelGeometry.MirrorAcrossY(panel);
                        DrawWingQuad(
                            canvas, transform, viewPlane,
                            mirrored.RootLe with { Z = mirrored.RootLe.Z + halfT },
                            mirrored.RootTe with { Z = mirrored.RootTe.Z + halfT },
                            mirrored.TipTe with { Z = mirrored.TipTe.Z + halfT },
                            mirrored.TipLe with { Z = mirrored.TipLe.Z + halfT },
                            mirrorStroke, fill: null);
                        DrawWingQuad(
                            canvas, transform, viewPlane,
                            mirrored.RootLe with { Z = mirrored.RootLe.Z - halfT },
                            mirrored.RootTe with { Z = mirrored.RootTe.Z - halfT },
                            mirrored.TipTe with { Z = mirrored.TipTe.Z - halfT },
                            mirrored.TipLe with { Z = mirrored.TipLe.Z - halfT },
                            mirrorStroke, fill: null);
                    }
                    continue;
                }

                if (drawPlateThickness && panel.IsVTail && viewPlane is ViewPlane.TopXY or ViewPlane.FrontYZ)
                {
                    DrawWingQuad(
                        canvas, transform, viewPlane,
                        rootLe with { Y = rootLe.Y + halfT },
                        rootTe with { Y = rootTe.Y + halfT },
                        tipTe with { Y = tipTe.Y + halfT },
                        tipLe with { Y = tipLe.Y + halfT },
                        wingStroke, fill: null);
                    DrawWingQuad(
                        canvas, transform, viewPlane,
                        rootLe with { Y = rootLe.Y - halfT },
                        rootTe with { Y = rootTe.Y - halfT },
                        tipTe with { Y = tipTe.Y - halfT },
                        tipLe with { Y = tipLe.Y - halfT },
                        wingStroke, fill: null);
                    if (panel.IsMirrored)
                    {
                        var mirrored = WingPanelGeometry.MirrorAcrossY(panel);
                        DrawWingQuad(
                            canvas, transform, viewPlane,
                            mirrored.RootLe with { Y = mirrored.RootLe.Y + halfT },
                            mirrored.RootTe with { Y = mirrored.RootTe.Y + halfT },
                            mirrored.TipTe with { Y = mirrored.TipTe.Y + halfT },
                            mirrored.TipLe with { Y = mirrored.TipLe.Y + halfT },
                            mirrorStroke, fill: null);
                        DrawWingQuad(
                            canvas, transform, viewPlane,
                            mirrored.RootLe with { Y = mirrored.RootLe.Y - halfT },
                            mirrored.RootTe with { Y = mirrored.RootTe.Y - halfT },
                            mirrored.TipTe with { Y = mirrored.TipTe.Y - halfT },
                            mirrored.TipLe with { Y = mirrored.TipLe.Y - halfT },
                            mirrorStroke, fill: null);
                    }
                    continue;
                }

                DrawWingQuad(canvas, transform, viewPlane, rootLe, rootTe, tipTe, tipLe, wingStroke, fill: null);

                if (viewPlane != ViewPlane.SideXZ && panel.IsMirrored)
                {
                    var mirrored = WingPanelGeometry.MirrorAcrossY(panel);
                    DrawWingQuad(
                        canvas,
                        transform,
                        viewPlane,
                        mirrored.RootLe,
                        mirrored.RootTe,
                        mirrored.TipTe,
                        mirrored.TipLe,
                        mirrorStroke,
                        fill: null);
                }
            }
        }
    }

    private static void DrawProjectedAuxiliaries(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane,
        float widthDip)
    {
        var fuselage = vm.GetPrimaryFuselage();
        if (fuselage is not null && fuselage.Stations.Count > 0)
        {
            var cache = vm.FuselageCache;

            using var stationLinePaint = new SKPaint
            {
                Color = viewPlane == ViewPlane.FrontYZ ? ColorFrontStation : ColorAuxiliaryLight,
                StrokeWidth = 1f,
                Style = SKPaintStyle.Stroke,
                PathEffect = StationDashEffect,
                IsAntialias = viewPlane == ViewPlane.FrontYZ
            };
            using var hollowZonePaint = new SKPaint
            {
                Color = ColorHollowHidden,
                StrokeWidth = 1f,
                Style = SKPaintStyle.Stroke,
                PathEffect = HollowDashEffect,
                IsAntialias = true
            };
            using var sectionPlanePaint = new SKPaint
            {
                Color = ColorSectionLine,
                StrokeWidth = 1.2f,
                Style = SKPaintStyle.Stroke,
                PathEffect = SectionDashDotEffect,
                IsAntialias = false
            };

            if (viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ && cache.LongitudinalSamples.Count > 0)
            {
                var samples = cache.LongitudinalSamples;
                var primaryOriginX = fuselage.Origin.X;
                var primaryOriginY = fuselage.Origin.Y;
                var primaryOriginZ = fuselage.Origin.Z;
                var primaryMirrored = fuselage.Symmetry && Math.Abs(primaryOriginY) > 1e-6;
                var primaryYSigns = viewPlane != ViewPlane.SideXZ && primaryMirrored ? new[] { 1.0, -1.0 } : new[] { 1.0 };

                foreach (var ySign in primaryYSigns)
                {
                    var effY = ySign * primaryOriginY;
                    foreach (var st in fuselage.Stations)
                    {
                        var sample = FindNearestSample(samples, st.XMm);
                        var upperV = viewPlane == ViewPlane.TopXY ? effY + ySign * sample.MaxYMm : primaryOriginZ + sample.MaxZMm;
                        var lowerV = viewPlane == ViewPlane.TopXY ? effY + ySign * sample.MinYMm : primaryOriginZ + sample.MinZMm;
                        canvas.DrawLine(
                            transform.ModelToScreen(primaryOriginX + st.XMm, upperV),
                            transform.ModelToScreen(primaryOriginX + st.XMm, lowerV),
                            stationLinePaint);
                    }

                    foreach (var zone in fuselage.HollowZones)
                    {
                        var sStart = FindNearestSample(samples, zone.XStartMm);
                        var sEnd = FindNearestSample(samples, zone.XEndMm);
                        var uStart = viewPlane == ViewPlane.TopXY ? effY + ySign * sStart.MaxYMm : primaryOriginZ + sStart.MaxZMm;
                        var lStart = viewPlane == ViewPlane.TopXY ? effY + ySign * sStart.MinYMm : primaryOriginZ + sStart.MinZMm;
                        var uEnd = viewPlane == ViewPlane.TopXY ? effY + ySign * sEnd.MaxYMm : primaryOriginZ + sEnd.MaxZMm;
                        var lEnd = viewPlane == ViewPlane.TopXY ? effY + ySign * sEnd.MinYMm : primaryOriginZ + sEnd.MinZMm;
                        canvas.DrawLine(
                            transform.ModelToScreen(primaryOriginX + zone.XStartMm, uStart),
                            transform.ModelToScreen(primaryOriginX + zone.XStartMm, lStart),
                            hollowZonePaint);
                        canvas.DrawLine(
                            transform.ModelToScreen(primaryOriginX + zone.XEndMm, uEnd),
                            transform.ModelToScreen(primaryOriginX + zone.XEndMm, lEnd),
                            hollowZonePaint);
                    }
                }

                var maxUpper = double.NegativeInfinity;
                var minLower = double.PositiveInfinity;
                foreach (var ySign in primaryYSigns)
                {
                    var effY = ySign * primaryOriginY;
                    foreach (var s in samples)
                    {
                        var a = viewPlane == ViewPlane.TopXY ? effY + ySign * s.MaxYMm : primaryOriginZ + s.MaxZMm;
                        var b = viewPlane == ViewPlane.TopXY ? effY + ySign * s.MinYMm : primaryOriginZ + s.MinZMm;
                        if (a > maxUpper) maxUpper = a;
                        if (b > maxUpper) maxUpper = b;
                        if (a < minLower) minLower = a;
                        if (b < minLower) minLower = b;
                    }
                }
                DrawSectionCuttingLine(canvas, transform, primaryOriginX + vm.PreviewStationXMm, maxUpper, minLower, sectionPlanePaint);
            }
            else if (viewPlane == ViewPlane.FrontYZ)
            {
                var primaryOriginY = fuselage.Origin.Y;
                var primaryOriginZ = fuselage.Origin.Z;
                var primaryMirrored = fuselage.Symmetry && Math.Abs(primaryOriginY) > 1e-6;
                var primaryYSigns = primaryMirrored ? new[] { 1.0, -1.0 } : new[] { 1.0 };

                IReadOnlyList<Point2D> OffsetFrontContour(IReadOnlyList<Point2D> contour, double ySign) =>
                    Math.Abs(primaryOriginY) <= 1e-6 && Math.Abs(primaryOriginZ) <= 1e-6 && ySign > 0.0
                        ? contour
                        : contour.Select(p => new Point2D(ySign * (primaryOriginY + p.X), primaryOriginZ + p.Y)).ToArray();

                foreach (var ySign in primaryYSigns)
                {
                    foreach (var stationContour in cache.StationContours)
                    {
                        DrawContourPolyline(canvas, transform, OffsetFrontContour(stationContour, ySign), stationLinePaint, fill: null);
                    }
                }

                var previewSection = vm.CurrentSection;
                if (previewSection is not null)
                {
                    using var sectionCutPaint = new SKPaint
                    {
                        Color = ColorSectionLine,
                        StrokeWidth = 1f,
                        Style = SKPaintStyle.Stroke,
                        PathEffect = SectionDashDotEffect,
                        IsAntialias = true
                    };
                    foreach (var ySign in primaryYSigns)
                    {
                        DrawContourPolyline(canvas, transform, OffsetFrontContour(previewSection.OuterContour, ySign), sectionCutPaint, fill: null);

                        if (previewSection.IsHollow && previewSection.InnerContour is not null)
                        {
                            DrawContourPolyline(canvas, transform, OffsetFrontContour(previewSection.InnerContour, ySign), hollowZonePaint, fill: null);
                            if (previewSection.AdditionalInnerContours is { Count: > 0 } extraContours)
                            {
                                foreach (var extra in extraContours)
                                {
                                    DrawContourPolyline(canvas, transform, OffsetFrontContour(extra, ySign), hollowZonePaint, fill: null);
                                }
                            }
                        }
                    }
                }
            }
        }

        using var sparPaint = new SKPaint
        {
            Color = ColorAuxiliaryLight,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = SparDashEffect,
            IsAntialias = true
        };

        foreach (var wing in vm.Project.Parts.OfType<WingPart>())
        {
            foreach (var panel in WingPanelGeometry.EnumeratePanels(wing))
            {
                var root25 = new Point3D(
                    panel.RootLe.X + (panel.RootTe.X - panel.RootLe.X) * 0.25,
                    panel.RootLe.Y + (panel.RootTe.Y - panel.RootLe.Y) * 0.25,
                    panel.RootLe.Z + (panel.RootTe.Z - panel.RootLe.Z) * 0.25);
                var tip25 = new Point3D(
                    panel.TipLe.X + (panel.TipTe.X - panel.TipLe.X) * 0.25,
                    panel.TipLe.Y + (panel.TipTe.Y - panel.TipLe.Y) * 0.25,
                    panel.TipLe.Z + (panel.TipTe.Z - panel.TipLe.Z) * 0.25);
                var pRoot25 = ViewProjection.Project(root25, viewPlane);
                var pTip25 = ViewProjection.Project(tip25, viewPlane);
                canvas.DrawLine(
                    transform.ModelToScreen(pRoot25.X, pRoot25.Y),
                    transform.ModelToScreen(pTip25.X, pTip25.Y),
                    sparPaint);

                if (viewPlane != ViewPlane.SideXZ && panel.IsMirrored)
                {
                    var mRoot25 = ViewProjection.Project(root25 with { Y = -root25.Y }, viewPlane);
                    var mTip25 = ViewProjection.Project(tip25 with { Y = -tip25.Y }, viewPlane);
                    canvas.DrawLine(
                        transform.ModelToScreen(mRoot25.X, mRoot25.Y),
                        transform.ModelToScreen(mTip25.X, mTip25.Y),
                        sparPaint);
                }
            }
        }

        if (vm.ShowAerodynamicCenter
            && viewPlane is ViewPlane.TopXY or ViewPlane.SideXZ
            && vm.AeroSummary is { Exact: { } exact }
            && double.IsFinite(exact.AerodynamicCenter25XMm))
        {
            var acX = exact.AerodynamicCenter25XMm;
            var mainWing = vm.Project.Parts
                .OfType<WingPart>()
                .FirstOrDefault(static w => w.Kind == PartKind.MainWing || w.Role == PartRole.MainWing);
            var markerV = viewPlane == ViewPlane.TopXY ? 0.0 : (mainWing?.Origin.Z ?? 0.0);
            var marker = transform.ModelToScreen(acX, markerV);

            using var acLinePaint = new SKPaint
            {
                Color = ColorAcOverlay,
                StrokeWidth = 1.2f,
                Style = SKPaintStyle.Stroke,
                PathEffect = AcDashEffect,
                IsAntialias = true
            };
            using var acMarkerPaint = new SKPaint
            {
                Color = ColorAcOverlay,
                StrokeWidth = 1.4f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };

            canvas.DrawLine(0f, marker.Y, widthDip, marker.Y, acLinePaint);

            const float r = 5f;
            const float c = 7.5f;
            canvas.DrawCircle(marker.X, marker.Y, r, acMarkerPaint);
            canvas.DrawLine(marker.X - c, marker.Y, marker.X + c, marker.Y, acMarkerPaint);
            canvas.DrawLine(marker.X, marker.Y - c, marker.X, marker.Y + c, acMarkerPaint);

            var label = string.Create(CultureInfo.InvariantCulture, $"AC X={acX:0.#}mm");
            DrawTextWithHalo(canvas, label, marker.X + 8f, marker.Y - 6f, ColorAcOverlay);
        }
    }

    private static void DrawHollowBoundaryLine(
        SKCanvas canvas,
        ViewportTransform transform,
        IReadOnlyList<FuselageLongitudinalSample> samples,
        ViewPlane viewPlane,
        double xMm,
        SKPaint paint)
    {
        var sample = FindNearestSample(samples, xMm);
        var upperV = viewPlane == ViewPlane.TopXY ? sample.MaxYMm : sample.MaxZMm;
        var lowerV = viewPlane == ViewPlane.TopXY ? sample.MinYMm : sample.MinZMm;
        var p1 = transform.ModelToScreen(xMm, upperV);
        var p2 = transform.ModelToScreen(xMm, lowerV);
        if (transform.IsUvSwapped)
        {
            var leftX = MathF.Min(p1.X, p2.X) - 4f;
            var rightX = MathF.Max(p1.X, p2.X) + 4f;
            canvas.DrawLine(leftX, p1.Y, rightX, p1.Y, paint);
        }
        else
        {
            var topY = MathF.Min(p1.Y, p2.Y) - 4f;
            var botY = MathF.Max(p1.Y, p2.Y) + 4f;
            canvas.DrawLine(p1.X, topY, p1.X, botY, paint);
        }
    }

    private static void DrawSectionCuttingLine(
        SKCanvas canvas,
        ViewportTransform transform,
        double xMm,
        double maxUpperMm,
        double minLowerMm,
        SKPaint linePaint)
    {
        var p1 = transform.ModelToScreen(xMm, maxUpperMm);
        var p2 = transform.ModelToScreen(xMm, minLowerMm);

        using var arrowLinePaint = new SKPaint
        {
            Color = ColorSectionLine,
            StrokeWidth = 1.2f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var arrowFillPaint = new SKPaint
        {
            Color = ColorSectionLine,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        if (transform.IsUvSwapped)
        {
            var py = p1.Y;
            var pxLeft = MathF.Min(p1.X, p2.X) - 18f;
            var pxRight = MathF.Max(p1.X, p2.X) + 18f;
            canvas.DrawLine(pxLeft, py, pxRight, py, linePaint);

            DrawSectionEndArrowAndLabelVertical(canvas, pxLeft, py, arrowLinePaint, arrowFillPaint);
            DrawSectionEndArrowAndLabelVertical(canvas, pxRight, py, arrowLinePaint, arrowFillPaint);
        }
        else
        {
            var px = p1.X;
            var pyTop = MathF.Min(p1.Y, p2.Y) - 18f;
            var pyBot = MathF.Max(p1.Y, p2.Y) + 18f;
            canvas.DrawLine(px, pyTop, px, pyBot, linePaint);

            DrawSectionEndArrowAndLabel(canvas, px, pyTop, arrowLinePaint, arrowFillPaint);
            DrawSectionEndArrowAndLabel(canvas, px, pyBot, arrowLinePaint, arrowFillPaint);
        }
    }

    private static void DrawSectionEndArrowAndLabelVertical(
        SKCanvas canvas,
        float x,
        float y,
        SKPaint stemPaint,
        SKPaint arrowFill)
    {
        const float stemLen = 10f;
        const float arrowLen = 6f;
        const float arrowHalfW = 3f;

        var tipY = y - stemLen;
        canvas.DrawLine(x, y, x, tipY, stemPaint);

        using var arrow = new SKPath();
        arrow.MoveTo(x, tipY - arrowLen);
        arrow.LineTo(x - arrowHalfW, tipY);
        arrow.LineTo(x + arrowHalfW, tipY);
        arrow.Close();
        canvas.DrawPath(arrow, arrowFill);

        DrawTextWithHalo(canvas, "A", x - 4f, tipY - arrowLen - 3f, ColorSectionLine);
    }

    private static void DrawSectionEndArrowAndLabel(
        SKCanvas canvas,
        float x,
        float y,
        SKPaint stemPaint,
        SKPaint arrowFill)
    {
        const float stemLen = 10f;
        const float arrowLen = 6f;
        const float arrowHalfH = 3f;

        var tipX = x - stemLen;
        canvas.DrawLine(x, y, tipX, y, stemPaint);

        using var arrow = new SKPath();
        arrow.MoveTo(tipX - arrowLen, y);
        arrow.LineTo(tipX, y - arrowHalfH);
        arrow.LineTo(tipX, y + arrowHalfH);
        arrow.Close();
        canvas.DrawPath(arrow, arrowFill);

        DrawTextWithHalo(canvas, "A", tipX - arrowLen - 11f, y + 4f, ColorSectionLine);
    }

    private static SKPath BuildFuselageLongitudinalPath(
        ViewportTransform transform,
        IReadOnlyList<FuselageLongitudinalSample> samples,
        ViewPlane viewPlane)
    {
        var outline = new SKPath();
        for (var i = 0; i < samples.Count; i++)
        {
            var sample = samples[i];
            var upperV = viewPlane == ViewPlane.TopXY ? sample.MaxYMm : sample.MaxZMm;
            var pt = transform.ModelToScreen(sample.XMm, upperV);
            if (i == 0)
            {
                outline.MoveTo(pt);
            }
            else
            {
                outline.LineTo(pt);
            }
        }

        for (var i = samples.Count - 1; i >= 0; i--)
        {
            var sample = samples[i];
            var lowerV = viewPlane == ViewPlane.TopXY ? sample.MinYMm : sample.MinZMm;
            outline.LineTo(transform.ModelToScreen(sample.XMm, lowerV));
        }

        outline.Close();
        return outline;
    }

    private static IReadOnlyList<Point2D> ComputeFrontOuterEnvelope(IReadOnlyList<IReadOnlyList<Point2D>> contours)
    {
        if (contours.Count == 1)
        {
            return contours[0];
        }

        var points = new List<Point2D>();
        foreach (var contour in contours)
        {
            foreach (var p in contour)
            {
                if (double.IsFinite(p.X) && double.IsFinite(p.Y))
                {
                    points.Add(p);
                }
            }
        }

        if (points.Count < 3)
        {
            return contours.FirstOrDefault() ?? [];
        }

        points.Sort(static (a, b) =>
        {
            var cmpX = a.X.CompareTo(b.X);
            return cmpX != 0 ? cmpX : a.Y.CompareTo(b.Y);
        });

        // Deduplicate near-identical points
        var unique = new List<Point2D>(points.Count);
        foreach (var p in points)
        {
            if (unique.Count == 0 || unique[^1].DistanceTo(p) > 1e-5)
            {
                unique.Add(p);
            }
        }

        if (unique.Count < 3)
        {
            return unique;
        }

        static double Cross(Point2D o, Point2D a, Point2D b) =>
            (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<Point2D>();
        foreach (var p in unique)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0.0)
            {
                lower.RemoveAt(lower.Count - 1);
            }
            lower.Add(p);
        }

        var upper = new List<Point2D>();
        for (var i = unique.Count - 1; i >= 0; i--)
        {
            var p = unique[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0.0)
            {
                upper.RemoveAt(upper.Count - 1);
            }
            upper.Add(p);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    private static (List<FuselageLongitudinalSample> Samples, List<IReadOnlyList<Point2D>> Contours) BuildTransformedFuselagePreview(
        FuselagePart fuselage,
        double ySign)
    {
        const int sampleSteps = 24;
        const int contourPts = 32;
        var originX = fuselage.Origin.X;
        var originY = ySign * fuselage.Origin.Y;
        var originZ = fuselage.Origin.Z;

        var xSet = new SortedSet<double>();
        var firstX = fuselage.Stations[0].XMm;
        var lastX = fuselage.Stations[^1].XMm;
        foreach (var st in fuselage.Stations)
        {
            xSet.Add(st.XMm);
        }

        if (lastX > firstX)
        {
            for (var i = 1; i < sampleSteps; i++)
            {
                xSet.Add(firstX + (lastX - firstX) * i / sampleSteps);
            }
        }

        var samples = new List<FuselageLongitudinalSample>(xSet.Count);
        foreach (var x in xSet)
        {
            var profile = CrossSectionGenerator.GenerateAtX(fuselage, x, contourPts);
            if (profile.OuterContour.Count == 0)
            {
                samples.Add(new FuselageLongitudinalSample(originX + x, originY, originY, originZ, originZ));
                continue;
            }

            var minY = double.PositiveInfinity;
            var maxY = double.NegativeInfinity;
            var minZ = double.PositiveInfinity;
            var maxZ = double.NegativeInfinity;
            foreach (var p in profile.OuterContour)
            {
                var ty = originY + ySign * p.X;
                var tz = originZ + p.Y;
                if (ty < minY) minY = ty;
                if (ty > maxY) maxY = ty;
                if (tz < minZ) minZ = tz;
                if (tz > maxZ) maxZ = tz;
            }

            samples.Add(new FuselageLongitudinalSample(originX + x, minY, maxY, minZ, maxZ));
        }

        var contours = new List<IReadOnlyList<Point2D>>(fuselage.Stations.Count);
        foreach (var st in fuselage.Stations)
        {
            var profile = CrossSectionGenerator.GenerateAtX(fuselage, st.XMm, contourPts);
            if (profile.OuterContour.Count >= 2)
            {
                contours.Add(profile.OuterContour.Select(p => new Point2D(originY + ySign * p.X, originZ + p.Y)).ToArray());
            }
        }

        return (samples, contours);
    }

    private static FuselageLongitudinalSample FindNearestSample(
        IReadOnlyList<FuselageLongitudinalSample> samples,
        double xMm)
    {
        var best = samples[0];
        var bestDist = Math.Abs(best.XMm - xMm);
        for (var i = 1; i < samples.Count; i++)
        {
            var dist = Math.Abs(samples[i].XMm - xMm);
            if (dist < bestDist)
            {
                best = samples[i];
                bestDist = dist;
            }
        }
        return best;
    }

    private static void DrawWingQuad(
        SKCanvas canvas,
        ViewportTransform transform,
        ViewPlane viewPlane,
        Point3D p0,
        Point3D p1,
        Point3D p2,
        Point3D p3,
        SKPaint? stroke,
        SKPaint? fill)
    {
        var q0 = ViewProjection.Project(p0, viewPlane);
        var q1 = ViewProjection.Project(p1, viewPlane);
        var q2 = ViewProjection.Project(p2, viewPlane);
        var q3 = ViewProjection.Project(p3, viewPlane);

        using var path = new SKPath();
        path.MoveTo(transform.ModelToScreen(q0.X, q0.Y));
        path.LineTo(transform.ModelToScreen(q1.X, q1.Y));
        path.LineTo(transform.ModelToScreen(q2.X, q2.Y));
        path.LineTo(transform.ModelToScreen(q3.X, q3.Y));
        path.Close();

        if (fill is not null)
        {
            canvas.DrawPath(path, fill);
        }

        if (stroke is not null)
        {
            canvas.DrawPath(path, stroke);
        }
    }

    private void DrawCustomParts(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        var customParts = vm.Project.Parts.OfType<CustomPart>().Where(p => p.Plane == viewPlane).ToArray();
        if (customParts.Length == 0)
        {
            return;
        }

        using var selectedPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 2f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var hoverHaloPaint = new SKPaint
        {
            Color = ColorHoverHighlight,
            StrokeWidth = 4f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var normalPaint = new SKPaint
        {
            Color = ColorCustomPart,
            StrokeWidth = 1.2f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };
        using var auxiliaryPaint = new SKPaint
        {
            Color = ColorAuxiliary,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = AuxiliaryDashEffect,
            IsAntialias = true
        };
        using var gripFillPaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Fill
        };
        using var gripBorderPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };

        foreach (var part in customParts)
        {
            var isSelected = vm.SelectedPart?.Id == part.Id;
            var isHovered = _hoveredCustomPartId == part.Id;
            var stroke = isSelected
                ? selectedPaint
                : part.IsAuxiliary ? auxiliaryPaint : normalPaint;

            foreach (var seg in part.Segments)
            {
                if (isHovered && !isSelected)
                {
                    DrawSegment2D(canvas, transform, seg, hoverHaloPaint);
                }

                DrawSegment2D(canvas, transform, seg, stroke);
            }

            if (isSelected)
            {
                foreach (var seg in part.Segments)
                {
                    DrawSquareGrip(canvas, transform.ModelToScreen(seg.StartPoint.X, seg.StartPoint.Y), gripFillPaint, gripBorderPaint);
                    DrawSquareGrip(canvas, transform.ModelToScreen(seg.EndPoint.X, seg.EndPoint.Y), gripFillPaint, gripBorderPaint);

                    if (seg is CubicBezierSegment2D bez)
                    {
                        DrawSquareGrip(canvas, transform.ModelToScreen(bez.P1.X, bez.P1.Y), gripFillPaint, gripBorderPaint);
                        DrawSquareGrip(canvas, transform.ModelToScreen(bez.P2.X, bez.P2.Y), gripFillPaint, gripBorderPaint);
                    }
                }
            }
        }
    }

    private static void DrawSquareGrip(SKCanvas canvas, SKPoint center, SKPaint fill, SKPaint border)
    {
        var rect = new SKRect(
            center.X - GripHalfSizeDip,
            center.Y - GripHalfSizeDip,
            center.X + GripHalfSizeDip,
            center.Y + GripHalfSizeDip);
        canvas.DrawRect(rect, fill);
        canvas.DrawRect(rect, border);
    }

    private void DrawOpenEndpointWarnings(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        if (vm.OpenEndpointWarnings.Count == 0)
        {
            return;
        }

        var planeSegmentIds = vm.Project.Parts
            .OfType<CustomPart>()
            .Where(p => p.Plane == viewPlane)
            .SelectMany(p => p.Segments)
            .Select(s => s.Id)
            .ToHashSet();

        if (planeSegmentIds.Count == 0)
        {
            return;
        }

        using var ringPaint = new SKPaint
        {
            Color = ColorWarning,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };

        foreach (var warning in vm.OpenEndpointWarnings)
        {
            if (!planeSegmentIds.Contains(warning.Endpoint.SegmentId))
            {
                continue;
            }

            if (ShouldSuppressWarningAtPoint(warning.Endpoint.Position))
            {
                continue;
            }

            var pt = transform.ModelToScreen(warning.Endpoint.Position.X, warning.Endpoint.Position.Y);
            canvas.DrawCircle(pt, 5f, ringPaint);
        }
    }

    private bool ShouldSuppressWarningAtPoint(Point2D modelPoint)
    {
        const double matchToleranceMm = 1e-3;

        if (_currentSnapResult is { Kind: not SnapKind.None } snap &&
            modelPoint.DistanceTo(snap.Point) <= matchToleranceMm)
        {
            return true;
        }

        if (_drawPoints.Count > 0)
        {
            foreach (var pt in _drawPoints)
            {
                if (modelPoint.DistanceTo(pt) <= matchToleranceMm)
                {
                    return true;
                }
            }

            if (_drawPreviewPoint is { } previewPt &&
                modelPoint.DistanceTo(previewPt) <= matchToleranceMm)
            {
                return true;
            }
        }

        return false;
    }

    private void DrawDrawingPreview(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        if (vm.ActiveTool == CadToolMode.Select || _drawPoints.Count == 0 || _drawPreviewPoint is not { } previewPt)
        {
            return;
        }

        using var previewPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 1.5f,
            Style = SKPaintStyle.Stroke,
            PathEffect = RubberBandDashEffect,
            IsAntialias = true
        };
        using var mirrorPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = MirrorWingDashEffect,
            IsAntialias = true
        };
        using var controlPolyPaint = new SKPaint
        {
            Color = ColorAuxiliary,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            PathEffect = StationDashEffect,
            IsAntialias = true
        };
        using var anchorFillPaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Fill
        };
        using var anchorBorderPaint = new SKPaint
        {
            Color = ColorSelectionPreview,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };

        Segment2D? previewSegment = null;
        string? dimensionLabel = null;
        SKPoint? dimensionLabelAnchor = null;
        var dimensionLabelColor = ColorSelectionPreview;
        var isShiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        switch (vm.ActiveTool)
        {
            case CadToolMode.DrawLine:
            {
                var p0 = _drawPoints[^1];
                if (TryResolveLineEndpoint(vm, p0, previewPt, isShiftDown, out var resolvedEnd, out var lineError) &&
                    p0.DistanceTo(resolvedEnd) > 1e-6)
                {
                    previewSegment = new LineSegment2D(p0, resolvedEnd);
                    var mid = p0.MidpointTo(resolvedEnd);
                    dimensionLabelAnchor = transform.ModelToScreen(mid.X, mid.Y);
                    dimensionLabel = _directDimensionInput.Length > 0
                        ? $"L = {_directDimensionInput}_ mm"
                        : string.Create(CultureInfo.InvariantCulture, $"L = {p0.DistanceTo(resolvedEnd):F1} mm");
                }
                else if (!string.IsNullOrEmpty(lineError))
                {
                    dimensionLabelAnchor = transform.ModelToScreen(previewPt.X, previewPt.Y);
                    dimensionLabel = _directDimensionInput.Length > 0
                        ? $"L = {_directDimensionInput}_ mm ({lineError})"
                        : lineError;
                    dimensionLabelColor = ColorWarning;
                }
                break;
            }
            case CadToolMode.DrawArc:
            {
                if (_drawPoints.Count == 1)
                {
                    if (_drawPoints[0].DistanceTo(previewPt) > 1e-6)
                    {
                        previewSegment = new LineSegment2D(_drawPoints[0], previewPt);
                        var mid = _drawPoints[0].MidpointTo(previewPt);
                        dimensionLabelAnchor = transform.ModelToScreen(mid.X, mid.Y);
                        dimensionLabel = string.Create(CultureInfo.InvariantCulture, $"弦 = {_drawPoints[0].DistanceTo(previewPt):F1} mm");
                    }
                }
                else if (_drawPoints.Count >= 2)
                {
                    if (TryResolveArcSegment(vm, _drawPoints[0], _drawPoints[1], previewPt, out var arc, out var arcError) &&
                        arc is not null)
                    {
                        previewSegment = arc;
                        var mid = arc.MidPoint;
                        dimensionLabelAnchor = transform.ModelToScreen(mid.X, mid.Y);
                        dimensionLabel = _directDimensionInput.Length > 0
                            ? $"R = {_directDimensionInput}_ mm"
                            : string.Create(CultureInfo.InvariantCulture, $"R = {arc.Radius:F1} mm");
                    }
                    else if (_drawPoints[0].DistanceTo(_drawPoints[1]) > 1e-6)
                    {
                        previewSegment = new LineSegment2D(_drawPoints[0], _drawPoints[1]);
                        if (!string.IsNullOrEmpty(arcError))
                        {
                            var mid = _drawPoints[0].MidpointTo(_drawPoints[1]);
                            dimensionLabelAnchor = transform.ModelToScreen(mid.X, mid.Y);
                            dimensionLabel = _directDimensionInput.Length > 0
                                ? $"R = {_directDimensionInput}_ mm ({arcError})"
                                : arcError;
                            dimensionLabelColor = ColorWarning;
                        }
                    }
                }
                break;
            }
            case CadToolMode.DrawBezier:
            {
                for (var i = 0; i < _drawPoints.Count - 1; i++)
                {
                    canvas.DrawLine(
                        transform.ModelToScreen(_drawPoints[i].X, _drawPoints[i].Y),
                        transform.ModelToScreen(_drawPoints[i + 1].X, _drawPoints[i + 1].Y),
                        controlPolyPaint);
                }
                canvas.DrawLine(
                    transform.ModelToScreen(_drawPoints[^1].X, _drawPoints[^1].Y),
                    transform.ModelToScreen(previewPt.X, previewPt.Y),
                    controlPolyPaint);

                if (_drawPoints.Count == 1)
                {
                    if (_drawPoints[0].DistanceTo(previewPt) > 1e-6)
                    {
                        previewSegment = new LineSegment2D(_drawPoints[0], previewPt);
                    }
                }
                else if (_drawPoints.Count == 2)
                {
                    previewSegment = new CubicBezierSegment2D(_drawPoints[0], _drawPoints[1], previewPt, previewPt);
                }
                else if (_drawPoints.Count >= 3)
                {
                    previewSegment = new CubicBezierSegment2D(_drawPoints[0], _drawPoints[1], _drawPoints[2], previewPt);
                }
                break;
            }
        }

        if (previewSegment is not null)
        {
            DrawSegment2D(canvas, transform, previewSegment, previewPaint);

            if (vm.SymmetryDrawEnabled && viewPlane != ViewPlane.SideXZ)
            {
                var mirrored = SnapEngine.MirrorSegmentsForView([previewSegment], viewPlane, symmetryAxis: 0.0);
                foreach (var mSeg in mirrored)
                {
                    DrawSegment2D(canvas, transform, mSeg, mirrorPaint);
                }
            }
        }

        foreach (var anchor in _drawPoints)
        {
            DrawSquareGrip(canvas, transform.ModelToScreen(anchor.X, anchor.Y), anchorFillPaint, anchorBorderPaint);
        }

        if (!string.IsNullOrEmpty(dimensionLabel) && dimensionLabelAnchor is { } labelPt)
        {
            DrawTextWithHalo(canvas, dimensionLabel, labelPt.X + 8f, labelPt.Y - 8f, dimensionLabelColor);
        }
    }

    private static void DrawSnapIndicator(SKCanvas canvas, ViewportTransform transform, SnapResult snap)
    {
        var screen = transform.ModelToScreen(snap.Point.X, snap.Point.Y);

        using var strokePaint = new SKPaint
        {
            Color = ColorSnapIndicator,
            StrokeWidth = 1.5f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = snap.Kind == SnapKind.Midpoint
        };
        using var dotPaint = new SKPaint
        {
            Color = ColorSnapIndicator,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        switch (snap.Kind)
        {
            case SnapKind.Endpoint:
                canvas.DrawRect(new SKRect(screen.X - 4f, screen.Y - 4f, screen.X + 4f, screen.Y + 4f), strokePaint);
                break;
            case SnapKind.Midpoint:
            {
                using var diamond = new SKPath();
                diamond.MoveTo(screen.X, screen.Y - 5f);
                diamond.LineTo(screen.X + 5f, screen.Y);
                diamond.LineTo(screen.X, screen.Y + 5f);
                diamond.LineTo(screen.X - 5f, screen.Y);
                diamond.Close();
                canvas.DrawPath(diamond, strokePaint);
                break;
            }
            case SnapKind.Grid:
                canvas.DrawCircle(screen, 1.5f, dotPaint);
                break;
        }
    }

    private static void DrawSegment2D(
        SKCanvas canvas,
        ViewportTransform transform,
        Segment2D segment,
        SKPaint stroke)
    {
        var points = segment.Tessellate(0.05);
        if (points.Count < 2)
        {
            return;
        }

        using var path = new SKPath();
        for (var i = 0; i < points.Count; i++)
        {
            var pt = transform.ModelToScreen(points[i].X, points[i].Y);
            if (i == 0)
            {
                path.MoveTo(pt);
            }
            else
            {
                path.LineTo(pt);
            }
        }

        canvas.DrawPath(path, stroke);
    }

    private static void DrawSectionPreview(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm)
    {
        var result = vm.CurrentSection;
        if (result is null || result.OuterContour.Count < 3)
        {
            return;
        }

        using var regionPath = new SKPath { FillType = SKPathFillType.EvenOdd };
        AppendContourToPath(regionPath, transform, result.OuterContour);
        if (result.IsHollow && result.InnerContour is { Count: >= 3 })
        {
            AppendContourToPath(regionPath, transform, result.InnerContour);
        }
        if (result.IsHollow && result.AdditionalInnerContours is { Count: > 0 } extraContours)
        {
            foreach (var extra in extraContours)
            {
                if (extra.Count >= 3)
                {
                    AppendContourToPath(regionPath, transform, extra);
                }
            }
        }

        using var hatchPaint = new SKPaint
        {
            Color = ColorAuxiliary,
            Style = SKPaintStyle.Fill,
            PathEffect = SectionHatchEffect,
            IsAntialias = true
        };
        canvas.Save();
        canvas.ClipPath(regionPath, SKClipOperation.Intersect, antialias: false);
        var hatchBounds = regionPath.Bounds;
        hatchBounds.Inflate(4f, 4f);
        canvas.DrawRect(hatchBounds, hatchPaint);
        canvas.Restore();

        using var solidOutlinePaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            StrokeWidth = 1.2f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = true
        };

        DrawContourPolyline(canvas, transform, result.OuterContour, solidOutlinePaint, fill: null);
        if (result.IsHollow && result.InnerContour is { Count: >= 3 })
        {
            DrawContourPolyline(canvas, transform, result.InnerContour, solidOutlinePaint, fill: null);
        }
        if (result.IsHollow && result.AdditionalInnerContours is { Count: > 0 } extraStrokes)
        {
            foreach (var extra in extraStrokes)
            {
                if (extra.Count >= 3)
                {
                    DrawContourPolyline(canvas, transform, extra, solidOutlinePaint, fill: null);
                }
            }
        }

        DrawSectionDimensions(canvas, transform, result.OuterContour);

        if (result.Warnings.Count > 0)
        {
            var y = 16f;
            foreach (var warning in result.Warnings.Take(2))
            {
                DrawTextWithHalo(canvas, $"! {warning}", 8f, y, ColorWarning);
                y += 15f;
            }
        }
    }

    private static void DrawSectionDimensions(
        SKCanvas canvas,
        ViewportTransform transform,
        IReadOnlyList<Point2D> outerContour)
    {
        var minY = outerContour.Min(p => p.X);
        var maxY = outerContour.Max(p => p.X);
        var minZ = outerContour.Min(p => p.Y);
        var maxZ = outerContour.Max(p => p.Y);

        var widthMm = maxY - minY;
        var heightMm = maxZ - minZ;

        var left = transform.ModelToScreenX(minY);
        var right = transform.ModelToScreenX(maxY);
        var top = transform.ModelToScreenY(maxZ);
        var bottom = transform.ModelToScreenY(minZ);

        using var dimLinePaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var tickFillPaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        // Width dimension below contour
        if (right - left >= 8f)
        {
            var dimY = bottom + 16f;
            canvas.DrawLine(left, bottom + 3f, left, dimY + 4f, dimLinePaint);
            canvas.DrawLine(right, bottom + 3f, right, dimY + 4f, dimLinePaint);
            canvas.DrawLine(left, dimY, right, dimY, dimLinePaint);

            DrawDimensionArrow(canvas, left, dimY, dx: 1f, dy: 0f, tickFillPaint);
            DrawDimensionArrow(canvas, right, dimY, dx: -1f, dy: 0f, tickFillPaint);

            var widthText = string.Create(CultureInfo.InvariantCulture, $"{widthMm:F1} mm");
            using var measurePaint = new SKPaint(UiFont12);
            var textWidth = measurePaint.MeasureText(widthText);
            DrawTextWithHalo(canvas, widthText, (left + right - textWidth) * 0.5f, dimY + 13f, ColorFuselageOutline);
        }

        // Height dimension to the right of contour
        if (bottom - top >= 8f)
        {
            var dimX = right + 16f;
            canvas.DrawLine(right + 3f, top, dimX + 4f, top, dimLinePaint);
            canvas.DrawLine(right + 3f, bottom, dimX + 4f, bottom, dimLinePaint);
            canvas.DrawLine(dimX, top, dimX, bottom, dimLinePaint);

            DrawDimensionArrow(canvas, dimX, top, dx: 0f, dy: 1f, tickFillPaint);
            DrawDimensionArrow(canvas, dimX, bottom, dx: 0f, dy: -1f, tickFillPaint);

            var heightText = string.Create(CultureInfo.InvariantCulture, $"{heightMm:F1} mm");
            DrawTextWithHalo(canvas, heightText, dimX + 5f, (top + bottom) * 0.5f + 4f, ColorFuselageOutline);
        }
    }

    private static void DrawDimensionArrow(SKCanvas canvas, float tipX, float tipY, float dx, float dy, SKPaint fill)
    {
        const float len = 5f;
        const float halfW = 2f;
        var baseX = tipX + dx * len;
        var baseY = tipY + dy * len;
        var px = -dy * halfW;
        var py = dx * halfW;

        using var path = new SKPath();
        path.MoveTo(tipX, tipY);
        path.LineTo(baseX + px, baseY + py);
        path.LineTo(baseX - px, baseY - py);
        path.Close();
        canvas.DrawPath(path, fill);
    }

    private static void AppendContourToPath(SKPath path, ViewportTransform transform, IReadOnlyList<Point2D> contour)
    {
        for (var i = 0; i < contour.Count; i++)
        {
            var pt = transform.ModelToScreen(contour[i].X, contour[i].Y);
            if (i == 0)
            {
                path.MoveTo(pt);
            }
            else
            {
                path.LineTo(pt);
            }
        }
        path.Close();
    }

    private static void DrawContourPolyline(
        SKCanvas canvas,
        ViewportTransform transform,
        IReadOnlyList<Point2D> contour,
        SKPaint? stroke,
        SKPaint? fill)
    {
        if (contour.Count < 2)
        {
            return;
        }

        using var path = new SKPath();
        AppendContourToPath(path, transform, contour);

        if (fill is not null)
        {
            canvas.DrawPath(path, fill);
        }

        if (stroke is not null)
        {
            canvas.DrawPath(path, stroke);
        }
    }

    private void DrawControlPoints(
        SKCanvas canvas,
        ViewportTransform transform,
        MainWindowViewModel vm,
        ViewPlane viewPlane)
    {
        using var normalFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var normalBorder = new SKPaint { Color = ColorFuselageOutline, StrokeWidth = 1f, Style = SKPaintStyle.Stroke, IsAntialias = false };
        using var hoverFill = new SKPaint { Color = ColorHoverHighlight, Style = SKPaintStyle.Fill };
        using var accentBorder = new SKPaint { Color = ColorSelectionPreview, StrokeWidth = 2f, Style = SKPaintStyle.Stroke, IsAntialias = false };

        foreach (var cp in vm.ControlPoints)
        {
            var projected = ViewProjection.Project(cp.Position, viewPlane);
            var screen = transform.ModelToScreen(projected.X, projected.Y);

            var isDragging = string.Equals(_draggingPointId, cp.Id, StringComparison.Ordinal);
            var isSelected = string.Equals(vm.SelectedControlPointId, cp.Id, StringComparison.Ordinal);
            var isHovered = string.Equals(_hoveredPointId, cp.Id, StringComparison.Ordinal);

            var fillPaint = isHovered && !(isDragging || isSelected) ? hoverFill : normalFill;
            var borderPaint = (isDragging || isSelected || isHovered) ? accentBorder : normalBorder;

            DrawSquareGrip(canvas, screen, fillPaint, borderPaint);

            if (isDragging || isSelected || isHovered)
            {
                DrawTextWithHalo(canvas, cp.Label, screen.X + 7f, screen.Y - 6f, ColorFuselageOutline);
            }
        }
    }

    private void DrawViewportCornerBadge(
        SKCanvas canvas,
        float heightDip,
        float dpiScaleX,
        float dpiScaleY,
        double gridStepMm)
    {
        const float axisLen = 20f;
        var ox = AlignToDevicePixel(Mode == CadViewportMode.SideXZ ? 14f + axisLen : 14f, dpiScaleX);
        var oy = AlignToDevicePixel(Mode is CadViewportMode.TopXY or CadViewportMode.SideXZ ? heightDip - 12f - axisLen : heightDip - 12f, dpiScaleY);

        using var axisPaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            StrokeWidth = 1f,
            Style = SKPaintStyle.Stroke,
            IsAntialias = false
        };
        using var arrowPaint = new SKPaint
        {
            Color = ColorFuselageOutline,
            Style = SKPaintStyle.Fill,
            IsAntialias = true
        };

        float gridLabelX;
        float gridLabelY = heightDip - 8f;

        switch (Mode)
        {
            case CadViewportMode.TopXY:
                // +Y right, +X down (nose up)
                canvas.DrawLine(ox, oy, ox + axisLen, oy, axisPaint);
                DrawDimensionArrow(canvas, ox + axisLen, oy, dx: -1f, dy: 0f, arrowPaint);
                DrawTextWithHalo(canvas, "Y", ox + axisLen + 3f, oy + 4f, ColorFuselageOutline);

                canvas.DrawLine(ox, oy, ox, oy + axisLen, axisPaint);
                DrawDimensionArrow(canvas, ox, oy + axisLen, dx: 0f, dy: -1f, arrowPaint);
                DrawTextWithHalo(canvas, "X", ox + 4f, oy + axisLen + 3f, ColorFuselageOutline);
                gridLabelX = ox + axisLen + 18f;
                break;

            case CadViewportMode.SideXZ:
                // +Z left (fin left), +X down (nose up)
                canvas.DrawLine(ox, oy, ox - axisLen, oy, axisPaint);
                DrawDimensionArrow(canvas, ox - axisLen, oy, dx: 1f, dy: 0f, arrowPaint);
                DrawTextWithHalo(canvas, "Z", ox - axisLen - 9f, oy + 4f, ColorFuselageOutline);

                canvas.DrawLine(ox, oy, ox, oy + axisLen, axisPaint);
                DrawDimensionArrow(canvas, ox, oy + axisLen, dx: 0f, dy: -1f, arrowPaint);
                DrawTextWithHalo(canvas, "X", ox + 4f, oy + axisLen + 3f, ColorFuselageOutline);
                gridLabelX = ox + 18f;
                break;

            default:
                // FrontYZ / Section: +Y right, +Z up
                canvas.DrawLine(ox, oy, ox + axisLen, oy, axisPaint);
                DrawDimensionArrow(canvas, ox + axisLen, oy, dx: -1f, dy: 0f, arrowPaint);
                DrawTextWithHalo(canvas, "Y", ox + axisLen + 3f, oy + 4f, ColorFuselageOutline);

                canvas.DrawLine(ox, oy, ox, oy - axisLen, axisPaint);
                DrawDimensionArrow(canvas, ox, oy - axisLen, dx: 0f, dy: 1f, arrowPaint);
                DrawTextWithHalo(canvas, "Z", ox - 3f, oy - axisLen - 3f, ColorFuselageOutline);
                gridLabelX = ox + axisLen + 18f;
                break;
        }

        var gridLabel = string.Create(CultureInfo.InvariantCulture, $"グリッド {gridStepMm:0.##} mm");
        DrawTextWithHalo(canvas, gridLabel, gridLabelX, gridLabelY, ColorFuselageOutline);
    }

    private static void DrawTextWithHalo(SKCanvas canvas, string text, float x, float y, SKColor textColor)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        using var haloPaint = new SKPaint
        {
            Color = SKColors.White,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 3f,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = false
        };
        using var fillPaint = new SKPaint
        {
            Color = textColor,
            Style = SKPaintStyle.Fill,
            IsAntialias = false
        };

        canvas.DrawText(text, x, y, UiFont12, haloPaint);
        canvas.DrawText(text, x, y, UiFont12, fillPaint);
    }

    private static (double MinorStepMm, int MajorMultiplier) ChooseGridStepMm(float scalePxPerMm)
    {
        (double Step, int MajorMult)[] candidates =
        [
            (1.0, 10),
            (2.0, 5),
            (5.0, 2),
            (10.0, 10),
            (20.0, 5),
            (50.0, 2),
            (100.0, 10),
            (200.0, 5),
            (500.0, 2)
        ];

        foreach (var candidate in candidates)
        {
            if (candidate.Step * scalePxPerMm >= 16.0)
            {
                return candidate;
            }
        }

        return (500.0, 2);
    }
}
