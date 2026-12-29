namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>
    /// Single goal-transition entry point: always cleans up the leaving goal's
    /// transient state and initializes the entering goal's state so no orphaned
    /// goal/slot combinations (e.g. Goal.Camp with CampSpot == -1) can linger.
    /// </summary>
    internal void SetGoal(Agent a, Goal next)
    {
        if (next == Goal.Camp && a.Camping.Spot < 0)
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
                if (next != Goal.Engage && a.Camping.Spot >= 0)
                    ReleaseCampSpot(a);
                break;
            case Goal.Objective:
                a.Objectives.Interacting = false;
                a.Combat.StickThreatUntil = 0;
                a.Combat.BypassFireUntil = 0;
                a.Combat.BypassFireEntity = 0;
                a.Combat.CoveringPlanter = false;
                break;
            case Goal.Guard:
                a.Objectives.HasPost = false;
                break;
            case Goal.Hold:
                a.Nav.HasHoldPoint = false;
                break;
            case Goal.Charge:
                a.Objectives.ChargeWorkSince = double.NaN;
                a.Combat.StickThreatUntil = 0;
                break;
            case Goal.Assist:
                a.Work.AssistAtSince = double.NaN;
                break;
            case Goal.Resupply:
                a.Supply.AtSince = double.NaN;
                break;
        }

        // Its objective and guarding there are one job; a fight, or taking cover, comes in between and is none.
        Goal left = leaving == Goal.Guard ? Goal.Objective : leaving, job = next == Goal.Guard ? Goal.Objective : next;
        if (left != job)
        {
            if (left is not (Goal.Engage or Goal.Cover or Goal.None))
                (a.Nav.LeftJob, a.Nav.LeftJobAt) = (left, Now);
            a.Nav.JobSince = Now;
        }
        a.Goal = next;

        switch (next)
        {
            case Goal.Engage:
                a.Spawn.ReadyUntil = a.Spawn.BeatUntil = 0;
                a.Social.CompanyDrift = default;
                break;
            case Goal.Cover:
            case Goal.Resupply:
            case Goal.Carry:
            case Goal.Assist:
            case Goal.Repair:
            case Goal.Charge:
            case Goal.Investigate:
            case Goal.Camp:
                a.Social.CompanyDrift = default;
                a.Nav.HasSteer = false;
                break;
            case Goal.Hunt:
                a.Nav.HasSteer = false;
                break;
            case Goal.Guard:
            case Goal.Objective:
                a.Nav.HasSteer = false;
                a.Objectives.HasPost = false;
                break;
        }
    }
}
