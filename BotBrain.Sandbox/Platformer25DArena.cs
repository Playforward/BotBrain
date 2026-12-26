using System.Diagnostics;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>Where a course's things are, for <see cref="Platformer25DArena"/> to build it from.</summary>
public sealed class CoursePlan
{
    public string Name = "";
    public float[] PlanesY = [0, 1.5f, 3];
    public readonly List<PlatformSpec> Platforms = [];
    /// <summary>A platform that goes to and fro: by its entity, between two places, in so many seconds each way.</summary>
    public readonly List<(uint Entity, Vector2 A, Vector2 B, float SecondsAWay)> Movers = [];
    /// <summary>What hurts: where, half its size, and how long it is on, off, and about to come on (part of off). On for ever with <c>Off</c> 0.</summary>
    public readonly List<(uint Entity, Vector3 At, Vector3 Half, float OnS, float OffS, float WarnS)> Hazards = [];
    public readonly List<(uint Entity, Vector3 At)> Plates = [], Prizes = [], Blocks = [];
    public readonly List<(uint Entity, Vector3 At, uint[] Plates)> Doors = [];
    public readonly List<float[]> Starts = [], Checkpoints = [];
    public Vector3 Finish;
    /// <summary>How far into their turns the flames are when it begins, s.</summary>
    public float PhaseS;

    private int _ids;

    public CoursePlan Floor(int plane, bool oneWay, params float[] xz)
    {
        Platforms.Add(new PlatformSpec { Id = ++_ids, Plane = plane, OneWay = oneWay, Top = [.. xz.Chunk(2)] });
        return this;
    }

    /// <summary>Two depths, two gaps (a leap, and a leap and another), one flame that comes and goes, one gate.</summary>
    public static CoursePlan ThinSlice()
    {
        CoursePlan c = new() { Name = "thin-slice", PlanesY = [0, 1.5f], Finish = new Vector3(50, 1.5f, 1.2f) };
        c.Floor(0, false, 0, 1, 12, 1).Floor(0, false, 14.6f, 1, 22, 1).Floor(0, false, 26.4f, 1.2f, 33, 1.2f).Floor(1, false, 30, 1.2f, 53, 1.2f);
        c.Hazards.Add((200, new Vector3(41, 1.5f, 2.2f), new Vector3(0.6f, 0.7f, 1f), 1.4f, 2.4f, 0.8f));
        c.Starts.AddRange([[1.5f, 0, 1], [3, 0, 1], [4.5f, 0, 1], [6, 0, 1]]);
        c.Checkpoints.AddRange([[16, 0, 1], [35, 1.5f, 1.2f]]);
        return c;
    }

    /// <summary>One flame after another on level ground, and nothing else: for who waits and who chances it.</summary>
    public static CoursePlan Flames(int count, float onS = 1.5f, float offS = 2.4f, float warnS = 0.7f)
    {
        CoursePlan c = new() { Name = "flames", PlanesY = [0] };
        float x = 10;
        for (int i = 0; i < count; i++, x += 11 + 1.7f * (i % 3)) // not evenly, or whoever is in step with one is in step with all
        {
            c.Hazards.Add((200 + (uint)i, new Vector3(x, 0, 2), new Vector3(1.3f, 0.7f, 1f), onS, offS, warnS));
            c.Checkpoints.Add([x - 5, 0, 1]);
        }
        c.Floor(0, false, 0, 1, x + 4, 1);
        c.Finish = new Vector3(x, 0, 1);
        c.Starts.AddRange([[1, 0, 1], [2, 0, 1], [3, 0, 1], [4, 0, 1]]);
        return c;
    }

    /// <summary>A door that opens while two plates are held down at once, and a loose block for whoever is alone.</summary>
    public static CoursePlan DoorForTwo(bool block)
    {
        CoursePlan c = new() { Name = "door-for-two", PlanesY = [0, 1.5f], Finish = new Vector3(33, 0, 1) };
        c.Floor(0, false, 0, 1, 36, 1).Floor(1, true, 8, 1, 20, 1);
        c.Plates.AddRange([(300, new Vector3(12, 0, 1)), (301, new Vector3(16, 1.5f, 1))]);
        if (block)
        {
            c.Plates[1] = (301, new Vector3(17, 0, 1));
            c.Blocks.Add((400, new Vector3(7, 0, 1)));
        }
        c.Doors.Add((350, new Vector3(24, 0, 2.5f), [300, 301]));
        c.Starts.AddRange([[1, 0, 1], [2, 0, 1], [3, 0, 1], [4, 0, 1]]);
        return c;
    }

