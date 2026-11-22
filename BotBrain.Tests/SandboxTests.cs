using System.Numerics;
using BotBrain.Maps;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>The sandbox's own rules (the body's side), with no brain attached.</summary>
public sealed class SandboxTests
{
    private static GridMap Field()
    {
        const int size = 120;
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
        List<MapPoint> points = [];
        for (int i = 0; i < 4; i++)
        {
            points.Add(new MapPoint(MapPointKind.Spawn, 0, i, new Vector2(8, 30 + i * 2), 2));
            points.Add(new MapPoint(MapPointKind.Spawn, 1, 10 + i, new Vector2(112, 30 + i * 2), 2));
        }
        return new GridMap("field", size, size, 1f, blocked, points);
    }

    /// <summary>Sabotage's shape: A and B, then C, which needs both; the attackers' drop zone opens with C, 20 m up.</summary>
    private static InteractObjectives Sabotage(int uplinkOwner)
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-forward-{Environment.ProcessId}-{uplinkOwner}.json");
        File.WriteAllText(file, $$"""
            { "objectives": [
              { "id": 0, "name": "A", "x": 60, "y": 20, "z": 0, "owner": {{uplinkOwner}}, "work": 3, "hold": 20, "undo": 3 },
              { "id": 1, "name": "B", "x": 60, "y": 40, "z": 0, "owner": {{uplinkOwner}}, "work": 3, "hold": 20, "undo": 3 },
              { "id": 2, "name": "C", "x": 100, "y": 30, "z": 0, "owner": 1, "requires": [0, 1], "work": 3.5, "hold": 45, "undo": 2.5,
                "retake": false, "final": true, "locks_requires": true } ],
              "forward_spawns": [ { "team": 0, "x": 70, "y": 30, "z": 20, "opens_with": 2 } ],
              "forward_share": 1.0 }
            """);
        InteractObjectives objectives = new(file);
        File.Delete(file);
        return objectives;
    }

    /// <summary>
    /// WO-v2-sim S2: as MAG's Sabotage (gametype_64.lua, ObjectiveControl),
    /// the attackers' drop zones open only when both uplinks are theirs, the
    /// moment C opens. A respawn then takes one and comes down under a canopy
    /// at the MAG body's 5.5 m/s, unable to walk, shoot or work until it lands.
    /// </summary>
    [Fact]
    public void Attackers_drop_in_at_forward_spawns_only_once_the_final_objective_opens()
    {
        // The defenders still hold the uplinks: the drop zone stays shut.
        Simulation shut = new(Field(), 3) { Interacts = Sabotage(uplinkOwner: 1) };
        SimPlayer a = shut.AddPlayer(PlayerKind.Dummy, 0);
        shut.Step();
        a.Alive = false;
        a.RespawnTimer = 0;
        shut.Step();
        Assert.True(a.Alive);
        Assert.False(a.Parachuting);
        Assert.True(a.Position.X < 20, $"spawned at {a.Position}, not at its own side");
        Assert.Equal(-1, shut.Interacts!.FinalOpenedAt);
        Assert.Equal(0, shut.Interacts.ForwardSpawned);

        // The attackers hold both: C opens, and with it the drop zone.
        Simulation open = new(Field(), 3) { Interacts = Sabotage(uplinkOwner: 0) };
        SimPlayer b = open.AddPlayer(PlayerKind.Dummy, 0);
        SimPlayer defender = open.AddPlayer(PlayerKind.Dummy, 1);
        open.Step();
        Assert.True(open.Interacts!.FinalOpenedAt >= 0);
        b.Alive = false;
        b.RespawnTimer = 0;
        open.Step();
        Assert.True(b.Alive);
        Assert.True(b.Parachuting);
        Assert.True(Vector2.Distance(b.Position, new Vector2(70, 30)) < 3f, $"spawned at {b.Position}");
        Assert.Equal(1, open.Interacts.ForwardSpawned);
        float ground = b.LandZ;
        Assert.True(b.Z > ground + 15, $"starts at {b.Z}, ground {ground}");

        // Down at 5.5 m/s: about 3.6 s from 20 m, held still meanwhile.
        b.MoveY = 1;
        b.Held = Simulation.BitFire;
        int ticks = 0;
        while (b.Parachuting && ticks < 10 * Simulation.TickHz)
        {
            b.MoveY = 1;
            b.Held = Simulation.BitFire;
            open.Step();
            ticks++;
            if (b.Parachuting)
                Assert.Equal(0, b.Shots);
        }
        float seconds = ticks / (float)Simulation.TickHz;
        Assert.InRange(seconds, (20 - ground) / Simulation.ParachuteSpeed - 0.2f, (20 - ground) / Simulation.ParachuteSpeed + 0.2f);
        Assert.Equal(ground, b.Z, 2);
        Assert.True(Vector2.Distance(b.Position, new Vector2(70, 30)) < 3f, "it came straight down");

        // The defenders never use it.
        defender.Alive = false;
        defender.RespawnTimer = 0;
        open.Step();
        Assert.False(defender.Parachuting);
        Assert.True(defender.Position.X > 100, $"defender spawned at {defender.Position}");
    }

    /// <summary>
    /// A 40 m square: street at height 0 for y below 18, a 1 m strip at 5 m
    /// (y 18), a platform at 5.5 m beyond it. The grid's links step up at
    /// most 0.3 m and down at most 1 m, so the platform steps down onto the
    /// strip and nothing leads off it: sver's ledge at 210,300 (cycle 08).
    /// </summary>
    private static GridMap Ledge()
    {
        const int size = 40;
        int[] dx = [1, -1, 0, 0, 1, 1, -1, -1], dy = [0, 0, 1, -1, 1, -1, 1, -1];
        byte[] blocked = new byte[size * size];
        float[] ground = new float[size * size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                blocked[y * size + x] = (byte)(x == 0 || y == 0 || x == size - 1 || y == size - 1 ? 1 : 0);
                ground[y * size + x] = y < 18 ? 0f : y == 18 ? 5f : 5.5f;
            }
        byte[] links = new byte[size * size];
        for (int y = 1; y < size - 1; y++)
            for (int x = 1; x < size - 1; x++)
                for (int d = 0; d < 8; d++)
                {
                    int n = (y + dy[d]) * size + x + dx[d];
                    float rise = ground[n] - ground[y * size + x];
                    if (blocked[n] == 0 && rise <= 0.3f && rise >= -1f)
                        links[y * size + x] |= (byte)(1 << d);
                }
        List<MapPoint> points =
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(5, 5), 2),
            new(MapPointKind.Spawn, 1, 1, new Vector2(35, 5), 2),
        ];
        return new GridMap("ledge", size, size, 1f, blocked, points, ground: ground, links: links);
    }

    /// <summary>
    /// Cycle 08 item 3: a body that stepped down onto a ledge the grid gives
    /// no way off walks off its edge and drops to the street, as a player
    /// would; the street's bodies still cannot climb the 5 m onto it.
    /// </summary>
    [Fact]
    public void A_body_on_a_ledge_with_no_way_back_drops_off_it()
    {
        Simulation sim = new(Ledge(), 1);
        // Bots' sticks are whatever was last applied: no brain here, so they hold.
        SimPlayer stranded = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 18.5f), yaw: -MathF.PI / 2);
        SimPlayer below = sim.AddPlayer(PlayerKind.Bot, 1, new Vector2(10, 15), yaw: MathF.PI / 2);
        Assert.Equal(5f, stranded.Z, 2);
        stranded.MoveY = below.MoveY = 1f;
        for (int t = 0; t < 2 * Simulation.TickHz; t++)
            sim.Step();
        Assert.True(stranded.Position.Y < 17.5f && stranded.Z < 0.5f, $"stranded body at {stranded.Position}, z {stranded.Z}");
        Assert.True(below.Position.Y < 18f && below.Z < 0.5f, $"street body climbed to {below.Position}, z {below.Z}");
    }
}
