using System.Diagnostics;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>A track and a race on it, for <see cref="RacingArena"/>.</summary>
public sealed class RacePlan
{
    public string Name = "";
    public bool Closed = true;
    public int Laps = 3, Gates = 8, Cars = 8;
    public float[][] Centre = [];
    /// <summary>On a sprint, how much road there is before the start line and after the finish, m.</summary>
    public float RunInM = 90, RunOutM = 260;
    /// <summary>Everybody for himself, or so many cars to a side.</summary>
    public int PerTeam = 1;
    public bool Nitro = true, Heat = true, Reset = true, Handbrake = true;
    /// <summary>The pedals are buttons, down or not; otherwise they are on their axis.</summary>
    public bool Buttons;

    private static float[][] Road(float half, params float[] xyz) => [.. xyz.Chunk(3).Select(p => new[] { p[0], p[1], p[2], half })];

    /// <summary>Two straights and two bends, for the thin slice.</summary>
    public static RacePlan Oval() => new()
    {
        Name = "oval", Laps = 2, Gates = 4, Cars = 4, Nitro = false, Heat = false, Reset = false, Handbrake = false,
        Centre = Road(6, 0, 0, 0, 60, 0, 0, 120, 0, 0, 180, 0, 0, 215, 8, 0, 238, 32, 0, 243, 60, 0, 233, 90, 0, 208, 112, 0, 175, 120, 0,
            115, 120, 0, 55, 120, 0, -5, 120, 0, -40, 112, 0, -63, 88, 0, -68, 60, 0, -60, 31, 0, -35, 8, 0),
    };

    /// <summary>A long straight, a quick sweeper, a chicane, a tight hairpin and two slower bends the other way about.</summary>
    public static RacePlan Circuit(int laps = 3) => new()
    {
        Name = "circuit", Laps = laps, Gates = 10,
        Centre = Road(6.5f, 0, 0, 0, 70, 0, 0, 140, 0, 0, 210, 0, 1, 280, 0, 2, 350, 0, 3, 420, 9, 4, 476, 44, 5, 502, 100, 6, 490, 160, 6, 446, 204, 6, 385, 218, 5,
            325, 213, 4, 288, 196, 4, 254, 190, 3, 220, 206, 3, 175, 217, 2, 110, 218, 1, 40, 218, 0, 14, 214, 0, 2, 201, 0, 13, 188, 0, 38, 184, 0,
            95, 172, 0, 150, 156, 1, 182, 132, 1, 180, 98, 2, 150, 80, 2, 95, 76, 1, 30, 76, 0, -28, 72, 0, -58, 50, 0, -56, 20, 0, -34, 3, 0),
    };

    /// <summary>From one place to another over two hills, four kilometres: quick bends, one hairpin, and a long run to the line.</summary>
    public static RacePlan Sprint() => new()
    {
        Name = "sprint", Closed = false, Laps = 1, Gates = 20,
        Centre = Road(7, 0, 0, 0, 90, 0, 0, 180, 5, 1, 260, 40, 4, 330, 95, 8, 410, 130, 12, 500, 128, 16, 580, 95, 18, 640, 40, 18, 720, 10, 16, 800, 22, 14, 850, 70, 12,
            862, 130, 11, 848, 156, 11, 826, 160, 11, 806, 146, 11, 770, 118, 10, 710, 108, 8, 650, 140, 6, 610, 200, 5, 600, 270, 4, 625, 340, 3, 690, 390, 2, 780, 410, 1,
            880, 412, 0, 1000, 405, 0, 1120, 380, 2, 1210, 320, 4, 1250, 230, 6, 1240, 130, 8, 1290, 50, 9, 1380, 10, 9, 1480, 20, 8, 1550, 80, 6, 1570, 170, 5,
            1620, 240, 4, 1710, 260, 3, 1790, 220, 2, 1820, 140, 1, 1880, 70, 0, 1980, 50, 0, 2100, 50, 0, 2230, 50, 0, 2400, 50, 0),
    };
}

/// <summary>
/// Cars on a track with a small arcade physics of its own (V2-K), driven by bots over the brain's own protocol, in this process: what the
/// brain is sent is a manifest, a race, frames and events, and what it sends back is a wheel, pedals and buttons. The arena keeps its own
/// count of what they do, by what the cars did and not by what the brain says of it.
/// </summary>
public sealed class RacingArena : IDisposable
{
    public const int Hz = 60;
    public const byte Mode = 2;
    public const float Top = 62, Accel = 9, Brake = 16, Grip = 13, Radius = 6, YawDeg = 90, Long = 4.4f, Wide = 1.9f, DriftS = 0.25f;
    public const float NitroCost = 20, NitroMost = 100, NitroS = 2.5f, Verge = 6, LightsS = 3;
    private const float Dt = 1f / Hz;
    private const uint Throttle = 1, BrakeBit = 2, Handbrake = 4, Nitro = 8, Reset = 16;

