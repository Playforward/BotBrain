namespace BotBrain.Core;

/// <summary>
/// How fast a game is played (2026-12-23). The brain's distances for being careful, its walking pace and its hands
/// were set on big maps with long sight lines; on a small, quick one an enemy is always "near", so nobody ever
/// sprints. The defaults are those older numbers and play exactly as before; a quick game sets its own through the
/// tuning file's "titles". All [guess].
/// </summary>
public sealed class PaceTuning
{
    /// <summary>
    /// The size, metres across, from which a map is full-sized (WorldContext.Rulers.cs): on a smaller one the distances that
    /// are about the map shrink with it. 0: never. The smallest level those distances were set on is 237 m across.
    /// </summary>
    public float MapReferenceM { get; set; } = 230f;

    /// <summary>With an enemy believed within the first, or met by the team within the second, metres, a traveller does not sprint.</summary>
    [ScalesWith(Ruler.Map)]
    public float CarefulEnemyM { get; set; } = 45f;
    [ScalesWith(Ruler.Map)]
    public float CarefulContactM { get; set; } = 30f;
    /// <summary>Nor while suppressed by more than this.</summary>
    public float CarefulSuppression { get; set; }
    /// <summary>The last stretch to where an enemy is expected is not sprinted, metres.</summary>
    [ScalesWith(Ruler.Map)]
    public float CloseInM { get; set; } = 30f;
    /// <summary>The slowest a player's own pace gets on its own legs, a share of a full stick.</summary>
    public float OwnPaceMin { get; set; } = 0.5f;
    /// <summary>Scales how long a sprint lasts and the jog after it, and how often a slow walker passes one up.</summary>
    public float SprintLength { get; set; } = 1f;
    public float SprintRest { get; set; } = 1f;
    public float SprintPassUp { get; set; } = 1f;
    /// <summary>The slowest a player takes a blind corner, a share of a full stick.</summary>
    public float CornerMin { get; set; } = 0.4f;
    /// <summary>Whether a blind corner is run round, unless the team met someone behind it moments ago; and whether a sprinter keeps the eyes on the way (a game that only sprints forward stops the sprint of one who looks aside).</summary>
    public bool RunCorners { get; set; }
    public bool EyesAhead { get; set; }
    /// <summary>Out of a fight a magazine is topped up at this share of it at the earliest; 0: by the player's own count of rounds alone.</summary>
    public float TopUpShare { get; set; }
    /// <summary>Scales the moment stood still after a spawn and after a kill.</summary>
    public float Beats { get; set; } = 1f;
    /// <summary>Scales how likely a traveller is to stop and look about.</summary>
    public float Stops { get; set; } = 1f;
    /// <summary>The least stick in a fight, and the least habit of strafing in one.</summary>
    public float FightPaceMin { get; set; } = 0.45f;
    public float StrafeMin { get; set; }
    /// <summary>How long the feet hold still after losing sight of an enemy is up to the player; above this aggression they go after them.</summary>
    public float ChaseFrom { get; set; } = 0.55f;
    /// <summary>Scales the time to make someone out, and the time the hands take to come onto them.</summary>
    public float Reaction { get; set; } = 1f;
    public float AimTime { get; set; } = 1f;
    /// <summary>Scales how near the aim has to be before the trigger is pulled: over 1, fire is opened on the way onto them.</summary>
    public float TriggerEase { get; set; } = 1f;
    /// <summary>Scales how readily a player heads for its squad's or a friend's place when roaming.</summary>
    public float Herd { get; set; } = 1f;
    /// <summary>Roaming by its own choice, it passes over a place a teammate is already heading to within this, metres; 0: does not look.</summary>
    [ScalesWith(Ruler.Map)]
    public float SpreadM { get; set; }
    /// <summary>With a teammate already after the same spot (within SpreadM) it comes at it from the side; and from how far off a side way is worth it, metres.</summary>
    public bool FlankShared { get; set; }
    [ScalesWith(Ruler.Map)]
    public float FlankFromM { get; set; } = 25f;
    /// <summary>Scales the room kept from a teammate going the same way.</summary>
    public float Room { get; set; } = 1f;
    /// <summary>Coming up behind a teammate going the same way it goes round them at its own speed, not jogging behind.</summary>
    public bool Overtakes { get; set; }
    /// <summary>About how often a sprinter jumps on open floor, seconds, and a dancer in a fight; 0: never on the run, and the older rare hop in a fight.</summary>
    public float RunHopS { get; set; }
    public float FightHopS { get; set; }
}
