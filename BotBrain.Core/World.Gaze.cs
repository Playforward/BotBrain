using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Core;

/// <summary>
/// Eyes that use height (cycle 04 item 2). Every look outside a fight used
/// to be drawn at eye height 20 m out, so the crosshair sat within 2° of
/// level 94–96% of the time. People follow the ground with their eyes (up a
/// slope, down a staircase), glance up at places that can see them, and
/// carry the crosshair at a height of their own. Fights are not touched.
/// </summary>
public sealed partial class World
{
    /// <summary>Steepest a look outside a fight goes, radians (about 29°).</summary>
    private const float MaxGazePitch = 0.5f;
    /// <summary>A place is "up there" when its floor is at least this far above the bot's, metres.</summary>
    private const float HighAbove = 3f;

    private Vector3[]? _highPlaces;

    /// <summary>The height of the floor near a point, at about a given height, if the map knows one.</summary>
    private bool FloorNear(Vector2 p, float near, out float z)
    {
        if (_map.Nav is { } nav)
        {
            if (nav.Floor(new Vector3(p, near), out _, out Vector3 floor, across: 1.5f, below: 4f, above: 4f))
            {
                z = floor.Z;
                return true;
            }
            z = near;
            return false;
        }
        if (_map.HasGround)
        {
            z = _map.GroundAt(p);
            return true;
        }
        z = near;
        return false;
    }

    /// <summary>The pitch of a look along <paramref name="yaw"/> at someone standing on the floor <paramref name="range"/> metres out: up a slope, down a stair. Level where the map does not say.</summary>
    private float GroundPitch(Vector2 position, float z, float yaw, float range)
    {
        Vector2 at = position + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * range;
        return FloorNear(at, z, out float floor) ? Math.Clamp(MathF.Atan2(floor - z, range), -MaxGazePitch, MaxGazePitch) : 0f;
    }

    /// <summary>A look point 20 m out along a yaw and pitch from the bot's eye.</summary>
    private static Vector3 LookAlong(Vector2 position, float z, float yaw, float pitch) =>
        new(position + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * 20f, z + EyeHeight + MathF.Tan(pitch) * 20f);

    /// <summary>The pitch of a new resting look: the ground that way, the bot's own crosshair habit, and a little scatter.</summary>
    private float ScanPitchFor(Agent a, Vector2 position, float z, float yaw, float range) =>
        Math.Clamp(GroundPitch(position, z, yaw, range) + a.P.EyeLine + a.LifeRng.Gaussian() * 0.03f, -MaxGazePitch, MaxGazePitch);

    /// <summary>
    /// The travelling gaze's pitch, refreshed a few times a second: toward the
    /// next waypoint's floor on a searched route (stairs), else the floor ten
    /// metres ahead, plus the bot's crosshair habit.
    /// </summary>
    private float TravelPitch(Agent a, ref Protocol.EntityRecord me, Vector2 position, float heading)
    {
        if (_now < a.GazeAt)
            return a.GazePitch;
        a.GazeAt = _now + 0.3;
        float pitch;
        if (a.Goal is Goal.Investigate or Goal.Hunt && a.Path.Count > 0 && a.PathIndex < a.Path.Count
            && Vector2.Distance(position, Flat(a.Path[a.PathIndex])) is > 1.5f and var d)
            pitch = MathF.Atan2(a.Path[a.PathIndex].Z - me.Z, MathF.Max(d, 4f));
        else
            pitch = GroundPitch(position, me.Z, heading, 10f);
        a.GazePitch = Math.Clamp(pitch + a.P.EyeLine, -MaxGazePitch, MaxGazePitch);
        return a.GazePitch;
    }

    /// <summary>
    /// A high place worth a glance from here: the last place an enemy was seen
    /// when that was upstairs, or a long-view spot or upper floor (the map's
    /// vantage and interest points) 12 to 60 m away whose floor is
    /// <see cref="HighAbove"/> or more above the bot's, within
    /// <paramref name="arc"/> of <paramref name="yaw"/>, that the bot can
    /// see. The point is at chest height there (where a person would be).
    /// </summary>
    private bool HighGlance(Agent a, Vector2 position, float z, float yaw, float arc, out Vector3 point)
    {
        point = default;
        Vector3 eye = new(position, z + EyeHeight);
        // An enemy last seen upstairs: check the floor above.
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            if (track.State != TrackState.Lost || _now - track.SeenAt > 20 || track.Height < z + 2.5f)
                continue;
            if (Vector2.DistanceSquared(track.Position, position) > 50f * 50f)
                continue;
            point = new Vector3(track.Position, track.Height + ChestHeight);
            return true;
        }
        _highPlaces ??= [.. _map.PointsOf(MapPointKind.Vantage).Concat(_map.PointsOf(MapPointKind.Interest)).Select(p => _map.PointAt(p))];
        Span<int> pick = stackalloc int[32];
        int n = 0;
        for (int i = 0; i < _highPlaces.Length && n < pick.Length; i++)
        {
            Vector3 p = _highPlaces[i];
            if (p.Z < z + HighAbove)
                continue;
            Vector2 to = new(p.X - position.X, p.Y - position.Y);
            float d = to.Length();
            if (d < 12f || d > 60f)
                continue;
            if (MathF.Abs(WrapAngle(MathF.Atan2(to.Y, to.X) - yaw)) > arc)
                continue;
            pick[n++] = i;
        }
        // A few tries for one in sight, at random.
        for (int tries = 0; tries < 3 && n > 0; tries++)
        {
            int k = a.LifeRng.NextInt(n);
            Vector3 p = _highPlaces[pick[k]] + new Vector3(0, 0, ChestHeight);
            if (_map.LineOfSight(eye, p))
            {
                point = p;
                return true;
            }
            pick[k] = pick[--n];
        }
        return false;
    }
}
