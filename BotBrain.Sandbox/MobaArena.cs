using System.Diagnostics;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>What is played in <see cref="MobaArena"/>.</summary>
public sealed class MobaPlan
{
    public int Lanes = 3, PerSide = 5, TowersPerLane = 2;
    public bool Waves = true;
    /// <summary>Everybody can do everything; else there are two sorts of hero, those who hurt and those who look after others.</summary>
    public bool OneKit;
    /// <summary>The second side has no brain: its heroes stand where they are put.</summary>
    public bool StandIns;

    /// <summary>One lane, two a side, one tower each.</summary>
    public static MobaPlan ThinSlice() => new() { Lanes = 1, PerSide = 2, TowersPerLane = 1, OneKit = true };
    public static MobaPlan Full() => new();
}

/// <summary>
/// Lanes, waves, towers, abilities, gold and a shop with their own small rules (V2-H), in this process. Each side has a brain of its own and is
/// sent only what that side sees: the enemy in the dark is not in its frames. The rules check every cast and every purchase, so that what a
/// brain should not have tried is counted.
/// </summary>
public sealed class MobaArena : IDisposable
{
    public const int Hz = 30;
    public const byte Mode = 30;
    public const ushort Basic = 1, Stun = 2, Bolt = 3, Ult = 4, Ward = 5, Dash = 6, Home = 7, Cone = 8, Mend = 9, Fountain = 20;
    private const float Dt = 1f / Hz, CursorM = 20, WalkMS = 5, BasicM = 7, BasicEveryS = 0.9f, BasicHurts = 42, HeroHp = 620, HeroMana = 320, SightM = 17, TowerM = 9, TowerEveryS = 1, HomeM = 8;
    private static readonly Vector2[] Bases = [new(12, 64), new(116, 64)];

    private sealed record Rule(float Mana, float CooldownS, float ReachM, float CastS, float DelayS, float SpeedMS, float AreaM, float Hurts);
    private static readonly Dictionary<ushort, Rule> Rules = new()
    {
        [Stun] = new(60, 10, 11, 0.25f, 0, 22, 0.7f, 50), [Bolt] = new(45, 5, 12, 0.2f, 0, 26, 0.7f, 110), [Ult] = new(100, 60, 13, 0.4f, 0.5f, 0, 3.5f, 240),
        [Ward] = new(55, 9, 11, 0.1f, 0, 0, 0, 0), [Dash] = new(40, 14, 0, 0, 0, 0, 0, 0), [Home] = new(0, 1, 0, 4, 0, 0, 0, 0),
        [Cone] = new(50, 9, 6, 0.2f, 0, 0, 0, 80), [Mend] = new(65, 11, 10, 0.2f, 0, 0, 0, 0),
    };

    public sealed class Hero
    {
        public int Side, Slot;
        public uint Entity;
        public ulong Seed;
        public Vector2 At, V, Cursor;
        public float Yaw, Hp = HeroHp, HpMax = HeroHp, Mana = HeroMana, ManaMax = HeroMana, Shield, Gold, Power = 1;
        public bool Alive = true;
        public double BackAt, StunnedUntil, SilencedUntil, SlowedUntil, FastUntil, ShieldUntil, BasicAt, StateSentAt;
        public HashSet<ushort> Kit = [];
        public readonly Dictionary<ushort, double> ReadyAt = [];
        internal ushort Casting;
        internal double CastDoneAt;
        internal Vector2 CastTo;
        internal uint CastOn;
        internal ActRecord Act;
        internal float ToldYaw;
        /// <summary>It stands where it was put, whatever it would like.</summary>
        public bool Fixed;
        public readonly List<string> Bought = [];
        // What it did.
        public int Kills, Deaths, LastHits, Recalls, Purchases, Dives, Helped, HelpNear, StunFirst, StunSkipped, Combos, Ults, Casts;
        /// <summary>Casts and purchases the rules refused, by why.</summary>
        public int CastStunned, CastSilenced, CastPoor, CastEarly, UltEarly, BadBuys;
        public float HeroDamage, TowerDamage, Shielded, Healed, GoldMade, PressureS, NearDeadEnemyUnderTowerS;
        internal double LastHurtAt = double.NegativeInfinity, LastHitAt = double.NegativeInfinity, StunHitAt = double.NegativeInfinity, StunCastAt = double.NegativeInfinity;
        internal uint LastFoe;
        internal bool InDive;
    }

    private sealed class Mob
    {
        public uint Entity;
        public int Side, Lane, Leg;
        public Vector2 At, V;
        public float Hp, HpMax;
        public bool Ranged;
        public double HitsAt;
    }

    public sealed class Tower
    {
        public uint Entity;
        public int Side, Lane;
        public Vector2 At;
        public float Hp, HpMax;
        public bool Core, Alive = true;
        internal double ShootsAt, CrossUntil;
        internal uint Aim, Cross;
    }

    private sealed class Shot
    {
        public Hero By = null!;
        public ushort Kind;
        public Vector2 At, V;
        public float Left;
        public double LandsAt;
        public HashSet<uint> Hit = [];
    }

    public readonly MobaPlan Plan;
    public readonly Manifest Manifest;
    public readonly GridMap Map;
    public readonly World?[] Worlds = new World?[2];
    public readonly List<Hero> Heroes = [];
    public readonly List<Tower> Towers = [];
    public double Now => _tick * (double)Dt;
    public int Winner { get; private set; } = -1;
    public int MinionsFallen { get; private set; }

    private readonly Vector2[][] _lanes;
    private readonly List<Mob> _mobs = [];
    private readonly List<Shot> _shots = [];
    private readonly ObserveFrame[] _seen = [new(), new()];
    private readonly ActFrame _act = new();
    private readonly EventBatch[] _events = [new(), new()];
    private readonly HashSet<uint>[] _sees = [[], []];
    private readonly Random _dice;
    private uint _tick, _nextMob = 1000;
    private double _nextWave = 3;

