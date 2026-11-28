using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using zStudio.Core;
using zStudio.Core.Animation;
using zStudio.Core.Formats;
using zStudio.Core.Sources;
using zStudio.Core.Worlds;
using Xunit;

namespace zStudio.Tests;

public sealed class AnimationCompilerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void FadeUsesAnAnimationLightReferenceAndRequiresV1EngineSupport()
    {
        const string root = "data/m1/zrdr/anim.zad";
        string source = "ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( " +
            "LIGHT_STATE ( NAME ( lamp ) ) LIGHT_FADE ( NAME ( lamp ) INTENSITY_FROM ( 0.8 ) INTENSITY_TO ( 0.2 ) RUN_TIME ( 0.4 ) ) ) ) ) )";
        var files = new MemoryFiles(new() { [root] = Encoding.ASCII.GetBytes(source) });
        var compiled = AnimationCompiler.Compile(files, root, ["gate"], Token);
        var events = AnimationPackage.Read(compiled.Bytes, Token).Entries[1].Sequences[0].Events;
        Assert.Equal(43, events[1].Type);
        Assert.Equal(events[0].I32(44), events[1].I32(44));
        Assert.Equal((.8f, .2f, .4f), (events[1].F32(48), events[1].F32(52), events[1].F32(56)));
        var ex = Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, root, ["gate"], null,
            FormatRegistry.MaximumDocumentBytes, Token, format: AnimationPackage.WideFormat));
        Assert.Contains("LIGHT_FADE", ex.Message);
    }

    [Theory]
    [InlineData("ANIMATION_OFFSET", 1)]
    [InlineData("SEQUENCE_OFFSET", 2)]
    [InlineData("EVENT_OFFSET", 3)]
    public void CallbackCompilesTheSharedTimingHeaderAndIntegerEventId(string mode, int expectedMode)
    {
        string source = "ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( " +
            $"START_TIME ( EVENT_OFFSET 99 ) CALLBACK ( START_TIME ( {mode} 0.5 ) VALUE ( 25.9 ) )" + " ) ) ) )";
        var files = new MemoryFiles(new() { ["data/m1/zrdr/anim.zad"] = Encoding.ASCII.GetBytes(source) });
        var result = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], Token);
        var callback = AnimationPackage.Read(result.Bytes, Token).Entries.Single(e => e.Name == "gate").Sequences.SelectMany(s => s.Events).Single(e => e.Type == 35);
        Assert.Equal(expectedMode, callback.Bytes[1]);
        Assert.Equal(0.5f, callback.F32(8));
        Assert.Equal(25, callback.I32(12));
    }

    [Theory]
    [InlineData("REQUIRED", 0, 0)]
    [InlineData("OPTIONS", 1, 1)]
    [InlineData("OPTIONS", 2, 1)]
    public void ObjectPrerequisitesRequireActiveNodesWithoutOverwritingOtherRecordKinds(string group, int minimum, int option)
    {
        string source = "ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION ( NAME ( gate ) " +
            $"ACTIVATION_PREREQUISITE ( {group} ( MINIMUM_TO_SATISFY ( {minimum} ) " +
            "ANIMATION_LIST ( previous_animation ) OBJECT_ACTIVE_LIST ( ( single ) ( parent middle leaf ) ) ) ) ) ) )";
        var files = new MemoryFiles(new() { ["data/m1/zrdr/anim.zad"] = Encoding.ASCII.GetBytes(source) });
        var result = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate", "single", "parent", "middle", "leaf"], Token);
        var entry = AnimationPackage.Read(result.Bytes, Token).Entries.Single(e => e.Name == "gate");
        var records = entry.References[6];
        Assert.Equal(minimum, entry.Bytes[268]);
        Assert.Equal(new byte[] { 1, 2, 3, 3, 2 }, records.Select(r => r.Bytes[4]));
        Assert.All(records, r => Assert.Equal(option, r.I32(0)));
        Assert.Equal("previous_animation", records[0].Text(8, 32));
        Assert.Equal(["single", "parent", "middle", "leaf"], records.Skip(1).Select(r => r.Text(12, 28)));
        Assert.All(records.Where(r => r.Bytes[4] == 2), r => Assert.Equal(1, r.I32(8)));
        Assert.All(records.Where(r => r.Bytes[4] == 3), r => Assert.Equal(0, r.I32(8)));

        var changed = entry.Clone(Token);
        changed.References[6][1].SetInt(8, 0);
        Assert.Contains("expected state", Assert.IsType<string>(AnimationComparer.Difference(entry, changed, Token)));
        changed.References[6][1].SetInt(8, 1);
        changed.References[6][2].SetInt(8, 123); // Mode 3's unused operand is not an active-state condition.
        Assert.Null(AnimationComparer.Difference(entry, changed, Token));
    }

    [Fact]
    public void CompilationBoundsAggregateNonmatchingWildcardWork()
    {
        string definitions = "ANIMATION_DEFINITIONS ( ANIMATION_LIST ( " + string.Concat(Enumerable.Repeat("ANIMATION_DEFINITION ( NAME ( \"a******\" ) ) ", 2100)) + " ) )";
        var files = new MemoryFiles(new() { ["data/m1/zrdr/anim.zad"] = Encoding.ASCII.GetBytes(definitions) });
        string[] nodes = Enumerable.Range(0, 1000).Select(i => "b" + i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Contains("wildcard matching exceeds", Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", nodes, Token)).Message);
    }

    [Theory]
    [InlineData("EXECUTION_BY_RANGE ( 3e38 )")]
    [InlineData("SEQUENCE_DEFINITION ( NAME ( move ) OBJECT_MOTION_FROM_TO ( NAME ( gate ) TRANSLATE_FROM ( -3e38 0 0 ) TRANSLATE_TO ( 3e38 0 0 ) RUN_TIME ( 1e-30 ) ) )")]
    public void FiniteSourceValuesCannotProduceInfiniteAnimationOperands(string settings)
    {
        var files = new MemoryFiles(new() { ["data/m1/zrdr/anim.zad"] = Encoding.ASCII.GetBytes("ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION ( NAME ( gate ) " + settings + " ) ) )") });
        Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], Token));
    }

    [Fact]
    public void AuthoredAnimationDiagnosticsAreBoundedBeforePublication()
    {
        string unknown = new('x', 1_000_000);
        var files = new MemoryFiles(new() { ["data/m1/zrdr/anim.zad"] = Encoding.ASCII.GetBytes("ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION ( NAME ( gate ) " + unknown + " ( ) ) ) )") });
        var result = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], Token);
        Assert.All(result.Warnings, warning => Assert.InRange(warning.Length, 1, 1024));
        var item = new AnimationItem(unknown, ZrdText.Parse("not_a_number", Token), "source");
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.InRange(Assert.Throws<InvalidDataException>(() => item.Number()).Message.Length, 1, 1024);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 20_000);
    }

    [Fact]
    public void DefinitionSummaryKeepsEachListingAndWhatItBinds()
    {
        // A file listed twice compiles twice; a missing listed file is skipped; a definition whose root the world lacks binds nothing.
        string root = "ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION_FILE ( \"gate.zad\" ) ANIMATION_DEFINITION_FILE ( \"gate.zad\" ) ANIMATION_DEFINITION_FILE ( \"missing.zad\" ) ) )";
        string gate = "ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION ( NAME ( gate ) ANIMATION_NAME ( open_gate ) ACTIVATION ( ON_CALL ) EXECUTION_BY_RANGE ( 450.0 800.0 ) SEQUENCE_DEFINITION ( NAME ( open ) OBJECT_ACTIVE_STATE ( NAME ( gate ) STATE ( ACTIVE ) ) ) ) ANIMATION_DEFINITION ( NAME ( ghost ) ) ) )";
        var files = new MemoryFiles(new() { ["data/m1/zrdr/anim.zad"] = Encoding.ASCII.GetBytes(root), ["data/m1/zrdr/gate.zad"] = Encoding.ASCII.GetBytes(gate) });
        var evaluated = AnimationCompiler.Evaluate(files, "data/m1/zrdr/anim.zad", ["gate"], null, zStudio.Core.Formats.FormatRegistry.MaximumDocumentBytes, Token, captureSourceBindings: true);
        var summary = SourceAnimationDefinitions.Summarize(evaluated.Definitions!, evaluated.SourceBindings, evaluated.EngineRejection, Token);
        Assert.Equal(["data/m1/zrdr/anim.zad", "data/m1/zrdr/gate.zad", "data/m1/zrdr/gate.zad", "missing.zad"], summary.Listings.Select(l => l.File));
        Assert.Equal([0, 0, 1, 0], summary.Listings.Select(l => l.Occurrence));
        Assert.True(summary.Listings[3].Missing); Assert.Equal("data/m1/zrdr/anim.zad", summary.Listings[3].ListedBy);
        Assert.Equal([1, 1, 2, 2], summary.Definitions.Select(d => d.Listing));
        Assert.Equal(["open_gate", "ghost", "open_gate", "ghost"], summary.Definitions.Select(d => d.Name));
        // Each listing of gate produced its own entry; ghost binds to nothing in this world.
        Assert.Single(summary.Definitions[0].Entries); Assert.Single(summary.Definitions[2].Entries);
        Assert.NotEqual(summary.Definitions[0].Entries[0], summary.Definitions[2].Entries[0]);
        Assert.Empty(summary.Definitions[1].Entries);
        Assert.Equal("ON_CALL", summary.Definitions[0].Activation);
        Assert.Equal(1, summary.Definitions[0].SequenceCount); Assert.Equal(1, summary.Definitions[0].Sequences[0].Events);
        Assert.True(summary.BindingKnown);
        Assert.Equal("By range · less than 450 from the attach node", summary.Definitions[0].Execution);
        var native = AnimationCompiler.Evaluate(files, "data/m1/zrdr/anim.zad", ["gate"], null, zStudio.Core.Formats.FormatRegistry.MaximumDocumentBytes, Token, captureSourceBindings: true, game: GameVariant.MechWarrior3);
        var nativeSummary = SourceAnimationDefinitions.Summarize(native.Definitions!, native.SourceBindings, native.EngineRejection, Token, GameVariant.MechWarrior3);
        Assert.Equal("By range · at least 450 and less than 800 from the attach node", nativeSummary.Definitions[0].Execution);
    }

    private sealed class MemoryFiles(Dictionary<string, byte[]> files) : IProjectFiles
    {
        public Dictionary<string, byte[]> Files { get; } = files;
        public bool Exists(string relative) => Files.ContainsKey(relative);
        public byte[] Read(string relative, CancellationToken token) => Read(relative, token, ProjectReadLimits.Document);
        public byte[] Read(string relative, CancellationToken token, ProjectReadLimits limits) { token.ThrowIfCancellationRequested(); byte[] bytes = Files[relative]; limits.Validate(bytes); return bytes; }
    }

    private const string Root = """
        (
          ANIMATION_DEFINITIONS (
            GRAVITY ( -9.8 )
            ANIMATION_PATH ( "..\\data\\m1\\zrdr\\envmodels" )
            ANIMATION_LIST (
              ANIMATION_DEFINITION_FILE ( gate.zad )
              ANIMATION_DEFINITION_FILE ( "..\\data\\m1\\zrdr\\missing.zad" )
            )
          )
        )
        """;

    private const string Gate = """
        (
          ANIMATION_DEFINITIONS (
            ANIMATION_LIST (
              ANIMATION_DEFINITION (
                NAME ( gate )
                ANIMATION_NAME ( open_gate )
                ACTIVATION ( ON_CALL )
                HEALTH ( 6.0 )
                RESET_TIME ( -1.0 )
                EXECUTION_BY_RANGE ( 9 )
                SAVE_LOG ( OFF )
                RESET_STATE (
                  OBJECT_ACTIVE_STATE ( NAME ( door ) STATE ( ACTIVE ) )
                )
                SEQUENCE_DEFINITION (
                  NAME ( swing )
                  OBJECT_MOTION_FROM_TO ( NAME ( door ) ROTATE_FROM ( 0.0 0.0 0.0 ) ROTATE_TO ( 0.0 90.0 0.0 ) RUN_TIME ( 2.0 ) )
                  SOUND ( NAME ( snd_gate ) START_TIME ( EVENT_OFFSET 0.5 ) AT_NODE ( door 0.0 1.0 0.0 ) )
                  CALL_ANIMATION ( NAME ( sparks ) AT_NODE ( door ) WAIT_FOR_COMPLETION () )
                  IF ( PLAYER_RANGE ( 15.0 ) )
                  CALLBACK ( VALUE ( 912 ) )
                  ENDIF ()
                )
                SEQUENCE_DEFINITION (
                  NAME ( fly )
                  ACTIVATION ( ON_CALL )
                  OBJECT_MOTION ( NAME ( door ) GRAVITY ( DEFAULT ) TRANSLATION ( 0 75 20 0 ) XYZ_ROTATION ( 90.0 0.0 0.0 ) RUN_TIME ( 1.0 ) )
                  OBJECT_MOTION_SI_SCRIPT ( NAME ( door ) SCRIPT_FRAME_RATE ( 10.0 ) SCRIPT_FILENAME ( gate.zan ) )
                  LOOP ( LOOP_COUNT ( -1 ) )
                )
              )
              ANIMATION_DEFINITION (
                NAME ( "lamp*" )
                ANIMATION_NAME ( "blink*" )
                ACTIVATION ( ON_STARTUP )
                SEQUENCE_DEFINITION ( NAME ( on ) OBJECT_ACTIVE_STATE ( NAME ( "lamp*" ) STATE ( INACTIVE ) ) )
              )
              ANIMATION_DEFINITION (
                NAME ( turret_a turret_b )
                ANIMATION_NAME ( destroy_turret )
                SEQUENCE_DEFINITION ( NAME ( boom ) OBJECT_ACTIVE_STATE ( NAME ( healthy ) STATE ( INACTIVE ) ) )
              )
              ANIMATION_DEFINITION (
                NAME ( absent )
                SEQUENCE_DEFINITION ( NAME ( never ) CALLBACK ( VALUE ( 1 ) ) )
              )
            )
          )
        )
        """;

    private const string Script = """
        OBJECT door
        FRAME 0 POSITION 0 0 0 ROTATION 1 0 0 0
        FRAME 5 POSITION 1 0 0
        FRAME 3 POSITION 2 0 0
        FRAME 10
        """;

    private static readonly string[] World = ["world1", "gate", "door", "lamp1", "lamp2", "turret_b", "healthy"];

    private static MemoryFiles Project() => new(new(StringComparer.Ordinal)
    {
        ["data/m1/zrdr/anim.zad"] = Encoding.ASCII.GetBytes(Root),
        ["data/m1/zrdr/envmodels/gate.zad"] = Encoding.ASCII.GetBytes(Gate),
        ["data/m1/zrdr/envmodels/gate.zan"] = Encoding.ASCII.GetBytes(Script),
    });

    [Fact]
    public void DefinitionsCompileAsTheOriginalToolDid()
    {
        var result = AnimationCompiler.Compile(Project(), "data/m1/zrdr/anim.zad", World, Token);
        var evaluated = AnimationCompiler.Evaluate(Project(), "data/m1/zrdr/anim.zad", World, token: Token).Package;
        // Source previews hand this package directly to current-package verification (including VTOL edits),
        // so derived count/sequence headers must already agree without writing and reparsing an archive.
        Assert.Equal(result.Package.Entries.Count, evaluated.Entries.Count);
        for (int i = 0; i < evaluated.Entries.Count; i++)
        {
            Assert.Null(AnimationComparer.Difference(result.Package.Entries[i], evaluated.Entries[i], Token));
            Assert.Equal(result.Package.Entries[i].Bytes, evaluated.Entries[i].Bytes);
            foreach (var pair in result.Package.Entries[i].AllSequences.Zip(evaluated.Entries[i].AllSequences))
                Assert.Equal(pair.First.Bytes, pair.Second.Bytes);
            Assert.Equal(-1, evaluated.Entries[i].SourceOffset);
        }
        Assert.Equal(result.Bytes, AnimationWriter.Write(evaluated, Token));
        // A missing definition file is skipped with a warning; a definition whose root the world lacks has no entry.
        Assert.Contains(result.Warnings, w => w.Contains("missing.zad"));
        var entries = result.Package.Entries;
        Assert.Equal(["", "open_gate", "blink1", "blink2", "destroy_turret"], entries.Select(e => e.Name));
        // Several roots bind to the first one the world has; a pattern expands to every match, digits carried over.
        Assert.Equal("turret_b", entries[4].RootName);
        Assert.Equal(["lamp1", "lamp2"], entries.Skip(2).Take(2).Select(e => e.RootName));
        Assert.Equal("lamp2", entries[3].References[1][1].Text(0, 36));

        var gate = entries[1];
        Assert.Equal("gate", gate.RootName); Assert.Equal("gate", gate.AttachName);
        Assert.Equal(0x20u | 0x02 | 0x1000 | 0x10, gate.U32(148)); // single reset time, range, no save log, callback
        Assert.Equal(3, gate.Bytes[153]); Assert.Equal(81f, gate.F32(160)); Assert.Equal(-1f, gate.F32(164)); Assert.Equal(6f, gate.F32(172));
        // The countdown the game starts from is the health as well; at 0 a hit-activated entry would trigger on its first hit.
        Assert.Equal(6f, gate.F32(176));
        Assert.Equal("RESET_SEQUENCE", gate.Primary.Name);
        Assert.Equal(["swing", "fly"], gate.Sequences.Select(s => s.Name));
        Assert.Equal(3, gate.Sequences[1].Bytes[32]);
        // Tables: tracked nodes and node references in first-use order after a blank; samples; a waited-for child.
        Assert.Equal(["", "door"], gate.References[0].Select(r => r.Text(0, 36)));
        Assert.Equal(["", "door"], gate.References[1].Select(r => r.Text(0, 36)));
        Assert.Equal(["", "snd_gate"], gate.References[4].Select(r => r.Text(0, 32)));
        Assert.Equal("sparks", gate.References[7].Single().Text(0, 32));

        var swing = gate.Sequences[0].Events;
        Assert.Equal([11, 1, 24, 31, 35, 34], swing.Select(e => (int)e.Type));
        Assert.Equal(2u, swing[0].U32(12)); Assert.Equal((float)(Math.PI / 2), swing[0].F32(84)); Assert.Equal((float)(Math.PI / 2 / 2), swing[0].F32(96));
        Assert.Equal(3, swing[1].StartMode); Assert.Equal(0.5f, swing[1].Threshold); Assert.Equal(1, swing[1].I16(14)); Assert.Equal(new Vector3(0, 1, 0), swing[1].Vector(16));
        Assert.Equal(1 | 0x10, swing[2].I16(46)); Assert.Equal(0, swing[2].I16(50));
        Assert.Equal(2u, swing[3].U32(12)); Assert.Equal(225f, swing[3].F32(20));

        var fly = gate.Sequences[1].Events;
        // Launch: linear pitch (75° is 5/6 up), the rest along −Z; velocity = direction × speed in single precision.
        Assert.Equal(0x1u | 0x4 | 0x20 | 0x400, fly[0].U32(12)); Assert.Equal(-9.8f, fly[0].F32(24));
        Assert.Equal(AnimationCompiler.LaunchDirection(0, 75), fly[0].Vector(112));
        Assert.Equal(AnimationCompiler.LaunchDirection(0, 75) * 20, fly[0].Vector(64));
        Assert.Equal(0.8333333f, fly[0].F32(116), 6);
        // Keyframes from the script: frame × single-precision frame length, a reversed segment kept as authored.
        var frames = fly[1].Keyframes(Token);
        Assert.Equal([(0f, 0.5f), (0.5f, 0.3f), (0.3f, 1f)], frames.Select(f => (f.Start, f.End)));
        Assert.Equal(3, fly[1].I32(16));
        Assert.Equal(new Vector3(2, 0, 0), frames[0].Vector(frames[0].ChannelOffset(0) + 16)); // reaches frame 5's position in half a second
        Assert.Equal(65535, fly[2].I32(16));
    }

    [Fact]
    public void CompiledEntriesDecompileToDefinitionsThatCompileTheSame()
    {
        var files = Project();
        var package = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", World, Token).Package;
        // Rewrite every definition from its compiled entry and compile again.
        var gate = package.Entries[1];
        var items = AnimationDecompiler.Definition(gate, _ => ("gate.zan", 10f), Token);
        var tree = AnimationDefinitionSet.ReplaceDefinition(AnimationDefinitionSet.Read(files, "data/m1/zrdr/envmodels/gate.zad", Token), 0, items, Token);
        files.Files["data/m1/zrdr/envmodels/gate.zad"] = Encoding.ASCII.GetBytes(ZrdText.Write(tree, Token));
        var again = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", World, Token).Package;
        Assert.Equal(package.Entries.Count, again.Entries.Count);
        for (int i = 1; i < package.Entries.Count; i++) Assert.Null(AnimationComparer.Difference(package.Entries[i], again.Entries[i], Token));
    }

    [Fact]
    public void ScriptsRoundTripAndRefuseBadInput()
    {
        var tracks = AnimationScript.Parse(Encoding.ASCII.GetBytes(Script), "gate.zan", TestContext.Current.CancellationToken);
        var frames = AnimationScript.Compile(AnimationScript.Track(tracks, "door")!, 10, "gate.zan", TestContext.Current.CancellationToken);
        string text = AnimationScript.Decompile(frames, 10, Token)!;
        var reparsed = AnimationScript.Parse(Encoding.ASCII.GetBytes(AnimationScript.Write([("door", text)], TestContext.Current.CancellationToken)), "again.zan", TestContext.Current.CancellationToken);
        var again = AnimationScript.Compile(AnimationScript.Track(reparsed, "door")!, 10, "again.zan", TestContext.Current.CancellationToken);
        Assert.Equal(frames.Select(f => Convert.ToHexString(f.Bytes)), again.Select(f => Convert.ToHexString(f.Bytes)));
        // Times off the frame grid cannot be a script.
        Assert.Null(AnimationScript.Decompile(frames, 7, Token));
        Assert.Null(AnimationScript.Track(tracks, "other"));
        Assert.Throws<InvalidDataException>(() => AnimationScript.Parse("FRAME 0 POSITION 1 2\nFRAME 1"u8, "bad.zan", TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => AnimationScript.Parse("FRAME 0 VELOCITY 1 2 3\nFRAME 1"u8, "bad.zan", TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => AnimationScript.Parse("OBJECT a\nFRAME 0 POSITION 0 0 0\nOBJECT a\nFRAME 0 POSITION 0 0 0\nFRAME 1"u8, "bad.zan", TestContext.Current.CancellationToken));
    }

    private sealed class CountingFiles(Dictionary<string, byte[]> files) : IProjectFiles
    {
        public Dictionary<string, int> Reads { get; } = new(StringComparer.Ordinal);
        public bool Exists(string relative) => files.ContainsKey(relative);
        public byte[] Read(string relative, CancellationToken token) => Read(relative, token, ProjectReadLimits.Document);
        public byte[] Read(string relative, CancellationToken token, ProjectReadLimits limits) { token.ThrowIfCancellationRequested(); Reads[relative] = Reads.GetValueOrDefault(relative) + 1; byte[] bytes = files[relative]; limits.Validate(bytes); return bytes; }
    }
    private static Dictionary<string, byte[]> Definitions(string definitions, params (string Path, string Text)[] more)
    {
        Dictionary<string, byte[]> files = new(StringComparer.Ordinal)
        {
            ["data/m1/zrdr/anim.zad"] = "( ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION_FILE ( defs.zad ) ) ) )"u8.ToArray(),
            ["data/m1/zrdr/defs.zad"] = Encoding.Latin1.GetBytes($"( ANIMATION_DEFINITIONS ( ANIMATION_LIST ( {definitions} ) ) )"),
        };
        foreach (var (path, text) in more) files[path] = Encoding.Latin1.GetBytes(text);
        return files;
    }

    [Fact]
    public void EffectsTheGameCannotFindAreReported()
    {
        // LoadZbd (retail 0x45F899) rejects the whole file when FindTemplateIndexByName, an exact comparison with the
        // NAME of each effects.zrd entry, finds no template.
        var files = new MemoryFiles(Definitions("ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) EFFECT ( NAME ( smoke1 ) ) EFFECT ( NAME ( Smoke2 ) ) ) )"));
        var effects = AnimationCompiler.EffectNames(ZrdText.Parse("( EFFECTS ( ( smoke1.flt NAME ( smoke1 ) SPEED ( 3.0 ) MAPS ( a.tif ) ) ( smoke2.flt NAME ( smoke2 ) ) ) )"u8.ToArray(), Token)).ToArray();
        Assert.Equal(["smoke1", "smoke2"], effects);
        var result = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], effects, Token);
        Assert.Single(result.Warnings, w => w.Contains("Smoke2") && w.Contains("rejects"));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("smoke1"));
        // Without effects.zrd nothing can be checked.
        Assert.DoesNotContain(AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], Token).Warnings, w => w.Contains("Smoke2"));
    }

    [Theory]
    [InlineData("EXECUTION_PRIORITY ( 300 )", "EXECUTION_PRIORITY")]
    [InlineData("EXECUTION_PRIORITY ( -1 )", "EXECUTION_PRIORITY")]
    [InlineData("ACTIVATION_PREREQUISITE ( MINIMUM_TO_SATISFY ( 256 ) ANIMATION_LIST ( a ) )", "MINIMUM_TO_SATISFY")]
    [InlineData("SEQUENCE_DEFINITION ( NAME ( s ) LOOP ( LOOP_COUNT ( 70000 ) ) )", "LOOP_COUNT")]
    public void ValuesOutsideTheirStoredRangeAreReportedWhereTheyAre(string setting, string keyword)
    {
        var files = new MemoryFiles(Definitions($"ANIMATION_DEFINITION ( NAME ( gate ) {setting} )"));
        var error = Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], Token));
        Assert.Contains("defs.zad", error.Message); Assert.Contains(keyword, error.Message);
    }

    [Fact]
    public void ReferenceTablesStopAtTheirCountByte()
    {
        string sounds = string.Concat(Enumerable.Range(0, 300).Select(i => $"SOUND ( NAME ( s{i} ) ) "));
        var files = new MemoryFiles(Definitions($"ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) {sounds}) )"));
        var error = Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], Token));
        Assert.Contains("254", error.Message);
    }

    [Fact]
    public void EntryCountStaysWithinTheEnginesSignedCount()
    {
        // LoadZbd sign-extends the 16-bit entry count (retail 0x45F18C movsx); 32,768 entries would allocate a negative size.
        Assert.Equal(short.MaxValue, AnimationCompiler.MaximumEntries);
        string[] world = Enumerable.Range(0, 32_768).Select(i => $"n{i:D5}").ToArray();
        var files = new MemoryFiles(Definitions("ANIMATION_DEFINITION ( NAME ( \"n*****\" ) )"));
        var error = Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token));
        Assert.Contains("32767", error.Message.Replace(",", ""));
        // Format 200 counts the entries in 32 bits.
        var wide = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, null, FormatRegistry.MaximumDocumentBytes, Token, format: AnimationPackage.WideFormat);
        Assert.Equal(32_769, AnimationPackage.Read(wide.Bytes, Token).Entries.Count);
        // The writer holds format 28 to the compiler's limit.
        var narrow = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world[..2], Token).Package;
        while (narrow.Entries.Count <= AnimationCompiler.MaximumEntries) narrow.Entries.Add(narrow.Entries[1]);
        Assert.Contains("32,767", Assert.Throws<InvalidDataException>(() => AnimationWriter.Write(narrow, Token)).Message);
    }

    private const string TwinDefinitions = "ANIMATION_DEFINITION ( NAME ( gate ) ACTIVATION ( ON_CALL ) " +
        "ACTIVATION_PREREQUISITE ( OPTIONS ( MINIMUM_TO_SATISFY ( 1 ) ANIMATION_LIST ( lift ) OBJECT_ACTIVE_LIST ( ( door leaf ) ) ) ) " +
        "RESET_STATE ( OBJECT_ACTIVE_STATE ( NAME ( door ) STATE ( ACTIVE ) ) ) " +
        "SEQUENCE_DEFINITION ( NAME ( open ) SOUND ( NAME ( creak ) AT_NODE ( door ) ) OBJECT_TRANSLATE_STATE ( NAME ( door ) STATE ( 0 1 0 ) ) " +
        "LIGHT_STATE ( NAME ( lamp ) ACTIVE_STATE ( ACTIVE ) ) CALL_ANIMATION ( NAME ( lift ) LOCAL_NAME ( lift1 ) ) EFFECT ( NAME ( spark ) AT_NODE ( door ) ) ) " +
        "SEQUENCE_DEFINITION ( NAME ( close ) OBJECT_ROTATE_STATE ( NAME ( door ) STATE ( 0 90 0 ) ) STOP_SEQUENCE ( NAME ( open ) ) ) ) " +
        "ANIMATION_DEFINITION ( NAME ( lift ) SEQUENCE_DEFINITION ( NAME ( up ) OBJECT_SCALE_STATE ( NAME ( leaf ) STATE ( 1 2 1 ) ) ) )";

    // Data integrity: format 28 must stay what Recoil and reRECOIL v1 read, and format 200 must be its exact twin, so that
    // reRECOIL v2's decoder comparison of the two exports carries over (docs/zbd-v200.md).
    [Fact]
    public void Format200IsTheFormat28FileWithItsCountsWidened()
    {
        var files = new MemoryFiles(Definitions(TwinDefinitions));
        string[] world = ["gate", "lift", "door", "leaf"];
        var narrow = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token);
        var wide = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, null, FormatRegistry.MaximumDocumentBytes, Token, format: AnimationPackage.WideFormat);
        // The format-28 file of these definitions as zStudio 0.10.2 compiled it.
        Assert.Equal("9818C4233B7385F28D5CC2255DED66A56B33660227B2A0C6F1DD18052ACEB1CC", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(narrow.Bytes)));
        Assert.Equal((28u, 200u), (narrow.Package.Format, wide.Package.Format));
        // The twin, made here by widening the format-28 file's counts in their places.
        var read = AnimationPackage.Read(narrow.Bytes, Token);
        using MemoryStream twin = new();
        byte[] prefix = (byte[])read.Prefix.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(4), 200);
        Assert.Equal(0, BinaryPrimitives.ReadInt16LittleEndian(prefix.AsSpan(prefix.Length - 60 + 8))); // unused8, which format 200 does not keep
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(prefix.Length - 60 + 8), read.Entries.Count);
        twin.Write(prefix);
        foreach (var entry in read.Entries)
        {
            var bytes = narrow.Bytes.AsSpan((int)entry.SourceOffset, (int)entry.SourceLength);
            twin.Write(bytes[..260]);
            for (int lane = 0; lane < 10; lane++) { byte[] count = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(count, bytes[260 + lane]); twin.Write(count); }
            Assert.Equal(0, bytes[270] | bytes[271]); // pad270, which format 200 does not keep
            twin.Write(bytes[272..]);
        }
        Assert.Equal(twin.ToArray(), wide.Bytes);
        var reread = AnimationPackage.Read(wide.Bytes, Token);
        Assert.All(read.Entries.Zip(reread.Entries), pair => Assert.Null(AnimationComparer.Difference(pair.First, pair.Second, Token)));
        Assert.Equal(1, reread.Entries.Single(e => e.Name == "gate").MinimumToSatisfy);
        Assert.Equal(wide.Bytes, AnimationWriter.Write(reread, Token));
    }

    // Lifted limits: format 200 holds the sequences, references and MINIMUM_TO_SATISFY that format 28's byte counts cap,
    // up to the 16-bit fields with which events name sequences and references.
    [Fact]
    public void Format200HoldsWhatFormat28Refuses()
    {
        string sounds = string.Concat(Enumerable.Range(0, 300).Select(i => $"SOUND ( NAME ( x{i} ) ) "));
        string sequences = string.Concat(Enumerable.Range(1, 299).Select(i => $"SEQUENCE_DEFINITION ( NAME ( s{i} ) ) "));
        var files = new MemoryFiles(Definitions("ANIMATION_DEFINITION ( NAME ( gate ) ACTIVATION_PREREQUISITE ( OPTIONS ( MINIMUM_TO_SATISFY ( 300 ) ANIMATION_LIST ( a ) ) ) " +
            $"SEQUENCE_DEFINITION ( NAME ( s0 ) {sounds}) {sequences})"));
        Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], Token));
        var entry = AnimationPackage.Read(AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], null, FormatRegistry.MaximumDocumentBytes, Token, format: AnimationPackage.WideFormat).Bytes, Token).Entries.Single(e => e.Name == "gate");
        Assert.Equal((300, 301, 300), (entry.Sequences.Count, entry.References[4].Count, entry.MinimumToSatisfy));

        // An event names a sample in 16 bits, and event 10 a sequence: past 32,767 the compiler refuses.
        sounds = string.Concat(Enumerable.Range(0, 32_768).Select(i => $"SOUND ( NAME ( x{i} ) ) "));
        files = new MemoryFiles(Definitions($"ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) {sounds}) )"));
        Assert.Contains("sample at index 32,768", Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], null, FormatRegistry.MaximumDocumentBytes, Token, format: AnimationPackage.WideFormat)).Message);
        sequences = string.Concat(Enumerable.Range(0, 32_768).Select(i => $"SEQUENCE_DEFINITION ( NAME ( s{i} ) ) "));
        files = new MemoryFiles(Definitions($"ANIMATION_DEFINITION ( NAME ( gate ) {sequences})"));
        Assert.Contains("32,767 sequences", Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], null, FormatRegistry.MaximumDocumentBytes, Token, format: AnimationPackage.WideFormat)).Message);
    }

    [Fact]
    public void ChannelsWithoutRatesReachTheNextKeyListingThem()
    {
        // A key repeated at one frame is a cut: its zero-length segment holds its value, and the engine samples it at time 0.
        var tracks = AnimationScript.Parse("FRAME 0 POSITION 0 0 0 ROTATION 1 0 0 0\nFRAME 0 POSITION 5 5 5 ROTATION 0 1 0 0\nFRAME 10 POSITION 5 5 5\nFRAME 20"u8, "cut.zan", TestContext.Current.CancellationToken);
        var frames = AnimationScript.Compile(AnimationScript.Track(tracks, "any")!, 10, "cut.zan", TestContext.Current.CancellationToken);
        Assert.Equal(Vector3.Zero, frames[0].Vector(frames[0].ChannelOffset(0) + 16));
        Assert.Equal(Vector3.Zero, frames[0].Vector(frames[0].ChannelOffset(1) + 16));
        Assert.All(frames, f => f.Validate());
        _ = new AnimationEvent(new byte[32] { 12, 1, 0, 0, 32, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }).WithKeyframes(frames);

        // A key that omits a moving channel carries it on from where it has got to: the engine holds a channel a segment
        // does not key, so otherwise it would stall at frame 5 and jump at frame 10.
        tracks = AnimationScript.Parse("FRAME 0 POSITION 0 0 0 ROTATION 1 0 0 0\nFRAME 5 SCALE 2 2 2\nFRAME 10 POSITION 10 0 0 ROTATION 0.92388 0 0.38268 0\nFRAME 15"u8, "glide.zan", Token);
        frames = AnimationScript.Compile(AnimationScript.Track(tracks, "any")!, 10, "glide.zan", Token);
        Assert.Equal(7, frames[1].Flags);
        int p = frames[1].ChannelOffset(0), r = frames[1].ChannelOffset(1);
        Assert.Equal(new Vector3(5, 0, 0), frames[1].Vector(p)); Assert.Equal(new Vector3(10, 0, 0), frames[1].Vector(p + 16));
        var spin = frames[0].Vector(frames[0].ChannelOffset(1) + 16);
        Assert.Equal(spin, frames[1].Vector(r + 16));
        var reached = Quaternion.Multiply(AnimationMath.FromRotationVector(spin * 0.5f), Quaternion.Identity);
        Assert.InRange((AnimationMath.ReadQuaternion(frames[1], r) - reached).Length(), 0, 1e-6f);
    }

    [Fact]
    public void ScriptsRefuseRotationsThatAreNotQuaternions()
    {
        var error = Assert.Throws<InvalidDataException>(() => AnimationScript.Parse("FRAME 0 ROTATION 0 0 0 0\nFRAME 1"u8, "zero.zan", TestContext.Current.CancellationToken));
        Assert.Contains("line 1", error.Message); Assert.Contains("ROTATION", error.Message);
    }

    [Fact]
    public void RepeatedDefinitionFilesAreBounded()
    {
        // Each file lists the next twice: 2^14 reads of files that define nothing.
        Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
        string List(string next) => $"( ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION_FILE ( {next} ) ANIMATION_DEFINITION_FILE ( {next} ) ) ) )";
        files["data/m1/zrdr/anim.zad"] = Encoding.ASCII.GetBytes(List("f1.zad"));
        for (int i = 1; i < 14; i++) files[$"data/m1/zrdr/f{i}.zad"] = Encoding.ASCII.GetBytes(List($"f{i + 1}.zad"));
        files["data/m1/zrdr/f14.zad"] = "( ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ) ) )"u8.ToArray();
        CountingFiles counting = new(files);
        var error = Assert.Throws<InvalidDataException>(() => AnimationDefinitionSet.Load(counting, "data/m1/zrdr/anim.zad", Token));
        Assert.Contains("definition files", error.Message);
        Assert.True(counting.Reads.Values.Sum() <= AnimationDefinitionSet.MaximumFileReads);
    }

    [Fact]
    public void ScriptsAreReadOnceAndOutputIsBounded()
    {
        string events = string.Concat(Enumerable.Range(0, 40).Select(_ => "OBJECT_MOTION_SI_SCRIPT ( NAME ( door ) SCRIPT_FRAME_RATE ( 10.0 ) SCRIPT_FILENAME ( gate.zan ) ) "));
        string keys = string.Concat(Enumerable.Range(0, 200).Select(i => $"FRAME {i} POSITION {i} 0 0\n")) + "FRAME 200\n";
        CountingFiles files = new(Definitions($"ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) {events}) )", ("data/m1/zrdr/gate.zan", "OBJECT door\n" + keys)));
        var result = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate", "door"], null, 1 << 20, Token);
        Assert.Equal(40, result.Package.Entries[1].Sequences[0].Events.Count);
        Assert.Equal(1, files.Reads["data/m1/zrdr/gate.zan"]);
        // Forty 200-key streams are about 320 KiB: a smaller budget refuses the output instead of growing without bound.
        var error = Assert.Throws<InvalidDataException>(() => AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate", "door"], null, 64 * 1024, Token));
        Assert.Contains("larger than", error.Message);
    }

    [Fact]
    public void ReconstructionSkipsTracksAScriptCannotNameAndKeepsLatin1Names()
    {
        const string Latin = "tür";
        var files = new MemoryFiles(Definitions(
            $"ANIMATION_DEFINITION ( NAME ( \"my door\" ) SEQUENCE_DEFINITION ( NAME ( s ) OBJECT_MOTION_SI_SCRIPT ( NAME ( \"my door\" ) SCRIPT_FILENAME ( loose.zan ) ) ) ) " +
            $"ANIMATION_DEFINITION ( NAME ( \"{Latin}\" ) SEQUENCE_DEFINITION ( NAME ( s ) OBJECT_MOTION_SI_SCRIPT ( NAME ( \"{Latin}\" ) SCRIPT_FILENAME ( named.zan ) ) ) )",
            ("data/m1/zrdr/loose.zan", "FRAME 0 POSITION 0 0 0\nFRAME 5\n"), ("data/m1/zrdr/named.zan", $"OBJECT {Latin}\nFRAME 0 POSITION 1 0 0\nFRAME 5\n")));
        string[] world = ["my door", Latin];
        var package = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token).Package;
        List<string> notes = [];
        var outputs = AnimationSources.Reconstruct([new(1, package, [], world)], files, notes, Token);
        Assert.Contains(notes, n => n.Contains("my door"));
        var named = outputs.Single(o => o.Path == "data/m1/zrdr/named.zan");
        Assert.NotNull(AnimationScript.Track(AnimationScript.Parse(named.Bytes, named.Path, TestContext.Current.CancellationToken), Latin));
    }

    private const string Swing = """
        SI Animation Script
        FRAMES: 3
        OBJECTS: 2
        Frame: 1
        Object: door
        Scaling:     1.000000 1.000000 1.000000
        Rotation:    0.000000 0.000000 0.000000
        Translation: 0.000000 0.000000 0.000000
        Object: lamp
        Scaling:     1.000000 1.000000 1.000000
        Rotation:    0.000000 0.000000 0.000000
        Translation: 2.000000 0.000000 0.000000
        Frame: 11
        Object: door
        Scaling:     1.000000 1.000000 1.000000
        Rotation:    0.000000 0.785398 0.000000
        Translation: 0.000000 0.250000 0.000000
        Object: lamp
        Scaling:     1.000000 1.000000 1.000000
        Rotation:    0.000000 0.000000 0.000000
        Translation: 2.000000 0.000000 0.000000
        Frame: 21
        Object: door
        Scaling:     1.000000 1.000000 1.000000
        Rotation:    0.000000 1.570796 0.000000
        Translation: 0.000000 0.500000 0.000000
        Object: lamp
        Scaling:     1.000000 1.000000 1.000000
        Rotation:    0.000000 0.000000 0.500000
        Translation: 2.000000 1.000000 0.000000
        """;

    [Fact]
    public void ReconstructionWritesTheOriginalScriptsAndTheyRebuildTheSameAnimation()
    {
        const string Definition = "ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) " +
            "OBJECT_MOTION_SI_SCRIPT ( NAME ( door ) SCRIPT_FRAME_RATE ( 10.0 ) SCRIPT_FILENAME ( swing.zan ) ) " +
            "OBJECT_MOTION_SI_SCRIPT ( NAME ( lamp ) SCRIPT_FRAME_RATE ( 10.0 ) SCRIPT_FILENAME ( swing.zan ) ) ) )";
        var files = new MemoryFiles(Definitions(Definition, ("data/m1/zrdr/swing.zan", Swing)));
        string[] world = ["gate", "door", "lamp"];
        var package = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token).Package;
        // The lamp holds while the door swings: its middle segment would be empty, but a two-segment track's segments
        // are its first and last, which carry every channel.
        Assert.Equal([7, 7], package.Entries[1].Sequences[0].Events[1].Keyframes(Token).Select(f => f.Flags));
        // Reconstructing writes the script back in the original layout, with the DKit version of its recorded date.
        files.Files.Remove("data/m1/zrdr/swing.zan");
        List<string> notes = [];
        var outputs = AnimationSources.Reconstruct([new(1, package, [("..\\data\\m1\\zrdr\\swing.zan", 900_000_000u)], world)], files, notes, Token);
        Assert.Empty(notes);
        var swing = outputs.Single(o => o.Path == "data/m1/zrdr/swing.zan");
        string text = Encoding.Latin1.GetString(swing.Bytes);
        Assert.StartsWith("SI Animation Script\r\nFRAMES: 3\r\nOBJECTS: 2\r\nWarning, file version 3.71 is later than DKit release version 3\r\n", text);
        Assert.Contains("Rotation:    0.000000 1.570796 0.000000", text);
        // The written script rebuilds the same animation.
        files.Files["data/m1/zrdr/swing.zan"] = swing.Bytes;
        var rebuilt = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token).Package;
        Assert.Null(AnimationComparer.Difference(package.Entries[1], rebuilt.Entries[1], Token));
    }

    [Fact]
    public void KeyframesNoScriptReproducesStayInTheKeyframeFormat()
    {
        // A first segment that moves only the position cannot come from an SI script (its first segment moves everything).
        var files = new MemoryFiles(Definitions(
            "ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) OBJECT_MOTION_SI_SCRIPT ( NAME ( door ) SCRIPT_FILENAME ( slide.zan ) ) ) )",
            ("data/m1/zrdr/slide.zan", "OBJECT door\nFRAME 0 POSITION 0 0 0\nFRAME 5\n")));
        string[] world = ["gate", "door"];
        var package = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token).Package;
        Assert.Contains("memory limit", Assert.Throws<IOException>(() => AnimationSources.Reconstruct([new(1, package, [], world)], files, [], Token, maximumRetainedBytes: 1)).Message);
        List<string> notes = [];
        var outputs = AnimationSources.Reconstruct([new(1, package, [], world)], files, notes, Token);
        Assert.Contains(notes, n => n.StartsWith("data/m1/zrdr/slide.zan: the keyframes have no SI Animation Script") && n.EndsWith("written in zStudio's keyframe format."));
        var slide = outputs.Single(o => o.Path == "data/m1/zrdr/slide.zan");
        Assert.False(SiAnimationScript.Recognize(slide.Bytes, TestContext.Current.CancellationToken));
        Assert.NotNull(AnimationScript.Track(AnimationScript.Parse(slide.Bytes, slide.Path, TestContext.Current.CancellationToken), "door"));
    }

    [Fact]
    public void ScriptsOfFilesWithoutStampsHoldOnlyTheirFrames()
    {
        // zStudio's exports carry no stamps: their scripts are reconstructed without the exporter's DKit messages.
        const string Definition = "ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) " +
            "OBJECT_MOTION_SI_SCRIPT ( NAME ( door ) SCRIPT_FRAME_RATE ( 10.0 ) SCRIPT_FILENAME ( swing.zan ) ) " +
            "OBJECT_MOTION_SI_SCRIPT ( NAME ( lamp ) SCRIPT_FRAME_RATE ( 10.0 ) SCRIPT_FILENAME ( swing.zan ) ) ) )";
        var files = new MemoryFiles(Definitions(Definition, ("data/m1/zrdr/swing.zan", Swing)));
        string[] world = ["gate", "door", "lamp"];
        var package = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token).Package;
        List<string> notes = [];
        var outputs = AnimationSources.Reconstruct([new(1, package, [], world)], files, notes, Token);
        Assert.Empty(notes);
        string text = Encoding.Latin1.GetString(outputs.Single(o => o.Path == "data/m1/zrdr/swing.zan").Bytes);
        Assert.StartsWith("SI Animation Script\r\nFRAMES: 3\r\nOBJECTS: 2\r\nFrame: 1\r\nObject: door\r\n", text);
        Assert.DoesNotContain("Warning", text);
        Assert.DoesNotContain("Attempt to read", text);
    }

    [Fact]
    public void ASequenceNamedTwiceTakesItsLastName()
    {
        // As the shipped sbarm (two names in a row) and deathmulti (a name in each branch) definitions compiled.
        var files = new MemoryFiles(Definitions("ANIMATION_DEFINITION ( NAME ( gate ) " +
            "SEQUENCE_DEFINITION ( NAME ( drill_snd ) NAME ( add_one_sound ) CALLBACK ( VALUE ( 1 ) ) ) " +
            "SEQUENCE_DEFINITION ( IF ( PLAYER_RANGE ( 70 ) ) NAME ( fbfx01 ) CALLBACK ( VALUE ( 2 ) ) ELSEIF ( PLAYER_RANGE ( 140 ) ) NAME ( fbfx01a ) CALLBACK ( VALUE ( 3 ) ) ENDIF ( ) ) )"));
        var gate = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", ["gate"], Token).Package.Entries[1];
        Assert.Equal(["add_one_sound", "fbfx01a"], gate.Sequences.Select(s => s.Name));
    }

    [Fact]
    public void ScriptConventionsFollowTheSurvivingFragments()
    {
        Assert.Equal(["vtol1", "lengine", "rengine", "cargodoor"], AnimationSources.SourceOrder(["vtol1", "cargodoor", "rengine", "lengine"]));
        Assert.Equal(["vtol1", "lengine", "rengine"], AnimationSources.SourceOrder(["vtol1", "lengine", "rengine"]));
        Assert.Equal("3.5001", AnimationSources.Version(867_715_199));
        Assert.Equal("3.7", AnimationSources.Version(867_715_200));
        Assert.Equal("3.7", AnimationSources.Version(894_239_999));
        Assert.Equal("3.71", AnimationSources.Version(894_240_000));
        Assert.Null(AnimationSources.Version(null));
        Assert.True(AnimationSources.MessagesFollowFrames("data/m5/zrdr/vtol/m5doexit.zan", 895_642_826));
        Assert.False(AnimationSources.MessagesFollowFrames("data/m5/zrdr/vtol/m5doexit.zan", 895_642_827));
        Assert.False(AnimationSources.MessagesFollowFrames("data/m5/zrdr/vtol/m5exit.zan", 895_642_826));
    }

    [Fact]
    public void ReconstructedScriptsKeepLatin1NamesAndStopWhenCancelled()
    {
        const string Latin = "tür";
        const string Definition = "ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) " +
            $"OBJECT_MOTION_SI_SCRIPT ( NAME ( \"{Latin}\" ) SCRIPT_FRAME_RATE ( 10.0 ) SCRIPT_FILENAME ( swing.zan ) ) ) )";
        var files = new MemoryFiles(Definitions(Definition, ("data/m1/zrdr/swing.zan", Swing.Replace("Object: door", $"Object: {Latin}"))));
        string[] world = ["gate", Latin];
        var package = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token).Package;
        List<string> notes = [];
        System.Collections.Concurrent.ConcurrentQueue<(SourceStage, string)> statuses = [];
        var swing = AnimationSources.Reconstruct([new(1, package, [], world)], files, notes, Token, (stage, item) => statuses.Enqueue((stage, item)))
            .Single(o => o.Path == "data/m1/zrdr/swing.zan");
        Assert.Empty(notes);
        Assert.True(SiAnimationScript.Recognize(swing.Bytes, TestContext.Current.CancellationToken));
        Assert.True(SiAnimationScript.Parse(swing.Bytes, swing.Path, Token).Has(Latin, Token));
        // Writing each script is reconstruction; compiling the mission's animations again afterwards is validation.
        Assert.Equal([(SourceStage.Reconstructing, "keyframe script data/m1/zrdr/swing.zan"), (SourceStage.Validating, "the m1 animations")], statuses);
        // Cancelling while scripts are being written stops the reconstruction; nothing falls back to another format.
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        List<string> cancelledNotes = [];
        Assert.ThrowsAny<OperationCanceledException>(() => AnimationSources.Reconstruct([new(1, package, [], world)], files, cancelledNotes, cancel.Token,
            (stage, item) => { if (stage == SourceStage.Reconstructing && item.StartsWith("keyframe script ", StringComparison.Ordinal)) cancel.Cancel(); }));
        Assert.Empty(cancelledNotes);
    }

    [Fact]
    public void AScriptPlayedAtTwoRatesIsNotedAsSuch()
    {
        const string Definition = "ANIMATION_DEFINITION ( NAME ( gate ) SEQUENCE_DEFINITION ( NAME ( s ) " +
            "OBJECT_MOTION_SI_SCRIPT ( NAME ( door ) SCRIPT_FRAME_RATE ( 10.0 ) SCRIPT_FILENAME ( swing.zan ) ) " +
            "OBJECT_MOTION_SI_SCRIPT ( NAME ( door ) SCRIPT_FRAME_RATE ( 20.0 ) SCRIPT_FILENAME ( swing.zan ) ) ) )";
        var files = new MemoryFiles(Definitions(Definition, ("data/m1/zrdr/swing.zan", Swing)));
        string[] world = ["gate", "door"];
        var package = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", world, Token).Package;
        List<string> notes = [];
        AnimationSources.Reconstruct([new(1, package, [], world)], files, notes, Token);
        Assert.Equal(["data/m1/zrdr/swing.zan: gate plays door at 20 frames per second, an earlier animation at 10; the script was written from the earlier one."], notes);
    }

    [Fact]
    public void AScriptSeveralMissionsShareIsWrittenOnceWithAllItsObjects()
    {
        // m2 lists m1's definitions; their pattern binds lamp1 in m1 and lamp2 in m2, both in one script. Its keyframes
        // stay in zStudio's format (each first segment moves only a position), and the note is given once.
        var files = new MemoryFiles(Definitions(
            "ANIMATION_DEFINITION ( NAME ( \"lamp*\" ) SEQUENCE_DEFINITION ( NAME ( s ) OBJECT_MOTION_SI_SCRIPT ( NAME ( \"lamp*\" ) SCRIPT_FILENAME ( lamps.zan ) ) ) )",
            ("data/m1/zrdr/lamps.zan", "OBJECT lamp1\nFRAME 0 POSITION 0 0 0\nFRAME 5\nOBJECT lamp2\nFRAME 0 POSITION 1 0 0\nFRAME 5\n"),
            ("data/m2/zrdr/anim.zad", "( ANIMATION_DEFINITIONS ( ANIMATION_LIST ( ANIMATION_DEFINITION_FILE ( \"..\\\\data\\\\m1\\\\zrdr\\\\defs.zad\" ) ) ) )")));
        string[] first = ["lamp1"], second = ["lamp2"];
        var m1 = AnimationCompiler.Compile(files, "data/m1/zrdr/anim.zad", first, Token).Package;
        var m2 = AnimationCompiler.Compile(files, "data/m2/zrdr/anim.zad", second, Token).Package;
        List<string> notes = [];
        var lamps = AnimationSources.Reconstruct([new(1, m1, [], first), new(2, m2, [], second)], files, notes, Token).Single(o => o.Path == "data/m1/zrdr/lamps.zan");
        Assert.Single(notes, n => n.StartsWith("data/m1/zrdr/lamps.zan: ", StringComparison.Ordinal));
        var tracks = AnimationScript.Parse(lamps.Bytes, lamps.Path, TestContext.Current.CancellationToken);
        Assert.Equal(["lamp1", "lamp2"], tracks.Select(t => t.Object));
    }
}
