using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// What the brain's own kinds of game share: the parts of the brain they may ask, and the hands. Of a player's mind they see
/// <see cref="MindFrame"/>, <see cref="PlayerHands"/> and <see cref="IPlayerMind"/>, and nothing else.
/// </summary>
internal abstract class GenreModule(BrainParts parts) : BrainPart(parts), IGenreModule
{
    /// <summary>To tell it things, not to read it.</summary>
    internal new IPlayerMind Mind => base.Mind;

    public abstract string Id { get; }
    public abstract bool Matches(Manifest manifest);
    public object? CreateAgentState(Agent a) => null; // theirs is on the agent (AgentComponents.cs)
    public abstract void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals);
    public abstract void OnEvent(WorldContext ctx, in EventRecord ev);
    public abstract void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates);
    public abstract bool OwnsControlMode(byte modeId, in ControlContract contract);
    public abstract void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act);
    public virtual void UpdateTeamPlan(WorldContext ctx, byte team, List<TeamObjectiveSlot> slots) { }
    public virtual void FitTeamSlots(WorldContext ctx, Agent a, ReadOnlySpan<TeamObjectiveSlot> slots, Span<TeamFit> fits) { }
    public virtual bool TeamsBySquad(WorldContext ctx) => false;
    public virtual int? TeamGoalOf(WorldContext ctx, Agent a) => null;
    public virtual int? TeamOrderOf(WorldContext ctx, Agent a) => null;

    /// <summary>
    /// Turns what the agent means to do (<see cref="Agent.Intent"/>) into sticks and buttons, and sends what it asked of the
    /// game with it: its gear and its seat, whichever module it was that asked.
    /// </summary>
    private protected void MoveHands(Agent a, ref ActRecord act)
    {
        ActionBits bits = new(Ctx.BitFire, Vehicles.GunBitFire, Ctx.BitSprint, Ctx.BitReload, Ctx.BitInteract, Ctx.BitUseItem,
            Ctx.BitAim, Ctx.BitCrouch, Ctx.BitProne, Ctx.BitJump, Ctx.BitMelee, Ctx.BitSwapWeapon, Ctx.BitVault, Ctx.BitClimb, Vehicles.WheelBitsNow.Fire, Vehicles.FlyBits.Fire);
        TickPart was = Stats.Turn(TickPart.Motor);
        Ctx.Motor.Step(a, ref _entities[a.EntityIndex], Ctx.StepS, _now, _tick, ref act, Vehicles.LookOf(a), bits);
        Stats.Turn(was);
        ShooterModule.EmitGear(a, Ctx.Out);
        VehicleRacingModule.EmitSeat(a, Ctx.Out);
    }
}
