using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal MapPoint[]? CampPoints;
    /// <summary>Which agent (by slot) holds each spot for each team; -1 for nobody.</summary>
    private readonly Dictionary<byte, int[]> _campHeld = [];

    internal int[] HeldBy(byte team)
    {
        if (!_campHeld.TryGetValue(team, out int[]? held))
        {
            held = new int[CampPoints!.Length];
            Array.Fill(held, -1);
            _campHeld[team] = held;
        }
        return held;
    }

    /// <summary>Told when an agent gives up its camping spot, and whether it was shot out of it: whoever keeps good spots in mind sets it.</summary>
    internal Action<Agent, bool>? CampLeft;

    /// <summary>Frees the held camp spot without changing Goal (used by SetGoal OnExit and EndCamp).</summary>
    private void ReleaseCampSpot(Agent a, bool burned = false)
    {
        if (a.Camping.Spot < 0)
            return;
        CampLeft?.Invoke(a, burned);
        int[] held = HeldBy(a.Team);
        if (held[a.Camping.Spot] == a.Slot)
            held[a.Camping.Spot] = -1;
        if (burned)
        {
            // Shot from somewhere it could not see: this spot is known now.
            a.Camping.Avoid = a.Camping.Spot;
            a.Camping.AvoidUntil = Now + ByLife(90f);
        }
        a.Camping.Spot = -1;
        a.Camping.There = false;
        a.Camping.CooldownUntil = Now + a.SimRng.Range(15f, 40f);
    }

    /// <summary>Leaves the spot: free for a teammate, and no new camp for a while.</summary>
    internal void EndCamp(Agent a, bool burned = false)
    {
        if (a.Camping.Spot < 0)
            return;
        ReleaseCampSpot(a, burned);
        // Goal.Camp always has a spot. Decide can return without picking a
        // goal (no path searches left this tick), so do not leave Camp behind.
        if (a.Goal == Goal.Camp)
        {
            SetGoal(a, Goal.None);
            a.Nav.HasSteer = false;
        }
        a.NeedsDecision = true;
    }
}
