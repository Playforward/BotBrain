using System.Net.Sockets;
using BotBrain.Protocol;

namespace BotBrain.BodyKit;

/// <summary>Latest control input decoded for a seated slot, stamped with arrival time.</summary>
public readonly struct SlotControl
{
    public ushort Slot { get; init; }
    public uint FromTick { get; init; }
    public float MoveX { get; init; }
    public float MoveY { get; init; }
    public float LookX { get; init; }
    public float LookY { get; init; }
    public uint Held { get; init; }
    public long ReceivedMs { get; init; }
    public bool HasControl { get; init; }
}

/// <summary>
/// How <see cref="AttachClient"/> tries to get a lost link back
/// (<see cref="AttachClient.Reconnect"/>): wait, try, and wait longer after
/// each failure, up to a ceiling, with some jitter so many bodies that lost
/// one brain do not all knock at the same instant.
/// </summary>
public sealed record ReconnectPolicy
{
    /// <summary>Wait before the first try after the link is lost.</summary>
    public int InitialDelayMs { get; init; } = 500;
    /// <summary>The longest wait between two tries.</summary>
    public int MaxDelayMs { get; init; } = 30_000;
    /// <summary>Each failed try multiplies the wait by this.</summary>
    public double Multiplier { get; init; } = 2.0;
    /// <summary>Each wait is moved by up to this fraction either way (0 = exact).</summary>
    public double Jitter { get; init; } = 0.2;
    /// <summary>Tries before giving up; 0 tries for as long as the client lives.</summary>
    public int MaxAttempts { get; init; }
    /// <summary>How long one try may take to connect and get its WELCOME.</summary>
    public int HandshakeTimeoutMs { get; init; } = 5_000;

    /// <summary>The wait before try <paramref name="attempt"/> (1-based), before jitter.</summary>
    public int BaseDelayMs(int attempt)
    {
        double delay = Math.Max(0, InitialDelayMs) * Math.Pow(Math.Max(1.0, Multiplier), Math.Max(0, attempt - 1));
        return (int)Math.Min(Math.Max(0, MaxDelayMs), delay);
    }

    /// <summary>The wait before try <paramref name="attempt"/>, jittered by <paramref name="unit"/> in [0, 1).</summary>
    public int DelayMs(int attempt, double unit)
    {
        double j = Math.Clamp(Jitter, 0, 1);
        return Math.Max(0, (int)Math.Round(BaseDelayMs(attempt) * (1 - j + 2 * j * unit)));
    }
}

/// <summary>
/// Shared TCP attach client for game bodies: handles HELLO/WELCOME handshake,
/// background reader loop, event-driven seat/choice/act dispatch, 250 ms
/// stale-control neutralization, and clean idempotent Dispose sending BYE.
/// With <see cref="Reconnect"/> set, a link the brain drops (a brain restart,
/// a network blip) is retried in the background with backoff; the body hears
/// <see cref="Disconnected"/> when it goes and <see cref="Reconnected"/> with
/// the new WELCOME when it is back. The brain then has a new world with no
/// seats, so the body offers its seats (and objectives, players, phase) again
/// from that handler. Off by default: then a lost link stays lost, as before.
/// </summary>
public sealed class AttachClient : IDisposable
{
    private readonly Lock _controlLock = new();
    private readonly Lock _waitLock = new();
    private readonly ManualResetEventSlim _seatsSignal = new(false);
    private readonly ManualResetEventSlim _choicesSignal = new(false);
    private readonly ManualResetEventSlim _actSignal = new(false);
    private readonly Dictionary<ushort, SlotControl> _controls = [];
    private readonly Lock _linkLock = new();
    private readonly ManualResetEventSlim _disposeSignal = new(false);
    private string? _host;
    private int _port;
    private Manifest? _manifest;
    private Thread? _reconnectThread;
    private volatile bool _reconnecting;
    private volatile bool _byeSent;
    private int _reconnects;

