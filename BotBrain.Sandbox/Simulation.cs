using System.Numerics;
using System.Text;
using BotBrain.BodyKit;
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
    public string AccountId = "";
    public Vector2? FixedSpawn;
    public float FixedYaw;
    public bool LeftSeat;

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
    /// <summary>Coming down from a drop zone under a canopy, to this floor.</summary>
    public bool Parachuting;
    /// <summary>Traversal (with Simulation.Traversal): a ladder or vault under way, and whether it is in the water.</summary>
    public TraversalStep Step;
    public bool Swimming;
    public float LadderVz;
    public int LadderClimbs, Vaults, SwimTicks;
    /// <summary>Special moves (SimMoves.cs): the flight it is in, what it carries for them, when each is ready, the buttons last tick, and a burst under way.</summary>
    public SimFlight? Flight;
    public int MoveItem;
    public bool MoveItemTold;
    public float[] MoveReadyAt = [];
    public uint HeldLast;
    public float SpawnedAt, BurstUntil, BurstSpeed = 1f;
    /// <summary>Spawn choice (SimSupply.cs): the option the brain picked for the next spawn (-1 none), and the one offered as current.</summary>
    public int SpawnPick = -1, SpawnDefault;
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

    // Gear (SandboxGear.cs, only with --gear).
    public int Loadout = -1, Worn = -1;
    public bool Downed;
    public float BleedAt, DownDamage;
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

    // Extended FPS verbs and party clan tag.
    public string? ClanTag;
    public bool Aiming, Crouched, Prone, UsingSidearm;
    public float AirborneTimer, JumpCooldown, MeleeCooldown, SwapCooldown, SwapBusyTimer;
    public int SidearmAmmo, SidearmReserve;
    public int AimTicks, CrouchTicks, ProneTicks, Jumps, Melees, WeaponSwaps;
}

internal sealed class ZoneState
{
    public int Id;
    public Vector2 Position;
    public float Height, Radius;
    /// <summary>-1 is fully team 1's, +1 fully team 0's.</summary>
    public float Progress;
    public int Owner = 255;
    public int Captures;
}

/// <summary>
/// A small shooter that plays the part of a game: moves bodies from stick input
/// via <see cref="FootBodyMotor"/>, traces shots, and reports truth to the brain.
/// </summary>
internal sealed partial class Simulation
{
    public const int TickHz = 30;
    public const float Dt = 1f / TickHz;
    public const float Eye = 1.6f, BodyHeight = 1.8f, HeadHeight = 1.5f;
    /// <summary>Crouched and prone: how tall, where the head begins and where the gun is, metres [guess, as the reference game's body].</summary>
    private const float CrouchBody = 1.2f, CrouchHead = 0.95f, CrouchEye = 1.1f, ProneBody = 0.5f, ProneHead = 0.38f, ProneEye = 0.35f;

    internal static float EyeOf(SimPlayer p) => p.Vehicle is not null ? Eye : p.Prone ? ProneEye : p.Crouched ? CrouchEye : Eye;
    internal static float TallOf(SimPlayer p) => p.Vehicle is not null ? BodyHeight : p.Prone ? ProneBody : p.Crouched ? CrouchBody : BodyHeight;
    private static float HeadOf(SimPlayer p) => p.Vehicle is not null ? HeadHeight : p.Prone ? ProneHead : p.Crouched ? CrouchHead : HeadHeight;
    public const int Magazine = 30, ReserveAmmo = 150, SidearmItemId = 99;
    public const uint BitFire = 1, BitSprint = 2, BitReload = 4, BitInteract = 8, BitUseItem = 16, BitGiveUp = 32;
    public const uint BitAim = 64, BitCrouch = 128, BitProne = 256, BitJump = 512, BitMelee = 1024, BitSwapWeapon = 2048;

    public static readonly LookSpec Look = new() { MaxTurnDegS = 220, MaxPitchDegS = 140, Deadzone = 0.1f, CurveExponent = 2 };
    public static readonly LookSpec LookWithAimScale = new() { MaxTurnDegS = 220, MaxPitchDegS = 140, Deadzone = 0.1f, CurveExponent = 2, AimScale = 0.55f };
    public static readonly MoveSpec Move = new();

