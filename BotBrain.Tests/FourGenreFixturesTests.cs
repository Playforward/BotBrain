using System.Collections;
using System.Net.Sockets;
using System.Reflection;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>
/// Four games of four kinds said whole in protocol 1: the manifest, the goals, a frame, the answer and the seats of each go over a
/// real link and come out with every value they went in with. They are what the protocol was frozen on (V2-A): a field that no
/// longer fits one of them is a new version. A brain need not play them all to read them.
/// </summary>
public sealed class FourGenreFixturesTests
{
    public sealed record Game(string Name, Manifest Manifest, GoalsMessage Goals, ObserveFrame Observe, ActFrame Act, EventBatch Events, LoadoutStateMessage? Shop = null);

    private const float Tau = MathF.Tau;

    private static EntityRecord Thing(uint id, EntityKind kind, int team, float x, float y, float z, int appearance = 0, int health = 200, EntityFlags flags = EntityFlags.Alive) =>
        new() { Id = id, Kind = kind, Team = (byte)team, Flags = flags, X = x, Y = y, Z = z, Appearance = (ushort)appearance, Health = (byte)health, Yaw = id % 6, Vx = 1.5f, Vz = -0.25f };

    private static ObserveFrame Frame(EntityRecord[] entities, AgentRecord[] agents, ObserverRecord[]? observers = null)
    {
        observers ??= [];
        return new() { Tick = 900, TimeMs = 30_000, Entities = entities, EntityCount = entities.Length, Agents = agents, AgentCount = agents.Length, Observers = observers, ObserverCount = observers.Length };
    }

    private static ActFrame Answer(ActRecord[] records, params CommandRecord[] commands)
    {
        ActFrame act = new() { Tick = 900 };
        foreach (ActRecord r in records)
            act.Add(r);
        foreach (CommandRecord c in commands)
            act.AddCommand(c);
        return act;
    }

    private static EventBatch Happened(params EventRecord[] events)
    {
        EventBatch batch = new() { Tick = 900 };
        foreach (EventRecord e in events)
            batch.Add(e);
        return batch;
    }

    // ---- 1. A shooter with squads, leaders and vehicles

