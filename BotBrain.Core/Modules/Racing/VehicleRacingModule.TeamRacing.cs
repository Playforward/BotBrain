using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Racing for a side (V2-J): the first of a side's cars is worth covering. The teammate close behind it, once the side asks
/// (Mind/TeamPlanner.cs) and it goes along, stays there instead of passing, and keeps a rival behind them both from an easy way by.
/// Only with teammates and rivals in the same race. All numbers [guess].
/// </summary>
internal sealed partial class VehicleRacingModule
{
    /// <summary>How far behind, in seconds of driving, a teammate is still the one to cover the first car; and a rival somebody to cover it from.</summary>
    private const float CoverWithinS = 3f, RivalWithinS = 1.2f;
    /// <summary>A first car slower than this share of what the road allows is in trouble: nobody waits behind it.</summary>
    private const float InTroubleShare = 0.55f;

    /// <summary>A car as a goal's number: below nought, where no game's own goals are.</summary>
    private static int CarGoal(VehicleState v) => -1 - (int)(v.Id & 0x3fffffff);

    private Agent? RacerIn(VehicleState v) =>
        DriverSeat(v.Class) is var seat and >= 0 && seat < v.Occupant.Length && v.Occupant[seat] is var who and >= 0 && _agentOfEntity[who] is var i and >= 0 ? _agents[i] : null;

    private byte? DriverTeam(VehicleState v) =>
        DriverSeat(v.Class) is var seat and >= 0 && seat < v.Occupant.Length && v.Occupant[seat] is var who and >= 0 ? _entities[who].Team : null;

    private RacingLine? ReadyLine(VehicleState v) =>
        _course is { } c && c.Lines.TryGetValue(v.Class.Spec.Id, out Task<RacingLine?>? line) && line.IsCompletedSuccessfully ? line.Result : null;

    /// <summary>How far round a racer is: gates passed, then how near the next.</summary>
    private (int Passed, float ToGo) HowFar(Agent a, VehicleState v, RacingLine way)
    {
        int passed = a.Vehicle.Racer.Passed, next = passed % _course!.Gates.Length;
        return (passed, MathF.Abs(way.Ahead(v.CourseAt, way.Gate[next])));
    }

    private VehicleState? FirstCar(byte team, out bool rivals)
    {
        VehicleState? first = null;
        (int Passed, float ToGo) best = default;
        int ours = 0;
        rivals = false;
        foreach (VehicleState v in _vehicleList)
        {
            if (v.CourseAt < 0 || !Ctx.VehicleAlive(v) || RacerIn(v) is not { } a || ReadyLine(v) is not { } way || !double.IsNaN(a.Vehicle.Racer.FinishedAt))
                continue;
            if (a.Team != team)
            {
                rivals |= Ctx.HostileTo(team, a.Team);
                continue;
            }
            ours++;
            (int Passed, float ToGo) far = HowFar(a, v, way);
            if (first is null || far.Passed > best.Passed || far.Passed == best.Passed && far.ToGo < best.ToGo)
                (first, best) = (v, far);
        }
        return ours > 1 ? first : null;
    }

    public override void UpdateTeamPlan(WorldContext ctx, byte team, List<TeamObjectiveSlot> slots)
    {
        if (_course is not { Locked: false } || FirstCar(team, out bool rivals) is not { } first || !rivals)
            return;
        slots.Add(new TeamObjectiveSlot(CarGoal(first), VehicleAt(first), 1f, 1, RivalBehind(first, team, out _)));
    }

    public override void FitTeamSlots(WorldContext ctx, Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits)
    {
        if (!Racing(a) || (uint)a.Vehicle.VehicleIndex >= (uint)_vehicleList.Count || _vehicleList[a.Vehicle.VehicleIndex] is not { CourseAt: >= 0 } mine || ReadyLine(mine) is not { } way)
            return;
        for (int i = 0; i < slots.Length; i++)
        {
            int car = slots[i].GoalId;
            VehicleState? first = _vehicleList.Find(v => CarGoal(v) == car);
            if (first is null || first == mine || first.CourseAt < 0 || first.Class.Spec.Id != mine.Class.Spec.Id)
                continue;
            float gap = way.Ahead(mine.CourseAt, first.CourseAt), speed = Ctx.VehicleSpeed(first);
            if (gap > 0 && gap < CoverWithinS * MathF.Max(5f, speed) && speed > InTroubleShare * way.Speed[first.CourseAt])
                fits[i] = new TeamFit(1f, gap, TeamRoleHint.Support);
        }
    }

    /// <summary>A rival's car close behind one of a side's.</summary>
    private bool RivalBehind(VehicleState v, byte team, out VehicleState rival)
    {
        rival = null!;
        if (ReadyLine(v) is not { } way)
            return false;
        float near = RivalWithinS * MathF.Max(5f, Ctx.VehicleSpeed(v));
        foreach (VehicleState o in _vehicleList)
            if (o != v && o.CourseAt >= 0 && o.Class.Spec.Id == v.Class.Spec.Id && DriverTeam(o) is { } theirs && Ctx.HostileTo(team, theirs)
                && way.Ahead(o.CourseAt, v.CourseAt) is > 0 and var gap && gap < near)
                (rival, near) = (o, gap);
        return rival is not null;
    }

    /// <summary>Behind the car it covers: how fast and where on the road. False when the car ahead is not that one.</summary>
    private bool CoverIt(Agent a, VehicleState v, VehicleState front, float gap, float length, float speed, ref float want, ref float target)
    {
        if (a.Mind.TeamAssignment is not { RoleHint: TeamRoleHint.Support } t || t.GoalId != CarGoal(front))
            return false;
        Stats.RaceEscortTicks++;
        target = MathF.Min(target, Ctx.VehicleSpeed(front) + 0.6f * (gap - length - 1f - 0.12f * speed)); // tucked in, out of the wind
        if (RivalBehind(v, a.Team, out VehicleState rival))
            want += Math.Clamp(0.5f * (rival.CourseSide - v.CourseSide), -1.5f, 1.5f) * (0.4f + 0.6f * a.Mind.Aggression); // to the side they would come by
        return true;
    }
}
