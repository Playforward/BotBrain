using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

public sealed class BrainOptions
{
    /// <summary>Run every agent at full fidelity whether or not a human can see it (the worst case).</summary>
    public bool ForceFullFidelity { get; set; }
    public ulong Seed { get; set; } = 1;
    /// <summary>A due vehicle route is waited for, and so are the new ways after a structure falls (a simulation running faster than real time, where a search would seem to take far longer than it does). Never in a live match.</summary>
    public bool WaitForDriveRoutes { get; set; }

    /// <summary>
    /// K3/N4 (2026-11-29): skill reaches decisions (awareness, fight picking,
    /// pre-aim, reloading, rookie mistakes, the minimap). On by default; off
    /// reproduces the brain as it was before K3 (the environment variable
    /// BB_K3OFF turns it off for before/after sandbox runs, and the older
    /// mechanisms' test fixtures run with it off).
    /// </summary>
    public bool DecisionSkill { get; set; } = Environment.GetEnvironmentVariable("BB_K3OFF") is null;

    /// <summary>
    /// V2-0b (2026-12-23): when the brain has fallen behind and a newer OBSERVE has already arrived, the older one is not
    /// played or answered, so it does not spend its time on where people were. Every other message is still taken, in
    /// order. Only a <see cref="BrainServer"/> reads it. Off answers every OBSERVE in turn, as before (the environment
    /// variable BB_KEEPSTALE turns it off for a brain already deployed).
    /// </summary>
    public bool DropStaleObserve { get; set; } = Environment.GetEnvironmentVariable("BB_KEEPSTALE") is null;

    /// <summary>Individual route searches allowed per tick; the rest wait a tick.</summary>
    public int MaxPathRequestsPerTick { get; set; } = 2;

    /// <summary>
    /// Cells one route search may expand before giving up. Bounds the cost of
    /// a single search: chasing something far away across the map is not
    /// worth a slow tick, and the agent goes back to its objective instead.
    /// </summary>
    public int MaxPathNodes { get; set; } = 6000;

    /// <summary>Folder to record each match into for the replay viewer; null or empty for no recording.</summary>
    public string? RecordDirectory { get; set; }

    /// <summary>Record one tick in this many. 0 chooses: every tick up to 64 players, every third above.</summary>
    public int RecordEveryTicks { get; set; }

    /// <summary>
    /// Port for the live inspector (<see cref="LiveInspector"/>): watch each match in
    /// <c>viewer/index.html</c> while it is played. Null for none, 0 for any free port.
    /// Only a <see cref="BrainServer"/> reads it.
    /// </summary>
    public int? InspectPort { get; set; }

    /// <summary>Address the live inspector listens on. Loopback by default: it shows every player's position.</summary>
    public System.Net.IPAddress InspectAddress { get; set; } = System.Net.IPAddress.Loopback;

    /// <summary>Seconds of frames the live inspector keeps for a viewer that joins late (and can rewind through).</summary>
    public double InspectWindowSeconds { get; set; } = 120;

    /// <summary>The world's live stream, set by the server for each world it opens.</summary>
    internal LiveFeed? Live { get; set; }

    /// <summary>Optional path to a JSON <see cref="TuningProfile"/> file (M6).</summary>
    public string? TuningPath { get; set; }

    /// <summary>Optional in-memory <see cref="TuningProfile"/> (takes precedence over <see cref="TuningPath"/>).</summary>
    public TuningProfile? Tuning { get; set; }

    /// <summary>Optional shared cross-title SQLite roster path (null/empty keeps matches stateless).</summary>
    public string? RosterPath { get; set; }

    /// <summary>Target bot pool size when initializing a new SQLite <see cref="RosterStore"/>.</summary>
    public int RosterSize { get; set; } = 600;

    /// <summary>Seed for initializing a new SQLite <see cref="RosterStore"/>.</summary>
    public ulong RosterSeed { get; set; } = 2010;

    /// <summary>Optional caller-owned shared <see cref="RosterStore"/> instance (takes precedence over <see cref="RosterPath"/>).</summary>
    public RosterStore? SharedRoster { get; set; }

    /// <summary>Enable clique-aware seating and lobby continuity when a roster store is configured.</summary>
    public bool UsePopulationDirector { get; set; } = true;

    /// <summary>Release offered seats in natural 2–4 player bursts over time (or when body advertises "staggered_joins").</summary>
    public bool StaggeredJoins { get; set; }

    /// <summary>Allow rare rage-quit <see cref="SeatLeave"/> emissions when the body advertises "brain_seat_leave".</summary>
    public bool EnableRageQuits { get; set; } = true;

    /// <summary>The brain server's nights (SessionState.cs), so a player's tiredness carries across matches; null in a bare world.</summary>
    internal SessionDirector? Sessions { get; set; }

