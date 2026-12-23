using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>
/// What a wheel has besides turning and going: aircraft (<see cref="FlyingVehicle"/>), guns under the driver's own thumb,
/// boost and handbrake, those the file names (<see cref="VehiclesFile.WheelActions"/>).
/// </summary>
internal sealed partial class SandboxVehicles
{
    private uint WheelBit(string action) => File.WheelActions.IndexOf(action) is int i and >= 0 ? 1u << i : 0;

    /// <summary>A full boost, seconds; it fills again in four times that. All the sandbox's own [guess].</summary>
    private const float BoostFullS = 3f, BoostSpeed = 1.3f, BoostPush = 2f, BoostRefill = 0.25f;
    /// <summary>The handbrake: this much tighter a turn, and this much less grip.</summary>
    private const float SlideTurn = 0.55f, SlideGrip = 0.7f;

    public float FlownSeconds, FlownMeters, TopFlownSpeed, BoostSeconds, SlideSeconds, WheelGunSeconds;
    public int Crashes;

    private static FlyingVehicle NewAircraft(FlySpec f, Vector3 at, float yaw) => new(new FlyingVehicle.Handling(f.Hover, f.TopSpeedMs, f.MinSpeedMs, f.SideSpeedMs,
        f.ClimbMs, f.AccelMs2, f.TurnDegS * MathF.PI / 180f, f.PitchDeg * MathF.PI / 180f, f.CeilingZ ?? float.PositiveInfinity, f.LengthM / 2, f.HeightM), at, yaw);

    private void StepAircraft(SimVehicle v, GridMap map, float dt, Action<SimPlayer, SimPlayer, float> damage)
    {
        FlyingVehicle air = v.Air!;
        SimPlayer? pilot = v.Seats[v.DriverSeat];
        bool hands = pilot is { Kind: PlayerKind.Bot };
        // With nobody at the stick it comes down.
        air.Step(map, hands ? pilot!.MoveX : 0, hands ? pilot!.MoveY : 0, hands ? pilot!.LookX : 0, hands ? pilot!.LookY : -1, dt);
        v.Position = air.Position;
        v.Yaw = air.Yaw;
        if (!air.OnGround)
        {
            FlownSeconds += dt;
            FlownMeters += air.Velocity.Length() * dt;
            TopFlownSpeed = MathF.Max(TopFlownSpeed, air.Velocity.Length());
        }
        if (!air.Crashed)
            return;
        Crashes++;
        SimPlayer? blamed = pilot ?? v.Seats.FirstOrDefault(s => s is not null);
        if (blamed is not null)
            Hurt(v, v.Health + 1, blamed, [], damage);
        else
            (v.Alive, v.DiedAt) = (false, _clock);
    }

    private void PressWheelButtons(SimVehicle v, GroundVehicle m, SimPlayer? driver, float dt)
    {
        if (v.Usual is not { } usual)
            return;
        uint held = driver?.Held ?? 0;
        bool boost = (held & WheelBit("boost")) != 0 && v.BoostLeft > 0, slide = (held & WheelBit("handbrake")) != 0;
        v.BoostLeft = boost ? v.BoostLeft - dt : MathF.Min(BoostFullS, v.BoostLeft + BoostRefill * dt);
        BoostSeconds += boost ? dt : 0;
        SlideSeconds += slide ? dt : 0;
        GroundVehicle.Handling now = boost ? usual with { TopSpeed = usual.TopSpeed * BoostSpeed, Accel = usual.Accel * BoostPush } : usual;
        m.Spec = slide ? now with { TurnRadius = now.TurnRadius * SlideTurn, Grip = now.Grip * SlideGrip } : now;
    }

    /// <summary>A driver's gun of a narrow arc: along the nose, brought onto the nearest enemy within the arc by the gun itself. False for one laid by hand.</summary>
    private bool LayWheelGun(SimPlayer p, SimVehicle v, GunSpec gun, List<SimPlayer> players)
    {
        if (gun.YawDeg is not [float lo, .., float hi] || hi - lo >= 60f)
            return false;
        p.Yaw = v.Yaw;
        p.Pitch = v.Air?.Pitch ?? v.Motion?.Pitch ?? 0;
        Vector3 eye = new(p.Position, p.Z + Simulation.Eye);
        float low = gun.PitchDeg[0] * MathF.PI / 180f, high = gun.PitchDeg[^1] * MathF.PI / 180f, near = float.MaxValue;
        float pitch = p.Pitch;
        foreach (Vector3 at in All.Where(o => o.Alive && o.Team != v.Team).Select(o => o.Position + new Vector3(0, 0, HullMiddle))
            .Concat(players.Where(q => q.Alive && q.Team != p.Team && q.Vehicle is null).Select(q => new Vector3(q.Position, q.Z + 0.6f * Simulation.Eye))))
        {
            Vector3 d = at - eye;
            float off = Wrap(MathF.Atan2(d.Y, d.X) - v.Yaw), up = MathF.Atan2(d.Z, new Vector2(d.X, d.Y).Length()) - pitch;
            if (d.LengthSquared() >= near || off < lo * MathF.PI / 180f || off > hi * MathF.PI / 180f || up < low || up > high)
                continue;
            (near, p.Yaw, p.Pitch) = (d.LengthSquared(), Wrap(v.Yaw + off), pitch + up);
        }
        return true;
    }

    private string AirSummary() => All.Any(v => v.Air is not null) || BoostSeconds + SlideSeconds > 0
        ? $"  wheels     {FlownSeconds:F0} s flown, {FlownMeters / 1000:F1} km, up to {TopFlownSpeed:F0} m/s, {Crashes} crashed; {BoostSeconds:F0} s of boost, {SlideSeconds:F0} s of handbrake\n" : "";
}
