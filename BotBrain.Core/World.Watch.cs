using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Restless eyes when still (cycle 06 item 1). A standing bot used to turn
/// its eyes by a random radian every 1–3 s, and they moved only 36–44% of
/// the time. People standing look between the places an enemy could come
/// from (a doorway, a lane, where the team last met someone, now and then
/// the way they came), rest on each a moment, and drift a little between.
/// </summary>
public sealed partial class World
{
    /// <summary>Directions a standing bot considers (every 30°).</summary>
    private const int WatchDirections = 12;
    /// <summary>A direction counts as an open lane if the view along it is clear this far, metres.</summary>
    private const float LaneReach = 15f;

    /// <summary>
    /// The next place to rest the eyes on: an open lane round the bot (worked
    /// out once per stop), where its team last met the enemy nearby (3×), or
    /// now and then the way it came; not the one it is looking at. Falls back
    /// to <paramref name="otherwise"/> where nothing qualifies (walled in).
    /// </summary>
    private float PickWatch(Agent a, ref Protocol.EntityRecord me, Vector2 position, float otherwise)
    {
        if (a.LanesAt is not { } at || Vector2.DistanceSquared(at, position) > 4f)
        {
            a.LanesAt = position;
            a.OpenLanes = 0;
            Vector3 eye = new(position, me.Z + EyeHeight);
            for (int k = 0; k < WatchDirections; k++)
            {
                float yaw = k * 2 * MathF.PI / WatchDirections;
                Vector3 far = eye + new Vector3(MathF.Cos(yaw), MathF.Sin(yaw), 0) * LaneReach;
                if (_map.LineOfSight(eye, far))
                    a.OpenLanes |= 1 << k;
            }
        }
        // In the open, "lanes" are everywhere and mean nothing: mostly the
        // ordinary small wander of the eyes, round the way it faces.
        int open = System.Numerics.BitOperations.PopCount((uint)a.OpenLanes);
        if (open > 8 && a.LifeRng.NextFloat() < 0.7f)
            return otherwise;
        Span<float> yaws = stackalloc float[WatchDirections + 2];
        Span<float> weights = stackalloc float[WatchDirections + 2];
        int n = 0;
        for (int k = 0; k < WatchDirections; k++)
        {
            if ((a.OpenLanes & (1 << k)) != 0)
            {
                yaws[n] = k * 2 * MathF.PI / WatchDirections;
                // Lanes near where it looks now come first; a turn right round is rarer.
                float away = WrapAngle(yaws[n] - a.ScanYaw);
                weights[n++] = 0.25f + MathF.Exp(-away * away / 0.8f);
            }
        }
        // Where the team last met the enemy nearby, if it is fresh.
        Contact? best = null;
        foreach (Contact c in _contacts)
        {
            if (c.Team != a.Team || _now - c.At > 25 || Vector2.DistanceSquared(c.Position, position) > 60f * 60f
                || Vector2.DistanceSquared(c.Position, position) < 4f)
                continue;
            if (best is null || c.At > best.Value.At)
                best = c;
        }
        if (best is { } contact)
        {
            Vector2 to = contact.Position - position;
            yaws[n] = MathF.Atan2(to.Y, to.X);
            weights[n++] = 3f;
        }
        if (a.CameFromSet)
        {
            yaws[n] = a.CameFromYaw;
            weights[n++] = 0.4f;
        }
        // Not the place it is resting on now.
        float total = 0;
        for (int i = 0; i < n; i++)
        {
            if (MathF.Abs(WrapAngle(yaws[i] - a.ScanYaw)) < 0.35f)
                weights[i] = 0;
            total += weights[i];
        }
        if (total <= 0)
            return otherwise;
        float pick = a.LifeRng.NextFloat() * total;
        for (int i = 0; i < n; i++)
        {
            pick -= weights[i];
            if (pick <= 0)
                return WrapAngle(yaws[i] + a.LifeRng.Gaussian() * 0.12f);
        }
        return otherwise;
    }

    /// <summary>
    /// The small drift of eyes at rest: a 2–5° adjustment every 0.3–0.7 s,
    /// added to wherever the look rests (radians, yaw then pitch).
    /// </summary>
    private Vector2 EyeDrift(Agent a)
    {
        if (_now >= a.DriftNextAt)
        {
            a.DriftNextAt = _now + a.LifeRng.Range(0.3f, 0.7f);
            a.Drift = new Vector2(Math.Clamp(a.LifeRng.Gaussian() * 0.06f, -0.09f, 0.09f), Math.Clamp(a.LifeRng.Gaussian() * 0.02f, -0.04f, 0.04f));
        }
        return a.Drift;
    }
}
