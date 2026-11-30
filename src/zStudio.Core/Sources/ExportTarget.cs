using zStudio.Core.Animation;
using zStudio.Core.Formats;
using zStudio.Core.Worlds;

namespace zStudio.Core.Sources;

/// <summary>
/// The game an export is for. It chooses the formats of each mission's world (<c>gamez.zbd</c>) and animations
/// (<c>anim.zbd</c>), under the same file names, the version of each AI network in a resource archive
/// (<see cref="AiNetworkExport"/>), and which of the project's outputs the export builds (<see cref="ExportTargets.Builds"/>).
/// </summary>
public enum ExportTarget
{
    /// <summary>
    /// reRECOIL v1: version-15 worlds, format-28 animations, 16- and 32-bit Direct3D packs and the high-quality sound bank <c>sounds.zbd</c>.
    /// A resource archive holding an AI network past version 105's limits is refused.
    /// </summary>
    V1,
    /// <summary>
    /// reRECOIL v2: world version 200 and animation format 200 (version 15 and format 28 with the fields that capped
    /// content widened: docs/zbd-v200.md), the 32-bit packs, the 16-bit Direct3D packs, which reRECOIL v2 draws until its
    /// new renderer, and <c>soundsh.zbd</c>, the only sound bank it reads; no software packs, whose paletted images it
    /// cannot use, and no medium or low sound bank. An AI network past version 105's limits is written as version 200.
    /// </summary>
    V2,
    /// <summary>Original MechWarrior 3 1.2: native version-27 worlds and format-39 animations.</summary>
    Mw3,
}

/// <summary>
/// The formats and outputs of each <see cref="ExportTarget"/>, and its MCP names: the one place that says which target
/// builds an output (the plan's consumers, exports and MCP all use <see cref="Builds"/>).
/// </summary>
public static class ExportTargets
{
    /// <summary>Both targets, in order.</summary>
    public static IReadOnlyList<ExportTarget> All { get; } = [ExportTarget.V1, ExportTarget.V2];
    /// <summary>The GameZ world version the target writes: 15 or 200.</summary>
    public static uint WorldVersion(this ExportTarget target) => target == ExportTarget.Mw3 ? 27u : target == ExportTarget.V2 ? GameZWriter.WideVersion : GameZWriter.Version;
    /// <summary>The animation format the target writes: 28 or 200.</summary>
    public static uint AnimationFormat(this ExportTarget target) => target == ExportTarget.Mw3 ? 39u : target == ExportTarget.V2 ? AnimationPackage.WideFormat : 28u;
    /// <summary>The target's name in MCP: <c>v1</c> or <c>v2</c>.</summary>
    public static string Name(this ExportTarget target) => target switch { ExportTarget.Mw3 => "mw3", ExportTarget.V2 => "v2", _ => "v1" };
    /// <summary>The target a <see cref="Name"/> names, or null for another text.</summary>
    public static ExportTarget? Parse(string? name) => name switch { "v1" => ExportTarget.V1, "v2" => ExportTarget.V2, "mw3" => ExportTarget.Mw3, _ => null };

    /// <summary>The high-quality sample archive opened by each reRECOIL engine.</summary>
    internal static string RecoilSoundBank(this ExportTarget target) => target == ExportTarget.V1 ? "sounds.zbd" : "soundsh.zbd";

    /// <summary>Match the project game and the names its engine opens for graphics and sound banks.</summary>
    public static bool Builds(this ExportTarget target, SourceOutputPlan output)
    {
        if (output.Game == GameVariant.MechWarrior3 || target == ExportTarget.Mw3)
            return output.Game == GameVariant.MechWarrior3 && target == ExportTarget.Mw3;
        if (output.OnlyTarget is { } owner && owner != target) return false;
        if (output.Pack is { Kind: TexturePackKind.Rgba } pack)
            return BuildProfiles.LoadableRgbaMegabytes(pack.FileName, target) != null;
        if (output.Pack is { Kind: TexturePackKind.RgbaInterface } images)
            return images.FileName.Equals(BuildProfiles.RgbaImages(target).FileName, StringComparison.OrdinalIgnoreCase);
        return output.Pack?.Kind != TexturePackKind.Software && (output.Family != "sounds" || output.Path.Equals(target.RecoilSoundBank(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The targets that build this output, as named by MCP.</summary>
    public static string[] Targets(SourceOutputPlan output) => output.Game == GameVariant.MechWarrior3 ? ["mw3"] : [.. All.Where(t => t.Builds(output)).Select(t => t.Name())];

    internal static string NotBuilt(this ExportTarget target, SourceOutputPlan output) =>
        Targets(output) is [var owner] ? $"{output.Path} is an output that only target {owner} builds." : $"{output.Path} is unavailable for target {target.Name()}.";
}
