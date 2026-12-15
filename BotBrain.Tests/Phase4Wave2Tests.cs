using System.Numerics;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

public sealed class Phase4Wave2Tests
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
                Title = "MAG",
                Teams = new TeamsSpec { Ids = [0, 1], Hostile = [[0, 1]] },
                ControlModes =
                {
                    ["foot_shooter"] = new ControlModeSpec
                    {
                        Actions = ["fire", "sprint"],
                        Look = new LookSpec(),
                    },
                },
                Objectives = ["interact"],
                Items = [new ItemSpec { Id = 1, Class = "rifle", Fire = "auto", Mag = 30, ReloadS = 2.4f, RoundsPerS = 10, RangeM = [5, 60] }],
            };

            // Match 1: MAG — human-42 kills bot1 twice -> high Anger; bot2 heals/savior with human-42 -> high Friend.
            float z = map.GroundAt(new Vector2(20, 32));
            World world1 = new(1, magManifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 10, SharedRoster = store });
            world1.AddAgent(0, 0, bot1Entry);
            world1.AddAgent(1, 0, bot2Entry);
            world1.SetObjectives(new ObjectivesMessage());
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
            a1.EdgeCount = 1;
            a1.Edges[0] = new World.RelationEdge { Entity = 500, Anger = 0.85f, Touched = 1, Faded = 1 };
            a2.EdgeCount = 1;
            a2.Edges[0] = new World.RelationEdge { Entity = 501, Friend = 0.70f, Respect = 0.40f, Touched = 1, Faded = 1 };
            world1.Close();

            // Match 2: Different title ("GCI") sharing the same SQLite community DB!
            Manifest gciManifest = new()
            {
                Title = "GCI",
                Teams = magManifest.Teams,
                ControlModes = magManifest.ControlModes,
                Objectives = magManifest.Objectives,
                Items = magManifest.Items,
            };
            World world2 = new(2, gciManifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 20, SharedRoster = store });
            world2.AddAgent(0, 0, bot1Entry);
            world2.AddAgent(1, 0, bot2Entry);
            world2.SetObjectives(new ObjectivesMessage());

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

            float seededAnger = World.EdgeOf(world2.Agents[0], 700, World.RelationKind.Anger);
            float seededFriend = World.EdgeOf(world2.Agents[1], 701, World.RelationKind.Friend);
            float seededRespect = World.EdgeOf(world2.Agents[1], 701, World.RelationKind.Respect);
            Assert.True(seededAnger >= 0.50f, $"expected seeded Anger >= 0.50 across matches/titles, got {seededAnger:F3}");
            Assert.True(seededFriend >= 0.40f, $"expected seeded Friend >= 0.40 across matches/titles, got {seededFriend:F3}");
            Assert.True(seededRespect >= 0.20f, $"expected seeded Respect >= 0.20 across matches/titles, got {seededRespect:F3}");
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    [Fact]
    public void Career_records_start_at_level_1_advance_with_xp_and_reset_cleanly()
    {
        string dbPath = TempDbPath();
        try
        {
            using RosterStore store = new(dbPath, poolSize: 32, seed: 909);
            RosterEntry reg = store.SelectRegulars(1, null, 55)[0];

            // Major reset baseline: everyone (bot + human) starts at Level 1.
            Assert.Equal(1, store.GetLevel(reg.AccountId, "MAG"));
            Assert.Equal(1, store.GetLevel("human-real-1", "MAG"));

            GridMap map = OpenArena();
            Simulation sim = new(map, 55);
            SimPlayer bot = sim.AddPlayer(PlayerKind.Bot, 0, new Vector2(20, 32), 0);
            SimPlayer human = sim.AddPlayer(PlayerKind.Human, 1, new Vector2(36, 32), MathF.PI);
            Manifest manifest = sim.BuildManifest();
            manifest.Title = "MAG";

            World world = new(1, manifest, map, new BrainOptions { ForceFullFidelity = true, Seed = 55, SharedRoster = store });
            world.AddAgent(bot.Slot, bot.Team, reg);
            world.SetObjectives(sim.BuildObjectives());
            world.SetPlayers(new PlayersMessage
            {
                Players = [new PlayerInfo { Entity = human.Id, Name = "EulerReal", AccountId = "human-real-1", Team = 1 }],
            });

            ObserveFrame observe = new();
            EventBatch events = new();
            // Warm up tick 1 so _entityIndex knows bot and human before kill events arrive.
            sim.Step();
            sim.FillObserve(observe);
            world.Tick(observe, new ActFrame());

            // Simulate 8 bot kills and 6 human kills + team 0 winning score so both rank up past Level 1 (>= 250 XP).
            for (int k = 0; k < 8; k++)
            {
                sim.Step();
                sim.Events.Add(new EventRecord { Kind = EventKind.Death, A = human.Id, B = bot.Id });
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, new ActFrame());
            }
            for (int k = 0; k < 6; k++)
            {
                sim.Step();
                sim.Events.Add(new EventRecord { Kind = EventKind.Death, A = bot.Id, B = human.Id });
                if (k == 5)
                    sim.Events.Add(new EventRecord { Kind = EventKind.Score, A = 0, Value = 100f });
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, new ActFrame());
            }
            world.Close();

            PlayerCareerRecord? botMag = store.GetCareer(reg.AccountId, "MAG");
            PlayerCareerRecord? humanMag = store.GetCareer("human-real-1", "MAG");
            Assert.NotNull(botMag);
            Assert.NotNull(humanMag);
            Assert.Equal(8, botMag.Kills);
            Assert.Equal(6, humanMag.Kills);
            Assert.True(botMag.Level >= 2, $"expected bot to advance from level 1 after 8 kills + win (xp={botMag.Xp}, lvl={botMag.Level})");
            Assert.True(humanMag.Level >= 2, $"expected human to advance from level 1 after 6 kills (xp={humanMag.Xp}, lvl={humanMag.Level})");
            // Title isolation: other title remains at Level 1.
            Assert.Equal(1, store.GetLevel("human-real-1", "GCI"));

            // Major reset clears XP/levels back to Level 1 while preserving all 32 community personas.
            store.ResetProgression();
            Assert.Equal(1, store.GetLevel(reg.AccountId, "MAG"));
            Assert.Equal(1, store.GetLevel("human-real-1", "MAG"));
            Assert.Equal(32, store.PersonaCount());
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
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

            int sharedParty = world.Agents[0].Party;
            Assert.True(sharedParty >= 0, "clique mates should confirm a shared party");
            Assert.All(world.Agents, a => Assert.Equal(sharedParty, a.Party));
            Assert.All(world.Agents, a => Assert.Equal(firstCliqueMember.ClanTag, a.ClanTag));
            world.Close();
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }

    [Fact]
    public void Simulated_matches_with_custom_title_count_as_real_progression_and_award_wins()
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
                sim.Score[0] = 50;
                sim.Score[1] = 10;

                RunResult res = new BodyLink("127.0.0.1", port, server.PartiesFor).Run(sim, ticks: 120, lockstep: true);
                Assert.True(res.Welcome?.MapLoaded);
                Assert.True(closed.Wait(5000));
            }

            (int players, int maxLevel, _, long totalMatches) = server.RosterSummaryFor("mag")!.Value;
            Assert.True(players > 0, "expected simulated bots recorded under 'mag'");
            Assert.True(totalMatches >= 8, $"expected at least 8 bot-match entries across 2 matches, got {totalMatches}");
            Assert.True(maxLevel >= 1);

            using RosterStore verify = new(dbPath, poolSize: 32, seed: 777);
            List<RosterEntry> all = verify.AllPersonas();
            List<PlayerCareerRecord> careers = all
                .Select(e => verify.GetCareer(e.AccountId, "mag"))
                .Where(c => c is not null)
                .Cast<PlayerCareerRecord>()
                .ToList();
            Assert.NotEmpty(careers);
            Assert.Contains(careers, c => c.Wins >= 1 && c.Xp >= 250);
            Assert.All(careers, c => Assert.Equal(c.Level, server.RosterLevelFor(c.AccountId, "mag")));
            Assert.Equal((0, 0, 0.0, 0), verify.GetTitleSummary("sandbox"));
        }
        finally
        {
            TryDeleteDb(dbPath);
        }
    }
}