    public MobaArena(MobaPlan plan, ulong seed, string? record = null, IReadOnlyList<ulong>?[]? people = null, TuningProfile? tuning = null, LiveInspector? inspector = null)
    {
        Plan = plan;
        _dice = new Random((int)(seed % int.MaxValue));
        _lanes = plan.Lanes == 1 ? [[Bases[0], Bases[1]]] : [[Bases[0], new(26, 108), new(102, 108), Bases[1]], [Bases[0], Bases[1]], [Bases[0], new(26, 20), new(102, 20), Bases[1]]];
        Map = Build();
        Manifest = Tell();
        for (int side = 0; side < 2; side++)
        {
            for (int l = 0; l < _lanes.Length; l++)
                for (int t = 0; t < plan.TowersPerLane; t++)
                    Towers.Add(new Tower { Entity = 500 + (uint)Towers.Count, Side = side, Lane = l, At = Along(l, side, plan.TowersPerLane == 1 ? 0.27f : 0.17f + 0.17f * t) + new Vector2(0, 0), Hp = 1700, HpMax = 1700 });
            Towers.Add(new Tower { Entity = 500 + (uint)Towers.Count, Side = side, Lane = -1, At = Bases[side] + new Vector2(side == 0 ? 6 : -6, 0), Hp = 2600, HpMax = 2600, Core = true });
        }
        for (int side = 0; side < 2; side++)
        {
            if (side == 0 || !plan.StandIns)
            {
                BrainOptions options = new() { Seed = seed * 2 + (ulong)side, ForceFullFidelity = true, RecordDirectory = record, Tuning = tuning };
                inspector?.Stream(options, side + 1, Manifest, Map.Id);
                Worlds[side] = new World(side + 1, Manifest, Map, options);
            }
            for (int i = 0; i < plan.PerSide; i++)
            {
                Hero h = new() { Side = side, Slot = i, Entity = (uint)(1 + 10 * side + i), At = Bases[side] + 3 * Turn(i * MathF.Tau / plan.PerSide), Yaw = side == 0 ? 0 : MathF.PI };
                h.ToldYaw = h.Yaw;
                h.Kit = plan.OneKit ? [Stun, Bolt, Ult, Ward, Dash, Home, Cone] : i % 5 is 1 or 4 ? [Stun, Ult, Ward, Mend, Home, Bolt] : [Stun, Bolt, Ult, Dash, Home, Cone];
                h.Seed = people?[side] is { } who ? who[i % who.Count] : seed * 7919 + (ulong)(side * 100 + i) * 104729 + 11;
                Heroes.Add(h);
                if (Worlds[side] is not { } world)
                    continue;
                world.AddAgent(i, side, new RosterEntry(side * 100 + i + 1, h.Seed, $"moba-{side}-{i}", $"hero{side}{i}", "", 0f, null, null, 0));
                foreach (ushort k in h.Kit)
                    _events[side].Add(new EventRecord { Kind = EventKind.Carries, A = h.Entity, C = k, Value = 1 });
            }
            Worlds[side]?.SetGoals(Goals());
        }
    }

    // ---- What the brain is told once ----

    private static GridMap Build()
    {
        const int size = 128;
        byte[] blocked = new byte[size * size];
        for (int i = 0; i < size; i++)
            blocked[i] = blocked[(size - 1) * size + i] = blocked[i * size] = blocked[i * size + size - 1] = 1;
        // The woods between the lanes, with ways through.
        foreach ((int x0, int y0, int x1, int y1) in new[] { (34, 74, 48, 82), (56, 76, 72, 84), (80, 74, 94, 82), (36, 90, 58, 98), (70, 90, 92, 98), (34, 46, 48, 54), (56, 44, 72, 52), (80, 46, 94, 54), (36, 30, 58, 38), (70, 30, 92, 38) })
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                    blocked[y * size + x] = 1;
        return new GridMap("three_lanes", size, size, 1f, blocked, [new MapPoint(MapPointKind.Spawn, 0, 0, Bases[0], 4f, 0f), new MapPoint(MapPointKind.Spawn, 1, 1, Bases[1], 4f, 0f)]);
    }

