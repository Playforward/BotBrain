using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Layer 2 of individuality: how each bot
/// feels tonight (<see cref="SessionCondition"/>). The night itself lives in
/// <see cref="SessionDirector"/> on the brain server, across matches; a world
/// with no director (the sandbox, a bare world) draws a fresh night per bot.
/// <para>Effects are small multipliers folded into the mood multipliers the
/// skills already read (MindSystem.Moods.cs), so a Steady night changes nothing.
/// Every size is a [guess] in <see cref="SessionTuning"/>. New draws use a
/// keyed hash (<see cref="WorldContext.IndivFloat"/>), never PersonaRng/SimRng, so no
/// older draw moves.</para>
/// </summary>
internal sealed partial class MindSystem
{
    /// <summary>Block kind 16 (JSON): a session, agenda, startle, pause or collapse event (format note in World.Recording.cs).</summary>
    private const byte BlockIndividual = 16;
    private readonly Dictionary<byte, double> _lastTeamTiredLeaveAt = [];

    /// <summary>Who each bot is tonight, what it wants this match, its hands and its map: at seating, before the agent block is written.</summary>
    internal void SeatIndividuality(Agent a)
    {
        if (!IndividualityOn)
            return;
        a.Tonight.Individual = true;
        SessionTuning st = SessionT;
        SessionRecord night = Ctx.Options.Sessions is { } director
            ? director.Join(a.Social.AccountId, a.P, Ctx.Options.Seed ^ (ulong)Ctx.Id * 0x9E3779B97F4A7C15UL, st)
            : SessionDirector.NewNight(a.Social.AccountId, a.P, Ctx.Options.Seed, st);
        a.Tonight.Session = night.Condition;
        a.Tonight.Matches = night.MatchesPlayed;
        a.Tonight.AgeMin = night.AgeMin(st);
        // A party logged on together: most of the time its mates share the
        // night of the one already seated (the same mood in the chat) [guess].
        if (PartyMateOf(a) is { } mate && Ctx.IndivFloat(a) < PartyShareChance)
        {
            a.Tonight.Session = mate.Tonight.Session;
            a.Tonight.AgeMin = mate.Tonight.AgeMin;
        }
        a.Tonight.TiredReaction = a.Tonight.Session == SessionCondition.Tired ? IndivRange(a, st.TiredReactionMinS, st.TiredReactionMaxS) : 0f;
        a.Tonight.NextDistractedAt = _now + IndivRange(a, 10f, st.DistractedEveryS);
        a.Tonight.Hand = Persona.AimHandOf(a.P.Seed, _tuning.Individuality.Hands.Shares);
        a.Tonight.Familiarity = FamiliarityOf(a);
        a.Tonight.Cadence = CadenceOf(a);
        DrawAgenda(a); // MindSystem.Agendas.cs
        Stats.Sessions[(int)a.Tonight.Session]++;
        Stats.Hands[(int)a.Tonight.Hand]++;
        RecordIndividual(a, "seated", a.Tonight.Session.ToString(),
            $"{a.Tonight.Matches} matches into a {a.Tonight.AgeMin:F0}-minute night; agenda {a.Wants.Agenda}{(a.Wants.Grind != GrindFocus.None ? " (" + a.Wants.Grind + ")" : "")}; hands {a.Tonight.Hand}; knows the map {a.Tonight.Familiarity:F2}");
    }

    /// <summary>How often a party mate shares the night, and leans to the agenda, of the mate already seated [guess].</summary>
    private const float PartyShareChance = 0.65f;

    /// <summary>A party mate already seated with its layers drawn, or null (a solo, or the party's first seat).</summary>
    private Agent? PartyMateOf(Agent a)
    {
        if (a.Social.Party < 0)
            return null;
        foreach (Agent m in _agents)
            if (m != a && m.Social.Party == a.Social.Party && m.Team == a.Team && m.Tonight.Individual && m.Slot != a.Slot)
                return m;
        return null;
    }

