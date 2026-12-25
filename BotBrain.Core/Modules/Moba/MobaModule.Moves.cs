using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>Getting about on foot with a cursor: where to stand to a wave, a tower and an enemy, and how to get out again.</summary>
internal sealed partial class MobaModule
{
    /// <summary>
    /// One step toward a place, round what is in the way; true once within <paramref name="near"/>. The move axes go by which way the body
    /// faces, as on foot in any game: right, and ahead.
    /// </summary>
    private bool Go(WorldContext ctx, Agent a, Laner r, in PlayerHands hands, Pad pad, Vector2 at, Vector2 to, float near, ref ActRecord act)
    {
        if (Vector2.Distance(at, to) <= near)
        {
            (r.WasAt, r.GotOnAt) = (at, ctx.Now);
            return true;
        }
        float z = ctx.Entities[a.EntityIndex].Z;
        if (Vector2.Distance(r.WayTo, to) > 1.5f || r.Way.Count == 0 && ctx.Now - r.WayFoundAt > 1 || r.WayAt >= r.Way.Count && r.Way.Count > 0 || ctx.Now - r.WayFoundAt > 4)
        {
            Vector3 from = new(at, z), goal = new(to, z);
            if (ctx.Ground.MapClearPath(from, goal, a.Team))
            {
                r.Way.Clear();
                r.Way.Add(goal);
                (r.WayAt, r.WayTo, r.WayFoundAt) = (0, to, ctx.Now);
            }
            else if (ctx.PathBudget > 0)
            {
                ctx.PathBudget--;
                (r.WayAt, r.WayTo, r.WayFoundAt) = (0, to, ctx.Now);
                if (!ctx.Ground.MapFindPath(from, goal, r.Way, ctx.Options.MaxPathNodes, team: a.Team))
                {
                    r.Way.Clear();
                    r.Way.Add(goal);
                }
            }
        }
        while (r.WayAt < r.Way.Count - 1 && Vector2.Distance(at, new Vector2(r.Way[r.WayAt].X, r.Way[r.WayAt].Y)) < 0.8f)
            r.WayAt++;
        Vector2 next = r.WayAt < r.Way.Count ? new Vector2(r.Way[r.WayAt].X, r.Way[r.WayAt].Y) : to, step = next - at;
        step = RoundTowers(ctx, at, step);
        // Wedged against somebody or something: round it for a moment.
        if (Vector2.Distance(at, r.WasAt) > 0.5f)
            (r.WasAt, r.GotOnAt) = (at, ctx.Now);
        else if (ctx.Now - r.GotOnAt > 1.2)
            (r.SkirtUntil, r.GotOnAt, r.Side, r.WayFoundAt) = (ctx.Now + 0.6, ctx.Now, -r.Side, double.NegativeInfinity);
        if (ctx.Now < r.SkirtUntil)
            step = new Vector2(-step.Y, step.X) * r.Side + 0.3f * step;
        Step(ctx, a, step, ref act);
        return false;
    }

    /// <summary>A tower is solid and no part of the map: a step that would run into one goes past it, on the side it is on already. About so wide, m. [guess]</summary>
    private const float TowerWideM = 1.8f;

    private Vector2 RoundTowers(WorldContext ctx, Vector2 at, Vector2 step)
    {
        float far = step.Length();
        if (far < 0.01f)
            return step;
        Vector2 way = step / far;
        for (int i = 0; i < _towers.Length; i++)
        {
            Vector2 to = TowerAt(i) - at;
            float ahead = Vector2.Dot(to, way), beside = way.X * to.Y - way.Y * to.X; // to the left: more than 0
            if (ahead <= 0 || ahead > MathF.Min(far, 2f * TowerWideM) + 0.5f || MathF.Abs(beside) > TowerWideM || !Stands(ctx, _towers[i]))
                continue;
            float away = MathF.Max(0.01f, to.Length());
            Vector2 past = (beside > 0 ? new Vector2(to.Y, -to.X) : new Vector2(-to.Y, to.X)) / away;
            return away < TowerWideM ? past - 0.4f * to / away : past + 0.3f * way;
        }
        return step;
    }