    internal BrainOptions CloneForServerWorld(RosterStore? sharedRoster, SessionDirector? sessions = null)
    {
        BrainOptions copy = (BrainOptions)MemberwiseClone();
        copy.SharedRoster = sharedRoster;
        copy.Sessions = sessions;
        copy.Live = null;
        return copy;
    }
}

/// <summary>Player metadata reported by the body (M5): display name and stable account id for non-bot players.</summary>
public readonly record struct PlayerIdentity(uint Entity, string Name, string AccountId, int? Team);

/// <summary>
/// One live match. Everything the brain knows and decides about it happens
/// here, on the thread that delivers its OBSERVE frames.
/// </summary>
public sealed partial class World
{
    internal const int MaxTracks = 4;
    internal const float BucketSize = 32f;
    private readonly BodyHeights _body;
    internal float EyeHeight => _body.Eye;
    internal float ChestHeight => _body.Chest;

    private readonly GridMap _map;
    private readonly BrainOptions _options;
    /// <summary>As read, with the settings marked for it scaled to this match (World.Rulers.cs).</summary>
    internal TuningProfile _tuning;
    public string TuningHash { get; }
    private readonly int _squadSize;
    private readonly float _minimapRange;
    private readonly float _footstepRange;
    /// <summary>True when the world runs without K3's decision skill (<see cref="BrainOptions.DecisionSkill"/> off).</summary>
    private bool _k3Off => !_options.DecisionSkill;
    private readonly int _tickHz;

    internal bool LeadershipActive => _abilities.Length > 0 || _chainKnown;
    internal bool FrontLineActive => _repairs.Length > 0;
    internal bool VehiclesActive => _vehicleClasses.Count > 0;

    /// <summary>[guess] Non-player transient entities not seen for this many seconds are evicted from the entity table.</summary>
    internal const float EntityEvictSeconds = 5f;
    /// <summary>[guess] How often expired transient entities are compacted out of the entity table, seconds.</summary>
    private const double EntityEvictInterval = 1.0;

    private readonly EntityStore _entityStore;
    private readonly PerceptionSystem _perception = new();
    private readonly SocialSystem _social = new();
    private readonly GoalExecutor _goalExecutor = new();
    private readonly HumanMotor _motor = new();
    private readonly MatchRecorder _recorder = new();

    private EntityRecord[] _entities => _entityStore.Entities;
    private uint[] _entitySeenTick => _entityStore.SeenTick;
    private double[] _entitySeenAt => _entityStore.SeenAt;
    private int[] _agentOfEntity => _entityStore.AgentOfEntity;
    /// <summary>When each entity last fired, as far as the brain heard.</summary>
    private double[] _shotAt => _entityStore.ShotAt;
    private int _entityCount => _entityStore.Count;
    private Dictionary<uint, int> _entityIndex => _entityStore.Index;
    private int[] _near => _entityStore.Near;

    private readonly List<Agent> _agents = [];
    private Agent?[] _agentBySlot = new Agent?[1024];
    private readonly Dictionary<uint, PlayerIdentity> _players = [];
    private readonly string _title;
    private readonly RosterStore? _roster;
    private readonly bool _ownsRoster;
    private readonly bool _canBrainSeatLeave;
    private readonly bool _canStaggerJoins;
    private readonly HashSet<string> _activeAccounts = new(StringComparer.Ordinal);
    private readonly Dictionary<int, int> _cliquePartyByTeam = [];
    private readonly Queue<(int Slot, string Reason)> _pendingBrainLeaves = new();
    private readonly Dictionary<byte, double> _lastTeamRageQuitAt = [];
    private ObserverRecord[] _observers => _entityStore.Observers;
    private int _observerCount => _entityStore.ObserverCount;
    private readonly bool[] _hostile = new bool[256 * 256];

    private readonly uint _bitFire, _bitSprint, _bitReload, _bitInteract, _bitUseItem, _bitGiveUp;
    private readonly uint _bitAim, _bitCrouch, _bitProne, _bitJump, _bitMelee, _bitSwapWeapon, _bitVault, _bitClimb;
    private readonly HashSet<string> _usedNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly float _maxTurn, _maxPitch, _deadzone, _inverseExponent, _sprintHeard;

    private double _now;
    private float _tickDt = 1f / 30f;
    private uint _tick;
    /// <summary>The tick played before this one: the one just before it, or further back when late frames were dropped.</summary>
    private uint _tickBefore;

    /// <summary>
    /// Whether work done every <paramref name="every"/> ticks is due: its tick is this one, or was among those dropped
    /// since the last one played (V2-0b). Asking for the exact tick number instead, a brain that steadily plays every
    /// second or third frame can miss all of them. <paramref name="phase"/> spreads agents over the ticks.
    /// </summary>
    internal bool Due(uint every, uint phase = 0) => (_tick + phase) / every != (_tickBefore + phase) / every;

