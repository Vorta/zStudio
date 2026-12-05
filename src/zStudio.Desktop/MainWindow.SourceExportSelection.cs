using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using zStudio.Automation;
using zStudio.Core.Sources;

namespace zStudio.Desktop;

public partial class MainWindow
{
    internal Action<CancellationToken>? SourceExportPlanning { get; set; }

    /// <summary>
    /// Reads the open project's output plan once, as the Export ZBD files window shows it for both targets: each target's
    /// outputs with its remembered choices (design/export-target-v1-v2.md §5.1).
    /// </summary>
    private async Task<SourceExportModels> LoadExportModelsAsync(CancellationToken token)
    {
        string root = SourceProjectRoot ?? throw new StudioCommandException("no_project", "Open a source project first.");
        long generation = ViewModel.WorkspaceGeneration;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, ViewModel.WorkspaceToken);
        var plan = await Task.Run(() =>
        {
            SourceExportPlanning?.Invoke(cancellation.Token);
            return SourceBuilder.Plan(root, token: cancellation.Token);
        }, cancellation.Token);
        bool Current() => !shutdownToken.IsCancellationRequested && generation == ViewModel.WorkspaceGeneration && root == SourceProjectRoot;
        cancellation.Token.ThrowIfCancellationRequested();
        if (!Current()) throw new StudioCommandException("context_changed", "The project changed; choose the export again.");
        return new(new(plan, ExportTarget.V1, ViewModel.Settings, Current), new(plan, ExportTarget.V2, ViewModel.Settings, Current),
            ViewModel.SourceGame == zStudio.Core.GameVariant.MechWarrior3 ? new(plan, ExportTarget.Mw3, ViewModel.Settings, Current) : null);
    }

    /// <summary>
    /// What would refuse an export now, as the export window shows it: another operation, unfinished input, or unsaved
    /// edits to the project's files (exports read the files on disk).
    /// </summary>
    private SourceExportBlock? ExportBlocker(string root)
    {
        if (operation != null) return new("An export, validation or source operation is already running.", "Wait for the running export, validation or source operation to finish");
        try { RequireNoDrafts(); }
        catch (StudioCommandException) { return new(GuiDraftRefusal() + " Exports read the files on disk.", "Apply or revert the unfinished changes first"); }
        string project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), prefix = Path.EndsInDirectorySeparator(project) ? project : project + Path.DirectorySeparatorChar;
        if (ViewModel.Documents.FirstOrDefault(d => d.IsDirty && (d.SourceWorld is { } world ? world.Root.Equals(project, StringComparison.OrdinalIgnoreCase)
            : Path.GetFullPath(d.Path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) is { } dirty)
            return new($"{dirty.SourceWorld?.Mission ?? Path.GetFileName(dirty.Path)} has unsaved edits. Exports read the files on disk: save or discard them first.", "Save or discard the unsaved edits first");
        return null;
    }

    internal SourceExportSelectionDialog CreateExportSelectionDialog()
    {
        string? root = SourceProjectRoot;
        return new(this, new SourceExportWindowServices
        {
            Load = LoadExportModelsAsync,
            Remember = memory =>
            {
                try { RememberExportWindow(memory); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                { ViewModel.AddProblem("Could not remember the export selection: " + Bounded(ex.Message)); }
            },
            ReadDithering = token => root is { } project && SourceProjectRoot == root ? ReadDitheringAsync(project, token) : Task.FromResult<zStudio.Core.Formats.TextureDithering?>(null),
            SetDithering = async (value, token) =>
            {
                string project = root ?? throw new StudioCommandException("no_project", "Open a source project first.");
                await SetSourceDitheringAsync(project, value, token);
            },
            DitheringRequests = () => sourceDitheringRequest,
            Blocker = () => SourceProjectRoot is { } project ? ExportBlocker(project) : null,
            CheckDestination = root == null ? null : (folder, selected, target, v1Folder, token) => SourceExportDestination.Check(root, folder, selected, token, target, v1Folder),
            DestinationV1 = ViewModel.Settings.ExportDestination,
            DestinationV2 = ViewModel.Settings.ExportDestinationV2,
            DestinationMw3 = ViewModel.Settings.ExportDestinationMw3,
            Target = CurrentExportTarget,
        });
    }
    /// <summary>
    /// Remembers what the window showed: its target, each target's choices (when a plan was read) and each target's
    /// destination, in one save; a failed save leaves the settings as they were.
    /// </summary>
    private void RememberExportWindow(SourceExportWindowMemory memory)
    {
        var settings = ViewModel.Settings;
        var before = SourceExportMemory.Of(settings);
        try
        {
            if (memory.Target != ExportTarget.Mw3) settings.ExportWindowTarget = memory.Target;
            memory.Models?.V1.Apply(settings);
            memory.Models?.V2.Apply(settings);
            memory.Models?.Mw3?.Apply(settings);
            settings.ExportDestination = memory.DestinationV1;
            settings.ExportDestinationV2 = memory.DestinationV2;
            settings.ExportDestinationMw3 = memory.DestinationMw3;
            settings.Save();
        }
        catch { before.Restore(settings); throw; }
    }
    private void SaveExportDestination(ExportTarget target, string? destination)
    {
        string? previous = ViewModel.Settings.ExportFolder(target);
        ViewModel.Settings.SetExportFolder(target, destination);
        try { ViewModel.Settings.Save(); }
        catch { ViewModel.Settings.SetExportFolder(target, previous); throw; }
    }

    private async void ExportSourceFilesClick(object sender, RoutedEventArgs e) => await RunUi(async () =>
    {
        var dialog = CreateExportSelectionDialog();
        if (dialog.ShowDialog() != true || dialog.Selection is not { } selection) return;
        if (!selection.IsCurrent()) throw new StudioCommandException("context_changed", "The project changed; choose the export again.");
        // Every file selected exports as Export all did: no outputs list, so the automatic packs are sized from the textures as built.
        await ExportSourceInteractiveAsync(selection.AllSelected ? null : selection.SelectedPaths, selection, dialog.Destination);
    });

    private void RegisterSourceExportSelectionCommands(StudioCommands registry)
    {
        RegisterJob(registry, "source_export_selection", "Inspect or remember the Export ZBD files window. Native MW3 projects expose only target mw3 (original MechWarrior 3 1.2), with separately remembered choices and destination; cross-game target requests are refused. For RECOIL projects choose target v1 (reRECOIL v1, world 15 and animation 28) or v2 (reRECOIL v2, world and animation 200). Each has two pack boxes: direct3d selects rtexture packs and image.zbd, 32-bit selects rtexture<N>.rgb.zbd and image.rgb.zbd for v1, or rgbatexture<N>.zbd and rgbaimage.zbd for v2. The high-quality sound bank is sounds.zbd for v1 and soundsh.zbd for v2. Each target remembers its own destination and choices. New files start selected, except 32-bit files start clear when their whole group was cleared. V1 offers 2, 4, 6 and 8 MiB 16-bit packs plus one numbered MAX pack when needed, and remembers numbered tiers. V2 remembers its full-size tier by role. target defaults to the current windowTarget; action target changes it without exporting. Grid rows describe group, kind (file, v2 automatic rtexture, a numbered v1 texture file or v2 full-size rgbatexture), section (shared, map, rtexture, rgbtexture or rgbatexture), pack, format, fullSize, budgetMegabytes and estimatedBytes. packs summarises the target's boxes with their files' estimatedBytes (null unless the box has files and every one has an estimate). select and clear take exact outputs, or groups, kinds, packs and sections (all given intersect; values of one selector unite); omitting them all applies to every output of the target; a value of the other target is invalid_argument naming the target that has it. When every output of the target is selected, the GUI exports for it with outputs omitted (every file; automatic packs sized from the textures as built); otherwise it passes the selected outputs. action destination sets or forgets the target's remembered folder after the window's checks. The destination fields are the target's: destinationShadowing lists larger packs left there that the game would load instead of the selected ones; destinationVersion200 (v1) the version-200 gamez.zbd or anim.zbd files left beside the other map file of their mission, which the selection writes, so Recoil cannot load those missions; destinationSharedWithV1 (v2) says the folder is v1's too while the selection writes worlds or animations. This command never exports files: use source_export, which always needs its own target and destination and never changes the remembered ones.",
            [P("action", "string", "Get choices, select files, clear files, set the destination, or set the window's target; default get.", false, "get", "select", "clear", "destination", "target"),
             P("target", "string", "The target whose choices and destination the call reads or changes (omitted: the window's); mw3 is the only native MW3 target. Required with action target.", false, "v1", "v2", "mw3"),
             new("outputs", "array", "Exact output paths of the target to select or clear.", Items: new("", "string", "Relative game file path."), MinItems: 1, MaxItems: 256),
             new("groups", "array", "Groups to select or clear (Shared files, or mission folders such as m4); with kinds, packs or sections, only their outputs of those.", Items: new("", "string", "Shared files or a mission folder."), MinItems: 1, MaxItems: 256),
             new("kinds", "array", "Grid columns of the target to select or clear in every mission that has them (gamez.zbd, rtexture6.zbd for v1, automatic rtexture and full-size rgbatexture for v2, rgbatexture64.zbd: a v2 32-bit tier's own column holds it only where it is not the mission's full-size tier); with groups, only in those groups.", Items: new("", "string", "A kind as get lists it."), MinItems: 1, MaxItems: 64),
             new("packs", "array", "Direct3D 16-bit (direct3d) or Direct3D 32-bit (32-bit). Intersects with the other selectors.", Items: new("", "string", "A pack box.", Choices: [SourceExportSelection.Direct3DPack, SourceExportSelection.ThirtyTwoBitPack]), MinItems: 1, MaxItems: 2),
             new("sections", "array", "Sections of the target to select or clear (the window's section boxes, and shared for the Shared files row); intersect with the other selectors.", Items: new("", "string", "A section.", Choices: [SourceExportSelection.SharedSection, SourceExportSelection.MapSection, SourceExportSelection.HardwareSection, SourceExportSelection.RgbSection, SourceExportSelection.RgbaSection]), MinItems: 1, MaxItems: 8),
             P("destination", "string", "With action destination: a full folder path outside the project; omit or null to forget the target's remembered folder."),
             .. PageParameters], true, async (args, token) =>
            {
                string action = Text(args, "action", "get");
                if (action is not ("get" or "select" or "clear" or "destination" or "target")) throw new StudioCommandException("invalid_argument", "Action is get, select, clear, destination or target.");
                if (action != "destination" && args.ContainsKey("destination")) throw new StudioCommandException("invalid_argument", "destination applies only to action destination.");
                if (action is "get" or "destination" or "target")
                    foreach (string key in new[] { "outputs", "groups", "kinds", "packs", "sections" })
                        if (args.ContainsKey(key)) throw new StudioCommandException("invalid_argument", $"{key} applies only to select or clear.");
                ExportTarget? given = args["target"] is null ? null
                    : ExportTargets.Parse(Text(args, "target")) ?? throw new StudioCommandException("invalid_argument", "target is v1 (reRECOIL v1) or v2 (reRECOIL v2).");
                if (action == "target" && given == null) throw new StudioCommandException("invalid_argument", "Action target needs target: v1 (reRECOIL v1) or v2 (reRECOIL v2).");
                var target = given ?? CurrentExportTarget;
                RequireProjectExportTarget(target);
                string root = SourceProjectRoot ?? throw new StudioCommandException("no_project", "Open a source project first.");
                if (action == "target")
                {
                    // A profile setting, as the window's switch is: no plan is read, so it works while the project's files cannot be listed.
                    RequireAutomationMutationAvailable();
                    if (target != ExportTarget.Mw3) SaveExportWindowTarget(target);
                    CommitRunningJob();
                    return Result(new { target = target.Name(), windowTarget = target.Name() });
                }
                var models = await LoadExportModelsAsync(token);
                var model = models.For(target);
                string? destination = ViewModel.Settings.ExportFolder(target);
                if (action is "select" or "clear")
                {
                    model.Set(SelectedOutputs(models, target, args), action == "select");
                    token.ThrowIfCancellationRequested();
                    if (!model.IsCurrent()) throw new StudioCommandException("context_changed", "The project changed.");
                }
                else if (action == "destination")
                {
                    destination = SourceExportDestination.Clean(args["destination"] is null ? null : Text(args, "destination"));
                }
                string? v1Folder = ViewModel.Settings.ExportDestination;
                var check = await Task.Run(() => SourceExportDestination.Check(root, destination, model.SelectedPaths, token, target, v1Folder), token);
                if (action == "destination" && check.Problem != null) throw new StudioCommandException("invalid_argument", check.Problem);
                const int GroupsShown = 256, KindsShown = 64, SectionsShown = 8;
                // The result is built (and its paging arguments checked) before anything is remembered.
                var result = Result(new
                {
                    target = target.Name(), windowTarget = CurrentExportTarget.Name(),
                    selectedCount = model.SelectedCount, total = model.Files.Count, allSelected = model.AllSelected,
                    groups = model.Groups.Take(GroupsShown).Select(g => new { group = Bounded(g.Name, 260), selected = g.Selected, total = g.Files.Count }).ToArray(),
                    groupCount = model.Groups.Count, groupsTruncated = model.Groups.Count > GroupsShown,
                    kinds = model.Kinds.Take(KindsShown).Select(k => new { kind = Bounded(k.Kind, 260), section = k.Section, label = Bounded(k.Label, 260), selected = k.Selected, total = k.Files.Count }).ToArray(),
                    kindCount = model.Kinds.Count, kindsTruncated = model.Kinds.Count > KindsShown,
                    packs = model.PackSets.Select(p => new { pack = p.Pack, selected = p.Set.Selected, total = p.Set.Files.Count, estimatedBytes = SourceExportSelection.EstimatedBytes(p.Set) }).ToArray(),
                    sections = SectionSets(model).Take(SectionsShown).Select(s => new { section = s.Id, selected = s.Set.Selected, total = s.Set.Files.Count }).ToArray(),
                    newThirtyTwoBit = target == ExportTarget.Mw3 ? null : (action is "select" or "clear" ? model.NewThirtyTwoBitClear : ViewModel.Settings.NewRgbaFilesCleared(target)) ? "clear" : "selected",
                    destination = check.Path, destinationExists = check.Exists, destinationExisting = check.Existing, destinationProblem = check.Problem,
                    destinationShadowing = check.Shadows.Select(s => new { path = Bounded(s.Path, 260), instead = Bounded(s.Instead, 260) }).ToArray(), destinationShadowingCount = check.ShadowCount,
                    destinationVersion200 = check.Version200.Select(p => new { path = Bounded(p, 260) }).ToArray(), destinationVersion200Count = check.Version200Count,
                    destinationSharedWithV1 = check.SharedWithV1,
                    outputs = Page(model.Files, args, f => f.Path, f => new { path = f.Path, group = f.Group, kind = f.Kind, section = f.Section, pack = f.Pack, format = f.Format, fullSize = f.FullSize,
                        budgetMegabytes = f.BudgetMegabytes, estimatedBytes = f.EstimatedBytes, selected = f.Selected },
                        maximumRowBytes: f => 480 + 12L * (f.Path.Length + f.Group.Length + (f.Kind?.Length ?? 0))).Data
                });
                if (action != "get")
                {
                    // A dialog may have opened while the plan was loading; its snapshot must remain authoritative.
                    RequireAutomationMutationAvailable();
                    if (action == "destination") SaveExportDestination(target, destination);
                    else model.Remember(ViewModel.Settings);
                    CommitRunningJob();
                }
                return result;
            });
    }
    /// <summary>Makes <paramref name="target"/> the target the export window opens on; a failed save leaves the settings as they were.</summary>
    private void SaveExportWindowTarget(ExportTarget target)
    {
        var previous = ViewModel.Settings.ExportWindowTarget;
        ViewModel.Settings.ExportWindowTarget = target;
        try { ViewModel.Settings.Save(); }
        catch { ViewModel.Settings.ExportWindowTarget = previous; throw; }
    }

    private ExportTarget CurrentExportTarget => ViewModel.SourceGame == zStudio.Core.GameVariant.MechWarrior3 ? ExportTarget.Mw3 : ViewModel.Settings.ExportWindowTarget;

    private void RequireProjectExportTarget(ExportTarget target)
    {
        if ((target == ExportTarget.Mw3) != (ViewModel.SourceGame == zStudio.Core.GameVariant.MechWarrior3))
            throw new StudioCommandException("invalid_argument", ViewModel.SourceGame == zStudio.Core.GameVariant.MechWarrior3 ? "MW3 source projects require target mw3." : "RECOIL source projects require target v1 or v2.");
    }

    /// <summary>The section boxes as MCP lists them: shared (the Shared files row) when the plan has shared files, then the grid's sections.</summary>
    private static IEnumerable<(string Id, SourceExportSet Set)> SectionSets(SourceExportSelection model) =>
        [.. model.Shared is { } shared ? [(SourceExportSelection.SharedSection, shared)] : Array.Empty<(string, SourceExportSet)>(), .. model.Sections.Select(s => (s.Id, (SourceExportSet)s))];

    /// <summary>
    /// The outputs of <paramref name="target"/> that select or clear names: exact paths, or groups, kinds, packs and sections
    /// (intersecting), or every output. A value only the other target has is refused, naming that target.
    /// </summary>
    private static IReadOnlyList<SourceExportFile> SelectedOutputs(SourceExportModels models, ExportTarget target, JsonObject args)
    {
        var model = models.For(target);
        var other = models.For(target == ExportTarget.V2 ? ExportTarget.V1 : ExportTarget.V2);
        string here = target.Name(), there = other.Target.Name();
        var paths = OutputArguments(args);
        var groups = Names(args, "groups", 256);
        var kinds = Names(args, "kinds", 64);
        var packs = Names(args, "packs", 2);
        var sections = Names(args, "sections", 8);
        if (paths != null && (groups != null || kinds != null || packs != null || sections != null)) throw new StudioCommandException("invalid_argument", "Give outputs, or groups, kinds, packs and sections, not both.");
        if (paths != null)
        {
            var byPath = model.Files.ToDictionary(f => SourceExportSelection.Normalize(f.Path), StringComparer.OrdinalIgnoreCase);
            var otherPaths = other.Files.Select(f => SourceExportSelection.Normalize(f.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return paths.Select(path => byPath.GetValueOrDefault(SourceExportSelection.Normalize(path)) ?? throw new StudioCommandException("invalid_argument",
                otherPaths.Contains(SourceExportSelection.Normalize(path)) ? $"Target {here} does not build {Bounded(path, 260)}; target {there} builds it." : $"This source project cannot build {Bounded(path, 260)}.")).ToArray();
        }
        foreach (string pack in packs ?? [])
            if (!model.PackSets.Any(p => p.Pack == pack))
                throw new StudioCommandException("invalid_argument", $"Target {here} has no {Bounded(pack, 64)} packs.");
        foreach (string section in sections ?? [])
            if (!SectionSets(model).Any(s => s.Id == section) && SectionSets(other).Any(s => s.Id == section))
                throw new StudioCommandException("invalid_argument", $"Target {here} has no {Bounded(section, 64)} section; target {there} has it.");
        if (groups == null && kinds == null && packs == null && sections == null) return model.Files;
        HashSet<SourceExportFile>? inGroups = null, ofKinds = null;
        if (groups != null)
            inGroups = groups.SelectMany(name => (model.Groups.FirstOrDefault(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new StudioCommandException("invalid_argument", other.Groups.Any(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ? $"Target {here} has no file in {Bounded(name, 260)}; target {there} has files there."
                    : $"The plan has no group {Bounded(name, 260)}; groups are Shared files and the mission folders get lists.")).Files).ToHashSet();
        if (kinds != null)
            ofKinds = kinds.SelectMany(name => (model.Kinds.FirstOrDefault(k => k.Kind.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new StudioCommandException("invalid_argument", other.Kinds.Any(k => k.Kind.Equals(name, StringComparison.OrdinalIgnoreCase))
                    ? $"Target {here} has no kind {Bounded(name, 260)}; target {there} has it."
                    : $"The plan has no kind {Bounded(name, 260)}; kinds are the grid's columns that get lists, such as gamez.zbd.")).Files).ToHashSet();
        var files = model.Files.Where(f => (inGroups == null || inGroups.Contains(f)) && (ofKinds == null || ofKinds.Contains(f))
            && (packs == null || packs.Contains(f.Pack)) && (sections == null || sections.Contains(f.Section))).ToArray();
        if (files.Length == 0) throw new StudioCommandException("invalid_argument", "No output is in these groups, kinds, packs and sections (shared files have no kind; files that are not packs are in no pack box).");
        return files;
    }
    private static string[]? Names(JsonObject args, string key, int maximum) => args[key] switch
    {
        null => null,
        JsonArray list when list.Count >= 1 && list.Count <= maximum => list.Select(item => item is JsonValue value && value.TryGetValue<string>(out var name) && name.Length is > 0 and <= 260 ? name
            : throw new StudioCommandException("invalid_argument", $"{key} are names of 1–260 characters.")).ToArray(),
        _ => throw new StudioCommandException("invalid_argument", $"{key} must list 1–{maximum} names."),
    };
}
