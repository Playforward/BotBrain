using System.Numerics;

namespace BotBrain.Core;

/// <summary>The mood a bot's play is in over a match (MindSystem.Moods.cs).</summary>
internal enum Mood : byte
{
    /// <summary>No mood: the persona alone.</summary>
    Steady,
    /// <summary>The first life or two of the match: slightly slower and less sure. Not time-bound — the life count carries it.</summary>
    WarmUp,
    /// <summary>After two quick kills: pushes more, for a while.</summary>
    Confident,
    /// <summary>After quick deaths, a low-Composure bot pushes recklessly harder.</summary>
    Reckless,
    /// <summary>After quick deaths, a high-Composure bot backs off and sulks.</summary>
    Sulky,
    /// <summary>A long quiet stretch: one riskier roam pick toward the last known action, then done at first contact.</summary>
    Bored,
    /// <summary>Flow state: 3+ kills in a single life — minimal hesitation, relentless pre-aim and pushes.</summary>
    OnFire,
    /// <summary>Badly frightened: gives ground and keeps down until it wears off (EmotionEngine.cs only).</summary>
    Shaken,
}

/// <summary>
/// Moods over a match (and
///  — tilt and varied mistakes — done once
/// here; that file is not in the repo, see the plan's Notes). The research
/// (a large online team game, 597,680 matches, CHI PLAY 2024) found streak effects
/// small but real, so every effect is a small multiplier on a term the
/// skills already use — never a rebalance — and the whole state machine is
/// event-driven: kills, deaths, believed enemies, heard fire. Nothing turns
/// on a timer alone: every trigger is an event, and an expiry only ends
/// what an event began. State is a few floats per agent, touched on events
/// and on the per-agent decision cadence; there are no scans.
/// <para>Persona is never written. Composure enters twice: as the direction
/// split of tilt (low plays recklessly, high sulks [guess at the split])
/// and as its size, ×(1 − 0.5×Composure), so a composed bot barely tilts.
/// All constants below are [guess] under the same "small but real" note;
/// the population check is that no kills/hit%/still% figure moves over
/// about 10% in the wild sims.</para>
/// </summary>
internal sealed partial class MindSystem
{
    // ---- Confidence: two kills inside the window are a hot streak [guess: CHI PLAY 2024, small but real]. ----
    private float ConfidenceWindow => Ctx.ByLife(40f);
    /// <summary>How long the push runs once it starts [guess].</summary>
    private float ConfidenceLength => Ctx.ByLife(60f);

    // ---- Tilt: quick deaths. Two lives under the window, or three deaths inside the longer one [guess]. ----
    private float QuickDeathLife => Ctx.ByLife(30f);
    private float TiltDeathWindow => Ctx.ByLife(90f);
    /// <summary>Tilt's own length once triggered, drawn ±25 s around this per event [guess].</summary>
    private float TiltLength => Ctx.ByLife(85f);

    // ---- Boredom: a long quiet stretch [guess]. ----
    /// <summary>
    /// No believed enemy, no fresh team contact, no heard fire for this
    /// long. The plan's ~90 s was a guess for lonelier matches;
    /// measured in a 63-bot match the longest local quiet any bot got
    /// was 61 s (p50 32), so 45 s is what a long quiet stretch means there
    /// — on a quiet match it is simply reached sooner.
    /// </summary>
    private float BoredQuiet => Ctx.ByLife(45f);
    /// <summary>How near a believed enemy or a fresh team contact keeps a bot un-bored, metres.</summary>
    private const float BoredContactReach = 60f;
    /// <summary>Boredom spends itself in one pick and is gone by this at the outside, seconds.</summary>
    private float BoredLength => Ctx.ByLife(60f);

    // ---- Warm-up: the first life or two are slower and less sure [guess: "the first life or two"]. ----
    private const int WarmUpLives = 2;

    internal void SetMood(Agent a, Mood mood, string cause)
    {
        if (a.Social.Mood == mood)
            return;
        a.Social.Mood = mood;
        a.Social.MoodStarted = _now;
        RecordMood(a, mood, cause);
    }

