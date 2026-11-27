using System.Text;
using zStudio.Core.Formats;

namespace zStudio.Core.Sources;

/// <summary>What a reconstruction wrote. Game files whose family is not reconstructed yet are listed, not copied.</summary>
public sealed record SourceReconstructionReport(string Project, int SourceFiles, IReadOnlyDictionary<string, int> Families, IReadOnlyList<string> NotReconstructed, IReadOnlyList<string> Notes)
{
    public GameVariant Game { get; init; } = GameVariant.Recoil;
}

/// <summary>Reconstruct the original source tree (data/, gamegen/) from the original shipped RECOIL data files.</summary>
public static partial class SourceExtractor
{
    private static readonly string[] RetailSoundBanks = ["soundsh.zbd", "soundsm.zbd", "soundsl.zbd"];

    public const int MaximumFiles = 10_000;
    /// <summary>Total input bytes hashed by the initial consistency check, bounded before any file is read.</summary>
    public const long MaximumCheckedBytes = 4L * 1024 * 1024 * 1024;
    /// <summary>
    /// What a reconstruction may hold in memory at once from the files it has read: sound banks, texture packs, worlds,
    /// animations, decoded resources and scripts stay until every file is read, because placing one family's sources needs
    /// the others' evidence. Each is counted as its bytes and an estimate of what decoding it keeps (see
    /// <see cref="ExtractFilesAsync"/>); the RECOIL releases need about 500 MiB (1999) and 360 MiB (1998). A folder that needs
    /// more is refused once the file that exceeds it has been read, and what was written is removed.
    /// </summary>
    public const long MaximumRetainedBytes = 1536L * 1024 * 1024;

    public static Task<SourceReconstructionReport> ExtractAsync(string corpusRoot, string projectRoot, IProgress<SourceProgress>? progress = null, CancellationToken token = default)
        => ExtractAsync(corpusRoot, projectRoot, MaximumRetainedBytes, progress, token);

