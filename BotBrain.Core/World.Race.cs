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
/// <para>Two things change. Everybody's wants (World.Plans.cs) turn to kills:
/// holding the busy part of the map, cutting off the way back from the enemy's
/// spawn, going about with a teammate, looking for a fight. And the scoreboard
/// is read: a side in front holds, a side behind hunts, more the more a player
/// cares for its duty.</para>
/// </summary>
public sealed partial class World
{
    private RaceTuning RaceT => _tuning.Race;

    private bool _race;
    private float _raceTarget;
    private float? _raceTimeLeft;
    /// <summary>Set by the first second played after the objectives came; NaN until then.</summary>
    private double _raceFrom = double.NaN;
    private readonly RacePosture[] _racePosture = new RacePosture[256];

    /// <summary>Kills are what this match is about: a score race with nothing to hold, work or carry.</summary>
    internal bool KillRace => _race && _zones.Length == 0 && _sites.Length == 0 && _handCarry.Length == 0;

    private void SetRace(ObjectivesMessage message)
    {
        ObjectiveInfo? race = RaceT.Enabled ? message.Objectives.Find(o => o.Primitive == "score_race") : null;
        _race = race is not null;
        _raceTarget = race?.Target is > 0 ? race.Target.Value : 0;
        _raceTimeLeft = race?.TimeLeftS is > 0 ? race.TimeLeftS : null;
        _raceFrom = double.NaN;
        Array.Clear(_racePosture);
    }

    /// <summary>A side's score: the body's own count, or its kills where the body keeps none.</summary>
    private float RaceScore(byte team) => _teamScores.TryGetValue(team, out float score) ? score : _matchKills[team];

    /// <summary>A side's score less the best of those against it.</summary>
    private float RaceLead(byte team)
    {
        float best = 0;
        foreach (byte other in _teamIds)
            if (HostileTo(team, other))
                best = MathF.Max(best, RaceScore(other));
        return RaceScore(team) - best;
    }

    /// <summary>How much of the race is run, 0 to 1: by the leader's score or by the clock, whichever is further.</summary>
    internal float RaceDone()
    {
        float top = 0;
        foreach (byte team in _teamIds)
            top = MathF.Max(top, RaceScore(team));
        float byScore = top / (_raceTarget > 0 ? _raceTarget : RaceT.AssumedTarget);
        float byClock = _raceTimeLeft is { } left && !double.IsNaN(_raceFrom) ? (float)(_now - _raceFrom) / left : 0;
        return Math.Clamp(MathF.Max(byScore, byClock), 0f, 1f);
    }

    internal RacePosture PostureOf(byte team) => _racePosture[team];

    /// <summary>Once a second: who is in front. A posture once taken is kept until half the margin is gone.</summary>
    private void UpdateRace()
    {
        if (!_race)
            return;
        if (double.IsNaN(_raceFrom))
            _raceFrom = _now;
        bool early = RaceDone() < RaceT.PostureFrom;
        float margin = RaceT.Margin * (_raceTarget > 0 ? _raceTarget : RaceT.AssumedTarget);
        foreach (byte team in _teamIds)
        {
            float lead = early ? 0 : RaceLead(team);
            RacePosture was = _racePosture[team];
            RacePosture now = lead >= margin * (was == RacePosture.Ahead ? 0.5f : 1f) ? RacePosture.Ahead
                : -lead >= margin * (was == RacePosture.Behind ? 0.5f : 1f) ? RacePosture.Behind
                : RacePosture.Level;
            if (now == was)
                continue;
            _racePosture[team] = now;
            Stats.RacePostures[(int)now]++;
            foreach (Agent a in _agents)
                if (a.Team == team && a.Plan != PlanKind.None)
                    a.PlanUntil = Math.Min(a.PlanUntil, _now + IndivRange(a, 2f, 20f)); // the score has changed: each thinks again in its own time
        }
    }

    internal void UpdateRaceForTest() => UpdateRace();

