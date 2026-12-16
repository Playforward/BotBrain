using System.Numerics;
using System.Text.Json;

namespace BotBrain.MapTool;

/// <summary>
/// Reads a level's traversal descriptors (map tool <c>--traversal</c>):
/// <c>{"ladders": [{"bottom": [x, y, z], "top": [x, y, z], "facing_yaw": radians, "bidirectional": true, "radius": 0.5}],
/// "water": [{"min": [x, y, z], "max": [x, y, z], "surface_z": z}], "vault": true}</c>, brain axes
/// (x, y on the ground, z up; yaw 0 along +x, counter-clockwise). A game's exporter writes it;
/// the brain never reads a game's own files.
/// </summary>
internal static class TraversalFile
{
    public static NavMeshBuild.TraversalSpec Read(string json, bool vault)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        static Vector3 V(JsonElement e) => new(e[0].GetSingle(), e[1].GetSingle(), e[2].GetSingle());
        List<NavMeshBuild.LadderSpec> ladders = [];
        if (root.TryGetProperty("ladders", out JsonElement ls))
            foreach (JsonElement l in ls.EnumerateArray())
                ladders.Add(new NavMeshBuild.LadderSpec(V(l.GetProperty("bottom")), V(l.GetProperty("top")),
                    l.TryGetProperty("facing_yaw", out JsonElement yaw) ? yaw.GetSingle() : 0f,
                    !l.TryGetProperty("bidirectional", out JsonElement bi) || bi.GetBoolean(),
                    l.TryGetProperty("radius", out JsonElement r) ? r.GetSingle() : 0.5f));
        List<NavMeshBuild.WaterSpec> water = [];
        if (root.TryGetProperty("water", out JsonElement ws))
            foreach (JsonElement w in ws.EnumerateArray())
                water.Add(new NavMeshBuild.WaterSpec(V(w.GetProperty("min")), V(w.GetProperty("max")), w.GetProperty("surface_z").GetSingle()));
        bool vaults = vault || (root.TryGetProperty("vault", out JsonElement vv) && vv.GetBoolean());
        return new NavMeshBuild.TraversalSpec(ladders, water, vaults ? new NavMeshBuild.VaultSpec() : null);
    }
}
