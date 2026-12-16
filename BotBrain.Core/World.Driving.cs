using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// At the wheel: the <c>drive</c> control mode (ATTACH-PROTOCOL 6.1, 6.4;
/// V2 "simple driving", 2026-11-30). A vehicle of its side with nobody at
/// the wheel, far from where its team's business is, gets a driver: one of
/// the riders spawned into it, or a bot on foot close by, by its
/// <see cref="Persona.DriveLove"/>. The driver waits a moment for
/// passengers, then drives a route fit for the hull toward the objective its
/// team should take (or hold, under threat), spread so the team's vehicles
/// do not all go to one, and parks short of it where the objective cannot
/// see it. There it gets out, or takes the gun. Axis 0 is the wheel and axis
/// 1 the pedals; the body (or the game) moves the vehicle. A vehicle that
/// carries a team's respawns (a spawn point that moves) thus brings them
/// near the fight. Every number here is [guess] unless marked.
/// </summary>
public sealed partial class World
{
    /// <summary>Handling for a vehicle class whose body gives none.</summary>
    private static readonly DriveSpec DefaultDrive = new();

    /// <summary>A vehicle further than this (straight) from every objective its team has business at is worth driving, metres.</summary>
    private const float DriveWorthM = 110f;
    /// <summary>How close on foot a bot thinks of taking a free wheel, metres.</summary>
    private const float WheelSearchRange = 25f;
    /// <summary>Another bot asked for this wheel this recently: leave it to them, seconds.</summary>
    private const double WheelClaimS = 4;

    private DriveSpec DriveOf(VehicleClass c) => c.Spec.Drive ?? DefaultDrive;

    private static int DriverSeat(VehicleClass c)
    {
        for (int s = 0; s < c.Role.Count; s++)
            if (c.Role[s] == "driver" && c.Mode[s] == ControlMode.Drive)
                return s;
        return -1;
    }

    /// <summary>A vehicle a bot could take the wheel of: it moves, has a free driver's seat, is alive, and nobody has just asked for it.</summary>
    private bool WheelFree(VehicleState v) =>
        _driveMode && v.Class.Spec.Moves && VehicleAlive(v) && DriverSeat(v.Class) is int seat and >= 0 && v.Occupant[seat] < 0
        && _now - v.WheelClaimAt > WheelClaimS;

    private bool _driveMode;

    /// <summary>
    /// Where a team's vehicles go: the objectives it has to take or stop (1);
    /// only when there is none of those, the ones it holds under threat or is
    /// still securing (0.5). A vehicle parked by its own post makes that post
    /// a fortress with a spawn beside it (sandbox, Sver: six of a side's eight
    /// APCs sat by the post they had taken, and the posts stopped changing
    /// hands), so taking comes first.
    /// </summary>
    private float Business(int site, byte team)
    {
        Stance stance = StanceOf(site, team);
        if (stance is Stance.Take or Stance.Stop)
            return 1f;
        if (stance is not (Stance.Hold or Stance.Guard))
            return 0f;
        for (int i = 0; i < _sites.Length; i++)
            if (StanceOf(i, team) is Stance.Take or Stance.Stop)
                return 0f;
        return 0.5f;
    }

    /// <summary>
    /// The <c>carry</c> objective that names this vehicle (2026-12-02: MAG's
    /// Acquisition transports), -1 for none. Such a vehicle is driven only to
    /// bring it in, and only while its side can: the objective is not its
    /// side's, not locked, and what it needs is held (stance Take).
    /// </summary>
    private int CarrySiteOf(VehicleState v)
    {
        for (int i = 0; i < _sites.Length; i++)
            if (_sites[i].Carry == v.Id)
                return i;
        return -1;
    }

    private bool Deliverable(VehicleState v, out int site)
    {
        site = CarrySiteOf(v);
        return site >= 0 && v.EntityIndex >= 0 && StanceOf(site, _entities[v.EntityIndex].Team) == Stance.Take;
    }

    /// <summary>Whether a vehicle stands far from every objective its team's vehicles should go to, so driving it there is worth it.</summary>
    private bool DriveWorth(VehicleState v)
    {
        if (_sites.Length == 0 || v.EntityIndex < 0)
            return false;
        if (CarrySiteOf(v) >= 0)
            return Deliverable(v, out int carry) && Vector2.Distance(Flat(VehicleAt(v)), _sites[carry].Position) > _sites[carry].Radius;
        byte team = _entities[v.EntityIndex].Team;
        Vector2 at = Flat(VehicleAt(v));
        bool any = false;
        for (int i = 0; i < _sites.Length; i++)
        {
            if (Business(i, team) <= 0)
                continue;
            any = true;
            if (Vector2.Distance(at, _sites[i].Stand) < DriveWorthM)
                return false;
        }
        return any;
    }

    // ---- taking the wheel --------------------------------------------------

    /// <summary>A rider in a vehicle nobody drives, far from the fight, may climb into the driver's seat: one roll per seat.</summary>
    private bool RiderTakesWheel(Agent a, VehicleState v)
    {
        if (a.WheelDecided || _now - a.SeatedAt < 0.3)
            return false;
        if (!WheelFree(v) || !DriveWorth(v))
            return false;
        a.WheelDecided = true;
        // [guess] Most rides with a free wheel find a driver soon: a few riders, each with this chance.
        // A vehicle to bring in is the whole point of the ride: someone takes it nearly always.
        if (a.SimRng.NextFloat() >= (CarrySiteOf(v) >= 0 ? 0.85f : 0.15f + 0.7f * a.P.DriveLove))
            return false;
        AskSeat(a, v.Id, DriverSeat(v.Class));
        v.WheelClaimAt = _now;
        Stats.WheelAsksRiding++;
        return true;
    }

