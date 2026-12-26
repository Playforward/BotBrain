using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Listens for bodies. Each link gets its own thread and, in this build, its
/// own world: joining several links into one match is not implemented yet.
/// </summary>
public sealed class BrainServer : IDisposable
{
    private const double StaggerBurstIntervalS = 0.6;
    private readonly IMapStore _maps;
    private readonly BrainOptions _options;
    private readonly RosterStore? _sharedRoster;
    private readonly bool _ownsSharedRoster;
    private readonly PopulationDirector _director;
    private TcpListener? _listener;
    private LiveInspector? _inspector;
    private int _nextWorld;
    /// <summary>
    /// The worlds this server itself serves, by id, while their link is open.
    /// Registered in <see cref="Open"/>, removed in <see cref="RunLink"/>'s
    /// finally. It is what the body's in-process queries read
    /// (<see cref="PartiesFor"/>); an external brain's worlds are another
    /// process's, so they are never here and the queries answer null.
    /// </summary>
    private readonly ConcurrentDictionary<int, World> _worlds = new();
    /// <summary>
    /// Every open link (a body's connection) and the thread serving it,
    /// registered by <see cref="AcceptLoop"/> before the thread starts and
    /// removed in <see cref="RunLink"/>'s finally, after its world closed.
    /// <see cref="Shutdown"/> ends these and waits on the threads.
    /// </summary>
    private readonly ConcurrentDictionary<TcpClient, Link> _links = new(ReferenceEqualityComparer.Instance);

    /// <summary>One open link: its thread, and its frame stream once the thread made it (all writes go through its lock).</summary>
    private sealed class Link(Thread thread)
    {
        public Thread Thread { get; } = thread;
        public volatile FrameStream? Frames;
    }
    private volatile bool _stopping;
    private int _shutDown;

    public BrainServer(IMapStore maps, BrainOptions options)
    {
        _maps = maps;
        _options = options;
        if (options.SharedRoster is not null)
        {
            _sharedRoster = options.SharedRoster;
        }
        else if (!string.IsNullOrWhiteSpace(options.RosterPath))
        {
            _sharedRoster = new RosterStore(options.RosterPath, options.RosterSize, options.RosterSeed);
            _ownsSharedRoster = true;
        }
        _director = new PopulationDirector(_sharedRoster);
    }

    internal PopulationDirector Director => _director;

    /// <summary>Each account's night across this server's matches (SessionState.cs, the individuality layers).</summary>
    private readonly SessionDirector _sessions = new();
    internal SessionDirector Sessions => _sessions;

    /// <summary>Raised on the link's thread when its body goes away.</summary>
    public event Action<World>? WorldClosed;

    /// <summary>Raised for anything worth a log line.</summary>
    public event Action<string>? Log;

