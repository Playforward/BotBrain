using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Layer 2 of the individuality work order (WO-2026-12-10): how each bot
/// feels tonight (<see cref="SessionCondition"/>). The night itself lives in
/// <see cref="SessionDirector"/> on the brain server, across matches; a world
/// with no director (the sandbox, a bare world) draws a fresh night per bot.
/// <para>Effects are small multipliers folded into the mood multipliers the
/// skills already read (World.Moods.cs), so a Steady night changes nothing.
/// Every size is a [guess] in <see cref="SessionTuning"/>. New draws use a
/// keyed hash (<see cref="IndivFloat"/>), never PersonaRng/SimRng, so no
/// older draw moves.</para>
/// </summary>
public sealed partial class World
{
    /// <summary>Block kind 16 (JSON): a session, agenda, startle, pause or collapse event (format note in World.Recording.cs).</summary>
    private const byte BlockIndividual = 16;

    private bool IndividualityOn => _tuning.Individuality.Enabled;
    private SessionTuning SessionT => _tuning.Individuality.Session;
    private readonly Dictionary<byte, double> _lastTeamTiredLeaveAt = [];

    /// <summary>The individuality layers' own draws: keyed by the persona, the world's seed and a per-bot counter.</summary>
    private float IndivFloat(Agent a) =>
        PersonaHash.Unit(a.P.Seed ^ (_options.Seed * 0x2545F4914F6CDD1DUL), "individuality", a.IndivDraws++);

    private float IndivRange(Agent a, float low, float high) => low + (high - low) * IndivFloat(a);

    /// <summary>Who each bot is tonight, what it wants this match, its hands and its map: at seating, before the agent block is written.</summary>
    private void SeatIndividuality(Agent a)
    {
        if (!IndividualityOn)
            return;
        a.Individual = true;
        SessionTuning st = SessionT;
        SessionRecord night = _options.Sessions is { } director
            ? director.Join(a.AccountId, a.P, _options.Seed ^ (ulong)Id * 0x9E3779B97F4A7C15UL, st)
            : SessionDirector.NewNight(a.AccountId, a.P, _options.Seed, st);
        a.Session = night.Condition;
        a.SessionMatches = night.MatchesPlayed;
        a.SessionAgeMin = night.AgeMin(st);
        // A party logged on together: most of the time its mates share the
        // night of the one already seated (the same mood in the chat) [guess].
        if (PartyMateOf(a) is { } mate && IndivFloat(a) < PartyShareChance)
        {
            a.Session = mate.Session;
            a.SessionAgeMin = mate.SessionAgeMin;
        }
        a.TiredReaction = a.Session == SessionCondition.Tired ? IndivRange(a, st.TiredReactionMinS, st.TiredReactionMaxS) : 0f;
        a.NextDistractedAt = _now + IndivRange(a, 10f, st.DistractedEveryS);
        a.Hand = Persona.AimHandOf(a.P.Seed, _tuning.Individuality.Hands.Shares);
        a.Familiarity = FamiliarityOf(a);
        a.Cadence = CadenceOf(a);
        DrawAgenda(a); // World.Agendas.cs
        Stats.Sessions[(int)a.Session]++;
        Stats.Hands[(int)a.Hand]++;
        RecordIndividual(a, "seated", a.Session.ToString(),
            $"{a.SessionMatches} matches into a {a.SessionAgeMin:F0}-minute night; agenda {a.Agenda}{(a.Grind != GrindFocus.None ? " (" + a.Grind + ")" : "")}; hands {a.Hand}; knows the map {a.Familiarity:F2}");
    }

    /// <summary>How often a party mate shares the night, and leans to the agenda, of the mate already seated [guess].</summary>
    private const float PartyShareChance = 0.65f;

    /// <summary>A party mate already seated with its layers drawn, or null (a solo, or the party's first seat).</summary>
    private Agent? PartyMateOf(Agent a)
    {
        if (a.Party < 0)
            return null;
        foreach (Agent m in _agents)
            if (m != a && m.Party == a.Party && m.Team == a.Team && m.Individual && m.Slot != a.Slot)
                return m;
        return null;
    }