    public bool ExtendedVerbs { get; set; }
    /// <summary>
    /// Non-walk traversal (sandbox <c>--traversal</c>): ladders, vaults
    /// ("vault" action), swimming and canopy steering, by the body kit's shared steps.
    /// Off, the sandbox's body walks, and drops straight down under a chute, as before.
    /// </summary>
    public bool Traversal { get; set; }
    /// <summary>With <see cref="Traversal"/>: a ladder needs the "climb" action pressed to mount (off: on contact).</summary>
    public bool ClimbPress { get; set; }
    private uint _bitVault, _bitClimb;
    private MoveSpec? _traversalMove;
    public float RifleRecoilPitchDeg { get; set; } = 0.45f;
    public float RifleRecoilYawDeg { get; set; } = 0.20f;
    public float RifleRecoilRecoverS { get; set; } = 0.25f;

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
    public WaveSpec? Waves;
    private readonly float[] _nextWave = new float[8];
    private readonly bool[] _waveNow = new bool[8];
    public bool Over => ModeWon || Interacts is { WonAt: >= 0 } won && Tick / (float)TickHz > won.WonAt + 5f;
    public string Title { get; set; } = "sandbox";

    public bool HumansSit;
    public InteractObjectives? Interacts;
    public SandboxGear? Gear;
    public SandboxProfile? Profile;
    public List<string>? Callouts { get; set; }
    public bool EchoCallouts { get; set; }
    public readonly List<CommandRecord> CapturedCallouts = [];

    public void QueueCallout(uint caller, CalloutKind kind, uint target = 0, Vector3? at = null, byte scope = 0)
    {
        _actEvents.Add(new EventRecord
        {
            Kind = EventKind.Callout,
            A = caller,
            B = target,
            C = (uint)kind,
            X = at?.X ?? float.NaN,
            Y = at?.Y ?? float.NaN,
            Z = at?.Z ?? float.NaN,
            Value = scope,
        });
    }
    private LookSpec FootLook => Profile?.File.Look ?? (ExtendedVerbs ? LookWithAimScale : Look);
    private MoveSpec FootMove => Profile?.File.Move ?? (Traversal ? _traversalMove ??= new MoveSpec
    {
        WalkMS = Move.WalkMS, SprintMS = Move.SprintMS, CrouchMS = Move.CrouchMS,
        ClimbMS = 2.2f, SwimMS = 2.4f, ParachuteGlideMS = 6f, ParachuteDescentMS = ParachuteSpeed,
    } : Move);
    public SandboxVehicles? Vehicles;
    public SandboxLeaders? Leaders;
    public readonly List<ChoiceMessage> PendingChoices = [];
    public readonly List<PhaseMessage> PendingPhases = [];
    public readonly List<BarrierSpec> Barriers = [];
    /// <summary>Each side's play area: its players and vehicles are held to it, as the reference game's are. Said in the manifest unless <see cref="PlayAreasUntold"/> (the brain before it knew of them).</summary>
    public readonly Dictionary<int, PlayArea> PlayAreas = [];
    public bool PlayAreasUntold;
    /// <summary>Ticks players spent pushing at their border and getting less than half the step they asked for.</summary>
    public long BorderTicks;
    public readonly Dictionary<int, bool> BarrierStates = [];
    public readonly List<DynamicObstacleSpec> DynamicObstacles = [];
    public NavBarriersMessage? PendingNavBarriers;
    /// <summary>Barriers that follow a demolition structure: true for a bridge (in the way while down), false for a gate or roadblock (while whole).</summary>
    private readonly Dictionary<int, bool> _structureBarriers = [];

    /// <summary>The reference game's gates, roadblocks and bridges from the map's barrier shapes, as that game's body sends them; how many.</summary>
    public int AddStructureBarriers()
    {
        if (Map.Barriers is not { } shapes || Interacts?.Demolition is not { } structures)
            return 0;
        foreach ((int id, string name) in structures.Named())
        {
            string kind = name.Split('_')[0];
            if (kind is not ("Gate" or "Fortification" or "Bridge") || shapes.Find(id) is not { } b)
                continue;
            bool bridge = kind == "Bridge";
            AddBarrier(new BarrierSpec
            {
                Id = id, ObjectiveId = id, X = b.Center.X, Y = b.Center.Y, Z = b.Center.Z, HalfX = b.HalfExtents.X, HalfY = b.HalfExtents.Y, HalfZ = b.HalfExtents.Z,
                Yaw = b.Yaw, InitiallyBlocked = !bridge, BlocksSight = b.BlocksSight,
            });
            _structureBarriers[id] = bridge;
        }
        structures.Touches = TouchesBarrier;
        return _structureBarriers.Count;
    }