    /// <summary>How much a bot on foot wants the free wheel of a vehicle close by (0: not at all).</summary>
    private float WheelWant(Agent a, VehicleState v, float distance)
    {
        if (distance > WheelSearchRange || !WheelFree(v) || !DriveWorth(v))
            return 0;
        // [guess] A vehicle to bring in (a hacked transport) draws anyone near it, not only those who like driving.
        float love = CarrySiteOf(v) >= 0 ? MathF.Max(0.75f, a.P.DriveLove) : a.P.DriveLove;
        return love * 1.2f * (1f - 0.5f * distance / WheelSearchRange) * VehicleDevoteeMult(a); // a vehicle devotee's pull (World.Agendas.cs)
    }

    /// <summary>Riders wait for a vehicle that has a driver, or one coming, before giving up on it.</summary>
    private bool DriverComing(VehicleState v) => HasDriver(v) || _now - v.WheelClaimAt < WheelClaimS;

    // ---- deciding the drive -------------------------------------------------

    private void StartDriving(Agent a, uint vehicle)
    {
        Stats.DriverSeats++;
        a.ClearDrive();
        a.SeatedAt = _now;
        SetGoal(a, Goal.Drive);
        a.SeatVehicleId = vehicle;
        a.MountVehicle = 0;
        a.WheelDecided = true;
        a.DrivePhase = DrivePhase.None;
    }

    /// <summary>
    /// The driver's decision: plan the drive (where to, where to park), wait
    /// a moment for passengers, drive, and once parked get out or take the gun.
    /// Gives up when the vehicle is about to go, or it keeps getting stuck.
    /// </summary>
    private void DecideDriving(Agent a, VehicleState v, Vector2 position)
    {
        SetGoal(a, Goal.Drive);
        if (_now - a.SeatAskedAt < 1.5)
            return; // a seat change asked for: wait for it
        ref EntityRecord vehicle = ref _entities[v.EntityIndex];
        float health = vehicle.Health / 254f;
        if (vehicle.Health != 255 && health < 0.25f && _now - v.HurtAt < 3)
        {
            GetOff(a, GunLeave.Losing);
            return;
        }
        switch (a.DrivePhase)
        {
            case DrivePhase.None:
                if (_now - a.SeatedAt < 0.5)
                    return; // settling in
                if (a.HasDrivePark)
                {
                    // [guess] A patient driver waits longer for passengers; a full vehicle goes at once.
                    // A vehicle to bring in goes sooner: the other side is on its way to stop it.
                    a.DriveBoardUntil = _now + (CarrySiteOf(v) >= 0 ? 1.0 + 2 * PatienceShare(a) * a.SimRng.NextFloat()
                        : 1.5 + 6 * PatienceShare(a) * a.SimRng.NextFloat());
                    a.DrivePhase = DrivePhase.Boarding;
                    return;
                }
                if (a.DriveJob is null && !a.DriveNoPlan)
                    RequestDrive(a, v);
                // Nowhere worth going (or no way there): out again after a moment.
                if (a.DriveJob is null && _now - a.SeatedAt > 3)
                    LeaveWheel(a, v);
                return;
            case DrivePhase.Boarding:
                if (_now >= a.DriveBoardUntil)
                {
                    if (!a.DriveBuddyWaitExtended && Aboard(v) < v.Occupant.Length && HasApproachingBuddy(a, v, 28f))
                    {
                        a.DriveBuddyWaitExtended = true;
                        a.DriveBoardUntil = _now + a.SimRng.Range(3f, 5f);
                        return;
                    }
                    a.DrivePhase = DrivePhase.Going;
                    return;
                }
                if (Aboard(v) >= 6)
                    a.DrivePhase = DrivePhase.Going;
                return;
            case DrivePhase.Going:
                if (a.DriveNeedsReroute && a.DriveJob is null)
                {
                    if (a.HasDrivePark)
                        RequestReroute(a, VehicleAt(v), DriveOf(v.Class), urgent: true);
                    else
                        RequestDrive(a, v);
                    return;
                }
                if (a.DriveStucks >= 2 && BlockingEnemyStructure(vehicle.Team, Flat(VehicleAt(v)), 20f) is int blocker and >= 0)
                {
                    // Stopped by an enemy roadblock or gate: get out and blow it up rather than wedging here.
                    Stats.DrivesGivenUp++;
                    Park(a, v, meant: false);
                    a.ChargeSite = blocker;
                    a.ChargeDefuse = false;
                    a.NextChargeThinkAt = _now;
                    a.NeedsDecision = true;
                    return;
                }
                if (a.DriveStucks >= 6)
                {
                    Stats.DrivesGivenUp++;
                    Park(a, v, meant: false);
                    return;
                }
                // The objective was won (or lost) on the way: drive on to the next, or stop here if it is near.
                if (a.DriveSite >= 0 && Business(a.DriveSite, vehicle.Team) <= 0 && _now - a.DrivePlannedAt > 3 && a.DriveJob is null)
                {
                    a.DriveNoPlan = false;
                    if (!DriveWorth(v) || !RequestDrive(a, v))
                        Park(a, v, meant: false);
                    else
                        a.DrivePlannedAt = _now; // driving on along the old route until the new one comes
                    return;
                }
                if (a.DriveNoPlan)
                {
                    a.DriveNoPlan = false;
                    Park(a, v, meant: false); // no way on to the next
                    return;
                }
                // Bringing it in: stopped is not enough, it must be inside the objective's reach.
                float stopWithin = a.DriveSite >= 0 && _sites[a.DriveSite].Carry == v.Id ? MathF.Min(5f, 0.7f * _sites[a.DriveSite].Radius) : 5f;
                bool inside = a.DriveSite >= 0 && _sites[a.DriveSite].Carry == v.Id
                    ? Vector2.Distance(Flat(VehicleAt(v)), _sites[a.DriveSite].Position) < stopWithin
                    : Vector2.Distance(Flat(VehicleAt(v)), Flat(a.DrivePark)) < stopWithin;
                if (!a.HasDrivePark || (inside && VehicleSpeed(v) < 1.5f))
                {
                    Park(a, v, meant: a.HasDrivePark);
                    return;
                }
                // Getting nowhere (held up, going round and round, pushing gently at something): after a while back
                // off and route again, and in the end give it up [guess: 10 m in 25 s].
                float left = Vector2.Distance(Flat(VehicleAt(v)), Flat(a.DrivePark));
                if (left < a.DriveBest - 10f || double.IsNaN(a.DriveBestAt))
                {
                    a.DriveBest = left;
                    a.DriveBestAt = _now;
                }
                else if (_now - a.DriveBestAt > 25)
                {
                    a.DriveBestAt = _now;
                    a.DriveBest = left;
                    a.DriveStucks += 2;
                    Stats.DriveStalls++;
                    a.DriveReverseUntil = _now + a.SimRng.Range(1.5f, 2.5f);
                }
                return;
            case DrivePhase.Parked:
                // [guess] A beat at the wheel, then out to fight, or onto the gun for the gun-lovers.
                if (_now - a.DriveParkedAt < 1 + 2 * PatienceShare(a))
                    return;
                int gun = FreeGunSeat(v);
                if (gun >= 0 && a.SimRng.NextFloat() < 0.6f * a.P.GunLove)
                {
                    AskSeat(a, v.Id, gun);
                    Stats.DriversToGun++;
                    return;
                }
                LeaveWheel(a, v);
                return;
        }
    }