    /// <summary>Things to pick up a little off the way, on ledges over it and at the depth behind.</summary>
    public static CoursePlan Prizes_()
    {
        CoursePlan c = new() { Name = "prizes", PlanesY = [0, 1.5f], Finish = new Vector3(78, 0, 1) };
        c.Floor(0, false, 0, 1, 30, 1).Floor(0, false, 32.5f, 1, 82, 1);
        for (int i = 0; i < 6; i++)
        {
            float x = 10 + 11 * i;
            c.Floor(i % 2, true, x - 1.5f, 2.4f + 0.3f * (i % 3), x + 1.5f, 2.4f + 0.3f * (i % 3));
            c.Prizes.Add((500 + (uint)i, new Vector3(x, c.PlanesY[i % 2], 2.9f + 0.3f * (i % 3))));
        }
        c.Starts.AddRange([[1, 0, 1], [2, 0, 1], [3, 0, 1], [4, 0, 1]]);
        return c;
    }

    /// <summary>All of it: three depths, leaps of both kinds, a hook, platforms that go across and up, flames, a door for two, and prizes off the way.</summary>
    public static CoursePlan Full()
    {
        CoursePlan c = new() { Name = "full", Finish = new Vector3(118, 1.5f, 3) };
        c.Floor(0, false, 0, 1, 12, 1, 16, 2).Floor(0, false, 18.4f, 2, 26, 2) // up a slope and a leap
            .Floor(1, false, 24, 2.2f, 34, 2.2f)                               // the depth behind
            .Floor(1, false, 38.4f, 2.6f, 45, 2.6f)                            // two leaps
            .Floor(2, false, 43, 3.6f, 52, 3.6f)                               // up and behind
            .Floor(2, false, 64, 3.6f, 74, 3.6f)                               // over by what goes across
            .Floor(1, false, 71, 3.4f, 80, 3.4f)
            .Floor(1, false, 83.1f, 6.3f, 90, 6.3f)                            // only by the hook
            .Floor(0, false, 86, 3, 106, 3).Floor(1, true, 92, 3, 100, 3)      // the door for two
            .Floor(0, false, 108.6f, 3, 113, 3).Floor(1, false, 111, 3, 121, 3)
            .Floor(1, true, 6, 2.6f, 9, 2.6f).Floor(0, true, 28, 4.4f, 31, 4.4f).Floor(2, true, 74.5f, 5, 77, 5); // where the prizes are
        c.Platforms.Add(new PlatformSpec { Id = 90, Plane = 2, Entity = 100, OneWay = true, Top = [[-1.4f, 0], [1.4f, 0]] });
        c.Movers.Add((100, new Vector2(54.4f, 3.6f), new Vector2(61.6f, 3.6f), 3.2f));
        c.Hazards.Add((200, new Vector3(30, 1.5f, 3.2f), new Vector3(0.6f, 0.7f, 1f), 1.4f, 2.4f, 0.8f));
        c.Hazards.Add((201, new Vector3(69, 3, 4.6f), new Vector3(0.8f, 0.7f, 1f), 1.2f, 2.6f, 0.9f));
        c.Hazards.Add((202, new Vector3(22.5f, 0, 2.15f), new Vector3(0.4f, 0.7f, 0.15f), 1, 0, 0)); // spikes
        c.Plates.AddRange([(300, new Vector3(94, 0, 3)), (301, new Vector3(97, 1.5f, 3))]);
        c.Doors.Add((350, new Vector3(103, 0, 4.5f), [300, 301]));
        c.Prizes.AddRange([(500, new Vector3(7.5f, 1.5f, 3.1f)), (501, new Vector3(29.5f, 0, 4.9f)), (502, new Vector3(75.7f, 3, 5.5f))]);
        c.Starts.AddRange([[1.5f, 0, 1], [3, 0, 1], [4.5f, 0, 1], [6, 0, 1]]);
        c.Checkpoints.AddRange([[20, 0, 2], [40, 1.5f, 2.6f], [66, 3, 3.6f], [73, 1.5f, 3.4f], [88, 0, 3], [111, 0, 3]]);
        return c;
    }
}

