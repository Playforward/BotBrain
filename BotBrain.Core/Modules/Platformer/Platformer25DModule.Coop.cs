using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// What takes more than one: plates that must be held down together to open a door, shared out by the side (Mind/TeamPlanner.cs); a thing
/// dragged onto a plate where there are too few players; and grabbing a friend for the fun of it.
/// </summary>
internal sealed partial class Platformer25DModule
{
    /// <summary>The door each group of plates opens, by entity; 0 where that cannot be told. A door shut no more stays open.</summary>
    private uint[]? _groups;

    /// <summary>A plate as a goal's number: below nought, where no game's own goals are.</summary>
    private static int PlateGoal(uint plate) => -1 - (int)(plate & 0x3fffffff);

    /// <summary>
    /// Which door a group of plates belongs to is not said: the nearest shut one to the plates, each door once. [guess]
    /// </summary>
    private uint[] Groups(WorldContext ctx)
    {
        if (_groups is not null || _finish?.CoopSwitchIds is not { Count: > 0 } plates)
            return _groups ?? [];
        List<int> shut = [.. _doors.Where(d => Alive(ctx.Entities[d]))];
        uint[] doors = new uint[plates.Count];
        for (int left = Math.Min(shut.Count, plates.Count); left > 0; left--)
        {
            (float Away, int Group, int Door) best = (float.PositiveInfinity, -1, -1);
            for (int g = 0; g < plates.Count; g++)
            {
                if (doors[g] != 0 || Middle(ctx, plates[g]) is not { } middle)
                    continue;
                foreach (int d in shut)
                    if (MathF.Abs(ctx.Entities[d].X - middle) is var away && away < best.Away)
                        best = (away, g, d);
            }
            if (best.Group < 0)
                return doors; // the plates are not in sight yet: again next time
            doors[best.Group] = ctx.Entities[best.Door].Id;
            shut.Remove(best.Door);
        }
        return _groups = doors;
    }

    private static float? Middle(WorldContext ctx, uint[] plates)
    {
        float sum = 0;
        foreach (uint p in plates)
        {
            if (!ctx.EntityIndex.TryGetValue(p, out int i))
                return null;
            sum += ctx.Entities[i].X / plates.Length;
        }
        return sum;
    }

    /// <summary>The group to be seen to by whoever is at a place: the nearest whose door is shut, once it is on the screen or near it; -1 for none.</summary>
    private int GroupAt(WorldContext ctx, Agent a, Vector3 at)
    {
        uint[] doors = Groups(ctx);
        int best = -1;
        float nearest = ctx.Controls.ContractOf(a.ModeId)?.ViewM is { Length: > 0 } view ? 1.5f * view[0] : float.PositiveInfinity;
        for (int g = 0; g < doors.Length; g++)
            if (doors[g] != 0 && ctx.EntityIndex.TryGetValue(doors[g], out int d) && Alive(ctx.Entities[d]) && MathF.Abs(ctx.Entities[d].X - at.X) is var away && away < nearest)
                (best, nearest) = (g, away);
        return best;
    }

    private bool ShutBefore(WorldContext ctx, Vector3 at) => _doors.Count > 0 && DoorAhead(ctx, at, 1f, ctx.Course!.Map.PlaneOf(at.Y)) < 3f;

    /// <summary>Whether somebody, or something, holds a plate down.</summary>
    private bool Held(WorldContext ctx, uint plate, uint but)
    {
        if (!ctx.EntityIndex.TryGetValue(plate, out int p))
            return false;
        Vector3 on = ctx.PlaceOf(p), size = SizeOf(ctx.Entities[p]);
        for (int i = 0; i < ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            if (e.Id != but && e.Kind is EntityKind.Player or EntityKind.Deployable && Alive(e) && ctx.InFrame(i) && (e.Flags & EntityFlags.Airborne) == 0
                && ctx.Course!.Map.PlaneOf(e.Y) == ctx.Course.Map.PlaneOf(on.Y) && MathF.Abs(e.X - on.X) < size.X + 0.2f && MathF.Abs(e.Z - on.Z) < size.Z + 0.5f)
                return true;
        }
        return false;
    }

