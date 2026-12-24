using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// What each vehicle can do, read from its own numbers (2026-12-23): how far ahead its driver looks and brakes, how hard it
/// takes a bend, whether water is its road, and the buttons the game has at a wheel (<c>boost</c>, <c>handbrake</c>,
/// <c>fire</c>, in the actions of the <c>drive</c> and <c>fly</c> modes).
/// </summary>
internal sealed partial class VehicleRacingModule
{
    /// <summary>The buttons of a mode with something to steer; 0 for one the game has not got.</summary>
    internal readonly record struct WheelBits(uint Fire, uint Boost, uint Handbrake)
    {
        public static WheelBits Of(ControlContract? mode) => mode is { } m
            ? new(BitOf(m, "fire"), BitOf(m, "boost"), BitOf(m, "handbrake")) : default;
    }

    internal WheelBits WheelBitsNow, FlyBits;
    internal bool _flyMode, FootMode;

    private void ReadWheels()
    {
        WheelBitsNow = WheelBits.Of(Ctx.Controls.Contract(ControlMode.Drive));
        FlyBits = WheelBits.Of(Ctx.Controls.Contract(ControlMode.Fly));
        _flyMode = Ctx.Controls.Contract(ControlMode.Fly) is not null && FlyT.Enabled;
        FootMode = Ctx.Controls.Contract(ControlMode.FootShooter) is not null;
        if (_flyMode)
            Flight.StartAirMap(); // FlightModule.Flying.cs
    }

    /// <summary>A boat: it keeps to the water.</summary>
    private static bool Floats(VehicleState v) => v.Class.Spec.Class == "water";

    internal static bool Flies(VehicleState v) => DriverSeat(v.Class) is int seat and >= 0 && v.Class.Mode[seat] == ControlMode.Fly;

    internal static bool ArmedAtWheel(VehicleState v) => DriverSeat(v.Class) is int seat and >= 0 && v.Class.Gun[seat] >= 0;

    /// <summary>The furthest ahead a driver steers for: what its top speed covers in <see cref="DrivingTuning.SteerAheadS"/>, 14 m at the least.</summary>
    private float SteerAheadMost(DriveSpec drive) => MathF.Max(14f, DriveT.SteerAheadS * drive.TopSpeedMs);

    /// <summary>How far ahead the bends are read: as far as it takes to stop from this speed, 40 m at the least.</summary>
    private static float BendsAhead(DriveSpec drive, float speed) => MathF.Max(40f, speed * speed / (2f * MathF.Max(0.5f, drive.BrakeMs2)));

    /// <summary>The side pull a driver takes in a bend, m/s²: a share of what the vehicle holds, or what people took of one that does not say (VehicleRacingModule.Driving.cs).</summary>
    private static float SidePull(Agent a, DriveSpec drive) =>
        drive.LateralMs2 is > 0 ? drive.LateralMs2.Value * (0.55f + 0.35f * (1f - a.Mind.DriveCare)) : 4f + 3f * (1f - a.Mind.DriveCare);

    /// <summary>The wheel's own buttons: boost with a lot of speed to gain and the way straight, the handbrake to bring the nose round [guesses].</summary>
    private void PressForSpeed(Agent a, float toGain, float off, float speed)
    {
        if (!DriveT.OwnReasons)
            return;
        if (WheelBitsNow.Boost != 0 && toGain > 3f && MathF.Abs(off) < 0.12f + 0.1f * (1f - a.Mind.DriveCare))
            a.Intent.Special |= WheelBitsNow.Boost;
        if (WheelBitsNow.Handbrake != 0 && speed > 6f && MathF.Abs(off) is > 0.9f and < 2f && a.Mind.Savvy > 0.35f)
            a.Intent.Special |= WheelBitsNow.Handbrake;
    }

    /// <summary>A person's hands on sticks: quick, not instant, never quite still (as VehicleRacingModule.Driving.cs has it).</summary>
    internal static float HandsShare(Agent a, float dt) => 1 - MathF.Exp(-dt * (4f + 0.15f * a.Hands.ThumbSpeed));
}
