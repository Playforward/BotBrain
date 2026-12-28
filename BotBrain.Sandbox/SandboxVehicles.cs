using BotBrain.BodyKit;
using System.Numerics;
using System.Text;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// The sandbox's vehicles and fixed guns, from a <c>--vehicles</c> file: the
/// classes as the manifest declares them (ATTACH-PROTOCOL 6.4), the guns'
/// weapons as manifest items, the turret look curve, where each vehicle
/// stands, and the sandbox's own numbers for the guns (damage, refire,
/// spread) that the brain is not told. Without the option there are no
/// vehicles and the sandbox plays exactly as before. A vehicle with a
/// driver moves by <see cref="GroundVehicle"/> (the kinematic model the reference game
/// body uses too), from the driver's wheel (axis 0) and pedals (axis 1), and
/// runs people over by the file's <c>run_over</c> numbers.
/// <code>
/// { "vehicles": [ VehicleSpec, ... ],
///   "items": [ ItemSheet, ... ],                 // the guns' weapons
///   "turret_look": LookSpec,                    // optional
///   "guns_sim": { "40": { "damage": 30, "refire_s": 0.065, "cone_min": 0.5, "cone_max": 1.0, "per_shot": 0.12, "recover": 4 } },
///   "placed": [ { "class": 0, "team": 1, "x": 0, "y": 0, "z": 0, "yaw_deg": 90, "eye_m": 2.4, "spawn_share": 0.3 } ] }
/// </code>
/// </summary>
internal sealed partial class SandboxVehicles
{
    public sealed class VehiclesFile
    {
        public List<VehicleSpec> Vehicles { get; set; } = [];
        public List<ItemSheet> Items { get; set; } = [];
        public LookSpec? TurretLook { get; set; }
        /// <summary>The buttons at a wheel or a stick: any of "fire", "boost", "handbrake". None unless named.</summary>
        public List<string> WheelActions { get; set; } = [];
        public Dictionary<string, GunSim> GunsSim { get; set; } = [];
        public List<Placed> Placed { get; set; } = [];
        /// <summary>What a vehicle does to someone it hits (the reference game's numbers by default [data]).</summary>
        public RunOverSim RunOver { get; set; } = new();
        /// <summary>The share of respawns that go into a vehicle players spawn into that has been driven forward, while one is [guess: people chose the APC nearest the fight].</summary>
        public float ForwardSpawnShare { get; set; } = 0.6f;
        /// <summary>A vehicle this far from where it was placed counts as driven forward, metres [guess].</summary>
        public float ForwardM { get; set; } = 40f;
        /// <summary>
        /// Vehicle damage (2026-12-01): each class's armour by class id, the reference game's
        /// rule (VehicleArmor.Reduce: damage up to the rating is stopped by the
        /// prevention share, above it the coverage share is) [data, the rule a
        /// guess]; the vehicle damage of a gear blast by item id at its centre;
        /// how long a destroyed vehicle stays gone before it is back at home, s
        /// (the wiki's 20 s, a wave).
        /// </summary>
        public Dictionary<string, ArmorSim> ArmorSim { get; set; } = [];
        public Dictionary<string, float> BlastVehicleSim { get; set; } = [];
        public float RespawnS { get; set; } = 20f;
        /// <summary>One repairer brings a vehicle from destroyed-low to whole in this many seconds, more go faster, never under the minimum [guess: the wiki's "short" repairs, about 20 s, vehicles among them].</summary>
        public float RepairS { get; set; } = 20f;
        public float MinRepairS { get; set; } = 8f;
        /// <summary>A teammate's share of a blast or a bullet on a vehicle (the reference game's FriendlyFireDamageMultiplier 0.5 [data]).</summary>
        public float FriendlyFire { get; set; } = 0.5f;
    }

    public sealed class ArmorSim
    {
        public float Rating { get; set; }
        public float Prevention { get; set; }
        public List<float> Coverage { get; set; } = [];

        public float Reduce(float damage) =>
            damage <= Rating ? damage * (1 - Prevention) : damage * (1 - (Coverage.Count > 0 ? Coverage[^1] : 0));
    }

    /// <summary>A hull as bullets and blasts meet it: a ball this far round a point this far above the vehicle's position [guess, as that game's body's].</summary>
    public const float HullRadius = 2.4f, HullMiddle = 1.3f;

    public sealed class RunOverSim
    {
        public float MinSpeed { get; set; } = 7f;
        public float Factor { get; set; } = 35f;
        public float TeamShare { get; set; } = 0.5f;
        public float TeamCap { get; set; } = 50f;
    }

    /// <summary>A gun weapon's damage to a person, refire, and its shot cone as the rifle's (GunSpread: the reference game's weapon spread, read the same way).</summary>
    public sealed class GunSim
    {
        public float Damage { get; set; } = 30;
        /// <summary>A bullet's damage to a vehicle, before its armour [data: the APC main guns 108–120].</summary>
        public float VehicleDamage { get; set; }
        public float RefireS { get; set; } = 0.1f;
        public float ConeMin { get; set; } = 0.5f;
        public float ConeMax { get; set; } = 1f;
        public float PerShot { get; set; } = 0.1f;
        public float Recover { get; set; } = 4f;
        public float AimScale { get; set; } = 1f;

        private GunSpread? _spread;
        public GunSpread Spread => _spread ??= new GunSpread { ConeMin = ConeMin, ConeMax = ConeMax, PerShot = PerShot, Moving = 0, Recover = Recover, AimScale = AimScale };
    }

