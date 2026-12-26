using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BotBrain.Core;

/// <summary>
/// Four ways a crowd of bots can feel to play with, each a small <see cref="TuningProfile"/> file that says only what it changes. They
/// go underneath: a tuning file's own settings win over a preset's, and a game's own (its "titles" entry) win over both. A preset
/// moves the whole crowd; who is good, brave or stubborn in it stays as it was drawn. The numbers are [guess].
/// </summary>
public static class TuningPresets
{
    /// <param name="Name">What <c>--preset</c> takes.</param>
    /// <param name="Label">What a page shows.</param>
    /// <param name="Json">The settings that differ from the brain's own, as a tuning file has them.</param>
    public sealed record Preset(string Name, string Label, string Does, string Json);

    public const string Default = "balanced";

    public static IReadOnlyList<Preset> All { get; } =
    [
        new(Default, "Balanced — 2010 Standard", "The bots as they were made: every skill, from newcomers to regulars.", "{}"),
        new("chill_pub", "Chill 2010 Pub", "A relaxed evening: a little slower, a little looser, and more people doing their own thing.", """
            {
              "pace": { "reaction": 1.2, "aim_time": 1.15, "trigger_ease": 1.25, "beats": 1.2, "stops": 1.35, "sprint_length": 0.9, "sprint_rest": 1.25, "sprint_pass_up": 1.2 },
              "motor": { "pace_sigma": 0.11, "step_drift_sigma": 0.32 },
              "individuality": {
                "steadiness": { "move_rad": 0.028, "move_scoped_rad": 0.062, "hip_rad": 0.016, "hip_move_rad": 0.016, "still_bias": 0.65 },
                "feelings": { "taste_spread": 0.65, "errand_team_share": 0.2, "own_walk_stop_share": 0.09 },
                "plans": { "away_share": 0.4 },
                "session": { "weights": [0.34, 0.06, 0.08, 0.06, 0.14, 0.32] }
              },
              "racing": { "slow_pace": 0.78, "quick_pace": 0.96, "most_mistake": 0.15 }
            }
            """),
        new("rookie_friendly", "Rookie Friendly", "Slower to notice you and wider with their shots, so that new players get to win fights.", """
            {
              "perception": { "close_threat_mult": 0.6, "fired_on_notice": 0.95, "near_ease": 0.5 },
              "combat": { "engage_hold_base": 1.6, "engage_hold_aggression": 1.8 },
              "pace": { "reaction": 1.6, "aim_time": 1.45, "trigger_ease": 1.3, "chase_from": 0.75, "sprint_rest": 1.15 },
              "individuality": {
                "steadiness": { "move_rad": 0.034, "move_scoped_rad": 0.075, "hip_rad": 0.02, "hip_scoped_rad": 0.045, "hip_move_rad": 0.02, "still_bias": 0.9, "move_bias": 1.0 },
                "session": { "weights": [0.42, 0.04, 0.10, 0.06, 0.14, 0.24] }
              },
              "commit": { "wave_min_staged": 4, "wave_cooldown_s": 40, "wave_pusher_max": 3, "assault_advance_bias": 1.0 },
              "racing": { "slow_pace": 0.72, "quick_pace": 0.92, "most_mistake": 0.18 }
            }
            """),
        new("sweaty_ranked", "Sweaty Ranked", "Quick hands, few idle moments, and a side that goes for the objective together.", """
            {
              "perception": { "fired_on_notice": 0.6 },
              "pace": { "reaction": 0.82, "aim_time": 0.88, "trigger_ease": 0.95, "beats": 0.7, "stops": 0.6, "sprint_length": 1.2, "sprint_rest": 0.8, "sprint_pass_up": 0.7, "careful_suppression": 1.0 },
              "motor": { "pace_sigma": 0.06, "step_drift_sigma": 0.2 },
              "individuality": {
                "steadiness": { "move_rad": 0.018, "move_scoped_rad": 0.042, "hip_rad": 0.01, "hip_move_rad": 0.01, "still_bias": 0.35, "move_bias": 0.65 },
                "feelings": { "errand_team_share": 0.06 },
                "plans": { "away_share": 0.2 },
                "session": { "weights": [0.44, 0.30, 0.05, 0.09, 0.05, 0.07] }
              },
              "objectives": { "front_share": 0.72 },
              "team_planner": { "ignore_loner": 0.4, "ignore_vibing": 0.4, "ignore_most": 0.25 },
              "commit": { "wave_stall_s": 4, "wave_cooldown_s": 18, "wave_pusher_max": 5 },
              "racing": { "slow_pace": 0.86, "quick_pace": 0.99, "most_mistake": 0.08 }
            }
            """),
    ];

    /// <summary>The preset of that name, or null. No name at all is the default.</summary>
    public static Preset? Find(string? name) =>
        string.IsNullOrWhiteSpace(name) ? All[0] : All.FirstOrDefault(p => p.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>A preset as a tuning file, to be read by <see cref="TuningProfile.LoadFromJson"/> or laid under another one.</summary>
    public static string ToJson(string? name) => (Find(name) ?? throw new ArgumentException($"no preset called {name}", nameof(name))).Json;

    /// <summary>A preset with a tuning file on top, either of which may be absent.</summary>
    public static TuningProfile Load(string? preset, string? path, string? title = null) => Find(preset) is { } p && p.Name == Default
        ? TuningProfile.Load(path, title)
        : Over(ToJson(preset), string.IsNullOrWhiteSpace(path) ? "" : File.ReadAllText(path, Encoding.UTF8), title);

    /// <summary>What <paramref name="over"/> sets, and <paramref name="under"/> for the rest.</summary>
    internal static TuningProfile Over(string under, string over, string? title = null)
    {
        JsonObject all = Read(under);
        TuningProfile.MergeObjects(all, Read(over));
        return TuningProfile.LoadFromJson(all.ToJsonString(), title);
    }

    private static JsonObject Read(string json) => string.IsNullOrWhiteSpace(json) ? [] : JsonNode.Parse(
        json, new JsonNodeOptions { PropertyNameCaseInsensitive = true }, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject ?? [];
}
