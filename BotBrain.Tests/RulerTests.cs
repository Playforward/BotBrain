using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>What a distance, a time and a head count are shares of (WorldContext.Rulers.cs), and how tall people are (BodyHeights.cs).</summary>
public sealed class RulerTests
{
    private static GridMap Ground(int size) => new("rulers-" + size, size, size, 1f, new byte[size * size],
        [.. new[] { 0.02f, 0.98f }.SelectMany(x => new[] { 0.02f, 0.98f }.Select(y => new MapPoint(MapPointKind.Interest, 255, 0, new Vector2(x, y) * size, 1)))]);

    private static World Game(int metres = 300, float rifle = 80, TuningProfile? tuning = null, BodySpec? body = null, bool guns = true)
    {
        GridMap map = Ground(metres);
        Manifest m = new()
        {
            Title = "t",
            Controls = [new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint"], Body = body }],
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
            KitCatalog = guns ? [new ItemSheet { Id = 1, Class = "rifle", RangeM = [5, rifle] }.ToKit(), new ItemSheet { Id = 2, Class = "shotgun", RangeM = [0, 20] }.ToKit(), new ItemSheet { Id = 3, Class = "sniper", RangeM = [5, 150] }.ToKit()] : [],
            Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
        };
        return new World(1, m, map, new BrainOptions { Tuning = tuning });
    }

    /// <summary><paramref name="seconds"/> of play with so many on each side, <paramref name="deaths"/> of them dying in all.</summary>
    private static void Play(World world, int perSide, int seconds, int deaths = 0)
    {
        ObserveFrame f = new() { EntityCount = 2 * perSide };
        for (int i = 0; i < 2 * perSide; i++)
            f.Entities[i] = new EntityRecord { Id = (uint)i + 1, Kind = EntityKind.Player, Team = (byte)(i % 2), Flags = EntityFlags.Alive, X = 20 + i, Y = 20, Health = 254 };
        ActFrame act = new();
        for (int t = 0; t < seconds * 30; t++)
        {
            f.Tick = (uint)t;
            f.TimeMs = (uint)(t * 1000 / 30);
            world.Tick(f, act);
            if (deaths > 0 && t > 0 && t % 30 == 0)
            {
                EventBatch dead = new();
                for (int k = 0; k < deaths / seconds; k++)
                    dead.Add(new EventRecord { Kind = EventKind.Death, A = 1, B = 2 });
                world.OnEvents(dead);
            }
        }
    }

    [Fact]
    public void A_game_as_big_as_the_numbers_were_set_for_plays_by_them_exactly()
    {
        TuningProfile tuning = new();
        World world = Game(tuning: tuning);
        Play(world, perSide: 32, seconds: 40);
        Assert.Equal((1f, 1f, 1f, 1f, 1f), (world.Ctx.MapScale, world.Ctx.GunScale, world.Ctx.LifeScale, world.Ctx.MatchScale, world.Ctx.SideScale));
        Assert.Same(tuning, world.Tuning); // not so much as a copy
    }

    [Fact]
    public void Shorter_rifles_shorten_what_counts_as_far()
    {
        Assert.Equal(55f / 80f, Game(rifle: 55).Ctx.GunScale);
        Assert.Equal(1f, Game(rifle: 300).Ctx.GunScale); // never more: nothing was set for that
        Assert.Equal(1f, Game(guns: false).Ctx.GunScale); // a game that does not say
    }

    [Fact]
    public void A_sniper_does_not_give_up_its_reach_because_the_rifles_are_short()
    {
        World world = Game(rifle: 40);
        Assert.Equal(40f, world.Ctx.ByHeldGun(new EntityRecord { HeldItem = 1 }, 80f));
        Assert.Equal(40f, world.Ctx.ByHeldGun(new EntityRecord { HeldItem = 2 }, 80f)); // the shotgun: no less than a rifle's share
        Assert.Equal(80f, world.Ctx.ByHeldGun(new EntityRecord { HeldItem = 3 }, 80f));
        Assert.Equal(80f, Game(rifle: 80).Ctx.ByHeldGun(new EntityRecord { HeldItem = 2 }, 80f));
    }

    [Fact]
    public void Quick_deaths_a_short_clock_and_small_sides_are_measured()
    {
        World world = Game();
        world.SetGoals(new GoalsMessage { Goals = [new ScoreRaceGoal { Target = 50, TimeLeftS = 600 }] });
        Assert.Equal(0.5f, world.Ctx.MatchScale);
        Play(world, perSide: 6, seconds: 40, deaths: 80);
        Assert.Equal(6f / 32f, world.Ctx.SideScale);
        Assert.InRange(world.Ctx.LifeScale, 0.25f, 0.5f); // 480 s lived and 80 deaths, with 20 usual lives assumed before them
    }

    [Fact]
    public void Settings_shrink_too_but_not_those_the_game_set_for_itself()
    {
        const string json = """{ "pace": { "close_in_m": 40 }, "titles": { "t": { "pace": { "careful_enemy_m": 9 } } } }""";
        TuningProfile read = TuningProfile.LoadFromJson(json, "t");
        TuningProfile half = read.ScaledBy(r => r == Ruler.Map ? 0.5f : 1f);
        Assert.Equal(9f, half.Pace.CarefulEnemyM); // its own
        Assert.Equal(20f, half.Pace.CloseInM); // the file's, for every game
        Assert.Equal(0.5f * new CommitTuning().CueHearM, half.Commit.CueHearM); // left as it was
        Assert.Equal(new CombatTuning().HolderEngageRange, half.Combat.HolderEngageRange); // on another ruler
        Assert.Equal(40f, read.Pace.CloseInM); // what was read stays as read
        Assert.Equal(read.ComputeHash(), TuningProfile.LoadFromJson(json, "t").ComputeHash());
    }

    [Fact]
    public void Every_marked_setting_is_a_distance_or_a_time_that_can_be_scaled()
    {
        TuningProfile one = new(), half = one.ScaledBy(_ => 0.5f);
        Assert.NotEqual(one.ComputeHash(), half.ComputeHash());
        Assert.Equal(one.ComputeHash(), one.ScaledBy(_ => 1f).ComputeHash()); // the copy loses nothing
    }

    [Fact]
    public void A_body_is_as_tall_as_its_game_says()
    {
        Assert.Equal(1.6f, Game().Ctx.EyeHeight);
        World tall = Game(body: new BodySpec { EyeM = 1.7f });
        Assert.Equal(1.7f, tall.Ctx.EyeHeight);
        Assert.Equal(1.275f, tall.Ctx.ChestHeight, 1e-4f); // left out: in proportion
        Assert.Equal(1.1f, Game(body: new BodySpec { EyeM = 1.7f, ChestM = 1.1f }).Ctx.ChestHeight);
        BodyHeights big = new(3.2f, 2.4f);
        Assert.Equal(2 * BodyHeights.Usual.AimOf(EntityFlags.Crouched), big.AimOf(EntityFlags.Crouched), 1e-4f);
        Assert.Equal(2 * BodyHeights.Usual.GunOf(EntityFlags.Prone), big.GunOf(EntityFlags.Prone), 1e-4f);
    }

    [Theory]
    [InlineData(40f, nameof(KitRole.Generalist))] // a machine gun nearly as good as its game's rifles is no close-range gun
    [InlineData(22f, nameof(KitRole.Brawler))]
    [InlineData(150f, nameof(KitRole.Marksman))]
    public void A_gun_is_long_or_short_beside_its_own_games_rifles(float reach, string expected)
    {
        World world = Game(rifle: 55);
        world.AddAgent(0, 0);
        KitRole role = world.Shooter.KitRoleForTest(world.Agents[0], reach);
        Assert.True(role.ToString() == expected || expected == nameof(KitRole.Brawler) && role == KitRole.Breacher, $"{reach} m: {role}");
        Assert.True(Game(rifle: 80) is var full && full.AddAgent(0, 0) is not null
            && full.Shooter.KitRoleForTest(full.Agents[0], 40f) is KitRole.Brawler or KitRole.Breacher, "beside an 80 m rifle, 40 m is close");
    }

    [Fact]
    public void Where_the_game_minds_it_nobody_opens_fire_far_past_what_the_gun_can_do()
    {
        EntityRecord shotgunner = new() { HeldItem = 2 };
        World minds = Game(tuning: new TuningProfile { Rulers = new RulerTuning { FireReach = 1.5f } });
        Assert.False(minds.Ctx.OutOfGunReach(shotgunner, 29f));
        Assert.True(minds.Ctx.OutOfGunReach(shotgunner, 31f));
        Assert.False(minds.Ctx.OutOfGunReach(new EntityRecord { HeldItem = 99 }, 500f)); // a gun it knows nothing of
        Assert.False(Game().Ctx.OutOfGunReach(shotgunner, 500f)); // off unless a game asks for it
    }
}