    private TcpClient? _client;
    private FrameStream? _frames;
    private Thread? _readThread;
    private int _seatsTarget;
    private int _seatsSeen;
    private int _choicesTarget;
    private int _choicesSeen;
    private uint _lastActTick = uint.MaxValue;
    private volatile bool _stop;
    private int _disposed;

    public int StaleControlMs { get; set; } = 250;
    public Welcome? Welcome { get; private set; }
    public bool Connected => !_stop && _disposed == 0 && _frames is not null && (Welcome?.MapLoaded ?? false);
    public uint LastActTick => Volatile.Read(ref _lastActTick);

    /// <summary>Get a lost link back with this policy; null (the default) leaves it lost. Set before <see cref="Connect"/>.</summary>
    public ReconnectPolicy? Reconnect { get; set; }
    /// <summary>True while a lost link is being retried.</summary>
    public bool Reconnecting => _reconnecting;
    /// <summary>How many times the link came back.</summary>
    public int Reconnects => Volatile.Read(ref _reconnects);
    /// <summary>The link is back (on the reconnect thread), with the brain's new WELCOME: offer the seats again here.</summary>
    public event Action<Welcome>? Reconnected;
    /// <summary>A try to get the link back failed (attempt number, why); the next waits longer.</summary>
    public event Action<int, Exception>? ReconnectFailed;
    /// <summary>Raised once when <see cref="ReconnectPolicy.MaxAttempts"/> tries all failed.</summary>
    public event Action? ReconnectGaveUp;

    public event Action<SeatTake>? SeatTaken;
    public event Action<SeatLeave>? SeatLeft;
    public event Action<ChoiceReply>? ChoiceReplied;
    public event Action<ActFrame>? ActReceived;
    /// <summary>The brain's answer to a <see cref="SendLoadoutState"/> (spec 5.4), on the reader thread.</summary>
    public event Action<LoadoutUpdateMessage>? LoadoutUpdateReceived;
    public event Action<Exception?>? Disconnected;

