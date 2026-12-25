using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>A car on the track, whoever drives it.</summary>
internal sealed class RaceCar
{
    public uint Id;
    public int Entity;
    /// <summary>Who drives it, by place in <see cref="WorldContext.Agents"/>; -1 for a person.</summary>
    public int Agent = -1;
    public byte Team;
    public int At = -1;
    /// <summary>How far along the track, how far left of its middle, and how far it has come in all, laps counted: from below nothing on the grid.</summary>
    public float AlongM, Off;
    public double Total;
    /// <summary>How fast along the track, and how fast to its left, m/s.</summary>
    public float V, OffV;
    /// <summary>How hard it slows, m/s², 0 while it does not: what its brake lights tell.</summary>
    public float Slows;
    public int Passed;
    public double FinishedAt = double.NaN;
    public uint SeenTick;
}

/// <summary>What one driver is in the middle of.</summary>
internal sealed class Racer
{
    /// <summary>How it drives: 0 to 1 each, and the shares of the grip and the brakes it uses. Settled when it first drives.</summary>
    public float Able, Bold, Careful, GripShare, BrakeShare;
    public bool Settled;
    public double GoAt = double.NaN, LastPlayed = double.NegativeInfinity;

    /// <summary>
    /// How far off the quick way it is, on purpose: <see cref="Blend"/> 0 on it, 1 at <see cref="Lane"/>, m left of it; and what
    /// those are on their way to.
    /// </summary>
    public float Lane, LaneWant, Blend, BlendWant;
    /// <summary>Between these it has to stay because somebody is beside it.</summary>
    public float KeepLow = float.MinValue, KeepHigh = float.MaxValue;
    /// <summary>The car it means to pass, on which side, since when it has been behind it, and how long it keeps to that side.</summary>
    public uint Target, Behind;
    public int PassSide;
    public double PassUntil, BehindSince;
    /// <summary>How near it had come at the last look and when that was; and until when it stays behind after a try that came to nothing.</summary>
    public float TryGap;
    public double TryAt, PassAgainAt;
    public bool Trying;
    /// <summary>What it needs to leave between itself and a car it passes, m.</summary>
    public float ClearM;
    /// <summary>How far from the edge of the road it keeps, over what the car itself needs, m.</summary>
    public float EdgeM;

    /// <summary>The bend it has made up its mind about: how much too fast it takes it, how late it brakes, how far off the line, sideways or not.</summary>
    public int Corner = -1, DiveCorner = -1, GuardCorner = -1;
    public float TooFast = 1, LateBrake = 1, LineOff;
    public bool Drifts, Dives, Guards;
    /// <summary>How much slower, and how much earlier, it takes each bend for what happened to it there: 1 for not at all.</summary>
    public float[] CareOf = [], EarlyOf = [];

    public double NitroSeenAt = double.NaN, NitroUntil, PressUntil, PressAgainAt;
    public bool Cooling;

    /// <summary>In trouble since when; backing up until when; since when it has not moved though it wants to; the button that puts it back, until when.</summary>
    public double TroubleSince = double.NaN, BackUntil, StillSince = double.NaN, ResetUntil, ResetAgainAt;
    public bool WasOff;
    /// <summary>Right about: which way it turns, + left; 0 while it has not decided.</summary>
    public int About;
    public double RememberedAt = double.NegativeInfinity;
    public (uint By, double At) Pushed;

    /// <summary>The wheel as its hands hold it (+ left), how they tremble, and how hard it is having to turn, 1/m.</summary>
    public float Wheel, Tremble, Bends;
    public string Note = "";

    // For the match report and the tests: what it did, by its own account.
    public int DivesMade, DriftsMade, Guarded, Passes, Mistakes, Recoveries, Boosts;
}

/// <summary>
/// Racing where the track is the whole of the game (V2-K): the player's entity is the car, there is no getting out of it, and the game tells
/// of the road and not of a level. Everybody knows the quick way round; what differs is how much of the car they use, what they dare beside
/// another car, when they spend what they have, and what a bend taught them the last time. It reads a player through <see cref="MindFrame"/>
/// and <see cref="PlayerHands"/> alone.
/// <para>SplineRacingModule.Line.cs has the wheel and the pedals, .Racecraft.cs the other cars, .Boost.cs nitro, heat and sliding, .Mishaps.cs
/// mistakes, what they teach and getting going again, .Team.cs who helps whom. All numbers [guess]; distances in car lengths or seconds.</para>
/// <para>Driving in a game that has a level round its roads is Modules/Racing/.</para>
/// </summary>
internal sealed partial class SplineRacingModule : IGenreModule
{
    internal const int GoalRace = 1, GoalPass = 2, GoalTow = 3, GoalGuard = 4, GoalCover = 5, GoalRecover = 6, GoalDone = 7;

