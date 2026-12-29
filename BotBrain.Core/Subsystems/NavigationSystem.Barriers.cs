using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class NavigationSystem
{
    internal NavOverlay? BarrierOverlay;
    private readonly HashSet<int> _barrierObjectives = [];
    private readonly Dictionary<int, BlockedVolume> _barrierVolumes = [];
    internal NavOverlaySnapshot? NavOverlay => BarrierOverlay?.Snapshot;
    internal bool IsBarrierObjective(int objectiveId) => _barrierObjectives.Contains(objectiveId);

    /// <summary>[guess] How near a barrier's outside a repair tool reaches it, m (inside the body's own 2 m).</summary>
    private const float RepairTouchM = 1.5f;

    /// <summary>
    /// Whether a repair tool reaches this structure from here. 2026-12-21: a gate, roadblock or
    /// bridge is repaired at any point of it the tool touches; the wiki says the same of bridges. Its middle
    /// cannot be reached at all when the thing blocks the way to it (a bridge that is down).
    /// </summary>
    internal bool TouchesBarrier(int objectiveId, Vector3 feet) =>
        _barrierVolumes.TryGetValue(objectiveId, out BlockedVolume v)
        && (v.ContainsPoint(feet, RepairTouchM) || v.ContainsPoint(feet + new Vector3(0, 0, 1f), RepairTouchM));

    /// <summary>Whether a place is inside this structure's own barrier: nobody stands there while it is shut.</summary>
    internal bool InsideBarrier(int objectiveId, Vector2 place, float z) =>
        _barrierVolumes.TryGetValue(objectiveId, out BlockedVolume v) && (v.ContainsPoint(new Vector3(place, z), 0) || v.ContainsPoint(new Vector3(place, z + 1f), 0));

    internal void InitBarriers(List<BarrierSpec>? barriers)
    {
        _sight = _map.Mesh is { } mesh ? SightLines.Of(mesh) : null;
        if (barriers is not { Count: > 0 })
            return;
        BarrierOverlay ??= new NavOverlay(_map);
        _barrierObjectives.Clear();
        _barrierVolumes.Clear();
        foreach (BarrierSpec b in barriers)
            if (b.ObjectiveId is int oid)
            {
                _barrierObjectives.Add(oid);
                _barrierVolumes[oid] = BlockedVolume.Box(new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX, b.HalfY, b.HalfZ), b.Yaw, oid);
            }
        BarrierOverlay.RegisterBarriers(barriers.Select(b =>
            new BarrierDefinition(b.Id, new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX, b.HalfY, b.HalfZ), b.Yaw, b.InitiallyBlocked, b.ObjectiveId, b.BlocksSight)));
        Dictionary<int, bool> initial = [];
        foreach (BarrierSpec b in barriers)
            initial[b.Id] = b.InitiallyBlocked;
        Ctx.RecordJson(BlockBarriers, new { tick = _tick, barriers, states = initial });
    }

    /// <summary>
    /// Applies runtime barrier state updates (body → brain) and transient dynamic obstacles
    /// on this world's per-world <see cref="NavOverlay"/>, invalidating any active foot paths or vehicle
    /// routes whose corridor crosses a changed volume. Paths are searched round the change from the next tick;
    /// the walking fields follow a moment later (<see cref="OrderNewWays"/>).
    /// </summary>
    public void SetNavBarriers(NavBarriersMessage message)
    {
        BarrierOverlay ??= new NavOverlay(_map);
        List<ObstacleDefinition>? obstacles = null;
        if (message.Obstacles is not null)
        {
            obstacles = new List<ObstacleDefinition>(message.Obstacles.Count);
            foreach (DynamicObstacleSpec o in message.Obstacles)
                obstacles.Add(new ObstacleDefinition(o.Id, new Vector3(o.X, o.Y, o.Z), o.RadiusM, o.HeightM));
        }

        NavOverlayChange change = BarrierOverlay.ApplyUpdate(message.States, obstacles);
        Stats.BarrierUpdates++;
        Ctx.RecordJson(BlockBarriers, new { tick = _tick, states = message.States, obstacles = message.Obstacles });
        if (!change.Changed)
            return;

        NavOverlaySnapshot snap = BarrierOverlay.Snapshot;
        bool structuralChanged = change.NewlyBlocked.Any(v => !v.IsCylinder) || change.NewlyOpened.Any(v => !v.IsCylinder);
        if (structuralChanged)
            OrderNewWays();

        float replanRadius = _tuning.Navigation.BarrierReplanRadiusM;
        foreach (Agent a in _agents)
        {
            SteerAgain(a);
            if (!a.Alive || a.EntityIndex < 0)
                continue;

            if (a.Vehicle.Mode == ControlMode.FootShooter)
            {
                if (a.Nav.Path.Count > 0)
                {
                    Vector3 feet = Feet(a);
                    bool hitBlocked = snap.CorridorIntersects(a.Nav.Path, a.Nav.PathIndex, feet, change.NewlyBlocked, 0.5f);
                    bool nearOpened = change.NewlyOpened.Count > 0 && NearAnyVolume(feet, a.Nav.Path[^1], change.NewlyOpened, replanRadius);
                    if (hitBlocked || nearOpened)
                    {
                        a.Nav.Path.Clear();
                        a.Nav.PathIndex = 0;
                        a.Nav.PathGoal = new Vector2(1e9f);
                        a.NeedsDecision = true;
                        if (structuralChanged)
                            _decideByNewWays.Add(a.Slot);
                        Stats.BarrierRepaths++;
                    }
                }
                else if ((change.NewlyBlocked.Count > 0 || change.NewlyOpened.Count > 0) && a.Goal is Goal.Investigate or Goal.Hunt or Goal.Camp)
                {
                    a.NeedsDecision = true;
                    if (structuralChanged)
                        _decideByNewWays.Add(a.Slot);
                }
            }
            else if (a.Vehicle.Mode == ControlMode.Drive && (uint)a.Vehicle.VehicleIndex < (uint)_vehicleList.Count)
            {
                VehicleState v = _vehicleList[a.Vehicle.VehicleIndex];
                if (v.EntityIndex < 0)
                    continue;
                float halfWidth = Ctx.DriveOf(v.Class).WidthM * 0.5f;
                Vector3 at = VehicleAt(v);
                bool staleJob = a.Vehicle.DriveJob is not null && a.Vehicle.DriveJobOverlayVersion != snap.Version;
                bool pathHit = a.Vehicle.DrivePath.Count > 0 && (snap.CorridorIntersects(a.Vehicle.DrivePath, a.Vehicle.DrivePathIndex, at, change.NewlyBlocked, halfWidth)
                    || (change.NewlyOpened.Count > 0 && NearAnyVolume(at, a.Vehicle.HasDrivePark ? a.Vehicle.DrivePark : a.Vehicle.DrivePath[^1], change.NewlyOpened, replanRadius * 2f)));
                if (pathHit || staleJob || (change.NewlyOpened.Count > 0 && a.Vehicle.HasDrivePark))
                {
                    if (a.Vehicle.DrivePath.Count > 0)
                    {
                        a.Vehicle.DrivePath.Clear();
                        a.Vehicle.DrivePathIndex = 0;
                    }
                    a.Vehicle.DriveNeedsReroute = true;
                    a.NeedsDecision = true;
                    Stats.BarrierDriveReroutes++;
                }
            }
        }
    }

    /// <summary>Takes up the walking field its goal goes by as it is now, and picks its next steer point afresh.</summary>
    private void SteerAgain(Agent a)
    {
        if (a.Goal == Goal.Objective && a.Objectives.Site >= 0 && a.Objectives.Site < _sites.Length)
            a.Nav.Flow = SiteFlow(a.Objectives.Site, a.Team);
        else if (a.Goal == Goal.GoZone && a.Objectives.Zone >= 0 && a.Objectives.Zone < Ctx.ZoneFlow.Length)
            a.Nav.Flow = ZoneFlow(a.Objectives.Zone, a.Team);
        else if (a.Goal == Goal.Roam && a.Objectives.RoamTarget >= 0 && Ctx.RoamFlow is { } rf && a.Objectives.RoamTarget < rf.Length)
            a.Nav.Flow = RoamFlow(a.Team)[a.Objectives.RoamTarget];
        if (a.Goal == Goal.Hunt)
            a.Nav.HuntFlow = null;
        if (a.Alive && a.EntityIndex >= 0 && a.Vehicle.Mode == ControlMode.FootShooter && (a.Nav.Flow is not null || a.Nav.Path.Count > 0))
        {
            a.Nav.HasSteer = false;
            a.Nav.SteerRefreshAt = 0;
        }
    }

    // ---- New walking fields when a structure falls or shuts. ----

    /// <summary>
    /// Everything a worker needs to work out every walking field again: copies and unchanging snapshots, nothing the match
    /// goes on changing. <paramref name="Layout"/>: which objectives message it is for.
    /// </summary>
    internal sealed record WaysOrder(int Layout, NavOverlaySnapshot Everyone, Dictionary<int, NavOverlaySnapshot> Sides,
        Vector3[] Zones, Vector3[] Sites, Vector3[]? Roams, RepairSiteState[] Structures, CancellationToken Stop);

    /// <summary>One side's fields to every zone, objective and roam point; <see cref="Everyone"/> for those of sides without ground of their own.</summary>
    internal readonly record struct WaysFor(int Team, FlowField[] Zones, FlowField[] Sites, FlowField[]? Roams)
    {
        public const int Everyone = int.MinValue;
    }

    internal sealed record Ways(List<WaysFor> By, Dictionary<(int Team, int Repair), (Vector3 Place, float[] FromSpawn)> LineWalks, double Ms);

    /// <summary>[guess] Match seconds from a structure's fall to everyone going by the new ways: about as long as a person takes to see that a way is open. A big level's fields take the worker 0.3 to 1 s.</summary>
    private const double NewWaysAfterS = 1;
    private Task<Ways>? _newWays;
    private WaysOrder? _newWaysOrder;
    private double _newWaysAt;
    private bool _waysChangedSince;
    /// <summary>Counts the objectives messages: ways worked out for the last one's are no use.</summary>
    internal int WaysLayout;
    /// <summary>Who had to think again when the structure changed; with the new ways, once more.</summary>
    private readonly HashSet<int> _decideByNewWays = [];
    internal bool NewWaysPending => _newWays is not null;
    /// <summary>For tests: run by the worker before it starts.</summary>
    internal Action? BeforeNewWays;

    /// <summary>
    /// Has every walking field worked out again on a worker (2026-12-24). That is a walk over the whole map for each
    /// objective, zone, roam point and side, some hundreds on a big level: done on the match's own thread it held every
    /// bot still for 0.6 to 1.5 s, ten times and more in a match of two dozen objectives. Until <see cref="TakeNewWays"/> everyone goes
    /// by the old fields. A change while one is being worked out starts the next when it is done.
    /// </summary>
    private void OrderNewWays()
    {
        if (_newWays is not null)
        {
            _waysChangedSince = true;
            return;
        }
        if (Ctx.Closed)
            return;
        long start = Stopwatch.GetTimestamp();
        Ctx.SpawnFloors(); // kept from the first call on, which must not be the worker's
        WaysOrder order = new(WaysLayout, BarrierOverlay!.Snapshot, SideFieldSets.Keys.ToDictionary(t => t, t => BarrierOverlay!.SnapshotFor(t)),
            [.. _zones.Select(z => new Vector3(z.Position, z.Height))], [.. _sites.Select(s => new Vector3(s.Stand, s.StandZ))],
            Ctx.RoamFlow is null ? null : [.. _roamPoints.Select(_map.PointAt)], FirstLineOn ? [.. _repairs] : [], Ctx.Cts.Token);
        _waysChangedSince = false;
        _newWaysOrder = order;
        _newWaysAt = _now + NewWaysAfterS;
        _newWays = Task.Run(() => WorkOutWays(order), order.Stop);
        Stats.WaysRebuilds++;
        Stats.AddWaysHeld(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    /// <summary>On the worker. Leaves half the cores to the match and whatever else is running.</summary>
    private Ways WorkOutWays(WaysOrder order)
    {
        BeforeNewWays?.Invoke();
        long start = Stopwatch.GetTimestamp();
        ParallelOptions some = new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2), CancellationToken = order.Stop };
        List<WaysFor> by = [New(WaysFor.Everyone), .. order.Sides.Keys.Select(New)];
        WaysFor New(int team) => new(team, new FlowField[order.Zones.Length], new FlowField[order.Sites.Length], order.Roams is null ? null : new FlowField[order.Roams.Length]);
        int zones = order.Zones.Length, sites = zones + order.Sites.Length, each = sites + (order.Roams?.Length ?? 0);
        Parallel.For(0, by.Count * each, some, k =>
        {
            WaysFor of = by[k / each];
            int i = k % each;
            Vector3 to = i < zones ? order.Zones[i] : i < sites ? order.Sites[i - zones] : order.Roams![i - sites];
            NavOverlaySnapshot view = order.Everyone;
            if (of.Team != WaysFor.Everyone)
            {
                view = order.Sides[of.Team];
                to = OwnSideOf(of.Team, to, view);
            }
            FlowField field = _map.BuildFlowField(to, view);
            if (i < zones)
                of.Zones[i] = field;
            else if (i < sites)
                of.Sites[i - zones] = field;
            else
                of.Roams![i - sites] = field;
        });
        return new Ways(by, LineWalksOf(order.Structures, by[0].Sites, order.Everyone, order.Sides, some), Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    /// <summary>
    /// Once their time has come and the worker is done, everyone goes by the new ways, all in one tick. A match on the
    /// clock never waits for the worker; one played faster does, so that it plays the same each time.
    /// </summary>
    internal void TakeNewWays()
    {
        if (_newWays is not { } job || _now < _newWaysAt)
            return;
        if (!job.IsCompleted && Ctx.Options.WaitForDriveRoutes)
            Task.WaitAny([job], 30_000);
        if (!job.IsCompleted)
            return;
        long start = Stopwatch.GetTimestamp();
        WaysOrder order = _newWaysOrder!;
        (_newWays, _newWaysOrder) = (null, null);
        bool again = _waysChangedSince || order.Layout != WaysLayout;
        if (job.IsFaulted)
        {
            // A bug, but the match goes on by the old ways.
            Stats.Faults++;
            Ctx.LastFault = $"new ways: {job.Exception!.GetBaseException()}";
        }
        else if (!job.IsCanceled && order.Layout == WaysLayout)
        {
            Ways ways = job.Result;
            foreach (WaysFor of in ways.By)
            {
                if (of.Team != WaysFor.Everyone)
                {
                    SideFields side = SideFieldSets[of.Team];
                    (side.Zones, side.Sites, side.Roam) = (of.Zones, of.Sites, of.Roams ?? side.Roam);
                    continue;
                }
                Ctx.ZoneFlow = of.Zones;
                for (int i = 0; i < _sites.Length; i++)
                    _sites[i].Flow = of.Sites[i];
                Ctx.RoamFlow = of.Roams ?? Ctx.RoamFlow;
            }
            // Another way to an objective may have another line before it (NavigationSystem.Routes.cs).
            FirstLine.Clear();
            LineWalks = ways.LineWalks;
            foreach (Agent a in _agents)
            {
                SteerAgain(a);
                a.NeedsDecision |= _decideByNewWays.Contains(a.Slot);
            }
            Stats.WaysRebuildMs += ways.Ms;
            Stats.WaysRebuildMsMax = Math.Max(Stats.WaysRebuildMsMax, ways.Ms);
        }
        if (!again)
            _decideByNewWays.Clear();
        Stats.AddWaysHeld(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        if (again)
            OrderNewWays();
    }

    private static bool NearAnyVolume(Vector3 start, Vector3 end, IReadOnlyList<BlockedVolume> volumes, float radius)
    {
        float rSq = radius * radius;
        for (int i = 0; i < volumes.Count; i++)
        {
            Vector3 c = volumes[i].Center;
            if (Vector3.DistanceSquared(start, c) <= rSq || Vector3.DistanceSquared(end, c) <= rSq || volumes[i].IntersectsSegment(start, end, radius))
                return true;
        }
        return false;
    }

    // ---- Per-world overlay-aware map query wrappers ----

    public FlowField MapBuildFlowField(Vector3 target) => _map.BuildFlowField(target, NavOverlay);

    // A team given: by that side's own ground (NavigationSystem.PlayAreas.cs). NoTeam: anyone's.

    public bool MapFindPath(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes, bool allowBreachable = false, int team = NoTeam)
    {
        TickPart was = Stats.Turn(TickPart.Navigation);
        NavOverlaySnapshot? overlay = OverlayOf(team, from);
        bool found = _map.FindPath(from, to, path, maxNodes, CancellationToken.None, overlay, allowBreachable);
        if (found && _map.Nav is not null)
            KeepOffCorners(_map, overlay, path, from); // corners taken wide, off the wall's edge (NavigationSystem.Routes.cs)
        Stats.Turn(was);
        return found;
    }

    /// <summary>
    /// A route to a structure to work on. A shut barrier marks whole the floor polygons it touches, and those reach many metres
    /// past it: the place to work on a gate, or on something beside one, is often on marked floor. So when open floor does not
    /// lead there, marked floor may, but not through a barrier that is shut: only the structure's own,
    /// <paramref name="own"/>, may be run into (-1: not even that), and it is worked from where one touches it. Until 2026-12-29 any would
    /// do, and half of all the times bots got stuck in a live match they stood against a gate of their own side.
    /// </summary>
    internal bool MapFindPathToWork(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes, int own, int team)
    {
        if (MapFindPath(from, to, path, maxNodes, allowBreachable: false, team))
            return true;
        if (NavOverlay is not { ActiveVolumes.Count: > 0 })
            return false;
        if (MapFindPath(from, to, path, maxNodes, allowBreachable: true, team) && !ThroughAnotherBarrier(NavOverlay, from, path, own))
            return true;
        path.Clear();
        return false;
    }

    /// <summary>Whether a route goes through a barrier that is shut now, other than the one of the objective <paramref name="own"/> (one it stands in already does not count).</summary>
    internal static bool ThroughAnotherBarrier(NavOverlaySnapshot? overlay, Vector3 from, List<Vector3> path, int own)
    {
        if (overlay is null)
            return false;
        foreach (BlockedVolume v in overlay.ActiveVolumes)
        {
            if (v.IsCylinder || v.ObjectiveId == own || v.ContainsPoint(from))
                continue;
            Vector3 at = from;
            foreach (Vector3 corner in path)
            {
                if (v.IntersectsSegment(at, corner))
                    return true;
                at = corner;
            }
        }
        return false;
    }

    public bool MapClearPath(Vector3 a, Vector3 b, int team = NoTeam) => _map.ClearPath(a, b, OverlayOf(team, a));

    /// <summary>As <see cref="GridMap.LineOfSight(Vector3, Vector3, NavOverlaySnapshot?)"/>, and the same answer: the level by <see cref="SightLines"/>, then the gates that are shut now.</summary>
    public bool MapLineOfSight(Vector3 a, Vector3 b)
    {
        if (_sight is null)
            return _map.LineOfSight(a, b, NavOverlay);
        return _sight.Clear(a, b) && (NavOverlay is not { ActiveVolumes: { Count: > 0 } shut } || SeesPast(shut, a, b));
    }

    private bool SeesPast(IReadOnlyList<BlockedVolume> shut, Vector3 a, Vector3 b)
    {
        Vector3 d = b - a;
        float length = d.Length();
        if (length < 1e-4f)
            return true;
        Vector3 direction = d / length;
        for (int i = 0; i < shut.Count; i++)
        {
            BlockedVolume v = shut[i];
            if (!v.BlocksSight || v.IsCylinder)
                continue;
            float hit = _map.Barriers?.Find(v.BarrierId) is { Mesh.TriangleCount: > 0 } shape ? shape.Raycast(a, direction, length) : v.Raycast(a, direction, length);
            if (hit < length - 0.02f)
                return false;
        }
        return true;
    }

    private SightLines? _sight;

    public float MapRaycast(Vector3 origin, Vector3 direction, float maxDistance) => _map.Raycast(origin, direction, maxDistance, NavOverlay);

    public bool MapOpenLine(Vector3 a, Vector3 b) => _map.OpenLine(a, b, NavOverlay);

    public bool MapStandable(Vector3 feet, int team = NoTeam) => _map.Standable(feet, NavOverlay) && InPlayArea(team, Flat(feet));

    public bool MapOnFloor(Vector3 feet) => _map.OnFloor(feet, NavOverlay);

    public bool MapSnapToFloor(Vector3 point, out Vector3 floor) => _map.SnapToFloor(point, out floor, NavOverlay);
}
