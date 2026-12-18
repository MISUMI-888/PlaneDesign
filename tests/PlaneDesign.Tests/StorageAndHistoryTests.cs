using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class StorageAndHistoryTests : IDisposable
{
    private readonly string _tempDir;

    public StorageAndHistoryTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PlaneDesignTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // テスト後始末のため失敗時は無視
        }
    }

    [Fact]
    public void Repository_CreateLoadSave_RoundTripsPolymorphicPartsAndEmbeddedAirfoil()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var projectPath = Path.Combine(_tempDir, "sample.pdes.json");

        var airfoil = AirfoilParser.ParseDat("""
            AG25
            1.0 0.0
            0.5 0.065
            0.0 0.0
            0.5 -0.015
            1.0 0.0
            """).Airfoil;

        var fuselage = new FuselagePart
        {
            Name = "Fuselage",
            Kind = PartKind.Fuselage,
            Role = PartRole.Fuselage,
            Stations =
            [
                new FuselageStation(0.0, SectionPresetKind.Ellipse, 20.0, 12.0, 12.0),
                new FuselageStation(150.0, SectionPresetKind.RoundedRectangle, 40.0, 25.0, 20.0, CornerRadiusMm: 4.0)
            ],
            HollowZones =
            [
                new HollowZone(30.0, 120.0, WallThicknessMm: 8.0, MinInnerRadiusMm: 2.0)
            ],
            FilletConfig = new FuselageFilletConfig(ExtensionTabWidthMm: 8.0, ExtensionTabLengthMm: 8.0)
        };

        var wing = new WingPart
        {
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing,
            Origin = new Point3D(120.0, 0.0, 15.0),
            Sections =
            [
                new WingSection(0.0, 180.0, 0.0, DihedralDeg: 5.0, IncidenceDeg: 2.0, WashoutDeg: 0.0, AirfoilId: airfoil.Id),
                new WingSection(500.0, 120.0, 20.0, DihedralDeg: 5.0, IncidenceDeg: 2.0, WashoutDeg: 1.5, AirfoilId: airfoil.Id)
            ],
            WingFillet = new WingFilletConfig(Enabled: true, FilletRadiusMm: 6.0, BlockCount: 2)
        };

        var custom = new CustomPart
        {
            Name = "Formers",
            Kind = PartKind.Custom,
            Role = PartRole.Auxiliary,
            Plane = ViewPlane.TopXY,
            RequireClosedLoop = true,
            Segments =
            [
                new LineSegment2D(new Point2D(0.0, 0.0), new Point2D(30.0, 0.0)),
                new ArcSegment2D(new Point2D(30.0, 10.0), Radius: 10.0, StartAngleRad: -Math.PI * 0.5, SweepAngleRad: Math.PI),
                new CubicBezierSegment2D(
                    new Point2D(30.0, 20.0),
                    new Point2D(20.0, 25.0),
                    new Point2D(10.0, 25.0),
                    new Point2D(0.0, 20.0)),
                new LineSegment2D(new Point2D(0.0, 20.0), new Point2D(0.0, 0.0))
            ]
        };

        var initial = PlaneProject.CreateNew("GliderOne") with
        {
            Notes = "Phase 1 round-trip",
            Airfoils = [airfoil],
            Parts = [fuselage, wing, custom]
        };

        var created = repo.Create(projectPath, initial, "Test:Create");
        Assert.Equal(1, created.SavedProject.Revision);
        Assert.NotNull(created.HistoryEntryId);
        Assert.False(string.IsNullOrWhiteSpace(created.ContentSha256));

        var loaded = repo.Load(projectPath);
        Assert.False(loaded.Migrated);
        Assert.Null(loaded.MigrationBackupPath);
        Assert.Equal(created.ContentSha256, loaded.ContentSha256);
        Assert.Equal("GliderOne", loaded.Project.Name);
        Assert.Equal(initial.ProjectId, loaded.Project.ProjectId);
        Assert.Single(loaded.Project.Airfoils);
        Assert.Equal(airfoil.Points, loaded.Project.Airfoils[0].Points);

        Assert.Equal(3, loaded.Project.Parts.Count);
        var loadedFuselage = Assert.IsType<FuselagePart>(loaded.Project.Parts[0]);
        var loadedWing = Assert.IsType<WingPart>(loaded.Project.Parts[1]);
        var loadedCustom = Assert.IsType<CustomPart>(loaded.Project.Parts[2]);

        Assert.Equal(2, loadedFuselage.Stations.Count);
        Assert.Single(loadedFuselage.HollowZones);
        Assert.Equal(airfoil.Id, loadedWing.Sections[0].AirfoilId);
        Assert.Equal(4, loadedCustom.Segments.Count);
        Assert.IsType<LineSegment2D>(loadedCustom.Segments[0]);
        Assert.IsType<ArcSegment2D>(loadedCustom.Segments[1]);
        Assert.IsType<CubicBezierSegment2D>(loadedCustom.Segments[2]);

        // 更新保存で Revision が 2 にインクリメントされることを検証
        var updated = loaded.Project with { Notes = "Updated notes" };
        var saved = repo.Save(projectPath, updated, expectedRevision: 1, "Test:Save");
        Assert.Equal(2, saved.SavedProject.Revision);

        var reloaded = repo.Load(projectPath);
        Assert.Equal(2, reloaded.Project.Revision);
        Assert.Equal("Updated notes", reloaded.Project.Notes);
    }

    [Fact]
    public void Serializer_And_Repository_RejectFutureSchemaVersion()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var path = Path.Combine(_tempDir, "future.pdes.json");

        var baseProject = PlaneProject.CreateNew("FutureSchema");
        var json = ProjectSerializer.Serialize(baseProject);
        var futureJson = Regex.Replace(
            json,
            "\"schemaVersion\"\\s*:\\s*1",
            "\"schemaVersion\": 2",
            RegexOptions.IgnoreCase);

        Assert.NotEqual(json, futureJson);
        File.WriteAllText(path, futureJson);

        var serializerEx = Assert.Throws<UnsupportedSchemaVersionException>(
            () => ProjectSerializer.Deserialize(futureJson, path));
        Assert.Equal(2, serializerEx.FoundVersion);
        Assert.Equal(PlaneProject.CurrentSchemaVersion, serializerEx.MaxSupportedVersion);

        var repoEx = Assert.Throws<UnsupportedSchemaVersionException>(() => repo.Load(path));
        Assert.Equal(2, repoEx.FoundVersion);
    }

    [Fact]
    public void Repository_SaveWithStaleExpectedRevision_ThrowsRevisionConflictException()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var path = Path.Combine(_tempDir, "conflict.pdes.json");

        var p1 = repo.Create(path, PlaneProject.CreateNew("ConflictTest")).SavedProject;
        var p2 = repo.Save(path, p1 with { Notes = "Rev2" }, expectedRevision: 1).SavedProject;
        Assert.Equal(2, p2.Revision);

        var ex = Assert.Throws<RevisionConflictException>(
            () => repo.Save(path, p1 with { Notes = "StaleWrite" }, expectedRevision: 1));

        Assert.Equal(1, ex.ExpectedRevision);
        Assert.Equal(2, ex.CurrentRevision);
    }

    [Fact]
    public void Repository_HistoryAndRestore_KeepRevisionMonotonicAndAllowReRestore()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var path = Path.Combine(_tempDir, "history.pdes.json");

        var rev1 = repo.Create(path, PlaneProject.CreateNew("HistoryPlane") with { Notes = "State1" }, "GUI:Create").SavedProject;
        var rev2 = repo.Save(path, rev1 with { Notes = "State2" }, expectedRevision: 1, "MCP:update").SavedProject;

        // .planedesign_history/<project_id>/ 配下に gzip スナップショットが存在し展開できることを確認
        var historyDir = Path.Combine(_tempDir, ".planedesign_history", rev1.ProjectId.ToString("D"));
        Assert.True(Directory.Exists(historyDir));
        var gzFiles = Directory.GetFiles(historyDir, "*.gz");
        Assert.Equal(2, gzFiles.Length);
        using (var fs = File.OpenRead(gzFiles[0]))
        using (var gz = new GZipStream(fs, CompressionMode.Decompress))
        using (var reader = new StreamReader(gz))
        {
            var decompressed = reader.ReadToEnd();
            using var doc = JsonDocument.Parse(decompressed);
            var projectJson = doc.RootElement.TryGetProperty("project", out var projElem)
                ? projElem.GetRawText()
                : decompressed;
            var deserialized = ProjectSerializer.Deserialize(projectJson, gzFiles[0]);
            Assert.Equal(rev1.ProjectId, deserialized.Project.ProjectId);
        }

        var history = repo.ListHistory(path);
        Assert.Equal(2, history.Count);
        var entryRev1 = Assert.Single(history, h => h.Revision == 1);
        var entryRev2 = Assert.Single(history, h => h.Revision == 2);

        // rev 1 へ復元 -> Revision は巻き戻らず 3 になる
        var restoredTo1 = repo.RestoreHistory(path, entryRev1.EntryId, expectedRevision: 2, "GUI:RestoreHistory");
        Assert.Equal(3, restoredTo1.SavedProject.Revision);
        Assert.Equal("State1", restoredTo1.SavedProject.Notes);

        // 復元自体も履歴として記録されているため、rev 2 へ再復帰可能 -> Revision は 4
        var historyAfterRestore = repo.ListHistory(path);
        Assert.Equal(3, historyAfterRestore.Count);
        Assert.Contains(historyAfterRestore, h => h.Revision == 3);

        var reRestoredTo2 = repo.RestoreHistory(path, entryRev2.EntryId, expectedRevision: 3, "GUI:RestoreHistory");
        Assert.Equal(4, reRestoredTo2.SavedProject.Revision);
        Assert.Equal("State2", reRestoredTo2.SavedProject.Notes);
    }

    [Fact]
    public void Repository_HistoryGenerationLimit_TrimsOldestEntries()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir, maxHistoryGenerations: 3);
        var path = Path.Combine(_tempDir, "trim.pdes.json");

        var current = repo.Create(path, PlaneProject.CreateNew("TrimTest") with { Notes = "R1" }).SavedProject;
        for (var rev = 2; rev <= 5; rev++)
        {
            current = repo.Save(path, current with { Notes = $"R{rev}" }, expectedRevision: rev - 1).SavedProject;
        }

        Assert.Equal(5, current.Revision);

        var history = repo.ListHistory(path);
        Assert.Equal(3, history.Count);

        var keptRevisions = history.Select(h => h.Revision).OrderBy(r => r).ToArray();
        Assert.Equal(new long[] { 3, 4, 5 }, keptRevisions);

        var historyDir = Path.Combine(_tempDir, ".planedesign_history", current.ProjectId.ToString("D"));
        Assert.Equal(3, Directory.GetFiles(historyDir, "*.gz").Length);
    }

    [Fact]
    public void Repository_SaveAs_RenumbersProjectIdAndIsolatesHistoryDirectory()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var pathA = Path.Combine(_tempDir, "projectA.pdes.json");
        var pathB = Path.Combine(_tempDir, "projectB.pdes.json");

        var projA1 = repo.Create(pathA, PlaneProject.CreateNew("ProjectA")).SavedProject;
        var projA2 = repo.Save(pathA, projA1 with { Notes = "A-rev2" }, expectedRevision: 1).SavedProject;

        var saveAsResult = repo.SaveAs(pathB, projA2, "GUI:SaveAs");
        var projB = saveAsResult.SavedProject;

        Assert.NotEqual(Guid.Empty, projB.ProjectId);
        Assert.NotEqual(projA2.ProjectId, projB.ProjectId);

        var loadedA = repo.Load(pathA).Project;
        var loadedB = repo.Load(pathB).Project;
        Assert.Equal(projA2.ProjectId, loadedA.ProjectId);
        Assert.Equal(projB.ProjectId, loadedB.ProjectId);

        var historyA = repo.ListHistory(pathA);
        var historyB = repo.ListHistory(pathB);
        Assert.Equal(2, historyA.Count);
        Assert.All(historyA, h => Assert.Equal(projA2.ProjectId, h.ProjectId));
        Assert.Single(historyB);
        Assert.Equal(projB.ProjectId, historyB[0].ProjectId);

        var dirA = Path.Combine(_tempDir, ".planedesign_history", projA2.ProjectId.ToString("D"));
        var dirB = Path.Combine(_tempDir, ".planedesign_history", projB.ProjectId.ToString("D"));
        Assert.NotEqual(dirA, dirB);
        Assert.True(Directory.Exists(dirA));
        Assert.True(Directory.Exists(dirB));
    }

    [Fact]
    public void PathNormalizer_WindowsAndWslPaths_ProduceIdenticalCanonicalAndLockKeys()
    {
        const string winPath = @"C:\Users\Ykawa\foo.pdes.json";
        const string wslPath = "/mnt/c/Users/Ykawa/foo.pdes.json";
        const string winLower = @"c:\users\ykawa\foo.pdes.json";

        var keyWin = PathNormalizer.ToCanonicalComparisonKey(winPath);
        var keyWsl = PathNormalizer.ToCanonicalComparisonKey(wslPath);
        var keyLower = PathNormalizer.ToCanonicalComparisonKey(winLower);

        Assert.Equal(keyWin, keyWsl);
        Assert.Equal(keyWin, keyLower);

        var lockWin = PathNormalizer.ComputeLockKey(winPath);
        var lockWsl = PathNormalizer.ComputeLockKey(wslPath);
        Assert.Equal(lockWin, lockWsl);
    }

    [Fact]
    public void PathNormalizer_EnsureWithinAllowedRoot_BlocksTraversalAndAllowsChild()
    {
        var allowedRoot = Path.Combine(_tempDir, "workspace");
        Directory.CreateDirectory(allowedRoot);

        var validChild = Path.Combine(allowedRoot, "sub", "plane.pdes.json");
        var normalized = PathNormalizer.EnsureWithinAllowedRoot(validChild, allowedRoot);
        Assert.StartsWith(PathNormalizer.NormalizeToHostPath(allowedRoot), normalized, StringComparison.Ordinal);

        var traversalPath = Path.Combine(allowedRoot, "..", "outside.pdes.json");
        Assert.Throws<PathAccessDeniedException>(() => PathNormalizer.EnsureWithinAllowedRoot(traversalPath, allowedRoot));

        var repo = new ProjectRepository(allowedRoot: allowedRoot);
        Assert.Throws<PathAccessDeniedException>(
            () => repo.Create(traversalPath, PlaneProject.CreateNew("Blocked")));
    }

    [Fact]
    public void Serializer_And_Repository_RejectNullPartsAndInvalidUtf8Bytes()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var path = Path.Combine(_tempDir, "corrupted.pdes.json");

        var validJson = ProjectSerializer.Serialize(PlaneProject.CreateNew("ValidBase"));
        var nullPartsJson = Regex.Replace(
            validJson,
            "\"parts\"\\s*:\\s*\\[\\s*\\]",
            "\"parts\": null",
            RegexOptions.IgnoreCase);
        Assert.NotEqual(validJson, nullPartsJson);

        Assert.Throws<ProjectCorruptedException>(
            () => ProjectSerializer.Deserialize(nullPartsJson, path));

        var invalidUtf8Bytes = new byte[] { (byte)'{', 0xFF, 0xFE, 0x80, (byte)'}' };
        File.WriteAllBytes(path, invalidUtf8Bytes);
        Assert.Throws<ProjectCorruptedException>(() => repo.Load(path));
    }

    [Fact]
    public void Repository_DiscoverAndRecoverFromHistory_HandlesCorruptedSnapshotAndMainFileLoss()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var path = Path.Combine(_tempDir, "recover.pdes.json");

        var rev1 = repo.Create(path, PlaneProject.CreateNew("Recoverable") with { Notes = "Rev1Notes" }).SavedProject;
        var rev2 = repo.Save(path, rev1 with { Notes = "Rev2Notes" }, expectedRevision: 1).SavedProject;

        // 壊れた履歴 .json.gz を 1 件混入させる
        var historyDir = Path.Combine(_tempDir, ".planedesign_history", rev1.ProjectId.ToString("D"));
        var corruptSnapshotPath = Path.Combine(historyDir, "rev0000000099_corrupt000000.json.gz");
        File.WriteAllBytes(corruptSnapshotPath, [0x1F, 0x8B, 0x00, 0xFF, 0x12, 0x34]);

        // 本体を破損させた状態から Discover -> ListHistoryByProjectId -> RecoverFromHistory で復旧
        File.WriteAllText(path, "{ broken json");
        var discoveredIds = repo.DiscoverHistoryProjectIds(path);
        var discoveredId = Assert.Single(discoveredIds);
        Assert.Equal(rev1.ProjectId, discoveredId);

        var listResult = repo.ListHistoryByProjectId(path, discoveredId);
        Assert.Equal(2, listResult.Entries.Count);
        Assert.NotEmpty(listResult.Warnings);

        var rev2Entry = Assert.Single(listResult.Entries, e => e.Revision == 2);
        var recovered = repo.RecoverFromHistory(path, discoveredId, rev2Entry.EntryId, "GUI:RecoverFromCorrupt");
        Assert.Equal(3, recovered.SavedProject.Revision);
        Assert.Equal("Rev2Notes", recovered.SavedProject.Notes);
        Assert.NotEmpty(recovered.Warnings);
        Assert.Equal("Rev2Notes", repo.Load(path).Project.Notes);

        // 本体ファイルを削除した状態からも復旧でき、Revision がさらに単調増加することを検証
        File.Delete(path);
        var listAfterDelete = repo.ListHistoryByProjectId(path, discoveredId);
        var rev1Entry = Assert.Single(listAfterDelete.Entries, e => e.Revision == 1);

        var recoveredAfterDelete = repo.RecoverFromHistory(path, discoveredId, rev1Entry.EntryId, "GUI:RecoverFromDelete");
        Assert.Equal(4, recoveredAfterDelete.SavedProject.Revision);
        Assert.Equal("Rev1Notes", recoveredAfterDelete.SavedProject.Notes);
        Assert.Equal("Rev1Notes", repo.Load(path).Project.Notes);
    }

    [Fact]
    public void PathNormalizer_BlocksWslParentTraversalAndExternalSymlinks()
    {
        var allowedRoot = Path.Combine(_tempDir, "sandbox");
        var outsideDir = Path.Combine(_tempDir, "outside");
        Directory.CreateDirectory(allowedRoot);
        Directory.CreateDirectory(outsideDir);

        Assert.Throws<PathAccessDeniedException>(
            () => PathNormalizer.EnsureWithinAllowedRoot("/mnt/c/../etc/passwd", "/mnt/c"));
        Assert.Throws<PathAccessDeniedException>(
            () => PathNormalizer.EnsureWithinAllowedRoot("/mnt/c/../etc/passwd", allowedRoot));

        var symlinkInRoot = Path.Combine(allowedRoot, "escape_link");
        Directory.CreateSymbolicLink(symlinkInRoot, outsideDir);

        var escapedFile = Path.Combine(symlinkInRoot, "secret.pdes.json");
        Assert.Throws<PathAccessDeniedException>(
            () => PathNormalizer.EnsureWithinAllowedRoot(escapedFile, allowedRoot));

        var repo = new ProjectRepository(allowedRoot: allowedRoot);
        Assert.Throws<PathAccessDeniedException>(
            () => repo.Create(escapedFile, PlaneProject.CreateNew("SymlinkEscape")));
    }

    [Fact]
    public async Task ProjectLock_SerializesConcurrentTasksAndTimesOutWhenHeld()
    {
        var lockTarget = Path.Combine(_tempDir, "locked.pdes.json");

        // ロック保持中の短タイムアウト取得は TimeoutException
        using (var heldLock = ProjectLock.Acquire(lockTarget, TimeSpan.FromSeconds(5)))
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                Task.Run(() =>
                {
                    using var contender = ProjectLock.Acquire(lockTarget, TimeSpan.FromMilliseconds(80));
                }));
        }

        // 複数並列タスクが同時にロック要求してもクリティカルセクションが直列化されること
        const int workerCount = 6;
        var active = 0;
        var maxObservedActive = 0;
        var completed = 0;

        var tasks = Enumerable.Range(0, workerCount).Select(_ => Task.Run(() =>
        {
            using var lck = ProjectLock.Acquire(lockTarget, TimeSpan.FromSeconds(10));
            var nowActive = Interlocked.Increment(ref active);
            maxObservedActive = Math.Max(Volatile.Read(ref maxObservedActive), nowActive);
            Thread.Sleep(15);
            Interlocked.Increment(ref completed);
            Interlocked.Decrement(ref active);
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(1, maxObservedActive);
        Assert.Equal(workerCount, completed);
    }

    [Fact]
    public void Repository_SaveAs_DefaultOverwriteFalse_ThrowsIOExceptionWhenTargetExists()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var pathA = Path.Combine(_tempDir, "source.pdes.json");
        var pathB = Path.Combine(_tempDir, "existing_target.pdes.json");

        var projA = repo.Create(pathA, PlaneProject.CreateNew("Source")).SavedProject;
        repo.Create(pathB, PlaneProject.CreateNew("ExistingTarget"));

        Assert.Throws<IOException>(() => repo.SaveAs(pathB, projA));
    }
}
