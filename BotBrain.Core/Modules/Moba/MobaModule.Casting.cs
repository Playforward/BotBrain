using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// The abilities: what stops an enemy first and what hurts after it, led by how fast it goes and how good the hand is; the big one kept for
/// when it counts; a shield for a friend. Nothing is cast that the game would refuse: silenced, stunned, too little mana, not ready yet.
/// </summary>
internal sealed partial class MobaModule
{
    /// <summary>How far its ordinary abilities reach: what near and far mean here.</summary>
    private float SpellReach()
    {
        if (_spellReach > 0)
            return _spellReach;
        float reach = 1.3f * _basicReach;
        foreach (Spell s in _spells)
            if (s.AtFoes && !s.Big)
                reach = MathF.Max(reach, s.ReachM);
        return _spellReach = reach;
    }

    private float _spellReach;

    /// <summary>Whether the game would let it cast that now.</summary>
    private bool Ready(WorldContext ctx, Agent a, Spell s) => (!_knows.TryGetValue(a.EntityId, out HashSet<int>? his) || his.Contains(s.Id)) && ctx.CooldownLeft(a.EntityId, s.Id) <= 0 && !ctx.Has(a.EntityId, StatusKind.Silenced) && !ctx.Has(a.EntityId, StatusKind.Stunned)
        && (s.Pool is not { } pool || !(ctx.ResourceOf(a.EntityId, pool) < s.Cost));

    private Spell? Pick(WorldContext ctx, Agent a, Func<Spell, bool> fits)
    {
        foreach (Spell s in _spells)
            if (!s.Recalls && fits(s) && Ready(ctx, a, s))
                return s;
        return null;
    }

    /// <summary>It has settled on an ability: now the cursor has to get there. How far off its aim will be is settled with it.</summary>
    private static void Begin(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Spell s, uint on)
    {
        float far = ctx.EntityIndex.TryGetValue(on, out int i) ? Vector2.Distance(ctx.PositionOf(i), ctx.PositionOf(a.EntityIndex)) : 0;
        float miss = s.AtFoes ? 0.35f * hands.AimNoise * far : 0;
        (r.Casting, r.CastOn, r.CastSince, r.CastMiss) = (s, on, ctx.Now, new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * miss);
    }

    private static void Send(WorldContext ctx, Agent a, Spell s, uint on, Vector3 at) =>
        ctx.Out.AddCommand(new CommandRecord { Slot = (ushort)a.Slot, Kind = CommandKind.UseItem, Id = (ushort)s.Id, TargetEntity = on, X = at.X, Y = at.Y, Z = at.Z });

    /// <summary>Bringing the cursor to where the thing has to go, and letting it off.</summary>
    private void Cast(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, Vector2 at, ref ActRecord act)
    {
        Spell s = r.Casting!;
        bool self = r.CastOn == a.EntityId;
        if (!Ready(ctx, a, s) || !ctx.EntityIndex.TryGetValue(r.CastOn, out int on) || !Alive(ctx.Entities[on]) || !ctx.InFrame(on) || ctx.Now - r.CastSince > 1)
        {
            r.Casting = null; // it cannot now, or there is nobody there any more
            return;
        }
        ref EntityRecord e = ref ctx.Entities[on];
        Vector2 there = new(e.X, e.Y);
        if (s.AtFoes)
        {
            // Where they will be: the better the player, the more of it.
            float flies = s.CastS + s.DelayS + (s.SpeedMS > 0 ? Vector2.Distance(at, there) / s.SpeedMS : 0);
            bool stands = ctx.Has(e.Id, StatusKind.Stunned) || ctx.Has(e.Id, StatusKind.Rooted);
            there += (stands ? default : new Vector2(e.Vx, e.Vy) * flies * Math.Clamp(0.6f + 0.2f * mind.Skill, 0.1f, 1f)) + r.CastMiss;
        }
        if (s.OnPlace && Vector2.Distance(at, there) > s.ReachM)
            there = at + Vector2.Normalize(there - at) * s.ReachM;
        float off = self ? 0 : Point(ctx, r, pad, hands, there - at, ref act);
        if (off > 0.6f && ctx.Now - r.CastSince < 0.45)
            return;
        Send(ctx, a, s, s.AtFoes && s.OnPlace ? 0 : r.CastOn, new Vector3(self || !s.AtFoes ? there : at + r.Cursor, e.Z));
        r.Casting = null;
        r.BusyUntil = ctx.Now + s.CastS;
        r.NextCastAt = r.BusyUntil + 0.1 + 0.6 * hands.ReactionS;
        if (s.Stops)
            (r.StopOn, r.StopLandsBy) = (e.Id, ctx.Now + s.CastS + s.DelayS + (s.SpeedMS > 0 ? Vector2.Distance(at, there) / s.SpeedMS : 0) + 0.25);
    }

