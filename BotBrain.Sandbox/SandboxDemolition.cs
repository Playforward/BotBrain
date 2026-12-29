using System.Numerics;
using System.Text.Json.Serialization;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// A structure the other side destroys and its own side repairs, as written
/// in an <c>--objectives</c> file's <c>structures</c> list (2026-12-01):
/// The reference game's demolition objectives (the mortar batteries, class
/// ObjectiveDemolitionStructural [data]). The times are the level's
/// (activate, complete, deactivate, repair, minRepair [data]).
/// </summary>
internal sealed class DemolitionSpec
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("x")] public float X { get; set; }
    [JsonPropertyName("y")] public float Y { get; set; }
    [JsonPropertyName("z")] public float Z { get; set; }
    [JsonPropertyName("radius")] public float Radius { get; set; } = 2.5f;
    /// <summary>The side it belongs to.</summary>
    [JsonPropertyName("team")] public int Team { get; set; }
    /// <summary>Seconds of interact to set a charge, the charge's fuse, seconds of interact to pull it.</summary>
    [JsonPropertyName("arm_s")] public float ArmS { get; set; } = 3.5f;
    [JsonPropertyName("fuse_s")] public float FuseS { get; set; } = 20f;
    [JsonPropertyName("defuse_s")] public float DefuseS { get; set; } = 2.5f;
    /// <summary>One repairer's time from destroyed to whole, and the fastest any number can do it.</summary>
    [JsonPropertyName("repair_s")] public float RepairS { get; set; } = 60f;
    [JsonPropertyName("min_repair_s")] public float MinRepairS { get; set; } = 10f;
    /// <summary>A leader's strike landing within this of it destroys it [guess: the commentary says a strike can; how is not known]; 0 never.</summary>
    [JsonPropertyName("strike_m")] public float StrikeM { get; set; }
    /// <summary>While it is down its side's leaders cannot call strikes (the mortar batteries [data]).</summary>
    [JsonPropertyName("strikes_off_when_down")] public bool StrikesOffWhenDown { get; set; }
    /// <summary>While it stands, the other side's strikes within this of it are refused (an anti-air battery); 0 none.</summary>
    [JsonPropertyName("shields_m")] public float ShieldsM { get; set; }
    /// <summary>What it is worth to its side, 0-1 (GoalSpec.Value); absent: none sent.</summary>
    [JsonPropertyName("value")] public float? Value { get; set; }
    /// <summary>The squads whose area it is (GoalSpec.Squads); absent: everyone's.</summary>
    [JsonPropertyName("squads")] public List<int>? Squads { get; set; }
}

/// <summary>
/// The sandbox's demolition structures. The brain sees each as an
/// <c>interact</c> objective with <c>tool: "repair"</c>: owner its own side
/// and integrity 1 while it stands; owner the side that set a charge while
/// the charge runs; its own side's again with integrity 0, rising as it is
/// repaired, once destroyed (ATTACH-PROTOCOL 6.3).
/// </summary>
internal sealed class SandboxDemolition
{
    private sealed class State(DemolitionSpec spec)
    {
        public readonly DemolitionSpec Spec = spec;
        public float Integrity = 1;
        public int ArmedBy = -1;
        public float FuseEndsAt;
        public uint Worker;
        public float Worked;
        public int SentOwner = spec.Team;
        public float SentIntegrity = 1;
        public int Charges, Pulled, Destroyed, ByStrike, Repaired;
        public float DownSeconds;
    }

    private readonly List<State> _states;

    public SandboxDemolition(IEnumerable<DemolitionSpec> specs) => _states = [.. specs.Select(s => new State(s))];

    public int Count => _states.Count;

    /// <summary>Whether someone at a point touches a structure's body with a repair tool, by its id (a gate, roadblock or bridge: Simulation's barriers).</summary>
    public Func<int, Vector3, bool>? Touches { get; set; }

    public IEnumerable<(int Id, string Name)> Named() => _states.Select(s => (s.Spec.Id, s.Spec.Name));

