using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace BotBrain.Core;

/// <summary>
/// Watch a match while it is being played. A small HTTP and WebSocket server
/// beside the brain: <c>GET /</c> serves the replay viewer (built into this
/// assembly), <c>GET /worlds</c> lists the matches being played, and
/// <c>/live?world=N</c> is a WebSocket that streams one match in the very
/// format of a <c>.bbrec</c> recording, uncompressed (World.Recording.cs),
/// plus the live-only thought block (kind 15).
/// <para>A viewer that joins late is sent the recording's start, every
/// block that describes the match (agents, objectives, moods, edges, gear,
/// contacts...), and the last <see cref="WindowSeconds"/> of frames, so it
/// can rewind a little; after that it gets each block as the brain writes
/// it. The brain's tick never waits for a viewer: a viewer that falls more
/// than <see cref="MaxBacklogBytes"/> behind is disconnected.</para>
/// <para>Nothing here knows a game. It shows every player's position, so
/// it listens on loopback unless told otherwise.</para>
/// </summary>
public sealed class LiveInspector : IDisposable
{
    /// <summary>Bytes a viewer may fall behind before it is dropped.</summary>
    public const long MaxBacklogBytes = 32L * 1024 * 1024;

    private readonly TcpListener _listener;
    private readonly ConcurrentDictionary<int, LiveFeed> _feeds = new();
    private readonly CancellationTokenSource _stop = new();

    public LiveInspector(IPAddress address, int port, double windowSeconds = 120)
    {
        _listener = new TcpListener(address, port);
        WindowSeconds = Math.Max(5, windowSeconds);
    }

    /// <summary>Seconds of frames kept for a viewer that joins late.</summary>
    public double WindowSeconds { get; }

    /// <summary>The port it listens on, once started.</summary>
    public int Port { get; private set; }

    public event Action<string>? Log;

