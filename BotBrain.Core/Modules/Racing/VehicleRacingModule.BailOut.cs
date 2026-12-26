using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Getting out of a vehicle that is being shot to pieces (<see cref="BrainOptions.BailOutUnderFire"/>), before it goes with
/// everyone in it. Each of the crew decides alone and a moment apart: the timid at about a third of its health, the steady
/// and the stubborn not before an eighth, and a driver bearing down on somebody later still. Every number a [guess].
/// </summary>
internal sealed partial class VehicleRacingModule
{
    /// <summary>The share of its health left at which the most timid and the boldest get out, and a driver about to run into an enemy.</summary>
    private const float BailTimid = 0.35f, BailBold = 0.12f, BailRamming = 0.1f;
    /// <summary>It is being shot to pieces when it lost this share of its health of late (a few seconds, fading), and was hit this recently: a stray bullet on a wreck of a car is neither.</summary>
    private const float BailLoss = 0.05f, BailLossFadeS = 3f;
    private const double BailHurtS = 2;

    /// <summary>What a vehicle has lost of its health lately.</summary>
    private void NoteLosses(VehicleState v)
    {
        float health = Ctx.VehicleHealth(v);
        if (float.IsNaN(health))
            return;
        v.LostLately *= MathF.Exp(-(float)Ctx.StepS / BailLossFadeS);
        if (health < v.HealthWas)
            v.LostLately += v.HealthWas - health;
        else if (health > v.HealthWas + 0.5f)
            v.LostLately = 0; // another one, at home
        v.HealthWas = health;
    }

    private bool ShotToPieces(VehicleState v) => _now - v.HurtAt < BailHurtS && v.LostLately > BailLoss;

    /// <summary>The share of the vehicle's health at which this player gets out of it under fire.</summary>
    internal float BailsAt(Agent a, VehicleState v)
    {
        float bold = Math.Clamp(0.55f * a.Mind.Nerve + 0.25f * a.Mind.Aggression + 0.2f * a.Mind.Stubbornness, 0f, 1f);
        float at = (BailTimid + (BailBold - BailTimid) * bold) * a.Mind.Own("bail_out", 0.9f, 1.1f);
        return a.Vehicle.Mode == ControlMode.Drive && Ramming(a, v) ? MathF.Min(at, BailRamming) : at;
    }

    /// <summary>At speed, with an enemy just ahead: this is no moment to let go of the wheel.</summary>
    private bool Ramming(Agent a, VehicleState v)
    {
        DriveSpec drive = Ctx.DriveOf(v.Class);
        ref EntityRecord body = ref _entities[v.EntityIndex];
        Vector2 f = new(MathF.Cos(body.Yaw), MathF.Sin(body.Yaw));
        if (Vector2.Dot(new Vector2(body.Vx, body.Vy), f) < 0.4f * drive.TopSpeedMs)
            return false;
        foreach (ref readonly Track t in a.Perception.Tracks.AsSpan())
        {
            Vector2 to = t.Position - v.At;
            if (t.State == TrackState.Visible && to.Length() < 4 * drive.LengthM && Vector2.Dot(to, f) > 0.9f * to.Length())
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether this player gets out now. It takes each its own moment to see that the vehicle is lost, so a crew comes out one
    /// after another. A driver bringing a vehicle in stays with it: it leaves that only when it is stuck.
    /// </summary>
    internal bool BailsOut(Agent a, VehicleState v)
    {
        if (!v.Class.Spec.Moves || !Ctx.VehicleAlive(v) || (a.Vehicle.Mode == ControlMode.Drive && CarrySiteOf(v) >= 0))
            return false;
        if (double.IsNaN(a.Vehicle.BailAt))
        {
            if (!ShotToPieces(v) || Ctx.VehicleHealth(v) is not (>= 0 and var health) || health >= BailsAt(a, v))
                return false;
            a.Vehicle.BailAt = _now + a.SimRng.Range(0.25f, 0.9f) + 0.6f * (1f - a.Mind.Savvy) * a.SimRng.NextFloat();
        }
        else if (_now - v.HurtAt > 2 * BailHurtS)
        {
            a.Vehicle.BailAt = double.NaN; // they have stopped: it stays after all
            return false;
        }
        return _now >= a.Vehicle.BailAt;
    }
}