    /// <summary>
    /// How well it knows this map, 0..1 [guess]: a lean on skill plus the
    /// career's matches (the roster's, for this title; with no roster, a
    /// keyed draw of how long it has played, heavier for the skilled).
    /// </summary>
    private float FamiliarityOf(Agent a)
    {
        HandsTuning h = _tuning.Individuality.Hands;
        int cap = Math.Max(1, h.FamiliarityMatchesCap);
        float matches;
        if (_roster is not null && !string.IsNullOrEmpty(a.AccountId) && _roster.GetCareer(a.AccountId, _title) is { } career)
            matches = career.Matches;
        else
            matches = cap * Math.Clamp(PersonaHash.Unit(a.P.Seed, "familiarity_career") * (0.7f + 0.25f * a.P.Skill), 0f, 1.2f);
        float f = 0.30f + h.FamiliaritySkillWeight * a.P.Skill + 0.45f * MathF.Min(matches, cap) / cap
            + PersonaHash.Float(a.P.Seed, "familiarity_wobble", -0.1f, 0.1f);
        return Math.Clamp(f, 0f, 1f);
    }

    /// <summary>The seated bots' accounts and personas, for the director's end of match.</summary>
    internal IEnumerable<(string AccountId, Persona Persona)> SessionSeats()
    {
        foreach (Agent a in _agents)
            if (!string.IsNullOrEmpty(a.AccountId))
                yield return (a.AccountId, a.P);
    }

    private void RecordIndividual(Agent a, string what, string value, string? note = null) =>
        RecordJson(BlockIndividual, new { tick = _tick, slot = a.Slot, what, value, note });

    // ---- The multipliers, folded into World.Moods.cs. Exactly 1 for a Steady night. ----

    /// <summary>Noticing: a tired player is slower to pick something out, a locked-in one quicker.</summary>
    internal float SessionNoticeMult(Agent a) => a.Session switch
    {
        SessionCondition.Tired => (a.P.Reaction + a.TiredReaction) / MathF.Max(0.05f, a.P.Reaction),
        SessionCondition.LockedIn => SessionT.LockedInNoticeMult,
        _ => 1f,
    };

    /// <summary>The aim's judging error (HumanMotor via <see cref="Agent.AimNoiseMult"/>).</summary>
    private float SessionAimNoiseMult(Agent a) => a.Session switch
    {
        SessionCondition.Tired => SessionT.TiredAimNoiseMult,
        SessionCondition.LockedIn => SessionT.LockedInAimNoiseMult,
        _ => 1f,
    };

    private float SessionChaseMult(Agent a) => a.Session switch
    {
        SessionCondition.Tired => 0.9f,
        SessionCondition.Chilling => 0.95f,
        SessionCondition.LockedIn => 1.05f,
        _ => 1f,
    };

    private float SessionHoldMult(Agent a) => a.Session switch
    {
        SessionCondition.Tired => 0.9f,
        SessionCondition.LockedIn => 1.1f,
        _ => 1f,
    };

    /// <summary>Roam-pause chance and length: chilling and tired players stop more.</summary>
    private float SessionPauseMult(Agent a) => a.Session switch
    {
        SessionCondition.Chilling => SessionT.ChillingPauseMult,
        SessionCondition.Tired => 1.15f,
        SessionCondition.LockedIn => 0.85f,
        _ => 1f,
    };

    private float SessionObjectiveMult(Agent a) => a.Session switch
    {
        SessionCondition.LockedIn => SessionT.LockedInObjectiveMult,
        SessionCondition.Chilling => SessionT.ChillingObjectiveMult,
        SessionCondition.Tired => 0.92f,
        _ => 1f,
    };

    /// <summary>
    /// A death (World.Roaming.cs OnAgentDied): a tired player deep into the
    /// night may log off here, between lives, as people did ("one more" was
    /// over). Only with the body's brain_seat_leave, one a team per
    /// <see cref="SessionTuning.LeaveSpacingS"/>. Returns whether it left.
    /// </summary>
    private bool SessionDeath(Agent a)
    {
        if (!IndividualityOn || a.Session != SessionCondition.Tired || !_canBrainSeatLeave || !_options.EnableRageQuits)
            return false;
        SessionTuning st = SessionT;
        if (a.SessionMatches + 1 < st.FatigueOnsetMatches && a.SessionAgeMin < st.FatigueOnsetMatches * st.MatchMinutes)
            return false;
        if (_lastTeamTiredLeaveAt.TryGetValue(a.Team, out double last) && _now - last < st.LeaveSpacingS)
            return false;
        if (IndivFloat(a) >= st.TiredLeaveChance)
            return false;
        _lastTeamTiredLeaveAt[a.Team] = _now;
        LeaveVoluntarily(a, "logged_off_tired");
        return true;
    }

