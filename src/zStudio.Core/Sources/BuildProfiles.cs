using zStudio.Core.Formats;

namespace zStudio.Core.Sources;

/// <summary>
/// A 16-bit texture pack the plan has for each mission: its file, texel budget (null: every texture at full size) and
/// largest texture side. An export for one target builds the packs of that target (<see cref="ExportTargets.Builds"/>).
/// </summary>
public sealed record BuildProfilePack(string File, long? BudgetBytes, int MaximumDimension)
{
    /// <summary>The automatic Direct3D pack: <c>rtexture&lt;N&gt;</c>, named per mission (see <see cref="BuildProfiles.AutomaticPack"/>).</summary>
    public const string AutomaticFile = "rtexture*.zbd";
    /// <summary>Whether this is the automatic Direct3D pack, whose budget is the largest pack it makes.</summary>
    public bool Automatic => File == AutomaticFile;
    public TexturePackVariant Variant => Automatic ? new(File, TexturePackKind.Hardware, BudgetBytes, MaximumDimension)
        : TexturePackVariant.FromFileName(File) is { } named ? named with { BudgetBytes = BudgetBytes, MaximumDimension = MaximumDimension }
        : throw new InvalidDataException($"{File} is not a texture pack name.");
}

/// <summary>
/// The 16-bit texture packs the plan has in every mission (owner decision, 2026-10-30: one pack set), and the 32-bit packs
/// beside them for reRECOIL v1 and v2 (<see cref="RgbaTiers"/>, <see cref="RgbaImages"/>). An export for one target builds the packs
/// of that target (<see cref="ExportTargets.Builds"/>).
/// </summary>
public static class BuildProfiles
{
    private const long MiB = 1024 * 1024;

    /// <summary>
    /// The automatic pack's largest size: the game is a 32-bit process, and Direct3D keeps a system-memory copy of every
    /// texture beside its surface, so a pack costs a multiple of its size in the 2 GiB address space (not yet measured).
    /// </summary>
    public const int AutomaticMegabytes = 256;
    /// <summary>
    /// The combined 16-bit export inventory. The 2, 4 and 6 MiB tiers cap the side at 256 texels. The larger tiers
    /// allow 1024 texels, with an automatic pack when the fixed budgets cannot hold all the textures.
    /// </summary>
    public static IReadOnlyList<BuildProfilePack> TexturePacks { get; } =
    [
        new("rtexture2.zbd", 2 * MiB, 256), new("rtexture4.zbd", 4 * MiB, 256),
        new("rtexture6.zbd", 6 * MiB, 256), new("rtexture8.zbd", 8 * MiB, 1024), new("rtexture16.zbd", 16 * MiB, 1024),
        new(BuildProfilePack.AutomaticFile, AutomaticMegabytes * MiB, 1024),
    ];

    /// <summary>
    /// The automatic Direct3D pack of a mission whose textures need <paramref name="memory"/> bytes of texture memory at full
    /// size, counted as every pack's budget is (<see cref="TexturePackBuilder.StoredBytes"/>): <c>rtexture&lt;N&gt;</c>, N
    /// that memory in MiB rounded up to a power of two and at most <see cref="AutomaticMegabytes"/>. It exists only when it is
    /// larger than the fixed tiers of the selected target (the game opens the largest that the card's reported memory allows). Its budget
    /// is N MiB, so the build reduces the textures only when they need more: above the automatic pack's budget, or with what
    /// an estimate from PNG headers cannot count (textures the world brings from other folders, alpha planes; see
    /// <see cref="SourceBuilder.TextureMemory"/> and <see cref="SourceBuilder.PackMemory"/>).
    /// </summary>
    public static TexturePackVariant? AutomaticPack(long memory, ExportTarget target = ExportTarget.V2)
    {
        int megabytes = target == ExportTarget.V1 ? 8 : 16;
        if (memory <= megabytes * MiB) return null;
        do { megabytes *= 2; } while (megabytes < AutomaticMegabytes && memory > megabytes * MiB);
        return new($"rtexture{megabytes}.zbd", TexturePackKind.Hardware, megabytes * MiB, 1024);
    }

    /// <summary>The common interface pack retains every PNG's authored dimensions and four color channels.</summary>
    public static TexturePackVariant RgbaImages(ExportTarget target) => target switch
    {
        ExportTarget.V1 => new("image.rgb.zbd", TexturePackKind.RgbaInterface, null, RgbaPack.MaximumSide),
        ExportTarget.V2 => new("rgbaimage.zbd", TexturePackKind.RgbaInterface, null, RgbaPack.MaximumSide),
        _ => throw new ArgumentOutOfRangeException(nameof(target)),
    };

    /// <summary>Smallest numbered RGBA texture budget in either game.</summary>
    public const int RgbaSmallestMegabytes = 64;
    /// <summary>Largest texture budget selectable in reRECOIL v1.</summary>
    public const int V1LargestRgbaMegabytes = 512;
    /// <summary>Name a 32-bit mission archive under its target's memory budget convention.</summary>
    public static string RgbaTextureFile(long megabytes, ExportTarget target = ExportTarget.V2)
        => RgbaTextureFile(megabytes.ToString(System.Globalization.CultureInfo.InvariantCulture), target);