    public int Start()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoop();
        return Port;
    }

    /// <summary>The matches being streamed now.</summary>
    public IReadOnlyCollection<int> WorldIds => _feeds.Keys.ToArray();

    internal LiveFeed Open(int worldId, string title, string build, string mapId)
    {
        LiveFeed feed = new(this, worldId, title, build, mapId, WindowSeconds);
        _feeds[worldId] = feed;
        return feed;
    }

    internal void Closed(LiveFeed feed) => _feeds.TryRemove(new KeyValuePair<int, LiveFeed>(feed.WorldId, feed));

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }
            client.NoDelay = true;
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                (string method, string target, Dictionary<string, string> headers)? request = await ReadRequest(stream);
                if (request is not { } r)
                    return;
                string path = r.target, query = "";
                int q = path.IndexOf('?');
                if (q >= 0)
                {
                    query = path[(q + 1)..];
                    path = path[..q];
                }
                if (r.method != "GET")
                {
                    await Respond(stream, 405, "text/plain", "GET only"u8.ToArray());
                    return;
                }
                switch (path)
                {
                    case "/" or "/index.html":
                        await RespondResource(stream, "viewer/index.html", "text/html; charset=utf-8");
                        break;
                    case "/3d.html":
                        await RespondResource(stream, "viewer/3d.html", "text/html; charset=utf-8");
                        break;
                    case "/worlds":
                        await Respond(stream, 200, "application/json", WorldsJson());
                        break;
                    case "/live":
                        await ServeLive(stream, r.headers, query);
                        break;
                    default:
                        await Respond(stream, 404, "text/plain", "not found"u8.ToArray());
                        break;
                }
            }
            catch (Exception e) when (e is IOException or SocketException or WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
            catch (Exception e)
            {
                Log?.Invoke($"inspector: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private byte[] WorldsJson() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        inspector = 1,
        window_s = WindowSeconds,
        worlds = _feeds.Values.OrderBy(f => f.WorldId).Select(f => new
        {
            id = f.WorldId,
            title = f.Title,
            build = f.Build,
            map = f.MapId,
            started_utc = f.StartedUtc.ToString("o"),
            viewers = f.ViewerCount,
        }),
    });

    private async Task ServeLive(NetworkStream stream, Dictionary<string, string> headers, string query)
    {
        int? asked = null;
        foreach (string part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            if (part.StartsWith("world=", StringComparison.Ordinal) && int.TryParse(part.AsSpan(6), out int id))
                asked = id;
        // No world asked for: the newest match.
        LiveFeed? feed = asked is { } wanted ? _feeds.GetValueOrDefault(wanted) : _feeds.Values.MaxBy(f => f.WorldId);
        if (!headers.TryGetValue("sec-websocket-key", out string? key)
            || !headers.TryGetValue("upgrade", out string? upgrade) || !upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
        {
            await Respond(stream, 400, "text/plain", "WebSocket only"u8.ToArray());
            return;
        }
        if (feed is null)
        {
            await Respond(stream, 404, "text/plain", "no such match"u8.ToArray());
            return;
        }

        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        bool deflate = headers.TryGetValue("sec-websocket-extensions", out string? ext) && ext.Contains("permessage-deflate", StringComparison.OrdinalIgnoreCase);
        string response = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
            + $"Sec-WebSocket-Accept: {accept}\r\n"
            + (deflate ? "Sec-WebSocket-Extensions: permessage-deflate\r\n" : "")
            + "\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
        using WebSocket socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = true,
            KeepAliveInterval = TimeSpan.FromSeconds(20),
            DangerousDeflateOptions = deflate ? new WebSocketDeflateOptions() : null,
        });

        LiveViewer viewer = new();
        if (!feed.Attach(viewer))
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "match ended", CancellationToken.None);
            return;
        }
        using CancellationTokenSource gone = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, viewer.Dropped.Token);
        // The viewer sends nothing; reading notices it closing.
        Task reading = DrainIncoming(socket, gone);
        string closing = "match ended";
        try
        {
            byte[] batch = new byte[256 * 1024];
            while (await viewer.Queue.Reader.WaitToReadAsync(gone.Token))
            {
                int length = 0;
                while (viewer.Queue.Reader.TryPeek(out byte[]? next))
                {
                    if (length > 0 && length + next.Length > batch.Length)
                        break;
                    viewer.Queue.Reader.TryRead(out _);
                    if (next.Length > batch.Length)
                        Array.Resize(ref batch, next.Length);
                    next.CopyTo(batch, length);
                    length += next.Length;
                }
                await socket.SendAsync(batch.AsMemory(0, length), WebSocketMessageType.Binary, true, gone.Token);
                Interlocked.Add(ref viewer.Pending, -length);
            }
        }
        catch (OperationCanceledException)
        {
            closing = viewer.Dropped.IsCancellationRequested ? "too far behind" : "closed";
        }
        finally
        {
            feed.Detach(viewer);
        }
        if (viewer.Dropped.IsCancellationRequested)
            closing = "too far behind";
        if (socket.State == WebSocketState.Open)
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(2));
            try
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, closing, limit.Token);
            }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
            {
            }
        }
        gone.Cancel();
        try
        {
            await reading;
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException or IOException)
        {
        }
    }

    private static async Task DrainIncoming(WebSocket socket, CancellationTokenSource gone)
    {
        byte[] buffer = new byte[1024];
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult got = await socket.ReceiveAsync(buffer, gone.Token);
                if (got.MessageType == WebSocketMessageType.Close)
                    break;
            }
        }
        finally
        {
            gone.Cancel();
        }
    }

    private static async Task<(string, string, Dictionary<string, string>)?> ReadRequest(NetworkStream stream)
    {
        byte[] buffer = new byte[16 * 1024];
        int length = 0;
        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        while (true)
        {
            if (length == buffer.Length)
                return null;
            int got = await stream.ReadAsync(buffer.AsMemory(length), limit.Token);
            if (got == 0)
                return null;
            length += got;
            int end = buffer.AsSpan(0, length).IndexOf("\r\n\r\n"u8);
            if (end < 0)
                continue;
            string[] lines = Encoding.ASCII.GetString(buffer, 0, end).Split("\r\n");
            string[] first = lines[0].Split(' ');
            if (first.Length < 2)
                return null;
            Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon > 0)
                    headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
            return (first[0], first[1], headers);
        }
    }

    private static async Task Respond(NetworkStream stream, int status, string type, byte[] body)
    {
        string reason = status switch { 200 => "OK", 400 => "Bad Request", 404 => "Not Found", 405 => "Method Not Allowed", _ => "Error" };
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n"
            + "Cache-Control: no-store\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
    }

    private static async Task RespondResource(NetworkStream stream, string name, string type)
    {
        using Stream? resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (resource is null)
        {
            await Respond(stream, 404, "text/plain", Encoding.UTF8.GetBytes(name + " is not built into this brain"));
            return;
        }
        using MemoryStream copy = new();
        await resource.CopyToAsync(copy);
        await Respond(stream, 200, type, copy.ToArray());
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        foreach (LiveFeed feed in _feeds.Values)
            feed.Close();
    }
}

/// <summary>One viewer's queue of bytes still to send.</summary>
internal sealed class LiveViewer
{
    public readonly Channel<byte[]> Queue = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    public readonly CancellationTokenSource Dropped = new();
    public long Pending;
    /// <summary>The catch-up's size: it may sit queued on top of the backlog limit.</summary>
    public long Allowance;

    public void Send(byte[] bytes)
    {
        if (Interlocked.Add(ref Pending, bytes.Length) > LiveInspector.MaxBacklogBytes + Volatile.Read(ref Allowance))
        {
            Dropped.Cancel();
            Queue.Writer.TryComplete();
            return;
        }
        Queue.Writer.TryWrite(bytes);
    }
}

/// <summary>
/// One match's live stream: the recording's start, the blocks that describe
/// the match, and a window of recent frames, events and thoughts, kept for
/// viewers that join late. Written on the world's thread, read by viewers'.
/// </summary>
internal sealed class LiveFeed
{
    private const byte KindFrame = 3, KindEvents = 4, KindThought = 15, KindFlow = 19, KindTraversal = 20, KindCallout = 21;

