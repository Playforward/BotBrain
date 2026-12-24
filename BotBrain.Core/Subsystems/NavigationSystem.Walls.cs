using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.Core;

/// <summary>
/// Feeling a wall. A person whose stick is pushed and whose view does not move
/// slides along whatever it is within a moment; a bot pushed on until the
/// stuck check looked, a second later, and then stepped to a side at random.
/// Whatever the reason (a corner cut short, a ledge, a parked vehicle, a drift
/// into a wall), the feet find the open side by themselves.
/// </summary>
internal sealed partial class NavigationSystem
{
    /// <summary>[guess] How long the stick is pushed with next to nothing gained before the wall is felt, and how long a step along it lasts, seconds.</summary>
    private const double WedgeFeltS = 0.3, WallStepS = 0.45;
    /// <summary>[guess] The turns tried to get along it, in order, nearest to the way it was going first (radians).</summary>
    private static readonly float[] WallTurns = [0.5f, 1f, 1.57f, 2.2f, 2.8f];

    internal void FeelTheWall(Agent a, Vector2 position, float z)
    {
        ref NavState n = ref a.Nav;
        // Fights have footwork of their own that never steps into a wall (FightMove); at work or in a seat it stands on purpose.
        if (a.Intent.Speed < 0.25f || a.Intent.Move.LengthSquared() < 0.01f || a.Goal == Goal.Engage || a.Intent.Interact)
        {
            n.WedgeSince = 0;
            n.WallStepUntil = 0;
            return;
        }
        Vector2 way = Vector2.Normalize(a.Intent.Move);
        if (_now < n.WallStepUntil)
        {
            if (StepOpen(position, z, n.WallStep, a.Team))
                a.Intent.Move = n.WallStep;
            else
                n.WallStepUntil = 0;
            return;
        }
        // Gained is what brings it on the way it pushes, or right away from the spot: pushing now this way, now that, is not.
        if (n.WedgeSince <= 0 || Vector2.Dot(position - n.WedgeAt, n.WedgeWay) > 0.12f || Vector2.DistanceSquared(position, n.WedgeAt) > 0.35f * 0.35f)
        {
            (n.WedgeAt, n.WedgeWay, n.WedgeSince) = (position, way, _now);
            return;
        }
        if (_now - n.WedgeSince < (Vector2.Dot(way, n.WedgeWay) < 0.7f ? 2 * WedgeFeltS : WedgeFeltS)) // turning round takes a moment
            return;
        n.WedgeSince = 0;
        Stats.WallsFelt++;
        Vector2 step = default;
        // A ledge to step off beside it: to where it goes down, then over.
        if (_map.Nav is { } nav && nav.TraversalLinkAt(new Vector3(position, z), 1.6f, out TraversalLink link, NavMap.IsWalkOffLink, way, 0.2f) && !link.Up)
        {
            Vector2 to = new Vector2(link.Start.X, link.Start.Y) - position;
            step = to.Length() > 0.35f ? to : link.Across;
            if (step.LengthSquared() > 1e-4f)
            {
                a.Intent.Move = Vector2.Normalize(step);
                return;
            }
        }
        float side = a.P.PassingSide != 0 ? a.P.PassingSide : (a.Slot & 1) == 0 ? 1f : -1f;
        foreach (float turn in WallTurns)
        {
            Vector2 near = Rotate(way, side * turn), far = Rotate(way, -side * turn);
            if (StepOpen(position, z, near, a.Team))
                step = near;
            else if (StepOpen(position, z, far, a.Team))
                step = far;
            else
                continue;
            break;
        }
        // What it was steering at cannot be walked to from here: a new way, from here.
        Vector3 feet = Feet(a);
        if (a.Nav.HasSteer && !MapOpenLine(feet, new Vector3(a.Nav.Steer, feet.Z)))
        {
            a.Nav.Path.Clear();
            DropOwnWay(a, a.Way.Points.Count > 0 ? 2f : 0f); // asks for one of its own from here
            a.Nav.HasSteer = false;
        }
        if (step == default)
            return;
        (n.WallStep, n.WallStepUntil) = (step, _now + WallStepS);
        a.Intent.Move = step;
    }
}
