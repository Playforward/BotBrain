using System.Text.Json;
using System.Text.Json.Serialization;

namespace BotBrain.Protocol;

/// <summary>JSON encoding for the one-off messages (snake_case, as in the spec).</summary>
public static class Json
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Encode<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T Decode<T>(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<T>(payload, Options) ?? throw new InvalidDataException($"empty {typeof(T).Name}");
}

/// <summary>What a body says about its game (spec section 5).</summary>
public sealed class Manifest
{
    public const int ProtocolVersion = 0;

    public int Protocol { get; set; } = ProtocolVersion;
    public string Title { get; set; } = "";
    public string Build { get; set; } = "";
    public string BodyKind { get; set; } = "server_side";
    public int TickHz { get; set; } = 30;
    public string Truth { get; set; } = "full";
    public string LookOutput { get; set; } = "stick";
    public Dictionary<string, ControlModeSpec> ControlModes { get; set; } = [];
    public TeamsSpec Teams { get; set; } = new();
    public List<ItemSpec> Items { get; set; } = [];
    /// <summary>What a player on foot can do besides walk, sprint and crouch (optional, 2026-12-23): jumps, hooks, gliders, dashes. Null: the game does not say.</summary>
    public List<MoveVerb>? Moves { get; set; }
    /// <summary>Vehicle classes, guns on them and fixed guns (agreed 2026-11-29); empty for a game without.</summary>
    public List<VehicleSpec> Vehicles { get; set; } = [];
    /// <summary>A leader's abilities: orders, reveals and strikes (spec 6.5); empty for a game without.</summary>
    public List<AbilitySpec> Abilities { get; set; } = [];
    /// <summary>Seconds after any strike before the same team's leaders may call another (a game-wide shared cooldown); 0 for none.</summary>
    public float StrikeSharedCooldownS { get; set; }
    public List<string> Objectives { get; set; } = [];
    public bool IdentityHidden { get; set; }
    public float? MinimapRangeM { get; set; }
    public float? FootstepRangeM { get; set; }
    public MapRef Map { get; set; } = new();
    public List<string> Capabilities { get; set; } = [];
    /// <summary>
    /// Custom loadouts, unlocks and profile cosmetics the game offers (agreed
    /// 2026-12-11, spec 5.4); null for a game whose bots only pick among the
    /// body's own kits. With it, the body may send <see cref="LoadoutStateMessage"/>
    /// for a seat and the brain answers with <see cref="LoadoutUpdateMessage"/>.
    /// </summary>
    public LoadoutRulesSpec? LoadoutRules { get; set; }
    /// <summary>Optional static toggleable volumes (gates, bridges, roadblocks) whose blocked state changes mid-match.</summary>
    public List<BarrierSpec>? Barriers { get; set; }
    /// <summary>
    /// The ground each side may stand on, for a game that holds players to it (agreed 2026-12-23); null or no
    /// entry for a side that may go anywhere on the map. The brain plans a side's ways and places inside its own.
    /// </summary>
    public List<PlayAreaSpec>? PlayAreas { get; set; }
    /// <summary>Optional snake_case <see cref="CalloutNames"/> supported by this game body; absent or empty emits zero <see cref="CommandKind.Callout"/> commands.</summary>
    public List<string>? Callouts { get; set; }
}

public sealed class ControlModeSpec
{
    /// <summary>Action names in bit order: the n-th name is bit n of <see cref="ActRecord.Held"/>.</summary>
    public List<string> Actions { get; set; } = [];
    public LookSpec Look { get; set; } = new();
    public MoveSpec Move { get; set; } = new();
    /// <summary>How tall a standing body is (2026-12-23). Absent/null: the game does not say, and the brain takes a usual one.</summary>
    public BodySpec? Body { get; set; }
}

