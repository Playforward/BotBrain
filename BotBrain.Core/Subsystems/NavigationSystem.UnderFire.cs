using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class NavigationSystem
{
    /// <summary>Where each side's players have lately fallen, whatever killed them.</summary>
    internal readonly Queue<(byte Team, Vector2 At, double When)> Falls = [];

    /// <summary>The ground its side has just been falling on, for a way's danger: weighed there by how much this player minds it.</summary>
    private void AddFallHeat(Agent a, List<(Vector2, float)> heat)
    {
        foreach ((byte team, Vector2 at, double when) in Falls)
            if (team == a.Team && _now - when < 3 * SeeT.FallFadeS)
                heat.Add((at, 0.5f * MathF.Exp(-(float)((_now - when) / SeeT.FallFadeS))));
    }
}