/// <summary>
/// A course seen from the side with its own small physics (V2-I), played by bots over the brain's own protocol, in this process: what the
/// brain is sent is a manifest, goals, frames and events, and what it sends back is sticks and buttons.
/// </summary>
public sealed class Platformer25DArena : IDisposable
{
    public const int Hz = 60;
    public const byte Mode = 40;
    private const float Gravity = 22, RunMS = 4.5f, UpMS = 9, SecondUpMS = 7.5f, AirMS = 5, AirAccel = 20, HookReach = 6, HookRise = 4, HookMS = 10, GrabM = 0.8f, HeadM = 1.2f;
    private const float Dt = 1f / Hz;
    private static readonly string[] Buttons = ["jump", "grab", "hook", "layer_in", "layer_out"];
    private const uint Jump = 1, Grab = 2, Hook = 4, In = 8, Out = 16;

    public sealed class Body
    {
        public int Slot, Plane, On = -1, Checkpoint = -1, Prizes, Deaths, HazardDeaths, Falls;
        public uint Entity => 1 + (uint)Slot;
        public Vector3 At;
        public Vector2 V;
        public uint Held, Was;
        public float Stick;
        public bool Alive = true, SecondDone;
        public double BackAt, HookedUntil, GrabbedUntil, FreeFrom, FinishedAt = double.NaN;
        public Vector2? HookTo;
        public uint Drags;
        public double StillSince, LongestStill;
        public float StillX;
        /// <summary>The flame it stands before and since when; and each time it went through one: which life, how long it had waited, whether in the warning, and whether it lived.</summary>
        public double WaitsSince = double.NaN;
        public readonly List<(int Hazard, int Life, double WaitedS, bool Early, bool Lived)> Crossings = [];
        internal int Crossing = -1;
        internal bool CrossedEarly;
        internal double CrossedAfter;
    }

    public readonly CoursePlan Plan;
    public readonly Body[] Bodies;
    public readonly World World;
    public readonly Manifest Manifest;
    public double Now => _tick * (double)Dt;
    public readonly Dictionary<uint, double> OpenedAt = [];
    public int Grabs, BlockDrags;

    private readonly ObserveFrame _seen = new();
    private readonly ActFrame _act = new();
    private readonly EventBatch _events = new();
    private readonly SideScroll25DMap _map;
    private readonly HashSet<uint> _taken = [];
    private readonly Vector3[] _blocks;
    private uint _tick;

    public Platformer25DArena(CoursePlan plan, int bots, ulong seed, string? record = null, IReadOnlyList<ulong>? people = null, TuningProfile? tuning = null, LiveInspector? inspector = null)
    {
        Plan = plan;
        Manifest = new Manifest
        {
            Title = "platformer-arena", Build = "1", TickHz = Hz, BodyKind = "server_side", Genres = ["platformer"],
            Space = new SpaceSpec
            {
                Kinds = [SpaceKinds.SideScroll25D], GravityMS2 = Gravity,
                Course = new CourseSpec { PlanesY = [.. plan.PlanesY], Platforms = plan.Platforms, Starts = plan.Starts, FallZ = -8 },
            },
            Controls =
            [
                new ControlContract
                {
                    ModeId = Mode, Name = "runner", Locomotion = Locomotions.SideScroll, Aiming = AimingKinds.None, PerceptionMode = PerceptionModes.Screen25D, ViewM = [14, 8],
                    Actions = [.. Buttons], Body = new BodySpec { EyeM = 0.9f }, Move = new MoveSpec { WalkMS = RunMS, SprintMS = RunMS },
                    Moves =
                    [
                        new MoveVerb { Id = "hop", Kind = MoveKinds.Leap, Action = "jump", UpMS = UpMS, SecondUpMS = SecondUpMS, RunMS = RunMS, AirAccelMS2 = AirAccel, AirMaxMS = AirMS },
                        new MoveVerb { Id = "hook", Kind = MoveKinds.Pull, Action = "hook", ReachM = HookReach, RiseM = HookRise, SpeedMS = HookMS },
                    ],
                },
            ],
            Teams = new TeamsSpec { Ids = [0] },
            KitCatalog = [new KitEntrySpec { Id = 1, SlotKind = SlotKinds.Ability, Class = "hands", Delivery = new DeliverySpec { Kind = DeliveryKinds.GrabHold, ReachM = GrabM }, Resource = new ResourceCostSpec { Kind = CostKinds.Cooldown } }],
            GoalKinds = [GoalKinds.TraversalFinish],
            Things =
            [
                .. plan.Hazards.Select((h, i) => new ThingSpec { Id = 10 + i, Class = "flame", SizeM = [h.Half.X, h.Half.Y, h.Half.Z], DamageShare = 1 }),
                new ThingSpec { Id = 1, Class = "plate", SizeM = [0.6f, 0.7f, 0.1f] }, new ThingSpec { Id = 2, Class = "door", SizeM = [0.2f, 0.7f, 1.5f] },
                new ThingSpec { Id = 3, Class = "block", SizeM = [0.5f] }, new ThingSpec { Id = 4, Class = "prize", SizeM = [0.3f] },
            ],
        };
        _map = new SideScroll25DMap(plan.PlanesY, plan.Platforms.Select(p => new SideScroll25DMap.Platform(p.Id, p.Plane, [.. p.Top.Select(t => new Vector2(t[0], t[1]))], p.OneWay, p.Entity)),
            plan.Starts.Select(s => new Vector3(s[0], plan.PlanesY[(int)s[1]], s[2])), -8);
        _blocks = [.. plan.Blocks.Select(b => b.At)];
        BrainOptions options = new() { Seed = seed, ForceFullFidelity = true, RecordDirectory = record, Tuning = tuning };
        inspector?.Stream(options, 1, Manifest, plan.Name);
        World = new World(1, Manifest, options);
        Bodies = new Body[bots];
        for (int i = 0; i < bots; i++)
        {
            Bodies[i] = new Body { Slot = i, At = _map.Starts[i % _map.Starts.Length] };
            Bodies[i].Plane = _map.PlaneOf(Bodies[i].At.Y);
            if (people is null)
                World.AddAgent(i, 0);
            else
                World.AddAgent(i, 0, new RosterEntry(i + 1, people[i % people.Count], $"arena-{i}", $"runner{i}", "", 0f, null, null, 0));
        }
        World.SetGoals(Goals());
    }