    /// <summary>
    /// A mood change goes to the recording as block kind 10
    /// (<c>RecordJson</c>). Readers skip block kinds they do not know (the
    /// format note at the top of World.Recording.cs), so the viewer and the
    /// analysis tools built before this stay readable.
    /// </summary>
    private void RecordMood(Agent a, Mood mood, string cause) =>
        Ctx.RecordJson(BlockMood, new { tick = _tick, slot = a.Slot, mood = mood.ToString(), cause });

    /// <summary>
    /// Expiry, from <c>Decide</c> (once a decision cycle per agent — never a
    /// scan): only ends what an event began. Warm-up has no clock; it ends
    /// with the life count.
    /// </summary>
    public void MoodExpire(Agent a)
    {
        FeelingsReview(a); // MindSystem.Feelings.cs
        if (EmotionsOn || a.Social.Mood is Mood.Steady or Mood.WarmUp || _now < a.Social.MoodUntil)
            return;
        SetMood(a, Mood.Steady, "faded");
    }

    /// <summary>
    /// The kill feed (PerceptionSystem.Looking.cs <c>OnKill</c>). A kill breaks a
    /// tilt outright — the one mood an event of the bot's own undoes — and
    /// two inside the window make the bot push for a while. A kill and the
    /// streak feeling that follows cannot both hold.
    /// </summary>
    public void MoodKill(Agent a)
    {
        a.Social.LifeKills++;
        if (EmotionsOn)
            return; // FeelKill says what it does to it
        if (a.Social.Mood == Mood.Sulky)
        {
            a.Social.SulkyKillsToBreak--;
            if (a.Social.SulkyKillsToBreak <= 0)
                SetMood(a, Mood.Steady, "kills broke the funk");
            return;
        }
        if (a.Social.Mood == Mood.Reckless)
        {
            SetMood(a, Mood.Steady, "a kill broke it");
            return;
        }
        if (a.Social.LastKillAt > 0 && _now - a.Social.LastKillAt <= ConfidenceWindow)
            a.Social.KillStreak++;
        else
            a.Social.KillStreak = 1;
        float gap = (float)(_now - a.Social.LastKillAt);
        a.Social.LastKillAt = _now;
        if (a.Social.LifeKills >= 3)
        {
            SetMood(a, Mood.OnFire, $"on fire ({a.Social.LifeKills} kills in one life)");
            a.Social.MoodUntil = _now + 90f;
        }
        else if (a.Social.KillStreak >= 2)
        {
            SetMood(a, Mood.Confident, $"two kills {gap:F0} s apart");
            a.Social.MoodUntil = _now + ConfidenceLength;
        }
    }

    public void MoodNemesisPayback(Agent a)
    {
        if (EmotionsOn)
        {
            EmotionPayback(a);
            return;
        }
        a.Social.SulkyKillsToBreak = 0;
        if (a.Social.Mood != Mood.OnFire)
        {
            SetMood(a, Mood.Confident, "nemesis payback");
            a.Social.MoodUntil = _now + ConfidenceLength;
        }
    }

