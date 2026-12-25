using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Everybody in its own time (V2-E, part 4; <c>individuality.desynced_timing</c>). A side is told of an objective, a push or an order at
/// one instant, and each player takes it in when it next looks at its screen (<see cref="PlayerProfile.HudAttentionDelayS"/>, 0.3 to 5 s).
/// And each reloads by its own habit: some after every fight, some go into the next with what is left. All sizes [guess].
/// </summary>
internal sealed partial class ShooterModule
{
    private bool TimingOn => IndividualityOn && _tuning.Individuality.DesyncedTiming;

    /// <summary>How long until it takes in this piece of news, s.</summary>
    private float TakesItInAfter(Agent a) => a.Mind.HudAttentionDelayS * IndivRange(a, 0.75f, 1.25f);

    /// <summary>When it thinks again about news of an objective: sooner when it stands there and sees it happen.</summary>
    private double HearsOfSite(Agent a, int site)
    {
        bool there = a.EntityIndex >= 0 && (uint)site < (uint)_sites.Length
            && Vector2.DistanceSquared(PositionOf(a.EntityIndex), _sites[site].Stand) < Ctx.BySite(_sites[site], 20f) * Ctx.BySite(_sites[site], 20f);
        return _now + TakesItInAfter(a) * (there ? 0.4f : 1f);
    }

    /// <summary>A call to push in that it will notice in a moment. False: it knows already (its own throw, or nobody waits).</summary>
    private bool HearsOfPushLater(Agent a, int site, PushTrigger trigger, bool its)
    {
        if (!TimingOn || its)
            return false;
        if (!double.IsPositiveInfinity(a.Ways.CueAt))
            return true; // already on its way to it
        a.Ways.CueAt = _now + 0.6f * TakesItInAfter(a);
        a.Ways.CueSite = site;
        a.Ways.CueTrigger = (byte)trigger;
        return true;
    }

    /// <summary>Whatever it was told and has now noticed.</summary>
    private void TakeNewsIn(Agent a)
    {
        if (_now >= a.Ways.CueAt)
        {
            a.Ways.CueAt = double.PositiveInfinity;
            int site = a.Ways.CueSite;
            if ((uint)site < (uint)_sites.Length && a.Objectives.Site == site && a.Objectives.Role == Role.Attacker && StanceOf(site, a.Team) == Stance.Take)
                PushIn(a, site, (PushTrigger)a.Ways.CueTrigger);
        }
        if (_now >= a.Ways.FlockAt)
        {
            a.Ways.FlockAt = double.PositiveInfinity;
            int site = a.Ways.FlockSite;
            if ((uint)site < (uint)_sites.Length && a.Objectives.Site != site && StanceOf(site, a.Team) == Stance.Stop
                && a.Goal is not (Goal.Engage or Goal.Assist or Goal.Repair or Goal.Charge or Goal.Drive or Goal.Mount))
                FlockTo(a, site);
        }
    }

    /// <summary>The moment at a spawn: a side that comes back together does not set off together.</summary>
    private float SpawnBeat(Agent a, float beat) =>
        !TimingOn ? beat : a.Mind.Cast == CastKind.Rusher ? beat + 0.1f * a.Mind.HudAttentionDelayS : 0.6f * beat + 0.4f * MathF.Min(TakesItInAfter(a), 4f);

    /// <summary>Its rounds to top up from, by habit; null for whoever has none to speak of.</summary>
    private float? HabitTopUp(Agent a, float calm)
    {
        if (!TimingOn || MagazineOf(a) is not (> 0 and var magazine))
            return null;
        ResourceHabit habit = a.Mind.ResourceHabit;
        if (habit != ResourceHabit.Normal && ThinksOn && JustKilled(a) && Slips(a, Moment.AfterAKill))
            habit = habit == ResourceHabit.Compulsive ? ResourceHabit.Forgetful : ResourceHabit.Compulsive; // for once
        return habit switch
        {
            // After somebody has gone down, or behind something: nearly full is not full.
            ResourceHabit.Compulsive when JustKilled(a) || a.Combat.HasCover => a.Mind.Own("tops_up_at", 0.70f, 0.80f) * magazine,
            ResourceHabit.Forgetful => MathF.Min(OfMagazine(a, calm), MathF.Max(1f, 0.12f * magazine)),
            _ => null,
        };
    }

    /// <summary>Somebody is down, nobody else is in sight and the magazine is part empty: what it does about that, for the report.</summary>
    private void NoteAfterKill(Agent a)
    {
        if (!TimingOn || !JustKilled(a) || a.Ways.KillWeighed >= a.Combat.PostKillUntil || a.Goal == Goal.Engage || a.Reserve <= 0 || SeesAnyone(a)
            || MagazineOf(a) is not (> 0 and var magazine) || a.Ammo < 0.15f * magazine || a.Ammo > 0.68f * magazine)
            return;
        a.Ways.KillWeighed = a.Combat.PostKillUntil;
        Chose(a, Moment.AfterAKill, a.Ammo < TopUpRounds(a) ? "reloaded" : "went on with what it had");
    }

    private bool JustKilled(Agent a) => a.Combat.PostKillUntil > 0 && _now - a.Combat.PostKillUntil < 4;
}