    /// <summary>
    /// What to throw at somebody next: what stops them, while that is ready and leaves enough for what follows; then what hurts, once they
    /// are stopped or it has missed; the big one when they are stopped, nearly dead or several. Null for nothing now.
    /// </summary>
    private Spell? NextAt(WorldContext ctx, Agent a, Laner r, in MindFrame mind, int foe, float away)
    {
        ref EntityRecord e = ref ctx.Entities[foe];
        bool stopped = ctx.Has(e.Id, StatusKind.Stunned) || ctx.Has(e.Id, StatusKind.Rooted);
        float hp = Health(e), mana = ctx.ResourceOf(a.EntityId, ResourceKind.Mana);
        Spell? stop = null, hurt = null, big = null;
        bool nearly = false;
        foreach (Spell s in _spells)
        {
            if (!s.AtFoes || !Ready(ctx, a, s))
                continue;
            if (away > (s.Stops ? 0.92f : 0.95f) * s.ReachM)
            {
                nearly |= s.Stops && !s.Big; // a step nearer and that comes first
                continue;
            }
            if (s.Big)
                big ??= s;
            else if (s.Stops)
                stop ??= s;
            else
                hurt ??= s;
        }
        if (!stopped && r.StopOn == e.Id && ctx.Now < r.StopLandsBy)
            return null; // it is on its way: what follows is held back for it
        if (big is not null && (stopped || hp < 0.4f || FoesNear(ctx, a, new Vector2(e.X, e.Y), MathF.Max(3f, big.AreaM)) > 1) && hp > 0.08f
            && mind.ResourceHabit != ResourceHabit.Compulsive | (stopped && hp < 0.7f))
            return big;
        if (stop is not null && !stopped && (hurt is null || float.IsNaN(mana) || mana >= stop.Cost + hurt.Cost || mana < hurt.Cost) && hp > 0.1f)
            return stop;
        return nearly && stop is null && !stopped && hp > 0.1f ? null : hurt;
    }

    private static int FoesNear(WorldContext ctx, Agent a, Vector2 at, float reach)
    {
        int n = 0;
        foreach (ref Track t in a.Perception.Tracks.AsSpan())
            if (t.State == TrackState.Visible && ctx.EntityIndex.TryGetValue(t.Entity, out int i) && ctx.InFrame(i) && Alive(ctx.Entities[i]) && Vector2.Distance(ctx.PositionOf(i), at) < reach)
                n++;
        return n;
    }

    /// <summary>A fight: near enough for its abilities and no nearer than it likes, never standing still, the basic between them.</summary>
    private void Fight(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, Vector2 at, int foe, ref ActRecord act)
    {
        ref EntityRecord e = ref ctx.Entities[foe];
        Vector2 there = new(e.X, e.Y), to = there - at;
        float away = to.Length();
        if (ctx.Now >= r.NextCastAt)
        {
            if (Health(ctx.Entities[a.EntityIndex]) < 0.5f && ctx.Now - r.HurtAt < 1.5 && Pick(ctx, a, s => (s.Mends || s.Shields) && !s.Big) is { } help && a.SimRng.NextFloat() < 0.5f)
                Begin(ctx, a, r, mind, hands, help, a.EntityId);
            else if (NextAt(ctx, a, r, mind, foe, away) is { } next)
                Begin(ctx, a, r, mind, hands, next, e.Id);
            else
                r.NextCastAt = ctx.Now + 0.1; // looks again in a moment
        }
        Dance(ctx, a, r, mind, hands, pad, at, there, ref act);
        float off = Point(ctx, r, pad, hands, to, ref act);
        if (away <= _basicReach && off < 1f)
            act.Held |= pad.Basic;
    }