    /// <summary>Patience (a temperament around 0) as a share, 0 to 1.</summary>
    private static float PatienceShare(Agent a) => Math.Clamp(0.5f + 0.25f * a.P.Patience, 0f, 1f);

    private void LeaveWheel(Agent a, VehicleState v)
    {
        if (_now - a.SeatAskedAt < 1.5)
            return;
        Stats.DriversOut++;
        GetOff(a, GunLeave.Stopped);
    }

    private void Park(Agent a, VehicleState v, bool meant)
    {
        a.DrivePhase = DrivePhase.Parked;
        a.DriveParkedAt = _now;
        a.DrivePath.Clear();
        if (meant)
        {
            Stats.DrivesParked++;
            if (a.DriveSite >= 0)
                Stats.ParkDistanceSum += Vector2.Distance(Flat(VehicleAt(v)), _sites[a.DriveSite].Stand);
        }
    }

    private int Aboard(VehicleState v)
    {
        int n = 0;
        foreach (int o in v.Occupant)
            if (o >= 0)
                n++;
        return n;
    }

    private bool HasApproachingBuddy(Agent driver, VehicleState v, float maxRange)
    {
        Vector2 at = Flat(VehicleAt(v));
        float r2 = maxRange * maxRange;
        for (int i = 0; i < _entityCount; i++)
        {
            if (_entitySeenTick[i] != _tick)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (e.Kind != EntityKind.Player || e.Team != driver.Team || (e.Flags & EntityFlags.Alive) == 0 || i == driver.EntityIndex || e.Parent != 0)
                continue;
            bool buddy = (driver.Party >= 0 && _agentOfEntity[i] >= 0 && _agents[_agentOfEntity[i]].Party == driver.Party)
                || EdgeOf(driver, e.Id, RelationKind.Friend) >= 0.4f;
            if (!buddy)
                continue;
            Vector2 p = new(e.X, e.Y);
            if (Vector2.DistanceSquared(p, at) > r2)
                continue;
            if (_agentOfEntity[i] >= 0 && _agents[_agentOfEntity[i]].MountVehicle == v.Id)
                return true;
            Vector2 vel = new(e.Vx, e.Vy);
            if (vel.LengthSquared() > 1f && Vector2.Dot(Vector2.Normalize(at - p), Vector2.Normalize(vel)) > 0.3f)
                return true;
        }
        return false;
    }

    private float VehicleSpeed(VehicleState v)
    {
        ref EntityRecord e = ref _entities[v.EntityIndex];
        return MathF.Sqrt(e.Vx * e.Vx + e.Vy * e.Vy);
    }

