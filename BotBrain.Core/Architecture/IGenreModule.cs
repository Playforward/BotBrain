using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// One kind of game (V2-B): shooting on foot, driving, flying, or something the brain has never heard of. It says what a
/// player could do now, and moves the player's hands when that is what it does. A game may be several kinds at once: each
/// active module makes its proposals for every player, and <see cref="Arbiter"/> settles whose is done.
/// <para>A new kind needs nothing changed in the brain: write one of these, hand it over in
/// <see cref="BrainOptions.Modules"/>, and it plays its own control modes, its own goals and its own state.</para>
/// </summary>
internal interface IGenreModule
{
    string Id { get; }

    /// <summary>Whether the game is of this kind, from what it says of itself, before any goal has arrived.</summary>
    bool Matches(Manifest manifest);

    /// <summary>What this module keeps for one player, made when it is seated; read back with <see cref="WorldContext.StateOf"/>. Null for nothing.</summary>
    object? CreateAgentState(Agent a);

    /// <summary>The match's goals, all of them, whoever plays them.</summary>
    void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals);

    /// <summary>Whether it plays a kind of goal, so that the body is not told that nobody does.</summary>
    bool PlaysGoal(string wireKind) => false;

    void OnEvent(WorldContext ctx, in EventRecord ev);

    /// <summary>
    /// What this player could do now, by this module: called for each at its decisions, whoever has its hands. The scores are
    /// 0 to 1; the goal ids are the module's own. Nothing for nothing.
    /// </summary>
    void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates);

    /// <summary>Whether it moves the hands in this control mode of the game's.</summary>
    bool OwnsControlMode(byte modeId, in ControlContract contract);

    /// <summary>Its players' hands cannot wait for a reduced step (a jump is a matter of one frame).</summary>
    bool EveryTick => false;

    /// <summary>What a player is doing, in a few words, for the recording and the live viewer; null for nothing to say.</summary>
    string? Says(WorldContext ctx, Agent a) => null;

    /// <summary>
    /// Does what was settled on for one step (<see cref="WorldContext.StepS"/> long): fills in the sticks and buttons, and
    /// gives any command to <see cref="WorldContext.Out"/>. <paramref name="winner"/> is its own proposal; a default one when
    /// it has the hands and proposed nothing.
    /// </summary>
    void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act);

    // ---- What its side wants (V2-J, Mind/TeamPlanner.cs): all optional, once a second ----

    /// <summary>Adds what a side wants people at now. Nothing for a kind of game that has nothing to share out.</summary>
    void UpdateTeamPlan(WorldContext ctx, byte team, List<TeamObjectiveSlot> slots) { }

    /// <summary>
    /// How a player suits each of the slots this module just gave for its side, in the same order. Everybody suits everything by how near
    /// it is, unless a module knows better.
    /// </summary>
    void FitTeamSlots(WorldContext ctx, Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits)
    {
        for (int i = 0; i < slots.Length; i++)
            fits[i] = new TeamFit(1f, Vector2.Distance(ctx.PositionOf(a.EntityIndex), new Vector2(slots[i].Anchor.X, slots[i].Anchor.Y)));
    }

    /// <summary>Whether squads are sent as one here, each member then heeding it or not; otherwise it is friends together and the rest one by one.</summary>
    bool TeamsBySquad(WorldContext ctx) => false;

    /// <summary>Which slot a player is at or on its way to, whoever sent it; null when the module cannot say.</summary>
    int? TeamGoalOf(WorldContext ctx, Agent a) => null;

    /// <summary>Which slot a leader's order that this player heeds is about; null for no order.</summary>
    int? TeamOrderOf(WorldContext ctx, Agent a) => null;
}

/// <summary>How pressing a proposal is; a higher one goes before any score of a lower.</summary>
internal static class PriorityTiers
{
    public const byte Normal = 0, Urgent = 1, Survival = 2;
}

/// <summary>Something a player could do now.</summary>
/// <param name="GoalId">The module's own number for it.</param>
/// <param name="Score">How much it is worth, 0 to 1.</param>
/// <param name="PriorityTier">One of <see cref="PriorityTiers"/>.</param>
/// <param name="OverrideControlMode">It is to be done even though another module has the player's hands (a driver getting out).</param>
internal readonly record struct Candidate(string ModuleId, int GoalId, float Score, byte PriorityTier = PriorityTiers.Normal, bool OverrideControlMode = false);

/// <summary>The proposals for one player at one decision. Full, it lets the rest go.</summary>
internal struct CandidateBuffer(Candidate[] room)
{
    public int Count { get; private set; }

    public void Add(in Candidate c)
    {
        if (Count < room.Length)
            room[Count++] = c;
    }

    public readonly ReadOnlySpan<Candidate> All => room.AsSpan(0, Count);
}

/// <summary>Whose proposal is done, when several kinds of game are played at once.</summary>
internal static class Arbiter
{
    /// <summary>[guess] What a proposal gains by being the one already under way, so that two near alike do not take turns.</summary>
    public const float Stay = 0.12f;

    /// <summary>
    /// The one to do: of those by the module that has the player's hands, and those that ask to be done all the same, the most
    /// pressing, then the best. Default when there is none.
    /// </summary>
    public static Candidate Pick(ReadOnlySpan<Candidate> all, string owner, in Candidate underWay)
    {
        Candidate best = default;
        float bestScore = float.NegativeInfinity;
        foreach (ref readonly Candidate c in all)
        {
            if (c.ModuleId != owner && !c.OverrideControlMode)
                continue;
            float score = c.Score + (c.ModuleId == underWay.ModuleId && c.GoalId == underWay.GoalId ? Stay : 0f);
            if (best.ModuleId is not null && (c.PriorityTier < best.PriorityTier || c.PriorityTier == best.PriorityTier && score <= bestScore))
                continue;
            best = c;
            bestScore = score;
        }
        return best;
    }
}
