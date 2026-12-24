using System.Net;
using System.Net.Sockets;
using BotBrain.Core;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Tests;

/// <summary>A brain on a free port of this machine and one body's end of a link to it, frame by frame.</summary>
internal sealed class WireLink : IDisposable
{
    private readonly BrainServer _server;
    private readonly TcpClient _client;
    public readonly FrameStream Frames;
    public readonly List<string> Log = [];
    public Welcome Welcome { get; private set; } = new();

    public WireLink(GridMap map, BrainOptions? options = null)
    {
        MemoryMapStore maps = new();
        maps.Add(map);
        _server = new BrainServer(maps, options ?? new BrainOptions { Seed = 5 });
        _server.Log += line =>
        {
            lock (Log)
                Log.Add(line);
        };
        _client = new TcpClient("127.0.0.1", _server.Start(IPAddress.Loopback, 0)) { NoDelay = true, ReceiveTimeout = 10_000 };
        Frames = new FrameStream(_client.GetStream());
    }

    /// <summary>Says HELLO with these bytes and reads the WELCOME.</summary>
    public Welcome Hello(ReadOnlySpan<byte> manifest)
    {
        Frames.Write(MessageType.Hello, manifest);
        Assert.True(Frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload));
        Assert.Equal(MessageType.Welcome, type);
        return Welcome = Json.Decode<Welcome>(payload.Span);
    }

    public Welcome Hello(Manifest manifest) => Hello(Json.Encode(manifest));

    /// <summary>Sends a frame and waits for its answer, over whatever else the brain says first.</summary>
    public ActFrame Play(ObserveFrame observe)
    {
        byte[] buffer = [];
        int length = observe.Encode(ref buffer);
        Frames.Write(MessageType.Observe, buffer.AsSpan(0, length));
        while (Frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
        {
            if (type != MessageType.Act)
                continue;
            ActFrame act = new();
            act.Decode(payload.Span);
            return act;
        }
        throw new EndOfStreamException("the brain hung up");
    }

    public void Dispose()
    {
        Frames.Dispose();
        _client.Dispose();
        _server.Dispose();
    }
}
