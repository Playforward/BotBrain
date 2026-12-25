using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>Mistakes, what they do to a player and what it learns of them, and getting going again.</summary>
internal sealed partial class SplineRacingModule
{
    /// <summary>
    /// Makes up its mind about the next bend, once, a little before it has to brake: how it remembers the place, whether it gets it wrong this
    /// time (oftener with somebody on its tail, angry, or not very able), and whether it goes round sideways.
    /// </summary>
    private void Approach(in Drive d, in MindFrame mind)
    {
        Racer r = d.R;
        int bend = d.Line.CornerAt[d.Car.At];
        if (bend < 0 || r.Corner == bend)
            return;
        (float toBend, float brakeM) = ToBend(d, bend, d.Line.InCorner(d.Car.At));
        if (toBend > 1.6f * brakeM + 0.8f * d.V + 2 * d.Long)
            return;
        TrackCorner c = d.Line.Corners[bend];
        r.Corner = bend;
        if (r.DiveCorner != bend)
            (r.DiveCorner, r.Dives) = (-1, false);
        if (r.GuardCorner != bend)
            r.GuardCorner = -1;
        // How it went here before: the worst of what it remembers from turning in to well past the way out.
        float worst = 0;
        int past = (int)(8 * d.Long / d.Track.StepM), turn = (int)MathF.Round(d.Line.Line.Ahead(c.From, c.To) / d.Track.StepM);
        for (int k = 0; k <= turn + past; k += 3)
            worst = MathF.Min(worst, mind.EpisodicValenceAt(d.Track.Middle[d.Track.Wrap(c.From + k)]));
        float wary = MathF.Min(1f, -1.6f * worst) * (1f - 0.4f * mind.Stubbornness);
        (r.CareOf[bend], r.EarlyOf[bend]) = (1f - 0.24f * wary, 1f - 0.75f * wary);

        bool pressed = false;
        foreach (RaceCar o in _cars)
            pressed |= o != d.Car && Here(d.Ctx, o) && Gap(d.Track, o, d.Car) is var gap && gap > 0 && gap < 3 * d.Long && Knows(d, o, -gap);
        float chance = (0.008f + 0.15f * (1 - r.Able) * (1 - r.Able)) * (0.25f + 1.6f * r.Bold * r.Bold + 0.4f * (1 - r.Careful)) * (pressed ? 2.5f : 1f)
            * (1f + mind.Anger + 0.6f * MathF.Max(0f, mind.TiltDrive)) * (1f - 0.7f * wary);
        bool wrong = d.A.SimRng.NextFloat() < chance;
        r.Mistakes += wrong ? 1 : 0;
        r.TooFast = wrong ? 1.09f + 0.14f * d.A.SimRng.NextFloat() : 1f;
        r.LateBrake = wrong ? 1.12f : 1f;
        r.LineOff = Math.Clamp(d.A.SimRng.Gaussian(), -2f, 2f) * 0.3f * (1.25f - r.Able);
        r.Drifts = d.Can.Handbrake != 0 && d.Can.Drive.DriftS > 0 && c.TurnRad > 1.9f && c.RadiusM < 7 * d.Long
            && mind.DuelMentality != DuelMentality.Pragmatist && mind.PrecisionVsSpeed < 0.8f && d.A.SimRng.NextFloat() < 2.2f * (r.Bold - 0.35f);
        r.DriftsMade += r.Drifts ? 1 : 0;
    }