    /// <summary>
    /// The time that work due every <paramref name="every"/> ticks stands for, s: that many ticks, or all the time since
    /// the last tick played where that is longer. Not simply so many times the tick's own time, which with frames dropped
    /// is already several ticks long.
    /// </summary>
    internal float Beat(uint every) => _tickDt * MathF.Max(1f, every / (float)Math.Max(1u, _tick - _tickBefore));
    private bool _started;
    private int _pathBudget;
    private readonly CancellationTokenSource _cts = new();
    private bool _closed;

    public int Id { get; }
    public BrainStats Stats { get; } = new();
    public int AgentCount => _agents.Count;
    internal int EntityCount => _entityCount;
    internal IReadOnlyList<Agent> Agents => _agents;
    internal double Now => _now;
    internal TuningProfile Tuning => _tuning;
    internal bool HasJumpBit => _bitJump != 0;
    internal bool HasCrouchBit => _bitCrouch != 0;
    internal bool HasProneBit => _bitProne != 0;
    internal bool HasSwapWeaponBit => _bitSwapWeapon != 0;
    internal float MaxTurnRate => _maxTurn;
    internal EntityStore Entities => _entityStore;
    internal HumanMotor Motor => _motor;
    internal SocialSystem Social => _social;
    internal RosterStore? Roster => _roster;
    internal IReadOnlySet<string> ActiveAccounts => _activeAccounts;
    internal bool CanBrainSeatLeave => _canBrainSeatLeave;
    internal bool CanStaggerJoins => _canStaggerJoins;
    public IReadOnlyDictionary<uint, PlayerIdentity> Players => _players;
    public bool TryGetPlayer(uint entityId, out PlayerIdentity player) => _players.TryGetValue(entityId, out player);

    public void SetPlayers(PlayersMessage message)
    {
        foreach (PlayerInfo p in message.Players)
        {
            if (p.Entity == 0)
                continue;
            string name = (p.Name ?? "").Trim();
            string accountId = (p.AccountId ?? "").Trim();
            PlayerIdentity identity = new(p.Entity, name, accountId, p.Team);
            if (_players.TryGetValue(p.Entity, out PlayerIdentity existing) && existing == identity)
                continue;
            _players[p.Entity] = identity;
            RecordPlayer(identity);
            if (_roster is not null && !string.IsNullOrEmpty(identity.AccountId))
                SeedPersistedRelationsForTarget(p.Entity, identity.AccountId);
        }
    }

    private readonly ControlIntake _controls;

