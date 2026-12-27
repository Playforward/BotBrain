using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class ShooterModule
{
    /// <summary>What it proposes besides the goals of <see cref="Goal"/>: out of a vehicle that is being shot to pieces.</summary>
    internal const int GoalBailOut = 100;

    public override string Id => "shooter";

    /// <summary>Every game the brain's own kinds play, also where people only ride or drive: the match about them (its places, its sides, what was heard) is this one's.</summary>
    public override bool Matches(Manifest manifest) => ControlIntake.PlaysAny(manifest);

    public override bool OwnsControlMode(byte modeId, in ControlContract contract) => Ctx.Controls.KindOf((ControlMode)modeId) == ControlMode.FootShooter;

    public override void OnGoals(WorldContext ctx, IReadOnlyList<GoalSpec> goals)
    {
        ObjectivesMessage message = ObjectivesMessage.Of(goals);
        SetRace(message); // a match won by a score (ShooterModule.Race.cs)
        SetHandCarry(message); // things carried on foot (ShooterModule.HandCarry.cs)
        SetSites(message);
        SetRepairs(message); // gear work (ShooterModule.Gear.cs)
        SetLanes(message); // whose area each is (ShooterModule.Lanes.cs)
        MeasureLineWalks(); // which structures come before which objective (NavigationSystem.Routes.cs)
        // Which ways each side's enemies come at each objective (guards face them): long route searches,
        // so done now, not on the first guard's tick mid-match (a 120-400 ms stall on one level).
        // Read back from each objective's flow field, one objective per core (ShooterModule.Objectives.cs SetApproaches).
        SetApproaches([.. _map.PointsOf(MapPointKind.Spawn).Select(p => p.Team).Distinct()]);
        FlowField[] zoneFlow = new FlowField[_zones.Length];
        NavOverlaySnapshot? snap = Nav.NavOverlay;
        Parallel.For(0, zoneFlow.Length, i => zoneFlow[i] = _map.BuildFlowField(new Vector3(_zones[i].Position, _zones[i].Height), snap));
        Ctx.ZoneFlow = zoneFlow;
        Nav.BuildSideZones();
        // One route search now, so its compile and scratch buffers are paid for before the match.
        if (_zones.Length > 1)
            Nav.MapFindPath(new Vector3(_zones[0].Position, _zones[0].Height), new Vector3(_zones[^1].Position, _zones[^1].Height), [], Ctx.Options.MaxPathNodes);
        foreach (Squad squad in _squads)
            squad.Zone = -1;
        // Roaming and hunting both route through the interest points: get those ready before the match, not during it.
        Nav.EnsureRoamFields();
        // Likewise which way each camp spot faces, for every team already seated.
        if (EnsureCampPoints())
            foreach (byte team in _agents.Select(x => x.Team).Distinct())
                WatchFor(team);
    }

    public override void OnEvent(WorldContext ctx, in EventRecord ev)
    {
        EventRecord e = ev;
        switch (e.Kind)
        {
            case EventKind.Damage:
                if (!Ctx.IsVehicleEntity(e.A)) // a hit on a vehicle is the gunner's to weigh (VehicleRacingModule.Guns.cs)
                    OnDamage(ref e);
                break;
            case EventKind.Shot:
                OnShot(ref e);
                break;
            case EventKind.Death:
                OnKill(ref e);
                break;
            case EventKind.Objective:
                OnObjective((int)e.A, (int)e.B, e.Value, (ObjectiveFlags)e.C);
                break;
            case EventKind.Revive:
                OnRevive(ref e);
                break;
            case EventKind.Explosion:
                OnGearExplosion(ref e);
                Mind.Rubberneck(new Vector3(e.X, e.Y, e.Z), 0, anyTeam: true); // a look at the blast (MindSystem.Tells.cs)
                OnPushCue(ref e); // a teammate's grenade into the objective (ShooterModule.Pushes.cs)
                break;
            case EventKind.Unit:
                OnUnit(ref e); // leadership (ShooterModule.Leaders.cs)
                break;
            case EventKind.Order:
                OnOrderEvent(ref e);
                break;
            case EventKind.Strike:
                OnStrikeEvent(ref e);
                break;
        }
    }

    private void OnObjective(int id, int owner, float progress, ObjectiveFlags flags)
    {
        OnSiteEvent(id, owner, progress, flags);
        OnRepairEvent(id, owner, progress);
        for (int i = 0; i < _zones.Length; i++)
        {
            if (_zones[i].Id == id)
            {
                int was = _zones[i].Owner;
                _zones[i].Owner = owner;
                if (owner != was && owner != 255)
                {
                    OnFlowObjectiveFlip((byte)owner, _zones[i].Position);
                    ZoneTaken(i, owner); // ShooterModule.ZonePlans.cs
                }
            }
        }
    }

    public override void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates)
    {
        if (!OwnsControlMode(a.ModeId, null!))
        {
            if (Ctx.Options.BailOutUnderFire && a.Vehicle.Mode == ControlMode.Drive && (uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count
                && Vehicles.BailsOut(a, _vehicleList[a.Vehicle.VehicleIndex]))
                candidates.Add(new Candidate(Id, GoalBailOut, 1f, PriorityTiers.Survival, OverrideControlMode: true));
            return;
        }
        Decide(a);
        candidates.Add(new Candidate(Id, (int)a.Goal, Math.Clamp(a.Bias.LastScore, 0f, 1f), a.Goal switch
        {
            Goal.Cover => PriorityTiers.Survival,
            Goal.Engage => PriorityTiers.Urgent,
            _ => PriorityTiers.Normal,
        }));
    }

    public override void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act)
    {
        if (winner.GoalId != GoalBailOut)
            Play(a, ref _entities[a.EntityIndex], Ctx.StepS);
        else if (a.Vehicle.Mode == ControlMode.Drive)
        {
            a.Vehicle.DriveStick = default; // off the pedals and out
            Vehicles.BailOut(a);
        }
        MoveHands(a, ref act);
        if (_now < a.Nav.GiveUpUntil)
            act.Held |= Ctx.BitGiveUp; // stranded (ShooterModule.Stranded.cs)
    }
}