/// <summary>Heights above the floor a body stands on, metres (2026-12-23).</summary>
public sealed class BodySpec
{
    /// <summary>Where it looks and shoots from, standing. 0 or absent: a usual body's, 1.6.</summary>
    public float EyeM { get; set; }
    /// <summary>The middle of its chest, standing. 0 or absent: in a usual body's proportion to the eye.</summary>
    public float ChestM { get; set; }
}

/// <summary>
/// How stick deflection becomes turn rate: below <see cref="Deadzone"/>
/// nothing; above it, rate = max × ((d − deadzone) / (1 − deadzone)) ^ exponent.
/// </summary>
public sealed class LookSpec
{
    public float MaxTurnDegS { get; set; } = 220;
    public float MaxPitchDegS { get; set; } = 140;
    public float Deadzone { get; set; } = 0.1f;
    public float CurveExponent { get; set; } = 2;
    public float AimScale { get; set; } = 1;
    public bool AimAssist { get; set; }
}

public sealed class MoveSpec
{
    public float WalkMS { get; set; } = 4.2f;
    public float SprintMS { get; set; } = 6.5f;
    public float CrouchMS { get; set; } = 2.0f;
    // Traversal speeds (agreed 2026-12-16, WO vertical traversal). 0 (or absent): the game does not say;
    // the brain uses its own [guess] where a map has the links that need one.
    /// <summary>Up or down a ladder, m/s.</summary>
    public float ClimbMS { get; set; }
    /// <summary>Swimming at the surface, m/s.</summary>
    public float SwimMS { get; set; }
    /// <summary>Across under an open canopy, m/s.</summary>
    public float ParachuteGlideMS { get; set; }
    /// <summary>Down under an open canopy, m/s.</summary>
    public float ParachuteDescentMS { get; set; }
    /// <summary>How hard things fall, m/s² (optional, 2026-12-23): games often fall faster than the earth's 9.81, which is taken when this is 0.</summary>
    public float GravityMS2 { get; set; }
}

/// <summary>
/// One way of getting about that takes a button (2026-12-23). The brain knows only the few <see cref="MoveKinds"/> and
/// the numbers; what the game calls it, and what it looks like, are the game's. The map tool is given the same list
/// (<c>--moves</c>) and finds where each one leads, so a new game's jump pack needs numbers here and no code.
/// </summary>
public sealed class MoveVerb
{
    /// <summary>Its name: the map package's links are looked up by it.</summary>
    public string Id { get; set; } = "";
    /// <summary>One of <see cref="MoveKinds"/>.</summary>
    public string Kind { get; set; } = MoveKinds.Leap;
    /// <summary>The action (of the control mode's list) that does it; empty: the one named as <see cref="Id"/>.</summary>
    public string Action { get; set; } = "";
    /// <summary>Only for whoever has this item on them (their loadout's items, or an <see cref="EventKind.Carries"/> event); null: everybody.</summary>
    public int? Item { get; set; }
    /// <summary>Seconds after one before the same player can do it again.</summary>
    public float CooldownS { get; set; }

    /// <summary>A leap: the speed up it starts with, and that of a second press in the air (0: none), m/s.</summary>
    public float UpMS { get; set; }
    public float SecondUpMS { get; set; }
    /// <summary>A leap: the speed across it is taken at (0: from a standstill), and how it is steered in the air (m/s² and top m/s).</summary>
    public float RunMS { get; set; }
    public float AirAccelMS2 { get; set; }
    public float AirMaxMS { get; set; }
    /// <summary>What pulls a leap down again, m/s²; 0: as everything in the game falls (<see cref="MoveSpec.GravityMS2"/>).</summary>
    public float GravityMS2 { get; set; }

    /// <summary>A pull: how far the hook reaches, and how far above the feet, metres.</summary>
    public float ReachM { get; set; }
    public float RiseM { get; set; }
    /// <summary>How fast a pull or a glide goes, m/s; a glide sinks at <see cref="SinkMS"/> meanwhile.</summary>
    public float SpeedMS { get; set; }
    public float SinkMS { get; set; }

