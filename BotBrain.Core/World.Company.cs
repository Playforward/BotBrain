using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Friends go about together (2026-12-22). A party (World.Parties.cs) used to be a set of leans, most of which only
/// a roaming bot felt: in full matches friends were no nearer to each other than to anybody else of their squad.
/// Now one of them leads, whoever has been out there longest, and the others
/// play what the lead plays, roam where it roams, stand near where it stands, and catch up when they have
/// fallen behind; the lead eases off for a friend close behind while nothing is going on.
/// <para>Nobody is told anything: it is what each sees of its friends on the map. A fight, a job in hand, an order and an
/// objective of their side being taken all come first. Nothing here draws from a bot's own random streams, so a
/// match without parties plays as before. Tuning: <c>social.company</c>.</para>
/// </summary>
public sealed partial class World
{
    private CompanyTuning CompanyT => _tuning.Social.Company;

    /// <summary>
    /// The friend it goes with: null for a solo, a bot in a seat, and the one who leads. The lead is the living
    /// member on foot who has been out there longest, so the ones who come back join the ones who are there;
    /// of those who came out together, the one least given to following.
    /// </summary>
    internal Agent? CompanyLead(Agent a)
    {
        if (a.Party < 0 || a.LoneWolf || !CompanyT.Enabled || !WithCompany(a))
            return null;
        Agent lead = a;
        foreach (Agent m in _agents)
            if (m != a && m.Party == a.Party && m.Team == a.Team && WithCompany(m) && LeadsOver(m, lead))
                lead = m;
        return lead == a ? null : lead;
    }

    private static bool WithCompany(Agent m) => m.Alive && m.EntityIndex >= 0 && m.Mode == ControlMode.FootShooter;

    private static bool LeadsOver(Agent m, Agent n)
    {
        // Those of one spawn wave came out together, whoever's body stood there first.
        int wave = ((int)(m.SpawnedAt / 8)).CompareTo((int)(n.SpawnedAt / 8));
        int follows = m.P.Follows.CompareTo(n.P.Follows);
        return wave != 0 ? wave < 0 : follows != 0 ? follows < 0 : m.Slot < n.Slot;
    }

    /// <summary>How near is near enough, by who it is and whether they are walking: some hang on a friend's heels, some keep a few strides.</summary>
    private float CompanyNear(Agent a) => PersonaHash.Float(a.P.Seed, "company_near", CompanyT.NearMinM, CompanyT.NearMaxM);

    /// <summary>The objective its friend plays, if that is one to play and nothing holds it to its own; -1 otherwise.</summary>
    private int CompanySite(Agent a)
    {
        if (CompanyLead(a) is not { } lead || !PlaysSite(lead) || a.Role is not (Role.Defender or Role.Attacker) || OrderedSiteFor(a) >= 0
            || StanceOf(lead.Site, a.Team) is Stance.Done or Stance.Locked || a.Interacting
            || lead.Site == a.NoRouteObjectiveSite && _now < a.NoRouteObjectiveUntil)
            return -1;
        // Its own is being taken and it is there: that first.
        if (PlaysSite(a) && a.Site != lead.Site && StanceOf(a.Site, a.Team) == Stance.Stop
            && Vector2.DistanceSquared(PositionOf(a.EntityIndex), _sites[a.Site].Stand) < BySite(_sites[a.Site], 60f) * BySite(_sites[a.Site], 60f))
            return -1;
        return lead.Site;
    }

    /// <summary>The friend at the same objective it takes its place by: one who has a place there.</summary>
    private Agent? CompanyAtSite(Agent a) => CompanyLead(a) is { } lead && lead.Site == a.Site && lead.Goal == Goal.Objective ? lead : null;

    /// <summary>Where it would rather have its post: by its friend's, or else by where it stands.</summary>
    private Vector2 PostBy(Agent a, Vector2 position) => CompanyAtSite(a) is { HasPost: true } lead ? lead.PostPoint : position;

