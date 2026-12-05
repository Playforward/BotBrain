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

    /// <summary>
    /// K3/N4 (2026-11-29): skill reaches decisions (awareness, fight picking,
    /// pre-aim, reloading, rookie mistakes, the minimap). On by default; off
    /// reproduces the brain as it was before K3 (the environment variable
    /// BB_K3OFF turns it off for before/after sandbox runs, and the older
    /// mechanisms' test fixtures run with it off).
    /// </summary>
    public bool DecisionSkill { get; set; } = Environment.GetEnvironmentVariable("BB_K3OFF") is null;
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
}

/// <summary>
/// One live match. Everything the brain knows and decides about it happens
/// here, on the thread that delivers its OBSERVE frames.
/// </summary>
public sealed partial class World
{
    internal const int MaxTracks = 4;
    internal const float EyeHeight = 1.6f, ChestHeight = 1.2f;
    internal const float ViewRange = 120f, HearRange = 60f, BucketSize = 32f;

    private readonly GridMap _map;
    private readonly BrainOptions _options;
    /// <summary>True when the world runs without K3's decision skill (<see cref="BrainOptions.DecisionSkill"/> off).</summary>
    private bool _k3Off => !_options.DecisionSkill;
    private readonly int _tickHz;

    // Entities, as last reported.
    private EntityRecord[] _entities = new EntityRecord[512];
    private uint[] _entitySeenTick = new uint[512];
    private int[] _agentOfEntity = new int[512];
    /// <summary>When each entity last fired, as far as the brain heard.</summary>
    private double[] _shotAt = new double[512];
    private int _entityCount;
    private readonly Dictionary<uint, int> _entityIndex = [];

    // Uniform grid over living players, rebuilt every tick.
    private readonly int _bucketsX, _bucketsY;
    private readonly int[] _bucketStart;
    private int[] _bucketItems = new int[512];
    private int[] _near = new int[512];

    private readonly List<Agent> _agents = [];
    private Agent?[] _agentBySlot = new Agent?[1024];
    private ObserverRecord[] _observers = new ObserverRecord[8];
    private int _observerCount;
    private readonly bool[] _hostile = new bool[256 * 256];

    private readonly uint _bitFire, _bitSprint, _bitReload, _bitInteract, _bitUseItem, _bitGiveUp;
    private readonly float _maxTurn, _maxPitch, _deadzone, _inverseExponent, _sprintHeard;

    private double _now;
    private float _tickDt = 1f / 30f;
    private uint _tick;
    private bool _started;
    private int _pathBudget;

    public int Id { get; }
    public BrainStats Stats { get; } = new();
    public int AgentCount => _agents.Count;
    internal IReadOnlyList<Agent> Agents => _agents;

    public World(int id, Manifest manifest, GridMap map, BrainOptions options)
    {
        if (!manifest.ControlModes.TryGetValue("foot_shooter", out ControlModeSpec? mode))
            throw new ArgumentException("this build of the brain only drives the foot_shooter control mode");
        Id = id;
        _map = map;
        _options = options;
        _tickHz = Math.Max(1, manifest.TickHz);
        _bitFire = BitOf(mode, "fire");
        _bitSprint = BitOf(mode, "sprint");
        _bitReload = BitOf(mode, "reload");
        _bitInteract = BitOf(mode, "interact");
        _bitUseItem = BitOf(mode, "use_item");
        _bitGiveUp = BitOf(mode, "give_up");
        foreach (int team in manifest.Teams.Ids)
            _teamIds.Add((byte)team);
        _maxTurn = mode.Look.MaxTurnDegS * MathF.PI / 180f;
        // Faster than halfway between the game's walk and sprint is a sprint,
        // heard as footsteps: for bodies that flag only some sprinters.
        _sprintHeard = (mode.Move.WalkMS + mode.Move.SprintMS) / 2f;
        _maxPitch = mode.Look.MaxPitchDegS * MathF.PI / 180f;
        _deadzone = mode.Look.Deadzone;
        _inverseExponent = 1f / MathF.Max(0.1f, mode.Look.CurveExponent);
        foreach (int[] pair in manifest.Teams.Hostile)
        {
            if (pair.Length != 2)
                continue;
            _hostile[(byte)pair[0] * 256 + (byte)pair[1]] = true;
            _hostile[(byte)pair[1] * 256 + (byte)pair[0]] = true;
        }
        _bucketsX = Math.Max(1, (int)MathF.Ceiling(map.WorldWidth / BucketSize));
        _bucketsY = Math.Max(1, (int)MathF.Ceiling(map.WorldHeight / BucketSize));
        _bucketStart = new int[_bucketsX * _bucketsY + 1];
        // Parties (World.Parties.cs): their own seeded stream, in
        // the _roleRng pattern (World.Objectives.cs) — a seed seats the
        // same parties however the match plays out.
        _partyRng = new Rng(_options.Seed * 0x9E3779B97F4A7C15UL + 0x0AA7E5UL);
        ReadGear(manifest);
        ReadVehicles(manifest, mode); // guns and seats (World.Guns.cs)
        ReadAbilities(manifest); // leaders' orders, tags and strikes (World.Leaders.cs)
        StartRecording(manifest);
    }

