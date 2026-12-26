using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotBrain.Core;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>One objective worked by hand, as written in an <c>--objectives</c> file.</summary>
internal sealed class InteractSpec
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("x")] public float X { get; set; }
    [JsonPropertyName("y")] public float Y { get; set; }
    [JsonPropertyName("z")] public float Z { get; set; }
    /// <summary>How close a player must stand to work it, metres.</summary>
    [JsonPropertyName("radius")] public float Radius { get; set; } = 2.5f;
    /// <summary>The team that owns it at the start (the defenders).</summary>
    [JsonPropertyName("owner")] public int Owner { get; set; }
    /// <summary>Objectives a team must hold, settled, before it can work this one.</summary>
    [JsonPropertyName("requires")] public List<int> Requires { get; set; } = [];
    /// <summary>The squads whose area it is (GoalSpec.Squads; with --leaders, team * 16 + the squad's number); absent: everyone's.</summary>
    [JsonPropertyName("squads")] public List<int>? Squads { get; set; }
    /// <summary>Seconds of holding interact to start a claim, and to undo one that is running.</summary>
    [JsonPropertyName("work")] public float Work { get; set; } = 3f;
    [JsonPropertyName("undo")] public float Undo { get; set; } = 3f;
    /// <summary>Seconds a claim runs before it settles.</summary>
    [JsonPropertyName("hold")] public float Hold { get; set; } = 20f;
    /// <summary>Whether its first owners can claim it back once it is lost.</summary>
    [JsonPropertyName("retake")] public bool Retake { get; set; } = true;
    /// <summary>Settled by the attackers, the match is won (Sabotage's C).</summary>
    [JsonPropertyName("final")] public bool Final { get; set; }
    /// <summary>Opening, it locks the objectives it requires so they can no longer change hands (Sabotage locks A and B once C opens).</summary>
    [JsonPropertyName("locks_requires")] public bool LocksRequires { get; set; }
    /// <summary>
    /// A vehicle to bring here (2026-12-02, the reference game's vehicle arrivals): not
    /// worked by hand; won when the vehicle placed at <see cref="CarrySpec.CarryPoint"/>
    /// comes within <see cref="Radius"/> driven by a team that may work it
    /// (its <see cref="Requires"/> held). The brain is told primitive "carry"
    /// with the vehicle as the attached entity.
    /// </summary>
    [JsonPropertyName("carry")] public CarrySpec? Carry { get; set; }
    /// <summary>
    /// Shut until one team holds, settled, <see cref="OpensWhenHeld"/> of
    /// these (an objective that opens for whoever holds the others): then they lock and it opens as that
    /// team's. Taken by another team, they reset to nobody's and it shuts.
    /// Not sent to the brain as requires: only its lock and owner are.
    /// </summary>
    [JsonPropertyName("opens_with")] public List<int> OpensWith { get; set; } = [];
    [JsonPropertyName("opens_when_held")] public int OpensWhenHeld { get; set; } = 2;
    /// <summary>Points to the team that takes it from its holder (a reset), as the score's own points (negative takes them off).</summary>
    [JsonPropertyName("reset_points")] public int ResetPoints { get; set; }
}

/// <summary>A vehicle to bring to an objective: the placed vehicle's spawn point (the vehicles file's <c>point</c>), and the points its arrival takes off the objective's owners.</summary>
internal sealed class CarrySpec
{
    [JsonPropertyName("carry_point")] public int CarryPoint { get; set; }
    [JsonPropertyName("score")] public int Score { get; set; }
}

/// <summary>Spawn waves per team, as the reference game runs them: the first so many seconds after the start, then one every so many.</summary>
internal sealed class WaveSpec
{
    [JsonPropertyName("first")] public List<float> First { get; set; } = [];
    [JsonPropertyName("every")] public List<float> Every { get; set; } = [];
}

/// <summary>
/// A spawn point that opens with an objective, as the reference game's Sabotage opens the
/// attackers' drop zones once both uplinks are held: the same moment the
/// final objective opens. Its height is
/// the point's own; one in the air is a parachute drop.
/// </summary>
internal sealed class ForwardSpawnSpec
{
    [JsonPropertyName("team")] public int Team { get; set; }
    [JsonPropertyName("x")] public float X { get; set; }
    [JsonPropertyName("y")] public float Y { get; set; }
    [JsonPropertyName("z")] public float Z { get; set; }
    /// <summary>The objective whose opening opens this point.</summary>
    [JsonPropertyName("opens_with")] public int OpensWith { get; set; }
}

