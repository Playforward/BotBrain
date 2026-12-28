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

    /// <summary>
    /// A job begun a moment ago is not dropped for another, nor the one just left taken up again, while there is still something
    /// to it: a player on the way somewhere goes on. Seven loops in a hundred were one job, another, and the first again within
    /// ten seconds, and as many a job left as soon as begun (2026-12-28). What cannot wait does not.
    /// </summary>
    internal int KeepsAtIt(Agent a, Vector2 position, ReadOnlySpan<GoalCandidate> candidates, int winner, int remembered)
    {
        NavigationTuning t = _tuning.Navigation;
        if (!t.KeepsItsWay || winner < 0 || a.Goal is Goal.None or Goal.Engage or Goal.Cover or Goal.Mount or Goal.Drive)
            return winner;
        Goal job = a.Goal == Goal.Guard ? Goal.Objective : a.Goal, next = candidates[winner].Goal == Goal.Guard ? Goal.Objective : candidates[winner].Goal;
        if (job == next || CannotWait(a, candidates[winner]))
            return winner;
        float own = a.Mind.Own("keeps_at_it", 0.7f, 1.4f);
        if (_now - a.Nav.JobSince >= t.JobKeepS * own && !(next == a.Nav.LeftJob && _now - a.Nav.LeftJobAt < t.JobLeftS * own)
            && !(PlaceOf(a, candidates[winner], remembered) is { } place && Nav.WayLeadsBack(a, position, place))) // walked past it: not back for it
            return winner;
        for (int i = 0; i < candidates.Length; i++)
        {
            if ((candidates[i].Goal == Goal.Guard ? Goal.Objective : candidates[i].Goal) != job || candidates[i].Score <= 0.02f)
                continue;
            Stats.JobsKept++;
            return i;
        }
        return winner; // nothing left of the old one
    }

    /// <summary>
    /// A post is for so long once it is reached. The time ran from when it was drawn, 6 to 20 seconds, so on a longer walk it was
    /// over before it got there, and another drawn, as often as not behind it (2026-12-28).
    /// </summary>
    internal void KeepPostOnTheWay(Agent a, Vector2 position)
    {
        if (_tuning.Navigation.KeepsItsWay && a.Objectives.HasPost && _now >= a.Objectives.PostUntil - 1 && a.Nav.StuckRun == 0
            && Vector2.DistanceSquared(position, a.Objectives.PostPoint) > 2.5f * 2.5f && Nav.WalksToward(a, a.Nav.Steer - position))
            a.Objectives.PostUntil = _now + IndivRange(a, 4f, 9f);
    }

    private bool CannotWait(Agent a, in GoalCandidate c) => c.Goal switch
    {
        Goal.Assist or Goal.Carry or Goal.Resupply => true,
        Goal.Hunt => a.Hunting.Reason == HuntReason.Company, // friends keep together
        Goal.Charge => c.FlagPayload,
        Goal.Objective or Goal.Guard => PlaysSite(a) && (StanceOf(a.Objectives.Site, a.Team) is Stance.Stop or Stance.Guard || OrderedSiteFor(a) == a.Objectives.Site) || Ctx.Pushing(a),
        _ => false,
    };

    /// <summary>What each thing it could do instead is worth, with where it lies counted in: not back the way it came for a trifle.</summary>
    private void CountTurningBack(Agent a, Vector2 position, Span<GoalCandidate> candidates, int remembered)
    {
        NavigationTuning t = _tuning.Navigation;
        if (!t.StopCircling && !t.KeepsItsWay)
            return;
        for (int i = 0; i < candidates.Length; i++)
        {
            ref GoalCandidate c = ref candidates[i];
            if (c.Score <= 0 || c.Goal == a.Goal && !(c.Goal is Goal.Repair && c.IntPayload != a.Objectives.RepairSite))
                continue;
            Vector2? place = PlaceOf(a, c, remembered);
            if (place is { } at)
                c.Score *= t.KeepsItsWay ? Nav.WayLeadsBack(a, position, at) ? t.TurnRoundWorth : 1f : Nav.Behind(a, position, at);
        }
    }

    /// <summary>Where a thing it could do lies; null when that is not known, or does not matter.</summary>
    private Vector2? PlaceOf(Agent a, in GoalCandidate c, int remembered) => c.Goal switch
    {
        Goal.Repair when (uint)c.IntPayload < (uint)_repairs.Length => _repairs[c.IntPayload].Position,
        Goal.Charge when !c.FlagPayload && (uint)c.IntPayload < (uint)_repairs.Length => _repairs[c.IntPayload].Position,
        Goal.Objective or Goal.Guard when (uint)a.Objectives.Site < (uint)_sites.Length && StanceOf(a.Objectives.Site, a.Team) != Stance.Stop => _sites[a.Objectives.Site].Stand,
        Goal.Hunt when a.Hunting.Reason is not (HuntReason.None or HuntReason.Company) => a.Hunting.Point,
        Goal.Camp when a.Camping.Spot >= 0 => Ctx.CampPoints![a.Camping.Spot].Position,
        Goal.Investigate when remembered >= 0 => a.Perception.Tracks[remembered].Position,
        _ => null,
    };
}
