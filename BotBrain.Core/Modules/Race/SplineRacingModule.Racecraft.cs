using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// The other cars: sitting in the air behind one, going past it, not letting one past, and the room two abreast leave each other. What it
/// knows of a rival is what it has noticed (<see cref="PerceptionSystem"/>); its own side it hears of.
/// </summary>
internal sealed partial class SplineRacingModule
{
    /// <summary>
    /// How far ahead of one car another is, m, along the road as they drive it: on the inside of a hairpin two cars are nose to tail that are
    /// three lengths apart by the middle of the road.
    /// </summary>
    private static float Gap(TrackNavigator track, RaceCar from, RaceCar to)
    {
        float gap = track.Between(from.AlongM, to.AlongM);
        int steps = (int)(MathF.Abs(gap) / track.StepM);
        if (steps is 0 or > 40)
            return gap;
        float sum = 0;
        for (int k = 0; k <= steps; k++)
        {
            float off = float.Lerp(from.Off, to.Off, k / (float)steps);
            sum += Math.Clamp(1f - track.Bend[track.Wrap(from.At + (gap > 0 ? k : -k))] * off, 0.3f, 1.7f);
        }
        return gap * sum / (steps + 1);
    }

    /// <summary>Whether a player has another car in mind: one of its own side, one right beside it, or a rival it has noticed.</summary>
    private static bool Knows(in Drive d, RaceCar other, float gap)
    {
        if (other.Team == d.Car.Team && !d.Ctx.Hostile[d.Car.Team * 256 + other.Team] || MathF.Abs(gap) < 1.3f * d.Long)
            return true;
        foreach (ref Track t in d.A.Perception.Tracks.AsSpan())
            if (t.Entity == other.Id && t.State != TrackState.Free)
                // What is behind it reads off a mirror or the radar, each in its own time.
                return t.State == TrackState.Visible ? gap > 0 || d.Ctx.Now - t.VisibleSince > 0.3 * d.A.Mind.HudAttentionDelayS
                    : t.State == TrackState.Lost && d.Ctx.Now - t.SeenAt < 1.5;
        return false;
    }

    /// <summary>How much it has against a driver, 0 to 1, less what it likes about it.</summary>
    private static float Grudge(in MindFrame mind, RaceCar other) => mind.EdgeOf(other.Id, RelationKind.Anger) - mind.EdgeOf(other.Id, RelationKind.Friend);

