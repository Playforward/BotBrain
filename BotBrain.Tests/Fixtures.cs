using BotBrain.Core;

namespace BotBrain.Tests;

/// <summary>Shared test settings.</summary>
internal static class Fixtures
{
    /// <summary>
    /// A tuning with the individuality layers off (WO-2026-12-10), for the
    /// fixtures that pin one older mechanism (warm-up timing, lone-wolf
    /// spacing, leaders' timing) under the conditions it was pinned under —
    /// as <see cref="BrainOptions.DecisionSkill"/> off does for K3.
    /// </summary>
    public static TuningProfile WithoutIndividuality()
    {
        TuningProfile t = new();
        t.Individuality.Enabled = false;
        return t;
    }
}
