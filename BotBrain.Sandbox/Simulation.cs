using System.Numerics;
using System.Text;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

internal enum PlayerKind
{
    /// <summary>Driven by the brain.</summary>
    Bot,
    /// <summary>Stands in for a real person: wanders the map and counts as an observer.</summary>
    Human,
    /// <summary>Stands still. A target.</summary>
    Dummy,
}

internal sealed class SimPlayer
{
    public uint Id;
    public PlayerKind Kind;
    public int Slot = -1;
    public byte Team;
    public string Name = "";
    public Vector2? FixedSpawn;
    public float FixedYaw;

    public bool Alive;
    public Vector2 Position, Velocity;
    /// <summary>Height of the feet, and how fast they are falling.</summary>
    public float Z, FallSpeed;
    public float Yaw, Pitch, Health;
    public int Ammo, Reserve;
    public float ReloadTimer, FireCooldown, RespawnTimer, SinceDamage;
    /// <summary>With a profile: this life's body and gun (indices into it), full health, and rounds left in a burst.</summary>
    public int Body = -1, Gun = -1, BurstLeft;
    public float MaxHealth = 100f;
    public bool Sprinting, FiredThisTick;
    /// <summary>How spread the gun is, 0 (at rest) to 1; see <see cref="GunSpread"/>.</summary>
    public float Spread;
    /// <summary>On a map with a navigation mesh, the polygon of the floor it stands on (0: look it up).</summary>
    public long Polygon;
    /// <summary>Coming down from a drop zone under a canopy, to this floor (the MAG body's parachute).</summary>
    public bool Parachuting;
    public float LandZ;
    public long LandPolygon;

    // Controls, as last received.
    public float MoveX, MoveY, LookX, LookY;
    public uint Held;
    public uint LastActTick;

    // Wandering, for stand-in humans.
    public int WanderTarget = -1;
    public Vector2 WanderSteer;

    public int Kills, Deaths, Shots, Hits;
    public float Distance, AliveTime, StillTime, MaxYawStep;

    // Gear (SandboxGear.cs, only with --gear): the loadout picked (-1 none
    // yet), what it carries this life, until when its hands are busy, and a
    // running heal.
    public int Loadout = -1, Worn = -1;
    /// <summary>Down, not dead (with the gear file's downed rules): bleeding out until <see cref="BleedAt"/>, with the damage taken while down.</summary>
    public bool Downed;
    public float BleedAt, DownDamage;
    /// <summary>A launcher in the hands (item 5): its item (-1 none), since when raised, until when held up, and whether it has fired.</summary>
    public int LauncherId = -1;
    public float LauncherRaisedAt, LauncherUntil;
    public bool LauncherFired;
    public readonly List<SimGear> Gear = [];
    public float BusyUntil, HealLeft, HealRate;
    public int HealItem;
    /// <summary>The vehicle or fixed gun it sits in (SandboxVehicles.cs) and its seat; a gun's heat and lockout.</summary>
    public SandboxVehicles.SimVehicle? Vehicle;
    public int Seat = -1;
    public float GunHeat, GunLockedUntil, GunLastShot = -100;
}

internal sealed class ZoneState
{
    public int Id;
    public Vector2 Position;
    public float Radius;
    /// <summary>-1 is fully team 1's, +1 fully team 0's.</summary>
    public float Progress;
    public int Owner = 255;
    public int Captures;
}

/// <summary>
/// A small shooter that plays the part of a game. It knows nothing about
/// behaviour: it moves bodies from stick input, traces shots, and reports
/// what is true. This is also the first draft of the body kit (spec
/// section 10).
/// </summary>
internal sealed class Simulation
{
    public const int TickHz = 30;
    public const float Dt = 1f / TickHz;
    public const float Eye = 1.6f, BodyHeight = 1.8f, HeadHeight = 1.5f;
    public const int Magazine = 30, ReserveAmmo = 150;
    public const uint BitFire = 1, BitSprint = 2, BitReload = 4, BitInteract = 8, BitUseItem = 16, BitGiveUp = 32;

    public static readonly LookSpec Look = new() { MaxTurnDegS = 220, MaxPitchDegS = 140, Deadzone = 0.1f, CurveExponent = 2 };
    public static readonly MoveSpec Move = new();

    private readonly List<SimPlayer> _bots = [];
    private readonly List<MapPoint>[] _spawns = [[], [], []];
    private readonly List<MapPoint> _interest;
    private readonly Dictionary<int, FlowField> _wanderFields = [];
    private readonly float[] _scoreCarry = new float[2];
    private Rng _rng;

    public readonly GridMap Map;
    public readonly List<SimPlayer> Players = [];
    public readonly List<ZoneState> Zones = [];
    public readonly List<EventRecord> Events = [];
    public readonly int[] Score = new int[2];
    public uint Tick;
    /// <summary>Spawn waves (seconds) per team; null spawns each player on its own timer, as before.</summary>
    public WaveSpec? Waves;
    private readonly float[] _nextWave = new float[8];
    private readonly bool[] _waveNow = new bool[8];
    /// <summary>
    /// The match is over: the final objective went (as MAG's Sabotage: the
    /// defenders' last points with it), five seconds ago. The sandbox stops
    /// there, so a recording ends where a real match would.
    /// </summary>
    public bool Over => Interacts is { WonAt: >= 0 } won && Tick / (float)TickHz > won.WonAt + 5f;

    /// <summary>Stand-in humans stay where they spawn instead of wandering (someone sitting in the match, not playing).</summary>
    public bool HumansSit;
    /// <summary>Objectives worked by hand, from an <c>--objectives</c> file; null for none.</summary>
    public InteractObjectives? Interacts;
    /// <summary>Gear and loadouts, from a <c>--gear</c> file; null for none (the baseline).</summary>
    public SandboxGear? Gear;
    /// <summary>A game's movement, health and guns, from a <c>--profile</c> file; null for the sandbox's own (the baseline).</summary>
    public SandboxProfile? Profile;
    /// <summary>How players on foot turn and move: the profile's, else the sandbox's.</summary>
    private LookSpec FootLook => Profile?.File.Look ?? Look;
    private MoveSpec FootMove => Profile?.File.Move ?? Move;
    /// <summary>Vehicles and fixed guns (SandboxVehicles.cs), or null for none (the baseline).</summary>
    public SandboxVehicles? Vehicles;
    /// <summary>Squads, leaders and their abilities (SandboxLeaders.cs), or null for none (the baseline).</summary>
    public SandboxLeaders? Leaders;
    /// <summary>Loadout choices waiting to be sent to the brain (with gear or a profile).</summary>
    public readonly List<ChoiceMessage> PendingChoices = [];
    /// <summary>"downed" phases waiting to be sent (with gear and downing only): the seat, and how long to its team's next wave.</summary>
    public readonly List<PhaseMessage> PendingPhases = [];
    public int GaveUp;