    /// <summary>A bend, by the arena's own reckoning: where it is tightest, m from the start line, how tight, and which way (+1 left).</summary>
    public readonly record struct Bend(float ApexM, float RadiusM, int Side);

    /// <summary>One time round one bend: how far before its tightest point the brakes went on, and how fast it came in.</summary>
    public readonly record struct Pass(int Bend, int Lap, float BrakeM, float EntryMS, double At);

    public sealed class Car
    {
        public int Slot, Grid, Passed;
        public byte Team;
        public uint Entity => 100 + (uint)Slot;
        public Vector2 At, V;
        public float Yaw, W, Off, AlongM, Nitro = 40, Heat = 0.2f, Wheel, Pedal;
        public int Near = -1;
        public double Total;
        public uint Held, Was;
        public double BoostUntil, SlowUntil, SpunUntil, ResetAt = double.NaN, FinishedAt = double.NaN, StartedAt = double.NaN;
        public bool Drafting;
        public double TowUntil;

        // ---- The count ----
        public readonly List<double> LapS = [];
        public double LapFrom;
        public int Offs, Walls, Knocks, Spins, Drifts, Dives, Presses, BadPresses, Overheats, HotSpells, Resets;
        /// <summary>For each lap, how far round it was when it first used nitro, 0 to 1; 1 when it did not.</summary>
        public readonly List<float> FirstNitro = [];
        internal bool NitroThisLap, WasOff, Hot;
        internal double OffAt = -10, KnockAt = -10, WallAt = -10, DriftAt = -10, InTroubleSince = double.NaN;
        /// <summary>How long each time it was off, round or stopped took it to be back on the road and rolling.</summary>
        public readonly List<double> BackS = [];
        public readonly List<Pass> Bends = [];
        /// <summary>Where along the track it left the road, and when.</summary>
        public readonly List<(float AlongM, double At)> WentOff = [];
        /// <summary>The room between the doors each time it went past somebody, at its least, m.</summary>
        public readonly List<float> ClearM = [];
        /// <summary>Whom it went past, a slot for each of <see cref="ClearM"/>.</summary>
        public readonly List<int> WentPast = [];
        internal readonly Dictionary<int, float> Beside = [];
        internal float BrakeFromM = float.NaN, EntryMS;
        internal int NextBend;
        internal readonly Dictionary<int, float> AheadAtBrakes = [];
        internal int BrakesFor = -1;
        public double StillS, LongestStill;
        public double CoverS, TowS;
        public float TopMS;

        public float MeanLap => LapS.Count > 0 ? (float)LapS.Average() : float.NaN;
        public int Incidents => Offs + Walls;
    }

    public readonly RacePlan Plan;
    public readonly SplineTrackMap Track;
    public readonly Car[] Cars;
    public readonly Bend[] BendsOf;
    public readonly World World;
    public readonly Manifest Manifest;
    public double Now => _tick * (double)Dt;

    private readonly ObserveFrame _seen = new();
    private readonly ActFrame _act = new();
    private readonly EventBatch _events = new();
    private readonly Vector2[] _along;
    private readonly float[] _gates;
    private readonly float _startM;
    private readonly Random _dice;
    private uint _tick;
    private bool _green;

