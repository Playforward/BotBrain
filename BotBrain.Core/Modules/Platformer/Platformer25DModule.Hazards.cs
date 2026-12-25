using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Things that hurt by turns: flames, crushers, saws. How long each is on and off is learnt by watching. The patient wait for it to go
/// out and then go; the impulsive, and whoever is on tilt, chance it while it is only about to come on. Whoever died there before
/// remembers (<see cref="MindFrame.EpisodicValenceAt"/>) and waits like the patient do.
/// </summary>
internal sealed partial class Platformer25DModule
{
    /// <summary>Half as wide as a player, m; how near it goes to wait; and how high above its feet a thing no longer touches it.</summary>
    private const float BodyM = 0.35f, StandOffM = 0.5f, OverheadM = 1.7f;

    /// <summary>A place remembered worse than this is one that has killed it, not long ago.</summary>
    private const float Burnt = -0.12f;

    private sealed class Turn
    {
        public int Index;
        /// <summary>Which turn this is: it goes up each time the thing goes out.</summary>
        public int Number;
        public bool On, Warns, Seen;
        public double SinceS, OutAt = double.NaN;
        /// <summary>How long it is off, warning included, and how long the warning is; NaN until it has been seen.</summary>
        public float OffS = float.NaN, WarnS = float.NaN;
        public double WarnedAt = double.NaN;
    }

    private readonly Dictionary<uint, Turn> _turns = [];
    private readonly List<int> _prizes = [], _doors = [];
    private readonly List<uint> _gone = [];
    private uint _looked;

    /// <summary>Once a tick: what lies about, and what each thing that hurts is up to.</summary>
    private void Look(WorldContext ctx)
    {
        if (_looked == ctx.Tick)
            return;
        _looked = ctx.Tick;
        _prizes.Clear();
        _doors.Clear();
        for (int i = 0; i < ctx.EntityCount; i++)
        {
            if (!ctx.InFrame(i))
                continue;
            ref EntityRecord e = ref ctx.Entities[i];
            switch (e.Kind)
            {
                case EntityKind.Collectable when Alive(e):
                    _prizes.Add(i);
                    break;
                case EntityKind.Structure when !IsPlatform(ctx, e.Id):
                    _doors.Add(i);
                    break;
                case EntityKind.Hazard:
                    Watch(ctx, i, e.Id);
                    break;
            }
        }
        _gone.Clear();
        foreach ((uint id, _) in _turns)
            if (!ctx.EntityIndex.ContainsKey(id))
                _gone.Add(id);
        foreach (uint id in _gone)
            _turns.Remove(id);
    }

    private static bool IsPlatform(WorldContext ctx, uint entity)
    {
        foreach (Maps.SideScroll25DMap.Platform p in ctx.Course!.Map.Platforms)
            if (p.Entity == entity)
                return true;
        return false;
    }

    private void Watch(WorldContext ctx, int index, uint id)
    {
        if (!_turns.TryGetValue(id, out Turn? t))
            _turns[id] = t = new Turn { SinceS = ctx.Now };
        t.Index = index;
        bool on = ctx.Has(id, StatusKind.HazardActive), warns = !on && ctx.Has(id, StatusKind.HazardTelegraph);
        if (on && !t.On && !double.IsNaN(t.OutAt))
            t.OffS = (float)(ctx.Now - t.OutAt);
        if (warns && !t.Warns)
            t.WarnedAt = ctx.Now;
        if (on && !t.On && !double.IsNaN(t.WarnedAt))
            t.WarnS = (float)(ctx.Now - t.WarnedAt);
        if (!on && t.On)
        {
            t.OutAt = ctx.Now;
            t.Number++;
        }
        if (on != t.On || warns != t.Warns)
            t.SinceS = ctx.Now;
        (t.On, t.Warns, t.Seen) = (on, warns, true);
    }

