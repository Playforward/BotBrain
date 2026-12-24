namespace BotBrain.Core;

/// <summary>
/// A match won by a score (ShooterModule.Race.cs): what the clock and the scoreboard do to a side. All [guess].
/// Only a body that sends a <c>score_race</c> objective is played this way, so the defaults are on.
/// </summary>
public sealed class RaceTuning
{
    public bool Enabled { get; set; } = true;
    /// <summary>How much of the match must be played (score or clock, whichever is further) before the scoreboard changes how anyone plays.</summary>
    public float PostureFrom { get; set; } = 0.35f;
    /// <summary>And before a side far behind may fall apart (MindSystem.Agendas.cs), in place of AgendaTuning.CollapseAfterS.</summary>
    public float CollapseFrom { get; set; } = 0.6f;
    /// <summary>A lead or a gap of this share of the winning score is a lead or a gap.</summary>
    public float Margin { get; set; } = 0.08f;
    /// <summary>The winning score taken when the body does not know one.</summary>
    public float AssumedTarget { get; set; } = 50f;
    /// <summary>How much more than in other matches it wants to go after an enemy it lost sight of: a fight broken off is a kill not made.</summary>
    public float Chase { get; set; } = 2f;
    /// <summary>How long an enemy it hit stays worth running after, seconds, and how much more than another it lost sight of.</summary>
    public float WoundedS { get; set; } = 7f;
    public float WoundedChase { get; set; } = 1.8f;
    /// <summary>How far round its middle the players who hold an area move about, metres on a full-sized map.</summary>
    public float AreaM { get; set; } = 45f;
}

/// <summary>Things carried on foot (ShooterModule.HandCarry.cs): how many of a side do what about one. All [guess].</summary>
public sealed class HandCarryTuning
{
    public bool Enabled { get; set; } = true;
    /// <summary>Shares of a side that go for a loose one, go with a teammate who has it, and go after an enemy who has it; never fewer than one.</summary>
    public float FetchShare { get; set; } = 0.5f;
    public float EscortShare { get; set; } = 0.34f;
    public float ChaseShare { get; set; } = 0.67f;
    /// <summary>A carrier stops to fight only an enemy this near, metres.</summary>
    public float CarrierFightsM { get; set; } = 9f;
}
