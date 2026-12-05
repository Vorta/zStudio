using System.Numerics;
using zStudio.Core;

namespace zStudio.Rendering.Direct3D;

internal readonly record struct FlyWorldVisibility(float Far, Vector4 FogRange, Vector4 FogColor);

/// <summary>The complete authored face. Recoil rejects it only when every corner reaches the far plane.</summary>
internal readonly record struct FlyFace(int FirstIndex, int EndIndex, int FirstVertex, int EndVertex)
{
    internal static FlyFace[] Build(MeshPart part)
    {
        int count = 0;
        for (int i = 0; i < part.TrianglePolygons.Length; i++)
            if (i == 0 || part.TrianglePolygons[i] != part.TrianglePolygons[i - 1]) count++;
        var faces = new FlyFace[count];
        int face = 0;
        int vertex = 0;
        for (int triangle = 0; triangle < part.TrianglePolygons.Length;)
        {
            int polygon = part.TrianglePolygons[triangle];
            int first = triangle++;
            while (triangle < part.TrianglePolygons.Length && part.TrianglePolygons[triangle] == polygon) triangle++;
            while (vertex < part.VertexPolygons.Length && part.VertexPolygons[vertex] < polygon) vertex++;
            int start = vertex;
            while (vertex < part.VertexPolygons.Length && part.VertexPolygons[vertex] == polygon) vertex++;
            faces[face++] = new(first * 3, triangle * 3, start, vertex);
        }
        return faces;
    }

    internal bool InRange(Vector3[] vertices, Vector4 plane)
    {
        for (int i = FirstVertex; i < EndVertex; i++)
            if (Vector4.Dot(new Vector4(vertices[i], 1), plane) < 0) return true;
        return false;
    }
}
