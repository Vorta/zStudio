using System.IO;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Windows;
using zStudio.Automation;
using zStudio.Core.Worlds;
using zStudio.Core;
using zStudio.Core.Sources;
using zStudio.Rendering;

namespace zStudio.Desktop;

/// <summary>
/// Source worlds: when the open root is a source project, a mission's world is shown as its build script assembles it
/// from the project's models, and edited by changing those sources. Every world of the project edits one
/// <see cref="SourceWorkspace"/>: one history, one save. Each edit rebuilds a private copy of the mission and replaces the
/// shown document, keeping the camera.
/// </summary>
public partial class MainWindow
{
    private Task sourceWorldWork = Task.CompletedTask;
    private (DocumentModel Document, SceneViewport.ViewPose View)? pendingSourceView;
    private SourceWorkspace? sourceWorkspace;
    internal Action<CancellationToken>? SourceChangesReading { get; set; }
    internal Action<string, CancellationToken>? SourceProjectReading { get; set; }
    internal Func<string, CancellationToken, Task<IReadOnlyList<string>>> ReadSourceWorldMissionsAsync { get; set; } =
        static (root, token) => Task.Run(() => SourceWorlds.Missions(root, token), token);

    private void RequireSourceRead(string root, long generation, CancellationToken token)
    {
        if (ViewModel.WorkspaceGeneration != generation || SourceProjectRoot != root)
            throw new StudioCommandException("context_changed", "The source project changed during inspection; retry for the current project.");
        token.ThrowIfCancellationRequested();
    }
    /// <summary>A world of the open project is rebuilding after an edit, undo, redo or reload; the project's other changes wait for it.</summary>
    private bool sourceWorkspaceBusy;
    private static string SourceWorldProblemFile(SourceWorldSession session) => Path.Combine(session.Root, SourceProject.GameGenFolder, session.Mission + ".gs");

