using System.Net;
using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>
/// What a tick of 256 bots leaves for the garbage collector, and that no table of the brain's grows for ever (V2-G). Counted, never
/// timed: bytes are the same on a busy machine. If the first one fails, something new allocates in the tick: find it, do not raise the number.
/// </summary>
public sealed class ScalePerfTests(ITestOutputHelper output)
{
    private const int Hz = 30, Bots = 256, Warm = 20 * Hz, Ticks = 150;

    /// <summary>The brain from before V2-G left 174,000 bytes a tick in this very match, this one about 7,000. A quarter of the old was asked for.</summary>
    private const double TargetBytesPerTick = 20_000;

    /// <summary>480 by 280 m with buildings standing about on it, on a navigation mesh.</summary>
    private static readonly GridMap Arena = MakeArena();

    private static GridMap MakeArena()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int at = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([at, at + 1, at + 2, at, at + 2, at + 3]);
        }
        for (int x = 0; x < 480; x += 10)
            for (int y = 0; y < 280; y += 10)
            {
                if (x is < 60 or >= 420 || x / 10 % 4 != 0 || y / 10 % 3 == 0)
                {
                    Quad(new(x, y, 0), new(x + 10, y, 0), new(x + 10, y + 10, 0), new(x, y + 10, 0));
                    continue;
                }
                // A block of 5 m, nothing to walk on inside.
                Quad(new(x, y, 0), new(x + 10, y, 0), new(x + 10, y, 5), new(x, y, 5));
                Quad(new(x, y + 10, 0), new(x + 10, y + 10, 0), new(x + 10, y + 10, 5), new(x, y + 10, 5));
                Quad(new(x, y, 0), new(x, y + 10, 0), new(x, y + 10, 5), new(x, y, 5));
                Quad(new(x + 10, y, 0), new(x + 10, y + 10, 0), new(x + 10, y + 10, 5), new(x + 10, y, 5));
            }
        TriangleMesh mesh = new([.. v], [.. t]);
        List<MapSeed> spawns = [.. Enumerable.Range(0, 6).SelectMany(i => new[] { new MapSeed(new(20, 30 + 40 * i, 0.5f), 0, i), new MapSeed(new(460, 30 + 40 * i, 0.5f), 1, i) })];
        return MeshMapBuilder.Build("scale", mesh, spawns, new MeshMapOptions { CellSize = 2f }, out _).WithNav(NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _));
    }

    private static Manifest Game() => new()
    {
        Title = "scale", Build = "1", TickHz = Hz, LookOutput = "stick",
        Space = new SpaceSpec { Map = new MapRef { Id = Arena.Id, Hash = Arena.Hash() } },
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]], SquadSize = 8 },
        GoalKinds = [GoalKinds.InteractTarget],
        KitCatalog =
        [
            new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit(),
        ],
        Controls =
        [
            new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "crouch", "prone", "aim", "interact"],
                Look = new LookSpec(), Move = new MoveSpec { WalkMS = 4.2f, SprintMS = 6.5f, CrouchMS = 2f },
            },
        ],
    };

    /// <summary>256 bots who walk and turn as their sticks say, some of whom die and come back, four objectives that change hands, and things thrown about.</summary>
    private sealed class Match : IDisposable
    {
        public readonly World World;
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "scale-" + Guid.NewGuid().ToString("N"));
        private readonly LiveInspector _inspector = new(IPAddress.Loopback, 0, 5);
        private readonly EntityRecord[] _bodies = new EntityRecord[Bots];
        private readonly double[] _backAt = new double[Bots];
        private readonly ObserveFrame _seen = new() { Entities = new EntityRecord[Bots + 8] };
        private readonly ActFrame _act = new();
        private readonly EventBatch _events = new();
        private readonly GoalsMessage _goals;
        private uint _tick, _thrown = 100_000;
        /// <summary>What the tick itself allocated so far.</summary>
        public long Bytes;

        public Match(ulong seed, bool recorded = true)
        {
            BrainOptions options = new() { Seed = seed, ForceFullFidelity = true };
            if (recorded)
                (options.RecordDirectory, options.Live) = (_folder, _inspector.Open(1, "scale", "1", Arena.Id));
            World = new World(1, Game(), Arena, options);
            for (int i = 0; i < Bots; i++)
            {
                World.AddAgent(i, (byte)(i & 1));
                Up(i);
            }
            _goals = new GoalsMessage
            {
                Goals = [.. Enumerable.Range(0, 4).Select(i => new InteractTargetGoal { Id = i, X = 145 + 60 * i, Y = i % 2 == 0 ? 75 : 195, Z = 0, Radius = 3, OwnerTeam = i / 2, Progress = 1 })],
            };
            World.SetGoals(_goals);
        }

        private void Up(int i) => _bodies[i] = new EntityRecord
        {
            Id = (uint)i + 1, Kind = EntityKind.Player, Team = (byte)(i & 1), Flags = EntityFlags.Alive, Health = 254, HeldItem = 1,
            X = (i & 1) == 0 ? 8 + 4 * (i / 2 % 10) : 472 - 4 * (i / 2 % 10), Y = 20 + 18 * (i / 20), Yaw = (i & 1) == 0 ? 0 : MathF.PI,
        };

        public void Play(int ticks)
        {
            for (int n = 0; n < ticks; n++)
            {
                _tick++;
                (_seen.Tick, _seen.TimeMs, _seen.EntityCount, _seen.AgentCount) = (_tick, _tick * 1000 / Hz, Bots + 4, Bots);
                for (int i = 0; i < Bots; i++)
                {
                    if (_backAt[i] > 0 && _tick >= _backAt[i])
                    {
                        _backAt[i] = 0;
                        Up(i);
                    }
                    _seen.Entities[i] = _bodies[i];
                    _seen.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)i + 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
                }
                // Four things in the air, new ones every second.
                for (int i = 0; i < 4; i++)
                    _seen.Entities[Bots + i] = new EntityRecord { Id = _thrown + _tick / Hz * 4 + (uint)i, Kind = EntityKind.Projectile, X = 200 + 20 * i, Y = 140, Z = 2 };
                _events.Count = 0;
                if (_tick % 6 == 0)
                {
                    int victim = (int)(_tick / 6 * 37 % Bots), by = (victim + 1) % Bots;
                    if (_backAt[victim] == 0)
                    {
                        _events.Add(new EventRecord { Kind = EventKind.Damage, A = (uint)victim + 1, B = (uint)by + 1, X = 1, Value = 254 });
                        _events.Add(new EventRecord { Kind = EventKind.Death, A = (uint)victim + 1, B = (uint)by + 1, C = 1 });
                        (_bodies[victim].Flags, _bodies[victim].Health) = (0, 0);
                        _seen.Entities[victim] = _bodies[victim];
                        _backAt[victim] = _tick + 4 * Hz;
                    }
                }
                World.OnEvents(_events);
                (_act.Count, _act.CommandCount) = (0, 0);
                long before = GC.GetAllocatedBytesForCurrentThread();
                World.Tick(_seen, _act);
                Bytes += GC.GetAllocatedBytesForCurrentThread() - before;
                for (int i = 0; i < _act.Count; i++)
                    Move(_act.Records[i]);
            }
        }

        private void Move(ActRecord act)
        {
            ref EntityRecord b = ref _bodies[act.Slot];
            if ((b.Flags & EntityFlags.Alive) == 0)
                return;
            float right = act.Axis0 / 32767f, ahead = act.Axis1 / 32767f, look = act.Axis2 / 32767f;
            b.Yaw = MathF.IEEERemainder(b.Yaw - MathF.CopySign(look * look, look) * 220f * MathF.PI / 180f / Hz, MathF.Tau);
            Vector2 f = new(MathF.Cos(b.Yaw), MathF.Sin(b.Yaw)), v = (f * ahead + new Vector2(f.Y, -f.X) * right) * ((act.Held & 2) != 0 ? 6.5f : 4.2f);
            Vector3 at = new(b.X, b.Y, 0), to = at + new Vector3(v / Hz, 0);
            if (!Arena.Standable(to, null))
                to = Arena.Standable(new Vector3(to.X, at.Y, 0), null) ? new Vector3(to.X, at.Y, 0) : Arena.Standable(new Vector3(at.X, to.Y, 0), null) ? new Vector3(at.X, to.Y, 0) : at;
            (b.Vx, b.Vy) = ((to.X - b.X) * Hz, (to.Y - b.Y) * Hz);
            (b.X, b.Y) = (to.X, to.Y);
        }

        public void Dispose()
        {
            World.Close();
            _inspector.Dispose();
            if (Directory.Exists(_folder))
                Directory.Delete(_folder, true);
        }
    }

    /// <summary>Recorded, streamed and thinking at full: what 256 bots leave behind a tick once everything is warm.</summary>
    [Fact]
    public void A_tick_of_256_bots_leaves_little_for_the_garbage_collector()
    {
        using Match match = new(1);
        match.Play(Warm);
        Assert.Equal(0, match.World.Stats.Faults);
        match.Bytes = 0;
        match.Play(Ticks);
        double bytes = (double)match.Bytes / Ticks;
        output.WriteLine($"{bytes:F0} bytes a tick");
        Assert.True(bytes <= TargetBytesPerTick, $"{bytes:F0} bytes a tick, at most {TargetBytesPerTick:F0} wanted");
    }

    /// <summary>Two minutes and a half of everybody walking, fighting, dying and throwing: what the brain keeps stays as big as the level and the sides are.</summary>
    [Fact]
    public void No_table_grows_for_ever()
    {
        using Match match = new(2, recorded: false);
        World w = match.World;
        match.Play(30 * Hz);
        (int squares, int views) = w.Shooter.FlowTableSizes;
        match.Play(120 * Hz);
        Assert.Equal(0, w.Stats.Faults);
        Assert.InRange(w.Ctx.EntityCount, Bots, Bots + 400); // things thrown are forgotten a while after they are gone: 600 came and went
        Assert.Equal(w.Ctx.EntityCount, w.Ctx.EntityStore.Index.Count);
        Assert.InRange(w.Ctx.Contacts.Count, 0, 2 * 48);
        Assert.All(w.Agents, a => Assert.InRange(a.Knows.Beliefs.Count, 0, BeliefRing.Slots));
        Assert.All(w.Agents, a => Assert.InRange(a.Knows.Spots.Count, 0, MemoryRing.Slots));
        int level = (int)(480 / 8 + 2) * (280 / 8 + 2); // squares of 8 m, one floor
        output.WriteLine($"entities {w.Ctx.EntityCount}, contacts {w.Ctx.Contacts.Count}, walked {w.Nav.WalkedSquares}, flow {squares} -> {w.Shooter.FlowTableSizes.Squares}, views {views} -> {w.Shooter.FlowTableSizes.Views}, ways {w.Stats.OwnWays}");
        Assert.True(w.Stats.OwnWays > 50, $"only {w.Stats.OwnWays} walked a way of their own: nothing was tried");
        Assert.InRange(w.Nav.WalkedSquares, 1, 2 * level);
        Assert.InRange(w.Shooter.FlowTableSizes.Squares, 1, 2 * level);
        Assert.InRange(w.Shooter.FlowTableSizes.Views, 1, 2 * level * 8);
    }

    [Fact]
    public void What_a_player_believes_and_remembers_costs_no_memory()
    {
        using Match match = new(3, recorded: false);
        match.Play(2);
        MindSystem mind = match.World.Mind;
        Agent[] agents = [.. match.World.Agents]; // gone through without an enumerator of its own
        void Live(int times)
        {
            for (int n = 0; n < times; n++)
                foreach (Agent a in agents)
                {
                    Vector3 at = new((n * 37 + a.Slot * 11) % 480, (n * 53 + a.Slot * 7) % 280, 0);
                    mind.Learn(a, at, 1f, BeliefSource.Callout);
                    mind.RememberSpot(a, at, n % 2 == 0 ? 1f : -1f, n % 2, 1 - n % 2);
                    mind.DangerAt(a, new Vector2(at.X, at.Y));
                    mind.ValenceAt(a, at);
                }
        }
        Live(3);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Live(20);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.All(match.World.Agents, a => Assert.Equal((BeliefRing.Slots, MemoryRing.Slots), (a.Knows.Beliefs.Count, a.Knows.Spots.Count)));
    }

    /// <summary>The flat table counts as the dictionary it took the place of did, to the last bit, and forgets what no longer counts.</summary>
    [Fact]
    public void Walked_ground_counts_as_before_and_is_forgotten()
    {
        const float fade = 40f;
        WalkedCells cells = new();
        Dictionary<(byte, int, int), (float Count, double At)> old = [];
        Random r = new(5);
        double now = 0;
        for (int n = 0; n < 200_000; n++)
        {
            now += 0.01;
            // Everybody drifts over ever new ground, below nought too.
            (byte team, int x, int y) = ((byte)r.Next(2), (int)(now / 4) - 200 + r.Next(40), r.Next(-20, 20));
            cells.Walked(team, x, y, now, fade);
            old[(team, x, y)] = ((old.TryGetValue((team, x, y), out var c) ? c.Count * MathF.Exp(-(float)(now - c.At) / fade) : 0f) + 1f, now);
        }
        for (byte team = 0; team < 2; team++)
        {
            WalkedNow copy = WalkedNow.Rent(team);
            cells.CopyTo(copy, team, now, fade);
            foreach (((byte t, int x, int y), (float count, double at)) in old)
                if (t == team)
                    Assert.Equal(now - at < 3 * fade ? count * MathF.Exp(-(float)(now - at) / fade) : 0f, copy.At(x, y));
            Assert.Equal(0f, copy.At(9999, 9999));
            copy.GiveBack();
        }
        Assert.True(old.Count > 30_000, $"{old.Count}");
        Assert.InRange(cells.Capacity, 1024, 65_536); // 45,000 squares were walked, some 28,000 of them lately enough to count
    }

    /// <summary>The faster look says what the old one says, whichever way the line runs.</summary>
    [Fact]
    public void A_line_of_sight_is_the_same_yes_or_no_as_the_meshs()
    {
        Random r = new(11);
        float Any(float least, float most) => least + (most - least) * r.NextSingle();
        // The arena, and a heap of loose triangles of every size.
        Vector3[] v = [.. Enumerable.Range(0, 9000).Select(i => new Vector3(Any(0, 100), Any(0, 100), Any(0, 20)))];
        for (int i = 0; i < v.Length; i += 3)
            for (int k = 1; k < 3; k++)
                v[i + k] = v[i] + new Vector3(Any(-4, 4), Any(-4, 4), Any(-3, 3)) * (i % 5 == 0 ? 0.1f : 1f);
        TriangleMesh heap = new(v, [.. Enumerable.Range(0, v.Length)]);
        foreach (TriangleMesh mesh in (TriangleMesh[])[Arena.Mesh!, heap])
        {
            SightLines sight = SightLines.Of(mesh);
            int clear = 0;
            const int lines = 60_000;
            for (int i = 0; i < lines; i++)
            {
                Vector3 a = new(Any(mesh.Min.X - 5, mesh.Max.X + 5), Any(mesh.Min.Y - 5, mesh.Max.Y + 5), Any(mesh.Min.Z, mesh.Max.Z + 2));
                Vector3 way = new(Any(-1, 1), Any(-1, 1), i % 3 == 0 ? 0 : Any(-0.2f, 0.2f));
                Vector3 b = (i % 50) switch
                {
                    0 => a, 1 => a + new Vector3(Any(-30, 30), 0, 0), 2 => a + new Vector3(0, Any(-30, 30), 0), 3 => a + new Vector3(0, 0, Any(-20, 20)),
                    _ => a + way * Any(0, 60),
                };
                bool was = mesh.LineOfSight(a, b);
                clear += was ? 1 : 0;
                Assert.True(was == sight.Clear(a, b), $"{a} to {b}: {was} by the mesh");
            }
            Assert.InRange(clear, lines / 20, lines * 19 / 20); // it was a test
        }
    }

    [Fact]
    public void The_live_window_gives_its_blocks_back_whole_and_costs_the_collector_nothing()
    {
        RecentBlocks recent = new();
        Queue<byte[]> old = new();
        Random r = new(3);
        byte[] block = new byte[5_000_000];
        long steady = 0;
        for (int n = 0; n < 6000; n++)
        {
            int length = n % 997 == 0 && n < 2000 ? 5_000_000 : r.Next(1, 40_000); // now and then one longer than a page
            r.NextBytes(block.AsSpan(0, length));
            byte[] copy = block.AsSpan(0, length).ToArray();
            long before = GC.GetAllocatedBytesForCurrentThread();
            recent.Add(n, block.AsSpan(0, length));
            long spent = GC.GetAllocatedBytesForCurrentThread() - before;
            while (recent.OldestAt < n - 300)
            {
                before = GC.GetAllocatedBytesForCurrentThread();
                byte kind = recent.OldestKind;
                ReadOnlySpan<byte> oldest = recent.Oldest;
                spent += GC.GetAllocatedBytesForCurrentThread() - before;
                byte[] was = old.Dequeue();
                Assert.True(was[0] == kind && oldest.SequenceEqual(was), $"block {n - 300}");
                before = GC.GetAllocatedBytesForCurrentThread();
                recent.DropOldest();
                spent += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            steady += n >= 3000 ? spent : 0;
            old.Enqueue(copy);
        }
        byte[] all = new byte[recent.Bytes];
        recent.CopyTo(all);
        Assert.Equal(old.SelectMany(b => b), all);
        Assert.InRange(steady, 0, 100_000); // 60 MB went through meanwhile
        recent.Clear();
        Assert.Equal((0, 0), (recent.Count, recent.Bytes));
    }
}