    /// <summary>Events the brain's commands caused between ticks (a revive), reported with the next tick's.</summary>
    private readonly List<EventRecord> _actEvents = [];
    private float Now => Tick / (float)TickHz;

    public Simulation(GridMap map, ulong seed)
    {
        Map = map;
        _rng = new Rng(seed ^ 0x5A17UL);
        foreach (MapPoint p in map.Points)
        {
            if (p.Kind == MapPointKind.Spawn && p.Team < 3)
                _spawns[p.Team].Add(p);
            else if (p.Kind == MapPointKind.Zone)
                Zones.Add(new ZoneState { Id = p.Id, Position = p.Position, Radius = p.Radius });
        }
        _interest = [.. map.PointsOf(MapPointKind.Interest)];
        DropTrappedSpawns();
    }

    /// <summary>
    /// Spawn points with no way off on the mesh (reaching under half as much of
    /// it as the best point: inside a bunker, which a game seats you in and lets
    /// out of by its exits; a platform) are not used, as the MAG body's
    /// TrappedPoints does (2026-12-05: with the objective structures on the maps,
    /// sandbox defenders sat inside Panama's bunkers). Each side keeps at least one.
    /// </summary>
    private void DropTrappedSpawns()
    {
        if (Map.Nav is not { } nav)
            return;
        List<(MapPoint Point, int Reach)> reach = [];
        foreach (List<MapPoint> list in _spawns)
            foreach (MapPoint p in list)
                reach.Add((p, nav.Snap(Map.PointAt(p), 3f, out System.Numerics.Vector3 floor) ? nav.DistancesFrom(floor).Count(float.IsFinite) : int.MaxValue));
        int best = reach.Count == 0 ? 0 : reach.Where(r => r.Reach != int.MaxValue).Select(r => r.Reach).DefaultIfEmpty(0).Max();
        HashSet<MapPoint> trapped = [.. reach.Where(r => r.Reach < best / 2).Select(r => r.Point)];
        foreach (List<MapPoint> list in _spawns)
            if (list.Any(p => !trapped.Contains(p)))
                list.RemoveAll(trapped.Contains);
        TrappedSpawns = trapped.Count;
    }

    private List<MapPoint>?[] _openSpawns = new List<MapPoint>?[3];

    /// <summary>
    /// A side's spawn points less those on a structure (MAG's bunker spawns: one is
    /// seated in the bunker and gets out by its exits, which the sandbox does not
    /// model; the bunker is solid on the maps since 2026-12-05) [guess: within 7 m].
    /// </summary>
    private List<MapPoint> OpenSpawns(int team)
    {
        if (_openSpawns[team] is { } open)
            return open;
        List<Vector2> structures = Interacts?.Demolition?.Infos().Select(i => new Vector2(i.X, i.Y)).ToList() ?? [];
        List<MapPoint> list = [.. _spawns[team].Where(p => !structures.Any(s => Vector2.Distance(s, p.Position) < 7f))];
        _openSpawns[team] = list.Count > 0 ? list : _spawns[team];
        return _openSpawns[team]!;
    }

    /// <summary>Spawn points left out for having no way off (DropTrappedSpawns).</summary>
    public int TrappedSpawns { get; private set; }

    public int BotCount => _bots.Count;

    /// <summary>How many teams play: the objectives file's (MAG's Escalation, three), else two.</summary>
    public int TeamCount => Interacts?.Teams ?? 2;

    public SimPlayer AddPlayer(PlayerKind kind, byte team, Vector2? position = null, float yaw = 0)
    {
        SimPlayer p = new() { Id = (uint)Players.Count + 1, Kind = kind, Team = team, FixedSpawn = position, FixedYaw = yaw };
        if (kind == PlayerKind.Bot)
        {
            p.Slot = _bots.Count;
            _bots.Add(p);
        }
        Players.Add(p);
        if (Waves is null)
            Spawn(p);
        else
            p.RespawnTimer = 0; // waits for its team's first wave
        return p;
    }

    public Manifest BuildManifest()
    {
        Manifest manifest = BaseManifest();
        Vehicles?.AddTo(manifest);
        Leaders?.AddTo(manifest);
        return manifest;
    }

