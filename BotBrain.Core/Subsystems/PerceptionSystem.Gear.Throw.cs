using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class PerceptionSystem
{
    /// <summary>
    /// How clear the view from an eye to a point is through smoke, 0 (cut
    /// off) to 1 (clear); 0 while blinded by a flash. A cloud is the item's
    /// area round its middle, a metre up. It thins sight by how much of it
    /// the line passes through (<see cref="WorldContext.SmokeOpaque"/> of cloud hides
    /// completely), not as a wall, and within <see cref="WorldContext.SmokeSeeThrough"/>
    /// smoke hides nobody. Before 2026-11-24 any line passing a cloud was
    /// cut: in a Darien match a bot inside one saw nobody, even an
    /// enemy 2.5 m away at the same console, for minutes.
    /// </summary>
    internal float GearSight(Agent a, Vector3 eye, Vector3 target)
    {
        if (a.Gear is { } g && _now < g.BlindUntil)
            return 0;
        if (Ctx.Gear.Count == 0 || Vector3.DistanceSquared(eye, target) <= SmokeSeeThrough * SmokeSeeThrough)
            return 1;
        float depth = 0;
        foreach ((int index, GearItem item) in Ctx.SmokeAreas())
        {
            Vector3 c = new(_entities[index].X, _entities[index].Y, _entities[index].Z + 1f);
            depth += Chord(eye, target, c, MathF.Max(1f, item.Spec.AreaM));
        }
        return Math.Clamp(1f - depth / SmokeOpaque, 0f, 1f);
    }
}
