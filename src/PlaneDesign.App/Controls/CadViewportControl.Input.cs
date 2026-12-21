using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PlaneDesign.App.ViewModels;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;

namespace PlaneDesign.App.Controls;

public partial class CadViewportControl
{
    private void InitializeCanvasContextMenu()
    {
        var resetItem = new MenuItem { Header = "全体表示 (_Home)" };
        resetItem.Click += (_, _) => ResetView();

        _syncToggleMenuItem = new MenuItem
        {
            Header = "3ビュー連動ズーム/パン",
            IsCheckable = true,
            IsChecked = true
        };
        _syncToggleMenuItem.Click += (_, _) =>
        {
            var sync = GetEffectiveSyncContext();
            if (sync is not null && _syncToggleMenuItem is not null)
            {
                sync.IsSyncEnabled = _syncToggleMenuItem.IsChecked;
                IsViewSyncEnabled = _syncToggleMenuItem.IsChecked;
            }
        };

        _fillToggleMenuItem = new MenuItem
        {
            Header = "サーフェス塗りつぶし表示",
            IsCheckable = true,
            IsChecked = ShowSurfaceFill
        };
        _fillToggleMenuItem.Click += (_, _) =>
        {
            if (_fillToggleMenuItem is not null)
            {
                ShowSurfaceFill = _fillToggleMenuItem.IsChecked;
            }
        };

        var menu = new ContextMenu();
        menu.Items.Add(resetItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(_syncToggleMenuItem);
        menu.Items.Add(_fillToggleMenuItem);

        SkCanvas.ContextMenu = menu;
        SkCanvas.ContextMenuOpening += SkCanvas_ContextMenuOpening;
    }

    private void SkCanvas_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_suppressNextContextMenu || _drawPoints.Count > 0 || _draggingPointId is not null || _isPanning)
        {
            _suppressNextContextMenu = false;
            e.Handled = true;
            return;
        }

        if (_syncToggleMenuItem is not null)
        {
            var isOrtho = Mode != CadViewportMode.Section;
            _syncToggleMenuItem.IsEnabled = isOrtho;
            var sync = GetEffectiveSyncContext();
            _syncToggleMenuItem.IsChecked = isOrtho && IsViewSyncEnabled && (sync?.IsSyncEnabled ?? false);
        }

