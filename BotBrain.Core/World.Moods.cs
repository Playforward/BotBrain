using System.Numerics;

namespace BotBrain.Core;

/// <summary>The mood a bot's play is in over a match (World.Moods.cs).</summary>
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
}

/// <summary>
/// Moods over a match (work order WO-2026-11-18-personality phase 3a, and
/// WO-2026-11-18-turing item 11 — tilt and varied mistakes — done once
/// here; that file is not in the repo, see the plan's Notes). The research
/// (League of Legends, 597,680 matches, CHI PLAY 2024) found streak effects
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
public sealed partial class World
{
    // ---- Confidence: two kills inside the window are a hot streak [guess: CHI PLAY 2024, small but real]. ----
    private const float ConfidenceWindow = 40f;
    /// <summary>How long the push runs once it starts [guess].</summary>
    private const float ConfidenceLength = 60f;

    // ---- Tilt: quick deaths. Two lives under the window, or three deaths inside the longer one [guess]. ----
    private const float QuickDeathLife = 30f;
    private const float TiltDeathWindow = 90f;
    /// <summary>Tilt's own length once triggered, drawn ±25 s around this per event [guess].</summary>
    private const float TiltLength = 85f;

    // ---- Boredom: a long quiet stretch [guess]. ----
    /// <summary>
    /// No believed enemy, no fresh team contact, no heard fire for this
    /// long. The work order's ~90 s was a guess for lonelier matches;
    /// measured in a 63-bot sver match the longest local quiet any bot got
    /// was 61 s (p50 32), so 45 s is what a long quiet stretch means there
    /// — on a quiet match it is simply reached sooner.
    /// </summary>
    private const float BoredQuiet = 45f;
    /// <summary>How near a believed enemy or a fresh team contact keeps a bot un-bored, metres.</summary>
    private const float BoredContactReach = 60f;
    /// <summary>Boredom spends itself in one pick and is gone by this at the outside, seconds.</summary>
    private const float BoredLength = 60f;
    /// <summary>The bored push's reach around the last known fight, metres [guess], and how far out an odd far leg goes at least.</summary>
    private const float BoredPushReach = 80f, BoredFarLeg = 60f;
    /// <summary>Where the fight was last known, per team, however long ago: boredom's pull needs somewhere to go. Contacts themselves expire after 60 s (World.Roaming.cs), too fast for a quiet stretch to aim at.</summary>
    private readonly Vector2[] _lastFight = new Vector2[256];
    private readonly double[] _lastFightAt = new double[256];

    // ---- Warm-up: the first life or two are slower and less sure [guess: "the first life or two"]. ----
    private const int WarmUpLives = 2;

    private void SetMood(Agent a, Mood mood, string cause)
    {
        if (a.Mood == mood)
            return;
        a.Mood = mood;
        a.MoodStarted = _now;
        RecordMood(a, mood, cause);
    }

    /// <summary>
    /// A mood change goes to the recording as block kind 10
    /// (<c>RecordJson</c>). Readers skip block kinds they do not know (the
    /// format note at the top of World.Recording.cs), so the viewer and the
    /// analysis tools built before this stay readable.
    /// </summary>
    private void RecordMood(Agent a, Mood mood, string cause) =>
        RecordJson(BlockMood, new { tick = _tick, slot = a.Slot, mood = mood.ToString(), cause });

    /// <summary>
    /// Expiry, from <c>Decide</c> (once a decision cycle per agent — never a
    /// scan): only ends what an event began. Warm-up has no clock; it ends
    /// with the life count.
    /// </summary>
    private void MoodExpire(Agent a)
    {
        if (a.Mood is Mood.Steady or Mood.WarmUp || _now < a.MoodUntil)
            return;
        SetMood(a, Mood.Steady, "faded");
    }

    /// <summary>
    /// The kill feed (World.Perception.cs <c>OnKill</c>). A kill breaks a
    /// tilt outright — the one mood an event of the bot's own undoes — and
    /// two inside the window make the bot push for a while. A kill and the
    /// streak feeling that follows cannot both hold.
    /// </summary>
    private void MoodKill(Agent a)
    {
        if (a.Mood is Mood.Reckless or Mood.Sulky)
        {
            SetMood(a, Mood.Steady, "a kill broke it");
            return;
        }
        if (a.LastKillAt > 0 && _now - a.LastKillAt <= ConfidenceWindow)
            a.KillStreak++;
        else
            a.KillStreak = 1;
        float gap = (float)(_now - a.LastKillAt);
        a.LastKillAt = _now;
        if (a.KillStreak >= 2)
        {
            SetMood(a, Mood.Confident, $"two kills {gap:F0} s apart");
            a.MoodUntil = _now + ConfidenceLength;
        }
    }

