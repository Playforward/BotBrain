namespace BotBrain.Core;

/// <summary>
/// One set of feelings (V2-D). Four levels from 0 to 1, moved by what happens to a player as far as its temperament lets them, and
/// wearing off by themselves; its mood is what they add up to, read off with room between where it starts and where it ends,
/// so that it does not flicker. What a mood used to do on top of a feeling is gone: how it plays follows
/// from the one push the levels give (<see cref="Drive"/>), counted once.
/// <para>Here are the sums only, on plain numbers; what happens when is in <see cref="MindSystem"/>, below. Every number is a
/// [guess] but the ten the work order gives (<see cref="OnFire"/> to <see cref="Bored"/>).
/// Off (<see cref="IndividualityTuning.UnifiedEmotions"/>): MindSystem.Moods.cs and MindSystem.Feelings.cs side by side, as before.</para>
/// </summary>
internal static class EmotionEngine
{
    /// <summary>Where a mood starts, and how far its level has to fall before it ends.</summary>
    internal readonly record struct MoodBand(float Enter, float Exit)
    {
        internal bool Holds(float level, bool already) => level >= (already ? Exit : Enter);
    }

    internal static readonly MoodBand OnFire = new(0.78f, 0.55f), Confident = new(0.45f, 0.25f), Tilted = new(0.55f, 0.30f),
        Shaken = new(0.55f, 0.30f), Bored = new(0.75f, 0.40f);

    /// <summary>The first lives of a match, for those who are not much good yet.</summary>
    internal const int WarmUpLives = 2;
    internal const float WarmUpSkill = 0.5f;

    /// <summary>
    /// The mood four levels make. Where two would do, the stronger thing to live through wins, always in the same order: a tilt over
    /// a streak, a streak over a fright, those over boredom, and anything over warming up.
    /// </summary>
    internal static Mood MoodOf(float anger, float fear, float pride, float restlessness, bool hot, bool warmingUp, Mood now)
    {
        if (Tilted.Holds(anger, now is Mood.Reckless or Mood.Sulky))
            return hot ? Mood.Reckless : Mood.Sulky;
        if (OnFire.Holds(pride, now == Mood.OnFire))
            return Mood.OnFire;
        if (Shaken.Holds(fear, now == Mood.Shaken))
            return Mood.Shaken;
        if (Confident.Holds(pride, now is Mood.Confident or Mood.OnFire))
            return Mood.Confident;
        if (Bored.Holds(restlessness, now == Mood.Bored))
            return Mood.Bored;
        return warmingUp ? Mood.WarmUp : Mood.Steady;
    }

    /// <summary>How strongly a player takes things: from its profile where it has one, else from the older traits.</summary>
    internal static MindSystem.Temperament TemperamentOf(Persona p)
    {
        if (p.Profile is not { } who)
            return MindSystem.TemperamentOf(p) with { AngerLean = p.Composure < 0 ? 1f : ColdLean };
        float Own(string name) => MathF.Exp(PersonaHash.Float(p.Seed, name, -0.35f, 0.35f));
        return new MindSystem.Temperament(
            Math.Clamp((0.35f + 0.65f * who.Volatility + 0.35f * who.Spite + 0.25f * who.Aggression) * Own("feel_anger"), 0.15f, 2f),
            Math.Clamp((0.20f + 1.15f * (1f - who.Nerve) + 0.35f * who.Volatility) * Own("feel_fear"), 0.1f, 2f),
            Math.Clamp((0.65f + 0.35f * who.Aggression + 0.25f * who.Volatility) * Own("feel_pride"), 0.2f, 2f),
            PersonaHash.Float(p.Seed, "feel_fade", 18f, 50f) * MathF.Exp(0.5f * (0.5f - who.Nerve)),
            p.Composure < 0 ? 1f : ColdLean);
    }

    /// <summary>What anger does to one who goes cold with it: gives less. More than this and a sulk makes another player of it: a rusher that drops its way in.</summary>
    private const float ColdLean = -0.35f;
    /// <summary>How much less one who sulks wants a fight on top of that; how it goes about one stays its own.</summary>
    internal const float Unwilling = 0.35f;

    /// <summary>Which way it all pushes: above 0 forward, below 0 back, -1 to 1.</summary>
    internal static float Drive(float anger, float fear, float pride, float angerLean) =>
        Math.Clamp(anger * angerLean + 0.8f * pride - 1.1f * fear, -1f, 1f);

    /// <summary>What happened, added to a level: less the fuller it is, by how it takes such things; relief is taken as it is.</summary>
    internal static float Add(float level, float amount, float gain) =>
        Math.Clamp(level + (amount > 0 ? amount * gain * (1f - 0.5f * level) : amount), 0f, 1f);

    internal static float Fade(float level, float seconds, float halfLife) => level * MathF.Pow(0.5f, seconds / halfLife);

    // ---- What the skills read: the push, once ----

