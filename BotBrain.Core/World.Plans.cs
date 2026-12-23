using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>What a player is set on for the next minute or two, on the way to what it wants from the match.</summary>
public enum PlanKind : byte
{
    None,
    /// <summary>Take (or stop them taking) the objective it plays, and stay with it until it is done.</summary>
    Take,
    /// <summary>Keep moving round its objective, looking for whoever is sniffing about.</summary>
    Patrol,
    /// <summary>Get one particular player: usually whoever keeps killing it.</summary>
    HuntPlayer,
    /// <summary>Fight up by the enemy's spawn.</summary>
    Raid,
    /// <summary>Wherever the fighting is.</summary>
    Prowl,
    /// <summary>Mend what its side has lost.</summary>
    Fix,
    /// <summary>Blow up something of theirs.</summary>
    Wreck,
    /// <summary>Go where one teammate goes.</summary>
    StickWith,
    /// <summary>Find a good spot and sit in it.</summary>
    HoldSpot,
    /// <summary>Have a look round.</summary>
    Wander,
    /// <summary>In a match won by kills: hold the busy part of the map, moving about in it (World.Race.cs).</summary>
    HoldArea,
    /// <summary>Catch them on their way back from their spawn (World.Race.cs).</summary>
    CutOff,
}

/// <summary>
/// Goals in three layers. The long one is what a player wants out of the match
/// (<see cref="MatchAgenda"/>, World.Agendas.cs). Here is the middle one: the
/// <see cref="PlanKind"/> it is set on for a minute or two because of that. The
/// short one is the <see cref="Goal"/> Decide weighs from moment to moment.
/// <para>A plan is more than a lean on the scores: a player off on a plan of its
/// own hardly considers its objective until the plan is done, has failed or is
/// given up. What keeps a side from falling apart: only so many of it are away
/// at once, only while enough others have the objective in hand
/// (<see cref="CrewHasIt"/>), and most come back when it is being taken.</para>
/// <para>Draws are keyed hashes, never SimRng. All sizes [guess]. With
/// <c>individuality.plans.enabled</c> off nothing here runs.</para>
/// </summary>
public sealed partial class World
{
    private PlansTuning PlanT => _tuning.Individuality.Plans;
    private bool PlansOn => IndividualityOn && PlanT.Enabled;
    internal const int PlanKinds = 13;

    /// <summary>A trait as it is right now: its own, moved by how it feels and by a slow drift of its own through the match.</summary>
    internal float TraitNow(Agent a, float trait, float withDrive = 0f)
    {
        float drift = MathF.Sin((float)(_now - _startedAt) / 47f + PersonaHash.Float(a.P.Seed, "char_drift", 0f, 6.28f));
        return Math.Clamp(trait + withDrive * FeltDrive(a) + 0.12f * drift, 0f, 1f);
    }

    /// <summary>Whether its plan takes it away from the objective it was given.</summary>
    internal bool PlanAway(Agent a) => a.Plan switch
    {
        PlanKind.HuntPlayer or PlanKind.Raid or PlanKind.Prowl or PlanKind.Wander or PlanKind.CutOff or PlanKind.HoldArea => true,
        PlanKind.Patrol => PlaysSite(a) ? !Defends(a) : PlaysZone(a),
        _ => false,
    };

    /// <summary>How it attacks, by what it wants from the match: over its own nature.</summary>
    private AttackManner GoalManner(Agent a, AttackManner own) => !PlansOn ? own : a.Agenda switch
    {
        MatchAgenda.Raider or MatchAgenda.TopScorer => AttackManner.Rush,
        MatchAgenda.StatProtector or MatchAgenda.BacklineDuelist => AttackManner.HangBack,
        _ => own,
    };

    /// <summary>Where it stands when it defends, by what it wants from the match: out where the enemy comes from, or close in.</summary>
    private PostBand GoalBand(Agent a, PostBand own) => !PlansOn || a.P.Cast == CastKind.Holder ? own : a.Agenda switch
    {
        MatchAgenda.Raider or MatchAgenda.TopScorer or MatchAgenda.GrudgeHunter => PostBand.Forward,
        MatchAgenda.BacklineDuelist or MatchAgenda.Watchdog => PostBand.Off,
        MatchAgenda.Strategist or MatchAgenda.Fixer => PostBand.On,
        _ => own,
    };

    private bool Defends(Agent a) => StanceOf(a.Site, a.Team) is Stance.Hold or Stance.Calm or Stance.Guard;

    /// <summary>Called back: its objective is being taken, and it is near enough or dutiful enough to care.</summary>
    private bool PlanCalledBack(Agent a, Vector2 position)
    {
        if (PlaysZone(a))
            return ZoneCallsBack(a);
        if (!PlaysSite(a))
            return false;
        if (OrderedSiteFor(a) >= 0 || Pushing(a))
            return true;
        return StanceOf(a.Site, a.Team) == Stance.Stop
            && (a.Char.Dutiful > 0.25f || Vector2.DistanceSquared(position, _sites[a.Site].Stand) < BySite(_sites[a.Site], 60f) * BySite(_sites[a.Site], 60f));
    }

