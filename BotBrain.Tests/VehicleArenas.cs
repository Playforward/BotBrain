using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// Made-up levels for vehicles, built through the real map tool: a walled race track, a lake with islands, and a town of
/// towers.
/// </summary>
internal static class VehicleArenas
{
    private sealed class Solid
    {
        public readonly List<Vector3> V = [];
        public readonly List<int> T = [];

        public void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = V.Count;
            V.AddRange([a, b, c, d]);
            T.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }

        public void Box(Vector2 min, Vector2 max, float low, float high)
        {
            Vector2[] c = [min, new(max.X, min.Y), max, new(min.X, max.Y)];
            Quad(new(c[0], high), new(c[1], high), new(c[2], high), new(c[3], high));
            for (int k = 0; k < 4; k++)
                Quad(new(c[k], low), new(c[(k + 1) % 4], low), new(c[(k + 1) % 4], high), new(c[k], high));
        }

        public TriangleMesh Mesh() => new([.. V], [.. T]);
    }

    private static GridMap Build(string id, TriangleMesh mesh, (Vector3 At, byte Team)[] spawns, List<Vector3> interest, NavMeshBuild.TraversalSpec? traversal = null)
    {
        List<MapSeed> seeds = [.. spawns.Select((s, i) => new MapSeed(s.At, s.Team, i + 1))];
        GridMap map = MeshMapBuilder.Build(id, mesh, seeds, new MeshMapOptions { CellSize = 1f }, out _);
        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, [], traversal: traversal, out _);
        nav.KeepReachable([.. seeds.Select(s => s.Position)]);
        List<MapPoint> points = [.. spawns.Select((s, i) => new MapPoint(MapPointKind.Spawn, s.Team, i + 1, new(s.At.X, s.At.Y), 3, s.At.Z)),
            .. interest.Select((p, i) => new MapPoint(MapPointKind.Interest, 255, 100 + i, new(p.X, p.Y), 6, p.Z))];
        return map.WithNav(nav, points);
    }

    // ---- the track ----

    /// <summary>The road's middle: two straights, a hairpin, a fast bend and an S, 14 m wide between walls.</summary>
    private static readonly Vector2[] Corners = [new(60, 40), new(300, 40), new(370, 70), new(370, 130), new(320, 150), new(250, 120), new(200, 150), new(230, 210), new(200, 250), new(110, 240), new(40, 190), new(30, 90)];
    public const float RoadHalf = 7f;

    public static List<Vector2> Road()
    {
        List<Vector2> road = [];
        for (int i = 0; i < Corners.Length; i++)
        {
            Vector2 P(int k) => Corners[(i + k + Corners.Length) % Corners.Length];
            for (int k = 0; k < 12; k++)
            {
                float t = k / 12f;
                road.Add(0.5f * (2 * P(0) + (P(1) - P(-1)) * t + (2 * P(-1) - 5 * P(0) + 4 * P(1) - P(2)) * t * t + (3 * P(0) - P(-1) - 3 * P(1) + P(2)) * t * t * t));
            }
        }
        return road;
    }

    /// <summary>Every so many-th point of the road is a gate; the grid stands before the last one, which is the finish.</summary>
    public static Simulation.CourseFile Course(int laps)
    {
        List<Vector2> road = Road();
        return new() { Laps = laps, CountdownS = 2, Points = [.. Enumerable.Range(1, 8).Select(k => road[k * road.Count / 8 % road.Count]).Select(p => new[] { p.X, p.Y, 0f, RoadHalf })] };
    }

    public static GridMap Track()
    {
        Solid s = new();
        s.Quad(new(0, 0, 0), new(420, 0, 0), new(420, 300, 0), new(0, 300, 0));
        List<Vector2> road = Road();
        int n = road.Count;
        foreach (int side in new[] { -1, 1 })
        {
            Vector2 Edge(int i)
            {
                Vector2 along = Vector2.Normalize(road[(i + 1) % n] - road[(i + n - 1) % n]);
                return road[i % n] + side * RoadHalf * new Vector2(-along.Y, along.X);
            }
            for (int i = 0; i < n; i++)
                s.Quad(new(Edge(i), 0), new(Edge(i + 1), 0), new(Edge(i + 1), 3), new(Edge(i), 3));
        }
        return Build("arena-track", s.Mesh(), [(new(road[2], 0), 0), (new(road[4], 0), 1)], [.. Enumerable.Range(0, 12).Select(k => new Vector3(road[k * n / 12], 0))]);
    }

    /// <summary>The grid: two by two behind the line, facing down the road.</summary>
    public static string Grid(int cars)
    {
        List<Vector2> road = Road();
        List<string> placed = [];
        for (int i = 0; i < cars; i++)
        {
            // From the start line (the road's first point) back along the straight before it.
            float back = 6 + 8f * (i / 2);
            int k = road.Count;
            while (back > 0 && k > 1)
                back -= Vector2.Distance(road[k % road.Count], road[--k]);
            Vector2 along = Vector2.Normalize(road[(k + 1) % road.Count] - road[k]), at = road[k] + new Vector2(-along.Y, along.X) * (i % 2 == 0 ? 2.5f : -2.5f);
            placed.Add(FormattableString.Invariant($$"""{ "class": 0, "team": {{i % 2}}, "x": {{at.X:F1}}, "y": {{at.Y:F1}}, "z": 0, "yaw_deg": {{MathF.Atan2(along.Y, along.X) * 180 / MathF.PI:F0}}, "crewed": true }"""));
        }
        return string.Join(",\n", placed);
    }

    // ---- the lake ----

    public static GridMap Lake()
    {
        const float shore = 60, across = 400, deep = 6;
        Solid s = new();
        foreach ((Vector2 a, Vector2 b) in new (Vector2, Vector2)[] { (new(0, 0), new(shore, across)), (new(across - shore, 0), new(across, across)), (new(shore, 0), new(across - shore, 30)), (new(shore, across - 30), new(across - shore, across)) })
            s.Quad(new(a, 0), new(b.X, a.Y, 0), new(b, 0), new(a.X, b.Y, 0));
        s.Quad(new(shore, 30, -deep), new(across - shore, 30, -deep), new(across - shore, across - 30, -deep), new(shore, across - 30, -deep));
        s.Box(new(170, 120), new(230, 280), -deep, 8); // an island of rock between the two sides
        s.Box(new(110, 60), new(130, 80), -deep, 5);
        NavMeshBuild.TraversalSpec water = new([], [new(new Vector3(shore, 30, -deep), new Vector3(across - shore, across - 30, 0), 0f)], null);
        return Build("arena-lake", s.Mesh(), [(new(30, 200, 0), 0), (new(370, 200, 0), 1)],
            [new(100, 200, 0), new(300, 200, 0), new(200, 70, 0), new(200, 340, 0), new(120, 330, 0), new(290, 70, 0)], water);
    }

    // ---- the town ----

    public static GridMap Town()
    {
        const float across = 700;
        Solid s = new();
        s.Quad(new(0, 0, 0), new(across, 0, 0), new(across, across, 0), new(0, across, 0));
        for (int x = 0; x < 5; x++)
            for (int y = 0; y < 5; y++)
            {
                Vector2 at = new(150 + 90 * x, 150 + 90 * y);
                s.Box(at, at + new Vector2(35, 35), 0, 12 + 11 * ((3 * x + 5 * y) % 6));
            }
        return Build("arena-town", s.Mesh(), [(new(60, 350, 0), 0), (new(640, 350, 0), 1)],
            [.. from x in Enumerable.Range(0, 4) from y in Enumerable.Range(0, 4) select new Vector3(212 + 90 * x, 212 + 90 * y, 0)]);
    }

    public const string RaceCar = """{ "id": 0, "class": "wheeled", "moves": true, "health": 500, "seats": [ { "role": "driver", "mode": "drive", "shielded": true } ], "drive": { "top_speed_ms": 45, "reverse_speed_ms": 8, "accel_ms2": 7, "brake_ms2": 11, "turn_radius_m": 6, "max_yaw_deg_s": 90, "length_m": 4.4, "width_m": 1.9, "lateral_ms2": 10 } }""";
    /// <summary>A gun of a narrow arc that points where the vehicle does.</summary>
    public const string NoseGun = """{ "items": [200], "yaw_deg": [-6, 6], "pitch_deg": [-8, 8], "shots_to_overheat": 60, "cool_s": 2, "overheat_s": 3 }""";
    public const string ArmedCar = """{ "id": 1, "class": "wheeled", "moves": true, "health": 400, "seats": [ { "role": "driver", "mode": "drive", "gun": 0, "shielded": true } ], "guns": [ """ + NoseGun + """ ], "drive": { "top_speed_ms": 28, "reverse_speed_ms": 8, "accel_ms2": 7, "brake_ms2": 10, "turn_radius_m": 6, "max_yaw_deg_s": 90, "length_m": 4.6, "width_m": 2.1, "lateral_ms2": 9 } }""";
    public const string ArmedBoat = """{ "id": 2, "class": "water", "moves": true, "health": 400, "seats": [ { "role": "driver", "mode": "drive", "gun": 0, "shielded": true } ], "guns": [ """ + NoseGun + """ ], "drive": { "top_speed_ms": 18, "reverse_speed_ms": 4, "accel_ms2": 4, "brake_ms2": 4, "turn_radius_m": 12, "max_yaw_deg_s": 60, "length_m": 6, "width_m": 2.4, "drift_s": 0.8 } }""";
    public const string Gunship = """{ "id": 3, "class": "air", "moves": true, "health": 500, "seats": [ { "role": "driver", "mode": "fly", "gun": 0, "shielded": true } ], "guns": [ """ + NoseGun + """ ], "fly": { "hover": true, "top_speed_ms": 35, "side_speed_ms": 12, "climb_ms": 9, "accel_ms2": 9, "turn_deg_s": 80, "pitch_deg": 25, "ceiling_z": 160, "length_m": 11, "width_m": 9, "height_m": 3 } }""";
    public const string Fighter = """{ "id": 4, "class": "air", "moves": true, "health": 350, "seats": [ { "role": "driver", "mode": "fly", "gun": 0, "shielded": true } ], "guns": [ """ + NoseGun + """ ], "fly": { "hover": false, "top_speed_ms": 70, "min_speed_ms": 30, "climb_ms": 25, "accel_ms2": 14, "turn_deg_s": 55, "pitch_deg": 45, "ceiling_z": 260, "length_m": 10, "width_m": 9, "height_m": 3 } }""";

    public static string File(string placed) => $$"""
        { "vehicles": [ {{RaceCar}}, {{ArmedCar}}, {{ArmedBoat}}, {{Gunship}}, {{Fighter}} ],
          "items": [ { "id": 200, "class": "lmg", "fire": "auto", "mag": 250, "rounds_per_s": 10, "range_m": [0, 250], "targets": ["person", "vehicle"] } ],
          "guns_sim": { "200": { "damage": 25, "vehicle_damage": 12, "refire_s": 0.1, "cone_min": 0.3, "cone_max": 0.9 } },
          "respawn_s": 8, "wheel_actions": ["fire", "boost", "handbrake"],
          "placed": [ {{placed}} ] }
        """;

    /// <summary>So many of a class a side, in a row at each end, facing the other.</summary>
    public static string Rows(int cls, int each, float westX, float eastX, float middleY, float apart, float z = 0) => string.Join(",\n", Enumerable.Range(0, 2 * each).Select(i =>
        FormattableString.Invariant($$"""{ "class": {{cls}}, "team": {{i % 2}}, "x": {{(i % 2 == 0 ? westX : eastX)}}, "y": {{middleY + apart * (i / 2 - (each - 1) / 2f)}}, "z": {{z}}, "yaw_deg": {{(i % 2 == 0 ? 0 : 180)}}, "eye_m": 1.5, "crewed": true }""")));

    public static (Simulation Sim, World World) Play(GridMap map, string vehicles, int bots, float seconds, ulong seed = 1, Simulation.CourseFile? course = null, Action<Simulation, World>? each = null, TuningProfile? tuning = null, string? extra = null, Vector2? post = null)
    {
        Simulation sim = new(map, 90 + seed) { HumansSit = true };
        string file = Path.Combine(Path.GetTempPath(), $"bb-arena-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        System.IO.File.WriteAllText(file, extra is null ? File(vehicles) : File(vehicles).Replace(Fighter, Fighter + ", " + extra));
        if (post is { } at)
        {
            string posts = file + ".posts";
            System.IO.File.WriteAllText(posts, FormattableString.Invariant($$"""{ "objectives": [ { "id": 0, "name": "Post", "x": {{at.X}}, "y": {{at.Y}}, "z": 0, "radius": 2.5, "owner": 255, "requires": [], "work": 3, "hold": 20, "undo": 3, "retake": true } ] }"""));
            sim.Interacts = new InteractObjectives(posts);
            System.IO.File.Delete(posts);
        }
        sim.Vehicles = new SandboxVehicles(file, map);
        System.IO.File.Delete(file);
        if (course is not null)
            sim.SetCourse(course);
        for (int i = 0; i < bots; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = new(1, sim.BuildManifest(), map, new BrainOptions { ForceFullFidelity = true, Seed = seed, WaitForDriveRoutes = true, Tuning = tuning });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetObjectives(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
            each?.Invoke(sim, world);
        }
        return (sim, world);
    }
}
