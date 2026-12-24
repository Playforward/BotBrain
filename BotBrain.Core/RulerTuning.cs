namespace BotBrain.Core;

/// <summary>
/// What the brain's distances and times were set against (WorldContext.Rulers.cs). Each is measured in the match at hand and
/// a number set for the reference shrinks with it, never grows: a game at or over every reference plays exactly by the
/// numbers in the code. 0 turns a ruler off. The map's own reference is <see cref="PaceTuning.MapReferenceM"/>.
/// All [guess] but for what they were read from.
/// </summary>
public sealed class RulerTuning
{
    /// <summary>How far the everyday rifle reaches, metres: the fighting distances were set with one good to 80 m.</summary>
    public float RifleReferenceM { get; set; } = 80f;
    /// <summary>
    /// How long people live, seconds alive for each death. Set under the shortest of 34 recorded big matches (69 s):
    /// moods, grudges and habits were made for lives like those.
    /// </summary>
    public float LifeReferenceS { get; set; } = 60f;
    /// <summary>How long a match lasts, seconds, where the game says how much is left.</summary>
    public float MatchReferenceS { get; set; } = 1200f;
    /// <summary>How many play on a side: head counts were set with 32 or more.</summary>
    public float SideReference { get; set; } = 32f;
    /// <summary>Whether distances in this file shrink too. One a game sets for itself under "titles" stays as written.</summary>
    public bool Settings { get; set; } = true;
    /// <summary>
    /// No shot from the feet at someone further off than this many times what the held gun is good for, unless fired
    /// on: by default (0) only the player's own patience says when it is too far, whatever it carries.
    /// </summary>
    public float FireReach { get; set; }
}

/// <summary>What a number in the settings is a share of (WorldContext.Rulers.cs).</summary>
internal enum Ruler : byte { Map, Gun, Match }

/// <summary>Marks a setting that shrinks with its ruler unless the game sets it for itself.</summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class ScalesWithAttribute(Ruler ruler) : Attribute
{
    public Ruler Ruler { get; } = ruler;
}