    /// <summary>
    /// A death (World.Roaming.cs <c>OnAgentDied</c>). Confidence ends at
    /// once. Quick deaths tilt: two lives under <see cref="QuickDeathLife"/>,
    /// or three deaths inside <see cref="TiltDeathWindow"/>, whichever comes
    /// first — a life that ran long resets the quick-death count (a good
    /// stretch). The direction is the Composure split [guess at the split]:
    /// low Composure plays recklessly, high Composure sulks; the size is
    /// ×(1 − 0.5×Composure) clamped to 0.15–1.6, so a composed bot barely
    /// tilts (the work order's scaling).
    /// </summary>
    private void MoodDeath(Agent a)
    {
        if (a.Mood == Mood.Confident)
            SetMood(a, Mood.Steady, "died");
        a.MoodDeath3At = a.MoodDeath2At;
        a.MoodDeath2At = a.MoodDeath1At;
        a.MoodDeath1At = _now;
        a.FastDeaths = _now - a.SpawnedAt < QuickDeathLife ? a.FastDeaths + 1 : 0;
        // two quick deaths — and they have to be recent: a bad stretch is a
        // streak, not a permanent condition [guess at the recency window]
        bool quickPair = a.FastDeaths >= 2 && _now - a.MoodDeath2At <= TiltDeathWindow;
        // three deaths inside the window: this one and the two before it
        bool threeSoon = a.MoodDeath3At > 0 && _now - a.MoodDeath3At <= TiltDeathWindow;
        if (a.Mood is Mood.Reckless or Mood.Sulky || (!quickPair && !threeSoon))
            return;
        a.MoodStrength = Math.Clamp(1f - 0.5f * a.P.Composure, 0.15f, 1.6f);
        string cause = quickPair ? $"two lives under {QuickDeathLife:F0} s" : $"three deaths in {TiltDeathWindow:F0} s";
        SetMood(a, a.P.Composure < 0 ? Mood.Reckless : Mood.Sulky, cause);
        a.MoodUntil = _now + a.MoodRng.Range(TiltLength - 25f, TiltLength + 25f);
    }

    /// <summary>
    /// A spawn (World.Roaming.cs <c>OnAgentSpawned</c>, after the life
    /// count moved): the quiet clock starts over, and the first life or two
    /// are the warm-up — the spawn beat runs a third longer, drawn the
    /// life's own way as before. A mood already running keeps running.
    /// </summary>
    private void MoodSpawned(Agent a)
    {
        a.SpawnedAt = a.QuietSince = _now;
        a.BoredRollStep = 0;
        if (a.Lives <= WarmUpLives)
        {
            a.SpawnBeat = MathF.Min(a.SpawnBeat * 1.35f, 3.4f);
            a.SpawnBeatUntil = _now + a.SpawnBeat;
            a.SpawnReadyUntil = Math.Max(a.SpawnReadyUntil, a.SpawnBeatUntil);
            if (a.Mood == Mood.Steady)
                SetMood(a, Mood.WarmUp, $"life {a.Lives} of {WarmUpLives}");
        }
        else if (a.Mood == Mood.WarmUp)
            SetMood(a, Mood.Steady, "warmed up");
    }

