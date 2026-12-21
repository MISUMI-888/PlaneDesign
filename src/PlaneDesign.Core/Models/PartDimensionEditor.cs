using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Models;

/// <summary>
/// 胴体・翼パーツの原点およびステーション/セクション寸法を不変に更新する純粋ヘルパー。
/// </summary>
public static class PartDimensionEditor
{
    public static PlaneProject DeletePart(PlaneProject project, Guid partId)
    {
        ArgumentNullException.ThrowIfNull(project);

        var partIndex = -1;
        for (var i = 0; i < project.Parts.Count; i++)
        {
            if (project.Parts[i].Id == partId)
            {
                partIndex = i;
                break;
            }
        }

        if (partIndex < 0)
        {
            throw new KeyNotFoundException($"パーツ (ID: {partId}) が見つかりません。");
        }

        var updatedParts = project.Parts
            .Where((_, index) => index != partIndex)
            .ToArray();

        var mapping = project.AeroEdgeMapping;
        AeroEdgeMappingConfig? updatedMapping = mapping;
        if (mapping is not null)
        {
            updatedMapping = mapping with
            {
                MainWingId = mapping.MainWingId == partId ? null : mapping.MainWingId,
                HTailId = mapping.HTailId == partId ? null : mapping.HTailId,
                VTailId = mapping.VTailId == partId ? null : mapping.VTailId,
                FuselageId = mapping.FuselageId == partId ? null : mapping.FuselageId
            };
        }

        var updatedProject = project with
        {
            Revision = project.Revision + 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = updatedParts,
            AeroEdgeMapping = updatedMapping
        };
        updatedProject.Validate();
        return updatedProject;
    }

