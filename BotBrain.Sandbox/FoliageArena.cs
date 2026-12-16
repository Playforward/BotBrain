using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Sandbox;

/// <summary>
/// Synthetic foliage &amp; soft-concealment arena:
/// 1. Dense hedgerow (density 1.6, height 2.0 m) across the central courtyard;
/// 2. Waist-high tall-grass patch (density 1.8, height 1.0 m) hiding prone players while standing players protrude;
/// 3. Light scattered brush (density 0.45, height 1.8 m) slowing awareness without blocking sight;
/// 4. Solid hard-cover wall next to a bush ambush patch so bots taking hits bail to hard cover.
/// </summary>
internal static class FoliageArena
{
    public static GridMap Build()
    {
        const int size = 128;
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;

        List<Vector3> verts = [];
        List<int> tris = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = verts.Count;
            verts.AddRange([a, b, c, d]);
            tris.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void BoxMesh(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            Quad(new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1));
            Quad(new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1));
            Quad(new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1));
            Quad(new(x0, y0, z0), new(x0, y1, z0), new(x0, y1, z1), new(x0, y0, z1));
            Quad(new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, y0, z1));
            int bx0 = Math.Clamp((int)MathF.Floor(x0), 1, size - 2);
            int bx1 = Math.Clamp((int)MathF.Ceiling(x1) - 1, 1, size - 2);
            int by0 = Math.Clamp((int)MathF.Floor(y0), 1, size - 2);
            int by1 = Math.Clamp((int)MathF.Ceiling(y1) - 1, 1, size - 2);
            for (int y = by0; y <= by1; y++)
                for (int x = bx0; x <= bx1; x++)
                    blocked[y * size + x] = 1;
        }

        // Ground floor mesh + solid hard-cover wall beside the ambush bush patch.
        Quad(new(0, 0, 0), new(size, 0, 0), new(size, size, 0), new(0, size, 0));
        BoxMesh(66f, 20f, 0f, 68f, 34f, 2.5f); // solid wall next to the south-east bush
        BoxMesh(44f, 88f, 0f, 52f, 90f, 2.5f); // north solid flank wall

        TriangleMesh mesh = new([.. verts], [.. tris]);
        float[] ground = new float[size * size];

        List<MapPoint> points =
        [
            new MapPoint(MapPointKind.Spawn, 0, 0, new Vector2(14f, 64f), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(18f, 44f), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(114f, 64f), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 3, new Vector2(110f, 44f), 3f, 0f),
            new MapPoint(MapPointKind.Zone, 255, 0, new Vector2(64f, 64f), 8f, 0f),
            new MapPoint(MapPointKind.Interest, 255, 10, new Vector2(45f, 64f), 4f, 0f),
            new MapPoint(MapPointKind.Interest, 255, 11, new Vector2(83f, 64f), 4f, 0f),
            new MapPoint(MapPointKind.Interest, 255, 12, new Vector2(60f, 28f), 4f, 0f),
            new MapPoint(MapPointKind.Vantage, 255, 20, new Vector2(58f, 26f), 2f, 0f),
            new MapPoint(MapPointKind.Vantage, 255, 21, new Vector2(46f, 94f), 2f, 0f),
        ];

        ConcealmentMap concealment = new(
        [
            // 1. Dense hedgerow across central courtyard (thickness 2 m, height 2.0 m, density 1.6 -> transmittance e^-3.2 ≈ 0.041 < 0.15).
            new ConcealmentVolume(ConcealmentShape.Box, new Vector3(64f, 64f, 1.0f), new Vector3(1.0f, 16f, 1.0f), 0f, 1.6f, ConcealmentKind.Brush),
            // 2. Waist-high tall grass patch (height 1.0 m, density 1.8 -> prone at 0.35 m is hidden, standing 1.2 m clears top).
            new ConcealmentVolume(ConcealmentShape.Box, new Vector3(64f, 96f, 0.5f), new Vector3(10f, 8f, 0.5f), 0f, 1.8f, ConcealmentKind.TallGrass),
            // 3. Light scattered brush patches (density 0.45 -> ~0.45 transmittance over 1.8 m).
            new ConcealmentVolume(ConcealmentShape.Cylinder, new Vector3(46f, 44f, 0.9f), new Vector3(3.0f, 0f, 0.9f), 0f, 0.25f, ConcealmentKind.Brush),
            new ConcealmentVolume(ConcealmentShape.Cylinder, new Vector3(82f, 44f, 0.9f), new Vector3(3.0f, 0f, 0.9f), 0f, 0.25f, ConcealmentKind.Brush),
            // 4. Ambush bush beside the solid wall at x=66..68, y=20..34.
            new ConcealmentVolume(ConcealmentShape.Cylinder, new Vector3(61f, 27f, 1.0f), new Vector3(2.2f, 0f, 1.0f), 0f, 1.2f, ConcealmentKind.Brush),
            // 5. Tree canopy overhead.
            new ConcealmentVolume(ConcealmentShape.Sphere, new Vector3(36f, 82f, 3.2f), new Vector3(4.0f, 0f, 0f), 0f, 0.8f, ConcealmentKind.Canopy),
        ]);

        return new GridMap("foliage-arena", size, size, 1f, blocked, points, default, ground, null, mesh, null, concealment);
    }
}