    internal static float Chase(float drive) => MathF.Exp(0.55f * drive);
    internal static float Hunt(float drive) => MathF.Exp(0.5f * drive);
    internal static float Push(float drive) => MathF.Exp(0.6f * drive);
    internal static float Hold(float drive) => MathF.Exp(0.25f * drive);
    internal static float Pause(float drive) => MathF.Exp(-0.6f * drive);
    internal static float Rest(float drive) => MathF.Exp(-0.4f * drive);
    internal static float Duck(float drive) => Math.Clamp(1f + 0.45f * drive, 0.6f, 1.5f);
    internal static float Leave(float drive) => MathF.Exp(-0.25f * drive);
    internal static float Camp(float drive) => MathF.Exp(-0.45f * drive);
}

internal sealed partial class MindSystem
{
    /// <summary>One set of feelings and moods; off, or without the feelings at all, the two older ones.</summary>
    internal bool EmotionsOn => _tuning.Individuality.UnifiedEmotions && FeelingsOn;

    /// <summary>Still finding its feet in this match.</summary>
    internal static bool WarmingUp(Agent a) => a.Spawn.Lives <= EmotionEngine.WarmUpLives && a.P.Skill < EmotionEngine.WarmUpSkill;

    /// <summary>The mood its levels make now; recorded when it is another one.</summary>
    private void SettleMood(Agent a, string cause) =>
        SetMood(a, EmotionEngine.MoodOf(a.Felt.Anger, a.Felt.Fear, a.Felt.Pride, a.Felt.Restlessness, a.Felt.Temper.AngerLean > 0, WarmingUp(a), a.Social.Mood), cause);

    /// <summary>Its temperament, taken once: one who sat down in a bad temper angers sooner all night.</summary>
    private Temperament TemperOf(Agent a)
    {
        if (!EmotionsOn)
            return TemperamentOf(a.P);
        Temperament t = EmotionEngine.TemperamentOf(a.P);
        return t with
        {
            Anger = t.Anger * (a.Tonight.Session == SessionCondition.AlreadyTilted ? 1.5f : 1f),
            FadeS = Ctx.ByLife(t.FadeS),
        };
    }

    /// <summary>A spawn: the quiet clock starts over, and a beginner's first lives start a little slower.</summary>
    private void EmotionSpawned(Agent a)
    {
        a.Social.SpawnedAt = a.Social.QuietSince = a.Felt.RestlessAt = _now;
        FadeFeelings(a);
        a.Felt.Restlessness = 0;
        if (WarmingUp(a))
        {
            a.Spawn.Beat = MathF.Min(a.Spawn.Beat * 1.45f, 3.6f);
            a.Spawn.BeatUntil = _now + a.Spawn.Beat;
            a.Spawn.ReadyUntil = Math.Max(a.Spawn.ReadyUntil, a.Spawn.BeatUntil);
        }
        SettleMood(a, a.Spawn.Lives <= WarmUpLives ? $"life {a.Spawn.Lives} of {WarmUpLives}" : "a new life");
    }

    private void EmotionPayback(Agent a)
    {
        FadeFeelings(a);
        a.Felt.Anger = MathF.Min(a.Felt.Anger, 0.25f);
        a.Felt.Pride = MathF.Max(a.Felt.Pride, 0.5f);
        SettleFeltShift(a, "nemesis payback");
        SettleMood(a, "nemesis payback");
    }

    /// <summary>
    /// Once a decision: with nothing going on round it, and a fight somewhere, it grows restless, the curious and the impatient soonest.
    /// Anything going on ends that at once. Being bored spends itself, so that nobody is bored for good.
    /// </summary>
    private void Restless(Agent a, bool quiet)
    {
        float dt = Math.Clamp((float)(_now - a.Felt.RestlessAt), 0f, 2f);
        a.Felt.RestlessAt = _now;
        if (!quiet)
            a.Felt.Restlessness = 0;
        else if (a.Social.Mood == Mood.Bored)
            a.Felt.Restlessness = EmotionEngine.Fade(a.Felt.Restlessness, dt, BoredLength);
        else
        {
            float itch = a.P.Profile is { } who ? 0.5f * who.Curiosity + 0.5f * (1f - who.Patience) : Math.Clamp(0.5f + 0.2f * a.P.Curiosity, 0f, 1f);
            a.Felt.Restlessness = MathF.Min(1f, a.Felt.Restlessness + dt * (0.5f + itch) / Ctx.ByLife(80f));
        }
        SettleMood(a, quiet ? $"{(int)(_now - a.Social.QuietSince)} s of quiet" : "something is going on");
    }

    private void SetRestlessness(Agent a, float level, string cause)
    {
        a.Felt.Restlessness = level;
        a.Felt.RestlessAt = _now;
        SettleMood(a, cause);
    }

    /// <summary>The push on how much it wants things: what it feels, and an angry one gone cold wants less of everything.</summary>
    private float Will(Agent a) => MathF.Max(-1f, FeltDrive(a) - (a.Felt.Temper.AngerLean < 0 ? EmotionEngine.Unwilling * a.Felt.Anger : 0f));

    /// <summary>What warming up still takes off going for people.</summary>
    private static float Unsure(Agent a) => WarmingUp(a) ? 0.85f : 1f;
}
