using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using BotBrain.Core.Licensing;

namespace BotBrain.Core;

/// <summary>
/// Watch a match while it is being played. A small HTTP and WebSocket server
/// beside the brain: <c>GET /</c> serves the replay viewer (built into this
/// assembly), <c>GET /worlds</c> lists the matches being played, and
/// <c>/live?world=N</c> is a WebSocket that streams one match in the very
/// format of a <c>.bbrec</c> recording, uncompressed (World.Recording.cs),
/// plus the live-only thought block (kind 15). <c>GET /info</c> says what program this is, and <c>/license</c> what license it runs
/// under (<c>POST</c> enters a key).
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

    /// <summary>What <c>/license</c> shows and changes. Nothing else asks for it.</summary>
    public LicenseState License { get; init; } = new(LicenseInfo.Unlicensed);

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

    /// <summary>
    /// Streams a match that no <see cref="BrainServer"/> plays: call it with the options its <see cref="World"/> is about to be made
    /// from. The stream ends when that world closes.
    /// </summary>
    public void Stream(BrainOptions options, int worldId, Protocol.Manifest manifest, string mapId) =>
        options.Live = Open(worldId, manifest.Title, manifest.Build, mapId);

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
                (string method, string target, Dictionary<string, string> headers, byte[] body)? request = await ReadRequest(stream);
                if (request is not { } r)
                    return;
                string path = r.target, query = "";
                int q = path.IndexOf('?');
                if (q >= 0)
                {
                    query = path[(q + 1)..];
                    path = path[..q];
                }
                if (path == "/license")
                {
                    await ServeLicense(stream, r.method, r.headers, r.body);
                    return;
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
                    case "/info":
                        await Respond(stream, 200, "application/json", JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            product = ProductBrand.DisplayName,
                            slug = ProductBrand.Slug,
                            version = ProductBrand.Version,
                            purchaseUrl = ProductBrand.PurchaseUrl,
                            commercialUrl = ProductBrand.CommercialUrl,
                        }));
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

    /// <summary>
    /// The license, for this inspector's own page and for programs. Other web sites are kept out: they may not read who it is licensed to
    /// (no permission header), nor enter a key (a browser says where it comes from, and asks first before it sends JSON elsewhere).
    /// </summary>
    private async Task ServeLicense(NetworkStream stream, string method, Dictionary<string, string> headers, byte[] body)
    {
        if (method == "GET")
        {
            await Respond(stream, 200, "application/json", License.ToJson(), anySite: false);
            return;
        }
        if (method != "POST")
        {
            await Respond(stream, 405, "text/plain", "GET or POST only"u8.ToArray(), anySite: false);
            return;
        }
        if (headers.TryGetValue("origin", out string? origin)
            && !(Uri.TryCreate(origin, UriKind.Absolute, out Uri? from) && headers.TryGetValue("host", out string? host) && from.Authority.Equals(host, StringComparison.OrdinalIgnoreCase)))
        {
            await Error(403, "a key can only be entered on this program's own page");
            return;
        }
        if (!headers.TryGetValue("content-type", out string? type) || !type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            await Error(400, "send JSON: { \"key\": \"...\" }");
            return;
        }
        if (headers.ContainsKey("transfer-encoding"))
        {
            await Error(411, "say how long it is (Content-Length)");
            return;
        }
        string? key = null;
        try
        {
            using JsonDocument json = JsonDocument.Parse(body);
            key = json.RootElement.GetProperty("key").GetString();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
        }
        if (key is null)
        {
            await Error(400, "send JSON: { \"key\": \"...\" }");
            return;
        }
        LicenseInfo found = License.Activate(key, out bool kept);
        if (!found.IsLicensed)
        {
            await Error(400, found.ErrorDetail ?? "the key is not valid");
            return;
        }
        Log?.Invoke(LicenseNotice.AtStart(found));
        await Respond(stream, 200, "application/json", License.ToJson(kept), anySite: false);

        Task Error(int status, string error) => Respond(stream, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error }), anySite: false);
    }

    private byte[] WorldsJson() => JsonSerializer.SerializeToUtf8Bytes(new
    {
        inspector = 1,
        window_s = WindowSeconds,
        worlds = _feeds.Values.Where(f => f.CanBeWatched).OrderBy(f => f.WorldId).Select(f => new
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
        LiveFeed? feed = asked is { } wanted ? _feeds.GetValueOrDefault(wanted) : _feeds.Values.Where(f => f.CanBeWatched).MaxBy(f => f.WorldId);
        if (!headers.TryGetValue("sec-websocket-key", out string? key)
            || !headers.TryGetValue("upgrade", out string? upgrade) || !upgrade.Contains("websocket", StringComparison.OrdinalIgnoreCase))
        {
            await Respond(stream, 400, "text/plain", "WebSocket only"u8.ToArray());
            return;
        }
        if (feed is not { CanBeWatched: true })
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

    private static async Task<(string, string, Dictionary<string, string>, byte[])?> ReadRequest(NetworkStream stream)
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
            byte[] body = [];
            if (headers.TryGetValue("content-length", out string? told))
            {
                if (!int.TryParse(told, System.Globalization.NumberStyles.None, null, out int size) || size > buffer.Length)
                    return null;
                body = new byte[size];
                int have = Math.Min(size, length - end - 4);
                buffer.AsSpan(end + 4, have).CopyTo(body);
                await stream.ReadExactlyAsync(body.AsMemory(have), limit.Token);
            }
            return (first[0], first[1], headers, body);
        }
    }

    private static async Task Respond(NetworkStream stream, int status, string type, byte[] body, bool anySite = true)
    {
        string reason = status switch { 200 => "OK", 400 => "Bad Request", 403 => "Forbidden", 404 => "Not Found", 405 => "Method Not Allowed", 411 => "Length Required", _ => "Error" };
        string head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\n"
            + "Cache-Control: no-store\r\n" + (anySite ? "Access-Control-Allow-Origin: *\r\n" : "") + "Connection: close\r\n\r\n";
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
    private readonly RecentBlocks _recent = new();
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
    /// <summary>Whether its start (the header and the map) is there. Somebody let in before that would never be sent it.</summary>
    public bool CanBeWatched => Volatile.Read(ref _preamble).Length > 0;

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
        lock (_gate)
        {
            if (_closed)
                return;
            if (kind == KindFrame && block.Length >= 13)
                _lastFrameAt = BinaryPrimitives.ReadUInt32LittleEndian(block[9..]) / 1000.0;
            if (kind is KindFrame or KindEvents or KindThought or KindFlow or KindCallout || (kind == KindTraversal && !IsTraversalLinks(block)))
            {
                _recent.Add(_lastFrameAt, block);
                while (_recent.Count > 0 && _recent.OldestAt < _lastFrameAt - _window)
                {
                    if (_recent.OldestKind == KindEvents)
                        Retire(_recent.Oldest);
                    _recent.DropOldest();
                }
            }
            else
                _sticky.Add(block.ToArray());
            if (_viewers.Count == 0)
                return;
            byte[] copy = block.ToArray(); // one for all of them: it waits in their queues
            foreach (LiveViewer viewer in _viewers)
                viewer.Send(copy);
        }
    }

    /// <summary>
    /// A block leaving the window. Objective events are kept (as an events
    /// block of only those), so a viewer that joins late still sees who
    /// holds each objective and how far along it is.
    /// </summary>
    private void Retire(ReadOnlySpan<byte> block)
    {
        if (block[0] != KindEvents || block.Length < 11)
            return;
        int n = BinaryPrimitives.ReadUInt16LittleEndian(block[9..]);
        int keep = 0;
        for (int i = 0; i < n; i++)
            if (11 + (i + 1) * EventSize <= block.Length && block[11 + i * EventSize] == EventObjective)
                keep++;
        if (keep == 0)
            return;
        byte[] kept = new byte[11 + keep * EventSize];
        kept[0] = KindEvents;
        BinaryPrimitives.WriteInt32LittleEndian(kept.AsSpan(1), kept.Length - 5);
        block.Slice(5, 4).CopyTo(kept.AsSpan(5));
        BinaryPrimitives.WriteUInt16LittleEndian(kept.AsSpan(9), (ushort)keep);
        int o = 11;
        for (int i = 0; i < n; i++)
        {
            int at = 11 + i * EventSize;
            if (at + EventSize <= block.Length && block[at] == EventObjective)
            {
                block.Slice(at, EventSize).CopyTo(kept.AsSpan(o));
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
            int total = _preamble.Length + _sticky.Sum(b => b.Length) + _recent.Bytes;
            byte[] start = new byte[total];
            int o = 0;
            _preamble.CopyTo(start, o);
            o += _preamble.Length;
            foreach (byte[] b in _sticky)
            {
                b.CopyTo(start, o);
                o += b.Length;
            }
            _recent.CopyTo(start.AsSpan(o));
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

/// <summary>
/// The blocks of the last minutes, oldest first, one behind the other in pages outside the garbage collector's reach (V2-G): a match
/// of 256 writes some 25 kB a tick, and a new array for each kept it busy. A page is mapped fresh and given back when its last block
/// goes, never written over: the oldest page is the first a machine short of memory puts on its disk, and writing over it means
/// waiting for the disk to bring it back.
/// </summary>
internal sealed class RecentBlocks
{
    private const int PageSize = 4 << 20;

    private sealed class Page(int size)
    {
        private readonly MemoryMappedViewAccessor _view = Map(size);
        public readonly int Size = size;
        public int Used, Blocks;

        private static MemoryMappedViewAccessor Map(int size)
        {
            using MemoryMappedFile file = MemoryMappedFile.CreateNew(null, size); // the view keeps the memory
            return file.CreateViewAccessor(0, size);
        }

        public void Write(int at, ReadOnlySpan<byte> bytes) => _view.SafeMemoryMappedViewHandle.WriteSpan((ulong)at, bytes);
        public void Read(int at, Span<byte> into) => _view.SafeMemoryMappedViewHandle.ReadSpan((ulong)at, into);
        public void Free() => _view.Dispose();
    }

    /// <param name="Kind">The block's first byte, kept here so that a block nobody needs is let go without being read.</param>
    private readonly record struct Kept(double At, Page Page, int Start, int Length, byte Kind);

    private readonly Queue<Kept> _blocks = new();
    private Page? _page;
    private byte[] _read = [];

    public int Count => _blocks.Count;
    public int Bytes { get; private set; }
    public double OldestAt => _blocks.Peek().At;
    public byte OldestKind => _blocks.Peek().Kind;

    /// <summary>The oldest block, good until the next one is asked for.</summary>
    public ReadOnlySpan<byte> Oldest
    {
        get
        {
            Kept k = _blocks.Peek();
            if (_read.Length < k.Length)
                _read = new byte[Math.Max(k.Length, 2 * _read.Length)];
            k.Page.Read(k.Start, _read.AsSpan(0, k.Length));
            return _read.AsSpan(0, k.Length);
        }
    }

    public void Add(double at, ReadOnlySpan<byte> block)
    {
        if (_page is null || _page.Used + block.Length > _page.Size)
        {
            if (_page is { Blocks: 0 })
                _page.Free();
            _page = new Page(Math.Max(PageSize, block.Length));
        }
        _page.Write(_page.Used, block);
        _blocks.Enqueue(new Kept(at, _page, _page.Used, block.Length, block[0]));
        _page.Used += block.Length;
        _page.Blocks++;
        Bytes += block.Length;
    }

    public void DropOldest()
    {
        Kept k = _blocks.Dequeue();
        Bytes -= k.Length;
        if (--k.Page.Blocks == 0 && k.Page != _page)
            k.Page.Free();
    }

    public void CopyTo(Span<byte> to)
    {
        foreach (Kept k in _blocks)
        {
            k.Page.Read(k.Start, to[..k.Length]);
            to = to[k.Length..];
        }
    }

    public void Clear()
    {
        while (_blocks.Count > 0)
            DropOldest();
        _page?.Free();
        _page = null;
    }
}
