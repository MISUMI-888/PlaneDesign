using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;

namespace PlaneDesign.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    /// <summary>
    /// 指定ビュー上で制御点をドラッグし、第3軸を厳密に不変に保ったまま 3D モデルを更新してセッションへコミットする。
    /// </summary>
    public Point3D DragControlPoint(ViewPlane view, string pointId, Point2D newViewPos) =>
        DragControlPointCore(view, pointId, newViewPos, commitToSession: true);

    /// <summary>
    /// マウスドラッグ中のライブプレビュー用（Undo スタックへ積まずに表示のみ更新し、終了時に <see cref="CommitPendingDrag"/> で確定する）。
    /// </summary>
    public Point3D PreviewDragControlPoint(ViewPlane view, string pointId, Point2D newViewPos) =>
        DragControlPointCore(view, pointId, newViewPos, commitToSession: false);

    public void CommitPendingDrag(string description = "制御点ドラッグ")
    {
        if (_previewProject is null)
        {
            return;
        }

        var finalProject = _previewProject;
        _previewProject = null;
        Session.ApplyLocalEdit(finalProject, description);
    }

    public void CancelPendingDrag()
    {
        if (_previewProject is null)
        {
            return;
        }

        _previewProject = null;
        RefreshFromSessionCore(raiseProjectChanged: true);
    }

    private Point3D DragControlPointCore(ViewPlane view, string pointId, Point2D newViewPos, bool commitToSession)
    {
        NumericGuards.EnsureFinite(newViewPos, nameof(newViewPos));
        if (string.IsNullOrWhiteSpace(pointId))
        {
            throw new ArgumentException("Control point id must not be empty.", nameof(pointId));
        }

        var sourceProject = _previewProject ?? _currentProject;
        var sourcePoints = BuildControlPoints(sourceProject);
        var existing = sourcePoints.FirstOrDefault(p => p.Id == pointId);
        if (existing is null)
        {
            if (!commitToSession)
            {
                CancelPendingDrag();
                return Point3D.Zero;
            }

            throw new KeyNotFoundException($"Control point '{pointId}' was not found.");
        }

        // ViewProjection.SetViewCoordinates により第3軸を厳密に保持する
        var rawProjected = ViewProjection.SetViewCoordinates(existing.Position, view, newViewPos);
        var constrained = ApplyDomainClamping(sourceProject, pointId, existing.Position, view, rawProjected);

        var updatedProject = ApplyControlPointToProject(sourceProject, pointId, constrained, sourceProject.Revision);
        updatedProject.Validate();

        _selectedControlPointId = pointId;
        SetConstraintHint(view, existing.Label);

        if (commitToSession)
        {
            _previewProject = null;
            Session.ApplyLocalEdit(updatedProject, $"制御点移動 ({existing.Label})");
            OnPropertyChanged(nameof(SelectedControlPointId));
        }
        else
        {
            _previewProject = updatedProject;
            RefreshPreviewFromProject(updatedProject, raiseProjectChanged: true);
            OnPropertyChanged(nameof(SelectedControlPointId));
        }

        return constrained;
    }

    private static Point3D ApplyDomainClamping(
        PlaneProject project,
        string pointId,
        Point3D existingPosition,
        ViewPlane view,
        Point3D candidate)
    {
        if (TryParseFuselagePointId(pointId, out var fuselageId, out var stationIndex))
        {
            var fuselage = project.Parts.OfType<FuselagePart>().FirstOrDefault(p => p.Id == fuselageId);
            if (fuselage is not null && stationIndex >= 0 && stationIndex < fuselage.Stations.Count)
            {
                var origin = fuselage.Origin;
                var localCandidate = candidate - origin;
                var stations = fuselage.Stations;
                var strictMinX = stationIndex == 0 ? 0.0 : stations[stationIndex - 1].XMm + 1e-3;
                var strictMaxX = stationIndex == stations.Count - 1
                    ? Math.Max(900.0, stations[stationIndex].XMm + 100.0)
                    : stations[stationIndex + 1].XMm - 1e-3;

                var preferredMinX = stationIndex == 0 ? 0.0 : stations[stationIndex - 1].XMm + 5.0;
                var preferredMaxX = stationIndex == stations.Count - 1
                    ? Math.Max(900.0, stations[stationIndex].XMm + 100.0)
                    : stations[stationIndex + 1].XMm - 5.0;

                double clampedX;
                if (view is ViewPlane.TopXY or ViewPlane.SideXZ)
                {
                    if (preferredMinX <= preferredMaxX)
                    {
                        clampedX = origin.X + Math.Clamp(localCandidate.X, preferredMinX, preferredMaxX);
                    }
                    else if (strictMinX <= strictMaxX)
                    {
                        clampedX = origin.X + Math.Clamp(localCandidate.X, strictMinX, strictMaxX);
                    }
                    else
                    {
                        clampedX = existingPosition.X;
                    }
                }
                else
                {
                    clampedX = candidate.X;
                }

                var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                    ? origin.Y + Math.Max(2.0, localCandidate.Y)
                    : candidate.Y;
                var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                    ? origin.Z + Math.Max(2.0, localCandidate.Z)
                    : candidate.Z;
                return new Point3D(clampedX, y, z);
            }
        }

        if (TryParseWingPointId(pointId, out var wingId, out var element))
        {
            var wing = project.Parts.OfType<WingPart>().FirstOrDefault(p => p.Id == wingId);
            if (wing is not null && wing.Sections.Count >= 2)
            {
                var root = wing.Sections[0];
                var tip = wing.Sections[1];
                var origin = wing.Origin;

                if (wing.Kind == PartKind.VTail)
                {
                    var maxTipZ = wing.Sections.Count >= 3
                        ? origin.Z + wing.Sections[2].SpanPositionMm
                        : double.PositiveInfinity;

                    switch (element)
                    {
                        case "root-le":
                        {
                            var rootTeX = origin.X + root.XOffsetMm + root.ChordMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Min(candidate.X, rootTeX - 10.0)
                                : candidate.X;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Z, origin.Z, origin.Z + tip.SpanPositionMm - 10.0, origin.Z, origin.Z + tip.SpanPositionMm, existingPosition.Z)
                                : candidate.Z;
                            return new Point3D(x, candidate.Y, z);
                        }
                        case "root-te":
                        {
                            var rootLeX = origin.X + root.XOffsetMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Max(candidate.X, rootLeX + 10.0)
                                : candidate.X;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Z, origin.Z, origin.Z + tip.SpanPositionMm - 10.0, origin.Z, origin.Z + tip.SpanPositionMm, existingPosition.Z)
                                : candidate.Z;
                            return new Point3D(x, candidate.Y, z);
                        }
                        case "tip-le":
                        {
                            var tipTeX = origin.X + tip.XOffsetMm + tip.ChordMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Min(candidate.X, tipTeX - 10.0)
                                : candidate.X;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Z, origin.Z + root.SpanPositionMm + 10.0, maxTipZ, origin.Z + root.SpanPositionMm, maxTipZ, existingPosition.Z)
                                : candidate.Z;
                            return new Point3D(x, candidate.Y, z);
                        }
                        case "tip-te":
                        {
                            var tipLeX = origin.X + tip.XOffsetMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Max(candidate.X, tipLeX + 10.0)
                                : candidate.X;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Z, origin.Z + root.SpanPositionMm + 10.0, maxTipZ, origin.Z + root.SpanPositionMm, maxTipZ, existingPosition.Z)
                                : candidate.Z;
                            return new Point3D(x, candidate.Y, z);
                        }
                    }
                }
                else
                {
                    var maxTan = Math.Tan(MaxDihedralDeg * Math.PI / 180.0);
                    var maxTipY = wing.Sections.Count >= 3
                        ? origin.Y + wing.Sections[2].SpanPositionMm
                        : double.PositiveInfinity;

                    switch (element)
                    {
                        case "root-le":
                        {
                            var rootTeX = origin.X + root.XOffsetMm + root.ChordMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Min(candidate.X, rootTeX - 10.0)
                                : candidate.X;
                            var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Y, origin.Y, origin.Y + tip.SpanPositionMm - 10.0, origin.Y, origin.Y + tip.SpanPositionMm, existingPosition.Y)
                                : candidate.Y;
                            return new Point3D(x, y, candidate.Z);
                        }
                        case "root-te":
                        {
                            var rootLeX = origin.X + root.XOffsetMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Max(candidate.X, rootLeX + 10.0)
                                : candidate.X;
                            var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Y, origin.Y, origin.Y + tip.SpanPositionMm - 10.0, origin.Y, origin.Y + tip.SpanPositionMm, existingPosition.Y)
                                : candidate.Y;
                            return new Point3D(x, y, candidate.Z);
                        }
                        case "tip-le":
                        {
                            var tipTeX = origin.X + tip.XOffsetMm + tip.ChordMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Min(candidate.X, tipTeX - 10.0)
                                : candidate.X;
                            var minYForDihedral = view == ViewPlane.TopXY
                                ? origin.Y + root.SpanPositionMm + Math.Max(10.0, Math.Abs(existingPosition.Z - origin.Z) / maxTan)
                                : origin.Y + root.SpanPositionMm + 10.0;
                            var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Y, minYForDihedral, maxTipY, origin.Y + root.SpanPositionMm, maxTipY, existingPosition.Y)
                                : candidate.Y;
                            var dy = Math.Max(10.0, (y - origin.Y) - root.SpanPositionMm);
                            var maxDz = dy * maxTan;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? Math.Clamp(candidate.Z, origin.Z - maxDz, origin.Z + maxDz)
                                : candidate.Z;
                            return new Point3D(x, y, z);
                        }
                        case "tip-te":
                        {
                            var tipLeX = origin.X + tip.XOffsetMm;
                            var x = view is ViewPlane.TopXY or ViewPlane.SideXZ
                                ? Math.Max(candidate.X, tipLeX + 10.0)
                                : candidate.X;
                            var minYForDihedral = view == ViewPlane.TopXY
                                ? origin.Y + root.SpanPositionMm + Math.Max(10.0, Math.Abs(existingPosition.Z - origin.Z) / maxTan)
                                : origin.Y + root.SpanPositionMm + 10.0;
                            var y = view is ViewPlane.TopXY or ViewPlane.FrontYZ
                                ? ClampWithStrictFallback(candidate.Y, minYForDihedral, maxTipY, origin.Y + root.SpanPositionMm, maxTipY, existingPosition.Y)
                                : candidate.Y;
                            var dy = Math.Max(10.0, (y - origin.Y) - root.SpanPositionMm);
                            var maxDz = dy * maxTan;
                            var z = view is ViewPlane.SideXZ or ViewPlane.FrontYZ
                                ? Math.Clamp(candidate.Z, origin.Z - maxDz, origin.Z + maxDz)
                                : candidate.Z;
                            return new Point3D(x, y, z);
                        }
                    }
                }
            }
        }

        return candidate;
    }

    private static double ClampWithStrictFallback(
        double value,
        double preferredMin,
        double preferredMax,
        double strictMin,
        double strictMax,
        double existingValue)
    {
        if (preferredMin <= preferredMax)
        {
            return ClampSafe(value, preferredMin, preferredMax);
        }

        if (strictMin <= strictMax)
        {
            return ClampSafe(value, strictMin, strictMax);
        }

        return existingValue;
    }

    private static double ClampSafe(double value, double min, double max)
    {
        if (min > max)
        {
            return max;
        }
        return Math.Clamp(value, min, max);
    }

    private static PlaneProject ApplyControlPointToProject(
        PlaneProject project,
        string pointId,
        Point3D newPosition,
        long nextRevision)
    {
        if (TryParseFuselagePointId(pointId, out var fuselageId, out var stationIndex))
        {
            var updatedParts = project.Parts.Select(part =>
                part is FuselagePart fuselage && fuselage.Id == fuselageId
                    ? UpdateFuselageStation(fuselage, stationIndex, newPosition)
                    : part).ToArray();

            return project with
            {
                Revision = nextRevision,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Parts = updatedParts
            };
        }

        if (TryParseWingPointId(pointId, out var wingId, out var element))
        {
            var updatedParts = project.Parts.Select(part =>
                part is WingPart wing && wing.Id == wingId
                    ? UpdateWingSection(wing, element, newPosition)
                    : part).ToArray();

            return project with
            {
                Revision = nextRevision,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
                Parts = updatedParts
            };
        }

        return project;
    }

    private static FuselagePart UpdateFuselageStation(FuselagePart fuselage, int index, Point3D newPosition)
    {
        if (index < 0 || index >= fuselage.Stations.Count)
        {
            return fuselage;
        }

        var localPos = newPosition - fuselage.Origin;
        var updatedStations = fuselage.Stations.Select((station, i) =>
            i == index
                ? station with
                {
                    XMm = localPos.X,
                    WidthMm = localPos.Y * 2.0,
                    TopHeightMm = localPos.Z
                }
                : station).ToArray();

        return fuselage with { Stations = updatedStations };
    }

    private static WingPart UpdateWingSection(WingPart wing, string element, Point3D newPosition)
    {
        if (wing.Sections.Count < 2)
        {
            return wing;
        }

        var origin = wing.Origin;
        var root = wing.Sections[0];
        var tip = wing.Sections[1];
        var sections = wing.Sections.ToArray();

        if (wing.Kind == PartKind.VTail)
        {
            switch (element)
            {
                case "root-le":
                {
                    var oldTeX = origin.X + root.XOffsetMm + root.ChordMm;
                    var newXOffset = newPosition.X - origin.X;
                    var newChord = Math.Max(10.0, oldTeX - newPosition.X);
                    var newSpanPos = Math.Max(0.0, newPosition.Z - origin.Z);
                    var newOrigin = origin with { Y = newPosition.Y };
                    sections[0] = root with
                    {
                        XOffsetMm = newXOffset,
                        ChordMm = newChord,
                        SpanPositionMm = newSpanPos
                    };
                    return wing with { Origin = newOrigin, Sections = sections };
                }
                case "root-te":
                {
                    var newChord = Math.Max(10.0, newPosition.X - (origin.X + root.XOffsetMm));
                    var newSpanPos = Math.Max(0.0, newPosition.Z - origin.Z);
                    var newOrigin = origin with { Y = newPosition.Y };
                    sections[0] = root with
                    {
                        ChordMm = newChord,
                        SpanPositionMm = newSpanPos
                    };
                    return wing with { Origin = newOrigin, Sections = sections };
                }
                case "tip-le":
                {
                    var oldTeX = origin.X + tip.XOffsetMm + tip.ChordMm;
                    var newXOffset = newPosition.X - origin.X;
                    var newChord = Math.Max(10.0, oldTeX - newPosition.X);
                    var maxSpanPos = sections.Length >= 3 ? sections[2].SpanPositionMm : double.PositiveInfinity;
                    var minSpanPos = Math.Min(root.SpanPositionMm + 10.0, maxSpanPos);
                    var newSpanPos = ClampSafe(newPosition.Z - origin.Z, Math.Max(root.SpanPositionMm, minSpanPos), maxSpanPos);
                    sections[1] = tip with
                    {
                        XOffsetMm = newXOffset,
                        ChordMm = newChord,
                        SpanPositionMm = newSpanPos
                    };
                    return wing with { Sections = sections };
                }
                case "tip-te":
                {
                    var newChord = Math.Max(10.0, newPosition.X - (origin.X + tip.XOffsetMm));
                    var maxSpanPos = sections.Length >= 3 ? sections[2].SpanPositionMm : double.PositiveInfinity;
                    var minSpanPos = Math.Min(root.SpanPositionMm + 10.0, maxSpanPos);
                    var newSpanPos = ClampSafe(newPosition.Z - origin.Z, Math.Max(root.SpanPositionMm, minSpanPos), maxSpanPos);
                    sections[1] = tip with
                    {
                        ChordMm = newChord,
                        SpanPositionMm = newSpanPos
                    };
                    return wing with { Sections = sections };
                }
                default:
                    return wing;
            }
        }

        switch (element)
        {
            case "root-le":
            {
                var oldTeX = origin.X + root.XOffsetMm + root.ChordMm;
                var newXOffset = newPosition.X - origin.X;
                var newChord = Math.Max(10.0, oldTeX - newPosition.X);
                var newSpanPos = Math.Max(0.0, newPosition.Y - origin.Y);
                var newOrigin = origin with { Z = newPosition.Z };
                sections[0] = root with
                {
                    XOffsetMm = newXOffset,
                    ChordMm = newChord,
                    SpanPositionMm = newSpanPos
                };
                return wing with
                {
                    Origin = newOrigin,
                    Sections = sections
                };
            }
            case "root-te":
            {
                var newChord = Math.Max(10.0, newPosition.X - (origin.X + root.XOffsetMm));
                var newSpanPos = Math.Max(0.0, newPosition.Y - origin.Y);
                var newOrigin = origin with { Z = newPosition.Z };
                sections[0] = root with
                {
                    ChordMm = newChord,
                    SpanPositionMm = newSpanPos
                };
                return wing with
                {
                    Origin = newOrigin,
                    Sections = sections
                };
            }
            case "tip-le":
            {
                var oldTeX = origin.X + tip.XOffsetMm + tip.ChordMm;
                var newXOffset = newPosition.X - origin.X;
                var newChord = Math.Max(10.0, oldTeX - newPosition.X);
                var maxSpanPos = sections.Length >= 3 ? sections[2].SpanPositionMm : double.PositiveInfinity;
                var minSpanPos = Math.Min(root.SpanPositionMm + 10.0, maxSpanPos);
                var newSpanPos = ClampSafe(newPosition.Y - origin.Y, Math.Max(root.SpanPositionMm, minSpanPos), maxSpanPos);
                var dy = newSpanPos - root.SpanPositionMm;
                var newDihedralDeg = dy > 1e-6
                    ? Math.Clamp(
                        Math.Atan2(newPosition.Z - origin.Z, dy) * 180.0 / Math.PI,
                        -MaxDihedralDeg,
                        MaxDihedralDeg)
                    : root.DihedralDeg;
                sections[0] = root with { DihedralDeg = newDihedralDeg };
                sections[1] = tip with
                {
                    XOffsetMm = newXOffset,
                    ChordMm = newChord,
                    SpanPositionMm = newSpanPos,
                    DihedralDeg = newDihedralDeg
                };
                return wing with
                {
                    Sections = sections
                };
            }
            case "tip-te":
            {
                var newChord = Math.Max(10.0, newPosition.X - (origin.X + tip.XOffsetMm));
                var maxSpanPos = sections.Length >= 3 ? sections[2].SpanPositionMm : double.PositiveInfinity;
                var minSpanPos = Math.Min(root.SpanPositionMm + 10.0, maxSpanPos);
                var newSpanPos = ClampSafe(newPosition.Y - origin.Y, Math.Max(root.SpanPositionMm, minSpanPos), maxSpanPos);
                var dy = newSpanPos - root.SpanPositionMm;
                var newDihedralDeg = dy > 1e-6
                    ? Math.Clamp(
                        Math.Atan2(newPosition.Z - origin.Z, dy) * 180.0 / Math.PI,
                        -MaxDihedralDeg,
                        MaxDihedralDeg)
                    : root.DihedralDeg;
                sections[0] = root with { DihedralDeg = newDihedralDeg };
                sections[1] = tip with
                {
                    ChordMm = newChord,
                    SpanPositionMm = newSpanPos,
                    DihedralDeg = newDihedralDeg
                };
                return wing with
                {
                    Sections = sections
                };
            }
            default:
                return wing;
        }
    }

    private static IReadOnlyList<EditableControlPoint> BuildControlPoints(PlaneProject project)
    {
        var points = new List<EditableControlPoint>();

        foreach (var fuselage in project.Parts.OfType<FuselagePart>())
        {
            var origin = fuselage.Origin;
            string[] stationLabels = ["胴体 機首", "胴体 中央", "胴体 尾部"];
            for (var i = 0; i < fuselage.Stations.Count; i++)
            {
                var st = fuselage.Stations[i];
                var label = i < stationLabels.Length ? stationLabels[i] : $"{fuselage.Name} St{i}";
                points.Add(new EditableControlPoint(
                    FormatFuselagePointId(fuselage.Id, i),
                    label,
                    new Point3D(
                        origin.X + st.XMm,
                        origin.Y + st.WidthMm * 0.5,
                        origin.Z + st.TopHeightMm)));
            }
        }

        foreach (var wing in project.Parts.OfType<WingPart>())
        {
            if (wing.Sections.Count < 2)
            {
                continue;
            }

            var origin = wing.Origin;
            var root = wing.Sections[0];
            var tip = wing.Sections[1];

            if (wing.Kind == PartKind.VTail)
            {
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "root-le"),
                    $"{wing.Name} 翼根前縁",
                    new Point3D(origin.X + root.XOffsetMm, origin.Y, origin.Z + root.SpanPositionMm)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "root-te"),
                    $"{wing.Name} 翼根後縁",
                    new Point3D(origin.X + root.XOffsetMm + root.ChordMm, origin.Y, origin.Z + root.SpanPositionMm)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "tip-le"),
                    $"{wing.Name} 翼端前縁",
                    new Point3D(origin.X + tip.XOffsetMm, origin.Y, origin.Z + tip.SpanPositionMm)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "tip-te"),
                    $"{wing.Name} 翼端後縁",
                    new Point3D(origin.X + tip.XOffsetMm + tip.ChordMm, origin.Y, origin.Z + tip.SpanPositionMm)));
            }
            else
            {
                var dy = tip.SpanPositionMm - root.SpanPositionMm;
                var tipZ = origin.Z + dy * Math.Tan(root.DihedralDeg * Math.PI / 180.0);

                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "root-le"),
                    $"{wing.Name} 翼根前縁",
                    new Point3D(origin.X + root.XOffsetMm, origin.Y + root.SpanPositionMm, origin.Z)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "root-te"),
                    $"{wing.Name} 翼根後縁",
                    new Point3D(origin.X + root.XOffsetMm + root.ChordMm, origin.Y + root.SpanPositionMm, origin.Z)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "tip-le"),
                    $"{wing.Name} 翼端前縁",
                    new Point3D(origin.X + tip.XOffsetMm, origin.Y + tip.SpanPositionMm, tipZ)));
                points.Add(new EditableControlPoint(
                    FormatWingPointId(wing.Id, "tip-te"),
                    $"{wing.Name} 翼端後縁",
                    new Point3D(origin.X + tip.XOffsetMm + tip.ChordMm, origin.Y + tip.SpanPositionMm, tipZ)));
            }
        }

        return points;
    }

    private static FuselageRenderCache BuildFuselageRenderCache(FuselagePart? fuselage)
    {
        if (fuselage is null || fuselage.Stations.Count == 0)
        {
            return new FuselageRenderCache([], []);
        }

        var stations = fuselage.Stations;
        var xValues = new List<double>(stations.Count + LongitudinalSubdivisionCount + 1);
        foreach (var st in stations)
        {
            xValues.Add(st.XMm);
        }

        var firstX = stations[0].XMm;
        var lastX = stations[^1].XMm;
        if (lastX > firstX)
        {
            for (var i = 1; i < LongitudinalSubdivisionCount; i++)
            {
                xValues.Add(firstX + (lastX - firstX) * i / LongitudinalSubdivisionCount);
            }
        }

        xValues.Sort();
        var uniqueX = new List<double>(xValues.Count);
        foreach (var x in xValues)
        {
            if (uniqueX.Count == 0 || Math.Abs(x - uniqueX[^1]) > 1e-4)
            {
                uniqueX.Add(x);
            }
        }

        var longitudinalSamples = new List<FuselageLongitudinalSample>(uniqueX.Count);
        var contourByX = new Dictionary<double, IReadOnlyList<Point2D>>(uniqueX.Count);

        foreach (var x in uniqueX)
        {
            var profile = CrossSectionGenerator.GenerateAtX(fuselage, x, CachedContourSamples);
            var contour = profile.OuterContour;
            contourByX[x] = contour;

            if (contour.Count == 0)
            {
                longitudinalSamples.Add(new FuselageLongitudinalSample(x, 0.0, 0.0, 0.0, 0.0));
                continue;
            }

            var minY = double.PositiveInfinity;
            var maxY = double.NegativeInfinity;
            var minZ = double.PositiveInfinity;
            var maxZ = double.NegativeInfinity;
            foreach (var p in contour)
            {
                if (p.X < minY) minY = p.X;
                if (p.X > maxY) maxY = p.X;
                if (p.Y < minZ) minZ = p.Y;
                if (p.Y > maxZ) maxZ = p.Y;
            }

            longitudinalSamples.Add(new FuselageLongitudinalSample(x, minY, maxY, minZ, maxZ));
        }

        var stationContours = new List<IReadOnlyList<Point2D>>(stations.Count);
        foreach (var st in stations)
        {
            var matched = contourByX
                .FirstOrDefault(kvp => Math.Abs(kvp.Key - st.XMm) <= 1e-4)
                .Value;
            stationContours.Add(matched ?? CrossSectionGenerator.GenerateAtX(fuselage, st.XMm, CachedContourSamples).OuterContour);
        }

        return new FuselageRenderCache(longitudinalSamples, stationContours);
    }

    private static string FormatFuselagePointId(Guid partId, int stationIndex) =>
        $"fuselage:{partId:N}:st:{stationIndex}";

    private static string FormatWingPointId(Guid partId, string element) =>
        $"wing:{partId:N}:{element}";

    private static bool TryParseFuselagePointId(string pointId, out Guid partId, out int stationIndex)
    {
        partId = Guid.Empty;
        stationIndex = -1;
        var parts = pointId.Split(':');
        return parts.Length == 4
               && parts[0] == "fuselage"
               && parts[2] == "st"
               && Guid.TryParseExact(parts[1], "N", out partId)
               && int.TryParse(parts[3], out stationIndex);
    }

    private static bool TryParseWingPointId(string pointId, out Guid partId, out string element)
    {
        partId = Guid.Empty;
        element = string.Empty;
        var parts = pointId.Split(':');
        if (parts.Length == 3 && parts[0] == "wing" && Guid.TryParseExact(parts[1], "N", out partId))
        {
            element = parts[2];
            return true;
        }
        return false;
    }
}
