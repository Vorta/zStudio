using zStudio.Core;
using zStudio.Core.Export;
using zStudio.Core.Formats;
using zStudio.Core.Sources;
using Xunit;

namespace zStudio.Tests;

/// <summary>The texture packs every export builds: the shipped packs, larger tiers for modern cards and the automatic pack.</summary>
public sealed class BuildProfileTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ExportsBuildTheShippedPacksAndLargerTiersInEveryMission()
    {
        var packs = BuildProfiles.TexturePacks;
        Assert.Equal(["rtexture2.zbd", "rtexture4.zbd", "rtexture6.zbd", "rtexture8.zbd", "rtexture16.zbd", "rtexture*.zbd"], packs.Select(p => p.File));
        foreach (var pack in packs.Where(p => !p.Automatic))
            Assert.Equal(TexturePackVariant.FromFileName(pack.File), pack.Variant);
        // The automatic pack is a Direct3D pack whose budget is the largest pack it makes.
        var automatic = Assert.Single(packs, p => p.Automatic);
        Assert.Equal((TexturePackKind.Hardware, (long)BuildProfiles.AutomaticMegabytes << 20, 1024), (automatic.Variant.Kind, automatic.BudgetBytes!.Value, automatic.MaximumDimension));
        // The software renderer skips textures wider than 1024 texels.
        Assert.Equal(TexturePackBuilder.SoftwareMaximumDimension, TexturePackVariant.FromFileName("texturemax.zbd")!.MaximumDimension);
    }

    [Fact]
    public void TheAutomaticPackIsNamedForTheMemoryItsTexturesNeed()
    {
        const long MiB = 1 << 20;
        // Up to the largest fixed pack (rtexture16) nothing is added; above it, N rounds the need up to a power of two.
        Assert.Null(BuildProfiles.AutomaticPack(8 * MiB, ExportTarget.V1));
        Assert.Equal("rtexture16.zbd", BuildProfiles.AutomaticPack(8 * MiB + 1, ExportTarget.V1)!.FileName);
        Assert.Equal("rtexture64.zbd", BuildProfiles.AutomaticPack(45 * MiB, ExportTarget.V1)!.FileName);
        Assert.Equal("rtexture256.zbd", BuildProfiles.AutomaticPack(300 * MiB, ExportTarget.V1)!.FileName);
        Assert.Null(BuildProfiles.AutomaticPack(16 * MiB));
        var next = BuildProfiles.AutomaticPack(16 * MiB + 1)!;
        // Its budget is what its name holds: the build fits the textures to it only when they need more.
        Assert.Equal(("rtexture32.zbd", TexturePackKind.Hardware, (long?)(32 * MiB), 1024), (next.FileName, next.Kind, next.BudgetBytes, next.MaximumDimension));
        Assert.Equal("rtexture256.zbd", BuildProfiles.AutomaticPack(200 * MiB)!.FileName);
        // Beyond the budget the pack is the budget's size and fitted to it.
        var capped = BuildProfiles.AutomaticPack(300 * MiB)!;
        Assert.Equal(("rtexture256.zbd", (long?)(256 * MiB)), (capped.FileName, capped.BudgetBytes));
    }

    [Fact]
    public void TextureMemoryIgnoresHeadersABuildWouldRefuse()
    {
        // Planning reads only PNG headers. A corrupt header claiming 2^31 − 1 texels used to make the power-of-two search
        // overflow and spin forever; sizes a build would refuse (over 4096) are not counted, and the build reports them.
        string folder = Directory.CreateTempSubdirectory("zstudio-pngsize-").FullName;
        try
        {
            byte[] header = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0x7F, 0xFF, 0xFF, 0xFF, 0, 0, 0, 8, 8, 6, 0, 0, 0];
            File.WriteAllBytes(Path.Combine(folder, "huge.png"), header);
            header[16] = 0; header[17] = 0; header[18] = 0x10; header[19] = 0x01; // 4097
            File.WriteAllBytes(Path.Combine(folder, "wide.png"), header);
            header[18] = 0; header[19] = 0x40; // 64 × 8
            File.WriteAllBytes(Path.Combine(folder, "fine.png"), header);
            Assert.Null(TextureSources.PngSize(Path.Combine(folder, "huge.png")));
            Assert.Null(TextureSources.PngSize(Path.Combine(folder, "wide.png")));
            var variant = BuildProfiles.TexturePacks.Single(p => p.Automatic).Variant;
            Assert.Equal(2L * 64 * 8, SourceBuilder.TextureMemory(folder, ["huge.png", "wide.png", "fine.png"], variant, TestContext.Current.CancellationToken));
            // The sizing itself stays bounded for any side.
            Assert.Equal((1024, 1024), TexturePackBuilder.Normalize(int.MaxValue, int.MaxValue, variant));
            // A file another program holds without sharing is not counted rather than failing the plan.
            File.WriteAllBytes(Path.Combine(folder, "locked.png"), header);
            using (new FileStream(Path.Combine(folder, "locked.png"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.Null(TextureSources.PngSize(Path.Combine(folder, "locked.png")));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public async Task ExportsAddTheAutomaticPackWhenTheTexturesOutgrowTheFixedOnes()
    {
        using SourceWorldFixture fixture = new();
        // Nine 1024-texel textures need 18 MB at full size, more than rtexture16: the export adds rtexture32 to m1 alone.
        byte[] large = PngEncoder.Encode(new(1024, 1024, new byte[1024 * 1024 * 4]), Token);
        for (int i = 0; i < 9; i++) fixture.Write($"data/m1/textures/large{i}.png", large);
        var plan = SourceBuilder.Plan(fixture.Project, token: TestContext.Current.CancellationToken);
        var automatic = Assert.Single(plan, p => p.Path == "m1/rtexture32.zbd");
        Assert.Equal(["m1/rtexture2.zbd", "m1/rtexture4.zbd", "m1/rtexture6.zbd", "m1/rtexture8.zbd", "m1/rtexture32.zbd"],
            plan.Where(p => ExportTarget.V1.Builds(p) && p.Path.StartsWith("m1/rtexture", StringComparison.Ordinal) && p.Pack?.Kind == TexturePackKind.Hardware).Select(p => p.Path));
        Assert.Equal(["v2"], ExportTargets.Targets(plan.Single(p => p.Path == "m2/rtexture16.zbd")));
        Assert.True(plan.Single(p => p.Path == "m2/rtexture8.zbd").FullSizeFor(ExportTarget.V1));
        Assert.Equal(["v1"], ExportTargets.Targets(plan.Single(p => p.Path == "m1/rtexture6.zbd")));
        Assert.Equal((32L << 20, true), (automatic.Pack!.BudgetBytes!.Value, automatic.Automatic));
        Assert.Equal(["m2/rtexture2.zbd", "m2/rtexture4.zbd", "m2/rtexture6.zbd", "m2/rtexture8.zbd", "m2/rtexture16.zbd"], plan.Where(p => p.Pack?.Kind == TexturePackKind.Hardware && p.Path.StartsWith("m2/", StringComparison.Ordinal)).Select(p => p.Path));
        // Every mission gets the same fixed Direct3D packs.
        Assert.Equal(plan.Where(p => p.Path.StartsWith("m2/", StringComparison.Ordinal) && p.Family == "textures").Select(p => p.Path[3..]),
            plan.Where(p => p.Path.StartsWith("m1/", StringComparison.Ordinal) && p.Family == "textures" && !p.Automatic).Select(p => p.Path[3..]));

        string sixFolder = Path.Combine(fixture.Root, "six");
        const string six = "m1/rtexture6.zbd";
        var sixReport = await SourceBuilder.ExportAsync(fixture.Project, sixFolder, [six], token: Token);
        Assert.Equal(six, Assert.Single(sixReport.Outputs).Path);
        var sixPack = FormatRegistry.Default.OpenBytes(six, await File.ReadAllBytesAsync(Path.Combine(sixFolder, six), Token), token: Token);
        var stored = sixPack.Assets.Select(a => Assert.IsType<TextureInfo>(a.Content)).ToArray();
        Assert.Contains(sixPack.Assets, a => a.Name == "large0");
        Assert.InRange(stored.Sum(t => TexturePackBuilder.StoredBytes(t.Width, t.Height, false, t.AlphaOffset > 0)), 1, 6L << 20);

        // Exported, it keeps them at full size; a pack left from an earlier export is reported, the one it writes is not.
        string destination = Path.Combine(fixture.Root, "game");
        Directory.CreateDirectory(Path.Combine(destination, "m1"));
        await File.WriteAllBytesAsync(Path.Combine(destination, "m1", "rtexture64.zbd"), [1], Token);
        var report = await SourceBuilder.ExportAsync(fixture.Project, destination, ["m1/rtexture32.zbd"], token: Token);
        Assert.Equal(0, report.Failed);
        var pack = FormatRegistry.Default.OpenBytes("rtexture32.zbd", await File.ReadAllBytesAsync(Path.Combine(destination, "m1", "rtexture32.zbd"), Token), token: Token);
        Assert.Equal((1024, 1024), pack.Assets.Where(a => a.Name.StartsWith("large", StringComparison.Ordinal)).Select(a => (TextureInfo)a.Content!).Select(t => (t.Width, t.Height)).Distinct().Single());
        Assert.Contains(report.Notes, n => n.StartsWith("m1/rtexture64.zbd", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Notes, n => n.StartsWith("m1/rtexture32.zbd", StringComparison.Ordinal));

        // Every plan counts alpha planes: fifteen graded textures need rtexture64 (45 MB).
        // So the existing files it asks to replace come from its own plan: rtexture64, left above, not the rtexture32 it no
        // longer writes. Declined, nothing is written.
        byte[] rgba = new byte[1024 * 1024 * 4];
        for (int i = 3; i < rgba.Length; i += 4) rgba[i] = 128;
        byte[] graded = PngEncoder.Encode(new(1024, 1024, rgba), Token);
        for (int i = 0; i < 15; i++) fixture.Write($"data/m1/textures/large{i}.png", graded);
        Assert.Contains(SourceBuilder.Plan(fixture.Project, token: Token), p => p.Path == "m1/rtexture64.zbd");
        List<IReadOnlyList<string>> asked = [];
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SourceBuilder.ExportAsync(fixture.Project, destination, token: Token,
            confirmReplace: (existing, _) => { asked.Add(existing); return Task.FromResult(false); }));
        Assert.Equal(["m1/rtexture64.zbd"], Assert.Single(asked));
        Assert.Equal([1], await File.ReadAllBytesAsync(Path.Combine(destination, "m1", "rtexture64.zbd"), Token));
        Assert.Empty(Directory.GetDirectories(destination, ".zstudio-*"));

        // Beyond 256 MB the plan reports reduction, including the graded textures' alpha planes.
        for (int i = 15; i < 130; i++) fixture.Write($"data/m1/textures/large{i}.png", large);
        var capped = Assert.Single(SourceBuilder.Plan(fixture.Project, token: Token), p => p.Automatic && p.Path.StartsWith("m1/", StringComparison.Ordinal));
        Assert.Equal("m1/rtexture256.zbd", capped.Path);
        Assert.False(capped.FullSizeFor(ExportTarget.V1));
        Assert.Equal("The m1 textures need 276 MB of texture memory at full size, more than the 256 MB the automatic rtexture pack may hold; rtexture256.zbd holds them reduced to fit.", Assert.Single(capped.Notes));
    }

    [Theory]
    [InlineData("RTEXTURE16.RGB.ZBD", 16L, null)]
    [InlineData("RGBATEXTURE64.ZBD", null, 64L)]
    [InlineData("rtexture8.zbd", null, null)]
    [InlineData("rgbtexture8.zbd", null, null)]
    [InlineData("rtexture08.rgb.zbd", null, null)]
    [InlineData("rtexture4294967296.rgb.zbd", null, null)]
    [InlineData("rtexture.rgb.zbd", null, null)]
    public void TrueColorBudgetUsesTheWholeTargetFilename(string name, long? v1, long? v2)
    {
        Assert.Equal(v1, BuildProfiles.RgbaTextureMegabytes(name, ExportTarget.V1));
        Assert.Equal(v2, BuildProfiles.RgbaTextureMegabytes(name, ExportTarget.V2));
        Assert.Equal(v1 ?? v2, BuildProfiles.RgbaTextureMegabytes(name));
    }

    [Fact]
    public async Task ExportsWarnAboutPacksLeftBehindThatTheGameMayLoad()
    {
        using SourceWorldFixture fixture = new();
        string destination = Path.Combine(fixture.Root, "game");
        Directory.CreateDirectory(Path.Combine(destination, "m1"));
        await File.WriteAllBytesAsync(Path.Combine(destination, "m1", "rtexture16.zbd"), [1, 2, 3], Token);
        var report = await SourceBuilder.ExportAsync(fixture.Project, destination, ["m1/rtexture4.zbd"], token: Token);
        Assert.Equal(0, report.Failed);
        Assert.Contains(report.Notes, n => n.StartsWith("m1/rtexture16.zbd", StringComparison.Ordinal));
        // A smaller stale pack can be chosen too (a 2 MB card would open rtexture2).
        await File.WriteAllBytesAsync(Path.Combine(destination, "m1", "rtexture2.zbd"), [1], Token);
        var again = await SourceBuilder.ExportAsync(fixture.Project, destination, ["m1/rtexture4.zbd"], overwrite: true, token: Token);
        Assert.Contains(again.Notes, n => n.StartsWith("m1/rtexture2.zbd", StringComparison.Ordinal));
        // Leftover software packs do not compete with either Direct3D depth.
        await File.WriteAllBytesAsync(Path.Combine(destination, "m1", "texture8.zbd"), [1], Token);
        var software = await SourceBuilder.ExportAsync(fixture.Project, destination, ["m1/rtexture4.zbd"], overwrite: true, token: Token);
        Assert.DoesNotContain(software.Notes, n => n.StartsWith("m1/texture8.zbd", StringComparison.Ordinal));
        Assert.DoesNotContain(software.Notes, n => n.StartsWith("m1/rtexture4.zbd", StringComparison.Ordinal));
        // So can a 32-bit tier an earlier export left: reRECOIL opens the largest rgbatexture<N> its texture memory allows.
        await File.WriteAllBytesAsync(Path.Combine(destination, "m1", "rgbatexture128.zbd"), [1], Token);
        var rgba = await SourceBuilder.ExportAsync(fixture.Project, destination, ["m1/rgbatexture64.zbd"], token: Token, target: ExportTarget.V2);
        Assert.Contains(rgba.Notes, n => n.StartsWith("m1/rgbatexture128.zbd", StringComparison.Ordinal));
        Assert.DoesNotContain(rgba.Notes, n => n.StartsWith("m1/rgbatexture64.zbd", StringComparison.Ordinal));
        await File.WriteAllBytesAsync(Path.Combine(destination, "m1", "rtexture16.rgb.zbd"), [1], Token);
        var v1 = await SourceBuilder.ExportAsync(fixture.Project, destination, ["m1/rtexture64.rgb.zbd"], token: Token);
        Assert.DoesNotContain(v1.Notes, n => n.StartsWith("m1/rgbatexture", StringComparison.Ordinal));
        Assert.DoesNotContain(v1.Notes, n => n.StartsWith("m1/rtexture16.rgb.zbd", StringComparison.Ordinal));
    }
}