    /// <summary>
    /// The plate this player sees to, 0 for none: what its side asked of it, or, for one who does as it likes, one that nobody else is at
    /// or nearer to, once it is tired of standing before a shut door.
    /// </summary>
    private uint PlateFor(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Vector3 at, Hands can)
    {
        if (_finish?.CoopSwitchIds is not { } groups || GroupAt(ctx, a, at) is not (>= 0 and var g))
            return 0;
        uint[] plates = groups[g];
        if (mind.TeamAssignment is { } asked)
            foreach (uint p in plates)
                if (PlateGoal(p) == asked.GoalId && !OnIt(ctx, p))
                    return p;
        if (r.Plate != 0 && Array.IndexOf(plates, r.Plate) >= 0 && !OnIt(ctx, r.Plate)) // a thing that lies on it does as well
            return r.Plate;
        // Nobody asked it: those who play for the others look for themselves, the rest once they have stood about a while.
        if (mind.TeamFocus < 0.6f && !(ShutBefore(ctx, at) && a.SimRng.NextFloat() < 0.05f + 0.25f * mind.TeamFocus))
            return 0;
        uint best = 0;
        float nearest = float.PositiveInfinity;
        SideScroll25DNavigator course = Course(ctx);
        foreach (uint p in plates)
        {
            if (!ctx.EntityIndex.TryGetValue(p, out int i) || Held(ctx, p, a.EntityId) || Taken(ctx, a, p))
                continue;
            Vector3 there = ctx.PlaceOf(i);
            float away = course.ToGoS(course.Below(at), at.X, course.Below(there), there.X, can.Legs);
            if (away < nearest)
                (best, nearest) = (p, away);
        }
        return best;
    }

    /// <summary>Whether another of the brain's players has gone for a plate.</summary>
    private bool Taken(WorldContext ctx, Agent a, uint plate)
    {
        foreach (Agent o in ctx.Agents)
            if (o != a && o.Alive && ctx.StateOf(o, this) is Runner r && r.Plate == plate)
                return true;
        return false;
    }

    private void StandOnPlate(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Hands can, Vector3 at, int plate, ref ActRecord act)
    {
        r.Note = "to a plate";
        if (!Travel(ctx, a, r, mind, can, at, ctx.PlaceOf(plate), ref act))
            return;
        r.Note = "holding a plate";
        // While the others have yet to come it passes the time; once they are there it stands still.
        if (_finish!.CoopSwitchIds is { } groups && GroupAt(ctx, a, at) is >= 0 and var g)
            foreach (uint p in groups[g])
                if (p != r.Plate && !Held(ctx, p, a.EntityId))
                {
                    if (mind.Patience < 0.8f)
                        Hop(ctx, a, r, can, ref act);
                    return;
                }
    }

    /// <summary>
    /// With fewer players about than plates, a loose thing to hold one down with: which one, 0 for none (or it lies there already).
    /// </summary>
    private uint BlockFor(WorldContext ctx, Agent a, Runner r, Vector3 at, Hands can)
    {
        if (_grabReach <= 0 || can.Grab == 0 || _finish?.CoopSwitchIds is not { } groups || GroupAt(ctx, a, at) is not (>= 0 and var g))
            return 0;
        int players = 0, free = 0;
        for (int i = 0; i < ctx.EntityCount; i++)
            if (ctx.Entities[i].Kind == EntityKind.Player && ctx.Entities[i].Team == a.Team && ctx.InFrame(i))
                players++;
        foreach (uint p in groups[g])
            free += OnIt(ctx, p) ? 0 : 1;
        if (free <= players)
            return 0;
        SideScroll25DNavigator course = Course(ctx);
        uint best = 0;
        float nearest = float.PositiveInfinity;
        for (int i = 0; i < ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            if (e.Kind != EntityKind.Deployable || !Alive(e) || !ctx.InFrame(i))
                continue;
            bool lies = false;
            foreach (uint p in groups[g])
                lies |= OnIt(ctx, p, e.Id);
            float away = course.ToGoS(course.Below(at), at.X, course.Below(ctx.PlaceOf(i)), e.X, can.Legs);
            if (!lies && away < nearest)
                (best, nearest) = (e.Id, away);
        }
        return best;
    }

    /// <summary>Whether a loose thing (that one, or any) lies on a plate.</summary>
    private bool OnIt(WorldContext ctx, uint plate, uint thing = 0)
    {
        if (!ctx.EntityIndex.TryGetValue(plate, out int p))
            return false;
        for (int i = 0; i < ctx.EntityCount; i++)
            if (ctx.Entities[i].Kind == EntityKind.Deployable && (thing == 0 || ctx.Entities[i].Id == thing) && ctx.InFrame(i)
                && MathF.Abs(ctx.Entities[i].X - ctx.Entities[p].X) < SizeOf(ctx.Entities[p]).X && ctx.Course!.Map.PlaneOf(ctx.Entities[i].Y) == ctx.Course.Map.PlaneOf(ctx.Entities[p].Y))
                return true;
        return false;
    }

    private void DragBlock(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Hands can, Vector3 at, int block, int plate, ref ActRecord act)
    {
        r.Note = "dragging something onto a plate";
        r.GotOnAt = ctx.Now;
        Vector3 thing = ctx.PlaceOf(block), to = ctx.PlaceOf(plate);
        float half = SizeOf(ctx.Entities[block]).X;
        if (MathF.Abs(thing.X - at.X) - half > 0.8f * _grabReach || MathF.Abs(thing.Z - at.Z) > 1.5f || Course(ctx).Map.PlaneOf(thing.Y) != Course(ctx).Map.PlaneOf(at.Y))
        {
            Travel(ctx, a, r, mind, can, at, thing with { X = thing.X + MathF.Sign(at.X - thing.X) * (half + 0.3f * _grabReach) }, ref act);
            return;
        }
        act.Held |= can.Grab;
        // It keeps to the side of the thing it took hold on, and lets go once that lies on the plate.
        Steer(at.X, at.X + (to.X - thing.X) * (MathF.Abs(to.X - thing.X) > 0.1f ? 1f : 0f), ref act);
    }