    public sealed class Placed
    {
        public int Class { get; set; }
        public byte Team { get; set; }
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; } = float.NaN;
        public float YawDeg { get; set; }
        /// <summary>The gun's eye above the vehicle's position, metres [guess per class].</summary>
        public float EyeM { get; set; } = 2.2f;
        /// <summary>Its side's next player without one starts at its wheel (a race, a dogfight).</summary>
        public bool Crewed { get; set; }
        /// <summary>For a vehicle players spawn into (a bunker): the share of its team's respawns put in its last free seat.</summary>
        public float SpawnShare { get; set; }
        /// <summary>
        /// Instead of X, Y, Z: beside this objective (from the objectives file), <see cref="OffsetM"/>
        /// toward the nearest spawn of the other side, on the lowest floor there (the ground).
        /// For a synthetic bunker on a level whose own bunkers have no bot map.
        /// </summary>
        public int? NearObjective { get; set; }
        public float OffsetM { get; set; } = 10;
        /// <summary>A note for people reading the file (where it came from); the sandbox ignores it.</summary>
        public string? Note { get; set; }
        /// <summary>The level's spawn point it stands at (2026-12-02): what a carry objective names it by.</summary>
        public int? Point { get; set; }
        /// <summary>The squads (their numbers within the side) that may respawn in it when it is driven forward (the reference game: an APC's point is its squad's); absent: the whole side.</summary>
        public List<int>? Squads { get; set; }
        /// <summary>Shut until its team holds this objective, settled (a transport to be stolen and its hack); its loss undoes the hack.</summary>
        public int? OpensWith { get; set; }
    }

    public sealed class SimVehicle
    {
        public uint Id;
        public required VehicleSpec Spec;
        public byte Team;
        public Vector3 Position;
        public float Yaw, Health, EyeM, SpawnShare;
        public bool Crewed;
        public bool Alive = true;
        /// <summary>When it was destroyed (it comes back home <see cref="VehiclesFile.RespawnS"/> later).</summary>
        public float DiedAt;
        /// <summary>Where it was placed (it comes back there), and its motion when it can be driven (null for a fixed gun).</summary>
        public Vector3 Home;
        public float HomeYaw;
        public GroundVehicle? Motion;
        /// <summary>Its own handling, without boost or handbrake; and an aircraft's motion (SimAircraft.cs).</summary>
        public GroundVehicle.Handling? Usual;
        public FlyingVehicle? Air;
        public float BoostLeft = BoostFullS;
        public int DriverSeat = -1;
        public SimPlayer?[] Seats = [];
        public string[] Role = [];
        public bool[] Shielded = [];
        public int[] Gun = [];
        public int Point = -1;
        public int? OpensWith;
        public List<int>? Squads;
        /// <summary>Brought in to its objective: done with for the match, never back.</summary>
        public bool Retired;
    }

    /// <summary>Whether a team holds an objective, settled (the transport's hack): set by the simulation from its objectives.</summary>
    public Func<int, byte, bool>? Opened { get; set; }
    /// <summary>A vehicle that a hack opened is destroyed: the hack goes back (the objective's id).</summary>
    public Action<int, List<EventRecord>>? Lost { get; set; }

    /// <summary>The vehicle at a spawn point as a carry objective sees it, or null.</summary>
    public InteractObjectives.Carried? Carried(int point) =>
        All.FirstOrDefault(v => v.Point == point) is { } v
            ? new InteractObjectives.Carried(v.Id, v.Position, v.Team, v.DriverSeat >= 0 && v.Seats[v.DriverSeat] is not null, v.Alive && !v.Retired)
            : null;

    /// <summary>Brought in: everyone gets out beside it, and it is gone for the match.</summary>
    public void Retire(int point, GridMap map)
    {
        if (All.FirstOrDefault(v => v.Point == point) is not { } v)
            return;
        foreach (SimPlayer? p in v.Seats.ToArray())
            if (p is not null)
                GetOff(p, map);
        v.Retired = true;
        v.Alive = false;
        v.DiedAt = float.MaxValue;
        Delivered++;
    }

    public int Delivered;

    public const uint IdBase = 0x60000000;
    /// <summary>The default look curve of a gun: on-foot top turn, a little faster pitch, steeper curve (the reference game's numbers, all [guess]).</summary>
    public static readonly LookSpec DefaultTurretLook = new() { MaxTurnDegS = 220, MaxPitchDegS = 168, Deadzone = 0.1f, CurveExponent = 3 };

    public readonly VehiclesFile File;
    public readonly List<SimVehicle> All = [];
    public LookSpec TurretLook => File.TurretLook ?? DefaultTurretLook;

    // The sandbox's own tally, independent of the brain's.
    public int SeatTakes, SeatRefusals, GunShots, GunHits, GunKills, Overheats, SpawnedIn, GetOffs;
    /// <summary>Hulls are in the way of people on foot, as a game's are (the reference game's body refuses a step into one). Off: only a moving hull pushes them, as the recorded matches were played.</summary>
    public bool SolidOnFoot { get; set; }

    /// <summary>A step on foot kept out of the hulls: along them where it can, else none at all. One already inside may walk out.</summary>
    public Vector2 KeepOut(Vector2 from, Vector2 to)
    {
        if (!SolidOnFoot || !InHull(to, out Vector2 f) || InHull(from, out _))
            return to;
        Vector2 step = to - from, r = new(f.Y, -f.X);
        Vector2 alongSide = from + f * Vector2.Dot(step, f), alongEnd = from + r * Vector2.Dot(step, r);
        return !InHull(alongSide, out _) ? alongSide : !InHull(alongEnd, out _) ? alongEnd : from;
    }

    private bool InHull(Vector2 p, out Vector2 forward)
    {
        foreach (SimVehicle v in All)
        {
            if (!v.Alive || v.Motion is not { } m)
                continue;
            Vector2 d = p - new Vector2(m.Position.X, m.Position.Y), f = m.Forward, r = new(f.Y, -f.X);
            if (MathF.Abs(Vector2.Dot(d, f)) < m.Spec.HalfLength + GridMap.AgentRadius && MathF.Abs(Vector2.Dot(d, r)) < m.Spec.HalfWidth + GridMap.AgentRadius)
            {
                forward = f;
                return true;
            }
        }
        forward = default;
        return false;
    }

    /// <summary>Each side's play area, which its vehicles are held to; null for none.</summary>
    public IReadOnlyDictionary<int, PlayArea>? PlayAreas;
    /// <summary>Vehicle damage (2026-12-01): hits on vehicles by guns and by blasts, damage done through the armour, destroyed by team, back home, and repairs (seconds at work, health given back, made whole).</summary>
    public int GunVehicleHits, BlastVehicleHits, Respawns, RepairedWhole;
    public float VehicleDamageDone, RepairSeconds, RepairedHealth;
    public readonly int[] DestroyedOf = new int[4];
    /// <summary>The match clock as of the last vehicle step.</summary>
    private float _clock;
    public readonly SortedDictionary<string, int> Refused = [];

    private void Refuse(string why)
    {
        SeatRefusals++;
        Refused[why] = Refused.GetValueOrDefault(why) + 1;
    }
    public float GunnerSeconds, RiderSeconds;

    public SandboxVehicles(string path, GridMap map, IReadOnlyList<PlaceGoal>? objectives = null)
    {
        File = JsonSerializer.Deserialize<VehiclesFile>(System.IO.File.ReadAllBytes(path), Json.Options) ?? throw new InvalidDataException($"empty vehicles file {path}");
        uint n = 0;
        foreach (Placed p in File.Placed)
        {
            VehicleSpec spec = File.Vehicles.First(v => v.Id == p.Class);
            if (p.NearObjective is { } near && objectives?.FirstOrDefault(o => o.Id == near) is { } o)
                (p.X, p.Y, p.Z) = Beside(map, o, p.Team, p.OffsetM);
            float z = float.IsNaN(p.Z) ? map.GroundAt(new Vector2(p.X, p.Y)) : p.Z;
            SimVehicle v = new()
            {
                Id = IdBase | n++, Spec = spec, Team = p.Team, Position = new Vector3(p.X, p.Y, z), Yaw = p.YawDeg * MathF.PI / 180f,
                Health = spec.Health, EyeM = p.EyeM, SpawnShare = p.SpawnShare, Point = p.Point ?? -1, OpensWith = p.OpensWith, Squads = p.Squads,
            };
            List<string> roles = [];
            List<int> guns = [];
            List<bool> shielded = [];
            foreach (SeatSpec seat in spec.Seats)
                for (int i = 0; i < Math.Max(1, seat.Count); i++)
                {
                    roles.Add(seat.Role);
                    guns.Add(seat.Mode is "turret" or "drive" or "fly" && seat.Gun is { } g ? g : -1);
                    shielded.Add(seat.Shielded);
                }
            v.Home = v.Position;
            v.HomeYaw = v.Yaw;
            v.DriverSeat = roles.IndexOf("driver");
            if (spec.Moves && v.DriverSeat >= 0)
            {
                DriveSpec d = spec.Drive ?? new DriveSpec();
                if (spec.Fly is { } fly)
                    v.Air = NewAircraft(fly, v.Position, v.Yaw); // SimAircraft.cs
                else
                    v.Motion = new GroundVehicle(v.Usual = GroundVehicle.Handling.Of(d.TopSpeedMs, d.ReverseSpeedMs, d.AccelMs2, d.BrakeMs2, d.TurnRadiusM,
                        d.MaxYawDegS, d.LengthM, d.WidthM, d.LateralMs2 ?? 0, d.DriftS, spec.Class == "water"), v.Position, v.Yaw);
            }
            v.Role = [.. roles];
            v.Gun = [.. guns];
            v.Shielded = [.. shielded];
            v.Seats = new SimPlayer?[roles.Count];
            v.Crewed = p.Crewed;
            All.Add(v);
        }
    }

    /// <summary>A point beside an objective toward the other side's nearest spawn, on the lowest floor there.</summary>
    private static (float X, float Y, float Z) Beside(GridMap map, PlaceGoal o, byte team, float offset)
    {
        Vector2 at = new(o.X, o.Y);
        MapPoint[] enemy = [.. map.PointsOf(MapPointKind.Spawn).Where(s => s.Team != team)];
        Vector2 toward = enemy.Length == 0 ? Vector2.UnitX
            : Vector2.Normalize(enemy.OrderBy(s => Vector2.DistanceSquared(s.Position, at)).First().Position - at);
        // On the lowest floor there (the ground outside, where the reference game's bunkers stand), not an upper storey.
        Vector3 want = new(at + toward * offset, o.Z - 60f);
        if (map.Nav is { } nav && nav.Floor(want, out _, out Vector3 floor, across: 8f, below: 10f, above: 120f))
            return (floor.X, floor.Y, floor.Z);
        return (want.X, want.Y, map.GroundAt(new Vector2(want.X, want.Y)));
    }

    public void AddTo(Manifest manifest)
    {
        manifest.Controls.Add(new ControlContract { ModeId = (byte)ControlMode.Turret, Name = "turret", Locomotion = Locomotions.Turret, Actions = ["fire"], Look = TurretLook });
        manifest.Controls.Add(new ControlContract { ModeId = (byte)ControlMode.Ride, Name = "ride", Locomotion = Locomotions.Ride, Aiming = AimingKinds.None });
        if (All.Any(v => v.Motion is not null))
            manifest.Controls.Add(new ControlContract { ModeId = (byte)ControlMode.Drive, Name = "drive", Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None, Actions = File.WheelActions });
        if (All.Any(v => v.Air is not null))
            manifest.Controls.Add(new ControlContract { ModeId = (byte)ControlMode.Fly, Name = "fly", Locomotion = Locomotions.Air, Aiming = AimingKinds.None, Actions = File.WheelActions });
        manifest.Vehicles = File.Vehicles;
        manifest.KitCatalog.AddRange(File.Items.Where(i => manifest.KitCatalog.All(m => m.Id != i.Id)).Select(i => i.ToKit()).ToList());
    }

    public ControlMode ModeOf(SimPlayer p) =>
        p.Vehicle is not { } v ? ControlMode.FootShooter : p.Seat == v.DriverSeat && v.Air is not null ? ControlMode.Fly
        : p.Seat == v.DriverSeat && v.Motion is not null && v.Gun[p.Seat] >= 0 ? ControlMode.Drive : v.Gun[p.Seat] >= 0 ? ControlMode.Turret
        : p.Seat == v.DriverSeat && v.Motion is not null ? ControlMode.Drive : ControlMode.Ride;

    private GunSpec? GunOf(SimPlayer p) => p.Vehicle is { } v && v.Gun[p.Seat] >= 0 ? v.Spec.Guns[v.Gun[p.Seat]] : null;

    private GunSim SimOf(GunSpec gun) =>
        gun.Items.Count > 0 && File.GunsSim.TryGetValue(gun.Items[0].ToString(), out GunSim? sim) ? sim : new GunSim();

    /// <summary>The seat command: by the game's rules (the vehicle's team, a free seat, in reach), or refused.</summary>
    public void Seat(SimPlayer p, in CommandRecord c, GridMap map)
    {
        if (!p.Alive || p.Downed)
            return;
        if (c.TargetEntity == 0)
        {
            if (p.Vehicle is not null)
                GetOff(p, map, float.IsFinite(c.X) && c.X >= 0 ? (int)c.X : -1);
            return;
        }
        uint target = c.TargetEntity;
        SimVehicle? v = All.FirstOrDefault(x => x.Id == target);
        if (v is null || !v.Alive || (p.Vehicle != v && p.Vehicle is not null))
        {
            Refuse(v is null || !v.Alive ? "no such vehicle" : "in another vehicle");
            return;
        }
        if (p.Vehicle is null)
        {
            float flat = Vector2.Distance(p.Position, new Vector2(v.Position.X, v.Position.Y));
            // Up and down as the reference game's body allows (4 m up or down). Before 2026-12-21 3 m for all, and bunkers
            // refused 115-1,815 seats a match. One with doors (the reference game's bunker) is got into only at a door, as the reference game's body
            // does since 2026-12-21.
            float up = v.Spec.Moves ? 4f : 6f;
            if (p.Team != v.Team)
            {
                Refuse("other team");
                return;
            }
            if (v.Spec.Doors.Count > 0)
            {
                if (!AtDoor(p, v, map))
                {
                    Refuse("not at a door");
                    return;
                }
            }
            else if (flat > v.Spec.ReachM + 0.5f || MathF.Abs(p.Z - v.Position.Z) > up)
            {
                Refuse(flat > v.Spec.ReachM + 0.5f ? "out of reach" : "another floor");
                return;
            }
            if (v.OpensWith is { } opens && Opened?.Invoke(opens, v.Team) == false)
            {
                Refuse("shut until hacked");
                return;
            }
        }
        int seat = -1;
        if (!float.IsNaN(c.X))
            seat = (int)c.X;
        else
            for (int s = 0; s < v.Seats.Length && seat < 0; s++)
                if (v.Seats[s] is null && (c.Y == SeatCommand.AnyGunner ? v.Gun[s] >= 0 : v.Role[s] == "passenger"))
                    seat = s;
        if (seat < 0 || seat >= v.Seats.Length || v.Seats[seat] is not null || (v.Role[seat] == "driver" && v.Motion is null && v.Air is null))
        {
            Refuse(seat < 0 || seat >= v.Seats.Length ? "no such seat" : v.Seats[seat] is not null ? "seat taken" : "driver's seat");
            return;
        }
        // A gun is manned from inside (the reference game's body since 2026-12-21): from on foot, in by a free passenger seat, then
        // over to the gun 0.6-1.2 s later.
        if (p.Vehicle is null && v.Gun[seat] >= 0 && seat != v.DriverSeat)
        {
            int entry = Array.FindIndex(v.Role, r => r == "passenger");
            for (int s2 = 0; s2 < v.Seats.Length; s2++)
                if (v.Role[s2] == "passenger" && v.Seats[s2] is null)
                {
                    entry = s2;
                    break;
                }
            if (entry >= 0 && v.Seats[entry] is null)
            {
                Put(p, v, entry);
                SeatTakes++;
                _switches.RemoveAll(w => w.P == p);
                _switches.Add((p, v, seat, _clock + 0.6f + 0.6f * ((p.Id * 0.6180339f) % 1f)));
                return;
            }
        }
        Put(p, v, seat);
        SeatTakes++;
        if (seat == v.DriverSeat)
            WheelTakes++;
    }

    /// <summary>Riders who got in by a door, moving to the gun they came for (the reference game's body: in, then a seat change).</summary>
    private readonly List<(SimPlayer P, SimVehicle V, int Seat, float Due)> _switches = [];

    public int SeatSwitches, DoorEntries, DoorExits;

    private void DoSwitches()
    {
        for (int i = _switches.Count - 1; i >= 0; i--)
        {
            (SimPlayer p, SimVehicle v, int seat, float due) = _switches[i];
            if (due > _clock)
                continue;
            _switches.RemoveAt(i);
            if (!p.Alive || p.Vehicle != v)
                continue;
            if (v.Seats[seat] is not null)
            {
                seat = -1;
                for (int s = 0; s < v.Seats.Length && seat < 0; s++)
                    if (v.Seats[s] is null && v.Gun[s] >= 0)
                        seat = s;
            }
            if (seat < 0)
                continue;
            Put(p, v, seat);
            SeatSwitches++;
        }
    }

    /// <summary>A door's floor (the reference game's bunker: a dismount point, its offset [forward, left, up] turned by the yaw), or null.</summary>
    private static Vector3? DoorFloor(SimVehicle v, int door, GridMap map)
    {
        if ((uint)door >= (uint)v.Spec.Doors.Count)
            return null;
        float[] o = v.Spec.Doors[door];
        Vector2 f = new(MathF.Cos(v.Yaw), MathF.Sin(v.Yaw)), l = new(-f.Y, f.X);
        Vector2 at = new Vector2(v.Position.X, v.Position.Y) + f * o[0] + l * o[1];
        float z = v.Position.Z + (o.Length > 2 ? o[2] : 0);
        if (map.Nav is { } nav)
        {
            for (float down = 0; down <= 6f; down += 2f)
                if (nav.Snap(new Vector3(at, z - down), down == 0 ? 4f : 1.5f, out Vector3 floor))
                    return floor;
            return null;
        }
        return map.Collides(at.X, at.Y) ? null : new Vector3(at, map.GroundAt(at));
    }

    private static bool AtDoor(SimPlayer p, SimVehicle v, GridMap map)
    {
        for (int d = 0; d < v.Spec.Doors.Count; d++)
            if (DoorFloor(v, d, map) is { } floor && Vector2.Distance(p.Position, new Vector2(floor.X, floor.Y)) <= v.Spec.DoorReachM + 0.5f
                && MathF.Abs(p.Z - floor.Z) <= 2.5f)
                return true;
        return false;
    }

    public static void Put(SimPlayer p, SimVehicle v, int seat)
    {
        if (p.Vehicle is { } old)
            old.Seats[p.Seat] = null;
        v.Seats[seat] = p;
        p.Vehicle = v;
        p.Seat = seat;
        p.GunHeat = 0;
        p.GunLockedUntil = 0;
        p.FireCooldown = 0;
        p.Spread = 0;
        p.Velocity = default;
        Place(p);
    }

    /// <summary>A seated player is where the vehicle is (a gunner's eye at the gun), going where it goes.</summary>
    private static void Place(SimPlayer p)
    {
        SimVehicle v = p.Vehicle!;
        p.Position = new Vector2(v.Position.X, v.Position.Y);
        p.Z = v.Position.Z + v.EyeM - Simulation.Eye;
        p.Velocity = v.Motion?.Velocity ?? (v.Air is { } air ? new Vector2(air.Velocity.X, air.Velocity.Y) : default);
        if (p.Seat == v.DriverSeat && (v.Gun[p.Seat] < 0 || v.Air is not null))
            p.Yaw = v.Yaw; // the driver faces the way it drives
    }

    public void GetOff(SimPlayer p, GridMap map, int door = -1)
    {
        SimVehicle v = p.Vehicle!;
        v.Seats[p.Seat] = null;
        p.Vehicle = null;
        p.Seat = -1;
        GetOffs++;
        _switches.RemoveAll(w => w.P == p);
        // Out by the door it picked (the reference game's body since 2026-12-21: a bunker's dismount point).
        if (DoorFloor(v, door, map) is { } byDoor)
        {
            p.Position = new Vector2(byDoor.X, byDoor.Y);
            p.Z = byDoor.Z;
            p.Velocity = default;
            p.Polygon = 0;
            DoorExits++;
            return;
        }
        // Beside it, on the floor [guess: the dismount points are in the model].
        Vector2 side = new(MathF.Cos(v.Yaw + MathF.PI / 2), MathF.Sin(v.Yaw + MathF.PI / 2));
        Vector2 at = new Vector2(v.Position.X, v.Position.Y) + side * 2.5f;
        float z = v.Position.Z;
        p.Polygon = 0;
        // A fixed gun on a structure (the reference game's bunker, the gun on its roof): out 8-10 m on the ground that leads to
        // the side's spawn, as the reference game's bunker dismount points lie 6-10 m off [data]; not on the roof (2026-12-05).
        if (!v.Spec.Moves && map.Nav is { } fixedNav
            && map.PointsOf(MapPointKind.Spawn).FirstOrDefault(s => s.Team == p.Team) is { Kind: MapPointKind.Spawn } home)
        {
            List<Vector3> route = [];
            for (int k = 0; k < 16; k++)
            {
                float yaw = v.Yaw + k * MathF.Tau / 16;
                Vector2 out2 = new Vector2(v.Position.X, v.Position.Y) + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * (8f + k % 3);
                for (float dz = -7f; dz <= 0f; dz += 1.5f)
                    // Joined: walkable to from the spawn (2026-12-21: from the spot to the spawn was asked before, and the
                    // spawn floors on some big levels are only ever walked down from, so every exit failed and the riders
                    // were put out at the bunker's own height, in the air beside it, with no walk anywhere).
                    if (fixedNav.Snap(new Vector3(out2, z + dz), 1.5f, out Vector3 ground) && map.FindPath(map.PointAt(home), ground, route, 20000))
                    {
                        p.Position = new Vector2(ground.X, ground.Y);
                        p.Z = ground.Z;
                        p.Velocity = default;
                        return;
                    }
            }
        }
        if (map.Nav is { } nav)
        {
            // Either side, then behind and in front, further out, then under the hull: the first spot on the mesh.
            // Before 2026-12-21 one miss put the bot on the grid's ground (0 on mesh-only levels: Panama's riders
            // came out under the map and stood there, looking 80 degrees up, for the rest of the match).
            Vector2 c = new(v.Position.X, v.Position.Y), fwd = new(MathF.Cos(v.Yaw), MathF.Sin(v.Yaw));
            // Only a spot joined to the side's spawn: a scrap of floor under a bunker kept a gunner there all match.
            Vector2[] tries = [c + side * 2.5f, c - side * 2.5f, c - fwd * 4f, c + fwd * 4f, c + side * 4f, c - side * 4f,
                c + side * 7f, c - side * 7f, c - fwd * 8f, c + fwd * 8f, c];
            MapPoint? spawn = map.PointsOf(MapPointKind.Spawn).Cast<MapPoint?>().FirstOrDefault(s => s!.Value.Team == p.Team);
            List<Vector3> path = [];
            Vector3? first = null;
            bool joined = false;
            foreach (Vector2 t in tries)
            {
                // From the hull's height down: a fixed one's origin stands 4-5 m over its floor (2026-12-21).
                for (float dz = 0f; dz >= (v.Spec.Moves ? -3f : -7f) && !joined; dz -= 1.5f)
                {
                    if (!nav.Snap(new Vector3(t, z + dz), dz == 0f ? 4f : 1.5f, out Vector3 floor))
                        continue;
                    first ??= floor;
                    if (spawn is not { } sp || map.FindPath(map.PointAt(sp), floor, path, 20000))
                    {
                        first = floor;
                        joined = true;
                    }
                }
                if (joined)
                    break;
            }
            // None joined (a drop-zone spawn in the air has no route): the first spot on the mesh; none at all: the
            // hull's height, never the grid's ground.
            Vector3 put = first ?? new Vector3(at, z);
            p.Position = new Vector2(put.X, put.Y);
            p.Z = put.Z;
            p.Velocity = default;
            return;
        }
        else if (map.Collides(at.X, at.Y) && map.NearestFree(at, out int cx, out int cy))
        {
            at = map.CellCenter(cx, cy);
            z = map.GroundAt(at);
        }
        else
            z = map.GroundAt(at);
        p.Position = at;
        p.Z = z;
        p.Velocity = default;
    }

    /// <summary>
    /// Inside a hull: bullets and blasts do not reach them, only what destroys the vehicle
    /// (the reference game's body skips riders the same way). An unshielded gunner is outside it.
    /// </summary>
    public static bool Enclosed(SimPlayer q) => q.Vehicle is { } v && (v.Gun[q.Seat] < 0 || v.Shielded[q.Seat]);

    /// <summary>Dead or down: out of the seat where it sits (the body puts the corpse beside it).</summary>
    public static void Vacate(SimPlayer p)
    {
        if (p.Vehicle is not { } v)
            return;
        v.Seats[p.Seat] = null;
        p.Vehicle = null;
        p.Seat = -1;
    }

    /// <summary>A respawn into a vehicle players spawn into, by its share of the team's respawns.</summary>
    public bool SpawnIn(SimPlayer p, ref Rng rng, SimVehicle? chosen = null, bool chose = false)
    {
        if (All.Find(v => v.Crewed && v.Alive && v.Team == p.Team && v.DriverSeat >= 0 && v.Seats[v.DriverSeat] is null) is { } own)
        {
            Put(p, own, own.DriverSeat);
            SpawnedIn++;
            return true;
        }
        if (chosen is not null && ForwardFor(p).Contains(chosen))
        {
            Put(p, chosen, LastFree(chosen));
            SpawnedIn++;
            SpawnedForward++;
            return true;
        }
        // A vehicle driven forward draws respawns (people chose the spawn nearest the fight) [guess].
        List<SimVehicle> forward = chose ? [] : ForwardFor(p);
        if (forward.Count > 0 && rng.NextFloat() < File.ForwardSpawnShare)
        {
            SimVehicle v = forward[rng.NextInt(forward.Count)];
            Put(p, v, LastFree(v));
            SpawnedIn++;
            SpawnedForward++;
            return true;
        }
        foreach (SimVehicle v in All)
        {
            if (!v.Alive || v.Team != p.Team || v.SpawnShare <= 0 || rng.NextFloat() >= v.SpawnShare)
                continue;
            for (int s = v.Seats.Length - 1; s >= 0; s--)
            {
                if (v.Seats[s] is null && v.Role[s] != "driver")
                {
                    Put(p, v, s);
                    SpawnedIn++;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>The number of a player's squad within its side, -1 unknown (SandboxLeaders).</summary>
    public Func<SimPlayer, int>? SquadOf { get; set; }

    /// <summary>The vehicles driven forward that a player may respawn in: its side's, open to its squad, with room.</summary>
    public List<SimVehicle> ForwardFor(SimPlayer p)
    {
        int squad = SquadOf?.Invoke(p) ?? -1;
        return [.. All.Where(v => v.Alive && v.Team == p.Team && v.SpawnShare > 0 && v.Motion is not null
            && (v.Squads is not { } squads || squad < 0 || squads.Contains(squad))
            && Vector2.Distance(new Vector2(v.Position.X, v.Position.Y), new Vector2(v.Home.X, v.Home.Y)) > File.ForwardM && LastFree(v) >= 0)];
    }

    /// <summary>The last free seat other than the wheel, -1 none.</summary>
    private static int LastFree(SimVehicle v)
    {
        for (int s = v.Seats.Length - 1; s >= 0; s--)
            if (v.Seats[s] is null && v.Role[s] != "driver")
                return s;
        return -1;
    }

    public int WheelTakes, SpawnedForward, RunOvers, RunOverKills, HullPushes;
    public float DrivenSeconds, DrivenMeters;
    /// <summary>Per team: seconds summed over its drivable vehicles, and those seconds weighted by how far each stood from its home and from the nearest objective.</summary>
    public readonly float[] FleetSeconds = new float[4], FleetFromHome = new float[4], FleetToObjective = new float[4];
    private readonly Dictionary<(uint Vehicle, uint Player), float> _struckAt = [];

    /// <summary>
    /// One tick of every drivable vehicle, before the players': its driver's
    /// wheel and pedals through the kinematic model (no driver: it rolls to a
    /// stop), then anyone on foot it runs into: hurt by its speed as the reference game
    /// does it, and pushed out of the hull.
    /// </summary>
    public void StepVehicles(List<SimPlayer> players, float now, float dt, GridMap map, IReadOnlyList<Vector2> objectives, Action<SimPlayer, SimPlayer, float> damage, Func<Vector3, float, bool>? barrierBlocked = null)
    {
        _clock = now;
        DoSwitches();
        Span<GroundVehicle.Hull> others = stackalloc GroundVehicle.Hull[All.Count];
        foreach (SimVehicle v in All)
        {
            // the reference game's transport is not there until its console is hacked, and once lost not before the next hack
            // (the reference game's server's HeldBack, 2026-12-22); parked ones used to stand there to be shot at.
            bool shut = v.OpensWith is { } opens && Opened?.Invoke(opens, v.Team) == false;
            if (shut && v.Alive && v.Seats.All(p => p is null))
            {
                v.Alive = false;
                v.DiedAt = float.NegativeInfinity;
            }
            if (!shut && !v.Alive && !v.Retired && now - v.DiedAt >= File.RespawnS)
                BackHome(v);
        }
        foreach (SimVehicle v in All)
        {
            if (v.Air is not null && v.Alive)
                StepAircraft(v, map, dt, damage); // SimAircraft.cs
            if (v.Motion is not { } m || !v.Alive)
                continue;
            int n = 0;
            foreach (SimVehicle o in All)
                if (o != v && o.Alive)
                    others[n++] = o.Motion is { } om ? om.Footprint : new GroundVehicle.Hull(new Vector2(o.Position.X, o.Position.Y), o.Yaw, 2.5f, 2.5f);
            SimPlayer? driver = v.Seats[v.DriverSeat];
            // Only a bot's hands move it: a stand-in person's wander is for walking, not driving.
            bool hands = driver is { Kind: PlayerKind.Bot };
            float steer = hands ? driver!.MoveX : 0, pedal = hands ? driver!.MoveY : 0;
            Vector2 before = new(m.Position.X, m.Position.Y);
            Vector3 prevPos = m.Position;
            float prevYaw = m.Yaw;
            long prevPoly = m.Polygon;
            PressWheelButtons(v, m, hands ? driver! : null, dt);
            m.Step(map, steer, pedal, dt, others[..n]);
            if (barrierBlocked is not null && barrierBlocked(m.Position, m.Spec.HalfWidth) && !barrierBlocked(prevPos, m.Spec.HalfWidth))
            {
                m.Position = prevPos;
                m.Yaw = prevYaw;
                m.Polygon = prevPoly;
                m.Speed = 0f;
                m.Blocked = true;
                m.BlockedBy = "barrier";
            }
            if (PlayAreas is { } areas && areas.TryGetValue(v.Team, out PlayArea? area) && area.Leaves(before, new Vector2(m.Position.X, m.Position.Y)))
            {
                (m.Position, m.Speed, m.Blocked, m.BlockedBy) = (prevPos, 0f, true, "boundary"); // stopped at its side's border, as the reference game's are
            }
            v.Position = m.Position;
            v.Yaw = m.Yaw;
            if (driver is not null)
            {
                DrivenSeconds += dt;
                DrivenMeters += Vector2.Distance(before, new Vector2(m.Position.X, m.Position.Y));
            }
            int team = Math.Min((int)v.Team, FleetSeconds.Length - 1);
            Vector2 at = new(v.Position.X, v.Position.Y);
            FleetSeconds[team] += dt;
            FleetFromHome[team] += dt * Vector2.Distance(at, new Vector2(v.Home.X, v.Home.Y));
            FleetToObjective[team] += dt * (objectives.Count == 0 ? 0 : objectives.Min(o => Vector2.Distance(o, at)));
            if (MathF.Abs(m.Speed) > 0.3f)
                Strike(v, m, driver, players, now, damage);
        }
    }

    private void Strike(SimVehicle v, GroundVehicle m, SimPlayer? driver, List<SimPlayer> players, float now, Action<SimPlayer, SimPlayer, float> damage)
    {
        Vector2 at = new(m.Position.X, m.Position.Y), f = m.Forward, r = new(f.Y, -f.X);
        float hl = m.Spec.HalfLength + GridMap.AgentRadius, hw = m.Spec.HalfWidth + GridMap.AgentRadius;
        foreach (SimPlayer q in players)
        {
            if (!q.Alive || q.Downed || q.Vehicle is not null || MathF.Abs(q.Z - m.Position.Z) > 2.5f)
                continue;
            Vector2 d = q.Position - at;
            float along = Vector2.Dot(d, f), side = Vector2.Dot(d, r);
            if (MathF.Abs(along) > hl || MathF.Abs(side) > hw)
                continue;
            // Out of the hull, to the nearer side [guess: the game's physics pushes a body clear].
            q.Position = at + f * along + r * (side >= 0 ? hw + 0.05f : -hw - 0.05f);
            q.Polygon = 0;
            HullPushes++;
            float speed = MathF.Abs(m.Speed);
            if (driver is null || speed < File.RunOver.MinSpeed || now - _struckAt.GetValueOrDefault((v.Id, q.Id), -10f) < 1f)
                continue;
            _struckAt[(v.Id, q.Id)] = now;
            float hurt = File.RunOver.Factor * (speed - File.RunOver.MinSpeed);
            if (q.Team == driver.Team)
                hurt = MathF.Min(hurt * File.RunOver.TeamShare, File.RunOver.TeamCap);
            RunOvers++;
            bool alive = q.Alive;
            damage(q, driver, hurt);
            if (alive && !q.Alive)
                RunOverKills++;
        }
    }

    /// <summary>One tick of a seated player: the gun's turn curve and arc, the gun's heat and fire.</summary>
    public void Step(SimPlayer p, float now, float dt, List<SimPlayer> players, GridMap map, List<EventRecord> events, Action<SimPlayer, SimPlayer, float> damage, ref Rng rng)
    {
        Place(p);
        GunSpec? gun = GunOf(p);
        bool atWheel = p.Seat == p.Vehicle!.DriverSeat;
        if (gun is null)
        {
            RiderSeconds += dt;
            // A rider looks about at the foot curve; nothing else.
            p.Yaw = Wrap(p.Yaw - Curve(p.LookX, Simulation.Look) * Simulation.Look.MaxTurnDegS * MathF.PI / 180f * dt);
            return;
        }
        GunnerSeconds += dt;
        LookSpec look = TurretLook;
        SimVehicle v = p.Vehicle!;
        if (atWheel && LayWheelGun(p, v, gun, players)) // SimAircraft.cs: it points where the vehicle does
        {
        }
        else
        {
        p.Yaw = Wrap(p.Yaw - Curve(p.LookX, look) * look.MaxTurnDegS * MathF.PI / 180f * dt);
        p.Pitch += Curve(p.LookY, look) * look.MaxPitchDegS * MathF.PI / 180f * dt;
        p.Pitch = Math.Clamp(p.Pitch, gun.PitchDeg[0] * MathF.PI / 180f, gun.PitchDeg[^1] * MathF.PI / 180f);
        if (gun.YawDeg is [float lo, .., float hi])
            p.Yaw = Wrap(v.Yaw + Math.Clamp(Wrap(p.Yaw - v.Yaw), lo * MathF.PI / 180f, hi * MathF.PI / 180f));
        }
        // Heat: each shot adds 1/ShotsToOverheat; once the gun stops firing it drains from full in CoolS
        // [guess: only while not firing, or no gun in the data could ever lock]; full locks it for OverheatS.
        GunSim sim = SimOf(gun);
        bool locked = now < p.GunLockedUntil;
        if (!locked && now - p.GunLastShot > MathF.Max(0.2f, 2f * sim.RefireS))
            p.GunHeat = MathF.Max(0, p.GunHeat - dt / MathF.Max(0.1f, gun.CoolS));
        p.FireCooldown -= dt;
        p.Spread = sim.Spread.Settle(p.Spread, 0, dt);
        if ((p.Held & Simulation.BitFire) == 0 || locked || p.FireCooldown > 0)
            return;
        p.FireCooldown = sim.RefireS;
        p.GunLastShot = now;
        GunShots++;
        p.Shots++;
        p.FiredThisTick = true;
        if (gun.ShotsToOverheat > 0)
        {
            p.GunHeat += 1f / gun.ShotsToOverheat;
            if (p.GunHeat >= 1f)
            {
                p.GunHeat = 1f;
                p.GunLockedUntil = now + gun.OverheatS;
                Overheats++;
            }
        }
        Vector2 off = sim.Spread.Scatter(p.Spread, rng.NextFloat(), rng.NextFloat());
        p.Spread = MathF.Min(1f, p.Spread + sim.Spread.PerShot);
        float yaw = p.Yaw + off.X, pitch = p.Pitch + off.Y;
        Vector3 eye = new(p.Position, p.Z + Simulation.Eye);
        Vector3 aim = new(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch));
        float reach = map.Mesh?.Raycast(eye, aim, 300f) ?? map.Raycast(p.Position, new Vector2(aim.X, aim.Y), 300f);
        // A hull in the way first (the gun's own vehicle aside).
        SimVehicle? hull = HullAlong(eye, aim, ref reach, v);
        SimPlayer? hit = null;
        foreach (SimPlayer q in players)
        {
            // A passenger is inside: out of reach [guess]. A gunner is not, unless its seat is shielded.
            if (!q.Alive || q.Team == p.Team || (q.Vehicle is { } qv && (qv.Gun[q.Seat] < 0 || qv.Shielded[q.Seat])))
                continue;
            Vector2 d = q.Position - p.Position, flat = new(aim.X, aim.Y);
            float fl = flat.Length();
            if (fl < 1e-4f)
                continue;
            float along = Vector2.Dot(d, flat / fl);
            if (along <= 0 || d.LengthSquared() - along * along > GridMap.AgentRadius * GridMap.AgentRadius)
                continue;
            float distance = along / fl;
            float height = eye.Z + aim.Z * distance - q.Z;
            if (distance >= reach || height < 0 || height > Simulation.TallOf(q))
                continue;
            reach = distance;
            hit = q;
        }
        events.Add(new EventRecord { Kind = EventKind.Shot, A = p.Id, X = eye.X, Y = eye.Y, Z = eye.Z });
        if (hit is null && hull is not null)
        {
            GunVehicleHits++;
            Damage(hull, sim.VehicleDamage, p, events, damage);
            return;
        }
        if (hit is null)
            return;
        GunHits++;
        p.Hits++;
        bool alive = hit.Alive;
        damage(hit, p, sim.Damage);
        if (alive && !hit.Alive)
            GunKills++;
    }

    /// <summary>Damages a vehicle by an amount already through its armour. At 0 everyone aboard dies, and it is back home <see cref="VehiclesFile.RespawnS"/> later.</summary>
    public void Hurt(SimVehicle v, float amount, SimPlayer by, List<EventRecord> events, Action<SimPlayer, SimPlayer, float> damage)
    {
        if (!v.Alive || amount <= 0)
            return;
        v.Health = MathF.Max(0, v.Health - amount);
        VehicleDamageDone += amount;
        events.Add(new EventRecord { Kind = EventKind.Damage, A = v.Id, B = by.Id, Value = amount });
        if (v.Health > 0)
            return;
        v.Alive = false;
        v.DiedAt = _clock;
        DestroyedOf[Math.Min((int)v.Team, DestroyedOf.Length - 1)]++;
        if (v.OpensWith is { } opens)
            Lost?.Invoke(opens, events);
        foreach (SimPlayer? p in v.Seats.ToArray())
            if (p is not null)
                damage(p, by, 1000f);
        foreach (SimPlayer? p in v.Seats)
            if (p is not null)
                Vacate(p);
    }

    /// <summary>A hit's damage through the vehicle's armour (and halved on its own side), then <see cref="Hurt"/>.</summary>
    public void Damage(SimVehicle v, float raw, SimPlayer by, List<EventRecord> events, Action<SimPlayer, SimPlayer, float> damage)
    {
        float through = File.ArmorSim.TryGetValue(v.Spec.Id.ToString(), out ArmorSim? armor) ? armor.Reduce(raw) : raw;
        if (by.Team == v.Team)
            through *= File.FriendlyFire;
        Hurt(v, through, by, events, damage);
    }

    /// <summary>A gear blast on every vehicle near it, by the distance from the hull, through the armour (as that game's server does it).</summary>
    public void Blast(SimPlayer by, ItemSheet spec, Vector3 at, List<EventRecord> events, Action<SimPlayer, SimPlayer, float> damage)
    {
        if (!File.BlastVehicleSim.TryGetValue(spec.Id.ToString(), out float centre) || spec.BlastM <= 0)
            return;
        foreach (SimVehicle v in All)
        {
            if (!v.Alive)
                continue;
            float d = MathF.Max(0, Vector3.Distance(v.Position + new Vector3(0, 0, HullMiddle), at) - HullRadius);
            if (d >= spec.BlastM)
                continue;
            float half = MathF.Min(spec.BlastHalfM > 0 ? spec.BlastHalfM : spec.BlastM / 2, spec.BlastM);
            float share = d <= half ? 1 - 0.5f * d / MathF.Max(half, 1e-3f) : 0.5f * (spec.BlastM - d) / MathF.Max(spec.BlastM - half, 1e-3f);
            BlastVehicleHits++;
            Damage(v, centre * share, by, events, damage);
        }
    }

    /// <summary>The first living hull a ray meets within <paramref name="reach"/> (which it shortens), but <paramref name="own"/>; null for none.</summary>
    public SimVehicle? HullAlong(Vector3 from, Vector3 dir, ref float reach, SimVehicle? own = null)
    {
        SimVehicle? hit = null;
        foreach (SimVehicle v in All)
        {
            if (!v.Alive || v == own)
                continue;
            Vector3 c = v.Position + new Vector3(0, 0, HullMiddle) - from;
            float along = Vector3.Dot(c, dir);
            if (along <= 0 || along >= reach)
                continue;
            float off2 = c.LengthSquared() - along * along;
            if (off2 > HullRadius * HullRadius)
                continue;
            float enter = along - MathF.Sqrt(HullRadius * HullRadius - off2);
            if (enter < reach)
            {
                reach = MathF.Max(0, enter);
                hit = v;
            }
        }
        return hit;
    }

    /// <summary>A destroyed vehicle back at its home spot, whole and empty.</summary>
    private void BackHome(SimVehicle v)
    {
        v.Alive = true;
        v.Health = v.Spec.Health;
        v.Position = v.Home;
        v.Yaw = v.HomeYaw;
        if (v.Motion is { } m)
            v.Motion = new GroundVehicle(v.Usual ?? m.Spec, v.Home, v.HomeYaw);
        if (v.Air is not null)
            v.Air = NewAircraft(v.Spec.Fly!, v.Home, v.HomeYaw);
        Respawns++;
    }

    /// <summary>
    /// Repairs: every living player of a vehicle's side on foot within its
    /// reach, holding use_item with a repair item, mends it while it stands
    /// still; one takes <see cref="VehiclesFile.RepairS"/> for its whole
    /// health, more go faster, never under the minimum (as a structure's).
    /// </summary>
    public void StepRepairs(IReadOnlyList<SimPlayer> players, float now, uint useItemBit)
    {
        foreach (SimVehicle v in All)
        {
            if (!v.Alive || v.Health >= v.Spec.Health || v.Spec.Health <= 0 || v.Motion is { } m && MathF.Abs(m.Speed) > 0.5f)
                continue;
            float reach = MathF.Max(2.5f, v.Spec.ReachM) + 0.5f;
            int working = 0;
            foreach (SimPlayer p in players)
            {
                if (p.Alive && !p.Downed && p.Vehicle is null && p.Team == v.Team && (p.Held & useItemBit) != 0 && now >= p.BusyUntil
                    && Vector2.Distance(p.Position, new Vector2(v.Position.X, v.Position.Y)) <= reach
                    && p.Gear.Any(g => g.Spec.Use == "structure" && g.Spec.Effects?.Contains("repair") == true))
                    working++;
            }
            if (working == 0)
                continue;
            RepairSeconds += Simulation.Dt;
            float gain = v.Spec.Health * MathF.Min(working / File.RepairS, 1f / File.MinRepairS) * Simulation.Dt;
            gain = MathF.Min(gain, v.Spec.Health - v.Health);
            v.Health += gain;
            RepairedHealth += gain;
            if (v.Health >= v.Spec.Health)
                RepairedWhole++;
        }
    }

    /// <summary>The heat byte of a gunner's agent record (ATTACH-PROTOCOL: <see cref="TurretHeat"/>).</summary>
    public static ulong Heat(SimPlayer p, float now) =>
        now < p.GunLockedUntil ? TurretHeat.Locked : (ulong)Math.Clamp((int)(p.GunHeat * 254f), 0, 254);

    public void FillEntities(ObserveFrame frame)
    {
        foreach (SimVehicle v in All)
        {
            if (frame.EntityCount == frame.Entities.Length)
                Array.Resize(ref frame.Entities, frame.EntityCount * 2);
            frame.Entities[frame.EntityCount++] = new EntityRecord
            {
                Id = v.Id, Kind = EntityKind.Vehicle, Team = v.Team, Flags = v.Alive ? EntityFlags.Alive : EntityFlags.None,
                X = v.Position.X, Y = v.Position.Y, Z = v.Position.Z, Vx = v.Motion?.Velocity.X ?? v.Air?.Velocity.X ?? 0, Vy = v.Motion?.Velocity.Y ?? v.Air?.Velocity.Y ?? 0, Vz = v.Air?.Velocity.Z ?? 0,
                Yaw = v.Yaw, Pitch = v.Motion?.Pitch ?? v.Air?.Pitch ?? 0, Appearance = (ushort)v.Spec.Id, HeldItem = 0,
                Health = (byte)Math.Clamp(v.Spec.Health > 0 ? v.Health / v.Spec.Health * 254f : 254f, 0, 254),
            };
        }
    }

    public string Summary(float aliveMinutes) =>
        new StringBuilder(DriveSummary() + AirSummary())
            .Append($"  vehicles   {All.Count} placed; {SeatTakes} seats taken ({SpawnedIn} spawned in), {SeatRefusals} refused{(Refused.Count > 0 ? " (" + string.Join(", ", Refused.Select(r => $"{r.Value} {r.Key}")) + ")" : "")}, {GetOffs} got off ({DoorExits} by a chosen door), {SeatSwitches} moved from the seat they got in by to a gun; ")
            .Append($"{GunnerSeconds:F0} s on guns, {RiderSeconds:F0} s riding; gun shots {GunShots}, hits {GunHits} ({(GunShots > 0 ? 100f * GunHits / GunShots : 0):F1}%), kills {GunKills}, overheats {Overheats}")
            .Append($"\n  vehicle damage  hits by guns {GunVehicleHits}, by blasts {BlastVehicleHits}; {VehicleDamageDone:F0} through the armour; destroyed team 0 {DestroyedOf[0]}, team 1 {DestroyedOf[1]}; {Respawns} back home; "
                + $"repairs {RepairSeconds:F0} s at work, {RepairedHealth:F0} health given back, {RepairedWhole} made whole")
            .ToString();

    private string DriveSummary()
    {
        if (!All.Any(v => v.Motion is not null))
            return "";
        StringBuilder s = new($"  driving    {WheelTakes} wheels taken, {DrivenSeconds:F0} s driven, {DrivenMeters / 1000:F1} km; {SpawnedForward} respawns into a vehicle driven forward; "
            + $"{RunOvers} run over ({RunOverKills} killed), {HullPushes} pushes out of a hull; fleet, mean m from home / to the nearest objective:");
        for (int t = 0; t < FleetSeconds.Length; t++)
            if (FleetSeconds[t] > 0)
                s.Append($" team {t} {FleetFromHome[t] / FleetSeconds[t]:F0} / {FleetToObjective[t] / FleetSeconds[t]:F0}");
        return s.Append('\n').ToString();
    }

    private static float Curve(float stick, LookSpec look)
    {
        float a = MathF.Abs(stick);
        if (a <= look.Deadzone)
            return 0;
        float r = MathF.Min(1f, (a - look.Deadzone) / (1f - look.Deadzone));
        return MathF.Sign(stick) * MathF.Pow(r, look.CurveExponent);
    }

    private static float Wrap(float a)
    {
        while (a > MathF.PI)
            a -= 2 * MathF.PI;
        while (a < -MathF.PI)
            a += 2 * MathF.PI;
        return a;
    }
}
