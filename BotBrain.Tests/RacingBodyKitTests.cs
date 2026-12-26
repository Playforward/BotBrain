using System.Net;
using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>What the kit gives a racing game's body: its manifest, its wheel and pedals, and a race from an exporter's file to the last car home.</summary>
public sealed class RacingBodyKitTests(ITestOutputHelper output)
{
    // ---- The manifest

    private static readonly DriveSpec Car = new() { TopSpeedMs = 58, ReverseSpeedMs = 8, AccelMs2 = 9, BrakeMs2 = 15, TurnRadiusM = 6, MaxYawDegS = 90, LengthM = 4.4f, WidthM = 1.9f, LateralMs2 = 13, DriftS = 0.2f };

    private static TrackPackage Oval(float half = 6) =>
        new() { Id = "oval", Closed = true, Samples = [.. TrackPipelineTests.Oval().Select(p => new TrackSample(p, half))] };

    private static RacingManifestBuilder Full => new()
    {
        Title = "racer", Track = Oval(), Car = Car, Cars = 6, PerTeam = 2, Handbrake = true, Boost = new BoostSpec(20), Recover = true,
    };

    [Fact]
    public void A_full_manifest_is_taken_whole()
    {
        using WireLink link = new(new GridMap("other", 8, 8, 1f, new byte[64], []));
        Manifest m = Full.Build();
        Welcome w = link.Hello(m);
        Assert.True(w.MapLoaded, string.Join("; ", w.Errors ?? []));
        Assert.Empty(w.Rejected);
        Assert.Contains("control_mode:car", w.Accepted);
        Assert.Contains("goal:course_race", w.Accepted);
        Assert.Equal([0, 1, 2], m.Teams.Ids);
        Assert.Equal(3, m.Teams.Hostile.Count);
    }

    [Fact]
    public void What_the_brain_could_not_drive_is_refused_before_it_is_sent()
    {
        Assert.Contains("top speed", Assert.Throws<ArgumentException>(() => (Full with { Car = new DriveSpec { TopSpeedMs = 0 } }).Build()).Message);
        Assert.Contains("the car 1.9 m", Assert.Throws<ArgumentException>(() => (Full with { Track = Oval(0.9f) }).Build()).Message);
        Assert.Contains("no good", Assert.Throws<ArgumentException>(() => (Full with { Track = new TrackPackage { Id = "a", Closed = true, Samples = [] } }).Build()).Message);
        Assert.Throws<ArgumentException>(() => (Full with { Cars = 0 }).Build());
    }

    // ---- The wheel and the pedals

    private const float Dt = 1f / 60;
    private const uint Handbrake = 4, Nitro = 8, Reset = 16;

    private static RacingControls Hold(RacingBodyMotor motor, ref RacingMotorState s, float x, float y, float v, float seconds, uint held = 0, bool mayDrive = true)
    {
        RacingControls c = default;
        for (float t = 0; t < seconds; t += Dt)
            c = motor.Step(ref s, x, y, held, v, Dt, mayDrive);
        return c;
    }

    [Fact]
    public void The_brake_pedal_brakes_and_then_backs_up()
    {
        RacingBodyMotor motor = new(Full.Build());
        RacingMotorState s = default;
        RacingControls c = motor.Step(ref s, 0, 1, 0, 0, Dt);
        Assert.Equal((1f, 0f, false), (c.Throttle, c.Brake, c.Reverse));
        c = motor.Step(ref s, 0, -1, 0, 20, Dt);
        Assert.Equal((0f, 1f, false), (c.Throttle, c.Brake, c.Reverse));
        c = motor.Step(ref s, 0, -1, 0, 0.3f, Dt);
        Assert.Equal((1f, 0f, true), (c.Throttle, c.Brake, c.Reverse));
        c = motor.Step(ref s, 0, -1, 0, 0.8f, Dt); // no flicker between the two about standing still
        Assert.True(c.Reverse);
        c = motor.Step(ref s, 0, 1, 0, -5, Dt); // rolling back: stop first
        Assert.Equal((0f, 1f, true), (c.Throttle, c.Brake, c.Reverse));
        c = motor.Step(ref s, 0, 1, 0, -0.2f, Dt);
        Assert.Equal((1f, 0f, false), (c.Throttle, c.Brake, c.Reverse));
    }