/// <summary>
/// A points race by held objectives, as the reference game's command-post mode runs it
///: every so many seconds each team loses the points
/// for how many of the listed objectives the other side holds, settled. A
/// team at 0, or the clock run out, ends the match: the most points win.
/// </summary>
internal sealed class BleedSpec
{
    /// <summary>The objectives that count.</summary>
    [JsonPropertyName("posts")] public List<int> Posts { get; set; } = [];
    [JsonPropertyName("every")] public float Every { get; set; } = 15f;
    /// <summary>Points a team loses per tick, by how many the other side holds (index = count).</summary>
    [JsonPropertyName("points")] public List<int> Points { get; set; } = [];
    [JsonPropertyName("start")] public List<int> Start { get; set; } = [];
    /// <summary>The match's length, seconds.</summary>
    [JsonPropertyName("clock")] public float Clock { get; set; } = 1200f;
    /// <summary>Optional: only these teams' holdings count (Domination: the attackers' lettered stations). Absent: every team's.</summary>
    [JsonPropertyName("holders")] public List<int>? Holders { get; set; }
    /// <summary>Optional: points each team loses a second whatever is held (the reference game's attackers' clock in Domination and the vehicle-stealing mode).</summary>
    [JsonPropertyName("flat")] public List<float> Flat { get; set; } = [];
    /// <summary>"other" (default): a team loses by what the others hold. "self": by what it holds itself (the three-team mode's meter).</summary>
    [JsonPropertyName("bleeds")] public string Bleeds { get; set; } = "other";
    /// <summary>Optional: per tick, the points an objective's holder loses for it besides the count (the three-team mode's D), by objective id.</summary>
    [JsonPropertyName("post_points")] public Dictionary<string, int> PostPoints { get; set; } = [];
    /// <summary>The fewest points win, and the first to 0 wins outright (the three-team mode).</summary>
    [JsonPropertyName("lowest_wins")] public bool LowestWins { get; set; }
}

internal sealed class InteractFile
{
    /// <summary>How many teams play (the three-team mode 3); 2 when absent.</summary>
    [JsonPropertyName("teams")] public int Teams { get; set; } = 2;
    /// <summary>Optional: a points race by held objectives (the command-post mode).</summary>
    [JsonPropertyName("bleed")] public BleedSpec? Bleed { get; set; }
    [JsonPropertyName("objectives")] public List<InteractSpec> Objectives { get; set; } = [];
    /// <summary>Optional: spawn waves for the mode (Sabotage: attackers' first at 35 s, defenders' at 20 s, then every 20 s).</summary>
    [JsonPropertyName("waves")] public WaveSpec? Waves { get; set; }
    /// <summary>Optional: spawn points that open with an objective (Sabotage's attacker drop zones).</summary>
    [JsonPropertyName("forward_spawns")] public List<ForwardSpawnSpec> ForwardSpawns { get; set; } = [];
    /// <summary>The share of respawns that take an open forward spawn (the reference game's body's ForwardShare, a [guess]).</summary>
    [JsonPropertyName("forward_share")] public float ForwardShare { get; set; } = 0.75f;
    /// <summary>Optional: structures the other side destroys and the owners repair (the mortar batteries; SandboxDemolition.cs).</summary>
    [JsonPropertyName("structures")] public List<DemolitionSpec> Structures { get; set; } = [];
}

/// <summary>
/// Objectives worked by hand for the sandbox, the way the reference game's Sabotage
/// works them: settled, the other side holds interact for a few seconds to
/// start a claim; a claim runs down while the owners can undo it by holding
/// interact; run down, it settles in the claimers' hands. The rules are this
/// file's, not the brain's: the brain only sees owners and progress.
/// </summary>
internal sealed class InteractObjectives
{
    private sealed class State(InteractSpec spec)
    {
        public readonly InteractSpec Spec = spec;
        public int Owner = spec.Owner;
        /// <summary>Who owned it before the running claim.</summary>
        public int Before = spec.Owner;
        public float Progress = 1f;
        public bool Locked, Done;
        public uint Worker;
        public float Worked;
        public int Claims, Undone;
        public float SettledAt = -1;
        /// <summary>An <see cref="InteractSpec.OpensWith"/> objective: the team it opened for, 255 while shut.</summary>
        public int Holder = 255;
        public int Deliveries, Resets, Opens;
    }

