using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>The lanes: how far along them the waves stand, whose towers are left, and how a side shares its players out over them.</summary>
internal sealed partial class MobaModule
{
    /// <summary>A lane, from the one side's base to the other's.</summary>
    private sealed class Lane
    {
        public int Id, From, To;
        public Vector2[] Points = [];
        private float[] _far = [];
        public float LengthM => _far[^1];
        public LaneTowerSpec[] Towers = [];
        /// <summary>For each side: how far its foremost minion has come, and how far the foremost of the other side's (NaN for none).</summary>
        public readonly Dictionary<byte, (float Ours, float Theirs)> Front = [];

        public static Lane Of(LanePushGoal g)
        {
            Lane l = new() { Id = g.Id, From = g.FromTeam, To = g.ToTeam, Points = [.. g.Waypoints.Where(w => w.Length >= 2).Select(w => new Vector2(w[0], w[1]))], Towers = [.. g.Towers] };
            l._far = new float[l.Points.Length];
            for (int i = 1; i < l.Points.Length; i++)
                l._far[i] = l._far[i - 1] + Vector2.Distance(l.Points[i], l.Points[i - 1]);
            return l;
        }

        /// <summary>How far along it a place is, from a side's own base; and how far beside it.</summary>
        public float Along(Vector2 at, byte team, out float beside)
        {
            float best = 0;
            beside = float.PositiveInfinity;
            for (int i = 1; i < Points.Length; i++)
            {
                Vector2 way = Points[i] - Points[i - 1];
                float share = way.LengthSquared() < 1e-4f ? 0 : Math.Clamp(Vector2.Dot(at - Points[i - 1], way) / way.LengthSquared(), 0, 1), off = Vector2.Distance(at, Points[i - 1] + way * share);
                if (off < beside)
                    (beside, best) = (off, _far[i - 1] + share * way.Length());
            }
            return team == To ? LengthM - best : best;
        }

        /// <summary>The place so far along it from a side's own base.</summary>
        public Vector2 At(float along, byte team)
        {
            float far = Math.Clamp(team == To ? LengthM - along : along, 0, LengthM);
            for (int i = 1; i < Points.Length; i++)
                if (far <= _far[i])
                    return Vector2.Lerp(Points[i - 1], Points[i], _far[i] - _far[i - 1] < 1e-4f ? 0 : (far - _far[i - 1]) / (_far[i] - _far[i - 1]));
            return Points[^1];
        }

        /// <summary>The first of the other side's towers still standing, by index; -1 for none.</summary>
        public int NextFoeTower(WorldContext ctx, byte team) => Foremost(ctx, team, theirs: true);
        /// <summary>The foremost of its own that stand.</summary>
        public int OwnTower(WorldContext ctx, byte team) => Foremost(ctx, team, theirs: false);

        private int Foremost(WorldContext ctx, byte team, bool theirs)
        {
            int best = -1;
            float far = theirs ? float.PositiveInfinity : float.NegativeInfinity;
            for (int i = 0; i < Towers.Length; i++)
                if (Towers[i].Team == team != theirs && Stands(ctx, Towers[i]) && Along(new Vector2(Towers[i].X, Towers[i].Y), team, out _) is var along && (theirs ? along < far : along > far))
                    (best, far) = (i, along);
            return best >= 0 ? Global[best] : -1;
        }

        /// <summary>Its towers' numbers among all.</summary>
        public int[] Global = [];
    }

    private Lane[] _lanes = [];
    /// <summary>Every tower once, whichever lanes it stands on.</summary>
    private LaneTowerSpec[] _towers = [];
    private readonly List<int> _mobs = [];
    private uint _frontAt = uint.MaxValue;
    private Spell? _recall;

