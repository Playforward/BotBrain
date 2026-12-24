using BotBrain.Core;

namespace BotBrain.Tests;

/// <summary>What a structure is worth and who goes for it (ShooterModule.Structures.cs, 2026-12-03).</summary>
public sealed class StructureTests
{
    /// <summary>The scouts are 15-20% of bots ("roughly 15-20%", 2026-12-03).</summary>
    [Fact]
    public void About_a_sixth_of_bots_are_scouts()
    {
        int scouts = 0, n = 4000;
        for (int i = 0; i < n; i++)
            if (ShooterModule.IsScout(Persona.Generate(0xC0FFEEUL + (ulong)i * 7919UL)))
                scouts++;
        Assert.InRange(scouts / (float)n, 0.15f, 0.20f);
    }

    /// <summary>A structure with no value sent weighs as before; the most valuable counts most.</summary>
    [Fact]
    public void Value_weighs_a_structure_and_none_sent_is_neutral()
    {
        Assert.Equal(1f, ShooterModule.ValueWeight(0.5f), 3);
        Assert.True(ShooterModule.ValueWeight(1f) > ShooterModule.ValueWeight(0.9f));
        Assert.True(ShooterModule.ValueWeight(0.3f) < 1f);
    }
}