    /// <summary>A burst: how many times the sprint, and for how long.</summary>
    public float SpeedMult { get; set; }
    public float DurationS { get; set; }
}

/// <summary>The kinds of <see cref="MoveVerb"/>: up and over; drawn along a line to a ledge; down slowly and far; fast along the ground.</summary>
public static class MoveKinds
{
    public const string Leap = "leap", Pull = "pull", Glide = "glide", Burst = "burst";
}

/// <summary>
/// Optional <c>foot_shooter</c> / <c>foot_melee_stealth</c> action names for non-walk traversal
/// (agreed 2026-12-16): <see cref="Vault"/> over low cover, <see cref="Climb"/> onto or off a
/// ladder for a game that needs a press to mount (a body that mounts on contact leaves it out).
/// </summary>
public static class TraversalActions
{
    public const string Vault = "vault", Climb = "climb";
}

public sealed class TeamsSpec
{
    public List<int> Ids { get; set; } = [];
    /// <summary>Pairs of team ids that are hostile to each other.</summary>
    public List<int[]> Hostile { get; set; } = [];
    /// <summary>Squad size for grouping teams; absent/null defaults to 8 (or <c>objectives.squad_size</c> in tuning).</summary>
    public int? SquadSize { get; set; }
    /// <summary>
    /// The share of a hit's damage a teammate takes (0 none, 1 all), when the
    /// game lets teammates hurt each other (2026-12-15). Absent/null: the game
    /// does not say, and the brain plays as if teammates cannot be hurt.
    /// </summary>
    public float? FriendlyFireShare { get; set; }
}

public sealed class ItemSpec
{
    public int Id { get; set; }
    public string Class { get; set; } = "";
    public string Fire { get; set; } = "";
    public int Mag { get; set; }
    public float ReloadS { get; set; }
    public float RoundsPerS { get; set; }
    public float[] RangeM { get; set; } = [];
    public float ProjectileMS { get; set; }
    public float BlastM { get; set; }

    // Gear (equipment E0 vocabulary, agreed 2026-11-22). An
    // item with a Use is gear the brain may decide to use; guns leave it null.
    // The brain reasons only about Use and Effects and the numbers, never an
    // item's name or a game's own ids.

    /// <summary>How it is used: "throw", "aim_fire", "self", "ally", "place", "structure" or "passive"; null for a gun.</summary>
    public string? Use { get; set; }
    /// <summary>
    /// What it does: any of "blast", "smoke", "blind", "gas", "heal", "revive", "repair", "reveal", "jam", or
    /// (agreed 2026-12-10) "resupply": not carried, but the item of a <c>pickup</c> entity that refills the
    /// ammunition of whoever stands within its <see cref="AreaM"/>; the pickup's team may use it (255 anyone).
    /// </summary>
    public List<string>? Effects { get; set; }
    /// <summary>Uses per life; 0 for no limit.</summary>
    public int Count { get; set; }
    /// <summary>Seconds after one use before the next.</summary>
    public float CooldownS { get; set; }
    /// <summary>Seconds the hands are busy using it (applying a heal, laying a mine).</summary>
    public float UseS { get; set; }
    /// <summary>Seconds the effect takes or lasts: a heal given over time, a cloud's life, a blinding.</summary>
    public float EffectS { get; set; }
    /// <summary>A thrown item's fuse, launch speed and the lift the game adds above the aim, degrees.</summary>
    public float FuseS { get; set; }
    public float ThrowMS { get; set; }
    public float LoftDeg { get; set; }
    /// <summary>Half-damage radius of a blast (<see cref="BlastM"/> is where it ends).</summary>
    public float BlastHalfM { get; set; }
    /// <summary>Radius of a cloud or other area the item leaves.</summary>
    public float AreaM { get; set; }
    /// <summary>How close the user must be to an ally, a structure or a spot to lay it.</summary>
    public float ReachM { get; set; }
    /// <summary>Share of full health one heal gives back, 0 to 1 (a revive's share is the body's: the seat's skills).</summary>
    public float HealShare { get; set; }
    /// <summary>What it is meant for: any of "person", "vehicle", "structure".</summary>
    public List<string>? Targets { get; set; }
    /// <summary>The most of these one player may have laid at once; 0 for no limit.</summary>
    public int MaxPlaced { get; set; }