    /// <summary>The stick, for a step in the world.</summary>
    private static void Step(WorldContext ctx, Agent a, Vector2 step, ref ActRecord act)
    {
        if (step.LengthSquared() < 1e-4f)
            return;
        step = Vector2.Normalize(step);
        float yaw = ctx.Entities[a.EntityIndex].Yaw, c = MathF.Cos(yaw), s = MathF.Sin(yaw);
        act.Axis0 = (short)(Math.Clamp(step.X * s - step.Y * c, -1f, 1f) * 32767);
        act.Axis1 = (short)(Math.Clamp(step.X * c + step.Y * s, -1f, 1f) * 32767);
        Vector2 at = ctx.PositionOf(a.EntityIndex);
        a.Nav.HasSteer = true;
        a.Nav.Steer = at + 2f * step;
    }

    /// <summary>
    /// Brings the cursor to a place, from the player, as a hand does: most of the way at once, the rest by and by. The axes say where it is
    /// to the right and ahead of the way the player faces, as a share of how far it can go.
    /// </summary>
    private static float Point(WorldContext ctx, Laner r, Pad pad, in PlayerHands hands, Vector2 offset, ref ActRecord act)
    {
        if (offset.Length() > pad.CursorM)
            offset *= pad.CursorM / offset.Length();
        r.Cursor += (offset - r.Cursor) * (1f - MathF.Exp(-ctx.StepS / Math.Clamp(0.6f * hands.AimTimeS, 0.03f, 0.25f)));
        return Vector2.Distance(r.Cursor, offset);
    }

    /// <summary>Its cursor where it is walking.</summary>
    private static void Point(WorldContext ctx, Laner r, Pad pad, in PlayerHands hands, in ActRecord moves, Agent a, ref ActRecord act)
    {
        Vector2 ahead = a.Nav.HasSteer ? a.Nav.Steer - ctx.PositionOf(a.EntityIndex) : default;
        Point(ctx, r, pad, hands, ahead == default ? r.Cursor : Vector2.Normalize(ahead) * 0.3f * pad.CursorM, ref act);
    }

    /// <summary>What goes out: where the cursor is, by which way the player faces now.</summary>
    private static void SetCursor(WorldContext ctx, Agent a, Laner r, Pad pad, ref ActRecord act)
    {
        float yaw = ctx.Entities[a.EntityIndex].Yaw, c = MathF.Cos(yaw), s = MathF.Sin(yaw);
        act.Axis2 = (short)(Math.Clamp((r.Cursor.X * s - r.Cursor.Y * c) / pad.CursorM, -1f, 1f) * 32767);
        act.Axis3 = (short)(Math.Clamp((r.Cursor.X * c + r.Cursor.Y * s) / pad.CursorM, -1f, 1f) * 32767);
    }

    /// <summary>
    /// Along its lane to where the fight is, a little behind the head of its own wave; further back where it has died before, or is
    /// outnumbered; and never in under a tower without the wave.
    /// </summary>
    private void WalkLane(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, Vector2 at, ref ActRecord act)
    {
        Lane l = _lanes[r.Visits >= 0 ? r.Visits : r.Lane];
        float clash = Clash(ctx, l, a.Team), stand = clash - (0.3f + 0.5f * mind.Patience) * _basicReach;
        if (float.IsNaN(l.Front[a.Team].Ours))
            stand = clash - 1f; // no wave of its own: by its own tower
        Go(ctx, a, r, hands, pad, at, Beside(ctx, a, l, Outside(ctx, l, a.Team, stand)), 1.2f, ref act);
        Point(ctx, r, pad, hands, act, a, ref act);
    }

