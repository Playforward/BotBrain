using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Orchestrates community population across matches when backed by <see cref="RosterStore"/>:
/// preserves ~65% lobby continuity between consecutive matches while cycling ~35% fresh
/// faces, keeps recurring friend cliques together on a team, chunks optional staggered
/// arrivals into natural 2–4 player bursts, and supports solo-first human seat yielding.
/// </summary>
internal sealed class PopulationDirector(RosterStore? roster)
{
    private readonly object _gate = new();
    private readonly RosterStore? _roster = roster;
    private readonly HashSet<string> _lastLobbyAccounts = new(StringComparer.Ordinal);
    private readonly HashSet<string> _coolingAccounts = new(StringComparer.Ordinal);

    public List<(SeatInfo Seat, RosterEntry? Regular)> PlanSeats(
        World world,
        IReadOnlyList<SeatInfo> offered,
        ulong drawSeed,
        bool useDirector)
    {
        if (_roster is null || !useDirector || offered.Count == 0)
            return [.. offered.Select(s => (s, (RosterEntry?)null))];

        lock (_gate)
        {
            Dictionary<int, List<SeatInfo>> byTeam = [];
            foreach (SeatInfo s in offered)
            {
                if (!byTeam.TryGetValue(s.Team, out List<SeatInfo>? list))
                    byTeam[s.Team] = list = [];
                list.Add(s);
            }

            HashSet<string> exclude = new(world.ActiveAccounts, StringComparer.Ordinal);
            foreach (string c in _coolingAccounts)
                exclude.Add(c);

            Dictionary<int, RosterEntry?> assigned = [];
            ulong seed = drawSeed;
            foreach ((_, List<SeatInfo> teamSeats) in byTeam)
            {
                seed = unchecked(seed * 6364136223846793005UL + 1UL);
                List<RosterEntry> picked = _roster.SelectRegulars(teamSeats.Count, exclude, seed, _lastLobbyAccounts);
                if (picked.Count < teamSeats.Count)
                {
                    HashSet<string> strictlyActive = new(world.ActiveAccounts, StringComparer.Ordinal);
                    foreach (RosterEntry already in picked)
                        strictlyActive.Add(already.AccountId);
                    List<RosterEntry> fill = _roster.SelectRegulars(teamSeats.Count - picked.Count, strictlyActive, seed ^ 0xF111F111UL);
                    picked.AddRange(fill);
                }

                for (int i = 0; i < teamSeats.Count; i++)
                {
                    RosterEntry? entry = i < picked.Count ? picked[i] : null;
                    assigned[teamSeats[i].Slot] = entry;
                    if (entry is not null)
                        exclude.Add(entry.AccountId);
                }
            }

            return [.. offered.Select(s => (s, assigned.GetValueOrDefault(s.Slot)))];
        }
    }

    public static List<List<(SeatInfo Seat, RosterEntry? Regular)>> ChunkForStagger(
        IReadOnlyList<(SeatInfo Seat, RosterEntry? Regular)> planned,
        int maxBurstSize = 4)
    {
        List<List<(SeatInfo Seat, RosterEntry? Regular)>> bursts = [];
        bool[] used = new bool[planned.Count];
        for (int i = 0; i < planned.Count; i++)
        {
            if (used[i])
                continue;
            List<(SeatInfo Seat, RosterEntry? Regular)> burst = [];
            if (planned[i].Regular?.CliqueId is int cid)
            {
                for (int j = i; j < planned.Count; j++)
                {
                    if (!used[j] && planned[j].Seat.Team == planned[i].Seat.Team && planned[j].Regular?.CliqueId == cid)
                    {
                        used[j] = true;
                        burst.Add(planned[j]);
                    }
                }
            }
            else
            {
                for (int j = i; j < planned.Count && burst.Count < maxBurstSize; j++)
                {
                    if (used[j] || planned[j].Regular?.CliqueId is not null)
                        continue;
                    used[j] = true;
                    burst.Add(planned[j]);
                }
            }
            if (burst.Count > 0)
                bursts.Add(burst);
        }
        return bursts;
    }

    public void OnMatchClosed(World world, ulong churnSeed)
    {
        if (_roster is null)
            return;

        lock (_gate)
        {
            _lastLobbyAccounts.Clear();
            _coolingAccounts.Clear();
            Rng rng = new(churnSeed ^ 0x2010C402UL);
            foreach (string acc in world.ActiveAccounts)
            {
                if (rng.NextFloat() < 0.65f)
                    _lastLobbyAccounts.Add(acc);
                else
                    _coolingAccounts.Add(acc);
            }
        }
    }
}