    /// <summary>Starts listening and returns the port (useful when 0 was asked for).</summary>
    public int Start(IPAddress address, int port)
    {
        _listener = new TcpListener(address, port);
        _listener.Start();
        new Thread(AcceptLoop) { IsBackground = true, Name = "brain-accept" }.Start();
        if (_options.InspectPort is { } inspectPort && _inspector is null)
        {
            try
            {
                _inspector = new LiveInspector(_options.InspectAddress, inspectPort, _options.InspectWindowSeconds) { License = _options.License };
                _inspector.Log += line => Log?.Invoke(line);
                int bound = _inspector.Start();
                string host = _options.InspectAddress.Equals(IPAddress.Any) || _options.InspectAddress.Equals(IPAddress.IPv6Any) ? "this machine's address" : _options.InspectAddress.ToString();
                Log?.Invoke($"live inspector: open http://{host}:{bound}/ to watch matches as they are played");
            }
            catch (SocketException e)
            {
                // The brain plays on without it: watching is optional.
                Log?.Invoke($"live inspector could not listen on {_options.InspectAddress}:{inspectPort}: {e.Message}");
                _inspector = null;
            }
        }
        return ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    /// <summary>The live inspector's port, or null when it is off (<see cref="BrainOptions.InspectPort"/>).</summary>
    public int? InspectPort => _inspector?.Port;

    private void AcceptLoop()
    {
        try
        {
            while (!_stopping)
            {
                TcpClient client = _listener!.AcceptTcpClient();
                if (_stopping)
                {
                    client.Dispose();
                    break;
                }
                client.NoDelay = true;
                Link? link = null;
                Thread thread = new(() => RunLink(client, link!)) { IsBackground = true, Name = "brain-link" };
                link = new Link(thread);
                _links[client] = link;
                thread.Start();
            }
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException) when (_stopping)
        {
        }
    }

    private static void EmitSeatBurst(FrameStream frames, World world, IReadOnlyList<(SeatInfo Seat, RosterEntry? Regular)> burst)
    {
        List<(SeatInfo Seat, Persona Persona)> seated = new(burst.Count);
        foreach ((SeatInfo seat, RosterEntry? regular) in burst)
            seated.Add((seat, world.AddAgent(seat.Slot, seat.Team, regular)));
        foreach ((SeatInfo seat, Persona persona) in seated)
        {
            (int party, bool loneWolf, string? clanTag) = world.Mind.PartyOfSlot(seat.Slot);
            GearHabits habits = GearHabits.Of(persona);
            frames.WriteJson(MessageType.SeatTake, new SeatTake
            {
                Slot = seat.Slot,
                Name = persona.Name,
                AccountId = BotIds.BotAccountId(persona.Seed),
                // Avoid handing squad, platoon and commander seats to mute low-initiative bots when active leaders exist.
                Leadership = persona.Initiative < 0.1f ? persona.Leadership * 0.08f : persona.Leadership,
                PartyId = party >= 0 ? party : null,
                LoneWolf = loneWolf ? true : null,
                ClanTag = clanTag,
                Archetype = persona.Archetype.ToString().ToLowerInvariant(),
                Skill = persona.Skill,
                Affinities = new Dictionary<string, float>
                {
                    ["medic"] = habits.Medic,
                    ["engineer"] = habits.Engineer,
                },
            });
        }
    }

    private void RunLink(TcpClient client, Link link)
    {
        World? world = null;
        try
        {
            using FrameStream frames = new(client.GetStream());
            link.Frames = frames;
            ObserveFrame observe = new();
            ActFrame act = new();
            EventBatch events = new();
            byte[] buffer = new byte[64 * 1024];
            long faultsLogged = 0, dropsLogged = 0;
            Queue<List<(SeatInfo Seat, RosterEntry? Regular)>> pendingBursts = new();
            double nextBurstAt = 0;
            uint seatBatchSeq = 0;
            while (frames.Read(out MessageType type, out ReadOnlyMemory<byte> payload))
            {
                switch (type)
                {
                    case MessageType.Hello:
                        world = Open(frames, Json.Decode<Manifest>(payload.Span));
                        break;
                    case MessageType.Seats:
                    {
                        if (world is null)
                            break;
                        List<SeatInfo> offered = Json.Decode<SeatsMessage>(payload.Span).Slots;
                        ulong batchSeed = unchecked(_options.Seed ^ ((ulong)world.Id * 0x9E3779B97F4A7C15UL) ^ ++seatBatchSeq * 0x517CC1B727220A95UL);
                        List<(SeatInfo Seat, RosterEntry? Regular)> planned = _director.PlanSeats(world, offered, batchSeed, _options.UsePopulationDirector);
                        if (!world.CanStaggerJoins || planned.Count <= 4)
                        {
                            EmitSeatBurst(frames, world, planned);
                        }
                        else
                        {
                            List<List<(SeatInfo Seat, RosterEntry? Regular)>> bursts = PopulationDirector.ChunkForStagger(planned);
                            if (bursts.Count > 0)
                            {
                                EmitSeatBurst(frames, world, bursts[0]);
                                for (int b = 1; b < bursts.Count; b++)
                                    pendingBursts.Enqueue(bursts[b]);
                                nextBurstAt = world.Now + StaggerBurstIntervalS;
                            }
                        }
                        break;
                    }
                    case MessageType.Phase:
                        world?.OnPhase(Json.Decode<PhaseMessage>(payload.Span));
                        break;
                    case MessageType.Choice:
                        if (world?.OnChoice(Json.Decode<ChoiceMessage>(payload.Span)) is { } reply)
                            frames.WriteJson(MessageType.ChoiceReply, reply);
                        break;
                    case MessageType.LoadoutState:
                        if (world?.OnLoadoutState(Json.Decode<LoadoutStateMessage>(payload.Span)) is { } update)
                            frames.WriteJson(MessageType.LoadoutUpdate, update);
                        break;
                    case MessageType.SeatLeave:
                        world?.RemoveAgent(Json.Decode<SeatLeave>(payload.Span).Slot);
                        break;
                    case MessageType.Objectives:
                        world?.SetGoals(Json.Decode<GoalsMessage>(payload.Span));
                        if (world?.SkippedGoals is { Count: > 0 } skipped)
                            Log?.Invoke($"world {world.Id}: goals of kinds not played here, left alone: {string.Join(", ", skipped)}");
                        if (world?.SiteReport is { } sites)
                            Log?.Invoke($"world {world.Id}: {sites}");
                        break;
                    case MessageType.Players:
                        world?.SetPlayers(Json.Decode<PlayersMessage>(payload.Span));
                        break;
                    case MessageType.NavBarriers:
                        world?.SetNavBarriers(Json.Decode<NavBarriersMessage>(payload.Span));
                        break;
                    case MessageType.Event:
                    {
                        long start = Stopwatch.GetTimestamp();
                        events.Decode(payload.Span);
                        world?.OnEvents(events);
                        if (world is not null)
                            world.Stats.EventsMs += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        break;
                    }
                    case MessageType.Observe:
                    {
                        // Behind: the next one is here already, so this one is history (BrainOptions.DropStaleObserve). What lies
                        // between the two is read in its turn, before the newer one is played.
                        if (world is not null && _options.DropStaleObserve && frames.HasQueued(MessageType.Observe, barrier: MessageType.Bye))
                        {
                            world.Stats.DroppedObserveFrames++;
                            break;
                        }
                        long start = Stopwatch.GetTimestamp();
                        observe.Decode(payload.Span);
                        double decode = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        act.Tick = observe.Tick;
                        act.Count = 0;
                        act.CommandCount = 0;
                        world?.Tick(observe, act);
                        if (world is not null && world.Stats.Faults != faultsLogged)
                        {
                            // 1, 2, 4, 8 ... so a fault every tick cannot flood the log.
                            if ((world.Stats.Faults & (world.Stats.Faults - 1)) == 0)
                                Log?.Invoke($"world {world.Id}: agent fault #{world.Stats.Faults} (agent reset, match goes on): {world.LastFault}");
                            faultsLogged = world.Stats.Faults;
                        }
                        if (world is not null && world.Stats.DroppedObserveFrames >= Math.Max(1, 2 * dropsLogged))
                        {
                            // The first, then each time they have doubled: a stall shows while the match is played.
                            dropsLogged = world.Stats.DroppedObserveFrames;
                            Log?.Invoke($"world {world.Id}: falling behind, {dropsLogged} late OBSERVE frames dropped so far (slowest tick {world.Stats.TickMaxMs:F0} ms, {world.Stats.TicksOver33Ms} over 33 ms, {world.Stats.TicksOver100Ms} over 100 ms)");
                        }
                        start = Stopwatch.GetTimestamp();
                        int length = act.Encode(ref buffer);
                        frames.Write(MessageType.Act, buffer.AsSpan(0, length));
                        if (world is not null)
                        {
                            world.Stats.CodecMs += decode + Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                            if (pendingBursts.Count > 0 && world.Now >= nextBurstAt)
                            {
                                EmitSeatBurst(frames, world, pendingBursts.Dequeue());
                                nextBurstAt = world.Now + StaggerBurstIntervalS;
                            }
                            while (world.TryDequeueChoiceReply(out ChoiceReply delayedReply))
                                frames.WriteJson(MessageType.ChoiceReply, delayedReply);
                            while (world.TryDequeueBrainLeave(out int leaveSlot, out string leaveReason))
                            {
                                world.RemoveAgent(leaveSlot);
                                frames.WriteJson(MessageType.SeatLeave, new SeatLeave { Slot = leaveSlot, Reason = leaveReason });
                            }
                        }
                        break;
                    }
                    case MessageType.Bye:
                        return;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (Exception e) when (_stopping && e is ObjectDisposedException or SocketException or InvalidOperationException)
        {
            // Shutdown closed this link under its read: the world still closes below.
        }
        catch (Exception e)
        {
            Log?.Invoke($"link failed: {e}");
        }
        finally
        {
            client.Dispose();
            if (world is not null)
            {
                // Off the registry first, so no in-process query
                // (PartiesFor) reaches a closing world.
                _worlds.TryRemove(world.Id, out _);
                _director.OnMatchClosed(world, unchecked(_options.Seed ^ (ulong)world.Id * 0x9E3779B97F4A7C15UL));
                if (world.Tuning.Individuality.Enabled)
                    _sessions.EndMatch(world.Mind.SessionSeats().ToList(), world.Tuning.Individuality.Session);
                world.Close();
                if (world.RecordingError is { } error)
                    Log?.Invoke($"world {world.Id}: recording stopped: {error}");
                else if (world.RecordingPath is { } path)
                    Log?.Invoke($"world {world.Id}: recorded to {path}");
                WorldClosed?.Invoke(world);
            }
            // Last, so Shutdown's wait ends only once the world is closed.
            _links.TryRemove(client, out _);
        }
    }

    /// <summary>The number of bodies linked to this server right now.</summary>
    public int OpenLinks => _links.Count;

    /// <summary>
    /// Ends this server in order, for a process that is about to exit: stops
    /// taking bodies, sends each linked body <c>BYE</c> (spec section 3: an
    /// orderly close, either side) and closes its link, so every world closes
    /// as if its body had gone (roster written, the accounts' sessions ended,
    /// the recording flushed and closed), and waits up to
    /// <paramref name="timeout"/> for that. Then the inspector stops and a
    /// roster this server opened is closed. True when every world closed in
    /// time; false leaves the stragglers' threads running (they are
    /// background threads, so the process can still exit). Safe to call more
    /// than once; <see cref="Dispose"/> calls it.
    /// </summary>
    public bool Shutdown(TimeSpan timeout)
    {
        if (Interlocked.Exchange(ref _shutDown, 1) != 0)
            return _links.IsEmpty;
        _stopping = true;
        try { _listener?.Stop(); } catch (SocketException) { }
        long deadline = Environment.TickCount64 + (long)Math.Max(0, timeout.TotalMilliseconds);
        HashSet<TcpClient> told = new(ReferenceEqualityComparer.Instance);
        // A body accepted just before the listener stopped registers a moment
        // later: keep closing until none are left or the time is up.
        while (!_links.IsEmpty)
        {
            foreach ((TcpClient client, Link link) in _links)
            {
                if (!told.Add(client))
                    continue;
                try
                {
                    // Bye then close: the link thread's read ends, and its finally closes the world.
                    // Through the link's own stream, whose lock keeps it from cutting into an ACT.
                    link.Frames?.Write(MessageType.Bye, ReadOnlySpan<byte>.Empty);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException or SocketException)
                {
                }
                // The link's thread may have disposed its client already (Client is then null).
                try { client.Client?.Shutdown(SocketShutdown.Both); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
                try { client.Close(); } catch (ObjectDisposedException) { }
            }
            long left = deadline - Environment.TickCount64;
            if (left <= 0)
                break;
            foreach ((_, Link link) in _links)
            {
                Thread thread = link.Thread;
                if (thread.ManagedThreadId == Environment.CurrentManagedThreadId)
                    continue;
                if (!thread.Join((int)Math.Clamp(deadline - Environment.TickCount64, 0, 50)))
                    break;
            }
        }
        bool clean = _links.IsEmpty;
        if (!clean)
            Log?.Invoke($"shutdown: {_links.Count} link(s) still closing after {timeout.TotalSeconds:0.#} s");
        _inspector?.Dispose();
        // Only once the worlds are closed: each one writes its match to the roster as it closes.
        if (_ownsSharedRoster && clean)
            _sharedRoster?.Dispose();
        return clean;
    }

    private World? Open(FrameStream frames, Manifest manifest)
    {
        Welcome welcome = new() { WorldId = Interlocked.Increment(ref _nextWorld) };
        List<string> wrong = manifest.Problems();
        GridMap? map = null;
        if (wrong.Count == 0)
        {
            IGenreModule[] modules = _options.ModulesFor(manifest);
            ControlIntake controls = new(manifest, modules);
            welcome.Accepted.AddRange(controls.Played.Select(m => "control_mode:" + m));
            welcome.Rejected.AddRange(controls.NotPlayed.Select(m => "control_mode:" + m));
            welcome.Rejected.AddRange(controls.OtherEyes.Select(m => "perception:" + m));
            foreach (string goal in manifest.GoalKinds)
                (ObjectiveInfo.Plays(goal) || modules.Any(m => m.PlaysGoal(goal)) ? welcome.Accepted : welcome.Rejected).Add("goal:" + goal);
            foreach (string capability in manifest.Capabilities)
                (capability is "brain_seat_leave" or "staggered_joins" ? welcome.Accepted : welcome.Rejected).Add("capability:" + capability);
            if (manifest.Space.Map is not { } wanted)
            {
                map = CourseIntake.Of(manifest.Space)?.Ground ?? TrackIntake.Of(manifest.Space)?.Ground; // told in full: it needs no package
                if (map is null)
                    wrong.Add("space has no map, no course and no track: this brain finds its way by one of them");
            }
            else if ((map = _maps.Find(wanted.Id, wanted.Hash)) is null)
                wrong.Add($"no map package for {wanted.Id} ({wanted.Hash})");
            if (!controls.Any)
                wrong.Add("no control mode this build can drive");
        }
        welcome.MapLoaded = map is not null && wrong.Count == 0; // what a body goes by: there is a match to play
        World? world = null;
        if (wrong.Count > 0 || map is null)
        {
            welcome.Errors = wrong;
            Log?.Invoke($"{manifest.Title}: not opened: {string.Join("; ", wrong)}");
        }
        else
        {
            BrainOptions worldOptions = _options.CloneForServerWorld(_sharedRoster, _sessions);
            worldOptions.Live = _inspector?.Open(welcome.WorldId, manifest.Title, manifest.Build, map.Id);
            world = new World(welcome.WorldId, manifest, map, worldOptions);
            _worlds[world.Id] = world; // served here from now until the link's finally takes it off
        }
        frames.WriteJson(MessageType.Welcome, welcome);
        if (world is not null)
            Log?.Invoke($"world {world.Id}: {manifest.Title} {manifest.Build} on {map!.Id}"
                + (world.RecordingPath is { } path ? $", recording to {path}" : world.RecordingError is { } error ? $", not recording: {error}" : ""));
        return world;
    }

    /// <summary>
    /// Who parties with whom in one of this server's own worlds: slot →
    /// party id (−1 for a solo) and slot → lone wolf, as seated
    /// (<see cref="MindSystem.PartySnapshot"/>). The body asks this in process,
    /// over no wire, to put a party in one squad and to respawn near its
    /// living mates. Null when the world is not this server's: with an
    /// external BrainHost the world lives in another process, nothing is
    /// registered here, and the body keeps today's behaviour — no squad
    /// grouping, no party-aware spawn.
    /// </summary>
    public WorldParties? PartiesFor(int worldId) =>
        _worlds.TryGetValue(worldId, out World? world) ? world.Mind.PartySnapshot() : null;

    /// <summary>The shared roster's size, for the sandbox's report: regulars kept and relationships carried; null with no roster.</summary>
    public (int Regulars, int Relations)? RosterSummary() =>
        _sharedRoster is { } roster ? (roster.PersonaCount(), roster.RelationCount()) : null;

    /// <summary>
    /// <see cref="Shutdown"/> with five seconds for the open worlds to close.
    /// Before 2026-12-14 this disposed the roster under worlds still playing,
    /// and each of them failed to write its match when it closed.
    /// </summary>
    public void Dispose() => Shutdown(TimeSpan.FromSeconds(5));
}