    private static Manifest Tell()
    {
        static KitEntrySpec Spell(ushort id, string kind, string cls, params EffectSpec[] effects)
        {
            Rule r = Rules[id];
            return new KitEntrySpec
            {
                Id = id, SlotKind = SlotKinds.Ability, Class = cls, Delivery = new DeliverySpec { Kind = kind, RangeM = r.ReachM > 0 ? [0, r.ReachM] : [], ProjectileMS = r.SpeedMS, AreaM = r.AreaM, CastS = r.CastS, DelayS = r.DelayS, ConeDeg = id == Cone ? 70 : 0 },
                Resource = new ResourceCostSpec { Kind = CostKinds.Mana, Cost = r.Mana, CooldownS = r.CooldownS }, Effects = [.. effects],
            };
        }
        static EffectSpec E(string kind, float amount = 0, float s = 0, float share = 0) => new() { Kind = kind, Amount = amount, DurationS = s, Share = share };
        static CatalogItemSpec Item(string id, int price, float tier, string tag, params string[] needs) => new() { Id = id, Categories = ["item"], Price = price, PowerTier = tier, Tags = [tag], PrereqIds = needs.Length > 0 ? [.. needs] : null };
        return new Manifest
        {
            Title = "moba-arena", Build = "1", TickHz = Hz, BodyKind = "server_side", Genres = ["moba"], MinimapRangeM = 160,
            Space = new SpaceSpec { Kinds = [SpaceKinds.NavMesh3D], Map = new MapRef { Id = "three_lanes", Hash = "arena" } },
            Controls = [new ControlContract
            {
                ModeId = Mode, Name = "hero", Aiming = AimingKinds.GroundCursor2D, PerceptionMode = PerceptionModes.ThirdPersonLos, ViewM = [22, 16], CursorRangeM = CursorM, Actions = ["basic"],
                Move = new MoveSpec { WalkMS = WalkMS, SprintMS = WalkMS },
            }],
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]], SquadSize = 5, FriendlyFireShare = 0 },
            KitCatalog =
            [
                new KitEntrySpec { Id = Basic, SlotKind = SlotKinds.Weapon, Class = "basic", Delivery = new DeliverySpec { Kind = DeliveryKinds.Projectile, RangeM = [0, BasicM] }, Effects = [E(EffectKinds.Damage, BasicHurts)] },
                Spell(Stun, DeliveryKinds.Line, "stun", E(EffectKinds.Damage, 50), E(EffectKinds.Stun, s: 1.4f)), Spell(Bolt, DeliveryKinds.Projectile, "bolt", E(EffectKinds.Damage, 110)),
                Spell(Ult, DeliveryKinds.GroundAoe, "storm", E(EffectKinds.Damage, 240), E(EffectKinds.Slow, s: 1.5f, share: 0.4f)), Spell(Ward, DeliveryKinds.Ally, "ward", E(EffectKinds.Shield, 130, 4)),
                Spell(Dash, DeliveryKinds.Self, "haste", E(EffectKinds.SpeedBoost, s: 2, share: 0.4f)), Spell(Home, DeliveryKinds.Self, "recall", E(EffectKinds.Recall)),
                Spell(Cone, DeliveryKinds.Cone, "hush", E(EffectKinds.Damage, 80), E(EffectKinds.Silence, s: 1.2f)), Spell(Mend, DeliveryKinds.Ally, "mend", E(EffectKinds.Heal, 120)),
                new KitEntrySpec { Id = Fountain, SlotKind = SlotKinds.Gear, Class = "fountain", Delivery = new DeliverySpec { Kind = DeliveryKinds.GroundAoe, AreaM = HomeM }, Effects = [E(EffectKinds.Shop), E(EffectKinds.Heal)] },
            ],
            GoalKinds = [GoalKinds.LanePush],
            Things = [new ThingSpec { Id = 1, Class = "minion", SizeM = [0.5f], AttackRangeM = 1.5f }, new ThingSpec { Id = 2, Class = "tower", SizeM = [2], AttackRangeM = TowerM, DamageShare = 0.18f }],
            Progression = new ProgressionSpec
            {
                Mode = ProgressionModes.InMatchShop, AllowMidMatchEdit = true, CurrencyName = "gold", Categories = [new LoadoutCategorySpec { Id = "item", Role = LoadoutRoles.Skill, Min = 0, Max = 6 }],
                Catalog =
                [
                    Item("blade", 300, 0.3f, "assault"), Item("long_blade", 550, 0.7f, "assault", "blade"), Item("plate", 300, 0.3f, "armor_med"), Item("great_plate", 550, 0.7f, "armor_heavy", "plate"),
                    Item("focus", 350, 0.4f, "perk_reload"), Item("boots", 300, 0.3f, "perk_speed"),
                ],
            },
        };
    }

    private GoalsMessage Goals() => new()
    {
        Goals = [.. _lanes.Select((lane, l) => new LanePushGoal
        {
            Id = l + 1, FromTeam = 0, ToTeam = 1, Waypoints = [.. lane.Select(p => new[] { p.X, p.Y, 0f })], WaveEveryS = WaveS, NextWaveInS = 3, Value = 0.5f,
            Towers = [.. Towers.Where(t => t.Lane == l || t.Core).Select(t => new LaneTowerSpec { Entity = t.Entity, Team = t.Side, X = t.At.X, Y = t.At.Y, AttackRangeM = TowerM, Core = t.Core })],
        })],
    };

    private const float WaveS = 20;

    private static Vector2 Turn(float yaw) => new(MathF.Cos(yaw), MathF.Sin(yaw));

    /// <summary>The place a share of a lane from a side's base.</summary>
    public Vector2 Along(int lane, int side, float share)
    {
        Vector2[] way = side == 0 ? _lanes[lane] : [.. _lanes[lane].Reverse()];
        float left = share * Enumerable.Range(1, way.Length - 1).Sum(i => Vector2.Distance(way[i], way[i - 1]));
        for (int i = 1; i < way.Length; i++)
        {
            float leg = Vector2.Distance(way[i], way[i - 1]);
            if (left <= leg)
                return Vector2.Lerp(way[i - 1], way[i], left / leg);
            left -= leg;
        }
        return way[^1];
    }

    // ---- A match ----

    public void Play(double seconds)
    {
        for (double end = Now + seconds; Now < end && Winner < 0;)
            Step();
    }

    /// <summary>Somebody put where a trial needs it, with so much of its health, who stays that way.</summary>
    public Hero Put(int side, int slot, Vector2 at, float health, bool stays = false)
    {
        Hero h = Heroes.First(o => o.Side == side && o.Slot == slot);
        (h.At, h.Hp, h.Fixed) = (at, health * h.HpMax, stays);
        return h;
    }

    public void Step()
    {
        _tick++;
        if (_tick % 3 == 1)
            See();
        for (int side = 0; side < 2; side++)
        {
            if (Worlds[side] is not { } world)
                continue;
            Show(side);
            if (_events[side].Count > 0)
                world.OnEvents(_events[side]);
            _events[side].Count = 0;
            (_act.Count, _act.CommandCount) = (0, 0);
            world.Tick(_seen[side], _act);
            foreach (ActRecord r in _act.Records.AsSpan(0, _act.Count))
                Of(side, r.Slot).Act = r;
            foreach (CommandRecord c in _act.Commands.AsSpan(0, _act.CommandCount))
                if (c.Kind == CommandKind.UseItem)
                    Cast(Of(side, c.Slot), c);
        }
        foreach (Hero h in Heroes)
            h.ToldYaw = h.Yaw;
        foreach (Hero h in Heroes)
            Move(h);
        Waves();
        foreach (Tower t in Towers)
            Shoot(t);
        Fly();
        Shop();
        Tally();
    }

    private Hero Of(int side, int slot) => Heroes[side * Plan.PerSide + slot];

    // ---- What a side sees ----

    private void See()
    {
        for (int side = 0; side < 2; side++)
        {
            HashSet<uint> sees = _sees[side];
            sees.Clear();
            foreach (Hero h in Heroes)
                if (h.Side != side && h.Alive && Sees(side, h.At))
                    sees.Add(h.Entity);
            foreach (Mob m in _mobs)
                if (m.Side != side && Sees(side, m.At))
                    sees.Add(m.Entity);
        }
    }

    private bool Sees(int side, Vector2 at)
    {
        foreach (Hero h in Heroes)
            if (h.Side == side && h.Alive && Vector2.Distance(h.At, at) < SightM && Map.LineOfSight(h.At, at))
                return true;
        foreach (Tower t in Towers)
            if (t.Side == side && t.Alive && Vector2.Distance(t.At, at) < SightM - 3)
                return true;
        foreach (Mob m in _mobs)
            if (m.Side == side && Vector2.Distance(m.At, at) < 0.6f * SightM && Map.LineOfSight(m.At, at))
                return true;
        return false;
    }

    private void Show(int side)
    {
        ObserveFrame f = _seen[side];
        (f.Tick, f.TimeMs, f.EntityCount, f.AgentCount, f.ResourceCount, f.StatusCount, f.CooldownCount, f.ObserverCount) = (_tick, (uint)(Now * 1000), 0, 0, 0, 0, 0, 0);
        foreach (Hero h in Heroes)
        {
            bool own = h.Side == side;
            if (!own && !_sees[side].Contains(h.Entity))
                continue; // in the dark
            Add(new EntityRecord { Id = h.Entity, Kind = EntityKind.Player, Team = (byte)h.Side, Flags = h.Alive ? EntityFlags.Alive : 0, X = h.At.X, Y = h.At.Y, Vx = h.V.X, Vy = h.V.Y, Yaw = h.Yaw, Health = Share(h.Hp, h.HpMax) });
            if (Now < h.StunnedUntil)
                f.Add(new StatusRecord { EntityId = h.Entity, Kind = StatusKind.Stunned, RemainingS = (float)(h.StunnedUntil - Now), Intensity = 1 });
            if (Now < h.SilencedUntil)
                f.Add(new StatusRecord { EntityId = h.Entity, Kind = StatusKind.Silenced, RemainingS = (float)(h.SilencedUntil - Now), Intensity = 1 });
            if (Now < h.SlowedUntil)
                f.Add(new StatusRecord { EntityId = h.Entity, Kind = StatusKind.Slowed, RemainingS = (float)(h.SlowedUntil - Now), Intensity = 0.4f });
            if (h.Shield > 0)
                f.Add(new ResourceRecord { EntityId = h.Entity, Kind = ResourceKind.Shield, Current = h.Shield, Max = 130 });
            if (!own)
                continue;
            f.Add(new ResourceRecord { EntityId = h.Entity, Kind = ResourceKind.Mana, Current = h.Mana, Max = h.ManaMax });
            f.Add(new ResourceRecord { EntityId = h.Entity, Kind = ResourceKind.Gold, Current = h.Gold, Max = float.PositiveInfinity });
            foreach ((ushort id, double at) in h.ReadyAt)
                if (at > Now)
                    f.Add(new CooldownRecord { EntityId = h.Entity, CapabilityId = id, RemainingS = (float)(at - Now) });
            f.Agents[f.AgentCount++] = new AgentRecord { Slot = (ushort)h.Slot, Entity = h.Entity, ControlMode = (ControlMode)Mode };
        }
        foreach (Mob m in _mobs)
            if (m.Side == side || _sees[side].Contains(m.Entity))
                Add(new EntityRecord { Id = m.Entity, Kind = EntityKind.Minion, Team = (byte)m.Side, Flags = EntityFlags.Alive, X = m.At.X, Y = m.At.Y, Vx = m.V.X, Vy = m.V.Y, Yaw = MathF.Atan2(m.V.Y, m.V.X), Health = Share(m.Hp, m.HpMax), Appearance = 1 });
        foreach (Tower t in Towers)
            Add(new EntityRecord { Id = t.Entity, Kind = EntityKind.Turret, Team = (byte)t.Side, Flags = t.Alive ? EntityFlags.Alive : 0, X = t.At.X, Y = t.At.Y, Health = Share(t.Hp, t.HpMax), Appearance = 2 });
        for (int i = 0; i < 2; i++)
            Add(new EntityRecord { Id = 600 + (uint)i, Kind = EntityKind.Pickup, Team = (byte)i, Flags = EntityFlags.Alive, X = Bases[i].X, Y = Bases[i].Y, HeldItem = Fountain });

        static byte Share(float hp, float max) => (byte)Math.Clamp(MathF.Ceiling(254 * hp / max), 0, 254);
        void Add(EntityRecord e)
        {
            if (f.EntityCount == f.Entities.Length)
                Array.Resize(ref f.Entities, 2 * f.EntityCount);
            f.Entities[f.EntityCount++] = e;
        }
    }

    /// <summary>To each side that knows of the one it happened to.</summary>
    private void Say(EventRecord e, int side)
    {
        for (int s = 0; s < 2; s++)
            if (s == side || _sees[s].Contains(e.A) || e.A >= 500 && e.A < 600)
                _events[s].Add(e);
    }

    // ---- Heroes ----

    private void Move(Hero h)
    {
        if (h.Fixed)
        {
            h.V = default;
            return;
        }
        if (!h.Alive)
        {
            if (Now < h.BackAt)
                return;
            (h.Alive, h.At, h.Hp, h.Mana, h.Shield, h.V) = (true, Bases[h.Side] + 2 * Turn((float)_dice.NextDouble() * MathF.Tau), h.HpMax, h.ManaMax, 0, default);
        }
        bool home = Vector2.Distance(h.At, Bases[h.Side]) < HomeM;
        h.Hp = Math.Min(h.HpMax, h.Hp + (home ? 0.14f * h.HpMax : 2.2f) * Dt);
        h.Mana = Math.Min(h.ManaMax, h.Mana + (home ? 0.16f * h.ManaMax : 3f) * Dt);
        h.Gold += 1.6f * Dt;
        h.GoldMade += 1.6f * Dt;
        if (Now > h.ShieldUntil)
            h.Shield = 0;
        if (Now < h.StunnedUntil)
        {
            (h.V, h.Casting) = (default, 0);
            return;
        }
        Vector2 ahead = Turn(h.ToldYaw), right = new(ahead.Y, -ahead.X);
        Vector2 stick = right * (h.Act.Axis0 / 32767f) + ahead * (h.Act.Axis1 / 32767f);
        if (stick.Length() > 1)
            stick = Vector2.Normalize(stick);
        h.Cursor = CursorOf(h);
        if (h.Casting != 0)
        {
            if (h.Casting == Home && (stick.Length() > 0.1f || !double.IsNegativeInfinity(h.CastDoneAt) && h.LastHurtAt > h.CastDoneAt - Rules[Home].CastS))
                h.Casting = 0; // broken off
            else if (Now >= h.CastDoneAt)
                Let(h);
            h.V = default;
            return;
        }
        float speed = WalkMS * (Now < h.SlowedUntil ? 0.6f : 1) * (Now < h.FastUntil ? 1.4f : 1) * (h.Bought.Contains("boots") ? 1.08f : 1);
        h.V = stick * speed;
        Vector2 to = h.At + h.V * Dt;
        if (Free(to, h.Side))
            h.At = to;
        else if (Free(new Vector2(to.X, h.At.Y), h.Side))
            h.At.X = to.X;
        else if (Free(new Vector2(h.At.X, to.Y), h.Side))
            h.At.Y = to.Y;
        bool hits = (h.Act.Held & 1) != 0;
        if (hits && Now >= h.BasicAt && Under(h) is { } on)
        {
            h.BasicAt = Now + BasicEveryS;
            h.Yaw = MathF.Atan2(h.Cursor.Y - h.At.Y, h.Cursor.X - h.At.X);
            on(BasicHurts * h.Power);
        }
        else if (!hits && h.V.LengthSquared() > 0.5f)
            h.Yaw = MathF.Atan2(h.V.Y, h.V.X);
    }

    private Vector2 CursorOf(Hero h)
    {
        Vector2 ahead = Turn(h.ToldYaw), right = new(ahead.Y, -ahead.X);
        return h.At + (right * (h.Act.Axis2 / 32767f) + ahead * (h.Act.Axis3 / 32767f)) * CursorM;
    }

    private bool Free(Vector2 at, int side) => !Map.IsBlocked(at) && !Towers.Exists(t => t.Alive && Vector2.Distance(t.At, at) < 1);

    /// <summary>What the cursor is on, within reach of the basic hit: what to do to it.</summary>
    private Action<float>? Under(Hero h)
    {
        float best = 1.6f;
        Action<float>? does = null;
        foreach (Hero o in Heroes)
            if (o.Side != h.Side && o.Alive && Near(o.At))
                does = hurts => Hurt(o, hurts, h.Entity, h);
        foreach (Mob m in _mobs)
            if (m.Side != h.Side && Near(m.At))
                does = hurts => Hurt(m, hurts, h.Entity, h);
        foreach (Tower t in Towers)
            if (t.Side != h.Side && t.Alive && Near(t.At))
                does = hurts => Hurt(t, hurts, h);
        return does;

        bool Near(Vector2 at)
        {
            if (Vector2.Distance(at, h.At) > BasicM || Vector2.Distance(at, h.Cursor) is var off && off >= best)
                return false;
            best = off;
            return true;
        }
    }

    private void Cast(Hero h, in CommandRecord c)
    {
        ushort id = c.Id;
        if (!h.Kit.Contains(id) || !h.Alive || h.Casting != 0)
            return;
        Rule r = Rules[id];
        if (Now < h.StunnedUntil)
            h.CastStunned++;
        else if (Now < h.SilencedUntil)
            h.CastSilenced++;
        else if (h.Mana < r.Mana)
            h.CastPoor++;
        else if (h.ReadyAt.GetValueOrDefault(id) > Now + 1e-3)
        {
            h.CastEarly++;
            h.UltEarly += id == Ult ? 1 : 0;
        }
        else
        {
            if (id is Bolt or Cone && NearestFoe(h, Rules[id].ReachM) is { } foe && Vector2.Distance(foe.At, CursorOf(h)) < 3)
            {
                // Did what stops them come first, where it could have?
                bool ready = h.Kit.Contains(Stun) && h.ReadyAt.GetValueOrDefault(Stun) <= Now && h.Mana >= Rules[Stun].Mana + r.Mana && Vector2.Distance(foe.At, h.At) < 0.9f * Rules[Stun].ReachM && Now >= foe.StunnedUntil;
                if (Now - h.StunCastAt < 2.5)
                    h.StunFirst++;
                else if (ready)
                    h.StunSkipped++;
                h.Combos += Now < foe.StunnedUntil ? 1 : 0;
            }
            h.StunCastAt = id == Stun ? Now : h.StunCastAt;
            h.Ults += id == Ult ? 1 : 0;
            h.Casts++;
            h.Mana -= r.Mana;
            h.ReadyAt[id] = Now + r.CooldownS * (h.Bought.Contains("focus") ? 0.85f : 1);
            (h.Casting, h.CastDoneAt, h.CastTo, h.CastOn) = (id, Now + r.CastS, CursorOf(h), c.TargetEntity);
        }
    }

    private Hero? NearestFoe(Hero h, float reach) => Heroes.Where(o => o.Side != h.Side && o.Alive && Vector2.Distance(o.At, h.At) < reach).MinBy(o => Vector2.Distance(o.At, h.At));

    /// <summary>The spell goes off.</summary>
    private void Let(Hero h)
    {
        ushort id = h.Casting;
        h.Casting = 0;
        Rule r = Rules[id];
        Vector2 way = h.CastTo - h.At;
        way = way.LengthSquared() < 1e-4f ? Turn(h.Yaw) : Vector2.Normalize(way);
        if (id is Stun or Bolt or Cone or Ult)
            h.Yaw = MathF.Atan2(way.Y, way.X);
        switch (id)
        {
            case Stun or Bolt:
                _shots.Add(new Shot { By = h, Kind = id, At = h.At, V = way * r.SpeedMS, Left = r.ReachM });
                break;
            case Ult:
                Vector2 to = h.CastTo - h.At;
                _shots.Add(new Shot { By = h, Kind = id, At = h.At + (to.Length() > r.ReachM ? way * r.ReachM : to), LandsAt = Now + r.DelayS });
                break;
            case Cone:
                foreach (Hero o in Heroes)
                    if (o.Side != h.Side && o.Alive && In(o.At))
                    {
                        o.SilencedUntil = Now + 1.2;
                        Hurt(o, r.Hurts * h.Power, h.Entity, h);
                    }
                foreach (Mob m in _mobs.ToArray())
                    if (m.Side != h.Side && In(m.At))
                        Hurt(m, r.Hurts * h.Power, h.Entity, h);
                break;
            case Ward or Mend:
                Hero? friend = Heroes.Find(o => o.Entity == h.CastOn && o.Side == h.Side && o.Alive && Vector2.Distance(o.At, h.At) < r.ReachM + 1) ?? h;
                float before = friend.Hp;
                if (id == Ward)
                    (friend.Shield, friend.ShieldUntil) = (130, Now + 4);
                else
                    friend.Hp = Math.Min(friend.HpMax, friend.Hp + 120);
                h.Healed += friend.Hp - before;
                h.Helped += friend != h ? 1 : 0;
                break;
            case Dash:
                h.FastUntil = Now + 2;
                break;
            case Home:
                h.At = Bases[h.Side];
                h.Recalls++;
                break;
        }

        bool In(Vector2 at) => Vector2.Distance(at, h.At) is var d && d < r.ReachM && (d < 0.5f || Vector2.Dot((at - h.At) / d, way) > MathF.Cos(35 * MathF.PI / 180));
    }

    private void Fly()
    {
        foreach (Shot s in _shots.ToArray())
        {
            if (s.Kind == Ult)
            {
                if (Now < s.LandsAt)
                    continue;
                foreach (Hero o in Heroes)
                    if (o.Side != s.By.Side && o.Alive && Vector2.Distance(o.At, s.At) < Rules[Ult].AreaM)
                    {
                        o.SlowedUntil = Now + 1.5;
                        Hurt(o, Rules[Ult].Hurts * s.By.Power, s.By.Entity, s.By);
                    }
                foreach (Mob m in _mobs.ToArray())
                    if (m.Side != s.By.Side && Vector2.Distance(m.At, s.At) < Rules[Ult].AreaM)
                        Hurt(m, Rules[Ult].Hurts, s.By.Entity, s.By);
                _shots.Remove(s);
                continue;
            }
            s.At += s.V * Dt;
            s.Left -= s.V.Length() * Dt;
            Rule r = Rules[s.Kind];
            foreach (Hero o in Heroes)
                if (o.Side != s.By.Side && o.Alive && Vector2.Distance(o.At, s.At) < r.AreaM + 0.45f && s.Hit.Add(o.Entity))
                {
                    if (s.Kind == Stun)
                    {
                        (o.StunnedUntil, s.By.StunHitAt, s.Left) = (Now + 1.4, Now, 0);
                        if (Heroes.Exists(f => f.Side == s.By.Side && f != s.By && o.LastFoe == f.Entity && Now - o.LastHitAt < 2.5))
                            s.By.HelpNear++; // held somebody who was at one of its own
                    }
                    Hurt(o, r.Hurts * s.By.Power, s.By.Entity, s.By);
                }
            foreach (Mob m in _mobs.ToArray())
                if (m.Side != s.By.Side && Vector2.Distance(m.At, s.At) < r.AreaM + 0.3f && s.Hit.Add(m.Entity))
                    Hurt(m, 0.7f * r.Hurts, s.By.Entity, s.By);
            if (s.Left <= 0 || Map.IsBlocked(s.At))
                _shots.Remove(s);
        }
    }

    // ---- What hurts ----

    private void Hurt(Hero o, float much, uint by, Hero? hero)
    {
        if (!o.Alive)
            return;
        float taken = Math.Min(o.Shield, much);
        o.Shield -= taken;
        if (taken > 0)
            foreach (Hero w in Heroes)
                if (w.Side == o.Side && w.Kit.Contains(Ward))
                {
                    w.Shielded += w.CastOn == o.Entity ? taken : 0;
                }
        much -= taken;
        o.LastHurtAt = Now;
        if (hero is not null)
        {
            hero.HeroDamage += Math.Min(much, o.Hp);
            (hero.LastFoe, hero.LastHitAt) = (o.Entity, Now);
            foreach (Tower t in Towers)
                if (t.Side == o.Side && t.Alive && Vector2.Distance(t.At, hero.At) < TowerM && Vector2.Distance(t.At, o.At) < TowerM + 2)
                    (t.Cross, t.CrossUntil) = (hero.Entity, Now + 2.5);
        }
        o.Hp = o.Fixed ? Math.Max(o.Hp - much, Math.Min(o.Hp, 0.15f * o.HpMax)) : o.Hp - much;
        Say(new EventRecord { Kind = EventKind.Damage, A = o.Entity, B = by, Value = much / o.HpMax }, o.Side);
        if (o.Hp > 0)
            return;
        (o.Hp, o.Alive, o.V, o.Casting, o.BackAt) = (0, false, default, 0, Now + 7 + Now / 60);
        o.Deaths++;
        Say(new EventRecord { Kind = EventKind.Death, A = o.Entity, B = by }, o.Side);
        if (hero is null)
            return;
        hero.Kills++;
        Pay(hero, 180);
    }

    private static void Pay(Hero h, float gold)
    {
        h.Gold += gold;
        h.GoldMade += gold;
    }

    private void Hurt(Mob m, float much, uint by, Hero? hero)
    {
        if (m.Hp <= 0)
            return;
        m.Hp -= much;
        if (hero is not null)
            Say(new EventRecord { Kind = EventKind.Damage, A = m.Entity, B = by, Value = much / m.HpMax }, m.Side);
        if (m.Hp > 0)
            return;
        MinionsFallen++;
        _mobs.Remove(m);
        if (hero is null)
            return;
        hero.LastHits++;
        Pay(hero, 24);
    }

    private void Hurt(Tower t, float much, Hero? hero)
    {
        // The core holds while no lane to it is open.
        if (!t.Alive || t.Core && !Enumerable.Range(0, _lanes.Length).Any(l => Towers.TrueForAll(o => o.Side != t.Side || o.Lane != l || !o.Alive)))
            return;
        if (hero is not null)
            hero.TowerDamage += Math.Min(much, t.Hp);
        t.Hp -= much;
        if (t.Hp > 0)
            return;
        (t.Hp, t.Alive) = (0, false);
        if (t.Core)
            Winner = 1 - t.Side;
        foreach (Hero h in Heroes)
            if (h.Side != t.Side)
                Pay(h, 80);
    }

    // ---- Waves and towers ----

    private void Waves()
    {
        if (Plan.Waves && Now >= _nextWave)
        {
            _nextWave += WaveS;
            for (int side = 0; side < 2; side++)
                for (int l = 0; l < _lanes.Length; l++)
                    for (int i = 0; i < 4; i++)
                        _mobs.Add(new Mob { Entity = _nextMob++, Side = side, Lane = l, Leg = 1, At = Along(l, side, 0.06f) + 0.9f * Turn(i * 1.6f), Hp = i == 3 ? 150 : 240, HpMax = i == 3 ? 150 : 240, Ranged = i == 3 });
        }
        foreach (Mob m in _mobs.ToArray())
        {
            if (m.Hp <= 0)
                continue;
            float reach = m.Ranged ? 5 : 1.6f;
            Mob? foe = null;
            Hero? hero = null;
            Tower? tower = null;
            Vector2 to = default;
            float best = 6.5f;
            foreach (Mob o in _mobs)
                if (o.Side != m.Side && Vector2.Distance(o.At, m.At) is var d && d < best)
                    (foe, best, to) = (o, d, o.At);
            foreach (Tower t in Towers)
                if (foe is null && t.Side != m.Side && t.Alive && Vector2.Distance(t.At, m.At) is var d && d < best + 1)
                    (tower, best, to) = (t, d - 1, t.At);
            foreach (Hero o in Heroes)
                if (foe is null && tower is null && o.Side != m.Side && o.Alive && Vector2.Distance(o.At, m.At) is var d && d < Math.Min(best, 4))
                    (hero, best, to) = (o, d, o.At);
            bool any = foe is not null || tower is not null || hero is not null;
            if (any && best <= reach)
            {
                m.V = default;
                if (Now < m.HitsAt)
                    continue;
                m.HitsAt = Now + 1;
                if (foe is not null)
                    Hurt(foe, m.Ranged ? 22 : 14, m.Entity, null);
                else if (tower is not null)
                    Hurt(tower, m.Ranged ? 24 : 14, null);
                else
                    Hurt(hero!, m.Ranged ? 14 : 9, m.Entity, null);
                continue;
            }
            if (!any)
            {
                Vector2[] way = _lanes[m.Lane];
                Vector2 At(int leg) => m.Side == 0 ? way[leg] : way[way.Length - 1 - leg];
                if (m.Leg < way.Length - 1 && Vector2.Distance(At(m.Leg), m.At) < 2.5f)
                    m.Leg++;
                to = At(m.Leg) + 0.8f * Turn(m.Entity * 1.7f);
            }
            Vector2 step = to - m.At;
            m.V = step.LengthSquared() < 0.01f ? default : Vector2.Normalize(step) * 3.4f;
            m.At += m.V * Dt;
        }
    }

    private void Shoot(Tower t)
    {
        if (!t.Alive || Now < t.ShootsAt)
            return;
        // Whoever hurts one of its own under it; else the wave; else whoever is nearest.
        Hero? cross = Now < t.CrossUntil ? Heroes.Find(h => h.Entity == t.Cross && h.Alive && Vector2.Distance(h.At, t.At) < TowerM) : null;
        Mob? mob = cross is null ? _mobs.Where(m => m.Side != t.Side && Vector2.Distance(m.At, t.At) < TowerM).MinBy(m => m.Entity) : null;
        Hero? hero = cross ?? (mob is null ? Heroes.Where(h => h.Side != t.Side && h.Alive && Vector2.Distance(h.At, t.At) < TowerM).MinBy(h => Vector2.Distance(h.At, t.At)) : null);
        if (hero is null && mob is null)
            return;
        t.ShootsAt = Now + TowerEveryS;
        if (hero is not null)
            Hurt(hero, 105, t.Entity, null);
        else
            Hurt(mob!, 95, t.Entity, null);
    }

    // ---- Shop ----

    private void Shop()
    {
        foreach (Hero h in Heroes)
        {
            if (Worlds[h.Side] is not { } world || !h.Alive || Now < h.StateSentAt + 1 || Vector2.Distance(h.At, Bases[h.Side]) > HomeM || h.Gold < 300 || h.Bought.Count == Manifest.Progression!.Catalog.Count)
                continue;
            h.StateSentAt = Now;
            LoadoutUpdateMessage? wants = world.OnLoadoutState(new LoadoutStateMessage { Slot = h.Slot, Level = 1, Currency = (int)h.Gold, OwnedIds = [.. h.Bought] });
            foreach (string id in wants?.BuyIds ?? [])
            {
                CatalogItemSpec? item = Manifest.Progression!.Catalog.Find(i => i.Id == id);
                if (item is null || h.Bought.Contains(id) || item.Price > h.Gold || item.PrereqIds?.Exists(p => !h.Bought.Contains(p)) == true)
                {
                    h.BadBuys++;
                    continue;
                }
                h.Gold -= item.Price;
                h.Bought.Add(id);
                h.Purchases++;
                h.Power += id switch { "blade" => 0.15f, "long_blade" => 0.25f, _ => 0 };
                float more = id switch { "plate" => 120, "great_plate" => 220, _ => 0 };
                (h.HpMax, h.Hp) = (h.HpMax + more, h.Hp + more);
            }
        }
    }

    // ---- What came of it ----

    private void Tally()
    {
        foreach (Hero h in Heroes)
        {
            Tower? over = h.Alive ? Towers.Find(t => t.Side != h.Side && t.Alive && Vector2.Distance(t.At, h.At) < TowerM) : null;
            h.PressureS += over is not null ? Dt : 0;
            bool low = over is not null && !_mobs.Exists(m => m.Side == h.Side && Vector2.Distance(m.At, over.At) < TowerM)
                && Heroes.Exists(o => o.Side != h.Side && o.Alive && o.Hp < 0.22f * o.HpMax && Vector2.Distance(o.At, over.At) < TowerM + 3);
            h.Dives += low && !h.InDive ? 1 : 0;
            h.InDive = low;
        }
    }

    public int IllegalCasts => Heroes.Sum(h => h.CastStunned + h.CastSilenced + h.CastPoor + h.CastEarly);
    public long Faults => Worlds.Sum(w => w?.Stats.Faults ?? 0);

    public string Summary()
    {
        System.Text.StringBuilder s = new();
        s.AppendLine($"{_lanes.Length} lane(s), {Plan.PerSide} a side, {Now:F0} s, {(Winner < 0 ? "nobody has won" : $"side {Winner} won")}; towers fallen {Towers.Count(t => t.Side == 0 && !t.Alive)}/{Towers.Count(t => t.Side == 1 && !t.Alive)}, hurt {Towers.Count(t => t.Hp < t.HpMax)}, minions fallen {MinionsFallen}, casts refused {IllegalCasts}, bad purchases {Heroes.Sum(h => h.BadBuys)}, {Faults} faults");
        s.AppendLine("  side.slot  kills deaths  last hits   gold  bought  recalls  hero dmg  tower dmg  under tower s  dives  helped  stun first/skipped  ults");
        foreach (Hero h in Heroes)
            s.AppendLine($"  {h.Side}.{h.Slot,-7}  {h.Kills,5} {h.Deaths,6}  {h.LastHits,9}  {h.GoldMade,5:F0}  {h.Purchases,6}  {h.Recalls,7}  {h.HeroDamage,8:F0}  {h.TowerDamage,9:F0}  {h.PressureS,13:F0}  {h.Dives,5}  {h.Helped + h.HelpNear,6}  {h.StunFirst,10}/{h.StunSkipped,-7}  {h.Ults,4}");
        return s.ToString();
    }

    public void Dispose()
    {
        foreach (World? w in Worlds)
            w?.Close();
    }

    /// <summary><c>--moba-arena</c>: five a side on three lanes for so long, and the one-lane slice before it.</summary>
    public static int Demo(ulong seed, int matches, int seconds, string? record)
    {
        bool well = true;
        for (int m = 0; m < matches; m++)
            foreach (MobaPlan plan in new[] { MobaPlan.ThinSlice(), MobaPlan.Full() })
            {
                Stopwatch took = Stopwatch.StartNew();
                using MobaArena arena = new(plan, seed + (ulong)m, record);
                arena.Play(seconds);
                Console.Write($"seed {seed + (ulong)m}: " + arena.Summary());
                Console.WriteLine($"  both brains and the arena {took.Elapsed.TotalMilliseconds / Math.Max(1, arena._tick):F3} ms a tick");
                foreach (World? w in arena.Worlds)
                {
                    if (w?.LastFault is { } fault)
                        Console.WriteLine("  FAULT " + fault);
                    if (w?.RecordingPath is { } path)
                        Console.WriteLine("  recorded to " + path);
                }
                well &= arena.Faults == 0 && arena.Towers.Exists(t => t.Hp < t.HpMax);
            }
        return well ? 0 : 1;
    }
}
