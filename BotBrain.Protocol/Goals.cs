using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotBrain.Protocol;

/// <summary>The match's goals (OBJECTIVES, body to brain): all of them, each time any changes in a way no event tells.</summary>
public sealed class GoalsMessage
{
    public List<GoalSpec> Goals { get; set; } = [];
}

/// <summary>
/// Something to win by. Each kind is a class of its own with the fields that kind has; on the wire the object's <c>kind</c> says
/// which it is (<see cref="Protocol.GoalKinds"/>). A kind the reader does not know becomes an <see cref="UnknownGoal"/>: it is
/// skipped and named, and the rest of the list is read as usual.
/// </summary>
public abstract class GoalSpec(string wireKind)
{
    /// <summary>What <c>kind</c> says on the wire; the converter writes it.</summary>
    [JsonIgnore]
    public string WireKind { get; } = wireKind;
    public int Id { get; set; }
    /// <summary>Nobody can work it any more, or not yet, whoever holds it.</summary>
    public bool Locked { get; set; }
    /// <summary>The goals that must be done first.</summary>
    public List<int> Requires { get; set; } = [];
    /// <summary>
    /// The squads whose area it is (agreed 2026-12-04): the body's squad numbers,
    /// as its unit events give them (<see cref="EventKind.Unit"/> B). A squad
    /// with an area keeps to it: its leader marks and orders only there, its
    /// members work and defend there first. Absent (null) for everyone's.
    /// </summary>
    public List<int>? Squads { get; set; }
    /// <summary>
    /// What it is worth to its side, 0-1 (agreed 2026-12-03): how much losing it costs, so repairs, charges and leaders' marks
    /// go to what matters first. Absent (null) where the body has nothing to say (a structure is then weighed as 0.5).
    /// </summary>
    public float? Value { get; set; }
}

/// <summary>The kinds of goal this version has.</summary>
public static class GoalKinds
{
    public const string CaptureZone = "capture_zone", InteractTarget = "interact_target", CarryItem = "carry_item", ScoreRace = "score_race",
        CourseRace = "course_race", LanePush = "lane_push", TraversalFinish = "traversal_finish";
}

/// <summary>A goal that is somewhere, and may be somebody's.</summary>
public abstract class PlaceGoal(string wireKind) : GoalSpec(wireKind)
{
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float Radius { get; set; }
    /// <summary>Owning team, 255 for none.</summary>
    public int OwnerTeam { get; set; } = 255;
    public float Progress { get; set; }
}

/// <summary>Ground that is held by standing on it.</summary>
public sealed class CaptureZoneGoal() : PlaceGoal(GoalKinds.CaptureZone);

/// <summary>A thing worked by holding a button at it.</summary>
public sealed class InteractTargetGoal() : PlaceGoal(GoalKinds.InteractTarget)
{
    /// <summary>
    /// Gear needed to work it (agreed 2026-11-22): "repair" is a structure its owner team repairs by holding <c>use_item</c> with
    /// a repair item; its <see cref="PlaceGoal.Progress"/> is then its integrity (1 whole, 0 destroyed). Null: bare hands.
    /// </summary>
    public string? Tool { get; set; }
}

/// <summary>A thing to bring to X, Y, Z.</summary>
public sealed class CarryItemGoal() : PlaceGoal(GoalKinds.CarryItem)
{
    /// <summary>The thing: an entity.</summary>
    public uint AttachedEntity { get; set; }
    /// <summary>
    /// It is a flag, a battery, a bomb (agreed 2026-12-23): taken by walking onto it and brought here on foot. The entity's
    /// <see cref="EntityRecord.Parent"/> is whoever has it, 0 while it lies about. False: a vehicle, driven here.
    /// </summary>
    public bool ByHand { get; set; }
    /// <summary>
    /// With <see cref="ByHand"/>: the one team that scores by bringing it here. A thing either side may take is one
    /// goal for each side, with the same entity. Absent (null) for whichever team brings it.
    /// </summary>
    public int? ForTeam { get; set; }
}

/// <summary>
/// The first to a score, or the most when the time is up (agreed 2026-12-23). The scores come as <see cref="EventKind.Score"/>
/// events; a body that sends none has its kills counted.
/// </summary>
public sealed class ScoreRaceGoal() : GoalSpec(GoalKinds.ScoreRace)
{
    /// <summary>The score that ends the match, and the seconds left when this is sent. Null: not known, or no such limit.</summary>
    public float? Target { get; set; }
    public float? TimeLeftS { get; set; }
}

