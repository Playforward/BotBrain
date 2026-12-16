using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Host;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// FUTURE-FEATURES item 8 (2026-12-14): the Host's bind address, a shutdown
/// that closes every world in order, and a body's link that comes back
/// after the brain restarts.
/// </summary>
public sealed class HostHardeningTests
{
    private static GridMap Arena()
    {
        byte[] blocked = new byte[64 * 64];
        for (int i = 0; i < 64; i++)
            blocked[i] = blocked[63 * 64 + i] = blocked[i * 64] = blocked[i * 64 + 63] = 1;
        return new GridMap("host-hardening", 64, 64, 1f, blocked,
        [
            new(MapPointKind.Spawn, 0, 0, new Vector2(12, 32), 2),
            new(MapPointKind.Spawn, 1, 0, new Vector2(52, 32), 2),
        ]);
    }

    private static string TempDir() => Directory.CreateTempSubdirectory("botbrain-host-").FullName;

    [Fact]
    public void Host_options_take_a_bind_address_and_refuse_bad_values()
    {
        HostOptions plain = HostOptions.Parse([], out string? error)!;
        Assert.Null(error);
        Assert.Equal(IPAddress.Loopback, plain.Bind);
        Assert.Equal(24800, plain.Port);
        Assert.Equal(TimeSpan.FromSeconds(10), plain.ShutdownWait);

        Assert.Equal(IPAddress.Any, HostOptions.Parse(["--bind", "any"], out _)!.Bind);
        Assert.Equal(IPAddress.Any, HostOptions.Parse(["--bind", "*"], out _)!.Bind);
        Assert.Equal(IPAddress.IPv6Any, HostOptions.Parse(["--bind", "any6"], out _)!.Bind);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), HostOptions.Parse(["--bind", "192.168.1.20"], out _)!.Bind);
        Assert.Equal(IPAddress.Loopback, HostOptions.Parse(["--bind", "localhost"], out _)!.Bind);

        HostOptions full = HostOptions.Parse(["--bind", "0.0.0.0", "--port", "0", "--inspect", "--roster", "r.db", "--shutdown-wait", "3", "--seed", "7"], out error)!;
        Assert.Null(error);
        Assert.Equal(0, full.Port);
        Assert.Equal(24801, full.Brain.InspectPort);
        Assert.Equal("r.db", full.Brain.RosterPath);
        Assert.Equal(TimeSpan.FromSeconds(3), full.ShutdownWait);
        Assert.Equal(7UL, full.Brain.Seed);
        Assert.Equal(25000, HostOptions.Parse(["--inspect", "25000"], out _)!.Brain.InspectPort);

        Assert.Null(HostOptions.Parse(["--bind", "not-an-address"], out error));
        Assert.Contains("not an address", error);
        Assert.Null(HostOptions.Parse(["--port", "70000"], out error));
        Assert.Contains("out of range", error);
        Assert.Null(HostOptions.Parse(["--bind"], out error));
        Assert.Contains("needs a value", error);
        Assert.Null(HostOptions.Parse(["--frobnicate"], out error));
        Assert.Contains("unknown option", error);
        Assert.True(HostOptions.IsLoopback(IPAddress.Loopback));
        Assert.False(HostOptions.IsLoopback(IPAddress.Any));
    }

    [Fact]
    public void A_brain_bound_to_any_address_takes_bodies_on_loopback()
    {
        MemoryMapStore maps = new();
        maps.Add(Arena());
        using BrainServer server = new(maps, new BrainOptions { Seed = 3 });
        int port = server.Start(IPAddress.Any, 0);
        using AttachClient body = new();
        Welcome welcome = body.Connect("127.0.0.1", port, new Simulation(Arena(), 3).BuildManifest());
        Assert.True(welcome.MapLoaded);
    }

    [Fact]
    public async Task Shutdown_closes_open_worlds_with_recording_roster_and_sessions_written()
    {
        string dir = TempDir();
        string dbPath = Path.Combine(dir, "roster.db");
        string recordDir = Path.Combine(dir, "rec");
        GridMap map = Arena();
        MemoryMapStore maps = new();
        maps.Add(map);
        BrainServer server = new(maps, new BrainOptions
        {
            ForceFullFidelity = true,
            Seed = 41,
            RecordDirectory = recordDir,
            RosterPath = dbPath,
            RosterSize = 32,
            RosterSeed = 41,
        });
        string? recording = null;
        List<string> accounts = [];
        using ManualResetEventSlim worldOpen = new(false);
        using ManualResetEventSlim closed = new(false);
        long openedUtc = 0;
        server.Log += line =>
        {
            if (line.StartsWith("world 1:", StringComparison.Ordinal) && !worldOpen.IsSet)
            {
                openedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                worldOpen.Set();
            }
        };
        server.WorldClosed += world =>
        {
            recording = world.RecordingPath;
            accounts.AddRange(world.ActiveAccounts);
            closed.Set();
        };
        int port = server.Start(IPAddress.Loopback, 0);

        // A body mid-match: it would play 100 000 ticks if the brain did not go away.
        Simulation sim = new(map, 41) { Title = "hosttest" };
        for (int b = 0; b < 6; b++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(b % 2));
        Task body = Task.Run(() =>
        {
            try { new BodyLink("127.0.0.1", port).Run(sim, ticks: 100_000, lockstep: true); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException) { } // the brain went mid-tick
        }, TestContext.Current.CancellationToken);
        Assert.True(worldOpen.Wait(10_000, TestContext.Current.CancellationToken), "the world never opened");
        Thread.Sleep(1500); // some ticks into the match
        Assert.Equal(1, server.OpenLinks);

        Assert.True(server.Shutdown(TimeSpan.FromSeconds(10)), "a world did not close in time");
        Assert.True(closed.IsSet);
        Assert.Equal(0, server.OpenLinks);
        Assert.True(await Task.WhenAny(body, Task.Delay(10_000, TestContext.Current.CancellationToken)) == body, "the body did not hear the brain go");
        Assert.True(server.Shutdown(TimeSpan.FromSeconds(1)), "a second shutdown is a no-op");
        server.Dispose();

        // The recording is closed: the whole gzip stream reads to its end.
        Assert.NotNull(recording);
        Assert.True(File.Exists(recording));
        using (GZipStream gz = new(File.OpenRead(recording!), CompressionMode.Decompress))
        {
            long bytes = 0;
            byte[] buffer = new byte[64 * 1024];
            for (int n; (n = gz.Read(buffer)) > 0;)
                bytes += n;
            Assert.True(bytes > 1000, $"recording holds only {bytes} bytes");
        }

        // The roster has the match: every seated regular was written at the close, at least
        // a second after the world opened (the match ran 1.5 s), so after the roster was made.
        Assert.NotEmpty(accounts);
        using (RosterStore verify = new(dbPath, poolSize: 32, seed: 41))
            Assert.All(accounts, acc => Assert.True(verify.FindByAccount(acc)!.LastSeenUtc >= openedUtc + 1, $"{acc} was not written at the close"));

        // Each account's night moved on one match (SessionDirector.EndMatch).
        SessionTuning t = new TuningProfile().Individuality.Session;
        Assert.All(accounts, acc => Assert.Equal(1, server.Sessions.Join(acc, Persona.Generate(1), 1, t).MatchesPlayed));
        try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Reconnect_policy_backs_off_to_a_ceiling_with_bounded_jitter()
    {
        ReconnectPolicy p = new() { InitialDelayMs = 500, MaxDelayMs = 4000, Multiplier = 2, Jitter = 0.2 };
        Assert.Equal([500, 1000, 2000, 4000, 4000], Enumerable.Range(1, 5).Select(p.BaseDelayMs));
        Assert.Equal(400, p.DelayMs(1, 0.0));
        Assert.Equal(600, p.DelayMs(1, 1.0));
        Assert.Equal(4000, new ReconnectPolicy { InitialDelayMs = 4000, Jitter = 0 }.DelayMs(1, 0.9));
    }

    [Fact]
    public void AttachClient_gets_its_link_back_after_the_brain_restarts_on_the_same_port()
    {
        GridMap map = Arena();
        MemoryMapStore maps = new();
        maps.Add(map);
        Simulation sim = new(map, 5);
        BrainServer first = new(maps, new BrainOptions { Seed = 5 });
        int port = first.Start(IPAddress.Loopback, 0);

        using AttachClient body = new()
        {
            Reconnect = new ReconnectPolicy { InitialDelayMs = 50, MaxDelayMs = 200, HandshakeTimeoutMs = 2000 },
        };
        using ManualResetEventSlim lost = new(false);
        using ManualResetEventSlim back = new(false);
        using ManualResetEventSlim triedAndFailed = new(false);
        Welcome? again = null;
        body.Disconnected += _ => lost.Set();
        body.ReconnectFailed += (_, _) => triedAndFailed.Set();
        body.Reconnected += welcome =>
        {
            again = welcome;
            // A new world with no seats: the body offers them again, as on a first connect.
            body.SendSeats(new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }, new SeatInfo { Slot = 1, Team = 1 }] });
            back.Set();
        };

        Assert.True(body.Connect("127.0.0.1", port, sim.BuildManifest()).MapLoaded);
        body.SendSeats(new SeatsMessage { Slots = [new SeatInfo { Slot = 0, Team = 0 }, new SeatInfo { Slot = 1, Team = 1 }] });
        Assert.True(body.WaitForSeats(2, 5000));

        Assert.True(first.Shutdown(TimeSpan.FromSeconds(5)));
        Assert.True(lost.Wait(5000, TestContext.Current.CancellationToken), "the body did not see the brain go");
        Assert.False(body.Connected);
        // Tries fail while no brain listens (waited for, not timed: a loaded machine is slow).
        Assert.True(triedAndFailed.Wait(5000, TestContext.Current.CancellationToken), "expected a failed try while the brain was down");
        Assert.True(body.Reconnecting);

        using BrainServer second = new(maps, new BrainOptions { Seed = 6 });
        Assert.Equal(port, second.Start(IPAddress.Loopback, port));
        Assert.True(back.Wait(5000, TestContext.Current.CancellationToken), "the link did not come back");
        Assert.NotNull(again);
        Assert.True(again!.MapLoaded);
        Assert.True(body.WaitForSeats(2, 5000), "the new world did not seat the offered slots");
        Assert.True(body.Connected);
        Assert.False(body.Reconnecting);
        Assert.Equal(1, body.Reconnects);
    }

    [Fact]
    public void AttachClient_gives_up_after_its_tries_and_never_retries_a_close_it_asked_for()
    {
        GridMap map = Arena();
        MemoryMapStore maps = new();
        maps.Add(map);
        BrainServer brain = new(maps, new BrainOptions { Seed = 9 });
        int port = brain.Start(IPAddress.Loopback, 0);

        // Gives up: the brain stays down.
        using (AttachClient body = new() { Reconnect = new ReconnectPolicy { InitialDelayMs = 20, MaxDelayMs = 40, MaxAttempts = 2, HandshakeTimeoutMs = 500 } })
        {
            using ManualResetEventSlim gaveUp = new(false);
            int failures = 0;
            body.ReconnectFailed += (_, _) => Interlocked.Increment(ref failures);
            body.ReconnectGaveUp += gaveUp.Set;
            body.Connect("127.0.0.1", port, new Simulation(map, 9).BuildManifest());
            brain.Shutdown(TimeSpan.FromSeconds(5));
            Assert.True(gaveUp.Wait(5000, TestContext.Current.CancellationToken), "never gave up");
            Assert.Equal(2, Volatile.Read(ref failures));
            Assert.False(body.Reconnecting);
        }

        // The body's own BYE ends the link for good.
        using BrainServer again = new(maps, new BrainOptions { Seed = 10 });
        int port2 = again.Start(IPAddress.Loopback, 0);
        using AttachClient leaver = new() { Reconnect = new ReconnectPolicy { InitialDelayMs = 20 } };
        using ManualResetEventSlim gone = new(false);
        leaver.Disconnected += _ => gone.Set();
        leaver.Connect("127.0.0.1", port2, new Simulation(map, 10).BuildManifest());
        leaver.SendBye();
        Assert.True(gone.Wait(5000, TestContext.Current.CancellationToken));
        Thread.Sleep(150);
        Assert.False(leaver.Reconnecting);
        Assert.Equal(0, leaver.Reconnects);
    }
}
