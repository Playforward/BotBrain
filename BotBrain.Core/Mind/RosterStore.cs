using System.Text.Json;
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
    long LastSeenUtc)
{
    /// <summary>Where it did well on the levels it played last, newest first (V2-F); null when it has none, as in every roster from before.</summary>
    public IReadOnlyList<MapFavorite>? MapFavorites { get; init; }
}

/// <summary>A bot's match, for the slow drift of how well its persona plays (<c>roster_personas.skill_offset</c>).</summary>
public readonly record struct MatchPlayerDelta(string AccountId, int Kills, int Deaths);

public readonly record struct PersistedRelation(
    string FromAccount,
    string ToAccount,
    float Friend,
    float Anger,
    float Respect,
    long UpdatedUtc);

/// <summary>
/// Shared cross-title SQLite community database of minds, not player records
/// (2026-12-15; the body owns player records): a persistent pool of bot regulars with recurring
/// cliques and clan tags, the slow drift of how well each plays, and decayed
/// cross-match relationships (<c>Friend</c>, <c>Anger</c>, <c>Respect</c>).
/// Careers, levels and stats are the game server's. A roster file made before
/// 2026-12-15 may still hold a <c>player_records</c> table: it is left there,
/// unread.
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
        // V2-F: one column more, empty in a roster from before; an older brain does not ask for it and leaves it be.
        using SqliteCommand has = _db.CreateCommand();
        has.CommandText = "SELECT COUNT(*) FROM pragma_table_info('roster_personas') WHERE name = 'map_favorites';";
        if ((long)(has.ExecuteScalar() ?? 0L) == 0)
            ExecuteNonQuery("ALTER TABLE roster_personas ADD COLUMN map_favorites TEXT NULL;");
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
                    activeTag = MindSystem.ClanTagPool[(activeClique - 1) % MindSystem.ClanTagPool.Length];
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
            cmd.CommandText = "SELECT persona_id, seed, account_id, name, archetype, skill_offset, clique_id, clan_tag, last_seen_utc, map_favorites FROM roster_personas ORDER BY persona_id;";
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
                cmd.CommandText = "SELECT persona_id, seed, account_id, name, archetype, skill_offset, clique_id, clan_tag, last_seen_utc, map_favorites FROM roster_personas;";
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
            cmd.CommandText = "SELECT persona_id, seed, account_id, name, archetype, skill_offset, clique_id, clan_tag, last_seen_utc, map_favorites FROM roster_personas WHERE account_id = $acc;";
            cmd.Parameters.AddWithValue("$acc", accountId);
            using SqliteDataReader r = cmd.ExecuteReader();
            return r.Read() ? ReadEntry(r) : null;
        }
    }

    /// <summary>How many relationships the roster carries between matches.</summary>
    public int RelationCount()
    {
        lock (_gate)
        {
            using SqliteCommand cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM relation_edges;";
            return Convert.ToInt32(cmd.ExecuteScalar());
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
                float kd = delta.Kills / MathF.Max(1f, delta.Deaths);
                float skillStep = (delta.Kills + delta.Deaths) >= 2
                    ? (kd >= 1.5f ? 0.015f : kd <= 0.5f ? -0.015f : 0f)
                    : 0f;
                dDelta.Value = skillStep;
                dAcc.Value = delta.AccountId;
                driftSkill.ExecuteNonQuery();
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
        r.GetInt64(8))
    {
        MapFavorites = r.IsDBNull(9) ? null : ReadFavorites(r.GetString(9)),
    };

    /// <summary>What cannot be read is as if it were not there: a favourite place is not worth a match.</summary>
    private static List<MapFavorite>? ReadFavorites(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<MapFavorite>>(json)?.Where(m => m is { Map: not null, Spots: not null }).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Each account's best places on a level it has just played, before those of the levels it played earlier; the last <see cref="MindSystem.FavoriteMaps"/> are kept.</summary>
    public void RecordFavorites(IReadOnlyList<(string Account, MapFavorite Favorite)> favorites)
    {
        if (favorites.Count == 0)
            return;
        lock (_gate)
        {
            using SqliteTransaction tx = _db.BeginTransaction();
            using SqliteCommand read = _db.CreateCommand();
            read.Transaction = tx;
            read.CommandText = "SELECT map_favorites FROM roster_personas WHERE account_id = $acc;";
            SqliteParameter of = read.Parameters.Add("$acc", SqliteType.Text);
            using SqliteCommand write = _db.CreateCommand();
            write.Transaction = tx;
            write.CommandText = "UPDATE roster_personas SET map_favorites = $json WHERE account_id = $acc;";
            SqliteParameter json = write.Parameters.Add("$json", SqliteType.Text), to = write.Parameters.Add("$acc", SqliteType.Text);
            foreach ((string account, MapFavorite favorite) in favorites)
            {
                of.Value = to.Value = account;
                List<MapFavorite> all = read.ExecuteScalar() is string held ? ReadFavorites(held) ?? [] : [];
                all.RemoveAll(m => m.Map == favorite.Map);
                all.Insert(0, favorite with { Spots = [.. favorite.Spots.Take(MindSystem.FavoriteSpots)] });
                json.Value = JsonSerializer.Serialize(all.Take(MindSystem.FavoriteMaps));
                write.ExecuteNonQuery();
            }
            tx.Commit();
        }
    }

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
