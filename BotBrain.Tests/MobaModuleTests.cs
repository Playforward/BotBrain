using System.IO.Compression;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Protocol;
using BotBrain.Sandbox;
using Hero = BotBrain.Sandbox.MobaArena.Hero;

namespace BotBrain.Tests;

/// <summary>Lanes, waves, towers and abilities (V2-H): the thin slice, who goes in under a tower, what follows a stun, the shop, and different people.</summary>
public sealed class MobaModuleTests(ITestOutputHelper output)
{
    private static bool Greedy(in MindFrame m) => m.Greed > 0.75f && m.DuelMentality == DuelMentality.EgoDuelist;
    private static bool Careful(in MindFrame m) => m.Greed < 0.25f && m.DuelMentality == DuelMentality.Pragmatist;

    // ---- The thin slice

    [Fact]
    public void MobaThinSliceTest()
    {
        int kills = 0, hits = 0, hurt = 0, stuns = 0;
        for (ulong seed = 1; seed <= 3; seed++)
        {
            using MobaArena arena = new(MobaPlan.ThinSlice(), seed);
            arena.Play(240);
            output.WriteLine($"seed {seed}: " + arena.Summary());
            Assert.Equal(0, arena.Faults);
            Assert.Equal(0, arena.IllegalCasts);
            Assert.All(arena.Heroes, h => Assert.True(h.LastHits > 0, "somebody never got to a wave"));
            kills += arena.Heroes.Sum(h => h.Kills);
            hits += arena.Heroes.Sum(h => h.LastHits);
            stuns += arena.Heroes.Sum(h => h.StunFirst);
            hurt += arena.Towers.Count(t => t.Hp < t.HpMax);
        }
        Assert.True(kills > 2 && hits > 60 && hurt > 1 && stuns > 3, $"kills {kills}, last hits {hits}, towers hurt {hurt}, stuns before a bolt {stuns}");
    }

    [Fact]
    public void Only_its_own_kind_of_game_plays_the_lanes()
    {
        using MobaArena arena = new(MobaPlan.ThinSlice(), 1);
        World world = arena.Worlds[0]!;
        Assert.Equal(["moba"], world.Ctx.Modules.Select(m => m.Id));
        Assert.Null(world.Mind.JobFor);
        Assert.Empty(world.SkippedGoals);
        Assert.Equal("moba", world.Ctx.ModuleOfMode[MobaArena.Mode]!.Id);
    }

    // ---- Under a tower

    [Fact]
    public void The_careful_stay_out_from_under_a_tower_and_the_greedy_go_in()
    {
        int Dived(ulong[] people)
        {
            int n = 0;
            for (int i = 0; i < people.Length; i++)
            {
                using MobaArena arena = new(new MobaPlan { Lanes = 1, PerSide = 1, TowersPerLane = 1, OneKit = true, Waves = false, StandIns = true }, 300 + (ulong)i, people: [[people[i]], null]);
                MobaArena.Tower tower = arena.Towers.First(t => t.Side == 1 && !t.Core);
                arena.Put(1, 0, tower.At + new Vector2(5, 0), 0.15f, stays: true);
                Hero h = arena.Put(0, 0, tower.At - new Vector2(10, 0), 1);
                h.Fixed = true; // it stands just outside for as long as it takes to have seen the other
                for (int t = 0; t < 2 * MobaArena.Hz; t++)
                    arena.Step();
                h.Fixed = false;
                for (int t = 0; t < 12 * MobaArena.Hz && h.PressureS < 0.5f; t++)
                    arena.Step();
                n += h.PressureS >= 0.5f ? 1 : 0;
            }
            return n;
        }
        int careful = Dived(People.Like(Careful, 20)), greedy = Dived(People.Like(Greedy, 20));
        output.WriteLine($"went in under the tower: careful {careful}/20, greedy {greedy}/20");
        Assert.True(careful <= 2, $"careful went in {careful} times of 20");
        Assert.True(greedy >= 8, $"greedy went in {greedy} times of 20");
    }

    // ---- Abilities, gold and the whole match

    [Fact]
    public void A_whole_match_is_played_by_the_rules()
    {
        int first = 0, skipped = 0, ults = 0;
        for (ulong seed = 1; seed <= 4; seed++)
        {
            using MobaArena arena = new(MobaPlan.Full(), seed);
            arena.Play(300);
            output.WriteLine($"seed {seed}: " + arena.Summary());
            Assert.Equal(0, arena.Faults);
            Assert.Contains(arena.Towers, t => t.Hp < t.HpMax);
            Assert.All(arena.Heroes, h =>
            {
                Assert.True(h.CastStunned + h.CastSilenced + h.CastPoor + h.UltEarly + h.CastEarly == 0, $"{h.Side}.{h.Slot} stunned {h.CastStunned}, silenced {h.CastSilenced}, poor {h.CastPoor}, early {h.CastEarly}");
                Assert.True(h.Purchases >= 1, $"seed {seed}: {h.Side}.{h.Slot} bought nothing with {h.GoldMade:F0} gold");
                Assert.Equal(0, h.BadBuys);
            });
            Assert.True(arena.Heroes.Sum(h => h.Recalls) > 5);
            first += arena.Heroes.Sum(h => h.StunFirst);
            skipped += arena.Heroes.Sum(h => h.StunSkipped);
            ults += arena.Heroes.Sum(h => h.Ults);
        }
        output.WriteLine($"stun first {first}, though ready not {skipped}; {ults} ults");
        Assert.True(first >= 0.85f * (first + skipped) && first > 30, $"stun first {first}, though ready not {skipped}");
        Assert.True(ults > 10);
    }