    [Fact]
    public void The_wheel_has_a_dead_zone_and_takes_its_time()
    {
        RacingBodyMotor motor = new(Full.Build(), new RacingMotorConfig { SteerDeadzone = 0.1f, SteerPerS = 6 });
        RacingMotorState s = default;
        Assert.Equal(0, Hold(motor, ref s, 0.09f, 0, 10, 1).Steering);
        Assert.Equal(6 * Dt, motor.Step(ref s, 1, 0, 0, 10, Dt).Steering, 1e-4f);
        Assert.Equal(1, Hold(motor, ref s, 1, 0, 10, 0.3f).Steering);
        Assert.Equal(0.5f, Hold(motor, ref s, 0.55f, 0, 10, 1).Steering, 1e-4f); // half the way that is left past the dead zone
        RacingBodyMotor left = new(Full.Build(), new RacingMotorConfig { SteerPerS = 0, SteerLeftPositive = true });
        Assert.Equal(-1, left.Step(ref s, 1, 0, 0, 10, Dt).Steering);
        Assert.Equal(0, left.Step(ref s, float.NaN, float.NaN, 0, 10, Dt).Throttle);
    }

    [Fact]
    public void The_buttons_are_the_ones_the_manifest_names()
    {
        RacingMotorState s = default;
        RacingBodyMotor motor = new(Full.Build());
        RacingControls c = motor.Step(ref s, new ActRecord { Axis0 = 32767, Axis1 = 32767, Held = Nitro }, 10, Dt);
        Assert.Equal((1f, false, true, false), (c.Throttle, c.Handbrake, c.Boost, c.StuckRecover));
        Assert.True(motor.Step(ref s, 0, 1, Handbrake, 10, Dt).Handbrake);
        Assert.True(motor.Step(ref s, 0, 1, Reset, 10, Dt).StuckRecover);
        Assert.False(motor.Step(ref s, 0, 1, Reset, 10, Dt).StuckRecover); // once for each push
        // A car with neither handbrake nor a way back: bit 2 is its boost.
        motor = new(new RacingManifestBuilder { Title = "plain", Track = Oval(), Car = Car, Boost = new BoostSpec(20) }.Build());
        c = motor.Step(ref s, 0, 1, Handbrake, 10, Dt);
        Assert.Equal((false, true), (c.Handbrake, c.Boost));
    }

    [Fact]
    public void Held_against_a_wall_it_backs_out_and_in_the_end_asks_to_be_put_back()
    {
        RacingBodyMotor motor = new(Full.Build());
        RacingMotorState s = default;
        Assert.False(Hold(motor, ref s, 0.5f, 1, 0, 20, mayDrive: false).Reverse); // held on the grid it is not stuck
        Assert.False(Hold(motor, ref s, 0.5f, 1, 0, 2.9f).Reverse);
        RacingControls c = Hold(motor, ref s, 0.5f, 1, 0, 0.5f);
        Assert.True(c is { Reverse: true, Throttle: 1, Steering: < 0 });
        c = Hold(motor, ref s, 0.5f, 1, 10, 1.5f);
        Assert.True(c is { Reverse: false, Throttle: > 0.9f, Steering: > 0 });
        int asked = 0;
        for (float t = 0; t < 14; t += Dt)
            asked += motor.Step(ref s, 0.5f, 1, 0, 0, Dt).StuckRecover ? 1 : 0;
        Assert.Equal(1, asked); // after two tries that came to nothing
        motor = new(Full.Build(), new RacingMotorConfig { PinnedS = 0 });
        Assert.False(Hold(motor, ref s, 0.5f, 1, 0, 20).Reverse);
    }

