using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>
/// Attack commitment under fire — stick plant/defuse, broadened push cues
/// (smoke, flash, room-clear kill, wave critical mass), fight-while-advancing assault footwork,
/// single-bot refusal isolation, and personality preservation.
/// </summary>
public sealed class AttackCommitmentTests
{
    private const int SmokeItem = 40, FlashItem = 41, FragItem = 42;

    private static GridMap OpenMap(int sizeM = 160)
    {
        const float cellSize = 2f;
        int w = sizeM / 2;
        byte[] blocked = new byte[w * w];
        for (int x = 0; x < w; x++)
            blocked[x] = blocked[(w - 1) * w + x] = 1;
        for (int y = 0; y < w; y++)
            blocked[y * w] = blocked[y * w + w - 1] = 1;
        List<MapPoint> points =
        [
            new MapPoint(MapPointKind.Spawn, 0, 1, new Vector2(20, 80), 3f, 0f),
            new MapPoint(MapPointKind.Spawn, 1, 2, new Vector2(140, 80), 3f, MathF.PI),
        ];
        return new GridMap("commit-test", w, w, cellSize, blocked, points);
    }

    private static Manifest CommitManifest(GridMap map, params ItemSheet[] items) => new()
    {
        Title = "commit-test",
        Build = "1",
        TickHz = 30,
        LookOutput = "stick",
        Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
        Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        GoalKinds = [GoalKinds.InteractTarget],
        KitCatalog =
        [
            new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit(),
            .. items.Select(i => i.ToKit()),
        ],
        Controls =
        [
            new ControlContract
            {
                ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                Actions = ["fire", "sprint", "reload", "crouch", "prone", "aim", "interact", "use_item"],
                Look = new LookSpec(),
                Move = new MoveSpec { WalkMS = 4.2f, SprintMS = 6.5f, CrouchMS = 2.0f },
            },
        ],
    };

    private static ulong SeedFor(Func<Persona, bool> pick, int slot = 0)
    {
        for (ulong s = 1; s < 60000; s++)
            if (pick(Persona.Generate(s * 1000003UL + (ulong)slot * 7919UL + 17)))
                return s;
        throw new InvalidOperationException("no matching persona seed found");
    }

    private static GoalsMessage SingleSite(float x = 80, float y = 80, int owner = 1, float radius = 3f) => new()
    {
        Goals = [new InteractTargetGoal { Id = 0, X = x, Y = y, Z = 0, Radius = radius, OwnerTeam = owner, Progress = 1f }],
    };

    private static void Step(World world, ObserveFrame obs, ActFrame act, int ticks, ref int tick)
    {
        for (int i = 0; i < ticks; i++, tick++)
        {
            obs.Tick = (uint)tick;
            obs.TimeMs = (uint)(tick * 1000 / 30);
            world.Tick(obs, act);
        }
    }