    /// <summary>
    /// How well it knows this map, 0..1 [guess]: a lean on skill plus the
    /// matches it has played here, as the game counts them
    /// (<see cref="Agent.TonightState.MapMatches"/>, from LOADOUT_STATE); until the game
    /// says, a keyed draw weighted by skill stands in.
    /// </summary>
    private float FamiliarityOf(Agent a)
    {
        HandsTuning h = _tuning.Individuality.Hands;
        int cap = Math.Max(1, h.FamiliarityMatchesCap);
        float matches;
        if (a.Tonight.MapMatches is int played)
            matches = played; // the game's own count for this map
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
            if (!string.IsNullOrEmpty(a.Social.AccountId))
                yield return (a.Social.AccountId, a.P);
    }

    public void RecordIndividual(Agent a, string what, string value, string? note = null) =>
        Ctx.RecordJson(BlockIndividual, new { tick = _tick, slot = a.Slot, what, value, note });

    // ---- The multipliers, folded into MindSystem.Moods.cs. Exactly 1 for a Steady night. ----

    /// <summary>Noticing: a tired player is slower to pick something out, a locked-in one quicker.</summary>
    internal float SessionNoticeMult(Agent a) => a.Tonight.Session switch
    {
        SessionCondition.Tired => (a.P.Reaction + a.Tonight.TiredReaction) / MathF.Max(0.05f, a.P.Reaction),
        SessionCondition.LockedIn => SessionT.LockedInNoticeMult,
        _ => 1f,
    };

    /// <summary>The aim's judging error (HumanMotor via <see cref="Agent.MotorState.AimNoiseMult"/>).</summary>
    private float SessionAimNoiseMult(Agent a) => a.Tonight.Session switch
    {
        SessionCondition.Tired => SessionT.TiredAimNoiseMult,
        SessionCondition.LockedIn => SessionT.LockedInAimNoiseMult,
        _ => 1f,
    };

    private float SessionChaseMult(Agent a) => a.Tonight.Session switch
    {
        SessionCondition.Tired => 0.9f,
        SessionCondition.Chilling => 0.95f,
        SessionCondition.LockedIn => 1.05f,
        _ => 1f,
    };

    private float SessionHoldMult(Agent a) => a.Tonight.Session switch
    {
        SessionCondition.Tired => 0.9f,
        SessionCondition.LockedIn => 1.1f,
        _ => 1f,
    };

    /// <summary>Roam-pause chance and length: chilling and tired players stop more.</summary>
    private float SessionPauseMult(Agent a) => a.Tonight.Session switch
    {
        SessionCondition.Chilling => SessionT.ChillingPauseMult,
        SessionCondition.Tired => 1.15f,
        SessionCondition.LockedIn => 0.85f,
        _ => 1f,
    };

    private float SessionObjectiveMult(Agent a) => a.Tonight.Session switch
    {
        SessionCondition.LockedIn => SessionT.LockedInObjectiveMult,
        SessionCondition.Chilling => SessionT.ChillingObjectiveMult,
        SessionCondition.Tired => 0.92f,
        _ => 1f,
    };

    /// <summary>
    /// A death (ShooterModule.Roaming.cs OnAgentDied): a tired player deep into the
    /// night may log off here, between lives, as people did ("one more" was
    /// over). Only with the body's brain_seat_leave, one a team per
    /// <see cref="SessionTuning.LeaveSpacingS"/>. Returns whether it left.
    /// </summary>
    public bool SessionDeath(Agent a)
    {
        if (!IndividualityOn || a.Tonight.Session != SessionCondition.Tired || !Ctx.CanBrainSeatLeave || !Ctx.Options.EnableRageQuits)
            return false;
        SessionTuning st = SessionT;
        if (a.Tonight.Matches + 1 < st.FatigueOnsetMatches && a.Tonight.AgeMin < st.FatigueOnsetMatches * st.MatchMinutes)
            return false;
        if (_lastTeamTiredLeaveAt.TryGetValue(a.Team, out double last) && _now - last < st.LeaveSpacingS)
            return false;
        if (Ctx.IndivFloat(a) >= st.TiredLeaveChance)
            return false;
        _lastTeamTiredLeaveAt[a.Team] = _now;
        LeaveVoluntarily(a, "logged_off_tired");
        return true;
    }