    public World(int id, Manifest manifest, GridMap map, BrainOptions options)
    {
        if (manifest.Problems() is { Count: > 0 } wrong)
            throw new ArgumentException(string.Join("; ", wrong));
        _controls = new ControlIntake(manifest);
        if (!_controls.Any)
            throw new ArgumentException("this build of the brain does not support any control mode in the manifest");
        ControlContract? mode = _controls.Contract(ControlMode.FootShooter);
        KitIntake kit = KitIntake.Of(manifest);
        Id = id;
        _title = string.IsNullOrWhiteSpace(manifest.Title) ? "unknown" : manifest.Title;
        _manifestItems = kit.Items;
        _gravity = manifest.Space.GravityMS2;
        _loadoutRules = manifest.Progression;
        _map = map;
        _ = map.OneWayPocketCells; // worked out once per map, here rather than mid-tick
        _options = options;
        _canBrainSeatLeave = manifest.Capabilities.Contains("brain_seat_leave");
        _canStaggerJoins = options.StaggeredJoins || manifest.Capabilities.Contains("staggered_joins");
        if (options.SharedRoster is not null)
        {
            _roster = options.SharedRoster;
            _ownsRoster = false;
        }
        else if (!string.IsNullOrWhiteSpace(options.RosterPath))
        {
            _roster = new RosterStore(options.RosterPath, options.RosterSize, options.RosterSeed);
            _ownsRoster = true;
        }
        _tuning = options.Tuning ?? TuningProfile.Load(options.TuningPath, manifest.Title);
        TuningHash = _tuning.ComputeHash();
        MeasureGame(); // the ground and the guns (World.Rulers.cs)
        _body = BodyHeights.Of(mode?.Body);
        _motor.EyeHeight = _body.Eye;
        _motor.Hands = _tuning.Individuality.Enabled ? _tuning.Individuality.Hands : null;
        _friendlyFire = manifest.Teams.FriendlyFireShare is > 0;
        _squadSize = manifest.Teams.SquadSize is > 0 ? manifest.Teams.SquadSize.Value : Math.Max(1, _tuning.Objectives.SquadSize);
        _minimapRange = manifest.MinimapRangeM is > 0 ? manifest.MinimapRangeM.Value : _tuning.Perception.MinimapRange;
        _footstepRange = manifest.FootstepRangeM is > 0 ? manifest.FootstepRangeM.Value : _tuning.Perception.FootstepRange;
        _tickHz = Math.Max(1, manifest.TickHz);
        _bitFire = mode is not null ? BitOf(mode, "fire") : 0;
        _bitSprint = mode is not null ? BitOf(mode, "sprint") : 0;
        _bitReload = mode is not null ? BitOf(mode, "reload") : 0;
        _bitInteract = mode is not null ? BitOf(mode, "interact") : 0;
        _bitUseItem = mode is not null ? BitOf(mode, "use_item") : 0;
        _bitGiveUp = mode is not null ? BitOf(mode, "give_up") : 0;
        _bitAim = mode is not null ? BitOf(mode, "aim") : 0;
        _bitCrouch = mode is not null ? BitOf(mode, "crouch") : 0;
        _bitProne = mode is not null ? BitOf(mode, "prone") : 0;
        _bitJump = mode is not null ? BitOf(mode, "jump") : 0;
        _bitMelee = mode is not null ? BitOf(mode, "melee") : 0;
        _bitSwapWeapon = mode is not null ? BitOf(mode, "swap_weapon") : 0;
        _bitVault = mode is not null ? BitOf(mode, TraversalActions.Vault) : 0;
        _bitClimb = mode is not null ? BitOf(mode, TraversalActions.Climb) : 0;
        foreach (int team in manifest.Teams.Ids)
            _teamIds.Add((byte)team);
        ControlContract? lookMode = mode ?? _controls.Contract(ControlMode.Turret);
        LookSpec look = lookMode?.Look ?? new LookSpec();
        MoveSpec move = mode?.Move ?? new MoveSpec();
        _motor.SprintForwardOnly = move.SprintForwardOnly;
        _maxTurn = look.MaxTurnDegS * MathF.PI / 180f;
        // Faster than halfway between the game's walk and sprint is a sprint,
        // heard as footsteps: for bodies that flag only some sprinters.
        _sprintHeard = (move.WalkMS + move.SprintMS) / 2f;
        _maxPitch = look.MaxPitchDegS * MathF.PI / 180f;
        _deadzone = look.Deadzone;
        _inverseExponent = 1f / MathF.Max(0.1f, look.CurveExponent);
        foreach (int[] pair in manifest.Teams.Hostile)
        {
            if (pair.Length != 2)
                continue;
            _hostile[(byte)pair[0] * 256 + (byte)pair[1]] = true;
            _hostile[(byte)pair[1] * 256 + (byte)pair[0]] = true;
        }
        _entityStore = new EntityStore(map.Origin.X, map.Origin.Y, map.WorldWidth, map.WorldHeight);
        // Parties (World.Parties.cs): their own seeded stream, in
        // the _roleRng pattern (World.Objectives.cs) — a seed seats the
        // same parties however the match plays out.
        _partyRng = new Rng(_options.Seed * 0x9E3779B97F4A7C15UL + 0x0AA7E5UL);
        ReadGear();
        ReadVehicles(manifest, mode); // guns and seats (World.Guns.cs)
        ReadAbilities(manifest, kit.Abilities); // leaders' orders, tags and strikes (World.Leaders.cs)
        InitCallouts(manifest);
        StartRecording(manifest);
        InitBarriers(manifest.Space.Barriers);
        InitPlayAreas(manifest.Space.PlayAreas); // each side's own ground (World.PlayAreas.cs)
        InitTraversal(mode?.Move ?? new MoveSpec()); // ladders, vaults, swimming, the canopy (World.Traversal.cs)
        InitMoves(mode); // the game's own jumps, hooks and dashes (World.Moves.cs)
    }

    private static uint BitOf(ControlContract mode, string action)
    {
        int index = mode.Actions.IndexOf(action);
        return index is >= 0 and < 32 ? 1u << index : 0;
    }

    /// <summary>Where an agent's feet are, with their height (which floor it is on).</summary>
    private Vector3 Feet(Agent a) => new(PositionOf(a.EntityIndex), _entities[a.EntityIndex].Z);

    private static Vector2 Flat(Vector3 p) => new(p.X, p.Y);

    /// <summary>Seats a new persona in a slot and returns it.</summary>
    public Persona AddAgent(int slot, int team) => AddAgent(slot, team, null);