    /// <summary>What it is about now: a handful of times a second, not every step.</summary>
    private int Think(WorldContext ctx, Agent a, Racer r, in MindFrame mind, RaceCar car, TrackLine line)
    {
        TrackNavigator track = ctx.Track!;
        ref Protocol.EntityRecord me = ref ctx.Entities[a.EntityIndex];
        Drive d = new(ctx, a, r, car, track, line, _hands[a.ModeId]!, new Vector2(me.X, me.Y), me.Yaw, new Vector2(me.Vx, me.Vy));
        float v = MathF.Max(1f, d.V), len = d.Long;
        (RaceCar? front, RaceCar? back) = (null, null);
        float gapFront = float.MaxValue, gapBack = float.MaxValue;
        foreach (RaceCar o in _cars)
        {
            if (o == car || !Here(ctx, o))
                continue;
            float gap = Gap(track, car, o);
            if (MathF.Abs(gap) > 15 * len || !Knows(d, o, gap))
                continue;
            if (gap >= 0 && gap < gapFront)
                (front, gapFront) = (o, gap);
            else if (gap < 0 && -gap < gapBack)
                (back, gapBack) = (o, -gap);
        }
        NotePassed(d, mind);
        (r.Behind, r.BehindSince) = front is null ? (0, 0) : r.Behind == front.Id ? (r.Behind, r.BehindSince) : (front.Id, ctx.Now);

        int bend = line.CornerAt[car.At];
        bool inBend = line.InCorner(car.At);
        (float toBend, float brakeM) = ToBend(d, bend, inBend);
        (float toHard, float hardM) = ToHardBraking(d, bend, inBend);
        r.BlendWant = 0;

        RaceCar? lead = HelpsWhom(ctx, a, car, mind);
        if (lead is not null && Help(d, lead, back, gapBack, bend, inBend, toBend, brakeM) is > 0 and var helps)
            return helps;

        if (front is not null && front != lead)
        {
            float closing = v - front.V, clear = gapFront - len;
            // Alongside already, or near enough to go for it.
            bool abreast = gapFront < 1.2f * len;
            bool near = clear < 1.2f * len + 0.9f * MathF.Max(0f, closing) || front.V < 0.5f * v && clear < 2.2f * v;
            bool wants = closing > 0.3f || ctx.Now - r.BehindSince > 0.6 + 3 * r.Careful;
            bool dive = Dives(d, mind, front, bend, inBend, toBend, brakeM, clear);
            // It is on the brakes and this one need not be yet: that is as good as a straight.
            bool outbrakes = front.Slows > 4 && !inBend && toBend > brakeM * (0.95f + 0.3f * r.Careful) && clear < 2.5f * len;
            near |= outbrakes;
            wants |= outbrakes;
            // A careful one who is not beside it by the time they brake waits for the way out.
            bool late = !abreast && !dive && !outbrakes && toHard < hardM * (0.65f + 0.8f * r.Careful) + len;
            // Off the quick way it is no quicker than the other is on it: a try that gains nothing is given up, and it waits behind for a better one.
            if (r.Target != front.Id || !r.Trying || gapFront < r.TryGap - 1)
                (r.TryGap, r.TryAt) = (gapFront, ctx.Now);
            else if (ctx.Now - r.TryAt > (abreast ? 2.5 : 4))
                r.PassAgainAt = ctx.Now + 1.5 + 2.5 * r.Careful;
            r.Trying = false;
            abreast &= ctx.Now > r.PassAgainAt || gapFront < 0.4f * len; // half past already: it sees it through
            if (abreast || dive || near && wants && !late && (outbrakes || ctx.Now > r.PassAgainAt))
            {
                if (SideToPass(d, mind, front, bend, toBend, brakeM, dive) is not 0 and var side)
                {
                    if (r.Target != front.Id)
                        (r.Target, r.PassUntil) = (front.Id, ctx.Now + 2);
                    r.PassSide = side;
                    r.LaneWant = Beside(line, front) + side * (d.Wide + r.ClearM);
                    (r.BlendWant, r.Trying) = (1, true);
                    r.Note = dive ? "dives for the inside" : "goes past";
                    return GoalPass;
                }
            }
            if (toHard > hardM + v && clear > 0 && clear < 9 * len && v > 0.45f * d.Can.Drive.TopSpeedMs)
            {
                (r.LaneWant, r.BlendWant, r.Note) = (Beside(line, front), 1, "in the slipstream");
                return GoalTow;
            }
        }
        if (back is not null && Guards(d, mind, back, gapBack, bend, inBend, toBend, brakeM))
        {
            r.LaneWant = InsideOf(line, bend);
            (r.BlendWant, r.Note) = (1, "shuts the inside");
            return GoalGuard;
        }
        return GoalRace;
    }

    /// <summary>How far left of the quick way a car is, m.</summary>
    private static float Beside(TrackLine line, RaceCar car) => car.Off - line.Line.Offset[car.At];

    /// <summary>Well on the inside where a bend begins, as a lane.</summary>
    private static float InsideOf(TrackLine line, int bend)
    {
        TrackCorner c = line.Corners[bend];
        return c.Side * 0.6f * RoomOn(line, c.From, c.Side) - line.Line.Offset[c.From];
    }

    private static float RoomOn(TrackLine line, int i, int side) => side > 0 ? line.Line.Left[i] : line.Line.Right[i];

    /// <summary>How far it is to the next bend, and how much of that it takes to slow for it, m.</summary>
    private static (float ToBend, float BrakeM) ToBend(in Drive d, int bend, bool inBend)
    {
        if (bend < 0)
            return (d.Track.LengthM, 0);
        TrackCorner c = d.Line.Corners[bend];
        float to = inBend ? 0 : (c.From - d.Car.At) * d.Track.StepM, v = MathF.Max(0, d.V), slow = d.Line.Limit[c.Apex] * MathF.Sqrt(d.R.GripShare);
        if (to < 0)
            to += d.Track.LengthM;
        return (to, MathF.Max(0, (v * v - slow * slow) / (2 * d.Brakes * 0.85f)));
    }

