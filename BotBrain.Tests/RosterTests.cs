using BotBrain.BodyKit;
using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class RosterTests
{
    private static GridMap OpenArena()
    {
        byte[] blocked = new byte[64 * 64];
        for (int i = 0; i < 64; i++)
            blocked[i] = blocked[63 * 64 + i] = blocked[i * 64] = blocked[i * 64 + 63] = 1;
        return new GridMap("wave4-roster", 64, 64, 1f, blocked,
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(12, 32), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(52, 32), 2),
        ]);
    }

    private static string TempDbPath() =>
        Path.Combine(Path.GetTempPath(), $"botbrain-roster-{Guid.NewGuid():N}.db");

    private static void TryDeleteDb(string path)
    {
        foreach (string suffix in (string[])["", "-wal", "-shm"])
        {
            string p = path + suffix;
            if (File.Exists(p))
            {
                try { File.Delete(p); } catch { }
            }
        }
    }

    [Fact]
    public void RosterStore_populates_pool_with_unique_names_and_recurring_cliques()
    {
        string dbPath = TempDbPath();
        try
        {
            using RosterStore store = new(dbPath, poolSize: 500, seed: 2010);
            Assert.Equal(500, store.PersonaCount());
            List<RosterEntry> entries = store.AllPersonas();
            Assert.Equal(500, entries.Count);

            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> accounts = new(StringComparer.Ordinal);
            foreach (RosterEntry e in entries)
            {
                Assert.True(names.Add(e.Name), $"duplicate roster name {e.Name}");
                Assert.True(accounts.Add(e.AccountId), $"duplicate account {e.AccountId}");
            }

            var cliques = entries.Where(e => e.CliqueId.HasValue).GroupBy(e => e.CliqueId!.Value).ToList();
            Assert.True(cliques.Count >= 10, $"expected >= 10 friend cliques in 500-bot pool, got {cliques.Count}");
            foreach (var g in cliques)
            {
                int size = g.Count();
                Assert.True(size is >= 2 and <= 4, $"clique {g.Key} has unexpected size {size}");
                string? tag = g.First().ClanTag;
                Assert.False(string.IsNullOrEmpty(tag));
                Assert.All(g, member => Assert.Equal(tag, member.ClanTag));
            }
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    [Fact]
    public void Cross_match_human_and_bot_relations_persist_and_seed_next_world()
    {
        string dbPath = TempDbPath();
        try
        {
            using RosterStore store = new(dbPath, poolSize: 32, seed: 777);
            List<RosterEntry> regs = store.SelectRegulars(2, null, 111);
            Assert.Equal(2, regs.Count);
            RosterEntry bot1Entry = regs[0];
            RosterEntry bot2Entry = regs[1];

            GridMap map = OpenArena();
            Manifest magManifest = new()
            {
                Title = "First Game",
                Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
                Controls =
                [
                    new ControlContract
                    {
                        ModeId = (byte)ControlMode.FootShooter, Name = "foot_shooter",
                        Actions = ["fire", "sprint"],
                        Look = new LookSpec(),
                    },
                ],
                GoalKinds = [GoalKinds.InteractTarget],
                KitCatalog = [new ItemSheet { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }.ToKit()],
            };

            // Match 1: the first game — human-42 kills bot1 twice -> high Anger; bot2 heals/savior with human-42 -> high Friend.
            float z = map.GroundAt(new Vector2(20, 32));
            World world1 = new(1, magManifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 10, SharedRoster = store });
            world1.AddAgent(0, 0, bot1Entry);
            world1.AddAgent(1, 0, bot2Entry);
            world1.SetGoals(new GoalsMessage());
            world1.SetPlayers(new PlayersMessage
            {
                Players =
                [
                    new PlayerInfo { Entity = 500, Name = "CaptainReal", AccountId = "human-42", Team = 1 },
                    new PlayerInfo { Entity = 501, Name = "MedicHuman", AccountId = "human-99", Team = 0 },
                ],
            });

            ObserveFrame obs = new() { Tick = 1, TimeMs = 33, EntityCount = 4, AgentCount = 2 };
            obs.Entities[0] = new EntityRecord { Id = 100, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 32, Z = z, Health = 200 };
            obs.Entities[1] = new EntityRecord { Id = 101, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 22, Y = 32, Z = z, Health = 40 };
            obs.Entities[2] = new EntityRecord { Id = 500, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | EntityFlags.Human, X = 30, Y = 32, Z = z, Health = 200 };
            obs.Entities[3] = new EntityRecord { Id = 501, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.Human, X = 24, Y = 32, Z = z, Health = 200 };
            obs.Agents[0] = new AgentRecord { Slot = 0, Entity = 100, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            obs.Agents[1] = new AgentRecord { Slot = 1, Entity = 101, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world1.Tick(obs, new ActFrame());

            Agent a1 = world1.Agents[0];
            Agent a2 = world1.Agents[1];
            a1.Social.EdgeCount = 1;
            a1.Social.Edges[0] = new MindSystem.RelationEdge { Entity = 500, Anger = 0.85f, Touched = 1, Faded = 1 };
            a2.Social.EdgeCount = 1;
            a2.Social.Edges[0] = new MindSystem.RelationEdge { Entity = 501, Friend = 0.70f, Respect = 0.40f, Touched = 1, Faded = 1 };
            world1.Close();

            // Match 2: Different title ("Second Game") sharing the same SQLite community DB!
            Manifest gciManifest = new()
            {
                Title = "Second Game",
                Teams = magManifest.Teams,
                Controls = magManifest.Controls,
                GoalKinds = magManifest.GoalKinds,
                KitCatalog = magManifest.KitCatalog,
            };
            World world2 = new(2, gciManifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 20, SharedRoster = store });
            world2.AddAgent(0, 0, bot1Entry);
            world2.AddAgent(1, 0, bot2Entry);
            world2.SetGoals(new GoalsMessage());

            ObserveFrame obs2 = new() { Tick = 1, TimeMs = 33, EntityCount = 4, AgentCount = 2 };
            obs2.Entities[0] = new EntityRecord { Id = 10, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 20, Y = 32, Z = z, Health = 200 };
            obs2.Entities[1] = new EntityRecord { Id = 11, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive, X = 22, Y = 32, Z = z, Health = 200 };
            obs2.Entities[2] = new EntityRecord { Id = 700, Kind = EntityKind.Player, Team = 1, Flags = EntityFlags.Alive | EntityFlags.Human, X = 40, Y = 32, Z = z, Health = 200 };
            obs2.Entities[3] = new EntityRecord { Id = 701, Kind = EntityKind.Player, Team = 0, Flags = EntityFlags.Alive | EntityFlags.Human, X = 24, Y = 32, Z = z, Health = 200 };
            obs2.Agents[0] = new AgentRecord { Slot = 0, Entity = 10, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            obs2.Agents[1] = new AgentRecord { Slot = 1, Entity = 11, ControlMode = ControlMode.FootShooter, AmmoInMag = 30 };
            world2.Tick(obs2, new ActFrame());

            // Players join with different entity ids (700, 701) but same persistent AccountIds!
            world2.SetPlayers(new PlayersMessage
            {
                Players =
                [
                    new PlayerInfo { Entity = 700, Name = "CaptainReal", AccountId = "human-42", Team = 1 },
                    new PlayerInfo { Entity = 701, Name = "MedicHuman", AccountId = "human-99", Team = 0 },
                ],
            });
            world2.Close();

            float seededAnger = MindSystem.EdgeOf(world2.Agents[0], 700, WorldContext.RelationKind.Anger);
            float seededFriend = MindSystem.EdgeOf(world2.Agents[1], 701, WorldContext.RelationKind.Friend);
            float seededRespect = MindSystem.EdgeOf(world2.Agents[1], 701, WorldContext.RelationKind.Respect);
            Assert.True(seededAnger >= 0.50f, $"expected seeded Anger >= 0.50 across matches/titles, got {seededAnger:F3}");
            Assert.True(seededFriend >= 0.40f, $"expected seeded Friend >= 0.40 across matches/titles, got {seededFriend:F3}");
            Assert.True(seededRespect >= 0.20f, $"expected seeded Respect >= 0.20 across matches/titles, got {seededRespect:F3}");
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    /// <summary>
    /// The roster keeps minds, not careers. A bot that wins its
    /// fights drifts up in how well its persona plays; no career row or table is written,
    /// for it or for the person it fought.
    /// </summary>
    [Fact]
    public void The_roster_keeps_skill_drift_and_no_career_records()
    {
        string dbPath = TempDbPath();
        try
        {
            using RosterStore store = new(dbPath, poolSize: 32, seed: 909);
            RosterEntry reg = store.SelectRegulars(1, null, 55)[0];
            float before = store.FindByAccount(reg.AccountId)!.SkillOffset;

            GridMap map = OpenArena();
            Simulation sim = new(map, 55);
            SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), 0);
            SimPlayer human = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(36, 32), MathF.PI);
            Manifest manifest = sim.BuildManifest();
            manifest.Title = "First Game";

            World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 55, SharedRoster = store });
            world.AddAgent(bot.Slot, bot.Team, reg);
            world.SetGoals(sim.BuildObjectives());
            world.SetPlayers(new PlayersMessage
            {
                Players = [new PlayerInfo { Entity = human.Id, Name = "EulerReal", AccountId = "human-real-1", Team = 1 }],
            });

            ObserveFrame observe = new();
            EventBatch events = new();
            sim.Step();
            sim.FillObserve(observe);
            world.Tick(observe, new ActFrame());
            // 8 kills for the bot, 2 deaths: a K/D of 4, so its persona drifts up a step.
            for (int k = 0; k < 10; k++)
            {
                sim.Step();
                sim.Events.Add(k < 8
                    ? new EventRecord { Kind = EventKind.Death, A = human.Id, B = bot.Id }
                    : new EventRecord { Kind = EventKind.Death, A = bot.Id, B = human.Id });
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, new ActFrame());
            }
            world.Close();

            Assert.InRange(store.FindByAccount(reg.AccountId)!.SkillOffset - before, 0.014f, 0.016f);
            Assert.Equal(32, store.PersonaCount());
            Assert.False(HasTable(dbPath, "player_records"), "a new roster file must not hold career records");
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    private static bool HasTable(string dbPath, string table)
    {
        using Microsoft.Data.Sqlite.SqliteConnection db = new($"Data Source={dbPath};Pooling=False");
        db.Open();
        using Microsoft.Data.Sqlite.SqliteCommand cmd = db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", table);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    [Fact]
    public void Clique_regulars_seated_together_form_confirmed_party_with_shared_clan_tag()
    {
        string dbPath = TempDbPath();
        try
        {
            using RosterStore store = new(dbPath, poolSize: 120, seed: 404);
            RosterEntry? firstCliqueMember = store.AllPersonas().FirstOrDefault(e => e.CliqueId.HasValue);
            Assert.NotNull(firstCliqueMember);

            List<RosterEntry> cliqueMates = store.AllPersonas()
                .Where(e => e.CliqueId == firstCliqueMember!.CliqueId)
                .ToList();
            Assert.True(cliqueMates.Count >= 2);

            List<RosterEntry> batch = store.SelectRegulars(cliqueMates.Count, null, 1,
                preferredAccounts: new HashSet<string>([cliqueMates[0].AccountId]));
            Assert.Equal(cliqueMates.Count, batch.Count);
            Assert.All(batch, r => Assert.Equal(firstCliqueMember.CliqueId, r.CliqueId));

            GridMap map = OpenArena();
            Simulation sim = new(map, 1);
            World world = new(1, sim.BuildManifest(), map, new BrainOptions { SharedRoster = store });
            for (int i = 0; i < batch.Count; i++)
                world.AddAgent(i, 0, batch[i]);

            int sharedParty = world.Agents[0].Social.Party;
            Assert.True(sharedParty >= 0, "clique mates should confirm a shared party");
            Assert.All(world.Agents, a => Assert.Equal(sharedParty, a.Social.Party));
            Assert.All(world.Agents, a => Assert.Equal(firstCliqueMember.ClanTag, a.Social.ClanTag));
            world.Close();
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    /// <summary>
    /// Simulated matches through a brain server with a roster write its minds (the
    /// regulars, their drift and relationships) and nothing else.
    /// </summary>
    [Fact]
    public void Simulated_matches_write_the_roster_minds_and_no_careers()
    {
        string dbPath = TempDbPath();
        try
        {
            GridMap map = OpenArena();
            MemoryMapStore maps = new();
            maps.Add(map);
            using ManualResetEventSlim closed = new(false);
            using BrainServer server = new(maps, new BrainOptions
            {
                ForceFullFidelity = true,
                Seed = 777,
                RosterPath = dbPath,
                RosterSize = 32,
                RosterSeed = 777,
            });
            server.WorldClosed += _ => closed.Set();
            int port = server.Start(System.Net.IPAddress.Loopback, 0);

            for (int m = 0; m < 2; m++)
            {
                closed.Reset();
                Simulation sim = new(map, (ulong)(100 + m)) { Title = "mag" };
                sim.AddPlayer(PlayerKind.Human, 0);
                for (int b = 0; b < 8; b++)
                    sim.AddPlayer(PlayerKind.Bot, (byte)(b % 2));
                RunResult res = new BodyLink("127.0.0.1", port, server.PartiesFor).Run(sim, ticks: 120, lockstep: true);
                Assert.True(res.Welcome?.MapLoaded);
                Assert.True(closed.Wait(5000, TestContext.Current.CancellationToken));
            }

            (int regulars, int relations) = server.RosterSummary()!.Value;
            Assert.Equal(32, regulars);
            Assert.True(relations >= 0);
            Assert.False(HasTable(dbPath, "player_records"));
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }
}
