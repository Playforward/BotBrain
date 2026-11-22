using BotBrain.Core;
using Xunit;

namespace BotBrain.Tests;

/// <summary>
/// The account id a bot takes a seat under (BrainServer's SeatTake): the
/// persona seed as "bot-" plus lowercase hex, written and parsed by
/// <see cref="BotIds"/> so a body can rebuild the persona from it.
/// </summary>
public class BotIdsTests
{
    [Fact]
    public void The_account_id_round_trips_the_persona_seed()
    {
        foreach (ulong seed in (ulong[])[0, 1, 0xdeadbeef, 123456789, ulong.MaxValue])
        {
            string id = BotIds.BotAccountId(seed);
            Assert.Equal($"bot-{seed:x}", id); // the format as it was written before BotIds: "bot-" + lowercase hex
            Assert.True(BotIds.TryPersonaSeed(id, out ulong parsed));
            Assert.Equal(seed, parsed);
        }
    }

    [Fact]
    public void An_account_id_that_is_not_a_bots_does_not_parse()
    {
        Assert.False(BotIds.TryPersonaSeed(null, out _));
        Assert.False(BotIds.TryPersonaSeed("", out _));
        Assert.False(BotIds.TryPersonaSeed("player-42", out _));
        Assert.False(BotIds.TryPersonaSeed("bot-", out _));          // no seed at all
        Assert.False(BotIds.TryPersonaSeed("bot-1-2", out _));       // an older body's seat id (bot-{game}-{slot})
        Assert.False(BotIds.TryPersonaSeed("bot-xyz", out _));
    }
}