    /// <summary>A carried vehicle as the objectives see it: its entity id, where it is, its team, whether someone drives it, and whether it stands.</summary>
    public readonly record struct Carried(uint Id, Vector3 At, byte Team, bool Driven, bool Alive);

    /// <summary>The vehicle placed at a spawn point (the vehicles file's <c>point</c>), from the simulation's vehicles; null when there is none.</summary>
    public Func<int, Carried?>? CarriedAt { get; set; }
    /// <summary>Told when a carried vehicle has arrived (its spawn point): it is done with.</summary>
    public Action<int>? Delivered { get; set; }

    private readonly List<State> _states;
    private readonly HashSet<int> _opened = [];
    private readonly List<ForwardSpawnSpec> _forward;
    private readonly float _forwardShare;
    private readonly List<ForwardSpawnSpec> _open = [];
    public float WonAt { get; private set; } = -1;
    /// <summary>When the final objective opened, seconds; -1 while it is shut.</summary>
    public float FinalOpenedAt { get; private set; } = -1;
    /// <summary>Attackers' living seconds within 10 m of the open final objective, summed over players.</summary>
    public float NearFinal { get; private set; }
    /// <summary>Respawns that took a forward spawn.</summary>
    public int ForwardSpawned { get; set; }

    private readonly BleedSpec? _bleed;
    private readonly int[] _points;
    private readonly float[] _flatCarry;
    private float _nextBleed;
    /// <summary>How many teams play.</summary>
    public int Teams { get; }
    /// <summary>Seconds each team held each objective, settled.</summary>
    private readonly Dictionary<int, float[]> _heldSeconds = [];
    /// <summary>The team that won the points race, -1 for none yet (or a draw).</summary>
    public int Winner { get; private set; } = -1;

    public InteractObjectives(string path)
    {
        InteractFile file = JsonSerializer.Deserialize<InteractFile>(File.ReadAllText(path)) ?? new InteractFile();
        _states = [.. file.Objectives.Select(o => new State(o))];
        foreach (State s in _states)
            if (s.Spec.OpensWith.Count > 0)
                s.Locked = true; // shut until a team holds enough of what opens it
        Teams = Math.Clamp(file.Teams, 2, 3);
        _points = new int[Teams];
        _flatCarry = new float[Teams];
        _bleed = file.Bleed;
        if (_bleed is not null)
        {
            for (int t = 0; t < Teams; t++)
                _points[t] = t < _bleed.Start.Count ? _bleed.Start[t] : 1000;
            _nextBleed = _bleed.Every;
        }
        Waves = file.Waves;
        if (file.Structures.Count > 0)
            Demolition = new SandboxDemolition(file.Structures);
        _forward = file.ForwardSpawns;
        _forwardShare = file.ForwardShare;
    }

    /// <summary>
    /// Where a respawning player of <paramref name="team"/> goes instead of its
    /// usual points: one of the team's open forward spawns, for the file's
    /// share of respawns; null otherwise. Draws from <paramref name="rng"/>
    /// only while one is open, so a match is unchanged until then.
    /// </summary>
    /// <summary>The forward spawns open to a team now (a new list).</summary>
    public List<ForwardSpawnSpec> OpenForwardSpawns(int team) =>
        [.. _forward.Where(f => f.Team == team && _opened.Contains(f.OpensWith))];

    public ForwardSpawnSpec? PickForwardSpawn(int team, ref Rng rng)
    {
        _open.Clear();
        foreach (ForwardSpawnSpec f in _forward)
            if (f.Team == team && _opened.Contains(f.OpensWith))
                _open.Add(f);
        if (_open.Count == 0 || rng.NextFloat() >= _forwardShare)
            return null;
        return _open[rng.NextInt(_open.Count)];
    }

