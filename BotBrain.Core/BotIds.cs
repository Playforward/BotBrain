namespace BotBrain.Core;

/// <summary>
/// The account id a bot travels under: "bot-" plus the persona seed in
/// lowercase hex. One place writes it and one parses it, so a body can
/// rebuild the exact persona the brain built for the slot —
/// <see cref="Persona.Generate"/> is deterministic from the seed, and the id
/// rides the SeatTake like any other field, so this works with an external
/// BrainHost too. The format is fixed (the string pre-dates this class);
/// changing it would leave seats in flight unparsable, not just fail a test.
/// </summary>
public static class BotIds
{
    /// <summary>The SeatTake.AccountId of a bot with this persona seed.</summary>
    public static string BotAccountId(ulong personaSeed) => $"bot-{personaSeed:x}";

    /// <summary>
    /// The persona seed behind a bot's account id, or false when the string
    /// is not one (a person's account, an older body's seat id, a future
    /// format): the caller falls back to its not-a-bot behaviour.
    /// </summary>
    public static bool TryPersonaSeed(string? accountId, out ulong personaSeed)
    {
        personaSeed = 0;
        if (accountId is null || !accountId.StartsWith("bot-", StringComparison.Ordinal))
            return false;
        return ulong.TryParse(accountId.AsSpan(4), System.Globalization.NumberStyles.HexNumber, null, out personaSeed);
    }
}
