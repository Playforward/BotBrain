using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>One set of feelings and the moods they make (EmotionEngine.cs, V2-D).</summary>
public sealed class EmotionEngineTests
{
    private static Mood Of(Mood now, float anger = 0, float fear = 0, float pride = 0, float restless = 0, bool hot = true, bool warm = false) =>
        EmotionEngine.MoodOf(anger, fear, pride, restless, hot, warm, now);

    /// <summary>Each mood starts at its own level and not under it, stays until the lower one, and then ends.</summary>
    [Theory]
    [InlineData(nameof(Mood.OnFire), 0.78f, 0.55f, nameof(Mood.Confident))]
    [InlineData(nameof(Mood.Confident), 0.45f, 0.25f, nameof(Mood.Steady))]
    [InlineData(nameof(Mood.Reckless), 0.55f, 0.30f, nameof(Mood.Steady))]
    [InlineData(nameof(Mood.Sulky), 0.55f, 0.30f, nameof(Mood.Steady))]
    [InlineData(nameof(Mood.Shaken), 0.55f, 0.30f, nameof(Mood.Steady))]
    [InlineData(nameof(Mood.Bored), 0.75f, 0.40f, nameof(Mood.Steady))]
    public void A_mood_starts_at_one_level_and_ends_at_a_lower_one(string name, float enter, float exit, string after)
    {
        Mood mood = Enum.Parse<Mood>(name), next = Enum.Parse<Mood>(after);
        Mood At(float level, Mood now) => mood switch
        {
            Mood.OnFire or Mood.Confident => Of(now, pride: level),
            Mood.Reckless => Of(now, anger: level),
            Mood.Sulky => Of(now, anger: level, hot: false),
            Mood.Shaken => Of(now, fear: level),
            _ => Of(now, restless: level),
        };
        Assert.NotEqual(mood, At(enter - 0.01f, Mood.Steady));
        Assert.Equal(mood, At(enter, Mood.Steady));
        Assert.Equal(mood, At(exit, mood));
        Assert.Equal(next, At(exit - 0.01f, mood));

        // A level shaking about either edge changes the mood once at the most.
        foreach (float edge in new[] { enter, exit })
        {
            Mood now = edge == enter ? Mood.Steady : mood;
            int changes = 0;
            for (int i = 0; i < 200; i++)
            {
                Mood then = At(edge + (i % 2 == 0 ? 0.02f : -0.02f), now);
                if (then != now && (then == mood || now == mood))
                    changes++;
                now = then;
            }
            Assert.InRange(changes, 0, 1);
        }
    }

    [Fact]
    public void Warming_up_is_what_is_left_when_nothing_else_is_felt()
    {
        Assert.Equal(Mood.WarmUp, Of(Mood.Steady, warm: true));
        Assert.Equal(Mood.Steady, Of(Mood.WarmUp));
        Assert.Equal(Mood.Confident, Of(Mood.WarmUp, pride: 0.5f, warm: true));
        Assert.Equal(Mood.Reckless, Of(Mood.OnFire, anger: 0.6f, pride: 0.9f)); // a tilt goes before a streak
        Assert.Equal(Mood.OnFire, Of(Mood.Shaken, fear: 0.9f, pride: 0.8f)); // and a streak before a fright
    }

    private static World NewWorld(ulong seed, bool on = true, bool feelings = true)
    {
        GridMap map = MapGenerator.Generate(3, 128, buildings: false);
        Manifest manifest = new()
        {
            Title = "test", Build = "1", TickHz = 30,
            Space = new SpaceSpec { Map = new MapRef { Id = map.Id, Hash = map.Hash() } },
            Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
        };
        manifest.SetControl(new ControlContract { ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter", Actions = ["fire", "sprint"], Look = new LookSpec(), Move = new MoveSpec { WalkMS = 4, SprintMS = 6 } });
        TuningProfile tuning = new();
        tuning.Individuality.UnifiedEmotions = on;
        tuning.Individuality.Feelings.Enabled = feelings;
        World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = seed, Tuning = tuning });
        world.AddAgent(0, 0);
        return world;
    }

    private static (World World, Agent Bot) With(Func<Persona, bool> want)
    {
        for (ulong seed = 1; seed < 20000; seed++)
        {
            if (!want(Persona.Generate(seed * 1000003UL + 17)))
                continue;
            World world = NewWorld(seed);
            Agent a = world.Agents[0];
            a.Spawn.Lives = 5;
            a.Tonight.Session = SessionCondition.Steady;
            return (world, a);
        }
        throw new InvalidOperationException("no such persona");
    }