    [Fact]
    public void A_plant_begun_is_finished_whoever_comes_and_then_it_fights()
    {
        GridMap map = OpenMap();
        ulong seed = SeedFor(p => p.Cast != CastKind.StatPadder && p.Boldness > -0.3f);
        World world = new(1, CommitManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        world.SetGoals(SingleSite(80, 80, owner: 1, radius: 3f));

        world.AddAgent(0, 0);
        world.AddAgent(1, 0);
        Agent planter = world.Agents[0];
        Agent coverMate = world.Agents[1];
        planter.Objectives.Role = Role.Attacker;
        planter.Objectives.Site = 0;
        coverMate.Objectives.Role = Role.Attacker;
        coverMate.Objectives.Site = 0;

        Vector2 sitePos = new(80, 80);
        Vector2 matePos = new(76, 80);
        Vector2 farEnemyPos = new(115, 80); // 35 m away
        Vector2 closeEnemyPos = new(88, 80); // 8 m away

        ObserveFrame obs = new();
        ActFrame act = new();
        int tick = 0;

        void FillFrame(Vector2 enemyPos, byte planterHp = 254, float yaw = 0f)
        {
            obs.EntityCount = 3;
            obs.AgentCount = 2;
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = sitePos.X, Y = sitePos.Y, Z = 0, Yaw = yaw, Health = planterHp };
            obs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = matePos.X, Y = matePos.Y, Z = 0, Health = 254 };
            obs.Entities[2] = new EntityRecord { Id = 3, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = enemyPos.X, Y = enemyPos.Y, Z = 0, Health = 254 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            obs.Agents[1] = new AgentRecord { Slot = 1, Entity = 2, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
        }

        // Start planting without enemies in view.
        for (int i = 0; i < 15; i++, tick++)
        {
            obs.EntityCount = 2;
            obs.AgentCount = 2;
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = sitePos.X, Y = sitePos.Y, Z = 0, Health = 254 };
            obs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = matePos.X, Y = matePos.Y, Z = 0, Health = 254 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            obs.Agents[1] = new AgentRecord { Slot = 1, Entity = 2, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            Step(world, obs, act, 1, ref tick);
            tick--;
        }
        Assert.True(planter.Objectives.Interacting);
        Assert.Equal(Goal.Objective, planter.Goal);

        // Distant enemy appears 35 m away in view for 2.5 s -> planter sticks the plant!
        for (int i = 0; i < 75; i++, tick++)
        {
            FillFrame(farEnemyPos);
            Step(world, obs, act, 1, ref tick);
            tick--;
        }
        Assert.Equal(Goal.Objective, planter.Goal);
        Assert.True(planter.Objectives.Interacting, "planter aborted interact for an enemy 35 m away");
        Assert.True(planter.Intent.Interact);
        Assert.True(world.Stats.InteractStuck > 0, "expected InteractStuck to record sticking under distant fire");

        // The enemy closes to 8 m and hits it: it goes on, for as long as the work takes.
        EventBatch hit = new() { Count = 1 };
        for (int i = 0; i < 90; i++, tick++)
        {
            FillFrame(closeEnemyPos, planterHp: (byte)(254 - i));
            if (i % 20 == 10)
            {
                hit.Events[0] = new EventRecord { Kind = EventKind.Damage, A = 1, B = 3, Value = 7, X = 1, Y = 0 };
                world.OnEvents(hit);
            }
            Step(world, obs, act, 1, ref tick);
            tick--;
            Assert.True(planter.Goal == Goal.Objective && planter.Intent.Interact, $"let go after {i} ticks for an enemy at 8 m (goal {planter.Goal})");
        }
        Assert.Equal(0, world.Stats.InteractBailed);

        // Done: at them, at once.
        EventBatch done = new() { Count = 1 };
        done.Events[0] = new EventRecord { Kind = EventKind.Objective, A = 0, B = 0, Value = 1f };
        world.OnEvents(done);
        int ticks = 0;
        for (; ticks < 30 && planter.Goal != Goal.Engage; ticks++, tick++)
        {
            FillFrame(closeEnemyPos, planterHp: 160);
            Step(world, obs, act, 1, ref tick);
            tick--;
        }
        Assert.True(ticks <= 3, $"{ticks} ticks from done to fighting (goal {planter.Goal})");
        Assert.Equal(0, world.Stats.Faults);
    }

    /// <summary>
    /// The same for a charge on a structure, set on the other side's or pulled off its own: an enemy at 8 m does not take it
    /// off one it has begun, and the moment the charge is set or pulled it fights. On the way there it still fights.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)] // switched off: it lets go, as before 2026-12-29
    public void A_charge_begun_is_finished_whoever_comes_and_then_it_fights(bool defuse, bool finish)
    {
        GridMap map = OpenMap();
        TuningProfile tuning = new();
        tuning.Commit.FinishWork = finish;
        World world = new(1, CommitManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = SeedFor(p => p.Boldness > -0.3f), Tuning = tuning });
        int home = defuse ? 0 : 1;
        world.SetGoals(new GoalsMessage
        {
            Goals =
            [
                new InteractTargetGoal { Id = 0, X = 140, Y = 140, Z = 0, Radius = 3f, OwnerTeam = 1, Progress = 1f },
                new InteractTargetGoal { Id = 7, Tool = "repair", X = 80, Y = 80, Z = 0, Radius = 3f, OwnerTeam = home, Progress = 1f },
            ],
        });
        if (defuse)
            world.Shooter.OnRepairEvent(7, 1, 1f); // the other side set one
        world.AddAgent(0, 0);
        Agent worker = world.Agents[0];
        ObserveFrame obs = new();
        ActFrame act = new();
        int tick = 0;

        void Play(int ticks, bool enemy)
        {
            obs.EntityCount = enemy ? 2 : 1;
            obs.AgentCount = 1;
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 80, Y = 80, Z = 0, Health = 254 };
            obs.Entities[1] = new EntityRecord { Id = 3, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 88, Y = 80, Z = 0, Health = 254 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            Step(world, obs, act, ticks, ref tick);
        }

        Play(3, enemy: false);
        world.Ctx.SetGoal(worker, Goal.Charge);
        (worker.Objectives.ChargeSite, worker.Objectives.ChargeDefuse) = (0, defuse);
        Play(6, enemy: false);
        Assert.False(double.IsNaN(worker.Objectives.ChargeWorkSince), $"not at work (goal {worker.Goal})");
        for (int i = 0; i < 90; i++)
        {
            Play(1, enemy: true);
            if (!finish)
                continue;
            Assert.True(worker.Goal == Goal.Charge && worker.Intent.Interact, $"let go after {i} ticks for an enemy at 8 m (goal {worker.Goal})");
        }
        if (!finish)
        {
            Assert.Equal(Goal.Engage, worker.Goal);
            return;
        }
        Assert.True(world.Stats.InteractStuck > 0);
        world.Shooter.OnRepairEvent(7, 0, 1f); // set, or pulled
        int took = 0;
        for (; took < 30 && worker.Goal != Goal.Engage; took++)
            Play(1, enemy: true);
        Assert.True(took <= 3, $"{took} ticks from done to fighting (goal {worker.Goal})");
        Assert.Equal(0, world.Stats.Faults);
    }