    /// <summary>The workspace of the source project at <paramref name="root"/>; every open world of the project shares it.</summary>
    private SourceWorkspace SourceWorkspaceFor(string root)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        // A Discard whose release waited (for a rebuild or an opening) is carried out before a new world uses the workspace.
        if (sourceWorkspace != null && discardApprovedWorkspace is { } pending && pending.Workspace == sourceWorkspace && pending.Revision == sourceWorkspace.Revision
            && !sourceWorkspace.IsSaving && !sourceWorkspaceBusy && sourceWorldsOpening == 0 && !ViewModel.Documents.Any(d => d.SourceWorld?.Workspace == sourceWorkspace))
        { sourceWorkspace.Discard(); discardApprovedWorkspace = null; }
        else if (sourceWorkspace != null && discardApprovedWorkspace is { } waiting && waiting.Workspace == sourceWorkspace && waiting.Revision == sourceWorkspace.Revision
            && sourceWorkspace.Root.Equals(full, StringComparison.OrdinalIgnoreCase)
            && (sourceWorldsOpening > 0 || sourceWorkspaceBusy) && !ViewModel.Documents.Any(d => d.SourceWorld?.Workspace == sourceWorkspace))
            throw new StudioCommandException("busy", "The source project's discarded edits are still being dropped (a world was opening or rebuilding); try again in a moment.");
        if (sourceWorkspace?.Root.Equals(full, StringComparison.OrdinalIgnoreCase) == true) return sourceWorkspace;
        // Changing roots closes every document first, so a previous project's workspace has no world left to lose edits of.
        if (sourceWorkspace != null && ViewModel.Documents.Any(d => d.SourceWorld?.Workspace == sourceWorkspace))
            throw new StudioCommandException("busy", "Close the other source project's worlds first.");
        try { sourceWorkspace = new SourceWorkspace(full, SourceSaver); }
        catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
        // A project opened as a plain folder that is a link or below one: its edits would be written through the link.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new StudioCommandException("io_failed", ex.Message); }
        var workspace = sourceWorkspace;
        // A file an open resource or content editor holds unsaved changes of cannot also change in the workspace.
        workspace.EditGuard = relative =>
        {
            string path = SourceProject.Resolve(workspace.Root, relative);
            return ViewModel.Documents.FirstOrDefault(d => d.SourceWorld == null && !d.IsDisposed && d.IsDirty && Path.GetFullPath(d.Path).Equals(path, StringComparison.OrdinalIgnoreCase)) is { } open
                ? $"{relative} is open with unsaved edits ({open.Title.TrimEnd(' ', '*')}); save or close it first." : null;
        };
        return sourceWorkspace;
    }
    /// <summary>When no world of the project is open any more, its unsaved edits go with the last one (its close was confirmed).</summary>
    private void ReleaseUnusedSourceWorkspace()
    {
        if (sourceWorkspace == null || sourceWorkspaceBusy || sourceWorldsOpening > 0 || ViewModel.Documents.Any(d => d.SourceWorld?.Workspace == sourceWorkspace)) return;
        if (sourceWorkspace.IsDirty)
        {
            // Unsaved edits go only with an explicit Discard of this workspace at its current state; otherwise they stay
            // for the project's next world.
            if (sourceWorkspace.IsSaving || discardApprovedWorkspace is not { } approved || approved.Workspace != sourceWorkspace || approved.Revision != sourceWorkspace.Revision) return;
            sourceWorkspace.Discard();
        }
        sourceWorkspace = null; discardApprovedWorkspace = null;
    }
    /// <summary>
    /// A world of the project is opening or rebuilding: closing the last open world now could not carry out its decision
    /// (the opening would show the edits; a failed rebuild's take-back would change what Discard approved).
    /// </summary>
    private bool SourceWorldPending(DocumentModel doc) => doc.SourceWorld != null && (sourceWorldsOpening > 0 || sourceWorkspaceBusy);
    /// <summary>
    /// A Discard approval belongs to the close that asked for it: when a world of its workspace is still open, the close
    /// did not happen (cancelled, superseded), and a later close asks again.
    /// </summary>
    private void ForgetStaleDiscardApproval()
    {
        if (discardApprovedWorkspace is { } approved && ViewModel.Documents.Any(d => !d.IsDisposed && d.SourceWorld?.Workspace == approved.Workspace)) discardApprovedWorkspace = null;
    }
    /// <summary>The document a source world shows now: a draft commit or another edit may have rebuilt it.</summary>
    private DocumentModel LiveDocument(DocumentModel doc) =>
        doc.IsDisposed && doc.SourceWorld?.Owner is { IsDisposed: false } owner && ViewModel.Documents.Contains(owner) ? owner : doc;
    /// <summary>Whether another open world of the same project keeps its edits when <paramref name="doc"/> closes.</summary>
    private bool OtherSourceWorldOpen(DocumentModel doc) => doc.SourceWorld is { } world &&
        ViewModel.Documents.Any(d => d != doc && !d.IsDisposed && d.SourceWorld is { IsDisposed: false } other && other != world && other.Workspace == world.Workspace);

    private DocumentModel? OpenSourceWorld(string root, string mission) => ViewModel.Documents.FirstOrDefault(d => !d.IsDisposed && d.SourceWorld is { IsDisposed: false } world &&
        world.Mission.Equals(mission, StringComparison.OrdinalIgnoreCase) && world.Root.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), StringComparison.OrdinalIgnoreCase));

    /// <summary>Return to the source map picker, sharing the GUI's explicit close decision and MCP's refusal policy.</summary>
    private async Task<bool> ReturnToSourceMapsAsync(bool automation, CancellationToken token)
    {
        string root = SourceProjectRoot ?? throw new StudioCommandException("no_project", "Open a source project first.");
        long workspace = ViewModel.WorkspaceGeneration;
        if (automation) RequireNoDrafts();
        else if (ViewModel.ResolveDraftsAsync != null && !await ViewModel.ResolveDraftsAsync()) return false;
        RequireSourceRead(root, workspace, token);
        long navigation = ViewModel.BeginNavigation(token); // Also supersedes an opening when the picker has no document yet.
        if (!await CloseSourceMapForNavigationAsync(automation, root, workspace, navigation, token)) return false;
        sourceMapOpening = null;
        UpdateSourceMapPresentation(); ArrangeWorkspace();
        ViewModel.Status = "Choose a map";
        return true;
    }

    private async Task<bool> CloseSourceMapForNavigationAsync(bool automation, string root, long workspace, long navigation, CancellationToken token)
    {
        var doc = ViewModel.Documents.SingleOrDefault(d => d.SourceWorld != null && !d.IsDisposed);
        if (doc == null) return true;
        RequireCurrent();
        if (automation)
        {
            RequireNoDrafts();
            if (doc.IsDirty) throw new StudioCommandException("unsaved_changes", "Save the source project's changes or explicitly close this map with discard=true before opening another map.");
            if (sourceWorkspaceBusy || doc.SourceWorld?.IsRebuilding == true)
                throw new StudioCommandException("busy", "Wait for the source map rebuild to finish before closing it.");
        }
        else
        {
            ViewModel.CloseDecisionsStarting?.Invoke();
            if (!await ConfirmDocumentCloseAsync(doc)) return false;
            RequireCurrent();
            if (doc.ApprovedCloseRevision != doc.Revision)
                throw new StudioCommandException("revision_conflict", "The map changed after its close decision; its current edits were retained.");
        }
        RequireNoDrafts();
        ViewModel.CloseResolved(doc);
        return true;

        void RequireCurrent()
        {
            RequireZmapCommand("navigation");
            RequireSourceRead(root, workspace, token);
            if (ViewModel.NavigationGeneration != navigation || doc.IsDisposed || !ViewModel.Documents.Contains(doc))
                throw new StudioCommandException("context_changed", "A newer navigation superseded this map close; its current state was retained.");
        }
    }

    /// <summary>Opens (or activates) the world <paramref name="mission"/> builds from the open source project.</summary>
    /// <param name="automation">An MCP request: changing the shown document would ask about or commit unfinished GUI input
    /// (DocumentChanged resolves preview and scene-card drafts), so pending drafts refuse it before activation and again
    /// before a built world is published.</param>
    private async Task<DocumentModel> OpenSourceWorldAsync(string mission, CancellationToken token, bool automation = false, string? sourceMission = null)
    {
        // The shared opening owns this presentation until preview preparation completes.
        // An older request must not clear a newer request's loading screen.
        object opening = new();
        sourceMapOpening = ViewModel.IsSourceProject && ViewModel.SelectedDocument == null ? opening : null;
        // A failure an earlier opening left without entering its map is stale: this opening's load reports its own.
        if (sourceMapOpening != null) pendingPreviewFailure = null;
        UpdateSourceMapPresentation(); ArrangeWorkspace();
        try { return await OpenSourceWorldCoreAsync(mission, token, automation, sourceMission); }
        finally
        {
            if (ReferenceEquals(sourceMapOpening, opening))
            {
                sourceMapOpening = null;
                UpdateSourceMapPresentation(); ArrangeWorkspace();
            }
        }
    }

    private async Task<DocumentModel> OpenSourceWorldCoreAsync(string mission, CancellationToken token, bool automation, string? sourceMission)
    {
        string root = SourceProjectRoot ?? throw new StudioCommandException("no_project", "Open a source project (a folder with data and gamegen) first.");
        long workspace = ViewModel.WorkspaceGeneration;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, ViewModel.WorkspaceToken, shutdownToken);
        token = cancellation.Token;
        if (!automation && ViewModel.ResolveDraftsAsync != null && !await ViewModel.ResolveDraftsAsync())
            throw new StudioCommandException("canceled", "Map navigation was canceled; the current map was retained.");
        RequireSourceRead(root, workspace, token);
        var capturedProject = sourceWorkspace;
        long navigation = ViewModel.BeginNavigation(token);
        mission = mission.Trim().ToLowerInvariant();
        IReadOnlyList<string> missions;
        try { missions = SourceGameProfile.WorldMaps(await ReadSourceWorldMissionsAsync(root, token), ViewModel.SourceGame); }
        catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new StudioCommandException("io_failed", ex.Message); }
        // A same-path reopen is a different workspace too. Check before activating an existing document or
        // acquiring the source workspace, not only after building against whichever root is current then.
        RequireOpening();
        // Another first opening may establish the shared project while this scan runs. Only an already captured
        // workspace has an identity to preserve; root/generation still reject a same-path reopen in either case.
        if (capturedProject != null && !ReferenceEquals(sourceWorkspace, capturedProject))
            throw new StudioCommandException("context_changed", "The source workspace changed while its worlds were being read.");
        if (!missions.Contains(mission, StringComparer.OrdinalIgnoreCase))
            throw new StudioCommandException("invalid_argument", missions.Count == 0 ? "This project has no map folders with matching gamegen/mN.gs scripts." : $"This project has no {mission} map. Use source_world_list for available maps.");
        if (OpenSourceWorld(root, mission) is { } open)
        {
            if (automation) RequireNoDrafts();
            if (sourceMission != null) open = await SelectSourceMissionAsync(open, sourceMission, token);
            ViewModel.SelectedDocument = open; SelectNavigatorSection(1); CommitRunningJob();
            await CompleteSourceWorldPresentationAsync(open);
            return open;
        }
        RequireNoDrafts();
        // Clean maps stay visible while the replacement builds. An explicit Save/Discard closes a dirty map first,
        // so the new build cannot accidentally carry changes the user chose to discard into another mission.
        var previous = ViewModel.Documents.SingleOrDefault(d => d.SourceWorld != null && !d.IsDisposed);
        if (previous?.IsDirty == true)
        {
            if (!await CloseSourceMapForNavigationAsync(automation, root, workspace, navigation, token))
                throw new StudioCommandException("canceled", "Map navigation was canceled; the current map was retained.");
            navigation = ViewModel.BeginNavigation(token);
            previous = null;
        }
        long previousRevision = previous?.Revision ?? 0;
        var project = SourceWorkspaceFor(root);
        string sourceMapPath = SourceProject.Resolve(root, $"gamegen/{mission}.gs");
        if (sourceMission == null && ViewModel.SourceGame == GameVariant.MechWarrior3 && ViewModel.Settings.SourceMissions.TryGetValue(sourceMapPath, out var remembered)
            && SourceGameProfile.Missions(project, mission, token).Any(c => c.SourceMission.Equals(remembered, StringComparison.OrdinalIgnoreCase))) sourceMission = remembered;
        // Until the world's document exists, the opening holds the workspace: closing another document must not release it.
        sourceWorldsOpening++;
        SourceWorldSession session;
        try { session = await Task.Run(() => new SourceWorldSession(project, mission, token, sourceMission), token); }
        catch (InvalidDataException ex) { sourceWorldsOpening--; ReleaseUnusedSourceWorkspace(); throw new StudioCommandException("invalid_argument", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { sourceWorldsOpening--; ReleaseUnusedSourceWorkspace(); throw new StudioCommandException("io_failed", ex.Message); }
        catch { sourceWorldsOpening--; ReleaseUnusedSourceWorkspace(); throw; }
        DocumentModel? doc = null;
        try
        {
            RequireOpening();
            var built = await BuildSourceWorldAsync(session, token, navigation: navigation);
            RequireOpening();
            if (!ReferenceEquals(sourceWorkspace, project)) throw new StudioCommandException("context_changed", "The source workspace changed while the world was building.");
            // Input may have arrived while the world built; publishing (or activating) a world would decide it.
            if (automation) RequireNoDrafts();
            if (previous != null)
            {
                RequireNoDrafts();
                if (previous.IsDisposed || !ViewModel.Documents.Contains(previous) || previous.Revision != previousRevision || previous.IsDirty)
                    throw new StudioCommandException("revision_conflict", "The current map changed while another map was building; its edits were retained.");
            }
            if (OpenSourceWorld(root, mission) is { } other)
            {
                session.Dispose(); ViewModel.SelectedDocument = other; CommitRunningJob();
                await CompleteSourceWorldPresentationAsync(other);
                return other;
            }
            doc = new DocumentModel(built.World, session, built.Build, built.Revision);
            sourceWorldModels.Add(doc, built.Model);
            session.SetLookupBaseline(built.Build, ((SourceSceneSnapshot)built.World).World);
            ReportSourceBuild(session, built.Build);
            if (previous != null) ViewModel.CloseResolved(previous);
            ViewModel.AddDocument(doc, true);
            ReconcileTerrainPresentation(doc, built.Terrain);
            CommitRunningJob();
            SelectNavigatorSection(1);
            if (await CompleteSourceWorldPresentationAsync(doc)) ViewModel.Status = $"Built the {mission} world from its sources";
            return doc;
        }
        catch (Exception ex)
        {
            if (doc == null) session.Dispose();
            else if (!ViewModel.Documents.Contains(doc)) doc.Dispose();
            // The status showed the build's progress.
            if (ViewModel.WorkspaceGeneration == workspace && ViewModel.NavigationGeneration == navigation && SourceProjectRoot == root && !shutdownToken.IsCancellationRequested)
                ViewModel.Status = Bounded($"The {mission} world did not open: {ex.Message}");
            throw;
        }
        finally { sourceWorldsOpening--; ReleaseUnusedSourceWorkspace(); }

        void RequireOpening()
        {
            RequireZmapCommand("navigation");
            RequireSourceRead(root, workspace, token);
            // A newer root or file can still be in preflight, before the workspace changes.
            if (ViewModel.NavigationGeneration != navigation)
                throw new StudioCommandException("context_changed", "A newer workspace navigation superseded this world opening.");
        }
    }
    private int sourceWorldsOpening;
    /// <summary>
    /// Publication has already accepted this world. Presentation must finish before its command completes, but a
    /// preview failure or late request cancellation cannot undo that publication. Wait only for this document's
    /// captured transition, and let later navigation keep its own status.
    /// </summary>
    private async Task<bool> CompleteSourceWorldPresentationAsync(DocumentModel doc)
    {
        if (ViewModel.SelectedDocument != doc || shownDocument != doc) return false;
        long generation = documentPreviewGeneration, navigation = ViewModel.NavigationGeneration;
        var selected = doc.SelectedAsset;
        var work = pendingPreviewDocument == doc ? pendingDocumentPreview ?? previewWork : previewWork;
        try { await work; }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // DocumentChanged/ShowAssetCore report presentation failures for both GUI and MCP callers.
            return false;
        }
        return Current();

        bool Current() => !shutdownToken.IsCancellationRequested && !doc.IsDisposed &&
            ViewModel.SelectedDocument == doc && shownDocument == doc && ViewModel.Documents.Contains(doc) &&
            generation == documentPreviewGeneration && navigation == ViewModel.NavigationGeneration && ReferenceEquals(selected, doc.SelectedAsset);
    }
    private TaskCompletionSource? sourceRebuild;
    /// <summary>
    /// Marks the project rebuilding a world after an edit or reload (or done): commands, Properties input for source worlds
    /// (typing then would count as unfinished input and take the edit back) and waiters follow it.
    /// </summary>
    private void SetSourceRebuilding(SourceWorldSession session, bool rebuilding)
    {
        session.IsRebuilding = sourceWorkspaceBusy = rebuilding;
        if (shownDocument?.SourceWorld != null) SetSceneControlsEnabled(!rebuilding && retiringScene == null);
        if (rebuilding) sourceRebuild ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        else { var done = sourceRebuild; sourceRebuild = null; done?.TrySetResult(); }
        UpdateDocumentCommands();
        ApplyTerrainBrush(scene);
        UpdateAiPathPanel();
        UpdateParachutePanel();
        UpdateReloadingView();
        // The zone or network card takes no input until the rebuilt world shows it again.
        if (sectionCard != null) sectionCard.IsEnabled = !rebuilding;
        // The card's fields follow too, whoever started the rebuild (an MCP edit, Undo, a Blender update).
        if (shownDocument?.SourceWorld == session && CurrentInspectionCard is { ObjectEditor: not null } card && !card.HasObjectDraft) card.Refresh();
        // The player tank's radios wait for the rebuilt world.
        else if (shownDocument?.SourceWorld == session) RefreshPlayerTankViews();
    }
    /// <summary>
    /// Completes when no world of the project rebuilds (after a scene-card edit, undo, stroke, Properties or MCP edit) and no
    /// save of the project is writing its files.
    /// </summary>
    private async Task SourceWorldsIdleAsync()
    {
        // Only its end is awaited: its own caller reported how it ended, which must not fail every later wait.
        for (Task work = sourceWorldWork; ; work = sourceWorldWork)
        {
            await work.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (work == sourceWorldWork) break; // Work started meanwhile is waited for too.
        }
        while (sourceRebuild is { } rebuilding) await rebuilding.Task;
        while (!sourceSaveWork.IsCompleted) await sourceSaveWork;
    }
    /// <summary>Cancels the builds of every open source world (a second request to close the application while it waits).</summary>
    private void CancelSourceBuilds()
    {
        foreach (var world in ViewModel.Documents.Select(d => d.SourceWorld).OfType<SourceWorldSession>().Distinct()) world.Building?.Cancel();
    }
    /// <summary>Properties of a source world takes no input while the project rebuilds.</summary>
    private void UpdateSourceInputBlock()
    {
        if (propertiesWindow == null) return;
        bool blocked = (sourceWorkspaceBusy || zmap != null) && propertiesWindow.Document?.SourceWorld != null;
        propertiesWindow.InputBlocked = blocked;
        // Input typed before the block stayed as it was (a blocked field does not commit); say so once it can be applied.
        if (!blocked && propertiesWindow.Document?.SourceWorld != null && propertiesWindow.HasUncommittedDrafts)
            ViewModel.Status = "Properties has unfinished input; press Enter in the field to apply it, or Escape to restore it.";
    }

    /// <summary>Told each step of a world's build as it starts, on the build's thread, before the status shows it (tests change sources there).</summary>
    internal Action<SourceProgress>? SourceBuildStep { get; set; }
    private sealed class StepProgress(Action<SourceProgress> step, IProgress<SourceProgress> shown) : IProgress<SourceProgress>
    {
        public void Report(SourceProgress value) { step(value); shown.Report(value); }
    }
    private sealed record SourceTransformPublication(MissionSceneContext Mission, SceneTransformUpdate Update, PickupPlacementEditSession Edits, SourceMapSelection Selection, SourceWorldModelEntry Model);
    private sealed record SourceWorldBuilt(AssetDocument World, SourceSceneState Build, long Revision, SourceWorldModelEntry Model)
    {
        /// <summary>The lookups that find another node than when the world was opened or last saved (see <see cref="LookupChangesAsync"/>).</summary>
        public IReadOnlyList<SourceLookupChange> LookupChanges { get; init; } = [];
        public TerrainPresentation? Terrain { get; init; }
    }
    /// <summary>
    /// Evaluates the workspace's current mission sources directly into memory; a newer request supersedes this one.
    /// <paramref name="additions"/> are models just added, which evaluation checks it loaded.
    /// </summary>
    private async Task<SourceWorldBuilt> BuildSourceWorldAsync(SourceWorldSession session, CancellationToken token, IReadOnlyList<SourceModelAddition>? additions = null, long? navigation = null, SourceSceneSnapshot? evaluated = null)
    {
        // A world opened now would build with another world's edit before its rebuild verified it; a failed rebuild takes the
        // edit back and treats builds made before it as current.
        if (sourceWorkspaceBusy && !session.IsRebuilding)
            throw new StudioCommandException("busy", "A world of this source project is rebuilding after an edit; open this world when it is shown.");
        session.Building?.Cancel();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, ViewModel.WorkspaceToken, shutdownToken);
        session.Building = cancellation;
        try
        {
            // The overlay and its revision are read together on the UI thread, where the workspace changes.
            long revision = session.Workspace.ContentRevision;
            var overlay = session.Workspace.Overlay();
            var brush = terrainBrush;
            var terrainProperties = propertiesWindow?.Document?.SourceWorld == session ? propertiesWindow.SourceFields as TerrainPropertiesEditor : null;
            long terrainPropertiesRequest = propertyRequest;
            IProgress<SourceProgress> progress = new Progress<SourceProgress>(p => { if (session.Building == cancellation && !cancellation.IsCancellationRequested && (navigation == null || ViewModel.NavigationGeneration == navigation)) ViewModel.Status = $"Building the {session.Mission} world {p.Completed}/{p.Total}: {p.Item}"; });
            if (SourceBuildStep is { } step) progress = new StepProgress(step, progress);
            var world = evaluated ?? await session.BuildAsync(overlay, progress, cancellation.Token, additions);
            var build = world.BuildState;
            await Task.Run(() =>
            {
                if (evaluated == null) progress.Report(new(1, 1, "Built"));
                CheckSourceEvaluation(session.Workspace, build, cancellation.Token);
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (session.IsDisposed || session.Building != cancellation) throw new OperationCanceledException(cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (session.IsDisposed || session.Building != cancellation) throw new OperationCanceledException(cancellation.Token);
            if (world.Diagnostics.FirstOrDefault(d => d.Severity == "Error") is { } error) throw new InvalidDataException("The evaluated world is invalid: " + error.Message);
            // Paired as part of the build, so closing the world, a workspace change or shutdown cancels it too.
            var preparing = PreparingSourceWorldModel;
            TerrainPresentation? terrain = null;
            var model = await Task.Run(() =>
            {
                cancellation.Token.ThrowIfCancellationRequested();
                preparing?.Invoke(cancellation.Token);
                terrain = PrepareTerrainPresentation(session.Workspace, brush, terrainProperties, terrainPropertiesRequest, cancellation.Token);
                return PrepareSourceWorldModel(world, build, cancellation.Token);
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (session.IsDisposed || session.Building != cancellation || session.Workspace.ContentRevision != revision)
                throw new OperationCanceledException(cancellation.Token);
            SourceWorldBuilt result = new(world, build, revision, model) { Terrain = terrain };
            var changes = await LookupChangesAsync(session, result, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (session.IsDisposed || session.Building != cancellation || session.Workspace.ContentRevision != revision) throw new OperationCanceledException(cancellation.Token);
            return result with { LookupChanges = changes };
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new StudioCommandException("context_changed", "The world's closing or a workspace change superseded this build."); }
        // Another program changed a project file while the build read the project: nothing it built is shown.
        catch (SourceFileChangedException ex) { throw new StudioCommandException("external_change", ex.Message); }
        catch (InvalidDataException ex) { throw new StudioCommandException("build_failed", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new StudioCommandException("io_failed", ex.Message); }
        // Malformed project sources (a glTF that is not JSON, for example) can fail the build in other ways.
        catch (Exception ex) when (ex is not (OperationCanceledException or StudioCommandException or OutOfMemoryException or StackOverflowException))
        { throw new StudioCommandException("build_failed", ex.Message); }
        finally
        {
            if (session.Building == cancellation) session.Building = null;
        }
    }

    private static void CheckSourceEvaluation(SourceWorkspace workspace, SourceSceneState state, CancellationToken token)
    {
        if (state.ResourceInputsChanged(workspace, token)) throw new SourceFileChangedException("Source resource discovery changed during evaluation; try again.", []);
        foreach (var (relative, stamp) in state.Inputs)
        {
            token.ThrowIfCancellationRequested();
            string path = SourceProject.Resolve(workspace.Root, relative);
            if (!File.Exists(path) || FileStamp.Read(path) != stamp
                || state.InputHashes.TryGetValue(relative, out string? hash) && !SourceRead.Matches(path, stamp.Length, hash, token))
                throw new SourceFileChangedException($"{relative} changed during evaluation; try again.", [relative]);
        }
        foreach (string relative in state.MissingInputs)
            if (System.IO.Path.Exists(SourceProject.Resolve(workspace.Root, relative)))
                throw new SourceFileChangedException($"{relative} appeared during evaluation; try again.", [relative]);
    }
    /// <summary>
    /// The lookups by name that find another node in <paramref name="built"/> than when the world was opened or last saved
    /// (see <see cref="SourceWorldSession.LookupBaseline"/>); the worlds are read and paired only when a lookup may differ.
    /// </summary>
    private static async Task<IReadOnlyList<SourceLookupChange>> LookupChangesAsync(SourceWorldSession session, SourceWorldBuilt built, CancellationToken token)
    {
        if (session.LookupBaseline is not { } baseline || !WorldLookups.Differ(baseline.Lookups, built.Build.Lookups)) return [];
        try
        {
            // Canceled with the build that asks (see BuildSourceWorldAsync), so closing or shutting down never waits for it.
            // The baseline's world is read once, for the first rebuild whose lookups may differ, and kept for the next ones.
            return await Task.Run(() => baseline.Changes(() => built.Model.World, built.Build.Lookups, token, built.Build.Provenance), token);
        }
        // Only a report: a world that cannot be paired is not one, and must not take back the edit.
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException)) { return []; }
    }
    /// <summary>
    /// Lists the build's problems under the world's script, replacing those of its previous build, with the lookups by name
    /// that find another node than when the world was opened or last saved.
    /// </summary>
    private void ReportSourceBuild(SourceWorldSession session, SourceSceneState build, IReadOnlyList<SourceLookupChange>? lookupChanges = null)
    {
        string file = SourceWorldProblemFile(session);
        foreach (var old in ViewModel.Problems.Where(p => p.File == file && !IsPreviewProblem(p)).ToArray()) ViewModel.Problems.Remove(old);
        foreach (string warning in SourceWarningMessages(build.Notes, Bounded(session.Label, 64)))
            ViewModel.AddProblem(warning, "Warning", file);
        session.LookupChangeCount = lookupChanges?.Count ?? 0;
        foreach (var change in (lookupChanges ?? []).Take(64))
        {
            var shown = change with { Before = LookupPreview(change.Before), After = LookupPreview(change.After) };
            ViewModel.AddProblem(SourceProblemText(session.Label, $"{WorldLookups.Describe(shown, " when the world was opened or last saved")} The game finds the highest slot of a name first; an object made later, or a copy, takes it."), "Warning", file);
        }
        if (session.LookupChangeCount > 64)
            ViewModel.AddProblem(SourceProblemText(session.Label, $"Showing 64 of {session.LookupChangeCount} changed lookups; {session.LookupChangeCount - 64} more not shown."), "Warning", file);
    }

    /// <summary>Evaluates the session's sources, retaining document/viewport geometry for ordinary transforms and the camera across structural presentation replacement.</summary>
    /// <param name="verifyTargets">When set, every script instruction must act on the same nodes as in the shown build (see
    /// <see cref="SourceObjectEdits.TargetChange"/>), compared through how the edit renumbered the scripts' lines: a copy or
    /// move in a glTF file can change which node a lookup finds, and a move in the scripts what a later instruction reaches.</param>
    /// <param name="notes">The edit's notes on its reach, which the status and the replacement document keep.</param>
    private async Task<DocumentModel> RebuildSourceWorldAsync(SourceWorldSession session, CancellationToken token, IReadOnlyList<SourceModelAddition>? additions = null, ScriptLineChanges? verifyTargets = null, IReadOnlyList<string>? notes = null, SourceSceneSnapshot? evaluated = null, Action<DocumentModel>? accepted = null, MissionSceneContext? evaluatedMission = null)
    {
        // Evaluating the whole world again (a reload) darkens the shown view once it takes longer than a moment.
        if (evaluated == null && session.Owner is { } owner) MarkWorldEvaluating(owner);
        // The build pairs its lookups too, so nothing can close the world between the checks below and the replacement.
        var built = await BuildSourceWorldAsync(session, token, additions, evaluated: evaluated);
        var current = session.Owner;
        if (session.IsDisposed || current == null || current.IsDisposed || !ViewModel.Documents.Contains(current))
        { throw new StudioCommandException("context_changed", "The world was closed while it was building."); }
        try
        {
            RequireNoDrafts(current, committing: true);
            if (verifyTargets is { } lines && current.SourceBuild is { } shown && SourceObjectEdits.TargetChange(shown, built.Build, lines) is { } retargeted)
                throw new StudioCommandException("invalid_argument", retargeted);
        }
        catch { throw; }
        // Only a prepared source edit carries identities forward. Explicit reload always publishes a fresh
        // document and preview lifetime, retiring dependency caches and externally stale object identities.
        // An open VTOL analysis owns an animation context and overlay for the accepted snapshot. Let the
        // normal replacement lifetime dispose it; a cleared draft preview alone does not retire that analysis.
        if (evaluated != null && parachutes == null && current == shownDocument && scene is { PreviewScene: { } previousScene } viewport && HasPublishedStaticScene && shownAsset is { Kind: AssetKind.World } selectedAsset)
        {
            var source = (SourceSceneSnapshot)built.World;
            var difficulty = ViewModel.Difficulty; int lod = Math.Max(0, LodCombo.SelectedIndex); var tank = session.PlayerTank;
            var visibility = viewport.NodeVisibility;
            var previousSelection = SourceSelection(current, previousScene);
            var previousModel = SourceWorldModel(current);
            var prepared = await Task.Run(() =>
            {
                if (current.Document is not SourceSceneSnapshot previousSource || !SameSourceTextures(previousSource, source)) { SourceTransformRefused?.Invoke("textures"); return null; }
                var mission = evaluatedMission ?? source.MissionScene(difficulty, token, tank);
                var update = SceneTransformUpdate.Prepare(previousScene, mission.Scene, selectedAsset, lod, token, visibility, SourceTransformRefused);
                if (update == null) return null;
                var model = RetainSourceTransformIdentity(previousModel, built.Model, built.Build, token);
                if (model == null) { SourceTransformRefused?.Invoke("source-identity"); return null; }
                var edits = PickupPlacementEditSession.FromSources(source, token);
                var projection = new SourceMapSelection(mission.Scene, mission, model.Selection, TreeIdentities(mission.Scene, mission, edits), token,
                    SourceMapActorKeys.Prepare(source.Root, model.Selection, edits, token, source.ReadHashes), edits, source.Game);
                if (previousSelection == null || !SameKeys(previousSelection.Identities, projection.Identities)
                    || !SameKeys(previousSelection.PartIdentities, projection.PartIdentities)) { SourceTransformRefused?.Invoke("placement-identity"); return null; }
                return new SourceTransformPublication(mission, update, edits, projection, model);
            }, token);
            token.ThrowIfCancellationRequested();
            if (session.IsDisposed || session.Owner != current || current.IsDisposed || scene != viewport || shownDocument != current)
                throw new StudioCommandException("context_changed", "The source scene changed while the update was prepared.");
            if (prepared != null) built = built with { Model = prepared.Model };
            if (prepared != null && viewport.ApplySourceTransforms(prepared.Update, prepared.Mission, prepared.Edits, () =>
            {
                // Publish document/provenance before renderer inspection callbacks can observe the new instances.
                current.AcceptSourceScene(source, built.Revision, prepared.Edits);
                current.SourceEditNotes = [.. notes ?? []];
                sourceWorldModels.Remove(current); sourceWorldModels.Add(current, built.Model);
                sourceSelections.GetOrCreateValue(current).Add(prepared.Mission.Scene, prepared.Selection);
                ConfigureSourceMapPresentation(viewport, current, prepared.Mission);
                AdoptPlayerTank(current, prepared.Mission);
                accepted?.Invoke(current);
                ReconcileTerrainPresentation(current, built.Terrain);
            }, SourceTransformRefused))
            {
                PublishSourceMapParts(viewport, current);
                RefreshSceneTree(); PickupEditsChanged();
                ReportSourceBuild(session, built.Build, built.LookupChanges);
                if (session.LookupBaselinePending && ReadsOnlySaved(session, built.Build)) session.SetLookupBaseline(built.Build, source.World);
                CommitRunningJob();
                if (directSourcePublication.Value is { } transformPublication) transformPublication.Document = current;
                ViewModel.Status = $"Updated {session.Mission}. Save writes the changed source files.";
                return current;
            }
        }
        if (evaluated != null && current != shownDocument && current.Document is SourceSceneSnapshot oldSource && built.World is SourceSceneSnapshot nextSource)
        {
            var previousModel = SourceWorldModel(current);
            var retainedModel = await Task.Run(() => SceneTransformUpdate.Prepare(oldSource.Scene!, nextSource.Scene!,
                oldSource.Assets.First(asset => asset.Kind == AssetKind.World), 0, token) == null ? null
                : RetainSourceTransformIdentity(previousModel, built.Model, built.Build, token), token);
            token.ThrowIfCancellationRequested();
            if (session.IsDisposed || session.Owner != current || current.IsDisposed)
                throw new StudioCommandException("context_changed", "The source document changed while the update was prepared.");
            if (retainedModel != null && current != shownDocument)
            {
                var edits = await Task.Run(() => PickupPlacementEditSession.FromSources(nextSource, token), token);
                token.ThrowIfCancellationRequested();
                if (session.IsDisposed || session.Owner != current || current.IsDisposed)
                    throw new StudioCommandException("context_changed", "The source document changed while the update was prepared.");
                if (current != shownDocument)
                {
                    current.AcceptSourceScene(nextSource, built.Revision, edits);
                    current.SourceEditNotes = [.. notes ?? []];
                    sourceWorldModels.Remove(current); sourceWorldModels.Add(current, retainedModel);
                    accepted?.Invoke(current);
                    ReconcileTerrainPresentation(current, built.Terrain);
                    ReportSourceBuild(session, built.Build, built.LookupChanges);
                    CommitRunningJob();
                    if (directSourcePublication.Value is { } backgroundPublication) backgroundPublication.Document = current;
                    return current;
                }
            }
        }
        SceneViewport.ViewPose? view = null;
        if (shownDocument == current && scene != null && HasPublishedStaticScene)
            try { view = scene.CaptureView(); } catch (InvalidOperationException) { }
        IReadOnlyList<string> kept = [.. notes ?? []];
        var replacement = new DocumentModel(built.World, session, built.Build, built.Revision) { SourceEditNotes = kept };
        sourceWorldModels.Add(replacement, built.Model);
        // A world that was stale when the project was saved takes the first build that reads only saved sources as its baseline.
        if (session.LookupBaselinePending && ReadsOnlySaved(session, built.Build)) session.SetLookupBaseline(built.Build, ((SourceSceneSnapshot)built.World).World);
        ReportSourceBuild(session, built.Build, built.LookupChanges);
        pendingSourceView = view == null ? null : (replacement, view);
        // The shown scene stays until the rebuilt world's scene is ready (see RetireScene).
        sceneHandoff = view == null ? null : replacement;
        try { ViewModel.ReplaceDocument(current, replacement); }
        catch { sceneHandoff = null; pendingSourceView = null; throw; }
        accepted?.Invoke(replacement);
        ReconcileTerrainPresentation(replacement, built.Terrain);
        if (ReferenceEquals(sceneHandoff, replacement)) sceneHandoff = null; // Not shown (another document is selected).
        CommitRunningJob();
        if (directSourcePublication.Value is { } publication) publication.Document = replacement;
        bool stillShown = await CompleteSourceWorldPresentationAsync(replacement);
        // The edit's notes, and the lookups by name it left finding other nodes (reported, not refused: Problems lists them).
        int changed = built.LookupChanges.Count;
        if (stillShown) ViewModel.Status = Bounded(string.Join(" ", [$"Rebuilt the {session.Mission} world from its sources.", .. kept,
            .. changed == 0 ? Array.Empty<string>() : [$"{changed} lookup{(changed == 1 ? "" : "s")} by name now find{(changed == 1 ? "s" : "")} another node than when the world was opened or last saved; Problems lists {(changed == 1 ? "it" : "them")}."]]));
        return replacement;
    }

    private static bool SameKeys(IReadOnlyDictionary<int, string> before, IReadOnlyDictionary<int, string> after) =>
        before.Count == after.Count && before.All(pair => after.TryGetValue(pair.Key, out string? next) && pair.Value == next);

    private static bool SameSourceTextures(SourceSceneSnapshot before, SourceSceneSnapshot after) =>
        before.Textures.Count == after.Textures.Count && before.Textures.All(pair =>
            after.Textures.TryGetValue(pair.Key, out var next) && pair.Value.Hash == next.Hash);

    /// <summary>Refuses a second change while a world of the project is rebuilding (see <see cref="SourceWorldSession.IsRebuilding"/>).</summary>
    private void RequireSourceWorldIdle(SourceWorldSession session)
    {
        if (session.Owner == shownDocument && staticRefresh != null)
            throw new StudioCommandException("busy", "Wait for the scene options update before editing this source world.");
        if (sourceWorkspaceBusy || session.IsRebuilding) throw new StudioCommandException("busy", $"A world of this source project is rebuilding after an edit or reload; try again when the {session.Mission} world is shown.");
        if (session.Workspace.IsSaving) throw new StudioCommandException("busy", "The source project is being saved; try again when it finishes.");
    }

    /// <summary>
    /// Applies one change to the project's workspace and rebuilds this world. <paramref name="apply"/> returns how to take the
    /// change back, or null when it changed nothing. Until the rebuilt world replaces the document, the project's other edits,
    /// saves and reloads are refused; a change whose rebuild fails or is canceled is taken back, so the shown world and the
    /// workspace agree.
    /// </summary>
    /// <remarks>
    /// <paramref name="additions"/> and <paramref name="notes"/> are read after <paramref name="apply"/> runs, so a plan can
    /// list the models it adds and its notes, which the status shows once the world is rebuilt. Edits planned from this
    /// world's build (<paramref name="fromBuild"/>: provenance, line numbers, source identities) are refused once a source the
    /// build read changed in the workspace, until the world is reloaded.
    /// </remarks>
    private async Task<DocumentModel> EditSourceWorldAsync(DocumentModel doc, string action, Func<SourceWorkspace, Action?> apply, CancellationToken token, IReadOnlyList<SourceModelAddition>? additions = null, bool fromBuild = true, Func<ScriptLineChanges?>? verifyTargets = null, IReadOnlyList<string>? notes = null, Action? onRollback = null, SourceSceneSnapshot? evaluated = null, MissionSceneContext? evaluatedMission = null)
    {
        var session = doc.SourceWorld ?? throw new StudioCommandException("unsupported", "This document is not a source world.");
        if (doc.IsDisposed || session.Owner != doc) throw new StudioCommandException("stale_document", "The world was rebuilt; read zstudio_state for its current document.");
        RequireSourceWorldIdle(session);
        // A Properties commit runs this edit; its own draft is being resolved (MCP writes checked every draft before).
        RequireNoDrafts(doc, committing: true);
        // Plans from the build (node and line numbers, archive layouts) hold only while every source it read is unchanged,
        // in the workspace and on disk.
        if (fromBuild && doc.SourceInputsChanged(verifyContent: false))
            throw new StudioCommandException("stale_document", "Sources this world was built from changed since (an edit in another world, an undo, or another program); reload the world before editing it.");
        long contentBefore = session.Workspace.ContentRevision;
        Action? revert;
        try { revert = apply(session.Workspace); }
        catch (SourceFileChangedException ex) { throw new StudioCommandException("external_change", ex.Message); }
        catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
        catch (NotSupportedException ex) { throw new StudioCommandException("unsupported", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new StudioCommandException("io_failed", ex.Message); }
        if (revert == null) return doc;
        DocumentModel? acceptedDocument = null;
        try
        {
            SetSourceRebuilding(session, true);
            return await RebuildSourceWorldAsync(session, token, additions, verifyTargets?.Invoke(), notes, evaluated, accepted: value => acceptedDocument = value, evaluatedMission: evaluatedMission);
        }
        // The rebuilt world was never shown (failed, canceled, or its world closed meanwhile): the edit is taken back, so no
        // other world keeps an edit nothing was built with, and worlds built before it are current again. The status (the
        // build's progress until now) says so, however the edit was asked for.
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // Once both document and renderer acceptance began, presentation failure cannot retract the source history
            // behind an already published scene. Report it without turning an accepted edit into a failed transaction.
            if (acceptedDocument != null)
            {
                CommitRunningJob();
                if (directSourcePublication.Value is { } publication) publication.Document = acceptedDocument;
                ViewModel.AddProblem(Bounded($"{action} was accepted, but the view could not finish refreshing: {ex.Message}"), "Warning", SourceWorldProblemFile(session));
                return acceptedDocument;
            }
            bool discardApproved = discardApprovedWorkspace is { } approved && approved.Workspace == session.Workspace && approved.Revision == session.Workspace.Revision;
            try { revert(); }
            catch (Exception undo) when (undo is InvalidDataException or SourceFileChangedException or IOException or InvalidOperationException or NotSupportedException)
            {
                StudioCommandException stuck = new("build_failed", $"{action} did not finish ({(ex as StudioCommandException)?.Message ?? ex.Message}) and could not be taken back: {undo.Message} Reload the world before continuing.");
                ViewModel.Status = Bounded(stuck.Message);
                throw stuck;
            }
            // The take-back changes the revision; a Discard chosen meanwhile still covers the workspace.
            finally { if (discardApproved) discardApprovedWorkspace = (session.Workspace, session.Workspace.Revision); }
            session.Workspace.ForgetChangesAfter(contentBefore);
            onRollback?.Invoke(); // Only after both the transaction and its content revision were restored.
            StudioCommandException? reverted = ex is StudioCommandException { Code: not "context_changed" } failure
                ? new(failure.Code, failure.Code == "build_failed" ? $"{action} was reverted because the world does not build with it: {failure.Message}" : $"{action} was reverted: {failure.Message}")
                : null;
            ViewModel.Status = Bounded(reverted?.Message ?? $"{action} was reverted: {ex.Message}");
            if (reverted != null) throw reverted;
            throw;
        }
        finally { SetSourceRebuilding(session, false); MarkStaleSourceWorlds(); ReleaseUnusedSourceWorkspace(); }
    }
    private sealed class PreparedSourceVerification : IDisposable
    {
        public SourceWorkspace.PreparedValidation? Value { get; set; }
        public void Dispose() => Value?.Dispose();
    }
    internal Action<CancellationToken>? SourceEditPreparing { get; set; }
    // Internal evidence hooks for the composed source-edit path; never user-facing status or source metadata.
    internal Action<string>? SourceEditEvaluation { get; set; }
    internal Action<string>? SourceTransformRefused { get; set; }
    private static string SourcePreparationFailureStatus(string action, Exception failure)
        => Bounded(failure is OperationCanceledException
            ? $"{action} was canceled before acceptance; the source workspace is unchanged."
            : $"{action} was not applied: {failure.Message}");
    /// <summary>Read and evaluate an isolated worker workspace; publish one checked transaction on the dispatcher.</summary>
    private async Task<DocumentModel> PrepareSourceWorldEditAsync(DocumentModel doc, string action, Func<SourceWorkspace, CancellationToken, SourceTransaction?> prepare,
        CancellationToken token, IReadOnlyList<SourceModelAddition>? additions = null, bool fromBuild = true, Func<ScriptLineChanges?>? verifyTargets = null, IReadOnlyList<string>? notes = null, SceneInspectionCard? committingCard = null, AiPathDraft? committingAiPath = null, ParachuteDraft? committingParachute = null, Action<CancellationToken>? preparationStarted = null, bool? historyRedo = null, bool requireAnimations = false, bool zoneEdit = false, bool committingSection = false, Action<SourceSceneSnapshot, CancellationToken>? verifyPrepared = null)
    {
        var session = SourceWorldOf(doc);
        if (doc.IsDisposed || session.Owner != doc) throw new StudioCommandException("stale_document", "The world was rebuilt or closed.");
        RequireSourceWorldIdle(session);
        RequireNoDrafts(doc, committing: true, committingCard, committingAiPath, committingParachute, committingSection);
        // Properties callbacks use the GUI helper with no explicit token. When invoked by a direct command,
        // its request must still cancel preparation before any edit is accepted.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, directSourcePublication.Value?.Token ?? default,
            doc.Lifetime.Token, ViewModel.WorkspaceToken, shutdownToken);
        cancellation.Token.ThrowIfCancellationRequested();
        string? draftToken = committingCard?.DraftToken;
        long revision = session.Workspace.Revision;
        long workspaceGeneration = ViewModel.WorkspaceGeneration, navigationGeneration = ViewModel.NavigationGeneration;
        if (fromBuild && doc.SourceInputsChanged(verifyContent: false)) throw new StudioCommandException("stale_document", "Sources changed; reload the world before editing it.");
        if (operation != null) throw new StudioCommandException("busy", "An export, validation or source operation is already running.");
        // Direct commands and immediate property edits share the same edit boundary as a GUI draft.
        if (shownDocument?.SourceWorld?.Workspace == session.Workspace) StopWorldAnimationForEdit();
        var prepared = session.Workspace.BeginPreparedEdit();
        SourceSceneSnapshot? evaluated = null;
        MissionSceneContext? evaluatedMission = null;
        var previousSourceScene = doc.Document as SourceSceneSnapshot;
        var previousMission = shownDocument == doc ? scene?.Mission : null;
        using var verification = new PreparedSourceVerification();
        session.Building = cancellation;
        operation = cancellation;
        // A new edit starts its own notice: what an earlier one left (still to be cleared at idle) does not carry over.
        EndRebuildNotice();
        try
        {
            // Inside the try: whatever stops it, the finally ends the rebuild state again.
            SetSourceRebuilding(session, true);
            ViewModel.Status = $"Preparing {action}…";
            preparationStarted?.Invoke(cancellation.Token);
            await Task.Run(async () =>
            {
                void CheckSources()
                {
                    if (fromBuild && doc.SourceInputsChanged(cancellation.Token))
                        throw new StudioCommandException("stale_document", "Sources changed; reload the world before editing it.");
                }
                CheckSources(); SourceEditPreparing?.Invoke(cancellation.Token); prepare(prepared.Workspace, cancellation.Token);
                CheckSources(); cancellation.Token.ThrowIfCancellationRequested();
                try
                {
                    var overlay = prepared.Workspace.Overlay();
                    bool incremental = false;
                    if (previousSourceScene != null && (additions == null || additions.Count == 0) && !requireAnimations)
                    {
                        // A polygon zone or zone label edit replaces only the models whose zones changed; its own edits try that first.
                        if (zoneEdit) TryPolygonZones(previousSourceScene);
                        if (evaluated == null)
                        {
                            var candidate = SourceWorlds.TryUpdateTransforms(previousSourceScene, overlay, out string refusal, cancellation.Token);
                            if (candidate != null)
                            {
                                if (previousMission == null) { evaluated = candidate; incremental = true; }
                                else if (previousMission.WithSourceTransforms(previousSourceScene.Scene!, candidate.Scene!, cancellation.Token) is { } mission)
                                { evaluated = candidate; evaluatedMission = mission; incremental = true; }
                                else SourceTransformRefused?.Invoke("mission-initialization");
                            }
                            else SourceTransformRefused?.Invoke(refusal);
                        }
                        // Undo and Redo of zone edits come through here too.
                        if (evaluated == null && !zoneEdit) TryPolygonZones(previousSourceScene);
                        void TryPolygonZones(SourceSceneSnapshot previous)
                        {
                            var zones = SourceWorlds.TryUpdatePolygonZones(previous, overlay, out string zoneRefusal, cancellation.Token);
                            if (zones == null) SourceTransformRefused?.Invoke(zoneRefusal);
                            else if (previousMission == null) { evaluated = zones; incremental = true; }
                            else if (previousMission.WithSourcePolygonZones(previous.Scene!, zones.Scene!, cancellation.Token) is { } mission)
                            { evaluated = zones; evaluatedMission = mission; incremental = true; }
                            else SourceTransformRefused?.Invoke("mission-zones");
                        }
                    }
                    if (evaluated == null)
                    {
                        // A stroke of the polygon zone tool keeps the view as it is while the world is evaluated again.
                        if (!zoneEdit) MarkWorldEvaluating(doc);
                        evaluated = await SourceWorlds.LoadSceneAsync(session.Root, session.Mission, overlay, cancellation.Token, additions, session.SourceMission);
                    }
                    SourceEditEvaluation?.Invoke(incremental ? "incremental" : "full");
                }
                catch (InvalidDataException ex) { throw new StudioCommandException("build_failed", ex.Message); }
                if (doc.Document is SourceSceneSnapshot previousSource)
                {
                    var changedFiles = prepared.Workspace.ChangedSince(0);
                    bool changedDefinitions = changedFiles.Any(path => path.EndsWith(".zad", StringComparison.OrdinalIgnoreCase));
                    if (evaluated.Animations == null && (previousSource.Animations != null || changedDefinitions || requireAnimations))
                        throw new StudioCommandException("build_failed", "The edit would make the mission animation definitions unavailable. " +
                            Bounded(evaluated.Notes.FirstOrDefault(note => note.Contains("animation", StringComparison.OrdinalIgnoreCase)) ?? "Check the animation definitions and their bindings.", 512));
                    foreach (var (name, resource) in evaluated.Resources)
                        if (resource.Root == null && (previousSource.Resources.TryGetValue(name, out var previousResource) && previousResource.Root != null || changedFiles.Contains(resource.Path)))
                            throw new StudioCommandException("build_failed", $"The edit would make source resource {Bounded(resource.Path, 256)} unavailable.");
                }
                verifyPrepared?.Invoke(evaluated, cancellation.Token);
                SourceBuildStep?.Invoke(new(1, 1, "Built"));
                CheckSourceEvaluation(prepared.Workspace, evaluated.BuildState, cancellation.Token);
                if (verifyTargets?.Invoke() is { } targetLines && doc.SourceBuild is { } prior
                    && SourceObjectEdits.TargetChange(prior, evaluated.BuildState, targetLines) is { } changedTarget)
                    throw new StudioCommandException("invalid_argument", changedTarget);
                CheckSources();
                verification.Value = session.Workspace.VerifyPreparedEdit(prepared, cancellation.Token);
            }, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (doc.IsDisposed || session.Owner != doc) throw new StudioCommandException("stale_document", "The world was rebuilt or closed while the edit was prepared.");
        }
        catch (SourceFileChangedException ex) { throw FailedPreparation(new StudioCommandException("external_change", ex.Message)); }
        catch (SourceModelBuildException ex) { throw FailedPreparation(new StudioCommandException("build_failed", ex.Message)); }
        catch (InvalidDataException ex) { throw FailedPreparation(new StudioCommandException("invalid_argument", ex.Message)); }
        catch (NotSupportedException ex) { throw FailedPreparation(new StudioCommandException("unsupported", ex.Message)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw FailedPreparation(new StudioCommandException("io_failed", ex.Message)); }
        catch (StudioCommandException ex) { throw FailedPreparation(ex); }
        catch (OperationCanceledException ex)
        {
            if (OwnsPreparationStatus()) ViewModel.Status = SourcePreparationFailureStatus(action, ex);
            throw;
        }
        finally
        {
            // The operation first: nothing the view refresh below does may leave it claimed.
            if (operation == cancellation) { operation = null; }
            if (session.Building == cancellation) session.Building = null;
            SetSourceRebuilding(session, false);
            ReleaseUnusedSourceWorkspace();
        }
        if (session.Workspace.Revision != revision) throw new StudioCommandException("context_changed", "The source workspace changed while the edit was prepared; try again.");
        if (committingParachute != null)
        {
            if (RequireParachuteDraft(committingParachute.Token) != committingParachute)
                throw new StudioCommandException("stale_draft", "The drop-window draft changed during preparation.");
            RequireNoDrafts(doc, committing: true, committingParachute: committingParachute);
            try { session.Workspace.ValidatePreparedEdit(prepared, cancellation.Token, verification.Value); }
            catch (SourceFileChangedException ex) { throw new StudioCommandException("external_change", ex.Message); }
            catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
            ReleaseParachuteDraft(AiPathDraftLifetime.ReleasedForAcceptance);
        }
        if (committingAiPath != null)
        {
            if (RequireAiPathDraft(committingAiPath.Token) != committingAiPath)
                throw new StudioCommandException("stale_draft", "The AI path draft changed during preparation.");
            RequireNoDrafts(doc, committing: true, committingAiPath: committingAiPath);
            try { session.Workspace.ValidatePreparedEdit(prepared, cancellation.Token, verification.Value); }
            catch (SourceFileChangedException ex) { throw new StudioCommandException("external_change", ex.Message); }
            catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
            ReleaseAiPathDraft(AiPathDraftLifetime.ReleasedForAcceptance); scene?.SetAiPathEditing(null);
        }
        if (committingCard != null)
        {
            committingCard.RequireDraft(draftToken!);
            if (committingCard != CurrentInspectionCard || committingCard.DraftDocument != doc || shownDocument != doc)
                throw new StudioCommandException("context_changed", "The scene draft changed while the edit was prepared.");
            RequireNoDrafts(doc, committing: true, committingCard);
            try { session.Workspace.ValidatePreparedEdit(prepared, cancellation.Token, verification.Value); }
            catch (SourceFileChangedException ex) { throw new StudioCommandException("external_change", ex.Message); }
            catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
            committingCard.CancelDraft(accepting: true); UpdateDocumentCommands();
        }
        if (committingSection)
        {
            RequireNoDrafts(doc, committing: true, committingSection: true);
            try { session.Workspace.ValidatePreparedEdit(prepared, cancellation.Token, verification.Value); }
            catch (SourceFileChangedException ex) { throw new StudioCommandException("external_change", ex.Message); }
            catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
            ReleaseSectionDraft(doc);
        }
        bool OwnsPreparationStatus() => !shutdownToken.IsCancellationRequested && operation == cancellation && session.Building == cancellation
            && !doc.IsDisposed && session.Owner == doc && sourceWorkspace == session.Workspace
            && ViewModel.WorkspaceGeneration == workspaceGeneration && ViewModel.NavigationGeneration == navigationGeneration;
        StudioCommandException FailedPreparation(StudioCommandException failure)
        {
            if (OwnsPreparationStatus()) ViewModel.Status = SourcePreparationFailureStatus(action, failure);
            return failure;
        }

        // No dispatcher yield between releasing the preparation guard and accepting the checked edit.
        return await EditSourceWorldAsync(doc, action, w =>
        {
            if (historyRedo is { } redo)
            {
                w.ValidatePreparedEdit(prepared, cancellation.Token, verification.Value);
                if (redo) { w.Redo(); return () => w.Undo(); }
                w.Undo(); return () => w.Redo();
            }
            return w.AcceptPreparedEdit(prepared, cancellation.Token, verification.Value) is { } t ? () => w.Retract(t) : null;
        },
            cancellation.Token, additions, fromBuild, verifyTargets, notes,
            onRollback: () => { if (committingAiPath != null) committingAiPath.RolledBackRevision = doc.Revision; if (committingParachute != null) committingParachute.RolledBackRevision = doc.Revision; }, evaluated: evaluated, evaluatedMission: evaluatedMission);
    }

    private Task<DocumentModel> AddSourceModelAsync(DocumentModel doc, SourceWorldAddition addition, CancellationToken token)
    {
        var session = doc.SourceWorld ?? throw new StudioCommandException("unsupported", "This document is not a source world.");
        string mission = session.Mission;
        if (doc.IsDisposed || session.Owner != doc) throw new StudioCommandException("stale_document", "The world was rebuilt; read zstudio_state for its current document.");
        RequireSourceWorldIdle(session);
        // The rebuild is checked against the shown build; a stale one would blame the addition for others' changes.
        if (doc.SourceInputsChanged(verifyContent: false)) throw new StudioCommandException("stale_document", "Sources this world was built from changed since; reload the world before adding a model.");
        SourcePlacementAssets? assets = null;
        SourceWorkspace? candidate = null;
        IReadOnlyDictionary<string, byte[]>? before = null;
        return PrepareSourceWorldEditAsync(doc, $"Adding {addition.Model.Name}", (workspace, ct) =>
        {
            candidate = workspace; before = workspace.Overlay();
            if (addition.Model.Position != null) assets = SourceWorlds.ValidatePlacement(workspace, mission, addition.Model, ct);
            return SourceWorlds.AddModel(workspace, mission, addition, ct);
        }, token, [addition.Model], requireAnimations: addition.DefinitionFiles.Count > 0,
            verifyPrepared: (built, ct) =>
            {
                if (assets != null) SourceWorlds.ValidatePlacementTextures(assets, built, ct);
                if (assets != null) SourceObjectEdits.ValidatePlacedAddition(candidate!, before!, built, addition.Model, ct);
            });
    }
    private Task<DocumentModel> UndoSourceWorldAsync(DocumentModel doc, bool redo, CancellationToken token)
    {
        var session = doc.SourceWorld ?? throw new StudioCommandException("unsupported", "This document is not a source world.");
        var workspace = session.Workspace;
        // A rebuild or save in progress says so (the history cannot move while the project is saved).
        RequireSourceWorldIdle(session);
        if (scene?.IsZonePainting == true || zoneTool.Applying) throw new StudioCommandException("busy", "A polygon zone stroke is in progress; undo and redo wait until it has applied.");
        if (redo ? !workspace.CanRedo : !workspace.CanUndo) throw new StudioCommandException("unsupported", redo ? "Nothing to redo." : "Nothing to undo.");
        // The notices of the last stroke describe what undo takes back.
        if (ZoneToolEngaged) { ClearZoneNotices(); zoneTool.LastStroke = null; }
        return PrepareSourceWorldEditAsync(doc, redo ? "Redo" : "Undo", (w, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (redo) w.Redo(); else w.Undo();
            return null;
        }, token, fromBuild: false, historyRedo: redo);
    }

    /// <summary>
    /// A placement edit of a source world (a pickup, AI vehicle or AI node, with its linked difficulty counterparts) becomes
    /// one change of the owning resource sources; only the edited coordinate tokens change.
    /// </summary>
    /// <param name="activation">An AI vehicle card's changed Activation Radius: its network's ID and the text to store as <c>activate_rad</c>.</param>
    private async Task<DocumentModel> MoveSourcePlacementAsync(DocumentModel doc, MissionPickupSource source, PlacementTransform transform, CancellationToken token, SceneInspectionCard? committingCard = null,
        (string Network, string Text)? activation = null)
    {
        var snapshot = doc.Document; var viewport = scene; var session = doc.SourceWorld;
        long? contentRevision = session?.Workspace.ContentRevision;
        var restore = committingCard?.CapturePlacementDraftRestore();
        try
        {
            // A move below the stored precision (see PlacementPrecision) changes nothing: the world is not evaluated again.
            bool moves;
            try { moves = !(doc.PickupEdits is { } edits && edits.PreviewTransform(source, transform).All(p => p.Value == edits.Transform(p.Key))); }
            catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
            if (!moves && activation == null) return doc;
            // The draft submitted: a no-op radius (250.0 for a stored 250) closes only it, never newer input typed meanwhile.
            string? submitted = committingCard?.DraftToken;
            try
            {
                // The placement's tokens and the network's activate_rad: one Apply, so one undo step.
                return await PrepareSourceWorldEditAsync(doc, moves ? "Moving placement" : "Editing activation radius", (workspace, ct) =>
                {
                    List<(string, byte[]?)> changes = []; List<string> labels = [];
                    if (moves) { var plan = PlanSourcePlacement(doc, workspace, source, transform, ct); changes.AddRange(plan.Changes); labels.Add(plan.Label); }
                    if (activation is { } radius)
                    {
                        byte[] bytes = workspace.Read(radius.Network, ct) ?? throw new StudioCommandException("stale_record", $"{radius.Network} is no longer in the project.");
                        try
                        {
                            var edit = SourceAiNetworkEdits.Plan(radius.Network, bytes, [new("activate_rad", [radius.Text])], ct);
                            changes.Add((radius.Network, edit.Content)); labels.Add(edit.Label);
                        }
                        catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
                        // The same number as stored: only the move (if any) changes.
                        catch (InvalidOperationException) { }
                    }
                    if (changes.Count == 0) throw new StudioCommandException("unchanged", "Nothing changed.");
                    return workspace.Apply(string.Join("; ", labels), changes, ct);
                }, token, committingCard: committingCard);
            }
            catch (StudioCommandException ex) when (ex.Code == "unchanged")
            {
                if (committingCard is { HasDraft: true } card && card.DraftToken == submitted && card.DraftDocument == doc) card.CancelDraft();
                return doc;
            }
        }
        catch
        {
            if (restore != null && !doc.IsDisposed && session?.Owner == doc && doc.Document == snapshot
                && contentRevision is { } before && session.Workspace.ChangedSince(before).Count == 0 && shownDocument == doc && ViewModel.SelectedDocument == doc
                && scene == viewport && CurrentInspectionCard == committingCard && restore())
                inspectionDraft = committingCard;
            throw;
        }
    }
    /// <summary>Prepare scalar replacements from immutable source data and an isolated source workspace on the worker.</summary>
    private static (string Label, List<(string, byte[]?)> Changes) PlanSourcePlacement(DocumentModel doc, SourceWorkspace workspace, MissionPickupSource source, PlacementTransform transform, CancellationToken token)
    {
        var edits = doc.PickupEdits ?? throw new StudioCommandException("not_ready", "Load the world's placements first.");
        string label = edits.Find(source) is { } pickup ? $"Move {pickup.Type}" : edits.Coordinate(source) is { } record ? $"Move {record.Name}" : "Move placement";
        var after = edits.PreviewTransform(source, transform);
        List<(string, byte[]?)> changes = [];
        changes.AddRange(edits.SourceChanges(after, workspace, token).Select(change => (change.Relative, (byte[]?)change.Content)));
        return (label, changes);
    }

    /// <summary>For a source world, how Properties moves a placement: through its sources, like the scene card; null otherwise.</summary>
    private Func<MissionPickupSource, System.Numerics.Vector3, Task>? SourcePickupMove(DocumentModel doc) => doc.SourceWorld == null ? null : async (source, position) =>
    {
        var edits = doc.PickupEdits ?? throw new StudioCommandException("not_ready", "Load the world's placements first.");
        var window = propertiesWindow;
        var original = window?.Document == doc ? window.PickupFields?.Json : null;
        string archive = Path.GetRelativePath(doc.SourceBuild!.Root, source.ArchivePath);
        string? type = edits.Find(source)?.Type;
        var next = await MoveSourcePlacementAsync(doc, source, edits.Transform(source) with { Position = position }, CancellationToken.None);
        if (original == null || next.IsDisposed || !FollowsProperties(window, next)) return;
        // Only scalar tokens changed: the archive's build-relative path, member slot/name and record index retain the
        // placement identity even when another difficulty contains an identical-looking pickup.
        try
        {
            using var reading = CancellationTokenSource.CreateLinkedTokenSource(next.Lifetime.Token, shutdownToken);
            var current = await next.GetPickupEditsAsync(ViewModel.Resolver!, reading.Token);
            if (next.IsDisposed || !FollowsProperties(window, next)) return;
            string targetArchive = Path.GetFullPath(Path.Combine(next.SourceBuild!.Root, archive));
            // The placement store canonicalizes archive paths for its record keys. Find the retained identity, then use
            // its actual key rather than synthesizing one with the build folder's display casing.
            var matches = current.Records.Where(r => r.Source.ArchivePath.Equals(targetArchive, StringComparison.OrdinalIgnoreCase)
                && r.Source.AssetIndex == source.AssetIndex && r.Source.ResourceName == source.ResourceName && r.Source.RecordIndex == source.RecordIndex).Take(2).ToArray();
            if (matches is not [var record] || record.Type != type) return;
            var following = GetPropertiesWindow();
            PresentProperties(following, following.SetPickup(next, record.Source, record.Type, original, SourcePickupMove(next)!));
        }
        // The edit already applied; a superseded/failed Properties read must not report that edit as rejected.
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException or InvalidDataException or StudioCommandException)
        { if (!next.IsDisposed && !shutdownToken.IsCancellationRequested) Report(Bounded($"Placement changed; Properties could not follow it: {ex.Message}")); }
    };

    /// <summary>
    /// Rebuilds from the project. Workspace edits are kept unless a file they change was changed on disk; then they are dropped
    /// only with <paramref name="discardAccepted"/> and the user's Discard of the workspace at its current revision.
    /// </summary>
    private async Task<DocumentModel> ReloadSourceWorldAsync(DocumentModel doc, bool discardAccepted, CancellationToken token)
    {
        var session = doc.SourceWorld ?? throw new StudioCommandException("unsupported", "This document is not a source world.");
        if (doc.IsDisposed || session.Owner != doc) throw new StudioCommandException("stale_document", "The world was rebuilt; read zstudio_state for its current document.");
        RequireSourceWorldIdle(session);
        RequireNoDrafts(doc);
        var workspace = session.Workspace;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, doc.Lifetime.Token, ViewModel.WorkspaceToken, shutdownToken);
        token = cancellation.Token;
        long revision = workspace.Revision;
        try
        {
            SetSourceRebuilding(session, true);
            var changed = await Task.Run(() => workspace.ExternalChanges(token), token);
            token.ThrowIfCancellationRequested();
            if (doc.IsDisposed || session.Owner != doc || workspace.Revision != revision)
                throw new StudioCommandException("context_changed", "The source world changed during reload.");
            RequireNoDrafts(doc);
            if (changed.Any(workspace.IsFileDirty))
            {
                var conflicts = SourceFileChangedException.ForReload(changed.Where(workspace.IsFileDirty).ToArray());
                if (!discardAccepted) throw new StudioCommandException("unsaved_changes", conflicts.Message);
                if (OtherSourceWorldOpen(doc)) throw new StudioCommandException("unsaved_changes", "Other worlds of this source project are open with its unsaved edits; close them before discarding.");
                // The edits go only with the Discard the user chose for this workspace as it is now. When nothing was asked (the
                // GUI's first check found no conflict, a file changed since), the reload is refused; reloading again asks.
                if (discardApprovedWorkspace is not { } approved || approved.Workspace != workspace || approved.Revision != workspace.Revision)
                    throw new StudioCommandException("unsaved_changes", conflicts.Message);
                workspace.Discard(); discardApprovedWorkspace = null;
            }
            else
                try { await workspace.ReloadAsync(token); }
                catch (SourceFileChangedException ex) { throw new StudioCommandException("unsaved_changes", ex.Message); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new StudioCommandException("io_failed", ex.Message); }
            token.ThrowIfCancellationRequested();
            if (doc.IsDisposed || session.Owner != doc) throw new StudioCommandException("context_changed", "The source world changed during reload.");
            var reloaded = await RebuildSourceWorldAsync(session, token);
            // With nothing unsaved, the reloaded world is the saved one: lookups are compared with it from now on, as after a save.
            if (!reloaded.IsDisposed && session.Owner == reloaded && !workspace.IsDirty && reloaded.SourceBuild is { } build)
            { session.SetLookupBaseline(build, ((SourceSceneSnapshot)reloaded.Document).World); ReportSourceBuild(session, build); }
            return reloaded;
        }
        // The status showed the build's progress.
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException)) { ViewModel.Status = Bounded($"The {session.Mission} world was not reloaded: {ex.Message}"); throw; }
        finally { SetSourceRebuilding(session, false); MarkStaleSourceWorlds(); ReleaseUnusedSourceWorkspace(); }
    }
    /// <summary>Other open worlds whose build read a file the workspace changed since show as stale until reloaded.</summary>
    private void MarkStaleSourceWorlds() { if (ViewModel.Documents.Any(d => d.SourceWorld != null)) ViewModel.CheckExternalChanges(); }

    /// <summary>The save of the source project whose files are being written now; closing and close decisions wait for it. It never faults.</summary>
    private Task sourceSaveWork = Task.CompletedTask;
    /// <summary>How a source project's workspace publishes its files (tests hold it to act while a save runs); null publishes with <see cref="SourcePublisher"/>.</summary>
    internal SourceWorkspace.Saver? SourceSaver { get; set; }

    /// <summary>
    /// Saves every changed source file of the project (title-bar Save, Ctrl+S, Properties, close prompts and MCP
    /// save_document). The files are published and read back off the UI thread while the window, Properties and MCP changes
    /// wait as during any document save, and the workspace refuses edits, undo, redo and reloads (busy: being saved); the saved
    /// state, the worlds' baselines and the notifications are applied here afterwards. Cancellation (the request's, or
    /// closing) stops the save only before any file is replaced; from then on it finishes or is undone, and closing waits for it.
    /// </summary>
    private Task<IReadOnlyList<string>> SaveSourceWorldAsync(DocumentModel doc, CancellationToken token)
    {
        var saving = SaveSourceProjectAsync(doc, token);
        if (!saving.IsCompleted) sourceSaveWork = saving.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return saving;
    }
    private async Task<IReadOnlyList<string>> SaveSourceProjectAsync(DocumentModel doc, CancellationToken token)
    {
        var session = doc.SourceWorld ?? throw new StudioCommandException("unsupported", "This document is not a source world.");
        // A rebuilding edit is not verified yet: saving it could write sources the world cannot be built with.
        RequireSourceWorldIdle(session);
        // A world that is opening reads the project's files; replacing them meanwhile could show it a mix of old and new.
        if (sourceWorldsOpening > 0) throw new StudioCommandException("busy", "A world of this source project is opening; save when it is shown.");
        RequireNoDrafts(doc);
        token.ThrowIfCancellationRequested();
        using var exclusion = BeginDocumentSave();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, shutdownToken);
        IReadOnlyList<string> written;
        try
        {
            int count = session.Workspace.DirtyFiles.Count;
            var publishing = session.Workspace.SaveAsync(cancellation.Token);
            if (!publishing.IsCompleted)
            {
                ViewModel.Status = $"Saving {count} changed source file{(count == 1 ? "" : "s")} of the project…";
                UpdateDocumentCommands();
            }
            written = await publishing;
        }
        catch (SourceConflictException ex) { throw Failed(new("external_change", $"{ex.Message} Nothing was saved; reload the world to continue from the files on disk.")); }
        catch (SourceRecoveryRequiredException ex)
        {
            // Reported as the project's opening reports the save, so resolving it (GUI or MCP) removes the entry.
            foreach (var old in ViewModel.Problems.Where(p => p.Message.StartsWith(RecoveryProblem, StringComparison.Ordinal) && p.Message.Contains($"({ex.SaveId},", StringComparison.Ordinal)).ToArray()) ViewModel.Problems.Remove(old);
            ViewModel.AddProblem(Bounded($"{RecoveryProblem} ({ex.SaveId}, reported by Save): {ex.Message}"), "Error", session.Root);
            throw Failed(new("recovery_required", ex.Message));
        }
        catch (InvalidDataException ex) { throw Failed(new("invalid_argument", ex.Message)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Failed(new("io_failed", ex.Message)); }
        // The publisher honours cancellation only before it replaces a file.
        catch (OperationCanceledException) { ViewModel.Status = "The source project's save was canceled before any file was replaced; nothing was saved."; UpdateDocumentCommands(); throw; }
        ViewModel.Status = written.Count == 0 ? "The source project's files already match" : $"Saved {string.Join(", ", written.Take(8))}{(written.Count > 8 ? $" and {written.Count - 8} more" : "")}";
        // The save removed the journals finished saves left; their warnings no longer apply.
        if (written.Count > 0) ForgetRemovedRecoveryProblems(session.Root);
        // The saved worlds are what later edits are compared with; their lookup warnings are settled. A world whose build is
        // older than the saved sources (an edit in another world changed a file it reads) does not show what was saved: its
        // baseline waits for a build that reads only saved sources. Each build's inputs are compared with the disk (thousands of
        // stamps for a retail mission) off the UI thread, while the save still holds the workspace.
        var worlds = ViewModel.Documents.Where(d => d.SourceWorld?.Workspace == session.Workspace && d.SourceBuild != null && d.SourceWorld.Owner == d).ToArray();
        bool[] older;
        try { older = worlds.Length == 0 ? [] : await Task.Run(() => worlds.Select(d => d.SourceInputsChanged()).ToArray()); }
        // A world whose inputs cannot be compared is not taken as showing what was saved.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { older = [.. worlds.Select(_ => true)]; }
        for (int i = 0; i < worlds.Length; i++)
        {
            var saved = worlds[i];
            if (saved.IsDisposed || saved.SourceWorld!.Owner != saved) continue;
            if (older[i]) saved.SourceWorld.ForgetLookupBaseline();
            else saved.SourceWorld.SetLookupBaseline(saved.SourceBuild!, ((SourceSceneSnapshot)saved.Document).World);
            ReportSourceBuild(saved.SourceWorld, saved.SourceBuild!);
        }
        UpdateDocumentCommands();
        return written;
        // The commands followed the save (see SourceWorkspace.IsSaving); a failed one changed nothing else they show.
        StudioCommandException Failed(StudioCommandException failure) { ViewModel.Status = Bounded($"The source project was not saved: {failure.Message}"); UpdateDocumentCommands(); return failure; }
    }
    /// <summary>Whether a build read none of the workspace's unsaved sources: it shows the mission as saved.</summary>
    private static bool ReadsOnlySaved(SourceWorldSession session, SourceSceneState build)
    {
        HashSet<string> dirty = new(session.Workspace.DirtyFiles, StringComparer.OrdinalIgnoreCase);
        return !build.Dependencies.Any(dirty.Contains);
    }
    private async Task<bool> SaveSourceWorldDocumentAsync(DocumentModel doc)
    {
        try
        {
            try { await SaveSourceWorldAsync(doc, CancellationToken.None); return true; }
            // An interrupted save the user put off (Later) blocks saving: Save asks about it again and then saves once more.
            catch (StudioCommandException ex) when (ex.Code == "recovery_required" && doc.SourceWorld is { } session && IsVisible && !automationCloseRequested)
            {
                // Saved again only once a decision resolved something; Later (or a refused decision) leaves the refusal as it was.
                bool resolved = false;
                await CheckSourceRecoveryAsync(session.Root, resolved: () => resolved = true);
                if (!resolved) { ViewModel.Status = ex.Message; SetToolsVisible(true, problems: true); return false; }
                await SaveSourceWorldAsync(doc, CancellationToken.None); return true;
            }
        }
        catch (StudioCommandException ex) { Report(ex); return false; }
        // Closing stopped it before any file was replaced; the status says so.
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>The GUI's Add model: choose a model, name, placement and animations, then rebuild.</summary>
    private async Task AddSourceModelInteractiveAsync(SourceCreationParent? parent = null)
    {
        if (ViewModel.SelectedDocument is not { SourceWorld: { } session } doc) throw new StudioCommandException("unsupported", "Open a map of the source project first.");
        RequireNoDrafts(); RequireSourceWorldIdle(session);
        ValidateCreationParent(doc, parent);
        var scope = await Task.Run(() => SourceObjectEdits.CreationScope(session.Workspace, doc.SourceBuild!, parent));
        SourceObjectBrowser browser = new(this, session.Root, session.Mission,
            ct => Task.Run(() => SourceWorlds.Models(session.Workspace, session.Mission, ct).Where(m => scope.Missions.Count == 1 || m.Path.StartsWith("data/common/models/", StringComparison.OrdinalIgnoreCase)).ToArray() as IReadOnlyList<SourceModelChoice>, ct),
            (path, name, ct) => BeginModelPlacementAsync(doc, path, name, ct, parent), CreationScopeText(scope), commonOnly: scope.Missions.Count > 1);
        if (browser.ShowDialog() != true) CancelModelPlacement();
    }
    private async void AddSourceModelClick(object sender, RoutedEventArgs e) => await RunUi(() => AddSourceModelInteractiveAsync());

    private static object? SourceWorldState(DocumentModel d) => d.SourceWorld is not { } world ? null : new
    {
        mission = world.Mission, sourceMission = (d.Document as SourceSceneSnapshot)?.SourceMission, sourceCapabilities = new SourceGameProfile(d.Document.Game).Capabilities, project = world.Root, script = world.ScriptPath, definitions = world.Workspace.Exists(world.DefinitionsPath) ? world.DefinitionsPath : null,
        current = world.Owner == d, evaluating = world.IsRebuilding, sourceRevision = d.SourceRevision, workspace = SourceWorkspaceState(world.Workspace, includeDetails: false),
        diagnostics = d.SourceBuild?.Notes.Take(64).Select(note => Bounded(note, 512)).ToArray(),
        diagnosticCount = d.SourceBuild?.Notes.Count ?? 0, diagnosticsTruncated = d.SourceBuild is { } diagnostics && (diagnostics.Notes.Count > 64 || diagnostics.Notes.Take(64).Any(note => note.Length > 512)),
        // The edit this build was made for: its notes on its reach, and the lookups by name now finding another node (Problems lists them).
        editNotes = d.SourceEditNotes.Take(16).Select(n => Bounded(n, 512)).ToArray(), editNoteCount = d.SourceEditNotes.Count,
        lookupChangeCount = world.Owner == d ? world.LookupChangeCount : (int?)null
    };
    /// <summary>The project's accepted, unsaved state: what Save would write and what Undo/Redo would change.</summary>
    private static object SourceWorkspaceState(SourceWorkspace workspace, bool includeDetails = true)
    {
        var dirty = workspace.DirtyFiles;
        // A project shares this history across every open mission. Document state is repeated by zstudio_state,
        // so it carries counts and undo state only; source_changes returns the bounded path/history details once.
        int dirtyLimit = includeDetails ? 64 : 0, historyLimit = includeDetails ? 32 : 0;
        return new
        {
            revision = workspace.Revision, contentRevision = workspace.ContentRevision, saving = workspace.IsSaving,
            canUndo = workspace.CanUndo, canRedo = workspace.CanRedo, undo = workspace.UndoLabel is { } undo ? Bounded(undo, 128) : null, redo = workspace.RedoLabel is { } redo ? Bounded(redo, 128) : null,
            labelsTruncated = workspace.UndoLabel?.Length > 128 || workspace.RedoLabel?.Length > 128,
            dirtyFiles = dirty.Take(dirtyLimit).Select(p => Bounded(p, 256)).ToArray(), dirtyFileCount = dirty.Count, dirtyFilesTruncated = dirty.Count > dirtyLimit,
            pathsTruncated = dirty.Take(dirtyLimit).Any(p => p.Length > 256),
            history = workspace.History.Select((t, i) => (Step: t, Index: i)).TakeLast(historyLimit).Select(h => new { id = h.Step.Id, label = Bounded(h.Step.Label, 128), files = h.Step.Files.Take(16).Select(f => Bounded(f.Relative, 256)).ToArray(), pathsTruncated = h.Step.Files.Take(16).Any(f => f.Relative.Length > 256), fileCount = h.Step.Files.Count, undone = h.Index >= workspace.UndoCount }).ToArray(),
            historyCount = workspace.History.Count, historyTruncated = workspace.History.Count > historyLimit
        };
    }

    private void RegisterSourceWorldCommands(StudioCommands r)
    {
        RegisterSourcePickupCommands(r);
        Register(r, "source_world_list", "List source-project map folders with matching gamegen entry scripts, in numeric order. Broken or missing map assets do not hide a map; opening reports its evaluation problems.", false, [.. PageParameters], async (a, token) =>
        {
            string root = SourceProjectRoot ?? throw new StudioCommandException("no_project", "Open a source project first.");
            long generation = ViewModel.WorkspaceGeneration;
            var missions = await ReadSourceWorldMissionsAsync(root, token);
            RequireSourceRead(root, generation, token);
            missions = SourceGameProfile.WorldMaps(missions, ViewModel.SourceGame);
            return Page(missions, a, m => m, m => new { mission = m, game = ViewModel.SourceGame == GameVariant.MechWarrior3 ? "mw3" : "recoil" });
        });
        RegisterJob(r, "source_world_open", "Open or activate one source-project map by evaluating its gamegen entry script, glTF references, textures, resources and animation definitions directly in memory. A different clean map is replaced only after evaluation succeeds; dirty maps require save_document or explicit close_document discard first, and unfinished drafts refuse navigation. Opening, editing, undo_redo and save_document create no ZBD archives. Apply accepts in-memory source edits; save_document writes the owning project sources. Only export creates game archives. Evaluation problems are listed in problems.",
            [P("mission", "string", "Map folder from source_world_list, for example m1 (RECOIL) or c1 (MW3). Only one map remains open; save or explicitly close a dirty map before changing maps.", true), P("sourceMission", "string", "Optional MW3 source mission folder, such as data/c1/zrdr/aipath/m1.")], true,
            async (a, token) => { var doc = await OpenSourceWorldAsync(Text(a, "mission"), token, automation: true, sourceMission: a.ContainsKey("sourceMission") ? Text(a, "sourceMission") : null); return Result(new { document = DocumentState(doc) }); });
        Register(r, "source_world_models", "List physical glTF models of the open source project, including pending edits, paged and filtered by path. Large paths shorten the page without shortening paths; follow nextOffset. A project replacement during inspection returns context_changed; retry for the current project.", false, [.. PageParameters, P("mission", "string", "Optional map folder: list only common/current-map model folders, including subfolders.")], async (a, token) =>
        {
            string root = SourceProjectRoot ?? throw new StudioCommandException("no_project", "Open a source project (a folder with data and gamegen) first.");
            long generation = ViewModel.WorkspaceGeneration;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, ViewModel.WorkspaceToken, shutdownToken);
            token = cancellation.Token;
            var reading = SourceProjectReading;
            var workspace = SourceWorkspaceFor(root);
            long revision = workspace.Revision;
            IReadOnlyList<SourceModelChoice> models;
            try { models = await Task.Run(() => { reading?.Invoke("source_world_models", token); return a["mission"] is JsonValue map ? SourceWorlds.Models(workspace, map.GetValue<string>(), token) : SourceWorlds.Models(workspace, token); }, token); }
            catch (OperationCanceledException) { RequireSourceRead(root, generation, token); throw; }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { throw new StudioCommandException("io_failed", ex.Message); }
            RequireSourceRead(root, generation, token);
            if (sourceWorkspace != workspace || workspace.Revision != revision)
                throw new StudioCommandException("context_changed", "The source project changed during model discovery; retry for the current revision.");
            // Keep usable path identities whole; large paths shorten the page, not the paths, before JSON projection.
            return Page(models, a, m => m.Path, m => new { path = m.Path, folder = m.Folder, name = m.Name }, maximumRowBytes: m => 128 + 6L * (m.Path.Length + m.Folder.Length + m.Name.Length));
        });
        Register(r, "source_world_definitions", "List animation definition files that other missions list with an animation for a root name and this source world does not list yet, such as an enemy's destruction animations. Filter by path before paging; pages retain full paths and contain at most 64 files. Follow nextOffset to discover every matching file; an addition selects at most 64 files.", false,
            [DocumentParameter, P("name", "string", "Root node name, as the model's node would be named.", true),
             new("offset", "integer", "Zero-based matching file offset; follow nextOffset.", Minimum: 0, Maximum: int.MaxValue),
             new("limit", "integer", "Page size, 1–64; default 64.", Minimum: 1, Maximum: SourceWorlds.MaximumDefinitionChoices),
             P("query", "string", "Case-insensitive path filter, applied before pagination.")], async (a, token) =>
        {
            var d = TargetDocument(a); var world = d.SourceWorld ?? throw new StudioCommandException("unsupported", "This document is not a source world.");
            string name = Text(a, "name");
            if (name.Length is 0 or > SourceWorlds.MaximumNameLength) throw new StudioCommandException("invalid_argument", $"Names have 1–{SourceWorlds.MaximumNameLength} characters.");
            var overlay = world.Workspace.Overlay();
            long revision = world.Workspace.ContentRevision;
            IReadOnlyList<SourceDefinitionFile> files;
            try { files = await Task.Run(() => SourceWorlds.DefinitionsFor(world.Root, world.Mission, name, overlay, token), token); }
            catch (InvalidDataException ex) { throw new StudioCommandException("invalid_argument", ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new StudioCommandException("io_failed", ex.Message); }
            if (d.IsDisposed || world.Owner != d) throw new StudioCommandException("stale_document", "The source world was rebuilt or closed during definition discovery.");
            if (world.Workspace.ContentRevision != revision) throw new StudioCommandException("context_changed", "The source workspace changed during definition discovery; try again.");
            return SourceDefinitionPage(name, files, a);
        });
        RegisterJob(r, "source_world_add_model", "Add a physical glTF model to a source world. For a placed addition, models must be in common/current-map model folders, including subfolders. External PNGs can be anywhere in the project if each affected map resolves the referenced files. Add it as one undoable change of the project's workspace: its folder's SetModelDirectory and a LoadGameGen line go before the line of gamegen/mN.gs that writes the world, with Object3DTranslate/Object3DRotate and AddChild under the world when placed. Without position the model is an unplaced root that resources such as aiv.zrd place copies of by name. Definition files are appended to data/mN/zrdr/anim.zad, keeping its comments and layout. The world and its dependencies are evaluated in memory before acceptance; the result identifies the accepted document and revision. Structural changes may replace the presentation. An invalid source graph or animation binding is refused, and cancellation before acceptance leaves the workspace unchanged. Once published, the edit is accepted: the operation waits for its own preview transition, but later cancellation, navigation or preview failure does not retract it. Preview failures are reported in Problems. A stale world returns stale_document until reload_document. While a world of the project is evaluating, its other edits, undo_redo, save_document and reload_document return busy. Save_document writes the owning project sources; only export creates game archives. Completion definitionFiles previews keep at most 64 paths of 512 characters with definitionFileCount and definitionFilesTruncated; inputs and editing retain complete paths.",
            [DocumentParameter, RevisionParameter, P("model", "string", "Project path of the glTF model, as zstudio_source_world_models lists it (for example data/m2/models/bft/ltank.gltf).", true),
             P("name", "string", "Node name: 1–31 letters, digits, '_', '-' or '.'. Resources and animations find the model by it. A placed model's name must not also name a node inside the model, which AddChild would attach instead (build_failed).", true),
             new("position", "object", "Optional world position; omit for an unplaced root.", Properties: [P("x", "number", "World X.", true), P("y", "number", "World Y.", true), P("z", "number", "World Z.", true)]),
             P("heading", "number", "Rotation about Y in degrees (−360 to 360) for a placed model; default 0."),
             new("definitionFiles", "array", "Up to 64 definition files to list, chosen from any page of zstudio_source_world_definitions; omit to list all matching files (refused above 64), or pass [] to list none.", Items: new("", "string", "Complete project path of a definition file (.zad), as discovery lists it."), MaxItems: SourceWorlds.MaximumDefinitionChoices)], true,
            async (a, token) =>
            {
                var d = TargetDocument(a, true); var world = d.SourceWorld ?? throw new StudioCommandException("unsupported", "This document is not a source world.");
                Vector3? position = a["position"] is JsonObject p ? new(Coordinate(p, "x"), Coordinate(p, "y"), Coordinate(p, "z")) : null;
                float heading = a["heading"] == null ? 0 : Coordinate(a, "heading");
                SourceModelAddition model = new(Text(a, "model").Replace('\\', '/'), Text(a, "name"), position, heading);
                try { SourceWorlds.ValidateTokens(model); }
                catch (Exception ex) when (ex is InvalidDataException or IOException) { throw new StudioCommandException("invalid_argument", ex.Message); }
                IReadOnlyList<string> files;
                if (a["definitionFiles"] is JsonArray list)
                    files = list.Select(f => f is JsonValue v && v.TryGetValue<string>(out var path) && path.Length > 0 ? path.Replace('\\', '/') : throw new StudioCommandException("invalid_argument", "Definition files are project paths.")).ToArray();
                else
                {
                    var overlay = world.Workspace.Overlay();
                    try { files = (await Task.Run(() => SourceWorlds.DefinitionsFor(world.Root, world.Mission, model.Name, overlay, token), token)).Select(f => f.Path).ToArray(); }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { throw new StudioCommandException("invalid_argument", ex.Message); }
                    if (files.Count > SourceWorlds.MaximumDefinitionChoices) throw new StudioCommandException("invalid_argument", $"{files.Count:N0} definition files name {model.Name}; choose up to {SourceWorlds.MaximumDefinitionChoices} with definitionFiles (page or filter zstudio_source_world_definitions to find them).");
                }
                bool duplicate = d.Document.Scene?.Nodes.Any(n => n.Name == model.Name) == true;
                // Admission and editing retain complete identities; only the completion preview is shortened.
                // Bound it before accepting the edit, including paths discovered when the argument is omitted.
                var shownFiles = FileResultPreview.Paths(files, files.Count);
                var next = await AddSourceModelAsync(d, new(model, files), token);
                return Result(new { document = DocumentState(next), definitionFiles = shownFiles.Values,
                    definitionFileCount = shownFiles.Count, definitionFilesTruncated = shownFiles.Truncated, duplicateName = duplicate });
            });
        Register(r, "source_changes", "Describe the open source project's unsaved edits: the files save_document would write, the shared edit history (newest last, with undone steps marked) and, for one file, its working text beside the file on disk as a bounded line diff. Diff rows reserve the workspace envelope within a 2 MiB presentation allowance and use at most 1 MiB; Truncated discloses omitted rows while ChangedLines retains the full count (-1 when comparison is bounded). Each line keeps 400 characters plus an ellipsis with TextTruncated. Workspace and history path summaries keep 256 characters, with pathsTruncated flags; full source identities are retained internally and diff.File remains complete. A project, save or edit change during inspection returns context_changed; retry for the current revision.", false,
            [P("file", "string", "Optional project path (for example data/m1/zrdr/puppies.zrd) to diff against the disk."), new("maxLines", "integer", "Diff lines to return; default 200.", Minimum: 1, Maximum: 2000)], async (a, token) =>
        {
            string root = SourceProjectRoot ?? throw new StudioCommandException("no_project", "Open a source project (a folder with data and gamegen) first.");
            var workspace = SourceWorkspaceFor(root);
            long revision = workspace.Revision, generation = ViewModel.WorkspaceGeneration;
            var reading = SourceChangesReading;
            long remaining = 2 * 1024 * 1024 - SourceChangesEnvelopeBytes(root, workspace);
            if (remaining < 512) throw new StudioCommandException("too_large", "The source workspace summary exceeds its presentation allowance.");
            var summary = SourceWorkspaceState(workspace);
            object? diff = null;
            if (a["file"] != null)
            {
                string file = SourceWorkspace.Normalize(Text(a, "file"));
                try { workspace.CheckEditable(file); }
                catch (Exception ex) when (ex is InvalidDataException or IOException) { throw new StudioCommandException("invalid_argument", ex.Message); }
                int maximumLines = Int(a, "maxLines", 200);
                // Reading both versions (up to 16 MiB each) and comparing them stays off the UI thread and observes cancellation.
                diff = await Task.Run(() =>
                {
                    reading?.Invoke(token);
                    return SourceDiff.Describe(file, ReadDiskOrNull(root, file, token), workspace.Read(file, token), maximumLines, token,
                        Math.Min(remaining, SourceDiff.MaximumPresentationBytes));
                }, token);
            }
            token.ThrowIfCancellationRequested();
            if (ViewModel.WorkspaceGeneration != generation || SourceProjectRoot != root || sourceWorkspace != workspace || workspace.Revision != revision)
                throw new StudioCommandException("context_changed", "The source project or its edits changed during diff inspection; try again.");
            return Result(new { project = root, workspace = summary, diff });
        });
    }
    internal static StudioResult SourceDefinitionPage(string name, IReadOnlyList<SourceDefinitionFile> files, JsonObject arguments)
    {
        var page = Page(files, new JsonObject { ["offset"] = Int(arguments, "offset"), ["limit"] = Int(arguments, "limit", SourceWorlds.MaximumDefinitionChoices), ["query"] = Text(arguments, "query") },
            f => f.Path, f => new { path = f.Path, animations = f.Animations.Take(32).Select(n => Bounded(n, 128)).ToArray(), animationCount = f.Animations.Count,
                animationsTruncated = f.Animations.Count > 32 || f.Animations.Take(32).Any(n => n.Length > 128), missions = f.Missions },
            maximumRowBytes: f => 512 + 6L * (f.Path.Length + f.Animations.Take(32).Sum(n => Math.Min(n.Length, 128) + 1L) + f.Missions.Sum(m => m.Length + 1L)));
        var data = page.Data.AsObject();
        var rows = data["items"]!; data.Remove("items"); data["files"] = rows;
        data["name"] = name; data["fileCount"] = files.Count; data["truncated"] = data["nextOffset"] != null;
        return page;
    }
    private static long SourceChangesEnvelopeBytes(string root, SourceWorkspace workspace)
    {
        // Charge before SourceWorkspaceState constructs strings/arrays; six bytes per UTF-16 character
        // covers JSON escaping. Fixed overhead includes labels, field names, counts and null/scalar values.
        long bytes = 4096 + 6L * root.Length + 2 * 129 * 6;
        foreach (string path in workspace.DirtyFiles.Take(64)) bytes += 16 + 6L * Math.Min(path.Length, 257);
        foreach (var step in workspace.History.TakeLast(32))
        {
            bytes += 256 + 6L * Math.Min(step.Label.Length, 129);
            foreach (var file in step.Files.Take(16)) bytes += 16 + 6L * Math.Min(file.Relative.Length, 257);
        }
        return bytes;
    }
    private static byte[]? ReadDiskOrNull(string root, string relative, CancellationToken token)
    {
        string path = SourceProject.Resolve(root, relative);
        if (!File.Exists(path)) return null;
        try { return SourceRead.All(path, SourceProject.MaximumSourceTextBytes, token); }
        catch (InvalidDataException ex) { throw new StudioCommandException("too_large", ex.Message); }
    }
    private static float Coordinate(JsonObject a, string name) => a[name] is JsonValue value && value.TryGetValue<double>(out double number) && double.IsFinite(number) && Math.Abs(number) <= SourceWorlds.MaximumCoordinate
        ? (float)number : throw new StudioCommandException("invalid_argument", $"{name} must be a finite number within ±{SourceWorlds.MaximumCoordinate:N0}.");
}
