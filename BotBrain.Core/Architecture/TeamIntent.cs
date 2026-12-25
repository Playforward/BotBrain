using System.Numerics;

namespace BotBrain.Core;

/// <summary>Something a side wants people at now, as the kind of game sees it (V2-J): an objective, a lane, a switch, the car in front.</summary>
/// <param name="GoalId">The module's own number for it.</param>
/// <param name="Anchor">Where it is.</param>
/// <param name="Priority">How much it matters beside the others; with no number asked for, people are shared out by it.</param>
/// <param name="DesiredCount">How many it takes; 0 for a share by priority.</param>
/// <param name="Urgent">It cannot wait: people leave other things for it.</param>
public readonly record struct TeamObjectiveSlot(int GoalId, Vector3 Anchor, float Priority, int DesiredCount, bool Urgent);

/// <summary>What a side has asked of one player, once that player has taken it in.</summary>
/// <param name="IssuedAt">When it was asked, in match seconds; a new number is a new request.</param>
/// <param name="IsFormalOrder">A leader's order it heeds, rather than the side's own sharing out.</param>
public readonly record struct TeamAssignment(int GoalId, Vector3 SectorAnchor, TeamRoleHint RoleHint, double IssuedAt, bool IsFormalOrder);

/// <summary>What it is wanted there for. A hint: what a player makes of it is its own.</summary>
public enum TeamRoleHint : byte { Any = 0, Attack = 1, Defend = 2, Support = 3, Flank = 4, Distract = 5 }

/// <summary>How one player suits one slot, by the kind of game.</summary>
/// <param name="Weight">0 for none of its business; 1 for as good as anybody.</param>
/// <param name="DistanceM">How far it has to go.</param>
/// <param name="Hint">What it would do there.</param>
/// <param name="Pinned">It is in the middle of it: not to be called away.</param>
internal readonly record struct TeamFit(float Weight, float DistanceM, TeamRoleHint Hint = TeamRoleHint.Any, bool Pinned = false);

/// <summary>Who shares a side's players out over what it wants done (Mind/TeamPlanner.cs).</summary>
internal interface ITeamCoordinator
{
    /// <summary>Once a second: what each side wants, and who goes.</summary>
    void Update();

    /// <summary>What a player's side has asked of it, as far as it has taken it in; null for nothing, or when it does as it likes.</summary>
    TeamAssignment? AssignmentOf(Agent a);
}
