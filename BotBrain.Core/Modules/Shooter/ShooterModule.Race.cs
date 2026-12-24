using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>What the scoreboard asks of a side in a match won by a score.</summary>
internal enum RacePosture : byte
{
    /// <summary>Early yet, or too close to call.</summary>
    Level,
    /// <summary>In front: keep it. Hold good ground, make them come.</summary>
    Ahead,
    /// <summary>Behind: kills are needed, and soon.</summary>
    Behind,
}

/// <summary>
/// A match with nothing to take, won by reaching a score first or having the
/// most when time runs out. The body says so with a <c>score_race</c> objective,
/// with the winning score and the time left where it knows them; one that only
/// names it in its manifest is played as before.
/// <para>Two things change. Everybody's wants (ShooterModule.Plans.cs) turn to kills:
/// holding the busy part of the map, cutting off the way back from the enemy's
/// spawn, going about with a teammate, looking for a fight. And the scoreboard
/// is read: a side in front holds, a side behind hunts, more the more a player
/// cares for its duty.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    internal void SetRace(ObjectivesMessage message)
    {
        ObjectiveInfo? race = RaceT.Enabled ? message.Objectives.Find(o => o.Primitive == "score_race") : null;
        Ctx.Race = race is not null;
        Ctx.RaceTarget = race?.Target is > 0 ? race.Target.Value : 0;
        Ctx.RaceTimeLeft = race?.TimeLeftS is > 0 ? race.TimeLeftS : null;
        Ctx.RaceFrom = double.NaN;
        Array.Clear(Ctx.PostureOfTeam);
    }

    /// <summary>A side's score less the best of those against it.</summary>
    private float RaceLead(byte team)
    {
        float best = 0;
        foreach (byte other in Ctx.TeamIds)
            if (Ctx.HostileTo(team, other))
                best = MathF.Max(best, Ctx.RaceScore(other));
        return Ctx.RaceScore(team) - best;
    }

    /// <summary>Once a second: who is in front. A posture once taken is kept until half the margin is gone.</summary>
    internal void UpdateRace()
    {
        if (!Ctx.Race)
            return;
        if (double.IsNaN(Ctx.RaceFrom))
            Ctx.RaceFrom = _now;
        bool early = Ctx.RaceDone() < RaceT.PostureFrom;
        float margin = RaceT.Margin * (Ctx.RaceTarget > 0 ? Ctx.RaceTarget : RaceT.AssumedTarget);
        foreach (byte team in Ctx.TeamIds)
        {
            float lead = early ? 0 : RaceLead(team);
            RacePosture was = Ctx.PostureOfTeam[team];
            RacePosture now = lead >= margin * (was == RacePosture.Ahead ? 0.5f : 1f) ? RacePosture.Ahead
                : -lead >= margin * (was == RacePosture.Behind ? 0.5f : 1f) ? RacePosture.Behind
                : RacePosture.Level;
            if (now == was)
                continue;
            Ctx.PostureOfTeam[team] = now;
            Stats.RacePostures[(int)now]++;
            foreach (Agent a in _agents)
                if (a.Team == team && a.Plan.Kind != PlanKind.None)
                    a.Plan.Until = Math.Min(a.Plan.Until, _now + IndivRange(a, 2f, 20f)); // the score has changed: each thinks again in its own time
        }
    }

    internal void UpdateRaceForTest() => UpdateRace();

    /// <summary>
    /// The ground worth holding: on the ways between the sides, where its side has lately met the enemy, and not
    /// where a teammate holds already.
    /// </summary>
    private bool AreaToHold(Agent a, Vector2 position, out Vector2 at, out float z) =>
        BestRoamPoint(a, position, i =>
        {
            RoamLayout layout = LayoutFor(a.Team);
            float middle = 1f - MathF.Abs(layout.Front[i] - 0.5f);
            return layout.Route[i] * middle * middle * (1f + 2f * Ctx.HeatAt(a.Team, _roamPoints[i].Position, Ctx.RoamZ(i))) * RoomFrom(a, PlanKind.HoldArea, _roamPoints[i].Position);
        }, out at, out z);

    /// <summary>A place on the enemy's way back from its spawn: past the middle, short of the spawn itself.</summary>
    private bool WayFromSpawn(Agent a, Vector2 position, out Vector2 at, out float z) =>
        BestRoamPoint(a, position, i =>
        {
            RoamLayout layout = LayoutFor(a.Team);
            float off = (layout.Front[i] - CutOffFront) / CutOffSpread;
            return layout.Route[i] * MathF.Exp(-off * off) * RoomFrom(a, PlanKind.CutOff, _roamPoints[i].Position);
        }, out at, out z);

    /// <summary>[guess] How far along the way to the enemy's spawn a cut-off is set (1 = at the spawn), and how strictly.</summary>
    private const float CutOffFront = 0.68f, CutOffSpread = 0.12f;

    /// <summary>Less of a place for every teammate set on the same thing near it.</summary>
    private float RoomFrom(Agent a, PlanKind kind, Vector2 at)
    {
        float room = 1f, near = Scaled(RaceT.AreaM);
        foreach (Agent m in _agents)
            if (m != a && m.Team == a.Team && m.Plan.Kind == kind && Vector2.DistanceSquared(m.Plan.Point, at) < near * near)
                room *= 0.5f;
        return room;
    }

    /// <summary>The roam point worth most by a measure, with some luck in it, that it can walk to and is not at.</summary>
    private bool BestRoamPoint(Agent a, Vector2 position, Func<int, float> worth, out Vector2 at, out float z)
    {
        at = default;
        z = 0;
        if (!Nav.EnsureRoamFields())
            return false;
        Vector3 feet = Feet(a);
        float best = 0, here = Scaled(12f);
        int pick = -1;
        for (int i = 0; i < _roamPoints.Length; i++)
        {
            if (Vector2.DistanceSquared(_roamPoints[i].Position, position) < here * here || !float.IsFinite(Nav.RoamFlow(a.Team)[i].DistanceFrom(feet)))
                continue;
            float score = worth(i) * (0.4f + Ctx.IndivFloat(a));
            if (score > best)
                (best, pick) = (score, i);
        }
        if (pick < 0)
            return false;
        Vector3 point = _map.PointAt(_roamPoints[pick]);
        (at, z) = (Flat(point), point.Z);
        return true;
    }

    // ---- An enemy it has hurt. ----

    /// <summary>It hit an enemy: worth finishing, for a while.</summary>
    private void NoteWounded(uint attacker, uint victim)
    {
        if (Ctx.Race && _entityIndex.TryGetValue(attacker, out int i) && _agentOfEntity[i] >= 0)
        {
            Agent a = _agents[_agentOfEntity[i]];
            a.Combat.WoundedEntity = victim;
            a.Combat.WoundedAt = _now;
        }
    }

    /// <summary>How much more it wants to go after an enemy it lost sight of: in a kill race, and more for having hurt it just now.</summary>
    private float RaceChase(Agent a, uint entity) => !Ctx.Race ? 1f
        : (Ctx.KillRace ? RaceT.Chase : 1f) * (a.Combat.WoundedEntity == entity && _now - a.Combat.WoundedAt < RaceT.WoundedS ? RaceT.WoundedChase : 1f);
}
