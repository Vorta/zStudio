using System.Numerics;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace zStudio.Rendering.Direct3D;

/// <summary>
/// Draws a view's nodes. Per frame: opaque meshes and lines in ascending render order (among equals
/// horizon materials first, then submission order), then the ground grids, then transparent meshes in submission order (a sorting group's back to front), then each
/// top-most group over a cleared depth buffer. Composition: p · instance · transform · parent transforms.
/// </summary>
internal sealed class SceneRenderer
{
    private readonly List<Draw> opaque = [], transparent = [];
    private readonly List<(GroundGridNode Grid, Matrix4x4 World)> grids = [];
    private readonly List<(TopMostGroupNode Group, Matrix4x4 World)> topMost = [];
    private readonly List<Draw> overlay = [];
    private readonly List<(float Depth, int Index)> sortScratch = [];
    private int sequence;
    private FlyWorldVisibility flyWorld;
    private Vector4 farPlane;
    private readonly record struct Draw(GeometryNode Node, Matrix4x4 World, int Order, int Sequence);

    /// <summary>Whether a node draws itself (its own visibility, flags and guide state; its ancestors are checked by the walk).</summary>
    internal static bool IsDrawn(RenderView view, Node node) => node.IsShown && node.RendersItself && (!node.IsGuide || view.GuidesVisible);

