using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;

namespace PlaneDesign.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    public SnapResult SnapPoint(ViewPlane view, Point2D cursorMm)
    {
        NumericGuards.EnsureFinite(cursorMm, nameof(cursorMm));
        var segments = Project.Parts
            .OfType<CustomPart>()
            .Where(p => p.Plane == view)
            .SelectMany(p => p.Segments)
            .ToArray();

        return SnapEngine.SnapPoint(cursorMm, _snapOptions, segments);
    }

    public void FocusNextOpenEndpoint()
    {
        if (_openEndpointTargets.Count == 0)
        {
            return;
        }

        _openEndpointFocusIndex = (_openEndpointFocusIndex + 1) % _openEndpointTargets.Count;
        var target = _openEndpointTargets[_openEndpointFocusIndex];

        var matchingPart = Project.Parts.FirstOrDefault(p => p.Id == target.PartId);
        if (matchingPart is not null)
        {
            SelectedPart = matchingPart;
        }

        ActiveViewportKey = target.Plane switch
        {
            ViewPlane.TopXY => ViewportTopXY,
            ViewPlane.SideXZ => ViewportSideXZ,
            ViewPlane.FrontYZ => ViewportFrontYZ,
            _ => ActiveViewportKey
        };

        FocusRequested?.Invoke(this, (target.Plane, target.Warning.Endpoint.Position));
    }

    public void AddSegmentToSelectedOrNewCustomPart(ViewPlane view, Segment2D segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (!Enum.IsDefined(view))
        {
            throw new ArgumentOutOfRangeException(nameof(view), view, "Invalid ViewPlane.");
        }

        segment.Validate();

        var segmentsToAdd = new List<Segment2D>(2) { segment };
        if (SymmetryDrawEnabled && view != ViewPlane.SideXZ && !IsOnSymmetryAxis(view, segment))
        {
            var mirrored = SnapEngine.MirrorSegmentsForView([segment], view, symmetryAxis: 0.0);
            segmentsToAdd.AddRange(mirrored);
        }

        var baseProject = Session.CurrentProject;
        CustomPart? existingTarget = SelectedPart is CustomPart selectedCustom && selectedCustom.Plane == view
            ? baseProject.Parts.OfType<CustomPart>().FirstOrDefault(p => p.Id == selectedCustom.Id)
            : null;

        PlanePart[] updatedParts;
        Guid targetPartId;
        var deferredOpenLoopWarning = false;

        if (existingTarget is not null)
        {
            var updatedSegments = new Segment2D[existingTarget.Segments.Count + segmentsToAdd.Count];
            for (var i = 0; i < existingTarget.Segments.Count; i++)
            {
                updatedSegments[i] = existingTarget.Segments[i];
            }
            for (var i = 0; i < segmentsToAdd.Count; i++)
            {
                updatedSegments[existingTarget.Segments.Count + i] = segmentsToAdd[i];
            }

            var enforceClosedLoop = existingTarget.RequireClosedLoop || _deferredClosedLoopPartIds.Contains(existingTarget.Id);
            var effectiveRequireClosedLoop = enforceClosedLoop;
            if (enforceClosedLoop)
            {
                var loopValidation = ClosedLoopValidator.Validate(updatedSegments);
                if (loopValidation.IsClosed)
                {
                    _deferredClosedLoopPartIds.Remove(existingTarget.Id);
                }
                else
                {
                    _deferredClosedLoopPartIds.Add(existingTarget.Id);
                    effectiveRequireClosedLoop = false;
                    deferredOpenLoopWarning = true;
                }
            }

            var updatedCustom = existingTarget with
            {
                Segments = updatedSegments,
                RequireClosedLoop = effectiveRequireClosedLoop
            };
            updatedCustom.Validate();
            targetPartId = updatedCustom.Id;
            updatedParts = baseProject.Parts
                .Select(p => p.Id == updatedCustom.Id ? updatedCustom : p)
                .ToArray();
        }
        else
        {
            var customName = $"Sketch_{view}";
            var createdCustom = new CustomPart
            {
                Name = customName,
                Kind = PartKind.Custom,
                Role = PartRole.None,
                Symmetry = SymmetryDrawEnabled,
                Plane = view,
                Segments = segmentsToAdd.ToArray()
            };
            createdCustom.Validate();
            targetPartId = createdCustom.Id;
            updatedParts = [.. baseProject.Parts, createdCustom];
        }

        var updatedProject = baseProject with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = updatedParts
        };
        updatedProject.Validate();

        _previewProject = null;
        Session.ApplyLocalEdit(updatedProject, $"セグメント追加 ({view})");
        SelectedPart = Project.Parts.FirstOrDefault(p => p.Id == targetPartId);

        if (deferredOpenLoopWarning && existingTarget is not null)
        {
            StatusConstraintText = $"警告: '{existingTarget.Name}' は閉ループ未閉合です（作図継続中）";
        }
    }

    private static bool IsOnSymmetryAxis(ViewPlane view, Segment2D segment)
    {
        const double eps = 1e-6;
        static bool IsZeroCoord(ViewPlane v, Point2D pt) => v switch
        {
            ViewPlane.TopXY => Math.Abs(pt.Y) <= eps,
            ViewPlane.FrontYZ => Math.Abs(pt.X) <= eps,
            _ => false
        };

        if (!IsZeroCoord(view, segment.StartPoint)
            || !IsZeroCoord(view, segment.EndPoint)
            || !IsZeroCoord(view, segment.MidPoint))
        {
            return false;
        }

        if (segment is CubicBezierSegment2D bez)
        {
            return IsZeroCoord(view, bez.P1) && IsZeroCoord(view, bez.P2);
        }

        return true;
    }

    private void RebuildOpenEndpoints(PlaneProject project)
    {
        var targets = new List<OpenEndpointTarget>();
        foreach (var custom in project.Parts.OfType<CustomPart>())
        {
            if (custom.Segments.Count == 0)
            {
                continue;
            }

            var validation = ClosedLoopValidator.Validate(custom.Segments);
            foreach (var warning in validation.OpenEndpoints)
            {
                targets.Add(new OpenEndpointTarget(custom.Plane, custom.Id, warning));
            }
        }

        _openEndpointTargets = targets;
        _openEndpointWarnings = targets.Select(static t => t.Warning).ToArray();
        if (_openEndpointTargets.Count == 0)
        {
            _openEndpointFocusIndex = -1;
        }
        else if (_openEndpointFocusIndex >= _openEndpointTargets.Count)
        {
            _openEndpointFocusIndex = -1;
        }
    }
}
