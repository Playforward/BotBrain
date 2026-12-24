namespace BotBrain.Core;

/// <summary>
/// What a player is like, beyond the temperament and habits of the
/// <see cref="Persona"/>: ten traits, each 0 to 1, that the plans
/// (ShooterModule.Plans.cs) and the fights (ShooterModule.FightStyles.cs) read.
/// <para>The older traits are bell curves, so most players sit in the middle of
/// most of them. These are drawn the other way: the ends are more common than
/// the middle, so nearly everyone is far out on two or three. Each leans a
/// little on the temperament, and is its own draw otherwise. All [guess].</para>
/// </summary>
public readonly record struct Character(
    float Restless, float Stubborn, float Loyal, float Greedy, float Spiteful,
    float Nosy, float Dutiful, float Footwork, float Closeness, float Sly)
{
    /// <summary>What its <see cref="PlayerProfile"/> comes to; without one, drawn trait by trait from the persona's own keyed hash. The same player always has the same character.</summary>
    public static Character Of(Persona p) => p.Profile is { } profile ? profile.Character : new(
        Draw(p, "char_restless", -0.10f * p.Patience + 0.05f * p.Boldness),
        Draw(p, "char_stubborn", 0.06f * p.Discipline),
        Draw(p, "char_loyal", 0.4f * (p.Obedience - 0.65f)),
        Draw(p, "char_greedy", 0.4f * (p.Aggression - 0.55f)),
        Draw(p, "char_spiteful", 0.2f * (p.Grudge - 0.5f) - 0.06f * p.Composure),
        Draw(p, "char_nosy", 0.10f * p.Curiosity),
        Draw(p, "char_dutiful", 0.5f * (p.Obedience - 0.65f)),
        Draw(p, "char_footwork", 0.2f * (p.StrafeHabit - 0.65f) + 0.05f * p.Skill),
        Draw(p, "char_closeness", 0.12f * p.Boldness),
        Draw(p, "char_sly", 0.08f * p.Patience + 0.05f * p.Skill));

    private static float Draw(Persona p, string name, float lean)
    {
        float u = PersonaHash.Float(p.Seed, name, -1f, 1f);
        return Math.Clamp(0.5f + 0.5f * MathF.Sign(u) * MathF.Pow(MathF.Abs(u), 0.6f) + lean, 0f, 1f);
    }
}
