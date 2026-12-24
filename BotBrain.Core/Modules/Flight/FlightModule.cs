using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Flying: where to go in the air and how to fight there. Who gets in and why is as with every vehicle
/// (VehicleRacingModule).
/// </summary>
internal sealed partial class FlightModule(BrainParts parts) : GenreModule(parts)
{
    public override string Id => "flight";
    public override bool Matches(Manifest manifest) => ControlIntake.PlaysAny(manifest, ControlMode.Fly);
    public override bool OwnsControlMode(byte modeId, in ControlContract contract) => Ctx.Controls.KindOf((ControlMode)modeId) == ControlMode.Fly;
    public override void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals) { }
    public override void OnEvent(WorldContext ctx, in EventRecord ev) { }

    public override void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates)
    {
        if (!OwnsControlMode(a.ModeId, null!))
            return;
        a.Trace.Why = "in a seat";
        if (Vehicles.InPlace(a) is { } v)
            DecideFlying(a, v);
        candidates.Add(new Candidate(Id, (int)a.Goal, 0.5f, PriorityTiers.Normal));
    }

    public override void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act)
    {
        a.Objectives.Interacting = false;
        FlySkill(a, ref _entities[a.EntityIndex], Ctx.StepS);
        MoveHands(a, ref act);
    }
}