    public void Render(D3DGraphics g, RenderView view, in FrameConstants frame, Vector3 eye, Vector3 look)
    {
        opaque.Clear(); transparent.Clear(); grids.Clear(); topMost.Clear(); sequence = 0;
        bool orthographic = view.Camera is OrthographicRenderCamera;
        Vector3? parallelForward = orthographic ? Vector3.Normalize(look) : null;
        flyWorld = view.FlyWorld;
        var forward = Vector3.Normalize(look);
        farPlane = new(forward, -Vector3.Dot(eye, forward) - flyWorld.Far);
        Collect(view, view.Items, Matrix4x4.Identity, eye, parallelForward);
        // Stable: equal render orders draw horizon materials first (no depth test: nothing drawn before them may be painted over),
        // then keep submission order.
        opaque.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order)
            : IsHorizon(a.Node) != IsHorizon(b.Node) ? (IsHorizon(a.Node) ? -1 : 1) : a.Sequence.CompareTo(b.Sequence));
        var context = g.Context;
        g.Write(g.FrameBuffer, frame);
        context.VSSetConstantBuffer(0, g.FrameBuffer); context.GSSetConstantBuffer(0, g.FrameBuffer); context.PSSetConstantBuffer(0, g.FrameBuffer);
        context.VSSetConstantBuffer(1, g.ObjectBuffer); context.GSSetConstantBuffer(1, g.ObjectBuffer); context.PSSetConstantBuffer(1, g.ObjectBuffer);
        context.OMSetBlendState(g.AlphaBlend);
        foreach (var draw in opaque) DrawNode(g, draw, inTransparentBucket: false);
        foreach (var (grid, _) in grids) DrawGrid(g, grid, frame, eye, look);
        foreach (var draw in transparent) DrawNode(g, draw, inTransparentBucket: true);
        foreach (var (group, world) in topMost)
        {
            context.ClearDepthStencilView(Target.Depth!, DepthStencilClearFlags.Depth, 1, 0);
            overlay.Clear();
            CollectOverlay(view, group.Children, world);
            // Constant-pixel handles can extend past the fitted world even when their origin is visible.
            foreach (var draw in overlay) DrawNode(g, draw, draw.Node is MeshNode { IsTransparent: true }, ignoreDepthClip: orthographic);
        }
    }

    /// <summary>The target being drawn (set by the view for the frame).</summary>
    public (ID3D11RenderTargetView? Color, ID3D11DepthStencilView? Depth) Target { get; set; }

    private void Collect(RenderView view, IReadOnlyList<Node> nodes, Matrix4x4 parent, Vector3 eye, Vector3? parallelForward)
    {
        foreach (var node in nodes)
        {
            if (!IsDrawn(view, node)) continue;
            var world = node.Transform is { } local ? local * parent : parent;
            switch (node)
            {
                case TopMostGroupNode group: topMost.Add((group, world)); break;
                case SortingGroupNode { SortingEnabled: true } sorting: CollectSorted(view, sorting, world, eye, parallelForward); break;
                case GroupNode group: Collect(view, group.Children, world, eye, parallelForward); break;
                case TransformGizmo { Control: { } control }: Collect(view, [control], world, eye, parallelForward); break;
                case MeshNode mesh: (mesh.IsTransparent ? transparent : opaque).Add(new(mesh, world, mesh.RenderOrder, sequence++)); break;
                case LineNode line: opaque.Add(new(line, world, line.RenderOrder, sequence++)); break;
                case GroundGridNode grid: grids.Add((grid, world)); break;
            }
        }
    }

    // Opaque children first, then transparent children back to front. Equal sort keys keep submission order.
    private void CollectSorted(RenderView view, SortingGroupNode group, Matrix4x4 world, Vector3 eye, Vector3? parallelForward)
    {
        var children = group.Children;
        List<Node> unsorted = [];
        int start = sortScratch.Count;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is MeshNode { IsTransparent: true } mesh)
            {
                var local = mesh.Transform is { } t ? t * world : world;
                sortScratch.Add((SortDepth(mesh, local, eye, parallelForward), i));
            }
            else unsorted.Add(children[i]);
        }
        Collect(view, unsorted, world, eye, parallelForward);
        var sorted = sortScratch.GetRange(start, sortScratch.Count - start);
        sortScratch.RemoveRange(start, sortScratch.Count - start);
        sorted.Sort((a, b) => a.Depth != b.Depth ? b.Depth.CompareTo(a.Depth) : a.Index.CompareTo(b.Index));
        List<Node> ordered = new(sorted.Count);
        foreach (var (_, index) in sorted) ordered.Add(children[index]);
        Collect(view, ordered, world, eye, parallelForward);
    }

    private static float SortDepth(MeshNode mesh, Matrix4x4 world, Vector3 eye, Vector3? parallelForward)
    {
        if (mesh.Geometry is not { Positions.Length: > 0 } geometry) return 0;
        var (boundsMin, boundsMax) = mesh.WorldBounds(world, geometry, geometry.Bounds, mesh.HeightClip);
        if (parallelForward is { } forward)
        {
            if (!float.IsFinite(boundsMin.X)) return 0;
            Vector3 front = new(forward.X < 0 ? boundsMax.X : boundsMin.X,
                forward.Y < 0 ? boundsMax.Y : boundsMin.Y, forward.Z < 0 ? boundsMax.Z : boundsMin.Z);
            // The eye is a common translation of every depth, so it can be omitted from the sort key.
            return Vector3.Dot(front, forward);
        }
        var outside = Vector3.Max(Vector3.Zero, Vector3.Max(boundsMin - eye, eye - boundsMax));
        return outside.LengthSquared();
    }

    // Everything under a top-most group, in tree order.
    private void CollectOverlay(RenderView view, IReadOnlyList<Node> nodes, Matrix4x4 parent)
    {
        foreach (var node in nodes)
        {
            if (!IsDrawn(view, node)) continue;
            var world = node.Transform is { } local ? local * parent : parent;
            switch (node)
            {
                case GroupNode group: CollectOverlay(view, group.Children, world); break;
                case TransformGizmo { Control: { } control }: CollectOverlay(view, [control], world); break;
                case GeometryNode geometry: overlay.Add(new(geometry, world, geometry.RenderOrder, sequence++)); break;
            }
        }
    }

    private static bool IsHorizon(GeometryNode node) => node is MeshNode { Material.Horizon: true };

    private void DrawNode(D3DGraphics g, in Draw draw, bool inTransparentBucket, bool ignoreDepthClip = false)
    {
        bool depthClip = draw.Node.IsDepthClipEnabled && !ignoreDepthClip;
        if (draw.Node is MeshNode mesh) DrawMesh(g, mesh, draw.World, inTransparentBucket, depthClip);
        else if (draw.Node is LineNode line) DrawLine(g, line, draw.World, depthClip);
    }

    private void DrawMesh(D3DGraphics g, MeshNode node, Matrix4x4 world, bool transparent, bool depthClip)
    {
        if (node.Material is not { } material || node.Geometry is not { } geometry || geometry.Buffers(g) is not { } buffers) return;
        var instances = node.InstanceStream(g);
        if (instances is { Count: 0 }) return;
        var context = g.Context;
        // Pass: the preview pass table (priority face orientation > polygon zones > overlay > vertex tint or fade), else plain.
        // Depth: the plain diffuse pass tests LessEqual and writes (plain materials in either bucket, preview materials drawn
        // opaque without a preview pass); the preview passes test Less and write when opaque; transparent preview surfaces
        // test Less without writing; horizon surfaces neither test nor write.
        ID3D11PixelShader pixel;
        ID3D11DepthStencilState depth;
        if (!material.IsPreview) { pixel = g.PSPlain; depth = g.DepthLessEqualWrite; }
        else
        {
            pixel = material.Orientation?.Enabled == true ? g.PSOrientation : material.PolygonZones ? g.PSPolygonZones
                : material.Overlay.Alpha > 0 ? g.PSOverlay : material.VertexTint || material.Fade > 0 ? g.PSTint : g.PSPlain;
            depth = material.Horizon ? g.DepthNone : transparent ? g.DepthLessNoWrite
                : ReferenceEquals(pixel, g.PSPlain) ? g.DepthLessEqualWrite : g.DepthLessWrite;
        }
        var texture = material.DiffuseMap?.Resource(g);
        var emphasis = material.IsPreview ? material.Emphasis : default;
        var constants = new ObjectConstants
        {
            World = world,
            Diffuse = material.DiffuseColor.ToVector4(),
            Overlay = material.IsPreview ? material.Overlay.ToVector4() : default,
            Emphasis = new(emphasis.Zone / 255f, emphasis.Strong, emphasis.Weak, (float)emphasis.Mode),
            Params = new(material.IsPreview ? material.Fade : 0, material.VertexColorBlendingFactor, 0, 0),
            FogColor = node.ReceivesFlyFog ? flyWorld.FogColor : default,
            FogRange = flyWorld.FogRange,
            Textured = texture != null ? 1u : 0, Unlit = material.Unlit ? 1u : 0
        };
        g.Write(g.ObjectBuffer, constants);
        context.IASetInputLayout(g.MeshLayout);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        var colors = buffers.Colors(geometry.Colors);
        context.IASetVertexBuffers(0, 5,
            [buffers.Positions, buffers.Normals ?? g.ZeroBuffer, buffers.TextureCoordinates ?? g.ZeroBuffer, colors ?? g.ZeroBuffer, instances?.Buffer ?? g.IdentityInstance],
            [12u, buffers.Normals != null ? 12u : 0, buffers.TextureCoordinates != null ? 8u : 0, colors != null ? 16u : 0, 64u], [0u, 0, 0, 0, 0]);
        context.IASetIndexBuffer(buffers.Indices, Format.R32_UInt, 0);
        context.VSSetShader(g.VSMesh); context.GSSetShader(null); context.PSSetShader(pixel);
        context.PSSetShaderResource(0, texture?.View!); context.PSSetSampler(0, g.SurfaceSampler);
        context.RSSetState(g.Rasterizer(node.EffectiveCullMode, node.DepthBias, depthClip));
        context.OMSetDepthStencilState(depth);
        if (geometry.FaceRanges.Length != 0 && material.Orientation?.Enabled != true)
        {
            // Keep the original material batch's sorting bounds and polygon order through opacity changes.
            int instanceCount = instances?.Count ?? 1;
            bool instanceOrder = transparent || material.Horizon;
            // Zone painting can fade an existing instanced opaque batch. Preserve the original
            // instance-major primitive order without opaque depth writes, including the horizon.
            for (int instance = 0; instance < (instanceOrder ? instanceCount : 1); instance++)
            foreach (var range in geometry.FaceRanges)
            {
                context.RSSetState(g.Rasterizer(range.ShowBackFace ? CullMode.None : CullMode.Back, node.DepthBias, depthClip));
                DrawFaces(g, ref constants, node, geometry, world, false, range.Start, range.Count, instanceOrder ? instance : 0, instanceOrder ? 1 : instanceCount);
            }
        }
        else DrawFaces(g, ref constants, node, geometry, world, false, 0, buffers.IndexCount, 0, instances?.Count ?? 1);

    }

    // Most instances are wholly on one side. Share one instanced draw for adjacent inside placements.
    private void DrawFaces(D3DGraphics g, ref ObjectConstants constants, MeshNode node, MeshData geometry, Matrix4x4 world, bool edges, int firstIndex, int indexCount, int first, int count)
    {
        if (flyWorld.Far <= 0 || !node.FlySurface || node.FlyLandmark || geometry.FlyFaces.Length == 0)
        {
            DrawInstances(g, ref constants, node.HeightClip, firstIndex, indexCount, first, count);
            return;
        }
        var (min, max) = geometry.Bounds;
        var center = (min + max) * .5f;
        var half = (max - min) * .5f;
        int start = first, end = first + count;
        for (int i = first; i < end; i++)
        {
            var transform = (node.Instances?[i] ?? Matrix4x4.Identity) * world;
            var plane = Vector4.Transform(farPlane, Matrix4x4.Transpose(transform));
            float distance = Vector4.Dot(new Vector4(center, 1), plane);
            float radius = half.X * Math.Abs(plane.X) + half.Y * Math.Abs(plane.Y) + half.Z * Math.Abs(plane.Z);
            if (distance + radius < 0) continue;
            if (start < i) DrawInstances(g, ref constants, node.HeightClip, firstIndex, indexCount, start, i - start);
            start = i + 1;
            if (distance - radius >= 0) continue;
            int nextIndex = firstIndex + indexCount, run = firstIndex;
            foreach (var face in geometry.FlyFaces.AsSpan(edges ? 0 : geometry.FirstFlyFace(firstIndex)))
            {
                int firstFaceIndex = edges ? face.FirstVertex * 2 : face.FirstIndex;
                int endFaceIndex = edges ? face.EndVertex * 2 : face.EndIndex;
                if (firstFaceIndex >= nextIndex) break;
                if (face.InRange(geometry.Positions, plane)) continue;
                int stop = Math.Max(firstIndex, firstFaceIndex);
                if (run < stop) DrawInstances(g, ref constants, node.HeightClip, run, stop - run, i, 1);
                run = Math.Min(endFaceIndex, nextIndex);
            }
            if (run < nextIndex) DrawInstances(g, ref constants, node.HeightClip, run, nextIndex - run, i, 1);
        }
        if (start < end) DrawInstances(g, ref constants, node.HeightClip, firstIndex, indexCount, start, end - start);
    }

    private void DrawLine(D3DGraphics g, LineNode node, Matrix4x4 world, bool depthClip)
    {
        if (node.Geometry is not { } geometry || geometry.Buffers(g) is not { IndexCount: > 0 } buffers) return;
        var instances = node.InstanceStream(g);
        if (instances is { Count: 0 }) return;
        var context = g.Context;
        var color = node.Color;
        var constants = new ObjectConstants
        {
            World = world,
            Diffuse = new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f),
            Params = new(0, 0, (float)node.Thickness, 0)
        };
        g.Write(g.ObjectBuffer, constants);
        context.IASetInputLayout(g.LineLayout);
        context.IASetPrimitiveTopology(PrimitiveTopology.LineList);
        context.IASetVertexBuffers(0, 2, [buffers.Positions, instances?.Buffer ?? g.IdentityInstance], [12u, 64u], [0u, 0]);
        context.IASetIndexBuffer(buffers.Indices, Format.R32_UInt, 0);
        context.VSSetShader(g.VSLine); context.GSSetShader(g.GSLine); context.PSSetShader(g.PSLine);
        context.RSSetState(g.Rasterizer(CullMode.None, node.DepthBias, depthClip));
        context.OMSetDepthStencilState(g.DepthLessEqualWrite);
        if (node.IsPolygonOutline && node.FollowInstancesOf is { Geometry: { } source } mesh)
            DrawFaces(g, ref constants, mesh, source, world, true, 0, buffers.IndexCount, 0, instances?.Count ?? 1);
        else DrawInstances(g, ref constants, node.FollowInstancesOf?.HeightClip, 0, buffers.IndexCount, 0, instances?.Count ?? 1);
        context.GSSetShader(null);
    }

    private static void DrawInstances(D3DGraphics g, ref ObjectConstants constants, MeshHeightClip? clip, int firstIndex, int indexCount, int first, int count)
    {
        int end = first + count;
        for (int instance = first; instance < end;)
        {
            float? limit = clip?.At(instance);
            int next = clip?.RunEnd(instance, end) ?? end;
            uint enabled = limit.HasValue ? 1u : 0u;
            if (constants.ClipHeight != enabled)
            {
                constants.ClipHeight = enabled;
                constants.Params.W = limit.GetValueOrDefault();
                g.Write(g.ObjectBuffer, constants);
            }
            g.Context.DrawIndexedInstanced((uint)indexCount, (uint)(next - instance), (uint)firstIndex, 0, (uint)instance);
            instance = next;
        }
    }

    private static void DrawGrid(D3DGraphics g, GroundGridNode grid, FrameConstants frame, Vector3 eye, Vector3 look)
    {
        grid.UpdateSpacing(eye, look);
        var color = grid.GridColor;
        frame.GridParams = new(grid.ActualSpacing, (float)grid.Offset, 0, 0);
        frame.GridColor = new(color.R / 255f, color.G / 255f, color.B / 255f, color.A / 255f);
        g.Write(g.FrameBuffer, frame);
        var context = g.Context;
        context.IASetInputLayout(null);
        context.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
        context.VSSetShader(g.VSGrid); context.GSSetShader(null); context.PSSetShader(g.PSGrid);
        context.RSSetState(g.GridRasterizer);
        context.OMSetDepthStencilState(g.DepthLessEqualNoWrite);
        context.Draw(4, 0);
        frame.GridParams = default; frame.GridColor = default;
        g.Write(g.FrameBuffer, frame);
    }
}