    /// <summary>
    /// A death (ShooterModule.Roaming.cs <c>OnAgentDied</c>). Confidence and OnFire end at
    /// once. Quick deaths tilt: two lives under <see cref="QuickDeathLife"/>,
    /// or three deaths inside <see cref="TiltDeathWindow"/>, whichever comes
    /// first — a life that ran long resets the quick-death count (a good
    /// stretch). Low Composure rages recklessly; high Composure sulks until 1–2
    /// kills break the funk.
    /// </summary>
    public void MoodDeath(Agent a)
    {
        a.Social.LifeKills = 0;
        if (EmotionsOn)
            return; // FeelDeath says what it does to it
        if (a.Social.Mood is Mood.Confident or Mood.OnFire)
            SetMood(a, Mood.Steady, "died");
        a.Social.MoodDeath3At = a.Social.MoodDeath2At;
        a.Social.MoodDeath2At = a.Social.MoodDeath1At;
        a.Social.MoodDeath1At = _now;
        a.Social.FastDeaths = _now - a.Social.SpawnedAt < QuickDeathLife ? a.Social.FastDeaths + 1 : 0;
        // two quick deaths — and they have to be recent: a bad stretch is a
        // streak, not a permanent condition [guess at the recency window]
        bool quickPair = a.Social.FastDeaths >= 2 && _now - a.Social.MoodDeath2At <= TiltDeathWindow;
        // three deaths inside the window: this one and the two before it
        bool threeSoon = a.Social.MoodDeath3At > 0 && _now - a.Social.MoodDeath3At <= TiltDeathWindow;
        // Came in already tilted (MindSystem.Session.cs): one quick death, or two
        // inside the window, is enough tonight [guess].
        if (IndividualityOn && a.Tonight.Session == SessionCondition.AlreadyTilted && !quickPair && !threeSoon
            && (a.Social.FastDeaths >= 1 || (a.Social.MoodDeath2At > 0 && _now - a.Social.MoodDeath2At <= TiltDeathWindow)))
            quickPair = true;
        if (a.Social.Mood is Mood.Reckless or Mood.Sulky || (!quickPair && !threeSoon))
            return;
        a.Social.MoodStrength = Math.Clamp(1f - 0.5f * a.P.Composure, 0.15f, 1.6f);
        string cause = quickPair ? $"two lives under {QuickDeathLife:F0} s" : $"three deaths in {TiltDeathWindow:F0} s";
        Mood tilt = a.P.Composure < 0 ? Mood.Reckless : Mood.Sulky;
        if (tilt == Mood.Sulky)
            a.Social.SulkyKillsToBreak = 1 + a.SimRng.NextInt(2);
        SetMood(a, tilt, cause);
        a.Social.MoodUntil = _now + a.SimRng.Range(TiltLength - 25f, TiltLength + 25f);
    }

    /// <summary>
    /// A spawn (ShooterModule.Roaming.cs <c>OnAgentSpawned</c>, after the life
    /// count moved): the quiet clock starts over, and the first life or two
    /// are the warm-up — the spawn beat runs a third longer, drawn the
    /// life's own way as before. A mood already running keeps running.
    /// </summary>
    public void MoodSpawned(Agent a)
    {
        if (EmotionsOn)
        {
            EmotionSpawned(a);
            return;
        }
        a.Social.SpawnedAt = a.Social.QuietSince = _now;
        a.Social.BoredRollStep = 0;
        if (a.Spawn.Lives <= WarmUpLives)
        {
            a.Spawn.Beat = MathF.Min(a.Spawn.Beat * 1.45f, 3.6f);
            a.Spawn.BeatUntil = _now + a.Spawn.Beat;
            a.Spawn.ReadyUntil = Math.Max(a.Spawn.ReadyUntil, a.Spawn.BeatUntil);
            if (a.Social.Mood == Mood.Steady)
                SetMood(a, Mood.WarmUp, $"life {a.Spawn.Lives} of {WarmUpLives}");
        }
        else if (a.Social.Mood == Mood.WarmUp)
            SetMood(a, Mood.Steady, "warmed up");
    }

    /// <summary>
    /// Where the team last knew action, from <c>AddContact</c> (kills,
    /// alerts, gunfire heard): the only memory a bored bot aims by, since
    /// the contact list itself expires after a minute.
    /// </summary>
    public void MoodContact(byte team, Vector2 position)
    {
        Ctx.LastFightAt[team] = _now;
        Ctx.LastFight[team] = position;
    }