    /// <summary>How whole a structure is, 0 to 1.</summary>
    public float WholenessOf(int id) => _states.First(s => s.Spec.Id == id).Integrity;

    /// <summary>Over all structures: charges set, charges pulled, times destroyed (and by strikes), times repaired to whole.</summary>
    public int Charges => _states.Sum(s => s.Charges);
    public int Pulled => _states.Sum(s => s.Pulled);
    public int Destroyed => _states.Sum(s => s.Destroyed);
    public int ByStrike => _states.Sum(s => s.ByStrike);
    public int Repaired => _states.Sum(s => s.Repaired);

    /// <summary>Charges set on one structure (tests).</summary>
    public int ChargesOn(int id) => _states.First(s => s.Spec.Id == id).Charges;

    /// <summary>A structure's integrity now (1 whole).</summary>
    public float IntegrityOf(int id) => _states.First(s => s.Spec.Id == id).Integrity;

    /// <summary>Sets a charge on a structure as if <paramref name="team"/> had (tests).</summary>
    public void Arm(int id, int team, float now)
    {
        State s = _states.First(q => q.Spec.Id == id);
        s.ArmedBy = team;
        s.FuseEndsAt = now + s.Spec.FuseS;
        s.Charges++;
    }

    /// <summary>Makes a structure whole at once; the brain hears of it as of any other repair (tests).</summary>
    public void Mend(int id) => _states.First(q => q.Spec.Id == id).Integrity = 1;

    private static int OwnerOf(State s) => s.ArmedBy >= 0 ? s.ArmedBy : s.Spec.Team;

    public IEnumerable<PlaceGoal> Infos() => _states.Select(s => new InteractTargetGoal
    {
        Id = s.Spec.Id, Tool = "repair", X = s.Spec.X, Y = s.Spec.Y, Z = s.Spec.Z, Radius = s.Spec.Radius,
        OwnerTeam = OwnerOf(s), Progress = s.Integrity, Value = s.Spec.Value, Squads = s.Spec.Squads,
    });

    /// <summary>Whether a side's strikes are off: one of its structures that switches them off is down.</summary>
    public bool StrikesOff(int team) => _states.Any(s => s.Spec.Team == team && s.Spec.StrikesOffWhenDown && s.Integrity < 1f);

    /// <summary>Whether a strike of a side at a place is refused: its strikes are off, or a structure of the other side shields the place.</summary>
    public bool StrikeRefused(int team, Vector2 at) => StrikesOff(team)
        || _states.Any(s => s.Spec.Team != team && s.Spec.ShieldsM > 0 && s.Integrity >= 1f && Vector2.Distance(at, new Vector2(s.Spec.X, s.Spec.Y)) <= s.Spec.ShieldsM);

    /// <summary>A strike landed: the other side's standing structures within its reach are destroyed.</summary>
    public void StrikeLanded(Vector3 at, float radius, int team, List<EventRecord> events)
    {
        foreach (State s in _states)
        {
            if (s.Spec.Team == team || s.Spec.StrikeM <= 0 || s.Integrity < 1f
                || Vector2.Distance(new Vector2(at.X, at.Y), new Vector2(s.Spec.X, s.Spec.Y)) > MathF.Min(radius, s.Spec.StrikeM))
                continue;
            s.ByStrike++;
            Destroy(s);
            Send(s, events, force: true);
        }
    }

    private static void Destroy(State s)
    {
        s.Integrity = 0;
        s.ArmedBy = -1;
        s.Worker = 0;
        s.Worked = 0;
        s.Destroyed++;
    }

