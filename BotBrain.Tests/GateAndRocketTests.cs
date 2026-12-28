using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// What a live match of 2026-12-27 showed: gates the enemy had put up again drew a quarter of the attackers' time from 70 m off
/// (ShooterModule.Armour.cs, <c>ChargeScore</c>), and rockets went into the shooters' own vehicles (ShooterModule.Gear.Throw.cs).
/// </summary>
public sealed class GateAndRocketTests
{
    /// <summary>
    /// A field 200 by 100 m with an objective of side 1 at one end and a player of side 0 at the other. A gate, or a bunker,
    /// of side 1 has been down and put up again. Whether the player goes for it.
    /// </summary>
    private static bool GoesFor(bool gate, Vector2 at, float halfWidth, bool rule, float from = 60f, bool mark = false)
    {
        List<Vector3> v = [new(0, 0, 0), new(200, 0, 0), new(200, 100, 0), new(0, 100, 0)];
        TriangleMesh mesh = new([.. v], [0, 1, 2, 0, 2, 3]);
        MapSeed[] seeds = [new(new(10, 50, 0.5f), 0, 1), new(new(190, 50, 0.5f), 1, 1)];
        NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
        nav.KeepReachable(seeds.Select(s => s.Position));
        GridMap map = MeshMapBuilder.Build("gates", mesh, seeds, new MeshMapOptions { CellSize = 1f }, out _).WithNav(nav);
        Manifest manifest = new()
        {
            Title = "test", Build = "0", TickHz = 30,
            Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "interact"] }],
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            GoalKinds = [GoalKinds.InteractTarget],
            Space = new SpaceSpec
            {
                Map = new MapRef { Id = map.Id, Hash = map.Hash() },
                Barriers = gate ? [new BarrierSpec { Id = 1, X = at.X, Y = at.Y, Z = 0, HalfX = 1f, HalfY = halfWidth, HalfZ = 2.5f, InitiallyBlocked = true, ObjectiveId = 7 }] : null,
            },
        };
        TuningProfile tuning = new();
        tuning.Objectives.GatesOnlyInTheWay = rule;
        ulong seed = 1;
        while (ShooterModule.IsScout(Persona.Generate(seed * 1000003UL + 17)))
            seed++;
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        try
        {
            world.AddAgent(0, 0);
            world.SetGoals(new GoalsMessage
            {
                Goals =
                [
                    new InteractTargetGoal { Id = 1, X = 170, Y = 50, Z = 0, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [] },
                    new InteractTargetGoal { Id = 7, Tool = "repair", X = at.X, Y = at.Y, Z = 0, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Value = 0.5f },
                ],
            });
            ObserveFrame observe = new() { EntityCount = 1, AgentCount = 1 };
            ActFrame act = new();
            Agent agent = world.Agents.Single();
            int went = 0, looks = 0;
            for (int t = 0; t < 240; t++)
            {
                (observe.Tick, observe.TimeMs) = ((uint)t, (uint)(t * 33));
                observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = from, Y = 50, Z = 0, Health = 100 };
                observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
                world.Tick(observe, act);
                if (t == 5)
                    world.Shooter.OnRepairEvent(7, 1, 0f);
                if (t == 10)
                    world.Shooter.OnRepairEvent(7, 1, 1f);
                if (t < 120 || t % 10 != 0)
                    continue;
                Thread.Sleep(2); // the walks round a gate are worked out beside the match
                (agent.Goal, agent.Objectives.ChargeSite, agent.Work.NoRouteSite) = (Goal.Objective, -1, -1);
                (agent.Objectives.Role, agent.Objectives.Site) = (Role.Attacker, 0);
                looks++;
                went += mark ? world.Shooter.GateWorthAMark(agent, world.Shooter.Structure(7)) ? 1 : 0 : world.Shooter.ChargeScore(agent, new Vector2(from, 50), out int site, out _) > 0 && site == 0 ? 1 : 0;
            }
            Assert.Equal(0, world.Stats.Faults);
            Assert.True(went == 0 || went == looks, $"{went} of {looks}");
            return went > 0;
        }
        finally
        {
            world.Close();
        }
    }

    [Theory]
    [InlineData(true, 100, 85, 4, true, false)]  // a gate put up again, off the way
    [InlineData(true, 100, 85, 4, false, true)]  // which drew everybody before
    [InlineData(true, 90, 50, 4, true, false)]   // on the straight line, but a few steps lead round it
    [InlineData(true, 90, 50, 60, true, true)]   // from wall to wall
    [InlineData(false, 100, 85, 4, true, true)]  // a bunker put up again: that is another matter
    public void A_gate_put_up_again_draws_only_whom_it_stops(bool gate, float x, float y, float halfWidth, bool rule, bool goes) =>
        Assert.Equal(goes, GoesFor(gate, new Vector2(x, y), halfWidth, rule));

    /// <summary>A leader sends the squad to a gate that stops them, not to any gate the enemy has.</summary>
    [Theory]
    [InlineData(true, 100, 85, 4, true, false)]
    [InlineData(true, 100, 85, 4, false, true)]
    [InlineData(true, 90, 50, 4, true, false)]
    [InlineData(true, 90, 50, 60, true, true)]
    [InlineData(false, 100, 85, 4, true, true)]
    public void A_leader_marks_only_a_gate_that_stops_the_squad(bool gate, float x, float y, float halfWidth, bool rule, bool marks) =>
        Assert.Equal(marks, GoesFor(gate, new Vector2(x, y), halfWidth, rule, mark: true));

    /// <summary>With the objective still far off, a bunker the enemy mended is worth the way; with it close by, the objective comes first.</summary>
    [Theory]
    [InlineData(30f, 100f, true)]
    [InlineData(100f, 20f, false)]
    public void A_bunker_put_up_again_waits_when_the_objective_is_near(float from, float x, bool goes) =>
        Assert.Equal(goes, GoesFor(gate: false, new Vector2(x, 50), 4, rule: true, from));

    [Theory]
    [InlineData(50, 0, true)]       // straight in the way
    [InlineData(50, 3, true)]       // brushing its side
    [InlineData(50, 6, false)]      // well clear
    [InlineData(110, 0, false)]     // behind the target
    [InlineData(-3, 0, false)]      // behind the shooter
    [InlineData(1, -3, false)]      // the hull it stands beside, firing along it
    [InlineData(3, 0.5f, true)]     // the hull it stands behind, firing into it
    public void A_shot_meets_what_stands_in_its_way(float x, float y, bool meets) =>
        Assert.Equal(meets, ShooterModule.Meets(new Vector3(0, 0, 1.5f), new Vector3(100, 0, 1.5f), new Vector3(x, y, 0), 3.5f, 3.5f));

    [Fact]
    public void A_shot_over_the_roofs_meets_nobody_in_the_street() =>
        Assert.False(ShooterModule.Meets(new Vector3(0, 0, 12f), new Vector3(100, 0, 12f), new Vector3(50, 0, 0), 3.5f, 3.5f));
}