    /// <summary>
    /// Connects to the brain server, performs HELLO -> WELCOME, and starts the
    /// background reader thread when the map loaded cleanly.
    /// </summary>
    public Welcome Connect(string host, int port, Manifest manifest)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        _host = host;
        _port = port;
        _manifest = manifest;
        (TcpClient client, FrameStream frames, Welcome welcome) = Handshake(host, port, manifest, timeoutMs: 0);
        lock (_linkLock)
            Install(client, frames, welcome);
        return welcome;
    }

    /// <summary>
    /// Connects and sends HELLO, and reads the WELCOME. A positive
    /// <paramref name="timeoutMs"/> bounds both the connect and the wait for
    /// WELCOME (the reconnect tries); 0 waits as long as the system does.
    /// </summary>
    private static (TcpClient, FrameStream, Welcome) Handshake(string host, int port, Manifest manifest, int timeoutMs)
    {
        TcpClient client = new() { NoDelay = true };
        try
        {
            if (timeoutMs > 0)
            {
                if (!client.ConnectAsync(host, port).Wait(timeoutMs))
                    throw new IOException($"no connection to {host}:{port} within {timeoutMs} ms");
                client.ReceiveTimeout = timeoutMs;
            }
            else
            {
                client.Connect(host, port);
            }
            FrameStream frames = new(client.GetStream());
            frames.WriteJson(MessageType.Hello, manifest);
            if (!frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload) || type != MessageType.Welcome)
                throw new IOException("expected WELCOME in response to HELLO");
            Welcome welcome = Json.Decode<Welcome>(payload.Span);
            client.ReceiveTimeout = 0;
            return (client, frames, welcome);
        }
        catch (AggregateException e) when (e.InnerException is { } inner)
        {
            client.Dispose();
            throw inner is SocketException or IOException ? inner : new IOException(inner.Message, inner);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Makes a handshaken link the current one and starts reading it. Under <see cref="_linkLock"/>.</summary>
    private void Install(TcpClient client, FrameStream frames, Welcome welcome)
    {
        _client = client;
        _frames = frames;
        Welcome = welcome;
        _byeSent = false;
        _stop = false;
        _readThread = new Thread(() => ReadLoop(frames)) { IsBackground = true, Name = "bodykit-read" };
        _readThread.Start();
    }

    public void SendSeats(SeatsMessage seats) => WriteJson(MessageType.Seats, seats);
    public void SendSeatLeave(SeatLeave leave) => WriteJson(MessageType.SeatLeave, leave);
    public void SendObjectives(ObjectivesMessage objectives) => WriteJson(MessageType.Objectives, objectives);
    public void SendPlayers(PlayersMessage players) => WriteJson(MessageType.Players, players);
    public void SendChoice(ChoiceMessage choice) => WriteJson(MessageType.Choice, choice);
    public void SendPhase(PhaseMessage phase) => WriteJson(MessageType.Phase, phase);
    /// <summary>Runtime barrier states and dynamic obstacles (body to brain).</summary>
    public void SendNavBarriers(NavBarriersMessage barriers) => WriteJson(MessageType.NavBarriers, barriers);
    /// <summary>One seat's soldier as the game keeps it (spec 5.4); the brain answers with <see cref="LoadoutUpdateReceived"/>.</summary>
    public void SendLoadoutState(LoadoutStateMessage state) => WriteJson(MessageType.LoadoutState, state);

    public void SendObserve(ObserveFrame observe, ref byte[] scratch)
    {
        int len = observe.Encode(ref scratch);
        WriteRaw(MessageType.Observe, scratch.AsSpan(0, len));
    }

    public void SendEvents(EventBatch events, ref byte[] scratch)
    {
        if (events.Count == 0)
            return;
        int len = events.Encode(ref scratch);
        WriteRaw(MessageType.Event, scratch.AsSpan(0, len));
    }

    public void SendBye()
    {
        // An orderly close by the body: the brain's end that follows is not a loss to retry.
        _byeSent = true;
        WriteRaw(MessageType.Bye, ReadOnlySpan<byte>.Empty);
    }

    public bool TryGetControl(ushort slot, long nowMs, out SlotControl control)
    {
        lock (_controlLock)
        {
            if (!_controls.TryGetValue(slot, out control))
                return false;
        }
        if (!control.HasControl || unchecked(nowMs - control.ReceivedMs) > StaleControlMs)
        {
            control = control with { MoveX = 0, MoveY = 0, LookX = 0, LookY = 0, Held = 0 };
            return false;
        }
        return true;
    }

    public SlotControl GetControlOrNeutral(ushort slot, long nowMs) =>
        TryGetControl(slot, nowMs, out SlotControl control) ? control : new SlotControl { Slot = slot };

    public static bool NeutralizeIfStale(ref float moveX, ref float moveY, ref float lookX, ref float lookY, ref uint held,
        long lastControlMs, bool hasControl, long nowMs, int staleMs = 250)
    {
        if (hasControl && unchecked(nowMs - lastControlMs) <= staleMs)
            return false;
        moveX = 0;
        moveY = 0;
        lookX = 0;
        lookY = 0;
        held = 0;
        return true;
    }

    public bool WaitForSeats(int expectedCount, int timeoutMs = 5000)
    {
        if (expectedCount <= 0)
            return true;
        lock (_waitLock)
        {
            if (_seatsSeen >= expectedCount)
                return true;
            _seatsTarget = expectedCount;
            _seatsSignal.Reset();
        }
        return _seatsSignal.Wait(timeoutMs);
    }

    public bool WaitForChoiceReplies(int expectedCount, int timeoutMs = 5000)
    {
        if (expectedCount <= 0)
            return true;
        lock (_waitLock)
        {
            if (_choicesSeen >= expectedCount)
                return true;
            _choicesTarget = expectedCount;
            _choicesSignal.Reset();
        }
        return _choicesSignal.Wait(timeoutMs);
    }

    public void PrepareActWait() => _actSignal.Reset();

    public bool WaitForActTick(uint tick, int timeoutMs = 10_000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!_stop)
        {
            if (Volatile.Read(ref _lastActTick) == tick)
                return true;
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0)
                return false;
            _actSignal.Wait((int)Math.Min(remaining, 100));
            _actSignal.Reset();
        }
        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stop = true;
        _disposeSignal.Set();
        FrameStream? frames;
        TcpClient? client;
        lock (_linkLock)
        {
            frames = _frames;
            client = _client;
        }
        try
        {
            frames?.Write(MessageType.Bye, ReadOnlySpan<byte>.Empty);
        }
        catch (Exception)
        {
        }
        try { frames?.Dispose(); } catch (Exception) { }
        try { client?.Close(); } catch (Exception) { }
        try { client?.Dispose(); } catch (Exception) { }

        _seatsSignal.Set();
        _choicesSignal.Set();
        _actSignal.Set();

        if (_readThread is { } t && t.IsAlive && Environment.CurrentManagedThreadId != t.ManagedThreadId)
            t.Join(2000);
        if (_reconnectThread is { } r && r.IsAlive && Environment.CurrentManagedThreadId != r.ManagedThreadId)
            r.Join(2000);
        lock (_linkLock)
        {
            // A reconnect that finished during the joins above installed a new link: close that too.
            if (_frames is { } late && !ReferenceEquals(late, frames))
                try { late.Dispose(); } catch (Exception) { }
            if (_client is { } lateClient && !ReferenceEquals(lateClient, client))
                try { lateClient.Dispose(); } catch (Exception) { }
            _frames = null;
            _client = null;
        }
    }

    private void WriteJson<T>(MessageType type, T value)
    {
        if (_disposed != 0 || _frames is not { } f)
            return;
        try
        {
            f.WriteJson(type, value);
        }
        catch (Exception e) when (Reconnect is not null && e is IOException or ObjectDisposedException)
        {
            // The link is going: the reader notices and the reconnect starts; what was said is lost.
        }
    }

    private void WriteRaw(MessageType type, ReadOnlySpan<byte> payload)
    {
        if (_disposed != 0 || _frames is not { } f)
            return;
        try
        {
            f.Write(type, payload);
        }
        catch (Exception e) when (Reconnect is not null && e is IOException or ObjectDisposedException)
        {
        }
    }

    private void ReadLoop(FrameStream frames)
    {
        ActFrame act = new();
        Exception? error = null;
        try
        {
            while (!_stop && frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
            {
                switch (type)
                {
                    case MessageType.SeatTake:
                    {
                        SeatTake take = Json.Decode<SeatTake>(payload.Span);
                        SeatTaken?.Invoke(take);
                        lock (_waitLock)
                        {
                            _seatsSeen++;
                            if (_seatsTarget > 0 && _seatsSeen >= _seatsTarget)
                                _seatsSignal.Set();
                        }
                        break;
                    }
                    case MessageType.SeatLeave:
                        SeatLeft?.Invoke(Json.Decode<SeatLeave>(payload.Span));
                        break;
                    case MessageType.LoadoutUpdate:
                        LoadoutUpdateReceived?.Invoke(Json.Decode<LoadoutUpdateMessage>(payload.Span));
                        break;
                    case MessageType.ChoiceReply:
                    {
                        ChoiceReply reply = Json.Decode<ChoiceReply>(payload.Span);
                        ChoiceReplied?.Invoke(reply);
                        lock (_waitLock)
                        {
                            _choicesSeen++;
                            if (_choicesTarget > 0 && _choicesSeen >= _choicesTarget)
                                _choicesSignal.Set();
                        }
                        break;
                    }
                    case MessageType.Act:
                    {
                        act.Decode(payload.Span);
                        long nowMs = Environment.TickCount64;
                        lock (_controlLock)
                        {
                            for (int i = 0; i < act.Count; i++)
                            {
                                ref readonly ActRecord r = ref act.Records[i];
                                _controls[r.Slot] = new SlotControl
                                {
                                    Slot = r.Slot,
                                    FromTick = r.FromTick,
                                    MoveX = r.Axis0 / 32767f,
                                    MoveY = r.Axis1 / 32767f,
                                    LookX = r.Axis2 / 32767f,
                                    LookY = r.Axis3 / 32767f,
                                    Held = r.Held,
                                    ReceivedMs = nowMs,
                                    HasControl = true,
                                };
                            }
                        }
                        ActReceived?.Invoke(act);
                        Volatile.Write(ref _lastActTick, act.Tick);
                        _actSignal.Set();
                        break;
                    }
                    case MessageType.Bye:
                        // The brain closes in order (its shutdown); the end of the stream follows.
                        _stop = true;
                        break;
                }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidDataException)
        {
            error = e;
        }
        finally
        {
            _stop = true;
            _seatsSignal.Set();
            _choicesSignal.Set();
            _actSignal.Set();
            Disconnected?.Invoke(error);
            if (Reconnect is { } policy && _disposed == 0 && !_byeSent)
                BeginReconnect(frames, policy);
        }
    }

    /// <summary>The link that <paramref name="lost"/> belonged to is gone: drop it and retry in the background.</summary>
    private void BeginReconnect(FrameStream lost, ReconnectPolicy policy)
    {
        lock (_linkLock)
        {
            if (_disposed != 0 || !ReferenceEquals(_frames, lost) || _reconnecting)
                return;
            TcpClient? old = _client;
            _frames = null;
            _client = null;
            try { lost.Dispose(); } catch (Exception) { }
            try { old?.Dispose(); } catch (Exception) { }
            _reconnecting = true;
            _reconnectThread = new Thread(() => ReconnectLoop(policy)) { IsBackground = true, Name = "bodykit-reconnect" };
            _reconnectThread.Start();
        }
        // The old link's sticks mean nothing to the new world.
        lock (_controlLock)
            _controls.Clear();
    }

    private void ReconnectLoop(ReconnectPolicy policy)
    {
        Random jitter = new();
        for (int attempt = 1; _disposed == 0; attempt++)
        {
            if (_disposeSignal.Wait(policy.DelayMs(attempt, jitter.NextDouble())))
                break;
            try
            {
                (TcpClient client, FrameStream frames, Welcome welcome) = Handshake(_host!, _port, _manifest!, Math.Max(1, policy.HandshakeTimeoutMs));
                lock (_linkLock)
                {
                    if (_disposed != 0)
                    {
                        frames.Dispose();
                        client.Dispose();
                        break;
                    }
                    lock (_waitLock)
                    {
                        _seatsSeen = 0;
                        _seatsTarget = 0;
                        _choicesSeen = 0;
                        _choicesTarget = 0;
                    }
                    Volatile.Write(ref _lastActTick, uint.MaxValue);
                    _seatsSignal.Reset();
                    _choicesSignal.Reset();
                    _actSignal.Reset();
                    Install(client, frames, welcome);
                    _reconnecting = false;
                }
                Interlocked.Increment(ref _reconnects);
                Reconnected?.Invoke(welcome);
                return;
            }
            catch (Exception e) when (e is SocketException or IOException or InvalidDataException or System.Text.Json.JsonException)
            {
                ReconnectFailed?.Invoke(attempt, e);
            }
            if (policy.MaxAttempts > 0 && attempt >= policy.MaxAttempts)
            {
                _reconnecting = false;
                ReconnectGaveUp?.Invoke();
                return;
            }
        }
        _reconnecting = false;
    }
}
