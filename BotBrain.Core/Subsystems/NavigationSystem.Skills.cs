using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class NavigationSystem
{
    /// <summary>Whether a short step from here along <paramref name="dir"/> is open (the height-taking, mesh-aware check).</summary>
    internal bool StepOpen(Vector2 position, float z, Vector2 dir, int team)
    {
        if (!MapClearPath(new Vector3(position, z), new Vector3(position + dir * StepProbe, z), team: team))
            return false;
        if (_map.Nav is not null)
            return true;
        // On a grid (no mesh, one floor) the body also stops at ledges and
        // one-way steps, which the line test does not see: walk the step the
        // way the body does, sliding included, and see how far it gets.
        Vector2 at = position;
        for (int i = 0; i < 4; i++)
            at = _map.Move(at, at + dir * (StepProbe / 4));
        if (Vector2.Dot(at - position, dir) <= 0.6f * StepProbe)
            return false;
        // And back: a step down a one-way ledge is open to the body but can
        // leave the bot in a pocket with no route out, standing there for the
        // rest of the match (first after bench: three statues on
        // one level after fights at ledges). Nobody fights their way off a ledge.
        Vector2 back = at;
        for (int i = 0; i < 4; i++)
            back = _map.Move(back, back - dir * (StepProbe / 4));
        return Vector2.DistanceSquared(back, position) < 0.4f * 0.4f;
    }
}