    /// <summary>Another car, or a wall (nobody). Who was in front did not do it.</summary>
    private void OnBump(WorldContext ctx, in EventRecord ev)
    {
        if (!_carOf.TryGetValue(ev.A, out RaceCar? car) || car.Agent < 0 || car.Agent >= ctx.Agents.Count)
            return;
        Agent a = ctx.Agents[car.Agent];
        if (ctx.StateOf(a, this) is not Racer r)
            return;
        float hard = Math.Clamp(float.IsFinite(ev.Value) ? ev.Value / 30f : 0.2f, 0.05f, 1f); // 30 of a hundred is a proper knock [guess]
        if (ev.B == 0 || !_carOf.TryGetValue(ev.B, out RaceCar? by))
        {
            ctx.Mind.Feel(a, "hit the wall", anger: 0.05f + 0.1f * hard, fear: 0.1f * hard);
            return;
        }
        bool theirs = ctx.Track!.Between(by.AlongM, car.AlongM) > 0;
        ctx.Mind.Feel(a, "was run into", anger: (theirs ? 0.12f : 0.03f) + (theirs ? 0.3f : 0.08f) * hard);
        if (theirs)
            r.Pushed = (by.Id, ctx.Now);
    }

    /// <summary>Off the road, or round: it is annoyed, remembers the place, and whoever put it there.</summary>
    private void Mishaps(in Drive d, in MindFrame mind)
    {
        Racer r = d.R;
        float half = d.Track.Half[d.Car.At], round = MathF.Abs(WrapAngle(d.Yaw - Angle(d.Track.Along[d.Car.At])));
        bool off = MathF.Abs(d.Car.Off) > half || round > 1.6f;
        bool fresh = off && !r.WasOff && d.Ctx.Now - r.RememberedAt > 5;
        r.WasOff = off;
        if (!fresh)
            return;
        r.RememberedAt = d.Ctx.Now;
        d.Ctx.Mind.RememberDeath(d.A); // out of the race for a moment: here that is what falling is elsewhere
        d.Ctx.Mind.Feel(d.A, "went off", anger: 0.12f, fear: 0.08f, pride: -0.3f);
        if (d.Ctx.Now - r.Pushed.At < 2.5 && _carOf.TryGetValue(r.Pushed.By, out RaceCar? by) && Here(d.Ctx, by))
        {
            Vector2 at = d.Ctx.PositionOf(by.Entity);
            d.Ctx.Mind.RelateDeath(d.A, by.Entity, at);
            d.Ctx.Mind.AgendaDeath(d.A, by.Entity, at);
        }
    }

