namespace BotBrain.Core;

/// <summary>
/// Orchestrates the staggered perception cadence across agents: parallel read-only
/// raycasting into per-slot sighting buffers, followed by ordered track awareness,
/// personal-space sensing, and footstep hearing.
/// </summary>
internal sealed class PerceptionSystem
{
    private const int ParallelLookMin = 8;

    private readonly List<Agent> _perceivers = [];
    private World.Sighting[]?[] _sightings = [];
    private int[] _sightingCounts = [];

    /// <summary>Ticks between one agent's looks about.</summary>
    private static uint LookEvery(Agent a) => a.Tier == Tier.Full ? 3u : 6u;

    public void RunTick(World world, IReadOnlyList<Agent> agents)
    {
        _perceivers.Clear();
        for (int i = 0; i < agents.Count; i++)
        {
            Agent a = agents[i];
            if (a.Alive && world.Due(LookEvery(a), (uint)a.Slot))
                _perceivers.Add(a);
        }

        int n = _perceivers.Count;
        if (n == 0)
            return;
        if (_sightings.Length < n)
        {
            Array.Resize(ref _sightings, Math.Max(n, _sightings.Length * 2));
            Array.Resize(ref _sightingCounts, _sightings.Length);
        }
        if (n < ParallelLookMin)
        {
            for (int k = 0; k < n; k++)
                _sightingCounts[k] = world.Look(_perceivers[k], ref _sightings[k]);
        }
        else
        {
            Parallel.For(0, n, k => _sightingCounts[k] = world.Look(_perceivers[k], ref _sightings[k]));
        }

        for (int k = 0; k < n; k++)
        {
            Agent a = _perceivers[k];
            float beatDt = world.Beat(LookEvery(a));
            world.Perceive(a, (_sightings[k] ?? []).AsSpan(0, _sightingCounts[k]), beatDt);
            world.UpdateBodySpace(a);
            world.HearFootsteps(a, beatDt);
        }
    }
}