    /// <summary>The same things happening make a tilt of one and the other sort in those they get to, and none in the even-tempered.</summary>
    [Fact]
    public void Events_move_the_levels_and_the_mood_follows()
    {
        (World w, Agent hot) = With(p => p.Composure < -0.5f && p.Profile!.Volatility > 0.85f);
        for (int i = 0; i < 4; i++)
            w.Mind.FeelForTest(hot, anger: 0.32f);
        Assert.Equal(Mood.Reckless, hot.Social.Mood);
        Assert.True(w.Mind.FeltDrive(hot) > 0.4f);

        (w, Agent cold) = With(p => p.Composure > 0.3f && p.Profile!.Spite > 0.8f);
        for (int i = 0; i < 6; i++)
            w.Mind.FeelForTest(cold, anger: 0.32f);
        Assert.Equal(Mood.Sulky, cold.Social.Mood);
        Assert.True(w.Mind.FeltDrive(cold) < -0.3f);

        (w, Agent calm) = With(p => p.Profile!.Volatility < 0.1f && p.Profile.Spite < 0.2f && p.Profile.Aggression < 0.4f);
        w.Mind.FeelForTest(calm, anger: 0.32f);
        w.Mind.FeelForTest(calm, anger: 0.32f);
        Assert.Equal(Mood.Steady, calm.Social.Mood);

        (w, Agent nervy) = With(p => p.Profile!.Nerve < 0.1f);
        for (int i = 0; i < 5; i++)
            w.Mind.FeelForTest(nervy, fear: 0.2f);
        Assert.Equal(Mood.Shaken, nervy.Social.Mood);
        Assert.True(w.Mind.FeltDrive(nervy) < -0.4f);
    }

    [Fact]
    public void Kills_make_a_streak_and_a_death_ends_it()
    {
        (World w, Agent a) = With(p => p.Profile!.Aggression is > 0.4f and < 0.6f);
        List<Mood> seen = [];
        for (int i = 0; i < 4; i++)
        {
            w.Mind.MoodKill(a);
            w.Mind.FeelKill(a, 0);
            seen.Add(a.Social.Mood);
        }
        Assert.Contains(Mood.Confident, seen);
        Assert.Equal(Mood.OnFire, seen[^1]);
        a.EntityIndex = 0;
        w.Mind.FeelDeath(a);
        w.Mind.MoodDeath(a);
        Assert.NotEqual(Mood.OnFire, a.Social.Mood);
        Assert.NotEqual(Mood.Confident, a.Social.Mood);
        Assert.Equal(0, a.Social.LifeKills);
    }

    /// <summary>Boredom that is spent is gone; and the mood alone, whatever set it, moves nothing: only the levels do, once.</summary>
    [Fact]
    public void Nothing_counts_twice()
    {
        (World w, Agent a) = With(p => p.Skill > 0.6f);
        w.Mind.GetBored(a, "nothing on");
        Assert.Equal(Mood.Bored, a.Social.Mood);
        w.Mind.BoredomSpent(a, "went for a look");
        Assert.Equal(Mood.Steady, a.Social.Mood);

        float push = w.Mind.MoodPushMult(a), duck = w.Mind.MoodDuckMult(a);
        a.Social.Mood = Mood.OnFire;
        Assert.Equal(push, w.Mind.MoodPushMult(a));
        Assert.Equal(duck, w.Mind.MoodDuckMult(a));
        a.Social.Mood = Mood.Steady;
        a.Felt.Pride = 1f;
        Assert.InRange(w.Mind.MoodPushMult(a) / push, 1.3f, 1.8f);
    }

    [Fact]
    public void Off_or_without_feelings_the_older_moods_run()
    {
        World off = NewWorld(4, on: false), none = NewWorld(4, feelings: false);
        foreach (World w in new[] { off, none })
        {
            Agent a = w.Agents[0];
            Assert.False(w.Mind.EmotionsOn);
            w.Mind.MoodKill(a);
            w.Mind.MoodKill(a);
            w.Mind.MoodKill(a);
            Assert.Equal(Mood.OnFire, a.Social.Mood); // counted, as it was
            Assert.Equal(0f, a.Felt.Restlessness);
        }
    }
}
