using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotBrain.Protocol;

/// <summary>JSON encoding for the one-off messages (snake_case, as in the spec).</summary>
public static class Json
{
    /// <summary>All but the goals' own way, which that way itself is written with (<see cref="GoalSpecJsonConverter"/>).</summary>
    internal static readonly JsonSerializerOptions Plain = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions Options = new(Plain) { Converters = { new GoalSpecJsonConverter() } };

    public static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Decode<T>(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<T>(payload, Options) ?? throw new InvalidDataException($"empty {typeof(T).Name}");
}

/// <summary>Ranks in a unit event's C and an ability's <see cref="LeaderSpec.Rank"/> (agreed 2026-11-29).</summary>
public static class Ranks
{
    public const int Member = 0, SquadLeader = 1, PlatoonLeader = 2, Commander = 3;
}

/// <summary>
/// An order's kind in an <c>order</c> event's Value, and the target forms an
/// ability command and an order event use (agreed 2026-11-29). An objective
/// is named as <see cref="ObjectiveFlag"/> | its id; anything else names an
/// entity; 0 names nothing (a cancel).
/// </summary>
public static class OrderKinds
{
    public const int Cancel = 0, Objective = 1, Entity = 2, Point = 3;
    public const uint ObjectiveFlag = 0x80000000;
}

/// <summary>
/// A discrete decision outside real-time play (spec section 4): body to
/// brain. Built so far: kind "loadout", offered for a seat whenever it is
/// about to (re)spawn, and (2026-12-10) kind "spawn_point", the spawn points
/// the seat may use next, each with its <see cref="ChoiceOption.Position"/>. The brain answers with <see cref="ChoiceReply"/>;
/// a body that hears nothing keeps <see cref="Current"/>.
/// </summary>
public sealed class ChoiceMessage
{
    public int Slot { get; set; }
    public string Kind { get; set; } = "";
    public List<ChoiceOption> Options { get; set; } = [];
    /// <summary>The option in force now (-1 for none yet).</summary>
    public int Current { get; set; } = -1;
}

/// <summary>One option of a choice. For a loadout: the manifest item ids it carries. For a spawn point: where it is.</summary>
public sealed class ChoiceOption
{
    public List<int> Items { get; set; } = [];
    /// <summary>
    /// For a <c>spawn_point</c> choice (agreed 2026-12-10): where the spawn
    /// is, x, y, z in the brain's frame (a parachute drop zone's height is
    /// in the air). Optional; absent (null) for every other kind.
    /// </summary>
    public float[]? Position { get; set; }
    /// <summary>Effects this seat cannot get from these items (a medkit's "revive" without the skill).</summary>
    public List<string>? Without { get; set; }
    /// <summary>A name for logs and the viewer only; the brain never reasons about it.</summary>
    public string? Label { get; set; }
    /// <summary>Optional spatial coordinates (x, y, z in the brain's frame) for spawn_point or spatial choices.</summary>
    public float? X { get; set; }
    public float? Y { get; set; }
    public float? Z { get; set; }
    /// <summary>Optional option kind (e.g. "base"|"forward"|"vehicle"|"parachute" for spawn_point, or vote/ready/rematch option kind).</summary>
    public string? Kind { get; set; }
    /// <summary>Whether the option is actively contested (e.g. enemies near a spawn point).</summary>
    public bool? Contested { get; set; }
    /// <summary>Seconds before taking effect (e.g. wave respawn delay).</summary>
    public float? DelayS { get; set; }
}

/// <summary>The brain's pick: brain to body.</summary>
public sealed class ChoiceReply
{
    public int Slot { get; set; }
    public string Kind { get; set; } = "";
    public int Option { get; set; }
}

public sealed class Welcome
{
    public int Protocol { get; set; } = Manifest.ProtocolVersion;
    public int WorldId { get; set; }
    public bool MapLoaded { get; set; }
    /// <summary>What of the manifest this brain can play, and what it will leave alone: "control_mode:name", "goal:kind", "capability:name", "perception:name".</summary>
    public List<string> Accepted { get; set; } = [];
    public List<string> Rejected { get; set; } = [];
    /// <summary>Why no match was opened, in words (<see cref="Manifest.Problems"/>, no map package); null when one was.</summary>
    public List<string>? Errors { get; set; }
}

public sealed class SeatsMessage
{
    public List<SeatInfo> Slots { get; set; } = [];
}

public sealed class SeatInfo
{
    public int Slot { get; set; }
    public int Team { get; set; }
}

public sealed class SeatTake
{
    public int Slot { get; set; }
    public string Name { get; set; } = "";
    public string AccountId { get; set; } = "";
    /// <summary>The bot's leadership standing, 0 to 1 (agreed 2026-11-29): a body that appoints leaders weighs its picks by it.</summary>
    public float? Leadership { get; set; }
    /// <summary>Party id shared by bots that queued together (absent/null for solo), so out-of-process bodies can group squads and spawns over the wire.</summary>
    public int? PartyId { get; set; }
    /// <summary>True when this bot plays as a lone wolf; absent/false otherwise.</summary>
    public bool? LoneWolf { get; set; }
    /// <summary>Optional 2–4 character clan tag shared by bots in the same party (absent/null for solos or untagged parties).</summary>
    public string? ClanTag { get; set; }
    /// <summary>Optional lowercase playstyle archetype hint (e.g. "medic", "camper", "gearhead", "menace", "breacher"); absent when null.</summary>
    public string? Archetype { get; set; }
    /// <summary>Optional competence/veterancy trait (-2 rookie to +2 veteran); absent when null.</summary>
    public float? Skill { get; set; }
    /// <summary>Optional game-agnostic role affinities in 0..1 (e.g. "medic", "engineer"); absent when null.</summary>
    public Dictionary<string, float>? Affinities { get; set; }
}

/// <summary>
/// Player metadata from body to brain (M5): display names and stable
/// account ids for non-bot players, sent when players join or change.
/// Upserts by <see cref="PlayerInfo.Entity"/>.
/// </summary>
public sealed class PlayersMessage
{
    public List<PlayerInfo> Players { get; set; } = [];
}

public sealed class PlayerInfo
{
    public uint Entity { get; set; }
    public string Name { get; set; } = "";
    public string AccountId { get; set; } = "";
    public int? Team { get; set; }
}

public sealed class SeatLeave
{
    public int Slot { get; set; }
    /// <summary>Optional reason when the brain initiates a leave (e.g. "rage_quit", "lobby_churn"); absent when null.</summary>
    public string? Reason { get; set; }
}

public sealed class PhaseMessage
{
    public string Phase { get; set; } = "";
    public int? Slot { get; set; }
    /// <summary>
    /// With phase "downed" (give_up; agreed 2026-11-22):
    /// seconds until the seat's team's next respawn wave, as it stands when
    /// the seat went down; absent when the game has no waves.
    /// </summary>
    public float? RespawnInS { get; set; }
}

/// <summary>A transient dynamic obstacle cylinder (e.g. a parked or wrecked vehicle hull).</summary>
public sealed class DynamicObstacleSpec
{
    public uint Id { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float RadiusM { get; set; }
    public float HeightM { get; set; }
}

/// <summary>Body to brain (<see cref="MessageType.NavBarriers"/>): changed barrier states and active dynamic obstacles.</summary>
public sealed class NavBarriersMessage
{
    public Dictionary<int, bool>? States { get; set; }
    public List<DynamicObstacleSpec>? Obstacles { get; set; }
}
