using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>A drive worked out (VehicleRacingModule.Driving.cs): the objective (site index), the parking spot, and the route to it.</summary>
/// <summary>A drive worked out on a worker thread; <c>Solid</c> are points the hull would have met that the route was searched round (GridMap.VehicleRoute), remembered for the map on the brain's thread.</summary>
internal sealed record DrivePlan(int Site, Vector3 Park, List<Vector3> Path, List<Vector3>? Solid = null, float HalfWidth = 0);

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
internal sealed partial class VehicleRacingModule
{
    /// <summary>A vehicle further than this (straight) from every objective its team has business at is worth driving, metres.</summary>
    private float DriveWorthM => Scaled(110f);
    /// <summary>How close on foot a bot thinks of taking a free wheel, metres.</summary>
    private float WheelSearchRange => Scaled(25f);
    /// <summary>[guess] The same for a vehicle to bring in (a hacked transport): people run back for the one that wins the match.</summary>
    private float CarryWheelSearchRange => Scaled(40f);
    /// <summary>
    /// [guess] A vehicle to bring in that stands with nobody aboard calls this many of its side's nearest free bots, from
    /// this far, and gives them this long to walk there. Until 2026-12-21 only bots within 40 m came: the others went to
    /// the place it was to be brought to, and transports stood empty for minutes on the road.
    /// </summary>
    private const int CarryCallCrew = 3;
    private float CarryCallRange => Scaled(250f);
    private const double CarryCallWalkS = 75;
    /// <summary>[guess] How often a driver gets stuck before giving a vehicle up, and one to bring in.</summary>
    private const int GiveUpStucks = 6, CarryGiveUpStucks = 18;
    /// <summary>
    /// [guess] The share of its health at which a driver under fire gets out. One bringing a vehicle in never does (the
    /// owner, 2026-12-21: a driver leaves it only when it is stuck).
    /// </summary>
    private const float BailHealth = 0.25f;
    /// <summary>[guess] This much nearer its goal than where it was stuck, a driver has got past that, metres.</summary>
    private float PastStuckM => Scaled(30f);
    /// <summary>Another bot asked for this wheel this recently: leave it to them, seconds.</summary>
    private const double WheelClaimS = 4;

    private static int DriverSeat(VehicleClass c)
    {
        for (int s = 0; s < c.Role.Count; s++)
            if (c.Role[s] == "driver" && c.Mode[s] is ControlMode.Drive or ControlMode.Fly)
                return s;
        return -1;
    }

    /// <summary>A vehicle a bot could take the wheel of: it moves, has a free driver's seat, is alive, and nobody has just asked for it.</summary>
    private bool WheelFree(VehicleState v) =>
        (_driveMode || _flyMode) && v.Class.Spec.Moves && Ctx.VehicleAlive(v) && DriverSeat(v.Class) is int seat and >= 0 && v.Occupant[seat] < 0
        && _now - v.WheelClaimAt > WheelClaimS;

    private bool _driveMode;