    public GoalsMessage Goals() => new()
    {
        Goals = [new TraversalFinishGoal
        {
            Id = 1, X = Plan.Finish.X, Y = Plan.Finish.Y, Z = Plan.Finish.Z, Radius = 1.5f, Checkpoints = Plan.Checkpoints,
            CoopSwitchIds = Plan.Doors.Count > 0 ? [.. Plan.Doors.Select(d => d.Plates)] : null,
        }],
    };

    public bool AllThere => Bodies.All(b => !double.IsNaN(b.FinishedAt));

    /// <summary>Plays on until everybody is there, or that long.</summary>
    public void Play(double seconds, bool untilAllThere = true)
    {
        for (double end = Now + seconds; Now < end && !(untilAllThere && AllThere);)
            Step((seen, act) => World.Tick(seen, act));
    }

    /// <summary>One frame: what is so now goes out, and what comes back is done.</summary>
    public void Step(Action<ObserveFrame, ActFrame> brain)
    {
        _tick++;
        Tell();
        if (_events.Count > 0)
        {
            World.OnEvents(_events);
            _events.Count = 0;
        }
        (_act.Count, _act.CommandCount) = (0, 0);
        brain(_seen, _act);
        foreach (ActRecord r in _act.Records.AsSpan(0, _act.Count))
            (Bodies[r.Slot].Stick, Bodies[r.Slot].Held) = (r.Axis0 / 32767f, r.Held);
        foreach (Body b in Bodies)
            Move(b);
        Doors();
    }

    // ---- What is so ----

    private (Vector2 At, Vector2 V) MoverAt(uint entity, double when)
    {
        foreach ((uint id, Vector2 a, Vector2 b, float way) in Plan.Movers)
            if (id == entity)
            {
                double turn = when / way % 2;
                float share = (float)(turn < 1 ? turn : 2 - turn);
                return (Vector2.Lerp(a, b, share), (b - a) / way * (turn < 1 ? 1 : -1));
            }
        return default;
    }

    private (float Left, float Right, Vector2 V) Ends(int p)
    {
        (Vector2 at, Vector2 v) = _map.Platforms[p].Moves ? MoverAt(_map.Platforms[p].Entity, Now) : default;
        return (_map.Platforms[p].Left + at.X, _map.Platforms[p].Right + at.X, v);
    }

    private float Top(int p, float x)
    {
        Vector2 at = _map.Platforms[p].Moves ? MoverAt(_map.Platforms[p].Entity, Now).At : default;
        return _map.Platforms[p].TopAt(x - at.X) + at.Y;
    }