    private Manifest BaseManifest() => new()
    {
        Title = "sandbox",
        Build = "0",
        BodyKind = "server_side",
        TickHz = TickHz,
        Truth = "full",
        LookOutput = "stick",
        // use_item (bit 16) only with gear, so the baseline's manifest is as it was.
        ControlModes = { ["foot_shooter"] = new ControlModeSpec { Actions = Gear is null ? ["fire", "sprint", "reload", "interact"] : ["fire", "sprint", "reload", "interact", "use_item", "give_up"], Look = FootLook, Move = FootMove } },
        Teams = TeamCount == 2 ? new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] }
            : new TeamsSpec { Ids = [.. Enumerable.Range(0, TeamCount)], Hostile = [.. Enumerable.Range(0, TeamCount).SelectMany(a => Enumerable.Range(a + 1, TeamCount - a - 1).Select(b => new[] { a, b }))] },
        Items = Profile is not null ? [.. Profile.File.Guns.Select(g => g.Item)]
            : [new ItemSpec { Id = 1, Class = "rifle", Fire = "auto", Mag = Magazine, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] },
            .. Gear?.File.Items.Where(i => i.Id != 1) ?? []],
        Objectives = ["hold_zone", "interact", "score_race"],
        Map = new MapRef { Id = Map.Id, Hash = Map.Hash() },
    };

    public SeatsMessage BuildSeats() => new() { Slots = [.. _bots.Select(b => new SeatInfo { Slot = b.Slot, Team = b.Team })] };

    public ObjectivesMessage BuildObjectives() => new()
    {
        Objectives = [.. Zones.Select(z => new ObjectiveInfo { Id = z.Id, Primitive = "hold_zone", X = z.Position.X, Y = z.Position.Y, Radius = z.Radius, OwnerTeam = z.Owner }),
            .. Interacts?.Infos() ?? [], .. Gear?.StructureInfos() ?? []],
    };

    /// <summary>An event to go to the brain with the next tick's (a unit event, an order shown, a strike called).</summary>
    public void Queue(EventRecord e) => _actEvents.Add(e);

    /// <summary>A strike landed (SandboxLeaders): the other side's structures in reach are destroyed (SandboxDemolition).</summary>
    public void StrikeLanded(Vector3 at, float radius, byte team) => Interacts?.Demolition?.StrikeLanded(at, radius, team, _actEvents);

    /// <summary>Harm from something other than a gun (a strike): the same damage and death as a bullet's.</summary>
    public void Hurt(SimPlayer victim, SimPlayer by, float amount) => Damage(victim, by, amount);

    public void SetLeadership(int slot, float? leadership) => Leaders?.SetLeadership(slot, leadership);

    public void SetName(int slot, string name)
    {
        if (slot >= 0 && slot < _bots.Count)
            _bots[slot].Name = name;
    }

    public void ApplyAct(ActFrame act)
    {
        for (int i = 0; i < act.Count; i++)
        {
            ref ActRecord r = ref act.Records[i];
            if (r.Slot >= _bots.Count)
                continue;
            SimPlayer p = _bots[r.Slot];
            p.MoveX = r.Axis0 / 32767f;
            p.MoveY = r.Axis1 / 32767f;
            p.LookX = r.Axis2 / 32767f;
            p.LookY = r.Axis3 / 32767f;
            p.Held = r.Held;
            p.LastActTick = r.FromTick;
            // Giving up while downed: bleeds out now, as a person's press to respawn early.
            if (p.Downed && (r.Held & BitGiveUp) != 0 && p.BleedAt > Now)
            {
                p.BleedAt = Now;
                GaveUp++;
            }
        }
        for (int i = 0; i < act.CommandCount; i++)
        {
            ref CommandRecord c = ref act.Commands[i];
            if (c.Slot >= _bots.Count)
                continue;
            if (c.Id == SeatCommand.Id)
                Vehicles?.Seat(_bots[c.Slot], c, Map);
            else if (Leaders is not null && Leaders.Handles(c.Id))
                Leaders.Use(this, _bots[c.Slot], c, Now);
            else
                Gear?.Use(_bots[c.Slot], c, Now, Players, _actEvents, Map);
        }
    }

    /// <summary>The brain's pick of a loadout: worn from the next spawn on.</summary>
    public void ApplyChoice(ChoiceReply reply)
    {
        if ((Gear is null && Profile is null) || reply.Kind != "loadout" || reply.Slot >= _bots.Count)
            return;
        if (Gear is not null)
            Gear.ChoicesAnswered++;
        else
            Profile!.ChoicesAnswered++;
        _bots[reply.Slot].Loadout = reply.Option;
    }

    /// <summary>Every bot is offered a loadout before the first tick (with gear or a profile).</summary>
    public void OfferFirstLoadouts()
    {
        if (Gear is null && Profile is null)
            return;
        foreach (SimPlayer p in _bots)
            OfferLoadout(p);
    }

    /// <summary>The bots already standing get the loadouts just picked (the first offer comes after the first spawn).</summary>
    public void EquipStanding()
    {
        if (Profile is not null)
        {
            foreach (SimPlayer p in _bots)
                if (p.Alive && p.Loadout >= 0 && p.Loadout != p.Gun)
                {
                    Profile.GunLives[p.Gun]--; // the life is counted again under the gun picked
                    TakeGun(p, p.Loadout);
                }
            return;
        }
        if (Gear is null)
            return;
        foreach (SimPlayer p in _bots)
        {
            if (!p.Alive)
                continue;
            if (p.Worn >= 0)
                Gear.LoadoutLives[p.Worn]--; // the life is counted again under the loadout picked
            Gear.Equip(p);
        }
    }

    private void OfferLoadout(SimPlayer p)
    {
        if (Gear is null)
        {
            // With a profile, each gun is a loadout of its own; the brain picks one for the next life.
            PendingChoices.Add(Profile!.Choice(p.Slot, p.Loadout));
            Profile.ChoicesSent++;
            return;
        }
        PendingChoices.Add(Gear.Choice(p));
        Gear.ChoicesSent++;
    }

    /// <summary>With a profile: a gun in hand, with full magazines.</summary>
    private void TakeGun(SimPlayer p, int gun)
    {
        p.Gun = gun;
        Profile!.GunLives[gun]++;
        p.Ammo = Profile.File.Guns[gun].Item.Mag;
        p.Reserve = Profile.File.Guns[gun].Item.Mag * Profile.File.Guns[gun].ReserveMags;
        p.BurstLeft = 0;
        p.ReloadTimer = 0;
    }

    private List<Vector2>? _objectivePoints;

    public void Step()
    {
        Events.Clear();
        Events.AddRange(_actEvents);
        _actEvents.Clear();
        Tick++;
        Leaders?.Step(this, Now, Damage);
        if (Waves is not null)
        {
            float now = Tick * Dt;
            for (int team = 0; team < _waveNow.Length; team++)
            {
                if (Tick == 1)
                    _nextWave[team] = Waves.First.Count > team ? Waves.First[team] : 0;
                _waveNow[team] = now >= _nextWave[team];
                if (_waveNow[team])
                    _nextWave[team] += Waves.Every.Count > team ? MathF.Max(1f, Waves.Every[team]) : 10f;
            }
        }
        if (Vehicles is not null)
        {
            _objectivePoints ??= Interacts?.Infos().Where(o => o.Tool is null).Select(o => new Vector2(o.X, o.Y)).ToList() ?? [];
            Vehicles.StepVehicles(Players, Now, Dt, Map, _objectivePoints, Damage); // the driven ones move before anyone in them
        }
        foreach (SimPlayer p in Players)
        {
            p.FiredThisTick = false;
            if (p.Downed)
            {
                // Down: waiting for a medic, or bleeding out (then dead, and to the deploy screen).
                if (Now >= p.BleedAt)
                {
                    p.Downed = false;
                    p.RespawnTimer = 0;
                    Gear!.BledOut++;
                    if (p.Kind == PlayerKind.Bot)
                        OfferLoadout(p);
                }
                continue;
            }
            if (!p.Alive)
            {
                p.RespawnTimer -= Dt;
                // With waves, a player ready to go waits for its team's next one.
                if (p.RespawnTimer <= 0 && (Waves is null || _waveNow[Math.Min((int)p.Team, _waveNow.Length - 1)]))
                    Spawn(p);
                continue;
            }
            if (p.Kind == PlayerKind.Human && !HumansSit)
                Wander(p);
            else if (p.Kind == PlayerKind.Human)
                p.MoveX = p.MoveY = p.LookX = p.LookY = 0;
            else if (p.Kind == PlayerKind.Dummy)
                p.MoveX = p.MoveY = p.LookX = p.LookY = 0;
            if (p.Vehicle is not null)
                Vehicles!.Step(p, Now, Dt, Players, Map, Events, Damage, ref _rng); // in a seat: the gun or the ride, no feet
            else
            {
                Turn(p);
                if (p.Parachuting)
                    Descend(p); // no walking, shooting or working under a canopy
                else
                {
                    Walk(p);
                    Weapon(p);
                }
            }
            p.SinceDamage += Dt;
            // Health comes back by itself unless the gear file says the game has none (MAG has none [data]).
            if (Profile is not null)
            {
                if (Profile.File.Regen is { } regen && p.SinceDamage > regen.DelayS && p.Health < p.MaxHealth)
                    p.Health = MathF.Min(p.MaxHealth, p.Health + regen.PerS * Dt);
            }
            else if ((Gear is null || Gear.File.Regen) && p.SinceDamage > 5f && p.Health < 100f)
                p.Health = MathF.Min(100f, p.Health + 20f * Dt);
            Gear?.StepHeal(p);
            p.AliveTime += Dt;
            if (p.Velocity.LengthSquared() < 0.04f)
                p.StillTime += Dt;
        }
        UpdateZones();
        Interacts?.Step(Players, Events, Tick / (float)TickHz);
        Gear?.StepStructures(Players, Now, BitUseItem, Events);
        Vehicles?.StepRepairs(Players, Now, BitUseItem);
        if (Gear is not null && Vehicles is not null)
        {
            // Rockets stop at a hull, and blasts reach vehicles (2026-12-01).
            Gear.HullAlong ??= Vehicles.HullAlong;
            Gear.OnBlast ??= (by, spec, at) => Vehicles.Blast(by, spec, at, Events, Damage);
        }
        Gear?.StepThrown(Players, Now, Map, Events, Damage);
    }

    /// <summary>Damages a vehicle, as a rocket would (tests and stand-ins): heard as a damage event on the vehicle next tick.</summary>
    public void HurtVehicle(SandboxVehicles.SimVehicle v, float amount, SimPlayer by) => Vehicles?.Hurt(v, amount, by, _actEvents, Damage);

    /// <summary>How fast a parachute comes down, m/s: the MAG body's ParachuteSpeed, itself a [guess].</summary>
    public const float ParachuteSpeed = 5.5f;

    /// <summary>Under the canopy: straight down at <see cref="ParachuteSpeed"/>, then on its feet (as the MAG body's Descend).</summary>
    private static void Descend(SimPlayer p)
    {
        p.Velocity = default;
        p.Sprinting = false;
        p.Z -= ParachuteSpeed * Dt;
        if (p.Z > p.LandZ)
            return;
        p.Z = p.LandZ;
        p.Polygon = p.LandPolygon;
        p.FallSpeed = 0;
        p.Parachuting = false;
    }

    /// <summary>The floor straight under a point in the air (<see cref="GridMap.LandingUnder"/>: past anything with no walkable floor on it). The MAG body's LandingUnder.</summary>
    private bool LandingUnder(Vector3 at, out float height, out long polygon) => Map.LandingUnder(at, out height, out polygon);

    private void Spawn(SimPlayer p)
    {
        ForwardSpawnSpec? forward = null;
        p.Parachuting = false;
        SandboxVehicles.Vacate(p);
        if (p.FixedSpawn is { } fixedPosition)
        {
            p.Position = fixedPosition;
            p.Yaw = p.FixedYaw;
        }
        else
        {
            List<MapPoint> spawns = OpenSpawns(Math.Min((int)p.Team, TeamCount - 1));
            forward = Interacts?.PickForwardSpawn(p.Team, ref _rng);
            Vector2 at = forward is not null ? new Vector2(forward.X, forward.Y) : spawns[_rng.NextInt(spawns.Count)].Position;
            // A forward spawn on a structure (MAG's bunker: seated in it, out by an exit 6-10 m off [data: its
            // dismount points]): the sandbox puts the player 9 m out on ground that leads somewhere [guess].
            if (forward is not null && Map.Nav is { } fnav && Interacts?.Demolition?.Infos().Any(i => Vector2.Distance(new Vector2(i.X, i.Y), at) < 7f) == true)
            {
                // Ground, not the bunker's roof: a floor from 6 m below the point up to it, with a route to the side's own spawn.
                Vector3 home = spawns.Count > 0 ? Map.PointAt(spawns[0]) : new Vector3(at, forward.Z);
                List<Vector3> route = [];
                bool placed = false;
                for (int k = 0; k < 12 && !placed; k++)
                {
                    float yaw = _rng.Range(0f, MathF.Tau);
                    Vector2 out2 = at + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * 9f;
                    for (float dz = -6f; dz <= 0f && !placed; dz += 1.5f)
                        if (fnav.Snap(new Vector3(out2, forward.Z + dz), 1.5f, out Vector3 ground) && Map.FindPath(ground, home, route, 20000))
                        {
                            at = new Vector2(ground.X, ground.Y);
                            placed = true;
                        }
                }
            }
            for (int attempt = 0; attempt < 8; attempt++)
            {
                Vector2 candidate = at + new Vector2(_rng.Range(-2f, 2f), _rng.Range(-2f, 2f));
                if (!Map.Collides(candidate.X, candidate.Y))
                {
                    at = candidate;
                    break;
                }
            }
            p.Position = at;
            p.Yaw = p.Team == 0 ? 0 : MathF.PI;
        }
        p.Velocity = default;
        p.Z = Map.GroundAt(p.Position);
        p.Polygon = 0;
        if (Map.Nav is { } nav && nav.Snap(new Vector3(p.Position, p.Z), 4f, out Vector3 floor))
        {
            p.Position = new Vector2(floor.X, floor.Y);
            p.Z = floor.Z;
        }
        if (forward is not null && Interacts is not null)
        {
            Interacts.ForwardSpawned++;
            // A drop zone in the air: it comes down from the point's height, as the MAG body's bots do.
            if (LandingUnder(new Vector3(p.Position, forward.Z), out float land, out long landPolygon) && forward.Z > land + 2f)
            {
                p.Z = forward.Z;
                p.Parachuting = true;
                p.LandZ = land;
                p.LandPolygon = landPolygon;
            }
        }
        p.FallSpeed = 0;
        p.Pitch = 0;
        if (Profile is not null)
        {
            // A body and a gun for this life, by share (MAG-like seats pick a loadout; here the profile's mix).
            // A body by share; the gun the brain picked for this seat, else one by share (people, before the first pick).
            p.Body = SandboxProfile.Pick([.. Profile.File.Bodies.Select(b => b.Share)], _rng.NextFloat());
            int pick = SandboxProfile.Pick([.. Profile.File.Guns.Select(g => g.Share)], _rng.NextFloat());
            Profile.BodyLives[p.Body]++;
            p.MaxHealth = p.Health = Profile.File.Bodies[p.Body].Health;
            TakeGun(p, p.Loadout >= 0 && p.Loadout < Profile.File.Guns.Count ? p.Loadout : pick);
        }
        else
        {
            p.Health = 100;
            p.Ammo = Magazine;
            p.Reserve = ReserveAmmo;
        }
        p.ReloadTimer = p.FireCooldown = 0;
        p.SinceDamage = 100;
        p.Alive = true;
        p.MoveX = p.MoveY = p.LookX = p.LookY = 0;
        p.Held = 0;
        p.WanderTarget = -1;
        p.BusyUntil = p.HealLeft = 0;
        p.Downed = false;
        p.LauncherId = -1;
        Gear?.Equip(p);
        // Some respawns go into a vehicle players spawn into (a bunker), as the game puts them in its last free seat.
        if (p.FixedSpawn is null)
            Vehicles?.SpawnIn(p, ref _rng);
    }

    private static float Wrap(float a)
    {
        while (a > MathF.PI)
            a -= 2 * MathF.PI;
        while (a < -MathF.PI)
            a += 2 * MathF.PI;
        return a;
    }

    private float Curve(float stick)
    {
        LookSpec look = FootLook;
        float a = MathF.Abs(stick);
        if (a <= look.Deadzone)
            return 0;
        float r = MathF.Min(1f, (a - look.Deadzone) / (1f - look.Deadzone));
        return MathF.Sign(stick) * MathF.Pow(r, look.CurveExponent);
    }

    private void Turn(SimPlayer p)
    {
        LookSpec look = FootLook;
        float step = -Curve(p.LookX) * look.MaxTurnDegS * MathF.PI / 180f * Dt;
        p.MaxYawStep = MathF.Max(p.MaxYawStep, MathF.Abs(step));
        p.Yaw = Wrap(p.Yaw + step);
        p.Pitch = Math.Clamp(p.Pitch + Curve(p.LookY) * look.MaxPitchDegS * MathF.PI / 180f * Dt, -1.4f, 1.4f);
    }

    private void Walk(SimPlayer p)
    {
        Vector2 forward = new(MathF.Cos(p.Yaw), MathF.Sin(p.Yaw));
        Vector2 right = new(forward.Y, -forward.X);
        Vector2 stick = new(p.MoveX, p.MoveY);
        float magnitude = MathF.Min(1f, stick.Length());
        Vector2 wanted = default;
        p.Sprinting = false;
        // Hands busy with an item: a slow walk at most, no sprint [guess].
        if (Gear is not null && Now < p.BusyUntil)
        {
            magnitude = MathF.Min(magnitude, 0.35f);
            p.Held &= ~BitSprint;
        }
        if (magnitude >= 0.15f)
        {
            p.Sprinting = (p.Held & BitSprint) != 0 && p.MoveY > 0.7f && magnitude > 0.8f && p.ReloadTimer <= 0 && (p.Held & BitFire) == 0;
            float speed = p.Sprinting ? FootMove.SprintMS : FootMove.WalkMS;
            if (Profile is not null)
                speed *= Profile.File.Bodies[p.Body].Speed;
            wanted = (right * stick.X + forward * stick.Y) / stick.Length() * magnitude * speed;
        }
        Vector2 change = wanted - p.Velocity;
        float limit = 40f * Dt;
        if (change.Length() > limit)
            change *= limit / change.Length();
        p.Velocity += change;

        Vector2 wantedPosition = p.Position + p.Velocity * Dt;
        if (Map.Nav is { } nav)
        {
            // On the navigation mesh: along the floor the body is on (stairs and upper floors
            // included), stopped by walls and edges; at an edge with a drop link going this way, down it.
            Vector3 moved = nav.Move(new Vector3(p.Position, p.Z), new Vector3(wantedPosition, p.Z), ref p.Polygon);
            Vector2 flat = new(moved.X, moved.Y);
            // Off a drop only when really stopped at the edge (not sliding along it).
            bool stopped = Vector2.Distance(flat, p.Position) < 0.5f * Vector2.Distance(wantedPosition, p.Position);
            if (stopped && p.Velocity.LengthSquared() > 0.25f && nav.DropAt(moved, p.Velocity, out Vector3 landing))
            {
                moved = landing;
                flat = new Vector2(landing.X, landing.Y);
                p.Polygon = 0;
            }
            else if (Vector2.DistanceSquared(flat, wantedPosition) > 1e-4f)
                p.Velocity = (flat - p.Position) / Dt; // pressed against a wall: what is left of the step
            p.Distance += Vector2.Distance(flat, p.Position);
            p.Position = flat;
            p.Z = moved.Z;
            p.FallSpeed = 0;
            return;
        }
        Vector2 next = Map.Move(p.Position, wantedPosition);
        // Off a ledge with no way back: the grid's steps are one-way
        // where a floor is a little lower (sver's 1 m strip under a platform,
        // 5 m above the street), and a body that stepped down onto one could
        // never leave; in the game a player walks off the edge and drops
        // [guess: no harm from 5 m]. Only from a spot with no route to either
        // side's spawns, only down, only onto free floor.
        if (next != wantedPosition && Map.HasGround && !Map.IsBlocked(wantedPosition)
            && Map.GroundAt(wantedPosition) < p.Z - 0.6f
            && !Map.Collides(wantedPosition.X, wantedPosition.Y, Map.BodyRadius)
            && NoWayOut(p.Position))
            next = wantedPosition;
        if (next.X != wantedPosition.X)
            p.Velocity.X = 0;
        if (next.Y != wantedPosition.Y)
            p.Velocity.Y = 0;
        p.Distance += Vector2.Distance(next, p.Position);
        p.Position = next;

        // Feet follow the ground; off a ledge they fall to it.
        float floor = Map.GroundAt(next);
        if (floor < p.Z - 0.05f)
        {
            p.FallSpeed += 9.81f * Dt;
            p.Z = MathF.Max(floor, p.Z - p.FallSpeed * Dt);
        }
        else
        {
            p.Z = floor;
            p.FallSpeed = 0;
        }
    }

    private FlowField?[]? _outFields;

    /// <summary>Whether a grid spot has no route to either side's first
    /// spawn point: a pocket a body can step into and not out of.</summary>
    private bool NoWayOut(Vector2 at)
    {
        _outFields ??= _spawns.Select(list => list.Count > 0 ? Map.BuildFlowField(list[0].Position) : null).ToArray();
        bool any = false;
        foreach (FlowField? field in _outFields)
        {
            if (field is null)
                continue;
            any = true;
            if (!float.IsPositiveInfinity(field.DistanceFrom(new Vector3(at, 0))))
                return false;
        }
        return any;
    }

    private void Weapon(SimPlayer p)
    {
        p.FireCooldown -= Dt;
        GunSpread spread = Profile is null ? GunSpread.Rifle : Profile.Spreads[p.Gun];
        p.Spread = spread.Settle(p.Spread, p.Velocity.Length() / FootMove.WalkMS, Dt);
        int magazine = Profile is null ? Magazine : Profile.File.Guns[p.Gun].Item.Mag;
        if (Gear is not null && Now < p.BusyUntil)
            return; // hands busy with an item: no firing, no reloading
        if (Gear is not null && Gear.Launcher(p, Now, Map, Players, (p.Held & BitFire) != 0))
            return; // the launcher is up: no rifle
        if (p.ReloadTimer > 0)
        {
            p.ReloadTimer -= Dt;
            if (p.ReloadTimer <= 0)
            {
                int take = Math.Min(magazine - p.Ammo, p.Reserve);
                p.Ammo += take;
                p.Reserve -= take;
            }
            return;
        }
        if ((p.Held & BitReload) != 0 && p.Ammo < magazine && p.Reserve > 0)
        {
            p.ReloadTimer = Profile is null ? 2.4f : Profile.File.Guns[p.Gun].Item.ReloadS;
            p.BurstLeft = 0;
            return;
        }
        if (Profile is not null)
        {
            // A burst, once started, finishes whether or not the trigger is still held.
            if (((p.Held & BitFire) != 0 || p.BurstLeft > 0) && p.FireCooldown <= 0 && p.Ammo > 0 && !p.Sprinting)
                FireProfiled(p);
            return;
        }
        if ((p.Held & BitFire) != 0 && p.FireCooldown <= 0 && p.Ammo > 0 && !p.Sprinting)
            Fire(p);
    }

    private void Fire(SimPlayer p)
    {
        p.Ammo--;
        p.FireCooldown = 0.1f;
        p.Shots++;
        p.FiredThisTick = true;
        Vector2 off = GunSpread.Rifle.Scatter(p.Spread, _rng.NextFloat(), _rng.NextFloat());
        p.Spread = MathF.Min(1f, p.Spread + GunSpread.Rifle.PerShot);
        SimPlayer? hit = Trace(p, p.Yaw + off.X, p.Pitch + off.Y, 150f, out float hitHeight, out _);
        Events.Add(new EventRecord { Kind = EventKind.Shot, A = p.Id, X = p.Position.X, Y = p.Position.Y, Z = p.Z + Eye });
        if (hit is not null)
        {
            p.Hits++;
            Damage(hit, p, hitHeight > HeadHeight ? 50f : 25f);
        }
        // Recoil: the muzzle climbs and wanders, and the player has to pull it back.
        p.Pitch += 0.006f;
        p.Yaw += _rng.Gaussian() * 0.003f;
    }

    /// <summary>The first enemy a shot along (yaw, pitch) hits before the level stops it, how high up them, and how far.</summary>
    private SimPlayer? Trace(SimPlayer p, float yaw, float pitch, float range, out float hitHeight, out float distance)
    {
        Vector2 direction = new(MathF.Cos(yaw), MathF.Sin(yaw));
        float slope = MathF.Tan(pitch);
        float reach;
        if (Map.Mesh is { } mesh)
        {
            // The level's own collision stops the bullet, in three dimensions.
            Vector3 aim = Vector3.Normalize(new Vector3(direction, slope));
            float hitAt = mesh.Raycast(new Vector3(p.Position, p.Z + Eye), aim, range);
            reach = hitAt * MathF.Sqrt(aim.X * aim.X + aim.Y * aim.Y);
        }
        else
        {
            reach = Map.Raycast(p.Position, direction, range);
        }
        SimPlayer? hit = null;
        hitHeight = 0;
        foreach (SimPlayer q in Players)
        {
            if (!q.Alive || q.Team == p.Team)
                continue;
            Vector2 d = q.Position - p.Position;
            float along = Vector2.Dot(d, direction);
            if (along <= 0 || along >= reach || d.LengthSquared() - along * along > GridMap.AgentRadius * GridMap.AgentRadius)
                continue;
            float height = p.Z + Eye + slope * along - q.Z;
            if (height < 0 || height > BodyHeight)
                continue;
            reach = along;
            hit = q;
            hitHeight = height;
        }
        distance = reach;
        return hit;
    }

    /// <summary>
    /// One round of the profile's gun: each pellet its own way in the cone, damage by distance and the
    /// head's multiplier, all of a round's damage to one player dealt at once (one death, not one a pellet).
    /// </summary>
    private void FireProfiled(SimPlayer p)
    {
        SandboxProfile profile = Profile!;
        SandboxProfile.GunSpec gun = profile.File.Guns[p.Gun];
        GunSpread spread = profile.Spreads[p.Gun];
        p.Ammo--;
        p.Shots++;
        profile.GunShots[p.Gun]++;
        p.FiredThisTick = true;
        float interval = 1f / MathF.Max(0.1f, gun.Item.RoundsPerS);
        if (gun.Burst > 1)
        {
            // Rounds in a burst go out BurstGapS apart; the pause after it keeps the average at the item's rate.
            if (p.BurstLeft == 0)
                p.BurstLeft = gun.Burst;
            p.BurstLeft--;
            p.FireCooldown = p.BurstLeft > 0 ? BurstGapS : MathF.Max(BurstGapS, gun.Burst * interval - (gun.Burst - 1) * BurstGapS);
        }
        else
            p.FireCooldown = interval;
        _pelletHits.Clear();
        for (int i = 0; i < Math.Max(1, gun.Pellets); i++)
        {
            Vector2 off = spread.Scatter(p.Spread, _rng.NextFloat(), _rng.NextFloat());
            SimPlayer? hit = Trace(p, p.Yaw + off.X, p.Pitch + off.Y, gun.MaxM, out float height, out float distance);
            if (hit is null)
                continue;
            float amount = SandboxProfile.DamageAt(gun, distance) * (height > HeadHeight ? gun.Head : 1f);
            int at = _pelletHits.FindIndex(h => h.Victim == hit);
            if (at < 0)
                _pelletHits.Add((hit, amount));
            else
                _pelletHits[at] = (hit, _pelletHits[at].Amount + amount);
        }
        p.Spread = MathF.Min(1f, p.Spread + spread.PerShot);
        Events.Add(new EventRecord { Kind = EventKind.Shot, A = p.Id, X = p.Position.X, Y = p.Position.Y, Z = p.Z + Eye });
        if (_pelletHits.Count > 0)
        {
            p.Hits++;
            profile.GunHits[p.Gun]++;
        }
        foreach ((SimPlayer victim, float amount) in _pelletHits)
            if (victim.Alive)
                Damage(victim, p, amount);
        p.Pitch += 0.006f;
        p.Yaw += _rng.Gaussian() * 0.003f;
    }

    /// <summary>Time between the rounds of a burst, seconds [guess: not read from any game].</summary>
    public const float BurstGapS = 0.08f;
    private readonly List<(SimPlayer Victim, float Amount)> _pelletHits = [];

    private void Damage(SimPlayer victim, SimPlayer attacker, float amount)
    {
        victim.Health -= amount;
        victim.SinceDamage = 0;
        Vector2 toward = attacker.Position - victim.Position;
        if (toward.LengthSquared() > 1e-6f)
            toward = Vector2.Normalize(toward);
        Events.Add(new EventRecord { Kind = EventKind.Damage, A = victim.Id, B = attacker.Id, X = toward.X, Y = toward.Y, Value = amount });
        if (victim.Health > 0)
            return;
        victim.Alive = false;
        SandboxVehicles.Vacate(victim);
        victim.RespawnTimer = Profile?.File.RespawnS ?? 5f;
        victim.Deaths++;
        if (Profile is not null)
        {
            Profile.BodyDeaths[victim.Body]++;
            if (attacker.Gun >= 0)
            {
                Profile.GunKills[attacker.Gun]++;
                Profile.BodyKills[attacker.Body]++;
            }
        }
        victim.HealLeft = 0;
        // MAG: a killing hit under the threshold downs instead (the kill counts as it goes down).
        bool down = Gear?.File.Downed is { } rules && amount < rules.FinishDamage;
        if (down)
        {
            victim.Downed = true;
            victim.BleedAt = Now + Gear!.File.Downed!.BleedS;
            victim.DownDamage = 0;
            Gear.Downs++;
            if (victim.Kind == PlayerKind.Bot)
            {
                int team = Math.Min((int)victim.Team, _nextWave.Length - 1);
                PendingPhases.Add(new PhaseMessage { Phase = "downed", Slot = victim.Slot, RespawnInS = Waves is null ? null : MathF.Max(0, _nextWave[team] - Now) });
            }
        }
        else if ((Gear is not null || Profile is not null) && victim.Kind == PlayerKind.Bot)
            OfferLoadout(victim); // on the deploy screen, as a person would pick
        attacker.Kills++;
        Events.Add(new EventRecord { Kind = EventKind.Death, A = victim.Id, B = attacker.Id, C = 1 });
    }

    private void UpdateZones()
    {
        foreach (ZoneState zone in Zones)
        {
            int team0 = 0, team1 = 0;
            foreach (SimPlayer p in Players)
            {
                if (!p.Alive || Vector2.DistanceSquared(p.Position, zone.Position) > zone.Radius * zone.Radius)
                    continue;
                if (p.Team == 0)
                    team0++;
                else
                    team1++;
            }
            if (team0 > 0 && team1 == 0)
                zone.Progress = MathF.Min(1f, zone.Progress + Math.Min(team0, 3) * Dt / 6f);
            else if (team1 > 0 && team0 == 0)
                zone.Progress = MathF.Max(-1f, zone.Progress - Math.Min(team1, 3) * Dt / 6f);
            int owner = zone.Progress >= 1f ? 0 : zone.Progress <= -1f ? 1 : zone.Owner;
            if (owner != zone.Owner)
            {
                zone.Owner = owner;
                zone.Captures++;
                Events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)zone.Id, B = (uint)owner, Value = zone.Progress });
            }
            if (zone.Owner < 2)
            {
                _scoreCarry[zone.Owner] += Dt;
                if (_scoreCarry[zone.Owner] >= 1f)
                {
                    _scoreCarry[zone.Owner] -= 1f;
                    Score[zone.Owner]++;
                }
            }
        }
    }

    /// <summary>A stand-in person: walks from one point of interest to the next.</summary>
    private void Wander(SimPlayer p)
    {
        if (_interest.Count == 0)
            return;
        if (p.WanderTarget < 0 || Vector2.DistanceSquared(p.Position, _interest[p.WanderTarget].Position) < 16f)
        {
            p.WanderTarget = _rng.NextInt(_interest.Count);
            p.WanderSteer = p.Position;
        }
        if (!_wanderFields.TryGetValue(p.WanderTarget, out FlowField? field))
            _wanderFields[p.WanderTarget] = field = Map.BuildFlowField(_interest[p.WanderTarget].Position);
        if (Tick % 6 == 0 || Vector2.DistanceSquared(p.Position, p.WanderSteer) < 1f)
            p.WanderSteer = field.SteerPoint(p.Position);
        Vector2 to = p.WanderSteer - p.Position;
        if (to.LengthSquared() < 0.01f)
        {
            p.MoveX = p.MoveY = 0;
            return;
        }
        float error = Wrap(MathF.Atan2(to.Y, to.X) - p.Yaw);
        p.Yaw = Wrap(p.Yaw + Math.Clamp(error, -3f * Dt, 3f * Dt));
        p.MoveX = 0;
        p.MoveY = MathF.Abs(error) < 0.6f ? 1f : 0.3f;
        p.LookX = p.LookY = 0;
    }

    public void FillObserve(ObserveFrame frame)
    {
        frame.Tick = Tick;
        frame.TimeMs = (uint)Math.Round(Tick * 1000.0 / TickHz);
        int entities = Players.Count + (Gear is null ? 0 : Gear.Thrown.Count + Gear.Areas.Count) + (Vehicles?.All.Count ?? 0);
        if (frame.Entities.Length < entities)
            frame.Entities = new EntityRecord[entities];
        if (frame.Agents.Length < _bots.Count)
            frame.Agents = new AgentRecord[_bots.Count];
        frame.EntityCount = frame.AgentCount = frame.ObserverCount = 0;
        Gear?.FillEntities(frame, Now);
        Vehicles?.FillEntities(frame);
        foreach (SimPlayer p in Players)
        {
            EntityFlags flags = EntityFlags.None;
            if (p.Alive)
                flags |= EntityFlags.Alive;
            if (p.Kind == PlayerKind.Human)
                flags |= EntityFlags.Human;
            if (p.FiredThisTick)
                flags |= EntityFlags.Firing;
            if (p.Sprinting)
                flags |= EntityFlags.Sprinting;
            if (p.Downed)
                flags |= EntityFlags.Downed;
            if (p.Vehicle is not null)
                flags |= EntityFlags.InSeat;
            frame.Entities[frame.EntityCount++] = new EntityRecord
            {
                Id = p.Id,
                Kind = EntityKind.Player,
                Team = p.Team,
                Flags = flags,
                X = p.Position.X,
                Y = p.Position.Y,
                Z = p.Z,
                Vx = p.Velocity.X,
                Vy = p.Velocity.Y,
                Yaw = p.Yaw,
                Pitch = p.Pitch,
                HeldItem = Profile is null ? (ushort)1 : (ushort)Profile.File.Guns[p.Gun].Item.Id,
                Health = Profile is null ? (byte)Math.Clamp(p.Health * 2.54f, 0, 254) : (byte)Math.Clamp(p.Health / p.MaxHealth * 254f, 0, 254),
                Parent = p.Vehicle?.Id ?? 0,
                Seat = (byte)(p.Vehicle is null ? 255 : p.Seat),
            };
            if (p.Kind == PlayerKind.Bot)
            {
                frame.Agents[frame.AgentCount++] = new AgentRecord
                {
                    Slot = (ushort)p.Slot,
                    Entity = p.Id,
                    ControlMode = Vehicles?.ModeOf(p) ?? ControlMode.FootShooter,
                    AmmoInMag = (ushort)p.Ammo,
                    AmmoReserve = (ushort)p.Reserve,
                    Cooldowns = Gear is null ? 0 : SandboxGear.Cooldowns(p, Now),
                };
                if (frame.Agents[frame.AgentCount - 1].ControlMode == ControlMode.Turret)
                {
                    // At a gun: unlimited rounds, and the heat where the gear's cooldowns go (ATTACH-PROTOCOL: turret mode).
                    frame.Agents[frame.AgentCount - 1].AmmoInMag = TurretHeat.Unlimited;
                    frame.Agents[frame.AgentCount - 1].Cooldowns = SandboxVehicles.Heat(p, Now);
                }
            }
            else if (p.Kind == PlayerKind.Human)
            {
                if (frame.ObserverCount == frame.Observers.Length)
                    Array.Resize(ref frame.Observers, frame.ObserverCount * 2);
                frame.Observers[frame.ObserverCount++] = new ObserverRecord
                {
                    Entity = p.Id,
                    X = p.Position.X,
                    Y = p.Position.Y,
                    Z = p.Z + Eye,
                    Yaw = p.Yaw,
                    Pitch = p.Pitch,
                    Fov = 1.4f,
                };
            }
        }
    }

    public void FillEvents(EventBatch batch)
    {
        batch.Tick = Tick;
        batch.Count = 0;
        foreach (EventRecord e in Events)
            batch.Add(e);
    }

    /// <summary>What happened in the match, for checking the bots did something sensible.</summary>
    public string Summary()
    {
        int kills = 0, shots = 0, hits = 0;
        float distance = 0, alive = 0, still = 0, maxYawStep = 0;
        foreach (SimPlayer p in _bots)
        {
            kills += p.Kills;
            shots += p.Shots;
            hits += p.Hits;
            distance += p.Distance;
            alive += p.AliveTime;
            still += p.StillTime;
            maxYawStep = MathF.Max(maxYawStep, p.MaxYawStep);
        }
        StringBuilder s = new();
        s.AppendLine($"match: {Tick} ticks ({Tick / (float)TickHz:F0} s), {_bots.Count} bots, {Players.Count - _bots.Count} others");
        s.AppendLine($"  score      team 0: {Score[0]}   team 1: {Score[1]}   zone captures: {Zones.Sum(z => z.Captures)}");
        s.AppendLine($"  combat     {kills} kills, {shots} shots, {hits} hits ({(shots > 0 ? 100f * hits / shots : 0):F1}% accuracy)");
        s.AppendLine($"  movement   {(alive > 0 ? distance / alive : 0):F2} m/s average while alive, standing still {(alive > 0 ? 100f * still / alive : 0):F0}% of the time");
        if (Interacts is not null)
            s.AppendLine(Interacts.Summary());
        if (Vehicles is not null)
            s.AppendLine(Vehicles.Summary(alive / 60f));
        if (Leaders is not null)
            s.AppendLine(Leaders.Summary());
        if (Gear is not null)
            s.AppendLine(Gear.Summary(alive / 60f) + (GaveUp > 0 ? $"\n             {GaveUp} gave up while downed" : ""));
        if (Profile is not null)
            s.AppendLine(Profile.Summary());
        s.Append($"  turning    fastest turn in one tick {maxYawStep * 180f / MathF.PI:F2} degrees (limit {FootLook.MaxTurnDegS * Dt:F2})");
        return s.ToString();
    }

    /// <summary>A number that changes if anything about the match's outcome changes.</summary>
    public ulong Fingerprint()
    {
        ulong h = 1469598103934665603UL;
        void Mix(ulong v) => h = (h ^ v) * 1099511628211UL;
        foreach (SimPlayer p in Players)
        {
            Mix(BitConverter.SingleToUInt32Bits(p.Position.X));
            Mix(BitConverter.SingleToUInt32Bits(p.Position.Y));
            Mix(BitConverter.SingleToUInt32Bits(p.Yaw));
            Mix((ulong)p.Kills);
            Mix((ulong)p.Shots);
        }
        Mix((ulong)Score[0]);
        Mix((ulong)Score[1]);
        return h;
    }
}
