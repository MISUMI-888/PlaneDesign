using System.Text.Json;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;
using PlaneDesign.Core.Sync;
using PlaneDesign.Mcp.Protocol;
using PlaneDesign.Mcp.Tools;
using Xunit;

namespace PlaneDesign.Tests;

public sealed class SyncAndConflictTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<IDisposable> _disposables = [];

    public SyncAndConflictTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PlaneDesignSyncTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        for (var i = _disposables.Count - 1; i >= 0; i--)
        {
            try
            {
                _disposables[i].Dispose();
            }
            catch
            {
                // テスト後始末のため例外は抑止
            }
        }

        _disposables.Clear();

        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // テスト後始末のため例外は抑止
        }
    }

    private T Track<T>(T disposable) where T : IDisposable
    {
        _disposables.Add(disposable);
        return disposable;
    }

    private DocumentSessionController CreateController(ProjectRepository repo, int debounceMs = 100) =>
        Track(new DocumentSessionController(repo, debounceMs: debounceMs));

    private static JsonElement ToJsonElement(object payload) =>
        JsonSerializer.SerializeToElement(payload);

    private static McpToolExecutionResult CallMcpTool(
        McpToolRegistry registry,
        string toolName,
        object arguments)
    {
        var result = registry.CallTool(toolName, ToJsonElement(arguments));
        Assert.False(result.IsError, $"MCP tool '{toolName}' returned error: {JsonSerializer.Serialize(result.Payload)}");
        return result;
    }

    private static async Task<T> AwaitWithTimeoutAsync<T>(
        Task<T> task,
        int timeoutMs,
        string description)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            return await task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new TimeoutException($"Timed out after {timeoutMs}ms waiting for: {description}.", ex);
        }
    }

    private static async Task<ExternalConflictInfo> TriggerAndWaitForConflictAsync(
        DocumentSessionController controller,
        Action externalAction,
        int timeoutMs = 5000)
    {
        var tcs = new TaskCompletionSource<ExternalConflictInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnConflict(object? sender, ExternalConflictInfo info)
        {
            tcs.TrySetResult(info);
        }

        controller.ConflictDetected += OnConflict;
        try
        {
            externalAction();

            if (controller.State == SyncState.ExternalConflict && controller.PendingConflict is not null)
            {
                return controller.PendingConflict;
            }

            return await AwaitWithTimeoutAsync(tcs.Task, timeoutMs, "ConflictDetected event").ConfigureAwait(false);
        }
        finally
        {
            controller.ConflictDetected -= OnConflict;
        }
    }

    private static async Task<FileIssueInfo> TriggerAndWaitForFileIssueAsync(
        DocumentSessionController controller,
        Action externalAction,
        SyncState expectedKind,
        int timeoutMs = 5000)
    {
        var tcs = new TaskCompletionSource<FileIssueInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnIssue(object? sender, FileIssueInfo info)
        {
            if (info.IssueKind == expectedKind)
            {
                tcs.TrySetResult(info);
            }
        }

        controller.FileIssueDetected += OnIssue;
        try
        {
            externalAction();

            if (controller.State == expectedKind && controller.PendingFileIssue is not null)
            {
                return controller.PendingFileIssue;
            }

            return await AwaitWithTimeoutAsync(tcs.Task, timeoutMs, $"FileIssueDetected ({expectedKind})").ConfigureAwait(false);
        }
        finally
        {
            controller.FileIssueDetected -= OnIssue;
        }
    }

    private static async Task WaitForConditionAsync(
        Func<bool> predicate,
        int timeoutMs,
        string description)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }

        if (!predicate())
        {
            throw new TimeoutException($"Timed out after {timeoutMs}ms waiting for condition: {description}.");
        }
    }

    private (ProjectRepository Repo, McpToolRegistry Registry, string ProjectPath, PlaneProject InitialProject) SetupProject(
        string fileName,
        string notes = "Initial")
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var registry = new McpToolRegistry(_tempDir);
        var projectPath = Path.Combine(_tempDir, fileName);
        var initial = PlaneProject.CreateNew("SyncTestPlane") with { Notes = notes };
        var created = repo.Create(projectPath, initial, "Test:Create");
        return (repo, registry, projectPath, created.SavedProject);
    }

    #region Scenario 1 — GUI 未保存編集中の MCP 更新 (External conflict & 3 resolutions)

    [Fact]
    public async Task Scenario1_ExternalConflict_LoadExternal_AdoptsDiskAndPushesDirtyLocalToUndoStack()
    {
        var (repo, registry, projectPath, _) = SetupProject("conflict_load_external.pdes.json");
        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);
        Assert.Equal(1, controller.CurrentProject.Revision);

        var localEdited = controller.CurrentProject with { Notes = "Local unsaved edit" };
        controller.ApplyLocalEdit(localEdited, "Edit notes locally");
        Assert.True(controller.HasUnsavedChanges);
        Assert.Equal(SyncState.Dirty, controller.State);

        var conflict = await TriggerAndWaitForConflictAsync(controller, () =>
        {
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 15.0,
                pressure_hpa = 1005.0
            });
        });

        Assert.Equal(SyncState.ExternalConflict, controller.State);
        Assert.NotNull(controller.PendingConflict);
        Assert.Equal(2, conflict.DiskRevision);
        Assert.Equal(2, controller.PendingConflict!.DiskRevision);
        Assert.Equal(15.0, conflict.DiskProject.AeroSettings.TemperatureC);

        controller.ResolveConflict(ConflictResolutionChoice.LoadExternal);

        Assert.Equal(SyncState.Clean, controller.State);
        Assert.False(controller.HasUnsavedChanges);
        Assert.Null(controller.PendingConflict);
        Assert.Equal(2, controller.CurrentProject.Revision);
        Assert.Equal(15.0, controller.CurrentProject.AeroSettings.TemperatureC);
        Assert.Equal("Initial", controller.CurrentProject.Notes);
        Assert.True(controller.CanUndo);

        Assert.True(controller.Undo());
        Assert.Equal("Local unsaved edit", controller.CurrentProject.Notes);
        Assert.True(controller.HasUnsavedChanges);
    }

    [Fact]
    public async Task Scenario1_ExternalConflict_KeepLocalAndOverwriteOnNextSave_OverwritesDiskAtRevision3()
    {
        var (repo, registry, projectPath, _) = SetupProject("conflict_keep_local.pdes.json");
        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);

        var localEdited = controller.CurrentProject with { Notes = "Local wins over external" };
        controller.ApplyLocalEdit(localEdited, "Local edit");
        Assert.True(controller.HasUnsavedChanges);

        var conflict = await TriggerAndWaitForConflictAsync(controller, () =>
        {
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 28.0,
                pressure_hpa = 1010.0
            });
        });

        Assert.Equal(SyncState.ExternalConflict, controller.State);
        Assert.Equal(2, conflict.DiskRevision);

        controller.ResolveConflict(ConflictResolutionChoice.KeepLocalAndOverwriteOnNextSave);

        Assert.Equal(SyncState.Dirty, controller.State);
        Assert.True(controller.HasUnsavedChanges);
        Assert.Null(controller.PendingConflict);
        Assert.Equal("Local wins over external", controller.CurrentProject.Notes);

        var saveResult = controller.Save("GUI:OverwriteConflict");

        Assert.Equal(SyncState.Clean, controller.State);
        Assert.False(controller.HasUnsavedChanges);
        Assert.Equal(3, saveResult.SavedProject.Revision);
        Assert.Equal(3, controller.CurrentProject.Revision);
        Assert.Equal("Local wins over external", controller.CurrentProject.Notes);

        var diskLoaded = repo.Load(projectPath);
        Assert.Equal(3, diskLoaded.Project.Revision);
        Assert.Equal("Local wins over external", diskLoaded.Project.Notes);
    }

    [Fact]
    public async Task Scenario1_ExternalConflict_SaveAsNewFile_CreatesNewProjectIdAndRev1LeavingOriginalAtRev2()
    {
        var (repo, registry, projectPath, initialProject) = SetupProject("conflict_save_as_orig.pdes.json");
        var newFilePath = Path.Combine(_tempDir, "conflict_save_as_copy.pdes.json");

        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);

        var localEdited = controller.CurrentProject with { Notes = "Forked local copy" };
        controller.ApplyLocalEdit(localEdited, "Local fork");

        var conflict = await TriggerAndWaitForConflictAsync(controller, () =>
        {
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 12.5,
                pressure_hpa = 1020.0
            });
        });

        Assert.Equal(SyncState.ExternalConflict, controller.State);
        Assert.Equal(2, conflict.DiskRevision);

        controller.ResolveConflict(ConflictResolutionChoice.SaveAsNewFile, saveAsPath: newFilePath);

        Assert.Equal(SyncState.Clean, controller.State);
        Assert.False(controller.HasUnsavedChanges);
        Assert.Null(controller.PendingConflict);
        Assert.Equal(1, controller.CurrentProject.Revision);
        Assert.NotEqual(initialProject.ProjectId, controller.CurrentProject.ProjectId);
        Assert.Equal("Forked local copy", controller.CurrentProject.Notes);

        var copiedOnDisk = repo.Load(newFilePath);
        Assert.Equal(1, copiedOnDisk.Project.Revision);
        Assert.Equal(controller.CurrentProject.ProjectId, copiedOnDisk.Project.ProjectId);
        Assert.Equal("Forked local copy", copiedOnDisk.Project.Notes);

        var originalOnDisk = repo.Load(projectPath);
        Assert.Equal(initialProject.ProjectId, originalOnDisk.Project.ProjectId);
        Assert.Equal(2, originalOnDisk.Project.Revision);
        Assert.Equal(12.5, originalOnDisk.Project.AeroSettings.TemperatureC);
    }

    #endregion

    #region Scenario 2 — MCP 連続書き込みのデバウンス & 自己書き込み識別

    [Fact]
    public async Task Scenario2_RapidMcpMutations_AreDebounced_AndSelfWriteIsIgnored()
    {
        var (repo, registry, projectPath, _) = SetupProject("debounce_selfwrite.pdes.json");
        var controller = CreateController(repo, debounceMs: 200);
        controller.Open(projectPath);
        Assert.Equal(SyncState.Clean, controller.State);
        Assert.Equal(1, controller.CurrentProject.Revision);

        var settledTcs = new TaskCompletionSource<PlaneProject>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStateChanged(object? sender, EventArgs e)
        {
            if (controller.CurrentProject.Revision >= 6)
            {
                settledTcs.TrySetResult(controller.CurrentProject);
            }
        }

        controller.ProjectStateChanged += OnStateChanged;
        try
        {
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 21.0,
                pressure_hpa = 1011.0
            });
            CallMcpTool(registry, "add_part", new
            {
                project_path = projectPath,
                kind = "fuselage",
                name = "Fuse1"
            });
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 22.0,
                pressure_hpa = 1012.0
            });
            CallMcpTool(registry, "add_part", new
            {
                project_path = projectPath,
                kind = "main_wing",
                name = "Wing1"
            });
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 25.0,
                pressure_hpa = 1015.0
            });

            if (controller.CurrentProject.Revision < 6)
            {
                await AwaitWithTimeoutAsync(settledTcs.Task, timeoutMs: 3000, "debounced ProjectStateChanged to rev 6");
            }
        }
        finally
        {
            controller.ProjectStateChanged -= OnStateChanged;
        }

        // 念のため追加の余剰リロードが発生しないか短時間確認
        await Task.Delay(250);

        Assert.Equal(6, controller.CurrentProject.Revision);
        Assert.Equal(25.0, controller.CurrentProject.AeroSettings.TemperatureC);
        Assert.Equal(2, controller.CurrentProject.Parts.Count);
        Assert.InRange(controller.ExternalReloadCount, 1, 4);
        Assert.True(controller.CanUndo);

        var reloadsBeforeSelfSave = controller.ExternalReloadCount;
        var selfWritesBeforeSave = controller.IgnoredSelfWriteCount;

        controller.ApplyLocalEdit(controller.CurrentProject with { Notes = "GUI self save" }, "GUI notes");
        var saveResult = controller.Save("GUI:Save");
        Assert.Equal(7, saveResult.SavedProject.Revision);

        await Task.Delay(400);
        await WaitForConditionAsync(
            () => controller.IgnoredSelfWriteCount > selfWritesBeforeSave,
            timeoutMs: 2000,
            "IgnoredSelfWriteCount to increment after GUI Save");

        Assert.True(controller.IgnoredSelfWriteCount >= 1);
        Assert.Equal(reloadsBeforeSelfSave, controller.ExternalReloadCount);
    }

    #endregion

    #region Scenario 3 — 破損 JSON・削除からの履歴復旧

    [Fact]
    public async Task Scenario3_CorruptedAndDeletedFile_TriggersFileIssueAndRecoversFromHistory()
    {
        var repo = new ProjectRepository(allowedRoot: _tempDir);
        var projectPath = Path.Combine(_tempDir, "recover_project.pdes.json");

        var wing = new WingPart
        {
            Id = Guid.NewGuid(),
            Name = "MainWing",
            Kind = PartKind.MainWing,
            Role = PartRole.MainWing
        };
        var initial = PlaneProject.CreateNew("RecoverablePlane") with
        {
            Notes = "InitialRev1"
        };
        var created = repo.Create(projectPath, initial, "Test:Create");
        var projectId = created.SavedProject.ProjectId;

        var rev2 = created.SavedProject with
        {
            Notes = "KnownStateRev2",
            Parts = [wing]
        };
        repo.Save(projectPath, rev2, expectedRevision: 1, operationSource: "Test:SaveRev2");

        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);
        Assert.Equal(2, controller.CurrentProject.Revision);

        // 3a. 破損 JSON からの復旧
        var corruptedIssue = await TriggerAndWaitForFileIssueAsync(
            controller,
            () => File.WriteAllText(projectPath, "{ invalid json"),
            SyncState.FileCorrupted);

        Assert.Equal(SyncState.FileCorrupted, controller.State);
        Assert.Equal(SyncState.FileCorrupted, corruptedIssue.IssueKind);
        Assert.Equal(projectId, corruptedIssue.DiscoveredProjectId);
        Assert.True(corruptedIssue.RecoverableHistory.Count >= 2);

        var latestAfterCorruption = corruptedIssue.RecoverableHistory
            .OrderByDescending(e => e.Revision)
            .First();

        var recovered1 = controller.RecoverFromHistory(projectId, latestAfterCorruption.EntryId);

        Assert.Equal(SyncState.Clean, controller.State);
        Assert.True(controller.CurrentProject.Revision >= 3);
        Assert.Equal(recovered1.SavedProject.Revision, controller.CurrentProject.Revision);
        Assert.Equal("KnownStateRev2", controller.CurrentProject.Notes);
        Assert.Single(controller.CurrentProject.Parts);

        using (var parsed = JsonDocument.Parse(File.ReadAllText(projectPath)))
        {
            Assert.Equal(controller.CurrentProject.Revision, parsed.RootElement.GetProperty("revision").GetInt64());
        }

        var reloadedAfterCorruption = repo.Load(projectPath);
        Assert.Equal(controller.CurrentProject.Revision, reloadedAfterCorruption.Project.Revision);

        // 3b. ファイル削除からの復旧
        var deletedIssue = await TriggerAndWaitForFileIssueAsync(
            controller,
            () => File.Delete(projectPath),
            SyncState.FileDeleted);

        Assert.Equal(SyncState.FileDeleted, controller.State);
        Assert.Equal(SyncState.FileDeleted, deletedIssue.IssueKind);
        Assert.Equal(projectId, deletedIssue.DiscoveredProjectId);
        Assert.True(deletedIssue.RecoverableHistory.Count >= 3);

        var latestAfterDeletion = deletedIssue.RecoverableHistory
            .OrderByDescending(e => e.Revision)
            .First();

        var recovered2 = controller.RecoverFromHistory(projectId, latestAfterDeletion.EntryId);

        Assert.Equal(SyncState.Clean, controller.State);
        Assert.True(File.Exists(projectPath));
        Assert.True(controller.CurrentProject.Revision >= 4);
        Assert.Equal(recovered2.SavedProject.Revision, controller.CurrentProject.Revision);
        Assert.Equal("KnownStateRev2", controller.CurrentProject.Notes);

        var reloadedAfterDeletion = repo.Load(projectPath);
        Assert.Equal(controller.CurrentProject.Revision, reloadedAfterDeletion.Project.Revision);
        Assert.Equal("KnownStateRev2", reloadedAfterDeletion.Project.Notes);
    }

    #endregion

    #region Scenario 4 — 履歴復元と GUI 再描画・Undo 整合

    [Fact]
    public void Scenario4_RestoreHistoryEntry_FiresStateChangedAndIntegratesWithUndoRedo()
    {
        var (repo, _, projectPath, _) = SetupProject("restore_undo_redo.pdes.json", notes: "StateA");
        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);
        Assert.Equal(1, controller.CurrentProject.Revision);
        Assert.Equal("StateA", controller.CurrentProject.Notes);

        controller.ApplyLocalEdit(controller.CurrentProject with { Notes = "StateB" }, "Update to StateB");
        var rev2Save = controller.Save("GUI:SaveStateB");
        Assert.Equal(2, rev2Save.SavedProject.Revision);
        Assert.Equal("StateB", controller.CurrentProject.Notes);

        var history = repo.ListHistory(projectPath);
        var entryRev1 = history.Single(e => e.Revision == 1);

        var stateChangedCount = 0;
        controller.ProjectStateChanged += (_, _) => Interlocked.Increment(ref stateChangedCount);

        var restored = controller.RestoreHistoryEntry(entryRev1.EntryId);

        Assert.True(Volatile.Read(ref stateChangedCount) >= 1);
        Assert.Equal(3, restored.SavedProject.Revision);
        Assert.Equal(3, controller.CurrentProject.Revision);
        Assert.Equal("StateA", controller.CurrentProject.Notes);
        Assert.Equal(SyncState.Clean, controller.State);
        Assert.True(controller.CanUndo);

        Assert.True(controller.Undo());
        Assert.Equal("StateB", controller.CurrentProject.Notes);
        Assert.True(controller.CanRedo);

        Assert.True(controller.Redo());
        Assert.Equal("StateA", controller.CurrentProject.Notes);
        Assert.Equal(3, controller.CurrentProject.Revision);
    }

    #endregion

    #region Regression Tests — ConflictId, SaveAs Overwrite, Duplicate Hash, FileIssue Recovery

    [Fact]
    public async Task ResolveConflict_SaveAsNewFile_WithOverwriteTrue_OverwritesExistingTargetAndClearsUndoStack()
    {
        var (repo, registry, projectPath, initialProject) = SetupProject("reg_saveas_overwrite_src.pdes.json");
        var existingTargetPath = Path.Combine(_tempDir, "reg_saveas_overwrite_target.pdes.json");
        var existingTarget = PlaneProject.CreateNew("ExistingTarget") with { Notes = "OldTargetContent" };
        repo.Create(existingTargetPath, existingTarget, "Test:CreateTarget");

        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);

        controller.ApplyLocalEdit(controller.CurrentProject with { Notes = "LocalOverwriteSaveAs" }, "Local edit");
        Assert.True(controller.CanUndo);

        var conflict = await TriggerAndWaitForConflictAsync(controller, () =>
        {
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 19.0,
                pressure_hpa = 1009.0
            });
        });

        Assert.NotEqual(Guid.Empty, conflict.ConflictId);

        controller.ResolveConflict(
            ConflictResolutionChoice.SaveAsNewFile,
            saveAsPath: existingTargetPath,
            overwrite: true,
            expectedConflictId: conflict.ConflictId);

        Assert.Equal(SyncState.Clean, controller.State);
        Assert.Null(controller.PendingConflict);
        Assert.False(controller.HasUnsavedChanges);
        Assert.False(controller.CanUndo);
        Assert.False(controller.CanRedo);
        Assert.Equal(PathNormalizer.NormalizeToHostPath(existingTargetPath), controller.CurrentFilePath);
        Assert.Equal(1, controller.CurrentProject.Revision);
        Assert.NotEqual(initialProject.ProjectId, controller.CurrentProject.ProjectId);
        Assert.Equal("LocalOverwriteSaveAs", controller.CurrentProject.Notes);

        var overwrittenOnDisk = repo.Load(existingTargetPath);
        Assert.Equal(controller.CurrentProject.ProjectId, overwrittenOnDisk.Project.ProjectId);
        Assert.Equal("LocalOverwriteSaveAs", overwrittenOnDisk.Project.Notes);
    }

    [Fact]
    public async Task ResolveConflict_StaleConflictId_IsIgnored()
    {
        var (repo, registry, projectPath, _) = SetupProject("reg_stale_conflict_id.pdes.json");
        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);

        controller.ApplyLocalEdit(controller.CurrentProject with { Notes = "LocalEditPreserved" }, "Local edit");

        var conflict = await TriggerAndWaitForConflictAsync(controller, () =>
        {
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 14.0,
                pressure_hpa = 1008.0
            });
        });

        Assert.Equal(SyncState.ExternalConflict, controller.State);
        Assert.NotNull(controller.PendingConflict);

        controller.ResolveConflict(
            ConflictResolutionChoice.LoadExternal,
            expectedConflictId: Guid.NewGuid());

        Assert.Equal(SyncState.ExternalConflict, controller.State);
        Assert.NotNull(controller.PendingConflict);
        Assert.Equal(conflict.ConflictId, controller.PendingConflict!.ConflictId);
        Assert.True(controller.HasUnsavedChanges);
        Assert.Equal("LocalEditPreserved", controller.CurrentProject.Notes);
    }

    [Fact]
    public async Task ResolveConflict_KeepLocal_DoesNotRetriggerConflictOnDuplicateSameHashEvent()
    {
        var (repo, registry, projectPath, _) = SetupProject("reg_keep_local_dup_event.pdes.json");
        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);

        controller.ApplyLocalEdit(controller.CurrentProject with { Notes = "KeepLocalEdit" }, "Local edit");

        var conflict = await TriggerAndWaitForConflictAsync(controller, () =>
        {
            CallMcpTool(registry, "set_aero_environment", new
            {
                project_path = projectPath,
                temperature_c = 27.0,
                pressure_hpa = 1018.0
            });
        });

        Assert.Equal(SyncState.ExternalConflict, controller.State);

        var retriggeredConflictCount = 0;
        controller.ConflictDetected += (_, _) => Interlocked.Increment(ref retriggeredConflictCount);

        controller.ResolveConflict(
            ConflictResolutionChoice.KeepLocalAndOverwriteOnNextSave,
            expectedConflictId: conflict.ConflictId);

        Assert.Equal(SyncState.Dirty, controller.State);
        Assert.Null(controller.PendingConflict);

        var selfWriteCountBefore = controller.IgnoredSelfWriteCount;
        controller.ProcessExternalFileEvent(new FileSyncEvent(
            FileSyncEventKind.Modified,
            projectPath,
            DateTimeOffset.UtcNow));

        await Task.Delay(150);

        Assert.Equal(0, Volatile.Read(ref retriggeredConflictCount));
        Assert.Equal(SyncState.Dirty, controller.State);
        Assert.Null(controller.PendingConflict);
        Assert.True(controller.IgnoredSelfWriteCount > selfWriteCountBefore);
    }

    [Fact]
    public async Task FileIssue_RestoringSameBytesExternally_RecoversBackToClean()
    {
        var (repo, _, projectPath, _) = SetupProject("reg_restore_same_bytes.pdes.json", notes: "OriginalHealthyState");
        var originalBytes = File.ReadAllBytes(projectPath);

        var controller = CreateController(repo, debounceMs: 80);
        controller.Open(projectPath);
        Assert.Equal(SyncState.Clean, controller.State);

        var deletedIssue = await TriggerAndWaitForFileIssueAsync(
            controller,
            () => File.Delete(projectPath),
            SyncState.FileDeleted);

        Assert.Equal(SyncState.FileDeleted, controller.State);
        Assert.Equal(SyncState.FileDeleted, deletedIssue.IssueKind);
        Assert.NotNull(controller.PendingFileIssue);

        File.WriteAllBytes(projectPath, originalBytes);

        await WaitForConditionAsync(
            () => controller.State == SyncState.Clean && controller.PendingFileIssue is null,
            timeoutMs: 5000,
            "controller to recover back to SyncState.Clean after restoring identical bytes");

        Assert.Equal(SyncState.Clean, controller.State);
        Assert.Null(controller.PendingFileIssue);
        Assert.False(controller.HasUnsavedChanges);
        Assert.Equal(1, controller.CurrentProject.Revision);
        Assert.Equal("OriginalHealthyState", controller.CurrentProject.Notes);
    }

    #endregion
}
