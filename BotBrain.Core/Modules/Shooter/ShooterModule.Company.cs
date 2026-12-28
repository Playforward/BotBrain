using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Friends go about together (2026-12-22). A party (SocialGroupSystem.cs) used to be a set of leans, most of which only
/// a roaming bot felt: in full matches friends were no nearer to each other than to anybody else of their squad.
/// Now one of them leads, whoever has been out there longest, and the others
/// play what the lead plays, roam where it roams, stand near where it stands, and catch up when they have
/// fallen behind; the lead eases off for a friend close behind while nothing is going on.
/// <para>Nobody is told anything: it is what each sees of its friends on the map. A fight, a job in hand, an order and an
/// objective of their side being taken all come first. Nothing here draws from a bot's own random streams, so a
/// match without parties plays as before. Tuning: <c>social.company</c>.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>The objective its friend plays, if that is one to play and nothing holds it to its own; -1 otherwise.</summary>
    private int CompanySite(Agent a)
    {
        if (a.Mind.CompanyLead is not { } lead || !PlaysSite(lead) || a.Objectives.Role is not (Role.Defender or Role.Attacker) || OrderedSiteFor(a) >= 0 || LentTo(a) >= 0
            || StanceOf(lead.Objectives.Site, a.Team) is Stance.Done or Stance.Locked || a.Objectives.Interacting
            || lead.Objectives.Site == a.Objectives.NoRouteObjectiveSite && _now < a.Objectives.NoRouteObjectiveUntil)
            return -1;
        // Its own is being taken and it is there: that first.
        if (PlaysSite(a) && a.Objectives.Site != lead.Objectives.Site && StanceOf(a.Objectives.Site, a.Team) == Stance.Stop
            && Vector2.DistanceSquared(PositionOf(a.EntityIndex), _sites[a.Objectives.Site].Stand) < Ctx.BySite(_sites[a.Objectives.Site], 60f) * Ctx.BySite(_sites[a.Objectives.Site], 60f))
            return -1;
        return lead.Objectives.Site;
    }

    /// <summary>The friend at the same objective it takes its place by: one who has a place there.</summary>
    private Agent? CompanyAtSite(Agent a) => !OwnGround(a) && a.Mind.CompanyLead is { } lead && lead.Objectives.Site == a.Objectives.Site && lead.Goal == Goal.Objective ? lead : null;

    /// <summary>Where it would rather have its post: by its friend's, or else by where it stands.</summary>
    private Vector2 PostBy(Agent a, Vector2 position) => CompanyAtSite(a) is { Objectives.HasPost: true } lead ? lead.Objectives.PostPoint : position;

    /// <summary>A post a few strides from its friend's out on a way in or on a walk round, looking the same way; false when there is no room by them.</summary>
    private bool PostBeside(Agent a, Agent friend)
    {
        float turn = a.Mind.Own("company_side", -MathF.PI, MathF.PI);
        for (int attempt = 0; attempt < 10; attempt++)
        {
            float yaw = turn + 2.4f * attempt, r = 4f + 0.8f * attempt;
            if (!Nav.MapSnapToFloor(new Vector3(friend.Objectives.PostPoint + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r, friend.Objectives.PostZ), out Vector3 floor)
                || !Nav.MapStandable(floor, team: a.Team) || PostTaken(a, Flat(floor)) || !Nav.MapClearPath(new Vector3(friend.Objectives.PostPoint, friend.Objectives.PostZ), floor, team: a.Team))
                continue;
            if (!PostRoute(a, Feet(a), Flat(floor), floor.Z))
                return false;
            a.Objectives.PostPoint = Flat(floor);
            a.Objectives.PostZ = floor.Z;
            a.Objectives.PostLook = friend.Objectives.PostLook;
            a.Objectives.HasPost = true;
            a.Objectives.PostDeep = true;
            a.Objectives.PeekUntil = 0;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Once a decision, on foot: whether it has fallen behind its friend and goes after them (a hunt like any other from there on),
    /// or has caught up.
    /// </summary>
    private void ConsiderCompany(Agent a, Vector2 position)
    {
        bool after = a.Hunting.Reason == HuntReason.Company;
        Agent? lead = a.Mind.CompanyLead;
        if (lead is null)
        {
            if (after)
                a.Hunting.Reason = HuntReason.None;
            return;
        }
        if (OwnGround(a)) // at the fight, each to its own part (ShooterModule.FriendRoles.cs)
        {
            if (after)
                a.Hunting.Reason = HuntReason.None;
            return;
        }
        Vector2 there = PositionOf(lead.EntityIndex);
        float distance = Vector2.Distance(position, there), near = a.Mind.CompanyNear;
        if (after)
        {
            if (distance <= near || distance > CompanyT.ReachM * 1.3f || CompanyBusy(a, lead, position))
            {
                a.Hunting.Reason = HuntReason.None;
                a.Social.CompanyNextAt = _now + 3;
            }
            else if (Vector2.DistanceSquared(there, a.Social.CompanySeenAt) > 5f * 5f)
                GoAfter(a, lead, there); // they have moved on
            return;
        }
        if (_now < a.Social.CompanyNextAt || distance > CompanyT.ReachM || a.Hunting.Reason is not (HuntReason.None or HuntReason.Plan or HuntReason.Gunfire) || CompanyBusy(a, lead, position))
            return;
        // Settled at one objective, a room or two apart is still together.
        bool settled = a.Objectives.HasPost && lead.Objectives.HasPost && !lead.Plan.Patrolling && (lead.Objectives.Site == a.Objectives.Site && PlaysSite(a) || a.Objectives.HoldSite >= 0 && a.Objectives.HoldSite == lead.Objectives.HoldSite);
        if (distance <= (settled ? MathF.Max(CompanyT.SettledM, 2f * near) : near + CompanyT.SlackM))
            return;
        if (!Nav.EnsureRoamFields())
            return;
        a.Hunting.Started = _now;
        a.Nav.Path.Clear();
        a.Nav.StuckRun = 0;
        a.Objectives.HasPost = false; // the next place is by them
        a.Objectives.PostDeep = false;
        a.Plan.Patrolling = false;
        GoAfter(a, lead, there);
        if (a.Hunting.Reason == HuntReason.Company)
        {
            Stats.Hunts[(int)HuntReason.Company]++;
            Ctx.RecordHunt(a);
        }
    }

    /// <summary>The structure its friend holds, for a side's defenders who hold structures; -1 when the friend holds none.</summary>
    private int CompanyHold(Agent a, Agent lead) =>
        lead.Objectives.Role == Role.Defender && (uint)lead.Objectives.HoldSite < (uint)_repairs.Length && Standing(_repairs[lead.Objectives.HoldSite], a.Team)
            && !(lead.Objectives.HoldSite == a.Work.NoRouteSite && _now < a.Work.NoRouteUntil) ? lead.Objectives.HoldSite : -1;

    /// <summary>Something it does not leave for a friend.</summary>
    private bool CompanyBusy(Agent a, Agent lead, Vector2 position)
    {
        if (a.Objectives.Interacting || a.Goal is Goal.Engage or Goal.Cover or Goal.Assist or Goal.Repair or Goal.Charge or Goal.Mount or Goal.Resupply || Ctx.Pushing(a) || a.Line.There)
            return true;
        if (!PlaysSite(a))
            return false;
        if (lead.Objectives.Site != a.Objectives.Site && OrderedSiteFor(a) >= 0)
            return true;
        ref Site s = ref _sites[a.Objectives.Site];
        float mine = Vector2.DistanceSquared(position, s.Stand);
        // At, or nearer than their friend to, work that has to be done now: the friend comes to them.
        return StanceOf(a.Objectives.Site, a.Team) == Stance.Stop && mine < 60f * 60f
            || StanceOf(a.Objectives.Site, a.Team) is Stance.Take or Stance.Guard && (mine < 15f * 15f || !CrewHasIt(a, 0.5f) && mine < 60f * 60f);
    }

    private void GoAfter(Agent a, Agent lead, Vector2 there)
    {
        // To a place of its own beside them, not onto their heels: the same side of them each time.
        float side = a.Mind.Own("company_side", -MathF.PI, MathF.PI);
        float z = _entities[lead.EntityIndex].Z;
        a.Social.CompanySeenAt = there;
        Vector3 to = new(there + new Vector2(MathF.Cos(side), MathF.Sin(side)) * 3f, z);
        if (!Nav.MapSnapToFloor(to, out Vector3 floor) || Vector2.DistanceSquared(Flat(floor), there) > 6f * 6f)
        {
            if (!Nav.MapSnapToFloor(new Vector3(there, z), out floor))
            {
                a.Hunting.Reason = HuntReason.None;
                a.Social.CompanyNextAt = _now + 4;
                return;
            }
        }
        a.Hunting.Reason = HuntReason.Company;
        a.Hunting.Point = Flat(floor);
        a.Hunting.Z = floor.Z;
        a.Hunting.Until = _now + 30;
        a.Nav.HuntFlow = null;
        a.Hunting.ArsUntil = 0;
        a.Hunting.HasVia = false;
        a.Nav.HasSteer = false;
    }

    /// <summary>The next step after its friend; false once it is with them, or cannot get there.</summary>
    private bool CompanySteer(Agent a, Vector2 position)
    {
        if (Vector2.DistanceSquared(position, a.Hunting.Point) >= 9f && RouteTo(a, position, a.Hunting.Point, a.Hunting.Z))
            return true;
        a.Hunting.Reason = HuntReason.None;
        a.Social.CompanyNextAt = _now + (Vector2.DistanceSquared(position, a.Hunting.Point) < 9f ? 1 : 8);
        return false;
    }

    /// <summary>
    /// For the one in front, at the steering cadence: a friend is behind it and coming, and nothing is going on, so it eases off,
    /// or stops for a moment when they are further back. Never for long, and not again for a while.
    /// </summary>
    private void EaseForCompany(Agent a, Vector2 position)
    {
        a.Social.CompanyEases = false;
        if (a.Social.Party < 0 || !CompanyT.Enabled || a.Social.PlaysPart != PartyRole.Solo || a.Mind.HasGoneOff || a.Goal is not (Goal.Roam or Goal.Objective or Goal.GoZone) || a.Combat.Suppression > 0 || SeesAnyone(a) || Ctx.Pushing(a)
            || a.Mind.CompanyLead is not null || Ctx.BelievedEnemyNear(a, position, Scaled(45f), a.Mind.MemorySeconds)
            || PlaysSite(a) && a.Goal == Goal.Objective && (StanceOf(a.Objectives.Site, a.Team) == Stance.Stop
                || Vector2.DistanceSquared(position, _sites[a.Objectives.Site].Stand) < Ctx.BySite(_sites[a.Objectives.Site], 25f) * Ctx.BySite(_sites[a.Objectives.Site], 25f)))
            return;
        float behind = 0;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Social.Party != a.Social.Party || m.Team != a.Team || !m.Mind.WithCompany || m.Mind.HasGoneOff || m.Goal is Goal.Engage or Goal.Cover or Goal.Camp || m.Objectives.Interacting)
                continue;
            float d = Vector2.Distance(PositionOf(m.EntityIndex), position);
            if (d <= CompanyT.WaitReachM)
                behind = MathF.Max(behind, d);
        }
        if (behind < a.Mind.CompanyNear + 3f)
            return;
        a.Social.CompanyEases = true;
        if (behind > a.Mind.CompanyNear + CompanyT.SlackM && _now >= a.Social.CompanyWaitNextAt)
        {
            a.Social.CompanyWaitUntil = _now + CompanyT.WaitS * a.Mind.Own("company_wait", 0.6f, 1.4f);
            a.Social.CompanyWaitNextAt = a.Social.CompanyWaitUntil + CompanyT.WaitEveryS;
            Stats.CompanyWaits++;
        }
    }

    /// <summary>
    /// Friends sign up for the same kind of work: a member with another role than most of its party swaps it with
    /// somebody of its side who has no party, so a side keeps as many of each as it had.
    /// </summary>
    private void AlignPartyRoles()
    {
        if (!CompanyT.Enabled)
            return;
        foreach (var party in _agents.Where(x => x.Social.Party >= 0 && !x.Social.LoneWolf).GroupBy(x => (x.Team, x.Social.Party)).OrderBy(g => g.Key))
        {
            Role most = party.GroupBy(x => x.Objectives.Role).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key != Role.Seeker).ThenBy(g => g.Key).First().Key;
            if (most == Role.None)
                continue;
            foreach (Agent odd in party.Where(x => x.Objectives.Role != most && x.Objectives.Role != Role.None).ToList())
            {
                Agent? swap = _agents.FirstOrDefault(x => x.Team == odd.Team && x.Social.Party < 0 && x.Objectives.Role == most && !x.Objectives.Interacting && x.Mind.WantsDefendSeat == (odd.Objectives.Role == Role.Defender))
                    ?? _agents.FirstOrDefault(x => x.Team == odd.Team && x.Social.Party < 0 && x.Objectives.Role == most && !x.Objectives.Interacting);
                if (swap is null)
                    break;
                Role was = odd.Objectives.Role;
                SwapRole(odd, most);
                SwapRole(swap, was);
            }
        }
    }

    private void SwapRole(Agent a, Role role)
    {
        Stats.Roles[(int)a.Objectives.Role]--;
        a.Objectives.Role = role;
        Stats.Roles[(int)role]++;
        a.Objectives.Site = -1;
        a.Objectives.SiteReviewAt = _now;
        a.Objectives.Interacting = a.Objectives.HasPost = a.Objectives.BackHold = a.Nav.HasSteer = false;
        a.NeedsDecision = true;
        Ctx.RecordRole(a);
    }
}
