using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    /// <summary>
    /// Notices a bot that walks to and fro or round in circles, and breaks it: the way it was on is dropped, the way in to its
    /// objective it did it on is left alone for a while, and it keeps to what it is on (NavigationSystem.Circling.cs).
    /// </summary>
    private void BreakLoops(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!Nav.CirclingOn)
            return;
        bool busy = a.Goal is Goal.Camp or Goal.Hold || a.Objectives.Interacting
            || a.Goal == Goal.Engage && a.TargetTrack >= 0 && a.Perception.Tracks[a.TargetTrack].State == TrackState.Visible;
        if (!Nav.WentRound(a, position, me.Yaw, busy))
            return;
        NavigationTuning t = _tuning.Navigation;
        // Once is somebody turning round. Dropping the way it is on for that only turned it round again (measured: twice the
        // loops within six seconds of another); the second in a row is somebody who gets nowhere.
        bool again = _now - a.Nav.WentRoundAt < t.CirclingAgainS;
        a.Nav.WentRoundAt = _now;
        a.Nav.SettledUntil = _now + t.CirclingSettleS;
        if (!again)
            return;
        Stats.CirclingRecoveries[(int)a.Goal]++;
        a.Nav.StuckRun++;
        a.Nav.Path.Clear();
        a.Nav.HasSteer = false;
        Nav.DropOwnWay(a, t.CirclingSettleS);
        if (a.Goal != Goal.Objective || (uint)a.Objectives.Site >= (uint)_sites.Length)
            return;
        // The way in it did it on: another next time, and straight in by the objective's own field from here.
        a.Objectives.AvoidWaySite = a.Objectives.Site;
        a.Objectives.AvoidWayBearing = a.Objectives.HasWayIn ? a.Objectives.WayInBearing
            : MathF.Atan2(position.Y - _sites[a.Objectives.Site].Stand.Y, position.X - _sites[a.Objectives.Site].Stand.X);
        a.Objectives.AvoidWayUntil = _now + t.CirclingAvoidS;
        a.Objectives.HasWayIn = false;
        a.Objectives.BackHold = false;
    }

    /// <summary>What each thing it could do instead is worth, with where it lies counted in: not back the way it came for a trifle.</summary>
    private void CountTurningBack(Agent a, Vector2 position, Span<GoalCandidate> candidates, int remembered)
    {
        if (!Nav.CirclingOn)
            return;
        for (int i = 0; i < candidates.Length; i++)
        {
            ref GoalCandidate c = ref candidates[i];
            if (c.Score <= 0 || c.Goal == a.Goal && !(c.Goal is Goal.Repair && c.IntPayload != a.Objectives.RepairSite))
                continue;
            Vector2? place = c.Goal switch
            {
                Goal.Repair when (uint)c.IntPayload < (uint)_repairs.Length => _repairs[c.IntPayload].Position,
                Goal.Charge when !c.FlagPayload && (uint)c.IntPayload < (uint)_repairs.Length => _repairs[c.IntPayload].Position,
                Goal.Objective or Goal.Guard when (uint)a.Objectives.Site < (uint)_sites.Length && StanceOf(a.Objectives.Site, a.Team) != Stance.Stop => _sites[a.Objectives.Site].Stand,
                Goal.Hunt when a.Hunting.Reason is not (HuntReason.None or HuntReason.Company) => a.Hunting.Point,
                Goal.Camp when a.Camping.Spot >= 0 => Ctx.CampPoints![a.Camping.Spot].Position,
                Goal.Investigate when remembered >= 0 => a.Perception.Tracks[remembered].Position,
                _ => null,
            };
            if (place is { } at)
                c.Score *= Nav.Behind(a, position, at);
        }
    }
}
