using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Vehicles and their guns, and races in them: who takes which seat and why, driving, the gun at the wheel and in
/// the turrets, and a course with its laps.
/// </summary>
internal sealed partial class VehicleRacingModule(BrainParts parts) : GenreModule(parts)
{
    public override string Id => "vehicles";

    /// <summary>Every game the brain's own kinds play: there may be vehicles in it that bots do not drive, and a mode nobody plays is a seat to sit in.</summary>
    public override bool Matches(Manifest manifest) => ControlIntake.PlaysAny(manifest);

    public override bool OwnsControlMode(byte modeId, in ControlContract contract) =>
        Ctx.Controls.KindOf((ControlMode)modeId) is not (ControlMode.FootShooter or ControlMode.Fly);

    public override void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals) => SetCourse(ObjectivesMessage.Of(goals)); // checkpoints to race round

    public override void OnEvent(WorldContext ctx, in EventRecord ev)
    {
        EventRecord e = ev;
        switch (e.Kind)
        {
            case EventKind.Damage:
                OnVehicleDamage(ref e);
                break;
            case EventKind.Objective:
                OnCourseEvent((int)e.A, (ObjectiveFlags)e.C);
                break;
            case EventKind.Checkpoint:
                OnCheckpoint(ref e);
                break;
        }
    }

    public override void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates)
    {
        if (!OwnsControlMode(a.ModeId, null!))
            return;
        // A gun's fight, a ride, or getting off; nothing on foot applies.
        a.Trace.Why = "in a seat";
        if (InPlace(a) is { } v)
            DecideSeated(a, v, PositionOf(a.EntityIndex));
        candidates.Add(new Candidate(Id, (int)a.Goal, 0.5f, a.Goal == Goal.Engage ? PriorityTiers.Urgent : PriorityTiers.Normal));
    }

    public override void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act)
    {
        ref EntityRecord me = ref _entities[a.EntityIndex];
        SeatedSkill(a, ref me, new Vector2(me.X, me.Y), Ctx.StepS);
        MoveHands(a, ref act);
    }

    /// <summary>The vehicle an agent sits in, once the body has placed it; until then it means to do what its seat is for.</summary>
    internal VehicleState? InPlace(Agent a)
    {
        if ((uint)a.Vehicle.VehicleIndex >= (uint)_vehicleList.Count)
        {
            SetGoal(a, a.Vehicle.Mode switch { ControlMode.Turret => Goal.Gun, ControlMode.Drive or ControlMode.Fly => Goal.Drive, _ => Goal.Ride });
            return null;
        }
        VehicleState v = _vehicleList[a.Vehicle.VehicleIndex];
        if (v.EntityIndex < 0)
            return null;
        Mind.RelateVehicleCrew(a, v);
        return v;
    }

    /// <summary>Out, whatever it was about: the vehicle is lost.</summary>
    internal void BailOut(Agent a)
    {
        if (_now - a.Vehicle.SeatAskedAt >= 1.5)
            Stats.BailOuts++;
        GetOff(a, GunLeave.Losing);
    }
}