    /// <summary>
    /// Where the team last knew action, from <c>AddContact</c> (kills,
    /// alerts, gunfire heard): the only memory a bored bot aims by, since
    /// the contact list itself expires after a minute.
    /// </summary>
    private void MoodContact(byte team, Vector2 position)
    {
        _lastFightAt[team] = _now;
        _lastFight[team] = position;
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
    private void MoodBoredom(Agent a, Vector2 position)
    {
        bool quiet = _lastFightAt[a.Team] > 0
            && _now - a.QuietSince >= BoredQuiet
            && !BelievedEnemyNear(a, position, BoredContactReach, a.P.MemorySeconds)
            && !ContactNear(a.Team, position, BoredContactReach);
        if (!quiet)
        {
            a.BoredRollStep = 0;
            return;
        }
        if (a.Mood == Mood.Bored)
            return;
        int step = (int)((_now - a.QuietSince - BoredQuiet) / 30f);
        if (step <= a.BoredRollStep)
            return;
        a.BoredRollStep = step;
        if (a.MoodRng.NextFloat() >= Math.Clamp(0.45f + 0.2f * a.P.Curiosity, 0.1f, 0.8f))
            return;
        SetMood(a, Mood.Bored, $"{(int)(_now - a.QuietSince)} s of quiet");
        a.MoodUntil = _now + BoredLength;
    }

    // ---- The multipliers the skills consume. All 1 unless a mood says otherwise; [guess] sizes throughout.
    // A running mood outranks the warm-up: a confident or tilted bot on its first life plays its mood. ----

    /// <summary>Chase (Investigate) pull: warm-up less sure, confident and reckless push, sulky hangs back.</summary>
    private float MoodChaseMult(Agent a) => a.Mood switch
    {
        Mood.Confident => 1.15f,
        Mood.Reckless => 1f + 0.2f * a.MoodStrength,
        Mood.Sulky => 1f - 0.3f * a.MoodStrength,
        _ => a.Lives <= WarmUpLives ? 0.85f : 1f,
    };

    /// <summary>Hunt pull: warm-up less sure, confident and reckless push, sulky avoids the fight it would have taken.</summary>
    private float MoodHuntMult(Agent a) => a.Mood switch
    {
        Mood.Confident => 1.1f,
        Mood.Reckless => 1f + 0.15f * a.MoodStrength,
        Mood.Sulky => 1f - 0.3f * a.MoodStrength,
        _ => a.Lives <= WarmUpLives ? 0.85f : 1f,
    };

    /// <summary>The fight-commitment hold: a confident or reckless bot keeps the fight longer, a sulky one gives it up sooner.</summary>
    private float MoodHoldMult(Agent a) => a.Mood switch
    {
        Mood.Confident => 1.15f,
        Mood.Reckless => 1f + 0.25f * a.MoodStrength,
        Mood.Sulky => 1f - 0.15f * a.MoodStrength,
        _ => 1f,
    };

    /// <summary>Closing on a target beyond preferred range: confident and reckless push in, warm-up and sulky hold back.</summary>
    private float MoodPushMult(Agent a) => a.Mood switch
    {
        Mood.Confident => 1.15f,
        Mood.Reckless => 1f + 0.3f * a.MoodStrength,
        Mood.Sulky => 1f - 0.25f * a.MoodStrength,
        _ => a.Lives <= WarmUpLives ? 0.85f : 1f,
    };

    /// <summary>The roam-pause chance: a confident or reckless bot pushes on; a sulky one stops more. The sulky raise is sized to roughly balance the reckless cut, so the population's pause rate keeps its mean.</summary>
    private float MoodPauseMult(Agent a) => a.Mood switch
    {
        Mood.Confident => 0.85f,
        Mood.Reckless => 1f - 0.25f * a.MoodStrength,
        Mood.Sulky => 1f + 0.25f * a.MoodStrength,
        _ => 1f,
    };

    /// <summary>How long a roam pause runs: reckless stops shorter, sulky longer.</summary>
    private float MoodRestMult(Agent a) => a.Mood switch
    {
        Mood.Reckless => 1f - 0.25f * a.MoodStrength,
        Mood.Sulky => 1f + 0.25f * a.MoodStrength,
        _ => 1f,
    };

    /// <summary>How much fire it takes to pin a tilted bot down: reckless ducks at a higher threshold, sulky sooner.</summary>
    private float MoodDuckMult(Agent a) => a.Mood switch
    {
        Mood.Reckless => 1f + 0.35f * a.MoodStrength,
        Mood.Sulky => 1f - 0.2f * a.MoodStrength,
        _ => 1f,
    };

    /// <summary>How readily a rattled bot gives ground: reckless less, sulky more.</summary>
    private float MoodLeaveMult(Agent a) => a.Mood switch
    {
        Mood.Reckless => 1f - 0.3f * a.MoodStrength,
        Mood.Sulky => 1f + 0.25f * a.MoodStrength,
        _ => 1f,
    };

    /// <summary>Camp patience: reckless will not sit, sulky sits it out longer.</summary>
    private float MoodCampPatienceMult(Agent a) => a.Mood switch
    {
        Mood.Reckless => 1f - 0.15f * a.MoodStrength,
        Mood.Sulky => 1f + 0.1f * a.MoodStrength,
        _ => 1f,
    };

    /// <summary>How slow the first life or two is to pick something new out [guess]. Only the cold notice (a fresh track) is slowed; re-spotting someone it already knows is not "less sure".</summary>
    private float MoodNoticeMult(Agent a) => a.Lives <= WarmUpLives ? 1.2f : 1f;
}