    public static PlaneProject RenamePart(PlaneProject project, Guid partId, string newName)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new ArgumentException("パーツ名は空にできません。", nameof(newName));
        }

        var partIndex = -1;
        for (var i = 0; i < project.Parts.Count; i++)
        {
            if (project.Parts[i].Id == partId)
            {
                partIndex = i;
                break;
            }
        }

        if (partIndex < 0)
        {
            throw new KeyNotFoundException($"パーツ (ID: {partId}) が見つかりません。");
        }

        var updatedParts = project.Parts.ToArray();
        updatedParts[partIndex] = updatedParts[partIndex] with { Name = newName.Trim() };

        var updatedProject = project with
        {
            Revision = project.Revision + 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = updatedParts
        };
        updatedProject.Validate();
        return updatedProject;
    }

    public static PlaneProject RenameProject(PlaneProject project, string newName)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new ArgumentException("プロジェクト名は空にできません。", nameof(newName));
        }

        var updatedProject = project with
        {
            Revision = project.Revision + 1,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Name = newName.Trim()
        };
        updatedProject.Validate();
        return updatedProject;
    }

    public static PlaneProject UpdateFuselageOriginAndStation(
        PlaneProject project,
        Guid partId,
        Point3D newOrigin,
        int stationIndex,
        FuselageStation updatedStation,
        out int resolvedStationIndex)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(updatedStation);
        NumericGuards.EnsureFinite(newOrigin, nameof(newOrigin));
        updatedStation.Validate();

        var partIndex = FindPartIndex<FuselagePart>(project, partId, out var fuselage);
        if (stationIndex < 0 || stationIndex >= fuselage.Stations.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(stationIndex), stationIndex, "ステーション番号が範囲外です。");
        }

        var indexed = fuselage.Stations
            .Select((st, idx) => (Station: idx == stationIndex ? updatedStation : st, IsTarget: idx == stationIndex))
            .OrderBy(item => item.Station.XMm)
            .ToArray();

        for (var i = 1; i < indexed.Length; i++)
        {
            if (indexed[i].Station.XMm <= indexed[i - 1].Station.XMm)
            {
                throw new ArgumentException("同じ X 位置のステーションは指定できません。", nameof(updatedStation));
            }
        }

        resolvedStationIndex = Array.FindIndex(indexed, item => item.IsTarget);
        var updatedFuselage = fuselage with
        {
            Origin = newOrigin,
            Stations = indexed.Select(item => item.Station).ToArray(),
            CenterlineZ = [],
            WidthProfile = [],
            TopProfile = [],
            BottomProfile = []
        };
        updatedFuselage.Validate();

        return ReplacePart(project, partIndex, updatedFuselage);
    }

    public static PlaneProject AddFuselageStation(
        PlaneProject project,
        Guid partId,
        int afterIndex,
        out int addedStationIndex)
    {
        ArgumentNullException.ThrowIfNull(project);

        var partIndex = FindPartIndex<FuselagePart>(project, partId, out var fuselage);
        if (fuselage.Stations.Count == 0)
        {
            var initial = new FuselageStation(0.0, SectionPresetKind.Ellipse, 30.0, 18.0, 16.0);
            addedStationIndex = 0;
            var updatedEmpty = fuselage with
            {
                Stations = [initial],
                CenterlineZ = [],
                WidthProfile = [],
                TopProfile = [],
                BottomProfile = []
            };
            updatedEmpty.Validate();
            return ReplacePart(project, partIndex, updatedEmpty);
        }

        var clampedIndex = Math.Clamp(afterIndex, 0, fuselage.Stations.Count - 1);
        var current = fuselage.Stations[clampedIndex];
        FuselageStation inserted;

        if (clampedIndex < fuselage.Stations.Count - 1)
        {
            var next = fuselage.Stations[clampedIndex + 1];
            var midX = (current.XMm + next.XMm) * 0.5;
            if (midX <= current.XMm || midX >= next.XMm)
            {
                throw new InvalidOperationException("隣接ステーションの間隔が狭すぎて新規ステーションを挿入できません。");
            }

            inserted = new FuselageStation(
                XMm: midX,
                Preset: current.Preset == SectionPresetKind.Custom ? SectionPresetKind.Ellipse : current.Preset,
                WidthMm: (current.WidthMm + next.WidthMm) * 0.5,
                TopHeightMm: (current.TopHeightMm + next.TopHeightMm) * 0.5,
                BottomHeightMm: (current.BottomHeightMm + next.BottomHeightMm) * 0.5,
                CornerRadiusMm: (current.CornerRadiusMm + next.CornerRadiusMm) * 0.5,
                TopWidthRatio: (current.TopWidthRatio + next.TopWidthRatio) * 0.5,
                Interpolation: current.Interpolation);
        }
        else
        {
            var step = fuselage.Stations.Count >= 2
                ? Math.Max(10.0, current.XMm - fuselage.Stations[clampedIndex - 1].XMm)
                : 50.0;
            inserted = current with
            {
                XMm = current.XMm + step,
                Preset = current.Preset == SectionPresetKind.Custom ? SectionPresetKind.Ellipse : current.Preset,
                CustomContour = null
            };
        }

        var list = fuselage.Stations.ToList();
        addedStationIndex = clampedIndex + 1;
        list.Insert(addedStationIndex, inserted);

        var updated = fuselage with
        {
            Stations = list,
            CenterlineZ = [],
            WidthProfile = [],
            TopProfile = [],
            BottomProfile = []
        };
        updated.Validate();
        return ReplacePart(project, partIndex, updated);
    }

    public static PlaneProject RemoveFuselageStation(
        PlaneProject project,
        Guid partId,
        int stationIndex)
    {
        ArgumentNullException.ThrowIfNull(project);

        var partIndex = FindPartIndex<FuselagePart>(project, partId, out var fuselage);
        if (fuselage.Stations.Count <= 2)
        {
            throw new InvalidOperationException("胴体には最低 2 つのステーションが必要です。");
        }

        if (stationIndex < 0 || stationIndex >= fuselage.Stations.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(stationIndex), stationIndex, "ステーション番号が範囲外です。");
        }

        var list = fuselage.Stations.ToList();
        list.RemoveAt(stationIndex);

        var updated = fuselage with
        {
            Stations = list,
            CenterlineZ = [],
            WidthProfile = [],
            TopProfile = [],
            BottomProfile = []
        };
        updated.Validate();
        return ReplacePart(project, partIndex, updated);
    }

    public static PlaneProject AddFuselageHollowZone(
        PlaneProject project,
        Guid partId,
        out int addedZoneIndex)
    {
        ArgumentNullException.ThrowIfNull(project);

        var partIndex = FindPartIndex<FuselagePart>(project, partId, out var fuselage);
        var minX = fuselage.Stations.Count > 0 ? fuselage.Stations[0].XMm : 0.0;
        var maxX = fuselage.Stations.Count > 0 ? fuselage.Stations[^1].XMm : 400.0;
        var spanX = Math.Max(20.0, maxX - minX);

        double startX;
        double endX;

        if (fuselage.HollowZones.Count == 0)
        {
            startX = Math.Round(minX + spanX * 0.15, 1);
            endX = Math.Round(minX + spanX * 0.75, 1);
            if (endX <= startX)
            {
                endX = startX + 20.0;
            }
        }
        else
        {
            var sorted = fuselage.HollowZones.OrderBy(static z => z.XStartMm).ToArray();
            var lastEnd = sorted[^1].XEndMm;
            var margin = Math.Min(10.0, spanX * 0.05);
            if (maxX - lastEnd > margin + 5.0)
            {
                startX = Math.Round(lastEnd + margin, 1);
                endX = Math.Round(Math.Max(startX + 5.0, maxX - margin), 1);
            }
            else
            {
                // 既存区間間の最大ギャップを探索
                var bestStart = 0.0;
                var bestEnd = 0.0;
                var bestGap = 0.0;

                if (sorted[0].XStartMm - minX > bestGap)
                {
                    bestGap = sorted[0].XStartMm - minX;
                    bestStart = minX;
                    bestEnd = sorted[0].XStartMm;
                }

                for (var i = 0; i < sorted.Length - 1; i++)
                {
                    var gap = sorted[i + 1].XStartMm - sorted[i].XEndMm;
                    if (gap > bestGap)
                    {
                        bestGap = gap;
                        bestStart = sorted[i].XEndMm;
                        bestEnd = sorted[i + 1].XStartMm;
                    }
                }

                if (bestGap <= 2.0)
                {
                    throw new InvalidOperationException("重複せずに追加できる空き区間がありません。既存の中抜き区間の範囲を狭めてから追加してください。");
                }

                var pad = Math.Min(5.0, bestGap * 0.15);
                startX = Math.Round(bestStart + pad, 1);
                endX = Math.Round(bestEnd - pad, 1);
                if (endX <= startX)
                {
                    startX = bestStart;
                    endX = bestEnd;
                }
            }
        }

        var newZone = new HollowZone(
            XStartMm: startX,
            XEndMm: endX,
            WallThicknessMm: 8.0,
            MinInnerRadiusMm: 2.0,
            MinRemainingThicknessMm: 1.0,
            HasFrontBulkhead: true,
            HasRearBulkhead: true);
        newZone.Validate();

        var indexed = fuselage.HollowZones
            .Select(z => (Zone: z, IsNew: false))
            .Append((Zone: newZone, IsNew: true))
            .OrderBy(item => item.Zone.XStartMm)
            .ToArray();

        addedZoneIndex = Array.FindIndex(indexed, item => item.IsNew);
        var updated = fuselage with
        {
            HollowZones = indexed.Select(item => item.Zone).ToArray()
        };
        updated.Validate();
        return ReplacePart(project, partIndex, updated);
    }

    public static PlaneProject UpdateFuselageHollowZone(
        PlaneProject project,
        Guid partId,
        int zoneIndex,
        HollowZone updatedZone,
        out int resolvedZoneIndex)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(updatedZone);
        updatedZone.Validate();

        var partIndex = FindPartIndex<FuselagePart>(project, partId, out var fuselage);
        if (zoneIndex < 0 || zoneIndex >= fuselage.HollowZones.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(zoneIndex), zoneIndex, "中空区間番号が範囲外です。");
        }

        var indexed = fuselage.HollowZones
            .Select((z, idx) => (Zone: idx == zoneIndex ? updatedZone : z, IsTarget: idx == zoneIndex))
            .OrderBy(item => item.Zone.XStartMm)
            .ThenBy(item => item.Zone.XEndMm)
            .ToArray();

        for (var i = 1; i < indexed.Length; i++)
        {
            if (indexed[i].Zone.XStartMm < indexed[i - 1].Zone.XEndMm)
            {
                throw new ArgumentException("中抜き区間どうしが重複しています。開始 X と終了 X が重ならないように指定してください。", nameof(updatedZone));
            }
        }

        resolvedZoneIndex = Array.FindIndex(indexed, item => item.IsTarget);
        var updated = fuselage with
        {
            HollowZones = indexed.Select(item => item.Zone).ToArray()
        };
        updated.Validate();
        return ReplacePart(project, partIndex, updated);
    }

    public static PlaneProject RemoveFuselageHollowZone(
        PlaneProject project,
        Guid partId,
        int zoneIndex)
    {
        ArgumentNullException.ThrowIfNull(project);

        var partIndex = FindPartIndex<FuselagePart>(project, partId, out var fuselage);
        if (zoneIndex < 0 || zoneIndex >= fuselage.HollowZones.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(zoneIndex), zoneIndex, "中空区間番号が範囲外です。");
        }

        var list = fuselage.HollowZones.ToList();
        list.RemoveAt(zoneIndex);

        var updated = fuselage with { HollowZones = list };
        updated.Validate();
        return ReplacePart(project, partIndex, updated);
    }

    public static PlaneProject UpdateWingOriginAndSection(
        PlaneProject project,
        Guid partId,
        Point3D newOrigin,
        int sectionIndex,
        WingSection updatedSection,
        out int resolvedSectionIndex)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(updatedSection);
        NumericGuards.EnsureFinite(newOrigin, nameof(newOrigin));
        updatedSection.Validate();

        var partIndex = FindPartIndex<WingPart>(project, partId, out var wing);
        if (sectionIndex < 0 || sectionIndex >= wing.Sections.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(sectionIndex), sectionIndex, "セクション番号が範囲外です。");
        }

        var indexed = wing.Sections
            .Select((sec, idx) => (Section: idx == sectionIndex ? updatedSection : sec, IsTarget: idx == sectionIndex))
            .OrderBy(item => item.Section.SpanPositionMm)
            .ToArray();

        resolvedSectionIndex = Array.FindIndex(indexed, item => item.IsTarget);
        var updatedWing = wing with
        {
            Origin = newOrigin,
            Sections = indexed.Select(item => item.Section).ToArray()
        };
        updatedWing.Validate();

        return ReplacePart(project, partIndex, updatedWing);
    }

    public static PlaneProject AddWingSection(
        PlaneProject project,
        Guid partId,
        int afterIndex,
        out int addedSectionIndex)
    {
        ArgumentNullException.ThrowIfNull(project);

        var partIndex = FindPartIndex<WingPart>(project, partId, out var wing);
        if (wing.Sections.Count == 0)
        {
            var initial = new WingSection(0.0, 120.0, 0.0);
            addedSectionIndex = 0;
            var updatedEmpty = wing with { Sections = [initial] };
            updatedEmpty.Validate();
            return ReplacePart(project, partIndex, updatedEmpty);
        }

        var clampedIndex = Math.Clamp(afterIndex, 0, wing.Sections.Count - 1);
        var current = wing.Sections[clampedIndex];
        WingSection inserted;

        if (clampedIndex < wing.Sections.Count - 1)
        {
            var next = wing.Sections[clampedIndex + 1];
            inserted = new WingSection(
                SpanPositionMm: (current.SpanPositionMm + next.SpanPositionMm) * 0.5,
                ChordMm: (current.ChordMm + next.ChordMm) * 0.5,
                XOffsetMm: (current.XOffsetMm + next.XOffsetMm) * 0.5,
                DihedralDeg: (current.DihedralDeg + next.DihedralDeg) * 0.5,
                IncidenceDeg: (current.IncidenceDeg + next.IncidenceDeg) * 0.5,
                WashoutDeg: (current.WashoutDeg + next.WashoutDeg) * 0.5,
                AirfoilId: current.AirfoilId,
                ChordPanels: current.ChordPanels,
                SpanPanels: current.SpanPanels);
        }
        else
        {
            var step = wing.Sections.Count >= 2
                ? Math.Max(10.0, current.SpanPositionMm - wing.Sections[clampedIndex - 1].SpanPositionMm)
                : 100.0;
            inserted = current with
            {
                SpanPositionMm = current.SpanPositionMm + step
            };
        }

        var list = wing.Sections.ToList();
        addedSectionIndex = clampedIndex + 1;
        list.Insert(addedSectionIndex, inserted);

        var updated = wing with { Sections = list };
        updated.Validate();
        return ReplacePart(project, partIndex, updated);
    }

    public static PlaneProject RemoveWingSection(
        PlaneProject project,
        Guid partId,
        int sectionIndex)
    {
        ArgumentNullException.ThrowIfNull(project);

        var partIndex = FindPartIndex<WingPart>(project, partId, out var wing);
        if (wing.Sections.Count <= 2)
        {
            throw new InvalidOperationException("翼パーツには最低 2 つのセクションが必要です。");
        }

        if (sectionIndex < 0 || sectionIndex >= wing.Sections.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(sectionIndex), sectionIndex, "セクション番号が範囲外です。");
        }

        var list = wing.Sections.ToList();
        list.RemoveAt(sectionIndex);

        var updated = wing with { Sections = list };
        updated.Validate();
        return ReplacePart(project, partIndex, updated);
    }

    public static PlaneProject SetWingAirfoilAndPlateThickness(
        PlaneProject project,
        Guid partId,
        Guid? airfoilId,
        double? plateThicknessMm)
    {
        ArgumentNullException.ThrowIfNull(project);

        var partIndex = FindPartIndex<WingPart>(project, partId, out var wing);
        if (airfoilId.HasValue && !project.Airfoils.Any(a => a.Id == airfoilId.Value))
        {
            throw new KeyNotFoundException($"翼型 (ID: {airfoilId.Value}) が見つかりません。");
        }

        if (plateThicknessMm.HasValue)
        {
            NumericGuards.EnsurePositive(plateThicknessMm.Value, nameof(plateThicknessMm));
        }

        var updatedSections = wing.Sections
            .Select(sec => sec with { AirfoilId = airfoilId })
            .ToArray();

        var updatedWing = wing with
        {
            Sections = updatedSections,
            PlateThicknessMm = plateThicknessMm ?? wing.PlateThicknessMm
        };
        updatedWing.Validate();
        return ReplacePart(project, partIndex, updatedWing);
    }

    private static int FindPartIndex<TPart>(PlaneProject project, Guid partId, out TPart part)
        where TPart : PlanePart
    {
        for (var i = 0; i < project.Parts.Count; i++)
        {
            if (project.Parts[i].Id == partId)
            {
                if (project.Parts[i] is TPart typed)
                {
                    part = typed;
                    return i;
                }

                throw new InvalidOperationException($"指定されたパーツは {typeof(TPart).Name} ではありません。");
            }
        }

        throw new KeyNotFoundException($"パーツ (ID: {partId}) が見つかりません。");
    }

    private static PlaneProject ReplacePart(PlaneProject project, int partIndex, PlanePart updatedPart)
    {
        var updatedParts = project.Parts.ToArray();
        updatedParts[partIndex] = updatedPart;
        var updatedProject = project with
        {
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            Parts = updatedParts
        };
        updatedProject.Validate();
        return updatedProject;
    }
}