    [Fact]
    public void Smoke_flash_and_room_clear_kill_trigger_push_cues_and_clear_backhold()
    {
        ItemSheet smoke = new() { Id = SmokeItem, Class = "", Use = "throw", Effects = ["smoke"], AreaM = 6f, ThrowMS = 18f, LoftDeg = 10f };
        ItemSheet flash = new() { Id = FlashItem, Class = "", Use = "throw", Effects = ["blind"], BlastM = 8f, EffectS = 2f, ThrowMS = 18f, LoftDeg = 10f };
        GridMap map = OpenMap();
        World world = new(1, CommitManifest(map, smoke, flash), map, new BrainOptions { ForceFullFidelity = true, Seed = 11 });
        world.SetGoals(SingleSite(90, 80, owner: 1));

        for (int i = 0; i < 6; i++)
        {
            world.AddAgent(i, 0);
            Agent a = world.Agents[i];
            if (a.P.Archetype == PlayArchetype.Camper || a.P.Cast == CastKind.StatPadder)
                continue;
            a.Objectives.Role = Role.Attacker;
            a.Objectives.Site = 0;
            a.Objectives.BackHold = true;
        }
        world.AddAgent(6, 1);
        Agent defender = world.Agents[6];
        defender.Objectives.Role = Role.Defender;
        defender.Objectives.Site = 0;

        ObserveFrame obs = new();
        ActFrame act = new();
        int tick = 0;
        void TickOnce(bool includeSmokeDeployable = false)
        {
            int idx = 0;
            for (int i = 0; i < 6; i++)
                obs.Entities[idx++] = new EntityRecord { Id = (uint)(i + 1), Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 60 + i, Y = 80, Z = 0, Health = 254 };
            obs.Entities[idx++] = new EntityRecord { Id = 7, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 95, Y = 80, Z = 0, Health = 254 };
            if (includeSmokeDeployable)
                obs.Entities[idx++] = new EntityRecord { Id = 99, Kind = EntityKind.Deployable, Team = 0, Flags = EntityFlags.Alive, X = 84, Y = 80, Z = 0, HeldItem = SmokeItem };
            obs.EntityCount = (ushort)idx;
            obs.AgentCount = 7;
            for (int i = 0; i < 7; i++)
                obs.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)(i + 1), ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            Step(world, obs, act, 1, ref tick);
        }

        TickOnce();