    /// <summary>
    /// The same for the next bend that takes real braking: a long quick one is as good a place to pass as a straight. What it is in the middle
    /// of does not count.
    /// </summary>
    private static (float To, float BrakeM) ToHardBraking(in Drive d, int bend, bool inBend)
    {
        if (bend < 0)
            return (d.Track.LengthM, 0);
        TrackCorner[] corners = d.Line.Corners;
        float v = MathF.Max(1f, d.V), grip = MathF.Sqrt(d.R.GripShare);
        for (int k = inBend ? 1 : 0; k < Math.Min(4, corners.Length); k++)
        {
            if (!d.Track.Closed && bend + k >= corners.Length)
                break;
            TrackCorner c = corners[(bend + k) % corners.Length];
            float slow = d.Line.Limit[c.Apex] * grip;
            if (slow > 0.75f * v)
                continue;
            float to = (c.From - d.Car.At) * d.Track.StepM;
            return (to < 0 ? to + d.Track.LengthM : to, (v * v - slow * slow) / (2 * d.Brakes * 0.85f));
        }
        return (d.Track.LengthM, 0);
    }

    /// <summary>
    /// Which side to pass on: where there is room for both cars and what this driver wants between them, for as long as it takes; the inside of
    /// the next bend for choice, and the side it is on already. 0 for none.
    /// </summary>
    private static int SideToPass(in Drive d, in MindFrame mind, RaceCar other, int bend, float toBend, float brakeM, bool dive)
    {
        Racer r = d.R;
        float left = float.MaxValue, right = float.MaxValue;
        // Along the way the other will take, for as far as this one looks: a careful one wants the room to be there for longer.
        float its = Beside(d.Line, other);
        int steps = (int)((5 * d.Long + r.Careful * MathF.Max(0, d.V)) / d.Track.StepM);
        for (int k = 0; k <= steps; k += 2)
        {
            int i = d.Track.Wrap(d.Car.At + k);
            (left, right) = (MathF.Min(left, d.Line.Line.Left[i] - d.Line.Line.Offset[i] - its), MathF.Min(right, d.Line.Line.Right[i] + d.Line.Line.Offset[i] + its));
        }
        float grudge = Grudge(mind, other);
        float likes = Math.Clamp(0.4f + 1.7f * r.Careful - 0.35f * r.Bold - 0.5f * grudge, 0.2f, 2.4f), least = 0.15f + 0.9f * r.Careful;
        int inside = bend >= 0 && toBend < 2.5f * brakeM + 4 * d.Long ? d.Line.Corners[bend].Side : 0;
        // Its nose is beside the other already: that is the side it is on.
        float beside = d.Car.Off - other.Off;
        int there = MathF.Abs(Gap(d.Track, d.Car, other)) < 1.2f * d.Long && MathF.Abs(beside) > 0.6f * d.Wide ? MathF.Sign(beside) : 0;
        (int side, float best) = (0, float.MaxValue);
        foreach (int s in (ReadOnlySpan<int>)[1, -1])
        {
            if (there != 0 && s != there || there == 0 && dive && s != inside)
                continue;
            float room = (s > 0 ? left : right) - d.Wide;
            if (room < least)
                continue;
            float cost = MathF.Abs(other.Off + s * d.Wide - d.Car.Off) - (s == inside ? d.Wide : 0) - (r.Target == other.Id && r.PassSide == s && d.Ctx.Now < r.PassUntil ? 2 * d.Wide : 0)
                - MathF.Min(room, 2 * d.Wide) * 0.3f;
            if (cost < best)
                (side, best, r.ClearM) = (s, cost, MathF.Min(room, likes));
        }
        return side;
    }