    /// <summary>Optional vertical muzzle kick per shot, degrees (0 = unspecified / none).</summary>
    public float RecoilPitchDeg { get; set; }
    /// <summary>Optional horizontal muzzle kick sigma per shot, degrees (0 = unspecified / none).</summary>
    public float RecoilYawDeg { get; set; }
    /// <summary>Optional recoil recovery time constant, seconds (0 = default 0.25 s).</summary>
    public float RecoilRecoverS { get; set; }
}

/// <summary>
/// One vehicle class (agreed 2026-11-29). A vehicle in the match is an
/// entity of kind <c>vehicle</c> whose <c>appearance</c> is this
/// <see cref="Id"/>, with its team, health, facing and Alive flag. Whoever is
/// aboard carries <c>parent</c> (the vehicle), <c>seat</c> and <c>in_seat</c>;
/// a gunner's own record is the gun's eye (its position less the eye height)
/// and the gun's yaw and pitch.
/// </summary>
public sealed class VehicleSpec
{
    public int Id { get; set; }
    /// <summary>"emplacement", "wheeled", "tracked", "water" (a boat: it keeps to the map's water) or "air".</summary>
    public string Class { get; set; } = "";
    /// <summary>False for a gun that never moves (a bunker).</summary>
    public bool Moves { get; set; } = true;
    public float Health { get; set; }
    /// <summary>How close a body must stand to the vehicle's position to get in, metres.</summary>
    public float ReachM { get; set; } = 3;
    /// <summary>
    /// Where a body gets in and out (2026-12-21), for a vehicle entered only there (MAG's bunker):
    /// offsets from the vehicle's position in its own frame, metres, as [forward, left, up] (forward
    /// along the vehicle's yaw). Empty: it is entered from anywhere within <see cref="ReachM"/>. With
    /// doors a body must stand within <see cref="DoorReachM"/> of one to get in, and a
    /// <see cref="SeatCommand"/> to get out names the door to leave by.
    /// </summary>
    public List<float[]> Doors { get; set; } = [];
    /// <summary>How close to a door a body must stand to get in by it, metres.</summary>
    public float DoorReachM { get; set; } = 2;
    public List<SeatSpec> Seats { get; set; } = [];
    public List<GunSpec> Guns { get; set; } = [];
    /// <summary>How it drives, for a vehicle with a <c>drive</c> seat (2026-11-30); null when the body gives no numbers (the brain then uses its own defaults).</summary>
    public DriveSpec? Drive { get; set; }
    /// <summary>How it flies, for a vehicle with a <c>fly</c> seat (2026-12-23).</summary>
    public FlySpec? Fly { get; set; }
}

