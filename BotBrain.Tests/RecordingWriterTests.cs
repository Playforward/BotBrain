using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>The recording is written beside the match, not by it: a disk that is slow, full or broken costs the recording, never the bots.</summary>
public sealed class RecordingWriterTests
{
    private static readonly GridMap Town = VehicleArenas.Town();

    /// <summary>A disk that takes nothing while it is shut.</summary>
    private sealed class Disk(bool shut) : MemoryStream
    {
        public readonly ManualResetEventSlim Open = new(!shut);
        public readonly ManualResetEventSlim Asked = new(false);
        public string? Broken;

        /// <summary>Both ways of writing to a stream end here, in a class of one's own.</summary>
        public override void Write(byte[] buffer, int offset, int count)
        {
            Asked.Set();
            Open.Wait();
            if (Broken is not null)
                throw new IOException(Broken);
            base.Write(buffer, offset, count);
        }

        /// <summary>The recording's blocks by kind; throws when it ends inside one.</summary>
        public SortedDictionary<byte, int> Blocks()
        {
            byte[] all = Unpacked();
            SortedDictionary<byte, int> kinds = [];
            int at = 12 + BinaryPrimitives.ReadInt32LittleEndian(all.AsSpan(8));
            using JsonDocument header = JsonDocument.Parse(all.AsMemory(12, at - 12));
            JsonElement map = header.RootElement.GetProperty("map");
            at += map.GetProperty("width").GetInt32() * map.GetProperty("height").GetInt32();
            for (; at < all.Length; at += 5 + BinaryPrimitives.ReadInt32LittleEndian(all.AsSpan(at + 1)))
                kinds[all[at]] = kinds.GetValueOrDefault(all[at]) + 1;
            Assert.Equal(all.Length, at);
            return kinds;
        }

        public byte[] Unpacked()
        {
            using GZipStream zip = new(new MemoryStream(ToArray()), CompressionMode.Decompress);
            using MemoryStream all = new();
            zip.CopyTo(all);
            return all.ToArray();
        }
    }

    private static World Play(Disk disk, int seconds, Action<World>? playing = null)
    {
        Simulation sim = new(Town, 7) { HumansSit = true };
        for (int i = 0; i < 8; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        World world = new(1, sim.BuildManifest(), Town, new BrainOptions { Seed = 7, ForceFullFidelity = true, RecordDirectory = Path.GetTempPath(), OpenRecording = _ => disk });
        foreach (SeatInfo seat in sim.BuildSeats().Slots)
            world.AddAgent(seat.Slot, seat.Team);
        world.SetGoals(sim.BuildObjectives());
        ObserveFrame observe = new();
        ActFrame act = new();
        EventBatch events = new();
        for (int t = 0; t < seconds * Simulation.TickHz; t++)
        {
            sim.Step();
            sim.FillObserve(observe);
            sim.FillEvents(events);
            world.OnEvents(events);
            world.Tick(observe, act);
            sim.ApplyAct(act);
        }
        playing?.Invoke(world);
        return world;
    }

    [Fact]
    public async Task A_disk_that_stands_still_holds_up_nobody_and_loses_nothing()
    {
        CancellationToken stop = TestContext.Current.CancellationToken;
        Disk quick = new(shut: false), stuck = new(shut: true);
        await Task.Run(() => Play(quick, 12).Close(), stop);
        Task<World> match = Task.Run(() => Play(stuck, 12), stop);
        bool played = await Task.WhenAny(match, Task.Delay(TimeSpan.FromSeconds(60), stop)) == match;
        bool asked = stuck.Asked.IsSet;
        stuck.Open.Set();
        World world = await match;
        world.Close();
        Assert.True(played, "the match waited for the disk");
        Assert.True(asked, "the disk was never asked for anything: nothing was tried");
        Assert.Null(world.RecordingError);
        Assert.Equal(12 * Simulation.TickHz, stuck.Blocks()[3]); // a frame for every tick
        Assert.Equal(quick.Blocks(), stuck.Blocks()); // not byte for byte: routes found on other threads come a tick sooner or later
    }

    [Fact]
    public async Task A_broken_disk_ends_the_recording_and_not_the_match()
    {
        Disk broken = new(shut: false) { Broken = "no space left" };
        World world = await Task.Run(() => Play(broken, 12), TestContext.Current.CancellationToken);
        world.Close();
        Assert.Equal("no space left", world.RecordingError);
        Assert.Equal(0, world.Stats.Faults);
        Assert.Equal(12 * Simulation.TickHz, world.Stats.Ticks);
    }

    [Fact]
    public async Task When_too_much_waits_the_match_waits_and_all_is_written_in_order()
    {
        CancellationToken stop = TestContext.Current.CancellationToken;
        Disk disk = new(shut: true);
        RecordingWriter writer = new(disk, most: 300_000);
        byte[] all = new byte[2_000_000];
        new Random(5).NextBytes(all);
        Task writing = Task.Run(() =>
        {
            for (int at = 0; at < all.Length; at += 1000)
                writer.Write(all.AsSpan(at, 1000));
        }, stop);
        await Task.Delay(300, stop);
        Assert.False(writing.IsCompleted, "more was kept than it may keep");
        disk.Open.Set();
        await writing;
        writer.Dispose();
        Assert.Null(writer.Error);
        Assert.Equal(all, disk.Unpacked());
    }
}