    /// <summary>Once a decision, on foot: is the plan done, failed or worn out; if there is none, what next; and the next leg of it.</summary>
    private void ReviewPlan(Agent a, Vector2 position)
    {
        if (!PlansOn || _zones.Length > 0 && !PlaysZone(a))
            return;
        if (a.Plan != PlanKind.None)
        {
            if (_now >= a.PlanUntil)
                EndPlan(a, "enough of that");
            else if (PlaysZone(a) ? a.Plan == PlanKind.Take && !ZoneToTake(a) : a.Plan == PlanKind.Take && (!PlaysSite(a) || a.Site != a.PlanSite || StanceOf(a.PlanSite, a.Team) is not (Stance.Take or Stance.Stop)))
                EndPlan(a, (uint)a.PlanSite < (uint)_sites.Length && _sites[a.PlanSite].Owner == a.Team ? "took it" : "no longer to take");
            else if (a.Plan == PlanKind.Fix && !AnythingToFix(a) || a.Plan == PlanKind.Wreck && !AnythingToWreck(a))
                EndPlan(a, "nothing left to do");
            else if (a.Plan == PlanKind.StickWith && MateToStickWith(a) is null)
                EndPlan(a, "lost them");
            else if (PlaysZone(a) && PlanAway(a) && ZoneCallsBack(a) && a.Char.Dutiful > 0.15f)
                EndPlan(a, "nobody on the zone");
            else if (PlanAway(a) && a.Plan != PlanKind.HuntPlayer && PlaysSite(a) && !CrewHasIt(a, 0.5f) && a.Char.Dutiful > 0.15f)
                EndPlan(a, "too few on the objective");
        }
        if (a.Plan == PlanKind.None && _now >= a.PlanThinkAt)
            PickPlan(a, position);
        if (a.Plan != PlanKind.None && a.Hunt == HuntReason.None && a.Goal is not (Goal.Engage or Goal.Cover or Goal.Assist or Goal.Repair or Goal.Charge)
            && _now >= a.PlanLegAt && !PlanCalledBack(a, position))
            NextPlanLeg(a, position);
    }

    private void EndPlan(Agent a, string why)
    {
        if (a.Plan == PlanKind.None)
            return;
        RecordIndividual(a, "plan_end", a.Plan.ToString(), why);
        if (a.Hunt == HuntReason.Plan)
            a.Hunt = HuntReason.None;
        a.LastPlan = a.Plan;
        a.Plan = PlanKind.None;
        a.PlanEntity = 0;
        a.PlanNote = null;
        a.PlanThinkAt = _now + IndivRange(a, 3f, 12f);
        a.NeedsDecision = true;
    }

    /// <summary>A plan came off: it is pleased, and on to the next.</summary>
    private void PlanDone(Agent a, string why)
    {
        Stats.PlansDone++;
        Feel(a, why, pride: 0.2f);
        EndPlan(a, why);
    }

    /// <summary>A death: the stubborn go again, the others think of something else.</summary>
    private void PlanDeath(Agent a)
    {
        if (a.Plan == PlanKind.None)
            return;
        if (++a.PlanDeaths <= 1 + (int)(3f * a.Char.Stubborn))
            return;
        Stats.PlansGivenUp++;
        EndPlan(a, $"died {a.PlanDeaths} times at it");
    }

    internal void PlanDeathForTest(Agent a) => PlanDeath(a);

    /// <summary>A kill: that was the one it wanted.</summary>
    private void PlanKill(Agent a, uint victim)
    {
        if (a.Plan == PlanKind.HuntPlayer && a.PlanEntity == victim)
            PlanDone(a, "got them");
    }

    /// <summary>An objective changed hands: done, for those of the side that took it who were set on that.</summary>
    private void PlanObjective(int site, int owner)
    {
        if (!PlansOn)
            return;
        foreach (Agent a in _agents)
            if (a.Plan == PlanKind.Take && a.PlanSite == site && a.Team == owner)
                PlanDone(a, "took it");
    }

    private bool AnythingToFix(Agent a)
    {
        if (a.Gear is not { Forgot: false } g || ToolIndex(g, GearEffect.Repair) < 0)
            return false;
        foreach (ref readonly RepairSiteState r in _repairs.AsSpan())
            if (r.Owner == a.Team && r.Integrity < 1 && r.Reachable)
                return true;
        return false;
    }