    /// <summary>The file's spawn waves, if it has any.</summary>
    public WaveSpec? Waves { get; }

    /// <summary>The file's demolition structures, if it has any.</summary>
    public SandboxDemolition? Demolition { get; }

    public int Count => _states.Count;

    /// <summary>Claims started and claims undone, over all objectives.</summary>
    public int Claims => _states.Sum(s => s.Claims);
    public int Undone => _states.Sum(s => s.Undone);

    /// <summary>The team holding an objective now, and its progress.</summary>
    public (int Owner, float Progress) StateOf(int id) => ById(id) is { } s ? (s.Owner, s.Progress) : (-1, 0);

    public IEnumerable<PlaceGoal> Infos() => _states.Select(InfoOf).Concat(Demolition?.Infos() ?? []);

    private PlaceGoal InfoOf(State s)
    {
        PlaceGoal goal = s.Spec.Carry is { } carry ? new CarryItemGoal { AttachedEntity = CarriedAt?.Invoke(carry.CarryPoint)?.Id ?? 0 } : new InteractTargetGoal();
        goal.Id = s.Spec.Id;
        goal.X = s.Spec.X;
        goal.Y = s.Spec.Y;
        goal.Z = s.Spec.Z;
        goal.Radius = s.Spec.Radius;
        goal.OwnerTeam = s.Owner;
        goal.Progress = s.Progress;
        goal.Requires = [.. s.Spec.Requires];
        goal.Squads = s.Spec.Squads;
        goal.Locked = Shut(s);
        return goal;
    }

    /// <summary>Whether <paramref name="team"/> holds objective <paramref name="id"/>, settled (a transport's hack: its vehicle opens).</summary>
    public bool Holds(int id, int team) => ById(id) is { } s && s.Owner == team && s.Progress >= 1f;

    /// <summary>
    /// Nobody can work it now: locked, or taken for good (its first owners may not take it back: a hacked
    /// transport's console, until the transport is destroyed). The reference game's body says the same.
    /// </summary>
    private static bool Shut(State s) => s.Locked || !s.Spec.Retake && s.Spec.Carry is null && s.Owner != s.Spec.Owner && s.Progress >= 1f;