    /// <summary>Whether a traversal block is the map's links (kept for late joiners) rather than a moment's rows.</summary>
    private static bool IsTraversalLinks(ReadOnlySpan<byte> block) =>
        block.Length > 5 && block[5..Math.Min(block.Length, 64)].IndexOf("\"links\""u8) >= 0;
    private const byte EventObjective = 5;
    private const int EventSize = 29;

    private readonly LiveInspector _owner;
    private readonly object _gate = new();
    private readonly double _window;
    private byte[] _preamble = [];
    private readonly List<byte[]> _sticky = [];
    private readonly Queue<(double At, byte[] Block)> _recent = new();
    private readonly List<LiveViewer> _viewers = [];
    private double _lastFrameAt;
    private bool _closed;
    private int _viewerCount;

    public LiveFeed(LiveInspector owner, int worldId, string title, string build, string mapId, double windowSeconds)
    {
        _owner = owner;
        WorldId = worldId;
        Title = title;
        Build = build;
        MapId = mapId;
        _window = windowSeconds;
    }

    public int WorldId { get; }
    public string Title { get; }
    public string Build { get; }
    public string MapId { get; }
    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public int ViewerCount => Volatile.Read(ref _viewerCount);
    public bool HasViewers => ViewerCount > 0;

    /// <summary>The recording's start: magic, version, header, the map from above, and its floors block if any.</summary>
    public void SetPreamble(byte[] preamble)
    {
        lock (_gate)
            _preamble = preamble;
    }

    /// <summary>One whole block (kind, length, payload), as written to the recording.</summary>
    public void Append(ReadOnlySpan<byte> block)
    {
        if (block.Length < 5)
            return;
        byte kind = block[0];
        byte[] copy = block.ToArray();
        lock (_gate)
        {
            if (_closed)
                return;
            if (kind == KindFrame && block.Length >= 13)
                _lastFrameAt = BinaryPrimitives.ReadUInt32LittleEndian(block[9..]) / 1000.0;
            if (kind is KindFrame or KindEvents or KindThought or KindFlow or KindCallout || (kind == KindTraversal && !IsTraversalLinks(block)))
            {
                _recent.Enqueue((_lastFrameAt, copy));
                while (_recent.Count > 0 && _recent.Peek().At < _lastFrameAt - _window)
                    Retire(_recent.Dequeue().Block);
            }
            else
                _sticky.Add(copy);
            foreach (LiveViewer viewer in _viewers)
                viewer.Send(copy);
        }
    }

    /// <summary>
    /// A block leaving the window. Objective events are kept (as an events
    /// block of only those), so a viewer that joins late still sees who
    /// holds each objective and how far along it is.
    /// </summary>
    private void Retire(byte[] block)
    {
        if (block[0] != KindEvents || block.Length < 11)
            return;
        int n = BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(9));
        int keep = 0;
        for (int i = 0; i < n; i++)
            if (11 + (i + 1) * EventSize <= block.Length && block[11 + i * EventSize] == EventObjective)
                keep++;
        if (keep == 0)
            return;
        byte[] kept = new byte[11 + keep * EventSize];
        kept[0] = KindEvents;
        BinaryPrimitives.WriteInt32LittleEndian(kept.AsSpan(1), kept.Length - 5);
        block.AsSpan(5, 4).CopyTo(kept.AsSpan(5));
        BinaryPrimitives.WriteUInt16LittleEndian(kept.AsSpan(9), (ushort)keep);
        int o = 11;
        for (int i = 0; i < n; i++)
        {
            int at = 11 + i * EventSize;
            if (at + EventSize <= block.Length && block[at] == EventObjective)
            {
                block.AsSpan(at, EventSize).CopyTo(kept.AsSpan(o));
                o += EventSize;
            }
        }
        _sticky.Add(kept);
    }

    /// <summary>Adds a viewer and queues everything it needs to catch up; false once the match has ended.</summary>
    public bool Attach(LiveViewer viewer)
    {
        lock (_gate)
        {
            if (_closed)
                return false;
            int total = _preamble.Length + _sticky.Sum(b => b.Length) + _recent.Sum(r => r.Block.Length);
            byte[] start = new byte[total];
            int o = 0;
            _preamble.CopyTo(start, o);
            o += _preamble.Length;
            foreach (byte[] b in _sticky)
            {
                b.CopyTo(start, o);
                o += b.Length;
            }
            foreach ((_, byte[] b) in _recent)
            {
                b.CopyTo(start, o);
                o += b.Length;
            }
            viewer.Allowance = start.Length;
            Interlocked.Add(ref viewer.Pending, start.Length);
            viewer.Queue.Writer.TryWrite(start);
            _viewers.Add(viewer);
            _viewerCount = _viewers.Count;
            return true;
        }
    }

    public void Detach(LiveViewer viewer)
    {
        lock (_gate)
        {
            _viewers.Remove(viewer);
            _viewerCount = _viewers.Count;
        }
    }

    /// <summary>The match ended: viewers get what is queued, then the socket closes.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_closed)
                return;
            _closed = true;
            foreach (LiveViewer viewer in _viewers)
                viewer.Queue.Writer.TryComplete();
            _sticky.Clear();
            _recent.Clear();
        }
        _owner.Closed(this);
    }
}
