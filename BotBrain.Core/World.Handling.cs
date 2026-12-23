using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// What each vehicle can do, read from its own numbers (2026-12-23): how far ahead its driver looks and brakes, how hard it
/// takes a bend, whether water is its road, and the buttons the game has at a wheel (<c>boost</c>, <c>handbrake</c>,
/// <c>fire</c>, in the actions of the <c>drive</c> and <c>fly</c> modes).
/// </summary>
public sealed partial class World
{
    private DrivingTuning DriveT => _tuning.Driving;

    /// <summary>The buttons of a mode with something to steer; 0 for one the game has not got.</summary>
    private readonly record struct WheelBits(uint Fire, uint Boost, uint Handbrake)
    {
        public static WheelBits Of(Manifest manifest, string mode) => manifest.ControlModes.TryGetValue(mode, out ControlModeSpec? m)
            ? new(BitOf(m, "fire"), BitOf(m, "boost"), BitOf(m, "handbrake")) : default;
    }

    private WheelBits _wheelBits, _flyBits;
    private bool _flyMode, _footMode;

    private void ReadWheels(Manifest manifest)
    {
        _wheelBits = WheelBits.Of(manifest, "drive");
        _flyBits = WheelBits.Of(manifest, "fly");
        _flyMode = manifest.ControlModes.ContainsKey("fly") && FlyT.Enabled;
        _footMode = manifest.ControlModes.ContainsKey("foot_shooter");
        if (_flyMode)
            StartAirMap(); // World.Flying.cs
    }

    /// <summary>A boat: it keeps to the water.</summary>
    private static bool Floats(VehicleState v) => v.Class.Spec.Class == "water";

    private static bool Flies(VehicleState v) => DriverSeat(v.Class) is int seat and >= 0 && v.Class.Mode[seat] == ControlMode.Fly;

    private static bool ArmedAtWheel(VehicleState v) => DriverSeat(v.Class) is int seat and >= 0 && v.Class.Gun[seat] >= 0;

    /// <summary>The furthest ahead a driver steers for: what its top speed covers in <see cref="DrivingTuning.SteerAheadS"/>, 14 m at the least.</summary>
    private float SteerAheadMost(DriveSpec drive) => MathF.Max(14f, DriveT.SteerAheadS * drive.TopSpeedMs);

    /// <summary>How far ahead the bends are read: as far as it takes to stop from this speed, 40 m at the least.</summary>
    private static float BendsAhead(DriveSpec drive, float speed) => MathF.Max(40f, speed * speed / (2f * MathF.Max(0.5f, drive.BrakeMs2)));

    /// <summary>The side pull a driver takes in a bend, m/s²: a share of what the vehicle holds, or what people took of one that does not say (World.Driving.cs).</summary>
    private static float SidePull(Agent a, DriveSpec drive) =>
        drive.LateralMs2 is > 0 ? drive.LateralMs2.Value * (0.55f + 0.35f * (1f - a.P.DriveCare)) : 4f + 3f * (1f - a.P.DriveCare);

    /// <summary>The wheel's own buttons: boost with a lot of speed to gain and the way straight, the handbrake to bring the nose round [guesses].</summary>
    private void PressForSpeed(Agent a, float toGain, float off, float speed)
    {
        if (!DriveT.OwnReasons)
            return;
        if (_wheelBits.Boost != 0 && toGain > 3f && MathF.Abs(off) < 0.12f + 0.1f * (1f - a.P.DriveCare))
            a.Intent.Special |= _wheelBits.Boost;
        if (_wheelBits.Handbrake != 0 && speed > 6f && MathF.Abs(off) is > 0.9f and < 2f && a.P.Savvy > 0.35f)
            a.Intent.Special |= _wheelBits.Handbrake;
    }

    /// <summary>A person's hands on sticks: quick, not instant, never quite still (as World.Driving.cs has it).</summary>
    private static float HandsShare(Agent a, float dt) => 1 - MathF.Exp(-dt * (4f + 0.15f * a.P.ThumbSpeed));
}
