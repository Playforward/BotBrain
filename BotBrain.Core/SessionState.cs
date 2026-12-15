namespace BotBrain.Core;

/// <summary>
/// Layer 2 of the individuality work order (WO-2026-12-10): how a player
/// feels tonight. Every person logs on in some state and drifts from match to
/// match through a night. Game-agnostic; the effects are small multipliers on
/// terms the skills already use (World.Session.cs).
/// </summary>
public enum SessionCondition : byte
{
    /// <summary>An ordinary night: the persona alone.</summary>
    Steady,
    /// <summary>Focused and trying: a little sharper, pulls to the objective.</summary>
    LockedIn,
    /// <summary>Late, many matches in: slower to notice, a looser aim, may log off.</summary>
    Tired,
    /// <summary>Came in annoyed: tilts after one or two deaths, quits sooner.</summary>
    AlreadyTilted,
    /// <summary>Half there: now and then stands a few seconds somewhere safe, as if eating or on the phone.</summary>
    Distracted,
    /// <summary>Just hanging out: wanders, stops, plays the objective less hard.</summary>
    Chilling,
}

/// <summary>One player's night: how they are, and how long they have been on.</summary>
internal sealed class SessionRecord
{
    public required string AccountId { get; init; }
    public SessionCondition Condition { get; set; }
    /// <summary>Matches finished tonight, the one being played not counted.</summary>
    public int MatchesPlayed { get; set; }
    /// <summary>How long the night had run when the brain first saw the player, minutes.</summary>
    public float StartAgeMin { get; init; }
    /// <summary>When the brain last saw them in a match (the director's clock).</summary>
    public DateTime LastSeenUtc { get; set; }
    /// <summary>A key for this night's draws (never the persona's streams).</summary>
    public ulong NightSeed { get; init; }

    /// <summary>How far into the night the player is, minutes.</summary>
    public float AgeMin(SessionTuning t) => StartAgeMin + MatchesPlayed * t.MatchMinutes;
}

/// <summary>The rules of a night: the first draw and the drift after each match. Pure functions, all [guess].</summary>
internal static class SessionRules
{
    /// <summary>
    /// The condition a player arrives in, weighted by who they are: casuals
    /// and wildcards chill and get distracted more, low composure arrives
    /// tilted more, high skill locks in a little more, and a night already
    /// well under way is more often a tired one.
    /// </summary>
    public static SessionCondition Draw(Persona p, ulong nightSeed, float startAgeMin, SessionTuning t)
    {
        Span<float> w = stackalloc float[6];
        for (int i = 0; i < w.Length; i++)
            w[i] = i < t.Weights.Length ? MathF.Max(0f, t.Weights[i]) : 0f;
        if (p.Archetype is PlayArchetype.Casual or PlayArchetype.Wildcard)
        {
            w[(int)SessionCondition.Chilling] *= 1.8f;
            w[(int)SessionCondition.Distracted] *= 1.6f;
            w[(int)SessionCondition.LockedIn] *= 0.5f;
        }
        if (p.Composure < -0.3f)
            w[(int)SessionCondition.AlreadyTilted] *= 1f + 2f * MathF.Min(1f, -p.Composure);
        else if (p.Composure > 0.5f)
            w[(int)SessionCondition.AlreadyTilted] *= 0.5f;
        if (p.Skill > 0.8f)
            w[(int)SessionCondition.LockedIn] *= 1f + 0.4f * MathF.Min(2f, p.Skill);
        w[(int)SessionCondition.Tired] *= 1f + 2f * Math.Clamp(startAgeMin / 120f, 0f, 1f);
        float total = 0;
        foreach (float x in w)
            total += x;
        if (total <= 0)
            return SessionCondition.Steady;
        float roll = PersonaHash.Unit(nightSeed, "session_draw") * total;
        for (int i = 0; i < w.Length; i++)
        {
            if (roll < w[i])
                return (SessionCondition)i;
            roll -= w[i];
        }
        return SessionCondition.Steady;
    }

    /// <summary>How long a night has run when the player first shows: most just logged on, a tail of regulars deep in.</summary>
    public static float StartAge(ulong nightSeed, SessionTuning t)
    {
        float u = PersonaHash.Unit(nightSeed, "session_age");
        return u < 0.55f ? 0f : t.MaxStartAgeMin * MathF.Pow((u - 0.55f) / 0.45f, 1.5f);
    }