    /// <summary>Whether it goes for the inside on the brakes: thought of once for each bend, and then done or not.</summary>
    private static bool Dives(in Drive d, in MindFrame mind, RaceCar other, int bend, bool inBend, float toBend, float brakeM, float clear)
    {
        Racer r = d.R;
        if (bend < 0)
            return false;
        if (r.DiveCorner == bend)
            return r.Dives;
        if (inBend || toBend > brakeM * 1.1f + 0.35f * d.V || toBend < 0.6f * brakeM || d.Line.Limit[d.Line.Corners[bend].Apex] > 0.65f * d.V || clear > 2.2f * d.Long || clear < -0.5f * d.Long)
            return false;
        r.DiveCorner = bend;
        float keen = 1.9f * (r.Bold - 0.42f) + (mind.DuelMentality == DuelMentality.EgoDuelist ? 0.2f : mind.DuelMentality == DuelMentality.Pragmatist ? -0.25f : 0f)
            + 0.5f * Grudge(mind, other) + 0.3f * MathF.Max(0f, mind.TiltDrive);
        r.Dives = d.A.SimRng.NextFloat() < keen && RoomOn(d.Line, d.Line.Corners[bend].From, d.Line.Corners[bend].Side) - other.Off * d.Line.Corners[bend].Side > d.Wide;
        if (!r.Dives)
            return false;
        r.DivesMade++;
        // As late as the brakes allow, and a little quicker in than the bend is good for: it comes out wide.
        r.LateBrake = MathF.Max(r.LateBrake, MathF.Min(1.2f + 0.2f * d.A.SimRng.NextFloat(), 0.97f / r.BrakeShare));
        r.TooFast = MathF.Max(r.TooFast, 1.08f);
        return true;
    }

    /// <summary>Whether it puts itself in the way of who is behind it, once for each bend: the stubborn and the proud, and anybody against whom they cannot stand.</summary>
    private static bool Guards(in Drive d, in MindFrame mind, RaceCar other, float gap, int bend, bool inBend, float toBend, float brakeM)
    {
        Racer r = d.R;
        if (bend < 0 || inBend || other.Team == d.Car.Team || gap > 4.5f * d.Long || gap < 1.1f * d.Long || toBend > 2.5f * brakeM + 4 * d.Long || other.V < d.V - 3)
            return false;
        if (r.GuardCorner != bend)
        {
            r.GuardCorner = bend;
            float minds = 0.5f * mind.Stubbornness + 0.4f * mind.Aggression + (mind.DuelMentality == DuelMentality.EgoDuelist ? 0.25f : 0f) + 0.4f * Grudge(mind, other);
            r.Guards = d.A.SimRng.NextFloat() < 1.4f * (minds - 0.3f);
            r.Guarded += r.Guards ? 1 : 0;
        }
        return r.Guards;
    }

    /// <summary>It got past the one it was after: that is worth something, more against somebody it had a score to settle with.</summary>
    private void NotePassed(in Drive d, in MindFrame mind)
    {
        Racer r = d.R;
        if (r.Target == 0)
            return;
        if (!_carOf.TryGetValue(r.Target, out RaceCar? other) || !Here(d.Ctx, other))
        {
            r.Target = 0;
            return;
        }
        float gap = Gap(d.Track, d.Car, other);
        if (gap < -1.2f * d.Long)
        {
            r.Passes++;
            if (d.Ctx.Hostile[d.Car.Team * 256 + other.Team])
                d.Ctx.Mind.FeelKill(d.A, mind.EdgeOf(other.Id, RelationKind.Anger));
            r.Target = 0;
        }
        else if (gap > 6 * d.Long)
            r.Target = 0;
    }

