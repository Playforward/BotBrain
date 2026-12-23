using System.Numerics;

namespace BotBrain.Maps;

/// <summary>What a special move does to a body: up and over, drawn along a line, down slowly and far, or fast along the ground.</summary>
public enum MoveKind : byte { Leap, Pull, Glide, Burst }

/// <summary>
/// One special move's numbers and the way it takes through the air: the map tool finds landings with it, a body flies
/// it, and the brain times its presses by it, so all three mean the same jump.
/// </summary>
public sealed record MoveShape(string Id, MoveKind Kind)
{
    /// <summary>A leap: speed up at the first press and at a second one at the top (0: none), m/s; what pulls it down, m/s².</summary>
    public float Up { get; init; }
    public float SecondUp { get; init; }
    public float Gravity { get; init; } = 9.81f;
    /// <summary>A leap: speed across at the take-off (0: standing), and the steering in the air.</summary>
    public float Run { get; init; }
    public float AirAccel { get; init; }
    public float AirMax { get; init; }
    /// <summary>A pull: how far, and how far up, the hook goes.</summary>
    public float Reach { get; init; }
    public float Rise { get; init; }
    /// <summary>A pull's or a glide's speed, and a glide's sinking.</summary>
    public float Speed { get; init; }
    public float Sink { get; init; }

    /// <summary>When the first press's arc is at its top: where a second press gains the most.</summary>
    public float TopAt => Gravity > 0 ? Up / Gravity : 0;

    /// <summary>The highest a leap gets above its take-off.</summary>
    public float Top => (Up * Up + SecondUp * SecondUp) / (2 * Gravity);

    /// <summary>Height above the take-off <paramref name="t"/> seconds into a leap.</summary>
    public float HeightAt(float t)
    {
        float after = t - TopAt;
        return SecondUp > 0 && after > 0
            ? Up * TopAt / 2 + SecondUp * after - 0.5f * Gravity * after * after
            : Up * t - 0.5f * Gravity * t * t;
    }

    /// <summary>Seconds until a leap comes down through <paramref name="rise"/> above its take-off; NaN when it never gets that high.</summary>
    public float DownAt(float rise)
    {
        if (rise > Top)
            return float.NaN;
        float last = SecondUp > 0 ? SecondUp : Up, start = SecondUp > 0 ? TopAt : 0, from = SecondUp > 0 ? Up * TopAt / 2 : 0;
        return start + (last + MathF.Sqrt(MathF.Max(0, last * last - 2 * Gravity * (rise - from)))) / Gravity;
    }

    /// <summary>How far across a leap can get in <paramref name="t"/> seconds, steered straight on.</summary>
    public float AcrossIn(float t)
    {
        if (Run >= AirMax || AirAccel <= 0)
            return Run * t;
        float gaining = MathF.Min(t, (AirMax - Run) / AirAccel);
        return Run * gaining + 0.5f * AirAccel * gaining * gaining + AirMax * (t - gaining);
    }

    /// <summary>Whether <paramref name="across"/> metres in <paramref name="t"/> seconds want a run: further than one gets from a standstill.</summary>
    public bool WantsRun(float across, float t) => Run > 0 && (this with { Run = 0 }).AcrossIn(t) < across;

    /// <summary>The least a leap taken at a run carries in <paramref name="t"/> seconds, held back all the way.</summary>
    public float LeastAcrossIn(float t)
    {
        float stopping = AirAccel > 0 ? MathF.Min(t, Run / AirAccel) : t;
        return Run * stopping - 0.5f * AirAccel * stopping * stopping;
    }

    /// <summary>How long the move from <paramref name="from"/> to <paramref name="to"/> takes, seconds.</summary>
    public float Seconds(Vector3 from, Vector3 to) => Kind switch
    {
        MoveKind.Leap => DownAt(to.Z - from.Z) is var t && float.IsFinite(t) ? t : 0,
        MoveKind.Pull => Vector3.Distance(from, to) / MathF.Max(1f, Speed),
        MoveKind.Glide => Vector2.Distance(new(from.X, from.Y), new(to.X, to.Y)) / MathF.Max(1f, Speed),
        _ => 0,
    };
}
