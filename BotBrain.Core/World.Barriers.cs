using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

public sealed partial class World
{
    private NavOverlay? _navOverlay;
    private readonly HashSet<int> _barrierObjectives = [];
    private readonly Dictionary<int, BlockedVolume> _barrierVolumes = [];
    internal NavOverlaySnapshot? NavOverlay => _navOverlay?.Snapshot;
    internal bool IsBarrierObjective(int objectiveId) => _barrierObjectives.Contains(objectiveId);

    /// <summary>[guess] How near a barrier's outside a repair tool reaches it, m (inside the body's own 2 m).</summary>
    private const float RepairTouchM = 1.5f;

    /// <summary>
    /// Whether a repair tool reaches this structure from here. The owner, 2026-12-21: a gate, roadblock or
    /// bridge is repaired at any point of it the tool touches; the wiki says the same of bridges. Its middle
    /// cannot be reached at all when the thing blocks the way to it (a bridge that is down).
    /// </summary>
    private bool TouchesBarrier(int objectiveId, Vector3 feet) =>
        _barrierVolumes.TryGetValue(objectiveId, out BlockedVolume v)
        && (v.ContainsPoint(feet, RepairTouchM) || v.ContainsPoint(feet + new Vector3(0, 0, 1f), RepairTouchM));

