using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>
/// A launcher and the walls (ShooterModule.Gear.Throw.cs, 2026-12-27): nobody raises or fires one at a wall in front of them, and a
/// shot at the wall beside a hidden enemy is still taken.
/// </summary>
public sealed class RocketWallTests
{
    private const float Blast = 5f;

    /// <summary>A field 100 by 100 m with walls (from, to, how high), a player with a launcher at (20, 50) and an enemy.</summary>
    private sealed class Scene : IDisposable
    {
        public readonly World World;
        public readonly Agent Agent;
        public readonly GearState Gear;
        private readonly ObserveFrame _observe = new() { EntityCount = 2, AgentCount = 1 };
        private readonly ActFrame _act = new();
        private uint _tick;

        public Scene(bool rule, params (Vector2 From, Vector2 To, float High)[] walls)
        {
            List<Vector3> v = [new(0, 0, 0), new(100, 0, 0), new(100, 100, 0), new(0, 100, 0)];
            List<int> t = [0, 1, 2, 0, 2, 3];
            foreach ((Vector2 from, Vector2 to, float high) in walls)
            {
                int n = v.Count;
                v.AddRange([new(from, 0), new(to, 0), new(to, high), new(from, high)]);
                t.AddRange([n, n + 1, n + 2, n, n + 2, n + 3]);
            }
            TriangleMesh mesh = new([.. v], [.. t]);
            MapSeed[] seeds = [new(new(5, 50, 0.5f), 0, 1), new(new(95, 95, 0.5f), 1, 1)];
            NavMap nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, out _);
            nav.KeepReachable(seeds.Select(s => s.Position));
            GridMap map = MeshMapBuilder.Build("walls", mesh, seeds, new MeshMapOptions { CellSize = 1f }, out _).WithNav(nav);
            Manifest manifest = new()
            {
                Title = "test", Build = "0", TickHz = 30,
                Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint", "reload", "interact", "use_item"] }],
                Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
                Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            };
            TuningProfile tuning = new();
            tuning.Gear.RocketsMindWalls = rule;
            World = new World(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 1, Tuning = tuning });
            World.AddAgent(0, 0);
            Observe(new Vector2(20, 50), new Vector2(50, 50), 0);
            Agent = World.Agents.Single();
            Gear = new GearState { Rng = new Rng(7) };
            Gear.Carried.Add(new CarriedGear
            {
                Item = new GearItem { Id = 15, Use = GearUse.AimFire, Effects = GearEffect.Blast, Spec = new ItemSpec { Id = 15, Use = "aim_fire", Targets = ["person", "vehicle"], BlastM = Blast, ProjectileMS = 80, Count = 3 } },
                Left = 3,
            });
            Agent.Gear = Gear;
        }

        public void Observe(Vector2 me, Vector2 enemy, float yaw, float pitch = 0)
        {
            (_observe.Tick, _observe.TimeMs) = (_tick, _tick * 33);
            _tick++;
            _observe.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = me.X, Y = me.Y, Yaw = yaw, Pitch = pitch, Health = 100 };
            _observe.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = enemy.X, Y = enemy.Y, Health = 100 };
            _observe.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 90 };
            World.Tick(_observe, _act);
        }

        /// <summary>What it knows of its enemies, and nothing else.</summary>
        public void Knows(TrackState state, params Vector2[] at)
        {
            Array.Clear(Agent.Perception.Tracks);
            for (int i = 0; i < at.Length; i++)
                Agent.Perception.Tracks[i] = new Track { State = state, Entity = (uint)(2 + i), Position = at[i], SeenAt = World.Now };
        }

        /// <summary>Whether it raises the launcher, asked often enough for the chance not to matter.</summary>
        public bool Raises()
        {
            for (int i = 0; i < 2000 && Gear.RocketItem < 0; i++)
            {
                Gear.NextRocketAt = double.NegativeInfinity;
                World.Shooter.PlanRocket(Agent, Gear, ref World.Entities.Entities[Agent.EntityIndex], new Vector2(20, 50));
            }
            return Gear.RocketItem >= 0;
        }

        public void Dispose() => World.Close();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)] // as it was
    public void Nobody_raises_a_launcher_at_a_hidden_enemy_through_the_wall_in_front_of_them(bool rule, bool raises)
    {
        using Scene scene = new(rule, (new(25, 30), new(25, 70), 4));
        scene.Knows(TrackState.Lost, new Vector2(45, 50));
        Assert.Equal(raises, scene.Raises());
        Assert.Equal(rule, scene.World.Stats.RocketsBlockedByWall > 0);
    }

    /// <summary>The enemy went behind a corner 30 m off: the wall 1.5 m beside it is near enough for the blast.</summary>
    [Fact]
    public void A_hidden_enemy_by_its_cover_is_still_fired_at()
    {
        using Scene scene = new(true, (new(48.5f, 45), new(48.5f, 55), 4));
        scene.Knows(TrackState.Lost, new Vector2(50, 50));
        Assert.True(scene.Raises());
        Assert.True(Fires(scene, new Vector2(20, 50)));
    }

    /// <summary>A group behind a low wall: the feet are hidden, the chests are not. Behind a high one, nothing.</summary>
    [Theory]
    [InlineData(1f, true)]
    [InlineData(3f, false)]
    public void A_group_behind_a_low_wall_is_aimed_at_over_it(float high, bool raises)
    {
        using Scene scene = new(true, (new(40, 30), new(40, 70), high));
        scene.Knows(TrackState.Visible, new Vector2(50, 50), new Vector2(51, 51));
        Assert.Equal(raises, scene.Raises());
        if (raises)
            Assert.Equal(1.2f, scene.Gear.RocketAt.Z, 0.01f);
    }

    /// <summary>The way was clear when it was raised; then the shooter drifts behind a corner. It holds, and puts the launcher away; back in the open it fires.</summary>
    [Theory]
    [InlineData(48f, true, false)]
    [InlineData(48f, false, true)] // as it was
    [InlineData(52f, true, true)]
    public void A_shooter_who_drifts_behind_a_corner_holds_fire(float y, bool rule, bool fires)
    {
        using Scene scene = new(rule, (new(24, 30), new(24, 49.5f), 4));
        scene.Knows(TrackState.Visible, new Vector2(50, 50));
        Assert.True(scene.Raises());
        Assert.Equal(fires, Fires(scene, new Vector2(20, y)));
        Assert.Equal(fires ? 0 : 1, scene.World.Stats.RocketsHeldByWall);
        Assert.Equal(-1, scene.Gear.RocketItem);
    }

    /// <summary>The line to the target passes a pillar, the barrel, which is only roughly on, points at it.</summary>
    [Fact]
    public void A_barrel_that_points_at_a_pillar_beside_the_line_is_not_fired()
    {
        using Scene scene = new(true, (new(28, 50.2f), new(28, 51f), 4));
        scene.Knows(TrackState.Visible, new Vector2(50, 50));
        Assert.True(scene.Raises());
        Assert.False(Fires(scene, new Vector2(20, 50), turned: 0.04f));
        Assert.True(scene.World.Stats.RocketsHeldByWall == 1);
    }

    /// <summary>Whether the raised launcher goes off within its time, with the shooter standing here and aimed at its point.</summary>
    private static bool Fires(Scene scene, Vector2 from, float turned = 0)
    {
        scene.Gear.RocketMiss = default;
        bool fired = false;
        for (int i = 0; i < 150 && scene.Gear.RocketItem >= 0; i++)
        {
            Vector3 d = scene.Gear.RocketAt - new Vector3(from, 1.6f);
            GearState gear = scene.Gear;
            scene.Agent.Gear = null; // the match goes on without its hands: only the trigger is looked at here
            scene.Observe(from, new Vector2(50, 50), MathF.Atan2(d.Y, d.X) + turned, MathF.Atan2(d.Z, new Vector2(d.X, d.Y).Length()));
            scene.Agent.Gear = gear;
            scene.World.Shooter.RunRocket(scene.Agent, gear, ref scene.World.Entities.Entities[scene.Agent.EntityIndex], from);
            fired |= gear.RocketFireUntil > 0;
        }
        return fired;
    }
}
