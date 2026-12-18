using PlaneDesign.Core.Models;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class PartDimensionEditorTests
{
    private static PlaneProject CreateSamplePartsProject(out Guid fuselageId, out Guid wingId)
    {
        var fuselage = new FuselagePart
        {
            Name = "Fuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Origin = Point3D.Zero,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 30.0, 18.0, 16.0),
                new FuselageStation(150.0, SectionPresetKind.RoundedRectangle, 60.0, 36.0, 28.0, CornerRadiusMm: 6.0),
                new FuselageStation(420.0, SectionPresetKind.Ellipse, 20.0, 16.0, 12.0)
            ]
        };

        var wing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Origin = new Point3D(0.0, 0.0, 25.0),
            Sections =
            [
                new WingSection(0.0, 150.0, 100.0, DihedralDeg: 4.0, IncidenceDeg: 2.0),
                new WingSection(350.0, 100.0, 120.0, DihedralDeg: 4.0, IncidenceDeg: 2.0, WashoutDeg: 1.0)
            ]
        };

        fuselageId = fuselage.Id;
        wingId = wing.Id;
        var project = PlaneProject.CreateNew("Test") with { Parts = [fuselage, wing] };
        project.Validate();
        return project;
    }

    [Fact]
    public void UpdateFuselageOriginAndStation_UpdatesValuesAndReordersByX()
    {
        var project = CreateSamplePartsProject(out var fuselageId, out _);
        var newOrigin = new Point3D(5.0, 0.0, -3.0);
        var updatedStation = new FuselageStation(
            XMm: 500.0,
            Preset: SectionPresetKind.Rectangle,
            WidthMm: 44.0,
            TopHeightMm: 22.0,
            BottomHeightMm: 18.0,
            CornerRadiusMm: 2.0);

        var updated = PartDimensionEditor.UpdateFuselageOriginAndStation(
            project,
            fuselageId,
            newOrigin,
            stationIndex: 1,
            updatedStation,
            out var resolvedIndex);

        Assert.Equal(2, resolvedIndex);
        var fuselage = Assert.IsType<FuselagePart>(updated.Parts[0]);
        Assert.Equal(newOrigin, fuselage.Origin);
        Assert.Equal(0.0, fuselage.Stations[0].XMm, precision: 9);
        Assert.Equal(420.0, fuselage.Stations[1].XMm, precision: 9);
        Assert.Equal(500.0, fuselage.Stations[2].XMm, precision: 9);
        Assert.Equal(44.0, fuselage.Stations[2].WidthMm, precision: 9);
        Assert.Equal(SectionPresetKind.Rectangle, fuselage.Stations[2].Preset);

        // 重複 X はエラー
        var duplicateStation = updatedStation with { XMm = 420.0 };
        Assert.Throws<ArgumentException>(() =>
            PartDimensionEditor.UpdateFuselageOriginAndStation(
                updated,
                fuselageId,
                newOrigin,
                stationIndex: 2,
                duplicateStation,
                out _));
    }

    [Fact]
    public void AddAndRemoveFuselageStation_InterpolatesAndEnforcesMinimumCount()
    {
        var project = CreateSamplePartsProject(out var fuselageId, out _);

        var added = PartDimensionEditor.AddFuselageStation(project, fuselageId, afterIndex: 0, out var addedIndex);
        Assert.Equal(1, addedIndex);
        var fuselage = Assert.IsType<FuselagePart>(added.Parts[0]);
        Assert.Equal(4, fuselage.Stations.Count);
        Assert.Equal(75.0, fuselage.Stations[1].XMm, precision: 9);
        Assert.Equal(45.0, fuselage.Stations[1].WidthMm, precision: 9);

        var removed1 = PartDimensionEditor.RemoveFuselageStation(added, fuselageId, stationIndex: 1);
        var removed2 = PartDimensionEditor.RemoveFuselageStation(removed1, fuselageId, stationIndex: 1);
        Assert.Equal(2, Assert.IsType<FuselagePart>(removed2.Parts[0]).Stations.Count);

        Assert.Throws<InvalidOperationException>(() =>
            PartDimensionEditor.RemoveFuselageStation(removed2, fuselageId, stationIndex: 0));
    }

    [Fact]
    public void UpdateWingOriginAndSection_UpdatesValuesAndReordersBySpan()
    {
        var project = CreateSamplePartsProject(out _, out var wingId);
        var newOrigin = new Point3D(10.0, 0.0, 32.0);
        var updatedSection = new WingSection(
            SpanPositionMm: 420.0,
            ChordMm: 95.0,
            XOffsetMm: 135.0,
            DihedralDeg: 6.5,
            IncidenceDeg: 1.5,
            WashoutDeg: 2.0);

        var updated = PartDimensionEditor.UpdateWingOriginAndSection(
            project,
            wingId,
            newOrigin,
            sectionIndex: 0,
            updatedSection,
            out var resolvedIndex);

        Assert.Equal(1, resolvedIndex);
        var wing = Assert.IsType<WingPart>(updated.Parts[1]);
        Assert.Equal(newOrigin, wing.Origin);
        Assert.Equal(350.0, wing.Sections[0].SpanPositionMm, precision: 9);
        Assert.Equal(420.0, wing.Sections[1].SpanPositionMm, precision: 9);
        Assert.Equal(95.0, wing.Sections[1].ChordMm, precision: 9);
        Assert.Equal(6.5, wing.Sections[1].DihedralDeg, precision: 9);
        Assert.Equal(2.0, wing.Sections[1].WashoutDeg, precision: 9);
    }

    [Fact]
    public void AddAndRemoveWingSection_InterpolatesAndEnforcesMinimumCount()
    {
        var project = CreateSamplePartsProject(out _, out var wingId);

        var added = PartDimensionEditor.AddWingSection(project, wingId, afterIndex: 0, out var addedIndex);
        Assert.Equal(1, addedIndex);
        var wing = Assert.IsType<WingPart>(added.Parts[1]);
        Assert.Equal(3, wing.Sections.Count);
        Assert.Equal(175.0, wing.Sections[1].SpanPositionMm, precision: 9);
        Assert.Equal(125.0, wing.Sections[1].ChordMm, precision: 9);

        var removed = PartDimensionEditor.RemoveWingSection(added, wingId, sectionIndex: 1);
        Assert.Equal(2, Assert.IsType<WingPart>(removed.Parts[1]).Sections.Count);

        Assert.Throws<InvalidOperationException>(() =>
            PartDimensionEditor.RemoveWingSection(removed, wingId, sectionIndex: 0));
    }

    [Fact]
    public void AddUpdateAndRemoveFuselageHollowZone_ValidatesOverlapAndOrdering()
    {
        var project = CreateSamplePartsProject(out var fuselageId, out _);

        var added1 = PartDimensionEditor.AddFuselageHollowZone(project, fuselageId, out var idx1);
        Assert.Equal(0, idx1);
        var fuse1 = Assert.IsType<FuselagePart>(added1.Parts[0]);
        Assert.Single(fuse1.HollowZones);
        Assert.True(fuse1.HollowZones[0].XEndMm > fuse1.HollowZones[0].XStartMm);

        // 2つ目の区間を追加（重複しない空き区間へ自動配置）
        var added2 = PartDimensionEditor.AddFuselageHollowZone(added1, fuselageId, out var idx2);
        var fuse2 = Assert.IsType<FuselagePart>(added2.Parts[0]);
        Assert.Equal(2, fuse2.HollowZones.Count);
        Assert.InRange(idx2, 0, 1);

        // 1つ目の区間を編集して更新
        var editedZone = fuse2.HollowZones[0] with
        {
            XStartMm = 40.0,
            XEndMm = 180.0,
            WallThicknessMm = 6.0,
            HasFrontBulkhead = false
        };
        var updated = PartDimensionEditor.UpdateFuselageHollowZone(added2, fuselageId, 0, editedZone, out var resolvedIdx);
        Assert.Equal(0, resolvedIdx);
        var fuseUpdated = Assert.IsType<FuselagePart>(updated.Parts[0]);
        Assert.Equal(6.0, fuseUpdated.HollowZones[0].WallThicknessMm, precision: 9);
        Assert.False(fuseUpdated.HollowZones[0].HasFrontBulkhead);

        // 重複する範囲へ更新するとエラー
        var overlapping = fuseUpdated.HollowZones[0] with
        {
            XEndMm = fuseUpdated.HollowZones[1].XStartMm + 10.0
        };
        Assert.Throws<ArgumentException>(() =>
            PartDimensionEditor.UpdateFuselageHollowZone(updated, fuselageId, 0, overlapping, out _));

        // 削除（0個まで削除可能）
        var rem1 = PartDimensionEditor.RemoveFuselageHollowZone(updated, fuselageId, 1);
        var rem2 = PartDimensionEditor.RemoveFuselageHollowZone(rem1, fuselageId, 0);
        Assert.Empty(Assert.IsType<FuselagePart>(rem2.Parts[0]).HollowZones);
    }
}
