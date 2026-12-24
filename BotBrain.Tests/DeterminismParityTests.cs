using System.IO.Compression;
using System.Security.Cryptography;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>
/// The brain rebuilt inside must play the same match, tick for tick. Each of these plays a short match twice and wants the same
/// recording both times, byte for byte: every tick, thought and event. To hold one build against another, run them with the old one with
/// BB_PARITY_WRITE=FOLDER, then with the new one with BB_PARITY=FOLDER;
/// BB_PARITY_KEEP=FOLDER keeps the recordings, to find where two part.
/// </summary>
public sealed class DeterminismParityTests
{
    private const float Seconds = 40;

    [Theory]
    [InlineData("race")]
    [InlineData("cars")]
    [InlineData("boats")]
    [InlineData("gunships")]
    [InlineData("fighters")]
    [InlineData("foliage")]
    [InlineData("zones")]
    [InlineData("kills")]
    public void A_match_is_the_same_match_again(string name)
    {
        // The level as it was saved: making one of these twice does not give the same floor polygons, and no two matches may share one,
        // since what drivers run into is marked on it.
        string? before = Environment.GetEnvironmentVariable("BB_PARITY"), write = Environment.GetEnvironmentVariable("BB_PARITY_WRITE");
        byte[] level = before is { Length: > 0 } ? File.ReadAllBytes(Path.Combine(before, name + ".bbmap")) : Level(name).Serialize();
        string played = Play(name, level);
        Assert.Equal(played, Play(name, level));
        if (before is { Length: > 0 })
            Assert.Equal(File.ReadAllText(Path.Combine(before, name + ".txt")), played);
        if (write is not { Length: > 0 })
            return;
        Directory.CreateDirectory(write);
        File.WriteAllBytes(Path.Combine(write, name + ".bbmap"), level);
        File.WriteAllText(Path.Combine(write, name + ".txt"), played);
    }

    private static GridMap Level(string name) => name switch
    {
        "race" => VehicleArenas.Track(),
        "boats" => VehicleArenas.Lake(),
        "cars" or "gunships" or "fighters" => VehicleArenas.Town(),
        "foliage" => FoliageArena.Build(),
        _ => MapGenerator.Generate(5, 160),
    };

    private static string Play(string name, byte[] level)
    {
        GridMap map = GridMap.Deserialize(level);
        (string? vehicles, int bots) = name switch
        {
            "race" => (VehicleArenas.Grid(8), 8),
            "cars" => (VehicleArenas.Rows(1, 4, 60, 640, 350, 14), 8),
            "boats" => (VehicleArenas.Rows(2, 3, 80, 320, 200, 16), 6),
            "gunships" => (VehicleArenas.Rows(3, 3, 40, 660, 350, 40), 6),
            "fighters" => (VehicleArenas.Rows(4, 3, 40, 660, 350, 40), 6),
            "foliage" => (null, 24),
            _ => ((string?)null, 16),
        };
        Simulation sim = new(map, 91) { HumansSit = vehicles is not null, ExtendedVerbs = vehicles is null };
        sim.SetMode(name == "kills" ? SmallMode.Race : SmallMode.Zone, name == "kills" ? 75 : 200, (int)Seconds);
        string folder = Directory.CreateTempSubdirectory("bb-parity-").FullName;
        try
        {
            if (vehicles is not null)
            {
                string fleet = Path.Combine(folder, "vehicles.json");
                File.WriteAllText(fleet, VehicleArenas.File(vehicles));
                sim.Vehicles = new SandboxVehicles(fleet, map);
            }
            if (name == "race")
                sim.SetCourse(VehicleArenas.Course(3));
            for (int i = 0; i < bots; i++)
                sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
            World world = new(1, sim.BuildManifest(), map, new BrainOptions { Seed = 1, ForceFullFidelity = name != "zones", WaitForDriveRoutes = true, RecordDirectory = folder });
            foreach (SeatInfo seat in sim.BuildSeats().Slots)
                world.AddAgent(seat.Slot, seat.Team);
            world.SetGoals(sim.BuildObjectives());
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            for (int t = 0; t < Seconds * Simulation.TickHz; t++)
            {
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                world.OnEvents(events);
                world.Tick(observe, act);
                sim.ApplyAct(act);
            }
            world.Close();
            Assert.Equal(0, world.Stats.Faults);
            string file = Directory.GetFiles(folder, "*.bbrec").Single();
            if (Environment.GetEnvironmentVariable("BB_PARITY_KEEP") is { Length: > 0 } keep)
                File.Copy(file, Path.Combine(Directory.CreateDirectory(keep).FullName, $"{name}-{Guid.NewGuid():N}.bbrec"));
            using GZipStream recording = new(File.OpenRead(file), CompressionMode.Decompress);
            using MemoryStream all = new();
            recording.CopyTo(all);
            byte[] bytes = all.ToArray();
            int blocks = 12 + BitConverter.ToInt32(bytes, 8); // past the header, which says when it was recorded
            Assert.True(bytes.Length - blocks > 100_000, $"only {bytes.Length - blocks} bytes recorded");
            return Convert.ToHexString(SHA256.HashData(bytes.AsSpan(blocks)));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