    /// <param name="people">Who drives, by seed; null for whoever comes.</param>
    public RacingArena(RacePlan plan, ulong seed, string? record = null, IReadOnlyList<ulong>? people = null, TuningProfile? tuning = null, LiveInspector? inspector = null)
    {
        (Plan, _dice) = (plan, new Random((int)seed));
        Track = new SplineTrackMap(plan.Centre, plan.Closed);
        int n = Track.Middle.Length;
        _along = [.. Enumerable.Range(0, n).Select(i => Vector2.Normalize(Flat(Track.Middle[I(i + 1)]) - Flat(Track.Middle[I(i - 1)])))];
        BendsOf = [.. FindBends()];
        _startM = plan.Closed ? 0 : plan.RunInM;
        float race = plan.Closed ? Track.LengthM : Track.LengthM - plan.RunInM - plan.RunOutM;
        _gates = [.. Enumerable.Range(1, plan.Gates).Select(g => _startM + race * g / plan.Gates)];
        byte[] teams = [.. Enumerable.Range(0, (plan.Cars + plan.PerTeam - 1) / plan.PerTeam).Select(t => (byte)t)];
        List<string> buttons = ["throttle", "brake", "handbrake", "nitro", "reset"];
        if (!plan.Buttons)
            (buttons[0], buttons[1]) = ("horn", "lights"); // the pedals are on their axis
        if (!plan.Handbrake)
            buttons[2] = "wipers";
        if (!plan.Nitro)
            buttons[3] = "radio";
        if (!plan.Reset)
            buttons.RemoveAt(4);
        List<MoveVerb> moves = [];
        if (plan.Handbrake)
            moves.Add(new MoveVerb { Id = "slide", Kind = MoveKinds.Drift, Action = "handbrake", SpeedMult = 0.85f, DurationS = 2 });
        if (plan.Nitro)
            moves.Add(new MoveVerb { Id = "boost", Kind = MoveKinds.Burst, Action = "nitro", Item = 1, SpeedMult = 1.2f, DurationS = NitroS });
        Manifest = new Manifest
        {
            Title = "racing-arena", Build = "1", TickHz = Hz, BodyKind = "server_side", Genres = ["racing"],
            Space = new SpaceSpec { Kinds = [SpaceKinds.SplineTrack2D], Track = new TrackSpec { Centre = [.. plan.Centre], Closed = plan.Closed } },
            Controls =
            [
                new ControlContract
                {
                    ModeId = Mode, Name = "car", Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None, PerceptionMode = PerceptionModes.TrackRadar, ViewM = [250], Actions = buttons,
                    Drive = new DriveSpec
                    {
                        TopSpeedMs = Top, ReverseSpeedMs = 8, AccelMs2 = Accel, BrakeMs2 = Brake, TurnRadiusM = Radius, MaxYawDegS = YawDeg, LengthM = Long, WidthM = Wide, LateralMs2 = Grip,
                        DriftS = plan.Handbrake ? DriftS : 0,
                    },
                    Moves = moves.Count > 0 ? moves : null,
                },
            ],
            Teams = new TeamsSpec { Ids = [.. teams.Select(t => (int)t)], Hostile = [.. teams.SelectMany(a => teams.Where(b => b > a).Select(b => new[] { (int)a, b }))] },
            KitCatalog = plan.Nitro
                ? [new KitEntrySpec { Id = 1, SlotKind = SlotKinds.Ability, Class = "boost", Delivery = new DeliverySpec { Kind = DeliveryKinds.Self }, Resource = new ResourceCostSpec { Kind = CostKinds.Nitro, Cost = NitroCost }, Effects = [new EffectSpec { Kind = EffectKinds.SpeedBoost, Share = 0.2f, DurationS = NitroS }] }]
                : [],
            GoalKinds = [GoalKinds.CourseRace],
        };
        BrainOptions options = new() { Seed = seed, ForceFullFidelity = true, RecordDirectory = record, Tuning = tuning };
        inspector?.Stream(options, 1, Manifest, plan.Name);
        World = new World(1, Manifest, options);
        int[] places = [.. Enumerable.Range(0, plan.Cars)];
        _dice.Shuffle(places);
        Cars = new Car[plan.Cars];
        for (int i = 0; i < plan.Cars; i++)
        {
            Car c = Cars[i] = new Car { Slot = i, Grid = places[i], Team = (byte)(i / plan.PerTeam) };
            Put(c, _startM - 8f * (c.Grid + 1), c.Grid % 2 == 0 ? 0.4f : -0.4f);
            c.Total = _startM - 8.0 * (c.Grid + 1);
            if (people is null)
                World.AddAgent(i, c.Team);
            else
                World.AddAgent(i, c.Team, new RosterEntry(i + 1, people[i % people.Count], $"arena-{i}", $"driver{i}", "", 0f, null, null, 0));
        }
        World.SetGoals(Goals());
    }

    private int I(int i) => Track.Closed ? (i % Track.Middle.Length + Track.Middle.Length) % Track.Middle.Length : Math.Clamp(i, 0, Track.Middle.Length - 1);
    private static Vector2 Flat(Vector3 v) => new(v.X, v.Y);
    private static float Angle(Vector2 v) => MathF.Atan2(v.Y, v.X);
    private static float Wrapped(float a) => MathF.IEEERemainder(a, 2 * MathF.PI);

    /// <summary>The race as it is told: locked while the lights are red.</summary>
    public GoalsMessage Goals() => new()
    {
        Goals = [new CourseRaceGoal
        {
            Id = 1, Laps = Plan.Closed ? Plan.Laps : null, TimeLeftS = 900, Locked = !_green,
            Points = [.. _gates.Select(g => I((int)MathF.Round(g / Track.StepM))).Select(i => new[] { Track.Middle[i].X, Track.Middle[i].Y, Track.Middle[i].Z, Track.Half[i] + Verge })],
        }],
    };