    /// <summary>A transport destroyed: its hack goes back to its first owners (the reference game's LoseTransport), unless it is locked.</summary>
    public void Lose(int id, List<EventRecord> events)
    {
        if (ById(id) is not { } s || s.Locked || s.Done || s.Owner == s.Spec.Owner)
            return;
        s.Owner = s.Before = s.Spec.Owner;
        s.Progress = 1f;
        s.Worker = 0;
        s.Worked = 0;
        events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)s.Spec.Id, B = (uint)s.Owner, Value = 1f });
    }

    private State? ById(int id) => _states.FirstOrDefault(s => s.Spec.Id == id);

    private bool Workable(State s, int team) =>
        s.Spec.Requires.All(r => ById(r) is { } q && q.Owner == team && q.Progress >= 1f);

    public void Step(List<SimPlayer> players, List<EventRecord> events, float now)
    {
        if (WonAt >= 0)
            return;
        Demolition?.Step(players, events, now);
        if (_bleed is not null)
            StepBleed(now);
        foreach (State s in _states)
        {
            if (s.Done)
                continue;
            // A final objective opening locks what it needs, once.
            if (s.Spec.LocksRequires && !_opened.Contains(s.Spec.Id) && s.Spec.Requires.Count > 0 && AnyOtherCanWork(s))
            {
                _opened.Add(s.Spec.Id);
                if (s.Spec.Final)
                    FinalOpenedAt = now;
                foreach (int r in s.Spec.Requires)
                {
                    if (ById(r) is { } q)
                    {
                        q.Locked = true;
                        events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)q.Spec.Id, B = (uint)q.Owner, C = (uint)ObjectiveFlags.Locked, Value = q.Progress });
                    }
                }
            }
            if (s.Spec.Carry is { } carry)
            {
                StepCarry(s, carry, events, now);
                continue; // nobody works a carry by hand
            }
            if (s.Spec.OpensWith.Count > 0 && s.Holder == 255)
                TryOpen(s, events);
            // How long the attackers spend at an open final objective.
            if (s.Spec.Final && FinalOpenedAt >= 0)
                foreach (SimPlayer p in players)
                    if (p.Alive && !p.Parachuting && p.Team != s.Spec.Owner && MathF.Abs(s.Spec.Z - p.Z) < 3f
                        && Vector2.Distance(p.Position, new Vector2(s.Spec.X, s.Spec.Y)) < 10f)
                        NearFinal += Simulation.Dt;
            // Who is at it: the player already working, or the first with interact held, near, who may.
            SimPlayer? worker = null;
            foreach (SimPlayer p in players)
            {
                if (!p.Alive || p.Parachuting || (p.Held & Simulation.BitInteract) == 0 || Vector2.Distance(p.Position, new Vector2(s.Spec.X, s.Spec.Y)) > s.Spec.Radius
                    || MathF.Abs(s.Spec.Z - p.Z) > 3f || !MayWork(s, p.Team))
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
                bool undoing = s.Progress < 1f;
                if (s.Worked >= (undoing ? s.Spec.Undo : s.Spec.Work))
                {
                    if (undoing)
                    {
                        s.Owner = s.Before;
                        s.Progress = 1f;
                        s.Undone++;
                    }
                    else
                    {
                        s.Before = s.Owner;
                        s.Owner = worker.Team;
                        s.Progress = 0f;
                        s.Claims++;
                    }
                    s.Worker = 0;
                    s.Worked = 0;
                    events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)s.Spec.Id, B = (uint)s.Owner, Value = s.Progress });
                }
            }
            if (s.Progress < 1f)
            {
                s.Progress = MathF.Min(1f, s.Progress + Simulation.Dt / MathF.Max(0.1f, s.Spec.Hold));
                if (s.Progress >= 1f)
                {
                    s.SettledAt = now;
                    events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)s.Spec.Id, B = (uint)s.Owner, C = (uint)(Shut(s) ? ObjectiveFlags.Locked : ObjectiveFlags.None), Value = 1f });
                    if (s.Spec.Final && s.Owner != s.Spec.Owner)
                    {
                        s.Done = true;
                        WonAt = now;
                    }
                    if (s.Spec.OpensWith.Count > 0 && s.Holder != 255 && s.Owner != s.Holder)
                        Reset(s, events);
                }
            }
        }
    }

    private bool AnyOtherCanWork(State s)
    {
        for (int t = 0; t < Teams; t++)
            if (t != s.Spec.Owner && Workable(s, t))
                return true;
        return false;
    }

    /// <summary>A carried vehicle that has come in, driven by a team that may bring it: the objective is theirs for good, what it needed locks, and its owners lose its points.</summary>
    private void StepCarry(State s, CarrySpec carry, List<EventRecord> events, float now)
    {
        if (s.Done || s.Locked || CarriedAt?.Invoke(carry.CarryPoint) is not { Alive: true, Driven: true } v || v.Team == s.Owner || !Workable(s, v.Team))
            return;
        if (Vector2.Distance(new Vector2(v.At.X, v.At.Y), new Vector2(s.Spec.X, s.Spec.Y)) > s.Spec.Radius || MathF.Abs(v.At.Z - s.Spec.Z) > 4f)
            return;
        int owners = s.Owner;
        s.Before = s.Owner;
        s.Owner = v.Team;
        s.Progress = 1f;
        s.Done = s.Locked = true;
        s.SettledAt = now;
        s.Claims++;
        s.Deliveries++;
        events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)s.Spec.Id, B = (uint)s.Owner, C = (uint)ObjectiveFlags.Locked, Value = 1f });
        foreach (int r in s.Spec.Requires)
            if (ById(r) is { Locked: false } q)
            {
                q.Locked = true;
                events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)q.Spec.Id, B = (uint)q.Owner, C = (uint)ObjectiveFlags.Locked, Value = q.Progress });
            }
        if (owners is >= 0 && owners < _points.Length)
            _points[owners] = Math.Max(0, _points[owners] - carry.Score);
        Delivered?.Invoke(carry.CarryPoint);
        CheckEnd(now);
    }

    /// <summary>A team holding enough of what opens it: those lock, and it opens as that team's.</summary>
    private void TryOpen(State s, List<EventRecord> events)
    {
        Span<int> held = stackalloc int[Teams];
        foreach (int id in s.Spec.OpensWith)
            if (ById(id) is { } q && q.Progress >= 1f && q.Owner >= 0 && q.Owner < Teams)
                held[q.Owner]++;
        for (int t = 0; t < Teams; t++)
        {
            if (held[t] < s.Spec.OpensWhenHeld)
                continue;
            foreach (int id in s.Spec.OpensWith)
                if (ById(id) is { } q)
                {
                    q.Locked = true;
                    events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)q.Spec.Id, B = (uint)q.Owner, C = (uint)ObjectiveFlags.Locked, Value = q.Progress });
                }
            s.Holder = s.Owner = s.Before = t;
            s.Progress = 1f;
            s.Locked = false;
            s.Opens++;
            events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)s.Spec.Id, B = (uint)s.Owner, Value = 1f });
            return;
        }
    }

    /// <summary>Taken from the team it opened for: what opens it goes back to nobody's, it shuts, and the taker gets its points.</summary>
    private void Reset(State s, List<EventRecord> events)
    {
        if (s.Owner >= 0 && s.Owner < _points.Length)
            _points[s.Owner] = Math.Max(0, _points[s.Owner] + s.Spec.ResetPoints);
        s.Resets++;
        foreach (int id in s.Spec.OpensWith)
            if (ById(id) is { } q)
            {
                q.Owner = q.Before = 255;
                q.Progress = 1f;
                q.Locked = false;
                events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)q.Spec.Id, B = 255, Value = 1f });
            }
        s.Holder = s.Owner = s.Before = 255;
        s.Progress = 1f;
        s.Locked = true;
        events.Add(new EventRecord { Kind = EventKind.Objective, A = (uint)s.Spec.Id, B = 255, C = (uint)ObjectiveFlags.Locked, Value = 1f });
    }

    private bool MayWork(State s, byte team)
    {
        if (s.Locked || s.Done)
            return false;
        if (s.Progress < 1f)
            return s.Owner != team; // undo the other side's running claim
        if (s.Owner == team)
            return false;
        if (team == s.Spec.Owner)
            return s.Spec.Retake; // its first owners take it back whatever the chain says (2026-12-02: the reference game's Domination stations)
        return Workable(s, team);
    }

    private void StepBleed(float now)
    {
        BleedSpec b = _bleed!;
        Span<int> held = stackalloc int[Teams];
        foreach (int id in b.Posts)
        {
            if (ById(id) is not { } q || q.Progress < 1f || q.Owner < 0 || q.Owner >= Teams)
                continue;
            if (!_heldSeconds.TryGetValue(id, out float[]? secs))
                _heldSeconds[id] = secs = new float[Teams];
            secs[q.Owner] += Simulation.Dt;
            if (b.Holders is null || b.Holders.Contains(q.Owner))
                held[q.Owner]++;
        }
        // The flat clock (a team's points by the second), whole points as they add up.
        for (int t = 0; t < Teams && t < b.Flat.Count; t++)
        {
            _flatCarry[t] += b.Flat[t] * Simulation.Dt;
            int whole = (int)_flatCarry[t];
            if (whole > 0)
            {
                _flatCarry[t] -= whole;
                _points[t] = Math.Max(0, _points[t] - whole);
            }
        }
        if (now >= _nextBleed)
        {
            _nextBleed += b.Every;
            bool self = b.Bleeds == "self";
            for (int t = 0; t < Teams; t++)
            {
                int count = 0;
                for (int u = 0; u < Teams; u++)
                    if ((u == t) == self)
                        count += held[u];
                int loss = b.Points.Count == 0 ? 0 : count < b.Points.Count ? b.Points[count] : b.Points[^1];
                foreach ((string key, int points) in b.PostPoints)
                    if (int.TryParse(key, out int id) && ById(id) is { } q && q.Progress >= 1f && !q.Locked && (q.Owner == t) == self)
                        loss += points;
                _points[t] = Math.Max(0, _points[t] - loss);
            }
        }
        CheckEnd(now);
    }

    /// <summary>A team out of points, or the clock run out, ends the match: the most points win (the fewest, and the first to 0, with <see cref="BleedSpec.LowestWins"/>).</summary>
    private void CheckEnd(float now)
    {
        if (_bleed is not { } b || WonAt >= 0)
            return;
        int empty = Array.IndexOf(_points, 0);
        if (empty < 0 && now < b.Clock)
            return;
        WonAt = now;
        if (b.LowestWins && empty >= 0)
        {
            Winner = empty;
            return;
        }
        int best = b.LowestWins ? _points.Min() : _points.Max();
        Winner = _points.Count(p => p == best) > 1 ? -1 : Array.IndexOf(_points, best);
    }

    /// <summary>Final per-team score values emitted as <see cref="EventKind.Score"/> at match end so progression records the winner.</summary>
    public float[] FinalTeamScores(int teamCount)
    {
        float[] scores = new float[teamCount];
        if (_bleed is { } b)
        {
            if (Winner >= 0 && Winner < teamCount)
            {
                scores[Winner] = 1f;
                return scores;
            }
            for (int t = 0; t < Math.Min(teamCount, _points.Length); t++)
                scores[t] = b.LowestWins ? -_points[t] : _points[t];
            return scores;
        }
        State? final = _states.FirstOrDefault(q => q.Spec.Final);
        if (WonAt >= 0)
        {
            int winner = final is not null && final.Owner >= 0 && final.Owner < teamCount ? final.Owner : 0;
            scores[winner] = 1f;
        }
        else
        {
            int defender = final is not null && final.Spec.Owner >= 0 && final.Spec.Owner < teamCount ? final.Spec.Owner : Math.Min(1, teamCount - 1);
            scores[defender] = 1f;
        }
        return scores;
    }

    public string Summary()
    {
        StringBuilder s = new();
        s.Append("  objectives ");
        s.Append(string.Join("   ", _states.Select(q => $"{q.Spec.Name}: team {q.Owner}{(q.Progress < 1f ? $" claiming {q.Progress:P0}" : "")}{(q.Locked ? " locked" : "")}, {q.Claims} claims, {q.Undone} undone")));
        if (_bleed is not null)
        {
            s.Append($"; points {string.Join(" / ", _points)}");
            s.Append(WonAt >= 0 ? (Winner >= 0 ? $", team {Winner} won at {WonAt:F0} s" : $", a draw at {WonAt:F0} s") : ", running");
            s.AppendLine();
            s.Append("  held       " + string.Join("   ", _states.Where(q => _bleed.Posts.Contains(q.Spec.Id)).Select(q =>
                _heldSeconds.TryGetValue(q.Spec.Id, out float[]? h) ? $"{q.Spec.Name}: " + string.Join(", ", h.Select((x, t) => $"team {t} {x:F0} s")) : $"{q.Spec.Name}: never held")));
            if (_states.Any(q => q.Spec.Carry is not null || q.Spec.OpensWith.Count > 0))
            {
                s.AppendLine();
                s.Append("  modes      " + string.Join("   ", _states.Where(q => q.Spec.Carry is not null || q.Spec.OpensWith.Count > 0).Select(q => q.Spec.Carry is not null
                    ? $"{q.Spec.Name}: {(q.Deliveries > 0 ? $"brought in at {q.SettledAt:F0} s" : "not brought in")}"
                    : $"{q.Spec.Name}: opened {q.Opens} times, taken from its holder {q.Resets} times, {(q.Holder == 255 ? "shut" : $"open for team {q.Holder}")}")));
            }
        }
        else
            s.Append(WonAt >= 0 ? $"; attackers won at {WonAt:F0} s" : "; not won");
        if (Demolition is not null)
        {
            s.AppendLine();
            s.Append(Demolition.Summary());
        }
        if (_states.FirstOrDefault(q => q.Spec.Final) is { } final)
        {
            s.AppendLine();
            s.Append($"  final      {final.Spec.Name}: ");
            s.Append(FinalOpenedAt >= 0
                ? $"final objective opened at {FinalOpenedAt:F0} s; attackers within 10 m of it for {NearFinal:F0} player-seconds"
                : "final objective never opened");
            s.Append(_forward.Count > 0 ? $"; {ForwardSpawned} respawns at the {_forward.Count} forward spawns" : "; no forward spawns in the file");
        }
        return s.ToString();
    }
}