    /// <summary>
    /// After a match: one more on the clock, and maybe a drift. Past the
    /// onset the chance of tiring grows each match; otherwise a tilt may
    /// cool, a distraction pass, a chill player lock in or the reverse.
    /// Returns the cause when the condition changed, else null.
    /// </summary>
    public static string? Advance(SessionRecord r, Persona p, SessionTuning t)
    {
        r.MatchesPlayed++;
        int past = r.MatchesPlayed + (int)(r.StartAgeMin / MathF.Max(1f, t.MatchMinutes)) - t.FatigueOnsetMatches;
        float u = PersonaHash.Unit(r.NightSeed, "session_drift", r.MatchesPlayed);
        if (r.Condition != SessionCondition.Tired && past >= 0 && u < MathF.Min(0.9f, t.FatigueChancePerMatch * (1 + past)))
        {
            r.Condition = SessionCondition.Tired;
            return $"{r.MatchesPlayed} matches in, getting tired";
        }
        if (r.Condition == SessionCondition.Tired)
            return null; // tiredness does not wear off within a night
        float v = PersonaHash.Unit(r.NightSeed, "session_drift_kind", r.MatchesPlayed);
        if (v >= t.DriftChance)
            return null;
        SessionCondition next = r.Condition switch
        {
            SessionCondition.AlreadyTilted => SessionCondition.Steady,
            SessionCondition.Distracted => SessionCondition.Steady,
            SessionCondition.Chilling => p.Skill > 0.5f ? SessionCondition.LockedIn : SessionCondition.Distracted,
            SessionCondition.LockedIn => SessionCondition.Steady,
            _ => p.Composure < 0 ? SessionCondition.AlreadyTilted : SessionCondition.Chilling,
        };
        if (next == r.Condition)
            return null;
        string cause = $"drifted from {r.Condition} after match {r.MatchesPlayed}";
        r.Condition = next;
        return cause;
    }
}

/// <summary>
/// Keeps each account's night across the matches of one brain server
/// (sibling of <see cref="PopulationDirector"/> on <see cref="BrainServer"/>).
/// A player unseen for <see cref="SessionTuning.IdleTimeoutMin"/> has logged
/// off; one who left voluntarily is forgotten at once. Thread-safe: worlds
/// on different links call in.
/// </summary>
internal sealed class SessionDirector(Func<DateTime>? clock = null)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, SessionRecord> _nights = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    public int Count
    {
        get
        {
            lock (_gate)
                return _nights.Count;
        }
    }

    /// <summary>
    /// The night of an account joining a match: carried on if seen lately,
    /// else a new one drawn from <paramref name="drawSeed"/> (never the clock,
    /// so a seeded run is the same run every time).
    /// </summary>
    public SessionRecord Join(string accountId, Persona p, ulong drawSeed, SessionTuning t)
    {
        DateTime now = _clock();
        lock (_gate)
        {
            if (_nights.TryGetValue(accountId, out SessionRecord? r)
                && (now - r.LastSeenUtc).TotalMinutes <= t.IdleTimeoutMin)
            {
                r.LastSeenUtc = now;
                return r;
            }
            r = NewNight(accountId, p, drawSeed, t); // the server's seed and the match's id: reproducible, and a new match draws anew
            r.LastSeenUtc = now;
            _nights[accountId] = r;
            return r;
        }
    }

    /// <summary>A fresh night, for a world with no director (the sandbox, a bare world) or a new arrival.</summary>
    public static SessionRecord NewNight(string accountId, Persona p, ulong nightSeed, SessionTuning t)
    {
        ulong seed = PersonaHash.Hash(nightSeed ^ p.Seed, "session_night");
        float age = SessionRules.StartAge(seed, t);
        return new SessionRecord
        {
            AccountId = accountId,
            NightSeed = seed,
            StartAgeMin = age,
            Condition = SessionRules.Draw(p, seed, age, t),
        };
    }

    /// <summary>A match is over for everyone still seated: each night moves on one match.</summary>
    public List<(SessionRecord Night, string Cause)> EndMatch(IEnumerable<(string AccountId, Persona Persona)> seated, SessionTuning t)
    {
        DateTime now = _clock();
        List<(SessionRecord, string)> drifted = [];
        lock (_gate)
        {
            foreach ((string account, Persona p) in seated)
            {
                if (!_nights.TryGetValue(account, out SessionRecord? r))
                    continue;
                r.LastSeenUtc = now;
                if (SessionRules.Advance(r, p, t) is { } cause)
                    drifted.Add((r, cause));
            }
            // Sweep the long gone, so the table stays the size of tonight's lobby.
            List<string>? gone = null;
            foreach ((string k, SessionRecord r) in _nights)
            {
                if ((now - r.LastSeenUtc).TotalMinutes > t.IdleTimeoutMin)
                    (gone ??= []).Add(k);
            }
            if (gone is not null)
                foreach (string k in gone)
                    _nights.Remove(k);
        }
        return drifted;
    }

    /// <summary>The player logged off (tired, rage quit): the next visit is a new night.</summary>
    public void LoggedOff(string accountId)
    {
        lock (_gate)
            _nights.Remove(accountId);
    }

    public SessionRecord? Find(string accountId)
    {
        lock (_gate)
            return _nights.GetValueOrDefault(accountId);
    }
}