    /// <summary>The filename pattern shown for a mission tier whose budget depends on its textures.</summary>
    public static string RgbaTexturePattern(ExportTarget target) => RgbaTextureFile("<N>", target);

    private static string RgbaTextureFile(string budget, ExportTarget target)
    {
        var (prefix, suffix) = TextureNameParts(target);
        return $"{prefix}{budget}{suffix}";
    }

    private static (string Prefix, string Suffix) TextureNameParts(ExportTarget target) => target switch
    {
        ExportTarget.V1 => ("rtexture", ".rgb.zbd"),
        ExportTarget.V2 => ("rgbatexture", ".zbd"),
        _ => throw new ArgumentOutOfRangeException(nameof(target)),
    };

    /// <summary>Offer budgets from 64 MiB through the first one holding every authored texel, up to v1's largest selectable tier.</summary>
    public static IReadOnlyList<(TexturePackVariant Pack, bool FullSize)> RgbaTiers(long memory, ExportTarget target = ExportTarget.V2)
    {
        List<(TexturePackVariant, bool)> tiers = [];
        for (long megabytes = RgbaSmallestMegabytes; ; megabytes *= 2)
        {
            bool full = megabytes * MiB >= memory || megabytes == 1L << 31;
            tiers.Add((new(RgbaTextureFile(megabytes, target), TexturePackKind.Rgba, megabytes * MiB, RgbaPack.MaximumSide), full));
            if (full || target == ExportTarget.V1 && megabytes == V1LargestRgbaMegabytes) return tiers;
        }
    }

    /// <summary>Parse a target's decimal 32-bit texture budget. With no target accept both games' filenames.</summary>
    public static long? RgbaTextureMegabytes(string fileName, ExportTarget? target = null)
    {
        string name = Path.GetFileName(fileName);
        if (target == ExportTarget.Mw3) return null;
        var (prefix, suffix) = TextureNameParts(target ?? (name.EndsWith(".rgb.zbd", StringComparison.OrdinalIgnoreCase) ? ExportTarget.V1 : ExportTarget.V2));
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var digits = name.AsSpan(prefix.Length, name.Length - prefix.Length - suffix.Length);
        return digits.Length is >= 1 and <= 10 && digits[0] != '0' && digits.IndexOfAnyExceptInRange('0', '9') < 0
            && long.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) is var megabytes and <= uint.MaxValue ? megabytes : null;
    }

    /// <summary>The budget of a pack the target can select. Older v1 files can still be opened for inspection.</summary>
    internal static long? LoadableRgbaMegabytes(string file, ExportTarget? target)
    {
        long? size = RgbaTextureMegabytes(file, target);
        if (file.EndsWith(".rgb.zbd", StringComparison.OrdinalIgnoreCase) && size is not (64 or 128 or 256 or V1LargestRgbaMegabytes)) return null;
        return size;
    }

    /// <summary>List leftover packs that can shadow this export for the game's selected texture depth.</summary>
    public static IReadOnlyList<string> ShadowingPacks(string destination, string mission, IReadOnlyCollection<string> built, CancellationToken token = default, bool rgba = false)
        => ShadowingPacks(destination, mission, built, SourceProject.MaximumScannedEntries, token, rgba: rgba);
    internal static IReadOnlyList<string> ShadowingPacks(string destination, string mission, IReadOnlyCollection<string> built, int maximumEntries, CancellationToken token,
        InventoryBudget? inventory = null, bool rgba = false, ExportTarget? target = null)
        => Packs(destination, mission, built, maximumEntries, token, inventory,
            f => rgba ? LoadableRgbaMegabytes(f, target) != null : TexturePackVariant.FromFileName(f) is { Kind: TexturePackKind.Hardware });

    /// <summary>List the unselected 16- and 32-bit mission packs from one bounded destination scan.</summary>
    public static IReadOnlyList<string> LeftPacks(string destination, string mission, IReadOnlyCollection<string> built, CancellationToken token, ExportTarget? target = null)
        => Packs(destination, mission, built, SourceProject.MaximumScannedEntries, token, null,
            f => TexturePackVariant.FromFileName(f) is { Kind: TexturePackKind.Hardware } || LoadableRgbaMegabytes(f, target) != null);

    private static IReadOnlyList<string> Packs(string destination, string mission, IReadOnlyCollection<string> built, int maximumEntries, CancellationToken token,
        InventoryBudget? inventory, Func<string, bool> pack)
    {
        string folder = Path.Combine(destination, mission);
        if (!Directory.Exists(folder)) return [];
        SourceProject.ScanBudget budget = new(maximumEntries, maximum => new IOException($"{folder} holds more than {maximum:N0} files and folders."), token, inventory);
        return SourceProject.Entries(folder, budget).OfType<FileInfo>().Select(f => f.Name)
            .Where(f => f.Contains("texture", StringComparison.OrdinalIgnoreCase) && f.EndsWith(".zbd", StringComparison.OrdinalIgnoreCase))
            .Where(f => pack(f) && !built.Contains(f, StringComparer.OrdinalIgnoreCase))
            .Select(f => $"{mission}/{f.ToLowerInvariant()}").Order(StringComparer.Ordinal).ToArray();
    }
}
