using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>What is spent and what is spared: nitro, how hot the car runs, and going round a hairpin sideways.</summary>
internal sealed partial class SplineRacingModule
{
    /// <summary>
    /// The nitro button. Never without enough in the tank, and never into a bend. Then by the driver: some push it as soon as there is a push in
    /// there, some keep it for a pass, for keeping somebody back, and for the end.
    /// </summary>
    private uint Boost(in Drive d, in MindFrame mind, int goal, float pedal)
    {
        Racer r = d.R;
        WorldContext ctx = d.Ctx;
        if (d.Can.Nitro == 0)
            return 0;
        float have = ctx.ResourceOf(d.Car.Id, ResourceKind.Nitro);
        bool enough = float.IsNaN(have) ? ctx.Now >= r.NitroUntil + 4 * d.Can.NitroS : have >= MathF.Max(d.Can.NitroCost, 0.01f);
        if (ctx.Now < r.PressUntil)
            return enough ? d.Can.Nitro : 0; // spent the moment it went down: up with the thumb
        if (!enough || goal == GoalDone)
        {
            r.NitroSeenAt = double.NaN;
            return 0;
        }
        if (double.IsNaN(r.NitroSeenAt))
            r.NitroSeenAt = ctx.Now; // on the dial; it takes a while to be read
        bool forgets = mind.ResourceHabit == ResourceHabit.Forgetful, hoards = mind.PressureResponse == PressureResponse.Deliberate || r.Careful > 0.6f;
        bool burns = mind.PressureResponse == PressureResponse.Impulsive || mind.ResourceHabit == ResourceHabit.Compulsive || mind.TiltDrive > 0.4f || r.Bold > 0.75f;
        float reads = MathF.Min(2.5f, 0.5f * mind.HudAttentionDelayS) * (forgets ? 3f : 1f);
        if (ctx.Now - r.NitroSeenAt < reads || ctx.Now < r.NitroUntil || ctx.Now < r.PressAgainAt || r.Cooling || pedal < 0.7f || d.V < 0.2f * d.Can.Drive.TopSpeedMs)
            return 0;
        int bend = d.Line.CornerAt[d.Car.At];
        (float toBend, float brakeM) = ToBend(d, bend, d.Line.InCorner(d.Car.At));
        if (goal == GoalPass && toBend < 1.15f * brakeM + d.V && r.Bends * d.V * d.V < 0.5f * d.Line.Grip)
            (toBend, brakeM) = ToHardBraking(d, bend, d.Line.InCorner(d.Car.At)); // a quick bend is no reason to wait
        float straight = (toBend - 1.15f * brakeM) / MathF.Max(1f, d.V); // seconds of it left
        float share = ctx.ResourceShare(d.Car.Id, ResourceKind.Nitro);
        bool fights = goal is GoalPass or GoalGuard or GoalCover || goal == GoalTow && r.Behind != 0;
        // Off the grid everybody is beside somebody: who saves it does not spend it on that.
        bool worth = goal is GoalPass or GoalGuard or GoalCover && ctx.Now - r.GoAt > 10;
        bool last = _raceM - d.Car.Total < (d.Track.Closed ? 0.5 * d.Track.LengthM : 0.3 * _raceM);
        bool now = burns && !hoards ? straight > 1.1f
            : hoards ? straight > 1.4f && (worth || last || share > 0.98f && straight > 2.6f)
            : straight > 1.3f && (fights || last || share > 0.7f);
        if (!now)
            return 0;
        r.Boosts++;
        (r.PressUntil, r.NitroUntil, r.PressAgainAt, r.NitroSeenAt) = (ctx.Now + 0.1, ctx.Now + d.Can.NitroS, ctx.Now + d.Can.NitroS + 0.3, double.NaN);
        return d.Can.Nitro;
    }

    /// <summary>
    /// How hot it runs, 0 to 1 where the game says. The patient keep an eye on it: they lift early for the next bend, where it costs least, and
    /// go easy on the straight only when that is not enough. The impulsive and the angry do not look.
    /// </summary>
    private static float MindTheHeat(in Drive d, in MindFrame mind, float pedal)
    {
        Racer r = d.R;
        if (float.IsNaN(d.Ctx.ResourceOf(d.Car.Id, ResourceKind.Heat)))
            return pedal;
        float heat = d.Ctx.ResourceShare(d.Car.Id, ResourceKind.Heat);
        bool blind = mind.PressureResponse == PressureResponse.Impulsive || mind.IsReckless || mind.TiltDrive > 0.5f;
        float most = blind ? 1.01f : 0.96f - 0.16f * r.Careful;
        r.Cooling = !blind && heat > (r.Cooling ? most - 0.1f : most);
        if (blind || pedal <= 0 || heat < most - 0.12f)
            return pedal;
        (float toBend, float brakeM) = ToBend(d, d.Line.CornerAt[d.Car.At], d.Line.InCorner(d.Car.At));
        if (toBend > 0 && toBend - brakeM < (0.6f + 0.6f * r.Able) * d.V)
            return 0f; // off it before it has to brake
        return r.Cooling && heat > most + 0.04f ? MathF.Min(pedal, 0.6f) : pedal;
    }

    /// <summary>
    /// Round a hairpin with the handbrake: from turning in until the nose points round, the throttle on and the wheel holding the slide where it
    /// is wanted. Whether it does is settled with the bend (<see cref="Approach"/>).
    /// </summary>
    private static uint Slide(in Drive d, ref float steer, ref float pedal)
    {
        Racer r = d.R;
        if (!r.Drifts || r.Corner < 0 || !d.Line.InCorner(d.Car.At) || d.Line.CornerAt[d.Car.At] != r.Corner)
            return 0;
        TrackCorner c = d.Line.Corners[r.Corner];
        float slip = c.Side * WrapAngle(d.Yaw - Angle(d.Velocity)); // + the nose turned further into the bend than the car goes
        if (d.V < 0.12f * d.Can.Drive.TopSpeedMs || d.Line.Line.Ahead(d.Car.At, c.Apex) < 0 || d.V > 1.15f * d.Line.Limit[c.Apex] || pedal < -0.3f)
            return 0; // first slow enough, then sideways
        const float wanted = 0.42f; // rad: well sideways, a good way from a spin
        if (slip > wanted)
        {
            steer = Math.Clamp(steer - c.Side * 2.5f * (slip - wanted), -1f, 1f);
            return 0;
        }
        steer = Math.Clamp(steer + c.Side * 0.25f, -1f, 1f);
        pedal = MathF.Max(pedal, 0f);
        return d.Can.Handbrake;
    }
}
