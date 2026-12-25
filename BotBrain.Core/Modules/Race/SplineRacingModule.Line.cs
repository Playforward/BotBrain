using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>The wheel and the pedals: where on the road it means to be, how fast that can be taken, and what the hands make of it.</summary>
internal sealed partial class SplineRacingModule
{
    /// <summary>For a point nothing has to slow for, m/s.</summary>
    private const float Flat = 1000f;

    /// <summary>
    /// Where on the road it means to be at a point, m left of the middle: on the quick way, in the lane it has chosen beside it, or between. A
    /// lane runs along the quick way, not along the road: who goes past somebody bends no more than the other does.
    /// </summary>
    private static float OffAt(in Drive d, int i) => OffAt(d, i, out _);

    /// <param name="squeezed">How much the road is too narrow there for what it would like, m.</param>
    private static float OffAt(in Drive d, int i, out float squeezed)
    {
        RacingLine line = d.Line.Line;
        float beside = float.Lerp(d.R.LineOff, d.R.Lane, d.R.Blend);
        if (d.R.KeepLow <= d.R.KeepHigh)
            beside = Math.Clamp(beside, d.R.KeepLow, d.R.KeepHigh);
        float on = line.Offset[i] + beside;
        // The surer the hands, the nearer to the edge of the road.
        float edge = MathF.Min(d.R.EdgeM, 0.45f * (line.Left[i] + line.Right[i]));
        float where = Math.Clamp(on, edge - line.Right[i], line.Left[i] - edge);
        squeezed = MathF.Abs(on - where);
        return where;
    }

    /// <summary>The fastest a point can be taken by this driver, where it means to be there: tighter on the inside than out wide.</summary>
    private static float LimitAt(in Drive d, int i)
    {
        Racer r = d.R;
        float bend = d.Line.Line.Bend[i];
        float held = r.KeepLow > float.MinValue || r.KeepHigh < float.MaxValue ? 1f : r.Blend;
        if (held > 0.02f && !(r.Dives && d.Line.CornerAt[i] == r.DiveCorner)) // who dives trusts to luck
        {
            // Beside the quick way it bends as that does; where the road squeezes it, as the road does.
            float road = d.Track.Bend[i], off = OffAt(d, i, out float squeezed), beside = off - d.Line.Line.Offset[i];
            float lane = float.Lerp(bend / Math.Clamp(1f - bend * beside, 0.3f, 2f), road / MathF.Max(0.3f, 1f - road * off), MathF.Min(1f, squeezed / d.Wide));
            bend = float.Lerp(bend, lane, held);
        }
        bend = MathF.Abs(bend);
        DriveSpec car = d.Can.Drive;
        float grip = d.Line.Grip * Math.Clamp(r.GripShare + 0.02f * d.A.Mind.TiltDrive, 0.4f, 0.97f);
        if (bend < 1e-4f || grip / bend > 1.7f * car.TopSpeedMs * car.TopSpeedMs)
            return Flat;
        float fast = MathF.Min(MathF.Sqrt(grip / bend), 0.93f * car.MaxYawDegS * MathF.PI / 180f / bend);
        int c = d.Line.CornerAt[i];
        return c < 0 ? fast : fast * r.CareOf[c] * (c == r.Corner ? r.TooFast : 1f);
    }

    /// <summary>
    /// How fast it may go here and now for what lies ahead: from as far off as it could stop, back to the car, never faster than the brakes
    /// can undo by the next point. What grip a bend takes is not there to brake with.
    /// </summary>
    private static float FastHere(in Drive d)
    {
        Racer r = d.R;
        TrackNavigator track = d.Track;
        // Having to turn harder than the grip allows, it has run wide or is about to: off the throttle, whatever the bend is good for.
        float wide = r.Bends > 1e-3f ? MathF.Sqrt(0.97f * d.Line.Grip / r.Bends) : Flat;
        float v = MathF.Max(0, d.V), brakes = d.Brakes * r.LateBrake, step = track.StepM;
        int far = Math.Min(track.Count - 1, 3 + (int)((v * v / (2 * brakes * 0.6f) + 0.3f * v) / step));
        int ahead = (int)(0.06f * v / step); // the foot is a moment late
        float next = Flat;
        for (int k = far; k >= 0; k--)
        {
            if (!track.Closed && d.Car.At + ahead + k >= track.Count)
                continue;
            int i = track.Wrap(d.Car.At + ahead + k);
            float bend = MathF.Abs(d.Line.Line.Bend[i]), side = MathF.Min(1f, next * next * bend / d.Line.Grip);
            int c = d.Line.CornerAt[i];
            float b = brakes * (c < 0 ? 1f : r.EarlyOf[c]) * MathF.Sqrt(MathF.Max(0.15f, 1f - side * side));
            next = MathF.Min(LimitAt(d, i), MathF.Sqrt(next * next + 2 * b * step));
        }
        return MathF.Min(next, MathF.Max(wide, 0.6f * next));
    }

    /// <summary>After the finish: home at an easy pace, and to a stop before the road ends.</summary>
    private static float RollOut(in Drive d)
    {
        float easy = 0.4f * d.Can.Drive.TopSpeedMs;
        return d.Track.Closed ? easy : MathF.Min(easy, MathF.Sqrt(MathF.Max(0f, d.Brakes * (d.Track.LengthM - d.Car.AlongM - 3 * d.Long))));
    }