    /// <summary>No further along a lane than the next tower's reach, unless its own wave stands there.</summary>
    private float Outside(WorldContext ctx, Lane l, byte team, float along)
    {
        if (l.NextFoeTower(ctx, team) is >= 0 and var t && Cover(ctx, team, t) == 0)
            along = MathF.Min(along, l.Along(TowerAt(t), team, out _) - _towers[t].AttackRangeM - 1.5f);
        return MathF.Max(along, 0.05f * l.LengthM);
    }

    /// <summary>A place along a lane, each player a little to its own side of the middle.</summary>
    private static Vector2 Beside(WorldContext ctx, Agent a, Lane l, float along)
    {
        Vector2 on = l.At(along, a.Team), ahead = l.At(along + 2f, a.Team) - l.At(along - 2f, a.Team);
        if (ahead.LengthSquared() < 1e-3f)
            return on;
        ahead = Vector2.Normalize(ahead);
        Vector2 to = on + new Vector2(-ahead.Y, ahead.X) * 3.5f * (2f * a.Mind.OwnUnit("side_of_lane", a.Slot) - 1f);
        return ctx.Ground.MapStandable(new Vector3(to, 0), a.Team) ? to : on;
    }

    /// <summary>Back: behind its own foremost tower, or home when that is nearer; a spell to get away with on the way.</summary>
    private void FallBack(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, Vector2 at, ref ActRecord act)
    {
        r.Note = ctx.Now < r.TowerOnMeUntil ? "out from under a tower" : "falling back";
        r.Dives = false;
        Lane l = _lanes[r.Visits >= 0 ? r.Visits : r.Lane];
        float along = l.Along(at, a.Team, out float beside), tower = l.OwnTower(ctx, a.Team) is >= 0 and var t ? l.Along(TowerAt(t), a.Team, out _) - 0.4f * _towers[t].AttackRangeM : 0;
        bool hurt = Health(ctx.Entities[a.EntityIndex]) < RunsAt(mind) + 0.1f;
        // Only out of reach, when that is all it is; to safety, when it is losing.
        float to = hurt ? along > tower + 1f ? tower : 0 : along - 0.8f * SpellReach();
        Vector2 back = beside > SpellReach() ? l.At(MathF.Min(along, MathF.Max(tower, 0)), a.Team) : l.At(MathF.Max(0, to), a.Team);
        Go(ctx, a, r, hands, pad, at, back, 1f, ref act);
        Point(ctx, r, pad, hands, act, a, ref act);
        if (ctx.Now - r.HurtAt < 1.5 && ctx.Now >= r.NextCastAt && NearestFoe(ctx, a, at, out float away) is >= 0 and var foe)
        {
            if (hurt && Pick(ctx, a, s => s.Mends || s.Shields || s.Speeds) is { } help)
                Begin(ctx, a, r, mind, hands, help, a.EntityId);
            else if (away < 0.6f * SpellReach() && Pick(ctx, a, s => (s.Stops || s.Hampers) && !s.Big && away < 0.9f * s.ReachM) is { } stop)
                Begin(ctx, a, r, mind, hands, stop, ctx.Entities[foe].Id);
        }
    }

    private static int NearestFoe(WorldContext ctx, Agent a, Vector2 at, out float away)
    {
        int best = -1;
        away = float.PositiveInfinity;
        foreach (ref Track t in a.Perception.Tracks.AsSpan())
            if (t.State == TrackState.Visible && ctx.EntityIndex.TryGetValue(t.Entity, out int i) && ctx.InFrame(i) && Alive(ctx.Entities[i]) && Vector2.Distance(ctx.PositionOf(i), at) is var d && d < away)
                (best, away) = (i, d);
        return best;
    }

    /// <summary>Standing still for as long as it takes to be brought home.</summary>
    private void Recall(WorldContext ctx, Agent a, Laner r, in PlayerHands hands, Pad pad, ref ActRecord act)
    {
        r.Note = "on its way home";
        if (_recall is not { } home)
            return;
        if (double.IsNaN(r.RecallSince) || ctx.Now - r.RecallSince > home.CastS + 1 || r.HurtAt > r.RecallSince)
        {
            if (ctx.Now < r.NextCastAt)
                return;
            r.RecallSince = r.NextCastAt = ctx.Now;
            r.NextCastAt += 0.5;
            Send(ctx, a, home, a.EntityId, ctx.PlaceOf(a.EntityIndex));
        }
    }

