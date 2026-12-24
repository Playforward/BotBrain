namespace BotBrain.Core;

/// <summary>
/// Up and down (WorldContext.Height.cs): two places over each other are not one place, and somebody in the air is led as well
/// as somebody running. All [guess].
/// </summary>
public sealed class HeightTuning
{
    /// <summary>Off: places are told apart from above only, as before 2026-12-23.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>A floor's height, metres: closer than this, two reports are of one floor.</summary>
    public float StoreyM { get; set; } = 3f;
    /// <summary>Rising ground: this much height a metre across is a slope one walks, not another floor.</summary>
    public float SlopeShare { get; set; } = 0.5f;
    /// <summary>What a metre of height beyond the slope counts for as metres to go: stairs are never where one wants them.</summary>
    public float ClimbCounts { get; set; } = 3f;
    /// <summary>Closer under (or over) an enemy than this angle, degrees from the level, nobody walks nearer: they would only crane.</summary>
    public float SteepestDeg { get; set; } = 50f;
}
