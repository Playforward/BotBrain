namespace BotBrain.Core;

/// <summary>
/// How a player's eyes and hands work, whatever it wants (V2-B): the other half of what a module reads of a player, beside
/// <see cref="MindFrame"/>. A view, as that is.
/// </summary>
internal readonly struct PlayerHands(Agent a)
{
    private readonly Agent _a = a;
    private readonly Persona _p = a.P;

    /// <summary>From something showing to the first move, s.</summary>
    public float ReactionS => _p.Reaction;
    /// <summary>How long its aim takes to come on, s (the time constant of it).</summary>
    public float AimTimeS => _p.AimTimeConstant;
    /// <summary>How fast it turns, as a share of the fastest the game allows: its sensitivity.</summary>
    public float TurnScale => _p.Sensitivity;
    /// <summary>How far a flick runs past, against a usual hand's.</summary>
    public float OvershootScale => 1f;
    public float BurstDiscipline => _p.BurstDiscipline;
    /// <summary>How it holds the pad tonight.</summary>
    public AimHandStyle AimHandStyle => _a.Tonight.Hand;
    /// <summary>How far off it makes a person out, m.</summary>
    public float SpotDistanceM => _p.SpotDistance;
    public float FovHalfAngleRad => _p.FovHalfAngle;
    /// <summary>Where its aim sits off the middle of the target, by habit.</summary>
    public float AimBias => _p.AimBias;
    /// <summary>How still it holds on a target, against a usual hand's.</summary>
    public float SteadyBias => 0f;
    /// <summary>How well it leads a moving target, against a usual hand's.</summary>
    public float LeadSkill => 0f;

    /// <summary>Error in judging how far to turn, as a fraction of the turn.</summary>
    public float AimNoise => _p.AimNoise;
    /// <summary>
    /// The habitual height of the crosshair outside a
    /// fight, radians above level (negative: carried a little low, watching
    /// the ground ahead), −2.5° to +0.5°. [guess] No human reference yet.
    /// </summary>
    public float EyeLine => _p.EyeLine;
    /// <summary>
    /// Amplitude of its heading wobble while traveling, rad per √second —
    /// heavy-tailed, so a few bots weave and most barely drift.
    /// </summary>
    public float HeadingNoise => _p.HeadingNoise;
    /// <summary>
    /// When the objective it plays is lost (or won), the chance it goes to
    /// the team's other objective of the same kind rather than simply the
    /// nearest objective there is to play (ShooterModule.Objectives.cs).
    /// </summary>
    public float Rotate => _p.Rotate;
    /// <summary>
    /// Its own walking pace, a multiplier on the body's speeds: drawn
    /// lognormal (σ 0.16 around 1.0, clamped 0.76 to 1.02 — widened
    /// 2026-11-18 from σ 0.13 clamped 0.8–1.0; the research's 2:1
    /// is compressed by the body's binary walk/sprint), fixed for the bot.
    /// </summary>
    public float SpeedMult => _p.SpeedMult;
    /// <summary>How quickly the thumb reaches where it is going, rad/s.</summary>
    public float ThumbSpeed => _p.ThumbSpeed;
    /// <summary>Thumb unsteadiness, in stick units.</summary>
    public float Tremor => _p.Tremor;
    /// <summary>
    /// The trigger is pulled once the crosshair is this close, radians, even
    /// if the target is smaller than that: people do not wait for a perfect
    /// line-up on someone far away.
    /// </summary>
    public float TriggerFloor => _p.TriggerFloor;
    /// <summary>How far off target the crosshair may be when the trigger is pulled; 1 is on the body.</summary>
    public float TriggerSlop => _p.TriggerSlop;
}