    public string Id => "race";
    public bool EveryTick => true;

    public bool Matches(Manifest manifest) => TrackIntake.IsAll(manifest.Space) && manifest.Controls.Exists(ControlIntake.Drives);
    public bool OwnsControlMode(byte modeId, in ControlContract contract) => ControlIntake.Drives(contract); // asked only where it matches
    public bool PlaysGoal(string wireKind) => wireKind == GoalKinds.CourseRace;
    public object? CreateAgentState(Agent a) => new Racer();

    /// <summary>What a mode's buttons come to.</summary>
    /// <param name="NitroCost">What one push of it takes; 0 when the game does not say.</param>
    private sealed record Hands(uint Throttle, uint Brake, uint Handbrake, uint Nitro, uint Reset, float NitroCost, float NitroS, DriveSpec Drive);

    private readonly Hands?[] _hands = new Hands?[256];
    private bool _read;
    private CourseRaceGoal? _race;
    /// <summary>When the lights went out; not a number while nobody has seen them go.</summary>
    private double _startedAt = double.NaN;
    private bool _locked;

    private void Read(WorldContext ctx)
    {
        _read = true;
        foreach (ControlContract c in ctx.Game.Controls)
        {
            if (!ControlIntake.Drives(c))
                continue;
            MoveVerb? slide = c.Moves?.Find(v => v.Kind == MoveKinds.Drift), burst = c.Moves?.Find(v => v.Kind == MoveKinds.Burst);
            KitEntrySpec? tank = burst?.Item is { } item ? ctx.Game.KitCatalog.Find(k => k.Id == item) : null;
            tank ??= ctx.Game.KitCatalog.Find(k => k.Resource.Kind == CostKinds.Nitro);
            _hands[c.ModeId] = new Hands(WorldContext.BitOf(c, "throttle"), WorldContext.BitOf(c, "brake"),
                Button(slide, "handbrake"), Button(burst, "nitro"), WorldContext.BitOf(c, "reset"), tank?.Resource.Cost ?? 0,
                burst is { DurationS: > 0 } ? burst.DurationS : 2f, c.Drive ?? new DriveSpec());
            uint Button(MoveVerb? verb, string usual) => verb is null ? WorldContext.BitOf(c, usual) : WorldContext.BitOf(c, verb.Action.Length > 0 ? verb.Action : verb.Id);
        }
    }