    /// <summary>A wave: the last hit for those who wait for it, or one after another; and a spell into the thick of it from those in a hurry.</summary>
    private void Farm(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, Vector2 at, int mob, ref ActRecord act)
    {
        ref EntityRecord e = ref ctx.Entities[mob];
        Vector2 there = new(e.X, e.Y);
        float health = Health(e), away = Vector2.Distance(at, there);
        // What one hit took of it, as far as it can tell.
        if (ctx.Now - r.MobHitAt < 0.2 && r.MobHad - health is > 0.02f and < 0.9f)
        {
            r.HitShare += 0.3f * (r.MobHad - health - r.HitShare);
            r.MobHitAt = double.NegativeInfinity;
        }
        r.MobHad = health;
        bool lastHits = LastHits(mind);
        r.Note = lastHits ? "waiting for the last hit" : "pushing the wave";
        Lane l = _lanes[r.Visits >= 0 ? r.Visits : r.Lane];
        float stand = Outside(ctx, l, a.Team, l.Along(there, a.Team, out _) - (0.6f + 0.25f * mind.Patience) * _basicReach);
        // Someone about: a little further off.
        bool company = NearestFoe(ctx, a, at, out float foe) >= 0 && foe < 1.2f * SpellReach();
        if (company)
            stand -= 0.25f * _basicReach * (1.2f - mind.RiskAppetite);
        Vector2 post = Beside(ctx, a, l, stand);
        if (away > 0.95f * _basicReach && Vector2.Distance(at, post) < 1.5f && TowerOver(ctx, a.Team, there, -_basicReach) < 0)
            post = there;
        Go(ctx, a, r, hands, pad, at, post, 0.7f, ref act);
        float off = Point(ctx, r, pad, hands, there - at, ref act);
        if (away <= _basicReach && off < 1f && (!lastHits || health <= r.HitShare * (1.05f + 0.25f * (1f - mind.PrecisionVsSpeed))))
            act.Held |= pad.Basic;
        float mana = ctx.ResourceShare(a.EntityId, ResourceKind.Mana);
        if (!lastHits && !company && mana > (mind.ResourceHabit switch { ResourceHabit.Compulsive => 0.85f, ResourceHabit.Forgetful => 0.45f, _ => 0.65f }) && ctx.Now >= r.NextCastAt
            && Pick(ctx, a, s => s.Hurts && !s.Stops && !s.Big && away < 0.9f * s.ReachM) is { } spell && MobsNear(ctx, a, there, MathF.Max(2f, spell.AreaM)) >= 3)
            Begin(ctx, a, r, mind, hands, spell, e.Id);
    }

    private int MobsNear(WorldContext ctx, Agent a, Vector2 at, float reach)
    {
        int n = 0;
        foreach (int i in _mobs)
            if (ctx.HostileTo(a.Team, ctx.Entities[i].Team) && Vector2.Distance(ctx.PositionOf(i), at) < reach)
                n++;
        return n;
    }

    /// <summary>At a tower, from as far off as it can hit it, while the wave takes the shots.</summary>
    private void Siege(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, Vector2 at, int tower, ref ActRecord act)
    {
        r.Note = "at a tower";
        Vector2 there = TowerAt(tower), from = at - there;
        Vector2 post = there + (from.LengthSquared() > 0.01f ? Vector2.Normalize(from) : Vector2.UnitX) * 0.85f * _basicReach;
        if (Vector2.Distance(at, there) > _basicReach)
            Go(ctx, a, r, hands, pad, at, post, 0.4f, ref act);
        float off = Point(ctx, r, pad, hands, there - at, ref act);
        if (Vector2.Distance(at, there) <= _basicReach && off < 1.5f)
            act.Held |= pad.Basic;
    }
}
