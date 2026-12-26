using BotBrain.Protocol;

namespace BotBrain.BodyKit;

/// <summary>Per-game parameters for turning what the brain sends into a game's wheel, pedals and buttons. All defaults [guess].</summary>
public sealed record RacingMotorConfig
{
    /// <summary>A wheel or pedal this near the middle is in the middle; the rest of the way is stretched over it, so nothing jumps.</summary>
    public float SteerDeadzone { get; init; } = 0.02f;
    public float PedalDeadzone { get; init; } = 0.02f;
    /// <summary>How fast the wheel may go over, in full locks a second; 0 for at once. The brain's own hands are not instant either: this is for a game that jerks.</summary>
    public float SteerPerS { get; init; } = 10f;
    /// <summary>The wheel is + to the left in this game; otherwise + to the right, as the brain sends it.</summary>
    public bool SteerLeftPositive { get; init; }
    /// <summary>Slower than this it stands, m/s: the brake pedal then backs it up, and reverse gear lets go.</summary>
    public float StandsMs { get; init; } = 0.6f;

    /// <summary>
    /// Full on the throttle and standing this long, it is against something: the motor backs it out by itself for <see cref="BackS"/>. The brain
    /// notices sooner and does better; this is for when it does not. 0 leaves it all to the brain.
    /// </summary>
    public float PinnedS { get; init; } = 3f;
    public float BackS { get; init; } = 1.2f;
    /// <summary>After this many tries in a row it asks to be put back on the road (<see cref="RacingControls.StuckRecover"/>).</summary>
    public int TriesBeforeRecover { get; init; } = 2;
    /// <summary>Having gone faster than this it is out of it, m/s.</summary>
    public float FreeMs { get; init; } = 5f;
}

/// <summary>What a car is told for one step.</summary>
public struct RacingControls
{
    /// <summary>−1 to 1, + to the right (<see cref="RacingMotorConfig.SteerLeftPositive"/>).</summary>
    public float Steering;
    /// <summary>0 to 1 each, never both. In reverse the throttle drives it backwards.</summary>
    public float Throttle, Brake;
    public bool Reverse, Handbrake, Boost;
    /// <summary>Put it back on the road: true for one step each time.</summary>
    public bool StuckRecover;
}

/// <summary>What one car's controls were a step ago.</summary>
public struct RacingMotorState
{
    public float Steering;
    public bool Reversing, RecoverHeld;
    /// <summary>How long it has stood on the throttle, how much longer the motor backs it up, which way the wheel is meanwhile, and how often it has.</summary>
    public float PinnedFor, BackFor, BackSteer;
    public int Tries;
}

/// <summary>
/// The wheel, pedals and buttons of a car from what the brain sends (ACT, or <see cref="SlotControl"/>): one for the game, a
/// <see cref="RacingMotorState"/> for each car. It allocates nothing and moves nothing: the game's own physics does that.
/// </summary>
public sealed class RacingBodyMotor
{
    private readonly uint _handbrake, _boost, _recover;

    public RacingMotorConfig Config { get; }

    /// <param name="manifest">The one the brain was given: it says which button is which bit.</param>
    public RacingBodyMotor(Manifest manifest, RacingMotorConfig? config = null)
    {
        ControlContract car = manifest.Controls.Find(c => c.Drive is not null) ?? throw new ArgumentException("nothing is driven in this manifest");
        Config = config ?? new RacingMotorConfig();
        (_handbrake, _boost, _recover) = (Bit(MoveKinds.Drift, "handbrake"), Bit(MoveKinds.Burst, "nitro"), BitOf("reset"));

        uint Bit(string kind, string usual) => BitOf(car.Moves?.Find(m => m.Kind == kind) is { } m ? m.Action.Length > 0 ? m.Action : m.Id : usual);
        uint BitOf(string action) => car.Actions.IndexOf(action) is >= 0 and < 32 and var i ? 1u << i : 0;
    }