    public Persona AddAgent(int slot, int team, RosterEntry? regular)
    {
        if (regular is null && _roster is not null)
        {
            List<RosterEntry> picked = _roster.SelectRegulars(1, _activeAccounts, _options.Seed ^ ((ulong)slot * 7919UL + 17));
            if (picked.Count > 0)
                regular = picked[0];
        }

        Persona persona;
        if (regular is not null)
        {
            persona = Persona.Generate(regular.Seed, _tuning.Archetypes)
                .WithName(_usedNames.Contains(regular.Name) ? Persona.GenerateUniqueName(regular.Seed, _usedNames) : regular.Name)
                .WithSkillOffset(regular.SkillOffset);
            _activeAccounts.Add(regular.AccountId);
        }
        else
        {
            persona = Persona.Generate(_options.Seed * 1000003UL + (ulong)slot * 7919UL + 17, _tuning.Archetypes);
            if (_usedNames.Contains(persona.Name))
                persona = persona.WithName(Persona.GenerateUniqueName(persona.Seed, _usedNames));
        }
        _usedNames.Add(persona.Name);
        if (!_options.DecisionSkill)
            persona = persona.WithoutDecisionSkill();
        Agent agent = new(slot, (byte)team, persona)
        {
            AccountId = regular?.AccountId ?? BotIds.BotAccountId(persona.Seed),
            CliqueId = regular?.CliqueId,
        };
        agent.CoverDrive = Math.Clamp(_tuning.Archetypes.CoverDriveBase + 0.5f * PersonaHash.Float(persona.Seed, "cover_drive", 0f, 1f)
            + 0.9f * (0.5f - persona.Nerve) - 0.3f * persona.Boldness, 0.05f, 0.95f);
        if (persona.Cast == CastKind.Holder || persona.Archetype == PlayArchetype.Camper)
            agent.CoverDrive = MathF.Max(agent.CoverDrive, persona.Cast == CastKind.Holder ? 0.78f : 0.72f);
        else if (persona.Cast == CastKind.Rusher || persona.Archetype == PlayArchetype.Rusher)
            agent.CoverDrive = MathF.Min(agent.CoverDrive, persona.Archetype == PlayArchetype.Rusher ? 0.15f : 0.2f);
        else if (persona.Archetype == PlayArchetype.Duelist)
            agent.CoverDrive = Math.Clamp(agent.CoverDrive, 0.35f, 0.65f);
        // Parties and lone wolves (World.Parties.cs): persistent cliques map directly to confirmed parties.
        if (regular is { CliqueId: int cid })
            AssignCliqueParty(agent, cid, regular.ClanTag);
        else if (regular is not null)
            agent.LoneWolf = agent.P.Obedience < _tuning.Social.LoneWolfObedience;
        else
            DrawParty(agent);
        if (slot >= _agentBySlot.Length)
            Array.Resize(ref _agentBySlot, Math.Max(slot + 1, _agentBySlot.Length * 2));
        _agentBySlot[slot] = agent;
        _agents.Add(agent);
        AssignSquad(agent);
        SeatIndividuality(agent); // the individuality layers (World.Session.cs): tonight, this match's agenda, hands, the map
        RecordAgent(agent);
        return persona;
    }

    /// <summary>
    /// The body took a bot out (a person needed its seat, or the match is
    /// shrinking): forget it. Its slot is not reused by the body.
    /// </summary>
    /// <summary>The newest agent fault, for the host's log; see <see cref="BrainStats.Faults"/>.</summary>
    public string? LastFault { get; private set; }

    /// <summary>
    /// An agent update threw. That is a bug, but one bot's bug must not end the
    /// link: the body would take every bot out (live 2026-11-16, all 63 at once).
    /// Count it, keep the text for the log, and put the agent back to no goal.
    /// </summary>
    private void Fault(Agent a, string phase, Exception e)
    {
        Stats.Faults++;
        LastFault = $"{phase} slot {a.Slot} goal {a.Goal} camp {a.CampSpot} hunt {a.Hunt}: {e}";
        SetGoal(a, Goal.None);
        a.Hunt = HuntReason.None;
        a.HasSteer = false;
        a.Path.Clear();
        a.NeedsDecision = true;
    }

    public void RemoveAgent(int slot)
    {
        Agent? agent = slot >= 0 && slot < _agentBySlot.Length ? _agentBySlot[slot] : null;
        if (agent is null)
            return;
        EndCamp(agent);
        ArchiveLeavingAgent(agent);
        if (!string.IsNullOrEmpty(agent.AccountId))
            _activeAccounts.Remove(agent.AccountId);
        _usedNames.Remove(agent.P.Name);
        _agentBySlot[slot] = null;
        _agents.Remove(agent);
        foreach (Squad squad in _squads)
            squad.Members.Remove(agent);
        // Parties: the seat leaves its party, and a party that
        // has fallen below two members stops being one — its last member
        // goes back to being a solo.
        if (agent.Party >= 0)
        {
            Party? party = _parties.Find(p => p.Id == agent.Party);
            if (party is not null)
            {
                party.Members.Remove(agent);
                if (party.Members.Count < 2)
                {
                    party.Closed = true;
                    foreach (Agent m in party.Members)
                    {
                        m.Party = -1;
                        m.ClanTag = null;
                        m.ClanStack = false;
                    }
                }
            }
            agent.Party = -1;
        }
        agent.ClanTag = null;
        // Agents are found from entities by their place in the list, which has just shifted.
        Array.Fill(_agentOfEntity, -1, 0, _entityCount);
        for (int i = 0; i < _agents.Count; i++)
        {
            if (_agents[i].EntityIndex >= 0)
                _agentOfEntity[_agents[i].EntityIndex] = i;
        }
        Stats.AgentsLeft++;
    }

