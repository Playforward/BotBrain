using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>
    /// Whether an enemy is believed within reach, metres: seen now, or
    /// remembered from no longer ago than <paramref name="fresh"/> seconds
    /// (a memory from ten seconds back does not stop a player topping up).
    /// </summary>
    internal bool BelievedEnemyNear(Agent a, Vector2 position, float reach, float fresh)
    {
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
            if (track.State is not (TrackState.Visible or TrackState.Lost))
                continue;
            if (track.State == TrackState.Lost && Now - track.SeenAt >= fresh)
                continue;
            // Distances from where they are believed to be, not the stale last-sight range.
            if (Vector2.DistanceSquared(track.Position, position) < reach * reach)
                return true;
        }
        return false;
    }

    // ---- the fight's feet  --------------------------------
    // Measured before this change: a fighting bot pushed its stick
    // into railings, low walls and edges toward an enemy it could see and
    // stood there with its legs running (157-932 s a run, 13% of fight time
    // on the 63-bot sver match); 16-17% of fight time was full-stick
    // strafing with no enemy in view; and the moving half of a fight sat on
    // two fixed angles (45 and 90 degrees off the eyes) at full stick.

    /// <summary>How far ahead a fight step is checked, metres.</summary>
    internal const float StepProbe = 1.0f;

    /// <summary>How fast this game is played (PaceTuning.cs).</summary>
    internal PaceTuning PaceT => Tuning.Pace;

    internal static Vector2 Rotate(Vector2 v, float angle)
    {
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return new Vector2(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }
}
