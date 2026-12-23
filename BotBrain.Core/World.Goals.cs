namespace BotBrain.Core;

public sealed partial class World
{
    /// <summary>
    /// Single goal-transition entry point: always cleans up the leaving goal's
    /// transient state and initializes the entering goal's state so no orphaned
    /// goal/slot combinations (e.g. Goal.Camp with CampSpot == -1) can linger.
    /// </summary>
    internal void SetGoal(Agent a, Goal next)
    {
        if (next == Goal.Camp && a.CampSpot < 0)
        {
            next = Goal.None;
            a.NeedsDecision = true;
        }
        Goal leaving = a.Goal;
        if (leaving == next)
            return;

        switch (leaving)
        {
            case Goal.Camp:
                if (next != Goal.Engage && a.CampSpot >= 0)
                    ReleaseCampSpot(a);
                break;
            case Goal.Objective:
                a.Interacting = false;
                a.StickThreatUntil = 0;
                a.BypassFireUntil = 0;
                a.BypassFireEntity = 0;
                a.CoveringPlanter = false;
                break;
            case Goal.Guard:
                a.HasPost = false;
                break;
            case Goal.Hold:
                a.HasHoldPoint = false;
                break;
            case Goal.Charge:
                a.ChargeWorkSince = double.NaN;
                break;
            case Goal.Assist:
                a.AssistAtSince = double.NaN;
                break;
            case Goal.Resupply:
                a.SupplyAtSince = double.NaN;
                break;
        }

        a.Goal = next;

        switch (next)
        {
            case Goal.Engage:
                a.SpawnReadyUntil = a.SpawnBeatUntil = 0;
                a.CompanyDrift = default;
                break;
            case Goal.Cover:
            case Goal.Resupply:
            case Goal.Carry:
            case Goal.Assist:
            case Goal.Repair:
            case Goal.Charge:
            case Goal.Investigate:
            case Goal.Camp:
                a.CompanyDrift = default;
                a.HasSteer = false;
                break;
            case Goal.Hunt:
                a.HasSteer = false;
                break;
            case Goal.Guard:
            case Goal.Objective:
                a.HasSteer = false;
                a.HasPost = false;
                break;
        }
    }
}
