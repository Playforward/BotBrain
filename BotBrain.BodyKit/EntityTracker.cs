using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.BodyKit;

/// <summary>
/// Smoothed per-entity horizontal velocity estimator with respawn/teleport
/// distance clamping, max-speed spike rejection, and short inter-frame hold.
/// </summary>
public sealed class VelocityEstimator
{
    private readonly Dictionary<uint, Entry> _entries = [];

    private struct Entry
    {
        public Vector3 Position;
        public long AtMs;
        public bool WasAlive;
        public Vector2 Velocity;
    }

    public float TeleportThresholdM { get; set; } = 12f;
    public float MaxSpeedMs { get; set; } = 25f;
    public float MinDtS { get; set; } = 0.005f;
    public float MaxDtS { get; set; } = 0.6f;
    public int HoldVelocityMs { get; set; } = 300;

    public Vector2 Update(uint id, Vector3 position, long nowMs, bool alive = true)
    {
        if (!alive)
        {
            _entries[id] = new Entry { Position = position, AtMs = nowMs, WasAlive = false, Velocity = Vector2.Zero };
            return Vector2.Zero;
        }

        if (!_entries.TryGetValue(id, out Entry last) || !last.WasAlive)
        {
            _entries[id] = new Entry { Position = position, AtMs = nowMs, WasAlive = true, Velocity = Vector2.Zero };
            return Vector2.Zero;
        }

        if (Vector3.Distance(position, last.Position) > TeleportThresholdM)
        {
            _entries[id] = new Entry { Position = position, AtMs = nowMs, WasAlive = true, Velocity = Vector2.Zero };
            return Vector2.Zero;
        }

        if (position != last.Position)
        {
            float dt = unchecked(nowMs - last.AtMs) / 1000f;
            Vector2 vel = Vector2.Zero;
            if (dt > MinDtS && dt < MaxDtS)
            {
                Vector2 raw = new Vector2(position.X - last.Position.X, position.Y - last.Position.Y) / dt;
                if (raw.LengthSquared() <= MaxSpeedMs * MaxSpeedMs)
                    vel = raw;
            }
            _entries[id] = new Entry { Position = position, AtMs = nowMs, WasAlive = true, Velocity = vel };
            return vel;
        }

        if (unchecked(nowMs - last.AtMs) <= HoldVelocityMs)
            return last.Velocity;

        _entries[id] = new Entry { Position = position, AtMs = nowMs, WasAlive = true, Velocity = Vector2.Zero };
        return Vector2.Zero;
    }

    public bool TryGetLatest(uint id, out Vector3 position, out Vector2 velocity, out long timestampMs, out bool wasAlive)
    {
        if (_entries.TryGetValue(id, out Entry e))
        {
            position = e.Position;
            velocity = e.Velocity;
            timestampMs = e.AtMs;
            wasAlive = e.WasAlive;
            return true;
        }
        position = default;
        velocity = default;
        timestampMs = 0;
        wasAlive = false;
        return false;
    }

    public void Remove(uint id) => _entries.Remove(id);
    public void Clear() => _entries.Clear();
}

/// <summary>Detects isolated navmesh points and stuck agents needing geometry recovery.</summary>
public sealed class TrappedTracker
{
    private readonly Dictionary<uint, (Vector2 Anchor, long SinceMs)> _stuck = [];

    public float StuckRadiusM { get; set; } = 0.5f;
    public long StuckDurationMs { get; set; } = 2500;

    /// <summary>
    /// Identifies spawn/anchor indices sitting on disconnected navmesh islands
    /// whose reachable area has fewer than <paramref name="reachShare"/> of the largest island.
    /// </summary>
    public static HashSet<int> FindTrappedIndices(NavMap nav, IReadOnlyList<Vector3> points, float reachShare = 0.5f)
    {
        int[] reach = new int[points.Count];
        for (int i = 0; i < points.Count; i++)
        {
            if (nav.Snap(points[i], 3f, out Vector3 floor))
                reach[i] = nav.DistancesFrom(floor).Count(float.IsFinite);
        }
        int best = reach.Length == 0 ? 0 : reach.Max();
        HashSet<int> trapped = [];
        if (best <= 1)
            return trapped;
        for (int i = 0; i < points.Count; i++)
        {
            if (reach[i] > 0 && reach[i] < best * reachShare)
                trapped.Add(i);
        }
        return trapped;
    }

    /// <summary>Returns true once an entity remains within <see cref="StuckRadiusM"/> longer than <see cref="StuckDurationMs"/>.</summary>
    public bool RecordPosition(uint id, Vector2 position, long nowMs)
    {
        if (!_stuck.TryGetValue(id, out (Vector2 Anchor, long SinceMs) state)
            || Vector2.DistanceSquared(position, state.Anchor) > StuckRadiusM * StuckRadiusM)
        {
            _stuck[id] = (position, nowMs);
            return false;
        }
        return unchecked(nowMs - state.SinceMs) >= StuckDurationMs;
    }

    public static bool TryFindRecoveryPoint(NavMap nav, Vector3 position, out Vector3 recovery)
    {
        if (nav.Floor(position, out _, out Vector3 snapped, across: 3f, below: 3f, above: 3f))
        {
            recovery = snapped;
            return true;
        }
        recovery = default;
        return false;
    }

    public void Reset(uint id) => _stuck.Remove(id);
    public void Clear() => _stuck.Clear();
}
