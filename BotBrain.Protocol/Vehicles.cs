namespace BotBrain.Protocol;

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
    /// Where a body gets in and out (2026-12-21), for a vehicle entered only there (a bunker with doors):
    /// offsets from the vehicle's position in its own frame, metres, as [forward, left, up] (forward
    /// along the vehicle's yaw). Empty: it is entered from anywhere within <see cref="ReachM"/>. With
    /// doors a body must stand within <see cref="DoorReachM"/> of one to get in, and a
    /// <see cref="SeatCommand"/> to get out names the door to leave by.
    /// </summary>
    public List<float[]> Doors { get; set; } = [];
    /// <summary>How close to a door a body must stand to get in by it, metres.</summary>
    public float DoorReachM { get; set; } = 2;
    /// <summary>
    /// What whoever is aboard gets while they are, in any seat (2026-12-28, optional): <see cref="EffectKinds.Heal"/> and
    /// <see cref="EffectKinds.Resupply"/>, the words the kit catalog uses. The body does the healing and refilling; the
    /// brain only decides to get in for it. Null or empty: nothing.
    /// </summary>
    public List<string>? OccupantEffects { get; set; }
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
    /// <summary>The control mode the seat gives: the <see cref="ControlContract.Name"/> of one of <see cref="Manifest.Controls"/>.</summary>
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
/// A gun's arc and heat. Its weapons are ordinary <see cref="KitEntrySpec"/>s
/// (rounds per second, range, projectile speed, blast). Heat: each shot adds
/// 1/<see cref="ShotsToOverheat"/>; once the gun stops firing it drains from
/// full to cold in <see cref="CoolS"/>; full heat locks the gun for
/// <see cref="OverheatS"/>. (How a game cools is its body's business; the
/// brain reads the heat the body reports.)
/// </summary>
public sealed class GunSpec
{
    /// <summary><see cref="KitEntrySpec.Id"/>s, the first in hand when mounting (<c>swap_weapon</c> changes it).</summary>
    public List<int> Items { get; set; } = [];
    /// <summary>Yaw arc, degrees, relative to the vehicle's facing (positive counter-clockwise); null all the way round.</summary>
    public float[]? YawDeg { get; set; }
    /// <summary>Pitch arc, degrees, positive up.</summary>
    public float[] PitchDeg { get; set; } = [-60, 60];
    public int ShotsToOverheat { get; set; }
    public float CoolS { get; set; }
    public float OverheatS { get; set; }
}
