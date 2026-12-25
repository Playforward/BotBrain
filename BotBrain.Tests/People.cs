using BotBrain.Core;

namespace BotBrain.Tests;

/// <summary>Players of a kind, by the numbers a kind of game reads of them (<see cref="MindFrame"/>): the same seeds are the same people in every game.</summary>
internal static class People
{
    private static readonly Lazy<(ulong Seed, Agent Agent)[]> Crowd = new(() =>
    {
        ArchetypeTuning mix = new TuningProfile().Archetypes;
        return [.. Enumerable.Range(1, 6000).Select(i => (ulong)i * 104729UL).Select(seed =>
        {
            Persona persona = Persona.Generate(seed, mix, true);
            return (seed, new Agent(0, 0, persona) { Char = persona.Profile!.Character }); // as it is when it is seated
        })];
    });

    public delegate bool Kind(in MindFrame mind);

    /// <summary>The first so many of a kind, always the same.</summary>
    public static ulong[] Like(Kind kind, int count)
    {
        ulong[] found = [.. Crowd.Value.Where(p => kind(new MindFrame(p.Agent))).Take(count).Select(p => p.Seed)];
        Assert.True(found.Length == count, $"only {found.Length} of {count} such people in {Crowd.Value.Length}");
        return found;
    }
}