    public void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals)
    {
        if (!_read)
            Read(ctx);
        CourseRaceGoal? race = goals.OfType<CourseRaceGoal>().FirstOrDefault(g => g.Points.Count > 0);
        if (race is null)
        {
            _race = null;
            return;
        }
        if (_race?.Id != race.Id)
            NewRace(ctx);
        _race = race;
        ctx.Track!.SetGates(race.Points);
        Lock(ctx, race.Locked);
    }

    private void NewRace(WorldContext ctx)
    {
        _cars.Clear();
        _carOf.Clear();
        (_startedAt, _locked) = (double.NaN, false);
        foreach (Agent a in ctx.Agents)
            if (ctx.StateOf(a, this) is Racer r)
                (r.GoAt, r.Corner, r.DiveCorner, r.GuardCorner) = (double.NaN, -1, -1, -1);
    }

    private void Lock(WorldContext ctx, bool locked)
    {
        if (_locked && !locked)
            _startedAt = ctx.Now;
        _locked = locked;
    }

    public void OnEvent(WorldContext ctx, in EventRecord ev)
    {
        switch (ev.Kind)
        {
            case EventKind.Objective when _race is { } race && ev.A == race.Id:
                Lock(ctx, ((ObjectiveFlags)ev.C & ObjectiveFlags.Locked) != 0);
                break;
            case EventKind.Checkpoint when _race is { } race && (ev.C == 0 || ev.C == race.Id) && _carOf.TryGetValue(ev.A, out RaceCar? car):
                car.Passed = Math.Max(car.Passed, (int)ev.B);
                if (car.Passed >= ToPass && double.IsNaN(car.FinishedAt))
                    car.FinishedAt = ctx.Now;
                break;
            case EventKind.Damage:
                OnBump(ctx, ev);
                break;
        }
    }

    private int ToPass => Math.Max(1, _race!.Laps ?? 1) * _race.Points.Count;

    /// <summary>How far the race goes, m from the start line.</summary>
    private double RaceM(TrackNavigator track)
    {
        float[] last = _race!.Points[^1];
        float end = track.Locate(new Vector2(last[0], last[1]), -1).AlongM;
        if (track.Closed && end < track.StepM * 2)
            end += track.LengthM; // on the start line itself
        return end + (track.Closed ? (Math.Max(1, _race.Laps ?? 1) - 1) * (double)track.LengthM : 0);
    }

    // ---- Who is where ----

    private readonly List<RaceCar> _cars = [];
    private readonly Dictionary<uint, RaceCar> _carOf = [];
    private uint _looked = uint.MaxValue;
    private double _raceM;

    /// <summary>Where every car is on the track: once a tick, for all.</summary>
    private void Look(WorldContext ctx)
    {
        if (_looked == ctx.Tick)
            return;
        _looked = ctx.Tick;
        TrackNavigator track = ctx.Track!;
        _raceM = RaceM(track);
        for (int i = 0; i < ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            int driver = ctx.AgentOfEntity[i];
            if (e.Kind != EntityKind.Vehicle && driver < 0 || (e.Flags & EntityFlags.Alive) == 0 || !ctx.InFrame(i))
                continue;
            if (!_carOf.TryGetValue(e.Id, out RaceCar? car))
            {
                _carOf[e.Id] = car = new RaceCar { Id = e.Id };
                _cars.Add(car);
            }
            (int at, float along, float off) = track.Locate(new Vector2(e.X, e.Y), car.At);
            if (car.At < 0) // on the grid, behind the line of a circuit
                car.Total = track.Closed && along > track.LengthM / 2 ? along - track.LengthM : along;
            else
                car.Total += track.Between(car.AlongM, along);
            (car.At, car.AlongM, car.Off, car.Entity, car.Agent, car.Team, car.SeenTick) = (at, along, off, i, driver, e.Team, ctx.Tick);
            Vector2 ahead = track.Along[at];
            float was = car.V;
            (car.V, car.OffV) = (e.Vx * ahead.X + e.Vy * ahead.Y, e.Vy * ahead.X - e.Vx * ahead.Y);
            float slows = MathF.Max(0, (was - car.V) / MathF.Max(1e-3f, ctx.StepS));
            car.Slows += (MathF.Min(slows, 30f) - car.Slows) * MathF.Min(1f, ctx.StepS / 0.12f);
        }
    }

    private bool Here(WorldContext ctx, RaceCar car) => car.SeenTick == ctx.Tick;

    // ---- What it could do, and what it does ----

    public void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates)
    {
        if (_race is null || _hands[a.ModeId] is not { } can)
            return;
        Look(ctx);
        if (!_carOf.TryGetValue(a.EntityId, out RaceCar? car) || !Here(ctx, car))
            return;
        Racer r = (Racer)ctx.StateOf(a, this)!;
        TrackLine line = ctx.Track!.For(can.Drive);
        if (!r.Settled)
            Settle(r, mind, line);
        if (!double.IsNaN(car.FinishedAt))
        {
            candidates.Add(new Candidate(Id, GoalDone, 1f));
            return;
        }
        if (!double.IsNaN(r.TroubleSince))
        {
            candidates.Add(new Candidate(Id, GoalRecover, 1f, PriorityTiers.Urgent));
            return;
        }
        candidates.Add(new Candidate(Id, Think(ctx, a, r, mind, car, line), 0.6f));
    }

    /// <summary>What sort of driver it is. It does not change during a race; how it feels does, and that is read as it goes.</summary>
    private static void Settle(Racer r, in MindFrame mind, TrackLine line)
    {
        r.Settled = true;
        r.Able = 1f / (1f + MathF.Exp(-1.7f * mind.Skill));
        r.Bold = 0.5f * mind.RiskAppetite + 0.5f * mind.Aggression;
        r.Careful = Math.Clamp(0.4f * mind.Patience + 0.3f * (1 - mind.RiskAppetite) + 0.3f * (1 - mind.Aggression)
            + (mind.DuelMentality == DuelMentality.Pragmatist ? 0.12f : mind.DuelMentality == DuelMentality.EgoDuelist ? -0.12f : 0f), 0f, 1f);
        r.GripShare = 0.45f + 0.50f * r.Able + 0.03f * (r.Bold - 0.5f);
        r.BrakeShare = 0.42f + 0.48f * r.Able + 0.06f * (r.Bold - 0.5f);
        r.EdgeM = 0.25f + 0.55f * (1 - r.Able) + 0.4f * r.Careful;
        r.CareOf = new float[line.Corners.Length];
        r.EarlyOf = new float[line.Corners.Length];
        Array.Fill(r.CareOf, 1f);
        Array.Fill(r.EarlyOf, 1f);
    }

    public void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act)
    {
        if (_race is null || _hands[a.ModeId] is not { } can)
            return;
        Look(ctx);
        if (!_carOf.TryGetValue(a.EntityId, out RaceCar? car) || !Here(ctx, car))
            return;
        Racer r = (Racer)ctx.StateOf(a, this)!;
        TrackNavigator track = ctx.Track!;
        TrackLine line = track.For(can.Drive);
        if (!r.Settled)
            Settle(r, mind, line);
        ref EntityRecord me = ref ctx.Entities[a.EntityIndex];
        Drive d = new(ctx, a, r, car, track, line, can, new Vector2(me.X, me.Y), me.Yaw, new Vector2(me.Vx, me.Vy));
        if (ctx.Now - r.LastPlayed > 0.5)
            HandsOff(r, Beside(line, car));
        r.LastPlayed = ctx.Now;
        a.Nav.HasSteer = true;
        if (!Underway(ctx, a, r, hands, mind))
        {
            r.Note = "on the grid";
            a.Nav.Steer = d.At;
            return;
        }
        Mishaps(d, mind);
        if (InTrouble(d))
        {
            GetGoing(d, mind, ref act);
            return;
        }
        int goal = winner.ModuleId == Id ? winner.GoalId : GoalRace;
        Approach(d, mind);
        Lanes(d, mind, goal);
        float steer = Steer(d, hands), fast = FastHere(d), behind = NoCloser(d, mind);
        if (goal == GoalDone)
            fast = MathF.Min(fast, RollOut(d));
        float pedal = Pedals(d, fast, behind);
        uint held = Slide(d, ref steer, ref pedal);
        pedal = MindTheHeat(d, mind, pedal);
        held |= Boost(d, mind, goal, pedal);
        Send(d, steer, pedal, held, ref act);
        if (goal is GoalRace)
            r.Note = r.Cooling ? "lets it cool" : r.Drifts ? "sideways through the bend" : line.InCorner(car.At) ? "through the bend" : "on the line";
    }

    /// <summary>All there is to know of one car for this step.</summary>
    private readonly record struct Drive(WorldContext Ctx, Agent A, Racer R, RaceCar Car, TrackNavigator Track, TrackLine Line, Hands Can, Vector2 At, float Yaw, Vector2 Velocity)
    {
        /// <summary>Its speed along its nose, m/s.</summary>
        public float V => Vector2.Dot(Velocity, new Vector2(MathF.Cos(Yaw), MathF.Sin(Yaw)));
        public float Long => Can.Drive.LengthM;
        public float Wide => Can.Drive.WidthM;
        public float Brakes => Can.Drive.BrakeMs2 * R.BrakeShare;
    }

    /// <summary>Whether it has set off: not while the race is locked, and then as soon as it has seen the lights and its foot has done something about it.</summary>
    private bool Underway(WorldContext ctx, Agent a, Racer r, in PlayerHands hands, in MindFrame mind)
    {
        if (_locked)
        {
            r.GoAt = double.NaN;
            return false;
        }
        if (double.IsNaN(r.GoAt))
        {
            double from = double.IsNaN(_startedAt) ? ctx.Now : _startedAt;
            r.GoAt = Math.Max(ctx.Now, from + hands.ReactionS * a.SimRng.Range(0.8f, 1.5f) + 0.12 * MathF.Min(2f, mind.HudAttentionDelayS) * a.SimRng.NextFloat());
        }
        return ctx.Now >= r.GoAt;
    }

    /// <summary>Just here, or put back on the road: nothing it was in the middle of holds any more.</summary>
    private static void HandsOff(Racer r, float beside)
    {
        (r.Lane, r.LaneWant, r.Blend, r.BlendWant, r.Wheel, r.Target, r.PassSide) = (beside, beside, 1, 0, 0, 0, 0);
        (r.TroubleSince, r.StillSince, r.BackUntil, r.ResetUntil, r.WasOff) = (double.NaN, double.NaN, 0, 0, false);
        (r.Dives, r.Drifts, r.Guards, r.TooFast, r.LateBrake, r.Bends) = (false, false, false, 1, 1, 0);
    }

    public string? Says(WorldContext ctx, Agent a) => ctx.StateOf(a, this) is Racer { Note.Length: > 0 } r ? r.Note : null;

    private static float WrapAngle(float a) => MathF.IEEERemainder(a, 2 * MathF.PI);
    private static float Angle(Vector2 v) => MathF.Atan2(v.Y, v.X);
}