        if (_fillToggleMenuItem is not null)
        {
            _fillToggleMenuItem.IsEnabled = Mode != CadViewportMode.Section;
            _fillToggleMenuItem.IsChecked = ShowSurfaceFill;
        }
    }

    private EditableControlPoint? HitTestControlPoint(Point mouseDip, ViewportTransform transform, ViewPlane viewPlane)
    {
        if (ViewModel is null)
        {
            return null;
        }

        EditableControlPoint? best = null;
        var bestDistSq = HandleHitRadiusDip * HandleHitRadiusDip;

        foreach (var cp in ViewModel.ControlPoints)
        {
            var proj = ViewProjection.Project(cp.Position, viewPlane);
            var screen = transform.ModelToScreen(proj.X, proj.Y);
            var dx = (float)mouseDip.X - screen.X;
            var dy = (float)mouseDip.Y - screen.Y;
            var distSq = dx * dx + dy * dy;
            if (distSq <= bestDistSq)
            {
                bestDistSq = distSq;
                best = cp;
            }
        }

        return best;
    }

    private CustomPart? HitTestCustomPart(Point mouseDip, ViewportTransform transform, ViewPlane viewPlane)
    {
        if (ViewModel is null)
        {
            return null;
        }

        CustomPart? bestPart = null;
        var bestDistSq = SegmentHitRadiusDip * SegmentHitRadiusDip;
        var px = (float)mouseDip.X;
        var py = (float)mouseDip.Y;

        foreach (var part in ViewModel.Project.Parts.OfType<CustomPart>())
        {
            if (part.Plane != viewPlane)
            {
                continue;
            }

            foreach (var seg in part.Segments)
            {
                var pts = seg.Tessellate(0.05);
                if (pts.Count < 2)
                {
                    continue;
                }

                var prev = transform.ModelToScreen(pts[0].X, pts[0].Y);
                for (var i = 1; i < pts.Count; i++)
                {
                    var curr = transform.ModelToScreen(pts[i].X, pts[i].Y);
                    var distSq = PointToSegmentDistanceSq(px, py, prev.X, prev.Y, curr.X, curr.Y);
                    if (distSq <= bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestPart = part;
                    }
                    prev = curr;
                }
            }
        }

        return bestPart;
    }

    private static float PointToSegmentDistanceSq(float px, float py, float ax, float ay, float bx, float by)
    {
        var abx = bx - ax;
        var aby = by - ay;
        var lenSq = abx * abx + aby * aby;
        if (lenSq <= 1e-6f)
        {
            var dx = px - ax;
            var dy = py - ay;
            return dx * dx + dy * dy;
        }

        var t = Math.Clamp(((px - ax) * abx + (py - ay) * aby) / lenSq, 0f, 1f);
        var projX = ax + t * abx;
        var projY = ay + t * aby;
        var dpx = px - projX;
        var dpy = py - projY;
        return dpx * dpx + dpy * dpy;
    }

    private static IReadOnlyList<Segment2D> GetExistingSegmentsForPlane(MainWindowViewModel vm, ViewPlane viewPlane) =>
        vm.Project.Parts
            .OfType<CustomPart>()
            .Where(p => p.Plane == viewPlane)
            .SelectMany(p => p.Segments)
            .ToArray();

    private static SnapResult SnapModelPoint(
        MainWindowViewModel vm,
        Point2D modelPt,
        float scalePxPerMm,
        IReadOnlyList<Segment2D> existingSegments)
    {
        var effectiveOptions = vm.SnapOptions with
        {
            SnapRadiusMm = Math.Max(vm.SnapOptions.SnapRadiusMm, 10.0 / Math.Max(scalePxPerMm, 0.05))
        };
        return SnapEngine.SnapPoint(modelPt, effectiveOptions, existingSegments);
    }

    private static bool TryCreateArcFromThreePoints(
        Point2D pStart,
        Point2D pEnd,
        Point2D pThrough,
        out ArcSegment2D? arc)
    {
        arc = null;

        var bx = pThrough.X - pStart.X;
        var by = pThrough.Y - pStart.Y;
        var cx = pEnd.X - pStart.X;
        var cy = pEnd.Y - pStart.Y;

        var lenAB = Math.Sqrt(bx * bx + by * by);
        var lenAC = Math.Sqrt(cx * cx + cy * cy);
        var lenBC = pThrough.DistanceTo(pEnd);
        var maxEdge = Math.Max(lenAB, Math.Max(lenAC, lenBC));
        if (maxEdge <= 1e-6 || lenAB <= 1e-6 || lenAC <= 1e-6 || lenBC <= 1e-6)
        {
            return false;
        }

        var cross = bx * cy - by * cx;
        var d = 2.0 * cross;
        if (Math.Abs(cross) <= 1e-6 * maxEdge * maxEdge)
        {
            return false;
        }

        var bSq = bx * bx + by * by;
        var cSq = cx * cx + cy * cy;

        var ux = (bSq * cy - cSq * by) / d;
        var uy = (bx * cSq - cx * bSq) / d;

        var center = new Point2D(pStart.X + ux, pStart.Y + uy);
        var radius = Math.Sqrt(ux * ux + uy * uy);
        if (!double.IsFinite(radius) || radius <= 1e-6 || radius > 1e7)
        {
            return false;
        }

        var startAngle = Math.Atan2(pStart.Y - center.Y, pStart.X - center.X);
        var throughAngle = Math.Atan2(pThrough.Y - center.Y, pThrough.X - center.X);
        var endAngle = Math.Atan2(pEnd.Y - center.Y, pEnd.X - center.X);

        const double twoPi = 2.0 * Math.PI;
        var dThrough = PositiveMod(throughAngle - startAngle, twoPi);
        var dEnd = PositiveMod(endAngle - startAngle, twoPi);
        if (dEnd <= 1e-9 || dEnd >= twoPi - 1e-9)
        {
            return false;
        }

        var sweep = dThrough < dEnd ? dEnd : dEnd - twoPi;
        if (Math.Abs(sweep) <= 1e-6 || Math.Abs(sweep) > twoPi + 1e-9)
        {
            return false;
        }

        arc = new ArcSegment2D(center, radius, startAngle, sweep);
        arc.Validate();
        return true;
    }

    private static double PositiveMod(double value, double modulus)
    {
        var result = value % modulus;
        if (result < 0.0)
        {
            result += modulus;
        }

        return result >= modulus ? 0.0 : result;
    }

    private void ReleaseMouseCaptureIntentionally()
    {
        if (!SkCanvas.IsMouseCaptured)
        {
            return;
        }

        _isReleasingCaptureIntentionally = true;
        try
        {
            SkCanvas.ReleaseMouseCapture();
        }
        finally
        {
            _isReleasingCaptureIntentionally = false;
        }
    }

    private void UpdateHoverCursor()
    {
        if (_isPanning || Keyboard.IsKeyDown(Key.Space))
        {
            SkCanvas.Cursor = Cursors.SizeAll;
            return;
        }

        if (ViewModel?.ActiveTool == CadToolMode.Select)
        {
            if (_hoveredPointId is not null)
            {
                SkCanvas.Cursor = Cursors.SizeAll;
                return;
            }

            if (_hoveredCustomPartId is not null)
            {
                SkCanvas.Cursor = Cursors.Hand;
                return;
            }
        }

        SkCanvas.Cursor = Cursors.Cross;
    }

    private void CancelAllInteractions(bool notifyRedraw = true)
    {
        var wasDragging = _draggingPointId is not null;
        var wasDrawing = _drawPoints.Count > 0 || _drawPreviewPoint.HasValue || _directDimensionInput.Length > 0;
        var wasPanning = _isPanning;
        var hadSnap = _currentSnapResult is not null;

        _draggingPointId = null;
        _isDragThresholdExceeded = false;
        _isPanning = false;
        _drawPoints.Clear();
        _drawPreviewPoint = null;
        _currentSnapResult = null;
        _directDimensionInput = string.Empty;

        ReleaseMouseCaptureIntentionally();

        if (wasDragging)
        {
            ViewModel?.CancelPendingDrag();
        }

        if (wasDragging || wasDrawing || wasPanning || hadSnap)
        {
            UpdateHoverCursor();
            ViewModel?.SetConstraintHint(null);
            if (notifyRedraw)
            {
                Redraw();
            }
        }
    }

    private void FinishDrawingStroke(bool notifyRedraw = true)
    {
        if (_drawPoints.Count == 0 && !_drawPreviewPoint.HasValue && _directDimensionInput.Length == 0)
        {
            return;
        }

        _drawPoints.Clear();
        _drawPreviewPoint = null;
        _currentSnapResult = null;
        _directDimensionInput = string.Empty;

        if (ViewModel is not null && TryGetViewPlane() is { } viewPlane)
        {
            var idleHint = ViewModel.ActiveTool switch
            {
                CadToolMode.DrawLine => "直線: 始点をクリック",
                CadToolMode.DrawArc => "円弧: 始点をクリック",
                CadToolMode.DrawBezier => "ベジェ: 始点をクリック",
                _ => null
            };
            ViewModel.SetConstraintHint(idleHint is not null ? viewPlane : null, idleHint);
        }

        if (notifyRedraw)
        {
            Redraw();
        }
    }

    private void ActivateViewport()
    {
        if (ViewModel is null)
        {
            return;
        }

        var key = string.IsNullOrEmpty(ViewportKey) ? Mode.ToString() : ViewportKey;
        ViewModel.ActiveViewportKey = key;
        SkCanvas.Focus();
    }

    private void BeginPanning(Point mouseDip, MouseButton button)
    {
        _isPanning = true;
        _panButton = button;
        _lastPanMouseDip = mouseDip;
        SkCanvas.Cursor = Cursors.SizeAll;
        SkCanvas.CaptureMouse();
    }

    private void SkCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || _draggingPointId is not null)
        {
            return;
        }

        ActivateViewport();

        if (e.ClickCount == 2)
        {
            ResetView();
            e.Handled = true;
            return;
        }

        BeginPanning(e.GetPosition(SkCanvas), MouseButton.Middle);
        e.Handled = true;
    }

    private void SkCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle || !_isPanning || _panButton != MouseButton.Middle)
        {
            return;
        }

        _isPanning = false;
        ReleaseMouseCaptureIntentionally();
        UpdateHoverCursor();
        e.Handled = true;
    }

    private void SkCanvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_drawPoints.Count > 0 || _drawPreviewPoint.HasValue)
        {
            _suppressNextContextMenu = true;
            FinishDrawingStroke();
            e.Handled = true;
        }
    }

    private void SkCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel is null || _isPanning)
        {
            return;
        }

        ActivateViewport();

        if (Keyboard.IsKeyDown(Key.Space) && _draggingPointId is null)
        {
            BeginPanning(e.GetPosition(SkCanvas), MouseButton.Left);
            e.Handled = true;
            return;
        }

        if (TryGetViewPlane() is not { } viewPlane)
        {
            return;
        }

        var pos = e.GetPosition(SkCanvas);
        var transform = ComputeTransform((float)SkCanvas.ActualWidth, (float)SkCanvas.ActualHeight);
        var modelPt = transform.ScreenToModel((float)pos.X, (float)pos.Y);

        if (ViewModel.ActiveTool == CadToolMode.Select)
        {
            var hitPoint = HitTestControlPoint(pos, transform, viewPlane);
            if (hitPoint is not null)
            {
                var proj = ViewProjection.Project(hitPoint.Position, viewPlane);
                _draggingPointId = hitPoint.Id;
                _isDragThresholdExceeded = false;
                _dragStartMouseDip = pos;
                _dragGrabOffsetModel = new Point2D(proj.X - modelPt.X, proj.Y - modelPt.Y);
                _dragOriginModelPos = proj;

                ViewModel.SelectedControlPointId = hitPoint.Id;
                ViewModel.SetConstraintHint(viewPlane, hitPoint.Label);
                SkCanvas.CaptureMouse();
                Redraw();
                return;
            }

            var hitPart = HitTestCustomPart(pos, transform, viewPlane);
            if (hitPart is not null)
            {
                ViewModel.SelectedControlPointId = null;
                ViewModel.SelectedPart = hitPart;
                Redraw();
                return;
            }

            ViewModel.SelectedControlPointId = null;
            if (ViewModel.SelectedPart is CustomPart)
            {
                ViewModel.SelectedPart = null;
            }
            Redraw();
            return;
        }

        var existingSegments = GetExistingSegmentsForPlane(ViewModel, viewPlane);
        var snap = SnapModelPoint(ViewModel, modelPt, transform.Scale, existingSegments);
        _currentSnapResult = snap;
        var pt = snap.Point;
        ViewModel.UpdateCursorCoordinates(viewPlane, pt);

        switch (ViewModel.ActiveTool)
        {
            case CadToolMode.DrawLine:
                if (_drawPoints.Count == 0)
                {
                    _directDimensionInput = string.Empty;
                    _drawPoints.Add(pt);
                    _drawPreviewPoint = pt;
                    ViewModel.SetConstraintHint(viewPlane, "直線: 次の点をクリック、または長さ(mm)を入力してEnter (右クリックで終了)");
                }
                else
                {
                    CommitLinePoint(viewPlane, pt, clearDirectInput: true);
                }
                break;

            case CadToolMode.DrawArc:
                if (_drawPoints.Count == 0)
                {
                    _directDimensionInput = string.Empty;
                    _drawPoints.Add(pt);
                    _drawPreviewPoint = pt;
                    ViewModel.SetConstraintHint(viewPlane, "円弧 (1/3): 終点をクリック");
                }
                else if (_drawPoints.Count == 1)
                {
                    if (_drawPoints[0].DistanceTo(pt) > 1e-6)
                    {
                        _directDimensionInput = string.Empty;
                        _drawPoints.Add(pt);
                        _drawPreviewPoint = pt;
                        ViewModel.SetConstraintHint(viewPlane, "円弧 (2/3): 通過点をクリック、または半径(mm)を入力してEnter");
                    }
                }
                else
                {
                    CommitArcWithReference(viewPlane, pt, clearDirectInput: true);
                }
                break;

            case CadToolMode.DrawBezier:
                _drawPoints.Add(pt);
                _drawPreviewPoint = pt;
                if (_drawPoints.Count == 1)
                {
                    ViewModel.SetConstraintHint(viewPlane, "ベジェ (1/4): 制御点1をクリック");
                }
                else if (_drawPoints.Count == 2)
                {
                    ViewModel.SetConstraintHint(viewPlane, "ベジェ (2/4): 制御点2をクリック");
                }
                else if (_drawPoints.Count == 3)
                {
                    ViewModel.SetConstraintHint(viewPlane, "ベジェ (3/4): 終点をクリック");
                }
                else
                {
                    var bez = new CubicBezierSegment2D(_drawPoints[0], _drawPoints[1], _drawPoints[2], _drawPoints[3]);
                    var polyLen = bez.P0.DistanceTo(bez.P1) + bez.P1.DistanceTo(bez.P2) + bez.P2.DistanceTo(bez.P3);
                    var added = true;
                    var hasOpenLoopWarning = false;
                    if (polyLen > 1e-6)
                    {
                        added = TryAddDrawnSegment(viewPlane, bez, out hasOpenLoopWarning);
                    }

                    if (added)
                    {
                        _drawPoints.Clear();
                        _drawPreviewPoint = null;
                        var hint = hasOpenLoopWarning
                            ? "ベジェ: 始点をクリック (未閉合・継続作図中)"
                            : "ベジェ: 始点をクリック";
                        ViewModel.SetConstraintHint(viewPlane, hint);
                    }
                }
                break;
        }

        Redraw();
    }

    private bool TryAddDrawnSegment(ViewPlane viewPlane, Segment2D segment, out bool hasOpenLoopWarning)
    {
        hasOpenLoopWarning = false;
        if (ViewModel is null)
        {
            return false;
        }

        try
        {
            ViewModel.AddSegmentToSelectedOrNewCustomPart(viewPlane, segment);
            hasOpenLoopWarning = ViewModel.StatusConstraintText.StartsWith("警告:", StringComparison.Ordinal);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            HandleDrawSegmentError(viewPlane, ex);
            return false;
        }
    }

    private void HandleDrawSegmentError(ViewPlane viewPlane, Exception ex)
    {
        _drawPoints.Clear();
        _drawPreviewPoint = null;
        _currentSnapResult = null;
        _directDimensionInput = string.Empty;
        ViewModel?.SetConstraintHint(viewPlane, $"作図エラー: {ex.Message}");
    }

    private bool TryGetEffectiveDimensionMm(MainWindowViewModel vm, out double dimensionMm, out bool hasSpecifiedText)
    {
        dimensionMm = 0.0;
        if (_directDimensionInput.Length > 0)
        {
            hasSpecifiedText = true;
            return double.TryParse(_directDimensionInput, NumberStyles.Float, CultureInfo.InvariantCulture, out dimensionMm)
                   && double.IsFinite(dimensionMm)
                   && dimensionMm > 1e-6;
        }

        if (!string.IsNullOrWhiteSpace(vm.DrawDimensionInputText))
        {
            hasSpecifiedText = true;
            return vm.TryGetDrawDimensionMm(out dimensionMm);
        }

        hasSpecifiedText = false;
        return false;
    }

    private bool TryResolveLineEndpoint(
        MainWindowViewModel vm,
        Point2D start,
        Point2D rawTarget,
        bool constrainOrtho,
        out Point2D resolvedEnd,
        out string? errorMessage)
    {
        errorMessage = null;
        if (TryGetEffectiveDimensionMm(vm, out var lengthMm, out var hasSpecifiedText))
        {
            return DrawingGeometryHelper.TryComputeEndpointAtLength(
                start,
                rawTarget,
                lengthMm,
                constrainOrtho,
                out resolvedEnd,
                out errorMessage);
        }

        if (hasSpecifiedText)
        {
            resolvedEnd = start;
            errorMessage = "長さは 0 より大きい数値を入力してください";
            return false;
        }

        if (constrainOrtho)
        {
            var dx = Math.Abs(rawTarget.X - start.X);
            var dy = Math.Abs(rawTarget.Y - start.Y);
            resolvedEnd = dx >= dy
                ? new Point2D(rawTarget.X, start.Y)
                : new Point2D(start.X, rawTarget.Y);
            return true;
        }

        resolvedEnd = rawTarget;
        return true;
    }

    private bool TryResolveArcSegment(
        MainWindowViewModel vm,
        Point2D start,
        Point2D end,
        Point2D referencePoint,
        out ArcSegment2D? arc,
        out string? errorMessage)
    {
        arc = null;
        errorMessage = null;

        if (TryGetEffectiveDimensionMm(vm, out var radiusMm, out var hasSpecifiedText))
        {
            return DrawingGeometryHelper.TryCreateArcFromEndpointsAndRadius(
                start,
                end,
                referencePoint,
                radiusMm,
                out arc,
                out errorMessage);
        }

        if (hasSpecifiedText)
        {
            errorMessage = "半径は 0 より大きい数値を入力してください";
            return false;
        }

        if (TryCreateArcFromThreePoints(start, end, referencePoint, out arc) && arc is not null)
        {
            return true;
        }

        errorMessage = "同一直線上でない通過点をクリック";
        return false;
    }

    private void CommitLinePoint(ViewPlane viewPlane, Point2D rawTarget, bool clearDirectInput)
    {
        if (ViewModel is null || _drawPoints.Count == 0)
        {
            return;
        }

        var p0 = _drawPoints[^1];
        var isShiftDown = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        if (!TryResolveLineEndpoint(ViewModel, p0, rawTarget, isShiftDown, out var endPt, out var errorMessage))
        {
            ViewModel.SetConstraintHint(viewPlane, $"直線: {errorMessage}");
            return;
        }

        var added = true;
        var hasOpenLoopWarning = false;
        if (p0.DistanceTo(endPt) > 1e-6)
        {
            added = TryAddDrawnSegment(viewPlane, new LineSegment2D(p0, endPt), out hasOpenLoopWarning);
        }

        if (added)
        {
            if (clearDirectInput)
            {
                _directDimensionInput = string.Empty;
            }

            _drawPoints.Clear();
            _drawPoints.Add(endPt);
            _drawPreviewPoint = endPt;
            var hint = hasOpenLoopWarning
                ? "直線: 次の点をクリック (未閉合・継続作図中)"
                : "直線: 次の点をクリック、または長さ(mm)を入力してEnter (右クリックで終了)";
            ViewModel.SetConstraintHint(viewPlane, hint);
        }
    }

    private void CommitArcWithReference(ViewPlane viewPlane, Point2D referencePoint, bool clearDirectInput)
    {
        if (ViewModel is null || _drawPoints.Count < 2)
        {
            return;
        }

        try
        {
            if (TryResolveArcSegment(ViewModel, _drawPoints[0], _drawPoints[1], referencePoint, out var arc, out var errorMessage) &&
                arc is not null)
            {
                if (TryAddDrawnSegment(viewPlane, arc, out var hasOpenLoopWarning))
                {
                    if (clearDirectInput)
                    {
                        _directDimensionInput = string.Empty;
                    }

                    _drawPoints.Clear();
                    _drawPreviewPoint = null;
                    var hint = hasOpenLoopWarning
                        ? "円弧: 始点をクリック (未閉合・継続作図中)"
                        : "円弧: 始点をクリック";
                    ViewModel.SetConstraintHint(viewPlane, hint);
                }
            }
            else if (!string.IsNullOrEmpty(errorMessage))
            {
                ViewModel.SetConstraintHint(viewPlane, $"円弧: {errorMessage}");
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            HandleDrawSegmentError(viewPlane, ex);
        }
    }

    private bool IsAcceptingDirectDimensionInput() =>
        ViewModel is not null &&
        ((ViewModel.ActiveTool == CadToolMode.DrawLine && _drawPoints.Count > 0) ||
         (ViewModel.ActiveTool == CadToolMode.DrawArc && _drawPoints.Count == 2));

    private bool TryHandleDirectDimensionKey(Key key)
    {
        if (!IsAcceptingDirectDimensionInput() || (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            return false;
        }

        char? ch = key switch
        {
            >= Key.D0 and <= Key.D9 => (char)('0' + (key - Key.D0)),
            >= Key.NumPad0 and <= Key.NumPad9 => (char)('0' + (key - Key.NumPad0)),
            Key.OemPeriod or Key.Decimal => '.',
            _ => null
        };

        if (ch is { } digit)
        {
            if (digit == '.' && _directDimensionInput.Contains('.'))
            {
                return true;
            }

            if (_directDimensionInput.Length < 12)
            {
                _directDimensionInput += digit;
            }

            UpdateDirectDimensionHint();
            Redraw();
            return true;
        }

        if (key == Key.Back && _directDimensionInput.Length > 0)
        {
            _directDimensionInput = _directDimensionInput[..^1];
            UpdateDirectDimensionHint();
            Redraw();
            return true;
        }

        return false;
    }

    private void UpdateDirectDimensionHint()
    {
        if (ViewModel is null || TryGetViewPlane() is not { } viewPlane)
        {
            return;
        }

        if (ViewModel.ActiveTool == CadToolMode.DrawLine)
        {
            var hint = _directDimensionInput.Length > 0
                ? $"直線: 長さ入力 = {_directDimensionInput} mm (Enterで確定, Escでクリア)"
                : "直線: 次の点をクリック、または長さ(mm)を入力してEnter (右クリックで終了)";
            ViewModel.SetConstraintHint(viewPlane, hint);
        }
        else if (ViewModel.ActiveTool == CadToolMode.DrawArc)
        {
            var hint = _directDimensionInput.Length > 0
                ? $"円弧: 半径入力 = {_directDimensionInput} mm (Enterで確定, Escでクリア)"
                : "円弧 (2/3): 通過点をクリック、または半径(mm)を入力してEnter";
            ViewModel.SetConstraintHint(viewPlane, hint);
        }
    }

    private void SkCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        var pos = e.GetPosition(SkCanvas);
        var transform = ComputeTransform((float)SkCanvas.ActualWidth, (float)SkCanvas.ActualHeight);

        var panButtonPressed = (_panButton == MouseButton.Middle && e.MiddleButton == MouseButtonState.Pressed) ||
                               (_panButton == MouseButton.Left && e.LeftButton == MouseButtonState.Pressed);
        if (_isPanning && panButtonPressed)
        {
            var dx = pos.X - _lastPanMouseDip.X;
            var dy = pos.Y - _lastPanMouseDip.Y;
            var (deltaU, deltaV) = transform.ScreenPanDeltaToModelDelta(dx, dy);

            if (TryGetActiveSync(out var sync, out var syncPlane))
            {
                var (curU, curV) = sync.GetPanForPlane(syncPlane);
                sync.SetZoomAndPanForPlane(syncPlane, sync.ZoomFactor, curU + deltaU, curV + deltaV, source: this);
            }
            else
            {
                _panOffsetU += deltaU;
                _panOffsetV += deltaV;
            }

            _lastPanMouseDip = pos;
            Redraw();
            return;
        }

        if (ViewModel is null || TryGetViewPlane() is not { } viewPlane)
        {
            return;
        }

        var modelPt = transform.ScreenToModel((float)pos.X, (float)pos.Y);

        if (ViewModel.ActiveTool != CadToolMode.Select)
        {
            var existingSegments = GetExistingSegmentsForPlane(ViewModel, viewPlane);
            var snap = SnapModelPoint(ViewModel, modelPt, transform.Scale, existingSegments);
            _currentSnapResult = snap;
            _drawPreviewPoint = snap.Point;
            ViewModel.UpdateCursorCoordinates(viewPlane, snap.Point);
            UpdateHoverCursor();
            Redraw();
            return;
        }

        _drawPreviewPoint = null;

        if (_draggingPointId is not null && e.LeftButton == MouseButtonState.Pressed)
        {
            if (!ViewModel.ControlPoints.Any(cp => string.Equals(cp.Id, _draggingPointId, StringComparison.Ordinal)))
            {
                CancelAllInteractions();
                return;
            }

            if (!_isDragThresholdExceeded)
            {
                if (Math.Abs(pos.X - _dragStartMouseDip.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(pos.Y - _dragStartMouseDip.Y) < SystemParameters.MinimumVerticalDragDistance)
                {
                    return;
                }

                _isDragThresholdExceeded = true;
            }

            var rawTarget = new Point2D(
                modelPt.X + _dragGrabOffsetModel.X,
                modelPt.Y + _dragGrabOffsetModel.Y);

            var existingSegments = GetExistingSegmentsForPlane(ViewModel, viewPlane);
            var snap = SnapModelPoint(ViewModel, rawTarget, transform.Scale, existingSegments);
            _currentSnapResult = snap;
            var target = snap.Point;

            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                var dx = Math.Abs(target.X - _dragOriginModelPos.X);
                var dy = Math.Abs(target.Y - _dragOriginModelPos.Y);
                target = dx >= dy
                    ? new Point2D(target.X, _dragOriginModelPos.Y)
                    : new Point2D(_dragOriginModelPos.X, target.Y);
            }

            ViewModel.UpdateCursorCoordinates(viewPlane, target);
            ViewModel.PreviewDragControlPoint(viewPlane, _draggingPointId, target);
            return;
        }

        _currentSnapResult = null;
        ViewModel.UpdateCursorCoordinates(viewPlane, modelPt);

        var hitPoint = HitTestControlPoint(pos, transform, viewPlane);
        var nextHoverPoint = hitPoint?.Id;
        var nextHoverPart = nextHoverPoint is null
            ? HitTestCustomPart(pos, transform, viewPlane)?.Id
            : null;

        if (!string.Equals(_hoveredPointId, nextHoverPoint, StringComparison.Ordinal) ||
            _hoveredCustomPartId != nextHoverPart)
        {
            _hoveredPointId = nextHoverPoint;
            _hoveredCustomPartId = nextHoverPart;
            UpdateHoverCursor();
            Redraw();
        }
        else
        {
            UpdateHoverCursor();
        }
    }

    private void SkCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning && _panButton == MouseButton.Left)
        {
            _isPanning = false;
            ReleaseMouseCaptureIntentionally();
            UpdateHoverCursor();
            e.Handled = true;
            return;
        }

        if (_draggingPointId is null)
        {
            return;
        }

        var committed = _isDragThresholdExceeded;
        _draggingPointId = null;
        _isDragThresholdExceeded = false;
        _currentSnapResult = null;
        ReleaseMouseCaptureIntentionally();

        if (committed)
        {
            ViewModel?.CommitPendingDrag();
        }
        else
        {
            ViewModel?.CancelPendingDrag();
        }

        ViewModel?.SetConstraintHint(null);
        UpdateHoverCursor();
        Redraw();
    }

    private void SkCanvas_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isReleasingCaptureIntentionally)
        {
            return;
        }

        CancelAllInteractions();
    }

    private void UserControl_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TryHandleDirectDimensionKey(e.Key))
        {
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.LeftShift:
            case Key.RightShift:
                if (ViewModel?.ActiveTool == CadToolMode.DrawLine && _drawPoints.Count > 0)
                {
                    Redraw();
                }
                break;

            case Key.Space:
                if (_draggingPointId is null && !_isPanning)
                {
                    SkCanvas.Cursor = Cursors.SizeAll;
                }
                break;

            case Key.Home:
                ResetView();
                e.Handled = true;
                break;

            case Key.Enter:
                if (ViewModel is not null && TryGetViewPlane() is { } enterPlane)
                {
                    if (ViewModel.ActiveTool == CadToolMode.DrawLine && _drawPoints.Count > 0)
                    {
                        if (TryGetEffectiveDimensionMm(ViewModel, out _, out var hasSpecifiedText) || hasSpecifiedText)
                        {
                            var refPt = _drawPreviewPoint ?? _drawPoints[^1];
                            CommitLinePoint(enterPlane, refPt, clearDirectInput: true);
                            Redraw();
                        }
                        else
                        {
                            FinishDrawingStroke();
                        }

                        e.Handled = true;
                    }
                    else if (ViewModel.ActiveTool == CadToolMode.DrawArc && _drawPoints.Count == 2)
                    {
                        if (TryGetEffectiveDimensionMm(ViewModel, out _, out var hasSpecifiedText) || hasSpecifiedText)
                        {
                            var refPt = _drawPreviewPoint ?? _drawPoints[1];
                            CommitArcWithReference(enterPlane, refPt, clearDirectInput: true);
                            Redraw();
                            e.Handled = true;
                        }
                    }
                }
                break;

            case Key.Escape:
                if (_draggingPointId is not null || _isPanning)
                {
                    CancelAllInteractions();
                    e.Handled = true;
                }
                else if (_directDimensionInput.Length > 0)
                {
                    _directDimensionInput = string.Empty;
                    UpdateDirectDimensionHint();
                    Redraw();
                    e.Handled = true;
                }
                else if (_drawPoints.Count > 0)
                {
                    // Stage 1 Esc: cancel active drawing points while keeping current tool
                    FinishDrawingStroke();
                    e.Handled = true;
                }
                else if (ViewModel is not null && ViewModel.ActiveTool != CadToolMode.Select)
                {
                    // Stage 2 Esc: return to Select tool
                    ViewModel.ActiveTool = CadToolMode.Select;
                    ViewModel.SetConstraintHint(null);
                    e.Handled = true;
                }
                break;
        }
    }

    private void UserControl_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && !_isPanning)
        {
            UpdateHoverCursor();
        }
        else if (e.Key is Key.LeftShift or Key.RightShift &&
                 ViewModel?.ActiveTool == CadToolMode.DrawLine &&
                 _drawPoints.Count > 0)
        {
            Redraw();
        }
    }

    private void SkCanvas_MouseLeave(object sender, MouseEventArgs e)
    {
        var needsRedraw = false;
        if (_draggingPointId is null && (_hoveredPointId is not null || _hoveredCustomPartId is not null))
        {
            _hoveredPointId = null;
            _hoveredCustomPartId = null;
            needsRedraw = true;
        }

        if (_drawPoints.Count == 0 && (_currentSnapResult is not null || _drawPreviewPoint.HasValue))
        {
            _currentSnapResult = null;
            _drawPreviewPoint = null;
            needsRedraw = true;
        }

        if (needsRedraw)
        {
            Redraw();
        }
    }

    private void SkCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        var widthDip = (float)SkCanvas.ActualWidth;
        var heightDip = (float)SkCanvas.ActualHeight;
        if (widthDip <= 1f || heightDip <= 1f)
        {
            return;
        }

        var pos = e.GetPosition(SkCanvas);

        var beforeTransform = ComputeTransform(widthDip, heightDip);
        var beforeModel = beforeTransform.ScreenToModel((float)pos.X, (float)pos.Y);

        var factor = e.Delta > 0 ? 1.15 : 1.0 / 1.15;

        if (TryGetActiveSync(out var sync, out var syncPlane))
        {
            var prevZoom = sync.ZoomFactor;
            var nextZoom = Math.Clamp(prevZoom * factor, MinZoomFactor, MaxZoomFactor);
            var newScale = beforeTransform.Scale * (float)(nextZoom / prevZoom);
            var afterTransform = beforeTransform with { Scale = newScale };
            var afterModel = afterTransform.ScreenToModel((float)pos.X, (float)pos.Y);
            var (curU, curV) = sync.GetPanForPlane(syncPlane);
            sync.SetZoomAndPanForPlane(
                syncPlane,
                nextZoom,
                curU + (beforeModel.X - afterModel.X),
                curV + (beforeModel.Y - afterModel.Y),
                source: this);
        }
        else
        {
            _zoomFactor = Math.Clamp(_zoomFactor * factor, MinZoomFactor, MaxZoomFactor);
            var afterTransform = ComputeTransform(widthDip, heightDip);
            var afterModel = afterTransform.ScreenToModel((float)pos.X, (float)pos.Y);
            _panOffsetU += beforeModel.X - afterModel.X;
            _panOffsetV += beforeModel.Y - afterModel.Y;
        }

        Redraw();
    }
}