    private IEnumerable<Bend> FindBends()
    {
        int n = Track.Middle.Length;
        float[] turn = [.. Enumerable.Range(0, n).Select(i => Wrapped(Angle(_along[I(i + 2)]) - Angle(_along[I(i - 2)])) / (4 * Track.StepM))];
        for (int i = 0; i < n; i++)
        {
            float k = MathF.Abs(turn[i]);
            if (k > 1 / 70f && Enumerable.Range(-14, 29).All(d => MathF.Abs(turn[I(i + d)]) < k || I(i + d) == i || MathF.Abs(turn[I(i + d)]) == k && I(i + d) > i))
                yield return new Bend(i * Track.StepM, 1 / k, MathF.Sign(turn[i]));
        }
    }

    /// <summary>Puts a car on the road, at rest, facing along it; <paramref name="off"/> as a share of half the width.</summary>
    public void Put(Car c, float alongM, float off, float turned = 0)
    {
        int i = I((int)MathF.Round(alongM / Track.StepM));
        c.At = Flat(Track.Middle[i]) + Left(i) * off * Track.Half[i];
        (c.V, c.W, c.Yaw, c.Near) = (default, 0, Wrapped(Angle(_along[i]) + turned), i);
        (c.AlongM, c.Off) = Where(c);
    }

    private Vector2 Left(int i) => new(-_along[i].Y, _along[i].X);

    private (float AlongM, float Off) Where(Car c)
    {
        int best = c.Near;
        for (int k = -8; k <= 8; k++)
            if (Vector2.DistanceSquared(Flat(Track.Middle[I(c.Near + k)]), c.At) < Vector2.DistanceSquared(Flat(Track.Middle[best]), c.At))
                best = I(c.Near + k);
        c.Near = best;
        Vector2 off = c.At - Flat(Track.Middle[best]);
        return (best * Track.StepM + Math.Clamp(Vector2.Dot(off, _along[best]), -Track.StepM, Track.StepM), Vector2.Dot(off, Left(best)));
    }

    private float Between(float from, float to) => Track.Closed ? MathF.IEEERemainder(to - from, Track.LengthM) : to - from;
    public float HalfAt(Car c) => Track.Half[c.Near];
    /// <summary>Which way a car points, from the way the road goes there, rad.</summary>
    public float Turned(Car c) => Wrapped(c.Yaw - Angle(_along[c.Near]));

    public bool AllThere => Cars.All(c => !double.IsNaN(c.FinishedAt));

    /// <summary>Races on until everybody is there, or that long.</summary>
    public void Play(double seconds, bool untilAllThere = true)
    {
        for (double end = Now + seconds; Now < end && !(untilAllThere && AllThere);)
            Step((seen, act) => World.Tick(seen, act));
    }

    public void Step(Action<ObserveFrame, ActFrame> brain)
    {
        _tick++;
        if (!_green && Now >= LightsS)
        {
            _green = true;
            _events.Add(new EventRecord { Kind = EventKind.Objective, A = 1, B = 255 }); // open now
        }
        Tell();
        if (_events.Count > 0)
        {
            World.OnEvents(_events);
            _events.Count = 0;
        }
        (_act.Count, _act.CommandCount) = (0, 0);
        brain(_seen, _act);
        foreach (ActRecord r in _act.Records.AsSpan(0, _act.Count))
            (Cars[r.Slot].Wheel, Cars[r.Slot].Pedal, Cars[r.Slot].Held) = (-r.Axis0 / 32767f, r.Axis1 / 32767f, r.Held);
        foreach (Car c in Cars)
            Move(c);
        for (int a = 0; a < Cars.Length; a++)
            for (int b = a + 1; b < Cars.Length; b++)
                Touch(Cars[a], Cars[b]);
        foreach (Car c in Cars)
            Count(c);
        if (Trace && _tick % 10 == 0 && Cars[0] is var t)
            Console.WriteLine($"{Now:F2} s {t.AlongM:F0} off {t.Off:F2} v {t.V.Length():F1} slip {Wrapped(Angle(t.V) - t.Yaw):F2} turned {Turned(t):F2} wheel {t.Wheel:F2} pedal {t.Pedal:F2} held {t.Held:x} {World.DoingOf(0)}");
    }

    private static readonly bool Trace = Environment.GetEnvironmentVariable("ARENA_TRACE") is not null;