    /// <summary>
    /// Where a team's vehicles go: the objectives it has to take or stop (1);
    /// only when there is none of those, the ones it holds under threat or is
    /// still securing (0.5). A vehicle parked by its own post makes that post
    /// a fortress with a spawn beside it (sandbox: six of a side's eight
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
    /// The <c>carry</c> objective that names this vehicle (2026-12-02: e.g. a
    /// transport to be brought home), -1 for none. Such a vehicle is driven only to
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
        if (v.EntityIndex < 0)
            return false;
        if (_sites.Length == 0 || Flies(v) || _course is not null)
            return OwnReasons(v); // VehicleRacingModule.DriveReasons.cs
        if (InTheWay(v))
            return true; // VehicleRacingModule.Clearing.cs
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
        if (a.Vehicle.WheelDecided || _now - a.Vehicle.SeatedAt < 0.3)
            return false;
        if (!WheelFree(v) || Wedged(v) || !DriveWorth(v))
            return false;
        a.Vehicle.WheelDecided = true;
        // [guess] Most rides with a free wheel find a driver soon: a few riders, each with this chance.
        // A vehicle to bring in is the whole point of the ride: someone takes it nearly always.
        if (a.SimRng.NextFloat() >= (CarrySiteOf(v) >= 0 ? 0.85f : 0.15f + 0.7f * a.Mind.DriveLove))
            return false;
        AskSeat(a, v.Id, DriverSeat(v.Class));
        v.WheelClaimAt = _now;
        Stats.WheelAsksRiding++;
        return true;
    }

    /// <summary>How much a bot on foot wants the free wheel of a vehicle close by (0: not at all).</summary>
    private float WheelWant(Agent a, VehicleState v, float distance)
    {
        bool carry = CarrySiteOf(v) >= 0;
        float range = carry ? CarryWheelSearchRange : WheelSearchRange;
        if (!WheelFree(v) || !DriveWorth(v))
            return 0;
        if ((a.Quest.On(SideQuestKind.JoyrideImpulse) && a.Quest.Now.TargetEntity == v.Id) || ShutInBy(a, v))
            return 1f; // ShooterModule.SideQuests.cs
        if (Wedged(v))
            return 0;
        if (carry && distance > range && CalledToCarry(a, v, distance))
            return 0.9f;
        if (distance > range)
            return 0;
        // [guess] A vehicle to bring in (a hacked transport) draws anyone near it, not only those who like driving.
        float love = carry || InTheWay(v) ? MathF.Max(0.75f, a.Mind.DriveLove) : a.Mind.DriveLove;
        return love * 1.2f * (1f - 0.5f * distance / range) * a.Mind.VehicleDevoteeMult; // a vehicle devotee's pull (MindSystem.Agendas.cs)
    }

    /// <summary>Whether this bot is one of the nearest free ones of its side to a vehicle to bring in that stands empty.</summary>
    private bool CalledToCarry(Agent a, VehicleState v, float distance)
    {
        if (distance > CarryCallRange || Aboard(v) > 0)
            return false;
        Vector2 at = Flat(VehicleAt(v));
        int nearer = 0;
        foreach (Agent o in _agents)
        {
            if (o == a || o.Team != a.Team || (uint)o.EntityIndex >= (uint)Ctx.EntityCount || Ctx.EntitySeenTick[o.EntityIndex] != _tick)
                continue;
            ref EntityRecord body = ref _entities[o.EntityIndex];
            if (o.Vehicle.VehicleIndex >= 0 || body.Health == 0 || o.Goal == Goal.Engage || (o.Vehicle.LeftVehicle == v.Id && _now < o.Vehicle.LeftVehicleUntil))
                continue;
            if (Vector2.Distance(new Vector2(body.X, body.Y), at) < distance && ++nearer >= CarryCallCrew)
                return false;
        }
        return true;
    }

    /// <summary>Riders wait for a vehicle that has a driver, or one coming, before giving up on it.</summary>
    private bool DriverComing(VehicleState v) => Ctx.HasDriver(v) || _now - v.WheelClaimAt < WheelClaimS;

    // ---- deciding the drive -------------------------------------------------

    private void StartDriving(Agent a, uint vehicle)
    {
        Stats.DriverSeats++;
        a.ClearDrive();
        a.Vehicle.SeatedAt = _now;
        SetGoal(a, Goal.Drive);
        a.Vehicle.SeatVehicleId = vehicle;
        a.Vehicle.MountVehicle = 0;
        a.Vehicle.WheelDecided = true;
        a.Vehicle.DrivePhase = DrivePhase.None;
        if (a.Quest.On(SideQuestKind.JoyrideImpulse) && a.Quest.Now.TargetEntity == vehicle)
        {
            a.Quest.SeatedAt = _now;
            Mind.QuestExecute(a, "off we go");
        }
    }

    /// <summary>A vehicle of its side standing empty close by, that is worth driving off in and is not there to be brought in; null for none.</summary>
    internal VehicleState? StandsEmpty(Agent a, Vector2 position, float reach)
    {
        foreach (VehicleState v in _vehicleList)
            if (v.EntityIndex >= 0 && Vector2.DistanceSquared(Flat(VehicleAt(v)), position) < reach * reach && RideStandsFree(a, v.Id))
                return v;
        return null;
    }

    internal bool RideStandsFree(Agent a, uint vehicle) => Ctx.VehicleOf.TryGetValue(vehicle, out int k) && _vehicleList[k] is var v && v.EntityIndex >= 0
        && _entities[v.EntityIndex].Team == a.Team && DriverSeat(v.Class) >= 0 && (WheelFree(v) || a.Vehicle.MountVehicle == v.Id) && !Wedged(v) && Aboard(v) == 0 && CarrySiteOf(v) < 0
        && !(v.Id == a.Vehicle.LeftVehicle && _now < a.Vehicle.LeftVehicleUntil) && DriveWorth(v);

    /// <summary>
    /// The driver's decision: plan the drive (where to, where to park), wait
    /// a moment for passengers, drive, and once parked get out or take the gun.
    /// Gives up when the vehicle is about to go, or it keeps getting stuck.
    /// </summary>
    private void DecideDriving(Agent a, VehicleState v, Vector2 position)
    {
        SetGoal(a, Goal.Drive);
        if (a.Quest.On(SideQuestKind.JoyrideImpulse) && _now >= a.Quest.Now.ExpiresAt)
            Mind.EndQuest(a, true, "a good ride");
        if (Racing(a))
            return; // the hands race (VehicleRacingModule.Racing.cs)
        if (_now - a.Vehicle.SeatAskedAt < 1.5)
            return; // a seat change asked for: wait for it
        ref EntityRecord vehicle = ref _entities[v.EntityIndex];
        float health = vehicle.Health / 254f;
        if (!Ctx.Options.BailOutUnderFire && CarrySiteOf(v) < 0 && vehicle.Health != 255 && health < BailHealth && _now - v.HurtAt < 3)
        {
            GetOff(a, GunLeave.Losing);
            return;
        }
        // It stands where somebody cannot get by: out of there before anything else.
        if (a.Vehicle.DrivePhase is DrivePhase.None or DrivePhase.Boarding or DrivePhase.Parked && InTheWay(v) && BackOut(a, v, thenGoOn: false))
            return;
        switch (a.Vehicle.DrivePhase)
        {
            case DrivePhase.Backing:
                DecideBacking(a, v);
                return;
            case DrivePhase.None:
                if (_now - a.Vehicle.SeatedAt < 0.5 && !Roves(v))
                    return; // settling in
                if (a.Vehicle.HasDrivePark && Roves(v))
                    a.Vehicle.DrivePhase = DrivePhase.Going; // nobody to wait for
                else if (a.Vehicle.HasDrivePark)
                {
                    // [guess] A patient driver waits longer for passengers; a full vehicle goes at once.
                    // A vehicle to bring in goes sooner: the other side is on its way to stop it.
                    a.Vehicle.DriveBoardUntil = _now + (CarrySiteOf(v) >= 0 ? 1.0 + 2 * PatienceShare(a) * a.SimRng.NextFloat()
                        : 1.5 + 6 * PatienceShare(a) * a.SimRng.NextFloat());
                    a.Vehicle.DrivePhase = DrivePhase.Boarding;
                    return;
                }
                if (a.Vehicle.DriveJob is null && !a.Vehicle.DriveNoPlan)
                    RequestDrive(a, v);
                // Nowhere worth going (or no way there): out again after a moment.
                if (a.Vehicle.DriveJob is null && _now - a.Vehicle.SeatedAt > 3 && !NextErrand(a, v))
                {
                    if (a.Vehicle.DriveNoPlan && _now - a.Vehicle.SeatAskedAt >= 1.5)
                        NoteGivenUp(a, v);
                    LeaveWheel(a, v);
                }
                return;
            case DrivePhase.Boarding:
                if (_now >= a.Vehicle.DriveBoardUntil)
                {
                    if (!a.Vehicle.DriveBuddyWaitExtended && Aboard(v) < v.Occupant.Length && HasApproachingBuddy(a, v, 28f))
                    {
                        a.Vehicle.DriveBuddyWaitExtended = true;
                        a.Vehicle.DriveBoardUntil = _now + a.SimRng.Range(3f, 5f) + (GoodFriendComing(a, v, 28f) ? 2.5f : 0f);
                        return;
                    }
                    a.Vehicle.DrivePhase = DrivePhase.Going;
                    return;
                }
                if (Aboard(v) >= 6)
                    a.Vehicle.DrivePhase = DrivePhase.Going;
                return;
            case DrivePhase.Going:
                if (ChaseNews(a, v) || OnToTheNext(a, v))
                    return; // VehicleRacingModule.DriveReasons.cs
                if (a.Vehicle.DriveNeedsReroute && a.Vehicle.DriveJob is null)
                {
                    if (a.Vehicle.HasDrivePark)
                        RequestReroute(a, VehicleAt(v), Ctx.DriveOf(v.Class), urgent: true);
                    else
                        RequestDrive(a, v);
                    return;
                }
                if (a.Vehicle.DriveStucks >= 2 && _now - a.Vehicle.DriveStuckAt < 12 && Ctx.VehicleSpeed(v) < 1.5f
                    && Shooter.BlockingEnemyStructure(vehicle.Team, Flat(VehicleAt(v)), 20f) is int blocker and >= 0 && OnTheWay(a, v, blocker))
                {
                    // Stopped by an enemy roadblock or gate: get out and blow it up rather than wedging here.
                    Stats.DrivesGivenUp++;
                    Park(a, v, meant: false);
                    a.Objectives.ChargeSite = blocker;
                    a.Objectives.ChargeDefuse = false;
                    a.Objectives.NextChargeThinkAt = _now;
                    a.NeedsDecision = true;
                    return;
                }
                if (a.Vehicle.DriveStucks >= (CarrySiteOf(v) >= 0 ? CarryGiveUpStucks : GiveUpStucks))
                {
                    Stats.DrivesGivenUp++;
                    NoteGivenUp(a, v);
                    GiveUpDrive(a, v);
                    return;
                }
                // The objective was won (or lost) on the way: drive on to the next, or stop here if it is near.
                if (a.Vehicle.DriveSite >= 0 && Business(a.Vehicle.DriveSite, vehicle.Team) <= 0 && _now - a.Vehicle.DrivePlannedAt > 3 && a.Vehicle.DriveJob is null)
                {
                    a.Vehicle.DriveNoPlan = false;
                    if (!DriveWorth(v) || !RequestDrive(a, v))
                        GiveUpDrive(a, v);
                    else
                        a.Vehicle.DrivePlannedAt = _now; // driving on along the old route until the new one comes
                    return;
                }
                if (a.Vehicle.DriveNoPlan)
                {
                    a.Vehicle.DriveNoPlan = false;
                    if (a.Vehicle.DriveSite >= 0 && (uint)a.Vehicle.DriveSite < (uint)_sites.Length
                        && _map.Nav?.FindBlockingObjective(VehicleAt(v), new Vector3(_sites[a.Vehicle.DriveSite].Stand, _sites[a.Vehicle.DriveSite].StandZ), Nav.NavOverlay) is int blkObj)
                    {
                        int idx = Shooter.RepairSiteByObjectiveId(blkObj);
                        if (idx >= 0 && _repairs[idx].Reachable)
                        {
                            ref RepairSiteState blk = ref _repairs[idx];
                            Park(a, v, meant: false);
                            if (blk.Home != NoTeam && Ctx.HostileTo(a.Team, (byte)blk.Home) && blk.Owner == blk.Home && blk.Integrity >= 1f)
                            {
                                a.Objectives.ChargeSite = idx;
                                a.Objectives.ChargeDefuse = false;
                                a.Objectives.NextChargeThinkAt = _now;
                                a.NeedsDecision = true;
                                return;
                            }
                            if (blk.Owner == a.Team && blk.Integrity < 1f && a.Gear is { Forgot: false } g && ToolIndex(g, GearEffect.Repair) >= 0)
                            {
                                a.Objectives.RepairSite = idx;
                                a.Work.JobAt = _now;
                                a.NeedsDecision = true;
                                return;
                            }
                        }
                    }
                    NoteGivenUp(a, v);
                    GiveUpDrive(a, v); // no way on to the next
                    return;
                }
                // A route that ends short of the goal: the rest of the way, asked for a little before its end [guess: 15 m; time to plan it at a vehicle's speed, the same on any map].
                if (a.Vehicle.DriveJob is null && a.Vehicle.HasDrivePark && a.Vehicle.DrivePath.Count > 0 && _now - a.Vehicle.DrivePlannedAt > 2
                    && Vector2.Distance(Flat(a.Vehicle.DrivePath[^1]), Flat(a.Vehicle.DrivePark)) >= 3f
                    && Vector2.Distance(Flat(VehicleAt(v)), Flat(a.Vehicle.DrivePath[^1])) < 15f)
                {
                    a.Vehicle.DrivePlannedAt = _now;
                    RequestReroute(a, VehicleAt(v), Ctx.DriveOf(v.Class), urgent: true);
                }
                // Bringing it in: stopped is not enough, it must be inside the objective's reach.
                float stopWithin = a.Vehicle.DriveSite >= 0 && _sites[a.Vehicle.DriveSite].Carry == v.Id ? MathF.Min(5f, 0.7f * _sites[a.Vehicle.DriveSite].Radius) : 5f;
                bool inside = a.Vehicle.DriveSite >= 0 && _sites[a.Vehicle.DriveSite].Carry == v.Id
                    ? Vector2.Distance(Flat(VehicleAt(v)), _sites[a.Vehicle.DriveSite].Position) < stopWithin
                    : Vector2.Distance(Flat(VehicleAt(v)), Flat(a.Vehicle.DrivePark)) < stopWithin;
                if (!a.Vehicle.HasDrivePark || (inside && Ctx.VehicleSpeed(v) < 1.5f))
                {
                    Park(a, v, meant: a.Vehicle.HasDrivePark);
                    return;
                }
                // Getting nowhere (held up, going round and round, pushing gently at something): after a while back
                // off and route again, and in the end give it up [guess: 10 m in 25 s].
                float left = Vector2.Distance(Flat(VehicleAt(v)), Flat(a.Vehicle.DrivePark));
                if (a.Vehicle.DriveStucks > 0 && left < a.Vehicle.DriveStuckLeft - PastStuckM)
                    a.Vehicle.DriveStucks = 0; // well past where it was stuck: until 2026-12-21 every stuck of a long drive added up
                if (left < a.Vehicle.DriveBest - 10f || double.IsNaN(a.Vehicle.DriveBestAt))
                {
                    a.Vehicle.DriveBest = left;
                    a.Vehicle.DriveBestAt = _now;
                }
                else if (_now - a.Vehicle.DriveBestAt > 25)
                {
                    a.Vehicle.DriveBestAt = _now;
                    a.Vehicle.DriveBest = left;
                    CountStuck(a, v, 2);
                    Stats.DriveStalls++;
                    a.Vehicle.DriveReverseUntil = _now + a.SimRng.Range(1.5f, 2.5f);
                }
                return;
            case DrivePhase.Parked:
                // [guess] A beat at the wheel, then out to fight, or onto the gun for the gun-lovers.
                if (_now - a.Vehicle.DriveParkedAt < 1 + 2 * PatienceShare(a) || NextErrand(a, v))
                    return;
                int gun = FreeGunSeat(v);
                if (gun >= 0 && !Wedged(v) && a.SimRng.NextFloat() < 0.6f * a.Mind.GunLove)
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
    internal static float PatienceShare(Agent a) => Math.Clamp(0.5f + 0.25f * a.Mind.PatienceTrait, 0f, 1f);

    private void CountStuck(Agent a, VehicleState v, int by)
    {
        a.Vehicle.DriveStucks += by;
        a.Vehicle.DriveStuckAt = _now;
        if (a.Vehicle.HasDrivePark)
            a.Vehicle.DriveStuckLeft = Vector2.Distance(Flat(VehicleAt(v)), Flat(a.Vehicle.DrivePark));
    }

    /// <summary>
    /// Whether a structure stands on the next 25 m of a driver's route (or just off the nose). Until 2026-12-21 any
    /// enemy roadblock or gate within 20 m counted, and drivers got out at full speed to blow up one they were passing.
    /// </summary>
    private bool OnTheWay(Agent a, VehicleState v, int structure)
    {
        ref RepairSiteState r = ref _repairs[structure];
        return OnTheWay(Flat(VehicleAt(v)), _entities[v.EntityIndex].Yaw, a.Vehicle.DrivePath, a.Vehicle.DrivePathIndex, r.Position, r.Radius + Ctx.DriveOf(v.Class).WidthM / 2 + 1f);
    }

    internal static bool OnTheWay(Vector2 at, float yaw, List<Vector3> path, int index, Vector2 thing, float near)
    {
        // 10 m off the nose and 25 m of road: what a vehicle needs to stop in, whatever the map.
        if (SegmentDistance(at, at + 10f * new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)), thing) < near)
            return true;
        float ahead = 25f;
        for (int i = Math.Max(0, index); i < path.Count && ahead > 0; i++)
        {
            Vector2 next = Flat(path[i]);
            float length = Vector2.Distance(at, next);
            if (length > ahead)
                next = at + (next - at) * (ahead / length);
            if (SegmentDistance(at, next, thing) < near)
                return true;
            ahead -= length;
            at = next;
        }
        return false;

        static float SegmentDistance(Vector2 from, Vector2 to, Vector2 p)
        {
            Vector2 d = to - from;
            float l2 = d.LengthSquared();
            return Vector2.Distance(p, l2 < 1e-4f ? from : from + d * Math.Clamp(Vector2.Dot(p - from, d) / l2, 0f, 1f));
        }
    }

    internal void LeaveWheel(Agent a, VehicleState v)
    {
        if (_now - a.Vehicle.SeatAskedAt < 1.5)
            return;
        Stats.DriversOut++;
        GetOff(a, GunLeave.Stopped);
    }

    private void Park(Agent a, VehicleState v, bool meant)
    {
        a.Vehicle.DrivePhase = DrivePhase.Parked;
        a.Vehicle.DriveParkedAt = _now;
        a.Vehicle.DrivePath.Clear();
        if (meant)
        {
            Stats.DrivesParked++;
            if (a.Vehicle.DriveSite >= 0)
                Stats.ParkDistanceSum += Vector2.Distance(Flat(VehicleAt(v)), _sites[a.Vehicle.DriveSite].Stand);
        }
    }

    internal int Aboard(VehicleState v)
    {
        int n = 0;
        foreach (int o in v.Occupant)
            if (o >= 0)
                n++;
        return n;
    }

    /// <summary>A good friend on foot close by (MindSystem.Chemistry.cs): the seat is kept for them a little longer.</summary>
    private bool GoodFriendComing(Agent driver, VehicleState v, float reach)
    {
        Vector2 at = Flat(VehicleAt(v));
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (Ctx.EntitySeenTick[i] == _tick && e.Kind == EntityKind.Player && e.Team == driver.Team && e.Parent == 0 && (e.Flags & EntityFlags.Alive) != 0
                && Vector2.DistanceSquared(new Vector2(e.X, e.Y), at) < reach * reach && driver.Mind.GoodFriends(e.Id))
                return true;
        }
        return false;
    }

    private bool HasApproachingBuddy(Agent driver, VehicleState v, float maxRange)
    {
        Vector2 at = Flat(VehicleAt(v));
        float r2 = maxRange * maxRange;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick)
                continue;
            ref EntityRecord e = ref _entities[i];
            if (e.Kind != EntityKind.Player || e.Team != driver.Team || (e.Flags & EntityFlags.Alive) == 0 || i == driver.EntityIndex || e.Parent != 0)
                continue;
            bool buddy = (driver.Social.Party >= 0 && _agentOfEntity[i] >= 0 && _agents[_agentOfEntity[i]].Social.Party == driver.Social.Party)
                || driver.Mind.EdgeOf(e.Id, RelationKind.Friend) >= 0.4f;
            if (!buddy)
                continue;
            Vector2 p = new(e.X, e.Y);
            if (Vector2.DistanceSquared(p, at) > r2)
                continue;
            if (_agentOfEntity[i] >= 0 && _agents[_agentOfEntity[i]].Vehicle.MountVehicle == v.Id)
                return true;
            Vector2 vel = new(e.Vx, e.Vy);
            if (vel.LengthSquared() > 1f && Vector2.Dot(Vector2.Normalize(at - p), Vector2.Normalize(vel)) > 0.3f)
                return true;
        }
        return false;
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
        if (Ctx.Closed || Ctx.PathBudget <= 1 || a.Vehicle.DriveJob is not null)
            return false;
        if (_sites.Length == 0 || Floats(v))
            return RequestErrand(a, v); // VehicleRacingModule.DriveReasons.cs
        CancellationToken ct;
        try
        {
            ct = Ctx.Cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        byte team = _entities[v.EntityIndex].Team;
        Vector3 from = VehicleAt(v);
        DriveSpec drive = Ctx.DriveOf(v.Class);
        if (CarrySiteOf(v) >= 0)
        {
            // Bringing it in: straight to the objective itself, no parking short (2026-12-02).
            if (!Deliverable(v, out int carry))
                return false;
            Vector3 into = new(_sites[carry].Stand, _sites[carry].StandZ);
            AskRoute(a, v, into, carry, stopShort: 0, ct);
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
                if (other != v && Ctx.VehicleAlive(other) && other.DriveSite == i && _entities[other.EntityIndex].Team == team)
                    served++;
            order.Add((i, Vector2.Distance(Flat(from), _sites[i].Stand) + (business < 1 ? Scaled(80f) : 0f)
                + served * Scaled(60f + 120f * a.Mind.Savvy) + Scaled(40f) * a.SimRng.NextFloat()));
        }
        if (order.Count == 0)
            return false;
        order.Sort((x, y) => x.Score.CompareTo(y.Score));
        float want = 40f + 35f * a.Mind.DriveCare - 12f * a.Mind.Aggression;
        DriveTarget[] targets = new DriveTarget[Math.Min(2, order.Count)];
        for (int k = 0; k < targets.Length; k++)
        {
            ref Site to = ref _sites[order[k].Site];
            targets[k] = new DriveTarget(order[k].Site, new Vector3(to.Stand, to.StandZ), new Vector3(to.Position, to.Height + EyeHeight),
                new ParkingRule(Ctx.BySite(to, want), Ctx.BySite(to, 25f), Ctx.BySite(to, want + 45f), Scaled(25f), Scaled(30f), Scaled(15f)));
        }
        List<Vector2> others = [];
        foreach (VehicleState other in _vehicleList)
            if (other != v && Ctx.VehicleAlive(other))
                others.Add(Flat(VehicleAt(other)));
        Ctx.PathBudget -= 2;
        Stats.PathRequests += 2 * targets.Length;
        GridMap map = _map;
        NavOverlaySnapshot? overlay = Nav.OverlayOf(a.Team, from);
        int maxNodes = Ctx.Options.MaxPathNodes;
        a.Vehicle.DriveJobStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        a.Vehicle.DriveJobOverlayVersion = overlay?.Version ?? 0;
        a.Vehicle.DriveJob = Ctx.InBackground(() => ComputeDrive(map, overlay, from, targets, drive.WidthM / 2, [.. others], maxNodes, ct), ct);
        a.Vehicle.DriveJobTick = _tick + DriveJobTicks;
        a.Vehicle.DriveJobReroute = false;
        return true;
    }

    /// <summary>Asks for a route fit for the vehicle straight to a place (<paramref name="site"/>: the objective it is, -1 none), on a worker thread; it ends <paramref name="stopShort"/> metres before it.</summary>
    private void AskRoute(Agent a, VehicleState v, Vector3 to, int site, float stopShort, CancellationToken ct)
    {
        Vector3 from = VehicleAt(v);
        float halfWidth = Ctx.DriveOf(v.Class).WidthM / 2;
        bool water = Floats(v);
        int nodes = Ctx.Options.MaxPathNodes;
        GridMap map = _map;
        NavOverlaySnapshot? overlay = Nav.OverlayOf(a.Team, from);
        Ctx.PathBudget--;
        Stats.PathRequests++;
        a.Vehicle.DriveJobStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        a.Vehicle.DriveJobOverlayVersion = overlay?.Version ?? 0;
        a.Vehicle.DriveJob = Ctx.InBackground(() =>
        {
            if (ct.IsCancellationRequested)
                return null;
            List<Vector3> path = [];
            List<Vector3> solid = [];
            bool found = map.VehicleRoute(from, to, halfWidth, path, ct, overlay, nodes, solid, water);
            if (ct.IsCancellationRequested || !found || path.Count == 0)
                return null;
            Vector3 end = to;
            if (stopShort > 0)
            {
                while (path.Count > 1 && Vector2.Distance(Flat(path[^1]), Flat(to)) < stopShort)
                    path.RemoveAt(path.Count - 1);
                end = path[^1];
            }
            return new DrivePlan(site, end, path, solid, halfWidth);
        }, ct);
        a.Vehicle.DriveJobTick = _tick + DriveJobTicks;
        a.Vehicle.DriveJobReroute = false;
    }

    /// <summary>A drive to a place, whatever it is worth: for tests.</summary>
    internal void SendTo(Agent a, Vector3 to) => AskRoute(a, _vehicleList[a.Vehicle.VehicleIndex], to, site: -1, stopShort: 0, Ctx.Cts.Token);

    /// <summary>A route again to the same parking spot from where the vehicle is (after backing off), on the worker thread.</summary>
    private void RequestReroute(Agent a, Vector3 at, DriveSpec drive, bool urgent = false)
    {
        if (Ctx.Closed || a.Vehicle.DriveJob is not null || !a.Vehicle.HasDrivePark || (!urgent && Ctx.PathBudget <= 0))
            return;
        CancellationToken ct;
        try
        {
            ct = Ctx.Cts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!urgent)
            Ctx.PathBudget--;
        Stats.PathRequests++;
        GridMap map = _map;
        NavOverlaySnapshot? overlay = Nav.OverlayOf(a.Team, at);
        Vector3 park = a.Vehicle.DrivePark;
        int site = a.Vehicle.DriveSite, maxNodes = Ctx.Options.MaxPathNodes;
        float half = drive.WidthM / 2;
        bool water = (uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count && Floats(_vehicleList[a.Vehicle.VehicleIndex]);
        a.Vehicle.DriveJobStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        a.Vehicle.DriveJobOverlayVersion = overlay?.Version ?? 0;
        a.Vehicle.DriveJob = Ctx.InBackground(() =>
        {
            if (ct.IsCancellationRequested)
                return null;
            List<Vector3> path = [];
            List<Vector3> solid = [];
            bool found = map.VehicleRoute(at, park, half, path, ct, overlay, maxNodes, solid, water);
            return !ct.IsCancellationRequested && found && path.Count > 0 ? new DrivePlan(site, park, path, solid, half) : null;
        }, ct);
        a.Vehicle.DriveJobTick = _tick + (urgent ? _tuning.Navigation.UrgentDriveRerouteTicks : DriveJobTicks);
        a.Vehicle.DriveJobReroute = true;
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
        if (a.Vehicle.DriveJob is not { } job || _tick < a.Vehicle.DriveJobTick)
            return;
        if (!job.IsCompleted && Ctx.Options.WaitForDriveRoutes)
            System.Threading.Tasks.Task.WaitAny([job], 5000);
        if (!job.IsCompleted)
        {
            bool timedOut = _tick >= a.Vehicle.DriveJobTick + _tuning.Driving.DriveJobMaxWaitTicks
                && System.Diagnostics.Stopwatch.GetElapsedTime(a.Vehicle.DriveJobStartedAt).TotalSeconds >= _tuning.Driving.DriveJobMaxWallSeconds;
            if (!timedOut)
                return;
            _ = job.ContinueWith(static t => _ = t.Exception, System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
            a.Vehicle.DriveJob = null;
            if (!a.Vehicle.DriveJobReroute)
            {
                Stats.PathFailures++;
                a.Vehicle.DriveNoPlan = true;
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
        a.Vehicle.DriveJob = null;
        if (plan?.Solid is { Count: > 0 } solid && _map.Nav is { } solidNav)
        {
            // What the hull would have met, for every later route of this width (as a stuck nose is).
            foreach (Vector3 point in solid)
                solidNav.MarkVehicleStuck(point, plan.HalfWidth, plan.HalfWidth + GridMap.VehicleSolidMargin);
            Stats.DriveSolidReroutes += solid.Count;
        }
        if (a.Vehicle.DriveJobOverlayVersion != (Nav.NavOverlay?.Version ?? 0))
        {
            a.Vehicle.DriveNeedsReroute = true;
            a.NeedsDecision = true;
            return;
        }
        if (a.Vehicle.DriveJobReroute)
        {
            a.Vehicle.DriveNeedsReroute = false;
            if (plan is not null && a.Vehicle.HasDrivePark)
            {
                a.Vehicle.DrivePath.Clear();
                a.Vehicle.DrivePath.AddRange(plan.Path);
                a.Vehicle.DrivePark = EndAtPark(a.Vehicle.DrivePath, a.Vehicle.DrivePark, keepGoal: CarrySiteOf(v) >= 0);
                a.Vehicle.DrivePathIndex = 0;
            }
            else if (a.Vehicle.HasDrivePark)
            {
                a.Vehicle.DriveNoPlan = true;
            }
            return;
        }
        if (plan is null)
        {
            Stats.PathFailures++;
            a.Vehicle.DriveNoPlan = true;
            return;
        }
        a.Vehicle.DrivePath.Clear();
        a.Vehicle.DrivePath.AddRange(plan.Path);
        a.Vehicle.DrivePark = plan.Park;
        a.Vehicle.HasDrivePark = true;
        a.Vehicle.DrivePark = EndAtPark(a.Vehicle.DrivePath, a.Vehicle.DrivePark, keepGoal: CarrySiteOf(v) >= 0);
        a.Vehicle.DriveSite = plan.Site;
        v.DriveSite = plan.Site;
        a.Vehicle.DrivePathIndex = 0;
        a.Vehicle.DrivePlannedAt = _now;
        a.Vehicle.DriveStucks = 0;
        a.Vehicle.DriveStuckSince = double.NaN;
        a.Vehicle.DriveBestAt = double.NaN;
        a.Vehicle.DriveNoPlan = false;
        a.Vehicle.DriveNeedsReroute = false;
        Stats.DrivesPlanned++;
    }

    /// <summary>
    /// A route that got only part of the way (the search's budget ran out) parks where it ends, unless
    /// <paramref name="keepGoal"/>: a vehicle to bring in must get there, so its goal stays and the rest of the way is
    /// asked for near the route's end (<see cref="DecideDriving"/>). Until 2026-12-21 the goal moved to the route's end
    /// for it too: every later route led to where it already stood, and it stayed there, driver and all.
    /// </summary>
    internal static Vector3 EndAtPark(List<Vector3> path, Vector3 goal, bool keepGoal)
    {
        if (Vector2.Distance(Flat(path[^1]), Flat(goal)) < 3f)
            path[^1] = goal;
        else if (!keepGoal)
            return path[^1];
        return goal;
    }

    /// <summary>An objective to drive toward: its index, where one stands to work it, and its eye (for out-of-sight parking).</summary>
    internal readonly record struct DriveTarget(int Site, Vector3 Stand, Vector3 Eye, ParkingRule Rule);

    /// <summary>
    /// How to park short of an objective, metres on this map, worked out before the search leaves for its worker thread:
    /// the distance wanted, the nearest and furthest taken, how much nearer to the wanted distance a spot must be to make
    /// up for being seen from the objective or crowding another vehicle, and the shortest drive worth it.
    /// </summary>
    internal readonly record struct ParkingRule(float Want, float Nearest, float Furthest, float SeenCost, float CrowdCost, float ShortestDrive);

    /// <summary>Vehicles parked closer than this are in each other's way, metres: the size of vehicles, the same on any map.</summary>
    private const float ParkingRoomM = 10f;
    /// <summary>One vehicle gives way to another closing within this, metres: two hulls and a moment to stop, the same on any map.</summary>
    private const float GiveWayM = 9f;

    /// <summary>
    /// The plan, worked out on a worker thread from a snapshot (nothing of the
    /// world's is touched; the map's queries are safe from several threads):
    /// for each objective in turn, the way people walk there, a parking spot
    /// on it 30 to 75 m short (on a full-sized map; <see cref="ParkingRule"/>, scored toward that
    /// distance, out of the objective's sight, with room for the hull, clear
    /// of the other vehicles), and a route fit for the hull to the spot.
    /// </summary>
    private static DrivePlan? ComputeDrive(GridMap map, NavOverlaySnapshot? overlay, Vector3 from, DriveTarget[] targets, float halfWidth, Vector2[] others, int maxNodes, CancellationToken ct)
    {
        List<Vector3> walk = [];
        foreach (DriveTarget target in targets)
        {
            if (ct.IsCancellationRequested)
                return null;
            if (!map.FindPath(from, target.Stand, walk, maxNodes, ct, overlay) || walk.Count == 0)
                continue;
            if (ChooseParking(map, overlay, walk, from, target, halfWidth + 0.6f, others, ct) is not { } park)
                continue;
            List<Vector3> path = [];
            List<Vector3> solid = [];
            bool found = map.VehicleRoute(from, park, halfWidth, path, ct, overlay, maxNodes, solid);
            if (!ct.IsCancellationRequested && found && path.Count > 0)
                return new DrivePlan(target.Site, park, path, solid, halfWidth);
        }
        return null;
    }

    private static Vector3? ChooseParking(GridMap map, NavOverlaySnapshot? overlay, List<Vector3> route, Vector3 from, DriveTarget target, float room, Vector2[] others, CancellationToken ct)
    {
        Vector2 post = Flat(target.Eye);
        ParkingRule rule = target.Rule;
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
                if (d < rule.Nearest || d > rule.Furthest)
                    continue;
                float cost = MathF.Abs(d - rule.Want);
                if (cost >= best)
                    continue;
                if (overlay is { IsEmpty: false } && overlay.PointBlocked(at, room))
                    continue;
                if (map.Nav is { } nav && nav.Clearance(at, room) < room - 0.01f)
                    continue; // no room for the hull here
                if (map.LineOfSight(target.Eye, at + new Vector3(0, 0, 2f)))
                    cost += rule.SeenCost; // the objective would see it
                foreach (Vector2 other in others)
                    if (Vector2.DistanceSquared(other, Flat(at)) < ParkingRoomM * ParkingRoomM)
                        cost += rule.CrowdCost; // room for each
                if (cost < best && map.Nav is not null && length > 0 && Shuts(map, overlay, at, (corner - previous) / length, 2 * room))
                    cost += rule.CrowdCost; // nobody else would get by it here
                if (cost < best)
                {
                    best = cost;
                    bestAt = at;
                }
            }
            previous = corner;
        }
        if (best == float.MaxValue || Vector2.Distance(Flat(from), Flat(bestAt)) < rule.ShortestDrive)
            return null;
        return bestAt;
    }

    /// <summary>Whether a hull standing here, along the route, leaves no room for another on either side (as <see cref="RoomToPass"/>, off the match's thread).</summary>
    private static bool Shuts(GridMap map, NavOverlaySnapshot? overlay, Vector3 at, Vector3 along, float hull)
    {
        Vector3 side = 1.5f * hull * new Vector3(along.Y, -along.X, 0);
        return !map.ClearPath(at, at + side, overlay) && !map.ClearPath(at, at - side, overlay);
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
        if ((uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count)
            CollectDrive(a, _vehicleList[a.Vehicle.VehicleIndex]);
        Stats.DriveSeconds += dt;
        a.Intent.HasLook = false;
        Vector2 want = default;
        if ((uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count && _vehicleList[a.Vehicle.VehicleIndex] is { EntityIndex: >= 0 } v)
        {
            ref EntityRecord body = ref _entities[v.EntityIndex];
            Vector2 at = new(body.X, body.Y);
            Vector2 forward = new(MathF.Cos(body.Yaw), MathF.Sin(body.Yaw));
            float speed = Vector2.Dot(new Vector2(body.Vx, body.Vy), forward);
            Stats.DriveMeters += MathF.Abs(speed) * dt;
            DriveSpec drive = Ctx.DriveOf(v.Class);
            if (Racing(a))
                want = RaceSkill(a, v, at, body.Z, body.Yaw, speed, drive, dt); // VehicleRacingModule.Racing.cs
            else if (Callouts.UpdateDriverPickupPause(a, v, at, body.Yaw, speed, out Vector2 pauseStick))
                want = pauseStick;
            else if (a.Vehicle.DrivePhase == DrivePhase.Going && a.Vehicle.DrivePath.Count > 0)
                want = Pursue(a, v, at, body.Z, body.Yaw, speed, drive, dt);
            else if (a.Vehicle.DrivePhase == DrivePhase.Backing)
                want = BackAlong(a, v, at, body.Yaw, speed, drive); // VehicleRacingModule.Clearing.cs
            else
            {
                want = new Vector2(0, speed > 0.3f ? -0.7f : speed < -0.3f ? 0.7f : 0f); // standing on the brake
                Mind.DriverWaitGlance(a, body.Team, at);
            }
            if (DriveT.OwnReasons)
                WheelGun(a, v, ref me, dt); // VehicleRacingModule.WheelGun.cs
        }
        // The hands: a quick but not instant reach for the wheel and pedals, with a little tremor on the wheel.
        float k = 1 - MathF.Exp(-dt * (4f + 0.15f * a.Hands.ThumbSpeed));
        a.Vehicle.DriveStick += (want - a.Vehicle.DriveStick) * k;
        a.Vehicle.DriveStick.X += a.Hands.Tremor * 0.5f * a.SimRng.Gaussian();
        a.Vehicle.DriveStick = Vector2.Clamp(a.Vehicle.DriveStick, new Vector2(-1), new Vector2(1));
    }

    private Vector2 Pursue(Agent a, VehicleState v, Vector2 at, float z, float yaw, float speed, DriveSpec drive, float dt)
    {
        List<Vector3> path = a.Vehicle.DrivePath;
        // Where it is along the route: the nearest point on the legs just ahead (a turn taken wide still counts as passed).
        Vector2 on = Flat(path[a.Vehicle.DrivePathIndex]);
        float nearest = float.MaxValue;
        int onLeg = a.Vehicle.DrivePathIndex;
        for (int j = a.Vehicle.DrivePathIndex; j < Math.Min(path.Count, a.Vehicle.DrivePathIndex + 12); j++)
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
        a.Vehicle.DrivePathIndex = onLeg;
        float lookahead = Math.Clamp(4f + 0.7f * MathF.Abs(speed), 5f, SteerAheadMost(drive)) + drive.DriftS * MathF.Abs(speed);
        // Far off the route (pushed off, backed off): aim back at it first.
        Vector2 aim = PointAhead(path, a.Vehicle.DrivePathIndex, on, MathF.Max(1f, lookahead - MathF.Sqrt(nearest)), out float remaining);
        remaining += MathF.Sqrt(nearest);
        a.Nav.HasSteer = true;
        a.Nav.Steer = aim;
        // Whiskers: the hull's two edges toward the aim; one that runs into something nudges the aim the other way [guess: 1.5 m].
        if (_map.Nav is not null && Vector2.DistanceSquared(aim, at) > 4f)
        {
            Vector2 dir = Vector2.Normalize(aim - at), side = new(dir.Y, -dir.X);
            float half = 0.9f * drive.WidthM / 2;
            bool rightOpen = Nav.MapClearPath(new Vector3(at, z), new Vector3(aim + side * half, z), team: a.Team);
            bool leftOpen = Nav.MapClearPath(new Vector3(at, z), new Vector3(aim - side * half, z), team: a.Team);
            if (rightOpen != leftOpen)
                aim += side * (rightOpen ? 1.5f : -1.5f);
        }
        Vector2 to = aim - at;
        float alpha = WrapAngle(MathF.Atan2(to.Y, to.X) - yaw);

        // Stuck: pushing on and getting nowhere. Back off a little, wheel the other way, then route again from there.
        bool reversing = _now < a.Vehicle.DriveReverseUntil;
        if (!reversing && MathF.Abs(speed) < 0.7f && a.Vehicle.DriveStick.Y > 0.3f)
        {
            if (double.IsNaN(a.Vehicle.DriveStuckSince))
                a.Vehicle.DriveStuckSince = _now;
            else if (_now - a.Vehicle.DriveStuckSince > 1.5)
            {
                a.Vehicle.DriveReverseUntil = _now + a.SimRng.Range(1.5f, 2.5f);
                // [guess] The way on well off the nose: a three-point turn, back until it has come round (ended below).
                a.Vehicle.DriveTurning = MathF.Abs(alpha) > 0.9f;
                if (a.Vehicle.DriveTurning)
                    a.Vehicle.DriveReverseUntil = _now + 6;
                a.Vehicle.DriveStuckSince = double.NaN;
                CountStuck(a, v, 1);
                Stats.DriveStucks++;
                // Remembered for every later route of this width: no squeezing in there again.
                Vector2 nose = at + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * drive.LengthM / 2;
                if (_map.Nav is { } stuckNav && !OtherVehicleNear(v, nose, 6f))
                    stuckNav.MarkVehicleStuck(new Vector3(nose, z), drive.WidthM / 2);
                reversing = true;
            }
        }
        else if (MathF.Abs(speed) > 1.5f)
            a.Vehicle.DriveStuckSince = double.NaN;
        if (reversing)
        {
            // Come round, or something behind stops it: that is far enough back.
            if (MathF.Abs(speed) >= 0.3f || a.Vehicle.DriveStick.Y > -0.3f)
                a.Vehicle.DriveStuckSince = double.NaN;
            else if (double.IsNaN(a.Vehicle.DriveStuckSince))
                a.Vehicle.DriveStuckSince = _now;
            bool jammedBack = _now - a.Vehicle.DriveStuckSince > 0.8;
            if (jammedBack || (a.Vehicle.DriveTurning && MathF.Abs(alpha) < 0.5f))
            {
                a.Vehicle.DriveReverseUntil = _now + 0.01;
                a.Vehicle.DriveTurning = false;
                a.Vehicle.DriveStuckSince = double.NaN;
            }
            if (a.Vehicle.DriveReverseUntil - _now < 0.1)
                a.Vehicle.DrivePlannedAt = -1; // marks a fresh route wanted, below
            return new Vector2(MathF.Sign(alpha), -0.8f);
        }
        if (a.Vehicle.DrivePlannedAt < 0)
        {
            // Off the line after backing off: a route to the same parking spot from here (worker thread).
            a.Vehicle.Gun.Chasing = false;
            RequestReroute(a, new Vector3(at, z), drive);
            a.Vehicle.DrivePlannedAt = _now;
        }
        // Waiting for that route: standing on the brake, not back into what it just backed out of.
        if (a.Vehicle.DriveJob is not null && a.Vehicle.DriveJobReroute && !a.Vehicle.Gun.Chasing)
        {
            a.Vehicle.DriveStuckSince = double.NaN;
            return new Vector2(0, speed > 0.3f ? -0.7f : speed < -0.3f ? 0.7f : 0f);
        }

        float radius = MathF.Max(1f, drive.TurnRadiusM);
        float steer;
        // Cruising: a person's APC ran a median 11 m/s, 14 at p90 (live, 2026-11-29); bots went 6.6 (2026-12-01) [the shares a guess].
        float top = drive.TopSpeedMs * (0.75f + 0.25f * (1f - a.Mind.DriveCare));
        float target = top;
        _limitBy = 0;
        // Another vehicle in the way: follow one that is going, go round one that is not, wait when there is no room.
        if (VehicleAhead(v, at, yaw, speed, drive) is ({ } blocker, float gap, float lateral, float blockerSpeed))
        {
            if (blockerSpeed > 2f)
            {
                Limit(ref target, MathF.Max(0f, blockerSpeed + 0.5f * (gap - 10f)), 1);
                a.Vehicle.DriveWaitSince = double.NaN;
            }
            else if (Ctx.HasDriver(blocker) && !double.IsNaN(a.Vehicle.DriveWaitSince) && _now - a.Vehicle.DriveWaitSince > 1 + a.Mind.DriveCare
                && GivesWayTo(a, v, blocker, blockerSpeed))
                return new Vector2(0, speed > 0.3f ? -0.7f : 0f); // VehicleRacingModule.Clearing.cs
            else if (Ctx.HasDriver(blocker) && (double.IsNaN(a.Vehicle.DriveWaitSince) || _now - a.Vehicle.DriveWaitSince < 8))
            {
                // Someone at its wheel: it is about to go. Wait a while for it [guess: 8 s].
                target = 0;
                if (double.IsNaN(a.Vehicle.DriveWaitSince))
                    a.Vehicle.DriveWaitSince = _now;
            }
            else
            {
                Vector2 f = new(MathF.Cos(yaw), MathF.Sin(yaw)), r = new(f.Y, -f.X);
                float width = drive.WidthM / 2 + Ctx.DriveOf(blocker.Class).WidthM / 2 + 1.2f;
                // The side away from it, kept once chosen (no swerving back and forth) [guess: 1.2 m spare].
                if (a.Vehicle.DrivePassSide == 0)
                    a.Vehicle.DrivePassSide = lateral >= 0 ? -1 : 1;
                Vector2 round = default;
                bool open = false;
                for (int attempt = 0; attempt < 2 && !open; attempt++)
                {
                    round = Flat(_entities[blocker.EntityIndex].X, _entities[blocker.EntityIndex].Y) + r * a.Vehicle.DrivePassSide * width + f * 4f;
                    open = Nav.MapClearPath(new Vector3(at, z), new Vector3(round, z), team: a.Team)
                        && (!DriveT.ClearTheWay || Nav.MapClearPath(new Vector3(round, z), new Vector3(round + r * a.Vehicle.DrivePassSide * drive.WidthM / 2, z), team: a.Team));
                    if (!open)
                        a.Vehicle.DrivePassSide = -a.Vehicle.DrivePassSide;
                }
                if (open)
                {
                    aim = round;
                    to = aim - at;
                    alpha = WrapAngle(MathF.Atan2(to.Y, to.X) - yaw);
                    Limit(ref target, 5f, 2);
                    // DriveWaitSince stays: cleared here (until 2026-12-21), the next tick waited afresh and two
                    // drivers nose to nose never went round each other.
                }
                else
                {
                    // Boxed in: wait, and after a while back off and go another way [guess: 14 s].
                    if (!Ctx.HasDriver(blocker))
                        StandsInTheWay(blocker);
                    target = 0;
                    if (double.IsNaN(a.Vehicle.DriveWaitSince))
                        a.Vehicle.DriveWaitSince = _now;
                    else if (_now - a.Vehicle.DriveWaitSince > 14)
                    {
                        a.Vehicle.DriveWaitSince = double.NaN;
                        a.Vehicle.DriveReverseUntil = _now + a.SimRng.Range(1.5f, 2.5f);
                        CountStuck(a, v, 1);
                        Stats.DriveStucks++;
                    }
                }
            }
        }
        else if (GiveWay(v, at, yaw))
            target = 0; // one crossing just in front has the way
        else
        {
            a.Vehicle.DrivePassSide = 0;
            a.Vehicle.DriveWaitSince = double.NaN;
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
        // leg that read as bends, which set the speed nearly half the time (sandbox, 2026-12-01). A chord at
        // angle θ over d needs a turn of radius about d / (2 sin θ); the speed for it is √(a·R), with a the
        // side pull a driver takes: a person turned an APC on radii of 16-24 m (p50) at 8-10.5 m/s (p50),
        // about 5 m/s² (two levels, live, 2026-11-29/30) [measured; the spread by care a guess].
        float comfort = 0.5f * drive.BrakeMs2;
        float pull = SidePull(a, drive);
        // Every 10 m, every 20 m from 40 m on: how finely the road is read, the same on any map.
        for (float d = 10f; d <= BendsAhead(drive, speed); d += d < 40f ? 10f : 20f)
        {
            Vector2 ahead = PointAhead(path, a.Vehicle.DrivePathIndex, on, d, out _);
            Vector2 chord = ahead - at;
            if (chord.LengthSquared() < 1f)
                continue;
            float angle = MathF.Abs(WrapAngle(MathF.Atan2(chord.Y, chord.X) - yaw));
            float needed = angle < 1e-3f ? float.MaxValue : chord.Length() / (2f * MathF.Sin(MathF.Min(angle, 1.5f)));
            float bend = MathF.Sqrt(pull * MathF.Min(needed, 1000f));
            Limit(ref target, MathF.Sqrt(bend * bend + 2f * comfort * 0.5f * d), 5);
        }
        // The stop at the parking spot.
        if (!Roves(v))
            Limit(ref target, MathF.Sqrt(2f * comfort * MathF.Max(0f, remaining - 2f)), 6);
        // A teammate on foot just ahead: down to a pace that pushes, not hurts (a run-over hurts from
        // 7 m/s [data]); bots ran over 20 teammates in one live match [guess: 15 m, 30 degrees, 6 m/s].
        if (TeammateAhead(v, at, yaw))
            Limit(ref target, 6f, 7);
        Stats.DriveLimits[_limitBy]++;
        PressForSpeed(a, target - speed, alpha, speed); // VehicleRacingModule.Handling.cs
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
            if (o == v || !Ctx.VehicleAlive(o))
                continue;
            ref EntityRecord e = ref _entities[o.EntityIndex];
            Vector2 d = new Vector2(e.X, e.Y) - at;
            float along = Vector2.Dot(d, f), lateral = Vector2.Dot(d, r);
            float wide = drive.WidthM / 2 + (o.Class.Spec.Moves ? Ctx.DriveOf(o.Class).WidthM / 2 : 2.5f) + 0.4f;
            if (along <= 0 || along > reach || MathF.Abs(lateral) > wide || along >= nearest)
                continue;
            nearest = along;
            best = (o, along - drive.LengthM / 2 - (o.Class.Spec.Moves ? Ctx.DriveOf(o.Class).LengthM / 2 : 2.5f), lateral, Vector2.Dot(new Vector2(e.Vx, e.Vy), f));
        }
        return best;
    }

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
            if (o == v || o.Id > v.Id || !Ctx.VehicleAlive(o) || !Ctx.HasDriver(o))
                continue;
            ref EntityRecord e = ref _entities[o.EntityIndex];
            Vector2 d = new Vector2(e.X, e.Y) - at;
            Vector2 velocity = new(e.Vx, e.Vy);
            if (d.LengthSquared() > GiveWayM * GiveWayM || Vector2.Dot(d, f) <= 0 || velocity.LengthSquared() < 1f)
                continue;
            if (Vector2.Dot(d, velocity - myVelocity) < 0)
                return true; // closing
        }
        return false;
    }

    private bool OtherVehicleNear(VehicleState v, Vector2 at, float range)
    {
        foreach (VehicleState o in _vehicleList)
            if (o != v && Ctx.VehicleAlive(o) && Vector2.DistanceSquared(Flat(VehicleAt(o)), at) < range * range)
                return true;
        return false;
    }

    private bool TeammateAhead(VehicleState v, Vector2 at, float yaw)
    {
        byte team = _entities[v.EntityIndex].Team;
        Vector2 forward = new(MathF.Cos(yaw), MathF.Sin(yaw));
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (Ctx.EntitySeenTick[i] != _tick || e.Kind != EntityKind.Player || e.Team != team || (e.Flags & EntityFlags.Alive) == 0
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