    /// <summary>
    /// The boredom check, from the roam branch of <c>Decide</c>: quiet
    /// means no believed enemy, no fresh team contact, and nothing heard
    /// for <see cref="BoredQuiet"/> seconds (hearing resets
    /// <c>QuietSince</c> in the shot handlers). The entry is rolled — a
    /// curious bot is likelier to spend the quiet — once per 30 s of
    /// continued quiet, from the mood stream, so two quiet bots do not
    /// turn together. It takes some action somewhere in the match to be
    /// bored about: a corner of a match with no action at all stays
    /// habit-driven (no team has ever known a fight).
    /// </summary>
    public void MoodBoredom(Agent a, Vector2 position)
    {
        bool quiet = Ctx.LastFightAt[a.Team] > 0
            && _now - a.Social.QuietSince >= (EmotionsOn ? Ctx.ByLife(5f) : BoredQuiet) // one feeling grows from the start of it, the other was all at once
            && !Ctx.BelievedEnemyNear(a, position, Scaled(BoredContactReach), a.P.MemorySeconds)
            && !Ctx.ContactNear(a.Team, position, Scaled(BoredContactReach), Ctx.HeightOf(a));
        if (EmotionsOn)
        {
            Restless(a, quiet);
            return;
        }
        if (!quiet)
        {
            a.Social.BoredRollStep = 0;
            return;
        }
        if (a.Social.Mood == Mood.Bored)
            return;
        int step = (int)((_now - a.Social.QuietSince - BoredQuiet) / 30f);
        if (step <= a.Social.BoredRollStep)
            return;
        a.Social.BoredRollStep = step;
        if (a.SimRng.NextFloat() >= Math.Clamp(0.45f + 0.2f * a.P.Curiosity, 0.1f, 0.8f))
            return;
        SetMood(a, Mood.Bored, $"{(int)(_now - a.Social.QuietSince)} s of quiet");
        a.Social.MoodUntil = _now + BoredLength;
    }

    // ---- The multipliers the skills consume. All 1 unless a mood says otherwise; [guess] sizes throughout.
    // A running mood outranks the warm-up: a confident or tilted bot on its first life plays its mood. ----

    /// <summary>Chase (Investigate) pull: warm-up less sure, confident/on-fire and reckless push, sulky hangs back.</summary>
    internal float MoodChaseMult(Agent a) => EmotionsOn ? IndivChaseMult(a) * EmotionEngine.Chase(Will(a)) * Unsure(a) : IndivChaseMult(a) * FeelPushMult(a) * (a.Social.Mood switch
    {
        Mood.OnFire => 1.45f,
        Mood.Confident => 1.15f,
        Mood.Reckless => 1f + 0.45f * a.Social.MoodStrength,
        Mood.Sulky => MathF.Max(0.62f, 1f - 0.38f * a.Social.MoodStrength),
        _ => a.Spawn.Lives <= WarmUpLives ? 0.85f : 1f,
    });

    /// <summary>Hunt pull: warm-up less sure, confident/on-fire and reckless push, sulky avoids the fight it would have taken.</summary>
    internal float MoodHuntMult(Agent a) => EmotionsOn ? IndivHuntMult(a) * EmotionEngine.Hunt(Will(a)) * Unsure(a) : IndivHuntMult(a) * FeelPushMult(a) * (a.Social.Mood switch
    {
        Mood.OnFire => 1.40f,
        Mood.Confident => 1.1f,
        Mood.Reckless => 1f + 0.40f * a.Social.MoodStrength,
        Mood.Sulky => MathF.Max(0.62f, 1f - 0.38f * a.Social.MoodStrength),
        _ => a.Spawn.Lives <= WarmUpLives ? 0.85f : 1f,
    });

    /// <summary>The fight-commitment hold: a confident/on-fire or reckless bot keeps the fight longer, a sulky one gives it up sooner.</summary>
    internal float MoodHoldMult(Agent a) => EmotionsOn ? IndivHoldMult(a) * EmotionEngine.Hold(Will(a)) : IndivHoldMult(a) * (a.Social.Mood switch
    {
        Mood.OnFire => 1.30f,
        Mood.Confident => 1.15f,
        Mood.Reckless => 1f + 0.25f * a.Social.MoodStrength,
        Mood.Sulky => 1f - 0.15f * a.Social.MoodStrength,
        _ => 1f,
    });