    private void Tell()
    {
        (_seen.Tick, _seen.TimeMs, _seen.EntityCount, _seen.AgentCount, _seen.StatusCount, _seen.ObserverCount, _seen.ResourceCount) = (_tick, (uint)(Now * 1000), 0, 0, 0, 0, 0);
        foreach (Car c in Cars)
        {
            _seen.Entities[_seen.EntityCount++] = new EntityRecord
            {
                Id = c.Entity, Kind = EntityKind.Vehicle, Team = c.Team, Flags = EntityFlags.Alive, X = c.At.X, Y = c.At.Y, Z = Track.Middle[c.Near].Z, Vx = c.V.X, Vy = c.V.Y, Yaw = c.Yaw, Health = 254,
            };
            _seen.Agents[_seen.AgentCount++] = new AgentRecord { Slot = (ushort)c.Slot, Entity = c.Entity, ControlMode = (ControlMode)Mode };
            if (Plan.Nitro)
                _seen.Add(new ResourceRecord { EntityId = c.Entity, Kind = ResourceKind.Nitro, Current = c.Nitro, Max = NitroMost });
            if (Plan.Heat)
                _seen.Add(new ResourceRecord { EntityId = c.Entity, Kind = ResourceKind.Heat, Current = c.Heat, Max = 1 });
            if (Now < c.SlowUntil)
                _seen.Add(new StatusRecord { EntityId = c.Entity, Kind = StatusKind.Slowed, RemainingS = (float)(c.SlowUntil - Now), Intensity = 0.2f });
            if (Now < c.SpunUntil)
                _seen.Add(new StatusRecord { EntityId = c.Entity, Kind = StatusKind.Stunned, RemainingS = (float)(c.SpunUntil - Now), Intensity = 1 });
        }
    }

    // ---- What the cars do ----

    /// <summary>Sends a car round: for so long nothing it does with the wheel helps.</summary>
    public void Spin(Car c, int way, double seconds = 1.0)
    {
        (c.SpunUntil, c.W) = (Now + seconds, 3.2f * way);
        c.Spins++;
    }

    private void Move(Car c)
    {
        uint pressed = c.Held & ~c.Was;
        c.Was = c.Held;
        bool can = _green, spun = Now < c.SpunUntil;
        if (Plan.Reset && (pressed & Reset) != 0 && double.IsNaN(c.ResetAt))
            c.ResetAt = Now + 0.8;
        if (Now >= c.ResetAt)
        {
            Put(c, c.AlongM, 0);
            (c.ResetAt, c.SpunUntil) = (double.NaN, 0);
            c.Resets++;
        }
        float pedal = Plan.Buttons ? ((c.Held & Throttle) != 0 ? 1f : 0f) - ((c.Held & BrakeBit) != 0 ? 1f : 0f) : Math.Clamp(c.Pedal, -1f, 1f);
        if (!can)
            pedal = 0;
        if (Plan.Nitro && (pressed & Nitro) != 0)
        {
            if (c.Nitro < NitroCost)
                c.BadPresses++;
            else if (Now >= c.BoostUntil)
            {
                (c.Nitro, c.BoostUntil) = (c.Nitro - NitroCost, Now + NitroS);
                c.Presses++;
                if (!c.NitroThisLap && can)
                {
                    c.NitroThisLap = true;
                    double from = Plan.Closed ? c.LapS.Count * (double)Track.LengthM : _startM, lap = Plan.Closed ? Track.LengthM : _gates[^1] - _startM;
                    c.FirstNitro.Add((float)Math.Clamp((c.Total - from) / lap, 0, 1));
                }
            }
        }
        bool road = MathF.Abs(c.Off) <= HalfAt(c), boost = Now < c.BoostUntil, slides = Plan.Handbrake && (c.Held & Handbrake) != 0;
        Vector2 nose = new(MathF.Cos(c.Yaw), MathF.Sin(c.Yaw)), left = new(-nose.Y, nose.X);
        float v = Vector2.Dot(c.V, nose), u = Vector2.Dot(c.V, left);
        bool behind = Cars.Any(o => o != c && o.At - c.At is var to && Vector2.Dot(to, nose) is > Long and < 32 && MathF.Abs(Vector2.Dot(to, left)) < 1.7f && v > 15);
        c.TowUntil = behind ? Now + 1.5 : c.TowUntil; // what it gained lasts a moment after it pulls out
        c.Drafting = Now < c.TowUntil;
        float top = Top * (boost ? 1.2f : 1) * (c.Drafting ? 1.08f : 1) * (Now < c.SlowUntil ? 0.8f : 1);
        float push = 0, drag = MathF.Min(Accel * v * v / (top * top), 20) * MathF.Sign(v);
        if (spun)
            push = -5 * MathF.Sign(v);
        else if (pedal > 0)
            push = v < -0.3f ? Brake * pedal : Accel * pedal * (boost ? 1.5f : 1);
        else if (pedal < 0)
            push = v > 0.3f ? Brake * pedal : v > -8 ? 0.6f * Accel * pedal : 0;
        if (!road)
        {
            push *= 0.6f;
            drag += MathF.Sign(v) * MathF.Min(MathF.Abs(v) * 0.35f, 8); // gravel
        }
        float grip = Grip * (road ? 1f : 0.55f), tyres = MathF.Min(1f, MathF.Abs(push) / (Brake * 1.05f));
        float side = grip * MathF.Sqrt(MathF.Max(0.12f, 1f - tyres * tyres));
        slides &= v > 6;
        if (slides)
            (side, push) = (side * 0.9f, push - 2.5f);
        if (spun)
        {
            side *= 0.5f;
            c.W *= MathF.Exp(-0.5f * Dt);
        }
        else
        {
            float most = MathF.Min(MathF.Abs(v) / Radius, YawDeg * MathF.PI / 180f) * (slides ? 1.3f : 1f);
            float holds = side * (slides ? 1.7f : 1.12f) / MathF.Max(1f, MathF.Abs(v)); // past it the nose pushes wide
            float want = Math.Clamp(Math.Clamp(c.Wheel, -1f, 1f) * most, -holds, holds) * (v < 0 ? -1 : 1);
            c.W += (want - c.W) * (1 - MathF.Exp(-Dt / 0.08f));
        }
        c.Yaw = Wrapped(c.Yaw + c.W * Dt);
        c.V += nose * ((push - drag) * Dt) - left * (Math.Clamp(u / DriftS, -side, side) * Dt);
        if (!spun && v > 10 && MathF.Abs(MathF.Atan2(u, v)) > 1.0f)
            Spin(c, u > 0 ? -1 : 1);
        if (pedal == 0 && c.V.Length() < 0.3f)
            c.V = default;
        c.At += c.V * Dt;
        Wall(c);
        (float along, float off) = Where(c);
        c.Total += Between(c.AlongM, along);
        (c.AlongM, c.Off) = (along, off);
        if (Plan.Nitro)
            c.Nitro = MathF.Min(NitroMost, c.Nitro + Dt * ((can ? 0.8f : 0) + (c.Drafting ? 2.5f : 0) + (slides && MathF.Abs(u) > 3 ? 6f : 0)));
        if (Plan.Heat)
        {
            float gas = MathF.Max(0, pedal);
            c.Heat = Math.Clamp(c.Heat + Dt * (0.05f * gas * gas + (boost ? 0.07f : 0) + (slides ? 0.05f : 0) - 0.045f * (1 - gas) - 0.012f), 0, 1);
            if (c.Heat >= 1 && Now >= c.SlowUntil)
            {
                (c.SlowUntil, c.Heat) = (Now + 4, 0.7f);
                c.Overheats++;
            }
        }
    }