    /// <summary>What a flame does now, and for how long yet.</summary>
    private (bool On, bool Warns, float Left) Flame(int i)
    {
        (_, _, _, float on, float off, float warn) = Plan.Hazards[i];
        if (off <= 0)
            return (true, false, float.PositiveInfinity);
        float at = (float)((Now + Plan.PhaseS + 1.3 * i + 0.83 * i * i) % (on + off));
        return at < on ? (true, false, on - at) : at > on + off - warn ? (false, true, on + off - at) : (false, false, 0);
    }

    private void Tell()
    {
        (_seen.Tick, _seen.TimeMs, _seen.EntityCount, _seen.AgentCount, _seen.StatusCount, _seen.ObserverCount) = (_tick, (uint)(Now * 1000), 0, 0, 0, 0);
        foreach (Body b in Bodies)
        {
            EntityFlags flags = (b.Alive ? EntityFlags.Alive : 0) | (b.Alive && b.On < 0 ? EntityFlags.Airborne : 0);
            Add(new EntityRecord { Id = b.Entity, Kind = EntityKind.Player, Flags = flags, X = b.At.X, Y = b.At.Y, Z = b.At.Z, Vx = b.V.X, Vz = b.V.Y, Yaw = b.V.X < 0 ? MathF.PI : 0, Health = (byte)(b.Alive ? 254 : 0) });
            _seen.Agents[_seen.AgentCount++] = new AgentRecord { Slot = (ushort)b.Slot, Entity = b.Entity, ControlMode = (ControlMode)Mode };
            if (Now < b.GrabbedUntil)
                _seen.Add(new StatusRecord { EntityId = b.Entity, Kind = StatusKind.Grabbed, RemainingS = (float)(b.GrabbedUntil - Now), Intensity = 1 });
        }
        foreach ((uint id, _, _, _) in Plan.Movers)
        {
            (Vector2 at, Vector2 v) = MoverAt(id, Now);
            Add(new EntityRecord { Id = id, Kind = EntityKind.Structure, Team = 255, Flags = EntityFlags.Alive, X = at.X, Y = _map.PlanesY[_map.Platforms.First(p => p.Entity == id).Plane], Z = at.Y, Vx = v.X, Vz = v.Y });
        }
        for (int i = 0; i < Plan.Hazards.Count; i++)
        {
            Thing(Plan.Hazards[i].Entity, EntityKind.Hazard, Plan.Hazards[i].At, 10 + i, true);
            (bool on, bool warns, float left) = Flame(i);
            if (on || warns)
                _seen.Add(new StatusRecord { EntityId = Plan.Hazards[i].Entity, Kind = on ? StatusKind.HazardActive : StatusKind.HazardTelegraph, RemainingS = left, Intensity = 1 });
        }
        foreach ((uint id, Vector3 at) in Plan.Plates)
            Thing(id, EntityKind.Switch, at, 1, true);
        foreach ((uint id, Vector3 at, _) in Plan.Doors)
            Thing(id, EntityKind.Structure, at, 2, !OpenedAt.ContainsKey(id));
        for (int i = 0; i < _blocks.Length; i++)
            Thing(Plan.Blocks[i].Entity, EntityKind.Deployable, _blocks[i], 3, true);
        foreach ((uint id, Vector3 at) in Plan.Prizes)
            Thing(id, EntityKind.Collectable, at, 4, !_taken.Contains(id));

        void Thing(uint id, EntityKind kind, Vector3 at, int appearance, bool there) => Add(new EntityRecord
        {
            Id = id, Kind = kind, Team = 255, Flags = there ? EntityFlags.Alive : EntityFlags.None, X = at.X, Y = at.Y, Z = at.Z, Appearance = (ushort)appearance,
        });

        void Add(EntityRecord e)
        {
            if (_seen.EntityCount == _seen.Entities.Length)
                Array.Resize(ref _seen.Entities, 2 * _seen.EntityCount);
            _seen.Entities[_seen.EntityCount++] = e;
        }
    }

    // ---- What happens ----

    private static readonly bool Trace = Environment.GetEnvironmentVariable("ARENA_TRACE") is not null;

