using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// What is known of one match, for every part of the brain (V2-B): the clock, who is where, the map, the settings scaled to
/// it, and the facts all of them go by (objectives, zones, squads, vehicles, where enemies were seen). It decides nothing.
/// </summary>
internal sealed partial class WorldContext
{
    internal const int MaxTracks = 4;
    internal const float BucketSize = 32f;
    internal readonly BodyHeights Body;
    internal float EyeHeight => Body.Eye;
    internal float ChestHeight => Body.Chest;

    internal readonly GridMap Map;
    internal readonly BrainOptions Options;
    /// <summary>As read, with the settings marked for it scaled to this match (WorldContext.Rulers.cs).</summary>
    internal TuningProfile Tuning;
    internal readonly int SquadSize;
    internal readonly float MinimapRange;
    internal readonly float FootstepRange;
    /// <summary>True when the world runs without K3's decision skill (<see cref="BrainOptions.DecisionSkill"/> off).</summary>
    internal bool K3Off => !Options.DecisionSkill;
    internal readonly int TickHz;
    internal readonly string TuningHash;

    internal bool LeadershipActive => Abilities.Length > 0 || ChainKnown;
    internal bool FrontLineActive => Repairs.Length > 0;
    internal bool VehiclesActive => VehicleClasses.Count > 0;

    /// <summary>[guess] Non-player transient entities not seen for this many seconds are evicted from the entity table.</summary>
    internal const float EntityEvictSeconds = 5f;
    /// <summary>[guess] How often expired transient entities are compacted out of the entity table, seconds.</summary>
    private const double EntityEvictInterval = 1.0;

    internal readonly EntityStore EntityStore;
    internal readonly HumanMotor Motor = new();
    internal readonly MatchRecorder Recorder = new();

    internal EntityRecord[] Entities => EntityStore.Entities;
    internal uint[] EntitySeenTick => EntityStore.SeenTick;
    private double[] _entitySeenAt => EntityStore.SeenAt;
    internal int[] AgentOfEntity => EntityStore.AgentOfEntity;
    /// <summary>When each entity last fired, as far as the brain heard.</summary>
    internal double[] ShotAt => EntityStore.ShotAt;
    internal int EntityCount => EntityStore.Count;
    internal Dictionary<uint, int> EntityIndex => EntityStore.Index;
    internal int[] Near => EntityStore.Near;

    internal readonly List<Agent> Agents = [];
    internal Agent?[] AgentBySlot = new Agent?[1024];
    internal readonly Dictionary<uint, PlayerIdentity> Players = [];
    internal readonly string Title;
    internal readonly RosterStore? Roster;
    internal readonly bool OwnsRoster;
    internal readonly bool CanBrainSeatLeave;
    internal readonly bool CanStaggerJoins;
    internal readonly HashSet<string> ActiveAccounts = new(StringComparer.Ordinal);
    internal readonly Dictionary<int, int> CliquePartyByTeam = [];
    internal readonly Queue<(int Slot, string Reason)> PendingBrainLeaves = new();
    internal readonly Dictionary<byte, double> LastTeamRageQuitAt = [];
    internal ObserverRecord[] Observers => EntityStore.Observers;
    internal int ObserverCount => EntityStore.ObserverCount;
    internal readonly bool[] Hostile = new bool[256 * 256];

    internal readonly uint BitFire, BitSprint, BitReload, BitInteract, BitUseItem, BitGiveUp;
    internal readonly uint BitAim, BitCrouch, BitProne, BitJump, BitMelee, BitSwapWeapon, BitVault, BitClimb;
    internal readonly HashSet<string> UsedNames = new(StringComparer.OrdinalIgnoreCase);
    internal readonly float MaxTurn, MaxPitch, Deadzone, InverseExponent, SprintHeard, SprintMs;

    internal double Now;
    internal float TickDt = 1f / 30f;
    internal uint Tick;
    /// <summary>The tick played before this one: the one just before it, or further back when late frames were dropped.</summary>
    internal uint TickBefore;

    /// <summary>
    /// Whether work done every <paramref name="every"/> ticks is due: its tick is this one, or was among those dropped
    /// since the last one played (V2-0b). Asking for the exact tick number instead, a brain that steadily plays every
    /// second or third frame can miss all of them. <paramref name="phase"/> spreads agents over the ticks.
    /// </summary>
    internal bool Due(uint every, uint phase = 0) => (Tick + phase) / every != (TickBefore + phase) / every;

    /// <summary>
    /// The time that work due every <paramref name="every"/> ticks stands for, s: that many ticks, or all the time since
    /// the last tick played where that is longer. Not simply so many times the tick's own time, which with frames dropped
    /// is already several ticks long.
    /// </summary>
    internal float Beat(uint every) => TickDt * MathF.Max(1f, every / (float)Math.Max(1u, Tick - TickBefore));