    /// <summary>Moves over to the lane it has chosen, or back to the line, and gives way to whoever is beside it.</summary>
    private void Lanes(in Drive d, in MindFrame mind, int goal)
    {
        Racer r = d.R;
        float dt = d.Ctx.StepS, v = MathF.Max(0, d.V);
        if (goal is not (GoalPass or GoalTow or GoalGuard or GoalCover))
            r.BlendWant = 0;
        if (goal == GoalDone)
            (r.LaneWant, r.BlendWant, r.Note) = (-0.7f * d.Line.Line.Right[d.Car.At] - d.Line.Line.Offset[d.Car.At], 1, "home at an easy pace");
        if (r.Blend < 0.02f && r.BlendWant > 0)
            r.Lane = r.LineOff; // from where the line has it
        float across = MathF.Min(1.5f + 2.5f * r.Bold, 0.15f * v) * dt;
        r.Lane += Math.Clamp(r.LaneWant - r.Lane, -across, across);
        r.Blend += Math.Clamp(r.BlendWant - r.Blend, -0.7f * dt, 1.6f * dt);
        (r.KeepLow, r.KeepHigh) = (float.MinValue, float.MaxValue);
        foreach (RaceCar o in _cars)
        {
            if (o == d.Car || !Here(d.Ctx, o))
                continue;
            float gap = Gap(d.Track, d.Car, o);
            if (MathF.Abs(gap) > 1.35f * d.Long)
                continue;
            float beside = o.Off - d.Car.Off, leave = d.Wide + Math.Clamp(0.1f + 1.4f * r.Careful - 0.3f * Grudge(mind, o), 0.1f, 1.8f);
            if (MathF.Abs(beside) < 0.5f * d.Wide)
                continue; // nose to tail, not beside: that is for the brakes
            // The careful give way to where the other is going, not only to where it is.
            float comes = 0.7f * r.Careful * o.OffV;
            if (beside > 0)
                r.KeepHigh = MathF.Min(r.KeepHigh, Beside(d.Line, o) + MathF.Min(0, comes) - leave);
            else
                r.KeepLow = MathF.Max(r.KeepLow, Beside(d.Line, o) + MathF.Max(0, comes) + leave);
        }
    }

    /// <summary>How fast it may go for whoever is in its way: as fast as that one, by the time it is there.</summary>
    private float NoCloser(in Drive d, in MindFrame mind)
    {
        float fast = Flat, v = MathF.Max(0, d.V), brakes = d.Brakes * 0.85f;
        foreach (RaceCar o in _cars)
        {
            if (o == d.Car || !Here(d.Ctx, o))
                continue;
            float gap = Gap(d.Track, d.Car, o);
            if (gap <= 0 || gap > d.Long + v + v * v / (2 * brakes) || !Knows(d, o, gap))
                continue;
            float clear = gap - d.Long;
            // Beside where it will be by then, it is not in the way; near by, where the car is now is what counts.
            // A careful one does not stay beside another without room for it, unless it is most of the way past.
            bool lets = d.Ctx.Now < d.R.PassAgainAt && o.Id == d.R.Target && gap > 0.4f * d.Long; // it lets that one go, and drops in behind
            float room = d.Wide + (lets ? 2 * d.Wide : gap > 0.4f * d.Long ? 0.1f + 0.9f * d.R.Careful : 0.1f), mine = d.Car.Off, its = o.Off;
            if (clear > 0)
            {
                // Beside where the other will be by then, it is not in the way; but it is only across when it is, and the other may be coming over.
                float until = MathF.Min(clear / MathF.Max(1f, v - o.V), 1.5f);
                float left = (3f + MathF.Max(0, d.Car.OffV)) * until, right = (3f + MathF.Max(0, -d.Car.OffV)) * until;
                if (clear >= 0.5f * d.Long || MathF.Abs(its - mine) >= d.Wide)
                    mine += Math.Clamp(OffAt(d, o.At) - mine, -right, left);
                its += o.OffV * MathF.Min(until, 0.7f);
            }
            float apart = its - mine, soon = apart + 0.3f * (o.OffV - d.Car.OffV);
            if (MathF.Abs(apart) > room && MathF.Abs(soon) > room && apart * soon > 0)
                continue;
            float keep = (0.1f + 0.5f * d.R.Careful) * d.Long + 0.03f * v * d.R.Careful, slow = MathF.Max(0, o.V - 0.5f * o.Slows);
            // Quicker than that one by what it can take off again before it is there; both are moving.
            fast = MathF.Min(fast, clear > keep ? MathF.Max(MathF.Sqrt(slow * slow + 2 * brakes * (clear - keep)), slow + MathF.Sqrt(0.4f * brakes * (clear - keep)) * (o.Slows > 6 ? 0.4f : 1f)) : MathF.Max(0f, slow - 1.2f * (keep - clear)));
        }
        return fast;
    }
}