    /// <summary>
    /// How hard on which pedal: + throttle, − brake. The throttle comes in as the bend lets go. For a car in front that is only a little slower
    /// (<paramref name="behind"/>) they lift, and the air does the rest: who brakes for it makes everybody behind brake harder.
    /// </summary>
    private static float Pedals(in Drive d, float fast, float behind)
    {
        float v = d.V;
        if (v - fast <= 0.4f && v > behind)
            return v - behind < 0.07f * v ? 0f : -Math.Clamp(0.15f + 0.3f * (0.93f * v - behind), 0f, 1f);
        float over = v - MathF.Min(fast, behind);
        if (over > 0.4f)
            return -Math.Clamp(0.25f + 0.35f * over, 0f, 1f);
        float side = MathF.Min(1f, v * v * MathF.Max(MathF.Abs(d.Line.Line.Bend[d.Car.At]), d.R.Bends) / d.Line.Grip);
        float room = MathF.Sqrt(MathF.Max(0f, 1f - side * side)) * d.Can.Drive.BrakeMs2 / MathF.Max(0.5f, d.Can.Drive.AccelMs2);
        return Math.Clamp(-over * 0.8f, 0f, MathF.Min(1f, 0.12f + room * (0.6f + 0.4f * d.R.Able)));
    }

    /// <summary>
    /// The wheel, + left, −1 to 1: towards where it means to be a moment from now, by the way the car goes rather than where its nose points.
    /// The hands are a little behind and never quite still, the less able the more.
    /// </summary>
    private static float Steer(in Drive d, in PlayerHands hands)
    {
        Racer r = d.R;
        float speed = d.Velocity.Length(), dt = d.Ctx.StepS;
        // A car goes where its nose points a moment later: they steer for where it will be then, or it weaves.
        float late = speed > 3f && d.V > 0 ? d.Can.Drive.DriftS + 0.08f : 0f, course = d.Yaw;
        Vector2 from = d.At + d.Velocity * late;
        float look = 1.3f * d.Long + (0.32f + 0.08f * (1 - r.Able)) * speed;
        int i = d.Track.Wrap(d.Car.At + Math.Max(1, (int)MathF.Round((look + speed * late) / d.Track.StepM)));
        // Never across the road all at once; from beside it, back onto it without dawdling.
        float most = MathF.Abs(d.Car.Off) > d.Track.Half[d.Car.At] ? speed < 0.3f * d.Can.Drive.TopSpeedMs ? 0.8f : 0.45f : 0.22f;
        float off = d.Car.Off + Math.Clamp(OffAt(d, i) - d.Car.Off, -most * look, most * look);
        Vector2 to = d.Line.Line.At(i, off);
        if (!d.Track.Closed && d.Car.At + (look + speed * late) / d.Track.StepM >= d.Track.Count - 1)
            to += d.Track.Along[^1] * look; // straight on past the end of the road
        d.A.Nav.Steer = to;
        Vector2 way = to - from;
        float bend = 2 * MathF.Sin(Math.Clamp(WrapAngle(Angle(way) - course), -1.5f, 1.5f)) / MathF.Max(1f, way.Length());
        r.Bends = Follow(r.Bends, MathF.Abs(bend), 0.3f, dt);
        float want = WheelFor(d.Can.Drive, bend, speed);
        r.Tremble += -r.Tremble * dt / 0.35f + (0.015f + 0.035f * (1 - r.Able)) * MathF.Sqrt(2 * dt / 0.35f) * d.A.SimRng.Gaussian();
        r.Wheel = Follow(r.Wheel, Math.Clamp(want + r.Tremble, -1f, 1f), 0.04f + 0.05f * (1 - r.Able) + 0.1f * hands.AimTimeS, dt);
        return r.Wheel;
    }

    /// <summary>How far over the wheel has to be for a bend of so much (1/m), at a speed.</summary>
    private static float WheelFor(DriveSpec car, float bend, float speed)
    {
        float most = MathF.Min(MathF.Max(1f, speed) / MathF.Max(1f, car.TurnRadiusM), car.MaxYawDegS * MathF.PI / 180f);
        return Math.Clamp(bend * MathF.Max(1f, speed) / MathF.Max(0.05f, most), -1f, 1f);
    }

    private static float Follow(float now, float to, float slow, float dt) => now + (to - now) * (1f - MathF.Exp(-dt / MathF.Max(0.01f, slow)));

    /// <summary>
    /// What the game gets. The pedals go on their axis; where the game has buttons for them too, those are tapped for as much of the time as
    /// the pedal is down.
    /// </summary>
    private static void Send(in Drive d, float steer, float pedal, uint held, ref ActRecord act)
    {
        act.Axis0 = (short)(Math.Clamp(-steer, -1f, 1f) * 32767);
        act.Axis1 = (short)(Math.Clamp(pedal, -1f, 1f) * 32767);
        const double tap = 0.12;
        float turn = (float)((d.Ctx.Now + 0.017 * d.A.Slot) % tap / tap);
        if (MathF.Abs(pedal) > 0.04f + 0.92f * turn)
            held |= pedal > 0 ? d.Can.Throttle : d.Can.Brake;
        act.Held = held;
    }
}