    public void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals)
    {
        if (!_read)
            Read(ctx);
        _recall = Array.Find(_spells, s => s.Recalls);
        _lanes = [.. goals.OfType<LanePushGoal>().Where(g => !g.Locked && g.Waypoints.Count >= 2).Select(Lane.Of)];
        _towers = [.. _lanes.SelectMany(l => l.Towers).DistinctBy(t => t.Entity)];
        foreach (Lane l in _lanes)
            l.Global = [.. l.Towers.Select(t => Array.FindIndex(_towers, o => o.Entity == t.Entity))];
        _frontAt = uint.MaxValue;
    }

    private int TowerOf(uint entity)
    {
        for (int i = 0; i < _towers.Length; i++)
            if (_towers[i].Entity == entity)
                return i;
        return -1;
    }

    /// <summary>One the game has never shown is taken to stand.</summary>
    private static bool Stands(WorldContext ctx, LaneTowerSpec t) => !ctx.EntityIndex.TryGetValue(t.Entity, out int i) || Alive(ctx.Entities[i]);

    /// <summary>Once a tick: the minions about, and how far each lane's waves have come.</summary>
    private void Fronts(WorldContext ctx)
    {
        if (_frontAt == ctx.Tick)
            return;
        _frontAt = ctx.Tick;
        _mobs.Clear();
        for (int i = 0; i < ctx.EntityCount; i++)
            if (ctx.Entities[i].Kind == EntityKind.Minion && ctx.InFrame(i) && Alive(ctx.Entities[i]))
                _mobs.Add(i);
        foreach (Lane l in _lanes)
            foreach (byte team in ctx.TeamIds)
                l.Front[team] = (float.NaN, float.NaN);
        foreach (int i in _mobs)
        {
            Vector2 at = ctx.PositionOf(i);
            Lane? mine = null;
            float nearest = float.PositiveInfinity;
            foreach (Lane l in _lanes)
            {
                l.Along(at, 0, out float beside);
                if (beside < nearest)
                    (mine, nearest) = (l, beside);
            }
            byte whose = ctx.Entities[i].Team;
            foreach (byte team in ctx.TeamIds)
            {
                (float ours, float theirs) = mine!.Front[team];
                float along = mine.Along(at, team, out _);
                if (team == whose)
                    mine.Front[team] = (float.IsNaN(ours) ? along : MathF.Max(ours, along), theirs);
                else if (ctx.HostileTo(team, whose))
                    mine.Front[team] = (ours, float.IsNaN(theirs) ? along : MathF.Min(theirs, along));
            }
        }
    }

    /// <summary>
    /// Where a lane's fight is, along it from a side's own base: where the waves meet; with only its own wave there, at the head of that; with
    /// only theirs, at its own foremost tower.
    /// </summary>
    private float Clash(WorldContext ctx, Lane l, byte team)
    {
        (float ours, float theirs) = l.Front.GetValueOrDefault(team, (float.NaN, float.NaN));
        float tower = l.OwnTower(ctx, team) is >= 0 and var t ? l.Along(TowerAt(t), team, out _) : 0.1f * l.LengthM;
        if (float.IsNaN(ours))
            return MathF.Min(tower + 2f, float.IsNaN(theirs) ? float.PositiveInfinity : MathF.Max(theirs, 0.1f * l.LengthM));
        return float.IsNaN(theirs) || theirs > ours + SpellReach() ? ours : (ours + theirs) / 2;
    }

    private Vector2 TowerAt(int tower) => new(_towers[tower].X, _towers[tower].Y);

    /// <summary>A tower of the other side's that a place is in reach of, and a little more; -1 for none.</summary>
    private int TowerOver(WorldContext ctx, byte team, Vector2 at, float more)
    {
        for (int i = 0; i < _towers.Length; i++)
            if (ctx.HostileTo(team, (byte)_towers[i].Team) && Vector2.Distance(at, TowerAt(i)) < _towers[i].AttackRangeM + more && Stands(ctx, _towers[i]))
                return i;
        return -1;
    }

    /// <summary>How many of a side's minions a tower has in its reach: while there are any, it shoots at those.</summary>
    private int Cover(WorldContext ctx, byte team, int tower)
    {
        int n = 0;
        foreach (int i in _mobs)
            if (ctx.Entities[i].Team == team && Vector2.Distance(ctx.PositionOf(i), TowerAt(tower)) < _towers[tower].AttackRangeM)
                n++;
        return n;
    }

    private float FoeWaveNear(WorldContext ctx, byte team, Vector2 at)
    {
        float nearest = float.PositiveInfinity;
        foreach (int i in _mobs)
            if (ctx.HostileTo(team, ctx.Entities[i].Team))
                nearest = MathF.Min(nearest, Vector2.Distance(ctx.PositionOf(i), at));
        return nearest;
    }

    /// <summary>Where a side mends and buys: what holds the shop; without one, where its lanes begin.</summary>
    private (Vector2 At, float Reach) Home(WorldContext ctx, Agent a)
    {
        if (_shopItem >= 0)
            for (int i = 0; i < ctx.EntityCount; i++)
                if (ctx.Entities[i].Kind == EntityKind.Pickup && ctx.Entities[i].HeldItem == _shopItem && (ctx.Entities[i].Team == a.Team || ctx.Entities[i].Team == 255))
                    return (ctx.PositionOf(i), _shopReach);
        return (_lanes[0].At(0, a.Team), MathF.Max(4f, _shopReach));
    }

    private bool AtHome(WorldContext ctx, Agent a, Vector2 at) => Home(ctx, a) is var (home, reach) && Vector2.Distance(at, home) < reach;

    // ---- Whose lane is whose ----

    private int LaneOf(int goal) => Array.FindIndex(_lanes, l => l.Id == goal);

    /// <summary>
    /// Its lane: what its side asked of it, or one of its own liking that is not full. Now and then the curious and the bold go over to
    /// another, where one of the others has come too far, once their own wave is well on its way.
    /// </summary>
    private void ChooseLane(WorldContext ctx, Agent a, Laner r, in MindFrame mind)
    {
        if (mind.TeamAssignment is { } asked && LaneOf(asked.GoalId) is >= 0 and var lane)
            r.Lane = lane;
        if (r.Lane < 0 || r.Lane >= _lanes.Length)
        {
            float best = float.NegativeInfinity;
            for (int i = 0; i < _lanes.Length; i++)
            {
                float likes = mind.OwnUnit("likes_lane", i) - 0.6f * Crowd(ctx, a, i);
                if (likes > best)
                    (r.Lane, best) = (i, likes);
            }
        }
        if (r.Visits >= 0)
        {
            if (ctx.Now > r.VisitsUntil || r.Visits >= _lanes.Length)
                r.Visits = -1;
            return;
        }
        if (_lanes.Length < 2 || ctx.Now < r.NextVisitAt)
            return;
        r.NextVisitAt = ctx.Now + a.SimRng.Range(6f, 14f);
        Lane own = _lanes[r.Lane];
        if (Clash(ctx, own, a.Team) < 0.5f * own.LengthM || Health(ctx.Entities[a.EntityIndex]) < 0.6f)
            return;
        float goes = 0.5f * mind.Curiosity + 0.4f * mind.Aggression - 0.2f * mind.Patience + 0.1f * mind.TiltDrive;
        for (int i = 0; i < ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            if (e.Kind != EntityKind.Player || !ctx.HostileTo(a.Team, e.Team) || !Alive(e) || !ctx.InFrame(i))
                continue;
            for (int l = 0; l < _lanes.Length; l++)
                if (l != r.Lane && _lanes[l].Along(ctx.PositionOf(i), a.Team, out float beside) is var far && beside < SpellReach()
                    && far < 0.5f * _lanes[l].LengthM && a.SimRng.NextFloat() < goes - 0.6f * mind.PrivateDangerAt(ctx.PlaceOf(i)))
                {
                    (r.Visits, r.VisitsUntil) = (l, ctx.Now + a.SimRng.Range(20f, 35f));
                    return;
                }
        }
    }

    private int Crowd(WorldContext ctx, Agent a, int lane)
    {
        int n = 0;
        foreach (Agent o in ctx.Agents)
            if (o != a && o.Team == a.Team && ctx.StateOf(o, this) is Laner r && r.Lane == lane)
                n++;
        return n;
    }

    /// <summary>
    /// A place for everybody: as many a lane as there are players to go round, the outer lanes first to have one more (two friends have one
    /// to themselves). A tower with more against it than for it calls for help.
    /// </summary>
    public void UpdateTeamPlan(WorldContext ctx, byte team, List<TeamObjectiveSlot> slots)
    {
        if (_lanes.Length == 0)
            return;
        Fronts(ctx);
        int players = 0;
        foreach (Agent a in ctx.Agents)
            players += a.Team == team ? 1 : 0;
        int each = players / _lanes.Length, more = players % _lanes.Length;
        for (int i = 0; i < _lanes.Length; i++)
        {
            int outer = i % 2 == 0 ? i / 2 : _lanes.Length - 1 - i / 2; // the first, the last, the second ...
            Lane l = _lanes[outer];
            float clash = Clash(ctx, l, team);
            int tower = l.OwnTower(ctx, team);
            bool threatened = tower >= 0 && l.Front[team].Theirs is var wave && wave < l.Along(TowerAt(tower), team, out _) + _towers[tower].AttackRangeM && Pressed(ctx, team, tower);
            int count = _lanes.Length == 1 ? 0 : Math.Max(1, each + (i < more ? 1 : 0) + (threatened ? 1 : 0));
            slots.Add(new TeamObjectiveSlot(l.Id, new Vector3(l.At(clash, team), 0), threatened ? 1.4f : 1f, count, threatened));
        }
    }

    /// <summary>More of the others at one of a side's towers than there are of its own.</summary>
    private bool Pressed(WorldContext ctx, byte team, int tower)
    {
        int balance = 0;
        for (int i = 0; i < ctx.EntityCount; i++)
            if (ctx.Entities[i].Kind == EntityKind.Player && Alive(ctx.Entities[i]) && ctx.InFrame(i) && Vector2.Distance(ctx.PositionOf(i), TowerAt(tower)) < _towers[tower].AttackRangeM + SpellReach())
                balance += ctx.Entities[i].Team == team ? -1 : 1;
        return balance > 0;
    }

    public void FitTeamSlots(WorldContext ctx, Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits)
    {
        if (_pads[a.ModeId] is null)
            return;
        Vector2 at = ctx.PositionOf(a.EntityIndex);
        MindFrame mind = a.Mind;
        for (int i = 0; i < slots.Length; i++)
        {
            int lane = LaneOf(slots[i].GoalId);
            if (lane < 0)
                continue;
            float weight = 0.7f + 0.3f * mind.OwnUnit("likes_lane", lane);
            if (slots[i].Urgent)
                weight *= 0.6f + 0.8f * mind.TeamFocus;
            fits[i] = new TeamFit(weight, Vector2.Distance(at, new Vector2(slots[i].Anchor.X, slots[i].Anchor.Y)),
                slots[i].DesiredCount >= 2 && LooksOut(mind) > 0.6f ? TeamRoleHint.Support : TeamRoleHint.Attack);
        }
    }

    public int? TeamGoalOf(WorldContext ctx, Agent a) => ctx.StateOf(a, this) is Laner { Lane: >= 0 } r && r.Lane < _lanes.Length ? _lanes[r.Lane].Id : null;
}
