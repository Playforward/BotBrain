using System.Net;
using System.Net.Sockets;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>A brain that has fallen behind plays the newest OBSERVE there is and never loses anything else (BrainOptions.DropStaleObserve).</summary>
public sealed class LateFrameTests
{
    private const int Bots = 4;

    /// <summary>
    /// A body on a bare socket, so that a test says exactly what is waiting on it, and a server that can be held: its log
    /// line about a new list of objectives comes on the link's own thread, and does not return until <see cref="Go"/>.
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private readonly BrainServer _server;
        private readonly TcpClient _client = new() { NoDelay = true };
        private readonly ManualResetEventSlim _held = new(false), _go = new(false), _closed = new(false);
        private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
        public readonly FrameStream Frames;
        public readonly List<string> Log = [];
        public World? World;

        public Rig(bool drop)
        {
            GridMap map = MapGenerator.Generate(3, 96, buildings: false);
            MemoryMapStore maps = new();
            maps.Add(map);
            _server = new BrainServer(maps, new BrainOptions { Seed = 3, DropStaleObserve = drop });
            _server.Log += line =>
            {
                lock (Log)
                    Log.Add(line);
                if (!line.Contains(": objective 7 ", StringComparison.Ordinal))
                    return;
                _held.Set();
                _go.Wait(10_000);
            };
            _server.WorldClosed += w =>
            {
                World = w;
                _closed.Set();
            };
            _client.Connect(IPAddress.Loopback, _server.Start(IPAddress.Loopback, 0));
            _client.ReceiveTimeout = 10_000;
            Frames = new FrameStream(_client.GetStream());
            Frames.WriteJson(MessageType.Hello, new Manifest
            {
                Title = "late",
                TickHz = 30,
                Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint"] }],
                Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
                GoalKinds = [GoalKinds.InteractTarget],
                Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            });
            Frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = [.. Enumerable.Range(0, Bots).Select(s => new SeatInfo { Slot = s, Team = 0 })] });
            Observe(0);
            Assert.Equal(0u, NextAct()); // seated and playing
        }

        public void Observe(uint tick)
        {
            ObserveFrame o = new() { Tick = tick, TimeMs = tick * 1000 / 30, EntityCount = Bots, AgentCount = Bots };
            for (int i = 0; i < Bots; i++)
            {
                o.Entities[i] = new EntityRecord { Id = (uint)i + 1, Kind = EntityKind.Player, Flags = EntityFlags.Alive, X = 40 + 3 * i, Y = 40, Health = 254 };
                o.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)i + 1, AmmoInMag = 30, AmmoReserve = 90 };
            }
            byte[] buffer = new byte[4096];
            int n = o.Encode(ref buffer);
            Frames.Write(MessageType.Observe, buffer.AsSpan(0, n));
        }

        /// <summary>Hits on the first bot by its teammate: the world counts every one (<see cref="BrainStats.FriendlyHits"/>).</summary>
        public void Hit(int times = 1)
        {
            EventBatch batch = new();
            for (int i = 0; i < times; i++)
                batch.Add(new EventRecord { Kind = EventKind.Damage, A = 1, B = 2, X = 1, Value = 1 });
            byte[] buffer = new byte[4096];
            int n = batch.Encode(ref buffer);
            Frames.Write(MessageType.Event, buffer.AsSpan(0, n));
        }

        /// <summary>The server is at work on something from here until <see cref="Go"/>: what is written meanwhile waits for it.</summary>
        public void Hold()
        {
            Frames.WriteJson(MessageType.Objectives, new GoalsMessage { Goals = [new InteractTargetGoal { Id = 7, X = 48, Y = 48, Radius = 3, OwnerTeam = 1 }] });
            Assert.True(_held.Wait(10_000, _ct), "the server never took the objectives");
        }

        public void Go() => _go.Set();

        /// <summary>The tick of the next ACT; null once the link has closed.</summary>
        public uint? NextAct()
        {
            ActFrame act = new();
            try
            {
                while (Frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
                    if (type == MessageType.Act)
                    {
                        act.Decode(payload.Span);
                        return act.Tick;
                    }
            }
            catch (IOException e) when (e.InnerException is not SocketException { SocketErrorCode: SocketError.TimedOut })
            {
            }
            return null;
        }

        /// <summary>Says goodbye; every ACT that still came, and the world as it closed.</summary>
        public (List<uint> Acts, BrainStats Stats) Close(bool bye = true)
        {
            if (bye)
                Frames.Write(MessageType.Bye, []);
            List<uint> acts = [];
            while (NextAct() is { } tick)
                acts.Add(tick);
            Assert.True(_closed.Wait(10_000, _ct), "the world never closed");
            return (acts, World!.Stats);
        }

        public void Dispose()
        {
            _go.Set();
            Frames.Dispose();
            _client.Dispose();
            _server.Dispose();
        }
    }

    [Fact]
    public void Of_the_frames_that_wait_only_the_newest_is_played_and_no_event_is_lost()
    {
        using Rig rig = new(drop: true);
        rig.Hold();
        rig.Observe(1);
        rig.Observe(2);
        rig.Hit();
        rig.Observe(3);
        rig.Observe(4);
        rig.Observe(5);
        rig.Go();
        Assert.Equal(5u, rig.NextAct());
        (List<uint> acts, BrainStats stats) = rig.Close();
        Assert.Empty(acts);
        Assert.Equal((4L, 2, 1L), (stats.DroppedObserveFrames, stats.Ticks, stats.FriendlyHits));
        Assert.Contains("4 OBSERVE frames dropped", stats.Report(Bots, 30));
        Assert.Contains(rig.Log, l => l.Contains("falling behind, 4 late", StringComparison.Ordinal)); // said while the match is on
    }

    [Fact]
    public void Turned_off_every_frame_is_answered_in_turn()
    {
        using Rig rig = new(drop: false);
        rig.Hold();
        for (uint t = 1; t <= 5; t++)
            rig.Observe(t);
        rig.Go();
        for (uint t = 1; t <= 5; t++)
            Assert.Equal(t, rig.NextAct());
        (List<uint> acts, BrainStats stats) = rig.Close();
        Assert.Empty(acts);
        Assert.Equal((0L, 6), (stats.DroppedObserveFrames, stats.Ticks));
        Assert.DoesNotContain("OBSERVE frames dropped", stats.Report(Bots, 30));
    }

    [Fact]
    public void The_last_frame_before_a_goodbye_is_played()
    {
        using Rig rig = new(drop: true);
        rig.Hold();
        rig.Observe(1);
        rig.Observe(2);
        rig.Frames.Write(MessageType.Bye, []);
        rig.Observe(3); // never read
        rig.Go();
        (List<uint> acts, BrainStats stats) = rig.Close(bye: false);
        Assert.Equal([2u], acts);
        Assert.Equal((1L, 2), (stats.DroppedObserveFrames, stats.Ticks));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_thousand_frames_at_once_lose_no_event_and_never_hang(bool drop)
    {
        using Rig rig = new(drop);
        // As fast as the socket takes them, the answers read meanwhile, as a body does.
        Task body = Task.Run(() =>
        {
            for (uint t = 1; t <= 1000; t++)
            {
                rig.Observe(t);
                rig.Hit(1 + (int)(t % 3));
            }
            rig.Frames.Write(MessageType.Bye, []);
        }, TestContext.Current.CancellationToken);
        (List<uint> acts, BrainStats stats) = rig.Close(bye: false);
        await body;
        Assert.Equal(1000u, acts[^1]);
        Assert.Equal(acts.Order().Distinct(), acts);
        Assert.Equal(1000, acts.Count + stats.DroppedObserveFrames);
        Assert.Equal(1 + acts.Count, stats.Ticks);
        Assert.Equal(Enumerable.Range(1, 1000).Sum(t => 1 + t % 3), stats.FriendlyHits);
        Assert.True(drop || stats.DroppedObserveFrames == 0);
    }

    // ---- a brain that is steadily late: work done every so many ticks (World.Due, World.Beat) ----

    /// <summary>Of every so many frames only one is played, from the given one on, as when each tick takes longer than a frame.</summary>
    public static TheoryData<int, int> Late => new() { { 1, 0 }, { 2, 0 }, { 2, 1 }, { 3, 0 }, { 3, 1 }, { 3, 2 }, { 5, 2 }, { 8, 3 } };

    [Theory]
    [MemberData(nameof(Late))]
    public void Work_done_every_so_many_ticks_keeps_its_pace_when_frames_are_dropped(int one, int from)
    {
        GridMap map = MapGenerator.Generate(3, 96, buildings: false);
        World world = new(1, new Simulation(map, 3).BuildManifest(), map, new BrainOptions());
        ObserveFrame o = new();
        ActFrame act = new();
        const int ticks = 1200;
        (uint Every, uint Phase)[] beats = [.. new uint[] { 3, 6, 8, 15, 30 }.SelectMany(e => Enumerable.Range(0, (int)e).Select(p => (e, (uint)p)))];
        int[] times = new int[beats.Length];
        double[] covered = new double[beats.Length];
        for (uint t = 1; t <= ticks; t++)
        {
            if (t % one != from)
                continue;
            (o.Tick, o.TimeMs) = (t, t * 25); // whole milliseconds, so that no rounding hides a slip
            world.Tick(o, act);
            for (int i = 0; i < beats.Length; i++)
            {
                (uint every, uint phase) = beats[i];
                bool due = world.Ctx.Due(every, phase);
                if (one == 1)
                    Assert.Equal((t + phase) % every == 0, due);
                times[i] += due ? 1 : 0;
                covered[i] += due ? world.Ctx.Beat(every) : 0;
            }
        }
        for (int i = 0; i < beats.Length; i++)
        {
            double pace = Math.Max(beats[i].Every, one);
            Assert.InRange(times[i], ticks / pace - 1, ticks / pace + 1);
            Assert.InRange(covered[i], 0.025 * (ticks - 2 * pace), 0.025 * (ticks + 2 * pace));
        }
    }

    /// <summary>Whichever frames are dropped, every bot still sees, decides, moves and fights - at full fidelity and at reduced.</summary>
    [Theory]
    [InlineData(2, 0, true)]
    [InlineData(2, 1, true)]
    [InlineData(3, 0, true)]
    [InlineData(3, 1, true)]
    [InlineData(3, 2, true)]
    [InlineData(2, 1, false)]
    [InlineData(3, 1, false)]
    [InlineData(6, 1, false)]
    public void No_bot_stands_still_or_goes_blind_on_a_brain_that_is_steadily_late(int one, int from, bool full)
    {
        Simulation sim = new(MapGenerator.Generate(4, 128, buildings: true), 4);
        for (int i = 0; i < 24; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = new(1, sim.BuildManifest(), sim.Map, new BrainOptions { ForceFullFidelity = full, Seed = 4 });
        foreach (SeatInfo s in sim.BuildSeats().Slots)
            world.AddAgent(s.Slot, s.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame o = new();
        ActFrame act = new();
        EventBatch events = new();
        long alive = 0, idle = 0;
        HashSet<int> saw = [];
        for (int t = 1; t <= 60 * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(o);
            sim.FillEvents(events);
            world.OnEvents(events);
            if (t % one != from)
                continue;
            world.Tick(o, act);
            sim.ApplyAct(act);
            foreach (Agent a in world.Agents)
            {
                if (!a.Alive)
                    continue;
                alive++;
                idle += a.Goal == Goal.None ? 1 : 0;
                if (a.Perception.Tracks.Any(k => k.Awareness >= 1))
                    saw.Add(a.Slot);
            }
        }
        Assert.Equal(0, world.Stats.Faults);
        Assert.True(full ? world.Stats.ReducedAgentTicks == 0 : world.Stats.ReducedAgentTicks > world.Stats.FullAgentTicks);
        Assert.True(idle < 0.05 * alive, $"no goal {100.0 * idle / alive:F0}% of the time");
        Assert.All(sim.Players, p => Assert.True(p.Distance > 30, $"{p.Slot} went {p.Distance:F0} m in a minute"));
        for (int third = 0; third < 3; third++)
            Assert.True(saw.Count(s => s % 3 == third) >= 6, $"only {saw.Count(s => s % 3 == third)} of 8 bots ever noticed anyone (slots {third}, {third + 3}, ...)");
    }

    /// <summary>Looking ahead takes nothing out of turn, wherever the network cuts the bytes, and never waits for the rest of a frame.</summary>
    [Fact]
    public void Looking_ahead_keeps_every_frame_whole_and_in_order()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient a = new() { NoDelay = true };
        a.Connect((IPEndPoint)listener.LocalEndpoint);
        using TcpClient b = listener.AcceptTcpClient();
        using MemoryStream bytes = new();
        FrameStream write = new(bytes);
        Random random = new(5);
        List<(MessageType Type, byte[] Payload)> sent = [];
        for (int i = 0; i < 300; i++)
        {
            byte[] payload = new byte[random.Next(4) == 0 ? 0 : random.Next(1, i % 50 == 0 ? 200_000 : 900)];
            random.NextBytes(payload);
            sent.Add((i % 3 == 0 ? MessageType.Observe : MessageType.Event, payload));
            write.Write(sent[^1].Type, payload);
        }
        byte[] all = bytes.ToArray();
        using FrameStream read = new(b.GetStream());
        int at = 0, next = 0;
        while (next < sent.Count)
        {
            // Some more of it, then look, then read what must be whole by now.
            int n = Math.Min(all.Length - at, random.Next(1, 3000));
            a.GetStream().Write(all, at, n);
            at += n;
            int whole = 0;
            for (int end = 0; whole < sent.Count && (end += 5 + sent[whole].Payload.Length) <= at;)
                whole++;
            Assert.True(SpinWait.SpinUntil(() => read.HasQueued(MessageType.Observe, MessageType.Bye) == sent.Take(whole).Skip(next).Any(f => f.Type == MessageType.Observe), 5000), $"at byte {at}");
            while (next < whole && random.Next(5) != 0)
            {
                Assert.True(read.Read(out MessageType type, out ReadOnlyMemory<byte> payload));
                byte[] got = payload.ToArray();
                _ = read.HasQueued(MessageType.Observe, MessageType.Bye);
                Assert.True(payload.Span.SequenceEqual(got), "looking ahead spoilt the frame last read");
                Assert.Equal(sent[next].Type, type);
                Assert.True(sent[next].Payload.AsSpan().SequenceEqual(got), $"frame {next}");
                next++;
            }
        }
        a.Dispose();
        Assert.False(read.Read(out _, out _));
    }
}