    /// <summary>
    /// A route worked out on another thread. In a match played faster than the clock it is waited for at once: what a driver
    /// ran into is marked on the map the searches read (NavMap.MarkVehicleStuck), and with one still running it was chance
    /// whether it saw the mark, so the same match was not always the same again.
    /// </summary>
    internal Task<T> InBackground<T>(Func<T> work, CancellationToken stop)
    {
        Task<T> job = Task.Run(work, stop);
        if (Options.WaitForDriveRoutes)
            Task.WaitAny([job], 5000);
        return job;
    }

    internal bool Started;
    internal int PathBudget;
    internal readonly CancellationTokenSource Cts = new();
    internal bool Closed;

    public int Id { get; }
    public BrainStats Stats { get; } = new();

    internal readonly ControlIntake Controls;

    /// <summary>The kinds of game being played, in the order they are asked; the ones the host brought are last.</summary>
    internal IGenreModule[] Modules = [];
    /// <summary>Which of them has a player's hands in each control mode, by the mode's number; null where none says so.</summary>
    internal readonly IGenreModule?[] ModuleOfMode = new IGenreModule?[256];
    internal readonly IGenreModule[] OtherModules;
    /// <summary>How long the step an agent is being moved for is, s, and where its commands go.</summary>
    internal float StepS;
    internal ActFrame Out = new();

    /// <summary>What a module keeps for an agent (<see cref="IGenreModule.CreateAgentState"/>).</summary>
    internal object? StateOf(Agent a, IGenreModule module) =>
        Array.IndexOf(Modules, module) is >= 0 and var i && i < a.ModuleStates.Length ? a.ModuleStates[i] : null;

    /// <summary>Reads what the game says of itself; what a part of the brain makes of it is that part's to read.</summary>
    public WorldContext(int id, Manifest manifest, GridMap map, BrainOptions options)
    {
        if (manifest.Problems() is { Count: > 0 } wrong)
            throw new ArgumentException(string.Join("; ", wrong));
        OtherModules = options.ModulesFor(manifest);
        Controls = new ControlIntake(manifest, OtherModules);
        if (!Controls.Any)
            throw new ArgumentException("this build of the brain does not support any control mode in the manifest");
        ControlContract? mode = Controls.Contract(ControlMode.FootShooter);
        KitIntake kit = KitIntake.Of(manifest);
        Id = id;
        Game = manifest;
        Course = CourseIntake.Of(manifest.Space) is { } course ? new SideScroll25DNavigator(course) : null;
        Track = TrackIntake.Of(manifest.Space) is { } track ? new TrackNavigator(track) : null;
        Title = string.IsNullOrWhiteSpace(manifest.Title) ? "unknown" : manifest.Title;
        ManifestItems = kit.Items;
        OwnGravity = manifest.Space.GravityMS2;
        Map = map;
        _ = map.OneWayPocketCells; // worked out once per map, here rather than mid-tick
        Options = options;
        CanBrainSeatLeave = manifest.Capabilities.Contains("brain_seat_leave");
        CanStaggerJoins = options.StaggeredJoins || manifest.Capabilities.Contains("staggered_joins");
        if (options.SharedRoster is not null)
        {
            Roster = options.SharedRoster;
            OwnsRoster = false;
        }
        else if (!string.IsNullOrWhiteSpace(options.RosterPath))
        {
            Roster = new RosterStore(options.RosterPath, options.RosterSize, options.RosterSeed);
            OwnsRoster = true;
        }
        Tuning = options.Tuning ?? TuningPresets.Load(options.Preset, options.TuningPath, manifest.Title);
        TuningHash = Tuning.ComputeHash();
        MeasureGame(); // the ground and the guns (WorldContext.Rulers.cs)
        Body = BodyHeights.Of(mode?.Body);
        Motor.EyeHeight = Body.Eye;
        Motor.Hands = Tuning.Individuality.Enabled ? Tuning.Individuality.Hands : null;
        FriendlyFire = manifest.Teams.FriendlyFireShare is > 0;
        SquadSize = manifest.Teams.SquadSize is > 0 ? manifest.Teams.SquadSize.Value : Math.Max(1, Tuning.Objectives.SquadSize);
        MinimapRange = manifest.MinimapRangeM is > 0 ? manifest.MinimapRangeM.Value : Tuning.Perception.MinimapRange;
        FootstepRange = manifest.FootstepRangeM is > 0 ? manifest.FootstepRangeM.Value : Tuning.Perception.FootstepRange;
        TickHz = Math.Max(1, manifest.TickHz);
        BitFire = mode is not null ? BitOf(mode, "fire") : 0;
        BitSprint = mode is not null ? BitOf(mode, "sprint") : 0;
        BitReload = mode is not null ? BitOf(mode, "reload") : 0;
        BitInteract = mode is not null ? BitOf(mode, "interact") : 0;
        BitUseItem = mode is not null ? BitOf(mode, "use_item") : 0;
        BitGiveUp = mode is not null ? BitOf(mode, "give_up") : 0;
        BitAim = mode is not null ? BitOf(mode, "aim") : 0;
        BitCrouch = mode is not null ? BitOf(mode, "crouch") : 0;
        BitProne = mode is not null ? BitOf(mode, "prone") : 0;
        BitJump = mode is not null ? BitOf(mode, "jump") : 0;
        BitMelee = mode is not null ? BitOf(mode, "melee") : 0;
        BitSwapWeapon = mode is not null ? BitOf(mode, "swap_weapon") : 0;
        BitVault = mode is not null ? BitOf(mode, TraversalActions.Vault) : 0;
        BitClimb = mode is not null ? BitOf(mode, TraversalActions.Climb) : 0;
        foreach (int team in manifest.Teams.Ids)
            TeamIds.Add((byte)team);
        ControlContract? lookMode = mode ?? Controls.Contract(ControlMode.Turret);
        LookSpec look = lookMode?.Look ?? new LookSpec();
        MoveSpec move = mode?.Move ?? new MoveSpec();
        Motor.SprintForwardOnly = move.SprintForwardOnly;
        MaxTurn = look.MaxTurnDegS * MathF.PI / 180f;
        // Faster than halfway between the game's walk and sprint is a sprint,
        // heard as footsteps: for bodies that flag only some sprinters.
        SprintHeard = (move.WalkMS + move.SprintMS) / 2f;
        SprintMs = MathF.Max(1f, move.SprintMS);
        MaxPitch = look.MaxPitchDegS * MathF.PI / 180f;
        Deadzone = look.Deadzone;
        InverseExponent = 1f / MathF.Max(0.1f, look.CurveExponent);
        foreach (int[] pair in manifest.Teams.Hostile)
        {
            if (pair.Length != 2)
                continue;
            Hostile[(byte)pair[0] * 256 + (byte)pair[1]] = true;
            Hostile[(byte)pair[1] * 256 + (byte)pair[0]] = true;
        }
        EntityStore = new EntityStore(map.Origin.X, map.Origin.Y, map.WorldWidth, map.WorldHeight);
    }