    /// <summary>A bot logs off of its own accord: the seat goes back to the body, and its night is over.</summary>
    private void LeaveVoluntarily(Agent a, string reason)
    {
        RequestBrainLeave(a.Slot, reason);
        _options.Sessions?.LoggedOff(a.AccountId);
        Stats.VoluntaryLeaves++;
        RecordIndividual(a, "left", reason, $"{a.Session} night, agenda {a.Agenda}");
    }

    /// <summary>
    /// A distracted player's half-AFK stand, or anyone's look at the
    /// scoreboard: 4–12 s (2–3 s) still, eyes a little down, only where it is
    /// safe — shortly after a spawn or at a stop on a quiet way, never in a
    /// fight, under fire or lately hit. It ends at once if danger shows. Its
    /// stand resets the stuck check (it is not being stuck), and the
    /// inspector shows it (session_note).
    /// </summary>
    private void SessionPause(Agent a, ref EntityRecord me, Vector2 position, ref GazeArbitrator gaze, ref MovementArbitrator move)
    {
        bool travel = a.Goal is Goal.Roam or Goal.GoZone or Goal.None or Goal.Hold or Goal.Guard
            || (a.Goal == Goal.Objective && !a.Interacting && !a.Intent.Interact);
        bool safe = travel && a.Suppression <= 0 && !SeesAnyone(a)
            && _now - a.LastAttackedAt > SessionT.DistractedQuietS && _now - a.ShotAtAt > SessionT.DistractedQuietS
            && _now >= a.SpawnReadyUntil;
        if (_now < a.DistractedUntil)
        {
            if (!safe || BelievedEnemyNear(a, position, 20f, 3f))
            {
                a.DistractedUntil = 0;
                a.SessionNote = null;
                RecordIndividual(a, "pause_end", "snapped back", null);
                return;
            }
            move.Submit(MovePriority.PauseBeat, MoveSource.Distracted, default, 0f, false, cancelInteract: true, resetStuck: true);
            gaze.Submit(GazePriority.SocialGesture, GazeSource.Distracted,
                LookAlong(position, me.Z, a.DistractedYaw, Math.Clamp(a.P.EyeLine - 0.22f, -MaxGazePitch, MaxGazePitch)));
            return;
        }
        if (a.SessionNote is not null)
            a.SessionNote = null;
        if (!safe || _now < a.NextDistractedAt || BelievedEnemyNear(a, position, 35f, a.P.MemorySeconds) || ContactNear(a.Team, position, 30f))
            return;
        bool afterSpawn = _now - a.SpawnedAt < 15;
        bool atStop = _now < a.RoamPauseUntil || a.Goal is Goal.Hold or Goal.Guard or Goal.None;
        SessionTuning st = SessionT;
        if (a.Session == SessionCondition.Distracted && (afterSpawn || atStop))
        {
            a.NextDistractedAt = _now + MathF.Max(20f, -st.DistractedEveryS * MathF.Log(1f - IndivFloat(a) * 0.999f));
            a.DistractedUntil = _now + IndivRange(a, st.DistractedMinS, st.DistractedMaxS);
            a.SessionNote = "distracted pause";
            Stats.DistractedPauses++;
        }
        else if (atStop && _now - a.QuietSince > 60)
        {
            // Anyone, once a quiet minute at most: the scoreboard, a look at the map screen.
            a.NextDistractedAt = _now + 60;
            if (IndivFloat(a) >= _tuning.Individuality.Tells.ScoreboardChance)
                return;
            a.DistractedUntil = _now + IndivRange(a, 2f, 3f);
            a.SessionNote = "checking the scoreboard";
            Stats.ScoreboardChecks++;
        }
        else
            return;
        a.DistractedYaw = me.Yaw;
        RecordIndividual(a, "pause", a.SessionNote, $"{a.DistractedUntil - _now:F1} s");
    }
}
