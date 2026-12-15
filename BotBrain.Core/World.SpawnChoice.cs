using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Where to spawn (a <c>spawn_point</c> CHOICE, agreed 2026-12-10). People
/// mostly took the spawn the game offered first; one who kept getting killed
/// on or right after a drop moved to another spawn, and a stubborn few kept
/// coming back to the same one. So: the body's default is liked, and a spawn
/// where this bot died soon after spawning, twice or more lately, is avoided,
/// by persona. A body that offers no such choice never reaches this.
/// </summary>
public sealed partial class World
{
    /// <summary>A death this soon after spawning counts against the spawn, seconds; deaths older than the second are forgotten [guess, both].</summary>
    private const float SpawnDeathSoonS = 15f, SpawnDeathMemoryS = 240f;
    /// <summary>A death counts against a spawn option within this of where the bot spawned, metres [guess].</summary>
    private const float SpawnDeathNearM = 30f;

    /// <summary>The bot is up (World.cs Ingest): where it spawned, for the next death.</summary>
    private void NoteSpawn(Agent a)
    {
        if (a.EntityIndex < 0)
            return;
        a.SpawnPoint = PositionOf(a.EntityIndex);
        a.HasSpawnPoint = true;
    }

    /// <summary>The bot died (World.cs Ingest): a quick death counts against where it spawned.</summary>
    private void NoteSpawnDeath(Agent a)
    {
        a.SpawnDeaths.RemoveAll(d => _now - d.When > SpawnDeathMemoryS);
        if (a.HasSpawnPoint && _now - a.SpawnedAt < SpawnDeathSoonS)
            a.SpawnDeaths.Add((a.SpawnPoint, _now));
        a.HasSpawnPoint = false;
    }

    /// <summary>Whether this persona keeps going back to a spawn that keeps killing it [guess: about one in four].</summary>
    private static bool StubbornSpawner(Persona p) =>
        PersonaHash.Unit(p.Seed, "spawn_stubborn") < Math.Clamp(0.2f + 0.1f * p.Grudge - 0.08f * p.Discipline, 0.05f, 0.45f);

    /// <summary>Picks a spawn point: the offered default unless it has been a death trap lately.</summary>
    private ChoiceReply? OnSpawnChoice(ChoiceMessage choice)
    {
        Agent? a = choice.Slot >= 0 && choice.Slot < _agentBySlot.Length ? _agentBySlot[choice.Slot] : null;
        if (a is null || choice.Options.Count == 0)
            return null;
        a.SpawnDeaths.RemoveAll(d => _now - d.When > SpawnDeathMemoryS);
        bool stubborn = StubbornSpawner(a.P);
        int first = choice.Current >= 0 && choice.Current < choice.Options.Count ? choice.Current : 0;
        Span<float> weights = choice.Options.Count <= 32 ? stackalloc float[choice.Options.Count] : new float[choice.Options.Count];
        float total = 0;
        for (int i = 0; i < choice.Options.Count; i++)
        {
            float w = i == first ? 3f : 1f; // most take what the game offers
            if (choice.Options[i].Position is { Length: >= 2 } p)
            {
                Vector2 at = new(p[0], p[1]);
                int deaths = 0;
                foreach ((Vector2 spawn, double _) in a.SpawnDeaths)
                    if (Vector2.DistanceSquared(spawn, at) < SpawnDeathNearM * SpawnDeathNearM)
                        deaths++;
                if (deaths >= 2 && !stubborn)
                    w *= MathF.Pow(0.08f, deaths - 1); // most adapt: about four in five move [guess]
            }
            total += weights[i] = w;
        }
        float roll = HabitFloat(a) * total;
        int pick = choice.Options.Count - 1;
        for (int i = 0; i < choice.Options.Count; i++)
        {
            roll -= weights[i];
            if (roll < 0)
            {
                pick = i;
                break;
            }
        }
        Stats.SpawnChoices++;
        if (pick != first)
            Stats.SpawnMoves++;
        return new ChoiceReply { Slot = choice.Slot, Kind = choice.Kind, Option = pick };
    }
}
