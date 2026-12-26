using System.Net;
using BotBrain.Core;
using BotBrain.Maps;

namespace BotBrain.Sandbox;

/// <summary>
/// Runs a match in the sandbox world with every bot driven by the brain, and
/// reports what the brain cost.
///   --agents N       bots (default 255)
///   --humans N       stand-in humans who wander and count as observers (default 1)
///   --seconds N      match length (default 60)
///   --map N          map edge in metres (default 512)
///   --seed N         seed for the map, the match and the personas (default 1)
///   --all-full       every bot at full fidelity (the worst case)
///   --realtime       run at 30 Hz by the clock instead of as fast as possible
///   --brain H:P      use a brain that is already running, not one in this process
///   --export-map DIR write the map package where an external brain can find it
///   --map-file PATH  play on a map package built from a real level, not a generated town
///   --record DIR     record the match for the replay viewer (brain in this process only)
///   --humans-sit     stand-in humans stay where they spawn (someone in the match not playing)
///   --human-team T   every stand-in human on team T (0 or 1); bots then even the teams up.
///                    Without it humans alternate 0, 1, 0... (the baseline)
///   --objectives F   objectives worked by hand (InteractObjectives.cs), e.g. a Sabotage level's;
///                    the file's forward_spawns open with an objective (Sabotage's attacker drop
///                    zones open with C) and are parachuted into from their own height
///   --play-areas F   hold each side to its play area: { "0": [[x, y], ...], "1": ... } or, by level, { "levels": { name: { ... } } }
///   --areas-untold   the bodies are held to it but the manifest does not say so (the brain before 2026-12-23)
///   --supply         resupply points by each team's spawns (SimSupply.cs): pickups that refill ammunition
///   --spawn-choice   offer bots a spawn_point CHOICE when forward spawns are open (SimSupply.cs)
///   --mode M         one thing to win by (SimModes.cs): race (kills), zone (one, in the middle) or carry (one thing,
///                    on foot); ends at --score-target N (default 75 kills, 200 zone seconds, 5 brought in) or with --seconds
///   --moves F        the game's special moves (SimMoves.cs), the manifest's list or a file with it as "moves": jumps,
///                    hooks, gliders, dashes; the map package must be built with the same file for the first three
///   --gear F gear and loadouts (SandboxGear.cs), e.g. ; each bot
///                    picks a loadout at every spawn and the brain uses what it carries.
///                    Without it there is no gear (the baseline)
///   --profile F      a game's numbers (SandboxProfile.cs): look and move, health and regen, respawn time,
///                    body types and guns with their damage, range and spread. Each life a player
///                    gets a body and a gun by share. Not with --gear. Without it the sandbox's own
///                    (the baseline)
///   --course F       a race round checkpoints (SimCourse.cs); the cars come from --vehicles, "crewed".
///   --vehicles F     vehicles and fixed guns (SandboxVehicles.cs): bunkers, vehicle guns, seats.
///                    Without it there are none (the baseline)
///   --leaders        squads of eight with leaders the body appoints by the bots' leadership, and the
///                    leaders' orders, tags and strikes (SandboxLeaders.cs). Without it none (the baseline)
///   --appoint T:best|worst  with --leaders, team T's leaders are its best (or worst) by leadership,
///                    not picked by weighted chance (comparing good and poor leadership)
///   --roster PATH    shared SQLite roster database (the regulars, their skill drift and relationships)
///   --title NAME     title recorded in the Manifest (default: sandbox; e.g. mag)
///   --matches N      number of simulated matches to run against --roster (default: 1)
///   --loadout-demo G custom loadouts only, no match: personas of every archetype shop and build on a
///                    stand-in game server for --matches matches (SandboxLoadouts.cs); G is pool34, class
///                    or pick10
///   --inspect [PORT] watch the match live at http://127.0.0.1:PORT/ (default 24801; brain in this
///                    process only). Pair with --realtime, or the match is over before the page loads
///   --inspect-bind A with --demo, the address the live viewer is served on (default 127.0.0.1; "any" for the network)
///   --preset NAME    how the bots feel to play with (TuningPresets.cs); --tuning's settings win over it
///   --demo [GENRE]   one match to look at, bots only and by the clock, on a map made here: shooter (the default),
///                    racing, moba or platformer (DemoMatch.cs). Takes --seconds, --seed, --agents, --inspect,
///                    --record, --preset and --tuning; ends after its time or on Ctrl+C
/// </summary>
internal static class Program
{
    /// <summary>The special moves in a file: the bare list, or as "moves" with the game's own "gravity_ms2" beside it (as the map tool reads it).</summary>
    private static List<BotBrain.Protocol.MoveVerb> MovesOf(string path)
    {
        using System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        bool wrapped = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        List<BotBrain.Protocol.MoveVerb> list = System.Text.Json.JsonSerializer.Deserialize<List<BotBrain.Protocol.MoveVerb>>(
            wrapped ? doc.RootElement.GetProperty("moves") : doc.RootElement, BotBrain.Protocol.Json.Options)!;
        if (wrapped && doc.RootElement.TryGetProperty("gravity_ms2", out System.Text.Json.JsonElement gravity))
            foreach (BotBrain.Protocol.MoveVerb m in list.Where(m => m.GravityMS2 <= 0))
                m.GravityMS2 = gravity.GetSingle();
        return list;
    }

