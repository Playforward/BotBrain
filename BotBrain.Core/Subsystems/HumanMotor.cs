using System.Numerics;
using System.Runtime.CompilerServices;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal readonly record struct LookTuning(float MaxTurn, float MaxPitch, float Deadzone, float InverseExponent, float AimScale = 1f, float AimTime = 1f)
{
    public static LookTuning Of(LookSpec look) =>
        new(
            look.MaxTurnDegS * MathF.PI / 180f,
            look.MaxPitchDegS * MathF.PI / 180f,
            look.Deadzone,
            1f / MathF.Max(0.1f, look.CurveExponent),
            look.AimScale > 0f ? Math.Clamp(look.AimScale, 0.1f, 1f) : 1f);
}

internal readonly record struct ActionBits(
    uint Fire,
    uint GunFire,
    uint Sprint,
    uint Reload,
    uint Interact,
    uint UseItem,
    uint Aim,
    uint Crouch,
    uint Prone,
    uint Jump,
    uint Melee,
    uint SwapWeapon,
    uint Vault = 0,
    uint Climb = 0,
    uint DriveFire = 0,
    uint FlyFire = 0);

/// <summary>
/// Translates high-level <see cref="Intent"/> into human-like gamepad stick inputs
/// and button presses (look curve inversion, whip-and-carry, damped spring, tremor,
/// camera-relative move smoothing, ADS scaling, recoil compensation, and trigger latency).
/// </summary>
internal sealed class HumanMotor
{
    /// <summary>Where a standing body looks from, metres above its feet.</summary>
    public float EyeHeight = BodyHeights.Usual.Eye;
    /// <summary>The game only sprints forward (<see cref="MoveSpec.SprintForwardOnly"/>): the button is left alone while the stick points anywhere else.</summary>
    public bool SprintForwardOnly;
    private const float FlickFloor = 0.25f;

