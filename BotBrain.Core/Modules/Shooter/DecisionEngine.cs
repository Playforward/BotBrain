namespace BotBrain.Core;

internal struct AgentBias
{
    public float ChaseMult;
    public float HuntMult;
    public float CampMult;
    public float ObjectiveMult;
    public float Hysteresis;
    public float EngageHoldS;
    public Goal LastWinner;
    public float LastScore;
}

internal struct GoalCandidate
{
    public Goal Goal;
    public float Score;
    public int IntPayload;
    public uint EntityPayload;
    public bool FlagPayload;
}

internal static class DecisionEngine
{
    public static AgentBias ComputeBias(Agent a, TuningProfile tuning, float moodHoldMult)
    {
        AgentBias bias = new()
        {
            ChaseMult = 1f,
            HuntMult = 1f,
            CampMult = 1f,
            ObjectiveMult = 1f,
            Hysteresis = tuning.Archetypes.DecisionHysteresis,
            EngageHoldS = (tuning.Combat.EngageHoldBase + tuning.Combat.EngageHoldAggression * a.Mind.Aggression) * moodHoldMult,
        };
        // Archetype behavioral multipliers [guess].
        switch (a.Mind.Archetype)
        {
            case PlayArchetype.Rusher:
                bias.ChaseMult *= 1.55f;
                bias.HuntMult *= 1.30f;
                bias.CampMult *= 0.25f;
                bias.ObjectiveMult *= 1.15f;
                break;
            case PlayArchetype.Duelist:
                bias.ChaseMult *= 1.30f;
                bias.HuntMult *= 1.35f;
                bias.CampMult *= 0.65f;
                break;
            case PlayArchetype.Camper:
                bias.CampMult *= 1.35f;
                bias.ChaseMult *= 0.35f;
                bias.HuntMult *= 0.30f;
                bias.ObjectiveMult *= 0.80f;
                break;
            case PlayArchetype.Flanker:
                bias.HuntMult *= 1.35f;
                bias.CampMult *= 0.50f;
                break;
            case PlayArchetype.Medic:
                bias.ChaseMult *= 0.55f;
                bias.ObjectiveMult *= 1.15f;
                break;
            case PlayArchetype.Breacher:
                bias.ObjectiveMult *= 1.25f;
                bias.CampMult *= 0.40f;
                break;
            case PlayArchetype.Gearhead:
                bias.CampMult *= 0.75f;
                bias.ObjectiveMult *= 1.10f;
                break;
            case PlayArchetype.Menace:
                bias.ChaseMult *= 1.15f;
                bias.HuntMult *= 1.15f;
                break;
            case PlayArchetype.Casual:
                bias.ChaseMult *= 0.75f;
                bias.ObjectiveMult *= 0.85f;
                break;
        }
        // The Holder keeps its post and lane: a remembered contact far from the site is
        // not its business, and the long-watch spot is worth a little more [guess].
        if (a.Mind.Cast == CastKind.Holder && a.Objectives.Role == Role.Defender)
        {
            bias.ChaseMult *= 0.3f;
            bias.HuntMult *= 0.2f;
            bias.CampMult *= 1.4f;
            bias.ObjectiveMult *= 0.75f;
        }
        return bias;
    }

    public static int PickBest(ReadOnlySpan<GoalCandidate> candidates, Goal currentGoal, float hysteresis)
    {
        float keep = MathF.Max(0.1f, hysteresis);
        int bestIndex = -1;
        float bestScore = 0f;
        for (int i = 0; i < candidates.Length; i++)
        {
            float s = candidates[i].Score;
            if (s <= 0f)
                continue;
            if (candidates[i].Goal == currentGoal)
                s *= keep;
            if (s > bestScore)
            {
                bestScore = s;
                bestIndex = i;
            }
        }
        return bestIndex;
    }
}
