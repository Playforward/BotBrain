using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.MapTool;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// The synthetic vertical arena: ground with a
/// 0.9 m wall (vault links), a 5 m tower reached only by a ladder, a 12 m water channel with a
/// narrow raised bridge, and to the north an open courtyard beside a building for parachute drops.
/// </summary>
internal static class TraversalArena
{
    public static readonly Vector3 LadderFoot = new(59.5f, 43f, 0f), LadderTop = new(60.6f, 43f, 5f);
    public static readonly Vector2 Courtyard = new(20f, 95f);

    public static TriangleMesh Mesh()
    {
        List<Vector3> v = [];
        List<int> t = [];
        void Quad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            int i = v.Count;
            v.AddRange([a, b, c, d]);
            t.AddRange([i, i + 1, i + 2, i, i + 2, i + 3]);
        }
        void Flat(float x0, float y0, float x1, float y1, float z) => Quad(new(x0, y0, z), new(x1, y0, z), new(x1, y1, z), new(x0, y1, z));
        void Box(float x0, float y0, float z0, float x1, float y1, float z1)
        {
            Flat(x0, y0, x1, y1, z1);
            Quad(new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1));
            Quad(new(x0, y1, z0), new(x1, y1, z0), new(x1, y1, z1), new(x0, y1, z1));
            Quad(new(x0, y0, z0), new(x0, y1, z0), new(x0, y1, z1), new(x0, y0, z1));
            Quad(new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1), new(x1, y0, z1));
        }
        Flat(0, 0, 80, 130, 0);        // west ground, courtyard to the north
        Flat(92, 0, 130, 60, 0);       // east bank
        Flat(80, 0, 92, 60, -2.5f);    // the channel's bed
        Quad(new(80, 0, -2.5f), new(80, 60, -2.5f), new(80, 60, 0), new(80, 0, 0));
        Quad(new(92, 0, -2.5f), new(92, 60, -2.5f), new(92, 60, 0), new(92, 0, 0));
        Flat(80, 54, 92, 56, 0.6f);    // the bridge's deck, 0.9 m over the water
        Flat(80, 54, 92, 56, 0.4f);    // and its underside
        Quad(new(77, 54, 0), new(80, 54, 0.6f), new(80, 56, 0.6f), new(77, 56, 0)); // its ramps up from each bank
        Quad(new(92, 54, 0.6f), new(95, 54, 0), new(95, 56, 0), new(92, 56, 0.6f));
        Box(29.8f, 0, 0, 30.2f, 50, 0.9f);   // waist-high wall, a way round at its north end
        Box(60, 40, 0, 66, 46, 5);           // the tower
        Box(42, 86, 0, 52, 104, 6);          // a building beside the courtyard
        return new TriangleMesh([.. v], [.. t]);
    }

    public static NavMeshBuild.TraversalSpec Spec(bool vaults = true, bool ladder = true, bool water = true) => new(
        ladder ? [new NavMeshBuild.LadderSpec(LadderFoot, LadderTop, 0f)] : [],
        water ? [new NavMeshBuild.WaterSpec(new Vector3(80, 0, -2.6f), new Vector3(92, 54, 0), -0.3f)] : [],
        vaults ? new NavMeshBuild.VaultSpec() : null);

    public static NavMap Nav(NavMeshBuild.TraversalSpec? spec)
    {
        NavMap nav = NavMeshBuild.Build(Mesh(), NavMeshBuild.Default, [], spec, out _);
        nav.KeepReachable([new Vector3(10, 10, 0), new Vector3(110, 10, 0)]);
        return nav;
    }

    public static GridMap Map(NavMeshBuild.TraversalSpec? spec, out NavMap nav)
    {
        TriangleMesh mesh = Mesh();
        List<MapSeed> seeds = [new(new Vector3(10, 10, 0.5f), 0, 0), new(new Vector3(110, 10, 0.5f), 1, 1)];
        GridMap grid = MeshMapBuilder.Build("traversal-arena", mesh, seeds, new MeshMapOptions { PlayRadius = 0, InterestPoints = 4, VantagePoints = 0 }, out _);
        nav = NavMeshBuild.Build(mesh, NavMeshBuild.Default, [], spec, out _);
        nav.KeepReachable(seeds.Select(s => s.Position));
        return grid.WithNav(nav, [
            new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(10, 10), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(110, 10), 3f, 0f),
            new MapPoint(MapPointKind.Interest, 255, 10, new Vector2(45, 20), 3f, 0f),
            new MapPoint(MapPointKind.Interest, 255, 11, new Vector2(100, 30), 3f, 0f),
        ]);
    }
}