/// <summary>
/// An aircraft's handling, for the <c>fly</c> control mode (2026-12-23). In that mode ACT axis 0 turns it (+ right), axis 1
/// is the throttle (for one that hovers forward and back, its nose dipping as it goes; for a wing from its slowest speed
/// at −1 to its fastest at 1), axis 2 slides it sideways (+ right; one that hovers only) and axis 3 climbs (+ up). The body
/// turns that into its game's own sticks and moves the aircraft; the entity's yaw and pitch are its nose's.
/// </summary>
public sealed class FlySpec
{
    /// <summary>It can stand still in the air (a helicopter); otherwise it is a wing and must keep going.</summary>
    public bool Hover { get; set; } = true;
    public float TopSpeedMs { get; set; } = 30;
    /// <summary>A wing's slowest speed in the air, m/s; under it, it stays on the ground.</summary>
    public float MinSpeedMs { get; set; }
    public float SideSpeedMs { get; set; } = 10;
    /// <summary>How fast it goes up and down with the climb axis held, m/s.</summary>
    public float ClimbMs { get; set; } = 8;
    public float AccelMs2 { get; set; } = 8;
    public float TurnDegS { get; set; } = 60;
    /// <summary>How far its nose dips at full throttle (hover), or how steeply it may dive and climb (a wing), degrees.</summary>
    public float PitchDeg { get; set; } = 25;
    /// <summary>The highest it is let fly, as a height of the map (z), metres; null for no lid.</summary>
    public float? CeilingZ { get; set; }
    public float LengthM { get; set; } = 10;
    public float WidthM { get; set; } = 10;
    public float HeightM { get; set; } = 3;
}

/// <summary>
/// A ground vehicle's handling, for the <c>drive</c> control mode
/// (2026-11-30). In that mode ACT axis 0 is the steering (+ right, as the
/// move stick's x) and axis 1 the pedals (+ throttle, − brake and then
/// reverse once stopped, as a console's two triggers on one axis); axes 2 and
/// 3 are the free look. The brain plans its speed and its turns from these;
/// the vehicle itself is the body's (or its game's) to move.
/// </summary>
public sealed class DriveSpec
{
    /// <summary>The speed it cruises at with the throttle held, m/s.</summary>
    public float TopSpeedMs { get; set; } = 15;
    public float ReverseSpeedMs { get; set; } = 5;
    /// <summary>How fast it gathers speed on full throttle, and sheds it on full brake, m/s².</summary>
    public float AccelMs2 { get; set; } = 3;
    public float BrakeMs2 { get; set; } = 6;
    /// <summary>Its tightest turn at full lock, metres (radius of the path its middle follows).</summary>
    public float TurnRadiusM { get; set; } = 8;
    /// <summary>The fastest it turns, degrees a second, however fast it goes.</summary>
    public float MaxYawDegS { get; set; } = 50;
    /// <summary>The hull's length and width, metres: how much room it needs.</summary>
    public float LengthM { get; set; } = 6.5f;
    public float WidthM { get; set; } = 3f;
    /// <summary>The side pull it holds in a bend before it slides, m/s² (2026-12-23); null when the game does not say (the brain then goes by a careful person's).</summary>
    public float? LateralMs2 { get; set; }
    /// <summary>How long its way takes to follow its nose, seconds (2026-12-23): a boat slides on. 0: it goes where it points.</summary>
    public float DriftS { get; set; }
}

/// <summary>A seat, or <see cref="Count"/> alike in a row. Seat indexes count every one.</summary>
public sealed class SeatSpec
{
    /// <summary>"driver", "gunner" or "passenger".</summary>
    public string Role { get; set; } = "";
    /// <summary>The control mode the seat gives: "drive", "turret" or "ride".</summary>
    public string Mode { get; set; } = "";
    /// <summary>Index into the vehicle's <see cref="VehicleSpec.Guns"/>; null for none, or a gun the body gives no aim numbers for (the brain does not take it).</summary>
    public int? Gun { get; set; }
    public int Count { get; set; } = 1;
    /// <summary>
    /// Inside armour: whoever sits here can't be seen or shot, as a
    /// passenger can't; only the vehicle can be hurt. A passenger seat is
    /// always so; this says it of a driver's or gunner's seat.
    /// </summary>
    public bool Shielded { get; set; }
}

