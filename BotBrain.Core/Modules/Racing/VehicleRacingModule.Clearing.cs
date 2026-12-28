using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Keeping a narrow way open (2026-12-25). A driver who gives up, or meets another in a place where two hulls do not fit
/// side by side, backs out the way it came to where they do; of two that meet, one gives way. A hull left standing in such
/// a place is moved by whoever is aboard or on foot beside it once somebody cannot get by, and a player on foot held up by
/// a hull walks round it, or, shut in with no way round, takes its wheel. Before, a hull stayed wherever its driver gave
/// up: two of them shut a pass, and the players who came back into the game at them stood between hull and wall for minutes.
/// All of it off with <c>driving.clear_the_way</c>.
/// </summary>
internal sealed partial class VehicleRacingModule
{
    /// <summary>How far apart a vehicle's trail is remembered, metres, and how many such places: the way back out of any one narrow place.</summary>
    private const float CrumbM = 2f;
    private const int CrumbsMost = 60;
    /// <summary>[guess] Air left between two hulls passing each other, metres.</summary>
    private const float PassingAirM = 0.6f;
    /// <summary>[guess] How long after somebody could not get by a hull it still counts as in the way, seconds; and how long before one that could not be moved is tried again.</summary>
    private const double InTheWayS = 20, TryClearAgainS = 30;
    /// <summary>[guess] The longest a driver spends backing out, and waits for the other to come by once it has, seconds.</summary>
    private const double BackOutS = 25, LetByS = 12;

    private bool ClearsTheWay(VehicleState v) => DriveT.ClearTheWay && _course is null && !Flies(v) && !Floats(v) && v.Class.Spec.Moves;

    /// <summary>Where it has driven, newest last. Back over a place it has been, everything since is forgotten: a trail with no loops, which is the way out.</summary>
    private void LeaveTrail(VehicleState v)
    {
        Vector3 at = VehicleAt(v);
        List<Vector3> trail = v.Trail;
        if (trail.Count > 0)
        {
            float moved = Vector2.Distance(Flat(at), Flat(trail[^1]));
            if (moved < CrumbM)
                return;
            if (moved > 5 * CrumbM)
                trail.Clear(); // put somewhere else
            else
                for (int i = 0; i < trail.Count - 1; i++)
                    if (Vector2.DistanceSquared(Flat(at), Flat(trail[i])) < CrumbM * CrumbM)
                    {
                        trail.RemoveRange(i + 1, trail.Count - i - 1);
                        return;
                    }
        }
        if (trail.Count >= CrumbsMost)
            trail.RemoveAt(0);
        trail.Add(at);
    }

    /// <summary>Whether another hull like this one could get by on one side of it, along its whole length.</summary>
    private bool RoomToPass(Vector3 at, Vector2 along, DriveSpec drive, byte team)
    {
        Vector3 f = new(along, 0), r = new(along.Y, -along.X, 0);
        float reach = 1.5f * drive.WidthM + PassingAirM;
        for (int side = -1; side <= 1; side += 2)
        {
            bool open = true;
            for (int k = -1; k <= 1 && open; k++)
            {
                Vector3 from = at + f * (k * 0.5f * drive.LengthM);
                open = (k == 0 || Nav.MapClearPath(at, from, team)) && Nav.MapClearPath(from, from + r * (side * reach), team);
            }
            if (open)
                return true;
        }
        return false;
    }

    private bool Pinched(VehicleState v)
    {
        ref EntityRecord e = ref _entities[v.EntityIndex];
        return !RoomToPass(VehicleAt(v), new Vector2(MathF.Cos(e.Yaw), MathF.Sin(e.Yaw)), Ctx.DriveOf(v.Class), e.Team);
    }

    /// <summary>The nearest place back along its trail where another could get by and none stands; -1 for none.</summary>
    private int WayBackTo(VehicleState v)
    {
        DriveSpec drive = Ctx.DriveOf(v.Class);
        byte team = _entities[v.EntityIndex].Team;
        Vector2 at = v.At;
        for (int i = v.Trail.Count - 1; i >= 0; i--)
        {
            Vector2 here = Flat(v.Trail[i]);
            if (Vector2.Distance(here, at) < drive.WidthM)
                continue;
            Vector2 along = Flat(v.Trail[Math.Min(i + 1, v.Trail.Count - 1)]) - Flat(v.Trail[Math.Max(i - 1, 0)]);
            if (along.LengthSquared() < 0.01f)
                along = at - here;
            if (!OtherVehicleNear(v, here, drive.LengthM) && RoomToPass(v.Trail[i], Vector2.Normalize(along), drive, team))
                return i;
        }
        return -1;
    }

