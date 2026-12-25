using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>What a driver or a pilot is shooting at.</summary>
internal sealed class WheelGunState
{
    public uint Target;
    public Vector3 At, Velocity;
    /// <summary>Its half width as seen from here, metres.</summary>
    public float Wide;
    public double SeenAt = double.NegativeInfinity, Since, NextLookAt, NextChaseAt;
    /// <summary>The route being worked out is after a target, not out of a tight spot: there is no standing still for it.</summary>
    public bool Chasing;

    public void Clear()
    {
        Target = 0;
        SeenAt = double.NegativeInfinity;
        NextLookAt = NextChaseAt = 0;
        Chasing = false;
    }
}

/// <summary>
/// The gun under a driver's or a pilot's own thumb (2026-12-23): a <c>drive</c> or <c>fly</c> seat with a <c>gun</c>. A gun
/// that turns is laid with the look sticks like any other; one that points where the vehicle does is aimed by driving, and
/// fired while something is in front of it.
/// </summary>
internal sealed partial class VehicleRacingModule
{
    /// <summary>A gun whose arc is narrower than this points where the vehicle does, degrees [guess].</summary>
    private const float LaidByHandDeg = 60f;

    private static bool LaidByHand(GunSpec gun) => gun.YawDeg is not [float lo, .., float hi] || hi - lo >= LaidByHandDeg;

    internal void WheelGun(Agent a, VehicleState v, ref EntityRecord me, float dt)
    {
        if (GunOf(a) is not { } gun)
            return;
        WheelGunState state = a.Vehicle.Gun;
        Vector3 eye = new(me.X, me.Y, me.Z + EyeHeight);
        if (_now >= state.NextLookAt)
        {
            state.NextLookAt = _now + 0.2;
            LookForTarget(a, v, ref me, eye, GunReach(gun));
        }
        if (state.Target == 0)
            return;
        Vector3 aim = LeadOf(a, gun, eye, state);
        Vector3 d = aim - eye;
        float range = MathF.Max(1f, d.Length());
        float yawOff = WrapAngle(MathF.Atan2(d.Y, d.X) - me.Yaw), pitchOff = MathF.Atan2(d.Z, new Vector2(d.X, d.Y).Length()) - me.Pitch;
        float wide = MathF.Atan2(state.Wide, range) + 0.01f;
        bool on;
        if (LaidByHand(gun))
        {
            float t = (float)_now * (0.7f + 0.3f * a.Hands.AimNoise), sway = (0.3f + 1.5f * a.Hands.AimNoise) * range / 60f;
            a.Intent.HasLook = true;
            a.Intent.LookPoint = aim + new Vector3(MathF.Sin(t * 1.3f + a.Slot), MathF.Cos(t * 0.9f + 2 * a.Slot), 0.4f * MathF.Sin(t * 1.7f)) * sway;
            on = MathF.Abs(yawOff) < wide && MathF.Abs(pitchOff) < wide;
        }
        else
        {
            // Within the arc it has, the gun finds the range itself; the rest is steering.
            float arc = gun.YawDeg is [float lo, .., float hi] ? 0.5f * (hi - lo) * MathF.PI / 180f : 0;
            float low = gun.PitchDeg.Length > 0 ? gun.PitchDeg[0] * MathF.PI / 180f : 0, high = gun.PitchDeg.Length > 0 ? gun.PitchDeg[^1] * MathF.PI / 180f : 0;
            on = MathF.Abs(yawOff) < arc + wide * (1.2f + a.Hands.TriggerSlop) && pitchOff > low - wide && pitchOff < high + wide;
        }
        // Seen a moment before it is shot at: the slower the hands the longer [guess: 0.2 to 0.7 s].
        a.Intent.Fire = on && _now - state.Since > Math.Clamp(0.45 - 0.1 * a.Mind.Skill, 0.2, 0.7);
        KeepCool(a);
        if (a.Intent.Fire)
            Stats.WheelGunS += dt;
    }

    /// <summary>Where to aim: ahead of what moves, by as much as this player judges a shot takes.</summary>
    internal Vector3 LeadOf(Agent a, GunSpec gun, Vector3 eye, WheelGunState state)
    {
        float speed = gun.Items.Count > 0 && GunItems.TryGetValue(gun.Items[0], out ItemSpec? item) ? item.ProjectileMS : 0;
        float flight = speed > 0 ? Vector3.Distance(state.At, eye) / speed : 0;
        return state.At + state.Velocity * flight * Math.Clamp(0.8f + 0.12f * a.Mind.Skill, 0.3f, 1.05f);
    }

    /// <summary>The enemy most nearly in front, crewed vehicles first, people it has noticed next.</summary>
    private void LookForTarget(Agent a, VehicleState mine, ref EntityRecord me, Vector3 eye, float reach)
    {
        WheelGunState state = a.Vehicle.Gun;
        uint best = 0;
        float least = float.MaxValue;
        Vector3 at = default, velocity = default;
        float wide = 0, yaw = me.Yaw;
        void Weigh(uint id, Vector3 where, Vector3 speed, float half, float dearer)
        {
            Vector3 d = where - eye;
            float range = d.Length();
            if (range > reach || range < 1f)
                return;
            float worth = (range / reach + MathF.Abs(WrapAngle(MathF.Atan2(d.Y, d.X) - yaw))) * dearer * (id == state.Target ? 0.6f : 1f);
            if (worth >= least || !Nav.MapLineOfSight(eye, where))
                return;
            (best, least, at, velocity, wide) = (id, worth, where, speed, half);
        }
        foreach (VehicleState o in _vehicleList)
        {
            if (o == mine || !Ctx.VehicleAlive(o) || Aboard(o) == 0 || !Ctx.HostileTo(a.Team, _entities[o.EntityIndex].Team))
                continue;
            ref EntityRecord e = ref _entities[o.EntityIndex];
            Weigh(o.Id, Shooter.VehicleAimPoint(o), new Vector3(e.Vx, e.Vy, e.Vz), 0.5f * WidthOf(o), 1f);
        }
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
            if (track.State == TrackState.Visible)
                Weigh(track.Entity, new Vector3(track.Position, track.Height + 0.7f * EyeHeight), new Vector3(track.Velocity, 0), 0.5f, 1.4f);
        }
        if (best == 0)
        {
            if (_now - state.SeenAt > 1.5)
                state.Target = 0;
            return;
        }
        if (best != state.Target)
            state.Since = _now;
        (state.Target, state.At, state.Velocity, state.Wide, state.SeenAt) = (best, at, velocity, wide, _now);
        Shooter.AddContact(a.Team, Flat(at), height: at.Z, by: a);
    }

    internal static float WidthOf(VehicleState v) => v.Class.Spec.Fly?.WidthM ?? v.Class.Spec.Drive?.WidthM ?? 2f;
}
