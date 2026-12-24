using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Sandbox;

namespace BotBrain.Tests;

/// <summary>The live inspector: watching a match in the viewer while it is played (LiveInspector.cs).</summary>
public class LiveInspectorTests
{
    private static Simulation Match(ulong seed, int bots)
    {
        Simulation sim = new(MapGenerator.Generate(seed, 128), seed);
        for (int i = 0; i < bots; i++)
            sim.AddPlayer(PlayerKind.Bot, (byte)(i % 2));
        return sim;
    }

    /// <summary>Walks a recording's bytes (uncompressed): its header, then each block's kind and payload.</summary>
    private static (JsonElement Header, List<(byte Kind, byte[] Payload)> Blocks) Read(byte[] bytes)
    {
        Assert.Equal(0x43524242u, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(8));
        JsonElement header = JsonDocument.Parse(bytes.AsMemory(12, length)).RootElement;
        JsonElement map = header.GetProperty("map");
        int o = 12 + length + map.GetProperty("width").GetInt32() * map.GetProperty("height").GetInt32();
        List<(byte, byte[])> blocks = [];
        while (o + 5 <= bytes.Length)
        {
            int n = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(o + 1));
            if (o + 5 + n > bytes.Length)
                break;
            blocks.Add((bytes[o], bytes.AsSpan(o + 5, n).ToArray()));
            o += 5 + n;
        }
        return (header, blocks);
    }

    [Fact]
    public async Task A_match_can_be_watched_live_from_partway_through_with_what_each_bot_is_thinking()
    {
        CancellationToken cancel = TestContext.Current.CancellationToken;
        Simulation sim = Match(4, 8);
        MemoryMapStore store = new();
        store.Add(sim.Map);
        string folder = Path.Combine(Path.GetTempPath(), "bb-live-" + Guid.NewGuid().ToString("N"));
        using BrainServer server = new(store, new BrainOptions { ForceFullFidelity = true, InspectPort = 0, RecordDirectory = folder });
        using ManualResetEventSlim closed = new(false);
        World? world = null;
        server.WorldClosed += w =>
        {
            world = w;
            closed.Set();
        };
        int port = server.Start(IPAddress.Loopback, 0);
        Assert.NotNull(server.InspectPort);
        string inspector = $"http://127.0.0.1:{server.InspectPort}/";
        using HttpClient http = new();

        // The viewer itself is served at the root.
        string page = await http.GetStringAsync(inspector, cancel);
        Assert.Contains("BotBrain replay", page);
        Assert.Contains("connectLive", page);

        // A match in real time, six seconds long.
        Task<RunResult> run = Task.Run(() => new BodyLink("127.0.0.1", port).Run(sim, 6 * Simulation.TickHz, lockstep: false), cancel);
        int worldId = -1;
        for (int i = 0; i < 100 && worldId < 0; i++)
        {
            using JsonDocument worlds = JsonDocument.Parse(await http.GetStringAsync(inspector + "worlds", cancel));
            Assert.Equal(1, worlds.RootElement.GetProperty("inspector").GetInt32());
            foreach (JsonElement w in worlds.RootElement.GetProperty("worlds").EnumerateArray())
                worldId = w.GetProperty("id").GetInt32();
            if (worldId < 0)
                await Task.Delay(50, cancel);
        }
        Assert.True(worldId > 0, "the match never showed in /worlds");
        await Task.Delay(1000, cancel); // join partway through

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{server.InspectPort}/live?world={worldId}"), cancel);
        using MemoryStream got = new();
        byte[] buffer = new byte[64 * 1024];
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, cancel);
            got.Write(buffer, 0, result.Count);
        }
        while (result.MessageType != WebSocketMessageType.Close);
        Assert.Equal("match ended", result.CloseStatusDescription);
        RunResult body = await run;
        Assert.True(closed.Wait(5000, cancel));

        // What the viewer got reads as a recording: the start, the agents (sent before it joined), frames, thoughts.
        (JsonElement header, List<(byte Kind, byte[] Payload)> blocks) = Read(got.ToArray());
        Assert.Equal(worldId, header.GetProperty("world_id").GetInt32());
        Assert.Equal(8, blocks.Count(b => b.Kind == 1));
        List<uint> frameTicks = blocks.Where(b => b.Kind == 3).Select(b => BinaryPrimitives.ReadUInt32LittleEndian(b.Payload)).ToList();
        Assert.True(frameTicks.Count > 100, $"only {frameTicks.Count} frames");

        List<JsonElement> thoughts = blocks.Where(b => b.Kind == 15).Select(b => JsonDocument.Parse(b.Payload).RootElement).ToList();
        Assert.True(thoughts.Count >= 4, $"only {thoughts.Count} thought blocks");
        JsonElement bot = thoughts[^1].GetProperty("agents").EnumerateArray().First();
        Assert.False(string.IsNullOrEmpty(bot.GetProperty("goal").GetString()));
        Assert.False(string.IsNullOrEmpty(bot.GetProperty("why").GetString()));
        Assert.True(bot.TryGetProperty("tracks", out _));
        Assert.True(bot.TryGetProperty("path", out _));
        Assert.True(thoughts.Any(t => t.GetProperty("agents").EnumerateArray().Any(a => a.GetProperty("scores").ValueKind == JsonValueKind.Object)),
            "no bot ever showed its options' scores");
        // Tonight's condition and this match's agenda (the individuality layers), on every bot.
        foreach (JsonElement a in thoughts[^1].GetProperty("agents").EnumerateArray())
        {
            Assert.True(Enum.TryParse(a.GetProperty("session").GetString(), out SessionCondition _), $"thought without a session: {a}");
            Assert.True(Enum.TryParse(a.GetProperty("agenda").GetString(), out MatchAgenda _), $"thought without an agenda: {a}");
        }

        // The file is the same match, thoughts and all (twice a second from the start, since it records
        // from the first tick), and the match is gone from /worlds once ended.
        byte[] file;
        using (GZipStream gzip = new(File.OpenRead(world!.RecordingPath!), CompressionMode.Decompress))
        using (MemoryStream copy = new())
        {
            gzip.CopyTo(copy);
            file = copy.ToArray();
        }
        List<(byte Kind, byte[] Payload)> recorded = Read(file).Blocks;
        List<uint> fileThoughts = recorded.Where(b => b.Kind == 15).Select(b => JsonDocument.Parse(b.Payload).RootElement.GetProperty("tick").GetUInt32()).ToList();
        JsonElement fileBot = JsonDocument.Parse(recorded.Last(b => b.Kind == 15).Payload).RootElement.GetProperty("agents").EnumerateArray().First();
        Assert.False(string.IsNullOrEmpty(fileBot.GetProperty("session").GetString()));
        Assert.False(string.IsNullOrEmpty(fileBot.GetProperty("agenda").GetString()));
        Assert.Contains(recorded, b => b.Kind == 16); // the individuality events block (MindSystem.Session.cs)
        Assert.True(fileThoughts.Count >= 10, $"only {fileThoughts.Count} thought blocks in the file");
        Assert.Subset(fileThoughts.ToHashSet(), thoughts.Select(t => t.GetProperty("tick").GetUInt32()).ToHashSet());
        // The whole match is inside the window, so the late viewer has every frame the file has.
        Assert.Equal(recorded.Where(b => b.Kind == 3).Select(b => BinaryPrimitives.ReadUInt32LittleEndian(b.Payload)), frameTicks);
        Assert.True(body.Ticks > 0);
        using JsonDocument after = JsonDocument.Parse(await http.GetStringAsync(inspector + "worlds", cancel));
        Assert.Equal(0, after.RootElement.GetProperty("worlds").GetArrayLength());
        Directory.Delete(folder, true);
    }

    private static byte[] Frame(uint tick, double seconds)
    {
        byte[] b = new byte[5 + 14];
        b[0] = 3;
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(1), 14);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(5), tick);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(9), (uint)(seconds * 1000));
        return b;
    }

    private static byte[] Events(uint tick, params byte[] kinds)
    {
        byte[] b = new byte[11 + kinds.Length * 29];
        b[0] = 4;
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(1), b.Length - 5);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(5), tick);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(9), (ushort)kinds.Length);
        for (int i = 0; i < kinds.Length; i++)
            b[11 + i * 29] = kinds[i];
        return b;
    }

    [Fact]
    public void A_late_viewer_gets_the_last_window_of_frames_and_every_objective_change_from_before_it()
    {
        using LiveInspector inspector = new(IPAddress.Loopback, 0, windowSeconds: 30);
        LiveFeed feed = inspector.Open(1, "t", "b", "m");
        byte[] preamble = Encoding.ASCII.GetBytes("START");
        feed.SetPreamble(preamble);
        byte[] agent = [1, 2, 0, 0, 0, (byte)'{', (byte)'}'];
        feed.Append(agent);
        for (uint tick = 1; tick <= 100; tick++)
        {
            feed.Append(Frame(tick, tick)); // a frame a second, for 100 s
            if (tick == 10)
                feed.Append(Events(tick, 3, 5, 2)); // a shot, an objective changing hands, a death
        }

        LiveViewer viewer = new();
        Assert.True(feed.Attach(viewer));
        Assert.True(viewer.Queue.Reader.TryRead(out byte[]? start));
        Assert.True(start.AsSpan().StartsWith(preamble));
        List<(byte Kind, byte[] Block)> blocks = [];
        for (int o = preamble.Length; o < start.Length;)
        {
            int n = BinaryPrimitives.ReadInt32LittleEndian(start.AsSpan(o + 1));
            blocks.Add((start[o], start.AsSpan(o, 5 + n).ToArray()));
            o += 5 + n;
        }
        Assert.Equal(1, blocks.Count(b => b.Kind == 1));
        List<uint> frames = blocks.Where(b => b.Kind == 3).Select(b => BinaryPrimitives.ReadUInt32LittleEndian(b.Block.AsSpan(5))).ToList();
        Assert.Equal(70u, frames[0]); // 100 s minus the 30 s window
        Assert.Equal(100u, frames[^1]);
        // Only the objective event outlives the window: the shot and the death went with their frame.
        byte[] kept = Assert.Single(blocks, b => b.Kind == 4).Block;
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(kept.AsSpan(9)));
        Assert.Equal(5, kept[11]);
        Assert.Equal(10u, BinaryPrimitives.ReadUInt32LittleEndian(kept.AsSpan(5)));

        // From then on it gets each block as written; when the match ends its queue completes.
        feed.Append(Frame(101, 101));
        Assert.True(viewer.Queue.Reader.TryRead(out byte[]? next));
        Assert.Equal(101u, BinaryPrimitives.ReadUInt32LittleEndian(next.AsSpan(5)));
        feed.Close();
        Assert.True(viewer.Queue.Reader.Completion.IsCompleted);
        Assert.False(feed.Attach(new LiveViewer()));
        Assert.Empty(inspector.WorldIds);
    }
}