    private void Move(Body b)
    {
        if (Trace && b.Slot == 0 && b.Alive && _tick % 6 == 0)
            Console.WriteLine($"{Now:F2} x {b.At.X:F2} z {b.At.Z:F2} plane {b.Plane} on {b.On} v {b.V.X:F1} {b.V.Y:F1} stick {b.Stick:F2} held {b.Held:x} second {b.SecondDone}" + (Plan.Movers.Count > 0 ? $" mover {MoverAt(Plan.Movers[0].Entity, Now).At.X:F2}" : ""));
        if (!b.Alive)
        {
            if (Now < b.BackAt)
                return;
            Vector3 at = b.Checkpoint >= 0 ? new Vector3(Plan.Checkpoints[b.Checkpoint][0], Plan.Checkpoints[b.Checkpoint][1], Plan.Checkpoints[b.Checkpoint][2]) : _map.Starts[b.Slot % _map.Starts.Length];
            (b.Alive, b.At, b.V, b.Plane, b.On, b.HookTo, b.Was, b.StillSince, b.StillX, b.WaitsSince, b.Crossing) = (true, at, default, _map.PlaneOf(at.Y), -1, null, 0, Now, at.X, double.NaN, -1);
        }
        uint pressed = b.Held & ~b.Was;
        b.Was = b.Held;
        bool held = Now < b.GrabbedUntil;
        if (held && (pressed & Jump) != 0)
            b.GrabbedUntil = b.FreeFrom = Now; // wriggled free
        float stick = held ? 0 : Math.Clamp(b.Stick, -1, 1);
        if (!held && (pressed & (In | Out)) != 0)
        {
            int to = Math.Clamp(b.Plane + ((pressed & In) != 0 ? 1 : -1), 0, _map.PlanesY.Count - 1);
            if (to != b.Plane)
                (b.Plane, b.On) = (to, -1);
        }
        b.At.Y += Math.Clamp(_map.PlanesY[b.Plane] - b.At.Y, -8 * Dt, 8 * Dt);
        if (b.HookTo is { } hook)
        {
            Vector2 now = new(b.At.X, b.At.Z), to = hook - now;
            if (to.Length() <= HookMS * Dt)
                (b.At.X, b.At.Z, b.V, b.HookTo) = (hook.X, hook.Y, default, null);
            else
            {
                b.V = Vector2.Normalize(to) * HookMS;
                (b.At.X, b.At.Z) = (b.At.X + b.V.X * Dt, b.At.Z + b.V.Y * Dt);
            }
            b.On = -1;
            return;
        }
        if (!held && (pressed & Hook) != 0)
            b.HookTo = Ledge(b);
        if (b.On >= 0)
        {
            (float left, float right, Vector2 v) = Ends(b.On);
            b.V = new Vector2(stick * RunMS + v.X, v.Y);
            if (!held && (pressed & Jump) != 0)
                (b.On, b.V.Y, b.SecondDone) = (-1, UpMS, false);
            else if (b.At.X < left - 0.1f || b.At.X > right + 0.1f)
                (b.On, b.V.Y, b.SecondDone) = (-1, 0, false);
        }
        else
        {
            b.V.X += Math.Clamp(stick * AirMS - b.V.X, -AirAccel * Dt, AirAccel * Dt);
            if (!held && (pressed & Jump) != 0 && !b.SecondDone)
                (b.V.Y, b.SecondDone) = (SecondUpMS, true);
            b.V.Y -= Gravity * Dt;
        }
        Vector3 was = b.At;
        b.At.X = Stopped(b, b.At.X + b.V.X * Dt);
        if (b.On >= 0)
        {
            b.At.Z = Top(b.On, b.At.X);
            // From one thing onto the next that joins it.
            (float left, float right, _) = Ends(b.On);
            if (b.At.X < left || b.At.X > right)
                for (int p = 0; p < _map.Platforms.Length; p++)
                    if (p != b.On && _map.Platforms[p].Plane == b.Plane && Ends(p) is var e && b.At.X >= e.Left && b.At.X <= e.Right && MathF.Abs(Top(p, b.At.X) - b.At.Z) < 0.3f)
                        b.On = p;
        }
        else
        {
            b.At.Z += b.V.Y * Dt;
            for (int p = 0; p < _map.Platforms.Length; p++)
            {
                (float left, float right, _) = Ends(p);
                if (_map.Platforms[p].Plane != b.Plane || b.At.X < left - 0.1f || b.At.X > right + 0.1f)
                    continue;
                float top = Top(p, b.At.X);
                if (b.V.Y <= 0.01f && was.Z >= top - 0.12f && b.At.Z <= top)
                {
                    (b.On, b.At.Z, b.V.Y) = (p, top, 0);
                    break;
                }
                if (!_map.Platforms[p].OneWay && b.V.Y > 0 && was.Z + HeadM < top - 0.5f && b.At.Z + HeadM >= top - 0.5f)
                    b.V.Y = 0; // its head
            }
        }
        Touch(b);
        Hands(b, held);
        if (b.At.X is var x && (MathF.Abs(x - b.StillX) > 0.5f || !double.IsNaN(b.FinishedAt)))
            (b.StillX, b.StillSince) = (x, Now);
        b.LongestStill = Math.Max(b.LongestStill, Now - b.StillSince);
    }

