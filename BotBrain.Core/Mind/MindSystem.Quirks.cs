using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{

    /// <summary>
    /// Which side of a heading has the nearer wall, sampled 2, 4 and 8 m out
    /// to each side on walkability (wall_hugger steers by it; zigzag_open
    /// calls ground with no blocked sample either side "open"). Nearer counts
    /// more. Runs on the steering-refresh cadence, never per tick.
    /// </summary>
    public void SampleSides(Agent a, Vector2 position, float z, Vector2 heading)
    {
        Vector2 right = new(heading.Y, -heading.X);
        float rightScore = 0, leftScore = 0;
        bool blocked4 = false;
        int blocked8 = 0;
        ReadOnlySpan<float> reach = [2f, 4f, 8f];
        ReadOnlySpan<float> weight = [3f, 2f, 1f];
        for (int k = 0; k < reach.Length; k++)
        {
            if (!Nav.MapStandable(new Vector3(position + right * reach[k], z), team: a.Team))
            {
                rightScore += weight[k];
                if (k == 1) blocked4 = true;
                if (k == 2) blocked8++;
            }
            if (!Nav.MapStandable(new Vector3(position - right * reach[k], z), team: a.Team))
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
        // (ShooterModule.Skills.cs Travel checks the blended direction a step
        // ahead).
        a.Quirk.ZigOpen = !blocked4 && blocked8 == 0;
        a.Quirk.WallSide = rightScore > leftScore ? 1f : leftScore > rightScore ? -1f : 0f;
    }
}
