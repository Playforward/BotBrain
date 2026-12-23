using System.Text.Json;
using BotBrain.Maps;

namespace BotBrain.MapTool;

/// <summary>
/// Reads a game's special moves (map tool <c>--moves</c>): the manifest's own <c>moves</c> list
/// (docs/ATTACH-PROTOCOL.md), so that a game writes them once. A file with a <c>moves</c> member or the bare list.
/// </summary>
internal static class MovesFile
{
    /// <param name="gravity">What a leap falls at when it does not say, m/s².</param>
    public static List<MoveShape> Read(string json, float gravity)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Object)
        {
            gravity = Number(root, "gravity_ms2") is > 0 and var g ? g : gravity;
            root = root.GetProperty("moves");
        }
        return [.. root.EnumerateArray().Select(m => Shape(m, gravity))];
    }

    private static MoveShape Shape(JsonElement m, float gravity) => new(m.GetProperty("id").GetString()!, Enum.Parse<MoveKind>(m.GetProperty("kind").GetString()!, ignoreCase: true))
    {
        Up = Number(m, "up_ms"),
        SecondUp = Number(m, "second_up_ms"),
        Gravity = Number(m, "gravity_ms2") is > 0 and var own ? own : gravity,
        Run = Number(m, "run_ms"),
        AirAccel = Number(m, "air_accel_ms2"),
        AirMax = Number(m, "air_max_ms"),
        Reach = Number(m, "reach_m"),
        Rise = Number(m, "rise_m"),
        Speed = Number(m, "speed_ms"),
        Sink = Number(m, "sink_ms"),
    };

    private static float Number(JsonElement m, string name) => m.TryGetProperty(name, out JsonElement v) ? v.GetSingle() : 0;
}
