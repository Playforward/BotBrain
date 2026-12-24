namespace BotBrain.Core;

/// <summary>
/// What a player is there for (V2-C): the eight motives of <see cref="MatchMotivation"/>, by who it is. The same for every kind of
/// game; what a kind of game makes of a motive is its own (<see cref="JobLean"/>). MindSystem.Agendas.cs draws from these.
/// </summary>
internal static class AgendaSystem
{
    public const int Motives = 8;

    /// <summary>The name a motive has among the fourteen that recordings, reports and base weights go by.</summary>
    public static MatchAgenda AgendaOf(MatchMotivation m) => m switch
    {
        MatchMotivation.TopScorer => MatchAgenda.TopScorer,
        MatchMotivation.ChallengeGrinder => MatchAgenda.ChallengeGrinder,
        MatchMotivation.GrudgeHunter => MatchAgenda.GrudgeHunter,
        MatchMotivation.StatProtector => MatchAgenda.StatProtector,
        MatchMotivation.LostNewbie => MatchAgenda.LostNewbie,
        MatchMotivation.Sidekick => MatchAgenda.Sidekick,
        MatchMotivation.JustVibing => MatchAgenda.JustVibing,
        _ => MatchAgenda.PlayToWin,
    };

    /// <summary>The motive that is one of the fourteen; null for a job of the shooter's.</summary>
    public static MatchMotivation? MotiveOf(MatchAgenda agenda) => agenda switch
    {
        MatchAgenda.PlayToWin => MatchMotivation.PlayToWin,
        MatchAgenda.TopScorer => MatchMotivation.TopScorer,
        MatchAgenda.ChallengeGrinder => MatchMotivation.ChallengeGrinder,
        MatchAgenda.GrudgeHunter => MatchMotivation.GrudgeHunter,
        MatchAgenda.StatProtector => MatchMotivation.StatProtector,
        MatchAgenda.LostNewbie => MatchMotivation.LostNewbie,
        MatchAgenda.Sidekick => MatchMotivation.Sidekick,
        MatchAgenda.JustVibing => MatchMotivation.JustVibing,
        _ => null,
    };

    /// <summary>
    /// How much each motive is this player's, before tonight and the lobby. By its twelve traits; the kind of player it is only tips
    /// it. About 1 for a middling player, times the base share. All [guess].
    /// </summary>
    /// <param name="familiarity">How well it knows the map, 0 to 1.</param>
    public static void Weigh(PlayerProfile p, PlayArchetype archetype, CastKind cast, float familiarity, bool loneWolf, bool partied, ReadOnlySpan<float> shares, Span<float> w)
    {
        for (int i = 0; i < Motives; i++)
        {
            int at = (int)AgendaOf((MatchMotivation)i);
            w[i] = at < shares.Length ? MathF.Max(0f, shares[at]) : 0f;
        }
        w[(int)MatchMotivation.PlayToWin] *= 1.3f * (0.5f + 0.6f * p.Teamplay + 0.4f * p.Discipline) * (archetype is PlayArchetype.Breacher or PlayArchetype.Medic ? 1.3f : 1f);
        w[(int)MatchMotivation.TopScorer] *= 0.2f + 0.8f * p.Aggression + 0.8f * (1f - p.Teamplay);
        w[(int)MatchMotivation.ChallengeGrinder] *= 0.85f * (0.5f + 0.6f * p.Stubbornness + 0.4f * p.Patience) * (archetype is PlayArchetype.Gearhead or PlayArchetype.Medic ? 1.5f : 1f);
        w[(int)MatchMotivation.GrudgeHunter] *= 1.1f * (0.3f + 1.6f * p.Spite + 0.6f * p.Volatility);
        w[(int)MatchMotivation.StatProtector] *= (0.4f + 0.8f * (1f - p.Aggression) + 0.4f * p.Patience)
            * cast switch { CastKind.StatPadder => 5f, CastKind.Holder => 1.5f, CastKind.Rusher => 0.15f, _ => 0.8f };
        w[(int)MatchMotivation.LostNewbie] *= (p.Skill < -0.6f ? 2.6f : p.Skill < 0f ? 0.85f : 0.13f) * (familiarity < 0.3f ? 2f : familiarity > 0.6f ? 0.2f : 1f);
        w[(int)MatchMotivation.Sidekick] *= loneWolf ? 0f : 0.85f * (0.2f + 1.6f * p.Teamplay) * (partied ? 1.6f : 1f);
        w[(int)MatchMotivation.JustVibing] *= 1.15f * (0.4f + 0.7f * p.Curiosity + 0.5f * (1f - p.Discipline)) * (archetype is PlayArchetype.Casual or PlayArchetype.Wildcard ? 2.2f : 1f);
    }
}