    /// <summary>A post a few strides from its friend's out on a way in or on a walk round, looking the same way; false when there is no room by them.</summary>
    private bool PostBeside(Agent a, Agent friend)
    {
        float turn = PersonaHash.Float(a.P.Seed, "company_side", -MathF.PI, MathF.PI);
        for (int attempt = 0; attempt < 10; attempt++)
        {
            float yaw = turn + 2.4f * attempt, r = 4f + 0.8f * attempt;
            if (!MapSnapToFloor(new Vector3(friend.PostPoint + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r, friend.PostZ), out Vector3 floor)
                || !MapStandable(floor, team: a.Team) || PostTaken(a, Flat(floor)) || !MapClearPath(new Vector3(friend.PostPoint, friend.PostZ), floor, team: a.Team))
                continue;
            if (!PostRoute(a, Feet(a), Flat(floor), floor.Z))
                return false;
            a.PostPoint = Flat(floor);
            a.PostZ = floor.Z;
            a.PostLook = friend.PostLook;
            a.HasPost = true;
            a.PostDeep = true;
            a.PeekUntil = 0;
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
        bool after = a.Hunt == HuntReason.Company;
        Agent? lead = CompanyLead(a);
        if (lead is null)
        {
            if (after)
                a.Hunt = HuntReason.None;
            return;
        }
        Vector2 there = PositionOf(lead.EntityIndex);
        float distance = Vector2.Distance(position, there), near = CompanyNear(a);
        if (after)
        {
            if (distance <= near || distance > CompanyT.ReachM * 1.3f || CompanyBusy(a, lead, position))
            {
                a.Hunt = HuntReason.None;
                a.CompanyNextAt = _now + 3;
            }
            else if (Vector2.DistanceSquared(there, a.CompanySeenAt) > 5f * 5f)
                GoAfter(a, lead, there); // they have moved on
            return;
        }
        if (_now < a.CompanyNextAt || distance > CompanyT.ReachM || a.Hunt is not (HuntReason.None or HuntReason.Plan or HuntReason.Gunfire) || CompanyBusy(a, lead, position))
            return;
        // Settled at one objective, a room or two apart is still together.
        bool settled = a.HasPost && lead.HasPost && !lead.Patrolling && (lead.Site == a.Site && PlaysSite(a) || a.HoldSite >= 0 && a.HoldSite == lead.HoldSite);
        if (distance <= (settled ? MathF.Max(CompanyT.SettledM, 2f * near) : near + CompanyT.SlackM))
            return;
        if (!EnsureRoamFields())
            return;
        a.HuntStarted = _now;
        a.Path.Clear();
        a.StuckRun = 0;
        a.HasPost = false; // the next place is by them
        a.PostDeep = false;
        a.Patrolling = false;
        GoAfter(a, lead, there);
        if (a.Hunt == HuntReason.Company)
        {
            Stats.Hunts[(int)HuntReason.Company]++;
            RecordHunt(a);
        }
    }

    /// <summary>How much of its pull a job of its own is left (a repair, a charge, a spot to sit) when it is away from its friend: a friend's company is worth more than most of them.</summary>
    private float AwayFromFriend(Agent? lead, Vector2 job) =>
        lead is null || Vector2.DistanceSquared(PositionOf(lead.EntityIndex), job) <= CompanyT.JobM * CompanyT.JobM ? 1f : CompanyT.JobAwayShare;

    /// <summary>The structure its friend holds, for a side's defenders who hold structures; -1 when the friend holds none.</summary>
    private int CompanyHold(Agent a, Agent lead) =>
        lead.Role == Role.Defender && (uint)lead.HoldSite < (uint)_repairs.Length && Standing(_repairs[lead.HoldSite], a.Team)
            && !(lead.HoldSite == a.NoRouteSite && _now < a.NoRouteUntil) ? lead.HoldSite : -1;

    /// <summary>Something it does not leave for a friend.</summary>
    private bool CompanyBusy(Agent a, Agent lead, Vector2 position)
    {
        if (a.Interacting || a.Goal is Goal.Engage or Goal.Cover or Goal.Assist or Goal.Repair or Goal.Charge or Goal.Mount or Goal.Resupply || Pushing(a) || a.AtLine)
            return true;
        if (!PlaysSite(a))
            return false;
        if (lead.Site != a.Site && OrderedSiteFor(a) >= 0)
            return true;
        ref Site s = ref _sites[a.Site];
        float mine = Vector2.DistanceSquared(position, s.Stand);
        // At, or nearer than their friend to, work that has to be done now: the friend comes to them.
        return StanceOf(a.Site, a.Team) == Stance.Stop && mine < 60f * 60f
            || StanceOf(a.Site, a.Team) is Stance.Take or Stance.Guard && (mine < 15f * 15f || !CrewHasIt(a, 0.5f) && mine < 60f * 60f);
    }

    private void GoAfter(Agent a, Agent lead, Vector2 there)
    {
        // To a place of its own beside them, not onto their heels: the same side of them each time.
        float side = PersonaHash.Float(a.P.Seed, "company_side", -MathF.PI, MathF.PI);
        float z = _entities[lead.EntityIndex].Z;
        a.CompanySeenAt = there;
        Vector3 to = new(there + new Vector2(MathF.Cos(side), MathF.Sin(side)) * 3f, z);
        if (!MapSnapToFloor(to, out Vector3 floor) || Vector2.DistanceSquared(Flat(floor), there) > 6f * 6f)
        {
            if (!MapSnapToFloor(new Vector3(there, z), out floor))
            {
                a.Hunt = HuntReason.None;
                a.CompanyNextAt = _now + 4;
                return;
            }
        }
        a.Hunt = HuntReason.Company;
        a.HuntPoint = Flat(floor);
        a.HuntZ = floor.Z;
        a.HuntUntil = _now + 30;
        a.HuntFlow = null;
        a.HuntArsUntil = 0;
        a.HasHuntVia = false;
        a.HasSteer = false;
    }

    /// <summary>The next step after its friend; false once it is with them, or cannot get there.</summary>
    private bool CompanySteer(Agent a, Vector2 position)
    {
        if (Vector2.DistanceSquared(position, a.HuntPoint) >= 9f && RouteTo(a, position, a.HuntPoint, a.HuntZ))
            return true;
        a.Hunt = HuntReason.None;
        a.CompanyNextAt = _now + (Vector2.DistanceSquared(position, a.HuntPoint) < 9f ? 1 : 8);
        return false;
    }

    /// <summary>
    /// For the one in front, at the steering cadence: a friend is behind it and coming, and nothing is going on, so it eases off,
    /// or stops for a moment when they are further back. Never for long, and not again for a while.
    /// </summary>
    private void EaseForCompany(Agent a, Vector2 position)
    {
        a.CompanyEases = false;
        if (a.Party < 0 || !CompanyT.Enabled || a.Goal is not (Goal.Roam or Goal.Objective or Goal.GoZone) || a.Suppression > 0 || SeesAnyone(a) || Pushing(a)
            || CompanyLead(a) is not null || BelievedEnemyNear(a, position, Scaled(45f), a.P.MemorySeconds)
            || PlaysSite(a) && a.Goal == Goal.Objective && (StanceOf(a.Site, a.Team) == Stance.Stop
                || Vector2.DistanceSquared(position, _sites[a.Site].Stand) < BySite(_sites[a.Site], 25f) * BySite(_sites[a.Site], 25f)))
            return;
        float behind = 0;
        foreach (Agent m in _agents)
        {
            if (m == a || m.Party != a.Party || m.Team != a.Team || !WithCompany(m) || m.Goal is Goal.Engage or Goal.Cover or Goal.Camp || m.Interacting)
                continue;
            float d = Vector2.Distance(PositionOf(m.EntityIndex), position);
            if (d <= CompanyT.WaitReachM)
                behind = MathF.Max(behind, d);
        }
        if (behind < CompanyNear(a) + 3f)
            return;
        a.CompanyEases = true;
        if (behind > CompanyNear(a) + CompanyT.SlackM && _now >= a.CompanyWaitNextAt)
        {
            a.CompanyWaitUntil = _now + CompanyT.WaitS * PersonaHash.Float(a.P.Seed, "company_wait", 0.6f, 1.4f);
            a.CompanyWaitNextAt = a.CompanyWaitUntil + CompanyT.WaitEveryS;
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
        foreach (var party in _agents.Where(x => x.Party >= 0 && !x.LoneWolf).GroupBy(x => (x.Team, x.Party)).OrderBy(g => g.Key))
        {
            Role most = party.GroupBy(x => x.Role).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key != Role.Seeker).ThenBy(g => g.Key).First().Key;
            if (most == Role.None)
                continue;
            foreach (Agent odd in party.Where(x => x.Role != most && x.Role != Role.None).ToList())
            {
                Agent? swap = _agents.FirstOrDefault(x => x.Team == odd.Team && x.Party < 0 && x.Role == most && !x.Interacting && WantsDefendSeat(x) == (odd.Role == Role.Defender))
                    ?? _agents.FirstOrDefault(x => x.Team == odd.Team && x.Party < 0 && x.Role == most && !x.Interacting);
                if (swap is null)
                    break;
                Role was = odd.Role;
                SwapRole(odd, most);
                SwapRole(swap, was);
            }
        }
    }

    private void SwapRole(Agent a, Role role)
    {
        Stats.Roles[(int)a.Role]--;
        a.Role = role;
        Stats.Roles[(int)role]++;
        a.Site = -1;
        a.SiteReviewAt = _now;
        a.Interacting = a.HasPost = a.BackHold = a.HasSteer = false;
        a.NeedsDecision = true;
        RecordRole(a);
    }
}