    private static int Main(string[] args)
    {
        List<BotBrain.Protocol.MoveVerb> moves = [];
        int agents = 255, humans = 1, seconds = 60, mapSize = 512, matches = 1;
        ulong seed = 1;
        bool allFull = false, realtime = false, humansSit = false, leaders = false, extendedVerbs = false, supply = false, spawnChoice = false, traversal = false, foliageArena = false, platformerArena = false, racingArena = false, mobaArena = false, areasUntold = false;
        bool barriers = true;
        int humanTeam = -1;
        SmallMode mode = SmallMode.None;
        float? scoreTarget = null;
        int? inspect = null;
        List<string> appoint = [];
        string title = "sandbox";
        string? loadoutDemo = null, demo = null, preset = null;
        IPAddress inspectBind = IPAddress.Loopback;
        string? course = null, brain = null, exportMap = null, mapFile = null, record = null, objectives = null, gear = null, playAreas = null, vehicles = null, profile = null, tuning = null, roster = null;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--agents": agents = int.Parse(args[++i]); break;
                case "--humans": humans = int.Parse(args[++i]); break;
                case "--seconds": seconds = int.Parse(args[++i]); break;
                case "--map": mapSize = int.Parse(args[++i]); break;
                case "--seed": seed = ulong.Parse(args[++i]); break;
                case "--all-full": allFull = true; break;
                case "--realtime": realtime = true; break;
                case "--brain": brain = args[++i]; break;
                case "--export-map": exportMap = args[++i]; break;
                case "--map-file": mapFile = args[++i]; break;
                case "--record": record = args[++i]; break;
                case "--objectives": objectives = args[++i]; break;
                case "--gear": gear = args[++i]; break;
                case "--play-areas": playAreas = args[++i]; break;
                case "--areas-untold": areasUntold = true; break;
                case "--mode": mode = Enum.Parse<SmallMode>(args[++i], ignoreCase: true); break;
                case "--score-target": scoreTarget = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--supply": supply = true; break;
                case "--spawn-choice": spawnChoice = true; break;
                case "--profile": profile = args[++i]; break;
                case "--vehicles": vehicles = args[++i]; break;
                case "--course": course = args[++i]; break;
                case "--humans-sit": humansSit = true; break;
                case "--leaders": leaders = true; break;
                case "--appoint": appoint.Add(args[++i]); break;
                case "--human-team": humanTeam = int.Parse(args[++i]); break;
                case "--tuning": tuning = args[++i]; break;
                case "--preset":
                    preset = args[++i];
                    if (TuningPresets.Find(preset) is null)
                    {
                        Console.Error.WriteLine($"no preset called {preset} (there are {string.Join(", ", TuningPresets.All.Select(p => p.Name))})");
                        return 2;
                    }
                    break;
                case "--demo":
                    demo = i + 1 < args.Length && !args[i + 1].StartsWith('-') ? args[++i].ToLowerInvariant() : "shooter";
                    if (!DemoOptions.Genres.Contains(demo))
                    {
                        Console.Error.WriteLine($"no demo of {demo} (there are {string.Join(", ", DemoOptions.Genres)})");
                        return 2;
                    }
                    break;
                case "--inspect-bind":
                    string address = args[++i];
                    if (address == "any")
                        inspectBind = IPAddress.Any;
                    else if (!IPAddress.TryParse(address, out inspectBind!))
                    {
                        Console.Error.WriteLine($"not an address: {address}");
                        return 2;
                    }
                    break;
                case "--roster": roster = args[++i]; break;
                case "--title": title = args[++i]; break;
                case "--matches": matches = int.Parse(args[++i]); break;
                case "--verbs": extendedVerbs = true; break;
                case "--traversal": traversal = true; break;
                case "--moves": moves = MovesOf(args[++i]); break;
                case "--no-barriers": barriers = false; break;
                case "--foliage-arena": foliageArena = true; break;
                case "--platformer-arena": platformerArena = true; break;
                case "--moba-arena": mobaArena = true; break;
                case "--racing-arena": racingArena = true; break;
                case "--loadout-demo": loadoutDemo = args[++i]; break;
                case "--inspect":
                    inspect = 24801;
                    if (i + 1 < args.Length && int.TryParse(args[i + 1], out int inspectPort))
                    {
                        inspect = inspectPort;
                        i++;
                    }
                    break;
                default:
                    Console.Error.WriteLine($"unknown option {args[i]}");
                    return 2;
            }
        }
        if (matches < 1)
        {
            Console.Error.WriteLine("--matches must be at least 1");
            return 2;
        }
        if (demo is not null)
            return DemoMatch.Run(new DemoOptions(demo)
            {
                Seconds = Math.Max(1, seconds), Seed = seed, Bots = args.Contains("--agents") ? agents : null, Inspect = inspect, InspectAddress = inspectBind,
                Record = record, Preset = preset, Tuning = tuning,
            });
        if (loadoutDemo is not null)
            return SandboxLoadouts.Demo(loadoutDemo, matches, seed);
        if (mobaArena)
            return MobaArena.Demo(seed, matches, args.Contains("--seconds") ? seconds : 300, record);
        if (racingArena)
            return RacingArena.Demo(args.Contains("--agents") ? agents : 8, seed, matches, args.Contains("--seconds") ? seconds : 300, record);
        if (platformerArena)
            return Platformer25DArena.Demo(args.Contains("--agents") ? agents : 4, seed, matches, args.Contains("--seconds") ? seconds : 90, record);
        if (gear is not null && profile is not null)
        {
            Console.Error.WriteLine("--profile and --gear cannot be used together yet");
            return 2;
        }

        GridMap map = foliageArena
            ? FoliageArena.Build()
            : mapFile is null ? MapGenerator.Generate(seed, mapSize) : GridMap.Deserialize(File.ReadAllBytes(mapFile));
        if (exportMap is not null)
            Console.WriteLine($"map package written to {new DirectoryMapStore(exportMap).Save(map)}");

        Simulation BuildSimulation(ulong matchSeed)
        {
            Simulation sim = new(map, matchSeed)
            {
                Title = title,
                HumansSit = humansSit,
                ExtendedVerbs = extendedVerbs,
                Moves = moves,
                Traversal = traversal,
                SupplyOn = supply,
                SpawnChoiceOn = spawnChoice,
            };
            sim.SetMode(mode, scoreTarget ?? mode switch { SmallMode.Zone => 200, SmallMode.Carry => 5, _ => 75 }, seconds);
            if (objectives is not null)
            {
                sim.Interacts = new InteractObjectives(objectives);
                sim.Waves = sim.Interacts.Waves;
                if (barriers)
                    sim.AddStructureBarriers();
            }
            if (gear is not null)
                sim.Gear = new SandboxGear(gear);
            if (playAreas is not null)
            {
                sim.PlayAreasUntold = areasUntold;
                sim.LoadPlayAreas(playAreas);
            }
            if (profile is not null)
                sim.Profile = new SandboxProfile(profile);
            if (vehicles is not null)
                sim.Vehicles = new SandboxVehicles(vehicles, map, sim.Interacts?.Infos().ToList()) { PlayAreas = sim.PlayAreas };
            if (course is not null)
                sim.SetCourse(course);
            if (sim.Vehicles is { } fleet && sim.Interacts is { } objectivesPlayed)
            {
                // Carried vehicles (the vehicle-stealing mode's transports): shut until hacked, the hack undone when one is lost, retired once brought in.
                objectivesPlayed.CarriedAt = fleet.Carried;
                objectivesPlayed.Delivered = point => fleet.Retire(point, map);
                fleet.Opened = (id, team) => objectivesPlayed.Holds(id, team);
                fleet.Lost = objectivesPlayed.Lose;
            }
            if (leaders)
            {
                sim.Leaders = new SandboxLeaders(matchSeed);
                if (sim.Vehicles is { } squadFleet)
                    squadFleet.SquadOf = p => sim.Leaders.Places.TryGetValue(p.Id, out SandboxLeaders.Place? place) && place.Squad >= 0 ? place.Squad % SandboxLeaders.SquadsPerTeam : -1;
                foreach (string a in appoint)
                {
                    string[] parts = a.Split(':');
                    sim.Leaders.AppointBy[int.Parse(parts[0])] = parts[1];
                }
            }
            int teams = sim.TeamCount;
            if (humanTeam < -1 || humanTeam >= teams)
                throw new ArgumentOutOfRangeException(nameof(humanTeam), $"--human-team takes 0 to {teams - 1}");
            int[] onTeam = new int[teams];
            for (int i = 0; i < humans; i++)
            {
                byte team = (byte)(humanTeam >= 0 ? humanTeam : i % teams);
                onTeam[team]++;
                sim.AddPlayer(PlayerKind.Human, team);
            }
            for (int i = 0; i < agents; i++)
            {
                byte team = humanTeam >= 0 ? (byte)Array.IndexOf(onTeam, onTeam.Min()) : (byte)((i + humans) % teams);
                onTeam[team]++;
                sim.AddPlayer(PlayerKind.Bot, team);
            }
            return sim;
        }

        try
        {
            BuildSimulation(seed);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        string host = "127.0.0.1";
        int port;
        BrainServer? server = null;
        World? closed = null;
        using ManualResetEventSlim done = new(false);
        if (brain is null)
        {
            MemoryMapStore store = new();
            store.Add(map);
            server = new BrainServer(store, new BrainOptions
            {
                ForceFullFidelity = allFull,
                Seed = seed,
                RecordDirectory = record,
                Preset = preset,
                TuningPath = tuning,
                RosterPath = roster,
                InspectPort = inspect,
                License = BotBrain.Core.Licensing.LicenseState.FromSettings(),
                WaitForDriveRoutes = !realtime,
            });
            server.Log += Console.WriteLine;
            server.WorldClosed += world =>
            {
                closed = world;
                done.Set();
            };
            port = server.Start(IPAddress.Loopback, 0);
        }
        else
        {
            string[] parts = brain.Split(':');
            host = parts[0];
            port = int.Parse(parts[1]);
        }

        string matchLabel = matches == 1 ? "" : $", {matches} matches";
        Console.WriteLine($"sandbox: {agents} bots, {humans} stand-in humans, {(mapFile is null ? $"{mapSize} m map" : map.Id)}, {seconds} s{matchLabel}, title '{title}', "
            + (realtime ? "real time" : "lockstep") + (allFull ? ", all at full fidelity" : ""));
        for (int match = 0; match < matches; match++)
        {
            ulong matchSeed = unchecked(seed + (ulong)match * 0x9E3779B97F4A7C15UL);
            Simulation sim = BuildSimulation(matchSeed);
            if (sim.TrappedSpawns > 0)
                Console.WriteLine($"sandbox: {sim.TrappedSpawns} spawn points left out: no floor there, or no way off them on the map");
            done.Reset();
            closed = null;
            RunResult result = new BodyLink(host, port, server is null ? null : server.PartiesFor).Run(sim, seconds * Simulation.TickHz, lockstep: !realtime);
            if (result.Welcome is { } welcome)
            {
                if (!welcome.MapLoaded)
                    Console.WriteLine("the brain has no package for this map, so it drove nothing");
                if (welcome.Rejected.Count > 0)
                    Console.WriteLine("not supported by this brain: " + string.Join(", ", welcome.Rejected));
            }

            if (matches == 1 || match == matches - 1)
            {
                Console.WriteLine();
                if (matches > 1)
                    Console.WriteLine($"[match {match + 1}/{matches}]");
                Console.WriteLine(sim.Summary());
                Console.WriteLine($"  body       {result.SimMsPerTick:F3} ms per tick for the sandbox's own simulation; {result.Ticks} ticks in {result.WallSeconds:F1} s of wall time");
                if (realtime)
                    Console.WriteLine($"  lateness   {result.LateTicks} of {result.Ticks} ticks had a living bot whose controls were more than 4 ticks old"
                        + (result.LateTicks > 0 ? $" (first at tick {result.FirstLateTick}, last at tick {result.LastLateTick})" : ""));
            }
            if (server is not null)
            {
                done.Wait(5000);
                if (matches == 1 || match == matches - 1)
                {
                    Console.WriteLine();
                    Console.WriteLine(closed is null ? "the brain did not report" : closed.Stats.Report(closed.AgentCount, Simulation.TickHz));
                    if (closed is not null)
                        Console.WriteLine(closed.RulerReport);
                }
            }
        }
        if (server is not null)
        {
            if (server.RosterSummary() is { } summary)
                Console.WriteLine($"  roster     {summary.Regulars} regulars, {summary.Relations} relationships carried between matches");
            server.Dispose();
        }
        return 0;
    }
}
