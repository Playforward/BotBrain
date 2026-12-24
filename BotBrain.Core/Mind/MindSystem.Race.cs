using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{

    internal RacePosture PostureOf(byte team) => Ctx.PostureOfTeam[team];

    /// <summary>What a player wants of a kill race: what it would have wanted of an objective, put to ground and kills instead.</summary>
    private void RaceWants(Agent a, Span<float> w)
    {
        ref float take = ref w[(int)PlanKind.Take], patrol = ref w[(int)PlanKind.Patrol];
        w[(int)PlanKind.HoldArea] = 0.6f * take + patrol;
        w[(int)PlanKind.CutOff] = 0.4f * take + 0.5f * w[(int)PlanKind.Raid];
        w[(int)PlanKind.Prowl] += 1f;
        w[(int)PlanKind.StickWith] += 0.8f;
        take = patrol = 0;

        float cares = 0.4f + 0.6f * a.Char.Dutiful;
        void Lean(Span<float> to, PlanKind kind, float by) => to[(int)kind] *= 1f + (by - 1f) * cares;
        switch (PostureOf(a.Team))
        {
            case RacePosture.Ahead:
                Lean(w, PlanKind.HoldArea, 1.6f);
                Lean(w, PlanKind.HoldSpot, 1.4f);
                Lean(w, PlanKind.StickWith, 1.3f);
                Lean(w, PlanKind.Prowl, 0.7f);
                Lean(w, PlanKind.Raid, 0.4f);
                break;
            case RacePosture.Behind:
                Lean(w, PlanKind.Prowl, 1.7f);
                Lean(w, PlanKind.Raid, 1.4f);
                Lean(w, PlanKind.CutOff, 1.4f);
                Lean(w, PlanKind.HoldArea, 0.7f);
                Lean(w, PlanKind.HoldSpot, 0.3f);
                break;
        }
    }
}