    internal void RequestBrainLeave(int slot, string reason) => _pendingBrainLeaves.Enqueue((slot, reason));

    internal bool TryDequeueBrainLeave(out int slot, out string reason)
    {
        while (_pendingBrainLeaves.TryDequeue(out (int Slot, string Reason) item))
        {
            if (item.Slot >= 0 && item.Slot < _agentBySlot.Length && _agentBySlot[item.Slot] is not null)
            {
                slot = item.Slot;
                reason = item.Reason;
                return true;
            }
        }
        slot = -1;
        reason = "";
        return false;
    }

    /// <summary>
    /// Picks which bot on <paramref name="team"/> should yield when a human takes a seat:
    /// dead solo → living solo → dead party mate → living party mate, avoiding breaking parties.
    /// </summary>
    public int PickYieldSlot(int team)
    {
        Agent? best = null;
        int bestRank = int.MaxValue;
        foreach (Agent a in _agents)
        {
            if (a.Team != team)
                continue;
            int rank = ((a.Party >= 0 ? 2 : 0) + (a.Alive ? 1 : 0));
            if (rank < bestRank || (rank == bestRank && a.Slot > best!.Slot))
            {
                bestRank = rank;
                best = a;
            }
        }
        return best?.Slot ?? -1;
    }

    /// <summary>Runs one tick: takes in ground truth, updates every agent, and fills the controls to send back.</summary>
    /// <summary>The clock at the first tick: how long the match has run is <c>_now - _startedAt</c>.</summary>
    private double _startedAt;

