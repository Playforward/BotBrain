using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Core;

/// <summary>
/// Helpers for the signature quirks. Each quirk's behaviour lives
/// in the hook that already runs it — the post-kill beat, the travel texture,
/// the roam pause, the camp and post and roam-point weights — so this file
/// holds only what several quirks share: side-of-the-heading walkability
/// samples (wall_hugger, zigzag_open), floor questions (high_ground) and the
/// team's contact history at a place (prefire_corners).
/// </summary>
public sealed partial class World
{
    /// <summary>high_ground: a point this far above the floor around it is "up there" (its surroundings at least 3 m below [guess]).</summary>
    private const float HighGroundAbove = 3f;
    /// <summary>high_ground: the weight a perch gets over an ordinary spot, for this bot only.</summary>
    private const float HighGroundWeight = 2.5f;
    /// <summary>prefire_corners: how near a blind corner's far leg a team contact counts (metres), and how long ago (seconds) it still does.</summary>
    private const float PrefireContactReach = 12f;
    private double PrefireContactWindow => ByLife(90);
    /// <summary>favourite_spot: how hard the fixed point pulls over the other roam points, this bot only; its weight also ignores the bot's front-line habit (the fight heat still applies). ×6 [guess: enough to beat the lane habits' lognormal spread without making the bot a turret].</summary>
    private const float FavouriteWeight = 6f;

    private bool[]? _roamPerched;
    private bool[]? _campPerched;

    /// <summary>
    /// Which side of a heading has the nearer wall, sampled 2, 4 and 8 m out
    /// to each side on walkability (wall_hugger steers by it; zigzag_open
    /// calls ground with no blocked sample either side "open"). Nearer counts
    /// more. Runs on the steering-refresh cadence, never per tick.
    /// </summary>
    private void SampleSides(Agent a, Vector2 position, float z, Vector2 heading)
    {
        Vector2 right = new(heading.Y, -heading.X);
        float rightScore = 0, leftScore = 0;
        bool blocked4 = false;
        int blocked8 = 0;
        ReadOnlySpan<float> reach = [2f, 4f, 8f];
        ReadOnlySpan<float> weight = [3f, 2f, 1f];
        for (int k = 0; k < reach.Length; k++)
        {
            if (!MapStandable(new Vector3(position + right * reach[k], z), team: a.Team))
            {
                rightScore += weight[k];
                if (k == 1) blocked4 = true;
                if (k == 2) blocked8++;
            }
            if (!MapStandable(new Vector3(position - right * reach[k], z), team: a.Team))
            {
                leftScore += weight[k];
                if (k == 1) blocked4 = true;
                if (k == 2) blocked8++;
            }
        }
        // zigzag_open (repaired 2026-11-18): "open" used to mean no blocked
        // sample at all — on real maps, with buildings a step or two off the
        // line, that almost never held, so the carriers' sine ran on a
        // sliver of ground and drowned under the wander noise (
        // review: sway sd inside the controls' range, zero crossings).
        // Open ground now means nothing within 4 m either side and clear at
        // 8 m too. The middle loosening (near pair only, one far blocked)
        // let the sine run against walls: the sanity match's stuck
        // recoveries went to 42 (2.1× the expected 20). With 4 m + 8 m clear
        // the sanity match reads 71 kills, 37.8% hits, 32 stuck. Corridors
        // still walk straight: the texture never steers into a wall
        // (World.Skills.cs Travel checks the blended direction a step
        // ahead).
        a.ZigOpen = !blocked4 && blocked8 == 0;
        a.WallSide = rightScore > leftScore ? 1f : leftScore > rightScore ? -1f : 0f;
    }

    /// <summary>The floor near a point, within about a metre and a half under to four over <paramref name="z"/>; the grid's ground where there is no mesh. False when the map says nothing.</summary>
    private bool FloorAbout(Vector2 p, float z, out float floor)
    {
        if (_map.Nav is { } nav)
        {
            if (nav.Floor(new Vector3(p, z + 1.5f), out _, out Vector3 found, across: 2f, below: 2.5f, above: 2.5f))
            {
                floor = found.Z;
                return true;
            }
            floor = z;
            return false;
        }
        if (_map.HasGround)
        {
            floor = _map.GroundAt(p);
            return true;
        }
        floor = z;
        return false;
    }

    /// <summary>The floor a little below <paramref name="z"/> (between 3 and 6 m under it), for the perched check; false when there is none there.</summary>
    private bool FloorBelow(Vector2 p, float z, out float floor)
    {
        if (_map.Nav is { } nav)
        {
            if (nav.Floor(new Vector3(p, z - 4.5f), out _, out Vector3 found, across: 2f, below: 1.5f, above: 1.5f))
            {
                floor = found.Z;
                return true;
            }
            floor = z;
            return false;
        }
        if (_map.HasGround)
        {
            floor = _map.GroundAt(p);
            return true;
        }
        floor = z;
        return false;
    }

    /// <summary>
    /// Whether a map point stands <see cref="HighGroundAbove"/> or more above
    /// what surrounds it (high_ground): eight floor samples 5 m out, at most
    /// one of them level with the point. Worked out once per map per point
    /// list — the points never move.
    /// </summary>
    private bool[] PerchedFor(MapPoint[] points)
    {
        bool[] perched = new bool[points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            Vector3 at = _map.PointAt(points[i]);
            int low = 0, samples = 0;
            for (int k = 0; k < 8; k++)
            {
                float yaw = k * MathF.PI / 4;
                Vector2 p = new(at.X + MathF.Cos(yaw) * 5f, at.Y + MathF.Sin(yaw) * 5f);
                if (!FloorBelow(p, at.Z, out float floor))
                    continue;
                samples++;
                if (floor <= at.Z - HighGroundAbove)
                    low++;
            }
            perched[i] = samples >= 4 && low >= samples - 1;
        }
        return perched;
    }

    /// <summary>The perched flags of the roam points, worked out the first time a high_ground bot roams.</summary>
    private bool[] RoamPerched()
    {
        if (_roamPerched is null)
            _roamPerched = PerchedFor(_roamPoints);
        return _roamPerched;
    }

    /// <summary>The perched flags of the camp spots, worked out the first time a high_ground bot camps.</summary>
    private bool[] CampPerched()
    {
        if (_campPerched is null)
            _campPerched = PerchedFor(_campPoints!);
        return _campPerched;
    }

    /// <summary>
    /// Whether the team had a contact within reach of a place within the last
    /// window seconds — older than the shared memory's 25 s fade, like a
    /// player's "someone was there a minute ago" feeling (prefire_corners
    /// reads it at blind corners).
    /// </summary>
    private bool RecentContactNear(byte team, Vector2 position, float reach, double window, float z = float.NaN)
    {
        foreach (Contact c in _contacts)
        {
            if (c.Team != team || _now - c.At > window)
                continue;
            if (ApartSquared(c.Position, c.Z, position, z) < reach * reach)
                return true;
        }
        return false;
    }
}