    private static Game Shooter()
    {
        Manifest m = new()
        {
            Title = "shooter", Build = "2.12", TickHz = 30, BodyKind = "server_side", Genres = ["shooter"], IdentityHidden = true, FootstepRangeM = 25, MinimapRangeM = 60,
            Space = new SpaceSpec
            {
                Kinds = [SpaceKinds.NavMesh3D, SpaceKinds.AirVolume3D, SpaceKinds.WaterSurface], Map = new MapRef { Id = "harbour", Hash = "c0ffee" }, GravityMS2 = 12,
                PlayAreas = [new PlayAreaSpec { Team = 1, Outline = [[0, 0], [300, 0], [300, 200.5f]] }],
                Barriers = [new BarrierSpec { Id = 1, X = 140, Y = 60, Z = 2, HalfX = 1, HalfY = 6, HalfZ = 4, Yaw = 0.5f, InitiallyBlocked = true, ObjectiveId = 7, BlocksSight = false }],
            },
            Controls =
            [
                new ControlContract
                {
                    ModeId = 0, Name = "foot_shooter", PerceptionMode = PerceptionModes.Fov3DLos, Actions = ["fire", "sprint", "aim", "reload", "crouch", "prone", "interact", TraversalActions.Vault, TraversalActions.Climb, "hook"],
                    Look = new LookSpec { MaxTurnDegS = 240, MaxPitchDegS = 150, Deadzone = 0.15f, CurveExponent = 1.8f, AimScale = 0.6f, AimAssist = true }, Body = new BodySpec { EyeM = 1.62f, ChestM = 1.2f },
                    Move = new MoveSpec { WalkMS = 4, SprintMS = 6.2f, CrouchMS = 1.9f, ClimbMS = 1.5f, SwimMS = 1.7f, ParachuteGlideMS = 11, ParachuteDescentMS = 4.5f, SprintForwardOnly = true },
                    Moves = [new MoveVerb { Id = "wings", Kind = MoveKinds.Glide, Action = "hook", Item = 14, CooldownS = 6, UpMS = 5, RunMS = 9, AirAccelMS2 = 3, AirMaxMS = 14, GravityMS2 = 6, SinkMS = 2.5f, DurationS = 8 }],
                },
                new ControlContract { ModeId = 3, Name = "gun_seat", Locomotion = Locomotions.Turret, Actions = ["fire"] },
                new ControlContract { ModeId = 2, Name = "apc_wheel", Locomotion = Locomotions.Tracked, Aiming = AimingKinds.None },
                new ControlContract { ModeId = 4, Name = "boat_wheel", Locomotion = Locomotions.Water, Aiming = AimingKinds.None },
                new ControlContract { ModeId = 5, Name = "helicopter", Locomotion = Locomotions.Air, Fly = new FlySpec { Hover = false, MinSpeedMs = 9, CeilingZ = 120 } },
                new ControlContract { ModeId = 6, Name = "bench", Locomotion = Locomotions.Ride, Aiming = AimingKinds.None },
            ],
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]], SquadSize = 8, FriendlyFireShare = 0.5f },
            KitCatalog =
            [
                new KitEntrySpec
                {
                    Id = 1, SlotKind = SlotKinds.Weapon, Class = "rifle", Label = "standard issue", Delivery = new DeliverySpec { Kind = DeliveryKinds.Hitscan, Fire = "auto", RangeM = [5, 80] },
                    Resource = new ResourceCostSpec { Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RecoilPitchDeg = 0.6f, RecoilYawDeg = 0.2f, RecoilRecoverS = 0.3f }, Effects = [new EffectSpec { Kind = EffectKinds.Damage, Amount = 32 }],
                },
                new KitEntrySpec
                {
                    Id = 2, SlotKind = SlotKinds.Weapon, Class = "lmg", Delivery = new DeliverySpec { Fire = "auto", RangeM = [0, 300] },
                    Resource = new ResourceCostSpec { Kind = CostKinds.Heat, Mag = 250, RoundsPerS = 15 }, Effects = [new EffectSpec { Kind = EffectKinds.Damage, Targets = ["person", "vehicle"] }],
                },
                new KitEntrySpec
                {
                    Id = 5, SlotKind = SlotKinds.Gear, Class = "thrown", Delivery = new DeliverySpec { Kind = DeliveryKinds.ArcThrow, BlastM = 9, BlastHalfM = 5, FuseS = 3, ThrowMS = 20, LoftDeg = 12, CastS = 0.6f },
                    Resource = new ResourceCostSpec { Kind = CostKinds.Charges, Count = 2 }, Effects = [new EffectSpec { Kind = EffectKinds.Damage, Targets = ["person"] }],
                },
                new KitEntrySpec
                {
                    Id = 6, SlotKind = SlotKinds.Gear, Class = "heal_tool", Delivery = new DeliverySpec { Kind = DeliveryKinds.Ally, ReachM = 2 }, Resource = new ResourceCostSpec { Kind = CostKinds.Cooldown, CooldownS = 7 },
                    Effects = [new EffectSpec { Kind = EffectKinds.Heal, Share = 1, DurationS = 8 }, new EffectSpec { Kind = EffectKinds.Revive }],
                },
                Gear(7, DeliveryKinds.Self, EffectKinds.Heal), Gear(8, DeliveryKinds.Structure, EffectKinds.Repair), Gear(9, DeliveryKinds.Projectile, EffectKinds.Damage), Gear(10, DeliveryKinds.ArcThrow, EffectKinds.Smoke),
                Gear(11, DeliveryKinds.ArcThrow, EffectKinds.Blind), Gear(12, DeliveryKinds.ArcThrow, EffectKinds.Gas), Gear(15, DeliveryKinds.GroundAoe, EffectKinds.Resupply),
                new KitEntrySpec { Id = 13, SlotKind = SlotKinds.Gear, Class = "deployable", Delivery = new DeliverySpec { Kind = DeliveryKinds.Place }, Resource = new ResourceCostSpec { Kind = CostKinds.Charges, Count = 3, MaxPlaced = 3 } },
                new KitEntrySpec { Id = 14, SlotKind = SlotKinds.Passive, Delivery = new DeliverySpec { Kind = DeliveryKinds.Passive, ReachM = 15 }, Effects = [new EffectSpec { Kind = EffectKinds.Jam }] },
                KitEntrySpec.ForLeader(50_001, EffectKinds.Order, "objective", Ranks.SquadLeader, cooldownS: 1),
                KitEntrySpec.ForLeader(50_002, EffectKinds.Reveal, "entity", Ranks.SquadLeader, cooldownS: 10, targets: ["vehicle"]),
                KitEntrySpec.ForLeader(50_003, EffectKinds.Damage, "point", Ranks.PlatoonLeader, cooldownS: 300, delayS: 9.2f, durationS: 3, radiusM: 30, damage: 150, teams: [0], label: "bombs"),
            ],
            StrikeSharedCooldownS = 45, GoalKinds = [GoalKinds.CaptureZone, GoalKinds.InteractTarget, GoalKinds.CarryItem, GoalKinds.ScoreRace], Capabilities = ["brain_seat_leave", "staggered_joins"], Callouts = ["enemy_spotted"],
            Progression = new ProgressionSpec
            {
                Mode = ProgressionModes.PreSpawn, SlotCount = 5, Budget = 34, AllowMidMatchEdit = true, CurrencyName = "credits",
                Categories =
                [
                    new LoadoutCategorySpec { Id = "gun", Role = LoadoutRoles.Primary, Min = 1 },
                    new LoadoutCategorySpec { Id = "sight", Role = LoadoutRoles.Attachment, ParentCategory = "gun", AttachSlot = "rail", Max = 2, Unique = false },
                    new LoadoutCategorySpec { Id = "hat", Role = LoadoutRoles.Headgear, IsProfileSlot = true },
                ],
                Catalog =
                [
                    new CatalogItemSpec
                    {
                        Id = "r1", Categories = ["gun"], Teams = [0], ManifestItemId = 1, BudgetCost = 9, UnlockLevel = 4, Price = 1200, SkillPointCost = 1, PurchaseGroup = "rifles", PrereqIds = ["r0"],
                        UnlockUsage = new UsageGateSpec { TargetId = "r0", Metric = "shots", Threshold = 50 }, UpgradeTiers = [new UpgradeTierSpec { Tier = 1, Price = 300, PowerBonus = 0.5f, Usage = new UsageGateSpec { TargetId = "r1", Threshold = 10 } }],
                        RequiredAwards = ["sharp"], CompatibleParents = ["x"], RequiredChildren = new Dictionary<string, string> { ["sight"] = "s1" }, ExclusiveGroup = "one", PowerTier = 2.5f, Tags = ["mid"], Label = "Rifle",
                    },
                ],
            },
            Vehicles =
            [
                new VehicleSpec
                {
                    Id = 1, Class = "tracked", Health = 1500, ReachM = 4, Doors = [[-3, 0]], DoorReachM = 1.5f, Drive = new DriveSpec { TopSpeedMs = 14, ReverseSpeedMs = 4, AccelMs2 = 2, BrakeMs2 = 5, TurnRadiusM = 7, MaxYawDegS = 40, LengthM = 6, WidthM = 2.8f },
                    Seats = [new SeatSpec { Role = "driver", Mode = "apc_wheel", Shielded = true }, new SeatSpec { Role = "gunner", Mode = "gun_seat", Gun = 0 }, new SeatSpec { Role = "passenger", Mode = "bench", Count = 6 }],
                    Guns = [new GunSpec { Items = [2], YawDeg = [-90, 90], PitchDeg = [-27, 41], ShotsToOverheat = 80, CoolS = 2, OverheatS = 5 }],
                },
                new VehicleSpec { Id = 2, Class = "air", Fly = new FlySpec { TopSpeedMs = 40, SideSpeedMs = 12, ClimbMs = 9, AccelMs2 = 7, TurnDegS = 70, PitchDeg = 20, LengthM = 12, WidthM = 11, HeightM = 4 } },
                new VehicleSpec { Id = 3, Class = "bunker", Moves = false, OccupantEffects = [EffectKinds.Heal, EffectKinds.Resupply] },
            ],
        };
        GoalsMessage goals = new()
        {
            Goals =
            [
                new CaptureZoneGoal { Id = 1, X = 40, Y = 60, Z = 2, Radius = 8, OwnerTeam = 0, Progress = 0.4f, Value = 0.7f },
                new InteractTargetGoal { Id = 7, X = 140, Y = 60, Z = 2, Radius = 2.5f, OwnerTeam = 1, Progress = 1, Requires = [1], Squads = [0, 3], Tool = "repair", Locked = true },
                new CarryItemGoal { Id = 8, X = 10, Y = 9, Radius = 4, AttachedEntity = 900, ByHand = true, ForTeam = 1 },
                new ScoreRaceGoal { Id = 9, Target = 75, TimeLeftS = 540 },
            ],
        };
        ObserveFrame f = Frame(
            [Thing(1, EntityKind.Player, 0, 30, 58, 2), Thing(2, EntityKind.Player, 1, 60, 61, 2, flags: EntityFlags.Alive | EntityFlags.Human | EntityFlags.Crouched | EntityFlags.Aiming), Thing(900, EntityKind.Vehicle, 0, 20, 50, 2, appearance: 1), Thing(901, EntityKind.Pickup, 255, 8, 8, 2)],
            [new AgentRecord { Slot = 4, Entity = 1, ControlMode = ControlMode.FootShooter, AmmoInMag = 22, AmmoReserve = 90, Cooldowns = 1 << 6, LockTarget = 2 }],
            [new ObserverRecord { Entity = 2, X = 60, Y = 61, Z = 3.6f, Yaw = 3.1f, Pitch = -0.1f, Fov = 1.4f, Spectating = 1 }]);
        ActFrame act = Answer([new ActRecord { Slot = 4, FromTick = 900, Axis0 = -200, Axis1 = 32767, Axis2 = 900, Axis3 = -40, Held = 0b101 }],
            new CommandRecord { Slot = 4, Kind = CommandKind.Ability, Id = 50_003, X = 60, Y = 61, Z = 2 }, new CommandRecord { Slot = 4, Kind = CommandKind.Seat, TargetEntity = 900, Y = SeatCommand.AnyGunner });
        return new("shooter", m, goals, f, act, Happened(new EventRecord { Kind = EventKind.Strike, A = 1, C = 50_003, X = 60, Y = 61, Z = 2, Value = 30 }));

        static KitEntrySpec Gear(ushort id, string delivery, string effect) => new()
        {
            Id = id, SlotKind = SlotKinds.Gear, Delivery = new DeliverySpec { Kind = delivery, AreaM = 6 }, Resource = new ResourceCostSpec { Kind = CostKinds.Cooldown, CooldownS = 1 }, Effects = [new EffectSpec { Kind = effect, DurationS = 5 }],
        };
    }

    // ---- 2. A racer: laps of a course, and a boost to spend

    private static Game Racer()
    {
        float[][] middle = [.. Enumerable.Range(0, 12).Select(i => new[] { 300 + 200 * MathF.Cos(Tau * i / 12), 300 + 120 * MathF.Sin(Tau * i / 12), 4 + i % 3, 7f })];
        Manifest m = new()
        {
            Title = "racer", TickHz = 60, BodyKind = "server_side", Genres = ["racing"],
            Space = new SpaceSpec { Kinds = [SpaceKinds.SplineTrack2D], Track = new TrackSpec { Centre = [.. middle], Closed = true } },
            Controls =
            [
                new ControlContract
                {
                    ModeId = 2, Name = "car", Locomotion = Locomotions.Wheeled, Aiming = AimingKinds.None, PerceptionMode = PerceptionModes.TrackRadar, ViewM = [250], Actions = ["throttle", "brake", "handbrake", "nitro", "reset"],
                    Drive = new DriveSpec { TopSpeedMs = 82, ReverseSpeedMs = 9, AccelMs2 = 11, BrakeMs2 = 18, TurnRadiusM = 6, MaxYawDegS = 90, LengthM = 4.4f, WidthM = 1.9f, LateralMs2 = 14, DriftS = 0.8f },
                    Moves = [new MoveVerb { Id = "slide", Kind = MoveKinds.Drift, Action = "handbrake", SpeedMult = 0.85f, DurationS = 2 }, new MoveVerb { Id = "boost", Kind = MoveKinds.Burst, Action = "nitro", Item = 1, SpeedMult = 1.3f, DurationS = 3, SpeedMS = 95 }],
                },
            ],
            Teams = new TeamsSpec { Ids = [0, 1, 2], Hostile = [[0, 1], [0, 2], [1, 2]], FriendlyFireShare = 0 },
            KitCatalog = [new KitEntrySpec { Id = 1, SlotKind = SlotKinds.Ability, Class = "boost", Delivery = new DeliverySpec { Kind = DeliveryKinds.Self }, Resource = new ResourceCostSpec { Kind = CostKinds.Nitro, Cost = 20 }, Effects = [new EffectSpec { Kind = EffectKinds.SpeedBoost, Share = 0.3f, DurationS = 3 }] }],
            GoalKinds = [GoalKinds.CourseRace], Vehicles = [new VehicleSpec { Id = 0, Class = "car", Drive = new DriveSpec { TopSpeedMs = 82 }, Seats = [new SeatSpec { Role = "driver", Mode = "car" }] }],
        };
        ObserveFrame f = Frame([Thing(10, EntityKind.Vehicle, 0, 500, 300, 4), Thing(11, EntityKind.Vehicle, 1, 488, 341, 5), Thing(12, EntityKind.Vehicle, 2, 470, 360, 5, flags: EntityFlags.Alive | EntityFlags.Human)],
            [new AgentRecord { Slot = 0, Entity = 10, ControlMode = ControlMode.Drive }]);
        f.Add(new ResourceRecord { EntityId = 10, Kind = ResourceKind.Nitro, Current = 45, Max = 100 });
        f.Add(new ResourceRecord { EntityId = 10, Kind = ResourceKind.Heat, Current = 0.2f, Max = 1 });
        return new("racer", m, new GoalsMessage { Goals = [new CourseRaceGoal { Id = 1, Points = [.. middle], Laps = 3, TimeLeftS = 600 }] }, f,
            Answer([new ActRecord { Slot = 0, FromTick = 900, Axis0 = 12_000, Held = 0b1001 }]), Happened(new EventRecord { Kind = EventKind.Checkpoint, A = 10, B = 4, C = 1, Value = 41.5f }));
    }

    // ---- 3. A MOBA: three lanes, abilities that cost mana, and a shop at home

    private static Game Moba()
    {
        Manifest m = new()
        {
            Title = "moba", TickHz = 30, BodyKind = "server_side", Genres = ["moba"], MinimapRangeM = 200,
            Space = new SpaceSpec { Kinds = [SpaceKinds.NavMesh3D], Map = new MapRef { Id = "three_lanes", Hash = "beef" } },
            Controls =
            [
                new ControlContract
                {
                    ModeId = 1, Name = "god", Aiming = AimingKinds.GroundCursor2D, PerceptionMode = PerceptionModes.ThirdPersonLos, ViewM = [70, 45], CursorRangeM = 30, Actions = ["basic", "jump", "recall", "shop"], Move = new MoveSpec { WalkMS = 7.4f, SprintMS = 7.4f },
                },
            ],
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]], SquadSize = 5, FriendlyFireShare = 0 },
            KitCatalog =
            [
                Spell(1, DeliveryKinds.Melee, 0, 0, 1, EffectKinds.Damage), Spell(2, DeliveryKinds.Line, 60, 12, 45, EffectKinds.Damage, EffectKinds.Slow), Spell(3, DeliveryKinds.Cone, 70, 14, 20, EffectKinds.Silence, EffectKinds.Knockback),
                Spell(4, DeliveryKinds.GroundAoe, 100, 60, 55, EffectKinds.Damage, EffectKinds.Stun, EffectKinds.Root), Spell(5, DeliveryKinds.Self, 50, 15, 0, EffectKinds.Shield, EffectKinds.SpeedBoost),
                new KitEntrySpec { Id = 6, SlotKind = SlotKinds.Ability, Class = "recall", Delivery = new DeliverySpec { Kind = DeliveryKinds.Self, CastS = 6 }, Resource = new ResourceCostSpec { Kind = CostKinds.Cooldown }, Effects = [new EffectSpec { Kind = EffectKinds.Recall }] },
                new KitEntrySpec { Id = 7, SlotKind = SlotKinds.Ability, Class = "dash", Delivery = new DeliverySpec { Kind = DeliveryKinds.Self }, Resource = new ResourceCostSpec { Kind = CostKinds.Energy, Cost = 25 }, Effects = [new EffectSpec { Kind = EffectKinds.SpeedBoost }] },
                // The fountain: stand on it to mend and to buy.
                new KitEntrySpec { Id = 8, SlotKind = SlotKinds.Gear, Delivery = new DeliverySpec { Kind = DeliveryKinds.GroundAoe, AreaM = 12 }, Effects = [new EffectSpec { Kind = EffectKinds.Shop }, new EffectSpec { Kind = EffectKinds.Heal, Share = 0.2f }] },
            ],
            GoalKinds = [GoalKinds.LanePush],
            Things = [new ThingSpec { Id = 1, Class = "melee_minion", SizeM = [0.5f], AttackRangeM = 1.5f, DamageShare = 0.02f }, new ThingSpec { Id = 2, Class = "tower", SizeM = [2.5f], AttackRangeM = 22, DamageShare = 0.15f }],
            Progression = new ProgressionSpec
            {
                Mode = ProgressionModes.InMatchShop, AllowMidMatchEdit = true, CurrencyName = "gold", Categories = [new LoadoutCategorySpec { Id = "item", Role = LoadoutRoles.Equipment, Max = 6 }, new LoadoutCategorySpec { Id = "spell", Role = LoadoutRoles.Skill, Max = 4 }],
                Catalog = [new CatalogItemSpec { Id = "boots", Categories = ["item"], Price = 700, Tags = ["speed"] }, new CatalogItemSpec { Id = "greater_boots", Categories = ["item"], Price = 900, PrereqIds = ["boots"] }, new CatalogItemSpec { Id = "bolt_2", Categories = ["spell"], ManifestItemId = 2, SkillPointCost = 1, UnlockLevel = 3 }],
            },
        };
        GoalsMessage goals = new()
        {
            Goals = [.. Enumerable.Range(0, 3).Select(i => new LanePushGoal
            {
                Id = i, FromTeam = i % 2, ToTeam = 1 - i % 2, Waypoints = [[20, 60 * i, 0], [150, 60 * i + 10, 0], [280, 60 * i, 0]], WaveEveryS = 30, NextWaveInS = 12.5f, Value = 0.5f,
                Towers = [new LaneTowerSpec { Entity = 500 + (uint)i, Team = 1, X = 200, Y = 60 * i, Z = 1, AttackRangeM = 22 }, new LaneTowerSpec { Entity = 510, Team = 1, X = 290, Y = 60, Z = 1, AttackRangeM = 24, Core = true }],
            })],
        };
        ObserveFrame f = Frame([Thing(1, EntityKind.Player, 0, 120, 62, 0), Thing(2, EntityKind.Player, 1, 131, 66, 0, health: 90, flags: EntityFlags.Alive | EntityFlags.Human), Thing(30, EntityKind.Minion, 1, 128, 61, 0, appearance: 1, health: 60), Thing(501, EntityKind.Structure, 1, 200, 60, 1, appearance: 2),
            Thing(40, EntityKind.Npc, 255, 90, 100, 0), Thing(50, EntityKind.Pickup, 0, 5, 60, 0) with { HeldItem = 8 }],
            [new AgentRecord { Slot = 0, Entity = 1, ControlMode = (ControlMode)1 }]);
        f.Add(new ResourceRecord { EntityId = 1, Kind = ResourceKind.Mana, Current = 210, Max = 600 });
        f.Add(new ResourceRecord { EntityId = 1, Kind = ResourceKind.Gold, Current = 1450, Max = float.PositiveInfinity });
        f.Add(new ResourceRecord { EntityId = 1, Kind = ResourceKind.Level, Current = 7, Max = 20 });
        f.Add(new ResourceRecord { EntityId = 1, Kind = ResourceKind.Xp, Current = 310, Max = 900 });
        f.Add(new ResourceRecord { EntityId = 1, Kind = ResourceKind.Energy, Current = 100, Max = 100 });
        f.Add(new ResourceRecord { EntityId = 2, Kind = ResourceKind.Shield, Current = 60, Max = 150 });
        f.Add(new StatusRecord { EntityId = 2, Kind = StatusKind.Stunned, RemainingS = 1.2f, Intensity = 1 });
        f.Add(new StatusRecord { EntityId = 1, Kind = StatusKind.Silenced, RemainingS = 0.8f, Intensity = 1 });
        f.Add(new StatusRecord { EntityId = 1, Kind = StatusKind.Slowed, RemainingS = 2, Intensity = 0.35f });
        f.Add(new StatusRecord { EntityId = 30, Kind = StatusKind.Rooted, RemainingS = 1, Intensity = 1 });
        f.Add(new StatusRecord { EntityId = 501, Kind = StatusKind.Invulnerable, RemainingS = float.PositiveInfinity, Intensity = 1 });
        f.Add(new CooldownRecord { EntityId = 1, CapabilityId = 4, RemainingS = 60 });
        f.Add(new CooldownRecord { EntityId = 1, CapabilityId = 2, RemainingS = 3.4f });
        return new("moba", m, goals, f,
            // The cursor 12 m ahead and 6 m left of the player: a share of the contract's 30 m.
            Answer([new ActRecord { Slot = 0, FromTick = 900, Axis1 = 20_000, Axis2 = (short)(-6 / 30f * 32767), Axis3 = (short)(12 / 30f * 32767), Held = 1 }], new CommandRecord { Slot = 0, Kind = CommandKind.UseItem, Id = 4, X = 131, Y = 66 }),
            Happened(new EventRecord { Kind = EventKind.Strike, A = 2, C = 4, X = 120, Y = 62, Value = 5 }), new LoadoutStateMessage { Slot = 0, Level = 7, Currency = 1450, SkillPoints = 1, OwnedIds = ["boots"] });

        static KitEntrySpec Spell(ushort id, string delivery, float mana, float cooldown, float range, params string[] effects) => new()
        {
            Id = id, SlotKind = id == 1 ? SlotKinds.Weapon : SlotKinds.Ability, Class = "spell", Delivery = new DeliverySpec { Kind = delivery, RangeM = [0, range], ProjectileMS = 40, AreaM = 5, ConeDeg = 60, CastS = 0.4f, DelayS = 0.5f },
            Resource = new ResourceCostSpec { Kind = CostKinds.Mana, Cost = mana, CooldownS = cooldown }, Effects = [.. effects.Select(e => new EffectSpec { Kind = e, Amount = 120, Share = 0.35f, DurationS = 1.5f, Targets = ["person", "melee_minion"] })],
        };
    }

    // ---- 4. A platformer seen from the side: a course with no map package, a pit, spikes and a door for two

    private static Game Platformer()
    {
        Manifest m = new()
        {
            Title = "platformer", TickHz = 60, BodyKind = "server_side", Genres = ["platformer"],
            Space = new SpaceSpec
            {
                Kinds = [SpaceKinds.SideScroll25D], GravityMS2 = 22,
                Course = new CourseSpec
                {
                    PlanesY = [0, 1.5f, 3], Starts = [[1, 0, 2], [2, 1, 2]], FallZ = -8,
                    Platforms = [new PlatformSpec { Id = 1, Top = [[0, 1], [12, 1], [18, 3]] }, new PlatformSpec { Id = 2, Plane = 1, Top = [[-1.5f, 0], [1.5f, 0]], Entity = 70, OneWay = true }, new PlatformSpec { Id = 3, Plane = 2, Top = [[26, 2], [60, 2]] }],
                },
            },
            Controls =
            [
                new ControlContract
                {
                    ModeId = 40, Name = "sackperson", Locomotion = Locomotions.SideScroll, Aiming = AimingKinds.None, PerceptionMode = PerceptionModes.Screen25D, ViewM = [14, 8], Actions = ["jump", "grab", "layer_in", "layer_out"],
                    Body = new BodySpec { EyeM = 0.9f }, Move = new MoveSpec { WalkMS = 4.5f, SprintMS = 4.5f },
                    Moves =
                    [
                        new MoveVerb { Id = "hop", Kind = MoveKinds.Leap, Action = "jump", UpMS = 9, RunMS = 4.5f, AirAccelMS2 = 20, AirMaxMS = 5 }, new MoveVerb { Id = "double", Kind = MoveKinds.Leap, Action = "jump", UpMS = 9, SecondUpMS = 7.5f },
                        new MoveVerb { Id = "hook", Kind = MoveKinds.Pull, Action = "grab", ReachM = 6, RiseM = 4, SpeedMS = 10 },
                    ],
                },
            ],
            Teams = new TeamsSpec { Ids = [0] },
            KitCatalog = [new KitEntrySpec { Id = 1, SlotKind = SlotKinds.Ability, Class = "hands", Delivery = new DeliverySpec { Kind = DeliveryKinds.GrabHold, ReachM = 0.8f }, Resource = new ResourceCostSpec { Kind = CostKinds.Cooldown }, Effects = [new EffectSpec { Kind = EffectKinds.TriggerSwitch, Targets = ["lever", "sponge"] }] }],
            GoalKinds = [GoalKinds.TraversalFinish],
            Things =
            [
                new ThingSpec { Id = 1, Class = "spikes", SizeM = [2, 1.5f, 0.4f], DamageShare = 1 }, new ThingSpec { Id = 2, Class = "flame", SizeM = [0.6f, 1.5f, 3], DamageShare = 0.5f }, new ThingSpec { Id = 3, Class = "plate", SizeM = [0.7f, 0.7f, 0.1f] },
                new ThingSpec { Id = 4, Class = "sponge", SizeM = [0.8f] }, new ThingSpec { Id = 5, Class = "bubble", SizeM = [0.3f] },
            ],
        };
        GoalsMessage goals = new()
        {
            Goals = [new TraversalFinishGoal { Id = 1, X = 58, Y = 3, Z = 2, Radius = 1.5f, Checkpoints = [[14, 0, 1.7f], [30, 3, 2]], CoopSwitchIds = [[80, 81], [82]], PlayersNeeded = 2, TimeLeftS = 180 }],
        };
        ObserveFrame f = Frame([Thing(1, EntityKind.Player, 0, 11, 0, 1, flags: EntityFlags.Alive | EntityFlags.Airborne), Thing(2, EntityKind.Player, 0, 9, 0, 1, flags: EntityFlags.Alive | EntityFlags.Human), Thing(60, EntityKind.Hazard, 255, 15, 0, 2, appearance: 1), Thing(61, EntityKind.Hazard, 255, 34, 3, 2, appearance: 2),
            Thing(70, EntityKind.Structure, 255, 22, 1.5f, 2.5f), Thing(80, EntityKind.Switch, 255, 40, 3, 2, appearance: 3), Thing(81, EntityKind.Switch, 255, 44, 3, 2, appearance: 3), Thing(82, EntityKind.Switch, 255, 50, 3, 3, appearance: 4), Thing(90, EntityKind.Collectable, 255, 13, 0, 3, appearance: 5)],
            [new AgentRecord { Slot = 0, Entity = 1, ControlMode = (ControlMode)40 }]);
        f.Add(new StatusRecord { EntityId = 60, Kind = StatusKind.HazardActive, RemainingS = float.PositiveInfinity, Intensity = 1 });
        f.Add(new StatusRecord { EntityId = 61, Kind = StatusKind.HazardTelegraph, RemainingS = 0.7f, Intensity = 1 });
        f.Add(new StatusRecord { EntityId = 1, Kind = StatusKind.Grabbed, RemainingS = 1, Intensity = 1 });
        return new("platformer", m, goals, f, Answer([new ActRecord { Slot = 0, FromTick = 900, Axis0 = 32767, Held = 0b11 }]), Happened(new EventRecord { Kind = EventKind.Checkpoint, A = 1, B = 1 }));
    }

    private static Game[] All() => [Shooter(), Racer(), Moba(), Platformer()];

    public static TheoryData<string> Names => ["shooter", "racer", "moba", "platformer"];

    private static Game Named(string name) => All().Single(g => g.Name == name);

    // ---- The checks

    [Theory, MemberData(nameof(Names))]
    public void Every_value_of_the_game_survives_the_link(string name)
    {
        Game sent = Named(name);
        Assert.Empty(sent.Manifest.Problems());

        using TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        using TcpClient near = new() { NoDelay = true };
        near.Connect((System.Net.IPEndPoint)listener.LocalEndpoint);
        using TcpClient far = listener.AcceptTcpClient();
        far.ReceiveTimeout = 10_000;
        using FrameStream body = new(near.GetStream()), brain = new(far.GetStream());

        body.WriteJson(MessageType.Hello, sent.Manifest);
        Same(sent.Manifest, Json.Decode<Manifest>(Next(MessageType.Hello)));
        body.WriteJson(MessageType.Objectives, sent.Goals);
        Same(sent.Goals, Json.Decode<GoalsMessage>(Next(MessageType.Objectives)));
        if (sent.Shop is { } shop)
        {
            body.WriteJson(MessageType.LoadoutState, shop);
            Same(shop, Json.Decode<LoadoutStateMessage>(Next(MessageType.LoadoutState)));
        }

        byte[] buffer = [];
        int length = sent.Observe.Encode(ref buffer);
        body.Write(MessageType.Observe, buffer.AsSpan(0, length));
        ObserveFrame seen = new();
        seen.Decode(Next(MessageType.Observe));
        Assert.Equal((sent.Observe.Tick, sent.Observe.TimeMs), (seen.Tick, seen.TimeMs));
        Assert.Equal(sent.Observe.Entities[..sent.Observe.EntityCount], seen.Entities[..seen.EntityCount]);
        Assert.Equal(sent.Observe.Agents[..sent.Observe.AgentCount], seen.Agents[..seen.AgentCount]);
        Assert.Equal(sent.Observe.Observers[..sent.Observe.ObserverCount], seen.Observers[..seen.ObserverCount]);
        Assert.Equal(sent.Observe.Resources[..sent.Observe.ResourceCount], seen.Resources[..seen.ResourceCount]);
        Assert.Equal(sent.Observe.Statuses[..sent.Observe.StatusCount], seen.Statuses[..seen.StatusCount]);
        Assert.Equal(sent.Observe.Cooldowns[..sent.Observe.CooldownCount], seen.Cooldowns[..seen.CooldownCount]);

        length = sent.Act.Encode(ref buffer);
        body.Write(MessageType.Act, buffer.AsSpan(0, length));
        ActFrame done = new();
        done.Decode(Next(MessageType.Act));
        Assert.Equal(sent.Act.Records[..sent.Act.Count], done.Records[..done.Count]);
        Assert.Equal(sent.Act.Commands[..sent.Act.CommandCount], done.Commands[..done.CommandCount]);

        length = sent.Events.Encode(ref buffer);
        body.Write(MessageType.Event, buffer.AsSpan(0, length));
        EventBatch heard = new();
        heard.Decode(Next(MessageType.Event));
        Assert.Equal(sent.Events.Events[..sent.Events.Count], heard.Events[..heard.Count]);

        ReadOnlySpan<byte> Next(MessageType expected)
        {
            Assert.True(brain.Read(out MessageType type, out ReadOnlyMemory<byte> payload));
            Assert.Equal(expected, type);
            return payload.Span;
        }
    }

    [Theory, MemberData(nameof(Names))]
    public void Whatever_a_frame_or_a_goal_points_at_is_there(string name)
    {
        Game g = Named(name);
        HashSet<uint> entities = [.. g.Observe.Entities[..g.Observe.EntityCount].Select(e => e.Id)];
        Dictionary<int, KitEntrySpec> kit = g.Manifest.KitCatalog.ToDictionary(k => (int)k.Id);
        HashSet<string> modes = [.. g.Manifest.Controls.Select(c => c.Name)], things = [.. (g.Manifest.Things ?? []).Select(t => t.Class), "person", "vehicle", "structure", "lever"];
        Assert.All(g.Observe.Agents[..g.Observe.AgentCount], a => Assert.Contains(g.Manifest.Controls, c => c.ModeId == (byte)a.ControlMode));
        Assert.All(g.Observe.Resources[..g.Observe.ResourceCount], r => Assert.Contains(r.EntityId, entities));
        Assert.All(g.Observe.Statuses[..g.Observe.StatusCount], s => Assert.Contains(s.EntityId, entities));
        Assert.All(g.Observe.Cooldowns[..g.Observe.CooldownCount], c => Assert.True(entities.Contains(c.EntityId) && kit.ContainsKey(c.CapabilityId)));
        Assert.All(g.Observe.Entities[..g.Observe.EntityCount].Where(e => e.Kind >= EntityKind.Minion), e => Assert.Contains(g.Manifest.Things!, t => t.Id == e.Appearance));
        Assert.All(g.Act.Commands[..g.Act.CommandCount].Where(c => c.Kind != CommandKind.Seat), c => Assert.Contains((int)c.Id, kit));
        Assert.All(g.Goals.Goals, goal => Assert.Contains(goal.WireKind, g.Manifest.GoalKinds));
        Assert.All(g.Manifest.Vehicles.SelectMany(v => v.Seats), s => Assert.Contains(s.Mode, modes));
        Assert.All(g.Manifest.Controls.SelectMany(c => (c.Moves ?? []).Select(v => (c, v))), x => Assert.True(x.c.Actions.Contains(x.v.Action) && (x.v.Item is not { } i || kit.ContainsKey(i))));
        Assert.All(g.Manifest.KitCatalog.SelectMany(k => k.Effects).SelectMany(e => e.Targets ?? []), t => Assert.Contains(t, things));
    }

    /// <summary>No word and no field of the manifest and the goals is there for nobody: each is said by at least one of the four, so each is seen to survive.</summary>
    [Fact]
    public void Between_them_the_four_games_say_everything_the_protocol_can()
    {
        Dictionary<string, bool> said = [];
        HashSet<string> words = [];
        foreach (Game g in All())
        {
            Walk(g.Manifest);
            Walk(g.Goals);
        }
        Assert.True(said.Values.All(v => v), "never said: " + string.Join(", ", said.Where(s => !s.Value).Select(s => s.Key).Order()));

        Type[] lists = [typeof(SpaceKinds), typeof(Locomotions), typeof(AimingKinds), typeof(PerceptionModes), typeof(MoveKinds), typeof(TraversalActions), typeof(SlotKinds), typeof(DeliveryKinds), typeof(CostKinds), typeof(EffectKinds), typeof(GoalKinds), typeof(ProgressionModes)];
        string[] silent = [.. lists.SelectMany(l => l.GetFields().Where(f => f.IsLiteral && !words.Contains((string)f.GetValue(null)!)).Select(f => $"{l.Name}.{f.Name}"))];
        Assert.True(silent.Length == 0, "words nobody says: " + string.Join(", ", silent));
        ObserveFrame[] frames = [.. All().Select(g => g.Observe)];
        Assert.Equal(Enum.GetValues<ResourceKind>(), frames.SelectMany(f => f.Resources[..f.ResourceCount]).Select(r => r.Kind).Distinct().Order());
        Assert.Equal(Enum.GetValues<StatusKind>(), frames.SelectMany(f => f.Statuses[..f.StatusCount]).Select(r => r.Kind).Distinct().Order());

        void Walk(object o)
        {
            foreach (PropertyInfo p in o.GetType().GetProperties().Where(p => p.CanWrite))
            {
                object? value = p.GetValue(o);
                string key = $"{p.DeclaringType!.Name}.{p.Name}";
                // Said: not what it is when nothing is set.
                bool spoken = value switch { null => false, string s => s.Length > 0, ICollection c => c.Count > 0, _ => !Equals(value, p.GetValue(Activator.CreateInstance(o.GetType()))) };
                said[key] = said.GetValueOrDefault(key) || spoken || p.Name == nameof(Manifest.Protocol) || p.Name is nameof(Manifest.BodyKind) or nameof(Manifest.Truth) or nameof(Manifest.LookOutput);
                foreach (object part in value is string or null ? [value ?? ""] : value is IEnumerable many ? many.Cast<object>() : [value])
                    if (part is string word)
                        words.Add(word);
                    else if (part.GetType().Namespace == typeof(Manifest).Namespace)
                        Walk(part);
            }
            if (o is GoalSpec goal)
                words.Add(goal.WireKind);
        }
    }

    [Fact]
    public void A_shooter_costs_no_more_bytes_a_frame_than_it_did()
    {
        byte[] buffer = [];
        ObserveFrame f = Shooter().Observe;
        Assert.Equal(13 + f.EntityCount * 50 + f.AgentCount * 23 + f.ObserverCount * 32, f.Encode(ref buffer));
    }

    /// <summary>Property by property and row by row, so a field that did not make the journey is named.</summary>
    private static void Same(object? a, object? b, string at = "")
    {
        if (a is null || b is null || a is string || a.GetType().IsPrimitive)
        {
            Assert.True(Equals(a, b), $"{at}: sent {a ?? "nothing"}, got {b ?? "nothing"}");
            return;
        }
        Assert.True(a.GetType() == b.GetType(), $"{at}: sent a {a.GetType().Name}, got a {b.GetType().Name}");
        if (a is IDictionary da)
        {
            Assert.Equal(da.Count, ((IDictionary)b).Count);
            foreach (object key in da.Keys)
                Same(da[key], ((IDictionary)b)[key], $"{at}[{key}]");
        }
        else if (a is IList la)
        {
            Assert.True(la.Count == ((IList)b).Count, $"{at}: sent {la.Count}, got {((IList)b).Count}");
            for (int i = 0; i < la.Count; i++)
                Same(la[i], ((IList)b)[i], $"{at}[{i}]");
        }
        else
            foreach (PropertyInfo p in a.GetType().GetProperties())
                Same(p.GetValue(a), p.GetValue(b), $"{at}.{p.Name}");
    }
}