    /// <param name="retainedBudget">The memory the reconstruction may hold at once (<see cref="MaximumRetainedBytes"/>; smaller in tests).</param>
    internal static async Task<SourceReconstructionReport> ExtractAsync(string corpusRoot, string projectRoot, long retainedBudget, IProgress<SourceProgress>? progress = null, CancellationToken token = default)
    {
        corpusRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(corpusRoot)); projectRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        if (!Directory.Exists(corpusRoot)) throw new DirectoryNotFoundException("The game data folder does not exist.");
        SourceProject.ValidateSeparate(projectRoot, corpusRoot, "project folder");
        SourceProject.RejectLinks(projectRoot);
        using Writes writes = new(projectRoot, corpusRoot);
        writes.CheckEmptyRoot();
        var all = Corpus(corpusRoot, token);
        // The game reads its data from the folder itself and its mission folders (mN): only those files are reconstructed
        // and decide whether the folder can be. Files anywhere else, such as a demo copied into a subfolder, are not read.
        var files = all.Where(f => GameFile(f.Relative)).ToList();
        RequireCheckedInputCapacity(files, token);
        Dictionary<string, string> checkedContent = new(StringComparer.Ordinal);
        List<(string Relative, FormatProbe Probe)> probes = [];
        foreach (var file in files)
        {
            var checkedFile = await ProbeInputAsync(file, token);
            checkedContent.Add(file.Path, checkedFile.Digest);
            probes.Add((file.Relative, checkedFile.Probe));
        }
        // The recovered build layout is RECOIL's; MechWarrior 3 data uses other formats and folders (c1, t1), so a folder
        // without RECOIL mission folders is MechWarrior 3's when any of its files is.
        static bool Mw3(FormatProbe probe) => probe is { Family: FormatFamily.GameZ, Version: 27 } or { Family: FormatFamily.Animation, Version: 39 };
        string? mw3 = probes.FirstOrDefault(f => Mw3(f.Probe)).Relative ?? (files.Any(f => TextureSources.MissionNumber(f.Relative) > 0) ? null
            : all.Where(f => !GameFile(f.Relative)).Select(f => (f.Relative, Probe: FormatRegistry.Probe(f.Path))).FirstOrDefault(f => Mw3(f.Probe)).Relative);
        if (mw3 != null) return await ExtractMw3Async(projectRoot, all, writes, retainedBudget, progress, token);
        // The 1998 demos' worlds (version 13) open read-only; projects are reconstructed from the releases.
        if (probes.FirstOrDefault(f => f.Probe is { Family: FormatFamily.GameZ, Version: 13 } && MissionWorld(f.Relative)) is { Relative: not null } demo)
            throw new InvalidDataException($"{demo.Relative} is a 1998 demo world (GameZ version 13), which zStudio opens read-only; source projects are reconstructed from the RECOIL releases.");
        // Require positive RECOIL evidence: prepared scripts, a version-15 world or a version-28 animation program.
        if (!probes.Any(f => f.Probe is { Family: FormatFamily.Scripts, Version: 7 } or { Family: FormatFamily.GameZ, Version: 15 } or { Family: FormatFamily.Animation, Version: 28 }))
            throw new InvalidDataException("No RECOIL game data was found. Choose the folder that contains interp.zbd, zrdr.zbd and the mission folders.");
        // Every probe hashed the same held file it inspected. All later reads, including the original-data check,
        // must match that content, even when another program preserves the file's size and modification time.
        if (!await CarriesDefinitionsAsync(files, checkedContent, retainedBudget, token)) throw new InvalidDataException(NotOriginal);
        try
        {
            writes.CreateDirectory(projectRoot);
            writes.CheckEmptyRoot();
            return await ExtractFilesAsync(projectRoot, files, checkedContent, [.. all.Where(f => !GameFile(f.Relative)).Select(f => f.Relative)], writes, retainedBudget, progress, token);
        }
        catch (Exception stopped)
        {
            // The folder was new or empty: remove everything this reconstruction wrote so it can be retried. Only that: a file
            // another program put there or changed during the run stays, with the folders holding it.
            var (changed, failed) = writes.Remove();
            if (changed.Count > 0 || failed.Count > 0)
            {
                // Say so, rather than leaving a folder later refused as not empty.
                string reason = (changed.Count > 0 ? $" Files another program changed during the reconstruction were left as they are: {string.Join(", ", changed.Take(8))}." : "")
                    + (failed.Count > 0 ? $" Files that could not be removed: {string.Join(", ", failed.Take(8))}." : "");
                throw new IOException($"{(stopped is OperationCanceledException ? "Canceled" : $"Stopped: {stopped.Message}")}. {projectRoot} could not be removed completely.{reason} Move them away before choosing the folder again.", stopped);
            }
            throw;
        }
    }

    /// <summary>Why a folder of game files that are not the original ones is refused.</summary>
    public const string NotOriginal = "zStudio can unpack only the original ZBD files.";

    /// <summary>
    /// Whether the files are the original ones, which a source tree is reconstructed from once: their resource archives
    /// carry the animation definitions (<c>anim.zrd</c>) every <c>anim.zbd</c> was compiled from. zStudio's exports leave
    /// the definitions in the project (<c>.zad</c>), so the tree only ever goes on to be exported, not unpacked again.
    /// </summary>
    /// <param name="read">The checked digest of every input; the original-data check cannot replace that evidence.</param>
    private static async Task<bool> CarriesDefinitionsAsync(List<Input> files, IReadOnlyDictionary<string, string> read, long budget, CancellationToken token)
    {
        HashSet<string> carrying = new(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(f => Path.GetFileName(f.Relative).Equals("zrdr.zbd", StringComparison.OrdinalIgnoreCase)))
        {
            token.ThrowIfCancellationRequested();
            RequireReconstructionCapacity(file.Relative, 0, file.Length, budget);
            byte[] bytes = await ReadInputAsync(file, read[file.Path], token);
            ReserveArchive(file.Relative, bytes, 0, budget);
            try
            {
                var members = ArchiveSources.Read(bytes);
                var candidates = members.Where(m => m.Name.Equals("anim.zrd", StringComparison.OrdinalIgnoreCase)).ToArray();
                // A name alone is not evidence of original data; duplicate members are ambiguous too.
                if (candidates.Length == 1)
                {
                    // This preliminary decode needs the same reservation as resource reconstruction, before allocating a tree.
                    RequireReconstructionCapacity(file.Relative, 0, bytes.LongLength + MemberCost * members.Count + 16L * candidates[0].Payload.Length, budget);
                    if (ZrdDecoder.TryRead(candidates[0].Payload, token) is { Kind: ZrdKind.Array } tree
                        && Animation.AnimationDefinitionSet.HoldsDefinitions(tree))
                        carrying.Add(Path.GetDirectoryName(file.Relative) ?? "");
                }
            }
            catch (InvalidDataException) { }
        }
        // Every mission's animations need the definitions beside them.
        return carrying.Count > 0 && files.Where(f => Path.GetFileName(f.Relative).Equals("anim.zbd", StringComparison.OrdinalIgnoreCase))
            .All(f => carrying.Contains(Path.GetDirectoryName(f.Relative) ?? ""));
    }

    internal static void RequireCheckedInputCapacity(IReadOnlyList<Input> files, CancellationToken token, long maximumBytes = MaximumCheckedBytes)
    {
        long total = 0;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file.Length < 0 || file.Length > maximumBytes - total)
                throw new IOException($"The reconstruction inputs exceed the {maximumBytes:N0}-byte consistency-check limit; choose the original game data folder without unrelated files.");
            total += file.Length;
        }
    }

    /// <summary>Probe and hash the same held file without retaining its content; later phases must read these exact bytes.</summary>
    private static async Task<(FormatProbe Probe, string Digest)> ProbeInputAsync(Input file, CancellationToken token)
    {
        await using FileStream stream = new(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length != file.Length || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != file.Modified)
            throw new IOException($"{file.Relative} changed while the game data folder was checked; try again.");
        byte[] prefix = new byte[(int)Math.Min(36, stream.Length)], trailer = new byte[(int)Math.Min(8, stream.Length)];
        await stream.ReadExactlyAsync(prefix, token);
        stream.Seek(-trailer.Length, SeekOrigin.End); await stream.ReadExactlyAsync(trailer, token);
        stream.Position = 0;
        string digest = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, token));
        if (stream.Length != file.Length || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != file.Modified)
            throw new IOException($"{file.Relative} changed while the game data folder was checked; try again.");
        return (FormatRegistry.Probe(prefix, trailer, file.Length, Path.GetExtension(file.Path)), digest);
    }

    /// <summary>
    /// The copy of a texture that becomes its source: the shape (width × height) kept by the pack with the most room (see
    /// <c>PackRoom</c>); between shapes whose best packs have equal room, the larger; then direct colour over a palette. A pack short of
    /// room stores a texture resampled to another shape: of the same area (m5 swall3: 128 × 128 in rtexture2 and
    /// texture2, 256 × 64 in rtexture4, texture4 and texture6) or, for the 1999 strips (8:1, heldoor6 16:1), a square
    /// whose side is half the strip's long side and so has twice its texels (sonic06: 128 × 16 in texture4, texture6 and
    /// texture8, 64 × 64 in rtexture2 and texture2), the strip only stretched. So the shape comes before the size.
    /// </summary>
    internal static int BestTextureVariant(IReadOnlyList<(int Width, int Height, (long Budget, int Software) Room, bool Paletted)> copies)
    {
        var shapeRoom = copies.GroupBy(c => (c.Width, c.Height)).ToDictionary(g => g.Key, g => g.Max(c => c.Room));
        return Enumerable.Range(0, copies.Count).OrderByDescending(i => shapeRoom[(copies[i].Width, copies[i].Height)])
            .ThenByDescending(i => (long)copies[i].Width * copies[i].Height).ThenBy(i => copies[i].Paletted ? 1 : 0).First();
    }
    /// <summary>A game file as the folder was listed: its size and modification time, which it must still have when it is read.</summary>
    internal sealed record Input(string Path, string Relative, long Length, DateTime Modified);

    /// <summary>
    /// A game file's bytes, read while no other program can write it. The checks before reconstruction decided on the files
    /// as the folder was listed, so a file that is no longer that file (gone, or another size or modification time), or no
    /// longer holds the content the initial probe hashed (<paramref name="checkedDigest"/>), is refused rather than reconstructed from
    /// data nothing checked: an original archive replaced by an exported one would otherwise give an incomplete project.
    /// </summary>
    private static async Task<byte[]> ReadInputAsync(Input file, string checkedDigest, CancellationToken token)
    {
        FileStream stream;
        try { stream = new(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { throw Changed(ex); }
        await using (stream)
        {
            if (stream.Length != file.Length || File.GetLastWriteTimeUtc(stream.SafeFileHandle) != file.Modified) throw Changed();
            byte[] bytes = new byte[file.Length];
            await stream.ReadExactlyAsync(bytes, token);
            if (SourceProject.Sha256(bytes) != checkedDigest) throw Changed();
            return bytes;
        }
        IOException Changed(Exception? inner = null) =>
            new($"{file.Relative} changed after the game data folder was checked, so it is not the file that was checked. Reconstruct again once no other program is changing the folder.", inner);
    }

    /// <summary>
    /// The files and folders a reconstruction created, in order, and the content it left in each file, so that stopping
    /// removes exactly those. Files are created as new files: a name another program took during the run is never replaced.
    /// </summary>
    private sealed class Writes(string root, string inputRoot) : IDisposable
    {
        /// <summary>The content each created file has (null: unknown, after a write that failed and could not be undone).</summary>
        private readonly Dictionary<string, JournalDigest?> files = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> folders = [];
        private readonly HashSet<string> knownFolders = new(StringComparer.OrdinalIgnoreCase);
        private readonly DirectoryLease directories = new();
        public void Dispose() => directories.Dispose();
        private static readonly JournalDigest Empty = JournalDigest.Of(Array.Empty<byte>())!;
        /// <summary>Creates <paramref name="folder"/> with the parents it lacks, recording each one created.</summary>
        internal void CreateDirectory(string folder)
        {
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            SourceProject.ValidateSeparate(directories.CapturedPath(root), inputRoot, "project folder");
            if (knownFolders.Contains(folder)) return;
            try { directories.Hold(folder); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (Path.GetDirectoryName(folder) is not { } parent) throw;
                CreateDirectory(parent);
                if (folder.Equals(root, StringComparison.OrdinalIgnoreCase))
                    SourceProject.ValidateSeparate(directories.CapturedPath(folder), inputRoot, "project folder");
                // A name somebody else takes after the failed open is not ours to write or remove.
                directories.CreateDirectory(folder);
                folders.Add(folder);
            }
            knownFolders.Add(folder);
        }
        internal void CheckEmptyRoot()
        {
            SourceProject.ValidateSeparate(directories.CapturedPath(root), inputRoot, "project folder");
            try { directories.Hold(root); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
            SourceProject.ValidateSeparate(directories.CapturedPath(root), inputRoot, "project folder");
            if (directories.Entries(root).Any()) throw new IOException("Choose a new or empty folder for the source project.");
        }
        /// <summary>
        /// Creates <paramref name="path"/> with <paramref name="bytes"/> (and its modification time). No other program can
        /// write, rename or delete it while it is written; a write that fails part-way leaves it empty, so stopping
        /// recognises and removes it.
        /// </summary>
        internal async Task CreateAsync(string path, byte[] bytes, DateTime? modified, CancellationToken token)
        {
            directories.Parent(path);
            CheckPath(path);
            FileStream stream;
            // Unbuffered, so nothing reaches the file after a failed write is undone.
            try { stream = directories.OpenFile(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.Asynchronous); }
            catch (IOException ex) when (Exists(path))
            { throw new IOException($"{Display(path)} was created by another program during the reconstruction; it was not replaced, and the reconstruction stopped.", ex); }
            await using (stream)
            {
                files[path] = Empty;
                await WriteAsync(stream, path, bytes, modified, token);
            }
        }
        /// <summary>
        /// Rewrites a file this reconstruction created, keeping its modification time, only while it still has the content
        /// the reconstruction left in it (other programs cannot write it between the comparison and the write); another
        /// program's change is never overwritten.
        /// </summary>
        internal async Task ReplaceAsync(string path, byte[] bytes, CancellationToken token)
        {
            directories.Parent(path);
            CheckPath(path);
            if (!files.TryGetValue(path, out var written) || written == null) throw new InvalidOperationException($"{Display(path)} was not written by this reconstruction.");
            FileStream stream;
            try { stream = directories.OpenFile(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.Asynchronous); }
            catch (FileNotFoundException ex) { throw ChangedDuringRun(path, ex); }
            catch (DirectoryNotFoundException ex) { throw ChangedDuringRun(path, ex); }
            await using (stream)
            {
                // Another length differs without being read.
                if (!written.Matches(stream, token)) throw ChangedDuringRun(path);
                DateTime time = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
                stream.Position = 0;
                await WriteAsync(stream, path, bytes, time, token);
            }
        }
        private async Task WriteAsync(FileStream stream, string path, byte[] bytes, DateTime? modified, CancellationToken token)
        {
            try
            {
                stream.SetLength(0);
                files[path] = Empty;
                await stream.WriteAsync(bytes, token); await stream.FlushAsync(token);
                if (modified is { } time) File.SetLastWriteTimeUtc(stream.SafeFileHandle, time);
                files[path] = JournalDigest.Of(bytes);
            }
            catch
            {
                // Still held: emptied, it is recognisably this run's file.
                try { stream.SetLength(0); files[path] = Empty; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { files[path] = null; }
                throw;
            }
        }
        private IOException ChangedDuringRun(string path, Exception? inner = null) =>
            new($"{Display(path)} was changed by another program during the reconstruction; it was not replaced, and the reconstruction stopped.", inner);
        private string Display(string path) => SourceProject.Relative(root, path);
        private void CheckPath(string path)
        {
            SourceProject.RejectLinks(root);
            SourceProject.RejectNestedLinks(root, SourceProject.Relative(root, path));
        }

        private bool Exists(string path) => directories.Exists(path);

        internal bool Contains(string path) => files.ContainsKey(path);
        internal byte[] Read(string path, CancellationToken token)
            => Read(path, token, Worlds.ProjectReadLimits.Document);

        internal byte[] Read(string path, CancellationToken token, Worlds.ProjectReadLimits limits)
        {
            if (!files.TryGetValue(path, out var expected) || expected == null) throw ChangedDuringRun(path);
            using var input = directories.OpenFile(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != expected.Length) throw ChangedDuringRun(path);
            byte[] bytes = SourceRead.All(input, limits, path, token);
            if (JournalDigest.OfContent(bytes) != expected) throw ChangedDuringRun(path);
            return bytes;
        }

        /// <summary>
        /// Deletes the recorded files that still have the content this reconstruction left in them, then the recorded
        /// folders left empty, deepest first. Returns the files left because another program changed them, and those that
        /// could not be removed.
        /// </summary>
        internal (List<string> Changed, List<string> Failed) Remove()
        {
            List<string> changed = [], failed = [];
            foreach (var (path, content) in files)
            {
                // Moved to a new name beside it and deleted there, only while it is this run's file.
                string holding = Path.Combine(Path.GetDirectoryName(path)!, $".zstudio-removing-{Guid.NewGuid():N}");
                try
                {
                    if (content == null) { if (Exists(path)) failed.Add(Display(path)); continue; }
                    switch (SourcePublisher.MoveIfContent(path, holding, content, directories, removeMoved: true))
                    {
                        case SourcePublisher.Moved.Done: break;
                        case SourcePublisher.Moved.Stranded: failed.Add(Display(holding)); break;
                        default: if (Exists(path)) changed.Add(Display(path)); break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    try { failed.Add(Display(Exists(holding) ? holding : path)); }
                    catch (Exception inspect) when (inspect is IOException or UnauthorizedAccessException) { failed.Add(Display(path)); }
                }
            }
            // A folder that is not empty holds files reported above or another program's, and stays.
            for (int i = folders.Count - 1; i >= 0; i--)
                try { if (!directories.Entries(folders[i]).Any()) directories.DeleteDirectory(folders[i]); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed.Add(folders[i]); }
            return (changed, failed);
        }
    }

    /// <summary>A file of the game's data: in the folder itself or in a mission folder (<c>mN</c>), where the game reads it.</summary>
    private static bool GameFile(string relative) => !relative.Contains('/') || relative.Count(c => c == '/') == 1 && TextureSources.MissionNumber(relative) > 0;
    /// <summary>A mission's world (<c>mN/gamez.zbd</c>), the worlds reconstruction reads.</summary>
    private static bool MissionWorld(string relative) => TextureSources.MissionNumber(relative) > 0 && Path.GetFileName(relative).Equals("gamez.zbd", StringComparison.OrdinalIgnoreCase);

    /// <param name="checkedContent">The digest of every reconstruction input at the initial probe, which each subsequent read must still have.</param>
    /// <param name="elsewhere">Files outside the game's folders, listed as not reconstructed.</param>
    /// <param name="budget">
    /// The most the files read may keep in memory together (<see cref="MaximumRetainedBytes"/>). Each file is counted with
    /// what it keeps until the end: a sound bank its bytes, a texture pack its bytes and its decoded records, a world what its
    /// decoded nodes and geometry hold (its document is not kept), an animation file its bytes and the package decoded from
    /// them later, and resources and scripts what their decoded trees and tokens take (resources counted before they are
    /// decoded, since several members may share one payload). Each archive member also counts what is kept of it whatever it
    /// holds (the source written, or a note), so an archive of many empty members is counted too.
    /// </param>
    private static async Task<SourceReconstructionReport> ExtractFilesAsync(string projectRoot, List<Input> files, IReadOnlyDictionary<string, string> checkedContent, List<string> elsewhere, Writes writes, long budget, IProgress<SourceProgress>? progress, CancellationToken token)
    {
        Context context = new(projectRoot, writes, token);
        writes.CreateDirectory(Path.Combine(projectRoot, SourceProject.DataFolder)); writes.CreateDirectory(Path.Combine(projectRoot, SourceProject.GameGenFolder));
        Dictionary<string, int> families = []; List<string> skipped = [];
        List<(string Relative, IReadOnlyList<ArchiveSources.Member> Members)> soundBanks = [];
        List<(string Relative, AssetDocument Document)> texturePacks = [];
        // A world is kept as the model its sources are reconstructed from (or why it cannot be one), not as its document,
        // which holds many times more.
        List<(string Relative, Worlds.GameZWorld? World, string? Failure)> worlds = [];
        List<(string Relative, byte[] Bytes)> animations = [];
        long retained = 0;
        for (int i = 0; i < files.Count; i++)
        {
            token.ThrowIfCancellationRequested(); var file = files[i]; string path = file.Path, relative = file.Relative; progress?.Report(new(i, files.Count, relative));
            RequireReconstructionCapacity(relative, retained, file.Length, budget);
            byte[] bytes = await ReadInputAsync(file, checkedContent[path], token);
            var probe = FormatRegistry.Probe(bytes.AsSpan(0, Math.Min(36, bytes.Length)), bytes.AsSpan(Math.Max(0, bytes.Length - 8)), bytes.Length, Path.GetExtension(path));
            string? family = null;
            try
            {
                if (probe is { Recognition: Recognition.Supported, Family: FormatFamily.Archive })
                {
                    ReserveArchive(relative, bytes, retained, budget);
                    var members = ArchiveSources.Read(bytes);
                    bool waves = members.Count > 0 && members.All(m => IsWave(m.Payload.Span));
                    if (waves && RetailSoundBanks.Contains(relative, StringComparer.OrdinalIgnoreCase)) { Retain(relative, bytes.LongLength + MemberCost * members.Count); soundBanks.Add((relative, members)); family = "sounds"; }
                    else if (waves) context.Notes.Add($"{relative}: an archive of sounds that is not one of the soundsh/m/l banks; it was not reconstructed.");
                    else
                    {
                        // A decoded tree takes about ten times its compiled bytes, and each member is decoded on its own.
                        Retain(relative, Math.Max(bytes.LongLength, 16 * members.Sum(m => (long)m.Payload.Length)) + MemberCost * members.Count);
                        await context.ExtractResourcesAsync(relative, members); family = "resources";
                    }
                }
                // Tiny/empty stored tokens become string references, instruction objects,
                // reconstruction copies and text. Eight times the file size did not even
                // cover the two decoded reference arrays for one-byte empty tokens.
                else if (probe is { Recognition: Recognition.Supported, Family: FormatFamily.Scripts, Version: 7 }) { Retain(relative, ScriptDecodeReservation(bytes.LongLength)); await context.ExtractScriptsAsync(relative, bytes); family = "scripts"; }
                else if (probe is { Recognition: Recognition.Supported, Family: FormatFamily.GameZ, Version: 15 } && MissionWorld(relative))
                {
                    RequireReconstructionCapacity(relative, retained, WorldDecodeReservation(bytes.LongLength), budget);
                    var doc = FormatRegistry.Default.OpenBytes(relative, bytes, token: token);
                    if (doc.Diagnostics.FirstOrDefault(d => d.Severity == "Error") is { } error) throw new InvalidDataException(error.Message);
                    // A world whose nodes the builder cannot hold (a cycle, an unsupported class) is reported when the worlds are reconstructed.
                    Worlds.GameZWorld? world = null; string? failure = null;
                    try { world = Worlds.GameZWorldReader.FromDocument(doc, token); } catch (InvalidDataException ex) { failure = ex.Message; }
                    if (world != null) Retain(relative, Footprint(world));
                    worlds.Add((relative, world, failure)); family = "worlds";
                }
                else if (probe is { Recognition: Recognition.Supported, Family: FormatFamily.Animation, Version: 28 } && TextureSources.MissionNumber(relative) > 0 && Path.GetFileName(relative).Equals("anim.zbd", StringComparison.OrdinalIgnoreCase))
                {
                    RequireReconstructionCapacity(relative, retained, 4L * bytes.LongLength, budget);
                    _ = Animation.AnimationPackage.Read(bytes, token);
                    // The packages are decoded again together when the keyframe scripts are reconstructed (about three times the bytes).
                    Retain(relative, 4L * bytes.LongLength);
                    animations.Add((relative, bytes)); family = "animations";
                }
                else if (probe is { Recognition: Recognition.Supported, Family: FormatFamily.TexturePack } && IsTexturePack(relative))
                {
                    long textureReservation = bytes.LongLength + 2048L * System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12));
                    RequireReconstructionCapacity(relative, retained, textureReservation, budget);
                    var doc = FormatRegistry.Default.OpenBytes(relative, bytes, token: token);
                    if (doc.Diagnostics.FirstOrDefault(d => d.Severity == "Error") is { } error) throw new InvalidDataException(error.Message);
                    Retain(relative, bytes.LongLength + 2048L * doc.Assets.Count);
                    texturePacks.Add((relative, doc)); family = TextureSources.MissionNumber(relative) > 0 ? "textures" : "images";
                }
            }
            catch (InvalidDataException ex) { context.Notes.Add($"{relative}: not reconstructed because {ex.Message}"); family = null; }
            if (family != null) families[family] = families.GetValueOrDefault(family) + 1; else skipped.Add(relative);
        }
        // The work after reading the files reports what it is doing rather than leaving the last file's name shown.
        void Phase(SourceStage stage, string item) => progress?.Report(new(files.Count, files.Count, item, stage));
        if (soundBanks.Count > 0) { Phase(SourceStage.Reconstructing, "sound banks"); await context.ExtractSoundsAsync(soundBanks); }
        if (texturePacks.Count > 0) { Phase(SourceStage.Reconstructing, "textures"); await context.ExtractTexturesAsync(texturePacks); }
        if (worlds.Count > 0) { Phase(SourceStage.Reconstructing, "worlds"); await context.ExtractWorldsAsync(worlds); }
        if (animations.Count > 0) { Phase(SourceStage.Reconstructing, "animations"); await context.ExtractAnimationsAsync(animations, Phase); }
        progress?.Report(new(files.Count, files.Count, "Done"));
        return new(projectRoot, context.Written, families, [.. skipped, .. elsewhere], context.Notes);

        // Counted as each file is kept, so nothing more is read once the budget is exceeded; a refusal, not a file left out.
        void Retain(string relative, long bytes)
        {
            RequireReconstructionCapacity(relative, retained, bytes, budget);
            retained += bytes;
        }
    }
    private static void ReserveArchive(string relative, byte[] bytes, long retained, long budget)
    {
        long members = bytes.Length < 8 ? 0 : System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4));
        RequireReconstructionCapacity(relative, retained, bytes.LongLength + MemberCost * members, budget);
    }
    // Includes source bytes, decoded document metadata/geometry and the simultaneously created world.
    // Only Footprint(world) is retained after decoding; temporary decoder allocations are no longer rooted.
    internal static long WorldDecodeReservation(long inputBytes) => checked(64L * inputBytes + 64 * 1024);
    internal static long ScriptDecodeReservation(long inputBytes) => checked(96L * inputBytes + 64 * 1024);
    internal static void RequireReconstructionCapacity(string relative, long retained, long additional, long budget)
    {
        if (additional < 0 || retained > budget || additional > budget - retained)
            throw new IOException($"The game data folder needs more memory than reconstruction holds at once ({budget / (1024 * 1024):N0} MiB): decoding or retaining {JsonData.ShownText(relative)} would exceed the remaining budget. Reconstruct from the original game files.");
    }

    /// <summary>Duplicate identities within one bank must hold identical payloads; bound overlapping-payload comparisons.</summary>
    internal static void ValidateSoundNames(string relative, IReadOnlyList<ArchiveSources.Member> members, CancellationToken token, long maximumComparedBytes = 512L * 1024 * 1024)
    {
        Dictionary<string, ReadOnlyMemory<byte>> names = new(StringComparer.OrdinalIgnoreCase);
        long compared = 0;
        foreach (var member in members)
        {
            token.ThrowIfCancellationRequested();
            if (!names.TryGetValue(member.Name, out var first)) { names.Add(member.Name, member.Payload); continue; }
            // Exact aliases need no scan. Different overlapping slices can otherwise require bytes × members work.
            if (first.Equals(member.Payload)) continue;
            if (first.Length != member.Payload.Length) throw Ambiguous(member.Name);
            if (first.Length > maximumComparedBytes - compared)
                throw new InvalidDataException($"{relative}: duplicate sound payload comparisons exceed 512 MiB; simplify the repeated members.");
            compared += first.Length;
            if (!first.Span.SequenceEqual(member.Payload.Span)) throw Ambiguous(member.Name);
        }
        InvalidDataException Ambiguous(string name) => new($"{relative}: duplicate sound member {JsonData.ShownText(name)} has different payloads; reconstruct from a bank with unambiguous member names.");
    }

    /// <summary>Rank variants across packs only after identities inside each pack are unambiguous.</summary>
    internal static void ValidateTextureNames(string relative, AssetDocument doc, CancellationToken token, long maximumComparedBytes = 512L * 1024 * 1024,
        Func<AssetRecord, string>? identity = null)
    {
        Dictionary<string, AssetRecord> names = new(StringComparer.OrdinalIgnoreCase);
        long compared = 0;
        foreach (var asset in doc.Assets.Where(a => a.Kind == AssetKind.Texture))
        {
            token.ThrowIfCancellationRequested();
            string key = identity?.Invoke(asset) ?? asset.Name;
            if (!names.TryGetValue(key, out var first)) { names.Add(key, asset); continue; }
            // The image record includes size, format, addressing, texels, alpha and inline palette. External palette
            // pages live outside it and must also match. Comparing slices avoids decoding/cloning either image.
            if (first.Content is not TextureInfo a || asset.Content is not TextureInfo b ||
                !Equal(doc.Slice(first.Offset, first.Length), doc.Slice(asset.Offset, asset.Length)) ||
                !Equal(a.PaletteOffset < 0 ? ReadOnlyMemory<byte>.Empty : doc.Bytes.Slice(a.PaletteOffset, a.PaletteLength),
                    b.PaletteOffset < 0 ? ReadOnlyMemory<byte>.Empty : doc.Bytes.Slice(b.PaletteOffset, b.PaletteLength)))
                throw new InvalidDataException($"{relative}: duplicate texture {JsonData.ShownText(asset.Name)} has different payloads; reconstruct from a pack with unambiguous texture names.");
        }
        bool Equal(ReadOnlyMemory<byte> a, ReadOnlyMemory<byte> b)
        {
            if (a.Equals(b)) return true;
            if (a.Length != b.Length) return false;
            if (a.Length > maximumComparedBytes - compared)
                throw new InvalidDataException($"{relative}: duplicate texture payload comparisons exceed {maximumComparedBytes:N0} bytes; simplify the repeated records.");
            compared += a.Length;
            // Allow cancellation during large payload comparisons, as well as between records.
            for (int offset = 0; offset < a.Length; offset += 65536)
            {
                token.ThrowIfCancellationRequested(); int length = Math.Min(65536, a.Length - offset);
                if (!a.Span.Slice(offset, length).SequenceEqual(b.Span.Slice(offset, length))) return false;
            }
            return true;
        }
    }

    /// <summary>What an archive member keeps besides its data: the record of its written source, or a note about it.</summary>
    private const long MemberCost = 512;
    /// <summary>
    /// What a decoded world keeps (the reconstruction counts it against <see cref="MaximumRetainedBytes"/>): its geometry as
    /// decoded, so models that share stored data count each copy, and its nodes, materials and textures. Measured on the
    /// releases, it is slightly more than the world holds.
    /// </summary>
    internal static long Footprint(Worlds.GameZWorld world)
    {
        long bytes = 1024L * (world.Nodes.Count + world.FreedSlots.Count) + 256L * (world.Materials.Count + world.Textures.Count);
        foreach (var model in world.Models)
        {
            bytes += 256 + 24L * (model.Vertices.Count + model.Normals.Count + model.Morphs.Count);
            foreach (var point in model.Points) bytes += 160 + 12L * point.Vertices.Length;
            foreach (var polygon in model.Polygons) bytes += 160 + 4L * (polygon.Vertices.Length + polygon.Normals.Length) + 8L * polygon.Uvs.Length;
        }
        return bytes;
    }
    /// <summary>Mission packs (<c>mN/texture*.zbd</c>, <c>mN/rtexture*.zbd</c>) and the interface pack (<c>image.zbd</c>, <c>rimage.zbd</c>).</summary>
    private static bool IsTexturePack(string relative)
    {
        string name = Path.GetFileName(relative).ToLowerInvariant();
        return TextureSources.MissionNumber(relative) > 0 && relative.Count(c => c == '/') == 1 && TexturePackVariant.FromFileName(name) is { Kind: not TexturePackKind.Interface }
            || !relative.Contains('/') && name is "image.zbd" or "rimage.zbd";
    }
    private static bool IsWave(ReadOnlySpan<byte> bytes) => bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WAVE"u8);

    /// <summary>Shipped files in a stable order, relative with forward slashes, with their size and modification time. Links are refused.</summary>
    /// <param name="maximumEntries">The files and folders the listing may visit (<see cref="SourceProject.MaximumScannedEntries"/>; smaller in tests).</param>
    internal static List<Input> Corpus(string root, CancellationToken token = default, int maximumEntries = SourceProject.MaximumScannedEntries,
        long inventoryLimit = InventoryBudget.MaximumUnits)
    {
        List<Input> files = [];
        // Folders count too: a tree of empty folders costs as much to walk as one of files.
        SourceProject.ScanBudget budget = new(maximumEntries, maximum => new IOException($"The game data folder holds more than {maximum:N0} files and folders; choose the folder that holds the game's ZBD files."), token, new(inventoryLimit));
        foreach (var info in SourceProject.Entries(root, budget, recurse: true))
        {
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"{info.FullName} is a link; reconstruct from a folder of regular files.");
            if (info is not FileInfo file) continue;
            // As the file itself records them (a directory listing may lag behind), the way they are compared when it is read.
            file.Refresh();
            if (file.Length > FormatRegistry.MaximumDocumentBytes) throw new IOException($"{file.FullName} exceeds 512 MiB.");
            files.Add(new(file.FullName, Path.GetRelativePath(root, file.FullName).Replace('\\', '/'), file.Length, file.LastWriteTimeUtc));
            if (files.Count > MaximumFiles) throw new IOException($"The game data folder has more than {MaximumFiles:N0} files.");
        }
        budget.Rows(files.Count);
        return files.OrderBy(f => f.Relative, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Relative, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The folder a resource was built from. Retail archives record the compiler's temporary file
    /// (<c>D:\battlesportdev\data\m1\zrdr\envmodels\fueE3B0.TMP</c>); zStudio exports record the source itself
    /// (<c>data\m1\zrdr\envmodels\fuel.zrd</c>). Both yield <c>data/m1/zrdr/envmodels</c>.
    /// </summary>
    internal static string? SourceDirectory(string? recorded)
    {
        if (recorded == null) return null;
        int data = recorded.StartsWith("data\\", StringComparison.OrdinalIgnoreCase) ? 0 : recorded.IndexOf("\\data\\", StringComparison.OrdinalIgnoreCase) is >= 0 and int at ? at + 1 : -1;
        if (data < 0) return null;
        var parts = recorded[(data + 5)..].Split('\\');
        if (parts.Length < 2 || parts[..^1].Any(p => p.Length == 0 || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return null;
        return SourceProject.DataFolder + "/" + string.Join('/', parts[..^1]).ToLowerInvariant();
    }

    private sealed partial class Context(string root, Writes writes, CancellationToken token)
    {
        private readonly Dictionary<string, string> sources = new(StringComparer.OrdinalIgnoreCase);
        internal List<string> Notes { get; } = [];
        internal int Written => sources.Count;
        /// <summary>Decoded resources and scripts, kept as evidence for placing textures and images.</summary>
        internal List<(string Archive, string Member, ZrdNode Tree)> Resources { get; } = [];
        private readonly Dictionary<string, (int Resource, bool Text)> soundDefinitions = new(StringComparer.OrdinalIgnoreCase);
        internal Dictionary<string, IReadOnlyList<IReadOnlyList<string>>> Scripts { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Direct3D clamp word of each reconstructed texture (by name), for the materials that use it.</summary>
        internal Dictionary<string, int> TextureAddressing { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Every texture source written, for resolving model textures the way the build searches its folders.</summary>
        internal HashSet<string> TextureFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>How each texture source written is transparent (by project path), for the materials that use it.</summary>
        internal Dictionary<string, Formats.TextureTransparency> TextureTransparencies { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Reconstructed texture source per mission and name.</summary>
        internal Dictionary<(int Mission, string Name), string> TexturePaths { get; } = [];

        /// <summary>Write a source once. Another version at the same path is reported and the first is kept.</summary>
        internal async Task WriteAsync(string relative, byte[] bytes, DateTime? modified = null)
        {
            SourceProject.CheckSavablePath(root, relative);
            string sha = SourceProject.Sha256(bytes);
            if (sources.TryGetValue(relative, out string? existing)) { if (existing != sha) Notes.Add($"{relative} has another version with different content; the first one was kept."); return; }
            string path = SourceProject.Resolve(root, relative);
            writes.CreateDirectory(Path.GetDirectoryName(path)!);
            await writes.CreateAsync(path, bytes, modified, token);
            sources[relative] = sha;
        }

        /// <summary>Replaces a source written earlier (a definition rebuilt from what it compiled to), keeping its time.</summary>
        internal async Task ReplaceAsync(string relative, byte[] bytes)
        {
            if (!sources.ContainsKey(relative)) { await WriteAsync(relative, bytes); return; }
            await writes.ReplaceAsync(SourceProject.Resolve(root, relative), bytes, token);
            sources[relative] = SourceProject.Sha256(bytes);
        }

        internal async Task ExtractResourcesAsync(string output, IReadOnlyList<ArchiveSources.Member> members)
        {
            // Without a recorded folder, a resource belongs to its archive's own zrdr folder.
            string fallback = Path.GetDirectoryName(output)?.Replace('\\', '/') is { Length: > 0 } mission ? $"{SourceProject.DataFolder}/{mission.ToLowerInvariant()}/zrdr" : $"{SourceProject.DataFolder}/common/zrdr";
            foreach (var m in members)
            {
                token.ThrowIfCancellationRequested();
                if (m.Name.Length == 0 || m.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || m.Name is "." or "..") { Notes.Add($"{output}: member {m.Index} has an unusable name and was skipped."); continue; }
                string directory = SourceDirectory(m.SourceField) ?? fallback;
                byte[] payload = m.Payload.ToArray(), source = payload;
                if (ZrdDecoder.TryRead(payload, token) is { Kind: ZrdKind.Array } tree)
                {
                    Resources.Add((output, m.Name, tree));
                    // The text form is bounded while it is built: a resource whose text would exceed the text-source limit stays compiled.
                    byte[]? text = null;
                    try { text = ZrdText.Encode(tree, token, SourceProject.MaximumSourceTextBytes); } catch (InvalidDataException) { }
                    bool asText = text != null && ZrdWriter.Write(ZrdText.Parse(text, token), token).AsSpan().SequenceEqual(payload);
                    if (m.Name.Equals("sounds.zrd", StringComparison.OrdinalIgnoreCase))
                        soundDefinitions.TryAdd($"{directory}/{m.Name}", (Resources.Count - 1, asText));
                    if (!asText) Notes.Add($"{output}: {m.Name} kept as compiled data because its text form " + (text == null ? $"would exceed {SourceProject.MaximumSourceTextBytes / (1024 * 1024)} MiB." : "does not round-trip."));
                    if (Animation.AnimationDefinitionSet.HoldsDefinitions(tree))
                    {
                        // Animation definitions are not resources: they go to a .zad file beside it, and a resource that
                        // also holds other data (pickup.zrd: PICKUP_DATA) keeps only that.
                        var (definitions, rest) = Animation.AnimationDefinitionSet.Split(tree);
                        await WriteAsync($"{directory}/{Path.GetFileNameWithoutExtension(m.Name)}{Animation.AnimationDefinitionSet.Extension}", Encode(definitions, asText));
                        if (rest == null) continue;
                        source = Encode(rest, asText);
                    }
                    else if (asText) source = text!;
                }
                // Exported archives contain the .zrd resources of their zrdr folders, as the original build read them, and the
                // common archive also the TrueType fonts under data/common/fonts, which a reconstruction writes back there.
                else if (m.Name.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) && (directory == TextureSources.Fonts || directory.StartsWith(TextureSources.Fonts + "/", StringComparison.Ordinal))) { }
                else Notes.Add(m.Name.EndsWith(ZrdText.Extension, StringComparison.OrdinalIgnoreCase)
                    ? $"{output}: {m.Name} is not valid zReader data; it was written as stored and exports fail until it is replaced."
                    : $"{output}: {m.Name} is not zReader data; it was written as stored and exported archives leave it out.");
                await WriteAsync($"{directory}/{m.Name}", source);
            }

            byte[] Encode(ZrdNode node, bool text) => text ? ZrdText.Encode(node, token, SourceProject.MaximumSourceTextBytes) : ZrdWriter.Write(node, token);
        }

        internal async Task ExtractScriptsAsync(string output, byte[] bytes)
        {
            var doc = FormatRegistry.Default.OpenBytes(output, bytes, token: token);
            var package = doc.Scripts ?? throw new InvalidDataException("the prepared scripts are not a complete package");
            Dictionary<string, IReadOnlyList<IReadOnlyList<string>>> definitions = new(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in package.Entries)
            {
                token.ThrowIfCancellationRequested();
                var lines = entry.Instructions.Select(i => (IReadOnlyList<string>)i.Tokens).ToArray();
                if (definitions.TryGetValue(entry.Name, out var previous) || Scripts.TryGetValue(entry.Name, out previous))
                {
                    if (previous.Count != lines.Length || previous.Where((line, i) => !line.SequenceEqual(lines[i], StringComparer.Ordinal)).Any())
                        throw new IOException($"{output}: duplicate script {JsonData.ShownText(entry.Name)} has different instructions; reconstruction cannot choose an unambiguous source.");
                }
                else definitions.Add(entry.Name, lines);
            }
            // The source scripts name the project's files: glTF models and PNG textures (see GameGenScriptText.ProjectFileNames).
            var modelMacros = GameGenScriptText.ModelMacros(package.Entries.Select(e => (IReadOnlyList<IReadOnlyList<string>>)[.. e.Instructions.Select(i => (IReadOnlyList<string>)i.Tokens)]));
            foreach (var entry in package.Entries)
            {
                token.ThrowIfCancellationRequested();
                var parts = entry.Name.Split('\\');
                if (parts.Any(p => p.Length == 0 || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) { Notes.Add($"{output}: script '{entry.Name}' is not a relative path and was skipped."); continue; }
                if (Scripts.ContainsKey(entry.Name)) continue;
                var instructions = definitions[entry.Name];
                string text;
                try { text = GameGenScriptText.Write(GameGenScriptText.ProjectFileNames(instructions, modelMacros)); }
                catch (InvalidDataException) { Notes.Add($"{output}: script {entry.Name} has instructions that cannot be written as text and was skipped."); continue; }
                // The prepared index records each script's modification time; the source file keeps it.
                await WriteAsync($"{SourceProject.GameGenFolder}/{string.Join('/', parts)}", Encoding.Latin1.GetBytes(text), DateTime.UnixEpoch.AddSeconds(entry.FileTime));
                Scripts.Add(entry.Name, instructions);
            }
        }

        /// <summary>Each sound's best-quality version across all banks becomes the source; lower banks are regenerated on export.</summary>
        internal async Task ExtractSoundsAsync(IReadOnlyList<(string Relative, IReadOnlyList<ArchiveSources.Member> Members)> banks, bool useSoundIds = false,
            IReadOnlyList<(string Name, ReadOnlyMemory<byte> Bytes)>? loose = null)
        {
            Dictionary<string, (ReadOnlyMemory<byte> Bytes, long Quality)> best = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (relative, members) in banks)
            {
                ValidateSoundNames(relative, members, token);
                foreach (var m in members.DistinctBy(m => m.Name, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    if (m.Name.Length == 0 || m.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) { Notes.Add($"{relative}: sound {m.Index} has an unusable name and was skipped."); continue; }
                    long quality;
                    try { quality = WaveConverter.Format(m.Payload).Quality; }
                    catch (InvalidDataException ex) { Notes.Add($"{relative}: {m.Name} is not a readable WAV ({ex.Message}) and was skipped."); continue; }
                    if (!best.TryGetValue(m.Name, out var current) || quality > current.Quality) best[m.Name] = (m.Payload, quality);
                }
            }
            HashSet<string> looseNames = new(StringComparer.OrdinalIgnoreCase);
            foreach (var sound in loose ?? [])
            {
                token.ThrowIfCancellationRequested();
                // A declaration naming two different inputs cannot identify which recording it means. Never discard
                // either one's content by silently selecting a version across the archive/loose boundary.
                if (best.TryGetValue(sound.Name, out var other) && !SameBytes(other.Bytes, sound.Bytes))
                    throw new InvalidDataException($"Loose WAV {JsonData.ShownText(sound.Name)} conflicts with different audio using the same input filename; initialization cannot choose a recording.");
                best[sound.Name] = (sound.Bytes, 0); looseNames.Add(sound.Name);
            }
            var names = useSoundIds ? await RenameSoundDefinitionsAsync(best.Keys, looseNames) : null;
            foreach (var (name, sound) in best.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                await WriteAsync($"{SourceBuilder.SoundsFolder}/{names?.GetValueOrDefault(name, name) ?? name}", sound.Bytes.ToArray());

            bool SameBytes(ReadOnlyMemory<byte> a, ReadOnlyMemory<byte> b)
            {
                if (a.Equals(b)) return true;
                if (a.Length != b.Length) return false;
                for (int at = 0; at < a.Length; at += 65536)
                { token.ThrowIfCancellationRequested(); int length = Math.Min(65536, a.Length - at); if (!a.Span.Slice(at, length).SequenceEqual(b.Span.Slice(at, length))) return false; }
                return true;
            }
        }

        /// <summary>
        /// Each texture's best version across every pack that holds it becomes one PNG in its source folder (see
        /// <see cref="BestTextureVariant"/>). Lower-quality packs are rebuilt on export.
        /// </summary>
        internal async Task ExtractTexturesAsync(IReadOnlyList<(string Relative, AssetDocument Document)> packs)
        {
            foreach (var (relative, doc) in packs.Where(p => TextureSources.MissionNumber(p.Relative) > 0)) ValidateTextureNames(relative, doc, token);
            Dictionary<(string Folder, string Name), List<(int Mission, AssetDocument Doc, AssetRecord Asset, (long, int) Room)>> candidates = [];
            foreach (var mission in packs.Where(p => TextureSources.MissionNumber(p.Relative) > 0).GroupBy(p => TextureSources.MissionNumber(p.Relative)).OrderBy(g => g.Key))
            {
                token.ThrowIfCancellationRequested();
                // Every variant of a mission lists the same names in the same order; the largest pack is the reference.
                var reference = mission.OrderByDescending(p => p.Document.Assets.Count).ThenBy(p => p.Relative, StringComparer.Ordinal).First();
                var names = reference.Document.Assets.Where(a => a.Kind == AssetKind.Texture).Select(a => a.Name).ToArray();
                var folders = TextureSources.PlaceMission($"m{mission.Key}", names, Multiplayer(mission.Key), Notes);
                foreach (var (relative, doc) in mission.OrderBy(p => p.Relative, StringComparer.Ordinal))
                {
                    var room = PackRoom(relative);
                    foreach (var asset in doc.Assets.Where(a => a.Kind == AssetKind.Texture && a.Content is TextureInfo))
                    {
                        string name = asset.Name.ToLowerInvariant();
                        if (!folders.TryGetValue(name, out string? folder)) { folder = $"data/m{mission.Key}/textures"; Notes.Add($"{relative}: {asset.Name} is not in the reference pack; placed in {folder}."); }
                        (candidates.TryGetValue((folder, name), out var list) ? list : candidates[(folder, name)] = []).Add((mission.Key, doc, asset, room));
                    }
                }
            }
            foreach (var (relative, doc) in packs.Where(p => TextureSources.MissionNumber(p.Relative) == 0).OrderBy(p => p.Relative, StringComparer.Ordinal))
            {
                var assets = doc.Assets.Where(a => a.Kind == AssetKind.Texture && a.Content is TextureInfo).ToArray();
                var folders = TextureSources.PlaceImages(assets.Select(a => a.Name).ToArray(), Resources);
                // Interface packs record distinct source folders in ordered runs, not quality variants. Preserve each
                // recorded folder's image (including differing retail placeholders); never rank two copies in one folder.
                var identities = assets.Select((a, i) => (a, Key: $"{folders[i]}/{a.Name}")).ToDictionary(p => p.a, p => p.Key);
                ValidateTextureNames(relative, doc, token, identity: a => identities[a]);
                for (int i = 0; i < assets.Length; i++)
                {
                    string name = assets[i].Name.ToLowerInvariant();
                    (candidates.TryGetValue((folders[i], name), out var list) ? list : candidates[(folders[i], name)] = []).Add((0, doc, assets[i], PackRoom(relative)));
                }
            }
            foreach (var ((folder, name), list) in candidates.OrderBy(c => c.Key.Folder, StringComparer.Ordinal).ThenBy(c => c.Key.Name, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name is "." or ".." || name.Length == 0) { Notes.Add($"Texture '{name}' has an unusable name and was skipped."); continue; }
                var best = list[BestTextureVariant([.. list.Select(c => (TextureInfo)c.Asset.Content! is var info ? (info.Width, info.Height, c.Room, info.PaletteCount > 0) : default)])];
                string path = $"{folder}/{name}{TextureSources.Extension}";
                var image = TextureDecoder.Decode(best.Doc, best.Asset, token);
                await WriteAsync(path, Export.PngEncoder.Encode(image, token)); TextureFiles.Add(path);
                TextureTransparencies[path] = Formats.TexturePackBuilder.Classify(image);
                int addressing = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(best.Doc.Bytes.Span[(int)(best.Asset.Offset + 14)..]) & 3;
                if (addressing != 0) TextureAddressing.TryAdd(name, addressing);
                foreach (int mission in list.Select(c => c.Mission).Distinct()) TexturePaths.TryAdd((mission, name), path);
            }
        }
        /// <summary>
        /// How much room a mission pack has to keep a texture at its authored size: its budget (texturemax has none) and, at
        /// equal budgets, a software pack, whose paletted texels take half the space. The shipped packs rank texture8,
        /// texture6, texture4, rtexture4, texture2, rtexture2. Interface packs are not ranked.
        /// </summary>
        private static (long Budget, int Software) PackRoom(string relative)
            => TexturePackVariant.FromFileName(relative) is { Kind: not TexturePackKind.Interface } pack
                ? (pack.BudgetBytes ?? long.MaxValue, pack.Kind == TexturePackKind.Software ? 1 : 0) : (0, 0);
        /// <summary>Model sources from the mission worlds, replayed against their build scripts (see <see cref="WorldSources"/>).</summary>
        internal async Task ExtractWorldsAsync(IReadOnlyList<(string Relative, Worlds.GameZWorld? World, string? Failure)> worlds)
        {
            List<WorldSources.MissionWorld> missions = [];
            foreach (var (relative, world, failure) in worlds.OrderBy(w => TextureSources.MissionNumber(w.Relative)))
            {
                // A world whose nodes the builder cannot hold (a cycle, an unsupported class) is left out, like other files.
                if (world != null) missions.Add(new(TextureSources.MissionNumber(relative), world));
                else Notes.Add($"{relative}: its models were not reconstructed because {failure}");
            }
            foreach (var mission in missions) WorldNodes[mission.Mission] = mission.World.Nodes.Select(n => n.Name).ToArray();
            CycleAddressing(missions);
            var outputs = await Task.Run(() => WorldSources.Reconstruct(missions, name => Scripts.GetValueOrDefault(name),
                (mission, name) => TexturePaths.GetValueOrDefault((mission, name)), TextureFiles, name => TextureAddressing.GetValueOrDefault(name), Notes, token,
                path => TextureTransparencies.TryGetValue(path, out var transparency) ? transparency : null), token);
            // Only folders that receive files are created: a folder the scripts search but no shipped file came from (the
            // multiplayer missions' vehicle folders) is left out; the build finds nothing in a missing folder either.
            foreach (var output in outputs) await WriteAsync(output.Path, output.Bytes);
        }
        /// <summary>
        /// A texture cycle shown on a material whose own texture no pack holds (1999's m9 surf samples surf00) keeps its
        /// frames' shipped edge mode on that material's sampler: an export gives a frame no model samples the mode of the
        /// material its cycle is shown on (<see cref="Worlds.TextureCycleReader.Addressing"/>). The cycles are those the world
        /// script sets up after writing the world and those of the effects, on the shipped world.
        /// </summary>
        private void CycleAddressing(IReadOnlyList<WorldSources.MissionWorld> missions)
        {
            HashSet<string> packed = new(TexturePaths.Keys.Select(k => k.Name), StringComparer.OrdinalIgnoreCase);
            Dictionary<string, HashSet<int>> words = new(StringComparer.OrdinalIgnoreCase);
            foreach (var mission in missions)
            {
                token.ThrowIfCancellationRequested();
                Worlds.TextureCycleReader cycles = new(mission.World, new(token: token), token);
                try
                {
                    bool written = false;
                    Worlds.ScriptTrace.Visit(name => Scripts.GetValueOrDefault(name), $"m{mission.Mission}.gs", instruction =>
                    {
                        if (written) cycles.Run(instruction.Command, instruction.Args);
                        else written = instruction.Command == "GameZWriteZBDFile";
                    }, token, stopAtWorldWrite: false);
                    foreach (var (archive, member, tree) in Resources)
                        if (member.Equals("effects.zrd", StringComparison.OrdinalIgnoreCase) && TextureSources.MissionNumber(archive) is var number && (number == 0 || number == mission.Mission))
                            foreach (var (_, node, maps) in Animation.AnimationCompiler.EffectCycles(tree)) cycles.Effect(node, maps);
                }
                catch (InvalidDataException ex) { Notes.Add($"m{mission.Mission}: its texture cycles were not read, so their frames repeat unless models sample them: {ex.Message}"); continue; }
                foreach (var cycle in cycles.Cycles)
                {
                    if (cycle.Base == null || packed.Contains(cycle.Base)) continue;
                    if (!words.TryGetValue(cycle.Base, out var found)) words[cycle.Base] = found = [];
                    foreach (string frame in cycle.Frames)
                        if (TexturePaths.ContainsKey((mission.Mission, frame))) found.Add(TextureAddressing.GetValueOrDefault(frame));
                }
            }
            foreach (var (texture, found) in words)
                if (found.Count == 1 && found.Single() != 0) TextureAddressing.TryAdd(texture, found.Single());
        }
        /// <summary>Node names of each shipped world, which animation definitions bind to.</summary>
        internal Dictionary<int, IReadOnlyCollection<string>> WorldNodes { get; } = [];
        /// <summary>Keyframe scripts of the shipped animations (see <see cref="AnimationSources"/>); definitions come with the resources.</summary>
        internal async Task ExtractAnimationsAsync(IReadOnlyList<(string Relative, byte[] Bytes)> animations, Action<SourceStage, string>? status = null)
        {
            List<AnimationSources.MissionAnimation> missions = [];
            foreach (var (relative, bytes) in animations.OrderBy(a => TextureSources.MissionNumber(a.Relative)))
            {
                int mission = TextureSources.MissionNumber(relative);
                if (!WorldNodes.TryGetValue(mission, out var nodes)) { Notes.Add($"{relative}: the mission has no world, so its animations' keyframe scripts were not reconstructed."); continue; }
                missions.Add(new(mission, Animation.AnimationPackage.Read(bytes, token), Stamps(bytes), nodes));
            }
            var outputs = await Task.Run(() => AnimationSources.Reconstruct(missions, new DiskFiles(root, writes), Notes, token, status), token);
            // Scripts are new; definitions are the shipped ones rebuilt where they no longer matched anim.zbd.
            foreach (var output in outputs)
                if (output.Path.EndsWith(Animation.AnimationDefinitionSet.Extension, StringComparison.OrdinalIgnoreCase)) await ReplaceAsync(output.Path, output.Bytes);
                else await WriteAsync(output.Path, output.Bytes);
        }
        /// <summary>The source paths an animation file records (80-character paths, each with its modification time).</summary>
        private static List<(string Path, uint Time)> Stamps(byte[] bytes)
        {
            int count = (int)Math.Min(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8)), (uint)((bytes.Length - 12) / 84));
            List<(string, uint)> stamps = [];
            for (int i = 0; i < count; i++)
            {
                var field = bytes.AsSpan(12 + i * 84, 80); int end = field.IndexOf((byte)0);
                stamps.Add((System.Text.Encoding.Latin1.GetString(end < 0 ? field : field[..end]), System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12 + i * 84 + 80))));
            }
            return stamps;
        }
        /// <summary>The project as written so far.</summary>
        private sealed class DiskFiles(string root, Writes writes) : Worlds.IProjectFiles
        {
            public bool Exists(string relative) => writes.Contains(SourceProject.Resolve(root, relative));
            public byte[] Read(string relative, CancellationToken token)
            {
                return writes.Read(SourceProject.Resolve(root, relative), token);
            }
            public byte[] Read(string relative, CancellationToken token, Worlds.ProjectReadLimits limits)
            {
                return writes.Read(SourceProject.Resolve(root, relative), token, limits);
            }
        }
        /// <summary>A mission is multiplayer when its load script sources the shared multiplayer vehicle (support\bftmulti.gw).</summary>
        private bool Multiplayer(int mission) =>
            Scripts.TryGetValue($"support\\loadm{mission}.gw", out var lines) && lines.Any(l => l.Any(t => t.Equals("support\\bftmulti.gw", StringComparison.OrdinalIgnoreCase)));
    }
}
