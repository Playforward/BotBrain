using System.Diagnostics;
using BotBrain.BodyKit;
using BotBrain.Core;
using BotBrain.Protocol;

namespace BotBrain.Sandbox;

internal sealed class RunResult
{
    public int Ticks;
    public double SimMsPerTick;
    public double WallSeconds;
    public int LateTicks;
    public int FirstLateTick = -1, LastLateTick = -1;
    public int SeatsTaken;
    public Welcome? Welcome;
}

/// <summary>
/// Connects a simulation as a game body over BotBrain.BodyKit.AttachClient.
/// Event-driven seat lifecycle in real-time mode; lockstep wait for fast
/// deterministic test runs.
/// </summary>
internal sealed class BodyLink(string host, int port, Func<int, WorldParties?>? parties = null)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<int, int> _wireParties = [];
    private volatile bool _closed;

    public RunResult Run(Simulation sim, int ticks, bool lockstep)
    {
        using AttachClient client = new();
        RunResult result = new();
        int seatsTaken = 0;

        client.SeatTaken += take =>
        {
            lock (_gate)
            {
                sim.SetName(take.Slot, take.Name);
                sim.SetClanTag(take.Slot, take.ClanTag);
                sim.SetLeadership(take.Slot, take.Leadership);
                if (take.PartyId is { } partyId && partyId >= 0)
                    _wireParties[take.Slot] = partyId;
                Interlocked.Increment(ref seatsTaken);
            }
        };
        client.SeatLeft += leave =>
        {
            lock (_gate)
                sim.HandleSeatLeave(leave.Slot, leave.Reason);
        };
        client.ChoiceReplied += reply =>
        {
            lock (_gate)
                sim.ApplyChoice(reply);
        };
        client.ActReceived += act =>
        {
            lock (_gate)
                sim.ApplyAct(act);
        };
        client.Disconnected += _ => _closed = true;

        result.Welcome = client.Connect(host, port, sim.BuildManifest());
        client.SendSeats(sim.BuildSeats());

        if (result.Welcome.MapLoaded)
        {
            if (lockstep)
            {
                if (!client.WaitForSeats(sim.BotCount, 10_000))
                    throw new InvalidOperationException("expected SEAT_TAKE");
            }
            else
            {
                client.WaitForSeats(sim.BotCount, 500);
            }
        }
        result.SeatsTaken = Volatile.Read(ref seatsTaken);

        Dictionary<int, int> wirePartiesSnapshot;
        lock (_gate)
            wirePartiesSnapshot = new Dictionary<int, int>(_wireParties);
        sim.Leaders?.Appoint(sim, wirePartiesSnapshot.Count > 0 ? wirePartiesSnapshot : parties?.Invoke(result.Welcome.WorldId)?.PartyOf);
        client.SendObjectives(sim.BuildObjectives());
        PlayersMessage humanPlayers = sim.BuildPlayers();
        if (humanPlayers.Players.Count > 0)
            client.SendPlayers(humanPlayers);

        sim.OfferFirstLoadouts();
        int offered = sim.PendingChoices.Count;
        SendChoices(client, sim);
        if (result.Welcome.MapLoaded && offered > 0)
        {
            if (!client.WaitForChoiceReplies(offered, 10_000)) // real time too: 255 first loadouts take the brain over 1 s (2026-12-21)
                throw new InvalidOperationException("expected CHOICE_REPLY");
        }
        lock (_gate)
            sim.EquipStanding();
        client.SendPhase(new PhaseMessage { Phase = "live" });

        ObserveFrame observe = new();
        EventBatch events = new();
        byte[] buffer = new byte[64 * 1024];
        long simTicks = 0;
        Stopwatch wall = Stopwatch.StartNew();
        for (int t = 0; t < ticks && !_closed && !sim.Over; t++)
        {
            long start = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                if (!lockstep && t > 1)
                {
                    foreach (SimPlayer p in sim.Players)
                    {
                        if (p.Kind == PlayerKind.Bot && p.Alive && p.LastActTick + 4 < sim.Tick)
                        {
                            result.LateTicks++;
                            if (result.FirstLateTick < 0)
                                result.FirstLateTick = t;
                            result.LastLateTick = t;
                            break;
                        }
                    }
                }
                sim.Step();
                sim.FillObserve(observe);
                sim.FillEvents(events);
                SendChoices(client, sim);
            }
            simTicks += Stopwatch.GetTimestamp() - start;

            client.SendEvents(events, ref buffer);
            if (lockstep)
                client.PrepareActWait();
            client.SendObserve(observe, ref buffer);

            if (lockstep)
            {
                if (!client.WaitForActTick(observe.Tick, 10_000) || _closed)
                    throw new TimeoutException($"no ACT for tick {observe.Tick}");
            }
            else
            {
                double due = (t + 1) * 1000.0 / Simulation.TickHz;
                double wait = due - wall.Elapsed.TotalMilliseconds;
                if (wait > 0)
                    Thread.Sleep(TimeSpan.FromMilliseconds(wait));
            }
            result.Ticks++;
        }
        result.WallSeconds = wall.Elapsed.TotalSeconds;
        result.SimMsPerTick = Stopwatch.GetElapsedTime(0, simTicks).TotalMilliseconds / Math.Max(1, result.Ticks);
        result.SeatsTaken = Volatile.Read(ref seatsTaken);
        if (sim.Over && sim.SendPostMatchOnOver)
            client.SendPhase(new PhaseMessage { Phase = "post_match" });
        lock (_gate)
            sim.FillFinalScoreEvents(events);
        client.SendEvents(events, ref buffer);
        return result;
    }

    /// <summary>Loadout choices and phases the match raised, sent before the tick's observation.</summary>
    private static void SendChoices(AttachClient client, Simulation sim)
    {
        if (sim.PendingNavBarriers is { } barriers)
        {
            client.SendNavBarriers(barriers);
            sim.PendingNavBarriers = null;
        }
        foreach (ChoiceMessage choice in sim.PendingChoices)
            client.SendChoice(choice);
        sim.PendingChoices.Clear();
        foreach (PhaseMessage phase in sim.PendingPhases)
            client.SendPhase(phase);
        sim.PendingPhases.Clear();
    }
}