    private bool AnythingToWreck(Agent a)
    {
        foreach (ref readonly RepairSiteState r in _repairs.AsSpan())
            if (r.Home != NoTeam && r.Owner == r.Home && r.Integrity >= 1f && r.Reachable && HostileTo(a.Team, (byte)r.Home))
                return true;
        return false;
    }

    /// <summary>The teammate it is set on going about with, or the one it would choose: a friend first, else someone good who is close.</summary>
    private Agent? MateToStickWith(Agent a)
    {
        if (a.Plan == PlanKind.StickWith)
        {
            foreach (Agent m in _agents)
                if (m.EntityId == a.PlanEntity && m.Team == a.Team && m != a)
                    return m; // dead or not: they come back
            return null;
        }
        if (a.EntityIndex < 0)
            return null;
        Vector2 position = PositionOf(a.EntityIndex);
        Agent? best = null;
        float bestScore = 0;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Team != a.Team || !m.Alive || m.EntityIndex < 0 || m.Mode != ControlMode.FootShooter
                || m.Plan == PlanKind.StickWith || m.Agenda == MatchAgenda.BacklineDuelist)
                continue;
            float d = Vector2.Distance(position, PositionOf(m.EntityIndex));
            if (d > Scaled(90f))
                continue;
            float score = (1f + 4f * EdgeOf(a, m.EntityId, RelationKind.Friend) + (a.Party >= 0 && a.Party == m.Party ? 2f : 0f)
                + 0.4f * Math.Clamp(m.P.Skill, -1f, 2f)) / (1f + d / Scaled(30f));
            if (score > bestScore)
            {
                bestScore = score;
                best = m;
            }
        }
        return best;
    }

    /// <summary>Who it has it in for: the enemy it is angriest at, if it is angry at anyone.</summary>
    private bool EnemyItWants(Agent a, out uint entity)
    {
        entity = 0;
        if (a.GrudgeLivesLeft > 0 && a.GrudgeEntity != 0)
            entity = a.GrudgeEntity;
        else if (a.LastAttacker != 0 && (EdgeOf(a, a.LastAttacker, RelationKind.Anger) > 0.05f
            || a.Agenda == MatchAgenda.GrudgeHunter || a.Char.Spiteful > 0.7f))
            entity = a.LastAttacker;
        return entity != 0 && a.KilledFrom != default && _entityIndex.TryGetValue(entity, out int i)
            && HostileTo(a.Team, _entities[i].Team);
    }

    /// <summary>How much it would like each kind of plan, before what is possible right now.</summary>
    internal void PlanWants(Agent a, Span<float> w)
    {
        w.Clear();
        void Set(Span<float> to, params ReadOnlySpan<(PlanKind Kind, float Want)> wants)
        {
            foreach ((PlanKind kind, float want) in wants)
                to[(int)kind] = want;
        }
        switch (a.Agenda)
        {
            case MatchAgenda.PlayToWin: Set(w, (PlanKind.Take, 3f), (PlanKind.Patrol, 1.5f), (PlanKind.Fix, 0.7f), (PlanKind.Wreck, 0.7f)); break;
            case MatchAgenda.Strategist: Set(w, (PlanKind.Take, 5f), (PlanKind.Patrol, 1f), (PlanKind.Fix, 1f), (PlanKind.Wreck, 1.5f)); break;
            case MatchAgenda.TopScorer: Set(w, (PlanKind.Prowl, 4f), (PlanKind.HuntPlayer, 1f), (PlanKind.Raid, 1f), (PlanKind.Patrol, 0.5f)); break;
            case MatchAgenda.Raider: Set(w, (PlanKind.Raid, 5f), (PlanKind.Prowl, 1f), (PlanKind.Wreck, 1.5f)); break;
            case MatchAgenda.Watchdog: Set(w, (PlanKind.Patrol, 5f), (PlanKind.HuntPlayer, 0.6f), (PlanKind.Fix, 0.5f)); break;
            case MatchAgenda.Fixer: Set(w, (PlanKind.Fix, 6f), (PlanKind.Patrol, 1.5f), (PlanKind.StickWith, 0.7f)); break;
            case MatchAgenda.Sidekick: Set(w, (PlanKind.StickWith, 6f), (PlanKind.Patrol, 1f)); break;
            case MatchAgenda.LostNewbie: Set(w, (PlanKind.StickWith, 3f), (PlanKind.Wander, 2f), (PlanKind.Patrol, 1f)); break;
            case MatchAgenda.GrudgeHunter: Set(w, (PlanKind.HuntPlayer, 6f), (PlanKind.Prowl, 1.5f), (PlanKind.Patrol, 1f)); break;
            case MatchAgenda.BacklineDuelist: Set(w, (PlanKind.HoldSpot, 5f), (PlanKind.Patrol, 0.5f)); break;
            case MatchAgenda.VehicleDevotee: Set(w, (PlanKind.Patrol, 1f), (PlanKind.Take, 1f), (PlanKind.Fix, 0.7f)); break;
            case MatchAgenda.StatProtector: Set(w, (PlanKind.HoldSpot, 2f), (PlanKind.Patrol, 2f)); break;
            case MatchAgenda.JustVibing: Set(w, (PlanKind.Wander, 3f), (PlanKind.Prowl, 1.5f), (PlanKind.Raid, 1f), (PlanKind.StickWith, 1f), (PlanKind.HuntPlayer, 0.7f)); break;
            case MatchAgenda.ChallengeGrinder:
                switch (a.Grind)
                {
                    case GrindFocus.Medic: Set(w, (PlanKind.StickWith, 3f), (PlanKind.Patrol, 1f)); break;
                    case GrindFocus.Repair: Set(w, (PlanKind.Fix, 6f), (PlanKind.Patrol, 1f)); break;
                    case GrindFocus.Explosives: Set(w, (PlanKind.Wreck, 5f), (PlanKind.Prowl, 1f)); break;
                    case GrindFocus.Objective: Set(w, (PlanKind.Take, 5f), (PlanKind.Wreck, 2f), (PlanKind.Patrol, 1f)); break;
                    case GrindFocus.LongRange: Set(w, (PlanKind.HoldSpot, 4f), (PlanKind.Patrol, 1f)); break;
                    default: Set(w, (PlanKind.Prowl, 4f), (PlanKind.Patrol, 1f)); break;
                }
                break;
        }
        if (KillRace)
            RaceWants(a, w); // World.Race.cs
        else if (PlaysZone(a))
            w[(int)PlanKind.CutOff] = 0.5f * w[(int)PlanKind.Raid] + 0.2f * w[(int)PlanKind.Take];
        Character c = a.Char;
        float drive = FeltDrive(a);
        w[(int)PlanKind.HuntPlayer] = (w[(int)PlanKind.HuntPlayer] + 1.2f * a.Anger) * (0.3f + 1.7f * c.Spiteful);
        w[(int)PlanKind.StickWith] *= 0.3f + 1.4f * c.Loyal;
        w[(int)PlanKind.Patrol] *= 0.5f + c.Restless;
        w[(int)PlanKind.Prowl] *= (0.5f + c.Greedy) * MathF.Exp(0.5f * drive);
        w[(int)PlanKind.Raid] *= (0.5f + c.Restless) * MathF.Exp(0.6f * drive);
        w[(int)PlanKind.Take] *= 0.6f + 0.8f * c.Dutiful;
        w[(int)PlanKind.HoldSpot] *= (0.3f + 1.6f * a.P.Camper) * (1.5f - c.Restless) * MathF.Exp(-0.5f * drive);
        w[(int)PlanKind.Wander] *= 0.4f + 1.2f * c.Nosy;
        w[(int)PlanKind.HoldArea] *= 0.6f + 0.8f * c.Dutiful;
        w[(int)PlanKind.CutOff] *= 0.5f + c.Sly;
        if (a.LastPlan != PlanKind.None)
            w[(int)a.LastPlan] *= 0.4f + 0.5f * c.Stubborn; // a change is as good as a rest
    }

    private void PickPlan(Agent a, Vector2 position)
    {
        a.PlanThinkAt = _now + IndivRange(a, 10f, 20f);
        Span<float> w = stackalloc float[PlanKinds];
        PlanWants(a, w);
        bool site = PlaysSite(a), zone = PlaysZone(a);
        bool take = zone ? ZoneToTake(a) : site && StanceOf(a.Site, a.Team) is Stance.Take or Stance.Stop;
        bool free = MayGoAway(a, position);
        Agent? mate = w[(int)PlanKind.StickWith] > 0 && !a.LoneWolf ? MateToStickWith(a) : null;
        if (!take)
            w[(int)PlanKind.Take] = 0;
        else
        {
            // There is something to take: more of them mean to than hang about round it.
            w[(int)PlanKind.Take] *= 1.5f;
            w[(int)PlanKind.Patrol] *= 0.4f;
        }
        if (!site && !zone || take && !free || zone && !free)
            w[(int)PlanKind.Patrol] = 0;
        if (!free || !EnemyItWants(a, out uint enemy))
        {
            w[(int)PlanKind.HuntPlayer] = 0;
            enemy = 0;
        }
        if (!free)
            w[(int)PlanKind.Raid] = w[(int)PlanKind.Prowl] = w[(int)PlanKind.Wander] = w[(int)PlanKind.CutOff] = w[(int)PlanKind.HoldArea] = 0;
        if (w[(int)PlanKind.Fix] > 0 && !AnythingToFix(a))
            w[(int)PlanKind.Fix] = 0;
        if (w[(int)PlanKind.Wreck] > 0 && !AnythingToWreck(a))
            w[(int)PlanKind.Wreck] = 0;
        if (CompanyLead(a) is not null)
        {
            // It is going about with a friend already: nothing that takes it off by itself (World.Company.cs).
            w[(int)PlanKind.HuntPlayer] = w[(int)PlanKind.Raid] = w[(int)PlanKind.Prowl] = w[(int)PlanKind.Wander] = w[(int)PlanKind.CutOff] = w[(int)PlanKind.HoldArea] = 0;
            mate = null;
            if (site && !Defends(a))
                w[(int)PlanKind.Patrol] = 0;
        }
        if (mate is null)
            w[(int)PlanKind.StickWith] = 0;
        float total = 0;
        foreach (float x in w)
            total += x;
        if (total <= 0)
            return; // nothing it fancies is possible: it plays on as it is
        float roll = IndivFloat(a) * total;
        PlanKind pick = PlanKind.None;
        for (int i = 1; i < w.Length; i++)
        {
            if (w[i] <= 0)
                continue;
            pick = (PlanKind)i;
            roll -= w[i];
            if (roll < 0)
                break;
        }
        a.Plan = pick;
        a.PlanUntil = _now + IndivRange(a, PlanT.MinS, PlanT.MaxS) * (0.7f + 0.8f * a.Char.Stubborn);
        a.PlanDeaths = 0;
        a.PlanLegAt = 0;
        a.PlanLegs = 0;
        a.PlanSite = site ? a.Site : -1;
        a.PlanEntity = pick == PlanKind.HuntPlayer ? enemy : pick == PlanKind.StickWith ? mate!.EntityId : 0;
        if (pick == PlanKind.HuntPlayer)
        {
            a.PlanPoint = a.KilledFrom;
            a.PlanZ = a.KilledFromZ;
        }
        else if (pick is PlanKind.HoldArea or PlanKind.CutOff)
            a.PlanPoint = default; // chosen with its first leg
        a.PlanNote = pick switch
        {
            PlanKind.Take => "set on this objective",
            PlanKind.Patrol => "keeping an eye on the area",
            PlanKind.HuntPlayer => "out to get one player",
            PlanKind.Raid => "going for their spawn",
            PlanKind.Prowl => "looking for a fight",
            PlanKind.Fix => "mending things",
            PlanKind.Wreck => "blowing things up",
            PlanKind.StickWith => $"going about with {mate!.P.Name}",
            PlanKind.HoldSpot => "finding a spot to sit",
            PlanKind.HoldArea => "holding the busy ground",
            PlanKind.CutOff => "cutting off their way back",
            _ => "having a look round",
        };
        if (pick == PlanKind.Take)
            a.SiteRecheckAt = Math.Max(a.SiteRecheckAt, a.PlanUntil); // sticks with it
        Stats.Plans[(int)pick]++;
        RecordIndividual(a, "plan", pick.ToString(), a.PlanNote);
    }

    /// <summary>Whether its side can spare it: no objective of its own, or enough others on that and not too many away already.</summary>
    private bool MayGoAway(Agent a, Vector2 position)
    {
        if (PlaysZone(a))
            return MayLeaveZone(a);
        if (!PlaysSite(a))
            return true;
        if (PlanCalledBack(a, position) || _sites[a.Site].Carry != 0 || !CrewHasIt(a))
            return false;
        int side = 0, away = 0;
        foreach (Agent o in _agents)
        {
            if (o.Team != a.Team)
                continue;
            side++;
            if (o != a && PlaysSite(o) && (PlanAway(o) || _now < o.ErrandUntil))
                away++;
        }
        // A side that is behind keeps more of its people on the job.
        float share = PlanT.AwayShare * (1f - 0.6f * Deficit(a.Team));
        return away + 1 <= share * side;
    }

    /// <summary>[guess] How many places about its area a player holds before it looks again at which area that should be.</summary>
    private const int AreaLegs = 4;

    /// <summary>The next bit of ground the plan takes it to: a hunt like any other from there on (World.Roaming.cs).</summary>
    private void NextPlanLeg(Agent a, Vector2 position)
    {
        a.PlanLegAt = _now + IndivRange(a, 2f, 5f);
        Vector2 to;
        float z, seconds;
        switch (a.Plan)
        {
            case PlanKind.HuntPlayer:
                // Where it last saw them itself, or where they killed it from; then round about there.
                int t = FindTrack(a, a.PlanEntity);
                if (t >= 0 && a.Tracks[t].State == TrackState.Lost && a.Tracks[t].SeenAt > a.PlanSeenAt)
                {
                    a.PlanPoint = a.Tracks[t].Position;
                    a.PlanZ = a.Tracks[t].Height;
                    a.PlanSeenAt = a.Tracks[t].SeenAt;
                    a.PlanLegs = 0;
                }
                if (a.PlanLegs > 3 + (int)(4f * a.Char.Stubborn))
                {
                    EndPlan(a, "cannot find them");
                    return;
                }
                if (a.PlanLegs == 0)
                    (to, z) = (a.PlanPoint, a.PlanZ);
                else if (!RoamPointNear(a, a.PlanPoint, Scaled(12f), Scaled(25f + 12f * a.PlanLegs), position, out to, out z))
                    return;
                seconds = 60f;
                break;
            case PlanKind.Raid:
                if (!SpawnEdge(a, position, out to, out z))
                {
                    EndPlan(a, "no way to their spawn");
                    return;
                }
                seconds = 70f;
                break;
            case PlanKind.Prowl:
                if (!HottestFight(a, position, out to, out z)
                    && !(KillRace ? AreaToHold(a, position, out to, out z) : PlaysSite(a) && RoamPointNear(a, position, Scaled(30f), Scaled(110f), position, out to, out z)))
                    return;
                seconds = 45f;
                break;
            case PlanKind.Wander:
                // With no objective to leave, its roaming is a wander already, and knows its friends and its haunts.
                if (!PlaysSite(a) || !RoamPointNear(a, position, Scaled(25f), Scaled(60f + 80f * a.Char.Nosy), position, out to, out z))
                    return;
                seconds = 45f;
                break;
            case PlanKind.Patrol when PlaysSite(a) && !Defends(a):
                if (!RoamPointNear(a, _sites[a.Site].Stand, BySite(_sites[a.Site], 15f), BySite(_sites[a.Site], 60f), position, out to, out z))
                    return;
                seconds = 35f;
                break;
            case PlanKind.Patrol when PlaysZone(a):
                if (!RoundTheZone(a, position, out to, out z))
                    return;
                seconds = 25f;
                break;
            case PlanKind.HoldArea:
                // A few turns about the place, then wherever is worth holding by then: the fight moves.
                if (a.PlanLegs % AreaLegs == 0)
                {
                    if (!AreaToHold(a, position, out to, out z))
                        return;
                    a.PlanPoint = to;
                }
                else if (!RoamPointNear(a, a.PlanPoint, 0f, Scaled(RaceT.AreaM), position, out to, out z))
                {
                    a.PlanLegs = 0; // nowhere else about here
                    return;
                }
                seconds = 30f;
                break;
            case PlanKind.CutOff:
                if (!WayFromSpawn(a, position, out to, out z))
                {
                    EndPlan(a, "no way there");
                    return;
                }
                a.PlanPoint = to;
                seconds = 45f;
                break;
            case PlanKind.StickWith:
                if (MateToStickWith(a) is not { Alive: true, EntityIndex: >= 0 } mate)
                    return;
                if (PlaysSite(a) && PlaysSite(mate) && a.Site != mate.Site && OrderedSiteFor(a) < 0 && StanceOf(a.Site, a.Team) != Stance.Stop
                    && CrewHasIt(a))
                {
                    a.Site = mate.Site; // what they play, it plays
                    a.HasPost = false;
                    a.BackHold = false;
                    a.HasSteer = false;
                    RecordRole(a);
                }
                to = PositionOf(mate.EntityIndex);
                z = _entities[mate.EntityIndex].Z;
                if (Vector2.DistanceSquared(position, to) < Scaled(16f) * Scaled(16f))
                {
                    // In a kill race the two go in together: the same fight, and the second one round the side (StartHunt).
                    if (!KillRace || mate.Goal != Goal.Hunt || mate.Hunt == HuntReason.Company)
                        return;
                    (to, z) = (mate.HuntPoint, mate.HuntZ);
                }
                seconds = 10f;
                break;
            case PlanKind.HoldSpot:
                if (a.CampSpot < 0)
                    ConsiderCamping(a, position);
                a.PlanLegAt = _now + IndivRange(a, 6f, 12f);
                return;
            default:
                return;
        }
        a.PlanLegs++;
        StartHunt(a, HuntReason.Plan, to, z, seconds);
    }

    /// <summary>One of the map's places on the ways between the sides, so far from a point, not where it already is.</summary>
    private bool RoamPointNear(Agent a, Vector2 from, float near, float far, Vector2 position, out Vector2 to, out float z)
    {
        to = default;
        z = 0;
        if (!EnsureRoamFields())
            return false;
        Vector3 feet = Feet(a);
        for (int attempt = 0, tries = 24; attempt < tries; attempt++)
        {
            int i = (int)(IndivFloat(a) * _roamPoints.Length) % _roamPoints.Length;
            float d2 = Vector2.DistanceSquared(_roamPoints[i].Position, from);
            if (d2 < near * near || d2 > far * far || Vector2.DistanceSquared(_roamPoints[i].Position, position) < Scaled(12f) * Scaled(12f)
                || !float.IsFinite(RoamFlow(a.Team)[i].DistanceFrom(feet)))
                continue;
            Vector3 at = _map.PointAt(_roamPoints[i]);
            to = Flat(at);
            z = at.Z;
            return true;
        }
        return false;
    }

    /// <summary>Where its side last knew of enemies, the fresher and nearer the likelier: what it would hear and see on the map itself.</summary>
    private bool HottestFight(Agent a, Vector2 position, out Vector2 to, out float z)
    {
        to = default;
        z = 0;
        float best = 0;
        foreach (Contact c in _contacts)
        {
            float d = Vector2.Distance(c.Position, position);
            if (c.Team != a.Team || d < Scaled(15f) || d > Scaled(160f))
                continue;
            float score = MathF.Exp(-(float)(_now - c.At) / ContactFade) / (1f + d / Scaled(60f)) * (0.5f + IndivFloat(a));
            if (score > best)
            {
                best = score;
                to = c.Position;
                z = HeightOn && !float.IsNaN(c.Z) ? c.Z : _entities[a.EntityIndex].Z;
            }
        }
        return best > 0;
    }

    /// <summary>A place short of the nearest enemy spawn, on its own side of it: no nearer than the push of a winning side goes (World.Pushes.cs).</summary>
    private bool SpawnEdge(Agent a, Vector2 position, out Vector2 to, out float z)
    {
        to = default;
        z = 0;
        MapPoint? spawn = null;
        float nearest = float.MaxValue;
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            float d = Vector2.DistanceSquared(position, p.Position);
            if (HostileTo(a.Team, (byte)p.Team) && d < nearest)
            {
                nearest = d;
                spawn = p;
            }
        }
        if (spawn is not { } s || nearest < 1f)
            return false;
        Vector2 dir = (position - s.Position) / MathF.Sqrt(nearest);
        z = _map.PointAt(s).Z;
        for (int attempt = 0; attempt < 14; attempt++)
        {
            Vector2 want = s.Position + dir * (Scaled(SpawnEdgeM) + MathF.Max(0, s.Radius) + Scaled(IndivRange(a, 4f, 30f + 3f * attempt))) + new Vector2(-dir.Y, dir.X) * Scaled(IndivRange(a, -30f - 3f * attempt, 30f + 3f * attempt));
            if (!MapSnapToFloor(new Vector3(want, z), out Vector3 floor) || Vector2.DistanceSquared(Flat(floor), position) < 10f * 10f)
                continue;
            to = Flat(floor);
            z = floor.Z;
            return true;
        }
        // No floor that way (a cliff, a wall, water): a place on the ways about there that it can walk to.
        float keepOff = Scaled(SpawnEdgeM) + MathF.Max(0, s.Radius);
        return RoamPointNear(a, s.Position, keepOff, keepOff + Scaled(45f), position, out to, out z)
            || RoamPointNear(a, s.Position, keepOff, keepOff + Scaled(110f), position, out to, out z);
    }

    // ---- What the plan does to the choices Decide weighs. ----

    /// <summary>How much of its objective's pull is left while it is off on a plan of its own; and more of it when the plan is that objective.</summary>
    private float PlanObjectiveMult(Agent a, Vector2 position)
    {
        if (!PlansOn || a.Plan == PlanKind.None)
            return 1f;
        if (a.Plan == PlanKind.Take)
            return 1.35f;
        if (PlanCalledBack(a, position))
            return 1f;
        if (PlanAway(a) || a.Plan == PlanKind.StickWith)
            return a.Hunt == HuntReason.Plan ? PlanT.AwayObjective : 1f;
        if (a.Plan == PlanKind.HoldSpot && a.CampSpot >= 0 && StanceOf(a.Site, a.Team) != Stance.Stop && (Defends(a) || CrewHasIt(a, 0.5f)))
            return 0.35f; // it has its spot: it sits in it
        return a.Plan is PlanKind.Fix or PlanKind.Wreck or PlanKind.HoldSpot ? 0.75f : 1f;
    }

    /// <summary>Whether a far hunt of its is its own plan, and not held back for its objective's sake.</summary>
    private bool PlanHunt(Agent a, Vector2 position) => PlansOn && a.Hunt == HuntReason.Plan && !PlanCalledBack(a, position);

    internal float PlanRepairMult(Agent a) => a.Plan == PlanKind.Fix ? 2.2f : 1f;
    internal float PlanRepairReach(Agent a) => a.Plan == PlanKind.Fix ? 1.8f : 1f;
    internal float PlanChargeMult(Agent a) => a.Plan == PlanKind.Wreck ? 1.7f : 1f;

    // ---- Round the objective. ----

    /// <summary>How long it stays put at a post, against the usual: the restless a third of it, the settled longer.</summary>
    private float DwellMult(Agent a) => !PlansOn ? 1f
        : a.Plan == PlanKind.Patrol ? 0.35f
        : a.P.Cast == CastKind.Holder || a.Plan == PlanKind.HoldSpot ? 1.2f : 1.25f - 0.95f * TraitNow(a, a.Char.Restless, 0.2f);

    /// <summary>Somewhere a body has room on every side, not wedged between things.</summary>
    private bool RoomToStand(Vector2 at, float z, int team)
    {
        if (!MapStandable(new Vector3(at, z), team: team))
            return false;
        for (int i = 0; i < 4; i++)
            if (!MapOnFloor(new Vector3(at + new Vector2(i == 0 ? 1.2f : i == 1 ? -1.2f : 0f, i == 2 ? 1.2f : i == 3 ? -1.2f : 0f), z)))
                return false;
        return true;
    }

    /// <summary>Held up on a walk round the objective: not that way, and not again for a while.</summary>
    private void PatrolStuck(Agent a)
    {
        if (!a.Patrolling)
            return;
        a.Patrolling = false;
        a.HasPost = false;
        a.PostDeep = false;
        a.Path.Clear();
        a.PatrolRestUntil = _now + IndivRange(a, 15f, 30f);
    }

    /// <summary>
    /// Instead of standing at its post until something comes: a walk to another
    /// place round its objective, and a look about there. Not while the
    /// objective is under attack (the post, its peeks and its sidesteps are for
    /// that), and never so many that nobody is left at it.
    /// </summary>
    private bool TryPatrol(Agent a, ref Site s, Vector2 position, float z)
    {
        if (!PlansOn || _now < a.PatrolRestUntil || a.P.Cast == CastKind.Holder && a.Plan != PlanKind.Patrol || a.Plan == PlanKind.HoldSpot || !EnsureRoamFields()
            || BelievedEnemyNear(a, s.Position, AttackReach, 4f) || ContactNear(a.Team, s.Position, AttackReach, s.StandZ))
            return false;
        // Friends walk round together, or stand together (World.Company.cs).
        if (CompanyAtSite(a) is { HasPost: true } friend)
        {
            if (!friend.Patrolling || !PostBeside(a, friend))
                return false;
            a.PostDrift = false;
            a.Band = PostBand.Forward;
            a.Patrolling = true;
            a.PostUntil = Math.Max(friend.PostUntil, _now + 2);
            Stats.PatrolLegs++;
            return true;
        }
        float go = a.Plan == PlanKind.Patrol ? 0.95f : 0.15f + 0.75f * TraitNow(a, a.Char.Restless, 0.2f);
        if (IndivFloat(a) >= go)
            return false;
        int here = 0, out_ = 0;
        foreach (Agent o in _agents)
        {
            if (o == a || !o.Alive || o.Team != a.Team || o.Site != a.Site)
                continue;
            here++;
            if (o.Patrolling)
                out_++;
        }
        if (here >= 2 && out_ + 1 > PlanT.PatrolShare * (here + 1))
            return false;
        float reach = BySite(s, a.Plan == PlanKind.Patrol ? 50f : 22f + 26f * a.Char.Nosy);
        Vector2 best = default;
        float bestZ = 0, bestScore = 0;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            Vector2 at;
            float atZ;
            if ((attempt & 1) == 0)
            {
                if (!RoamPointNear(a, s.Stand, Scaled(8f), reach, position, out at, out atZ))
                    continue;
            }
            else
            {
                float yaw = IndivRange(a, -MathF.PI, MathF.PI), r = IndivRange(a, Scaled(10f), reach);
                if (!MapSnapToFloor(new Vector3(s.Stand + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r, s.StandZ), out Vector3 floor))
                    continue;
                (at, atZ) = (Flat(floor), floor.Z);
            }
            float away = Vector2.Distance(at, position), walk = SiteFlow(a.Site, a.Team).DistanceFrom(new Vector3(at, atZ));
            if (away < 9f || !float.IsFinite(walk) || walk > 2f * reach || !RoomToStand(at, atZ, a.Team) || PostTaken(a, at))
                continue;
            float score = (0.4f + IndivFloat(a)) * (1f + 2f * HeatAt(a.Team, at)) / (1f + away / Scaled(60f));
            if (score > bestScore)
                (best, bestZ, bestScore) = (at, atZ, score);
        }
        if (bestScore <= 0 || !PostRoute(a, new Vector3(position, z), best, bestZ))
            return false;
        a.PostPoint = best;
        a.PostZ = bestZ;
        a.PostLook = ThreatYaw(a.Team, a.Site, best);
        a.HasPost = true;
        a.PostDeep = true;
        a.PostDrift = false;
        a.PeekUntil = 0;
        a.Band = PostBand.Forward;
        a.Patrolling = true;
        // The walk, then a look about.
        a.PostUntil = _now + Vector2.Distance(best, position) / 2.6f + IndivRange(a, 3f, 9f) * DwellMult(a);
        Stats.PatrolLegs++;
        return true;
    }
}