/// <summary>Vertical and non-walk traversal: the map's typed links, the body kit's steps, and the brain's four controllers.</summary>
public sealed class TraversalTests
{
    private sealed class Rig
    {
        public required Simulation Sim;
        public required World World;
        public readonly ObserveFrame Observe = new();
        public readonly ActFrame Act = new();
        public readonly EventBatch Events = new();
        public Action<Rig>? BeforeTick;
        public Action<Rig>? AfterTick;

        public void Run(int ticks, Func<Rig, bool>? until = null)
        {
            for (int t = 0; t < ticks; t++)
            {
                Sim.Step();
                Sim.FillObserve(Observe);
                Sim.FillEvents(Events);
                BeforeTick?.Invoke(this);
                World.OnEvents(Events);
                World.Tick(Observe, Act);
                Sim.ApplyAct(Act);
                AfterTick?.Invoke(this);
                if (until?.Invoke(this) == true)
                    return;
            }
        }
    }

    private static Rig Build(GridMap map, ulong seed, Action<Simulation> seat, bool traversal = true, bool verbs = false)
    {
        Simulation sim = new(map, seed) { Traversal = traversal, ExtendedVerbs = verbs };
        seat(sim);
        World world = new(1, sim.BuildManifest(), map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = Fixtures.WithoutIndividuality() });
        foreach (SimPlayer p in sim.Players.Where(p => p.Kind == PlayerKind.Bot))
            world.AddAgent(p.Slot, p.Team);
        return new Rig { Sim = sim, World = world };
    }

    // ---- the map ----

    [Fact]
    public void The_arena_has_ladder_vault_and_swim_areas_and_the_tower_top_is_kept_reachable_by_its_ladder_alone()
    {
        NavMap nav = TraversalArena.Nav(TraversalArena.Spec());
        TraversalLink ladder = Assert.Single(nav.Links(NavMap.LadderArea));
        Assert.True(ladder.Bidirectional);
        Assert.InRange(ladder.End.Z - ladder.Start.Z, 4.5f, 5.5f);
        Assert.NotEmpty(nav.Links(NavMap.VaultArea));
        Assert.All(nav.Links(NavMap.VaultArea), l => Assert.InRange(MathF.Min(l.Start.X, l.End.X), 28.5f, 30.1f));
        Assert.True(nav.HasArea(NavMap.SwimArea), "the channel's surface is swimmable");
        Assert.True(nav.InWater(new Vector3(86, 20, -0.3f)));
        Assert.False(nav.InWater(new Vector3(70, 20, 0)));
        // KeepReachable followed the ladder: the tower top stays in use.
        Assert.True(nav.PolygonAt(new Vector3(63, 43, 5), out long top, out _));
        Assert.True(float.IsFinite(nav.WalkLength(new Vector3(50, 43, 0), new Vector3(63, 43, 5))), "the top is routed to by its ladder");
        // Built without the ladder, nothing leads up there and the top is switched off.
        NavMap noLadder = TraversalArena.Nav(TraversalArena.Spec(ladder: false));
        Assert.True(float.IsPositiveInfinity(noLadder.WalkLength(new Vector3(50, 43, 0), new Vector3(63, 43, 5))));
        Assert.NotEqual(0, top);
    }

    [Fact]
    public void A_body_does_not_drop_through_a_ladder_or_vault_link_as_if_it_were_a_ledge()
    {
        NavMap nav = TraversalArena.Nav(TraversalArena.Spec());
        // Walking into the ladder's foot heading for the tower: no teleport to its top.
        Assert.False(nav.DropAt(TraversalArena.LadderFoot, new Vector2(1, 0), out _));
        Assert.True(nav.TraversalLinkAt(TraversalArena.LadderFoot, 0.8f, out TraversalLink link, a => a == NavMap.LadderArea, new Vector2(1, 0), 0.5f));
        Assert.True(link.Up);
        // From the top, the same two-way link is found the other way round.
        Assert.True(nav.TraversalLinkAt(link.End, 0.8f, out TraversalLink down, a => a == NavMap.LadderArea, new Vector2(-1, 0), 0.5f));
        Assert.False(down.Up);
        Assert.Equal(link.Index, down.Index);
    }

    [Fact]
    public void Routes_weigh_swimming_and_vaults_and_a_world_without_vault_walks_round()
    {
        NavMap nav = TraversalArena.Nav(TraversalArena.Spec());
        List<Vector3> path = [];
        // Near the bridge: across it, not through the water (swimming costs 3.2 a metre).
        Assert.True(nav.FindPath(new Vector3(75, 50, 0), new Vector3(97, 50, 0), path, TestContext.Current.CancellationToken));
        Assert.Contains(path, c => c.Y > 53f);
        // Far from it: the swim is shorter even at its cost.
        Assert.True(nav.FindPath(new Vector3(75, 5, 0), new Vector3(97, 5, 0), path, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(path, c => c.Y > 40f);
        // Over the wall by its vault link with the map's own costs...
        Assert.True(nav.FindPath(new Vector3(20, 10, 0), new Vector3(40, 10, 0), path, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(path, c => c.Y > 45f);
        // ...and round its end for a world whose game cannot vault.
        NavOverlay overlay = new(TraversalArena.Map(TraversalArena.Spec(), out NavMap worldNav));
        overlay.SetTraversal(new NavTraversal(excludedAreas: NavTraversal.Bit(NavMap.VaultArea)));
        Assert.True(overlay.Snapshot.NeedsFilter);
        Assert.True(worldNav.FindPath(new Vector3(20, 10, 0), new Vector3(40, 10, 0), path, TestContext.Current.CancellationToken, overlay.Snapshot));
        Assert.Contains(path, c => c.Y > 49f);
        // Vehicles never swim.
        Assert.False(worldNav.VehicleRoute(new Vector3(75, 5, 0), new Vector3(97, 5, 0), 1f, path, TestContext.Current.CancellationToken) && path.Any(c => c.X is > 81 and < 91 && c.Y < 50));
    }

    // ---- protocol and body kit ----

    [Fact]
    public void The_new_flags_speeds_and_actions_are_additive_and_round_trip()
    {
        Assert.Equal(50, System.Runtime.InteropServices.Marshal.SizeOf<EntityRecord>());
        Assert.Equal((ushort)1024, (ushort)EntityFlags.Climbing);
        Assert.Equal((ushort)2048, (ushort)EntityFlags.Swimming);
        Assert.Equal((ushort)4096, (ushort)EntityFlags.Parachuting);
        MoveSpec move = Json.Decode<MoveSpec>(Json.Encode(new MoveSpec { ClimbMS = 2.1f, SwimMS = 2.3f, ParachuteGlideMS = 7.5f, ParachuteDescentMS = 6.5f }));
        Assert.Equal(7.5f, move.ParachuteGlideMS);
        Assert.Equal(6.5f, move.ParachuteDescentMS);
        // An old body's MoveSpec has none of them: all zero, the brain's own guesses apply.
        MoveSpec old = Json.Decode<MoveSpec>("{\"walk_ms\":4.2,\"sprint_ms\":6.5,\"crouch_ms\":2}"u8);
        Assert.Equal(0f, old.ClimbMS);
        Assert.Equal(2.2f, FootMotorConfig.FromSpecs(old, new LookSpec()).ClimbSpeed);
        Assert.Equal("vault", TraversalActions.Vault);
    }

    [Fact]
    public void The_body_kit_climbs_vaults_and_steers_a_canopy()
    {
        GridMap map = TraversalArena.Map(TraversalArena.Spec(), out NavMap nav);
        FootBodyMotor motor = new(new FootMotorConfig { ClimbSpeed = 2.2f, VaultTime = 0.7f, ParachuteGlide = 6f, ParachuteDescent = 5.5f });
        // Ladder: on at the foot pushing east, up at 2.2 m/s, off on the tower top.
        Assert.True(motor.TryMountLadder(nav, TraversalArena.LadderFoot, new Vector2(1, 0), needsPress: false, pressed: false, out TraversalStep step));
        Vector2 pos = new(TraversalArena.LadderFoot.X, TraversalArena.LadderFoot.Y), vel = default;
        float z = 0, fall = 0;
        long poly = 0;
        int ticks = 0;
        while (step.Active && ticks++ < 200)
            motor.StepLadder(nav, ref step, ref pos, ref vel, ref z, ref fall, ref poly, 1f, 1f / 30);
        Assert.InRange(z, 4.7f, 5.3f);
        Assert.InRange(ticks, 60, 90); // 5 m at 2.2 m/s is about 2.3 s
        Assert.NotEqual(0, poly);
        // Vault: pressed at the wall, over in 0.7 s, landing on the far floor.
        Assert.True(nav.TraversalLinkAt(new Vector3(29.5f, 10, 0), 1.3f, out TraversalLink vaultLink, a => a == NavMap.VaultArea, new Vector2(1, 0), 0.82f));
        Assert.True(motor.TryStartVault(nav, vaultLink.Start, new Vector2(1, 0), pressed: true, out step));
        pos = new Vector2(vaultLink.Start.X, vaultLink.Start.Y);
        z = 0;
        float peak = 0;
        for (ticks = 0; step.Active && ticks < 60; ticks++)
        {
            motor.StepVault(nav, ref step, ref pos, ref vel, ref z, ref fall, ref poly, 1f / 30);
            peak = MathF.Max(peak, z);
        }
        Assert.True(pos.X > 30.3f, $"over the wall: {pos.X:F2}");
        Assert.InRange(peak, 0.8f, 1.2f);
        Assert.InRange(ticks, 19, 23);
        // Not pressed: no vault.
        Assert.False(motor.TryStartVault(nav, vaultLink.Start, new Vector2(1, 0), pressed: false, out _));
        // Canopy: steered east with the stick, down at 5.5 m/s, landing on the floor under it.
        pos = TraversalArena.Courtyard;
        vel = default;
        z = 30;
        Assert.True(map.LandingUnder(new Vector3(pos, z), out float land, out long landPoly));
        bool landed = false;
        for (ticks = 0; ticks < 600 && !landed; ticks++)
            landed = motor.StepParachute(map, ref pos, ref vel, ref z, ref land, ref landPoly, 0f, 1f, 0f, 1f / 30, glideByDefault: false);
        Assert.True(landed);
        Assert.InRange(pos.X - TraversalArena.Courtyard.X, 25f, 35f); // 30 m down at 5.5 m/s, 6 m/s across
        // Centred stick without the glide default: straight down.
        pos = TraversalArena.Courtyard;
        vel = default;
        z = 20;
        map.LandingUnder(new Vector3(pos, z), out land, out landPoly);
        for (ticks = 0; ticks < 600 && !motor.StepParachute(map, ref pos, ref vel, ref z, ref land, ref landPoly, 0f, 0f, 0f, 1f / 30, glideByDefault: false); ticks++) { }
        Assert.True(Vector2.Distance(pos, TraversalArena.Courtyard) < 0.01f);
    }

    // ---- Parts C and D: the brain in the sandbox ----

    /// <summary>
    /// Twelve bots dropped at 60 m over a courtyard their team knows enemies watch,
    /// with the objective beyond a building to the east: most steer their canopies out
    /// of the watchers' sight (behind the building, toward the objective), instead of
    /// coming down on the hot square; and none counts as stuck on the way down.
    /// </summary>
    [Fact]
    public void Parachutists_steer_away_from_gunfire_to_cover_and_land_ready()
    {
        GridMap map = TraversalArena.Map(TraversalArena.Spec(), out NavMap nav);
        Vector2[] watchers = [new(6, 95), new(8, 108), new(8, 82)];
        List<SimPlayer> drop = [];
        Rig rig = Build(map, 7, sim =>
        {
            for (int i = 0; i < 12; i++)
                drop.Add(sim.AddPlayer(PlayerKind.Bot, 0, TraversalArena.Courtyard + new Vector2(i % 4 - 1.5f, i / 4 - 1f) * 2f));
            foreach (Vector2 w in watchers)
                sim.AddPlayer(PlayerKind.Dummy, 1, w, 0f);
        });
        foreach (SimPlayer p in drop)
            Assert.True(rig.Sim.StartParachute(p, 60f));
        rig.World.SetObjectives(new ObjectivesMessage
        {
            Objectives = [new ObjectiveInfo { Id = 1, Primitive = "hold_zone", X = 72, Y = 95, Z = 0, Radius = 4, OwnerTeam = 1 }],
        });
        // What the team knows: the watchers, and their fire over the courtyard.
        void Know(Rig r)
        {
            if (r.Sim.Tick % 15 != 1)
                return;
            foreach (Vector2 w in watchers)
                r.World.AddContact(0, w, seen: true, z: 0f);
            r.World.ReportFlow(0, TraversalArena.Courtyard, 0f, 1f);
        }
        rig.BeforeTick = Know;
        Dictionary<uint, (Vector3 At, float Yaw)> landed = [];
        long stuckBefore = rig.World.Stats.StuckEvents;
        rig.AfterTick = r =>
        {
            foreach (SimPlayer p in drop)
                if (!p.Parachuting && !landed.ContainsKey(p.Id))
                    landed[p.Id] = (new Vector3(p.Position, p.Z), p.Yaw);
        };
        rig.Run(30 * 25, r => landed.Count == drop.Count);
        Assert.Equal(drop.Count, landed.Count);
        Assert.Equal(drop.Count, rig.World.Stats.ParachuteLandings);
        Assert.Equal(stuckBefore, rig.World.Stats.StuckEvents);

        int hidden = 0, offSquare = 0, facingThreat = 0;
        foreach ((Vector3 at, float yaw) in landed.Values)
        {
            Vector3 chest = at + new Vector3(0, 0, 1.2f);
            if (watchers.All(w => !map.LineOfSight(new Vector3(w, 1.6f), chest)))
                hidden++;
            if (Vector2.Distance(new Vector2(at.X, at.Y), TraversalArena.Courtyard) > 15f)
                offSquare++;
            Vector2 toThreat = TraversalArena.Courtyard - new Vector2(at.X, at.Y);
            if (MathF.Abs(FootBodyMotor.WrapAngle(MathF.Atan2(toThreat.Y, toThreat.X) - yaw)) < MathF.PI * 0.45f)
                facingThreat++;
        }
        // Straight down, all twelve would land on the watched square.
        Assert.True(hidden >= 9, $"landed out of the watchers' sight: {hidden} of {drop.Count}");
        Assert.True(offSquare >= 10, $"landed off the hot square: {offSquare} of {drop.Count}");
        Assert.True(facingThreat >= 7, $"turned toward the likely threat before touchdown: {facingThreat} of {drop.Count}");
        Assert.True(rig.World.Stats.ParachuteSteeredM > 12 * 20, $"steered {rig.World.Stats.ParachuteSteeredM:F0} m in all");
    }

    /// <summary>Four bots sent to an objective on a tower reached only by its ladder: all get up, never more than two on the rungs, a second at least two metres behind the first.</summary>
    [Fact]
    public void Bots_climb_a_ladder_to_an_objective_without_piling_up_on_it()
    {
        GridMap map = TraversalArena.Map(TraversalArena.Spec(), out NavMap nav);
        List<SimPlayer> climbers = [];
        Rig rig = Build(map, 11, sim =>
        {
            for (int i = 0; i < 4; i++)
                climbers.Add(sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(50, 38 + i * 3), 0f));
            sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(120, 55), MathF.PI);
        });
        rig.World.SetObjectives(new ObjectivesMessage
        {
            Objectives = [new ObjectiveInfo { Id = 1, Primitive = "hold_zone", X = 63, Y = 43, Z = 5, Radius = 2.5f, OwnerTeam = 1 }],
        });
        int maxOn = 0;
        float minGap = float.MaxValue;
        HashSet<uint> reached = [];
        rig.AfterTick = r =>
        {
            List<SimPlayer> on = [.. climbers.Where(p => p.Step.OnLadder)];
            maxOn = Math.Max(maxOn, on.Count);
            for (int i = 0; i < on.Count; i++)
                for (int j = i + 1; j < on.Count; j++)
                    if (on[i].Step.Link.Up == on[j].Step.Link.Up)
                        minGap = MathF.Min(minGap, MathF.Abs(on[i].Z - on[j].Z));
            foreach (SimPlayer p in climbers)
                if (p.Z > 4.5f)
                    reached.Add(p.Id);
        };
        rig.Run(30 * 60, r => reached.Count == climbers.Count);
        Assert.True(reached.Count == climbers.Count, $"reached the top: {reached.Count} of {climbers.Count}; climbs {rig.World.Stats.LadderClimbs}, waits {rig.World.Stats.LadderWaitTicks}, give-ups {rig.World.Stats.LadderGiveUps}");
        Assert.InRange(maxOn, 1, 2);
        Assert.True(minGap >= 1.8f || minGap == float.MaxValue, $"two climbers {minGap:F2} m apart");
        Assert.True(rig.World.Stats.LadderClimbs >= 4);
    }

    /// <summary>A bot shot low on a ladder and badly hurt lets go and makes for cover, rather than climbing on to die on the rungs.</summary>
    [Fact]
    public void A_bot_shot_low_on_a_ladder_lets_go_and_seeks_cover()
    {
        GridMap map = TraversalArena.Map(TraversalArena.Spec(), out _);
        SimPlayer? bot = null, shooter = null;
        Rig rig = Build(map, 5, sim =>
        {
            bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(57, 43), 0f);
            shooter = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(40, 30), 0f);
        }, verbs: true);
        rig.World.SetObjectives(new ObjectivesMessage
        {
            Objectives = [new ObjectiveInfo { Id = 1, Primitive = "hold_zone", X = 63, Y = 43, Z = 5, Radius = 2.5f, OwnerTeam = 1 }],
        });
        rig.Run(30 * 20, r => bot!.Step.OnLadder && bot.Z > 1.0f);
        Assert.True(bot!.Step.OnLadder, "got on the ladder");
        Assert.InRange(bot.Z, 1.0f, 2.4f);
        bot.Health = 30f; // badly hurt
        bool hit = false;
        rig.BeforeTick = r =>
        {
            if (hit)
                return;
            hit = true;
            r.Events.Add(new EventRecord { Kind = EventKind.Damage, A = bot.Id, B = shooter!.Id, X = -1, Y = 0, Z = 0, Value = 20 });
        };
        bool letGo = false;
        rig.Run(30 * 3, r =>
        {
            letGo |= !bot.Step.OnLadder && bot.Z < 4f;
            return letGo && r.World.Stats.LadderBails > 0;
        });
        Assert.Equal(1, rig.World.Stats.LadderBails);
        Assert.True(letGo, $"still on the ladder at z {bot.Z:F2}");
        rig.Run(30 * 2);
        Agent a = rig.World.Agents[0];
        Assert.True(a.Goal == Goal.Cover || a.HasCover || rig.World.Stats.CoverTaken > 0 || rig.World.Stats.CoverNone > 0, $"goal {a.Goal}");
    }

    /// <summary>A bot whose goal is beyond the 0.9 m wall vaults it when the game has "vault", and walks round its end when it does not.</summary>
    [Fact]
    public void Bots_vault_low_cover_with_the_action_and_walk_round_without_it()
    {
        GridMap map = TraversalArena.Map(TraversalArena.Spec(), out _);
        (int Vaults, float MaxY, bool Arrived, float Seconds) Cross(bool withVault)
        {
            SimPlayer? bot = null;
            Rig rig = Build(map, 3, sim =>
            {
                bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(22, 10), 0f);
                sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(120, 55), MathF.PI);
            }, traversal: withVault);
            rig.World.SetObjectives(new ObjectivesMessage
            {
                Objectives = [new ObjectiveInfo { Id = 1, Primitive = "hold_zone", X = 40, Y = 10, Z = 0, Radius = 3, OwnerTeam = 1 }],
            });
            float maxY = 0;
            int ticks = 0;
            rig.AfterTick = r =>
            {
                maxY = MathF.Max(maxY, bot!.Position.Y);
                ticks++;
            };
            rig.Run(30 * 60, r => bot!.Position.X > 37f);
            return (rig.World.Stats.Vaults > 0 ? (int)rig.World.Stats.Vaults : bot!.Vaults, maxY, bot!.Position.X > 37f, ticks / 30f);
        }
        var over = Cross(withVault: true);
        Assert.True(over.Arrived, "got there over the wall");
        Assert.True(over.Vaults >= 1, "pressed vault");
        Assert.True(over.MaxY < 40f, $"no detour round the wall's end: max y {over.MaxY:F1}");
        var round = Cross(withVault: false);
        Assert.True(round.Arrived, "got there round the wall");
        Assert.Equal(0, round.Vaults);
        Assert.True(round.MaxY > 49f, $"walked round the wall's end: max y {round.MaxY:F1}");
        Assert.True(over.Seconds < round.Seconds, $"the vault is quicker: {over.Seconds:F1} s against {round.Seconds:F1} s");
    }

    /// <summary>
    /// Water: near the bridge a bot crosses by it; far from it, it swims, never firing,
    /// crouching or going prone in the water; shot at mid-channel, it makes for the shore
    /// away from the shooter.
    /// </summary>
    [Fact]
    public void Bots_take_the_bridge_swim_when_they_must_and_make_for_shore_under_fire()
    {
        GridMap map = TraversalArena.Map(TraversalArena.Spec(), out _);
        // Near the bridge: no swimming.
        SimPlayer? walker = null;
        Rig rig = Build(map, 9, sim =>
        {
            walker = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(74, 48), 0f);
            sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(125, 5), MathF.PI);
        });
        rig.World.SetObjectives(new ObjectivesMessage { Objectives = [new ObjectiveInfo { Id = 1, Primitive = "hold_zone", X = 98, Y = 48, Z = 0, Radius = 3, OwnerTeam = 1 }] });
        rig.Run(30 * 40, r => walker!.Position.X > 95f);
        Assert.True(walker!.Position.X > 95f, "crossed");
        Assert.Equal(0, walker.SwimTicks);

        // Far from it: a swim, with no gun, crouch or prone in the water.
        SimPlayer? swimmer = null;
        rig = Build(map, 9, sim =>
        {
            swimmer = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(74, 6), 0f);
            sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(125, 58), MathF.PI);
        }, verbs: true);
        rig.World.SetObjectives(new ObjectivesMessage { Objectives = [new ObjectiveInfo { Id = 1, Primitive = "hold_zone", X = 98, Y = 6, Z = 0, Radius = 3, OwnerTeam = 1 }] });
        int badInWater = 0;
        rig.AfterTick = r =>
        {
            if (swimmer!.Swimming && (swimmer.Held & (Simulation.BitFire | Simulation.BitCrouch | Simulation.BitProne | Simulation.BitSprint)) != 0)
                badInWater++;
        };
        rig.Run(30 * 40, r => swimmer!.Position.X > 95f);
        Assert.True(swimmer!.Position.X > 95f, $"swam across: at x {swimmer.Position.X:F1}");
        Assert.True(swimmer.SwimTicks > 30, $"swam: {swimmer.SwimTicks} ticks");
        Assert.True(rig.World.Stats.SwimTicks > 0);
        Assert.Equal(0, badInWater);

        // Shot mid-channel from the far bank: back to the near shore.
        SimPlayer? target = null, shooter = null;
        rig = Build(map, 13, sim =>
        {
            target = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(74, 20), 0f);
            shooter = sim.AddPlayer(PlayerKind.Dummy, 1, new Vector2(110, 20), MathF.PI);
        });
        rig.World.SetObjectives(new ObjectivesMessage { Objectives = [new ObjectiveInfo { Id = 1, Primitive = "hold_zone", X = 100, Y = 20, Z = 0, Radius = 3, OwnerTeam = 1 }] });
        rig.Run(30 * 30, r => target!.Swimming && target.Position.X > 84.5f);
        Assert.True(target!.Swimming, "in the water");
        float shotAtX = target.Position.X;
        rig.BeforeTick = r =>
        {
            if (r.Sim.Tick % 20 == 0 && target.Swimming)
                r.Events.Add(new EventRecord { Kind = EventKind.Damage, A = target.Id, B = shooter!.Id, X = 1, Y = 0, Z = 0, Value = 5 });
        };
        rig.Run(30 * 10, r => !target.Swimming);
        Assert.True(rig.World.Stats.SwimShoreEscapes >= 1);
        Assert.True(target.Position.X < 81f, $"back to the near shore (away from the shooter), shot at x {shotAtX:F1}, now at x {target.Position.X:F1}");
    }

    /// <summary>A map built without traversal descriptors has none of the new areas, and a world on it keeps the map's own filter (no overlay).</summary>
    [Fact]
    public void A_map_without_typed_links_is_untouched()
    {
        GridMap map = TraversalArena.Map(null, out NavMap nav);
        Assert.False(nav.HasArea(NavMap.LadderArea));
        Assert.False(nav.HasArea(NavMap.VaultArea));
        Assert.False(nav.HasArea(NavMap.SwimArea));
        Simulation sim = new(map, 1);
        sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 10));
        World world = new(1, sim.BuildManifest(), map, new BrainOptions { ForceFullFidelity = true, Seed = 1 });
        Assert.Null(world.NavOverlay);
        // A game without "vault" on a map with vault links gets a world filter that leaves them out.
        GridMap vaultMap = TraversalArena.Map(TraversalArena.Spec(), out _);
        Simulation vsim = new(vaultMap, 1);
        vsim.AddPlayer(PlayerKind.Bot, 0, new Vector2(10, 10));
        World vworld = new(1, vsim.BuildManifest(), vaultMap, new BrainOptions { ForceFullFidelity = true, Seed = 1 });
        Assert.NotNull(vworld.NavOverlay);
        Assert.False(vworld.NavOverlay!.Traversal.Allows(NavMap.VaultArea));
        Assert.True(vworld.NavOverlay.Traversal.Allows(NavMap.LadderArea));
    }
}