    /// <summary>As far as a shut door lets it.</summary>
    private float Stopped(Body b, float x)
    {
        foreach ((uint id, Vector3 at, _) in Plan.Doors)
            if (!OpenedAt.ContainsKey(id) && _map.PlaneOf(at.Y) == b.Plane && b.At.Z < at.Z + 1.5f && b.At.Z + HeadM > at.Z - 1.5f)
            {
                if (b.At.X <= at.X - 0.45f && x > at.X - 0.5f)
                    return MathF.Max(b.At.X, at.X - 0.5f);
                if (b.At.X >= at.X + 0.45f && x < at.X + 0.5f)
                    return MathF.Min(b.At.X, at.X + 0.5f);
            }
        return x;
    }

    /// <summary>The nearest ledge a hook takes hold of.</summary>
    private Vector2? Ledge(Body b)
    {
        Vector2? best = null;
        float nearest = HookReach;
        for (int p = 0; p < _map.Platforms.Length; p++)
        {
            if (_map.Platforms[p].Plane != b.Plane || p == b.On)
                continue;
            (float left, float right, _) = Ends(p);
            float x = b.At.X < left ? left + 0.3f : b.At.X > right ? right - 0.3f : b.At.X, top = Top(p, x);
            float away = Vector2.Distance(new Vector2(x, top), new Vector2(b.At.X, b.At.Z));
            if (top - b.At.Z is > 0.2f and <= HookRise && away <= nearest)
                (best, nearest) = (new Vector2(x, top + 0.05f), away);
        }
        return best;
    }

    private void Touch(Body b)
    {
        for (int i = 0; i < Plan.Hazards.Count; i++)
        {
            (uint id, Vector3 at, Vector3 half, _, _, float warn) = Plan.Hazards[i];
            bool flame = Plan.Hazards[i].OffS > 0;
            if (_map.PlaneOf(at.Y) != b.Plane)
                continue;
            float off = MathF.Abs(b.At.X - at.X), reach = half.X + 0.25f;
            bool inIt = off < reach && b.At.Z < at.Z + half.Z && b.At.Z + HeadM > at.Z - half.Z;
            (bool on, bool warns, _) = Flame(i);
            if (flame && !inIt && b.Crossing != i && off < reach + 1.2f && double.IsNaN(b.WaitsSince))
                b.WaitsSince = Now;
            if (flame && inIt && b.Crossing != i)
                (b.Crossing, b.CrossedEarly, b.CrossedAfter) = (i, warns || on, double.IsNaN(b.WaitsSince) ? 0 : Now - b.WaitsSince);
            if (inIt && on)
            {
                if (flame)
                    b.Crossings.Add((i, b.Deaths, b.CrossedAfter, b.CrossedEarly, false));
                b.HazardDeaths++;
                Die(b, id);
                return;
            }
            if (b.Crossing == i && !inIt)
            {
                if (b.At.X > at.X)
                    b.Crossings.Add((i, b.Deaths, b.CrossedAfter, b.CrossedEarly, true));
                (b.Crossing, b.WaitsSince) = (-1, double.NaN);
            }
        }
        if (b.At.Z < -8)
        {
            b.Falls++;
            if (Trace)
                Console.WriteLine($"FALL slot {b.Slot} at {Now:F1} x {b.At.X:F1} plane {b.Plane}");
            Die(b, 0);
            return;
        }
        for (int i = b.Checkpoint + 1; i < Plan.Checkpoints.Count; i++)
            if (b.On >= 0 && b.At.X >= Plan.Checkpoints[i][0] - 0.5f && MathF.Abs(b.At.Z - Plan.Checkpoints[i][2]) < 1.5f)
                b.Checkpoint = i;
        foreach ((uint id, Vector3 at) in Plan.Prizes)
            if (_map.PlaneOf(at.Y) == b.Plane && Vector2.Distance(new Vector2(at.X, at.Z), new Vector2(b.At.X, b.At.Z + 0.5f)) < 0.9f && _taken.Add(id))
                b.Prizes++;
        if (double.IsNaN(b.FinishedAt) && b.On >= 0 && Vector3.Distance(b.At, Plan.Finish) < 1.5f)
            b.FinishedAt = Now;
    }

