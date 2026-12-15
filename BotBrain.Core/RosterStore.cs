using Microsoft.Data.Sqlite;

namespace BotBrain.Core;

public sealed record RosterEntry(
    long PersonaId,
    ulong Seed,
    string AccountId,
    string Name,
    string Archetype,
    float SkillOffset,
    int? CliqueId,
    string? ClanTag,
    long LastSeenUtc);

public sealed record PlayerCareerRecord(
    string AccountId,
    string Title,
    bool IsBot,
    string DisplayName,
    long Xp,
    int Level,
    int Matches,
    int Kills,
    int Deaths,
    int Assists,
    int Revives,
    int Objectives,
    int Wins,
    string? FavoriteRole,
    long UpdatedUtc);

public readonly record struct MatchPlayerDelta(
    string AccountId,
    bool IsBot,
    string DisplayName,
    int Kills,
    int Deaths,
    int Assists,
    int Revives,
    int Objectives,
    bool Won,
    string? Role);

public readonly record struct PersistedRelation(
    string FromAccount,
    string ToAccount,
    float Friend,
    float Anger,
    float Respect,
    long UpdatedUtc);

/// <summary>
/// Shared cross-title SQLite community database: maintains a persistent pool of
/// bot regulars with recurring cliques & clan tags, per-title career stats and
/// Level-1-start XP/rank progression for bots and human players, and decayed
/// cross-match relationships (<c>Friend</c>, <c>Anger</c>, <c>Respect</c>).
/// </summary>
public sealed class RosterStore : IDisposable
{
    private const int MaxEdgesPerAccount = 24;
    private const float PruneEdgeFloor = 0.05f;
    private const double FriendHalfLifeHours = 168.0;  // ~1 week
    private const double AngerHalfLifeHours = 72.0;    // ~3 days

    private readonly object _gate = new();
    private readonly SqliteConnection _db;
    private bool _disposed;

    public string DbPath { get; }

