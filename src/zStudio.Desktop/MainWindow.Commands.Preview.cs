using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media.Imaging;
using NAudio.Wave;
using zStudio.Automation;
using zStudio.Core;
using zStudio.Rendering;

namespace zStudio.Desktop;

public partial class MainWindow
{
    private static readonly StudioParameter PreviewParameter = P("preview", "string", "Current preview lifetime ID from zstudio_state.", true);
    private void RequirePreview(JsonObject a)
    {
        if (Text(a, "preview") != previewId.ToString() || shownDocument == null) throw new StudioCommandException("stale_preview", "Preview changed. Read zstudio_state.");
    }
    private SceneViewport TargetViewport(JsonObject a)
    {
        RequirePreview(a);
        if (EmptyPreview.Visibility == Visibility.Visible) throw new StudioCommandException("not_ready", EmptyPreview.Text);
        // The rebuilt world's scene is still loading behind the frozen one it replaces.
        if (retiringScene != null) throw new StudioCommandException("not_ready", "The view is reloading after a source edit; read zstudio_state again shortly.");
        return motion?.Viewport ?? animation?.Viewport ?? (SceneHost.Visibility == Visibility.Visible ? scene : null) ?? throw new StudioCommandException("unsupported", "No 3D viewport is active.");
    }
    private AnimationEditor TargetAnimation(JsonObject a)
    { RequirePreview(a); return animation ?? throw new StudioCommandException("unsupported", "Select an animation first."); }
    private static double[] Triple(JsonObject a, string key)
    {
        var array = a[key] as JsonArray;
        if (array?.Count != 3) throw new StudioCommandException("invalid_argument", key + " requires three finite numbers.");
        var values = array.Select(n => n!.GetValue<double>()).ToArray();
        if (values.Any(v => !double.IsFinite(v) || Math.Abs(v) > 1e12)) throw new StudioCommandException("invalid_argument", "Coordinates must be finite and within ±1e12.");
        return values;
    }
    private void RegisterPreviewCommands(StudioCommands r)
    {
        Register(r, "texture_palette", "Read the current texture header and paged RGB565 palette entries, matching the GUI palette inspector.", false, [.. AssetParameters, .. PageParameters], a =>
        {
            var d = TargetDocument(a); var asset = TargetAsset(d, a);
            if (asset.Content is not TextureInfo t) throw new StudioCommandException("unsupported", "Choose a texture.");
            List<object> colors = [];
            if (t.PaletteOffset >= 0)
            {
                var bytes = d.Document.Slice(t.PaletteOffset, t.PaletteLength).Span;
                for (int i = 0; i < bytes.Length / 2; i++)
                {
                    ushort value = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i * 2)..]);
                    int red = value >> 11, green = (value >> 5) & 63, blue = value & 31;
                    colors.Add(new { index = i, rgb565 = value, rgb = new[] { (red << 3) | (red >> 2), (green << 2) | (green >> 4), (blue << 3) | (blue >> 2) } });
                }
            }
            return Result(new { header = asset.Metadata, palette = Page(colors, a, color => System.Text.Json.JsonSerializer.Serialize(color)).Data });
        });
        Register(r, "preview_state", "Read active preview options, camera and playback state. animation.collisionMode is terrain, plane or none; proceduralYLimits describes preview bounds and status includes limit diagnostics. reloading is true while a replacement presentation loads over the frozen previous scene; viewport commands answer not_ready until it is published. Source edits evaluate in memory without archives; ordinary transform updates retain the viewport. objectTransformPreviewNode identifies an object currently drawn with a provisional transform while its source change is evaluated. bft describes the player tank of a Whole world (null without one): vehicle and node (its scene_tree row), adjustable (a source map's choice; compiled worlds draw the defaults), the choice type/primary/secondary, shown (what the view draws: Tracked after a failed or unavailable type, the weapon the game switches to in sub), defaults, types with availability, transitions and reason, secondaries with their gun model and sub-mode permission, gun (drawn nodes, model, missing, sharedWith, line), posing, rebuilding, failure, substitution, hiddenAtStart and the card's note. sections.passes.activationRadii (a RECOIL source map) reports the AI vehicles' activation rings: master (the AI Vehicles row's Activation radius over the shown difficulty's vehicles: true while shown, so pressing hides), shown (how many vehicles of the shown difficulty have their Activation radius toggle on and can show a ring; a ring shown on another difficulty stays chosen for it), rendered (rings the view draws: 0 while Hide UI hides them), truncated (more than 1,024 would draw), handle (the selected vehicle's ring draws its edit handle) and preview (the pending draft's radius, the vehicle card's or the network card's, which the shown rings of its network draw whenever they are drawn; reported while Hide UI hides them too: network and radius, or null; none while the field is as stored). texturePacks retains full choice names and paths on a bounded page (offset/limit, default 100, maximum 200); follow texturePackNextOffset and texturePackCount. Long or escaped paths shorten the page.", false,
            [PreviewParameter, new("offset", "integer", "Zero-based texture-pack choice offset; default 0.", Minimum: 0, Maximum: int.MaxValue), new("limit", "integer", "Texture-pack page size, 1–200; default 100.", Minimum: 1, Maximum: 200)], a =>
        {
            RequirePreview(a);
            var packs = Page(animation == null && SceneHost.Visibility == Visibility.Visible ? TexturePackCombo.Items.Cast<PackChoice>() : [], a,
                maximumRowBytes: p => InspectionResultBudget.Pack(p.Name, p.Path)).Data;
            return Result(new { modelPlacement = ModelPlacementState(), preview = previewId, asset = shownAsset?.Id, reloading = IsViewReloading, objectTransformPreviewNode = (retiringScene ?? scene)?.ObjectTransformPreviewNode,
                animation = shownDocument?.SourceWorld != null && HasWorldAnimationTarget ? WorldAnimationCommandState : animation?.PreviewState(), motion = motion?.State,
                camera = motion?.Viewport.CaptureView() ?? animation?.Viewport.CaptureView() ?? (SceneHost.Visibility == Visibility.Visible ? (retiringScene ?? scene)?.CaptureView() : null),
                framingSelection = motion?.Viewport.FramingSelection ?? animation?.Viewport.FramingSelection ?? (SceneHost.Visibility == Visibility.Visible ? scene?.FramingSelection : null),
                flycam = shownAsset?.Kind == AssetKind.World && scene?.HasFlyWorld == true && !sourceAnimationPreview ? new { active = scene.IsFlyActive, drawDistance = scene.FlyDrawDistance, fog = scene.FlyFog, farDistance = scene.FlyFarDistance } : null,
                ai = AiPreviewState(),
                sections = SectionPreviewState(),
                bft = PlayerTankPreviewState(),
                parachute = ParachuteState(),
                animationPaths = SourceAnimationPathsState(),
                presentation = new { fullscreen=PresentationState.Fullscreen, uiHidden=PresentationState.UiHidden, available=PresentationState.Available },
                lod = motion?.Lod ?? animation?.PreviewLod ?? (SceneHost.Visibility == Visibility.Visible ? (int?)LodCombo.SelectedIndex : null), difficulty = MissionWorldPath != null || motion != null ? null : ViewModel.Difficulty.ToString(),
                mission = animation?.MissionArchive ?? scene?.Mission?.Layout.MissionArchive,
                texturePacks = packs["items"], texturePackCount = packs["total"], texturePackOffset = packs["offset"], texturePackNextOffset = packs["nextOffset"],
                textured = animation != null && !sourceAnimationPreview ? true : SceneHost.Visibility == Visibility.Visible ? TexturesEnabled.IsChecked : null,
                wireframe = animation != null && !sourceAnimationPreview ? false : SceneHost.Visibility == Visibility.Visible ? Wireframe.IsChecked : null,
                faceOrientation = animation?.Viewport.FaceOrientationEnabled ?? (SceneHost.Visibility == Visibility.Visible ? scene?.FaceOrientationEnabled : null),
                bounds = animation != null && !sourceAnimationPreview ? false : SceneHost.Visibility == Visibility.Visible ? BoundsEnabled.IsChecked : null,
                highlight = animation == null && shownAsset?.Kind == AssetKind.World && SceneHost.Visibility == Visibility.Visible && scene != null ? WorldHighlightName(scene.HighlightMode) : null,
                horizon = animation?.Options.Horizon ?? (SceneHost.Visibility == Visibility.Visible ? BackdropEnabled.IsChecked : null),
                texture = decoded == null ? null : new { decoded.Width, decoded.Height, zoom = ZoomSlider.Value, channel = ChannelCombo.SelectedIndex, smooth = SmoothImage.IsChecked },
                sound = wave == null ? null : new { seconds = wave.CurrentTime.TotalSeconds, duration = wave.TotalTime.TotalSeconds, playing = player?.PlaybackState == PlaybackState.Playing } });
        });
        RegisterCameraCommand(r);
        Register(r, "scene_nodes", "List active assembled scene nodes by index (motion previews include only the selected assembly), including instance metadata (64 JSON nodes/1024 text characters per row, inspection_truncated when shortened). Full actor/source identities are retained; long or escaped text shortens pages, so follow nextOffset. MW3 actor labels/query matching use 128-character prefixes; actor NameCharacters/NameTruncated disclose shortening. Full authored data remains available through JSON export.", false, [PreviewParameter, .. PageParameters], a =>
        {
            var viewport = TargetViewport(a); return Page(viewport.InspectableNodes.Where(n => n.Name.Contains(Text(a,"query"),StringComparison.OrdinalIgnoreCase)), a,
                project: n => new { n.Index,n.Name,n.Class, Metadata = JsonData.PreviewObject(n.Metadata, 64, 1024), actor = viewport.Mission?.InspectedActorAt(n.Index) },
                maximumRowBytes: n => InspectionResultBudget.SceneNode(n.Name, n.Class, viewport.Mission?.InspectedActorAt(n.Index)));
        });
        Register(r, "scene_selection", "Select/inspect a scene node with bounded metadata and inspection_truncated. Isolate includes its descendants; isolate and show_all are available only in static model/Whole world previews, matching the GUI. show_all clears row hiding and isolation; initialized part gates and explicit child visibility overrides remain. Reset those with source_map_parts_visibility action reset. In a source map, units and pickups are not isolated (unsupported), as in the World tree; show_all and isolate, like scene_tree show, select in the view an object the card shows as hidden because it was selected in the tree while hidden, when no draft is open (the view selection, the card and scene_inspect selected change).", true, [PreviewParameter, P("action","string","Selection operation; isolate/show_all require a static model or Whole world preview.",true,"select","isolate","show_all"), P("node","integer","Node index.")], a =>
        {
            RequireNoDrafts(); var viewport = TargetViewport(a); string action = Text(a,"action");
            if ((animation != null || motion != null) && action is "isolate" or "show_all")
                throw new StudioCommandException("unsupported", "Isolation is available only in model and Whole world previews. Animation scenes remain fully visible.");
            if (viewport.IsHandleDragging || viewport.IsFlyActive)
                throw new StudioCommandException("busy", SceneInspectionCard.DragRefusal(viewport, "Finish the pickup drag or exit Fly before changing scene selection."));
            if (action == "show_all") { viewport.Isolate(null); isolatedNode = null; hiddenRows.Clear(); pendingHidden = null; ApplyHiddenRows(); if (sourceChromeActive) ShowAllSections(); CurrentInspectionCard?.Refresh(); }
            else
            {
                int node = Int(a,"node",-1); if (!viewport.CanInspectNode(node)) throw new StudioCommandException("stale_record","Scene node unavailable.");
                if (animation == null)
                {
                    // A picked pickup mesh represents its whole placed instance,
                    // matching the GUI's selection and subsequent Isolate command.
                    node = viewport.SelectionOwner?.Invoke(node) ?? viewport.PickupAt(node)?.Root ?? node;
                    // As in the World tree: a source map's units and pickups are shown and hidden one by one, never isolated.
                    if (action == "isolate" && shownDocument is { SourceWorld: not null } isolating && SourceSelection(isolating, viewport.PreviewScene) is { } projection
                        && projection.PassOf(projection.Owner(node)) is { Kind: "aiv" or "puppies" })
                        throw new StudioCommandException("unsupported", "AI vehicles and pickups are shown and hidden one by one (scene_tree hide/show on their rows), or all at once on their section's row; they are not isolated.");
                    if (node < 0)
                    {
                        RefreshSceneTree();
                        if (sceneTree?.Reveal(node) == null) throw new StudioCommandException("stale_record", "Source selection owner is not in the current scene hierarchy.");
                    }
                    InspectNode(node);
                }
                if (action == "select")
                {
                    // Clearing an unrelated geometry card is part of selecting
                    // this source, not an explicit deselection of the source row.
                    bool previous = changingSceneTree; changingSceneTree = true;
                    try { if (!viewport.SelectInspectionNode(node)) viewport.SelectInspection(null, false); }
                    finally { changingSceneTree = previous; }
                    RevealSceneNode(node);
                }
                viewport.SelectFramingNode(node);
                if (action == "isolate") { isolatedNode = node; ApplyIsolation(viewport); ReselectShownSelection(); CurrentInspectionCard?.Refresh(); RefreshRowEyes(); }
                if (node < 0 && sceneTree?.Reveal(node) is { Synthetic: true } sourceRow)
                    return Result(SceneTreeProperties(sourceRow));
                if (node < 0) throw new StudioCommandException("stale_record", "Source selection owner is not in the current scene hierarchy.");
                return Result(JsonData.PreviewObject(viewport.PreviewScene!.Nodes[node].Metadata));
            }
            return Result(new { visible = "all" });
        });
        RegisterJob(r, "scene_options", "Set static model/world options: lod(integer), difficulty(Easy/Medium/Hard; RECOIL only, MW3 uses missions), textures/wireframe/faceOrientation/bounds/horizon(boolean), texturePack(path or empty for automatic), highlight(none/nonDefaultSoils/canModify/clipTo/canModifyAndClipTo/zones/polygonZones/landmarks), aiNodes/aiThroughGeometry(boolean), aiNetwork(all or ID with aiSnapshot), pickupsByType(boolean; source maps: Group by type in the Pickups section, for the session), animationsByStart(boolean; source maps: Group by start in the Animations section, a row per start kind instead of the files, for the session; preview_state sections.animationsByStart), bftType/bftPrimary/bftSecondary (source maps: how the view draws the player tank, a preview choice for the open map: never saved, no undo; applied together and published like difficulty; preview_state.bft reports it). Highlights and AI are Whole world only. In a source map zones and AI networks are shown one by one (scene_tree show/hide): highlight zones or polygonZones chooses the kind of zone colour (every zone shows when none did), another highlight hides every zone; aiNodes shows or hides every network; aiNetwork filters and aiThroughGeometry false are refused (networks are always drawn through geometry, at half strength where it hides them).", [PreviewParameter,SceneChanges], false, async (a, token) =>
        {
            RequirePreview(a); RequireNoDrafts(shownDocument); if (animation != null && !sourceAnimationPreview || motion != null) throw new StudioCommandException("unsupported","Use animation_options or motion_preview.");
            if (sourceAnimationPreview && (a["changes"] as JsonObject)?.Any(p => p.Key is "lod" or "difficulty" or "texturePack" or "bftType" or "bftPrimary" or "bftSecondary") == true)
                StopWorldAnimationForEdit();
            TargetViewport(a);
            if (shownDocument?.SourceWorld is { } sourceWorld && (sourceWorld.IsRebuilding || sourceWorkspaceBusy))
                throw new StudioCommandException("busy", "The source scene is being evaluated; change its presentation options when it is ready.");
            var doc = shownDocument!; var asset = shownAsset!;
            var changes = (JsonObject)a["changes"]!;
            bool changesFly = changes.ContainsKey("flyDrawDistance") || changes.ContainsKey("flyFog");
            if (changesFly && (scene?.HasFlyWorld != true || sourceAnimationPreview || asset.Kind != AssetKind.World))
                throw new StudioCommandException("unsupported", "Flycam visibility requires a RECOIL Whole world preview.");
            bool changesAi = changes.Any(p => p.Key is "aiNodes" or "aiThroughGeometry" or "aiNetwork" or "aiSnapshot");
            string? requestedAiNetwork = changes.ContainsKey("aiNetwork") ? Text(changes, "aiNetwork") == "all" ? null : Text(changes, "aiNetwork") : aiNetworkFilter;
            long aiGeneration = aiOptionsGeneration;
            string? expectedAiSnapshot = scene?.AiNetworks.Id;
            if (changesAi)
            {
                if (!IsAiWorld) throw new StudioCommandException("unsupported", "AI visualization is available only in Whole world.");
                if ((changes.ContainsKey("aiSnapshot") || changes.ContainsKey("aiNetwork") && requestedAiNetwork != null) && Text(changes, "aiSnapshot") != expectedAiSnapshot)
                    throw new StudioCommandException("stale_snapshot", "Supply the current aiSnapshot from preview_state.ai.");
                if (requestedAiNetwork != null && !scene!.AiNetworks.Networks.Any(n => n.Id == requestedAiNetwork))
                    throw new StudioCommandException("stale_record", "AI network unavailable.");
                // A source map shows its networks one by one (the World tree's eyes), always through geometry.
                if (sourceChromeActive && doc.SourceWorld != null)
                {
                    if (changes.ContainsKey("aiNetwork") && requestedAiNetwork != null)
                        throw new StudioCommandException("unsupported", "In a source map, show or hide AI networks one by one with scene_tree show/hide on their rows.");
                    if (changes.ContainsKey("aiThroughGeometry") && !Flag(changes, "aiThroughGeometry", true))
                        throw new StudioCommandException("unsupported", "A source map always draws AI networks through geometry (at half strength where geometry hides them).");
                }
            }
            if (changes.ContainsKey("highlight") && asset.Kind != AssetKind.World)
                throw new StudioCommandException("unsupported", "Surface highlighting is available only in Whole world.");
            if (changes.ContainsKey("highlight") && sourceChromeActive && doc.SourceWorld != null && Text(changes, "highlight") is "zones" or "polygonZones" && sceneTree?.Sections?.Zones.Any(z => z.Used) != true)
                throw new StudioCommandException("unsupported", "This map has no zones to colour yet.");
            // MW3 previews select an authored mission; the shared RECOIL difficulty preference does not apply.
            if (changes.ContainsKey("difficulty") && (doc.Document.Game == GameVariant.MechWarrior3 || scene?.Mission is { } shown && (!shown.Layout.DifficultyApplies || shown.Layout.MissionArchive != null)))
                throw new StudioCommandException("unsupported", "MechWarrior 3 previews use missions instead of difficulty.");
            // Schema validation covers types/enums. Validate current-view constraints
            // for the entire batch before any control, preference or renderer changes.
            int? requestedLod = changes.ContainsKey("lod") ? Int(changes, "lod") : null;
            if (requestedLod is int rank && (rank < 0 || rank >= LodCombo.Items.Count))
                throw new StudioCommandException("invalid_argument", "LOD outside available range.");
            PackChoice? requestedPack = null;
            if (changes.ContainsKey("texturePack"))
                requestedPack = TexturePackCombo.Items.Cast<PackChoice>().FirstOrDefault(p => (p.Path ?? "").Equals(Text(changes, "texturePack"), StringComparison.OrdinalIgnoreCase))
                    ?? throw new StudioCommandException("invalid_argument", "Choose an available texture variant.");
            if (changes.ContainsKey("pickupsByType") && (!sourceChromeActive || doc.SourceWorld == null))
                throw new StudioCommandException("unsupported", "Group by type applies to a source map's Pickups section.");
            if (changes.ContainsKey("pickupsByType") && Flag(changes, "pickupsByType") != pickupsByType) RequireGroupingTreeReady();
            if (changes.ContainsKey("animationsByStart") && (!sourceChromeActive || doc.SourceWorld == null))
                throw new StudioCommandException("unsupported", "Group by start applies to a source map's Animations section.");
            if (changes.ContainsKey("animationsByStart") && Flag(changes, "animationsByStart") != animationsByStart) RequireGroupingTreeReady("Group by start");
            // The player tank: the whole requested state, checked against the shown map before anything changes.
            PlayerTankState? requestedTank = null;
            if (changes.Any(p => p.Key is "bftType" or "bftPrimary" or "bftSecondary"))
            {
                var current = scene?.Mission?.PlayerTank is { } shownTank ? ChosenTank(shownTank) : PlayerTankState.Default;
                requestedTank = current with
                {
                    Type = changes.ContainsKey("bftType") ? PlayerTankPresentation.Parse(Text(changes, "bftType")) ?? throw new StudioCommandException("invalid_argument", "Use tracked, amphibious, hover or sub.") : current.Type,
                    Primary = changes.ContainsKey("bftPrimary") ? Text(changes, "bftPrimary") : current.Primary,
                    Secondary = changes.ContainsKey("bftSecondary") ? Text(changes, "bftSecondary") : current.Secondary,
                };
                RequirePlayerTankChange(requestedTank, changes.ContainsKey("bftSecondary"));
            }
            bool tankApplied = false;
            long highlightGeneration = worldHighlightGeneration;
            // As in the GUI, whose overlay buttons are disabled while the polygon zone tool is engaged.
            if (ZoneToolEngaged && (changes.ContainsKey("highlight") || changes.ContainsKey("faceOrientation")))
                throw new StudioCommandException("busy", "The overlays pause while the polygon zone tool is engaged; leave it first.");
            foreach (var (name,value) in changes)
            {
                token.ThrowIfCancellationRequested();
                if (shownDocument != doc || shownAsset != asset) throw new StudioCommandException("context_changed", "The user selected another preview.");
                Task<Guid?>? refresh = null;
                switch(name)
                {
                    // Publish the highlight only after every requested refresh succeeds.
                    case "flyDrawDistance": case "flyFog": case "highlight": break;
                    case "aiNodes": case "aiThroughGeometry": case "aiNetwork": case "aiSnapshot": break;
                    case "faceOrientation": FaceOrientation.IsChecked = value!.GetValue<bool>(); ApplySceneOptions(); break;
                    case "textures": TexturesEnabled.IsChecked = value!.GetValue<bool>(); ApplySceneOptions(); break;
                    case "wireframe": Wireframe.IsChecked = value!.GetValue<bool>(); ApplySceneOptions(); break;
                    case "bounds": BoundsEnabled.IsChecked = value!.GetValue<bool>(); ApplySceneOptions(); break;
                    case "pickupsByType": SetPickupsByType(value!.GetValue<bool>()); break;
                    case "animationsByStart": await SetAnimationsByStartAsync(value!.GetValue<bool>(), token: token); break;
                    case "bftType": case "bftPrimary": case "bftSecondary":
                        if (tankApplied) break;
                        tankApplied = true;
                        if (posingTank == null && ShownPlayerTank is { } drawn && requestedTank == ChosenTank(drawn)) break;
                        refresh = StartPlayerTankRefresh(doc, asset, requestedTank!); await (previewWork = refresh); break;
                    case "difficulty":
                        if (!Enum.TryParse<MissionDifficulty>(value!.GetValue<string>(),out var difficulty) || !Enum.IsDefined(difficulty)) throw new StudioCommandException("invalid_argument","Use Easy, Medium or Hard.");
                        bool changedDifficulty = ViewModel.Difficulty != difficulty;
                        long expectedRefreshGeneration = staticRefreshGeneration + (changedDifficulty && asset.Kind == AssetKind.World ? 1 : 0);
                        ViewModel.Difficulty = difficulty;
                        token.ThrowIfCancellationRequested();
                        // Binding/status callbacks can start another refresh before
                        // the setter returns. Never adopt that request's task as ours.
                        if (staticRefreshGeneration != expectedRefreshGeneration || ViewModel.Difficulty != difficulty)
                            throw new StudioCommandException("context_changed", "The requested difficulty was superseded. Read zstudio_state before retrying.");
                        if (asset.Kind == AssetKind.World && (changedDifficulty || staticRefresh != null))
                        { refresh = staticRefreshWork; await previewWork; }
                        break;
                    case "lod": updating = true; LodCombo.SelectedIndex = requestedLod!.Value; updating = false; refresh = RefreshStaticSceneAsync(doc,asset); await (previewWork = refresh); break;
                    case "horizon": updating = true; BackdropEnabled.IsChecked = value!.GetValue<bool>(); updating = false; refresh = RefreshStaticSceneAsync(doc,asset); await (previewWork = refresh); break;
                    case "texturePack": updating = true; TexturePackCombo.SelectedItem = requestedPack; updating = false; refresh = RefreshStaticSceneAsync(doc,asset); await (previewWork = refresh); break;
                    default: throw new StudioCommandException("unknown_option",name);
                }
                token.ThrowIfCancellationRequested();
                if (shownDocument != doc || shownAsset != asset || refresh != null && staticRefreshWork != refresh)
                    throw new StudioCommandException("context_changed", "The scene refresh was superseded. Read zstudio_state before retrying.");
                if (refresh != null)
                {
                    var published = await refresh;
                    if (published == null) throw new StudioCommandException("preview_unavailable", "The requested scene was not published. " + ViewModel.Status);
                    if (previewId != published) throw new StudioCommandException("context_changed", "The published preview was replaced. Read zstudio_state before retrying.");
                }
            }
            if (changesAi && (aiGeneration != aiOptionsGeneration || expectedAiSnapshot != scene?.AiNetworks.Id))
                throw new StudioCommandException("context_changed", "AI visualization or its source graph changed during this request.");
            if (changes.ContainsKey("highlight"))
            {
                if (worldHighlightGeneration != highlightGeneration)
                    throw new StudioCommandException("context_changed", "The user changed the highlight during this request. Read zstudio_state before retrying.");
                SetWorldHighlightMode(Text(changes, "highlight") switch
                {
                    "nonDefaultSoils" => WorldHighlightMode.NonDefaultSoils,
                    "canModify" => WorldHighlightMode.CanModify,
                    "clipTo" => WorldHighlightMode.ClipTo,
                    "canModifyAndClipTo" => WorldHighlightMode.CanModifyAndClipTo,
                    "zones" => WorldHighlightMode.Zones,
                    "polygonZones" => WorldHighlightMode.PolygonZones,
                    "landmarks" => WorldHighlightMode.Landmarks,
                    _ => WorldHighlightMode.None
                });
            }
            if (changesAi && sourceChromeActive && doc.SourceWorld != null)
            {
                // aiNodes is the AI Networks row's master eye: every network shown, or hidden.
                if (changes.ContainsKey("aiNodes") && ShowAllNetworks(Flag(changes, "aiNodes", true))) { ReconcileMasters(); ApplySectionPresentation(); }
            }
            else if (changesAi) SetAiOptions(Flag(changes, "aiNodes", aiVisible), Flag(changes, "aiThroughGeometry", aiThroughGeometry), requestedAiNetwork);
            if (changesFly)
                scene!.SetFlyVisibility(Flag(changes, "flyDrawDistance", scene.FlyDrawDistance), Flag(changes, "flyFog", scene.FlyFog));
            return Result(new { preview = previewId, ViewModel.Status });
        });
        RegisterJob(r, "animation_options", "Set an animation preview's presentation and transport. A compiled animation (its isolated preview): map, grid, collision (the flat ground plane), horizon, faceOrientation, followCamera, effects (bool), height (-999..999, the scenario's Height), lod, difficulty (RECOIL only; MW3 uses missions), and the transport's speed (0.25, 0.5, 1, 2), replay, mute, volume. What the run is made of moved to animation_scenario (no aliases): seed, condition, activationOrigin, activationTarget, range, autoRange, playbackRange (its range is animation_scenario inputs range), worldPath, root and phase are refused (code moved) with a pointer to it. A source map in Animation mode: speed (0.25, 0.5, 1, 2), volume, mute, followCamera and replay (also while a source draft is open: they never change the run), effects and playbackRange [start, end] (collision is refused: source maps always use standable terrain); range and autoRange (now playbackRange), the Timing view's keys (animation_timing options) and the scenario's (animation_scenario) are refused with code moved and a pointer. In both, every key and value is checked before any of it applies, so a refused request changes nothing. A compiled Whole world's drop-window player is animation_scenario inputs {player}.", [PreviewParameter,AnimationChanges], false, async (a, _) =>
        {
            if (shownDocument?.SourceWorld != null)
            {
                RequirePreview(a);
                var mapChanges = (JsonObject)a["changes"]!;
                // Refused before anything changes: an option that moved (code moved, with its new home), and a pending draft
                // when an option changes what the run covers (speed, volume, mute, Follow camera and Loop range keep a draft), and a bad value.
                if (mapChanges.Any(c => c.Value == null)) throw new StudioCommandException("invalid_argument", "Use an explicit value.");
                WorldAnimationOptions([.. mapChanges.Select(c => (c.Key, (object)c.Value!))]);
                await Task.CompletedTask;
                return Result(WorldAnimationCommandState);
            }
            if (animation == null && IsAiWorld && shownDocument != null)
            {
                // A compiled Whole world has no animation preview: only the drop analysis's player moved (to the scenario, no aliases).
                var worldChanges = (JsonObject)a["changes"]!;
                if (worldChanges.ContainsKey("activationTarget"))
                    throw new StudioCommandException("moved", "The drop-window analysis measures from the scenario's player: animation_scenario inputs {player: {kind: custom, x, y, z}}.");
                throw new StudioCommandException("unsupported", "A compiled Whole world has no animation preview to set; select an animation in an anim.zbd file, or use animation_scenario inputs {player} for the drop-window analysis.");
            }
            var editor = TargetAnimation(a); RequireNoDrafts(shownDocument);
            var animationChanges = (JsonObject)a["changes"]!;
            // Refused before anything changes: what moved to animation_scenario (seed, conditions, the player, the range, the world, the root).
            foreach (var (name, _) in animationChanges)
                if (AnimationEditor.MovedToScenario(name) is { } moved) throw new StudioCommandException("moved", moved);
            if (animationChanges.ContainsKey("difficulty") && !animationChanges.ContainsKey("worldPath") && editor.Mw3WorldPath != null)
                throw new StudioCommandException("unsupported", "MechWarrior 3 previews use missions instead of difficulty.");
            if (animationChanges.Any(c => c.Value == null)) throw new StudioCommandException("invalid_argument", "Use an explicit value.");
            // Every key and value is checked before any applies (a refused request changes nothing), as in a source map.
            await editor.SetPreviewOptionsAsync([.. animationChanges.Select(c => (c.Key, c.Value!))], () => RequirePreview(a));
            RequirePreview(a); RequireCompiled(editor);
            return Result(editor.PreviewState());
        });
        RegisterJob(r, "animation_transport", "Play, pause, stop, step or seek the current animation, in seconds: previous and next step one 1/60 s preview tick and pause; seek goes to the tick at or before seconds (state.time reads it back); start goes to the playback range's start. The playback range is Auto by default, measured in the background (rangeState: mode auto or custom, text: why Auto ends where it does, auto: its kind, seconds, explanation, lastTimed, afterLastTimed, timedOut; measuring; hint while the playhead rests at an end the 5 s rule or Extend set while the run goes on): what ends ends there (sound and effect tails included), what loops forever where every loop has gone round once (a constant spin, procedural rotation without a timer, after one revolution), what goes on without a timed end (debris falling until it lands, a launch, collision, a wait for a release or a gate) 5 s after the last timed event (or later where a spin goes round or a tail ends); several starts and calls take the latest. extend lengthens the range by 5 s and makes it Custom: alone it changes only the range, as the range flyout's and the ruler's Extend +5 s (playing goes on, a resting playhead stays); with play true playback goes on from the playhead, as the hint's Extend +5 s does (an Auto end still measuring is waited for). auto returns it to Auto, measuring again when no measurement is kept or the kept one timed out (TimedOut: its 15 s wall-clock backstop stopped it on a busy machine), and returns the result. A deterministic work limit bounds the measurement, the same on any machine. Opening a definition in Animation mode measures Auto at once, in the background (nothing plays); until it arrives rangeState.measuring is true, auto null, range provisional and canExtend false. In a source map a custom range is animation_options playbackRange, in a compiled animation animation_scenario inputs range.", [PreviewParameter,P("action","string","Transport action.",true,"play","pause","stop","start","previous","next","seek","extend","auto"),P("seconds","number","Seek time in seconds."),P("play","boolean","With extend: play on from the playhead after lengthening the range (the transport hint's Extend +5 s).")], false, async (a, token) =>
        {
            bool play = Flag(a, "play");
            if (a["play"] != null && Text(a, "action") != "extend") throw new StudioCommandException("invalid_argument", "play goes with extend only (the transport hint's Extend +5 s); use action play to play.");
            if (shownDocument?.SourceWorld != null)
            {
                RequirePreview(a);
                await WorldAnimationTransportAsync(Text(a,"action"), Number(a,"seconds"), token, play);
                return Result(WorldAnimationCommandState);
            }
            var editor = TargetAnimation(a); RequireNoDrafts(shownDocument);
            // A request takes the Auto range the background measurement is about to give (a seek is checked against it).
            if (Text(a, "action") is not ("pause" or "stop") && editor.MeasuringTask is { } pending) await pending;
            RequirePreview(a); RequireCompiled(editor);
            // The range's Extend +5 s and Auto, as the GUI's flyout, ruler and hint.
            switch (Text(a, "action"))
            {
                case "extend": CompiledExtend(play); return Result(editor.PreviewState());
                case "auto": await CompiledRangeAsync(null); return Result(editor.PreviewState());
            }
            await editor.TransportAsync(Text(a,"action"),Number(a,"seconds"));
            RequirePreview(a); RequireCompiled(editor);
            return Result(editor.PreviewState());
        });
        Register(r, "animation_runtime", "Read preview status, sequence runtime, dispatched event occurrences, problems or bound scene nodes; in a source map also instances, scoped condition outcomes, each start attempt's activation prerequisites (prerequisites: outcome met, refused, or ignored by the scenario's rule, with every check; evidence only), player: the player reference range conditions and range gates measure from at the playhead (position, source: aiv start, opening handover, custom, none, or RECOIL callback 10 or 17 with when it moved it; frozen once RECOIL callback 11 suspended the player; MW3 callbacks are traced; evaluated false before a run, when it is the scenario's setting) and every change of the run (paged changes), and, in Animation mode, notices: every notice of the opened animation as the view bar's chip lists it (kind approximation, support, ignoredPrerequisites, refused, unavailable, preview, limit, excludedEffect or excludedCheck; generic true for a preview approximation the cards group as n preview approximations; its text, severity, count and time; node and lane name the graph node and Timing lane whose ⚠ badge counts an item-specific one, row the graph row; animation_graph select or animation_timing select go to it; an excludedEffect is an excluded call the run reached that stops, resets or invalidates a binding of the run in the game, as a background what-if run of the same scenario with that call path and every path below it included showed: excludedEffect gives its callPath, the excludingCall (entry, definition, sequence, event, target, time, edge: its call port), effect stop, reset or invalidate, the affected binding, by: the event that does it (entry, sequence, event, label) and the calls on the way, seconds: when it does it on the shared clock, and includePaths (includePathCount in all; includePath is the call's own), which its Include includes with animation_scenario include, included true; one excludedCheck notice counts the checks still running (excludedCheck.checking: read again until it is 0) and the candidates not checked (notChecked past the first 8, failed)). Scene metadata previews retain at most 64 JSON nodes and 1024 text characters, with inspection_truncated; full metadata is available through JSON export. Identities remain complete; long rows shorten pages, so follow nextOffset. Timing thresholds and observed dispatches remain distinct.", false,
            [PreviewParameter,P("section","string","Data section; instances, conditions and prerequisites are source-world run observations.",true,"status","sequences","events","problems","scene","instances","conditions","prerequisites","notices","player"),.. PageParameters], a =>
            {
                RequirePreview(a);
                if (CompiledAnimationShown && Text(a, "section") == "notices")
                {
                    // The compiled preview's chip: the same notices of its shown animation.
                    RefreshCompiledNotices();
                    return Page(compiledNotices, a, n => n.Text + " " + n.Kind, project: n => n.Json(), maximumRowBytes: n => n.RowBytes);
                }
                if (shownDocument?.SourceWorld == null && Text(a, "section") is "instances" or "conditions" or "prerequisites" or "notices" or "player")
                    throw new StudioCommandException("unsupported", "Instance and scoped-condition observations belong to source-world animation runs.");
                return Result(shownDocument?.SourceWorld != null ? WorldAnimationRuntimeData(Text(a,"section"),Int(a,"offset"),Int(a,"limit",100),Text(a,"query"))
                    : TargetAnimation(a).RuntimeData(Text(a,"section"),Int(a,"offset"),Int(a,"limit",100),Text(a,"query")));
            });
        RegisterJob(r, "animation_select", "Select an authored sequence/event without changing playback phase or seeking: in a source map's Animation mode the opened binding's sequence or event shows in the Inspector; in a compiled animation its node or row is selected in the graph, as animation_graph select does.",
            [PreviewParameter,P("sequence","string","Sequence GUID; omit for entry."),P("event","string","Event GUID; omit for sequence.")], false, async (a, token) =>
        {
            if (shownDocument?.SourceWorld != null)
            {
                RequirePreview(a); await WorldAnimationSelectSourceAsync(GuidArg(a,"sequence"), GuidArg(a,"event"), token);
                return Result(WorldAnimationCommandState);
            }
            // A compiled animation: the graph's selection (its sequence node or its event's row), as animation_graph select.
            var editor = TargetAnimation(a); RequireNoDrafts(shownDocument);
            Guid sequence=GuidArg(a,"sequence"), ev=GuidArg(a,"event");
            var entry=shownDocument!.Document.Animations!.Entries[editor.EntryIndex];
            if (sequence != Guid.Empty && !entry.AllSequences.Any(s => s.Id==sequence && (ev==Guid.Empty || s.Events.Any(e=>e.Id==ev))) || sequence==Guid.Empty && ev!=Guid.Empty)
                throw new StudioCommandException("stale_record","Authored sequence/event is unavailable.");
            var layout = RequireCompiledGraph();
            string id = sequence == Guid.Empty ? "" : ev == Guid.Empty ? zStudio.Core.Animation.AnimationGraph.SequenceId(editor.EntryIndex, sequence)
                : layout.Graph.RowOf(editor.EntryIndex, ev)?.Id ?? throw new StudioCommandException("stale_record", "The event has no row in the graph.");
            await CompiledSelectAsync(id);
            return Result(new { sequence, @event = ev, selection = compiledSelection });
        });
        Register(r, "texture_view", "Inspect or set texture presentation. Channels: 0 RGBA, 1 RGB, 2 Alpha, 3 Red, 4 Green, 5 Blue. Coordinates are texture pixels.", true,
            [PreviewParameter,P("zoom","number","Zoom factor."),P("fit","boolean","Fit texture to viewer."),P("channel","integer","Channel index 0–5."),P("smooth","boolean","Use smooth scaling."),P("panX","number","Horizontal scroll offset in DIP."),P("panY","number","Vertical scroll offset in DIP."),P("x","integer","Pixel X to inspect."),P("y","integer","Pixel Y to inspect.")], a =>
        {
            RequirePreview(a); if(decoded == null) throw new StudioCommandException("unsupported","Select a texture first.");
            if(a.ContainsKey("zoom")) { double zoom=Number(a,"zoom"); if(zoom<ZoomSlider.Minimum || zoom>ZoomSlider.Maximum) throw new StudioCommandException("invalid_argument","Zoom outside slider range."); ZoomSlider.Value=zoom; }
            if(a.ContainsKey("channel")) { int channel=Int(a,"channel"); if(channel<0 || channel>=ChannelCombo.Items.Count) throw new StudioCommandException("invalid_argument","Unknown channel."); ChannelCombo.SelectedIndex=channel; }
            if(a.ContainsKey("smooth")) SmoothImage.IsChecked=Flag(a,"smooth"); if(Flag(a,"fit")) FitImage(); UpdateImage();
            if(a.ContainsKey("panX")) ImageScroll.ScrollToHorizontalOffset(Number(a,"panX")); if(a.ContainsKey("panY")) ImageScroll.ScrollToVerticalOffset(Number(a,"panY"));
            int x=Int(a,"x"),y=Int(a,"y"); if(x<0 || y<0 || x>=decoded.Width || y>=decoded.Height) throw new StudioCommandException("invalid_argument","Pixel outside texture."); int at=(y*decoded.Width+x)*4;
            return Result(new { decoded.Width,decoded.Height,x,y,rgba=decoded.Rgba.AsSpan(at,4).ToArray().Select(b=>(int)b),zoom=ZoomSlider.Value, metadata=shownAsset?.Metadata });
        });
        Register(r, "sound_transport", "Control the selected sound preview and read waveform/cue metadata.", true,
            [PreviewParameter,P("action","string","Playback action.",true,"read","play","pause","stop","seek"),P("seconds","number","Seek seconds.")], a =>
        {
            RequirePreview(a); if(wave==null) throw new StudioCommandException("unsupported","Select a sound first.");
            switch(Text(a,"action")) { case "play": PlaySound(); break; case "pause": player?.Pause(); break; case "stop": player?.Stop(); wave.Position=0; break; case "seek": SeekAudio(Number(a,"seconds")); break; }
            UpdateAudioPosition(); return Result(new { seconds=wave.CurrentTime.TotalSeconds,duration=wave.TotalTime.TotalSeconds,state=(player?.PlaybackState ?? PlaybackState.Stopped).ToString(),waveInfo });
        });
        Register(r, "capture", "Capture the current preview or a zStudio-owned window as PNG; never captures other applications. 3D images fit within width/height without distortion or resizing the viewport. Texture/window captures keep native dimensions.", false,
            [P("target","string","Capture target.",true,"preview","window","properties"),P("preview","string","Current preview lifetime ID from zstudio_state; required for target=preview."),P("width","integer","Maximum 3D image width, 1–4096; default 1280."),P("height","integer","Maximum 3D image height, 1–4096; default 720.")], a =>
        {
            string target=Text(a,"target"); BitmapSource image;
            if (target == "preview") RequirePreview(a);
            if(target=="window" || target=="properties") image=StudioCapture.Window(target=="window" ? this : propertiesWindow ?? throw new StudioCommandException("not_ready","Properties is closed."));
            else if(decoded!=null) image=MakeBitmap(decoded,ChannelCombo.SelectedIndex);
            else { int w=Int(a,"width",1280),h=Int(a,"height",720); if(w is <1 or >4096 || h is <1 or >4096) throw new StudioCommandException("invalid_argument","Capture dimensions must be 1–4096."); image=(motion?.Viewport ?? animation?.Viewport ?? (SceneHost.Visibility == Visibility.Visible ? retiringScene ?? scene : null) ?? throw new StudioCommandException("not_ready","No image/3D preview is loaded. Use target=window for other viewers.")).RenderImage(w,h,preserveAspect:true); }
            using MemoryStream bytes=new(); PngBitmapEncoder encoder=new(); encoder.Frames.Add(BitmapFrame.Create(image)); encoder.Save(bytes);
            return new(Result(new { image.PixelWidth,image.PixelHeight,mimeType="image/png", preview = target == "preview" ? (Guid?)previewId : null, asset = target == "preview" ? shownAsset?.Id : null }).Data,bytes.ToArray());
        });
        RegisterWorkspacePresentation(r);
    }
}
