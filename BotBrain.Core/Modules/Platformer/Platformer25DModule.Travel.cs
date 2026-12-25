using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>Getting there: along what it stands on, over to the next, and through the air between.</summary>
internal sealed partial class Platformer25DModule
{
    /// <summary>Near enough, m.</summary>
    private const float ThereM = 0.2f;

    /// <summary>One step of the way to a place; true once it is there.</summary>
    private bool Travel(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Hands can, Vector3 at, Vector3 to, ref ActRecord act)
    {
        SideScroll25DNavigator course = Course(ctx);
        ref EntityRecord me = ref ctx.Entities[a.EntityIndex];
        int on = (me.Flags & EntityFlags.Airborne) != 0 ? -1 : course.Under(at);
        if (on < 0)
        {
            Fly(ctx, r, mind, can, at, me, ref act);
            return false;
        }
        if (r.InAir)
        {
            // Down again.
            (r.InAir, r.Link, r.LandOn) = (false, null, -1);
            Misjudge(a, r, mind);
        }
        r.SecondDone = false;
        if (ctx.Now < r.JumpUntil)
            act.Held |= can.Jump; // the press that has yet to leave the ground
        NoteProgress(ctx, a, r, can, at, ref act);
        int goal = course.Below(to with { Z = to.Z + 0.5f });
        if (goal < 0 || goal == on)
        {
            float aim = to.X + (course.Map.Platforms[on].Moves ? 0 : r.OffM * 0.5f);
            if (MathF.Abs(aim - at.X) <= ThereM)
                return true;
            Run(ctx, a, r, mind, can, at, aim, ref act);
            return false;
        }
        if (r.Link is not { } link || link.From != on || course.Next(on, goal, can.Legs) is { } now && now.To != link.To)
        {
            if (course.Next(on, goal, can.Legs) is not { } next)
            {
                r.Note = "no way there";
                // Something that moves may lead there and has not been seen to yet: as far along as it can.
                Run(ctx, a, r, mind, can, at, Math.Clamp(to.X, course.Ends(on).Left + 0.5f, course.Ends(on).Right - 0.5f), ref act);
                return false;
            }
            r.Link = link = next;
        }
        LeapOff(ctx, a, r, mind, can, at, on, link, ref act);
        return false;
    }

    /// <summary>To where the next leap starts from, and off when the time is right.</summary>
    private void LeapOff(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Hands can, Vector3 at, int on, in CourseLink link, ref ActRecord act)
    {
        SideScroll25DNavigator course = Course(ctx);
        bool waits = course.Map.Platforms[link.To].Moves || course.Map.Platforms[on].Moves;
        float take = link.TakeX;
        (float left, float right) = course.Ends(on);
        if (waits)
        {
            // Where the two come nearest to one another; what it rides on it stays in the middle of until then.
            (float toLeft, float toRight) = course.Ends(link.To);
            float toward = Math.Clamp((toLeft + toRight) / 2, left + 0.4f, right - 0.4f);
            take = course.Map.Platforms[on].Moves && !course.Reaches(at with { X = toward }, link.To, can.Legs, true, 1f, out _, out _) ? (left + right) / 2 : toward;
        }
        else if (link.Step != CourseStep.ChangePlane)
            take = Math.Clamp(take + r.OffM * 0.5f, left + 0.15f, right - 0.15f);
        float far = take - at.X;
        bool twice = link.Step is CourseStep.DoubleLeap, otherPlane = course.Map.Platforms[link.To].Plane != course.Map.Platforms[on].Plane;
        // What hurts, between here and where it comes down, has to be let pass first.
        if (HeldUp(ctx, a, r, mind, can, at, link.Step == CourseStep.Drop || waits ? take : link.LandX, course.Map.Platforms[on].Plane, ref act))
            return;
        if (link.Step == CourseStep.Drop)
        {
            r.LandOn = link.To;
            r.LandX = link.LandX;
            Steer(at.X, link.LandX, ref act);
            return;
        }
        float near = waits ? 0.35f : 0.12f;
        if (MathF.Abs(far) > near)
        {
            Steer(at.X, take, ref act);
            if (!waits || MathF.Abs(far) > 1f)
                return;
        }
        if (link.Step == CourseStep.ChangePlane && !waits)
        {
            Shift(ctx, r, can, course, on, link.To, ref act);
            return;
        }
        float landX = link.LandX;
        if (waits)
        {
            bool once = course.Reaches(at, link.To, can.Legs, false, r.Trusts, out landX, out float airS);
            twice = !once;
            if (!once && !course.Reaches(at, link.To, can.Legs, true, r.Trusts, out landX, out airS))
            {
                r.Note = "waiting for it to come round";
                r.GotOnAt = ctx.Now;
                return;
            }
        }
        if (ctx.Now < r.JumpReadyAt)
            return;
        (r.InAir, r.SecondDone, r.LandOn, r.LandX) = (true, false, link.To, landX);
        if (link.Step == CourseStep.Hook && !waits)
            r.HookUntil = ctx.Now + 0.25;
        Steer(at.X, landX, ref act);
        if (link.Step == CourseStep.Hook && !waits)
            act.Held |= can.Hook;
        else
            act.Held |= Press(ctx, r, can.Jump);
    }

