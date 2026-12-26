namespace BotBrain.Protocol;

/// <summary>
/// One way a player can be in control: on foot, at a wheel, at a gun, in the air (<see cref="Manifest.Controls"/>). The body
/// gives each its own number, which is what <see cref="AgentRecord.ControlMode"/> and <see cref="EventKind.ControlMode"/> carry,
/// so a new game's modes need no change here.
/// </summary>
public sealed class ControlContract
{
    /// <summary>The <see cref="ModeId"/> of none: a body may send it for an agent that controls nothing.</summary>
    public const byte NoMode = 255;

    /// <summary>Its number on the wire, 0 to 254, the body's own choice and unique; <see cref="Protocol.ControlMode"/> has the usual ones.</summary>
    public byte ModeId { get; set; }
    /// <summary>Its name, unique: what <see cref="SeatSpec.Mode"/> refers to, and for logs.</summary>
    public string Name { get; set; } = "";
    /// <summary>How it gets about: one of <see cref="Locomotions"/>.</summary>
    public string Locomotion { get; set; } = Locomotions.Foot;
    /// <summary>What the look axes do: one of <see cref="AimingKinds"/>.</summary>
    public string Aiming { get; set; } = AimingKinds.Aim3D;
    /// <summary>What a person playing sees in this mode: one of <see cref="PerceptionModes"/>. Each mode has its own, since the camera changes with it.</summary>
    public string PerceptionMode { get; set; } = PerceptionModes.Fov3DLos;
    /// <summary>
    /// For a view that is not looked round in: how much of the world it shows round the player, metres, as [half the width, half
    /// the height] of the screen or [the reach] of the radar. Null: the game does not say.
    /// </summary>
    public float[]? ViewM { get; set; }
    /// <summary>Action names in bit order: the n-th name is bit n of <see cref="ActRecord.Held"/>.</summary>
    public List<string> Actions { get; set; } = [];
    public LookSpec Look { get; set; } = new();
    /// <summary>How tall a standing body is (2026-12-23). Null: the game does not say, and the brain takes a usual one.</summary>
    public BodySpec? Body { get; set; }
    public MoveSpec Move { get; set; } = new();
    /// <summary>What it can do besides walk, sprint and crouch: jumps, hooks, gliders, dashes. Null: nothing the game tells of.</summary>
    public List<MoveVerb>? Moves { get; set; }
    /// <summary>The handling of what is driven or flown in this mode where there is only one such thing; a <see cref="VehicleSpec"/>'s own come first.</summary>
    public DriveSpec? Drive { get; set; }
    public FlySpec? Fly { get; set; }
    /// <summary>With <see cref="AimingKinds.GroundCursor2D"/>: how far from the player the cursor is with an axis all the way over, metres.</summary>
    public float CursorRangeM { get; set; }
}

/// <summary>The usual values of <see cref="ControlContract.Locomotion"/>. ACT axes 0 and 1 are the move stick, a wheel and pedals, or a throttle (<see cref="DriveSpec"/>, <see cref="FlySpec"/>).</summary>
public static class Locomotions
{
    public const string Foot = "foot", Wheeled = "wheeled", Tracked = "tracked", Water = "water", Air = "air", Turret = "turret", Ride = "ride";
    /// <summary>Along a course seen from the side: axis 0 runs (+ along the course), axis 1 changes plane or climbs (+ away from the camera, up).</summary>
    public const string SideScroll = "sidescroll";
}

/// <summary>What ACT axes 2 and 3 do in a control mode.</summary>
public static class AimingKinds
{
    /// <summary>They turn the view, as <see cref="LookSpec"/> says.</summary>
    public const string Aim3D = "aim_3d";
    /// <summary>They are where the cursor is, not how fast it moves: its offset from the player, to its right and ahead of it, ±32767 for <see cref="ControlContract.CursorRangeM"/>.</summary>
    public const string GroundCursor2D = "ground_cursor_2d";
    public const string None = "none";
}

/// <summary>What a person sees of the world in a control mode.</summary>
public static class PerceptionModes
{
    /// <summary>Through the player's eyes: a field of view, and walls hide things.</summary>
    public const string Fov3DLos = "fov_3d_los";
    /// <summary>From behind the shoulder: more to the sides and the back; walls hide things.</summary>
    public const string ThirdPersonLos = "third_person_los";
    /// <summary>A track and a radar: who is near along the way, whatever is between.</summary>
    public const string TrackRadar = "track_radar";
    /// <summary>All that is on a screen seen from the side.</summary>
    public const string Screen25D = "screen_25d";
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
    /// <summary>A sprint only goes forward: with the stick held sideways or back the player runs as if the button were not held. False: any way.</summary>
    public bool SprintForwardOnly { get; set; }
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
    /// <summary>What pulls a leap down again, m/s²; 0: as everything in the game falls (<see cref="SpaceSpec.GravityMS2"/>).</summary>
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

/// <summary>The kinds of <see cref="MoveVerb"/>: up and over; drawn along a line to a ledge; down slowly and far; fast along the ground; sliding round a bend. Holding on to a
/// thing or a person is no move: it is a kit entry (<see cref="DeliveryKinds.GrabHold"/>).</summary>
public static class MoveKinds
{
    public const string Leap = "leap", Pull = "pull", Glide = "glide", Burst = "burst", Drift = "drift";
}

/// <summary>
/// Optional action names of a mode on foot for non-walk traversal
/// (agreed 2026-12-16): <see cref="Vault"/> over low cover, <see cref="Climb"/> onto or off a
/// ladder for a game that needs a press to mount (a body that mounts on contact leaves it out).
/// </summary>
public static class TraversalActions
{
    public const string Vault = "vault", Climb = "climb";
}
