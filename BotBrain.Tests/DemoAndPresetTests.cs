using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using BotBrain.Core;
using BotBrain.Host;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>The presets (<see cref="TuningPresets"/>) and the matches made to be looked at (<see cref="DemoMatch"/>).</summary>
public sealed class DemoAndPresetTests(ITestOutputHelper output)
{
    /// <summary>One match, a brain for each side: what a preset is like to play against is only seen beside somebody who has it not.</summary>
    private static (int[] Kills, int[] Hits, int[] Shots, long Faults) Meet(string one, string other, ulong seed, int seconds, int bots = 24)
    {
        GridMap map = MapGenerator.Generate(seed, 160);
        Simulation sim = new(map, seed);
        for (int i = 0; i < bots; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        // Sides, and so spawns and personas, change places from one seed to the next.
        int first = (int)(seed % 2);
        World[] worlds = [.. Enumerable.Range(0, 2).Select(team => new World(team + 1, sim.BuildManifest(), map,
            new BrainOptions { ForceFullFidelity = true, Seed = seed / 2, WaitForDriveRoutes = true, Tuning = TuningPresets.Load(team == first ? one : other, null) }))];
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            worlds[seat.Team].AddAgent(seat.Slot, seat.Team);
        foreach (World world in worlds)
            world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            foreach (World world in worlds)
            {
                world.OnEvents(events);
                world.Tick(observe, act);
                sim.ApplyAct(act);
            }
        }
        int[] Of(Func<SimPlayer, int> what) => [sim.Players.Where(p => p.Team == first).Sum(what), sim.Players.Where(p => p.Team != first).Sum(what)];
        long faults = worlds.Sum(w => w.Stats.Faults);
        foreach (World world in worlds)
            world.Close();
        return (Of(p => p.Kills), Of(p => p.Hits), Of(p => p.Shots), faults);
    }