    private void InitBarriers(Manifest manifest)
    {
        if (manifest.Barriers is not { Count: > 0 })
            return;
        _navOverlay ??= new NavOverlay(_map);
        _barrierObjectives.Clear();
        _barrierVolumes.Clear();
        foreach (BarrierSpec b in manifest.Barriers)
            if (b.ObjectiveId is int oid)
            {
                _barrierObjectives.Add(oid);
                _barrierVolumes[oid] = BlockedVolume.Box(new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX, b.HalfY, b.HalfZ), b.Yaw, oid);
            }
        _navOverlay.RegisterBarriers(manifest.Barriers.Select(b =>
            new BarrierDefinition(b.Id, new Vector3(b.X, b.Y, b.Z), new Vector3(b.HalfX, b.HalfY, b.HalfZ), b.Yaw, b.InitiallyBlocked, b.ObjectiveId, b.BlocksSight)));
        Dictionary<int, bool> initial = [];
        foreach (BarrierSpec b in manifest.Barriers)
            initial[b.Id] = b.InitiallyBlocked;
        RecordJson(BlockBarriers, new { tick = _tick, barriers = manifest.Barriers, states = initial });
    }

    /// <summary>
    /// Applies runtime barrier state updates (body → brain) and transient dynamic obstacles
    /// on this world's per-world <see cref="NavOverlay"/>, rebuilding flow fields and invalidating
    /// any active foot paths or vehicle routes whose corridor crosses a changed volume.
    /// </summary>
    public void SetNavBarriers(NavBarriersMessage message)
    {
        _navOverlay ??= new NavOverlay(_map);
        List<ObstacleDefinition>? obstacles = null;
        if (message.Obstacles is not null)
        {
            obstacles = new List<ObstacleDefinition>(message.Obstacles.Count);
            foreach (DynamicObstacleSpec o in message.Obstacles)
                obstacles.Add(new ObstacleDefinition(o.Id, new Vector3(o.X, o.Y, o.Z), o.RadiusM, o.HeightM));
        }

        NavOverlayChange change = _navOverlay.ApplyUpdate(message.States, obstacles);
        Stats.BarrierUpdates++;
        RecordJson(BlockBarriers, new { tick = _tick, states = message.States, obstacles = message.Obstacles });
        if (!change.Changed)
            return;

        NavOverlaySnapshot snap = _navOverlay.Snapshot;
        bool structuralChanged = change.NewlyBlocked.Any(v => !v.IsCylinder) || change.NewlyOpened.Any(v => !v.IsCylinder);
        if (structuralChanged)
        {
            if (_zoneFlow.Length > 0)
                Parallel.For(0, _zoneFlow.Length, i => _zoneFlow[i] = _map.BuildFlowField(new Vector3(_zones[i].Position, _zones[i].Height), snap));
            if (_sites.Length > 0)
                Parallel.For(0, _sites.Length, i => _sites[i].Flow = _map.BuildFlowField(new Vector3(_sites[i].Stand, _sites[i].StandZ), snap));
            if (_roamFlow is { Length: > 0 } roamFlow)
                Parallel.For(0, roamFlow.Length, i => roamFlow[i] = _map.BuildFlowField(_map.PointAt(_roamPoints[i]), snap));
            BuildSideZones();
            BuildSideSites();
            if (_roamFlow is not null)
                BuildSideRoams();
            MeasureLineWalks(); // another way to an objective may have another line before it (World.Routes.cs)
        }

        float replanRadius = _tuning.Navigation.BarrierReplanRadiusM;
        foreach (Agent a in _agents)
        {
            if (a.Goal == Goal.Objective && a.Site >= 0 && a.Site < _sites.Length)
                a.Flow = SiteFlow(a.Site, a.Team);
            else if (a.Goal == Goal.GoZone && a.Zone >= 0 && a.Zone < _zoneFlow.Length)
                a.Flow = ZoneFlow(a.Zone, a.Team);
            else if (a.Goal == Goal.Roam && a.RoamTarget >= 0 && _roamFlow is { } rf && a.RoamTarget < rf.Length)
                a.Flow = RoamFlow(a.Team)[a.RoamTarget];
            if (a.Goal == Goal.Hunt)
                a.HuntFlow = null;

            if (!a.Alive || a.EntityIndex < 0)
                continue;

            if (a.Mode == ControlMode.FootShooter)
            {
                if (a.Flow is not null || a.Path.Count > 0)
                {
                    a.HasSteer = false;
                    a.SteerRefreshAt = 0;
                }
                if (a.Path.Count > 0)
                {
                    Vector3 feet = Feet(a);
                    bool hitBlocked = snap.CorridorIntersects(a.Path, a.PathIndex, feet, change.NewlyBlocked, 0.5f);
                    bool nearOpened = change.NewlyOpened.Count > 0 && NearAnyVolume(feet, a.Path[^1], change.NewlyOpened, replanRadius);
                    if (hitBlocked || nearOpened)
                    {
                        a.Path.Clear();
                        a.PathIndex = 0;
                        a.PathGoal = new Vector2(1e9f);
                        a.NeedsDecision = true;
                        Stats.BarrierRepaths++;
                    }
                }
                else if ((change.NewlyBlocked.Count > 0 || change.NewlyOpened.Count > 0) && a.Goal is Goal.Investigate or Goal.Hunt or Goal.Camp)
                {
                    a.NeedsDecision = true;
                }
            }
            else if (a.Mode == ControlMode.Drive && (uint)a.VehicleIndex < (uint)_vehicleList.Count)
            {
                VehicleState v = _vehicleList[a.VehicleIndex];
                if (v.EntityIndex < 0)
                    continue;
                float halfWidth = DriveOf(v.Class).WidthM * 0.5f;
                Vector3 at = VehicleAt(v);
                bool staleJob = a.DriveJob is not null && a.DriveJobOverlayVersion != snap.Version;
                bool pathHit = a.DrivePath.Count > 0 && (snap.CorridorIntersects(a.DrivePath, a.DrivePathIndex, at, change.NewlyBlocked, halfWidth)
                    || (change.NewlyOpened.Count > 0 && NearAnyVolume(at, a.HasDrivePark ? a.DrivePark : a.DrivePath[^1], change.NewlyOpened, replanRadius * 2f)));
                if (pathHit || staleJob || (change.NewlyOpened.Count > 0 && a.HasDrivePark))
                {
                    if (a.DrivePath.Count > 0)
                    {
                        a.DrivePath.Clear();
                        a.DrivePathIndex = 0;
                    }
                    a.DriveNeedsReroute = true;
                    a.NeedsDecision = true;
                    Stats.BarrierDriveReroutes++;
                }
            }
        }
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

    internal FlowField MapBuildFlowField(Vector3 target) => _map.BuildFlowField(target, NavOverlay);

    // A team given: by that side's own ground (World.PlayAreas.cs). NoTeam: anyone's.

    internal bool MapFindPath(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes, bool allowBreachable = false, int team = NoTeam)
    {
        NavOverlaySnapshot? overlay = OverlayOf(team, from);
        if (!_map.FindPath(from, to, path, maxNodes, CancellationToken.None, overlay, allowBreachable))
            return false;
        if (_map.Nav is not null)
            KeepOffCorners(_map, overlay, path, from); // corners taken wide, off the wall's edge (World.Routes.cs)
        return true;
    }

    internal bool MapClearPath(Vector3 a, Vector3 b, int team = NoTeam) => _map.ClearPath(a, b, OverlayOf(team, a));

    internal bool MapLineOfSight(Vector3 a, Vector3 b) => _map.LineOfSight(a, b, NavOverlay);

    internal float MapRaycast(Vector3 origin, Vector3 direction, float maxDistance) => _map.Raycast(origin, direction, maxDistance, NavOverlay);

    internal bool MapOpenLine(Vector3 a, Vector3 b) => _map.OpenLine(a, b, NavOverlay);

    internal bool MapStandable(Vector3 feet, int team = NoTeam) => _map.Standable(feet, NavOverlay) && InPlayArea(team, Flat(feet));

    internal bool MapOnFloor(Vector3 feet) => _map.OnFloor(feet, NavOverlay);

    internal bool MapSnapToFloor(Vector3 point, out Vector3 floor) => _map.SnapToFloor(point, out floor, NavOverlay);
}