    /// <summary>
    /// Asks for a drive: the objectives with the team's business, best first
    /// (near, and not already served by another of its vehicles: a savvy
    /// driver spreads them more), worked out on a worker thread from a
    /// snapshot (<see cref="ComputeDrive"/>): a route search on a big level
    /// takes tens to hundreds of milliseconds, which the brain's tick cannot
    /// spend. The answer is taken <see cref="DriveJobTicks"/> ticks later,
    /// waited for only if it is not ready, so a match plays the same each
    /// time. False when there is nothing to ask.
    /// </summary>
    private bool RequestDrive(Agent a, VehicleState v)
    {
        if (_closed || _sites.Length == 0 || _pathBudget <= 1 || a.DriveJob is not null)
            return false;
        CancellationToken ct;
        try
        {
            ct = _cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        byte team = _entities[v.EntityIndex].Team;
        Vector3 from = VehicleAt(v);
        DriveSpec drive = DriveOf(v.Class);
        if (CarrySiteOf(v) >= 0)
        {
            // Bringing it in: straight to the objective itself, no parking short (2026-12-02).
            if (!Deliverable(v, out int carry))
                return false;
            Vector3 into = new(_sites[carry].Stand, _sites[carry].StandZ);
            float halfWidth = drive.WidthM / 2;
            int nodes = _options.MaxPathNodes;
            GridMap routeMap = _map;
            NavOverlaySnapshot? carryOverlay = NavOverlay;
            _pathBudget--;
            Stats.PathRequests++;
            a.DriveJobStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            a.DriveJobOverlayVersion = carryOverlay?.Version ?? 0;
            a.DriveJob = System.Threading.Tasks.Task.Run(() =>
            {
                if (ct.IsCancellationRequested)
                    return null;
                List<Vector3> path = [];
                bool found = routeMap.Nav is { } nav ? nav.VehicleRoute(from, into, halfWidth, path, ct, carryOverlay) : routeMap.FindPath(from, into, path, nodes, ct, carryOverlay);
                return !ct.IsCancellationRequested && found && path.Count > 0 ? new DrivePlan(carry, into, path) : null;
            }, ct);
            a.DriveJobTick = _tick + DriveJobTicks;
            a.DriveJobReroute = false;
            Stats.CarryDrives++;
            return true;
        }
        List<(int Site, float Score)> order = [];
        for (int i = 0; i < _sites.Length; i++)
        {
            float business = Business(i, team);
            if (business <= 0)
                continue;
            int served = 0;
            foreach (VehicleState other in _vehicleList)
                if (other != v && VehicleAlive(other) && other.DriveSite == i && _entities[other.EntityIndex].Team == team)
                    served++;
            order.Add((i, Vector2.Distance(Flat(from), _sites[i].Stand) + (business < 1 ? 80f : 0f)
                + served * (60f + 120f * a.P.Savvy) + 40f * a.SimRng.NextFloat()));
        }
        if (order.Count == 0)
            return false;
        order.Sort((x, y) => x.Score.CompareTo(y.Score));
        DriveTarget[] targets = [.. order.Take(2).Select(o => new DriveTarget(o.Site, new Vector3(_sites[o.Site].Stand, _sites[o.Site].StandZ),
            new Vector3(_sites[o.Site].Position, _sites[o.Site].Height + EyeHeight)))];
        List<Vector2> others = [];
        foreach (VehicleState other in _vehicleList)
            if (other != v && VehicleAlive(other))
                others.Add(Flat(VehicleAt(other)));
        float want = 40f + 35f * a.P.DriveCare - 12f * a.P.Aggression;
        _pathBudget -= 2;
        Stats.PathRequests += 2 * targets.Length;
        GridMap map = _map;
        NavOverlaySnapshot? overlay = NavOverlay;
        int maxNodes = _options.MaxPathNodes;
        a.DriveJobStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        a.DriveJobOverlayVersion = overlay?.Version ?? 0;
        a.DriveJob = System.Threading.Tasks.Task.Run(() => ComputeDrive(map, overlay, from, targets, want, drive.WidthM / 2, [.. others], maxNodes, ct), ct);
        a.DriveJobTick = _tick + DriveJobTicks;
        a.DriveJobReroute = false;
        return true;
    }

    /// <summary>A route again to the same parking spot from where the vehicle is (after backing off), on the worker thread.</summary>
    private void RequestReroute(Agent a, Vector3 at, DriveSpec drive, bool urgent = false)
    {
        if (_closed || a.DriveJob is not null || !a.HasDrivePark || (!urgent && _pathBudget <= 0))
            return;
        CancellationToken ct;
        try
        {
            ct = _cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!urgent)
            _pathBudget--;
        Stats.PathRequests++;
        GridMap map = _map;
        NavOverlaySnapshot? overlay = NavOverlay;
        Vector3 park = a.DrivePark;
        int site = a.DriveSite, maxNodes = _options.MaxPathNodes;
        float half = drive.WidthM / 2;
        a.DriveJobStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        a.DriveJobOverlayVersion = overlay?.Version ?? 0;
        a.DriveJob = System.Threading.Tasks.Task.Run(() =>
        {
            if (ct.IsCancellationRequested)
                return null;
            List<Vector3> path = [];
            bool found = map.Nav is { } nav ? nav.VehicleRoute(at, park, half, path, ct, overlay) : map.FindPath(at, park, path, maxNodes, ct, overlay);
            return !ct.IsCancellationRequested && found && path.Count > 0 ? new DrivePlan(site, park, path) : null;
        }, ct);
        a.DriveJobTick = _tick + (urgent ? _tuning.Navigation.UrgentDriveRerouteTicks : DriveJobTicks);
        a.DriveJobReroute = true;
    }

    /// <summary>How long after asking a driver takes up its plan: 1.5 s [guess: a person looks at the map; long enough for the worker on a big level].</summary>
    private const uint DriveJobTicks = 45;
    /// <summary>[guess] Extra ticks and wall seconds to wait past DriveJobTick before abandoning a pending background drive job.</summary>
    private const uint DriveJobMaxWaitTicks = 150;
    private const double DriveJobMaxWallSeconds = 5.0;

    /// <summary>
    /// Takes up a plan asked for, once its tick has come and the worker has finished:
    /// a drive (route, parking spot, objective) or, after backing off, a fresh route.
    /// Non-blocking on the tick thread; abandons jobs that exceed both the tick and wall budgets.
    /// </summary>
    private void CollectDrive(Agent a, VehicleState v)
    {
        if (a.DriveJob is not { } job || _tick < a.DriveJobTick)
            return;
        if (!job.IsCompleted)
        {
            bool timedOut = _tick >= a.DriveJobTick + _tuning.Driving.DriveJobMaxWaitTicks
                && System.Diagnostics.Stopwatch.GetElapsedTime(a.DriveJobStartedAt).TotalSeconds >= _tuning.Driving.DriveJobMaxWallSeconds;
            if (!timedOut)
                return;
            _ = job.ContinueWith(static t => _ = t.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
            a.DriveJob = null;
            if (!a.DriveJobReroute)
            {
                Stats.PathFailures++;
                a.DriveNoPlan = true;
            }
            return;
        }
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        DrivePlan? plan = null;
        if (job.IsFaulted)
            _ = job.Exception;
        else if (!job.IsCanceled)
            plan = job.Result; // already completed: non-blocking
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Stats.DrivePlanMs += ms;
        Stats.DrivePlanMsMax = Math.Max(Stats.DrivePlanMsMax, ms);
        a.DriveJob = null;
        if (a.DriveJobOverlayVersion != (NavOverlay?.Version ?? 0))
        {
            a.DriveNeedsReroute = true;
            a.NeedsDecision = true;
            return;
        }
        if (a.DriveJobReroute)
        {
            a.DriveNeedsReroute = false;
            if (plan is not null && a.HasDrivePark)
            {
                a.DrivePath.Clear();
                a.DrivePath.AddRange(plan.Path);
                EndAtPark(a);
                a.DrivePathIndex = 0;
            }
            else if (a.HasDrivePark)
            {
                a.DriveNoPlan = true;
            }
            return;
        }
        if (plan is null)
        {
            Stats.PathFailures++;
            a.DriveNoPlan = true;
            return;
        }
        a.DrivePath.Clear();
        a.DrivePath.AddRange(plan.Path);
        a.DrivePark = plan.Park;
        a.HasDrivePark = true;
        EndAtPark(a);
        a.DriveSite = plan.Site;
        v.DriveSite = plan.Site;
        a.DrivePathIndex = 0;
        a.DrivePlannedAt = _now;
        a.DriveStucks = 0;
        a.DriveStuckSince = double.NaN;
        a.DriveBestAt = double.NaN;
        a.DriveNoPlan = false;
        a.DriveNeedsReroute = false;
        Stats.DrivesPlanned++;
    }

    private static void EndAtPark(Agent a)
    {
        // A route that got only part of the way (the search's budget ran out) parks where it ends.
        if (Vector2.Distance(Flat(a.DrivePath[^1]), Flat(a.DrivePark)) < 3f)
            a.DrivePath[^1] = a.DrivePark;
        else
            a.DrivePark = a.DrivePath[^1];
    }

    /// <summary>An objective to drive toward: its index, where one stands to work it, and its eye (for out-of-sight parking).</summary>
    private readonly record struct DriveTarget(int Site, Vector3 Stand, Vector3 Eye);

    /// <summary>
    /// The plan, worked out on a worker thread from a snapshot (nothing of the
    /// world's is touched; the map's queries are safe from several threads):
    /// for each objective in turn, the way people walk there, a parking spot
    /// on it 30 to 75 m short (<paramref name="want"/>, scored toward that
    /// distance, out of the objective's sight, with room for the hull, clear
    /// of the other vehicles), and a route fit for the hull to the spot.
    /// </summary>
    private static DrivePlan? ComputeDrive(GridMap map, NavOverlaySnapshot? overlay, Vector3 from, DriveTarget[] targets, float want, float halfWidth, Vector2[] others, int maxNodes, CancellationToken ct)
    {
        List<Vector3> walk = [];
        foreach (DriveTarget target in targets)
        {
            if (ct.IsCancellationRequested)
                return null;
            if (!map.FindPath(from, target.Stand, walk, maxNodes, ct, overlay) || walk.Count == 0)
                continue;
            if (ChooseParking(map, overlay, walk, from, target, want, halfWidth + 0.6f, others, ct) is not { } park)
                continue;
            List<Vector3> path = [];
            bool found = map.Nav is { } nav ? nav.VehicleRoute(from, park, halfWidth, path, ct, overlay) : map.FindPath(from, park, path, maxNodes, ct, overlay);
            if (!ct.IsCancellationRequested && found && path.Count > 0)
                return new DrivePlan(target.Site, park, path);
        }
        return null;
    }

    private static Vector3? ChooseParking(GridMap map, NavOverlaySnapshot? overlay, List<Vector3> route, Vector3 from, DriveTarget target, float want, float room, Vector2[] others, CancellationToken ct)
    {
        Vector2 post = Flat(target.Eye);
        float best = float.MaxValue;
        Vector3 bestAt = default;
        Vector3 previous = from;
        foreach (Vector3 corner in route)
        {
            if (ct.IsCancellationRequested)
                return null;
            float length = Vector3.Distance(previous, corner);
            for (float s = 0; s <= length; s += 5f)
            {
                Vector3 at = length > 0 ? Vector3.Lerp(previous, corner, s / length) : corner;
                float d = Vector2.Distance(Flat(at), post);
                if (d < 25f || d > want + 45f)
                    continue;
                float cost = MathF.Abs(d - want);
                if (cost >= best)
                    continue;
                if (overlay is { IsEmpty: false } && overlay.PointBlocked(at, room))
                    continue;
                if (map.Nav is { } nav && nav.Clearance(at, room) < room - 0.01f)
                    continue; // no room for the hull here
                if (map.LineOfSight(target.Eye, at + new Vector3(0, 0, 2f)))
                    cost += 25f; // the objective would see it
                foreach (Vector2 other in others)
                    if (Vector2.DistanceSquared(other, Flat(at)) < 10f * 10f)
                        cost += 30f; // room for each
                if (cost < best)
                {
                    best = cost;
                    bestAt = at;
                }
            }
            previous = corner;
        }
        if (best == float.MaxValue || Vector2.Distance(Flat(from), Flat(bestAt)) < 15f)
            return null;
        return bestAt;
    }

    // ---- the hands at the wheel ------------------------------------------

    /// <summary>
    /// Wheel and pedals for this tick: follow the route by pure pursuit (a
    /// point a speed-scaled distance ahead), slow for bends, for people in
    /// front and for the stop, and back off when pushing into something.
    /// The hands move the stick toward that at the persona's speed.
    /// </summary>
    private void DriveSkill(Agent a, ref EntityRecord me, Vector2 position, float dt)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        DriveSkillTimed(a, ref me, position, dt);
        double ms = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        Stats.DriveSkillMs += ms;
        Stats.DriveSkillMsMax = Math.Max(Stats.DriveSkillMsMax, ms);
    }

    private void DriveSkillTimed(Agent a, ref EntityRecord me, Vector2 position, float dt)
    {
        if ((uint)a.VehicleIndex < (uint)_vehicleList.Count)
            CollectDrive(a, _vehicleList[a.VehicleIndex]);
        Stats.DriveSeconds += dt;
        a.Intent.HasLook = false;
        Vector2 want = default;
        if ((uint)a.VehicleIndex < (uint)_vehicleList.Count && _vehicleList[a.VehicleIndex] is { EntityIndex: >= 0 } v)
        {
            ref EntityRecord body = ref _entities[v.EntityIndex];
            Vector2 at = new(body.X, body.Y);
            Vector2 forward = new(MathF.Cos(body.Yaw), MathF.Sin(body.Yaw));
            float speed = Vector2.Dot(new Vector2(body.Vx, body.Vy), forward);
            Stats.DriveMeters += MathF.Abs(speed) * dt;
            DriveSpec drive = DriveOf(v.Class);
            if (UpdateDriverPickupPause(a, v, at, body.Yaw, speed, out Vector2 pauseStick))
                want = pauseStick;
            else if (a.DrivePhase == DrivePhase.Going && a.DrivePath.Count > 0)
                want = Pursue(a, v, at, body.Z, body.Yaw, speed, drive, dt);
            else
            {
                want = new Vector2(0, speed > 0.3f ? -0.7f : speed < -0.3f ? 0.7f : 0f); // standing on the brake
                DriverWaitGlance(a, body.Team, at);
            }
        }
        // The hands: a quick but not instant reach for the wheel and pedals, with a little tremor on the wheel.
        float k = 1 - MathF.Exp(-dt * (4f + 0.15f * a.P.ThumbSpeed));
        a.DriveStick += (want - a.DriveStick) * k;
        a.DriveStick.X += a.P.Tremor * 0.5f * a.SimRng.Gaussian();
        a.DriveStick = Vector2.Clamp(a.DriveStick, new Vector2(-1), new Vector2(1));
    }

    private Vector2 Pursue(Agent a, VehicleState v, Vector2 at, float z, float yaw, float speed, DriveSpec drive, float dt)
    {
        List<Vector3> path = a.DrivePath;
        // Where it is along the route: the nearest point on the legs just ahead (a turn taken wide still counts as passed).
        Vector2 on = Flat(path[a.DrivePathIndex]);
        float nearest = float.MaxValue;
        int onLeg = a.DrivePathIndex;
        for (int j = a.DrivePathIndex; j < Math.Min(path.Count, a.DrivePathIndex + 12); j++)
        {
            Vector2 p0 = j == 0 ? Flat(path[0]) : Flat(path[j - 1]), p1 = Flat(path[j]);
            Vector2 seg = p1 - p0;
            float u = seg.LengthSquared() < 1e-6f ? 1f : Math.Clamp(Vector2.Dot(at - p0, seg) / seg.LengthSquared(), 0f, 1f);
            Vector2 q = p0 + seg * u;
            float d = Vector2.DistanceSquared(q, at);
            if (d < nearest - 0.01f)
            {
                nearest = d;
                on = q;
                onLeg = u >= 0.999f && j < path.Count - 1 ? j + 1 : j;
            }
        }
        a.DrivePathIndex = onLeg;
        float lookahead = Math.Clamp(4f + 0.7f * MathF.Abs(speed), 5f, 14f);
        // Far off the route (pushed off, backed off): aim back at it first.
        Vector2 aim = PointAhead(path, a.DrivePathIndex, on, MathF.Max(1f, lookahead - MathF.Sqrt(nearest)), out float remaining);
        remaining += MathF.Sqrt(nearest);
        a.HasSteer = true;
        a.Steer = aim;
        // Whiskers: the hull's two edges toward the aim; one that runs into something nudges the aim the other way [guess: 1.5 m].
        if (_map.Nav is not null && Vector2.DistanceSquared(aim, at) > 4f)
        {
            Vector2 dir = Vector2.Normalize(aim - at), side = new(dir.Y, -dir.X);
            float half = 0.9f * drive.WidthM / 2;
            bool rightOpen = MapClearPath(new Vector3(at, z), new Vector3(aim + side * half, z));
            bool leftOpen = MapClearPath(new Vector3(at, z), new Vector3(aim - side * half, z));
            if (rightOpen != leftOpen)
                aim += side * (rightOpen ? 1.5f : -1.5f);
        }
        Vector2 to = aim - at;
        float alpha = WrapAngle(MathF.Atan2(to.Y, to.X) - yaw);

        // Stuck: pushing on and getting nowhere. Back off a little, wheel the other way, then route again from there.
        bool reversing = _now < a.DriveReverseUntil;
        if (!reversing && MathF.Abs(speed) < 0.7f && a.DriveStick.Y > 0.3f)
        {
            if (double.IsNaN(a.DriveStuckSince))
                a.DriveStuckSince = _now;
            else if (_now - a.DriveStuckSince > 1.5)
            {
                a.DriveReverseUntil = _now + a.SimRng.Range(1.5f, 2.5f);
                a.DriveStuckSince = double.NaN;
                a.DriveStucks++;
                Stats.DriveStucks++;
                // Remembered for every later route of this width: no squeezing in there again.
                Vector2 nose = at + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * drive.LengthM / 2;
                if (_map.Nav is { } stuckNav && !OtherVehicleNear(v, nose, 6f))
                    stuckNav.MarkVehicleStuck(new Vector3(nose, z), drive.WidthM / 2);
                reversing = true;
            }
        }
        else if (MathF.Abs(speed) > 1.5f)
            a.DriveStuckSince = double.NaN;
        if (reversing)
        {
            if (a.DriveReverseUntil - _now < 0.1)
                a.DrivePlannedAt = -1; // marks a fresh route wanted, below
            return new Vector2(MathF.Sign(alpha), -0.8f);
        }
        if (a.DrivePlannedAt < 0)
        {
            // Off the line after backing off: a route to the same parking spot from here (worker thread).
            RequestReroute(a, new Vector3(at, z), drive);
            a.DrivePlannedAt = _now;
        }
        // Waiting for that route: standing on the brake, not back into what it just backed out of.
        if (a.DriveJob is not null && a.DriveJobReroute)
        {
            a.DriveStuckSince = double.NaN;
            return new Vector2(0, speed > 0.3f ? -0.7f : speed < -0.3f ? 0.7f : 0f);
        }

        float radius = MathF.Max(1f, drive.TurnRadiusM);
        float steer;
        // Cruising: a person's APC ran a median 11 m/s, 14 at p90 (Valor, 2026-11-29); bots went 6.6 (2026-12-01) [the shares a guess].
        float top = drive.TopSpeedMs * (0.75f + 0.25f * (1f - a.P.DriveCare));
        float target = top;
        _limitBy = 0;
        // Another vehicle in the way: follow one that is going, go round one that is not, wait when there is no room.
        if (VehicleAhead(v, at, yaw, speed, drive) is ({ } blocker, float gap, float lateral, float blockerSpeed))
        {
            if (blockerSpeed > 2f)
            {
                Limit(ref target, MathF.Max(0f, blockerSpeed + 0.5f * (gap - 10f)), 1);
                a.DriveWaitSince = double.NaN;
            }
            else if (HasDriver(blocker) && (double.IsNaN(a.DriveWaitSince) || _now - a.DriveWaitSince < 8))
            {
                // Someone at its wheel: it is about to go. Wait a while for it [guess: 8 s].
                target = 0;
                if (double.IsNaN(a.DriveWaitSince))
                    a.DriveWaitSince = _now;
            }
            else
            {
                Vector2 f = new(MathF.Cos(yaw), MathF.Sin(yaw)), r = new(f.Y, -f.X);
                float width = drive.WidthM / 2 + DriveOf(blocker.Class).WidthM / 2 + 1.2f;
                // The side away from it, kept once chosen (no swerving back and forth) [guess: 1.2 m spare].
                if (a.DrivePassSide == 0)
                    a.DrivePassSide = lateral >= 0 ? -1 : 1;
                Vector2 round = default;
                bool open = false;
                for (int attempt = 0; attempt < 2 && !open; attempt++)
                {
                    round = Flat(_entities[blocker.EntityIndex].X, _entities[blocker.EntityIndex].Y) + r * a.DrivePassSide * width + f * 4f;
                    open = MapClearPath(new Vector3(at, z), new Vector3(round, z));
                    if (!open)
                        a.DrivePassSide = -a.DrivePassSide;
                }
                if (open)
                {
                    aim = round;
                    to = aim - at;
                    alpha = WrapAngle(MathF.Atan2(to.Y, to.X) - yaw);
                    Limit(ref target, 5f, 2);
                    a.DriveWaitSince = double.NaN;
                }
                else
                {
                    // Boxed in: wait, and after a while back off and go another way [guess: 14 s].
                    target = 0;
                    if (double.IsNaN(a.DriveWaitSince))
                        a.DriveWaitSince = _now;
                    else if (_now - a.DriveWaitSince > 14)
                    {
                        a.DriveWaitSince = double.NaN;
                        a.DriveReverseUntil = _now + a.SimRng.Range(1.5f, 2.5f);
                        a.DriveStucks++;
                        Stats.DriveStucks++;
                    }
                }
            }
        }
        else if (GiveWay(v, at, yaw))
            target = 0; // one crossing just in front has the way
        else
        {
            a.DrivePassSide = 0;
            a.DriveWaitSince = double.NaN;
        }
        if (MathF.Abs(alpha) > 1.75f)
        {
            // Behind it: a slow full-lock turn.
            steer = -MathF.Sign(alpha);
            Limit(ref target, 4f, 3);
        }
        else
        {
            float curvature = 2f * MathF.Sin(alpha) / lookahead;
            steer = Math.Clamp(-curvature * radius, -1f, 1f);
            // Slow for a sharp wheel now, as anyone does.
            Limit(ref target, top * (1f - 0.4f * MathF.Abs(steer)) + 3f, 4);
        }
        // Slow for the bends ahead in time, read from chords (the route 10-40 m on against where it faces
        // now), not leg by leg: the route's points every 2 m, moved off walls, zigzag a little, and leg by
        // leg that read as bends, which set the speed nearly half the time (Sver, 2026-12-01). A chord at
        // angle θ over d needs a turn of radius about d / (2 sin θ); the speed for it is √(a·R), with a the
        // side pull a driver takes: a person turned an APC on radii of 16-24 m (p50) at 8-10.5 m/s (p50),
        // about 5 m/s² (Valor and Sver, 2026-11-29/30) [measured; the spread by care a guess].
        float comfort = 0.5f * drive.BrakeMs2;
        float pull = 4f + 3f * (1f - a.P.DriveCare);
        for (float d = 10f; d <= 40f; d += 10f)
        {
            Vector2 ahead = PointAhead(path, a.DrivePathIndex, on, d, out _);
            Vector2 chord = ahead - at;
            if (chord.LengthSquared() < 1f)
                continue;
            float angle = MathF.Abs(WrapAngle(MathF.Atan2(chord.Y, chord.X) - yaw));
            float needed = angle < 1e-3f ? float.MaxValue : chord.Length() / (2f * MathF.Sin(MathF.Min(angle, 1.5f)));
            float bend = MathF.Sqrt(pull * MathF.Min(needed, 1000f));
            Limit(ref target, MathF.Sqrt(bend * bend + 2f * comfort * 0.5f * d), 5);
        }
        // The stop at the parking spot.
        Limit(ref target, MathF.Sqrt(2f * comfort * MathF.Max(0f, remaining - 2f)), 6);
        // A teammate on foot just ahead: down to a pace that pushes, not hurts (a run-over hurts from
        // 7 m/s [data]); bots ran over 20 teammates in a live Valor match [guess: 15 m, 30 degrees, 6 m/s].
        if (TeammateAhead(v, at, yaw))
            Limit(ref target, 6f, 7);
        Stats.DriveLimits[_limitBy]++;
        float pedal = Math.Clamp((target - speed) * 0.5f + (target > 0.5f ? 0.15f : 0f), -1f, 1f);
        return new Vector2(steer, pedal);
    }

    /// <summary>The point <paramref name="ahead"/> metres along the route from the nearest corner on, and how far the route's end is from here.</summary>
    private static Vector2 PointAhead(List<Vector3> path, int index, Vector2 at, float ahead, out float remaining)
    {
        Vector2 previous = at;
        float left = ahead;
        Vector2 aim = Flat(path[^1]);
        bool found = false;
        remaining = 0;
        for (int i = index; i < path.Count; i++)
        {
            Vector2 corner = Flat(path[i]);
            float leg = Vector2.Distance(previous, corner);
            remaining += leg;
            if (!found && leg >= left && leg > 1e-3f)
            {
                aim = previous + (corner - previous) * (left / leg);
                found = true;
            }
            else if (!found)
                left -= leg;
            previous = corner;
        }
        return aim;
    }

    /// <summary>
    /// The nearest other vehicle in the way ahead (within its hull's reach of
    /// the line, closer than a speed-scaled gap): itself, how far ahead, how
    /// far to the right of the line, and its speed along this one's facing.
    /// </summary>
    private (VehicleState Vehicle, float Gap, float Lateral, float Speed)? VehicleAhead(VehicleState v, Vector2 at, float yaw, float speed, DriveSpec drive)
    {
        Vector2 f = new(MathF.Cos(yaw), MathF.Sin(yaw)), r = new(f.Y, -f.X);
        float reach = drive.LengthM / 2 + MathF.Max(9f, 1.5f * MathF.Abs(speed)) + 4f;
        (VehicleState, float, float, float)? best = null;
        float nearest = float.MaxValue;
        foreach (VehicleState o in _vehicleList)
        {
            if (o == v || !VehicleAlive(o))
                continue;
            ref EntityRecord e = ref _entities[o.EntityIndex];
            Vector2 d = new Vector2(e.X, e.Y) - at;
            float along = Vector2.Dot(d, f), lateral = Vector2.Dot(d, r);
            float wide = drive.WidthM / 2 + (o.Class.Spec.Moves ? DriveOf(o.Class).WidthM / 2 : 2.5f) + 0.4f;
            if (along <= 0 || along > reach || MathF.Abs(lateral) > wide || along >= nearest)
                continue;
            nearest = along;
            best = (o, along - drive.LengthM / 2 - (o.Class.Spec.Moves ? DriveOf(o.Class).LengthM / 2 : 2.5f), lateral, Vector2.Dot(new Vector2(e.Vx, e.Vy), f));
        }
        return best;
    }

    private static Vector2 Flat(float x, float y) => new(x, y);

    /// <summary>Which rule set this tick's target speed (BrainStats.DriveLimits): 0 cruise, 1 following, 2 going round, 3 turning about, 4 the wheel, 5 a bend, 6 the stop, 7 a teammate ahead.</summary>
    private int _limitBy;

    private void Limit(ref float target, float limit, int by)
    {
        if (limit < target)
        {
            target = limit;
            _limitBy = by;
        }
    }

    /// <summary>
    /// Right of way where vehicles meet crossing (a spawn yard, a junction):
    /// another driven vehicle under way close in front and coming nearer has
    /// it when it is the lower id, so of two only one waits [guess: the rule
    /// and 9 m; people sorted it out by eye].
    /// </summary>
    private bool GiveWay(VehicleState v, Vector2 at, float yaw)
    {
        Vector2 f = new(MathF.Cos(yaw), MathF.Sin(yaw));
        ref EntityRecord me = ref _entities[v.EntityIndex];
        Vector2 myVelocity = new(me.Vx, me.Vy);
        foreach (VehicleState o in _vehicleList)
        {
            if (o == v || o.Id > v.Id || !VehicleAlive(o) || !HasDriver(o))
                continue;
            ref EntityRecord e = ref _entities[o.EntityIndex];
            Vector2 d = new Vector2(e.X, e.Y) - at;
            Vector2 velocity = new(e.Vx, e.Vy);
            if (d.LengthSquared() > 9f * 9f || Vector2.Dot(d, f) <= 0 || velocity.LengthSquared() < 1f)
                continue;
            if (Vector2.Dot(d, velocity - myVelocity) < 0)
                return true; // closing
        }
        return false;
    }

    private bool OtherVehicleNear(VehicleState v, Vector2 at, float range)
    {
        foreach (VehicleState o in _vehicleList)
            if (o != v && VehicleAlive(o) && Vector2.DistanceSquared(Flat(VehicleAt(o)), at) < range * range)
                return true;
        return false;
    }

    private bool TeammateAhead(VehicleState v, Vector2 at, float yaw)
    {
        byte team = _entities[v.EntityIndex].Team;
        Vector2 forward = new(MathF.Cos(yaw), MathF.Sin(yaw));
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (_entitySeenTick[i] != _tick || e.Kind != EntityKind.Player || e.Team != team || (e.Flags & EntityFlags.Alive) == 0
                || (e.Flags & EntityFlags.InSeat) != 0)
                continue;
            Vector2 d = new Vector2(e.X, e.Y) - at;
            float range = d.Length();
            if (range < 15f && range > 0.1f && Vector2.Dot(d / range, forward) > 0.86f)
                return true;
        }
        return false;
    }
}

/// <summary>A drive worked out (World.Driving.cs): the objective (site index), the parking spot, and the route to it.</summary>
internal sealed record DrivePlan(int Site, Vector3 Park, List<Vector3> Path);