    public static TheoryData<string> Names => [.. TuningPresets.All.Select(p => p.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_preset_says_only_what_there_is_and_within_reason(string name)
    {
        JsonSerializerOptions strict = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        Assert.NotNull(JsonSerializer.Deserialize<TuningProfile>(TuningPresets.ToJson(name), strict)); // a misspelt setting would do nothing, and nobody would know

        int changed = Compare(new TuningProfile(), TuningProfile.LoadFromJson(TuningPresets.ToJson(name)), name);
        output.WriteLine($"{name}: {changed} settings");
        Assert.Equal(name == TuningPresets.Default, changed == 0);
    }

    /// <summary>How many settings differ; none may be more than three times what it was, or less than a third, or not a number.</summary>
    private static int Compare(object was, object now, string at)
    {
        int changed = 0;
        foreach (PropertyInfo p in was.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
        {
            string path = $"{at}.{p.Name}";
            object? a = p.GetValue(was), b = p.GetValue(now);
            if (a is float[] before && b is float[] after)
            {
                Assert.Equal(before.Length, after.Length);
                Assert.All(after, w => Assert.InRange(w, 0f, 1f));
                Assert.Equal(before.Sum(), after.Sum(), 0.02f);
                changed += before.SequenceEqual(after) ? 0 : 1;
            }
            else if (a is float or double or int or uint)
            {
                double x = Convert.ToDouble(a), y = Convert.ToDouble(b);
                Assert.True(double.IsFinite(y), path);
                changed += x == y ? 0 : 1;
                if (x > 0)
                    Assert.True(y >= x / 3 && y <= x * 3, $"{path}: {x} became {y}");
                else if (x != y)
                    Assert.True(y is >= 0 and <= 4, $"{path}: {x} became {y}");
            }
            else if (a is bool)
                Assert.True(a.Equals(b), $"{path} is switched over: a preset turns numbers, not parts of the brain, on and off");
            else if (a is not null && b is not null && p.PropertyType.Namespace == typeof(TuningProfile).Namespace)
                changed += Compare(a, b, path);
        }
        return changed;
    }

    [Fact]
    public void The_default_changes_nothing_and_names_are_forgiving()
    {
        string plain = new TuningProfile().ComputeHash();
        Assert.Equal(plain, TuningPresets.Load(null, null).ComputeHash());
        Assert.Equal(plain, TuningPresets.Load("balanced", null).ComputeHash());
        Assert.Equal(TuningPresets.Load("sweaty_ranked", null).ComputeHash(), TuningPresets.Load(" Sweaty_Ranked ", null).ComputeHash());
        Assert.Equal(4, TuningPresets.All.Select(p => TuningPresets.Load(p.Name, null).ComputeHash()).Distinct().Count());
        Assert.Throws<ArgumentException>(() => TuningPresets.ToJson("nightmare"));
    }

    [Fact]
    public void A_file_wins_over_the_preset_and_a_games_own_entry_over_both()
    {
        string file = Path.Combine(Path.GetTempPath(), $"bb-preset-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, """{ "Pace": { "Reaction": 1.1, }, "titles": { "mock": { "pace": { "aim_time": 0.7 } } } } // mine""");
        try
        {
            PaceTuning rookie = TuningPresets.Load("rookie_friendly", null).Pace;
            PaceTuning any = TuningPresets.Load("rookie_friendly", file, "other").Pace, mock = TuningPresets.Load("rookie_friendly", file, "mock").Pace;
            Assert.Equal((1.1f, rookie.AimTime, rookie.ChaseFrom), (any.Reaction, any.AimTime, any.ChaseFrom));
            Assert.Equal((1.1f, 0.7f, rookie.ChaseFrom), (mock.Reaction, mock.AimTime, mock.ChaseFrom));

            // The Host's flags, in either order, down to a match.
            HostOptions host = HostOptions.Parse(["--tuning", file, "--preset", "rookie_friendly"], out string? error)!;
            Assert.Null(error);
            Simulation sim = new(MapGenerator.Generate(3, 64, buildings: false), 3) { Title = "mock" };
            World world = new(1, sim.BuildManifest(), sim.Map, host.Brain);
            Assert.Equal(TuningPresets.Load("rookie_friendly", file, "mock").ComputeHash(), world.TuningHash);
        }
        finally
        {
            File.Delete(file);
        }
        Assert.Null(HostOptions.Parse(["--preset", "nightmare"], out string? wrong));
        Assert.Contains("rookie_friendly", wrong);
    }

    /// <summary>Two sides of the same people in the same matches, one easy and one hard: by what they hit and by who falls.</summary>
    [Fact]
    public void Rookies_are_easier_to_beat_than_the_sweaty()
    {
        var all = new (int[] Kills, int[] Hits, int[] Shots, long Faults)[12];
        Parallel.For(0, all.Length, i => all[i] = Meet("rookie_friendly", "sweaty_ranked", (ulong)i + 2, 90));
        int[] kills = [all.Sum(a => a.Kills[0]), all.Sum(a => a.Kills[1])];
        double[] hit = [.. new[] { 0, 1 }.Select(s => (double)all.Sum(a => a.Hits[s]) / all.Sum(a => a.Shots[s]))];
        output.WriteLine($"rookies {kills[0]} kills, {hit[0]:P1} hit; the sweaty {kills[1]} kills, {hit[1]:P1} hit");
        Assert.Equal(0, all.Sum(a => a.Faults));
        Assert.True(kills[0] < 0.9 * kills[1], "the rookies hold their own");
        Assert.True(kills[0] > 0.3 * kills[1], "the rookies are no opposition at all");
        Assert.True(hit[0] < hit[1], "the rookies shoot as well");
    }

    // ---- The demo

    public static TheoryData<string> Genres => [.. DemoOptions.Genres];

    [Theory]
    [MemberData(nameof(Genres))]
    public void A_demo_of_every_kind_plays_with_every_preset(string genre)
    {
        foreach (TuningPresets.Preset preset in TuningPresets.All)
        {
            StringWriter said = new();
            int code = DemoMatch.Run(new DemoOptions(genre) { Seconds = 12, Preset = preset.Name, Rush = true }, said, TestContext.Current.CancellationToken);
            Assert.True(code == 0, said.ToString());
            Assert.Contains("demo over after 12 s, 0 faults", said.ToString());
        }
    }

    [Theory]
    [MemberData(nameof(Genres))]
    public async Task A_demo_is_seen_live_and_ends_when_told(string genre)
    {
        CancellationToken test = TestContext.Current.CancellationToken;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(test);
        TcpListener free = new(IPAddress.Loopback, 0);
        free.Start();
        int port = ((IPEndPoint)free.LocalEndpoint).Port;
        // Somebody else has the port: it says so instead of playing to nobody.
        StringWriter taken = new();
        Assert.Equal(1, DemoMatch.Run(new DemoOptions(genre) { Inspect = port }, taken, test));
        Assert.Contains($"cannot listen on port {port}", taken.ToString());
        free.Stop();

        StringWriter said = new();
        Task<int> demo = Task.Run(() => DemoMatch.Run(new DemoOptions(genre) { Seconds = 60, Inspect = port }, said, stop.Token), test);
        using HttpClient http = new();
        string worlds = "";
        for (int i = 0; i < 200 && !worlds.Contains("\"map\""); i++)
        {
            try { worlds = await http.GetStringAsync($"http://127.0.0.1:{port}/worlds", test); }
            catch (HttpRequestException) { }
            await Task.Delay(50, test);
        }
        output.WriteLine(worlds);
        Assert.Contains("\"map\"", worlds);
        await stop.CancelAsync();
        Assert.Equal(0, await demo.WaitAsync(TimeSpan.FromSeconds(20), test));
        Assert.StartsWith($"watch it at http://127.0.0.1:{port}/", said.ToString());
        Assert.Contains(", stopped, 0 faults", said.ToString());
    }

    /// <summary>The viewer connects to a match the moment it is listed, and what it is sent first has to be the header and the map.</summary>
    [Fact]
    public void A_match_is_listed_once_there_is_something_to_watch()
    {
        using LiveInspector inspector = new(IPAddress.Loopback, 0);
        using RacingArena arena = new(RacePlan.Oval(), 1);
        BrainOptions options = new();
        inspector.Stream(options, 7, arena.Manifest, "oval");
        Assert.False(options.Live!.CanBeWatched);
        World world = new(7, arena.Manifest, options);
        Assert.True(options.Live.CanBeWatched);
        Assert.Equal([7], inspector.WorldIds);
        world.Close();
        Assert.Empty(inspector.WorldIds);
    }

    [Fact]
    public void A_demo_keeps_to_the_clock_and_can_be_recorded()
    {
        string folder = Directory.CreateTempSubdirectory("bb-demo-").FullName;
        try
        {
            Stopwatch took = Stopwatch.StartNew();
            Assert.Equal(0, DemoMatch.Run(new DemoOptions("shooter") { Seconds = 2, Record = folder }, TextWriter.Null, TestContext.Current.CancellationToken));
            Assert.True(took.Elapsed.TotalSeconds >= 1.9, $"two seconds took {took.Elapsed.TotalSeconds:F1}");
            string file = Assert.Single(Directory.GetFiles(folder, "*.bbrec"));
            using GZipStream zip = new(File.OpenRead(file), CompressionMode.Decompress);
            zip.CopyTo(Stream.Null); // whole
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