    /// <summary>A bot logs off of its own accord: the seat goes back to the body, and its night is over.</summary>
    private void LeaveVoluntarily(Agent a, string reason)
    {
        Ctx.RequestBrainLeave(a.Slot, reason);
        Ctx.Options.Sessions?.LoggedOff(a.Social.AccountId);
        Stats.VoluntaryLeaves++;
        RecordIndividual(a, "left", reason, $"{a.Tonight.Session} night, agenda {a.Wants.Agenda}");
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
            || (a.Goal == Goal.Objective && !a.Objectives.Interacting && !a.Intent.Interact);
        bool safe = travel && a.Combat.Suppression <= 0 && !SeesAnyone(a)
            && _now - a.Combat.LastAttackedAt > SessionT.DistractedQuietS && _now - a.Combat.ShotAtAt > SessionT.DistractedQuietS
            && _now >= a.Spawn.ReadyUntil;
        if (_now < a.Tonight.DistractedUntil)
        {
            if (!safe || Ctx.BelievedEnemyNear(a, position, Scaled(20f), 3f))
            {
                a.Tonight.DistractedUntil = 0;
                a.Tonight.Note = null;
                RecordIndividual(a, "pause_end", "snapped back", null);
                return;
            }
            move.Submit(MovePriority.PauseBeat, MoveSource.Distracted, default, 0f, false, cancelInteract: true, resetStuck: true);
            gaze.Submit(GazePriority.SocialGesture, GazeSource.Distracted,
                Ctx.LookAlong(position, me.Z, a.Tonight.DistractedYaw, Math.Clamp(a.P.EyeLine - 0.22f, -MaxGazePitch, MaxGazePitch)));
            return;
        }
        if (a.Tonight.Note is not null)
            a.Tonight.Note = null;
        if (!safe || _now < a.Tonight.NextDistractedAt || Ctx.BelievedEnemyNear(a, position, Scaled(35f), a.P.MemorySeconds) || Ctx.ContactNear(a.Team, position, Scaled(30f), Ctx.HeightOf(a)))
            return;
        bool afterSpawn = _now - a.Social.SpawnedAt < 15;
        bool atStop = _now < a.Nav.RoamPauseUntil || a.Goal is Goal.Hold or Goal.Guard or Goal.None;
        SessionTuning st = SessionT;
        if (a.Tonight.Session == SessionCondition.Distracted && (afterSpawn || atStop))
        {
            a.Tonight.NextDistractedAt = _now + MathF.Max(20f, -st.DistractedEveryS * MathF.Log(1f - Ctx.IndivFloat(a) * 0.999f));
            a.Tonight.DistractedUntil = _now + IndivRange(a, st.DistractedMinS, st.DistractedMaxS);
            a.Tonight.Note = "distracted pause";
            Stats.DistractedPauses++;
        }
        else if (atStop && _now - a.Social.QuietSince > 60)
        {
            // Anyone, once a quiet minute at most: the scoreboard, a look at the map screen.
            a.Tonight.NextDistractedAt = _now + 60;
            if (Ctx.IndivFloat(a) >= _tuning.Individuality.Tells.ScoreboardChance)
                return;
            a.Tonight.DistractedUntil = _now + IndivRange(a, 2f, 3f);
            a.Tonight.Note = "checking the scoreboard";
            Stats.ScoreboardChecks++;
        }
        else
            return;
        a.Tonight.DistractedYaw = me.Yaw;
        RecordIndividual(a, "pause", a.Tonight.Note, $"{a.Tonight.DistractedUntil - _now:F1} s");
    }
}
