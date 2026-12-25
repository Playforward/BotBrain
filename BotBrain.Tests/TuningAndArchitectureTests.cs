using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class TuningAndArchitectureTests
{
    private static Manifest BaseManifest(GridMap map) => new()
    {
        Title = "test-title",
        Build = "1",
        TickHz = 30,
        Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        Controls =
        [
            new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                Actions = ["fire", "sprint", "reload", "interact"],
                Look = new LookSpec(),
                Move = new MoveSpec(),
            },
        ],
        GoalKinds = [GoalKinds.InteractTarget],
    };

    [Fact]
    public void TuningProfile_defaults_and_empty_json_produce_identical_hashes()
    {
        TuningProfile direct = new();
        TuningProfile fromNull = TuningProfile.Load(null);
        TuningProfile fromEmpty = TuningProfile.LoadFromJson("{}");

        Assert.Equal(120f, direct.Perception.ViewRange);
        Assert.Equal(60f, direct.Perception.HearRange);
        Assert.Equal(15f, direct.Perception.FootstepRange);
        Assert.Equal(65f, direct.Perception.MinimapRange);
        Assert.Equal(8, direct.Objectives.SquadSize);
        Assert.Equal(5f, direct.Social.EntityEvictSeconds);

        string h0 = direct.ComputeHash();
        Assert.Equal(16, h0.Length);
        Assert.Equal(h0, fromNull.ComputeHash());
        Assert.Equal(h0, fromEmpty.ComputeHash());
    }

    [Fact]
    public void TuningProfile_merges_per_title_override_preserving_siblings()
    {
        string json = """
        {
          // global comment allowed
          "perception": {
            "view_range": 100.0,
            "close_sense": 7.0,
          },
          "social": {
            "lone_wolf_space": 3.0
          },
          "titles": {
            "Arena-X": {
              "perception": {
                "view_range": 25.0
              }
            }
          }
        }
        """;

        string tempFile = Path.Combine(Path.GetTempPath(), $"bb-tuning-{Guid.NewGuid():N}.json");
        File.WriteAllText(tempFile, json, Encoding.UTF8);
        try
        {
            TuningProfile global = TuningProfile.Load(tempFile, "other-game");
            Assert.Equal(100f, global.Perception.ViewRange);
            Assert.Equal(7f, global.Perception.CloseSense);
            Assert.Equal(3f, global.Social.LoneWolfSpace);
            Assert.Null(global.Titles);

            TuningProfile arena = TuningProfile.Load(tempFile, "arena-x");
            Assert.Equal(25f, arena.Perception.ViewRange);
            Assert.Equal(7f, arena.Perception.CloseSense);
            Assert.Equal(3f, arena.Social.LoneWolfSpace);
            Assert.Null(arena.Titles);

            Assert.NotEqual(global.ComputeHash(), arena.ComputeHash());
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void TuningProfile_view_range_override_changes_spotting_and_records_hash()
    {
        GridMap map = MapGenerator.Generate(5, 128, buildings: false);
        string recDir = Path.Combine(Path.GetTempPath(), $"bb-p2-rec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(recDir);
        try
        {
            bool CanSpotAt30m(TuningProfile tuning, string? recordDir, out string tuningHash)
            {
                World world = new(1, BaseManifest(map), map, new BrainOptions
                {
                    ForceFullFidelity = true,
                    Seed = 7,
                    Tuning = tuning,
                    RecordDirectory = recordDir,
                });
                tuningHash = world.TuningHash;
                world.AddAgent(0, 0);
                Agent bot = world.Agents[0];

                ObserveFrame obs = new() { EntityCount = 2, AgentCount = 1 };
                ActFrame act = new();
                bool saw = false;
                for (uint t = 0; t < 45; t++)
                {
                    obs.Tick = t;
                    obs.TimeMs = t * 1000 / 30;
                    obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 64, Z = map.GroundAt(new Vector2(20, 64)), Yaw = 0, Health = 100 };
                    obs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | EntityFlags.Firing, X = 50, Y = 64, Z = map.GroundAt(new Vector2(50, 64)), Yaw = MathF.PI, Health = 100 };
                    obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
                    world.Tick(obs, act);
                    if (bot.Perception.Tracks.Any(tr => tr.Entity == 2 && tr.State != TrackState.Free))
                        saw = true;
                }
                string? recPath = world.RecordingPath;
                world.Close();

                if (recPath is not null)
                {
                    using FileStream fs = File.OpenRead(recPath);
                    using GZipStream gz = new(fs, CompressionMode.Decompress);
                    using MemoryStream ms = new();
                    gz.CopyTo(ms);
                    byte[] bytes = ms.ToArray();
                    int hLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8, 4));
                    JsonElement header = JsonDocument.Parse(bytes.AsMemory(12, hLen)).RootElement;
                    Assert.Equal(tuningHash, header.GetProperty("tuning_hash").GetString());
                }
                return saw;
            }

            bool defaultSpotted = CanSpotAt30m(new TuningProfile(), recDir, out string defaultHash);
            TuningProfile shortSight = new();
            shortSight.Perception.ViewRange = 15f;
            bool shortSpotted = CanSpotAt30m(shortSight, null, out string shortHash);

            Assert.True(defaultSpotted);
            Assert.False(shortSpotted);
            Assert.NotEqual(defaultHash, shortHash);
        }
        finally
        {
            if (Directory.Exists(recDir))
                Directory.Delete(recDir, recursive: true);
        }
    }

    [Fact]
    public void Manifest_feature_flags_and_range_overrides_work()
    {
        GridMap map = MapGenerator.Generate(5, 128, buildings: false);
        Manifest custom = BaseManifest(map);
        custom.Teams.SquadSize = 4;
        custom.MinimapRangeM = 20f;
        custom.FootstepRangeM = 40f;

        World world = new(1, custom, map, new BrainOptions { ForceFullFidelity = true, Seed = 3 });
        Assert.False(world.Ctx.LeadershipActive);
        Assert.False(world.Ctx.FrontLineActive);
        Assert.False(world.Ctx.VehiclesActive);

        for (int s = 0; s < 8; s++)
            world.AddAgent(s, 0);
        Assert.All(world.Agents.GroupBy(a => a.Social.Squad), g => Assert.InRange(g.Count(), 1, 4));
        Assert.True(world.Agents.Select(a => a.Social.Squad).Distinct().Count() >= 2);

        // MinimapRangeM = 20 vs 50: shot 30 m away triggers NoteMinimap only when MinimapRangeM > 30.
        float FireHeatAfterShot(float minimapRangeM)
        {
            Manifest m = BaseManifest(map);
            m.Teams.SquadSize = 4;
            m.MinimapRangeM = minimapRangeM;
            m.FootstepRangeM = 40f;
            World w = new(1, m, map, new BrainOptions { ForceFullFidelity = true, Seed = 3 });
            w.AddAgent(0, 0);
            ObserveFrame obs = new() { Tick = 0, TimeMs = 0, EntityCount = 2, AgentCount = 1 };
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 30, Y = 64, Z = map.GroundAt(new Vector2(30, 64)), Yaw = 0, Health = 100 };
            obs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 60, Y = 64, Z = map.GroundAt(new Vector2(60, 64)), Yaw = MathF.PI, Health = 100 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            w.Tick(obs, new ActFrame());

            EventBatch shot = new() { Tick = 1 };
            shot.Add(new EventRecord { Kind = EventKind.Shot, A = 2, X = 60, Y = 64, Z = map.GroundAt(new Vector2(60, 64)) + 1.6f });
            w.OnEvents(shot);
            float heat = w.Shooter.FireHeatAt(0, new Vector2(60, 64));
            w.Close();
            return heat;
        }
        float heat20 = FireHeatAfterShot(20f);
        float heat50 = FireHeatAfterShot(50f);
        Assert.True(heat50 > heat20 + 0.15f, $"expected MinimapRangeM=50 heat ({heat50:F3}) > MinimapRangeM=20 ({heat20:F3}) + 0.15");

        // Setting repair objective enables FrontLineActive.
        world.SetGoals(new GoalsMessage
        {
            Goals = [new InteractTargetGoal { Id = 1, Tool = "repair", X = 40, Y = 64, Z = map.GroundAt(new Vector2(40, 64)), OwnerTeam = 0, Progress = 1f }],
        });
        Assert.True(world.Ctx.FrontLineActive);
        world.Close();

        // Abilities & Vehicles flags activate their modules.
        Manifest full = BaseManifest(map);
        full.KitCatalog.Add(KitEntrySpec.ForLeader(id: 1, effect: EffectKinds.Reveal, target: "entity", targets: ["person"], rank: Ranks.SquadLeader));
        full.Vehicles.Add(new VehicleSpec { Id = 0, Class = "wheeled", Seats = [new SeatSpec { Role = "passenger", Mode = "ride" }] });
        World fullWorld = new(2, full, map, new BrainOptions { ForceFullFidelity = true });
        Assert.True(fullWorld.Ctx.LeadershipActive);
        Assert.True(fullWorld.Ctx.VehiclesActive);
        fullWorld.Close();
    }

    [Fact]
    public void PersonaHash_is_deterministic_in_range_and_non_colliding()
    {
        for (ulong seed = 1; seed <= 20; seed++)
        {
            float a1 = PersonaHash.Float(seed, "gear_hesitation", 0.25f, 1.4f);
            float a2 = PersonaHash.Float(seed, "gear_hesitation", 0.25f, 1.4f);
            float b = PersonaHash.Float(seed, "follow_gap", 0.25f, 1.4f);
            Assert.Equal(a1, a2);
            Assert.InRange(a1, 0.25f, 1.4f);
            Assert.NotEqual(a1, b);

            ulong h0 = PersonaHash.Hash(seed, "way_in_lane", 0);
            ulong h1 = PersonaHash.Hash(seed, "way_in_lane", 1);
            Assert.NotEqual(h0, h1);

            int picked = PersonaHash.Int(seed, "way_deaths_need", 2, 3);
            Assert.InRange(picked, 2, 3);
        }
    }

    // ---- Wave 2: Components, SetGoal lifecycle, Arbitrators, DecisionEngine ----

    [Fact]
    public void Agent_components_own_and_reset_per_life_state()
    {
        Persona persona = Persona.Generate(42);
        Agent a = new(0, 0, persona);

        // Populate per-life fields in all 7 component structs and match-wide fields that must persist.
        a.Perception.Tracks[0] = new Track { State = TrackState.Visible, Entity = 99 };
        a.Perception.ThreatLookUntil = 50;
        a.Perception.PreAimUntil = 40;

        a.Combat.CoverDrive = 0.77f;
        a.Combat.Suppression = 6.5f;
        a.Combat.HasCover = true;
        a.Combat.PostKillUntil = 20;

        a.Nav.Path.Add(new Vector3(1, 2, 3));
        a.Nav.HasSteer = true;
        a.Nav.HasHoldPoint = true;
        a.Nav.Following = true;

        a.Objectives.Role = Role.Attacker;
        a.Objectives.KnownWaySite = 2;
        a.Objectives.Interacting = true;
        a.Objectives.HasPost = true;
        a.Objectives.ChargeSite = 1;

        a.Vehicle.MountVehicle = 10;
        a.Vehicle.MountSeat = 1;
        a.Vehicle.HasSeatCommand = true;
        a.Vehicle.DrivePhase = DrivePhase.Going;
        a.Vehicle.DrivePath.Add(new Vector3(4, 5, 6));

        a.Social.Party = 3;
        a.Social.LoneWolf = true;
        a.Social.Mood = Mood.Confident;
        a.Social.Edges[0] = new MindSystem.RelationEdge { Entity = 7, Friend = 0.8f };
        a.Social.EdgeCount = 1;
        a.Social.CompanyDrift = new Vector2(1, 0);
        a.Social.RegroupUntil = 30;

        a.Motor.LookStick = new Vector2(0.5f, -0.5f);
        a.Motor.FireHeld = true;
        a.Motor.SentNeutral = true;

        a.ResetForSpawn();

        // Per-life state reset cleanly
        Assert.Equal(TrackState.Free, a.Perception.Tracks[0].State);
        Assert.Equal(0, a.Perception.ThreatLookUntil);
        Assert.Equal(0, a.Perception.PreAimUntil);
        Assert.Equal(0f, a.Combat.Suppression);
        Assert.False(a.Combat.HasCover);
        Assert.Equal(0, a.Combat.PostKillUntil);
        Assert.Empty(a.Nav.Path);
        Assert.False(a.Nav.HasSteer);
        Assert.False(a.Nav.HasHoldPoint);
        Assert.False(a.Nav.Following);
        Assert.False(a.Objectives.Interacting);
        Assert.False(a.Objectives.HasPost);
        Assert.Equal(-1, a.Objectives.ChargeSite);
        Assert.Equal(0u, a.Vehicle.MountVehicle);
        Assert.Equal(-1, a.Vehicle.MountSeat);
        Assert.False(a.Vehicle.HasSeatCommand);
        Assert.Equal(DrivePhase.None, a.Vehicle.DrivePhase);
        Assert.Empty(a.Vehicle.DrivePath);
        Assert.Equal(default, a.Social.CompanyDrift);
        Assert.Equal(0, a.Social.RegroupUntil);
        Assert.Equal(default, a.Motor.LookStick);
        Assert.False(a.Motor.FireHeld);
        Assert.False(a.Motor.SentNeutral);

        // Match-wide identity/memory survives respawn
        Assert.Equal(0.77f, a.Combat.CoverDrive);
        Assert.Equal(Role.Attacker, a.Objectives.Role);
        Assert.Equal(2, a.Objectives.KnownWaySite);
        Assert.Equal(3, a.Social.Party);
        Assert.True(a.Social.LoneWolf);
        Assert.Equal(Mood.Confident, a.Social.Mood);
        Assert.Equal(0.8f, a.Social.Edges[0].Friend);
    }

    [Fact]
    public void SetGoal_cleans_up_leaving_goal_state_and_prevents_orphaned_camp()
    {
        GridMap map = new("camp-test", 64, 64, 1f, new byte[64 * 64],
            [new MapPoint(MapPointKind.Vantage, 255, 0, new Vector2(30, 30), 2f)]);
        World world = new(1, BaseManifest(map), map, new BrainOptions { ForceFullFidelity = true });
        world.AddAgent(0, 0);
        Agent a = world.Agents[0];
        world.SetGoals(new GoalsMessage());

        // Leaving Objective clears Interacting; leaving Guard clears HasPost.
        world.Ctx.SetGoal(a, Goal.Objective);
        a.Objectives.Interacting = true;
        world.Ctx.SetGoal(a, Goal.Guard);
        Assert.False(a.Objectives.Interacting);
        a.Objectives.HasPost = true;
        world.Ctx.SetGoal(a, Goal.Roam);
        Assert.False(a.Objectives.HasPost);

        // CampSpot == -1 prevents orphaned Goal.Camp.
        a.Camping.Spot = -1;
        world.Ctx.SetGoal(a, Goal.Camp);
        Assert.Equal(Goal.None, a.Goal);

        // Camp -> Engage preserves CampSpot; Camp -> Roam releases CampSpot.
        a.Camping.Spot = 0;
        world.Ctx.SetGoal(a, Goal.Camp);
        Assert.Equal(Goal.Camp, a.Goal);
        world.Ctx.SetGoal(a, Goal.Engage);
        Assert.Equal(Goal.Engage, a.Goal);
        Assert.Equal(0, a.Camping.Spot);

        world.Ctx.SetGoal(a, Goal.Camp);
        Assert.Equal(Goal.Camp, a.Goal);
        world.Ctx.SetGoal(a, Goal.Roam);
        Assert.Equal(Goal.Roam, a.Goal);
        Assert.Equal(-1, a.Camping.Spot);
        world.Close();
    }

    [Fact]
    public void Arbitrators_resolve_gaze_and_movement_by_priority()
    {
        Persona persona = Persona.Generate(11);
        Agent a = new(0, 0, persona);

        GazeArbitrator gaze = default;
        gaze.Submit(GazePriority.IdleWatch, GazeSource.IdleWatch, new Vector3(1, 0, 1));
        gaze.Submit(GazePriority.QuirkGlance, GazeSource.QuirkLookBack, new Vector3(-1, 0, 1), suppressSprint: true);
        gaze.Submit(GazePriority.CombatAim, GazeSource.CombatAim, new Vector3(10, 5, 1), yawRate: 0.4f);
        gaze.Submit(GazePriority.TaskLook, GazeSource.TaskLook, new Vector3(2, 2, 1)); // lower than CombatAim: ignored
        gaze.Submit(GazePriority.EmergencyThreat, GazeSource.ThreatLook, new Vector3(0, 8, 1), suppressSprint: true);

        Intent intent = new() { Sprint = true };
        gaze.ApplyTo(ref intent, a);
        Assert.True(intent.HasLook);
        Assert.Equal(new Vector3(0, 8, 1), intent.LookPoint);
        Assert.Equal(GazeSource.ThreatLook, a.Trace.LastGazeSource);
        Assert.False(intent.Sprint);

        MovementArbitrator move = default;
        move.Submit(MovePriority.TaskMove, MoveSource.TaskMove, new Vector2(1, 0), 0.7f, sprint: false);
        move.Submit(MovePriority.PauseBeat, MoveSource.SpawnBeat, default, 0f, sprint: false, resetStuck: true);
        move.Submit(MovePriority.CombatFootwork, MoveSource.CombatFootwork, new Vector2(0, 1), 0.9f, sprint: false);
        move.Submit(MovePriority.StrikeDodge, MoveSource.StrikeDodge, new Vector2(-1, 0), 1f, sprint: true, cancelInteract: true, resetStuck: true);

        intent.Interact = true;
        move.ApplyTo(ref intent, a, new Vector2(5, 6), 12.0);
        Assert.Equal(new Vector2(-1, 0), intent.Move);
        Assert.Equal(1f, intent.Speed);
        Assert.True(intent.Sprint);
        Assert.False(intent.Interact);
        Assert.Equal(new Vector2(5, 6), a.Nav.StuckReference);
        Assert.Equal(MoveSource.StrikeDodge, a.Trace.LastMoveSource);
    }

    [Fact]
    public void DecisionEngine_picks_highest_candidate_and_applies_hysteresis()
    {
        Span<GoalCandidate> candidates =
        [
            new GoalCandidate { Goal = Goal.Repair, Score = 0.50f, IntPayload = 2 },
            new GoalCandidate { Goal = Goal.Objective, Score = 0.60f },
            new GoalCandidate { Goal = Goal.Camp, Score = 0.70f },
        ];

        // Default hysteresis = 1.0 picks Camp (0.70)
        int defaultWinner = DecisionEngine.PickBest(candidates, Goal.Objective, 1.0f);
        Assert.Equal(2, defaultWinner);

        // Raised hysteresis = 1.3 keeps Objective (0.60 * 1.3 = 0.78 > 0.70)
        int stickyWinner = DecisionEngine.PickBest(candidates, Goal.Objective, 1.3f);
        Assert.Equal(1, stickyWinner);

        // AgentBias applies Holder + Defender multipliers cleanly on a neutral archetype
        Persona holderPersona = Persona.Generate(Enumerable.Range(1, 5000)
            .Select(i => (ulong)i)
            .First(s => Persona.Generate(s) is { Cast: CastKind.Holder, Archetype: PlayArchetype.Wildcard }));
        Agent holder = new(0, 0, holderPersona) { Objectives = { Role = Role.Defender } };
        AgentBias bias = DecisionEngine.ComputeBias(holder, new TuningProfile(), moodHoldMult: 1f);
        Assert.Equal(0.3f, bias.ChaseMult, 3);
        Assert.Equal(0.2f, bias.HuntMult, 3);
        Assert.Equal(1.4f, bias.CampMult, 3);
        Assert.Equal(0.75f, bias.ObjectiveMult, 3);
    }

    // ---- Wave 3: World subsystems (EntityStore, HumanMotor, SocialSystem, MatchRecorder) & 2 RNG streams ----

    [Fact]
    public void EntityStore_ingests_queries_spatial_buckets_and_evicts_stale_transients()
    {
        GridMap map = MapGenerator.Generate(1, 128, buildings: false);
        World world = new(1, BaseManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 5 });
        EntityStore store = world.Entities;

        ObserveFrame frame = new() { Tick = 0, TimeMs = 0, EntityCount = 2 };
        frame.Entities[0] = new EntityRecord { Id = 10, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 40, Y = 40, Z = 0 };
        frame.Entities[1] = new EntityRecord { Id = 20, Kind = EntityKind.Projectile, Team = 1, Flags = EntityFlags.None, X = 44, Y = 40, Z = 0 };
        world.Tick(frame, new ActFrame());
        Assert.Equal(2, store.Count);

        int found = store.QueryNear(new Vector2(40, 40), 10f);
        Assert.Equal(1, found); // only living player is in the spatial hash
        Assert.Equal(10u, store.Entities[store.Near[0]].Id);

        // Projectile disappears from subsequent ticks and is evicted after EntityEvictSeconds.
        ObserveFrame later = new() { Tick = 2, TimeMs = 10000, EntityCount = 1 };
        later.Entities[0] = frame.Entities[0];
        store.IngestEntities(later, now: 10.0);
        store.EvictIfDue(world, tick: 2, now: 10.0, evictInterval: 1.0, evictSeconds: 5f);
        Assert.Equal(1, store.Count);
        Assert.True(store.Index.ContainsKey(10u));
        Assert.False(store.Index.ContainsKey(20u));
        world.Close();
    }

    [Fact]
    public void HumanMotor_inverts_stick_curve_smooths_spring_and_delays_trigger()
    {
        LookTuning tune = LookTuning.Of(new LookSpec { MaxTurnDegS = 220f, MaxPitchDegS = 140f, Deadzone = 0.1f, CurveExponent = 2f });
        Assert.Equal(0f, HumanMotor.StickFor(0f, tune.MaxTurn, tune), 4);
        Assert.Equal(1f, HumanMotor.StickFor(tune.MaxTurn, tune.MaxTurn, tune), 4);
        Assert.True(HumanMotor.StickFor(-tune.MaxTurn * 0.5f, tune.MaxTurn, tune) < -0.5f);

        Persona p = Persona.Generate(77);
        Agent a = new(0, 0, p);
        a.Intent = new Intent { HasLook = true, LookPoint = new Vector3(20f, 30f, 1.6f), Fire = true };
        EntityRecord me = new() { Id = 1, Kind = EntityKind.Player, Flags = EntityFlags.Alive, X = 0f, Y = 0f, Z = 0f, Yaw = 0f, Pitch = 0f };

        HumanMotor motor = new();
        ActRecord act = default;
        ActionBits bits = new(1u, 1u, 2u, 4u, 8u, 16u, 0u, 0u, 0u, 0u, 0u, 0u);
        motor.Step(a, ref me, dt: 1f / 30f, now: 0.0, tick: 1, ref act, tune, bits);
        Assert.Equal(1u, act.FromTick);
        // Trigger latency prevents frame-0 instant fire, while sustained fire engages within ~0.15 s.
        Assert.Equal(0u, act.Held & 1u);
        Assert.True(a.Motor.LookStick.LengthSquared() > 0f);

        motor.Step(a, ref me, dt: 1f / 30f, now: 0.25, tick: 8, ref act, tune, bits);
        Assert.Equal(1u, act.Held & 1u);
    }

    [Fact]
    public void SocialSystem_computes_mood_based_social_bias()
    {
        GridMap map = MapGenerator.Generate(1, 64, buildings: false);
        TuningProfile tuning = new(); // the older moods, by themselves: EmotionEngineTests has what took their place
        tuning.Individuality.UnifiedEmotions = false;
        World world = new(1, BaseManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 9, Tuning = tuning });
        world.AddAgent(0, 0);
        Agent a = world.Agents[0];

        a.Social.Mood = Mood.Steady;
        a.Spawn.Lives = 3;
        SocialBias steady = world.Social.ComputeBias(world, a);
        Assert.Equal(1f, steady.HoldMult, 3);
        Assert.Equal(1f, steady.DuckMult, 3);

        a.Social.Mood = Mood.Reckless;
        a.Social.MoodStrength = 1f;
        SocialBias reckless = world.Social.ComputeBias(world, a);
        Assert.Equal(1.25f, reckless.HoldMult, 3);
        Assert.Equal(1.70f, reckless.DuckMult, 3);

        a.Social.Mood = Mood.Sulky;
        SocialBias sulky = world.Social.ComputeBias(world, a);
        Assert.Equal(0.85f, sulky.HoldMult, 3);
        Assert.Equal(0.75f, sulky.DuckMult, 3);
        world.Close();
    }

    [Fact]
    public void MatchRecorder_writes_valid_header_with_tuning_hash_and_blocks()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"bb-mr-{Guid.NewGuid():N}");
        MatchRecorder recorder = new();
        byte[] header = Encoding.UTF8.GetBytes("""{"title":"test","tuning_hash":"0123456789abcdef"}""");
        byte[] raster = [1, 2, 3, 4];
        byte[] lower = [0, 5, 0, 5];
        recorder.Start(dir, header, raster, lower, "test", "map", worldId: 3);
        Assert.True(recorder.IsActive);
        Assert.NotNull(recorder.RecordingPath);
        recorder.WriteJson(1, new { slot = 0, name = "Alpha" });
        Span<byte> buf = recorder.GetBuffer(16);
        buf[0] = 3;
        BinaryPrimitives.WriteInt32LittleEndian(buf[1..], 4);
        buf[5] = 42;
        recorder.WriteBlock(9);
        string path = recorder.RecordingPath!;
        recorder.Dispose();

        try
        {
            using FileStream fs = File.OpenRead(path);
            using GZipStream gz = new(fs, CompressionMode.Decompress);
            using MemoryStream ms = new();
            gz.CopyTo(ms);
            byte[] data = ms.ToArray();
            Assert.Equal(MatchRecorder.RecordingMagic, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4)));
            Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4)));
            int len = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8, 4));
            Assert.Contains("0123456789abcdef", Encoding.UTF8.GetString(data, 12, len));
            Assert.Equal(MatchRecorder.BlockFloors, data[12 + len + raster.Length]);
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Agent_exposes_PersonaRng_and_SimRng_only()
    {
        Persona p = Persona.Generate(19);
        Agent a = new(0, 0, p);
        float draw1 = a.PersonaRng.NextFloat();
        float draw2 = a.SimRng.NextFloat();
        Assert.InRange(draw1, 0f, 1f);
        Assert.InRange(draw2, 0f, 1f);

        string[] rngFieldNames = typeof(Agent).GetFields(
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Where(f => f.FieldType == typeof(Rng))
            .Select(f => f.Name)
            .OrderBy(n => n)
            .ToArray();
        Assert.Equal(["PersonaRng", "SimRng"], rngFieldNames);
    }
}