    public void Step(List<SimPlayer> players, List<EventRecord> events, float now)
    {
        foreach (State s in _states)
        {
            DemolitionSpec spec = s.Spec;
            Vector2 at = new(spec.X, spec.Y);
            if (s.Integrity < 1f)
            {
                s.DownSeconds += Simulation.Dt;
                int working = 0;
                foreach (SimPlayer p in players)
                {
                    if (p.Alive && !p.Downed && p.Vehicle is null && p.Team == spec.Team && (p.Held & Simulation.BitUseItem) != 0 && now >= p.BusyUntil
                        // At its middle, or touching any part of it (2026-12-21).
                        && (Vector2.Distance(p.Position, at) <= spec.Radius + 0.5f && MathF.Abs(p.Z - spec.Z) < 3f
                            || Touches?.Invoke(spec.Id, new Vector3(p.Position, p.Z)) == true)
                        && p.Gear.Any(g => g.Spec.Use == "structure" && g.Spec.Effects?.Contains("repair") == true))
                        working++;
                }
                if (working > 0)
                {
                    s.Integrity = MathF.Min(1f, s.Integrity + MathF.Min(working / spec.RepairS, 1f / spec.MinRepairS) * Simulation.Dt);
                    if (s.Integrity >= 1f)
                        s.Repaired++;
                }
                Send(s, events, force: false);
                continue;
            }
            if (s.ArmedBy >= 0 && now >= s.FuseEndsAt)
            {
                Destroy(s);
                Send(s, events, force: true);
                continue;
            }
            // Interact held at it: the other side sets a charge on it standing; its own side pulls a running one.
            SimPlayer? worker = null;
            foreach (SimPlayer p in players)
            {
                if (!p.Alive || p.Downed || p.Parachuting || p.Vehicle is not null || (p.Held & Simulation.BitInteract) == 0
                    || (Vector2.Distance(p.Position, at) > spec.Radius || MathF.Abs(p.Z - spec.Z) > 3f)
                        && Touches?.Invoke(spec.Id, new Vector3(p.Position, p.Z)) != true)
                    continue;
                bool may = s.ArmedBy >= 0 ? p.Team == spec.Team : p.Team != spec.Team;
                if (!may)
                    continue;
                if (worker is null || p.Id == s.Worker)
                    worker = p;
            }
            if (worker is null || worker.Id != s.Worker)
            {
                s.Worker = worker?.Id ?? 0;
                s.Worked = 0;
            }
            if (worker is not null)
            {
                s.Worked += Simulation.Dt;
                if (s.ArmedBy < 0 && s.Worked >= spec.ArmS)
                {
                    s.ArmedBy = worker.Team;
                    s.FuseEndsAt = now + spec.FuseS;
                    s.Charges++;
                    s.Worker = 0;
                    s.Worked = 0;
                }
                else if (s.ArmedBy >= 0 && s.Worked >= spec.DefuseS)
                {
                    s.ArmedBy = -1;
                    s.Pulled++;
                    s.Worker = 0;
                    s.Worked = 0;
                }
            }
            Send(s, events, force: false);
        }
    }

    /// <summary>An objective event when the owner changes, at each tenth of integrity, and when whole.</summary>
    private static void Send(State s, List<EventRecord> events, bool force)
    {
        int owner = OwnerOf(s);
        if (!force && owner == s.SentOwner && MathF.Floor(s.Integrity * 10) == MathF.Floor(s.SentIntegrity * 10)
            && (s.Integrity >= 1) == (s.SentIntegrity >= 1))
            return;
        s.SentOwner = owner;
        s.SentIntegrity = s.Integrity;
        events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)s.Spec.Id, B = (uint)owner, Value = s.Integrity });
    }

    public string Summary() =>
        "  structures " + string.Join("   ", _states.Select(s =>
            $"{(s.Spec.Name.Length > 0 ? s.Spec.Name : s.Spec.Id.ToString())} (team {s.Spec.Team}): {s.Charges} charges set, {s.Pulled} pulled, "
            + $"destroyed {s.Destroyed} ({s.ByStrike} by strikes), repaired {s.Repaired}, down {s.DownSeconds:F0} s{(s.Integrity < 1 ? $", down now ({s.Integrity:P0})" : s.ArmedBy >= 0 ? ", armed now" : "")}"));
}
