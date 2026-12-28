using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// A quiet objective lends its spare defenders to one that is being lost
/// (2026-12-28). Every squad keeps to its own area (ShooterModule.Lanes.cs), so
/// live on 2026-12-27 fifteen stood at an objective nobody came to while the
/// next two were fought over six against six. Once a second each side looks
/// over what it holds: where more stand than a garrison and no enemy is known
/// about, some of the rest go to the nearest one short of men, each in its own
/// time, and stay for a while. The keen, the restless and whoever goes where
/// the fight is go first; campers and holders last. A garrison stays, and
/// nobody goes against a person's order.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>An enemy at an objective counts there this long after it was last seen, seconds [guess].</summary>
    private const float LendContactS = 15f;
    private int[] _siteFriends = [], _siteEnemies = [], _siteLentTo = [], _siteLentFrom = [];

    /// <summary>Whether it is off helping at another objective, or about to be.</summary>
    private static bool Lent(Agent a) => a.Objectives.LentSite >= 0;

    /// <summary>Whose loan it is part of: its own, or that of the friend it goes about with; null for none.</summary>
    private static Agent? LoanOf(Agent a) => Lent(a) ? a : a.Mind.CompanyLead is { } lead && Lent(lead) ? lead : null;

    /// <summary>The objective it was lent to and has set off for; -1 for none.</summary>
    private int LentTo(Agent a) => a.Objectives.LentSite >= 0 && a.Objectives.LentUntil > 0 ? a.Objectives.LentSite : -1;

    internal void UpdateLending()
    {
        ObjectiveTuning tune = _tuning.Objectives;
        int n = _sites.Length;
        if (!tune.LendDefenders || n < 2)
            return;
        if (_siteFriends.Length != n)
            (_siteFriends, _siteEnemies, _siteLentTo, _siteLentFrom) = (new int[n], new int[n], new int[n], new int[n]);
        foreach (byte team in Ctx.TeamIds)
        {
            CountAtSites(team);
            foreach (Agent a in _agents)
                if (a.Team == team && Lent(a))
                    FollowLoan(a);
            for (int hot = 0; hot < n; hot++)
            {
                // Its own, and being taken or outnumbered there.
                Stance stance = StanceOf(hot, team);
                if (stance is not (Stance.Stop or Stance.Hold) || !_sites[hot].Reachable)
                    continue;
                int against = Math.Max(_siteEnemies[hot], stance == Stance.Stop ? 2 : 0); // whoever is taking it, seen or not [guess: two]
                int with = _siteFriends[hot] + _siteLentTo[hot];
                // Two with their hands full see two or three of six: where they are many, some more are about [guess: half as many again].
                if (against >= 2 && against >= with)
                    LendTo(team, hot, Math.Max(1, against + against / 2 - with));
            }
        }
    }

    /// <summary>Who stands at each objective: a side's own, people too, and the enemies it knows of; and who has been lent.</summary>
    private void CountAtSites(byte team)
    {
        Array.Clear(_siteFriends);
        Array.Clear(_siteEnemies);
        Array.Clear(_siteLentTo);
        Array.Clear(_siteLentFrom);
        for (int e = 0; e < Ctx.EntityCount; e++)
        {
            if (Ctx.EntitySeenTick[e] != _tick || _entities[e].Kind != EntityKind.Player || _entities[e].Team != team || (_entities[e].Flags & EntityFlags.Alive) == 0)
                continue;
            if (_agentOfEntity[e] >= 0 && LoanOf(_agents[_agentOfEntity[e]]) is not null)
                continue; // counted below, wherever it has got to
            if (SiteAbout(PositionOf(e)) is var i and >= 0)
                _siteFriends[i]++;
        }
        foreach ((Vector2 at, double seen, _) in KnownEnemies(team).Values)
            if (_now - seen <= LendContactS && SiteAbout(at) is var i and >= 0)
                _siteEnemies[i]++;
        foreach (Agent a in _agents)
            if (a.Team == team && LoanOf(a) is { } l && l.Objectives.LentSite < _sites.Length && l.Objectives.LentFrom < _sites.Length)
            {
                _siteLentTo[l.Objectives.LentSite]++;
                _siteLentFrom[l.Objectives.LentFrom]++;
            }
    }

    /// <summary>The objective a place belongs to: the nearest, if it is close enough to fight over; -1 for none.</summary>
    private int SiteAbout(Vector2 at)
    {
        int best = -1;
        float bestD2 = float.PositiveInfinity;
        for (int i = 0; i < _sites.Length; i++)
        {
            float reach = Ctx.BySite(_sites[i], 45f), d2 = Vector2.DistanceSquared(at, _sites[i].Stand);
            if (d2 < reach * reach && d2 < bestD2)
                (best, bestD2) = (i, d2);
        }
        return best;
    }

    /// <summary>Asks for so many from the quiet objectives in reach, the nearest first.</summary>
    private void LendTo(byte team, int hot, int need)
    {
        ObjectiveTuning tune = _tuning.Objectives;
        Span<bool> asked = stackalloc bool[_sites.Length];
        while (need > 0)
        {
            int from = -1;
            float nearest = Scaled(tune.LendReachM);
            for (int i = 0; i < _sites.Length; i++)
            {
                if (i == hot || asked[i] || StanceOf(i, team) != Stance.Hold || _siteFriends[i] <= tune.LendGarrison || _siteEnemies[i] * 5 > _siteFriends[i])
                    continue;
                float d = Nav.SiteFlow(hot, team).DistanceFrom(new Vector3(_sites[i].Stand, _sites[i].StandZ));
                if (d < nearest)
                    (from, nearest) = (i, d);
            }
            if (from < 0)
                return;
            asked[from] = true;
            // Never all it could spare: what it has lent counts against its share until they are back.
            int all = _siteFriends[from] + _siteLentFrom[from];
            int most = Math.Min(_siteFriends[from] - tune.LendGarrison, (int)MathF.Ceiling(tune.LendShare * (all - tune.LendGarrison)) - _siteLentFrom[from]);
            most = Math.Min(most, need);
            while (most > 0 && Keenest(team, from, hot, most) is { } a)
            {
                int with = 1 + Followers(a);
                a.Objectives.LentSite = hot;
                a.Objectives.LentFrom = from;
                a.Objectives.LentAt = TimingOn ? HearsOfSite(a, hot) : _now;
                a.Objectives.LentUntil = 0;
                _siteFriends[from] -= with;
                _siteLentFrom[from] += with;
                _siteLentTo[hot] += with;
                need -= with;
                most -= with;
            }
        }
    }

    /// <summary>How many friends go where this one goes (ShooterModule.Company.cs).</summary>
    private int Followers(Agent a)
    {
        int count = 0;
        foreach (Agent o in _agents)
            if (o.Mind.CompanyLead == a)
                count++;
        return count;
    }

    /// <summary>Who of a quiet objective's defenders would go first, with no more friends along than may; null when nobody there may.</summary>
    private Agent? Keenest(byte team, int from, int hot, int most)
    {
        Agent? best = null;
        float bestScore = float.NegativeInfinity;
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || a.Team != team || Lent(a) || !FreeToLend(a) || !MayBeLent(a) || SiteAbout(PositionOf(a.EntityIndex)) != from
                || hot == a.Objectives.NoRouteObjectiveSite && _now < a.Objectives.NoRouteObjectiveUntil)
                continue;
            float score = 0.6f * a.Mind.Follows + 0.8f * a.Mind.Aggression + 0.4f * a.Mind.Restless - 1f * a.Mind.Camper
                - (a.Mind.Cast == CastKind.Holder ? 0.5f : 0f) - (OrderedSiteFor(a) == from ? 0.4f : 0f) + a.Mind.Own("lends_itself", -0.2f, 0.2f);
            if (score > bestScore && 1 + Followers(a) <= most)
                (best, bestScore) = (a, score);
        }
        return best;
    }

    /// <summary>Its business is to defend, nothing in hand comes first, and no person has it where it is. A friend's follower goes when the friend does.</summary>
    private bool MayBeLent(Agent a) =>
        a.Objectives.Role is Role.Defender or Role.Attacker && a.Mind.CompanyLead is null && !OrderedByAPerson(a);

    private bool FreeToLend(Agent a) =>
        a.Vehicle.Mode == ControlMode.FootShooter && !a.Objectives.Interacting && _now >= a.Objectives.FlockUntil
        && a.Goal is not (Goal.Engage or Goal.Assist or Goal.Repair or Goal.Charge or Goal.Drive or Goal.Mount or Goal.Cover);

    /// <summary>Whether its squad has a mark a person put down: that stands, for whoever heeds it or not.</summary>
    private bool OrderedByAPerson(Agent a) =>
        Ctx.ChainKnown && (uint)a.Social.Squad < (uint)_squads.Count && Ctx.OrderOf(_squads[a.Social.Squad]) is { Active: true, Issuer: not 0 } o
        && _entityIndex.TryGetValue(o.Issuer, out int i) && _agentOfEntity[i] < 0;

    /// <summary>Sets off once it has taken it in; stays while there is trouble, and at least its time; then its own again.</summary>
    private void FollowLoan(Agent a)
    {
        ref ObjectiveState o = ref a.Objectives;
        int site = o.LentSite;
        bool over = (uint)site >= (uint)_sites.Length || StanceOf(site, a.Team) is not (Stance.Stop or Stance.Hold or Stance.Guard) || !MayBeLent(a);
        if (o.LentUntil <= 0)
        {
            if (over || !a.Alive || _now > o.LentAt + 10) // never found the moment
                o.LentSite = -1;
            else if (_now >= o.LentAt && FreeToLend(a))
            {
                o.LentUntil = _now + Ctx.ByLife(50f) * IndivRange(a, 0.7f, 1.4f);
                Stats.Lent++;
                Ctx.EndCamp(a);
                GoToLent(a, site);
            }
            return;
        }
        if (!over && _now >= o.LentUntil && (StanceOf(site, a.Team) == Stance.Stop || _siteEnemies[site] >= 2))
            o.LentUntil = _now + IndivRange(a, 10f, 20f);
        if (over || _now >= o.LentUntil)
        {
            o.LentSite = -1;
            o.LentUntil = 0;
            o.SiteReviewAt = _now;
        }
    }

    private void GoToLent(Agent a, int site)
    {
        a.Objectives.HoldSite = -1;
        a.Objectives.Site = site;
        a.Objectives.HasPost = false;
        a.Objectives.BackHold = false;
        a.Nav.HasSteer = false;
        a.NeedsDecision = true;
        Stats.SiteSwitches++;
        Ctx.RecordRole(a);
    }
}