    public void Tick(ObserveFrame frame, ActFrame act)
    {
        long t0 = Stopwatch.GetTimestamp();
        double gc0 = ProcessStalls.GcPauseMs;
        double jit0 = ProcessStalls.JitMs;
        long faults0 = ProcessStalls.MajorFaults();
        double now = frame.TimeMs / 1000.0;
        float dt = _started ? (float)Math.Clamp(now - _now, 0.001, 0.25) : 1f / _tickHz;
        _tickBefore = _started ? _tick : frame.Tick - 1;
        if (!_started)
            _startedAt = now;
        _started = true;
        _now = now;
        _tickDt = dt;
        _tick = frame.Tick;
        _pathBudget = _options.MaxPathRequestsPerTick;
        _flowRebuildsThisTick = 0;
        long raysBefore = _map.RaysCast + (_map.Mesh?.RaysCast ?? 0);

        Ingest(frame);
        if (_phase != MatchPhase.Live)
        {
            long tSuspend = Stopwatch.GetTimestamp();
            act.Tick = frame.Tick;
            act.Count = 0;
            act.CommandCount = 0;
            foreach (Agent a in _agents)
            {
                if (a.EntityIndex < 0 || a.SentNeutral)
                    continue;
                a.Sent = new ActRecord { Slot = (ushort)a.Slot, FromTick = frame.Tick };
                act.Add(a.Sent);
                a.SentNeutral = true;
            }
            long tRec = Stopwatch.GetTimestamp();
            RecordFrame(frame);
            RecordThoughts();
            Stats.RecordMs += Stopwatch.GetElapsedTime(tRec).TotalMilliseconds;
            Stats.AddTick(
                Stopwatch.GetElapsedTime(t0, tSuspend).TotalMilliseconds,
                0, 0,
                Stopwatch.GetElapsedTime(tSuspend, tRec).TotalMilliseconds,
                ProcessStalls.GcPauseMs - gc0,
                faults0 < 0 ? -1 : ProcessStalls.MajorFaults() - faults0,
                ProcessStalls.JitMs - jit0);
            return;
        }
        TakeNewWays(); // after a structure fell or shut (World.Barriers.cs)
        if (Due((uint)_tickHz))
        {
            if (LeadershipActive)
                UpdateLeaders();
            UpdateSquads();
            UpdateContacts();
            UpdateFlow();
            UpdateSmokePushCues();
            ConsiderWavePush();
            SweepSensors(); // passive gear (World.Gear.Passive.cs)
            UpdateRulers(); // how long people live and how many they are (World.Rulers.cs)
            UpdateRace(); // who is in front (World.Race.cs)
            UpdateScoreboard(); // the late-match collapse (World.Agendas.cs)
        }
        if (Due(15))
        {
            UpdateFidelity();
            SnapshotPositions(); // where everyone stood, for the startle (World.Tells.cs)
        }
        long t1 = Stopwatch.GetTimestamp();

        _perception.RunTick(this, _agents);
        UpdateCallouts();
        long t2 = Stopwatch.GetTimestamp();

        foreach (Agent a in _agents)
        {
            if (a.Alive && (a.NeedsDecision || Due(8, (uint)a.Slot * 3)) && !InTransit(a))
            {
                try
                {
                    Decide(a);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    Fault(a, "decide", e);
                }
            }
        }
        long t3 = Stopwatch.GetTimestamp();

        act.Tick = frame.Tick;
        act.Count = 0;
        act.CommandCount = 0;
        foreach (Agent a in _agents)
        {
            if (a.EntityIndex < 0)
                continue;
            // Downed (World.Gear.cs): a short think, then give up or wait. Only for a game with give_up.
            if (!a.Alive && _bitGiveUp != 0 && (_entities[a.EntityIndex].Flags & EntityFlags.Downed) != 0)
            {
                DownedThink(a, act);
                continue;
            }
            if (!a.Alive)
            {
                if (!a.SentNeutral)
                {
                    a.Sent = new ActRecord { Slot = (ushort)a.Slot, FromTick = frame.Tick };
                    act.Add(a.Sent);
                    a.SentNeutral = true;
                }
                continue;
            }
            uint period = a.Tier == Tier.Full ? 1u : 3u;
            if (!Due(period, (uint)a.Slot))
                continue;
            if (a.Tier == Tier.Full)
                Stats.FullAgentTicks++;
            else
                Stats.ReducedAgentTicks++;
            float step = Beat(period);
            Stats.GoalTicks[(int)a.Goal]++;
            ref EntityRecord body = ref _entities[a.EntityIndex];
            if (body.Vx * body.Vx + body.Vy * body.Vy < 0.04f)
                Stats.GoalStill[(int)a.Goal]++;
            try
            {
                _goalExecutor.Execute(this, a, ref body, step);
                RunMotor(a, step, act);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Fault(a, "skill", e);
            }
        }
        if (LeadershipActive)
            EmitLeadCommands(act);
        EmitCalloutCommands(act);
        long t4 = Stopwatch.GetTimestamp();
        RecordFrame(frame);
        RecordThoughts();
        RecordTraversal();
        Stats.RecordMs += Stopwatch.GetElapsedTime(t4).TotalMilliseconds;

        Stats.Rays += _map.RaysCast + (_map.Mesh?.RaysCast ?? 0) - raysBefore;
        Stats.AddTick(
            Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds,
            ProcessStalls.GcPauseMs - gc0,
            faults0 < 0 ? -1 : ProcessStalls.MajorFaults() - faults0,
            ProcessStalls.JitMs - jit0);
    }

    private void Ingest(ObserveFrame frame)
    {
        _entityStore.IngestEntities(frame, _now);
        _entityStore.EvictIfDue(this, _tick, _now, _tuning.Social.EntityEvictInterval, _tuning.Social.EntityEvictSeconds);
        IngestVehicles();
        UpdateCourse(); // who is where in a race (World.Racing.cs)
        if (VehiclesActive)
            SpotVehicles(); // which enemy vehicles each side has in view (World.Armour.cs)

        for (int i = 0; i < frame.AgentCount; i++)
        {
            ref AgentRecord record = ref frame.Agents[i];
            Agent? agent = record.Slot < _agentBySlot.Length ? _agentBySlot[record.Slot] : null;
            if (agent is null || !_entityIndex.TryGetValue(record.Entity, out int index))
                continue;
            if (agent.EntityIndex != index)
            {
                if (agent.EntityIndex >= 0)
                    _agentOfEntity[agent.EntityIndex] = -1;
                agent.EntityIndex = index;
                agent.EntityId = record.Entity;
                _agentOfEntity[index] = _agents.IndexOf(agent);
            }
            agent.Ammo = record.AmmoInMag;
            agent.Reserve = record.AmmoReserve;
            ControlMode mode = _controls.KindOf(record.ControlMode); // the game's number for it, as the brain knows it
            bool alive = (_entities[index].Flags & EntityFlags.Alive) != 0;
            byte newHealth = _entities[index].Health;
            if (!alive && agent.Alive)
            {
                NoteSpawnDeath(agent); // a quick death counts against the spawn (World.SpawnChoice.cs)
                OnAgentDied(agent);
            }
            if (alive && !agent.Alive)
            {
                agent.ResetForSpawn();
                agent.Alive = true;
                agent.DownedAt = agent.WaveAt = double.NaN;
                agent.GaveUp = false;
                if (agent.RevivePending)
                    OnAgentRevived(agent); // got up where it fell, its gear as it was (World.Gear.cs)
                else
                {
                    OnAgentSpawned(agent);
                    GearSpawned(agent);
                    NoteSpawn(agent);
                }
            }
            else if (alive && agent.Alive)
            {
                CheckHealthJumpThanks(agent, agent.LastObservedHealth, newHealth);
            }
            agent.LastObservedHealth = alive ? newHealth : (byte)255;
            // In the turret mode the cooldown bytes are the gun's heat (World.Guns.cs), not the gear's.
            if (agent.Gear is { } gear && mode == ControlMode.FootShooter)
                ReadCooldowns(gear, record.Cooldowns, _now);
            UpdateSeat(agent, ref record, mode, alive);
            agent.Alive = alive;
            if (alive)
            {
                NoteFullReserve(agent); // what a full reserve is, for resupply (World.Supply.cs)
                NoteDry(agent, mode); // no rounds at all, for the dry break-off (World.Supply.cs)
            }
        }

        _entityStore.SetObservers(frame);
        _entityStore.RebuildSpatialHash(this);
    }

