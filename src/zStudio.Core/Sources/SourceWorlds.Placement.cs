using zStudio.Core.Gltf;
using zStudio.Core.Worlds;

namespace zStudio.Core.Sources;

/// <summary>Assets admitted for one new map object. Texture identities are checked again against the real build.</summary>
public sealed record SourcePlacementAssets(IReadOnlySet<string> Names, IReadOnlyDictionary<string, string?> Textures);

public static partial class SourceWorlds
{
    public static bool IsPlacementFolder(string path, string mission, string kind, GameVariant game = GameVariant.Recoil)
    {
        path = SourceWorkspace.Normalize(path);
        return path.StartsWith($"data/common/{kind}/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith($"data/{mission}/{kind}/", StringComparison.OrdinalIgnoreCase)
            || game == GameVariant.MechWarrior3 && (path.StartsWith($"data/common/mechs/{kind}/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith($"data/lab/{kind}/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith($"data/common/effects/{kind}/", StringComparison.OrdinalIgnoreCase));
    }

    public static IReadOnlyList<SourceModelChoice> Models(SourceWorkspace workspace, string mission, CancellationToken token = default)
    {
        var game = SourceProject.Game(workspace.Root, token);
        return Models(workspace, token).Where(m => IsPlacementFolder(m.Path, mission, "models", game)).ToArray();
    }

    /// <summary>Inspect only the added graph; older world assets keep their existing loading rules.</summary>
    public static SourcePlacementAssets ValidatePlacement(SourceWorkspace workspace, string mission, SourceModelAddition addition, CancellationToken token = default)
    {
        try { return InspectPlacement(workspace, mission, addition, token); }
        catch (InvalidDataException ex)
        {
            throw new InvalidDataException($"Cannot place {JsonData.ShownText(addition.Model, 1024)} on {JsonData.ShownText(mission, 32)}.\n\n{ex.Message}\n\nWorkspace: {workspace.Root}\nModels: data/common/models/ or data/{mission}/models/ (including subfolders).\nTextures: external project PNGs resolved by the map.", ex);
        }
    }
    private static SourcePlacementAssets InspectPlacement(SourceWorkspace workspace, string mission, SourceModelAddition addition, CancellationToken token)
    {
        ValidateTokens(addition);
        SourceGameProfile.RequireMap(mission);
        var game = SourceProject.Game(workspace.Root, token);
        List<string> problems = [];
        int problemCount = 0;
        void Problem(string text) { problemCount++; if (problems.Count < 32) problems.Add(JsonData.ShownText(text, 1536)); }
        HashSet<string> names = new(StringComparer.Ordinal);
        Dictionary<string, string?> textures = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        Queue<string> pending = new([SourceWorkspace.Normalize(addition.Model)]);
        long remaining = 128L << 20;
        void Reserve(long bytes)
        {
            token.ThrowIfCancellationRequested();
            if (bytes < 0 || bytes > remaining) throw new InvalidDataException("The model exceeds the 128 MiB placement inspection allowance.");
            remaining -= bytes;
        }
        while (pending.TryDequeue(out string? path))
        {
            token.ThrowIfCancellationRequested();
            if (!seen.Add(path)) continue;
            Reserve(path.Length * 2L + 1);
            if (!IsPlacementFolder(path, mission, "models", game))
                Problem($"{path}: choose a model in this map's models folder or the game's common model library.");
            byte[] bytes = workspace.ReadModel(path, token, remaining, GltfDocument.MaximumJsonBytes)
                ?? throw new InvalidDataException($"Model dependency {path} is missing. Restore it and update the glTF reference.");
            Reserve(bytes.LongLength);
            var doc = WorldAssembler.ReadModel(bytes, path, (file, limit) =>
            {
                byte[] buffer = workspace.Read(file, token, Math.Min(limit, remaining))
                    ?? throw new InvalidDataException($"{path}: buffer {file} is missing.");
                Reserve(buffer.LongLength); return buffer;
            }, token, remaining);
            foreach (var dependency in SourceMissionModels.Dependencies(path, doc, Reserve)) pending.Enqueue(dependency);
            foreach (var node in doc.AllNodes())
            {
                Reserve(1); names.Add(node.Name);
                if (node.Extras?[WorldGltf.Key]?["name"] is { } named) names.Add(named.GetValue<string>());
                if (node.Mesh == null) continue;
                foreach (var primitive in node.Mesh.Primitives)
                {
                    Reserve(1);
                    var material = primitive.Material;
                    if (material == null) continue;
                    if (material.EmbeddedImage) { Problem($"{path}, material {material.Name}: embedded images cannot be placed. Export glTF with external PNG textures inside the project."); continue; }
                    string? image = material.ImageUri;
                    string? name = image == null ? material.Extras?[WorldGltf.Key]?["texture"]?.GetValue<string>() : Path.GetFileNameWithoutExtension(image);
                    if (name == null) continue;
                    string? texture = image == null ? null : WorldAssembler.Relative(path, image);
                    if (texture != null && (!texture.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || !workspace.Exists(texture, token)))
                        Problem($"{path}, material {material.Name}: {texture} must be an existing external PNG. Update the image URI to point to a PNG in the project.");
                    if (textures.TryGetValue(name, out var other) && other != null && texture != null && !other.Equals(texture, StringComparison.OrdinalIgnoreCase))
                        Problem($"{path}: texture name {name} refers to both {other} and {texture}. Give different textures different filenames and update their image URIs.");
                    else if (texture != null || !textures.ContainsKey(name)) textures[name] = texture;
                }
            }
        }
        if (problems.Count > 0) throw new InvalidDataException($"Cannot place {addition.Model} on {mission}.\n\n" + string.Join("\n\n", problems)
            + (problemCount > problems.Count ? $"\n\n{problemCount - problems.Count} more problems omitted." : "")
            );
        return new(names, textures);
    }

    public static void ValidatePlacementTextures(SourcePlacementAssets assets, SourceSceneSnapshot built, CancellationToken token = default)
    {
        foreach (var (name, expected) in assets.Textures)
        {
            token.ThrowIfCancellationRequested();
            if (!built.TextureFiles.TryGetValue(name, out var selected))
                throw new InvalidDataException($"{built.Mission} could not resolve texture {name}. Check the material reference and the project's PNG files.");
            if (expected != null && !selected.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Texture {name}: {built.Mission} would use {selected} instead of {expected}. Rename conflicting textures and update their glTF references.");
            if (!built.Textures.TryGetValue(name, out var texture) || !texture.Path.Equals(selected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Texture {name}: {selected} is not a usable PNG. Check the image file.");
            _ = texture.Decode(token);
        }
    }
}