    /// <summary>Closing on a target beyond preferred range: confident/on-fire and reckless push in, warm-up and sulky hold back.</summary>
    internal float MoodPushMult(Agent a) => EmotionsOn ? IndivPushMult(a) * EmotionEngine.Push(Will(a)) * Unsure(a) : IndivPushMult(a) * FeelPushMult(a) * (a.Social.Mood switch
    {
        Mood.OnFire => 1.35f,
        Mood.Confident => 1.15f,
        Mood.Reckless => 1f + 0.55f * a.Social.MoodStrength,
        Mood.Sulky => MathF.Max(0.62f, 1f - 0.38f * a.Social.MoodStrength),
        _ => a.Spawn.Lives <= WarmUpLives ? 0.85f : 1f,
    });

    /// <summary>The roam-pause chance: a confident/on-fire or reckless bot pushes on; a sulky one stops more.</summary>
    internal float MoodPauseMult(Agent a) => EmotionsOn ? IndivPauseMult(a) * EmotionEngine.Pause(Will(a)) : IndivPauseMult(a) * (a.Social.Mood switch
    {
        Mood.OnFire => 0.45f,
        Mood.Confident => 0.85f,
        Mood.Reckless => MathF.Max(0.35f, 1f - 0.50f * a.Social.MoodStrength),
        Mood.Sulky => 1f + 0.35f * a.Social.MoodStrength,
        _ => 1f,
    });

    /// <summary>How long a roam pause runs: reckless/on-fire stops shorter, sulky longer.</summary>
    internal float MoodRestMult(Agent a) => (IndividualityOn && a.Tonight.Session == SessionCondition.Chilling ? 1.2f : 1f) * (EmotionsOn ? EmotionEngine.Rest(Will(a)) : a.Social.Mood switch
    {
        Mood.OnFire => 0.55f,
        Mood.Reckless => MathF.Max(0.4f, 1f - 0.35f * a.Social.MoodStrength),
        Mood.Sulky => 1f + 0.35f * a.Social.MoodStrength,
        _ => 1f,
    });

    /// <summary>How much fire it takes to pin a tilted bot down: reckless/on-fire ducks at a higher threshold, sulky sooner.</summary>
    internal float MoodDuckMult(Agent a) => EmotionsOn ? EmotionEngine.Duck(Will(a)) : FeelDuckMult(a) * a.Social.Mood switch
    {
        Mood.OnFire => 1.25f,
        Mood.Reckless => 1f + 0.70f * a.Social.MoodStrength,
        Mood.Sulky => 1f - 0.25f * a.Social.MoodStrength,
        _ => 1f,
    };

    /// <summary>How readily a rattled bot gives ground: reckless less, sulky more.</summary>
    internal float MoodLeaveMult(Agent a) => EmotionsOn ? EmotionEngine.Leave(Will(a)) : a.Social.Mood switch
    {
        Mood.Reckless => 1f - 0.3f * a.Social.MoodStrength,
        Mood.Sulky => 1f + 0.25f * a.Social.MoodStrength,
        _ => 1f,
    };

    /// <summary>Camp patience: reckless will not sit, sulky sits it out much longer.</summary>
    internal float MoodCampPatienceMult(Agent a) => EmotionsOn ? IndivCampPatienceMult(a) * EmotionEngine.Camp(Will(a)) : IndivCampPatienceMult(a) * FeelCampMult(a) * (a.Social.Mood switch
    {
        Mood.Reckless => 1f - 0.20f * a.Social.MoodStrength,
        Mood.Sulky => 1f + 0.50f * a.Social.MoodStrength,
        _ => 1f,
    });

    /// <summary>How slow the first life or two is to pick something new out, or sharper in flow state.</summary>
    internal float MoodNoticeMult(Agent a) => (a.Social.Mood == Mood.OnFire ? 0.85f : (EmotionsOn ? WarmingUp(a) : a.Spawn.Lives <= WarmUpLives) ? 1.28f : 1f) * (IndividualityOn ? SessionNoticeMult(a) : 1f);
}