    private void Wall(Car c)
    {
        (_, float off) = Where(c);
        float most = HalfAt(c) + Verge;
        if (MathF.Abs(off) <= most)
            return;
        Vector2 outward = Left(c.Near) * MathF.Sign(off);
        c.At -= outward * (MathF.Abs(off) - most);
        float into = Vector2.Dot(c.V, outward);
        if (into <= 0)
            return;
        c.V = (c.V - outward * (1.2f * into)) * (into > 3 ? 0.75f : 0.98f);
        if (into > 3 && Now - c.WallAt > 1)
        {
            c.Walls++;
            c.WallAt = Now;
            _events.Add(new EventRecord { Kind = EventKind.Damage, A = c.Entity, X = outward.X, Y = outward.Y, Value = MathF.Min(100, 3 * into) });
        }
    }

    private void Touch(Car a, Car b)
    {
        if (Vector2.DistanceSquared(a.At, b.At) > 36)
            return;
        const float at = 1.25f, round = 0.95f;
        Vector2 na = new(MathF.Cos(a.Yaw), MathF.Sin(a.Yaw)), nb = new(MathF.Cos(b.Yaw), MathF.Sin(b.Yaw));
        foreach (float i in (ReadOnlySpan<float>)[at, -at])
            foreach (float k in (ReadOnlySpan<float>)[at, -at])
            {
                Vector2 to = b.At + nb * k - (a.At + na * i);
                float apart = to.Length();
                if (apart >= 2 * round || apart < 1e-3f)
                    continue;
                Vector2 way = to / apart;
                a.At -= way * ((2 * round - apart) / 2);
                b.At += way * ((2 * round - apart) / 2);
                float into = Vector2.Dot(a.V - b.V, way);
                if (into <= 0)
                    continue;
                a.V -= way * (0.57f * into);
                b.V += way * (0.57f * into);
                if (into < 1.2f || Now - a.KnockAt < 0.6 && Now - b.KnockAt < 0.6)
                    continue;
                (a.KnockAt, b.KnockAt) = (Now, Now);
                a.Knocks++;
                b.Knocks++;
                float hard = MathF.Min(100, 3 * into);
                _events.Add(new EventRecord { Kind = EventKind.Damage, A = a.Entity, B = b.Entity, X = way.X, Y = way.Y, Value = hard });
                _events.Add(new EventRecord { Kind = EventKind.Damage, A = b.Entity, B = a.Entity, X = -way.X, Y = -way.Y, Value = hard });
                // A good knock on the tail sends a car round.
                if (into > 5 && k < 0 && MathF.Abs(way.X * nb.Y - way.Y * nb.X) > 0.35f)
                    Spin(b, way.X * nb.Y - way.Y * nb.X > 0 ? 1 : -1, 0.8);
                else if (into > 5 && i < 0 && MathF.Abs(way.X * na.Y - way.Y * na.X) > 0.35f)
                    Spin(a, way.X * na.Y - way.Y * na.X > 0 ? -1 : 1, 0.8);
            }
    }