    private void Die(Body b, uint by)
    {
        b.Deaths++;
        (b.Alive, b.BackAt, b.V, b.HookTo, b.Drags) = (false, Now + 1.5, default, null, 0);
        _events.Add(new EventRecord { Kind = EventKind.Death, A = b.Entity, B = by });
    }

    private void Hands(Body b, bool held)
    {
        if (held || (b.Held & Grab) == 0)
        {
            b.Drags = 0;
            return;
        }
        for (int i = 0; i < _blocks.Length; i++)
        {
            float off = _blocks[i].X - b.At.X;
            if (b.Drags != Plan.Blocks[i].Entity && (MathF.Abs(off) - 0.5f > GrabM || _map.PlaneOf(_blocks[i].Y) != b.Plane || MathF.Abs(_blocks[i].Z - b.At.Z) > 1))
                continue;
            if (b.Drags == 0)
                BlockDrags++;
            b.Drags = Plan.Blocks[i].Entity;
            _blocks[i].X += b.V.X * Dt;
            return;
        }
        foreach (Body o in Bodies)
            if (o != b && o.Alive && o.Plane == b.Plane && Now >= o.GrabbedUntil && Now > o.FreeFrom + 3 && Vector2.Distance(new Vector2(o.At.X, o.At.Z), new Vector2(b.At.X, b.At.Z)) < GrabM)
            {
                (o.GrabbedUntil, o.FreeFrom) = (Now + 1, Now + 1);
                Grabs++;
                return;
            }
    }

    private void Doors()
    {
        foreach ((uint id, _, uint[] plates) in Plan.Doors)
            if (!OpenedAt.ContainsKey(id) && plates.All(Down))
                OpenedAt[id] = Now;

        bool Down(uint plate)
        {
            Vector3 at = Plan.Plates.First(p => p.Entity == plate).At;
            return Bodies.Any(b => b.Alive && b.On >= 0 && b.Plane == _map.PlaneOf(at.Y) && MathF.Abs(b.At.X - at.X) < 0.6f && MathF.Abs(b.At.Z - at.Z) < 0.3f)
                || _blocks.Any(k => _map.PlaneOf(k.Y) == _map.PlaneOf(at.Y) && MathF.Abs(k.X - at.X) < 0.6f);
        }
    }

    public string Summary()
    {
        System.Text.StringBuilder s = new();
        s.AppendLine($"{Plan.Name}: {Bodies.Count(b => !double.IsNaN(b.FinishedAt))}/{Bodies.Length} there after {Now:F1} s, {OpenedAt.Count}/{Plan.Doors.Count} doors open, {Grabs} pranks, {World.Stats.Faults} faults");
        s.AppendLine("  slot  finished s  deaths (flame, fall)  prizes  flames passed  longest still s  where");
        foreach (Body b in Bodies)
            s.AppendLine($"  {b.Slot,4}  {b.FinishedAt,10:F1}  {b.Deaths,6} ({b.HazardDeaths}, {b.Falls})  {b.Prizes,12}  {b.Crossings.Count(c => c.Lived),13}  {b.LongestStill,15:F1}  {b.At.X,5:F1}");
        return s.ToString();
    }

    public void Dispose() => World.Close();

    /// <summary><c>--platformer-arena</c>: the whole course with four bots (or <c>--agents</c>), timed and, with <c>--record</c>, recorded.</summary>
    public static int Demo(int bots, ulong seed, int matches, int seconds, string? record)
    {
        bool well = true;
        for (int m = 0; m < matches; m++)
            foreach (CoursePlan plan in new[] { CoursePlan.ThinSlice(), CoursePlan.Full() })
            {
                Stopwatch took = Stopwatch.StartNew();
                using Platformer25DArena arena = new(plan, plan.Name == "full" ? bots : Math.Min(2, bots), seed + (ulong)m, record);
                arena.Play(seconds);
                Console.Write($"seed {seed + (ulong)m}, " + arena.Summary());
                Console.WriteLine($"  brain and arena {took.Elapsed.TotalMilliseconds / Math.Max(1, arena._tick):F3} ms a tick{(arena.World.RecordingPath is { } path ? $", recorded to {path}" : "")}");
                if (arena.World.LastFault is { } fault)
                    Console.WriteLine("  FAULT " + fault);
                well &= arena.AllThere && arena.World.Stats.Faults == 0;
            }
        return well ? 0 : 1;
    }
}
