using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Feelings: three running levels per bot (anger, fear, pride), each 0 to 1,
/// raised by what happens to it and fading at its own pace. The moods
/// (MindSystem.Moods.cs) are the rare, named states two quick deaths or kills
/// bring; these run under them all match, so the same death leaves one bot
/// furious, one shaken and one untouched.
/// <para>What a bot feels depends on its temperament, worked out from its
/// persona (<see cref="MindSystem.Temperament"/>), not on what happened alone. What it
/// does about it: enough of a push or of a fright moves its way of attacking
/// and defending one step (a camper that snaps comes out; a rusher that has
/// had enough hangs back), and its chases, hunts, camps, ducks and pace lean
/// with it. Everything here is [guess] and goes neutral with
/// <c>individuality.feelings.enabled</c> or <c>individuality.enabled</c> off.</para>
/// <para>Draws are keyed hashes only, never SimRng: feelings change nothing
/// in another bot's random stream.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>Which band it defends in right now: its own, one out when it is up for it, one in when it is shaken. A Holder keeps its lane whatever it feels.</summary>
    internal PostBand BandNow(Agent a)
    {
        PostBand own = a.Mind.GoalBand(a.Mind.BandOf);
        if (a.Mind.FeltShift == 0 || !Mind.FeelingsOn || a.Mind.Cast == CastKind.Holder)
            return own;
        return a.Mind.FeltShift > 0 ? BandOutward(own) : BandInward(own);
    }

    /// <summary>
    /// Whether enough of its side is on its objective without it: a player
    /// goes its own way when the others have it in hand, not when it is one
    /// of the few there. Counts the living who are walking there, standing
    /// there or fighting near it.
    /// </summary>
    internal bool CrewHasIt(Agent a) => CrewHasIt(a, 1f);

    /// <summary>The same, with a smaller crew asked for: calling someone back takes a real shortage, not one death.</summary>
    private bool CrewHasIt(Agent a, float share)
    {
        if (!PlaysSite(a))
            return true;
        int sent = 0, on = 0;
        foreach (Agent o in _agents)
        {
            if (o == a || o.Team != a.Team || o.Objectives.Site != a.Objectives.Site || o.Objectives.Role is not (Role.Defender or Role.Attacker))
                continue;
            sent++;
            if (o.Alive && o.EntityIndex >= 0 && _now >= o.Felt.ErrandUntil
                && (o.Goal is Goal.Objective or Goal.Guard
                    || Vector2.DistanceSquared(PositionOf(o.EntityIndex), _sites[a.Objectives.Site].Stand) < Ctx.BySite(_sites[a.Objectives.Site], 50f) * Ctx.BySite(_sites[a.Objectives.Site], 50f)))
                on++;
        }
        return on >= FeelT.CrewAtLeast * share && on >= FeelT.CrewShare * share * sent;
    }

    /// <summary>
    /// Whether a bot with an objective is off on its own business right now:
    /// it roams (its favourite spots, its lanes, its stops) instead of walking
    /// there. Begun only on a far and quiet walk to an objective nobody is
    /// taking off its side, never against an order it heeds, and by no more
    /// than <see cref="FeelingsTuning.ErrandTeamShare"/> of a side at once, and only while others have the
    /// objective in hand (<see cref="CrewHasIt"/>);
    /// over when its time is up or a claim has to be stopped.
    /// </summary>
    private bool OnOwnErrand(Agent a, Vector2 position)
    {
        if (!Mind.FeelingsOn || !PlaysSite(a) || _zones.Length > 0)
            return false;
        if (a.Mind.CompanyLead is { } lead) // off when its friend is off (ShooterModule.Company.cs)
            a.Felt.ErrandUntil = lead.Felt.ErrandUntil > _now && CrewHasIt(a) ? lead.Felt.ErrandUntil : 0;
        if (_now < a.Felt.ErrandUntil)
        {
            if (StanceOf(a.Objectives.Site, a.Team) != Stance.Stop && OrderedSiteFor(a) < 0 && !Ctx.Pushing(a))
                return true;
            a.Felt.ErrandUntil = 0;
            return false;
        }
        if (_now < a.Felt.ErrandThinkAt || !WalksOwnWay(a, position) || a.Mind.CompanyLead is not null)
            return false;
        a.Felt.ErrandThinkAt = _now + IndivRange(a, 10f, 22f);
        if (!CrewHasIt(a))
            return false;
        // One who likes to sit and wait looks for its spot now, on the way: a spot by
        // the objective it was sent to, so it still plays it, its own way. Without
        // this only an arrival at a roam point asked, and a bot with an objective never roams.
        if (a.Mind.Camper >= FeelT.CamperAt)
        {
            ConsiderCamping(a, position);
            return false;
        }
        if (Ctx.IndivFloat(a) >= a.Mind.Independence || OrderedSiteFor(a) >= 0 || !Nav.EnsureRoamFields())
            return false;
        int side = 0, away = 0;
        foreach (Agent o in _agents)
        {
            if (o.Team != a.Team)
                continue;
            side++;
            if (_now < o.Felt.ErrandUntil)
                away++;
        }
        if (away + 1 > FeelT.ErrandTeamShare * side)
            return false;
        float length = IndivRange(a, FeelT.ErrandMinS, FeelT.ErrandMaxS);
        a.Felt.ErrandUntil = _now + length;
        a.Felt.ErrandThinkAt = a.Felt.ErrandUntil + IndivRange(a, 30f, 70f);
        a.Objectives.RoamTarget = -1;
        Stats.OwnErrands++;
        Mind.RecordIndividual(a, "own_business", $"{length:F0} s", $"independence {a.Mind.Independence:F2}");
        return true;
    }

    /// <summary>
    /// How much of a hunt far from its objective is left to a bot with one:
    /// 0.35 for most, more for those who play for the fights.
    /// </summary>
    private float FarHuntShare(Agent a) => !Mind.FeelingsOn || !CrewHasIt(a) ? 0.35f : a.Mind.Archetype switch
    {
        PlayArchetype.Menace => 0.9f,
        PlayArchetype.Duelist or PlayArchetype.Flanker => 0.75f,
        PlayArchetype.Rusher or PlayArchetype.Wildcard => 0.55f,
        PlayArchetype.Breacher or PlayArchetype.Medic => 0.2f,
        _ => 0.35f,
    };

    // ---- The walk to work. ----

    /// <summary>
    /// Whether a walk to an objective is far enough out, and quiet enough, to
    /// be walked its own way: its pace, its line, a stop to look about. Near
    /// the objective, under fire, with an enemy about, on a push, or with a
    /// claim to stop, everyone goes straight there at full speed.
    /// </summary>
    internal bool WalksOwnWay(Agent a, Vector2 position) =>
        Mind.FeelingsOn && a.Goal == Goal.Objective && PlaysSite(a)
        && Vector2.DistanceSquared(position, _sites[a.Objectives.Site].Stand) > FeelT.OwnWalkFromM * FeelT.OwnWalkFromM
        && StanceOf(a.Objectives.Site, a.Team) != Stance.Stop && _sites[a.Objectives.Site].Carry == 0
        && a.Combat.Suppression <= 0 && !Ctx.Pushing(a) && !InSmokeSurge(a, position)
        && !Ctx.BelievedEnemyNear(a, position, Scaled(45f), a.Mind.MemorySeconds);

    /// <summary>
    /// How far out a player leaves the shared way for its own way in: those
    /// who like the long way round, flank or play alone, much earlier.
    /// </summary>
    private float WayInFromFor(Agent a)
    {
        if (!Mind.FeelingsOn)
            return WayInSteerFrom;
        float early = a.Mind.OwnUnit("way_in_early");
        if (a.Social.LoneWolf || a.Mind.Archetype == PlayArchetype.Flanker)
            early = 0.5f + 0.5f * early;
        return WayInSteerFrom + FeelT.OwnWayInExtraM * early * early;
    }
}
