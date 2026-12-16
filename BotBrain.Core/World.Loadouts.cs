using BotBrain.Core.Loadouts;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Custom loadouts (2026-12-11, spec 5.4): the body tells a seat's soldier as
/// its game server keeps it; the player's mind answers with what it buys,
/// wears and builds (<see cref="LoadoutMind"/>). Nothing is kept here: the
/// body owns the record (Rule 10), so each answer reasons only from the
/// manifest's rules and this one state.
/// </summary>
public sealed partial class World
{
    private readonly LoadoutRulesSpec? _loadoutRules;

    /// <summary>Whether the body declared custom loadouts.</summary>
    public bool HasLoadoutRules => _loadoutRules is not null;

    /// <summary>The answer to a seat's <see cref="LoadoutStateMessage"/>; null when the body declared no rules or the slot is not seated.</summary>
    public LoadoutUpdateMessage? OnLoadoutState(LoadoutStateMessage state)
    {
        Agent? a = state.Slot >= 0 && state.Slot < _agentBySlot.Length ? _agentBySlot[state.Slot] : null;
        if (a is null)
            return null;
        // How well this player knows the map, from the game's own count (World.Session.cs FamiliarityOf).
        if (state.MapMatches is { } maps && maps.TryGetValue(_map.Id, out int played))
        {
            a.MapMatches = Math.Max(0, played);
            a.Familiarity = FamiliarityOf(a);
            if (IndividualityOn && a.Individual)
                RecordIndividual(a, "familiarity", $"{a.Familiarity:F2}", $"{played} matches on this map");
        }
        if (_loadoutRules is not { } rules)
            return null;
        try
        {
            // A challenge grinder picks the award it works toward from the ones its soldier can still earn (World.Challenges.cs).
            if (IndividualityOn && a.Individual && a.Agenda == MatchAgenda.ChallengeGrinder && state.Challenges is { Count: > 0 } challenges)
                ChooseChallenge(a, challenges);
            bool grinding = IndividualityOn && a.Individual;
            LoadoutUpdateMessage update = LoadoutMind.Plan(rules, state, a.P, a.Team, _tuning.Loadouts,
                grinding ? a.Grind : GrindFocus.None, grinding ? a.GrindTag : null); // tonight's challenge picks the opening slot (a hint)
            Stats.LoadoutPlans++;
            Stats.LoadoutBuys += update.BuyIds.Count;
            return update;
        }
        catch (Exception e)
        {
            // A planner bug must not end the match: the body keeps the soldier's saved loadouts.
            Stats.Faults++;
            LastFault = $"loadout slot {a.Slot}: {e}";
            return null;
        }
    }
}