    public RosterStore(string dbPath, int poolSize = 600, ulong seed = 2010)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            throw new ArgumentException("Roster database path cannot be empty.", nameof(dbPath));
        DbPath = Path.GetFullPath(dbPath);
        string? dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        SqliteConnectionStringBuilder csb = new()
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        };
        _db = new SqliteConnection(csb.ToString());
        _db.Open();
        ExecuteNonQuery("PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;");
        CreateSchema();
        EnsurePopulated(poolSize, seed);
    }

    private void CreateSchema()
    {
        ExecuteNonQuery("""
            CREATE TABLE IF NOT EXISTS schema_meta (
                key   TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            INSERT OR IGNORE INTO schema_meta(key, value) VALUES ('schema_version', '1');

            CREATE TABLE IF NOT EXISTS roster_personas (
                persona_id    INTEGER PRIMARY KEY AUTOINCREMENT,
                seed          INTEGER NOT NULL UNIQUE,
                account_id    TEXT    NOT NULL UNIQUE,
                name          TEXT    NOT NULL UNIQUE,
                archetype     TEXT    NOT NULL,
                skill_offset  REAL    NOT NULL DEFAULT 0.0,
                clique_id     INTEGER NULL,
                clan_tag      TEXT    NULL,
                created_utc   INTEGER NOT NULL,
                last_seen_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_roster_clique ON roster_personas(clique_id);

            CREATE TABLE IF NOT EXISTS player_records (
                account_id    TEXT    NOT NULL,
                title         TEXT    NOT NULL,
                is_bot        INTEGER NOT NULL,
                display_name  TEXT    NOT NULL,
                xp            INTEGER NOT NULL DEFAULT 0,
                level         INTEGER NOT NULL DEFAULT 1,
                matches       INTEGER NOT NULL DEFAULT 0,
                kills         INTEGER NOT NULL DEFAULT 0,
                deaths        INTEGER NOT NULL DEFAULT 0,
                assists       INTEGER NOT NULL DEFAULT 0,
                revives       INTEGER NOT NULL DEFAULT 0,
                objectives    INTEGER NOT NULL DEFAULT 0,
                wins          INTEGER NOT NULL DEFAULT 0,
                favorite_role TEXT    NULL,
                updated_utc   INTEGER NOT NULL,
                PRIMARY KEY (account_id, title)
            );

            CREATE TABLE IF NOT EXISTS relation_edges (
                from_account TEXT    NOT NULL,
                to_account   TEXT    NOT NULL,
                friend       REAL    NOT NULL,
                anger        REAL    NOT NULL,
                respect      REAL    NOT NULL,
                updated_utc  INTEGER NOT NULL,
                PRIMARY KEY (from_account, to_account)
            );
            CREATE INDEX IF NOT EXISTS idx_relation_from ON relation_edges(from_account);
            """);
    }

    private void ExecuteNonQuery(string sql)
    {
        using SqliteCommand cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void EnsurePopulated(int poolSize, ulong seed)
    {
        int target = Math.Max(16, poolSize);
        lock (_gate)
        {
            using SqliteCommand countCmd = _db.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM roster_personas;";
            long existing = (long)(countCmd.ExecuteScalar() ?? 0L);
            if (existing > 0)
                return;

            long nowUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Rng cliqueRng = new(seed ^ 0xC11C0E10UL);
            HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);
            List<(ulong Seed, string AccountId, string Name, string Archetype, int? CliqueId, string? ClanTag)> rows = new(target);

            int nextCliqueId = 1;
            int activeClique = -1;
            string? activeTag = null;
            int activeRemaining = 0;
            int targetCliqueCount = (int)(target * 0.30f);
            int assignedCliques = 0;

            for (int i = 0; i < target; i++)
            {
                ulong pSeed = unchecked(seed * 6364136223846793005UL + (ulong)(i + 1) * 1442695040888963407UL + 17UL);
                if (pSeed == 0)
                    pSeed = (ulong)(i + 1);
                Persona p = Persona.Generate(pSeed);
                if (!usedNames.Add(p.Name))
                {
                    string unique = Persona.GenerateUniqueName(pSeed, usedNames);
                    usedNames.Add(unique);
                    p = p.WithName(unique);
                }

                int? cliqueId = null;
                string? clanTag = null;
                if (activeRemaining > 0)
                {
                    cliqueId = activeClique;
                    clanTag = activeTag;
                    activeRemaining--;
                    assignedCliques++;
                }
                else if (assignedCliques < targetCliqueCount && i < target - 2 && cliqueRng.NextFloat() < 0.14f)
                {
                    int groupSize = Math.Min(2 + cliqueRng.NextInt(3), target - i);
                    activeClique = nextCliqueId++;
                    activeTag = World.ClanTagPool[(activeClique - 1) % World.ClanTagPool.Length];
                    cliqueId = activeClique;
                    clanTag = activeTag;
                    activeRemaining = groupSize - 1;
                    assignedCliques++;
                }

                rows.Add((pSeed, BotIds.BotAccountId(pSeed), p.Name, p.Style, cliqueId, clanTag));
            }

            using SqliteTransaction tx = _db.BeginTransaction();
            using SqliteCommand ins = _db.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO roster_personas(seed, account_id, name, archetype, skill_offset, clique_id, clan_tag, created_utc, last_seen_utc)
                VALUES ($seed, $acc, $name, $arch, 0.0, $clique, $tag, $now, 0);
                """;
            var pSeedParam = ins.Parameters.Add("$seed", SqliteType.Integer);
            var pAccParam = ins.Parameters.Add("$acc", SqliteType.Text);
            var pNameParam = ins.Parameters.Add("$name", SqliteType.Text);
            var pArchParam = ins.Parameters.Add("$arch", SqliteType.Text);
            var pCliqueParam = ins.Parameters.Add("$clique", SqliteType.Integer);
            var pTagParam = ins.Parameters.Add("$tag", SqliteType.Text);
            ins.Parameters.AddWithValue("$now", nowUtc);

            foreach (var r in rows)
            {
                pSeedParam.Value = unchecked((long)r.Seed);
                pAccParam.Value = r.AccountId;
                pNameParam.Value = r.Name;
                pArchParam.Value = r.Archetype;
                pCliqueParam.Value = r.CliqueId.HasValue ? r.CliqueId.Value : DBNull.Value;
                pTagParam.Value = r.ClanTag is not null ? r.ClanTag : DBNull.Value;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

    /// <summary>Starts at Level 1 (0 XP), advancing smoothly as XP accumulates across matches.</summary>
    public static int LevelForXp(long xp) => xp <= 0 ? 1 : 1 + (int)Math.Floor(Math.Sqrt(xp / 250.0));

    public static long ComputeMatchXp(in MatchPlayerDelta d) =>
        100L + d.Kills * 25L + d.Assists * 10L + d.Revives * 30L + d.Objectives * 40L + (d.Won ? 150L : 0L);

    public int PersonaCount()
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM roster_personas;";
            return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
        }
    }

    public List<RosterEntry> AllPersonas()
    {
        lock (_gate)
        {
            List<RosterEntry> all = [];
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT persona_id, seed, account_id, name, archetype, skill_offset, clique_id, clan_tag, last_seen_utc FROM roster_personas ORDER BY persona_id;";
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
                all.Add(ReadEntry(r));
            return all;
        }
    }

    /// <summary>
    /// Selects regulars from the pool, preferring <paramref name="preferredAccounts"/> first
    /// and bringing available clique mates along when a clique member is picked.
    /// </summary>
    public List<RosterEntry> SelectRegulars(
        int count,
        IReadOnlySet<string>? excludeAccounts,
        ulong drawSeed,
        IReadOnlySet<string>? preferredAccounts = null)
    {
        if (count <= 0)
            return [];

        lock (_gate)
        {
            List<RosterEntry> candidates = [];
            using (SqliteCommand cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT persona_id, seed, account_id, name, archetype, skill_offset, clique_id, clan_tag, last_seen_utc FROM roster_personas;";
                using SqliteDataReader r = cmd.ExecuteReader();
                while (r.Read())
                {
                    RosterEntry e = ReadEntry(r);
                    if (excludeAccounts is null || !excludeAccounts.Contains(e.AccountId))
                        candidates.Add(e);
                }
            }

            if (candidates.Count == 0)
                return [];

            Rng rng = new(drawSeed ^ 0x5E1EC7EDUL);
            // Fisher-Yates shuffle over candidates so picks vary cleanly by drawSeed.
            for (int i = candidates.Count - 1; i > 0; i--)
            {
                int j = rng.NextInt(i + 1);
                (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
            }

            if (preferredAccounts is { Count: > 0 })
                candidates.Sort((a, b) => preferredAccounts.Contains(b.AccountId).CompareTo(preferredAccounts.Contains(a.AccountId)));

            Dictionary<int, List<RosterEntry>> byClique = [];
            foreach (RosterEntry e in candidates)
            {
                if (e.CliqueId is int cid)
                {
                    if (!byClique.TryGetValue(cid, out List<RosterEntry>? list))
                        byClique[cid] = list = [];
                    list.Add(e);
                }
            }

            List<RosterEntry> picked = new(Math.Min(count, candidates.Count));
            HashSet<string> used = new(StringComparer.Ordinal);
            foreach (RosterEntry candidate in candidates)
            {
                if (picked.Count >= count)
                    break;
                if (!used.Add(candidate.AccountId))
                    continue;
                picked.Add(candidate);

                if (candidate.CliqueId is int cid && byClique.TryGetValue(cid, out List<RosterEntry>? mates))
                {
                    foreach (RosterEntry mate in mates)
                    {
                        if (picked.Count >= count)
                            break;
                        if (used.Add(mate.AccountId))
                            picked.Add(mate);
                    }
                }
            }

            long nowUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using SqliteTransaction tx = _db.BeginTransaction();
            using SqliteCommand touch = _db.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = "UPDATE roster_personas SET last_seen_utc = $now WHERE persona_id = $pid;";
            touch.Parameters.AddWithValue("$now", nowUtc);
            var pidParam = touch.Parameters.Add("$pid", SqliteType.Integer);
            foreach (RosterEntry e in picked)
            {
                pidParam.Value = e.PersonaId;
                touch.ExecuteNonQuery();
            }
            tx.Commit();
            return picked;
        }
    }

    public RosterEntry? FindByAccount(string accountId)
    {
        if (string.IsNullOrEmpty(accountId))
            return null;
        lock (_gate)
        {
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT persona_id, seed, account_id, name, archetype, skill_offset, clique_id, clan_tag, last_seen_utc FROM roster_personas WHERE account_id = $acc;";
            cmd.Parameters.AddWithValue("$acc", accountId);
            using SqliteDataReader r = cmd.ExecuteReader();
            return r.Read() ? ReadEntry(r) : null;
        }
    }

    public PlayerCareerRecord? GetCareer(string accountId, string title)
    {
        if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(title))
            return null;
        lock (_gate)
        {
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT account_id, title, is_bot, display_name, xp, level, matches, kills, deaths, assists, revives, objectives, wins, favorite_role, updated_utc
                FROM player_records
                WHERE account_id = $acc AND title = $title;
                """;
            cmd.Parameters.AddWithValue("$acc", accountId);
            cmd.Parameters.AddWithValue("$title", title);
            using SqliteDataReader r = cmd.ExecuteReader();
            if (!r.Read())
                return null;
            return new PlayerCareerRecord(
                r.GetString(0),
                r.GetString(1),
                r.GetInt32(2) != 0,
                r.GetString(3),
                r.GetInt64(4),
                r.GetInt32(5),
                r.GetInt32(6),
                r.GetInt32(7),
                r.GetInt32(8),
                r.GetInt32(9),
                r.GetInt32(10),
                r.GetInt32(11),
                r.GetInt32(12),
                r.IsDBNull(13) ? null : r.GetString(13),
                r.GetInt64(14));
        }
    }

    public int GetLevel(string accountId, string title) => GetCareer(accountId, title)?.Level ?? 1;

    /// <summary>Aggregate bot progression stats for one title across all recorded bots.</summary>
    public (int Players, int MaxLevel, double AvgLevel, long TotalMatches) GetTitleSummary(string title)
    {
        if (string.IsNullOrEmpty(title))
            return (0, 0, 0.0, 0);
        lock (_gate)
        {
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*), COALESCE(MAX(level), 0), COALESCE(AVG(level), 0.0), COALESCE(SUM(matches), 0)
                FROM player_records
                WHERE title = $title AND is_bot = 1;
                """;
            cmd.Parameters.AddWithValue("$title", title);
            using SqliteDataReader r = cmd.ExecuteReader();
            if (!r.Read())
                return (0, 0, 0.0, 0);
            return (r.GetInt32(0), r.GetInt32(1), r.GetDouble(2), r.GetInt64(3));
        }
    }

    /// <summary>
    /// Major progression reset: sets all bot and human players back to Level 1 / 0 XP
    /// and clears match stats (for <paramref name="title"/> or all titles when null),
    /// while preserving persistent persona identities, cliques, and clan tags.
    /// </summary>
    public void ResetProgression(string? title = null)
    {
        lock (_gate)
        {
            long nowUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = title is null
                ? "UPDATE player_records SET xp = 0, level = 1, matches = 0, kills = 0, deaths = 0, assists = 0, revives = 0, objectives = 0, wins = 0, updated_utc = $now;"
                : "UPDATE player_records SET xp = 0, level = 1, matches = 0, kills = 0, deaths = 0, assists = 0, revives = 0, objectives = 0, wins = 0, updated_utc = $now WHERE title = $title;";
            cmd.Parameters.AddWithValue("$now", nowUtc);
            if (title is not null)
                cmd.Parameters.AddWithValue("$title", title);
            cmd.ExecuteNonQuery();
        }
    }

    public List<PersistedRelation> LoadRelations(
        string fromAccount,
        IReadOnlyCollection<string> targetAccounts,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrEmpty(fromAccount) || targetAccounts.Count == 0)
            return [];

        HashSet<string> want = targetAccounts as HashSet<string> ?? new HashSet<string>(targetAccounts, StringComparer.Ordinal);
        long now = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();

        lock (_gate)
        {
            List<PersistedRelation> result = [];
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT to_account, friend, anger, respect, updated_utc FROM relation_edges WHERE from_account = $from;";
            cmd.Parameters.AddWithValue("$from", fromAccount);
            using SqliteDataReader r = cmd.ExecuteReader();
            while (r.Read())
            {
                string toAccount = r.GetString(0);
                if (!want.Contains(toAccount))
                    continue;
                long updated = r.GetInt64(4);
                double hours = Math.Max(0.0, (now - updated) / 3600.0);
                float friend = r.GetFloat(1) * (float)Math.Exp(-hours / FriendHalfLifeHours);
                float anger = r.GetFloat(2) * (float)Math.Exp(-hours / AngerHalfLifeHours);
                float respect = r.GetFloat(3) * (float)Math.Exp(-hours / FriendHalfLifeHours);
                if (MathF.Max(friend, MathF.Max(anger, respect)) < PruneEdgeFloor)
                    continue;
                result.Add(new PersistedRelation(fromAccount, toAccount, friend, anger, respect, updated));
            }
            return result;
        }
    }

    public void RecordMatchSummary(
        string title,
        IReadOnlyList<MatchPlayerDelta> players,
        IReadOnlyList<PersistedRelation> relations,
        DateTimeOffset? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(title))
            title = "unknown";
        long now = (nowUtc ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();

        lock (_gate)
        {
            using SqliteTransaction tx = _db.BeginTransaction();

            using SqliteCommand selRec = _db.CreateCommand();
            selRec.Transaction = tx;
            selRec.CommandText = "SELECT xp, matches, kills, deaths, assists, revives, objectives, wins, favorite_role FROM player_records WHERE account_id = $acc AND title = $title;";
            var selAcc = selRec.Parameters.Add("$acc", SqliteType.Text);
            selRec.Parameters.AddWithValue("$title", title);

            using SqliteCommand upsertRec = _db.CreateCommand();
            upsertRec.Transaction = tx;
            upsertRec.CommandText = """
                INSERT INTO player_records(account_id, title, is_bot, display_name, xp, level, matches, kills, deaths, assists, revives, objectives, wins, favorite_role, updated_utc)
                VALUES ($acc, $title, $bot, $name, $xp, $lvl, $m, $k, $d, $a, $r, $o, $w, $role, $now)
                ON CONFLICT(account_id, title) DO UPDATE SET
                    display_name = excluded.display_name,
                    xp = excluded.xp,
                    level = excluded.level,
                    matches = excluded.matches,
                    kills = excluded.kills,
                    deaths = excluded.deaths,
                    assists = excluded.assists,
                    revives = excluded.revives,
                    objectives = excluded.objectives,
                    wins = excluded.wins,
                    favorite_role = excluded.favorite_role,
                    updated_utc = excluded.updated_utc;
                """;
            var uAcc = upsertRec.Parameters.Add("$acc", SqliteType.Text);
            upsertRec.Parameters.AddWithValue("$title", title);
            var uBot = upsertRec.Parameters.Add("$bot", SqliteType.Integer);
            var uName = upsertRec.Parameters.Add("$name", SqliteType.Text);
            var uXp = upsertRec.Parameters.Add("$xp", SqliteType.Integer);
            var uLvl = upsertRec.Parameters.Add("$lvl", SqliteType.Integer);
            var uMatches = upsertRec.Parameters.Add("$m", SqliteType.Integer);
            var uKills = upsertRec.Parameters.Add("$k", SqliteType.Integer);
            var uDeaths = upsertRec.Parameters.Add("$d", SqliteType.Integer);
            var uAssists = upsertRec.Parameters.Add("$a", SqliteType.Integer);
            var uRevives = upsertRec.Parameters.Add("$r", SqliteType.Integer);
            var uObjectives = upsertRec.Parameters.Add("$o", SqliteType.Integer);
            var uWins = upsertRec.Parameters.Add("$w", SqliteType.Integer);
            var uRole = upsertRec.Parameters.Add("$role", SqliteType.Text);
            upsertRec.Parameters.AddWithValue("$now", now);

            using SqliteCommand driftSkill = _db.CreateCommand();
            driftSkill.Transaction = tx;
            driftSkill.CommandText = "UPDATE roster_personas SET skill_offset = MIN(0.25, MAX(-0.25, skill_offset + $delta)), last_seen_utc = $now WHERE account_id = $acc;";
            var dDelta = driftSkill.Parameters.Add("$delta", SqliteType.Real);
            driftSkill.Parameters.AddWithValue("$now", now);
            var dAcc = driftSkill.Parameters.Add("$acc", SqliteType.Text);

            foreach (MatchPlayerDelta delta in players)
            {
                if (string.IsNullOrEmpty(delta.AccountId))
                    continue;
                long xp = 0;
                int matches = 0, kills = 0, deaths = 0, assists = 0, revives = 0, objectives = 0, wins = 0;
                string? role = delta.Role;

                selAcc.Value = delta.AccountId;
                using (SqliteDataReader r = selRec.ExecuteReader())
                {
                    if (r.Read())
                    {
                        xp = r.GetInt64(0);
                        matches = r.GetInt32(1);
                        kills = r.GetInt32(2);
                        deaths = r.GetInt32(3);
                        assists = r.GetInt32(4);
                        revives = r.GetInt32(5);
                        objectives = r.GetInt32(6);
                        wins = r.GetInt32(7);
                        role ??= r.IsDBNull(8) ? null : r.GetString(8);
                    }
                }

                xp += ComputeMatchXp(delta);
                matches += 1;
                kills += delta.Kills;
                deaths += delta.Deaths;
                assists += delta.Assists;
                revives += delta.Revives;
                objectives += delta.Objectives;
                wins += delta.Won ? 1 : 0;

                uAcc.Value = delta.AccountId;
                uBot.Value = delta.IsBot ? 1 : 0;
                uName.Value = delta.DisplayName;
                uXp.Value = xp;
                uLvl.Value = LevelForXp(xp);
                uMatches.Value = matches;
                uKills.Value = kills;
                uDeaths.Value = deaths;
                uAssists.Value = assists;
                uRevives.Value = revives;
                uObjectives.Value = objectives;
                uWins.Value = wins;
                uRole.Value = role is not null ? role : DBNull.Value;
                upsertRec.ExecuteNonQuery();

                if (delta.IsBot)
                {
                    float kd = delta.Kills / MathF.Max(1f, delta.Deaths);
                    float skillStep = (delta.Kills + delta.Deaths) >= 2
                        ? (kd >= 1.5f ? 0.015f : kd <= 0.5f ? -0.015f : 0f)
                        : 0f;
                    dDelta.Value = skillStep;
                    dAcc.Value = delta.AccountId;
                    driftSkill.ExecuteNonQuery();
                }
            }

            if (relations.Count > 0)
            {
                using SqliteCommand delEdge = _db.CreateCommand();
                delEdge.Transaction = tx;
                delEdge.CommandText = "DELETE FROM relation_edges WHERE from_account = $from AND to_account = $to;";
                var df = delEdge.Parameters.Add("$from", SqliteType.Text);
                var dt = delEdge.Parameters.Add("$to", SqliteType.Text);

                using SqliteCommand upEdge = _db.CreateCommand();
                upEdge.Transaction = tx;
                upEdge.CommandText = """
                    INSERT INTO relation_edges(from_account, to_account, friend, anger, respect, updated_utc)
                    VALUES ($from, $to, $f, $a, $r, $now)
                    ON CONFLICT(from_account, to_account) DO UPDATE SET
                        friend = excluded.friend,
                        anger = excluded.anger,
                        respect = excluded.respect,
                        updated_utc = excluded.updated_utc;
                    """;
                var ef = upEdge.Parameters.Add("$from", SqliteType.Text);
                var et = upEdge.Parameters.Add("$to", SqliteType.Text);
                var eFriend = upEdge.Parameters.Add("$f", SqliteType.Real);
                var eAnger = upEdge.Parameters.Add("$a", SqliteType.Real);
                var eRespect = upEdge.Parameters.Add("$r", SqliteType.Real);
                upEdge.Parameters.AddWithValue("$now", now);

                HashSet<string> touchedFrom = new(StringComparer.Ordinal);
                foreach (PersistedRelation rel in relations)
                {
                    if (string.IsNullOrEmpty(rel.FromAccount) || string.IsNullOrEmpty(rel.ToAccount) || rel.FromAccount == rel.ToAccount)
                        continue;
                    float f = Math.Clamp(rel.Friend, 0f, 1f);
                    float a = Math.Clamp(rel.Anger, 0f, 1f);
                    float resp = Math.Clamp(rel.Respect, 0f, 1f);
                    if (MathF.Max(f, MathF.Max(a, resp)) < PruneEdgeFloor)
                    {
                        df.Value = rel.FromAccount;
                        dt.Value = rel.ToAccount;
                        delEdge.ExecuteNonQuery();
                        continue;
                    }
                    ef.Value = rel.FromAccount;
                    et.Value = rel.ToAccount;
                    eFriend.Value = f;
                    eAnger.Value = a;
                    eRespect.Value = resp;
                    upEdge.ExecuteNonQuery();
                    touchedFrom.Add(rel.FromAccount);
                }

                if (touchedFrom.Count > 0)
                {
                    using SqliteCommand prune = _db.CreateCommand();
                    prune.Transaction = tx;
                    prune.CommandText = """
                        DELETE FROM relation_edges
                        WHERE from_account = $from AND to_account NOT IN (
                            SELECT to_account FROM relation_edges
                            WHERE from_account = $from
                            ORDER BY MAX(friend, anger, respect) DESC, updated_utc DESC
                            LIMIT $limit
                        );
                        """;
                    var pf = prune.Parameters.Add("$from", SqliteType.Text);
                    prune.Parameters.AddWithValue("$limit", MaxEdgesPerAccount);
                    foreach (string acc in touchedFrom)
                    {
                        pf.Value = acc;
                        prune.ExecuteNonQuery();
                    }
                }
            }

            tx.Commit();
        }
    }

    private static RosterEntry ReadEntry(SqliteDataReader r) => new(
        r.GetInt64(0),
        unchecked((ulong)r.GetInt64(1)),
        r.GetString(2),
        r.GetString(3),
        r.GetString(4),
        r.GetFloat(5),
        r.IsDBNull(6) ? null : r.GetInt32(6),
        r.IsDBNull(7) ? null : r.GetString(7),
        r.GetInt64(8));

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            SqliteConnection.ClearPool(_db);
            _db.Dispose();
        }
    }
}