    /// <summary>Out of a place too narrow for two, back the way it came. False when it stands in nobody's way or there is no way back.</summary>
    private bool BackOut(Agent a, VehicleState v, bool thenGoOn, uint forWhom = 0)
    {
        if (!ClearsTheWay(v) || _now < v.ClearAgainAt || !Pinched(v))
            return false;
        int to = WayBackTo(v);
        if (to < 0)
        {
            v.ClearAgainAt = _now + TryClearAgainS;
            return false;
        }
        a.Vehicle.DrivePath.Clear();
        for (int i = v.Trail.Count - 1; i >= to; i--)
            a.Vehicle.DrivePath.Add(v.Trail[i]);
        a.Vehicle.DrivePathIndex = 0;
        a.Vehicle.DrivePhase = DrivePhase.Backing;
        a.Vehicle.DriveBackingSince = _now;
        a.Vehicle.DriveBackThenGo = thenGoOn;
        a.Vehicle.DriveBackFor = forWhom;
        a.Vehicle.DriveBackThere = false;
        a.Vehicle.DriveStuckSince = double.NaN;
        a.Vehicle.DriveReverseUntil = 0;
        a.Vehicle.DriveTurning = false;
        Stats.DriveBackOuts++;
        return true;
    }

    /// <summary>A driver who gives up: out of the narrow place first, then it parks.</summary>
    private void GiveUpDrive(Agent a, VehicleState v)
    {
        if (!BackOut(a, v, thenGoOn: false))
            Park(a, v, meant: false);
    }

    /// <summary>The decision while backing out: there, stuck for good, or the other has come by.</summary>
    private void DecideBacking(Agent a, VehicleState v)
    {
        if (!a.Vehicle.DriveBackThere)
        {
            if (_now - a.Vehicle.DriveBackingSince < BackOutS)
                return;
            v.ClearAgainAt = _now + TryClearAgainS;
        }
        else
        {
            v.InTheWayAt = double.NegativeInfinity;
            // Somebody is to come by first: until it has, or it plainly is not coming.
            if (a.Vehicle.DriveBackThenGo && _now - a.Vehicle.DriveBackingSince < LetByS && ComingThrough(v, a.Vehicle.DriveBackFor))
                return;
        }
        if (a.Vehicle.DriveBackThenGo && a.Vehicle.HasDrivePark)
        {
            a.Vehicle.DrivePhase = DrivePhase.Going;
            a.Vehicle.DrivePath.Clear();
            a.Vehicle.DriveNeedsReroute = true;
            a.Vehicle.DriveWaitSince = a.Vehicle.DriveStuckSince = a.Vehicle.DriveBestAt = double.NaN;
            return;
        }
        Park(a, v, meant: false);
    }

    private bool ComingThrough(VehicleState v, uint other) => Ctx.VehicleOf.TryGetValue(other, out int k) && _vehicleList[k] is var o && Ctx.VehicleAlive(o)
        && Ctx.HasDriver(o) && Vector2.Distance(o.At, v.At) < 6 * Ctx.DriveOf(v.Class).LengthM;