/// <summary>
/// A race past points in order (2026-12-23). While <see cref="GoalSpec.Locked"/> it has not started. Who has passed what comes as
/// <see cref="EventKind.Checkpoint"/> events; a body that sends none has the brain count for itself.
/// </summary>
public sealed class CourseRaceGoal() : GoalSpec(GoalKinds.CourseRace)
{
    /// <summary>The points in order, each [x, y, z, half the width it may be passed in], metres.</summary>
    public List<float[]> Points { get; set; } = [];
    /// <summary>How many times round; the last point leads back to the first. Null or 0: once, from the first to the last.</summary>
    public int? Laps { get; set; }
    public float? TimeLeftS { get; set; }
}

/// <summary>One lane between two sides' bases: waves of minions meet along it, towers stand on it, and the core at the far end wins the match.</summary>
public sealed class LanePushGoal() : GoalSpec(GoalKinds.LanePush)
{
    /// <summary>The two teams: the way runs from the first's base to the second's.</summary>
    public int FromTeam { get; set; }
    public int ToTeam { get; set; } = 1;
    /// <summary>Points along the lane, each [x, y, z], from the first team's base to the second's.</summary>
    public List<float[]> Waypoints { get; set; } = [];
    /// <summary>What stands on it, along the way: an entity's Alive flag says whether it still does.</summary>
    public List<LaneTowerSpec> Towers { get; set; } = [];
    /// <summary>Seconds between waves, and to the next one when this is sent. Null: not known.</summary>
    public float? WaveEveryS { get; set; }
    public float? NextWaveInS { get; set; }
}

public sealed class LaneTowerSpec
{
    public uint Entity { get; set; }
    public int Team { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    /// <summary>How far it shoots, metres.</summary>
    public float AttackRangeM { get; set; }
    /// <summary>Its side's last: the match is over when it falls.</summary>
    public bool Core { get; set; }
}

/// <summary>Get to the end of a course: X, Y, Z is the gate.</summary>
public sealed class TraversalFinishGoal() : PlaceGoal(GoalKinds.TraversalFinish)
{
    /// <summary>Where a player who falls comes back once it has got so far, in order, each [x, y, z].</summary>
    public List<float[]> Checkpoints { get; set; } = [];
    /// <summary>Switches that must be held down together, a group for each thing they open: the ids of <see cref="EntityKind.Switch"/> entities.</summary>
    public List<uint[]>? CoopSwitchIds { get; set; }
    /// <summary>How many players must get there for it to count; null: each for itself.</summary>
    public int? PlayersNeeded { get; set; }
    public float? TimeLeftS { get; set; }
}

/// <summary>A goal of a kind the reader does not know: skipped, and reported by <see cref="RawKind"/>.</summary>
public sealed class UnknownGoal : GoalSpec
{
    public UnknownGoal(int id, string rawKind) : base(rawKind) => Id = id;
    [JsonIgnore]
    public string RawKind => WireKind;
}

/// <summary>
/// Reads and writes any <see cref="GoalSpec"/> with its <c>kind</c>, wherever in the object that stands. By hand, because the
/// serializer's own way refuses a list in which one object has <c>kind</c> anywhere but first, or a kind it does not know.
/// </summary>
public sealed class GoalSpecJsonConverter : JsonConverter<GoalSpec>
{
    private const string KindName = "kind";

    public override bool CanConvert(Type type) => typeof(GoalSpec).IsAssignableFrom(type);

    public override GoalSpec Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        JsonElement o = JsonElement.ParseValue(ref reader);
        if (o.ValueKind != JsonValueKind.Object)
            throw new JsonException($"a goal is an object, not {o.ValueKind}");
        string kind = o.TryGetProperty(KindName, out JsonElement k) ? k.ValueKind == JsonValueKind.String ? k.GetString()! : k.GetRawText() : "";
        GoalSpec goal = kind switch
        {
            GoalKinds.CaptureZone => Of<CaptureZoneGoal>(o),
            GoalKinds.InteractTarget => Of<InteractTargetGoal>(o),
            GoalKinds.CarryItem => Of<CarryItemGoal>(o),
            GoalKinds.ScoreRace => Of<ScoreRaceGoal>(o),
            GoalKinds.CourseRace => Of<CourseRaceGoal>(o),
            GoalKinds.LanePush => Of<LanePushGoal>(o),
            GoalKinds.TraversalFinish => Of<TraversalFinishGoal>(o),
            _ => new UnknownGoal(o.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out int n) ? n : 0, kind),
        };
        return type.IsInstanceOfType(goal) ? goal : throw new JsonException($"a \"{kind}\" goal is not a {type.Name}");
    }

    public override void Write(Utf8JsonWriter writer, GoalSpec value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString(KindName, value.WireKind);
        if (value is UnknownGoal)
            writer.WriteNumber("id", value.Id);
        else
            foreach (JsonProperty p in JsonSerializer.SerializeToElement(value, value.GetType(), Json.Plain).EnumerateObject())
                p.WriteTo(writer);
        writer.WriteEndObject();
    }

    private static T Of<T>(JsonElement o) where T : GoalSpec => o.Deserialize<T>(Json.Plain)!;
}