    internal bool IsLivePlayer(int index) =>
        _entitySeenTick[index] == _tick
        && _entities[index].Kind == EntityKind.Player
        && (_entities[index].Flags & EntityFlags.Alive) != 0
        && ((_entities[index].Flags & EntityFlags.InSeat) == 0 || !Riding(index));

    internal bool IsVehicleEntity(uint id) => _vehicleOf.ContainsKey(id);

    internal void OnEntityCompacted(uint movedId, int movedAgent, int oldIndex, int newIndex)
    {
        if (movedAgent >= 0)
            _agents[movedAgent].EntityIndex = newIndex;
        if (_vehicleOf.TryGetValue(movedId, out int vk) && _vehicleList[vk].EntityIndex == oldIndex)
            _vehicleList[vk].EntityIndex = newIndex;
    }

    internal bool IsEntityTracked(uint entityId)
    {
        foreach (Agent a in _agents)
        {
            for (int t = 0; t < MaxTracks; t++)
            {
                if (a.Tracks[t].State != TrackState.Free && a.Tracks[t].Entity == entityId)
                    return true;
            }
        }
        return false;
    }

    private int BucketOf(float x, float y) => _entityStore.BucketOf(x, y);

    /// <summary>Indices of living players within a radius, written to <see cref="_near"/>.</summary>
    private int QueryNear(Vector2 position, float radius) => _entityStore.QueryNear(position, radius);

    /// <summary>The same into a caller's buffer (one per thread in the parallel sight pass); reads only.</summary>
    private int QueryNear(Vector2 position, float radius, int[] near) => _entityStore.QueryNear(position, radius, near);

    /// <summary>
    /// Full fidelity for any agent a human could be looking at within a couple
    /// of seconds: close by, or in line of sight within range. Facing is
    /// ignored because a person can turn faster than a bot can change tier.
    /// </summary>
    private void UpdateFidelity()
    {
        foreach (Agent a in _agents)
        {
            if (a.EntityIndex < 0)
                continue;
            bool full = _options.ForceFullFidelity || a.Mode is ControlMode.Drive or ControlMode.Fly; // a driver steers every tick
            Vector2 position = PositionOf(a.EntityIndex);
            Vector3 head = new(position, _entities[a.EntityIndex].Z + EyeHeight);
            for (int i = 0; i < _observerCount && !full; i++)
            {
                Vector3 eye = new(_observers[i].X, _observers[i].Y, _observers[i].Z);
                float d2 = Vector2.DistanceSquared(new Vector2(eye.X, eye.Y), position);
                full = _observers[i].Spectating == a.EntityId
                    || d2 < 30f * 30f
                    || (d2 < 150f * 150f && MapLineOfSight(eye, head));
            }
            if (!full && a.Goal == Goal.Engage && _entityIndex.TryGetValue(a.TargetEntity, out int target))
                full = (_entities[target].Flags & EntityFlags.Human) != 0;
            if (full)
            {
                a.Tier = Tier.Full;
                a.TierHoldUntil = _now + 2;
            }
            else if (_now >= a.TierHoldUntil)
            {
                a.Tier = Tier.Reduced;
            }
        }
    }

    private Vector2 PositionOf(int entityIndex) => _entityStore.PositionOf(entityIndex);

    internal static float WrapAngle(float a)
    {
        while (a > MathF.PI)
            a -= 2 * MathF.PI;
        while (a < -MathF.PI)
            a += 2 * MathF.PI;
        return a;
    }
}
