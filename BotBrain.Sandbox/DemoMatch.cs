using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

/// <summary>What <c>--demo</c> was asked for.</summary>
internal sealed record DemoOptions(string Genre)
{
    public static readonly string[] Genres = ["shooter", "racing", "moba", "platformer"];

    public int Seconds { get; init; } = 60;
    public ulong Seed { get; init; } = 1;
    /// <summary>How many play; null for what suits the genre. The lanes always have five a side.</summary>
    public int? Bots { get; init; }
    public int? Inspect { get; init; }
    public IPAddress InspectAddress { get; init; } = IPAddress.Loopback;
    public string? Record { get; init; }
    public string? Preset { get; init; }
    public string? Tuning { get; init; }
    /// <summary>As fast as it goes instead of by the clock, for tests.</summary>
    public bool Rush { get; init; }
}

/// <summary>
/// One match to look at, with nothing to set up (<c>--demo</c>): bots only, a map or a track made here, played by the clock and streamed to the
/// live viewer. It ends after its time, or at once on SIGINT or SIGTERM, with the match closed and its recording whole.
/// </summary>
internal static class DemoMatch
{
    public static int Run(DemoOptions options)
    {
        using CancellationTokenSource stop = new();
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true; // the match closes first
            stop.Cancel();
        }
        using PosixSignalRegistration onInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using PosixSignalRegistration onTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        return Run(options, Console.Out, stop.Token);
    }

    public static int Run(DemoOptions options, TextWriter say, CancellationToken stop)
    {
        using LiveInspector? inspector = options.Inspect is { } port ? new LiveInspector(options.InspectAddress, port) { License = BotBrain.Core.Licensing.LicenseState.FromSettings() } : null;
        try
        {
            if (inspector?.Start() is { } bound)
                say.WriteLine($"watch it at http://{(options.InspectAddress.Equals(IPAddress.Any) ? "127.0.0.1" : options.InspectAddress)}:{bound}/");
        }
        catch (System.Net.Sockets.SocketException e)
        {
            say.WriteLine($"cannot listen on port {options.Inspect}: {e.Message}");
            return 1;
        }
        say.WriteLine($"demo: {options.Genre}, {options.Seconds} s{(options.Preset is null ? "" : $", {TuningPresets.Find(options.Preset)!.Label}")}");
        say.Flush();

        Clock clock = new(options, stop);
        int matches = 0;
        long faults = 0;
        // Whatever is won before the time is up is followed by another one.
        for (; clock.Running && (matches == 0 || clock.LeftS > 5); matches++)
        {
            ulong seed = options.Seed + (ulong)matches;
            (string summary, World[] worlds) = options.Genre switch
            {
                "shooter" => Shooter(options, seed, inspector, clock),
                "racing" => Racing(options, seed, inspector, clock),
                "moba" => Moba(options, seed, inspector, clock),
                "platformer" => Platformer(options, seed, inspector, clock),
                _ => throw new ArgumentException($"no demo of {options.Genre}"),
            };
            say.WriteLine(summary.TrimEnd());
            foreach (World world in worlds)
            {
                faults += world.Stats.Faults;
                if (world.LastFault is { } fault)
                    say.WriteLine("  FAULT " + fault);
                if (world.RecordingPath is { } path)
                    say.WriteLine("  recorded to " + path);
            }
        }
        say.WriteLine($"demo over after {clock.PlayedS:F0} s{(stop.IsCancellationRequested ? ", stopped" : "")}, {faults} faults");
        return faults == 0 ? 0 : 1;
    }

    private static TuningProfile TuningOf(DemoOptions options, string title) => TuningPresets.Load(options.Preset, options.Tuning, title);

    private static (string, World[]) Racing(DemoOptions options, ulong seed, LiveInspector? inspector, Clock clock)
    {
        RacePlan plan = RacePlan.Circuit(laps: Math.Max(2, options.Seconds / 25 + 1)); // about 40 s a lap: nobody is done before the time is up
        plan.Cars = Math.Clamp(options.Bots ?? 8, 2, 24);
        using RacingArena arena = new(plan, seed, options.Record, tuning: TuningOf(options, "racing-arena"), inspector: inspector);
        while (clock.Next(RacingArena.Hz) && !arena.AllThere)
            arena.Step((seen, act) => arena.World.Tick(seen, act));
        return (arena.Summary(), [arena.World]);
    }

    private static (string, World[]) Moba(DemoOptions options, ulong seed, LiveInspector? inspector, Clock clock)
    {
        using MobaArena arena = new(MobaPlan.Full(), seed, options.Record, tuning: TuningOf(options, "moba-arena"), inspector: inspector);
        while (clock.Next(MobaArena.Hz) && arena.Winner < 0)
            arena.Step();
        return (arena.Summary(), [.. arena.Worlds.OfType<World>()]);
    }

    private static (string, World[]) Platformer(DemoOptions options, ulong seed, LiveInspector? inspector, Clock clock)
    {
        using Platformer25DArena arena = new(CoursePlan.Full(), Math.Clamp(options.Bots ?? 4, 2, 8), seed, options.Record, tuning: TuningOf(options, "platformer-arena"), inspector: inspector);
        while (clock.Next(Platformer25DArena.Hz) && !arena.AllThere)
            arena.Step((seen, act) => arena.World.Tick(seen, act));
        return (arena.Summary(), [arena.World]);
    }

    /// <summary>In this process as the others are, not over a link: the same frames, with nothing to connect.</summary>
    private static (string, World[]) Shooter(DemoOptions options, ulong seed, LiveInspector? inspector, Clock clock)
    {
        GridMap map = MapGenerator.Generate(seed, 160); // small enough that they meet within seconds
        Simulation sim = new(map, seed);
        int bots = Math.Clamp(options.Bots ?? 24, 2, 64);
        for (int i = 0; i < bots; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % sim.TeamCount));
        Manifest manifest = sim.BuildManifest();
        BrainOptions brain = new()
        {
            Seed = seed, ForceFullFidelity = true, RecordDirectory = options.Record, Tuning = TuningOf(options, manifest.Title), WaitForDriveRoutes = options.Rush,
        };
        inspector?.Stream(brain, 1, manifest, map.Id);
        World world = new(1, manifest, map, brain);
        try
        {
            Play(sim, world, clock);
        }
        finally
        {
            world.Close();
        }
        return (sim.Summary(), [world]);
    }

    private static void Play(Simulation sim, World world, Clock clock)
    {
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            sim.SetName(seat.Slot, world.AddAgent(seat.Slot, seat.Team).Name);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        while (clock.Next(Simulation.TickHz) && !sim.Over)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
    }

    /// <summary>The time a demo has, over all its matches, and the pace it is played at.</summary>
    private sealed class Clock(DemoOptions options, CancellationToken stop)
    {
        private readonly Stopwatch _wall = Stopwatch.StartNew();
        private double _behindS;

        public double PlayedS { get; private set; }
        public double LeftS => options.Seconds - PlayedS;
        public bool Running => LeftS > 1e-6 && !stop.IsCancellationRequested;

        /// <summary>Waits until the next tick is due. False when the time is up or somebody has asked it to stop.</summary>
        public bool Next(int hz)
        {
            if (!Running)
                return false;
            PlayedS += 1.0 / hz;
            if (options.Rush)
                return true;
            double wait = PlayedS + _behindS - _wall.Elapsed.TotalSeconds;
            if (wait > 0)
                stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(wait));
            else if (wait < -0.5)
                _behindS -= wait; // a slow machine plays slower; it does not race to catch up
            return !stop.IsCancellationRequested;
        }
    }
}