    // ---- What they did ----

    private void Count(Car c)
    {
        float speed = c.V.Length();
        bool racing = _green && double.IsNaN(c.FinishedAt);
        c.TopMS = MathF.Max(c.TopMS, speed);
        if (c.LapFrom == 0 && c.Total >= _startM)
            c.LapFrom = Now; // its own time, from line to line: where it stood on the grid is not in it
        while (racing && c.Passed < _gates.Length * (Plan.Closed ? Plan.Laps : 1) && c.Total >= _gates[c.Passed % _gates.Length] + (Plan.Closed ? c.Passed / _gates.Length * (double)Track.LengthM : 0))
        {
            c.Passed++;
            _events.Add(new EventRecord { Kind = EventKind.Checkpoint, A = c.Entity, B = (uint)c.Passed, C = 1, Value = (float)(Now - c.LapFrom) });
            if (c.Passed % _gates.Length != 0)
                continue;
            c.LapS.Add(Now - c.LapFrom);
            c.LapFrom = Now;
            if (!c.NitroThisLap)
                c.FirstNitro.Add(1);
            c.NitroThisLap = false;
            if (c.Passed == _gates.Length * (Plan.Closed ? Plan.Laps : 1))
            {
                c.FinishedAt = Now;
                racing = false;
            }
        }
        if (!racing)
            return;
        bool off = MathF.Abs(c.Off) > HalfAt(c);
        if (off && !c.WasOff && Now - c.OffAt > 2)
        {
            c.Offs++;
            c.OffAt = Now;
            c.WentOff.Add((c.AlongM, Now));
        }
        c.WasOff = off;
        bool hot = c.Heat > 0.92f;
        c.HotSpells += hot && !c.Hot ? 1 : 0;
        c.Hot = hot || c.Hot && c.Heat > 0.85f;
        Vector2 nose = new(MathF.Cos(c.Yaw), MathF.Sin(c.Yaw));
        if ((c.Held & Handbrake) != 0 && Plan.Handbrake && speed > 8 && MathF.Abs(Vector2.Dot(c.V, new(-nose.Y, nose.X))) > 2)
        {
            c.Drifts += Now - c.DriftAt > 2.5 ? 1 : 0;
            c.DriftAt = Now;
        }
        // In trouble, from when it began to when it is back on the road, pointing along it and rolling.
        bool well = !off && MathF.Abs(Turned(c)) < 0.8f && speed > 0.1f * Top;
        if (double.IsNaN(c.InTroubleSince) && (Now < c.SpunUntil || off && speed < 6 || MathF.Abs(Turned(c)) > 1.6f))
            c.InTroubleSince = Now;
        else if (!double.IsNaN(c.InTroubleSince) && well)
        {
            c.BackS.Add(Now - c.InTroubleSince);
            c.InTroubleSince = double.NaN;
        }
        c.StillS = speed < 1 && Now > LightsS + 3 ? c.StillS + Dt : 0;
        c.LongestStill = Math.Max(c.LongestStill, c.StillS);
        Round(c);
        // The room it leaves whoever it goes past, while they are abreast.
        foreach (Car o in Cars)
        {
            if (o == c)
                continue;
            float gap = Between(c.AlongM, o.AlongM);
            if (gap > 0.9f * Long && gap < 3 * Long)
                c.Beside[o.Slot] = float.MaxValue; // it comes from behind
            else if (MathF.Abs(gap) <= 0.9f * Long && c.Beside.TryGetValue(o.Slot, out float least))
                c.Beside[o.Slot] = MathF.Min(least, MathF.Max(0, MathF.Abs(o.Off - c.Off) - Wide));
            else if (gap < -0.9f * Long && c.Beside.Remove(o.Slot, out float was) && was < 8 && o.V.Length() > 8)
            {
                c.ClearM.Add(was);
                c.WentPast.Add(o.Slot);
            }
            else if (MathF.Abs(gap) >= 3 * Long)
                c.Beside.Remove(o.Slot);
        }
    }

