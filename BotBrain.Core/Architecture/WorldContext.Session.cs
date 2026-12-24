using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal bool IndividualityOn => Tuning.Individuality.Enabled;
    internal SessionTuning SessionT => Tuning.Individuality.Session;

    /// <summary>The individuality layers' own draws: keyed by the persona, the world's seed and a per-bot counter.</summary>
    internal float IndivFloat(Agent a) =>
        PersonaHash.Unit(a.P.Seed ^ (Options.Seed * 0x2545F4914F6CDD1DUL), "individuality", a.Draws.Individuality++);

    internal float IndivRange(Agent a, float low, float high) => low + (high - low) * IndivFloat(a);
}