    /// <summary>Its feet in a fight: to where it hits from, back from whoever comes too near, and from side to side meanwhile.</summary>
    private void Dance(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, Vector2 at, Vector2 there, ref ActRecord act)
    {
        float away = Vector2.Distance(at, there), likes = _basicReach * (0.92f - 0.3f * mind.Closeness);
        bool dives = r.Dives && r.DiveOn == r.Foe;
        if (away > likes + 0.5f)
        {
            // Not in under a tower on the way, unless it means to.
            Vector2 next = at + (there - at) / away * 2f;
            int tower = TowerOver(ctx, a.Team, next, 0.7f);
            if (tower < 0 || dives || Cover(ctx, a.Team, tower) > 0 && ctx.Now >= r.TowerOnMeUntil)
            {
                Go(ctx, a, r, hands, pad, at, there, likes, ref act);
                return;
            }
        }
        if (ctx.Now > r.SideUntil)
        {
            r.SideUntil = ctx.Now + a.SimRng.Range(0.4f, 1.3f);
            r.Side = a.SimRng.NextFloat() < 0.25f + 0.6f * mind.Footwork ? (r.Side > 0 ? -1 : 1) : 0;
        }
        Vector2 to = away > 0.01f ? (there - at) / away : Vector2.UnitX, step = new Vector2(-to.Y, to.X) * r.Side;
        if (away < likes - 1f)
            step -= to;
        Vector2 foot = at + step;
        if (step != default && ctx.Ground.MapStandable(new Vector3(foot, 0), a.Team) && (dives || TowerOver(ctx, a.Team, foot, 0.5f) < 0 || TowerOver(ctx, a.Team, at, 0f) >= 0))
            Step(ctx, a, step, ref act);
    }

    /// <summary>Somebody of its side in trouble: a shield or a mend for them, then what stops whoever is at them, and then that one.</summary>
    private void LookOut(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, Vector2 at, int friend, ref ActRecord act)
    {
        r.Note = "looking out for somebody";
        Vector2 theirs = ctx.PositionOf(friend);
        uint friendId = ctx.Entities[friend].Id;
        int foe = _hurt.TryGetValue(friendId, out (double At, uint By) hurt) && ctx.EntityIndex.TryGetValue(hurt.By, out int by) && ctx.InFrame(by) && Alive(ctx.Entities[by]) ? by : -1;
        float away = Vector2.Distance(at, theirs), foeAway = foe >= 0 ? Vector2.Distance(at, ctx.PositionOf(foe)) : float.PositiveInfinity;
        if (ctx.Now >= r.NextCastAt)
        {
            r.NextCastAt = ctx.Now + 0.1;
            if (Pick(ctx, a, s => s.Delivery == DeliveryKinds.Ally && (s.Mends || s.Shields) && away < 0.95f * s.ReachM) is { } help)
                Begin(ctx, a, r, mind, hands, help, friendId);
            else if (foe >= 0 && Pick(ctx, a, s => (s.Stops || s.Hampers) && !s.Big && foeAway < 0.92f * s.ReachM) is { } stop && !ctx.Has(ctx.Entities[foe].Id, StatusKind.Stunned))
                Begin(ctx, a, r, mind, hands, stop, ctx.Entities[foe].Id);
        }
        if (foe >= 0 && foeAway < 1.2f * SpellReach())
        {
            r.Foe = ctx.Entities[foe].Id;
            if (r.Casting is null)
            {
                Fight(ctx, a, r, mind, hands, pad, at, foe, ref act);
                return;
            }
        }
        else if (TowerOver(ctx, a.Team, theirs, 1f) < 0)
            Go(ctx, a, r, hands, pad, at, theirs, 0.5f * SpellReach(), ref act);
        Point(ctx, r, pad, hands, (foe >= 0 ? ctx.PositionOf(foe) : theirs) - at, ref act);
    }
}
