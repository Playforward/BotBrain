using System.Numerics;
using DotRecast.Detour;

namespace BotBrain.Maps;

/// <summary>
/// Floor under the level (2026-12-26). A sheet of water, or a plate the level stands on, is often one or two giant flat
/// triangles that go on under the hills. To a map build the hidden part is floor like any other, and once a bank or a
/// drop lets on to it, bots walk about below the ground.
/// </summary>
public sealed partial class NavMap
{
    /// <summary>[guess] A flat triangle this large (m2) is such a sheet; and hidden floor on it counts as under the level from this size on (m2): less may be the ice under a bridge.</summary>
    public const float SheetTriangleM2 = 5000f, BuriedPatchM2 = 1500f;

    /// <summary>
    /// The polygons that lie on a sheet with other ground above them, in patches of <see cref="BuriedPatchM2"/> or more.
    /// <paramref name="patches"/> tells where each patch is and its size.
    /// </summary>
    public HashSet<long> BuriedFloor(TriangleMesh mesh, out List<(Vector3 Middle, float Area)> patches)
    {
        patches = [];
        List<(Vector2 A, Vector2 B, Vector2 C, float Z)> sheets = Sheets(mesh);
        HashSet<long> buried = [];
        if (sheets.Count == 0)
            return buried;
        Dictionary<long, (Vector3 Centre, float Area)> hidden = [];
        Span<float> heights = stackalloc float[64], levelness = stackalloc float[64];
        for (int t = 0; t < Mesh.GetMaxTiles(); t++)
        {
            DtMeshTile? tile = Mesh.GetTile(t);
            if (tile?.data?.header is not { } header)
                continue;
            long baseRef = Mesh.GetPolyRefBase(tile);
            for (int p = 0; p < header.polyCount; p++)
            {
                DtPoly poly = tile.data.polys[p];
                if (poly.vertCount < 3 || poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
                    continue;
                Vector3 At(int k) => new(tile.data.verts[poly.verts[k] * 3], tile.data.verts[poly.verts[k] * 3 + 2], tile.data.verts[poly.verts[k] * 3 + 1]);
                Vector3 centre = default;
                float area = 0;
                for (int k = 0; k < poly.vertCount; k++)
                {
                    centre += At(k) / poly.vertCount;
                    if (k >= 2)
                        area += MathF.Abs(Cross(At(k - 1) - At(0), At(k) - At(0))) / 2;
                }
                if (!OnSheet(sheets, centre))
                    continue;
                int n = mesh.Column(centre.X, centre.Y, heights, levelness);
                for (int i = 0; i < n; i++)
                {
                    if (heights[i] > centre.Z + 1f)
                    {
                        hidden[baseRef | (long)p] = (centre, area);
                        break;
                    }
                }
            }
        }
        HashSet<long> seen = [];
        Stack<long> open = new();
        foreach (long first in hidden.Keys)
        {
            if (!seen.Add(first))
                continue;
            List<long> patch = [];
            open.Push(first);
            float area = 0;
            Vector3 middle = default;
            while (open.Count > 0)
            {
                long current = open.Pop();
                patch.Add(current);
                area += hidden[current].Area;
                middle += hidden[current].Centre * hidden[current].Area;
                Mesh.GetTileAndPolyByRefUnsafe(current, out DtMeshTile tile, out DtPoly poly);
                for (int link = poly.firstLink; link != DtDetour.DT_NULL_LINK; link = tile.links[link].next)
                {
                    long next = tile.links[link].refs;
                    if (next != 0 && hidden.ContainsKey(next) && seen.Add(next))
                        open.Push(next);
                }
            }
            if (area < BuriedPatchM2)
                continue;
            buried.UnionWith(patch);
            patches.Add((middle / area, area));
        }
        return buried;
    }

    private static float Cross(Vector3 a, Vector3 b) => a.X * b.Y - a.Y * b.X;

    private static List<(Vector2 A, Vector2 B, Vector2 C, float Z)> Sheets(TriangleMesh mesh)
    {
        List<(Vector2, Vector2, Vector2, float)> sheets = [];
        ReadOnlySpan<Vector3> v = mesh.Vertices;
        ReadOnlySpan<int> t = mesh.Triangles;
        for (int i = 0; i < t.Length; i += 3)
        {
            Vector3 a = v[t[i]], b = v[t[i + 1]], c = v[t[i + 2]];
            if (MathF.Abs(Cross(b - a, c - a)) / 2 >= SheetTriangleM2 && MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) - MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) < 0.5f)
                sheets.Add((new(a.X, a.Y), new(b.X, b.Y), new(c.X, c.Y), a.Z));
        }
        return sheets;
    }

    private static bool OnSheet(List<(Vector2 A, Vector2 B, Vector2 C, float Z)> sheets, Vector3 at)
    {
        Vector2 p = new(at.X, at.Y);
        foreach ((Vector2 a, Vector2 b, Vector2 c, float z) in sheets)
        {
            if (MathF.Abs(at.Z - z) > 0.4f)
                continue;
            float d1 = Side(p, a, b), d2 = Side(p, b, c), d3 = Side(p, c, a);
            if (!((d1 < 0 || d2 < 0 || d3 < 0) && (d1 > 0 || d2 > 0 || d3 > 0)))
                return true;
        }
        return false;

        static float Side(Vector2 p, Vector2 a, Vector2 b) => (p.X - b.X) * (a.Y - b.Y) - (a.X - b.X) * (p.Y - b.Y);
    }
}
