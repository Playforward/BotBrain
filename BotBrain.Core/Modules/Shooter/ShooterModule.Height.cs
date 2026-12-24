using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>Up and down: what "near" means where floors lie over each other, and how somebody rising or falling is led (<see cref="HeightTuning"/>).</summary>
internal sealed partial class ShooterModule
{
    /// <summary>Which floor's cell of the enemy map a report belongs to: the one it is within a storey of, else a new one over the same ground.</summary>
    private ulong FlowKeyFor(TeamFlowGrid grid, int cx, int cy, float z)
    {
        if (!Ctx.HeightOn || float.IsNaN(z))
            return FlowKey(cx, cy);
        for (int floor = 0; floor < FlowFloors; floor++)
        {
            ulong key = FlowKey(cx, cy, floor);
            if (!grid.Cells.TryGetValue(key, out FlowCell c) || MathF.Abs(c.Z - z) < HeightT.StoreyM)
                return key;
        }
        return FlowKey(cx, cy, FlowFloors - 1);
    }
}