    /// <summary>The hand styles' sizes (individuality, layer 1); null turns them off.</summary>
    public HandsTuning? Hands;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Step(
        Agent a,
        ref EntityRecord me,
        float dt,
        double now,
        uint tick,
        ref ActRecord act,
        LookTuning tune,
        ActionBits bits)
    {
        ref Intent intent = ref a.Intent;
        Persona p = a.P;

        if (a.Combat.RecoilShots > 0)
        {
            float tau = MathF.Max(0.05f, a.Combat.RecoilRecoverS > 0f ? a.Combat.RecoilRecoverS : 0.25f);
            float decay = MathF.Exp(-dt / tau);
            a.Combat.RecoilKickPitch *= decay;
            a.Combat.RecoilKickYaw *= decay;
            if (now - a.Combat.RecoilLastShotAt > Math.Max(0.35, tau * 1.6f))
            {
                a.Combat.RecoilShots = 0;
                a.Combat.RecoilKickPitch = 0;
                a.Combat.RecoilKickYaw = 0;
            }
        }

        bool aiming = a.Vehicle.Mode == ControlMode.FootShooter
            && ((intent.Aim && bits.Aim != 0) || (me.Flags & EntityFlags.Aiming) != 0);
        float aimScale = aiming ? tune.AimScale : 1f;
        float maxTurn = tune.MaxTurn * aimScale, maxPitch = tune.MaxPitch * aimScale;

        if (intent.HasLook)
        {
            if (now >= a.Motor.NextPlanAt)
            {
                Vector3 eye = new(me.X, me.Y, me.Z + EyeHeight);
                Vector3 d = intent.LookPoint - eye;
                float yawError = WrapAngle(MathF.Atan2(d.Y, d.X) - me.Yaw);
                float pitchError = MathF.Atan2(d.Z, MathF.Sqrt(d.X * d.X + d.Y * d.Y)) - me.Pitch;
                float noise = p.AimNoise * a.Motor.AimNoiseMult; // tonight's hands and a panic (MindSystem.Tells.cs); 1 when nothing applies
                yawError = yawError * (1 + noise * a.SimRng.Gaussian()) + p.AimJitter * a.SimRng.Gaussian();
                pitchError = pitchError * (1 + noise * a.SimRng.Gaussian()) + p.AimJitter * a.SimRng.Gaussian();
                // The hand style (AimHandStyle), in a fight only: a high-sensitivity
                // whip carries past a big turn; a left-stick aimer lets the right
                // stick go soft near the target and drags the crosshair with its feet.
                float whip = 1f, gain = 1f;
                if (Hands is { } hands && a.Goal == Goal.Engage)
                {
                    if (a.Tonight.Hand == AimHandStyle.HighSensOverflicker)
                    {
                        // A big flick latches an aim point this share past the target; the whip
                        // runs to it, and once there the latch drops and the hand comes back.
                        if (a.Motor.FlickPast == 0 && MathF.Abs(yawError) > 0.35f)
                            a.Motor.FlickPast = hands.OverflickOvershoot * yawError;
                        if (a.Motor.FlickPast != 0)
                        {
                            float past = yawError + a.Motor.FlickPast;
                            if (MathF.Sign(past) != MathF.Sign(a.Motor.FlickPast))
                                a.Motor.FlickPast = 0; // reached the far point: back to the target
                            else
                            {
                                yawError = past;
                                whip = hands.OverflickWhipMult;
                            }
                        }
                    }
                    else if (a.Tonight.Hand == AimHandStyle.LeftStickAimer && MathF.Abs(yawError) < hands.LeftStickNearRad)
                    {
                        gain = hands.LeftStickLookGain;
                        a.Motor.WeaveSign = MathF.Sign(yawError);
                        a.Motor.WeaveUntil = now + 0.4;
                    }
                }
                float yawRate = yawError / (p.AimTimeConstant * tune.AimTime) * whip * gain + intent.LookYawRate * p.Pursuit;
                float pitchRate = pitchError / (p.AimTimeConstant * tune.AimTime) + intent.LookPitchRate * p.Pursuit;
                if (a.Vehicle.Mode == ControlMode.FootShooter && a.Motor.FireHeld && a.Combat.RecoilShots >= 2
                    && (MathF.Abs(a.Combat.RecoilKickPitch) > 1e-4f || MathF.Abs(a.Combat.RecoilKickYaw) > 1e-4f))
                {
                    // [guess] Skilled players pull down and center horizontal drift against sustained kick.
                    float comp = Math.Clamp(0.40f + 0.30f * p.Skill, 0.05f, 0.95f);
                    float pullTau = MathF.Max(0.08f, p.AimTimeConstant);
                    pitchRate -= comp * a.Combat.RecoilKickPitch / pullTau;
                    yawRate -= comp * 0.5f * a.Combat.RecoilKickYaw / pullTau;
                }
                if (a.Combat.Overshoot != 0 && a.Combat.OvershootCrossedAt == 0 && MathF.Abs(yawRate) > 1e-3f)
                    yawRate = MathF.Sign(yawRate) * MathF.Max(MathF.Abs(yawRate), FlickFloor * p.Sensitivity * maxTurn);
                // A whip may run past the bot's own sensitivity, never past the game's top turn.
                a.Motor.WhipSens = whip > 1f ? MathF.Min(1f, p.Sensitivity * 1.15f) : p.Sensitivity;
                float topYaw = a.Motor.WhipSens * maxTurn;
                yawRate = Math.Clamp(yawRate, -topYaw, topYaw);
                pitchRate = Math.Clamp(pitchRate, -p.Sensitivity * maxPitch, p.Sensitivity * maxPitch);
                Vector2 target = new(-StickFor(yawRate, maxTurn, tune), StickFor(pitchRate, maxPitch, tune));
                float length = target.Length();
                a.Motor.LookTarget = length > 1 ? target / length : target;
                a.Motor.NextPlanAt = now + p.PlanInterval * a.SimRng.Range(0.7f, 1.3f);
            }
        }
        else
        {
            a.Motor.LookTarget = default;
            a.Motor.FlickPast = 0;
        }

        float demand = a.Motor.LookTarget.Length();
        // The bot's own top (its sensitivity), or a whip's, which may run a little past it.
        float own = StickFor((a.Motor.WhipSens > 0 ? a.Motor.WhipSens : p.Sensitivity) * maxTurn, maxTurn, tune);
        float top = 0.95f * own;
        float peak = (0.88f + 0.12f * p.Rotate) * own;
        float carry = (0.78f + 0.05f * p.Rotate) * own;
        if (demand > top)
        {
            if (a.Motor.PushHoldUntil == 0)
            {
                a.Motor.PushCap = MathF.Min(peak, a.Motor.PushCap + dt / 0.06f);
                if (a.Motor.PushCap >= peak - 0.01f)
                    a.Motor.PushHoldUntil = now + 0.1 + 0.1 * p.Rotate;
            }
            else if (now >= a.Motor.PushHoldUntil)
                a.Motor.PushCap = MathF.Max(carry, a.Motor.PushCap - dt / 0.1f);
        }
        else
        {
            a.Motor.PushCap = demand;
            a.Motor.PushHoldUntil = 0;
        }
        Vector2 eased = a.Motor.PushCap < demand ? a.Motor.LookTarget * (a.Motor.PushCap / demand) : a.Motor.LookTarget;
        Spring(ref a.Motor.LookStick, ref a.Motor.LookVelocity, eased, p.ThumbSpeed, dt);
        float unsteady = p.Tremor * (0.3f + a.Motor.LookStick.Length());
        Vector2 look = a.Motor.LookStick + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * unsteady;

        Vector2 wanted = default;
        if (intent.Speed > 0)
        {
            Vector2 forward = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
            Vector2 right = new(forward.Y, -forward.X);
            wanted = new Vector2(Vector2.Dot(intent.Move, right), Vector2.Dot(intent.Move, forward)) * intent.Speed;
            // The left-stick aimer's weave: strafe toward the side the target is on, dragging the crosshair across it.
            if (Hands is { } weaveHands && a.Tonight.Hand == AimHandStyle.LeftStickAimer && a.Goal == Goal.Engage && now < a.Motor.WeaveUntil)
                wanted.X = Math.Clamp(wanted.X - a.Motor.WeaveSign * weaveHands.LeftStickWeave, -1f, 1f);
        }
        a.Motor.MoveStick += (wanted - a.Motor.MoveStick) * (1 - MathF.Exp(-dt / 0.07f));
        if (a.Vehicle.Mode == ControlMode.Drive)
            a.Motor.MoveStick = a.Vehicle.DriveStick;
        else if (a.Vehicle.Mode == ControlMode.Fly)
        {
            Vector4 stick = a.Vehicle.Pilot.Stick;
            a.Motor.MoveStick = new Vector2(stick.X, stick.Y);
            look = new Vector2(stick.Z, stick.W); // sliding and climbing: a pilot looks where the nose does
        }
        else if (a.Vehicle.Mode != ControlMode.FootShooter)
            a.Motor.MoveStick = default;

        if (intent.Fire != a.Motor.FireWanted)
        {
            a.Motor.FireWanted = intent.Fire;
            // [guess] Skilled hands pull the trigger slightly faster while preserving >= 25 ms human reaction floor.
            float pressLo = Math.Clamp(0.055f - 0.013f * p.Skill, 0.025f, 0.095f);
            float pressHi = Math.Clamp(0.115f - 0.026f * p.Skill, 0.055f, 0.19f);
            a.Motor.FireChangeAt = now + (intent.Fire ? a.SimRng.Range(pressLo, pressHi) : a.SimRng.Range(0.03f, 0.1f));
        }
        if (a.Motor.FireHeld != a.Motor.FireWanted && now >= a.Motor.FireChangeAt)
            a.Motor.FireHeld = a.Motor.FireWanted;

        uint held = 0;
        if (a.Motor.FireHeld)
            held |= a.Vehicle.Mode switch
            {
                ControlMode.Turret => bits.GunFire,
                ControlMode.FootShooter => bits.Fire,
                ControlMode.Drive => bits.DriveFire,
                ControlMode.Fly => bits.FlyFire,
                _ => 0,
            };
        if (a.Vehicle.Mode == ControlMode.FootShooter)
        {
            bool sprintBlocked = (intent.Aim && bits.Aim != 0)
                || (intent.Crouch && bits.Crouch != 0)
                || (intent.Prone && (bits.Prone != 0 || bits.Crouch != 0))
                || (intent.Melee && bits.Melee != 0);
            if (intent.Sprint && !sprintBlocked && (!SprintForwardOnly || a.Motor.MoveStick.Y >= MathF.Abs(a.Motor.MoveStick.X)))
                held |= bits.Sprint;
            if (intent.Reload)
                held |= bits.Reload;
            if (intent.Interact)
                held |= bits.Interact;
            if (intent.UseItem)
                held |= bits.UseItem;
            if (intent.Aim && bits.Aim != 0)
                held |= bits.Aim;
            if (intent.Prone && bits.Prone != 0)
                held |= bits.Prone;
            else if ((intent.Crouch || intent.Prone) && bits.Crouch != 0)
                held |= bits.Crouch;
            if (intent.Jump && bits.Jump != 0)
                held |= bits.Jump;
            if (intent.Melee && bits.Melee != 0)
                held |= bits.Melee;
            if (intent.SwapWeapon && bits.SwapWeapon != 0)
                held |= bits.SwapWeapon;
            if (intent.Vault && bits.Vault != 0)
                held |= bits.Vault;
            if (intent.Climb && bits.Climb != 0)
                held |= bits.Climb;
            held |= intent.Special;
        }
        else if (a.Vehicle.Mode is ControlMode.Drive or ControlMode.Fly)
            held |= intent.Special; // its own buttons only: another mode's bits mean other things here
        else
        {
            if (intent.Sprint)
                held |= bits.Sprint;
            if (intent.Reload)
                held |= bits.Reload;
            if (intent.Interact)
                held |= bits.Interact;
            if (intent.UseItem)
                held |= bits.UseItem;
        }

        act = new ActRecord
        {
            Slot = (ushort)a.Slot,
            FromTick = tick,
            Axis0 = ToAxis(a.Motor.MoveStick.X),
            Axis1 = ToAxis(a.Motor.MoveStick.Y),
            Axis2 = ToAxis(look.X),
            Axis3 = ToAxis(look.Y),
            Held = held,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float StickFor(float rate, float maxRate, LookTuning tune)
    {
        float r = MathF.Min(1f, MathF.Abs(rate) / maxRate);
        if (r < 1e-3f)
            return 0;
        return MathF.Sign(rate) * (tune.Deadzone + (1 - tune.Deadzone) * MathF.Pow(r, tune.InverseExponent));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Spring(ref Vector2 value, ref Vector2 velocity, Vector2 target, float omega, float dt)
    {
        float decay = MathF.Exp(-omega * dt);
        Vector2 offset = value - target;
        Vector2 temp = (velocity + omega * offset) * dt;
        value = target + (offset + temp) * decay;
        velocity = (velocity - omega * temp) * decay;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short ToAxis(float value) => (short)(Math.Clamp(value, -1f, 1f) * 32767f);
}
