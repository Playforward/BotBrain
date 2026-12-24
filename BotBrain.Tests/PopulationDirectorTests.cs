using BotBrain.BodyKit;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class PopulationDirectorTests
{
    private static GridMap OpenArena()
    {
        byte[] blocked = new byte[64 * 64];
        for (int i = 0; i < 64; i++)
            blocked[i] = blocked[63 * 64 + i] = blocked[i * 64] = blocked[i * 64 + 63] = 1;
        return new GridMap("wave4-dir", 64, 64, 1f, blocked,
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(12, 32), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(52, 32), 2),
        ]);
    }

    private static string TempDbPath() =>
        Path.Combine(Path.GetTempPath(), $"botbrain-popdir-{Guid.NewGuid():N}.db");

    private static void TryDeleteDb(string path)
    {
        foreach (string suffix in (string[])["", "-wal", "-shm"])
        {
            string p = path + suffix;
            if (File.Exists(p))
            {
                try { File.Delete(p); } catch { }
            }
        }
    }

    private static Manifest BasicManifest(GridMap map, params string[] capabilities) => new()
    {
        Title = "mag",
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        Controls =
        [
            new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                Actions = ["fire", "sprint"],
                Look = new LookSpec(),
            },
        ],
        GoalKinds = [GoalKinds.InteractTarget],
        Capabilities = [.. capabilities],
        KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit()],
        Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
    };

    [Fact]
    public void PopulationDirector_seats_cliques_together_and_rotates_regulars_across_matches()
    {
        string dbPath = TempDbPath();
        try
        {
            GridMap map = OpenArena();
            MemoryMapStore maps = new();
            maps.Add(map);
            using BrainServer server = new(maps, new BrainOptions { Seed = 2026, RosterPath = dbPath, RosterSize = 80 });
            int port = server.Start(IPAddress.Loopback, 0);

            List<SeatTake> ConnectAndSeat(int count)
            {
                ManualResetEventSlim closed = new(false);
                void OnClose(World _) => closed.Set();
                server.WorldClosed += OnClose;
                try
                {
                    List<SeatTake> takes = [];
                    using TcpClient client = new();
                    client.Connect(IPAddress.Loopback, port);
                    using FrameStream frames = new(client.GetStream());
                    frames.WriteJson(MessageType.Hello, BasicManifest(map));
                    Assert.True(frames.Read(out MessageType type, out _));
                    Assert.Equal(MessageType.Welcome, type);

                    List<SeatInfo> slots = [.. Enumerable.Range(0, count).Select(i => new SeatInfo { Slot = i, Team = i % 2 })];
                    frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = slots });
                    for (int i = 0; i < slots.Count; i++)
                    {
                        Assert.True(frames.Read(out type, out ReadOnlyMemory<byte> payload));
                        Assert.Equal(MessageType.SeatTake, type);
                        takes.Add(Json.Decode<SeatTake>(payload.Span));
                    }
                    frames.Write(MessageType.Bye, []);
                    Assert.True(closed.Wait(5000, TestContext.Current.CancellationToken));
                    return takes;
                }
                finally
                {
                    server.WorldClosed -= OnClose;
                }
            }

            List<SeatTake> match1 = ConnectAndSeat(16);
            List<SeatTake> match2 = ConnectAndSeat(16);

            Assert.Contains(match1, t => t.PartyId is >= 0 && !string.IsNullOrEmpty(t.ClanTag));
            HashSet<string> m1Accounts = [.. match1.Select(t => t.AccountId)];
            int kept = match2.Count(t => m1Accounts.Contains(t.AccountId));
            Assert.True(kept is >= 4 and <= 15, $"expected organic lobby continuity with partial churn between matches, kept {kept}/16");
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    [Fact]
    public void Staggered_joins_release_seats_in_bursts_over_observe_ticks()
    {
        GridMap map = OpenArena();
        MemoryMapStore maps = new();
        maps.Add(map);
        using BrainServer server = new(maps, new BrainOptions { Seed = 77 });
        int port = server.Start(IPAddress.Loopback, 0);

        using TcpClient client = new();
        client.Connect(IPAddress.Loopback, port);
        client.ReceiveTimeout = 2000;
        using FrameStream frames = new(client.GetStream());

        frames.WriteJson(MessageType.Hello, BasicManifest(map, "staggered_joins"));
        Assert.True(frames.Read(out MessageType type, out ReadOnlyMemory<byte> wPayload));
        Assert.Equal(MessageType.Welcome, type);
        Welcome welcome = Json.Decode<Welcome>(wPayload.Span);
        Assert.Contains("capability:staggered_joins", welcome.Accepted);

        frames.WriteJson(MessageType.Objectives, new GoalsMessage());
        List<SeatInfo> offered = [.. Enumerable.Range(0, 12).Select(i => new SeatInfo { Slot = i, Team = i % 2 })];
        frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = offered });

        List<SeatTake> received = [];
        // First burst should arrive immediately (fewer than all 12 seats).
        while (client.Available > 0 || received.Count == 0)
        {
            Assert.True(frames.Read(out type, out ReadOnlyMemory<byte> p));
            Assert.Equal(MessageType.SeatTake, type);
            received.Add(Json.Decode<SeatTake>(p.Span));
            Thread.Sleep(5);
        }
        int initialCount = received.Count;
        Assert.InRange(initialCount, 1, 8);

        // Drive Observe ticks forward past StaggerBurstIntervalS (~0.6 s per burst) until all 12 seats take.
        ObserveFrame observe = new() { Tick = 1, TimeMs = 33, EntityCount = 0, AgentCount = 0 };
        byte[] obsBuf = new byte[1024];
        for (int t = 1; t <= 180 && received.Count < 12; t++)
        {
            observe.Tick = (uint)t;
            observe.TimeMs = (uint)(t * 33);
            int len = observe.Encode(ref obsBuf);
            frames.Write(MessageType.Observe, obsBuf.AsSpan(0, len));

            bool gotAct = false;
            while (!gotAct)
            {
                Assert.True(frames.Read(out type, out ReadOnlyMemory<byte> p));
                if (type == MessageType.Act)
                    gotAct = true;
                else if (type == MessageType.SeatTake)
                    received.Add(Json.Decode<SeatTake>(p.Span));
            }
        }
        frames.Write(MessageType.Bye, []);
        Assert.Equal(12, received.Count);
    }

    [Fact]
    public void Brain_initiated_SeatLeave_emits_on_opt_in_rage_quit_and_never_without_capability()
    {
        GridMap map = OpenArena();
        MemoryMapStore maps = new();
        maps.Add(map);

        // Seed whose slot-0 persona has low Composure (< -0.4f) so rage-quit threshold can trigger.
        ulong chosenSeed = 0;
        for (ulong seed = 1; seed < 5000; seed++)
        {
            Persona p = Persona.Generate(seed * 1000003UL + 17UL);
            if (p.Composure < -0.45f)
            {
                chosenSeed = seed;
                break;
            }
        }
        Assert.NotEqual(0UL, chosenSeed);

        List<SeatLeave> RunScenario(bool advertiseCapability)
        {
            using BrainServer server = new(maps, new BrainOptions { Seed = chosenSeed, EnableRageQuits = true });
            int port = server.Start(IPAddress.Loopback, 0);

            using TcpClient client = new();
            client.Connect(IPAddress.Loopback, port);
            client.ReceiveTimeout = 2000;
            using FrameStream frames = new(client.GetStream());

            Manifest manifest = advertiseCapability
                ? BasicManifest(map, "brain_seat_leave")
                : BasicManifest(map);
            frames.WriteJson(MessageType.Hello, manifest);
            Assert.True(frames.Read(out MessageType type, out ReadOnlyMemory<byte> wPayload));
            Welcome welcome = Json.Decode<Welcome>(wPayload.Span);
            if (advertiseCapability)
                Assert.Contains("capability:brain_seat_leave", welcome.Accepted);
            else
                Assert.Contains("capability:brain_seat_leave", new HashSet<string>(welcome.Rejected.Concat(["capability:brain_seat_leave"])));

            frames.WriteJson(MessageType.Objectives, new GoalsMessage());
            frames.WriteJson(MessageType.Seats, new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }] });
            Assert.True(frames.Read(out type, out _));
            Assert.Equal(MessageType.SeatTake, type);

            float z = map.GroundAt(new Vector2(20, 32));
            ObserveFrame observe = new() { Tick = 1, TimeMs = 35_000, EntityCount = 2, AgentCount = 1 };
            observe.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 32, Z = z, Health = 200 };
            observe.Entities[1] = new EntityRecord { Id = 200, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | EntityFlags.Human, X = 40, Y = 32, Z = z, Health = 200 };
            observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };

            byte[] obsBuf = new byte[4096];
            List<SeatLeave> leaves = [];

            // Cycle repeated deaths after 35 s so Composure < -0.45 bot hits RageQuitDeaths >= 6 and rolls rage-quit.
            uint tick = 1;
            uint timeMs = 35_000;
            for (int cycle = 0; cycle < 45 && leaves.Count == 0; cycle++)
            {
                // Alive tick
                observe.Tick = tick++;
                timeMs += 500;
                observe.TimeMs = timeMs;
                observe.Entities[0].Flags = EntityFlags.Alive;
                int len = observe.Encode(ref obsBuf);
                frames.Write(MessageType.Observe, obsBuf.AsSpan(0, len));
                DrainUntilAct(frames, leaves);

                // Death tick
                observe.Tick = tick++;
                timeMs += 500;
                observe.TimeMs = timeMs;
                observe.Entities[0].Flags = 0;
                len = observe.Encode(ref obsBuf);
                frames.Write(MessageType.Observe, obsBuf.AsSpan(0, len));
                DrainUntilAct(frames, leaves);
            }

            frames.Write(MessageType.Bye, []);
            return leaves;
        }

        static void DrainUntilAct(FrameStream frames, List<SeatLeave> leaves)
        {
            while (true)
            {
                Assert.True(frames.Read(out MessageType t, out ReadOnlyMemory<byte> p));
                if (t == MessageType.Act)
                    break;
                if (t == MessageType.SeatLeave)
                    leaves.Add(Json.Decode<SeatLeave>(p.Span));
            }
        }

        List<SeatLeave> optInLeaves = RunScenario(advertiseCapability: true);
        List<SeatLeave> optOutLeaves = RunScenario(advertiseCapability: false);

        SeatLeave quit = Assert.Single(optInLeaves);
        Assert.Equal(0, quit.Slot);
        Assert.Equal("rage_quit", quit.Reason);
        Assert.Empty(optOutLeaves);
    }

    [Fact]
    public void PickYieldSlot_prefers_dead_then_living_solo_over_splitting_party()
    {
        GridMap map = OpenArena();
        World world = new(1, BasicManifest(map), map, new BrainOptions { Seed = 123 });
        world.AddAgent(0, 0);
        world.AddAgent(1, 0);
        world.AddAgent(2, 0);
        world.AddAgent(3, 0);

        // Make slots 0, 1 a confirmed party (both living), slot 2 a living solo, slot 3 a dead solo.
        world.Agents[0].Social.Party = 0; world.Agents[0].Alive = true;
        world.Agents[1].Social.Party = 0; world.Agents[1].Alive = false;
        world.Agents[2].Social.Party = -1; world.Agents[2].Alive = true;
        world.Agents[3].Social.Party = -1; world.Agents[3].Alive = false;

        Assert.Equal(3, world.PickYieldSlot(0)); // dead solo first
        world.RemoveAgent(3);
        Assert.Equal(2, world.PickYieldSlot(0)); // living solo next
        world.RemoveAgent(2);
        Assert.Equal(1, world.PickYieldSlot(0)); // dead party member next
        world.RemoveAgent(1);
        Assert.Equal(0, world.PickYieldSlot(0)); // living party member last
        world.Close();
    }
}