    [Fact]
    public void Nothing_is_cast_while_silenced_or_out_of_mana()
    {
        using MobaArena arena = new(MobaPlan.ThinSlice(), 5);
        for (int t = 0; t < 200 * MobaArena.Hz; t++)
        {
            foreach (Hero h in arena.Heroes)
            {
                if (t % 90 < 30)
                    h.SilencedUntil = arena.Now + 0.2;
                if (t % 1500 > 1200)
                    h.Mana = Math.Min(h.Mana, 40);
            }
            arena.Step();
        }
        Assert.Equal(0, arena.IllegalCasts);
        Assert.True(arena.Heroes.Sum(h => h.HeroDamage) > 0 && arena.Heroes.Sum(h => h.Casts) > 5, "nobody cast anything at all");
    }

    // ---- Different people

    [Fact]
    public void Bold_people_press_and_careful_people_look_out_for_each_other()
    {
        ulong[] bold = People.Like((in MindFrame m) => m.Aggression > 0.75f && m.Greed > 0.75f, 10), careful = People.Like((in MindFrame m) => m.Patience > 0.75f && m.TeamFocus > 0.75f, 10);
        float[] press = new float[2], help = new float[2];
        for (int match = 0; match < 8; match++)
        {
            // Each kind on each side in turn, five at a time, everybody with the same abilities.
            int side = match % 2;
            ulong[] b = [.. bold.Skip(match / 2 % 2 * 5).Take(5)], c = [.. careful.Skip(match / 2 % 2 * 5).Take(5)];
            using MobaArena arena = new(new MobaPlan { OneKit = true }, 40 + (ulong)match, people: side == 0 ? [b, c] : [c, b]);
            arena.Play(300);
            float minutes = (float)arena.Now / 60;
            foreach (Hero h in arena.Heroes)
            {
                int kind = h.Side == side ? 0 : 1;
                press[kind] += (h.HeroDamage + h.TowerDamage) / minutes;
                help[kind] += (h.Helped + h.HelpNear) / minutes;
            }
        }
        output.WriteLine($"damage to heroes and towers a minute: bold {press[0] / 40:F0}, careful {press[1] / 40:F0}; help given a minute: bold {help[0] / 40:F2}, careful {help[1] / 40:F2}");
        Assert.True(press[0] >= 1.5f * press[1], $"pressure {press[0]:F0} against {press[1]:F0}");
        Assert.True(help[1] >= 1.5f * help[0], $"help {help[1]:F1} against {help[0]:F1}");
    }

    // ---- What it sees, and what is written down

    [Fact]
    public void Nobody_knows_what_its_side_does_not_see()
    {
        using MobaArena arena = new(new MobaPlan { Lanes = 1, PerSide = 1, TowersPerLane = 1, Waves = false, StandIns = true }, 6);
        arena.Put(1, 0, new Vector2(100, 30), 1, stays: true); // far off in the dark
        for (int t = 0; t < 5 * MobaArena.Hz; t++)
            arena.Step();
        World world = arena.Worlds[0]!;
        Assert.False(world.Ctx.EntityIndex.TryGetValue(11, out int i) && world.Ctx.InFrame(i));
        Assert.DoesNotContain(world.Agents[0].Perception.Tracks, t => t.Entity == 11);
    }

    [Fact]
    public void The_recordings_are_whole_and_say_what_they_do()
    {
        string folder = Directory.CreateTempSubdirectory("moba").FullName;
        try
        {
            using (MobaArena arena = new(MobaPlan.Full(), 2, record: folder))
                arena.Play(60);
            string[] files = Directory.GetFiles(folder, "*.bbrec");
            Assert.Equal(2, files.Length); // one a side: what that side knew
            foreach (string path in files)
            {
                using GZipStream unzip = new(File.OpenRead(path), CompressionMode.Decompress);
                using MemoryStream all = new();
                unzip.CopyTo(all);
                string text = System.Text.Encoding.UTF8.GetString(all.ToArray());
                Assert.StartsWith("BBRC", text);
                Assert.Contains("\"module\":\"moba\"", text);
                Assert.Contains("to its lane", text);
            }
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>The same seeds are the same people whatever they play: nothing in the mind knows which game it is in.</summary>
    [Fact]
    public void The_same_people_sit_down_to_every_kind_of_game()
    {
        ulong[] seeds = [.. Enumerable.Range(1, 4).Select(i => (ulong)i * 7919)];
        using MobaArena moba = new(new MobaPlan { PerSide = 4 }, 1, people: [seeds, seeds]);
        using Platformer25DArena course = new(CoursePlan.ThinSlice(), 4, 1, people: seeds);
        TestWorld shooter = new(seeds);
        for (int i = 0; i < 4; i++)
        {
            string at = System.Text.Json.JsonSerializer.Serialize(moba.Worlds[0]!.Agents[i].P.Profile);
            Assert.Equal(at, System.Text.Json.JsonSerializer.Serialize(course.World.Agents[i].P.Profile));
            Assert.Equal(at, System.Text.Json.JsonSerializer.Serialize(shooter.World.Agents[i].P.Profile));
        }
    }

    internal sealed class TestWorld
    {
        public readonly World World;

        public TestWorld(ulong[] seeds)
        {
            GridSetup(out Manifest manifest, out Maps.GridMap map);
            World = new World(1, manifest, map, new BrainOptions { Seed = 9 });
            for (int i = 0; i < seeds.Length; i++)
                World.AddAgent(i, 0, new RosterEntry(i + 1, seeds[i], $"same-{i}", $"p{i}", "", 0f, null, null, 0));
        }

        private static void GridSetup(out Manifest manifest, out Maps.GridMap map)
        {
            map = new Maps.GridMap("flat", 32, 32, 1f, new byte[1024], []);
            manifest = BeliefMemorySideQuestTests.Game();
        }
    }
}