    /// <summary>In the air: toward where it means to land, a second leap when it is needed, over to the other depth once it is high enough.</summary>
    private void Fly(WorldContext ctx, Runner r, in MindFrame mind, Hands can, Vector3 at, in EntityRecord me, ref ActRecord act)
    {
        SideScroll25DNavigator course = Course(ctx);
        r.InAir = true;
        if (ctx.Now < r.HookUntil)
            act.Held |= can.Hook;
        if (ctx.Now < r.JumpUntil)
            act.Held |= can.Jump;
        if (r.LandOn < 0)
        {
            // Off an edge it did not mean to leave, or shoved: whatever is under it or ahead.
            r.LandOn = course.Below(at);
            r.LandX = at.X;
            if (r.LandOn < 0)
            {
                float best = float.PositiveInfinity;
                for (int i = 0; i < course.Map.Platforms.Length; i++)
                {
                    (float left, float right) = course.Ends(i);
                    float away = MathF.Max(0, MathF.Max(left - at.X, at.X - right)) + MathF.Max(0, course.TopAt(i, at.X) - at.Z);
                    if (course.Map.Platforms[i].Plane == course.Map.PlaneOf(at.Y) && away < best)
                        (best, r.LandOn, r.LandX) = (away, i, Math.Clamp(at.X, left + 0.4f, MathF.Max(left + 0.4f, right - 0.4f)));
                }
                if (r.LandOn < 0)
                    return;
            }
        }
        float top = course.TopAt(r.LandOn, r.LandX), fall = Falls(at.Z - top, me.Vz, can.Legs.GravityMS2);
        if (course.Map.Platforms[r.LandOn].Moves)
        {
            (float left, float right) = course.Ends(r.LandOn, fall);
            r.LandX = Math.Clamp(r.LandX, left + 0.3f, MathF.Max(left + 0.3f, right - 0.3f));
            top = course.TopAt(r.LandOn, r.LandX, fall);
        }
        float across = r.LandX - at.X, wants = across / MathF.Max(0.08f, fall);
        act.Axis0 = (short)(Math.Clamp(wants / can.Legs.AirMS, -1f, 1f) * 32767);
        int plane = course.Map.PlaneOf(at.Y), landPlane = course.Map.Platforms[r.LandOn].Plane;
        // The second leap: at the top of the first when it takes two, and whenever it sees it is coming down short.
        bool needs = me.Vz < 1f && (at.Z + MathF.Max(0, me.Vz) * MathF.Max(0, me.Vz) / (2 * can.Legs.GravityMS2) < top + 0.05f
            || MathF.Abs(across) - 0.25f > 0.95f * can.Legs.AirMS * fall);
        if (!r.SecondDone && needs && can.Legs.SecondUpMS > 0 && ctx.Now >= r.JumpReadyAt && ctx.Now >= r.HookUntil + 0.3)
        {
            r.SecondDone = true;
            act.Held |= Press(ctx, r, can.Jump);
        }
        if (plane != landPlane && (at.Z >= top - 0.1f && MathF.Abs(across) < 1.5f || me.Vz <= 0))
            Shift(ctx, r, can, course, plane, landPlane, ref act, planes: true);
    }

    /// <summary>How long until it has come down so far, s.</summary>
    private static float Falls(float heightM, float upMS, float gravity)
    {
        float under = upMS * upMS + 2 * gravity * heightM;
        return under <= 0 ? MathF.Max(0.05f, upMS / gravity) : MathF.Max(0.02f, (upMS + MathF.Sqrt(under)) / gravity);
    }

    /// <summary>One depth over: a press, and a moment before another.</summary>
    private static void Shift(WorldContext ctx, Runner r, Hands can, SideScroll25DNavigator course, int from, int to, ref ActRecord act, bool planes = false)
    {
        if (ctx.Now < r.ShiftReadyAt)
            return;
        int a = planes ? from : course.Map.Platforms[from].Plane, b = planes ? to : course.Map.Platforms[to].Plane;
        if (!planes)
            (r.LandOn, r.LandX) = (to, course.Map.Platforms[to].Moves ? (course.Ends(to).Left + course.Ends(to).Right) / 2 : r.Link?.LandX ?? 0);
        r.ShiftReadyAt = ctx.Now + 0.4;
        if ((b > a ? can.In : can.Out) is var button && button != 0)
            act.Held |= button; // "in" is away from the camera
        else
            act.Axis1 = (short)(b > a ? 32767 : -32767); // a game without the buttons has it on the stick
    }

    private static void Steer(float x, float to, ref ActRecord act) => act.Axis0 = (short)(Math.Clamp((to - x) / 0.25f, -1f, 1f) * 32767);

    /// <summary>Along what it stands on, minding what hurts and what is shut.</summary>
    private void Run(WorldContext ctx, Agent a, Runner r, in MindFrame mind, Hands can, Vector3 at, float toX, ref ActRecord act)
    {
        if (!HeldUp(ctx, a, r, mind, can, at, toX, Course(ctx).Map.PlaneOf(at.Y), ref act))
            Steer(at.X, toX, ref act);
    }

    /// <summary>Not getting on for a good while, and not because it is waiting for something: a leap, and thinks again.</summary>
    private static void NoteProgress(WorldContext ctx, Agent a, Runner r, Hands can, Vector3 at, ref ActRecord act)
    {
        if (MathF.Abs(at.X - r.GotTo) > 0.6f || r.Hazard != 0 || r.Plate != 0)
            (r.GotTo, r.GotOnAt) = (at.X, ctx.Now);
        else if (ctx.Now - r.GotOnAt > 4)
        {
            (r.GotOnAt, r.Link) = (ctx.Now, null);
            act.Held |= Press(ctx, r, can.Jump);
        }
    }
}