    private static uint BitOf(ControlModeSpec mode, string action)
    {
        int index = mode.Actions.IndexOf(action);
        return index is >= 0 and < 32 ? 1u << index : 0;
    }

    /// <summary>Where an agent's feet are, with their height (which floor it is on).</summary>
    private Vector3 Feet(Agent a) => new(PositionOf(a.EntityIndex), _entities[a.EntityIndex].Z);

    private static Vector2 Flat(Vector3 p) => new(p.X, p.Y);

    /// <summary>Seats a new persona in a slot and returns it.</summary>
    public Persona AddAgent(int slot, int team)
    {
        Persona persona = Persona.Generate(_options.Seed * 1000003UL + (ulong)slot * 7919UL + 17);
        if (!_options.DecisionSkill)
            persona = persona.WithoutDecisionSkill();
        Agent agent = new(slot, (byte)team, persona);
        // Stable per-bot constant (2026-11-18), in the
        // Persona.Constant pattern so the draw does not reshuffle the
        // persona's own stream: how readily it gives ground under fire
        // (suppression, World.Suppression.cs). Mean about 0.5, and strongly
        // tied to temperament — nervous and timid bots low (they duck early
        // and often), bold composed ones high (they stand and fight from
        // the open).
        agent.CoverDrive = Math.Clamp(0.25f + 0.5f * Persona.Constant(persona.Seed, 10, 0f, 1f)
            + 0.9f * (0.5f - persona.Nerve) - 0.3f * persona.Boldness, 0.05f, 0.95f);
        // Cast lean: a Holder ducks
        // early and often, a Rusher barely at all [guess].
        if (persona.Cast == CastKind.Holder)
            agent.CoverDrive = MathF.Max(agent.CoverDrive, 0.78f);
        else if (persona.Cast == CastKind.Rusher)
            agent.CoverDrive = MathF.Min(agent.CoverDrive, 0.2f);
        // Parties and lone wolves (World.Parties.cs): drawn before
        // the squad is assigned, so party members can share one.
        DrawParty(agent);
        if (slot >= _agentBySlot.Length)
            Array.Resize(ref _agentBySlot, Math.Max(slot + 1, _agentBySlot.Length * 2));
        _agentBySlot[slot] = agent;
        _agents.Add(agent);
        AssignSquad(agent);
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
        a.Goal = Goal.None;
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
                        m.Party = -1;
                }
            }
            agent.Party = -1;
        }
        // Agents are found from entities by their place in the list, which has just shifted.
        Array.Fill(_agentOfEntity, -1, 0, _entityCount);
        for (int i = 0; i < _agents.Count; i++)
        {
            if (_agents[i].EntityIndex >= 0)
                _agentOfEntity[_agents[i].EntityIndex] = i;
        }
        Stats.AgentsLeft++;
    }

    /// <summary>Runs one tick: takes in ground truth, updates every agent, and fills the controls to send back.</summary>
    /// <summary>The clock at the first tick: how long the match has run is <c>_now - _startedAt</c>.</summary>
    private double _startedAt;

    public void Tick(ObserveFrame frame, ActFrame act)
    {
        long t0 = Stopwatch.GetTimestamp();
        double now = frame.TimeMs / 1000.0;
        float dt = _started ? (float)Math.Clamp(now - _now, 0.001, 0.25) : 1f / _tickHz;
        if (!_started)
            _startedAt = now;
        _started = true;
        _now = now;
        _tickDt = dt;
        _tick = frame.Tick;
        _pathBudget = _options.MaxPathRequestsPerTick;
        long raysBefore = _map.RaysCast + (_map.Mesh?.RaysCast ?? 0);

        Ingest(frame);
        if (_tick % (uint)_tickHz == 0)
        {
            UpdateLeaders();
            UpdateSquads();
            UpdateContacts();
        }
        if (_tick % 15 == 0)
            UpdateFidelity();
        long t1 = Stopwatch.GetTimestamp();

        // Who perceives this tick, then their sight rays on every core (each into its own slot,
        // World.Perception.cs Look), then the rest one agent at a time in slot order as before.
        _perceivers.Clear();
        foreach (Agent a in _agents)
            if (a.Alive && (_tick + (uint)a.Slot) % (a.Tier == Tier.Full ? 3u : 6u) == 0)
                _perceivers.Add(a);
        LookAll();
        for (int k = 0; k < _perceivers.Count; k++)
        {
            Agent a = _perceivers[k];
            Perceive(a, _sightings[k].AsSpan(0, _sightingCounts[k]));
            UpdateBodySpace(a);
            HearFootsteps(a, (a.Tier == Tier.Full ? 3u : 6u) * dt);
        }
        long t2 = Stopwatch.GetTimestamp();

        foreach (Agent a in _agents)
        {
            if (a.Alive && (a.NeedsDecision || (_tick + (uint)a.Slot * 3) % 8 == 0))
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
            if ((_tick + (uint)a.Slot) % period != 0)
                continue;
            if (a.Tier == Tier.Full)
                Stats.FullAgentTicks++;
            else
                Stats.ReducedAgentTicks++;
            float step = dt * period;
            Stats.GoalTicks[(int)a.Goal]++;
            ref EntityRecord body = ref _entities[a.EntityIndex];
            if (body.Vx * body.Vx + body.Vy * body.Vy < 0.04f)
                Stats.GoalStill[(int)a.Goal]++;
            try
            {
                RunSkill(a, step);
                RunMotor(a, step, act);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Fault(a, "skill", e);
            }
        }
        EmitLeadCommands(act);
        long t4 = Stopwatch.GetTimestamp();
        RecordFrame(frame);
        Stats.RecordMs += Stopwatch.GetElapsedTime(t4).TotalMilliseconds;

        Stats.Rays += _map.RaysCast + (_map.Mesh?.RaysCast ?? 0) - raysBefore;
        Stats.AddTick(
            Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds,
            Stopwatch.GetElapsedTime(t3, t4).TotalMilliseconds);
    }

    private void Ingest(ObserveFrame frame)
    {
        for (int i = 0; i < frame.EntityCount; i++)
        {
            ref EntityRecord record = ref frame.Entities[i];
            if (!_entityIndex.TryGetValue(record.Id, out int index))
            {
                index = _entityCount++;
                if (index == _entities.Length)
                {
                    Array.Resize(ref _entities, index * 2);
                    Array.Resize(ref _entitySeenTick, index * 2);
                    Array.Resize(ref _agentOfEntity, index * 2);
                    Array.Resize(ref _shotAt, index * 2);
                    Array.Resize(ref _bucketItems, index * 2);
                    Array.Resize(ref _near, index * 2);
                }
                _entityIndex[record.Id] = index;
                _agentOfEntity[index] = -1;
                _shotAt[index] = double.NegativeInfinity;
            }
            _entities[index] = record;
            _entitySeenTick[index] = frame.Tick;
        }
        IngestVehicles();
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
            bool alive = (_entities[index].Flags & EntityFlags.Alive) != 0;
            if (!alive && agent.Alive)
                OnAgentDied(agent);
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
                }
            }
            // In the turret mode the cooldown bytes are the gun's heat (World.Guns.cs), not the gear's.
            if (agent.Gear is { } gear && record.ControlMode == ControlMode.FootShooter)
                ReadCooldowns(gear, record.Cooldowns, _now);
            UpdateSeat(agent, ref record, alive);
            agent.Alive = alive;
        }

        if (_observers.Length < frame.ObserverCount)
            _observers = new ObserverRecord[frame.ObserverCount];
        Array.Copy(frame.Observers, _observers, frame.ObserverCount);
        _observerCount = frame.ObserverCount;

        // Counting sort of living players into buckets.
        Array.Clear(_bucketStart);
        for (int i = 0; i < _entityCount; i++)
        {
            if (IsLivePlayer(i))
                _bucketStart[BucketOf(_entities[i].X, _entities[i].Y) + 1]++;
        }
        for (int b = 1; b < _bucketStart.Length; b++)
            _bucketStart[b] += _bucketStart[b - 1];
        Span<int> cursor = _bucketStart.Length <= 1024 ? stackalloc int[_bucketStart.Length] : new int[_bucketStart.Length];
        _bucketStart.CopyTo(cursor);
        for (int i = 0; i < _entityCount; i++)
        {
            if (IsLivePlayer(i))
                _bucketItems[cursor[BucketOf(_entities[i].X, _entities[i].Y)]++] = i;
        }
    }

    private bool IsLivePlayer(int index) =>
        _entitySeenTick[index] == _tick
        && _entities[index].Kind == EntityKind.Player
        && (_entities[index].Flags & EntityFlags.Alive) != 0
        && ((_entities[index].Flags & EntityFlags.InSeat) == 0 || !Riding(index));

    private int BucketOf(float x, float y)
    {
        int bx = Math.Clamp((int)((x - _map.Origin.X) / BucketSize), 0, _bucketsX - 1);
        int by = Math.Clamp((int)((y - _map.Origin.Y) / BucketSize), 0, _bucketsY - 1);
        return by * _bucketsX + bx;
    }

    /// <summary>Indices of living players within a radius, written to <see cref="_near"/>.</summary>
    private int QueryNear(Vector2 position, float radius) => QueryNear(position, radius, _near);

    /// <summary>The same into a caller's buffer (one per thread in the parallel sight pass); reads only.</summary>
    private int QueryNear(Vector2 position, float radius, int[] _near)
    {
        int x0 = Math.Clamp((int)((position.X - radius - _map.Origin.X) / BucketSize), 0, _bucketsX - 1);
        int x1 = Math.Clamp((int)((position.X + radius - _map.Origin.X) / BucketSize), 0, _bucketsX - 1);
        int y0 = Math.Clamp((int)((position.Y - radius - _map.Origin.Y) / BucketSize), 0, _bucketsY - 1);
        int y1 = Math.Clamp((int)((position.Y + radius - _map.Origin.Y) / BucketSize), 0, _bucketsY - 1);
        float r2 = radius * radius;
        int count = 0;
        for (int by = y0; by <= y1; by++)
        {
            for (int bx = x0; bx <= x1; bx++)
            {
                int bucket = by * _bucketsX + bx;
                for (int k = _bucketStart[bucket]; k < _bucketStart[bucket + 1]; k++)
                {
                    int index = _bucketItems[k];
                    float dx = _entities[index].X - position.X, dy = _entities[index].Y - position.Y;
                    if (dx * dx + dy * dy <= r2)
                        _near[count++] = index;
                }
            }
        }
        return count;
    }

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
            bool full = _options.ForceFullFidelity || a.Mode == ControlMode.Drive; // a driver steers every tick
            Vector2 position = PositionOf(a.EntityIndex);
            Vector3 head = new(position, _entities[a.EntityIndex].Z + EyeHeight);
            for (int i = 0; i < _observerCount && !full; i++)
            {
                Vector3 eye = new(_observers[i].X, _observers[i].Y, _observers[i].Z);
                float d2 = Vector2.DistanceSquared(new Vector2(eye.X, eye.Y), position);
                full = _observers[i].Spectating == a.EntityId
                    || d2 < 30f * 30f
                    || (d2 < 150f * 150f && _map.LineOfSight(eye, head));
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

    private Vector2 PositionOf(int entityIndex) => new(_entities[entityIndex].X, _entities[entityIndex].Y);

    internal static float WrapAngle(float a)
    {
        while (a > MathF.PI)
            a -= 2 * MathF.PI;
        while (a < -MathF.PI)
            a += 2 * MathF.PI;
        return a;
    }
}
