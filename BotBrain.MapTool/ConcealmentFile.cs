using System.Numerics;
using System.Text.Json;
using BotBrain.Maps;

namespace BotBrain.MapTool;

/// <summary>
/// Reads soft-concealment volume descriptors (map tool <c>--concealment</c>):
/// <c>{"volumes": [{"shape": "box"|"cylinder"|"sphere", "kind": "generic"|"tall_grass"|"brush"|"canopy"|"soft_mesh",
/// "center": [x, y, z], "half_extents": [hx, hy, hz], "yaw": radians, "density": sigma}]}</c>,
/// brain axes (x, y on the ground, z up; yaw 0 along +x, counter-clockwise).
/// </summary>
internal static class ConcealmentFile
{
    public static ConcealmentMap Read(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("volumes", out JsonElement list))
            return new ConcealmentMap([]);

        static Vector3 Vec3(JsonElement e) => new(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());

        List<ConcealmentVolume> volumes = [];
        foreach (JsonElement v in list.EnumerateArray())
        {
            ConcealmentShape shape = ParseShape(v);
            ConcealmentKind kind = ParseKind(v);
            Vector3 center = Vec3(v.GetProperty("center"));
            Vector3 halfExtents;
            if (v.TryGetProperty("half_extents", out JsonElement he))
            {
                halfExtents = Vec3(he);
            }
            else
            {
                float radius = v.TryGetProperty("radius", out JsonElement r) ? r.GetSingle() : 1f;
                float halfH = v.TryGetProperty("half_height", out JsonElement hh) ? hh.GetSingle() : radius;
                halfExtents = new Vector3(radius, radius, halfH);
            }
            float yaw = v.TryGetProperty("yaw", out JsonElement y) ? y.GetSingle() : 0f;
            float density = v.TryGetProperty("density", out JsonElement d) ? d.GetSingle() : 1f;
            volumes.Add(new ConcealmentVolume(shape, center, halfExtents, yaw, density, kind));
        }
        return new ConcealmentMap(volumes);
    }

    private static ConcealmentShape ParseShape(JsonElement v)
    {
        if (!v.TryGetProperty("shape", out JsonElement s))
            return ConcealmentShape.Box;
        if (s.ValueKind == JsonValueKind.Number)
            return (ConcealmentShape)s.GetByte();
        return s.GetString()?.ToLowerInvariant() switch
        {
            "cylinder" => ConcealmentShape.Cylinder,
            "sphere" => ConcealmentShape.Sphere,
            _ => ConcealmentShape.Box,
        };
    }

    private static ConcealmentKind ParseKind(JsonElement v)
    {
        if (!v.TryGetProperty("kind", out JsonElement k))
            return ConcealmentKind.Generic;
        if (k.ValueKind == JsonValueKind.Number)
            return (ConcealmentKind)k.GetByte();
        return k.GetString()?.ToLowerInvariant() switch
        {
            "tall_grass" or "tallgrass" or "grass" => ConcealmentKind.TallGrass,
            "brush" or "bush" or "hedge" => ConcealmentKind.Brush,
            "canopy" => ConcealmentKind.Canopy,
            "soft_mesh" or "softmesh" => ConcealmentKind.SoftMesh,
            _ => ConcealmentKind.Generic,
        };
    }
}