    [Fact]
    public void It_allocates_nothing()
    {
        RacingBodyMotor motor = new(Full.Build());
        RacingMotorState s = default;
        Hold(motor, ref s, 0.3f, 1, 0, 10);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Hold(motor, ref s, 0.3f, 1, 0, 60);
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    // ---- From an exporter's file to the last car home

    /// <summary>A circuit as a game's exporter might write it: a point about every 40 m, none of it smooth.</summary>
    private static string Circuit()
    {
        float[] xyz = [0, 0, 0, 40, 0, 0, 80, 0, 0, 120, 0, 0, 160, 0, 0, 200, 0, 1, 240, 0, 1, 280, 0, 2, 320, 0, 2, 360, 3, 3, 400, 14, 4, 436, 34, 5, 462, 64, 5, 474, 100, 6, 468, 138, 6,
            446, 168, 6, 412, 186, 6, 374, 190, 5, 336, 184, 4, 300, 172, 4, 262, 170, 3, 226, 182, 3, 190, 194, 2, 150, 196, 1, 110, 196, 0, 70, 196, 0, 30, 194, 0, -8, 184, 0, -40, 162, 0,
            -58, 128, 0, -62, 90, 0, -56, 52, 0, -36, 18, 0];
        IEnumerable<string> samples = xyz.Chunk(3).Select(p => FormattableString.Invariant($$"""{ "x": {{p[0]}}, "y": {{p[1]}}, "z": {{p[2]}}, "widthLeft": 7, "widthRight": 5, "surface": "asphalt" }"""));
        return $$"""{ "id": "sample_circuit", "closed": true, "samples": [ {{string.Join(",\n", samples)}} ] }""";
    }

    /// <summary>The road from the tool, by way of a file and the store: what a body does when it starts.</summary>
    private static TrackPackage FromTheTool()
    {
        string folder = Directory.CreateTempSubdirectory("bb-race-").FullName;
        try
        {
            string given = Path.Combine(folder, "circuit.json"), into = Path.Combine(folder, "tracks");
            File.WriteAllText(given, Circuit());
            StringWriter said = new();
            Assert.Equal(0, TrackCommand.Run(["track", given, into, "--resample", "4"], said, said));
            TrackPackage newest = MapPackageResolver.LoadTrack(into, "sample_circuit")!;
            Assert.Null(MapPackageResolver.LoadTrack(into, "sample"));
            return new DirectoryMapStore(into).FindTrack("sample_circuit", newest.Hash())!;
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>The least a racing game's body can be: cars that go where their wheel and pedals send them, and a count of the checkpoints.</summary>
    private sealed class FakeGame
    {
        public sealed class Racer
        {
            public Vector2 At, V;
            public float Yaw, TurnS;
            public int Near, Passed, PutBack;
            public double LapFrom, OffS;
            public readonly List<double> LapS = [];
            public RacingMotorState Motor;
        }

        public readonly RacingManifestBuilder Setup;
        public readonly Manifest Manifest;
        public readonly Racer[] Cars;
        public readonly ObserveFrame Seen = new();
        public readonly EventBatch Events = new();
        public double Now { get; private set; }
        public bool Green { get; private set; }
        private readonly RacingBodyMotor _motor;
        private readonly SplineTrackMap _road;
        private readonly List<float[]> _gates;
        private uint _tick;

        public FakeGame(RacingManifestBuilder setup)
        {
            (Setup, Manifest, _road, _gates) = (setup, setup.Build(), setup.Track.Map, setup.Track.Gates());
            _motor = new RacingBodyMotor(Manifest);
            Cars = [.. Enumerable.Range(0, setup.Cars).Select(i =>
            {
                Racer c = new() { Near = _road.Middle.Length - 4 - 4 * i };
                Put(c, i % 2 == 0 ? 0.4f : -0.4f);
                return c;
            })];
        }

        public bool AllHome => Cars.All(c => c.LapS.Count == Setup.Laps);
        private static Vector2 Flat(Vector3 v) => new(v.X, v.Y);
        private int Wrap(int i) => (i + _road.Middle.Length) % _road.Middle.Length;
        private Vector2 Way(int i) => Vector2.Normalize(Flat(_road.Middle[Wrap(i + 1)] - _road.Middle[Wrap(i - 1)]));

        private void Put(Racer c, float off)
        {
            Vector2 way = Way(c.Near);
            (c.At, c.V, c.Yaw) = (Flat(_road.Middle[c.Near]) + new Vector2(-way.Y, way.X) * off * _road.Half[c.Near], default, MathF.Atan2(way.Y, way.X));
        }

        /// <summary>What the game would put in OBSERVE.</summary>
        public ObserveFrame Look(double lights = 2)
        {
            _tick++;
            Now = _tick * (double)Dt;
            Green |= Now >= lights;
            (Seen.Tick, Seen.TimeMs, Seen.EntityCount, Seen.AgentCount) = (_tick, (uint)(Now * 1000), 0, 0);
            for (int i = 0; i < Cars.Length; i++)
            {
                Racer c = Cars[i];
                Seen.Entities[Seen.EntityCount++] = new EntityRecord
                {
                    Id = (uint)(100 + i), Kind = EntityKind.Vehicle, Team = (byte)Setup.TeamOf(i), Flags = EntityFlags.Alive, Health = 255,
                    X = c.At.X, Y = c.At.Y, Z = _road.Middle[c.Near].Z, Vx = c.V.X, Vy = c.V.Y, Yaw = c.Yaw,
                };
                Seen.Agents[Seen.AgentCount++] = new AgentRecord { Slot = (ushort)i, Entity = (uint)(100 + i), ControlMode = (ControlMode)RacingManifestBuilder.Mode };
            }
            return Seen;
        }

        public void Move(int i, in ActRecord act)
        {
            Racer c = Cars[i];
            DriveSpec can = Setup.Car;
            Vector2 nose = new(MathF.Cos(c.Yaw), MathF.Sin(c.Yaw)), left = new(-nose.Y, nose.X);
            float v = Vector2.Dot(c.V, nose), side = Vector2.Dot(c.V, left);
            RacingControls told = _motor.Step(ref c.Motor, act, v, Dt, Green);
            if (!Green)
                return;
            if (told.StuckRecover)
            {
                c.PutBack++;
                Put(c, 0);
                return;
            }
            float off = Vector2.Distance(c.At, Flat(_road.Middle[c.Near])), half = _road.Half[c.Near], grip = can.LateralMs2!.Value * (off > half ? 0.5f : 1);
            float push = told.Reverse ? (v > -can.ReverseSpeedMs ? -0.5f * can.AccelMs2 * told.Throttle : 0) : can.AccelMs2 * told.Throttle * (1 - v * v / (can.TopSpeedMs * can.TopSpeedMs));
            push -= MathF.Sign(v) * MathF.Min(MathF.Abs(v) / Dt, can.BrakeMs2 * told.Brake + 0.2f + (off > half ? 4 : 0));
            float turn = MathF.Min(MathF.Min(MathF.Abs(v) / can.TurnRadiusM, can.MaxYawDegS * MathF.PI / 180), 1.1f * grip / MathF.Max(1, MathF.Abs(v)));
            c.TurnS += (-told.Steering * turn * MathF.Sign(v) - c.TurnS) * 0.2f;
            c.Yaw += c.TurnS * Dt;
            c.V += nose * push * Dt - left * Math.Clamp(side / 0.2f, -grip, grip) * Dt;
            c.At += c.V * Dt;
            for (int k = -6, from = c.Near; k <= 6; k++)
                if (Vector2.DistanceSquared(Flat(_road.Middle[Wrap(from + k)]), c.At) < Vector2.DistanceSquared(Flat(_road.Middle[c.Near]), c.At))
                    c.Near = Wrap(from + k);
            Vector2 out_ = c.At - Flat(_road.Middle[c.Near]);
            if (out_.Length() > half + 5) // a wall
            {
                out_ = Vector2.Normalize(out_);
                c.At = Flat(_road.Middle[c.Near]) + out_ * (half + 5);
                c.V -= out_ * MathF.Max(0, Vector2.Dot(c.V, out_));
            }
            c.OffS += off > half ? Dt : 0;
            if (c.LapS.Count == Setup.Laps)
                return;
            float[] gate = _gates[c.Passed % _gates.Count];
            Vector2 to = new Vector2(gate[0], gate[1]) - c.At;
            if (to.Length() > gate[3] + 2 || Vector2.Dot(to, Way(c.Near)) > 0)
                return;
            c.Passed++;
            Events.Add(new EventRecord { Kind = EventKind.Checkpoint, A = (uint)(100 + i), B = (uint)c.Passed, C = RacingManifestBuilder.RaceId, Value = (float)(Now - c.LapFrom) });
            if (c.Passed % _gates.Count != 0)
                return;
            c.LapS.Add(Now - c.LapFrom);
            c.LapFrom = Now;
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void From_an_exporters_file_to_the_last_car_home(ulong seed)
    {
        FakeGame game = new(new RacingManifestBuilder { Title = "fake_racer", Track = FromTheTool(), Car = Car, Cars = 8, Laps = 2, Recover = true });
        World brain = new(1, game.Manifest, new BrainOptions { Seed = seed, ForceFullFidelity = true });
        for (int i = 0; i < game.Cars.Length; i++)
            brain.AddAgent(i, game.Setup.TeamOf(i));
        brain.SetGoals(game.Setup.Race(locked: true));
        ActFrame act = new();
        bool green = false;
        while (game.Now < 180 && !game.AllHome)
        {
            ObserveFrame seen = game.Look();
            if (game.Green != green)
                brain.SetGoals(game.Setup.Race(locked: !(green = game.Green)));
            if (game.Events.Count > 0)
                brain.OnEvents(game.Events);
            game.Events.Count = 0;
            (act.Count, act.CommandCount) = (0, 0);
            brain.Tick(seen, act);
            Assert.Equal(game.Cars.Length, act.Count);
            foreach (ActRecord r in act.Records.AsSpan(0, act.Count))
                game.Move(r.Slot, r);
        }
        foreach (FakeGame.Racer c in game.Cars)
            output.WriteLine($"laps {string.Join(" ", c.LapS.Select(l => l.ToString("0.00")))} off the road {c.OffS:0.0} s, put back {c.PutBack}");
        Assert.True(game.AllHome, $"{game.Cars.Count(c => c.LapS.Count == 2)} of {game.Cars.Length} home");
        Assert.Equal(0, brain.Stats.Faults);
        Assert.All(game.Cars, c => Assert.True(c.OffS < 5 && c.PutBack <= 1));
        double[] laps = [.. game.Cars.Select(c => c.LapS[1]).Order()];
        // People are neither all alike nor worlds apart.
        Assert.InRange(laps[^1] / laps[0], 1.01, 1.35);
        Assert.True(laps.Select(l => Math.Round(l, 1)).Distinct().Count() >= 5, string.Join(" ", laps));
    }

    /// <summary>The same body over the link a real one has: the client, its latest controls, the motor.</summary>
    [Fact]
    public void The_same_body_drives_over_a_real_link()
    {
        FakeGame game = new(new RacingManifestBuilder { Title = "fake_racer", Track = FromTheTool(), Car = Car, Cars = 4, Laps = 1, Recover = true });
        using BrainServer server = new(new MemoryMapStore(), new BrainOptions { Seed = 7, ForceFullFidelity = true });
        using AttachClient client = new() { StaleControlMs = 5000 };
        Welcome welcome = client.Connect("127.0.0.1", server.Start(IPAddress.Loopback, 0), game.Manifest);
        Assert.True(welcome.MapLoaded);
        client.SendSeats(new SeatsMessage { Slots = [.. game.Cars.Select((_, i) => new SeatInfo { Slot = i, Team = game.Setup.TeamOf(i) })] });
        client.SendObjectives(game.Setup.Race(locked: true));
        Assert.True(client.WaitForSeats(4));
        byte[] scratch = [];
        bool green = false;
        for (int t = 0; t < 90 * 60 && !game.AllHome; t++)
        {
            ObserveFrame seen = game.Look(1);
            if (game.Green != green)
                client.SendObjectives(game.Setup.Race(locked: !(green = game.Green)));
            client.PrepareActWait();
            client.SendObserve(seen, ref scratch);
            Assert.True(client.WaitForActTick(seen.Tick));
            for (int i = 0; i < game.Cars.Length; i++)
            {
                SlotControl c = client.GetControlOrNeutral((ushort)i, Environment.TickCount64);
                game.Move(i, new ActRecord { Slot = (ushort)i, Axis0 = (short)(c.MoveX * 32767), Axis1 = (short)(c.MoveY * 32767), Held = c.Held });
            }
        }
        Assert.True(game.AllHome);
    }
}
