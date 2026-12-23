using System.Numerics;
using System.Text.Json;

namespace BotBrain.Maps;

/// <summary>
/// A toggleable structural barrier's oriented bounds and optional triangle sub-mesh
/// (kept separate from the static <see cref="TriangleMesh"/> so destroying or repairing
/// a gate/fortification toggles both navigation and sight/bullets cleanly).
/// </summary>
public sealed class BarrierMesh
{
    public int Id { get; }
    public Vector3 Center { get; }
    public Vector3 HalfExtents { get; }
    public float Yaw { get; }
    public bool BlocksSight { get; }
    public TriangleMesh? Mesh { get; }
    public Vector3 BoundsMin => Mesh?.Min ?? Center - HalfExtents;
    public Vector3 BoundsMax => Mesh?.Max ?? Center + HalfExtents;

    public BarrierMesh(int id, Vector3 center, Vector3 halfExtents, float yaw, bool blocksSight, TriangleMesh? mesh)
    {
        Id = id;
        Center = center;
        HalfExtents = halfExtents;
        Yaw = yaw;
        BlocksSight = blocksSight;
        Mesh = mesh;
    }

    public float Raycast(Vector3 origin, Vector3 direction, float maxDistance) =>
        Mesh is { TriangleCount: > 0 } m ? m.Raycast(origin, direction, maxDistance) : maxDistance;

    public bool LineOfSight(Vector3 a, Vector3 b) =>
        Mesh is not { TriangleCount: > 0 } m || m.LineOfSight(a, b);
}

/// <summary>
/// Per-map collection of structural barrier bounds and sub-meshes stored in package version 6.
/// </summary>
public sealed class BarrierGeometryMap
{
    public const uint Magic = 0x52424242; // "BBBR"
    public const int FormatVersion = 1;

    private readonly BarrierMesh[] _all;
    private readonly Dictionary<int, BarrierMesh> _byId;

    public IReadOnlyList<BarrierMesh> All => _all;
    public int TotalTriangles { get; }

    public BarrierGeometryMap(IEnumerable<BarrierMesh> barriers)
    {
        ArgumentNullException.ThrowIfNull(barriers);
        _all = [.. barriers];
        _byId = new Dictionary<int, BarrierMesh>(_all.Length);
        int tris = 0;
        foreach (BarrierMesh b in _all)
        {
            _byId[b.Id] = b;
            tris += b.Mesh?.TriangleCount ?? 0;
        }
        TotalTriangles = tris;
    }

    public BarrierMesh? Find(int id) => _byId.GetValueOrDefault(id);

    public void Write(BinaryWriter w)
    {
        w.Write(Magic);
        w.Write(FormatVersion);
        w.Write(_all.Length);
        foreach (BarrierMesh b in _all)
        {
            w.Write(b.Id);
            w.Write(b.Center.X);
            w.Write(b.Center.Y);
            w.Write(b.Center.Z);
            w.Write(b.HalfExtents.X);
            w.Write(b.HalfExtents.Y);
            w.Write(b.HalfExtents.Z);
            w.Write(b.Yaw);
            w.Write(b.BlocksSight);
            w.Write(b.Mesh is not null);
            b.Mesh?.Write(w);
        }
    }

    public static BarrierGeometryMap Read(BinaryReader r)
    {
        if (r.ReadUInt32() != Magic || r.ReadInt32() != FormatVersion)
            throw new InvalidDataException("not a barrier geometry map");
        int count = r.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("invalid barrier count");
        BarrierMesh[] list = new BarrierMesh[count];
        for (int i = 0; i < count; i++)
        {
            int id = r.ReadInt32();
            Vector3 center = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            Vector3 half = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float yaw = r.ReadSingle();
            bool blocksSight = r.ReadBoolean();
            TriangleMesh? mesh = r.ReadBoolean() ? TriangleMesh.Read(r) : null;
            list[i] = new BarrierMesh(id, center, half, yaw, blocksSight, mesh);
        }
        return new BarrierGeometryMap(list);
    }

    public static BarrierGeometryMap FromJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        List<BarrierMesh> barriers = [];
        if (!doc.RootElement.TryGetProperty("barriers", out JsonElement list))
            return new BarrierGeometryMap(barriers);
        foreach (JsonElement item in list.EnumerateArray())
        {
            int id = item.GetProperty("id").GetInt32();
            bool blocksSight = !item.TryGetProperty("blocks_sight", out JsonElement bs) || bs.GetBoolean();
            JsonElement obb = item.GetProperty("obb");
            Vector3 center = new(obb.GetProperty("x").GetSingle(), obb.GetProperty("y").GetSingle(), obb.GetProperty("z").GetSingle());
            Vector3 half = new(obb.GetProperty("half_x").GetSingle(), obb.GetProperty("half_y").GetSingle(), obb.GetProperty("half_z").GetSingle());
            float yaw = obb.TryGetProperty("yaw", out JsonElement yEl) ? yEl.GetSingle() : 0f;

            TriangleMesh? mesh = null;
            if (item.TryGetProperty("vertices", out JsonElement vEl) && item.TryGetProperty("triangles", out JsonElement tEl)
                && vEl.GetArrayLength() > 0 && tEl.GetArrayLength() > 0)
            {
                Vector3[] verts = new Vector3[vEl.GetArrayLength()];
                int vi = 0;
                foreach (JsonElement v in vEl.EnumerateArray())
                    verts[vi++] = new Vector3(v[0].GetSingle(), v[1].GetSingle(), v[2].GetSingle());

                int[] tris = new int[tEl.GetArrayLength() * 3];
                int ti = 0;
                foreach (JsonElement tri in tEl.EnumerateArray())
                {
                    tris[ti++] = tri[0].GetInt32();
                    tris[ti++] = tri[1].GetInt32();
                    tris[ti++] = tri[2].GetInt32();
                }
                mesh = new TriangleMesh(verts, tris, bucketSize: 2f);
            }
            barriers.Add(new BarrierMesh(id, center, half, yaw, blocksSight, mesh));
        }
        return new BarrierGeometryMap(barriers);
    }
}
