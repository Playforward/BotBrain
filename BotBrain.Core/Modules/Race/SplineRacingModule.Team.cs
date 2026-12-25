using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Racing for a side: whoever of it lies best is raced for, and the others keep its back free or give it a tow. Who does which the side's
/// planner says (<see cref="ITeamCoordinator"/>), and each goes along with it or not, as with anything a side asks. Where everybody is a
/// side of one there is nothing to share out.
/// </summary>
internal sealed partial class SplineRacingModule
{
    internal const int SlotCover = 1, SlotTow = 2;

    /// <summary>The best placed of a side that is still racing.</summary>
    internal RaceCar? LeadOf(WorldContext ctx, byte team)
    {
        RaceCar? best = null;
        foreach (RaceCar c in _cars)
            if (c.Team == team && Here(ctx, c) && double.IsNaN(c.FinishedAt) && (best is null || c.Total > best.Total))
                best = c;
        return best;
    }

    public void UpdateTeamPlan(WorldContext ctx, byte team, List<TeamObjectiveSlot> slots)
    {
        if (_race is null || _locked)
            return;
        Look(ctx);
        int cars = 0;
        foreach (RaceCar c in _cars)
            cars += c.Team == team && Here(ctx, c) && double.IsNaN(c.FinishedAt) ? 1 : 0;
        if (cars < 2 || LeadOf(ctx, team) is not { } lead)
            return;
        Vector3 at = ctx.PlaceOf(lead.Entity);
        slots.Add(new TeamObjectiveSlot(SlotCover, at, 1f, 1, false));
        if (cars > 2)
            slots.Add(new TeamObjectiveSlot(SlotTow, at, 0.7f, cars - 2, false));
    }

    public void FitTeamSlots(WorldContext ctx, Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits)
    {
        if (!_carOf.TryGetValue(a.EntityId, out RaceCar? car) || LeadOf(ctx, a.Team) is not { } lead || car == lead)
            return; // it is what the others are for
        float back = (float)(lead.Total - car.Total);
        for (int i = 0; i < slots.Length; i++)
            fits[i] = new TeamFit(1f, back, slots[i].GoalId == SlotCover ? TeamRoleHint.Defend : TeamRoleHint.Support);
    }

    /// <summary>Whom of its side it helps, and is near enough to help; null when it races for itself.</summary>
    private RaceCar? HelpsWhom(WorldContext ctx, Agent a, RaceCar car, in MindFrame mind) =>
        mind.TeamAssignment is { GoalId: SlotCover or SlotTow } && !mind.GoesItsOwnWay && LeadOf(ctx, a.Team) is { } lead && lead != car
        && lead.Total - car.Total < 14 * _hands[a.ModeId]!.Drive.LengthM ? lead : null;

    /// <summary>
    /// Its part: in the way of whoever comes from behind, else right behind the one it helps, who gets along the better for it and can be let
    /// have the same back. 0 when there is nothing to do but race.
    /// </summary>
    private int Help(in Drive d, RaceCar lead, RaceCar? back, float gapBack, int bend, bool inBend, float toBend, float brakeM)
    {
        Racer r = d.R;
        if (inBend || toBend < brakeM)
            return 0; // both hands full
        if (d.A.Mind.TeamAssignment is { GoalId: SlotCover } && back is not null && back.Team != d.Car.Team && gapBack < 7 * d.Long && gapBack > 1.1f * d.Long)
        {
            bool near = bend >= 0 && toBend < 2.5f * brakeM + 4 * d.Long;
            r.LaneWant = near ? InsideOf(d.Line, bend) : Beside(d.Line, back);
            (r.BlendWant, r.Note) = (1, "keeps its mate's back free");
            return GoalCover;
        }
        float gap = Gap(d.Track, d.Car, lead);
        if (gap <= 0)
            return 0;
        (r.LaneWant, r.BlendWant, r.Note) = (Beside(d.Line, lead), 1, "behind its mate");
        return GoalTow;
    }
}