    /// <summary>Facing the wrong way and slow, or going nowhere though it wants to. It is over once the car rolls along the road again.</summary>
    private static bool InTrouble(in Drive d)
    {
        Racer r = d.R;
        float round = MathF.Abs(WrapAngle(d.Yaw - Angle(d.Track.Along[d.Car.At]))), v = d.V, crawl = 0.03f * d.Can.Drive.TopSpeedMs;
        if (!double.IsNaN(r.TroubleSince))
        {
            if (round < 0.7f && v > 2 * crawl && MathF.Abs(d.Car.Off) < 1.3f * d.Track.Half[d.Car.At])
            {
                (r.TroubleSince, r.StillSince, r.BackUntil) = (double.NaN, double.NaN, 0);
                (r.Lane, r.Blend, r.Target, r.Corner) = (Beside(d.Line, d.Car), 1, 0, -1);
                d.A.NeedsDecision = true;
                return false;
            }
            return true;
        }
        if (d.Velocity.Length() < crawl)
            r.StillSince = double.IsNaN(r.StillSince) ? d.Ctx.Now : r.StillSince;
        else
            r.StillSince = double.NaN;
        if (d.Ctx.Now - r.StillSince > 1.0 || round > 1.3f && v < 0.25f * d.Can.Drive.TopSpeedMs || LooksAway(d) && v < 0.2f * d.Can.Drive.TopSpeedMs)
        {
            r.TroubleSince = d.Ctx.Now;
            r.About = 0;
            r.StillSince = double.NaN;
            r.Recoveries++;
            d.A.NeedsDecision = true;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Beside the road with its nose turned from it, and too far round to come about before it is well off, where there may be a wall: that is
    /// quicker backwards.
    /// </summary>
    private static bool LooksAway(in Drive d)
    {
        float turned = WrapAngle(d.Yaw - Angle(d.Track.Along[d.Car.At])), half = d.Track.Half[d.Car.At];
        if (MathF.Abs(d.Car.Off) < half || MathF.Sign(d.Car.Off) * MathF.Sin(turned) < 0.3f)
            return false;
        return MathF.Abs(d.Car.Off) + d.Can.Drive.TurnRadiusM * (1f - MathF.Cos(turned)) > half + 1.4f * d.Long;
    }

    /// <summary>
    /// Back onto the road: round with full lock, back and forth where there is no room, and the button that puts it back once that has taken
    /// too long, in a game that has one.
    /// </summary>
    private static void GetGoing(in Drive d, in MindFrame mind, ref ActRecord act)
    {
        Racer r = d.R;
        double now = d.Ctx.Now;
        r.Note = "gets going again";
        (r.TooFast, r.LateBrake, r.Drifts, r.Dives) = (1, 1, false, false);
        float v = d.V, crawl = 0.03f * d.Can.Drive.TopSpeedMs;
        if (now < r.ResetUntil)
        {
            act.Held = d.Can.Reset;
            return;
        }
        if (d.Can.Reset != 0 && now > r.ResetAgainAt && (now - r.TroubleSince > 1.8 + mind.Stubbornness && MathF.Abs(v) < 2 * crawl || now - r.TroubleSince > 1 && LooksAway(d)))
        {
            (r.ResetUntil, r.ResetAgainAt) = (now + 0.3, now + 4);
            act.Held = d.Can.Reset;
            return;
        }
        int i = d.Track.Wrap(d.Car.At + (int)MathF.Ceiling(2.5f * MathF.Max(d.Long, d.Can.Drive.TurnRadiusM) / d.Track.StepM));
        Vector2 to = d.Line.Line.At(i, 0.4f * Math.Clamp(d.Car.Off, -d.Track.Half[i], d.Track.Half[i]));
        d.A.Nav.Steer = to;
        float turn = WrapAngle(Angle(to - d.At) - d.Yaw);
        if (MathF.Abs(turn) > 2.2f)
        {
            // To the side where there is more road; and once it rolls, it stays with that.
            int about = r.About != 0 ? r.About : d.Car.Off > 0 ? 1 : -1;
            if (v > crawl)
                r.About = about;
            turn = MathF.CopySign(turn, about);
        }
        if (now < r.BackUntil)
        {
            if (v < 0 && MathF.Abs(turn) < 0.6f)
                r.BackUntil = 0; // round far enough
            else if (LooksAway(d))
                r.BackUntil = Math.Max(r.BackUntil, now + 0.7);
            // Backing up, the nose goes the other way from the wheel.
            Send(d, -MathF.Sign(turn), -1f, 0, ref act);
            r.StillSince = double.NaN;
            return;
        }
        if (v < crawl * 0.5f && v > -crawl)
            r.StillSince = double.IsNaN(r.StillSince) ? now : r.StillSince;
        else
            r.StillSince = double.NaN;
        if (now - r.StillSince > 0.45 || LooksAway(d))
        {
            r.BackUntil = now + d.A.SimRng.Range(0.8f, 1.3f);
            r.StillSince = double.NaN;
        }
        r.Wheel = Math.Clamp(1.6f * turn, -1f, 1f);
        // Quick enough to come round, not so quick that it needs more road than there is.
        float tight = MathF.Min(d.Can.Drive.TurnRadiusM * d.Can.Drive.MaxYawDegS * MathF.PI / 180f, MathF.Sqrt(0.75f * d.Line.Grip * d.Can.Drive.TurnRadiusM));
        if (MathF.Abs(d.Car.Off) > 0.8f * d.Track.Half[d.Car.At])
            tight *= 0.7f; // beside the road it holds about half as well [guess]
        float easy = MathF.Abs(turn) > 0.8f ? tight : 0.3f * d.Can.Drive.TopSpeedMs;
        // The handbrake brings the tail round quicker.
        uint round = MathF.Abs(turn) > 1f && v > 0.7f * tight ? d.Can.Handbrake : 0;
        Send(d, r.Wheel, v < easy ? 1f : 0f, round, ref act);
    }
}
