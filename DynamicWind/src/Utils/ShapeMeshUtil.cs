// Unit meshes for the front line decorations: triangles for cold fronts and half-discs for warm fronts.

using System;
using Vintagestory.API.Client;

namespace DynamicWind.Utils;

/// <summary>Reusable unit meshes for the procedural decorations of front lines, the cold front pips and the
/// warm front bumps (see <see cref="DynamicWind.Client.MapLayers.FrontMapLayer"/>). Both shapes hinge at
/// local X = 0, with Y in [-1, 1], and extend to X = +1. The transform
/// <c>Translate(sx,sy,z).RotateZ(angle).Scale(pokeLen, halfWidth, 0)</c> therefore extends the decoration
/// from its anchor point in the local facing direction of the front.</summary>
public static class ShapeMeshUtil
{
    /// <summary>The cold front pip. It is an isosceles triangle with its hinge edge at x = 0 (y = -1..1) and
    /// its apex at x = 1.</summary>
    public static MeshData GetTriangle()
    {
        var mesh = new MeshData();
        mesh.SetXyz(new float[]
        {
            0f, -1f, 0f,
            1f, 0f, 0f,
            0f, 1f, 0f
        });
        mesh.SetUv(new float[]
        {
            0f, 0f,
            0f, 0f,
            0f, 0f
        });
        mesh.SetVerticesCount(3);
        mesh.SetIndices(new[] { 0, 1, 2 });
        mesh.SetIndicesCount(3);
        return mesh;
    }

    /// <summary>The warm front bump. It is a half-disc fan with its flat diameter at x = 0 (y = -1..1),
    /// around a hinge center at the origin. It extends to x = 1 at y = 0.</summary>
    public static MeshData GetSemicircle(int segments = 8)
    {
        int rimCount = segments + 1;
        int vertCount = rimCount + 1; // The extra vertex is the center.
        var xyz = new float[vertCount * 3];
        var uv = new float[vertCount * 2];

        // The center is the hinge point on the line.
        xyz[0] = 0f; xyz[1] = 0f; xyz[2] = 0f;

        for (int k = 0; k <= segments; k++)
        {
            double angle = -Math.PI / 2.0 + k * (Math.PI / segments);
            int vi = k + 1;
            xyz[vi * 3] = (float)Math.Cos(angle);
            xyz[vi * 3 + 1] = (float)Math.Sin(angle);
            xyz[vi * 3 + 2] = 0f;
        }

        var indices = new int[segments * 3];
        for (int k = 0; k < segments; k++)
        {
            indices[k * 3] = 0;
            indices[k * 3 + 1] = k + 1;
            indices[k * 3 + 2] = k + 2;
        }

        var mesh = new MeshData();
        mesh.SetXyz(xyz);
        mesh.SetUv(uv);
        mesh.SetVerticesCount(vertCount);
        mesh.SetIndices(indices);
        mesh.SetIndicesCount(indices.Length);
        return mesh;
    }
}
