using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// What a shooter's side wants done (V2-J): its objectives, zones and the structures worth holding, told to the planner every game shares
/// (Mind/TeamPlanner.cs), and what the planner asks of a player carried out here. How much each is worth to whom is what
/// <see cref="ChooseSite"/> and <see cref="PickHold"/> go by, and who goes nowhere on request still goes by those alone.
/// </summary>
internal sealed partial class ShooterModule
{
    private enum SlotKind : byte { Site, Zone, Hold }

    /// <summary>What each slot of the side now being planned is, in the planner's order.</summary>
    private readonly List<(SlotKind Kind, int Index)> _planSlots = [];
    private bool[] _planFront = [];

    public override void UpdateTeamPlan(WorldContext ctx, byte team, List<TeamObjectiveSlot> slots)
    {
        _planSlots.Clear();
        for (int i = 0; i < _sites.Length; i++)
        {
            ref Site s = ref _sites[i];
            Stance stance = StanceOf(i, team);
            if (StanceWorth(stance) is not (> 0 and var worth))
                continue;
            if (s.Requires.Length > 0 && stance is Stance.Take or Stance.Hold)
                worth *= 2f; // what the others were taken for
            if (!s.Reachable && stance is Stance.Take or Stance.Stop)
                worth *= 0.3f; // fought round, never worked
            _planSlots.Add((SlotKind.Site, i));
            slots.Add(new TeamObjectiveSlot(s.Id, new Vector3(s.Stand, s.StandZ), worth, 0, stance == Stance.Stop));
        }
        if (_zones.Length > 1)
            for (int i = 0; i < _zones.Length; i++)
            {
                _planSlots.Add((SlotKind.Zone, i));
                slots.Add(new TeamObjectiveSlot(_zones[i].Id, new Vector3(_zones[i].Position, _zones[i].Height), _zones[i].Owner == team ? 1f : 2f, 0, false));
            }
        if (_sites.Length == 0 || _repairs.Length == 0 || GunT.Enabled && IndividualityOn && AllIdlePosts(team))
            return;
        _planFront = FrontOf(team);
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (!_planFront[i] && !(Standing(r, team) && r.Value >= _tuning.Objectives.GuardMinValue) || !Holdable(i, team))
                continue;
            _planSlots.Add((SlotKind.Hold, i));
            slots.Add(new TeamObjectiveSlot(r.Id, new Vector3(r.Stand, r.StandZ), _planFront[i] ? 1f : ValueWeight(r.Value), 0, false));
        }
    }

    /// <summary>Zones are held by squads, as ever.</summary>
    public override bool TeamsBySquad(WorldContext ctx) => _sites.Length == 0 && _zones.Length > 1;

    /// <summary>Which zone a squad was sent to; -1 for none.</summary>
    private int PlannedZone(Squad s) => s.Task.Taken is { } t ? Array.FindIndex(_zones, z => z.Id == t.GoalId) : -1;

    /// <summary>What an objective is worth to a side by how it stands, whoever goes (as <see cref="RoleWeight"/> has it for those it is for).</summary>
    private static float StanceWorth(Stance stance) => stance switch
    {
        Stance.Stop => 3f,
        Stance.Guard => 1.6f,
        Stance.Hold or Stance.Take => 1f,
        _ => 0f,
    };

    public override void FitTeamSlots(WorldContext ctx, Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits)
    {
        Vector3 feet = Feet(a);
        Vector2 at = Flat(feet);
        if (_zones.Length > 1)
            for (int k = 0; k < slots.Length; k++)
                if (_planSlots[k].Kind == SlotKind.Zone)
                    fits[k] = new TeamFit(1f, Vector2.Distance(at, _zones[_planSlots[k].Index].Position), slots[k].Priority > 1f ? TeamRoleHint.Attack : TeamRoleHint.Defend);
        if (a.Objectives.Role is not (Role.Defender or Role.Attacker))
            return; // out for kills
        if (a.Objectives.Role == Role.Defender && FitHolds(a, at, slots, fits))
            return;
        int n = _sites.Length;
        if (n == 0)
            return;
        Span<float> own = stackalloc float[n];
        Span<float> other = stackalloc float[n];
        SiteWants(a, -1, own, other, out bool anyOwn, out _);
        Span<float> wants = anyOwn ? own : other;
        // Whoever is out there and still busy with its own leaves it only for what is more urgent, as with any other news (ReviewSite):
        // the side sends people elsewhere between lives. Attackers taken off one objective halfway for another came to neither.
        float inHand = a.Alive && (uint)a.Objectives.Site < (uint)n && StillItsBusiness(a) ? RoleWeight(a.Objectives.Role, StanceOf(a.Objectives.Site, a.Team)) : 0f;
        // On its way to take one, it turns round for a more urgent one only if that is nearer: every claim anywhere took attackers off
        // theirs twice as often as they went of themselves (V2-J, 58 -> 123 a match), and fewer objectives changed hands.
        float toGo = inHand > 0 && StanceOf(a.Objectives.Site, a.Team) == Stance.Take ? Nav.SiteFlow(a.Objectives.Site, a.Team).DistanceFrom(feet) : float.PositiveInfinity;
        // Somebody it is close to, but no party: those go as one already.
        float pull = 0f;
        int with = -1;
        if (!a.Social.LoneWolf && a.Social.Party < 0 && !(a.Mind.StrongBuddyPos(at, out Vector2 buddyAt, out pull, out with) && Vector2.Distance(at, buddyAt) <= Scaled(60f)))
            with = -1;
        for (int k = 0; k < slots.Length; k++)
        {
            (SlotKind kind, int i) = _planSlots[k];
            if (kind != SlotKind.Site || wants[i] <= 0)
                continue;
            ref Site s = ref _sites[i];
            Stance stance = StanceOf(i, a.Team);
            if (inHand > 0 && i != a.Objectives.Site && RoleWeight(a.Objectives.Role, stance) <= inHand)
                continue;
            float far = Nav.SiteFlow(i, a.Team).DistanceFrom(feet);
            if (i != a.Objectives.Site && float.IsFinite(toGo) && !(far < toGo))
                continue;
            float weight = wants[i] / (StanceWorth(stance) * (s.Requires.Length > 0 && stance is Stance.Take or Stance.Hold ? 2f : 1f))
                * LaneWeight(a, s.Squads) * a.Mind.Taste("taste_site", FeelT.SiteTasteSpread, s.Id);
            if (a.Mind.Follows > 0)
                weight *= 1f + a.Mind.Follows * 3f * a.Mind.HeatAt(s.Position, s.StandZ);
            if (i == with)
                weight *= 1f + 3.5f * pull;
            bool busy = a.Objectives.Site == i && (a.Objectives.Interacting
                || stance == Stance.Stop && Vector2.DistanceSquared(at, s.Stand) < Ctx.BySite(s, 60f) * Ctx.BySite(s, 60f));
            fits[k] = new TeamFit(weight, float.IsFinite(far) ? far : 1000f, stance == Stance.Take ? TeamRoleHint.Attack : TeamRoleHint.Defend, busy);
        }
    }

    /// <summary>A defender whose duty is the front, or another structure: that comes before any objective. False when there is none for it.</summary>
    private bool FitHolds(Agent a, Vector2 at, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits)
    {
        if (a.Objectives.HoldDuty == 0)
            a.Objectives.HoldDuty = DutyOf(a.Mind);
        if (a.Objectives.HoldDuty == DutyObjective || a.Objectives.HoldSite < 0 && _now < a.Objectives.HoldReviewAt)
            return false; // nowhere to stand at the last one: its objective until it thinks again
        bool any = false;
        for (int pass = 0; pass < 2 && !any; pass++) // a guard with nothing but the front to keep keeps that
            for (int k = 0; k < slots.Length; k++)
            {
                (SlotKind kind, int i) = _planSlots[k];
                if (kind != SlotKind.Hold || i == a.Work.NoRouteSite && _now < a.Work.NoRouteUntil || _planFront[i] != (a.Objectives.HoldDuty == DutyFront || pass == 1))
                    continue;
                fits[k] = new TeamFit(LaneWeight(a, _repairs[i].Squads), Vector2.Distance(at, _repairs[i].Stand), TeamRoleHint.Defend);
                any = true;
            }
        return any;
    }

    public override int? TeamGoalOf(WorldContext ctx, Agent a) =>
        a.Objectives.Role == Role.Defender && (uint)a.Objectives.HoldSite < (uint)_repairs.Length ? _repairs[a.Objectives.HoldSite].Id
        : (uint)a.Objectives.Site < (uint)_sites.Length ? _sites[a.Objectives.Site].Id
        : (uint)a.Objectives.Zone < (uint)_zones.Length ? _zones[a.Objectives.Zone].Id : null;

    public override int? TeamOrderOf(WorldContext ctx, Agent a)
    {
        if (!Ctx.ChainKnown || a.Objectives.HoldSite >= 0 || (uint)a.Social.Squad >= (uint)_squads.Count)
            return null;
        if (OrderedSiteFor(a) is var site and >= 0)
            return _sites[site].Id;
        LeadOrder o = Ctx.OrderOf(_squads[a.Social.Squad]);
        return o is { Active: true, Zone: >= 0 } && o.Zone < _zones.Length && a.Objectives.Zone == o.Zone ? _zones[o.Zone].Id : null;
    }

    // ---- what a player makes of it ----

    /// <summary>What its side wants of it, but for an order: those have their own way here (<see cref="OrderedSiteFor"/>).</summary>
    private bool Planned(Agent a, out TeamAssignment asked)
    {
        asked = default;
        if (a.Mind.TeamAssignment is not { IsFormalOrder: false } t)
            return false;
        asked = t;
        return true;
    }

    /// <summary>Its side has asked something new of it, and nothing in hand comes first.</summary>
    private bool PlanIsNews(Agent a) => Planned(a, out TeamAssignment t) && t.IssuedAt != a.Objectives.PlanSeenAt && !a.Objectives.Interacting && _now >= a.Objectives.FlockUntil && LentTo(a) < 0;

    /// <summary>It thinks about where to go anyway, so it looks at what its side wants too.</summary>
    private void NoticePlan(Agent a)
    {
        Mind.NoticeTeam(a);
        if (Planned(a, out TeamAssignment t))
            a.Objectives.PlanSeenAt = t.IssuedAt;
    }

    /// <summary>The objective its side wants it at, while that is its business; -1 for none.</summary>
    private int PlannedSite(Agent a)
    {
        if (!Planned(a, out TeamAssignment t) || OrderedSiteFor(a) >= 0)
            return -1;
        int i = Array.FindIndex(_sites, s => s.Id == t.GoalId);
        if (i < 0 || i == a.Objectives.NoRouteObjectiveSite && _now < a.Objectives.NoRouteObjectiveUntil)
            return -1;
        Stance stance = StanceOf(i, a.Team);
        return RoleWeight(a.Objectives.Role, stance) > 0 || FallbackWeight(a.Objectives.Role, stance) > 0 ? i : -1;
    }

    /// <summary>The structure its side wants held by it; -1 for none.</summary>
    private int PlannedHold(Agent a, bool[] front)
    {
        if (!Planned(a, out TeamAssignment t))
            return -1;
        int i = Array.FindIndex(_repairs, r => r.Id == t.GoalId);
        return i >= 0 && Holdable(i, a.Team) && !(i == a.Work.NoRouteSite && _now < a.Work.NoRouteUntil) && (a.Objectives.HoldDuty != DutyFront || front[i]) ? i : -1;
    }

    /// <summary>With several zones: the one its side wants it at, or, for who does as it likes, now and then one of its own choice.</summary>
    private void ConsiderZone(Agent a)
    {
        int zone = -1;
        if (PlanIsNews(a))
        {
            NoticePlan(a);
            Planned(a, out TeamAssignment t);
            zone = Array.FindIndex(_zones, z => z.Id == t.GoalId);
        }
        else if (a.Mind.GoesItsOwnWay && _now >= a.Objectives.OwnZoneAt)
        {
            a.Objectives.OwnZoneAt = _now + HabitRange(a, 30f, 60f);
            zone = OwnChoiceOfZone(a, a.Objectives.Zone);
        }
        if (zone >= 0)
            a.Objectives.Zone = zone;
    }
}