    /// <summary>What a player wants of a kill race: what it would have wanted of an objective, put to ground and kills instead.</summary>
    private void RaceWants(Agent a, Span<float> w)
    {
        ref float take = ref w[(int)PlanKind.Take], patrol = ref w[(int)PlanKind.Patrol];
        w[(int)PlanKind.HoldArea] = 0.6f * take + patrol;
        w[(int)PlanKind.CutOff] = 0.4f * take + 0.5f * w[(int)PlanKind.Raid];
        w[(int)PlanKind.Prowl] += 1f;
        w[(int)PlanKind.StickWith] += 0.8f;
        take = patrol = 0;

        float cares = 0.4f + 0.6f * a.Char.Dutiful;
        void Lean(Span<float> to, PlanKind kind, float by) => to[(int)kind] *= 1f + (by - 1f) * cares;
        switch (PostureOf(a.Team))
        {
            case RacePosture.Ahead:
                Lean(w, PlanKind.HoldArea, 1.6f);
                Lean(w, PlanKind.HoldSpot, 1.4f);
                Lean(w, PlanKind.StickWith, 1.3f);
                Lean(w, PlanKind.Prowl, 0.7f);
                Lean(w, PlanKind.Raid, 0.4f);
                break;
            case RacePosture.Behind:
                Lean(w, PlanKind.Prowl, 1.7f);
                Lean(w, PlanKind.Raid, 1.4f);
                Lean(w, PlanKind.CutOff, 1.4f);
                Lean(w, PlanKind.HoldArea, 0.7f);
                Lean(w, PlanKind.HoldSpot, 0.3f);
                break;
        }
    }

    /// <summary>
    /// The ground worth holding: on the ways between the sides, where its side has lately met the enemy, and not
    /// where a teammate holds already.
    /// </summary>
    private bool AreaToHold(Agent a, Vector2 position, out Vector2 at, out float z) =>
        BestRoamPoint(a, position, i =>
        {
            RoamLayout layout = LayoutFor(a.Team);
            float middle = 1f - MathF.Abs(layout.Front[i] - 0.5f);
            return layout.Route[i] * middle * middle * (1f + 2f * HeatAt(a.Team, _roamPoints[i].Position, RoamZ(i))) * RoomFrom(a, PlanKind.HoldArea, _roamPoints[i].Position);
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
            if (m != a && m.Team == a.Team && m.Plan == kind && Vector2.DistanceSquared(m.PlanPoint, at) < near * near)
                room *= 0.5f;
        return room;
    }

    /// <summary>The roam point worth most by a measure, with some luck in it, that it can walk to and is not at.</summary>
    private bool BestRoamPoint(Agent a, Vector2 position, Func<int, float> worth, out Vector2 at, out float z)
    {
        at = default;
        z = 0;
        if (!EnsureRoamFields())
            return false;
        Vector3 feet = Feet(a);
        float best = 0, here = Scaled(12f);
        int pick = -1;
        for (int i = 0; i < _roamPoints.Length; i++)
        {
            if (Vector2.DistanceSquared(_roamPoints[i].Position, position) < here * here || !float.IsFinite(RoamFlow(a.Team)[i].DistanceFrom(feet)))
                continue;
            float score = worth(i) * (0.4f + IndivFloat(a));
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
        if (_race && _entityIndex.TryGetValue(attacker, out int i) && _agentOfEntity[i] >= 0)
        {
            Agent a = _agents[_agentOfEntity[i]];
            a.WoundedEntity = victim;
            a.WoundedAt = _now;
        }
    }

    /// <summary>How much more it wants to go after an enemy it lost sight of: in a kill race, and more for having hurt it just now.</summary>
    private float RaceChase(Agent a, uint entity) => !_race ? 1f
        : (KillRace ? RaceT.Chase : 1f) * (a.WoundedEntity == entity && _now - a.WoundedAt < RaceT.WoundedS ? RaceT.WoundedChase : 1f);
}