        // 1. Smoke deployable on site cues smoke surge.
        TickOnce(includeSmokeDeployable: true);
        // The next 1 Hz tick tells them (UpdateSmokePushCues); each takes it in when it next looks, 4 s at the most.
        for (int i = 0; i < 35 || i < 160 && world.Stats.PushSmoke == 0; i++)
            TickOnce(includeSmokeDeployable: true);
        Assert.True(world.Stats.PushSmoke > 0, "smoke cloud on Take site never cued PushSmoke");
        Assert.Contains(world.Agents.Where(a => a.Team == 0 && a.Objectives.Role == Role.Attacker), a => a.Objectives.PushCueUntil > world.Now && !a.Objectives.BackHold);

        // 2. Flash explosion on site cues ordnance push (multiple events to clear HabitFloat across candidates).
        for (int n = 0; n < 4; n++)
        {
            EventBatch flashBatch = new() { Count = 1 };
            flashBatch.Events[0] = new EventRecord { Kind = EventKind.Explosion, A = 1, C = FlashItem, X = 89, Y = 80, Z = 0, Value = 8f };
            world.OnEvents(flashBatch);
        }
        Assert.True(world.Stats.PushOrdnance > 0, "flash explosion on Take site never cued PushOrdnance");

        // 3. Room-clear kill inside site cues kill push: once what they were told before is behind them.
        for (int i = 0; i < 160; i++)
            TickOnce();
        for (int n = 0; n < 4; n++)
        {
            EventBatch killBatch = new() { Count = 1 };
            killBatch.Events[0] = new EventRecord { Kind = EventKind.Death, A = 7, B = 1, C = 1 };
            world.OnEvents(killBatch);
        }
        for (int i = 0; i < 160 && world.Stats.PushKill == 0; i++)
            TickOnce();
        Assert.True(world.Stats.PushKill > 0, "room-clear kill near Take site never cued PushKill");
    }

    [Fact]
    public void Wave_critical_mass_breaks_stalled_outer_crowd_into_site()
    {
        GridMap map = OpenMap();
        World world = new(1, CommitManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = 3 });
        world.SetGoals(SingleSite(90, 80, owner: 1));

        // 4 aggressive/rush-eligible attackers staged 25 m outside site (at x=65), nobody inside <10 m.
        for (int i = 0; i < 4; i++)
        {
            world.AddAgent(i, 0);
            Agent a = world.Agents[i];
            a.Objectives.Role = Role.Attacker;
            a.Objectives.Site = 0;
        }
        ObserveFrame obs = new();
        ActFrame act = new();
        int tick = 0;
        for (int t = 0; t < 10 * 30; t++)
        {
            obs.EntityCount = 4;
            obs.AgentCount = 4;
            for (int i = 0; i < 4; i++)
            {
                obs.Entities[i] = new EntityRecord { Id = (uint)(i + 1), Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 65, Y = 77 + i * 2, Z = 0, Health = 254 };
                obs.Agents[i] = new AgentRecord { Slot = (ushort)i, Entity = (uint)(i + 1), ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            }
            Step(world, obs, act, 1, ref tick);
            if (world.Stats.PushWave >= 2)
                break;
        }
        Assert.True(world.Stats.PushWave >= 2, $"expected wave critical-mass push for >=2 attackers, got {world.Stats.PushWave}");
        Assert.True(world.Agents.Count(a => a.Objectives.PushCueUntil > world.Now) >= 2);
    }

    [Fact]
    public void Fight_while_advancing_fires_back_while_closing_onto_site()
    {
        GridMap map = OpenMap();
        // Pick a skilled Rusher (Savvy >= 0.45, previously excluded by RusherDriving's mute/no-drive cutoff).
        ulong seed = SeedFor(p => MindSystem.MannerOf(p) == AttackManner.Rush && p.Savvy >= 0.55f && p.Cast != CastKind.StatPadder);
        World world = new(1, CommitManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        world.SetGoals(SingleSite(100, 80, owner: 1));

        world.AddAgent(0, 0);
        Agent rusher = world.Agents[0];
        rusher.Objectives.Role = Role.Attacker;
        rusher.Objectives.Site = 0;
        rusher.Objectives.PushCueUntil = 30.0; // active push

        Vector2 botPos = new(70, 80); // 30 m from site
        Vector2 enemyPos = new(92, 80); // 22 m ahead, on the site side
        ObserveFrame obs = new();
        ActFrame act = new();
        int tick = 0;
        bool fired = false;
        bool engaged = false;
        const float dt = 1f / 30f;

        for (int t = 0; t < 300; t++)
        {
            float yawToEnemy = MathF.Atan2(enemyPos.Y - botPos.Y, enemyPos.X - botPos.X);
            obs.EntityCount = 2;
            obs.AgentCount = 1;
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = botPos.X, Y = botPos.Y, Z = 0, Yaw = yawToEnemy, Health = 254 };
            obs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = enemyPos.X, Y = enemyPos.Y, Z = 0, Health = 254 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            Step(world, obs, act, 1, ref tick);

            if (rusher.Goal == Goal.Engage)
                engaged = true;
            if (rusher.Intent.Fire)
                fired = true;
            if (rusher.Intent.Move.LengthSquared() > 0.01f)
                botPos += Vector2.Normalize(rusher.Intent.Move) * rusher.Intent.Speed * 4.2f * dt;
            if (Vector2.Distance(botPos, new Vector2(100, 80)) < 9f && fired)
                break;
        }
        Assert.True(engaged, "skilled rusher never engaged visible defender");
        Assert.True(fired, "assault-advancing rusher never fired back while closing");
        Assert.True(world.Stats.AssaultAdvanceTicks > 0, "AssaultAdvanceTicks never incremented");
        Assert.True(Vector2.Distance(botPos, new Vector2(100, 80)) < 10f, $"rusher stalled at {Vector2.Distance(botPos, new Vector2(100, 80)):F1} m instead of closing < 10 m");
    }

    [Fact]
    public void Single_bot_refusal_does_not_lock_out_team()
    {
        GridMap map = OpenMap();
        ulong seed = 1;
        for (ulong s = 1; s < 60000; s++)
        {
            Persona p0 = Persona.Generate(s * 1000003UL + 0 * 7919UL + 17);
            Persona p1 = Persona.Generate(s * 1000003UL + 1 * 7919UL + 17);
            if (MindSystem.MannerOf(p0) != AttackManner.HangBack && p0.Cast != CastKind.StatPadder
                && MindSystem.MannerOf(p1) != AttackManner.HangBack && p1.Cast != CastKind.StatPadder)
            {
                seed = s;
                break;
            }
        }
        World world = new(1, CommitManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = seed });
        world.SetGoals(SingleSite(80, 80, owner: 1, radius: 3f));

        world.AddAgent(0, 0);
        world.AddAgent(1, 0);
        Agent worker1 = world.Agents[0];
        Agent worker2 = world.Agents[1];
        worker1.Objectives.Role = Role.Attacker;
        worker1.Objectives.Site = 0;
        worker2.Objectives.Role = Role.Attacker;
        worker2.Objectives.Site = 0;
        worker1.Wants.Agenda = worker2.Wants.Agenda = MatchAgenda.PlayToWin; // neither hangs back for the sake of its stats

        ObserveFrame obs = new();
        ActFrame act = new();
        int tick = 0;

        // Place worker1 at the console and worker2 5 m away; site never changes owner, so worker1 hits GiveUpWorkSeconds (12 s).
        bool worker1Started = false;
        bool worker1CooledDown = false;
        for (int t = 0; t < 16 * 30; t++)
        {
            obs.EntityCount = 2;
            obs.AgentCount = 2;
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 80, Y = 80, Z = 0, Health = 254 };
            obs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 75, Y = 80, Z = 0, Health = 254 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            obs.Agents[1] = new AgentRecord { Slot = 1, Entity = 2, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            Step(world, obs, act, 1, ref tick);
            worker1Started |= worker1.Objectives.Interacting;
            if (worker1.Objectives.InteractCooldownUntil > world.Now)
            {
                worker1CooledDown = true;
                break;
            }
        }
        Assert.True(worker1Started, "first worker never started interacting");
        Assert.True(worker1CooledDown, "first worker never hit personal InteractCooldownUntil after GiveUpWorkSeconds");
        Assert.Equal(0, world.Stats.Refusals);

        // Move worker2 onto the console: it must immediately step in and work it (not locked out!).
        bool worker2Started = false;
        for (int t = 0; t < 60; t++)
        {
            obs.EntityCount = 2;
            obs.AgentCount = 2;
            obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 74, Y = 80, Z = 0, Health = 254 };
            obs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 80, Y = 80, Z = 0, Health = 254 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            obs.Agents[1] = new AgentRecord { Slot = 1, Entity = 2, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            Step(world, obs, act, 1, ref tick);
            if (worker2.Objectives.Interacting && worker2.Intent.Interact)
            {
                worker2Started = true;
                break;
            }
        }
        Assert.True(worker2Started, "second attacker was locked out after single-bot refusal");
    }

    [Fact]
    public void Personality_preservation_keeps_campers_and_stat_protectors_from_rushing()
    {
        GridMap map = OpenMap();
        ulong camperSeed = SeedFor(p => p.Archetype == PlayArchetype.Camper);
        ulong statSeed = SeedFor(p => p.Cast == CastKind.StatPadder);

        World world = new(1, CommitManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = camperSeed });
        world.SetGoals(SingleSite(90, 80, owner: 1));
        world.AddAgent(0, 0);
        Agent camper = world.Agents[0];
        camper.Objectives.Role = Role.Attacker;
        camper.Objectives.Site = 0;

        ObserveFrame obs = new() { EntityCount = 1, AgentCount = 1 };
        obs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 65, Y = 80, Z = 0, Health = 254 };
        obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
        ActFrame act = new();
        int tick = 0;
        Step(world, obs, act, 5, ref tick);

        EventBatch blast = new() { Count = 1 };
        blast.Events[0] = new EventRecord { Kind = EventKind.Explosion, A = 1, C = FragItem, X = 89, Y = 80, Z = 0, Value = 6f };
        world.OnEvents(blast);

        Assert.Equal(0.0, camper.Objectives.PushCueUntil);
        Assert.False(world.Shooter.AssaultAdvancing(camper, new Vector2(65, 80)));

        // One who plays for the numbers, with nobody to cover it, finishes the work too (2026-12-29; it let go before), and fights then.
        World statWorld = new(1, CommitManifest(map), map, new BrainOptions { ForceFullFidelity = true, Seed = statSeed });
        statWorld.SetGoals(SingleSite(80, 80, owner: 1));
        statWorld.AddAgent(0, 0);
        Agent statPadder = statWorld.Agents[0];
        statPadder.Objectives.Role = Role.Attacker;
        statPadder.Objectives.Site = 0;
        statPadder.Objectives.BackNextDrawAt = double.MaxValue;

        ObserveFrame sObs = new();
        ActFrame sAct = new();
        int sTick = 0;
        for (int t = 0; t < 15; t++)
        {
            sObs.EntityCount = 1;
            sObs.AgentCount = 1;
            sObs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 80, Y = 80, Z = 0, Health = 254 };
            sObs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            if (t == 1)
            {
                statPadder.Objectives.BackHold = false;
                statPadder.Objectives.BackNextDrawAt = double.MaxValue;
            }
            Step(statWorld, sObs, sAct, 1, ref sTick);
        }
        Assert.True(statPadder.Objectives.Interacting);

        for (int t = 0; t < 150; t++)
        {
            sObs.EntityCount = 2;
            sObs.AgentCount = 1;
            sObs.Entities[0] = new EntityRecord { Id = 1, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 80, Y = 80, Z = 0, Health = 254 };
            sObs.Entities[1] = new EntityRecord { Id = 2, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive, X = 115, Y = 80, Z = 0, Vx = -3f, Health = 254 };
            sObs.Agents[0] = new AgentRecord { Slot = 0, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 30, AmmoReserve = 150 };
            Step(statWorld, sObs, sAct, 1, ref sTick);
            Assert.True(statPadder.Goal == Goal.Objective, $"let go after {t} ticks (goal {statPadder.Goal})");
        }
        Assert.True(statWorld.Stats.InteractStuck > 0);
        EventBatch taken = new() { Count = 1 };
        taken.Events[0] = new EventRecord { Kind = EventKind.Objective, A = 0, B = 0, Value = 1f };
        statWorld.OnEvents(taken);
        Step(statWorld, sObs, sAct, 3, ref sTick);
        Assert.Equal(Goal.Engage, statPadder.Goal);
    }
}
