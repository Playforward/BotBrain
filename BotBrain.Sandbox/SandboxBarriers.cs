using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// Reusable two-corridor breachable-gate and wrecked-vehicle scenario for
/// <see cref="Simulation"/> and tests (WO-2026-12-14 Part A).
/// </summary>
internal static class SandboxBarriers
{
    public const int GateBarrierId = 1;
    public const uint WreckObstacleId = 9001;

    /// <summary>
    /// Builds a 128×128 m map with two parallel corridors connecting west (x = 12..28) and east (x = 100..116):
    /// a short direct corridor centered at y = 52 (with a toggleable gate at x = 64) and a longer northern bypass at y = 100.
    /// </summary>
    public static GridMap BuildTwoCorridorMap(string id = "two-corridor-barriers")
    {
        const int size = 128;
        const float cell = 1f;
        byte[] blocked = new byte[size * size];
        Array.Fill(blocked, (byte)1);

        void Carve(int x0, int y0, int x1, int y1)
        {
            for (int y = Math.Max(0, y0); y <= Math.Min(size - 1, y1); y++)
                for (int x = Math.Max(0, x0); x <= Math.Min(size - 1, x1); x++)
                    blocked[y * size + x] = 0;
        }

        // West staging area & East target area
        Carve(8, 36, 30, 112);
        Carve(98, 36, 120, 112);
        // Short direct gate corridor (y = 46..58)
        Carve(30, 46, 98, 58);
        // Long northern bypass corridor (y = 94..106)
        Carve(30, 94, 98, 106);

        List<MapPoint> points =
        [
            new(MapPointKind.Spawn, 0, 1, new Vector2(18, 52), 4f),
            new(MapPointKind.Spawn, 1, 2, new Vector2(110, 52), 4f),
            new(MapPointKind.Zone, 255, 10, new Vector2(110, 52), 6f),
            new(MapPointKind.Interest, 255, 20, new Vector2(64, 52), 4f),
            new(MapPointKind.Interest, 255, 21, new Vector2(64, 100), 4f),
        ];
        return new GridMap(id, size, size, cell, blocked, points);
    }

    public static BarrierSpec DirectGate(bool initiallyBlocked = true, int? objectiveId = 101) => new()
    {
        Id = GateBarrierId,
        X = 64f,
        Y = 52f,
        Z = 0f,
        HalfX = 2.5f,
        HalfY = 8f,
        HalfZ = 2.5f,
        Yaw = 0f,
        InitiallyBlocked = initiallyBlocked,
        ObjectiveId = objectiveId,
    };

    public static DynamicObstacleSpec BypassWreck(float x = 64f, float y = 100f) => new()
    {
        Id = WreckObstacleId,
        X = x,
        Y = y,
        Z = 0f,
        RadiusM = 6.5f,
        HeightM = 3f,
    };

    public static Simulation CreateScenario(ulong seed = 1, bool gateInitiallyBlocked = true)
    {
        GridMap map = BuildTwoCorridorMap();
        Simulation sim = new(map, seed);
        sim.AddBarrier(DirectGate(gateInitiallyBlocked));
        return sim;
    }
}
