namespace BotBrain.Core;

/// <summary>
/// What each agent sees, hears and feels of those around it (V2-B). Orchestrates the staggered perception cadence across agents: parallel read-only
/// raycasting into per-slot sighting buffers, followed by ordered track awareness,
/// personal-space sensing, and footstep hearing.
/// </summary>
internal sealed partial class PerceptionSystem(BrainParts parts) : BrainPart(parts)
{
    private const int ParallelLookMin = 8;

    private readonly List<Agent> _perceivers = [];
    private Sighting[]?[] _sightings = [];
    private int[] _sightingCounts = [];
    private Action<int>? _lookOne;

    /// <summary>Ticks between one agent's looks about.</summary>
    private static uint LookEvery(Agent a) => a.Tier == Tier.Full ? 3u : 6u;

    public void RunTick()
    {
        _perceivers.Clear();
        foreach (Agent a in _agents)
        {
            if (a.Alive && Ctx.Due(LookEvery(a), (uint)a.Slot))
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
                _sightingCounts[k] = Look(_perceivers[k], ref _sightings[k]);
        }
        else
        {
            Parallel.For(0, n, _lookOne ??= k => _sightingCounts[k] = Look(_perceivers[k], ref _sightings[k]));
        }

        for (int k = 0; k < n; k++)
        {
            Agent a = _perceivers[k];
            float beatDt = Ctx.Beat(LookEvery(a));
            Perceive(a, (_sightings[k] ?? []).AsSpan(0, _sightingCounts[k]), beatDt);
            UpdateBodySpace(a);
            HearFootsteps(a, beatDt);
        }
    }
}