    /// <summary>The hands while backing out: tail first along its own trail, or nose first where that is the shorter way round.</summary>
    private Vector2 BackAlong(Agent a, VehicleState v, Vector2 at, float yaw, float speed, DriveSpec drive)
    {
        List<Vector3> path = a.Vehicle.DrivePath;
        Vector2 stop = new(0, speed > 0.3f ? -0.7f : speed < -0.3f ? 0.7f : 0f);
        if (a.Vehicle.DriveBackThere)
            return stop;
        while (a.Vehicle.DrivePathIndex < path.Count && Vector2.Distance(at, Flat(path[a.Vehicle.DrivePathIndex])) < 1.25f * CrumbM)
            a.Vehicle.DrivePathIndex++;
        if (a.Vehicle.DrivePathIndex >= path.Count)
        {
            a.Vehicle.DriveBackThere = true;
            a.Vehicle.DriveBackingSince = _now;
            return stop;
        }
        Vector2 aim = Flat(path[Math.Min(a.Vehicle.DrivePathIndex + 1, path.Count - 1)]), to = aim - at;
        a.Nav.HasSteer = true;
        a.Nav.Steer = aim;
        float way = MathF.Atan2(to.Y, to.X), ahead = WrapAngle(way - yaw);
        bool nose = MathF.Abs(ahead) < 0.25f * MathF.PI;
        float off = nose ? ahead : WrapAngle(ahead + MathF.PI);
        // The wheel turns the nose the other way in reverse.
        float steer = Math.Clamp((nose ? -1 : 1) * 2f * MathF.Sin(off) / MathF.Max(CrumbM, to.Length()) * MathF.Max(1f, drive.TurnRadiusM), -1f, 1f);
        // Held by something: the other way for a moment, with the wheel over, then on [guess].
        if (MathF.Abs(speed) > 0.5f)
            a.Vehicle.DriveStuckSince = double.NaN;
        else if (double.IsNaN(a.Vehicle.DriveStuckSince))
            a.Vehicle.DriveStuckSince = _now;
        else if (_now - a.Vehicle.DriveStuckSince > 2)
        {
            a.Vehicle.DriveReverseUntil = _now + a.SimRng.Range(0.7f, 1.3f);
            a.Vehicle.DriveStuckSince = double.NaN;
        }
        if (_now < a.Vehicle.DriveReverseUntil)
            return new Vector2(-steer, nose ? -0.8f : 0.8f);
        return new Vector2(steer, nose ? 0.5f : -0.8f);
    }

    /// <summary>The bot at a vehicle's wheel, or null (nobody, or a person).</summary>
    private Agent? BotAtWheel(VehicleState v)
    {
        int seat = DriverSeat(v.Class), who = seat >= 0 ? v.Occupant[seat] : -1;
        return who >= 0 && _agentOfEntity[who] is >= 0 and var k ? _agents[k] : null;
    }

    /// <summary>
    /// Two drivers of a side in a place too narrow for both. One gives way: to a person always, to one that is backing out
    /// already, else the one with less aboard (a vehicle to bring in counts as full), and of two alike the one that came
    /// into the match later. One with no way back leaves it to the other. True when this one now backs out.
    /// </summary>
    private bool GivesWayTo(Agent a, VehicleState v, VehicleState other, float otherSpeed)
    {
        if (!ClearsTheWay(v) || _entities[other.EntityIndex].Team != a.Team)
            return false;
        Agent? them = BotAtWheel(other);
        bool backing = them is { Vehicle: { DrivePhase: DrivePhase.Backing, DriveBackThere: false } };
        // Backing out itself, but not at us: behind it there is nothing to do but wait.
        if (backing && otherSpeed > -0.3f && _now - a.Vehicle.DriveWaitSince < 2)
            return false;
        // Both face the same way: a queue, not a meeting.
        Vector2 mine = Facing(v), theirs = Facing(other);
        if (!backing && Vector2.Dot(mine, theirs) > 0.5f)
            return false;
        bool stuckThere = _now < other.ClearAgainAt;
        if (them is not null && !backing && !stuckThere && GoesFirst(v, other))
            return false;
        return BackOut(a, v, thenGoOn: true, other.Id);

        Vector2 Facing(VehicleState o) => new(MathF.Cos(_entities[o.EntityIndex].Yaw), MathF.Sin(_entities[o.EntityIndex].Yaw));
    }

    private bool GoesFirst(VehicleState v, VehicleState other)
    {
        int mine = CarrySiteOf(v) >= 0 ? int.MaxValue : Aboard(v), theirs = CarrySiteOf(other) >= 0 ? int.MaxValue : Aboard(other);
        return mine != theirs ? mine > theirs : v.Id < other.Id;
    }

    /// <summary>Left with nobody at the wheel where somebody could not get by it.</summary>
    internal bool InTheWay(VehicleState v) => _now - v.InTheWayAt < InTheWayS && _now >= v.ClearAgainAt && CarrySiteOf(v) < 0 && ClearsTheWay(v);

    /// <summary>Somebody cannot get by this hull: whoever is aboard, or near, is to move it.</summary>
    private void StandsInTheWay(VehicleState v)
    {
        if (ClearsTheWay(v))
            v.InTheWayAt = _now;
    }