    /// <summary>Each bend as it is driven: when the brakes went on, how fast it came in, and whether it got past somebody there on the inside.</summary>
    private void Round(Car c)
    {
        if (BendsOf.Length == 0)
            return;
        Bend next = BendsOf[c.NextBend];
        float to = Between(c.AlongM, next.ApexM);
        bool brakes = Plan.Buttons ? (c.Held & BrakeBit) != 0 : c.Pedal < -0.2f;
        if (to is > 0 and < 220 && brakes && float.IsNaN(c.BrakeFromM) && c.V.Length() > 12)
            c.BrakeFromM = to;
        if (to > 25)
            c.EntryMS = c.V.Length();
        if (to is > 0 and < 140 && c.BrakesFor != c.NextBend)
        {
            c.BrakesFor = c.NextBend;
            c.AheadAtBrakes.Clear();
            foreach (Car o in Cars)
                if (o != c && Between(c.AlongM, o.AlongM) is > 0.5f * Long and < 5 * Long and var gap)
                    c.AheadAtBrakes[o.Slot] = gap;
        }
        if (to > 0 || to < -60)
        {
            if (to < -60) // it was put somewhere else, or began beyond it
                (c.NextBend, c.BrakeFromM) = (NextFrom(c.AlongM), float.NaN);
            return;
        }
        foreach ((int slot, _) in c.AheadAtBrakes)
            if (Between(c.AlongM, Cars[slot].AlongM) < 0.5f * Long && (c.Off - Cars[slot].Off) * next.Side > 0 && MathF.Abs(Turned(Cars[slot])) < 1)
                c.Dives++;
        c.AheadAtBrakes.Clear();
        c.BrakesFor = -1;
        c.Bends.Add(new Pass(c.NextBend, c.LapS.Count, float.IsNaN(c.BrakeFromM) ? 0 : c.BrakeFromM, c.EntryMS, Now));
        c.BrakeFromM = float.NaN;
        c.NextBend = (c.NextBend + 1) % BendsOf.Length;
    }

    private int NextFrom(float along)
    {
        int best = 0;
        float least = float.MaxValue;
        for (int b = 0; b < BendsOf.Length; b++)
        {
            float to = Between(along, BendsOf[b].ApexM);
            if (to < 0)
                to += Track.LengthM;
            if (to < least)
                (best, least) = (b, to);
        }
        return best;
    }

    public string Summary()
    {
        System.Text.StringBuilder s = new();
        s.AppendLine($"{Plan.Name}: {Track.LengthM:F0} m, {Cars.Count(c => !double.IsNaN(c.FinishedAt))}/{Cars.Length} finished after {Now:F1} s, {Cars.Sum(c => c.Knocks) / 2} knocks, {World.Stats.Faults} faults");
        s.AppendLine("  slot side grid  finished s  mean lap s  off  walls  spins  drifts  dives  nitro (bad)  hot  resets  longest back s  still s");
        foreach (Car c in Cars.OrderBy(c => double.IsNaN(c.FinishedAt) ? double.MaxValue : c.FinishedAt).ThenByDescending(c => c.Total))
            s.AppendLine($"  {c.Slot,4} {c.Team,4} {c.Grid + 1,4}  {c.FinishedAt,10:F1}  {c.MeanLap,10:F2}  {c.Offs,3}  {c.Walls,5}  {c.Spins,5}  {c.Drifts,6}  {c.Dives,5}  {c.Presses,5} ({c.BadPresses,2})  {c.HotSpells,4}  {c.Resets,6}  {(c.BackS.Count > 0 ? c.BackS.Max() : 0),14:F1}  {c.LongestStill,7:F1}");
        return s.ToString();
    }

    public static int Demo(int cars, ulong seed, int matches, int seconds, string? record)
    {
        bool well = true;
        for (int m = 0; m < matches; m++)
            foreach (RacePlan plan in new[] { RacePlan.Oval(), RacePlan.Circuit(), RacePlan.Sprint() })
            {
                if (plan.Name != "oval")
                    plan.Cars = cars;
                else
                    plan.Cars = Math.Min(plan.Cars, cars);
                Stopwatch took = Stopwatch.StartNew();
                using RacingArena arena = new(plan, seed + (ulong)m, record);
                arena.Play(seconds);
                Console.Write($"seed {seed + (ulong)m}, " + arena.Summary());
                Console.WriteLine($"  brain and arena {took.Elapsed.TotalMilliseconds / Math.Max(1, arena._tick):F3} ms a tick{(arena.World.RecordingPath is { } path ? $", recorded to {path}" : "")}");
                if (arena.World.LastFault is { } fault)
                    Console.WriteLine("  FAULT " + fault);
                well &= arena.AllThere && arena.World.Stats.Faults == 0;
            }
        return well ? 0 : 1;
    }

    public void Dispose() => World.Close();
}