/// <summary>
/// A gun's arc and heat. Its weapons are ordinary <see cref="ItemSpec"/>s
/// (rounds per second, range, projectile speed, blast). Heat: each shot adds
/// 1/<see cref="ShotsToOverheat"/>; once the gun stops firing it drains from
/// full to cold in <see cref="CoolS"/>; full heat locks the gun for
/// <see cref="OverheatS"/>. (How a game cools is its body's business; the
/// brain reads the heat the body reports.)
/// </summary>
public sealed class GunSpec
{
    /// <summary>Manifest item ids, the first in hand when mounting (<c>swap_weapon</c> changes it).</summary>
    public List<int> Items { get; set; } = [];
    /// <summary>Yaw arc, degrees, relative to the vehicle's facing (positive counter-clockwise); null all the way round.</summary>
    public float[]? YawDeg { get; set; }
    /// <summary>Pitch arc, degrees, positive up.</summary>
    public float[] PitchDeg { get; set; } = [-60, 60];
    public int ShotsToOverheat { get; set; }
    public float CoolS { get; set; }
    public float OverheatS { get; set; }
}

/// <summary>
/// A leader's ability (spec 6.5). Using one is a <see cref="CommandRecord"/>
/// whose <see cref="CommandRecord.Kind"/> is <see cref="CommandKind.Ability"/>
/// and whose <see cref="CommandRecord.Id"/> is <see cref="Id"/>. The
/// body applies the game's rules (rank, side, cooldowns) and silently refuses
/// what they refuse; what it does arrives back as events: an <c>order</c>
/// event for an order or a reveal, a <c>strike</c> event when a strike is
/// called, and <c>explosion</c> or <c>damage</c> events where it lands.
/// </summary>
public sealed class AbilitySpec
{
    public int Id { get; set; }
    /// <summary>"order" (send a unit to an objective or a target), "reveal" (mark an enemy for the unit) or "strike" (an attack at a point).</summary>
    public string Effect { get; set; } = "";
    /// <summary>"objective", "entity" or "point".</summary>
    public string Target { get; set; } = "";
    /// <summary>For "entity" targets: the kinds that can be named, any of "person", "vehicle".</summary>
    public List<string>? Targets { get; set; }
    /// <summary>The lowest rank that has it: 1 squad leader, 2 platoon leader, 3 commander (<see cref="Ranks"/>).</summary>
    public int Rank { get; set; } = 1;
    /// <summary>The teams that have it; null or empty for every team.</summary>
    public List<int>? Teams { get; set; }
    /// <summary>Seconds before the same leader can use it again.</summary>
    public float CooldownS { get; set; }
    /// <summary>A strike: seconds from the call to the first blast, and how long it goes on.</summary>
    public float DelayS { get; set; }
    public float DurationS { get; set; }
    /// <summary>A strike's or a reveal's radius, metres: where it hurts, or what it shows.</summary>
    public float RadiusM { get; set; }
    /// <summary>A strike's damage at its centre, in the game's health units (a full person is 100); for judging, not exact.</summary>
    public float Damage { get; set; }
    /// <summary>A name for logs and the viewer only; the brain never reasons about it.</summary>
    public string? Label { get; set; }
}

/// <summary>Ranks in a unit event's C and an ability's <see cref="AbilitySpec.Rank"/> (agreed 2026-11-29).</summary>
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

public sealed class MapRef
{
    public string Id { get; set; } = "";
    public string Hash { get; set; } = "";
}