    internal static uint BitOf(ControlContract mode, string action)
    {
        int index = mode.Actions.IndexOf(action);
        return index is >= 0 and < 32 ? 1u << index : 0;
    }

    /// <summary>Where an agent's feet are, with their height (which floor it is on).</summary>
    internal Vector3 Feet(Agent a) => new(PositionOf(a.EntityIndex), Entities[a.EntityIndex].Z);

    internal static Vector2 Flat(Vector3 p) => new(p.X, p.Y);

    /// <summary>The newest agent fault, for the host's log; see <see cref="BrainStats.Faults"/>.</summary>
    public string? LastFault { get; set; }

    /// <summary>
    /// An agent update threw. That is a bug, but one bot's bug must not end the
    /// link: the body would take every bot out (live 2026-11-16, all 63 at once).
    /// Count it, keep the text for the log, and put the agent back to no goal.
    /// </summary>
    internal void Fault(Agent a, string phase, Exception e)
    {
        Stats.Faults++;
        LastFault = $"{phase} slot {a.Slot} goal {a.Goal} camp {a.Camping.Spot} hunt {a.Hunting.Reason}: {e}";
        SetGoal(a, Goal.None);
        a.Hunting.Reason = HuntReason.None;
        a.Nav.HasSteer = false;
        a.Nav.Path.Clear();
        a.NeedsDecision = true;
    }

    internal void RequestBrainLeave(int slot, string reason) => PendingBrainLeaves.Enqueue((slot, reason));

    /// <summary>The clock at the first tick: how long the match has run is <c>_now - _startedAt</c>.</summary>
    internal double StartedAt;

    internal bool IsLivePlayer(int index) =>
        EntitySeenTick[index] == Tick
        && Entities[index].Kind == EntityKind.Player
        && (Entities[index].Flags & EntityFlags.Alive) != 0
        && ((Entities[index].Flags & EntityFlags.InSeat) == 0 || !Riding(index));

    internal bool IsVehicleEntity(uint id) => VehicleOf.ContainsKey(id);

    internal bool IsEntityTracked(uint entityId)
    {
        foreach (Agent a in Agents)
        {
            for (int t = 0; t < MaxTracks; t++)
            {
                if (a.Perception.Tracks[t].State != TrackState.Free && a.Perception.Tracks[t].Entity == entityId)
                    return true;
            }
        }
        return false;
    }

    private int BucketOf(float x, float y) => EntityStore.BucketOf(x, y);

    /// <summary>Indices of living players within a radius, written to <see cref="Near"/>.</summary>
    internal int QueryNear(Vector2 position, float radius) => EntityStore.QueryNear(position, radius);

    /// <summary>The same into a caller's buffer (one per thread in the parallel sight pass); reads only.</summary>
    internal int QueryNear(Vector2 position, float radius, int[] near) => EntityStore.QueryNear(position, radius, near);

    internal Vector2 PositionOf(int entityIndex) => EntityStore.PositionOf(entityIndex);

    internal static float WrapAngle(float a)
    {
        while (a > MathF.PI)
            a -= 2 * MathF.PI;
        while (a < -MathF.PI)
            a += 2 * MathF.PI;
        return a;
    }
}