    /// <summary>Someone aboard, at a gun or riding, climbs over to the wheel of a hull that is in the way.</summary>
    private bool TakesWheelToClear(Agent a, VehicleState v)
    {
        if (!InTheWay(v) || !WheelFree(v) || _now - a.Vehicle.SeatedAt < 0.3 || _now - a.Vehicle.SeatAskedAt < 1.5)
            return false;
        AskSeat(a, v.Id, DriverSeat(v.Class));
        v.WheelClaimAt = _now;
        Stats.WheelAsksRiding++;
        return true;
    }

    // ---- on foot ----------------------------------------------------------

    /// <summary>The grid a way round hulls is looked for on, metres, and how much of it is searched at most.</summary>
    private const float RoundStepM = 0.8f;
    private const int RoundMost = 400;

    private readonly Dictionary<(int, int), ((int, int) From, Vector3 At)> _roundSeen = [];
    private readonly PriorityQueue<(int, int), float> _roundNext = new();

    /// <summary>The ground vehicle whose hull a body standing here would touch, and how deep in it that is; null and 0 for none.</summary>
    private VehicleState? HullAt(Vector2 p, out float deep, float air = 0.45f)
    {
        VehicleState? hull = null;
        deep = 0;
        foreach (VehicleState v in _vehicleList)
        {
            if (v.EntityIndex < 0 || v.Class.Spec.Drive is not { } drive || !Ctx.VehicleAlive(v))
                continue;
            float yaw = _entities[v.EntityIndex].Yaw;
            Vector2 d = p - v.At, f = new(MathF.Cos(yaw), MathF.Sin(yaw)), r = new(f.Y, -f.X);
            float into = MathF.Min(drive.LengthM / 2 + air - MathF.Abs(Vector2.Dot(d, f)), drive.WidthM / 2 + air - MathF.Abs(Vector2.Dot(d, r)));
            if (into > deep)
                (hull, deep) = (v, into);
        }
        return hull;
    }

    /// <summary>
    /// A player on foot who gets nowhere with a hull beside it (the map knows of no hulls, so its route leads through them):
    /// the way round, which it then walks (<see cref="AroundHulls"/>); or, with no way by, the hull is in the way and it takes the wheel.
    /// </summary>
    /// <param name="ahead">For one still walking: the hull across its way. It looks for the way round, and nobody has to move the hull yet.</param>
    internal void HeldUpByHull(Agent a, Vector2 position, Vector2 direction, VehicleState? ahead = null)
    {
        if (!DriveT.ClearTheWay || _vehicleList.Count == 0 || direction == default || _now < a.Nav.HullLookAt)
            return;
        VehicleState? hull = ahead ?? HullAt(position + direction * RoundStepM, out _, 1f) ?? HullAt(position, out _, 1f);
        if (hull is null)
            return;
        a.Nav.HullLookAt = _now + 2;
        // By it: past its far side, the way the player is going.
        float z = _entities[a.EntityIndex].Z, yaw = _entities[hull.EntityIndex].Yaw, past = Past();
        Vector2 toward = position + direction * MathF.Max(0, past - Vector2.Dot(position - hull.At, direction));
        _roundSeen.Clear();
        _roundNext.Clear();
        _roundSeen[(0, 0)] = ((0, 0), new Vector3(position, z));
        _roundNext.Enqueue((0, 0), 0);
        List<VehicleState> walls = [];
        int looked = 0;
        while (_roundNext.TryDequeue(out (int X, int Y) cell, out _) && looked++ < RoundMost)
        {
            Vector3 here = _roundSeen[cell].At;
            if (Vector2.Dot(Flat(here) - hull.At, direction) > past)
            {
                a.Nav.HullWay.Clear();
                for ((int, int) c = cell; c != (0, 0); c = _roundSeen[c].From)
                    a.Nav.HullWay.Add(_roundSeen[c].At);
                a.Nav.HullWay.Reverse();
                a.Nav.HullWayAt = 0;
                a.Nav.HullWayUntil = _now + 8;
                a.Nav.SidestepUntil = 0;
                Stats.WaysRoundHulls++;
                return;
            }
            HullAt(Flat(here), out float deep);
            for (int k = 0; k < 4; k++)
            {
                (int X, int Y) next = (cell.X + (k == 0 ? 1 : k == 1 ? -1 : 0), cell.Y + (k == 2 ? 1 : k == 3 ? -1 : 0));
                if (_roundSeen.ContainsKey(next))
                    continue;
                Vector2 p = position + new Vector2(next.X, next.Y) * RoundStepM;
                if (HullAt(p, out float deeper) is { } wall && deeper >= deep) // one standing in it, or up against it, may step away
                {
                    if (!walls.Contains(wall))
                        walls.Add(wall);
                    continue;
                }
                if (!Nav.MapSnapToFloor(new Vector3(p, here.Z), out Vector3 floor) || Vector2.Distance(Flat(floor), p) > 0.5f * RoundStepM
                    || !Nav.MapClearPath(here, floor, a.Team))
                    continue;
                _roundSeen[next] = (cell, floor);
                _roundNext.Enqueue(next, Vector2.Distance(p, toward));
            }
        }
        if (ahead is not null)
        {
            a.Nav.HullLookAt = _now + 0.5; // once it is really held up, that look comes soon
            return;
        }
        if (walls.Count == 0)
            return; // it is the level that holds it
        // No way by, or shut in altogether between hulls and walls: the hull has to go, and the player may see to that itself.
        if (_roundNext.Count == 0)
            Stats.ShutInByHulls++;
        foreach (VehicleState wall in walls)
        {
            StandsInTheWay(wall);
            if (_entities[wall.EntityIndex].Team == a.Team && WheelFree(wall) && InTheWay(wall))
            {
                a.Vehicle.ShutInBy = wall.Id;
                a.Vehicle.ShutInUntil = _now + InTheWayS;
                a.Vehicle.NextGunThinkAt = _now;
                a.NeedsDecision = true;
                break;
            }
        }

        float Past()
        {
            DriveSpec size = hull.Class.Spec.Drive!;
            Vector2 f = new(MathF.Cos(yaw), MathF.Sin(yaw)), r = new(f.Y, -f.X);
            return MathF.Abs(Vector2.Dot(direction, f)) * size.LengthM / 2 + MathF.Abs(Vector2.Dot(direction, r)) * size.WidthM / 2 + RoundStepM;
        }
    }