    public RacingControls Step(ref RacingMotorState state, in ActRecord act, float forwardMs, float dt, bool mayDrive = true) =>
        Step(ref state, act.Axis0 / 32767f, act.Axis1 / 32767f, act.Held, forwardMs, dt, mayDrive);

    public RacingControls Step(ref RacingMotorState state, in SlotControl control, float forwardMs, float dt, bool mayDrive = true) =>
        Step(ref state, control.MoveX, control.MoveY, control.Held, forwardMs, dt, mayDrive);

    /// <param name="moveX">The wheel, + right; <paramref name="moveY"/> the pedals, + throttle, − brake and then reverse; −1 to 1.</param>
    /// <param name="forwardMs">How fast the car goes along its nose, below 0 backwards.</param>
    /// <param name="mayDrive">False while the game holds the cars, on the grid or after the race: standing is then not being stuck.</param>
    public RacingControls Step(ref RacingMotorState state, float moveX, float moveY, uint held, float forwardMs, float dt, bool mayDrive = true)
    {
        float steer = Past(moveX, Config.SteerDeadzone), pedal = Past(moveY, Config.PedalDeadzone);
        bool recover = (held & _recover) != 0, ask = recover && !state.RecoverHeld;
        state.RecoverHeld = recover;
        ask |= Unpin(ref state, ref steer, ref pedal, forwardMs, dt, mayDrive);

        if (Config.SteerPerS > 0)
            steer = state.Steering + Math.Clamp(steer - state.Steering, -Config.SteerPerS * dt, Config.SteerPerS * dt);
        state.Steering = steer;

        // Rolling forwards the brake pedal brakes, and standing it backs up; the throttle the other way about.
        state.Reversing = pedal < 0 ? state.Reversing ? forwardMs < 2 * Config.StandsMs : forwardMs < Config.StandsMs
            : state.Reversing && forwardMs < -Config.StandsMs;
        bool drives = pedal > 0 != state.Reversing;
        return new RacingControls
        {
            Steering = Config.SteerLeftPositive ? -steer : steer,
            Throttle = drives ? MathF.Abs(pedal) : 0, Brake = drives ? 0 : MathF.Abs(pedal), Reverse = state.Reversing,
            Handbrake = (held & _handbrake) != 0, Boost = (held & _boost) != 0, StuckRecover = ask,
        };
    }

    /// <summary>Backs a car out that stands against something with the throttle down. True when that has not helped and it needs putting back.</summary>
    private bool Unpin(ref RacingMotorState s, ref float steer, ref float pedal, float forwardMs, float dt, bool mayDrive)
    {
        if (Config.PinnedS <= 0 || !mayDrive)
        {
            (s.PinnedFor, s.BackFor, s.Tries) = (0, 0, 0);
            return false;
        }
        if (s.BackFor > 0)
        {
            s.BackFor -= dt;
            // With the wheel over the other way its nose comes round to where it meant to go.
            (steer, pedal) = (s.BackSteer, -1f);
            return false;
        }
        if (forwardMs > Config.FreeMs)
            s.Tries = 0;
        s.PinnedFor = pedal > 0.3f && MathF.Abs(forwardMs) < Config.StandsMs ? s.PinnedFor + dt : 0;
        if (s.PinnedFor < Config.PinnedS)
            return false;
        s.PinnedFor = 0;
        if (s.Tries >= Config.TriesBeforeRecover)
        {
            s.Tries = 0;
            return true;
        }
        s.Tries++;
        (s.BackFor, s.BackSteer) = (Config.BackS, steer == 0 ? 0 : -MathF.Sign(steer));
        return false;
    }

    private static float Past(float stick, float deadzone)
    {
        float size = MathF.Abs(stick);
        return float.IsNaN(stick) || size <= deadzone ? 0 : MathF.CopySign(MathF.Min(1f, (size - deadzone) / (1f - deadzone)), stick);
    }
}