    /// <summary>[guess] A repair tool's reach from a barrier's outside, m: that game's body's.</summary>
    private const float RepairReachM = 2f;

    private bool TouchesBarrier(int id, Vector3 feet)
    {
        foreach (BarrierSpec b in Barriers)
            if (b.Id == id)
            {
                BlockedVolume v = BlockedVolume.Box(new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX, b.HalfY, b.HalfZ), b.Yaw, b.ObjectiveId);
                return v.ContainsPoint(feet, RepairReachM) || v.ContainsPoint(feet + new Vector3(0, 0, 1f), RepairReachM);
            }
        return false;
    }

    private void FollowStructures()
    {
        foreach ((int id, bool bridge) in _structureBarriers)
        {
            bool blocked = Interacts!.Demolition!.WholenessOf(id) >= 1f != bridge;
            if (blocked != BarrierStates.GetValueOrDefault(id))
                SetBarrierBlocked(id, blocked);
        }
    }
    public bool SendPostMatchOnOver;
    public int GaveUp;

    public void AddBarrier(BarrierSpec barrier)
    {
        Barriers.Add(barrier);
        BarrierStates[barrier.Id] = barrier.InitiallyBlocked;
    }

    public void SetBarrierBlocked(int id, bool blocked)
    {
        bool prev = BarrierStates.GetValueOrDefault(id);
        if (prev == blocked && BarrierStates.ContainsKey(id))
            return;
        BarrierStates[id] = blocked;
        _bodyOverlay?.ApplyUpdate(new Dictionary<int, bool> { [id] = blocked }, null);
        PendingNavBarriers ??= new NavBarriersMessage();
        PendingNavBarriers.States ??= [];
        PendingNavBarriers.States[id] = blocked;
    }

    public void SetDynamicObstacles(List<DynamicObstacleSpec> obstacles)
    {
        DynamicObstacles.Clear();
        DynamicObstacles.AddRange(obstacles);
        PendingNavBarriers ??= new NavBarriersMessage();
        PendingNavBarriers.Obstacles = [.. obstacles];
    }

    private NavOverlay? _bodyOverlay;

    /// <summary>The barriers as bodies walk among them: the overlay the reference game's body gives its motor (2026-12-22; without it, walls only the live game had went unseen here).</summary>
    private NavOverlaySnapshot? BodyOverlay()
    {
        if (Barriers.Count == 0)
            return null;
        if (_bodyOverlay is null)
        {
            _bodyOverlay = new NavOverlay(Map);
            _bodyOverlay.RegisterBarriers(Barriers.Select(b => new BarrierDefinition(b.Id, new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX, b.HalfY, b.HalfZ),
                b.Yaw, BarrierStates.GetValueOrDefault(b.Id, b.InitiallyBlocked), b.ObjectiveId, b.BlocksSight)));
        }
        return _bodyOverlay.Snapshot;
    }

    internal bool PointBlockedByBarrier(Vector3 point, float radius)
    {
        foreach (BarrierSpec b in Barriers)
        {
            if (!BarrierStates.GetValueOrDefault(b.Id, b.InitiallyBlocked))
                continue;
            if (BlockedVolume.Box(new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX, b.HalfY, b.HalfZ), b.Yaw, b.ObjectiveId).ContainsPoint(point, radius))
                return true;
        }
        foreach (DynamicObstacleSpec o in DynamicObstacles)
        {
            if (BlockedVolume.Cylinder(new Vector3(o.X, o.Y, o.Z), o.RadiusM, o.HeightM).ContainsPoint(point, radius))
                return true;
        }
        return false;
    }

    private readonly List<EventRecord> _actEvents = [];
    private float Now => Tick / (float)TickHz;
    private List<Vector2>? _objectivePoints;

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

    public int TrappedSpawns { get; private set; }
    public int BotCount => _bots.Count;
    public int TeamCount => Interacts?.Teams ?? 2;

    public SimPlayer AddPlayer(PlayerKind kind, byte team, Vector2? position = null, float yaw = 0)
    {
        uint id = (uint)Players.Count + 1;
        SimPlayer p = new()
        {
            Id = id,
            Kind = kind,
            Team = team,
            Name = kind == PlayerKind.Human ? $"Human {id}" : "",
            AccountId = kind == PlayerKind.Human ? $"sandbox-human-{id}" : "",
            FixedSpawn = position,
            FixedYaw = yaw,
        };
        if (kind == PlayerKind.Bot)
        {
            p.Slot = _bots.Count;
            _bots.Add(p);
        }
        Players.Add(p);
        if (Waves is null)
            Spawn(p);
        else
            p.RespawnTimer = 0;
        return p;
    }

    /// <summary>Reads each side's outline, [x, y] corners in the map's own space, from a file of one level or of several.</summary>
    public void LoadPlayAreas(string file)
    {
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
        System.Text.Json.JsonElement root = doc.RootElement;
        if (root.TryGetProperty("levels", out System.Text.Json.JsonElement levels) && !levels.TryGetProperty(Map.Id, out root))
            return;
        foreach (System.Text.Json.JsonProperty side in root.EnumerateObject())
            PlayAreas[int.Parse(side.Name)] = new PlayArea(side.Value.EnumerateArray().Select(p => new Vector2(p[0].GetSingle(), p[1].GetSingle())));
    }

    public Manifest BuildManifest()
    {
        Manifest manifest = BaseManifest();
        if (Barriers.Count > 0)
            manifest.Space.Barriers = [.. Barriers];
        if (PlayAreas.Count > 0 && !PlayAreasUntold)
            manifest.Space.PlayAreas = [.. PlayAreas.Select(a => new PlayAreaSpec { Team = a.Key, Outline = [.. a.Value.Outline.Select(p => new[] { p.X, p.Y })] })];
        Vehicles?.AddTo(manifest);
        Leaders?.AddTo(manifest);
        return manifest;
    }

    private Manifest BaseManifest()
    {
        List<string> actions = Gear is null
            ? ["fire", "sprint", "reload", "interact"]
            : ["fire", "sprint", "reload", "interact", "use_item", "give_up"];
        if (ExtendedVerbs)
        {
            if (Gear is null)
            {
                actions.Add("use_item");
                actions.Add("give_up");
            }
            actions.Add("aim");
            actions.Add("crouch");
            actions.Add("prone");
            actions.Add("jump");
            actions.Add("melee");
            actions.Add("swap_weapon");
        }
        _bitVault = _bitClimb = 0;
        if (Traversal)
        {
            _bitVault = 1u << actions.Count;
            actions.Add(TraversalActions.Vault);
            if (ClimbPress)
            {
                _bitClimb = 1u << actions.Count;
                actions.Add(TraversalActions.Climb);
            }
        }
        DeclareMoves(actions); // SimMoves.cs
        List<ItemSheet> items = Profile is not null
            ? [.. Profile.File.Guns.Select(g => g.Item)]
            : [
                new ItemSheet
                {
                    Id = 1, Class = "rifle", Fire = "auto", Mag = Magazine, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 80], // as the reference game's server declares its rifle: at the brain's own reference
                    RecoilPitchDeg = ExtendedVerbs ? RifleRecoilPitchDeg : 0f,
                    RecoilYawDeg = ExtendedVerbs ? RifleRecoilYawDeg : 0f,
                    RecoilRecoverS = ExtendedVerbs ? RifleRecoilRecoverS : 0f,
                },
                .. Gear?.File.Items.Where(i => i.Id != 1) ?? []
              ];
        if (SupplyOn)
            items.Add(SupplyItem()); // SimSupply.cs
        if (ExtendedVerbs && Profile is null && items.All(i => i.Id != SidearmItemId))
        {
            items.Add(new ItemSheet
            {
                Id = SidearmItemId, Class = "pistol", Fire = "semi", Mag = 12, ReloadS = 1.6f, RoundsPerS = 5, RangeM = [2, 25],
                RecoilPitchDeg = 0.25f, RecoilYawDeg = 0.10f, RecoilRecoverS = 0.20f,
            });
        }
        return new Manifest
        {
            Title = string.IsNullOrWhiteSpace(Title) ? "sandbox" : Title,
            Build = "0",
            BodyKind = "server_side",
            TickHz = TickHz,
            Truth = "full",
            LookOutput = "stick",
            Space = new SpaceSpec { Kinds = [SpaceKinds.NavMesh3D], Map = new MapRef { Id = Map.Id, Hash = Map.Hash() }, GravityMS2 = GravityMS2 },
            Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = actions, Look = FootLook, Move = FootMove, Moves = Moves.Count > 0 ? Moves : null }],
            Teams = TeamCount == 2 ? new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] }
                : new TeamsSpec { Ids = [.. Enumerable.Range(0, TeamCount)], Hostile = [.. Enumerable.Range(0, TeamCount).SelectMany(a => Enumerable.Range(a + 1, TeamCount - a - 1).Select(b => new[] { a, b }))] },
            KitCatalog = [.. items.Select(i => i.ToKit())],
            GoalKinds = [GoalKinds.CaptureZone, GoalKinds.InteractTarget, GoalKinds.CarryItem, GoalKinds.ScoreRace, GoalKinds.CourseRace],
            Callouts = Callouts,
        };
    }

    public SeatsMessage BuildSeats() => new() { Slots = [.. _bots.Select(b => new SeatInfo { Slot = b.Slot, Team = b.Team })] };

    public GoalsMessage BuildObjectives() => new()
    {
        Goals = [.. Zones.Select(z => new CaptureZoneGoal { Id = z.Id, X = z.Position.X, Y = z.Position.Y, Z = z.Height, Radius = z.Radius, OwnerTeam = z.Owner }),
            .. Interacts?.Infos() ?? [], .. Gear?.StructureInfos() ?? [], .. ModeObjectives(), .. CourseObjectives()],
    };

    public PlayersMessage BuildPlayers() => new()
    {
        Players = [.. Players.Where(p => p.Kind == PlayerKind.Human).Select(p => new PlayerInfo
        {
            Entity = p.Id,
            Name = string.IsNullOrEmpty(p.Name) ? $"Human {p.Id}" : p.Name,
            AccountId = string.IsNullOrEmpty(p.AccountId) ? $"sandbox-human-{p.Id}" : p.AccountId,
            Team = p.Team,
        })],
    };

    public void HandleSeatLeave(int slot, string? reason)
    {
        if (slot < 0 || slot >= _bots.Count)
            return;
        SimPlayer p = _bots[slot];
        p.LeftSeat = true;
        p.Alive = false;
        p.Downed = false;
        p.RespawnTimer = float.PositiveInfinity;
        SandboxVehicles.Vacate(p);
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
            if (p.Downed && (r.Held & BitGiveUp) != 0 && p.BleedAt > Now)
            {
                p.BleedAt = Now;
                GaveUp++;
            }
            else if (p.Alive && !p.Downed && !p.Parachuting && (r.Held & BitGiveUp) != 0)
                GiveUpStanding(p);
        }
        for (int i = 0; i < act.CommandCount; i++)
        {
            ref CommandRecord c = ref act.Commands[i];
            if (c.Slot >= _bots.Count)
                continue;
            switch (c.Kind)
            {
                case CommandKind.Seat:
                    Vehicles?.Seat(_bots[c.Slot], c, Map);
                    break;
                case CommandKind.Ability:
                    Leaders?.Use(this, _bots[c.Slot], c, Now);
                    break;
                case CommandKind.UseItem:
                    Gear?.Use(_bots[c.Slot], c, Now, Players, _actEvents, Map);
                    break;
                case CommandKind.Callout:
                    CapturedCallouts.Add(c);
                    if (EchoCallouts)
                        _actEvents.Add(new EventRecord
                        {
                            Kind = EventKind.Callout,
                            A = _bots[c.Slot].Id,
                            B = c.TargetEntity,
                            C = c.Id,
                            X = c.X,
                            Y = c.Y,
                            Z = c.Z,
                            Value = 0f,
                        });
                    break;
            }
        }
    }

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
        RunSupplies(); // resupply points (SimSupply.cs)
        RunAboard();
        FollowStructures();
        if (Vehicles is not null)
        {
            _objectivePoints ??= Interacts?.Infos().Where(o => o is not InteractTargetGoal { Tool: not null }).Select(o => new Vector2(o.X, o.Y)).ToList() ?? [];
            Vehicles.StepVehicles(Players, Now, Dt, Map, _objectivePoints, Damage, PointBlockedByBarrier);
        }
        foreach (SimPlayer p in Players)
        {
            if (p.LeftSeat)
                continue;
            p.FiredThisTick = false;
            if (p.Downed)
            {
                if (Now >= p.BleedAt)
                {
                    p.Downed = false;
                    p.RespawnTimer = 0;
                    Gear!.BledOut++;
                    if (p.Kind == PlayerKind.Bot)
                        OfferLoadout(p);
                    OfferSpawn(p);
                }
                continue;
            }
            if (!p.Alive)
            {
                p.RespawnTimer -= Dt;
                if (p.RespawnTimer <= 0 && (Waves is null || _waveNow[Math.Min((int)p.Team, _waveNow.Length - 1)]))
                    Spawn(p);
                continue;
            }
            if (p.Kind == PlayerKind.Human && !HumansSit)
                Wander(p);
            else if (p.Kind is PlayerKind.Human or PlayerKind.Dummy)
                p.MoveX = p.MoveY = p.LookX = p.LookY = 0;
            if (p.Vehicle is not null)
                Vehicles!.Step(p, Now, Dt, Players, Map, Events, Damage, ref _rng);
            else
            {
                Turn(p);
                if (p.Parachuting)
                {
                    if (Traversal)
                        SteerChute(p);
                    else
                        Descend(p);
                }
                else
                {
                    Walk(p);
                    if (!Traversal || !(p.Swimming || p.Step.Active))
                        Weapon(p); // no gun in the water, on the rungs or mid-vault
                }
            }
            p.SinceDamage += Dt;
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
        StepMode(); // SimModes.cs
        StepCourse(); // SimCourse.cs
        Interacts?.Step(Players, Events, Tick / (float)TickHz);
        Gear?.StepStructures(Players, Now, BitUseItem, Events);
        Vehicles?.StepRepairs(Players, Now, BitUseItem);
        if (Gear is not null && Vehicles is not null)
        {
            Gear.HullAlong ??= Vehicles.HullAlong;
            Gear.OnBlast ??= (by, spec, at) => Vehicles.Blast(by, spec, at, Events, Damage);
        }
        Gear?.StepThrown(Players, Now, Map, Events, Damage);
    }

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
        if (Mode != SmallMode.None)
            s.AppendLine(ModeSummary());
        if (Race is not null)
            s.AppendLine(CourseSummary());
        s.AppendLine($"  combat     {kills} kills, {shots} shots, {hits} hits ({(shots > 0 ? 100f * hits / shots : 0):F1}% accuracy)");
        s.AppendLine($"  movement   {(alive > 0 ? distance / alive : 0):F2} m/s average while alive, standing still {(alive > 0 ? 100f * still / alive : 0):F0}% of the time");
        if (PlayAreas.Count > 0)
            s.AppendLine($"  border     {BorderTicks * Dt:F0} s spent pushing at the edge of a side's play area{(PlayAreasUntold ? " (the brain was not told of it)" : "")}");
        if (Interacts is not null)
            s.AppendLine(Interacts.Summary());
        if (Vehicles is not null)
            s.AppendLine(Vehicles.Summary(alive / 60f));
        if (Leaders is not null)
            s.AppendLine(Leaders.Summary());
        if (Gear is not null)
            s.AppendLine(Gear.Summary(alive / 60f) + (GaveUp > 0 ? $"\n             {GaveUp} gave up while downed" : "") + (FinishedOff > 0 ? $"; {FinishedOff} finished off by gunfire" : ""));
        if (Profile is not null)
            s.AppendLine(Profile.Summary());
        if (SupplyOn || SpawnChoiceOn)
            s.AppendLine($"  supply     {SupplyRefills} refills at {_supplies.Count} resupply points; spawn choices {SpawnChoicesOffered} offered, {SpawnChoicesAnswered} answered, {SpawnChoicesMoved} away from the current");
        s.Append($"  turning    fastest turn in one tick {maxYawStep * 180f / MathF.PI:F2} degrees (limit {FootLook.MaxTurnDegS * Dt:F2})");
        return s.ToString();
    }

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