    /// <summary>
    /// Whether something in the way holds it up: it stands before that and waits, or leaps it. False to go on. What it means to pass is all
    /// between here and <paramref name="toX"/>.
    /// </summary>
    private bool HeldUp(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Hands can, Vector3 at, float toX, int plane, ref ActRecord act)
    {
        SideScroll25DNavigator course = Course(ctx);
        float dir = MathF.Sign(toX - at.X);
        if (dir == 0)
            return false;
        Turn? next = null;
        float nearest = float.PositiveInfinity, through = 0;
        foreach (Turn t in _turns.Values)
        {
            ref EntityRecord e = ref ctx.Entities[t.Index];
            Vector3 size = SizeOf(e);
            if (!Alive(e) || !ctx.InFrame(t.Index) || course.Map.PlaneOf(e.Y) != plane && MathF.Abs(e.Y - at.Y) > size.Y + BodyM
                || e.Z - size.Z > at.Z + OverheadM || e.Z + size.Z < at.Z - 0.1f - MathF.Max(0, at.Z - course.TopAt(Math.Max(0, course.Below(at)), at.X)))
                continue;
            float front = dir * (e.X - at.X) - size.X - BodyM, back = front + 2 * (size.X + BodyM);
            if (back < 0 || front > dir * (toX - at.X))
                continue;
            if (front < nearest)
                (next, nearest, through) = (t, front, back);
        }
        if (_doors.Count > 0 && DoorAhead(ctx, at, dir, plane) is var door && door < MathF.Min(nearest, dir * (toX - at.X)))
        {
            // As far as the door, and no further.
            r.GotOnAt = ctx.Now;
            if (door > 0.8f + 0.5f * (a.Slot % 4))
                return false;
            Hop(ctx, a, r, can, ref act);
            return true;
        }
        if (next is null || nearest > StandOffM + 0.15f + (r.Hazard == ctx.Entities[next.Index].Id ? 0.3f : 0f))
        {
            r.Hazard = 0;
            return false;
        }
        uint id = ctx.Entities[next.Index].Id;
        if (nearest <= -0.05f)
            return false; // in the middle of it: on, and out
        if (r.Hazard != id)
            (r.Hazard, r.WaitsSince, r.TurnSeen, r.TurnMet, r.Goes) = (id, ctx.Now, -1, next.Number, false);
        if (next.On && !float.IsFinite(ctx.StatusLeft(id, StatusKind.HazardActive)) && double.IsNaN(next.OutAt))
        {
            // It never goes out: over it.
            float across = through - nearest;
            r.Hazard = 0;
            if (nearest > 0.35f || across > 0.85f * can.Legs.AirMS * can.Legs.AirS(0, twice: true))
                return nearest <= 0.05f; // a little nearer first; or too wide, and it stays where it is
            (r.InAir, r.SecondDone, r.LandOn, r.LandX) = (true, across <= 0.7f * can.Legs.AirMS * can.Legs.AirS(0, twice: false), course.Under(at), at.X + dir * (through + 0.3f));
            Steer(at.X, r.LandX, ref act);
            act.Held |= Press(ctx, r, can.Jump);
            return true;
        }
        if (r.Goes || MayPass(ctx, a, r, mind, next, id, through / can.Legs.RunMS))
        {
            r.Goes = true;
            return false;
        }
        r.Note = "waiting for it to stop";
        r.GotOnAt = ctx.Now;
        if (nearest < 0.1f)
            Steer(at.X, at.X - dir * 0.3f, ref act);
        return true;
    }

    /// <summary>
    /// How careful it is with a place that hurts, 0 to 1: patience and how it is under pressure, less what it feels, and more for having
    /// died there.
    /// </summary>
    internal static float CareAt(in MindFrame mind, Vector3 place)
    {
        float care = 0.12f + 0.75f * mind.Patience - 0.1f * (mind.RiskAppetite - 0.5f);
        care += mind.PressureResponse switch { PressureResponse.Impulsive => -0.18f, PressureResponse.Deliberate => 0.1f, _ => 0f };
        care -= 0.4f * MathF.Max(0f, mind.TiltDrive);
        care += 1.5f * MathF.Max(0f, -mind.EpisodicValenceAt(place));
        return Math.Clamp(care, 0f, 1f);
    }

    private static bool MayPass(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Turn t, uint id, float needS)
    {
        Vector3 place = ctx.PlaceOf(t.Index);
        float care = CareAt(mind, place);
        // It has died here: this time it watches the thing go out once before it trusts it.
        if (t.Number == r.TurnMet && mind.EpisodicValenceAt(place) < Burnt)
            return false;
        if (r.TurnSeen != t.Number)
        {
            r.TurnSeen = t.Number;
            r.Gambles = a.SimRng.NextFloat() < 1f - 1.6f * care;
        }
        float took = a.Hands.ReactionS;
        if (ctx.Now - t.SinceS < took)
            return false; // has not seen that it changed
        if (t.On)
            return r.Gambles && ctx.StatusLeft(id, StatusKind.HazardActive) < 0.15f;
        if (t.Warns)
            return r.Gambles || ctx.StatusLeft(id, StatusKind.HazardTelegraph) > needS * (1.4f + care);
        if (double.IsNaN(t.OutAt))
            return r.Gambles || care < 0.3f; // it has not seen it go out yet, and cannot tell how long there is
        float off = float.IsNaN(t.OffS) ? needS * 2f : t.OffS, warning = float.IsNaN(t.WarnS) ? 0 : t.WarnS;
        // The careful do not count on the warning as well; but nobody waits for ever for more time than the thing ever gives.
        care *= MathF.Max(0f, 1f - 0.35f * Math.Max(0, t.Number - r.TurnMet - 2));
        float left = off - (float)(ctx.Now - t.OutAt) - care * warning;
        return left > needS * (r.Gambles ? 0.9f : 1.05f + 0.35f * care) + 0.12f * care;
    }

    /// <summary>How far ahead a shut door stands, m; infinite for none.</summary>
    private float DoorAhead(WorldContext ctx, Vector3 at, float dir, int plane)
    {
        float nearest = float.PositiveInfinity;
        foreach (int i in _doors)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            Vector3 size = SizeOf(e);
            if (!Alive(e) || MathF.Abs(e.Y - ctx.Course!.Map.PlanesY[plane]) > size.Y + BodyM || e.Z - size.Z > at.Z + OverheadM || e.Z + size.Z < at.Z)
                continue;
            float away = dir * (e.X - at.X) - size.X - BodyM;
            if (away > -size.X && away < nearest)
                nearest = away;
        }
        return nearest;
    }
}