    /// <summary>
    /// Somebody of its own side to grab, now and then: those who are only here for the fun of it, and whoever has had enough for the moment;
    /// never where it could cost anybody a life.
    /// </summary>
    private uint FriendToGrab(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Vector3 at)
    {
        if (r.Friend != 0 && ctx.Now < r.GrabUntil)
            return r.Friend;
        r.Friend = 0;
        bool fools = mind.After(MatchMotivation.JustVibing) || mind.IsReckless || mind.IsBored || mind.TiltDrive > 0.6f;
        if (_grabReach <= 0 || !fools || r.Plate != 0 || ctx.Now < r.NextPrankAt || !Safe(ctx, at))
            return 0;
        for (int i = 0; i < ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            if (e.Kind != EntityKind.Player || e.Id == a.EntityId || e.Team != a.Team || !Alive(e) || !ctx.InFrame(i) || (e.Flags & EntityFlags.Airborne) != 0
                || Vector3.Distance(ctx.PlaceOf(i), at) > _grabReach + 0.6f || ctx.AgentOfEntity[i] < 0 && mind.EdgeOf(e.Id, RelationKind.Friend) < 0.3f)
                continue; // a person is left in peace unless they know one another
            r.NextPrankAt = ctx.Now + a.SimRng.Range(12f, 30f);
            if (a.SimRng.NextFloat() > 0.6f)
                return 0;
            r.GrabUntil = ctx.Now + a.SimRng.Range(0.5f, 1.2f);
            return e.Id;
        }
        return 0;
    }

    /// <summary>By a place one comes back to, with nothing near that hurts.</summary>
    private bool Safe(WorldContext ctx, Vector3 at)
    {
        if (_finish is not { } finish)
            return false;
        foreach (Turn t in _turns.Values)
            if (MathF.Abs(ctx.Entities[t.Index].X - at.X) < 4f)
                return false;
        foreach (float[] c in finish.Checkpoints)
            if (c.Length >= 3 && MathF.Abs(c[0] - at.X) < 3f && MathF.Abs(c[1] - at.Y) < 1f)
                return true;
        return false;
    }

    private static void GrabFriend(WorldContext ctx, Runner r, Hands can, Vector3 at, Vector3 friend, ref ActRecord act)
    {
        r.Note = "fooling about with a friend";
        r.GotOnAt = ctx.Now;
        if (MathF.Abs(friend.X - at.X) > 0.6f)
            Steer(at.X, friend.X, ref act);
        act.Held |= can.Grab;
    }

    // ---- What the side wants done ----

    public void UpdateTeamPlan(WorldContext ctx, byte team, List<TeamObjectiveSlot> slots)
    {
        if (_finish?.CoopSwitchIds is not { } groups)
            return;
        Look(ctx);
        foreach (Agent a in ctx.Agents)
        {
            if (a.Team != team || !a.Alive || a.EntityIndex < 0 || GroupAt(ctx, a, ctx.PlaceOf(a.EntityIndex)) is not (>= 0 and var g))
                continue;
            foreach (uint p in groups[g])
            {
                bool there = !ctx.EntityIndex.TryGetValue(p, out int i) || OnIt(ctx, p);
                foreach (TeamObjectiveSlot s in slots)
                    there |= s.GoalId == PlateGoal(p);
                if (!there)
                    slots.Add(new TeamObjectiveSlot(PlateGoal(p), ctx.PlaceOf(i), 1f, 1, Urgent: false));
            }
        }
    }

    public void FitTeamSlots(WorldContext ctx, Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits)
    {
        if (!a.Alive || _hands[a.ModeId] is not { } can)
            return;
        Vector3 at = ctx.PlaceOf(a.EntityIndex);
        SideScroll25DNavigator course = Course(ctx);
        uint mine = (ctx.StateOf(a, this) as Runner)?.Plate ?? 0;
        for (int i = 0; i < slots.Length; i++)
        {
            float away = course.ToGoS(course.Below(at), at.X, course.Below(slots[i].Anchor), slots[i].Anchor.X, can.Legs);
            if (float.IsFinite(away))
                fits[i] = new TeamFit(0.4f + 0.6f * a.Mind.TeamFocus, away * can.Legs.RunMS, TeamRoleHint.Support, Pinned: mine != 0 && PlateGoal(mine) == slots[i].GoalId);
        }
    }

    public int? TeamGoalOf(WorldContext ctx, Agent a) => ctx.StateOf(a, this) is Runner { Plate: not 0 } r ? PlateGoal(r.Plate) : null;
}