    /// <summary>The way it walks while it goes round a hull; false when it is not going round one.</summary>
    /// <summary>
    /// A hull a few steps ahead, across its way: round it from here, as anyone walks round a parked vehicle, and not first up
    /// against it for the second it takes to count as stuck (2026-12-28: nine in ten of the stuck stood at one).
    /// </summary>
    internal void MindHulls(Agent a, Vector2 position, Vector2 direction)
    {
        if (!_tuning.Navigation.MindsHulls || !DriveT.ClearTheWay || _vehicleList.Count == 0 || direction == default || _now < a.Nav.HullMindAt
            || _now < a.Nav.HullWayUntil || _now < a.Nav.HullLookAt)
            return;
        a.Nav.HullMindAt = _now + 0.15;
        // Not past where it is going: what it wants may be at the hull itself, a seat or a repair.
        float far = MathF.Min(HullAheadM, Vector2.Distance(position, a.Nav.Steer) - RoundStepM);
        for (float ahead = RoundStepM; ahead <= far; ahead += RoundStepM)
            if (HullAt(position + direction * ahead, out _) is { } hull)
            {
                HeldUpByHull(a, position, direction, hull);
                return;
            }
    }

    /// <summary>[guess] How far ahead somebody walking minds a hull, metres.</summary>
    private const float HullAheadM = 3.2f;

    internal static bool AroundHulls(Agent a, Vector2 position, double now, ref Vector2 direction)
    {
        ref NavState n = ref a.Nav;
        if (now >= n.HullWayUntil)
            return false;
        while (n.HullWayAt < n.HullWay.Count && Vector2.Distance(position, Flat(n.HullWay[n.HullWayAt])) < 0.6f * RoundStepM)
            n.HullWayAt++;
        if (n.HullWayAt >= n.HullWay.Count)
        {
            n.HullWayUntil = 0;
            n.HasSteer = false; // the route again, from here
            return false;
        }
        Vector2 to = Flat(n.HullWay[n.HullWayAt]) - position;
        if (to.LengthSquared() > 1e-4f)
            direction = Vector2.Normalize(to);
        return true;
    }

    private bool ShutInBy(Agent a, VehicleState v) => a.Vehicle.ShutInBy == v.Id && _now < a.Vehicle.ShutInUntil && InTheWay(v);
}