public sealed class Welcome
{
    public int Protocol { get; set; } = Manifest.ProtocolVersion;
    public int WorldId { get; set; }
    public bool MapLoaded { get; set; }
    public List<string> Accepted { get; set; } = [];
    public List<string> Rejected { get; set; } = [];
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

public sealed class ObjectivesMessage
{
    public List<ObjectiveInfo> Objectives { get; set; } = [];
}

public sealed class ObjectiveInfo
{
    public int Id { get; set; }
    public string Primitive { get; set; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float Radius { get; set; }
    /// <summary>Owning team, 255 for none.</summary>
    public int OwnerTeam { get; set; } = 255;
    public float Progress { get; set; }
    public List<int> Requires { get; set; } = [];
    public uint AttachedEntity { get; set; }
    /// <summary>Nobody can work it any more, whoever holds it (MAG locks Sabotage's uplinks once C opens). Added 2026-11-17; absent means false.</summary>
    public bool Locked { get; set; }
    /// <summary>
    /// Gear needed to work it (agreed 2026-11-22): "repair"
    /// is a structure its owner team repairs by holding <c>use_item</c> with a
    /// repair item; its <see cref="Progress"/> is then its integrity (1 whole,
    /// 0 destroyed). Absent for an ordinary objective.
    /// </summary>
    public string? Tool { get; set; }
    /// <summary>
    /// What the structure is worth to its side, 0-1 (agreed 2026-12-03): how much
    /// losing it costs, so repairs, charges and leaders' marks go to what matters
    /// first. Absent (null) for an ordinary objective, and for a structure the
    /// body has nothing to say about (weighed as 0.5).
    /// </summary>
    public float? Value { get; set; }
    /// <summary>
    /// The squads whose area it is (agreed 2026-12-04): the body's squad numbers,
    /// as its unit events give them (<see cref="EventKind.Unit"/> B). A squad
    /// with an area keeps to it: its leader marks and orders only there, its
    /// members work and defend there first. Absent (null) for everyone's.
    /// </summary>
    public List<int>? Squads { get; set; }
    /// <summary>
    /// <c>score_race</c> (agreed 2026-12-23): the score that ends the match, and the seconds left when this is sent.
    /// Absent: not known, or no such limit. The scores themselves come as <see cref="EventKind.Score"/> events; a
    /// body that sends none has its kills counted.
    /// </summary>
    public float? Target { get; set; }
    public float? TimeLeftS { get; set; }
    /// <summary>
    /// <c>carry</c> (agreed 2026-12-23): the thing carried (<see cref="AttachedEntity"/>) is a flag, a battery, a bomb:
    /// taken by walking onto it and brought to X, Y, Z within <see cref="Radius"/> on foot. The entity's
    /// <see cref="EntityRecord.Parent"/> is whoever has it, 0 while it lies about. Absent means false: a vehicle.
    /// </summary>
    public bool ByHand { get; set; }
    /// <summary>
    /// With <see cref="ByHand"/>: the one team that scores by bringing it here. A thing either side may take is one
    /// objective for each side, with the same entity. Absent (null) for whichever team brings it.
    /// </summary>
    public int? ForTeam { get; set; }
    /// <summary>
    /// <c>checkpoints</c> (2026-12-23): the points in order, each [x, y, z, half the width it may be passed in], metres.
    /// While <see cref="Locked"/> the race has not started. Who has passed what comes as <see cref="EventKind.Checkpoint"/>
    /// events; a body that sends none has the brain count for itself.
    /// </summary>
    public List<float[]>? Points { get; set; }
    /// <summary>How many times round; the last point leads back to the first. Absent or 0: once, from the first to the last.</summary>
    public int? Laps { get; set; }
}

/// <summary>One side's play area (<see cref="Manifest.PlayAreas"/>): an outline seen from above, the last corner joined to the first.</summary>
public sealed class PlayAreaSpec
{
    public int Team { get; set; }
    /// <summary>Corners in order round it, each [x, y], three or more. It may have notches, but does not cross itself.</summary>
    public List<float[]> Outline { get; set; } = [];
}

/// <summary>A toggleable volume declared in <see cref="Manifest.Barriers"/> (destructible gates, roadblocks, bridges).</summary>
public sealed class BarrierSpec
{
    public int Id { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float HalfX { get; set; }
    public float HalfY { get; set; }
    public float HalfZ { get; set; }
    public float Yaw { get; set; }
    public bool InitiallyBlocked { get; set; }
    public int? ObjectiveId { get; set; }
    /// <summary>Whether this barrier blocks sight and bullets when blocked (true for gates/fortifications, false for destroyed bridges).</summary>
    public bool BlocksSight { get; set; } = true;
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
