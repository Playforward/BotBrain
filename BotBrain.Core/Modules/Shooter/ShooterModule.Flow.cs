using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Enemy-flow awareness: maintains a per-team coarse spatial
/// picture of where enemies are now (Recent) and where they repeatedly move through (Habit),
/// plus route priors and budgeted 3D directional visibility (<see cref="ShooterModule.FlowView"/>).
/// All reports come strictly from team knowledge (sightings, heard shots, sensors, kills,
/// teammate deaths) and public map priors — zero wallhack, zero game-specific knowledge.
/// </summary>
internal sealed partial class ShooterModule
{
    internal const int FlowSectors = 24;

    internal struct FlowCell
    {
        public float Recent;
        public double RecentAt;
        public float Habit;
        public double HabitAt;
        public float Prior;
        public float Z;
        public int ZCount;
    }

    internal sealed class TeamFlowGrid
    {
        public readonly Dictionary<ulong, FlowCell> Cells = [];
        public bool PriorsDirty = true;
        public int ReportCount;
        public double CacheInvalidatedAt;
    }

    internal readonly record struct FlowViewKey(byte Team, int Cx, int Cy, int Cz, int RangeBucket);

    internal sealed class FlowCacheEntry
    {
        public double CachedAt;
        public bool Raycasted;
        public readonly float[] Sectors = new float[FlowSectors];
    }

    private readonly Dictionary<byte, TeamFlowGrid> _flowTeams = [];
    private readonly Dictionary<FlowViewKey, FlowCacheEntry> _flowCache = [];
    private readonly object _flowCacheGate = new();

    /// <summary>How big the enemy-flow tables are: squares of every side together, and views kept.</summary>
    internal (int Squares, int Views) FlowTableSizes
    {
        get
        {
            int squares = 0;
            foreach (TeamFlowGrid grid in _flowTeams.Values)
                squares += grid.Cells.Count;
            return (squares, _flowCache.Count);
        }
    }

    internal int FlowRebuildsThisTick;
    private double _flowRecordNextAt;

    /// <summary>The most floors over each other a cell keeps apart (WorldContext.Height.cs).</summary>
    private const int FlowFloors = 8;

    /// <summary>A cell's key: 30 bits across, 30 along, the floor in the last 4.</summary>
    private static ulong FlowKey(int cx, int cy, int floor = 0) => ((ulong)(cx & 0x3FFFFFFF) << 34) | ((ulong)(cy & 0x3FFFFFFF) << 4) | (uint)floor;

    private static void UnpackFlowKey(ulong key, out int cx, out int cy)
    {
        cx = (int)((long)key >> 34);
        cy = (int)((long)(key << 30) >> 34);
    }

    private (int Cx, int Cy) FlowCellOf(Vector2 p)
    {
        float cell = MathF.Max(1f, FlowT.CellM);
        return ((int)MathF.Floor(p.X / cell), (int)MathF.Floor(p.Y / cell));
    }

    private Vector2 FlowCellCenter(int cx, int cy)
    {
        float cell = MathF.Max(1f, FlowT.CellM);
        return new Vector2((cx + 0.5f) * cell, (cy + 0.5f) * cell);
    }

    private TeamFlowGrid GetFlowGrid(byte team)
    {
        if (!_flowTeams.TryGetValue(team, out TeamFlowGrid? grid))
        {
            grid = new TeamFlowGrid();
            _flowTeams[team] = grid;
        }
        return grid;
    }

    private static float DecayValue(float value, double at, double now, float halfLife)
    {
        if (value <= 0f || halfLife <= 0f)
            return 0f;
        float dt = (float)(now - at);
        return dt <= 0f ? value : value * MathF.Pow(0.5f, dt / halfLife);
    }

    private float CellHeat(in FlowCell c, out float recent, out float habit, out float prior)
    {
        FlowTuning ft = FlowT;
        recent = DecayValue(c.Recent, c.RecentAt, _now, ft.RecentHalfLifeS);
        habit = DecayValue(c.Habit, c.HabitAt, _now, ft.HabitHalfLifeS);
        float reports = recent + habit;
        prior = c.Prior > 0f ? c.Prior / (1f + 0.5f * reports) : 0f;
        return reports + prior;
    }

    /// <summary>Records an enemy report in <paramref name="team"/>'s flow grid (main tick thread only).</summary>
    internal void ReportFlow(byte team, Vector2 pos, float? z, float weight, bool alsoHabit = true)
    {
        if (weight <= 0f || !float.IsFinite(pos.X) || !float.IsFinite(pos.Y))
            return;
        TeamFlowGrid grid = GetFlowGrid(team);
        if (grid.PriorsDirty)
            RebuildFlowPriors(team, grid);
        (int cx, int cy) = FlowCellOf(pos);
        float repZ = z ?? (_map.HasGround ? _map.GroundAt(pos) : 0f);
        ulong key = FlowKeyFor(grid, cx, cy, repZ);
        grid.Cells.TryGetValue(key, out FlowCell cell);
        FlowTuning ft = FlowT;
        float prevRecent = DecayValue(cell.Recent, cell.RecentAt, _now, ft.RecentHalfLifeS);
        float prevHabit = DecayValue(cell.Habit, cell.HabitAt, _now, ft.HabitHalfLifeS);
        cell.Recent = MathF.Min(12f, prevRecent + weight);
        cell.RecentAt = _now;
        if (alsoHabit)
        {
            cell.Habit = MathF.Min(12f, prevHabit + 0.6f * weight);
            cell.HabitAt = _now;
        }
        if (cell.ZCount == 0)
            cell.Z = repZ;
        else
            cell.Z += (repZ - cell.Z) * 0.35f;
        cell.ZCount++;
        grid.Cells[key] = cell;
        grid.ReportCount++;
    }

    /// <summary>
    /// Dampens old combat/habit heat around a newly captured objective and on the newly friendly side
    /// so defenders do not stare backward at their own assault routes.
    /// </summary>
    internal void OnFlowObjectiveFlip(byte newOwner, Vector2 sitePos)
    {
        if (newOwner == 255)
            return;
        TeamFlowGrid grid = GetFlowGrid(newOwner);
        FlowTuning ft = FlowT;
        float r2 = ft.ObjectiveFlipDampenRadiusM * ft.ObjectiveFlipDampenRadiusM;
        float factor = Math.Clamp(ft.ObjectiveFlipDampenFactor, 0f, 1f);

        Vector2 ownMean = default;
        int ownCount = 0;
        foreach (MapPoint sp in _map.PointsOf(MapPointKind.Spawn))
        {
            if (sp.Team == newOwner)
            {
                ownMean += sp.Position;
                ownCount++;
            }
        }
        Vector2 friendlyDir = ownCount > 0 && Vector2.DistanceSquared(ownMean / ownCount, sitePos) > 1f
            ? Vector2.Normalize(ownMean / ownCount - sitePos) : Vector2.Zero;

        foreach (ulong key in grid.Cells.Keys)
        {
            UnpackFlowKey(key, out int cx, out int cy);
            Vector2 center = FlowCellCenter(cx, cy);
            Vector2 delta = center - sitePos;
            float d2 = delta.LengthSquared();
            bool nearSite = d2 <= r2;
            bool behindFlip = friendlyDir != Vector2.Zero && Vector2.Dot(delta, friendlyDir) > 0f && d2 <= Scaled(120f) * Scaled(120f);
            if (!nearSite && !behindFlip)
                continue;
            ref FlowCell c = ref CollectionsMarshal.GetValueRefOrNullRef(grid.Cells, key);
            c.Recent *= factor;
            c.Habit *= factor;
        }
        grid.PriorsDirty = true;
        grid.CacheInvalidatedAt = _now;
        lock (_flowCacheGate)
        {
            foreach (FlowViewKey k in _flowCache.Keys) // taking out what is being gone through is allowed
                if (k.Team == newOwner)
                    _flowCache.Remove(k);
        }
    }

    private void RebuildFlowPriors(byte team, TeamFlowGrid grid)
    {
        grid.PriorsDirty = false;
        float priorW = FlowT.PriorWeight;
        if (priorW <= 0f)
            return;

        foreach (ulong key in grid.Cells.Keys)
            CollectionsMarshal.GetValueRefOrNullRef(grid.Cells, key).Prior = 0f;

        void SeedPoint(Vector2 p, float z)
        {
            (int cx, int cy) = FlowCellOf(p);
            ulong k = FlowKeyFor(grid, cx, cy, z);
            grid.Cells.TryGetValue(k, out FlowCell c);
            c.Prior = MathF.Max(c.Prior, priorW);
            if (c.ZCount == 0)
                c.Z = z;
            grid.Cells[k] = c;
        }

        bool anyObjectiveSeed = false;
        for (int i = 0; i < _sites.Length; i++)
        {
            if (_sites[i].Owner != team)
                continue;
            anyObjectiveSeed = true;
            Vector3[][] routes = ApproachRoutes(team, i);
            foreach (Vector3[] route in routes)
            {
                for (int r = 0; r < route.Length; r++)
                    SeedPoint(Flat(route[r]), route[r].Z);
            }
            foreach (Vector2 app in Approaches(team, i))
                SeedPoint(app, _sites[i].StandZ);
        }

        for (int i = 0; i < _repairs.Length; i++)
        {
            if (_repairs[i].Home != team || _repairs[i].Owner != team)
                continue;
            Vector2 enemySpawn = NearestEnemySpawn(team, _repairs[i].Position);
            if (enemySpawn != default)
            {
                anyObjectiveSeed = true;
                Vector2 dir = enemySpawn - _repairs[i].Position;
                float len = dir.Length();
                if (len > 4f)
                {
                    dir /= len;
                    float cap = MathF.Min(len, 120f);
                    for (float step = 12f; step <= cap; step += 12f)
                    {
                        Vector2 sample = _repairs[i].Position + dir * step;
                        float z = _map.HasGround ? _map.GroundAt(sample) : _repairs[i].StandZ;
                        SeedPoint(sample, z);
                    }
                }
            }
        }

        if (!anyObjectiveSeed && _roamPoints.Length > 0 && _roamLayouts.TryGetValue(team, out RoamLayout? layout))
        {
            for (int i = 0; i < _roamPoints.Length; i++)
            {
                if (layout.Route[i] > 0.35f && layout.Front[i] > 0.35f)
                {
                    Vector3 pt = _map.PointAt(_roamPoints[i]);
                    SeedPoint(Flat(pt), pt.Z);
                }
            }
        }
    }

    internal float FlowHeat(byte team, Vector2 point, float z = float.NaN)
    {
        if (!_flowTeams.TryGetValue(team, out TeamFlowGrid? grid))
            return 0f;
        if (grid.PriorsDirty)
            RebuildFlowPriors(team, grid);
        (int cx, int cy) = FlowCellOf(point);
        return grid.Cells.TryGetValue(FlowKeyFor(grid, cx, cy, z), out FlowCell c) ? CellHeat(in c, out _, out _, out _) : 0f;
    }

    internal float FlowHabitHeat(byte team, Vector2 point, float z = float.NaN)
    {
        if (!_flowTeams.TryGetValue(team, out TeamFlowGrid? grid))
            return 0f;
        (int cx, int cy) = FlowCellOf(point);
        if (!grid.Cells.TryGetValue(FlowKeyFor(grid, cx, cy, z), out FlowCell c))
            return 0f;
        return DecayValue(c.Habit, c.HabitAt, _now, FlowT.HabitHalfLifeS);
    }

    internal float AgentFlowReach(Agent a)
    {
        FlowTuning ft = FlowT;
        if (a.EntityIndex >= 0 && _entities[a.EntityIndex].HeldItem != 0
            && Ctx.Items.TryGetValue(_entities[a.EntityIndex].HeldItem, out ItemSpec? held) && held.RangeM is { Length: >= 2 })
            return Math.Clamp(held.RangeM[1], ft.DefaultReachMinM, ft.DefaultReachMaxM);
        if (a.Gear is { Kit: { } kit })
        {
            if (kit.Role == KitRole.Marksman)
                return MathF.Min(MathF.Max(ft.DefaultReachMinM, kit.PreferredRange * ft.MarksmanReachMult), ft.MarksmanReachMaxM);
            if (kit.PreferredRange > 0f)
                return Math.Clamp(kit.PreferredRange, ft.DefaultReachMinM, ft.DefaultReachMaxM);
        }
        return ft.DefaultReachMinM;
    }

    /// <summary>
    /// Computes visible flow weights across 24 compass sectors between [<paramref name="minRange"/>, <paramref name="maxRange"/>]
    /// using a 3D cell cache `(team, cx, cy, cz, rangeBucket)` and per-tick raycast budget.
    /// Safe to read across parallel workers (cache gated by <see cref="_flowCacheGate"/>).
    /// </summary>
    internal bool FlowView(byte team, Vector3 eye, float minRange, float maxRange, Span<float> sectors24)
    {
        sectors24.Clear();
        if (!_flowTeams.TryGetValue(team, out TeamFlowGrid? grid))
            return false;
        if (grid.PriorsDirty)
            RebuildFlowPriors(team, grid);
        if (grid.Cells.Count == 0)
            return false;

        FlowTuning ft = FlowT;
        (int cx, int cy) = FlowCellOf(new Vector2(eye.X, eye.Y));
        int cz = (int)MathF.Floor(eye.Z / MathF.Max(0.5f, ft.CacheZStepM));
        int rangeBucket = (int)MathF.Round(minRange / 20f) * 32 + (int)MathF.Round(maxRange / 20f);
        FlowViewKey key = new(team, cx, cy, cz, rangeBucket);

        FlowCacheEntry? existing;
        lock (_flowCacheGate)
            _flowCache.TryGetValue(key, out existing);

        if (existing is not null && _now - existing.CachedAt <= ft.CacheTtlS && existing.CachedAt >= grid.CacheInvalidatedAt)
        {
            existing.Sectors.AsSpan().CopyTo(sectors24);
            Stats.FlowViewHits++;
            return HasPositive(sectors24);
        }

        // Cache miss: check rebuild budget.
        bool canCast = Interlocked.Increment(ref FlowRebuildsThisTick) <= Math.Max(1, ft.MaxFlowRebuildsPerTick);
        if (!canCast && existing is not null && existing.Raycasted)
        {
            existing.Sectors.AsSpan().CopyTo(sectors24);
            Stats.FlowViewHits++;
            return HasPositive(sectors24);
        }

        Stats.FlowViewMisses++;
        float minR2 = minRange * minRange;
        float maxR2 = maxRange * maxRange;
        Span<float> sumWX = stackalloc float[FlowSectors];
        Span<float> sumWY = stackalloc float[FlowSectors];
        Span<float> sumWZ = stackalloc float[FlowSectors];

        foreach (KeyValuePair<ulong, FlowCell> kv in grid.Cells)
        {
            UnpackFlowKey(kv.Key, out int gx, out int gy);
            Vector2 center = FlowCellCenter(gx, gy);
            Vector2 d = center - new Vector2(eye.X, eye.Y);
            float d2 = d.LengthSquared();
            if (d2 < MathF.Max(1f, minR2) || d2 > maxR2)
                continue;
            FlowCell cell = kv.Value;
            float heat = CellHeat(in cell, out _, out _, out _);
            if (heat <= 0.005f)
                continue;
            float dist = MathF.Sqrt(d2);
            float w = heat / (1f + dist / Scaled(60f));
            float yaw = MathF.Atan2(d.Y, d.X);
            int s = SectorOfYaw(yaw);
            sectors24[s] += w;
            sumWX[s] += center.X * w;
            sumWY[s] += center.Y * w;
            sumWZ[s] += cell.Z * w;
        }

        bool raycasted = false;
        if (canCast)
        {
            raycasted = true;
            for (int k = 0; k < FlowSectors; k++)
            {
                float w = sectors24[k];
                if (w <= 0f)
                    continue;
                Vector3 target = new(sumWX[k] / w, sumWY[k] / w, sumWZ[k] / w + EyeHeight * 0.65f);
                Interlocked.Increment(ref Stats.FlowRays);
                if (!Nav.MapLineOfSight(eye, target))
                    sectors24[k] = 0f;
            }
        }

        FlowCacheEntry entry = existing ?? new FlowCacheEntry();
        sectors24.CopyTo(entry.Sectors);
        entry.Raycasted = raycasted;
        entry.CachedAt = raycasted ? _now : _now - ft.CacheTtlS + 0.25f;
        lock (_flowCacheGate)
            _flowCache[key] = entry;
        return HasPositive(sectors24);
    }

    private static bool HasPositive(ReadOnlySpan<float> s)
    {
        for (int i = 0; i < s.Length; i++)
            if (s[i] > 0f)
                return true;
        return false;
    }

    internal static int SectorOfYaw(float yaw)
    {
        float a = yaw % MathF.Tau;
        if (a < 0f)
            a += MathF.Tau;
        return (int)(a * (FlowSectors / MathF.Tau)) % FlowSectors;
    }

    internal static float YawOfSector(int sector) => WrapAngle(sector * (MathF.Tau / FlowSectors));

    /// <summary>Best visible enemy-flow bearing from <paramref name="eye"/> within [<paramref name="minRange"/>, <paramref name="maxRange"/>].</summary>
    internal bool FlowBearing(byte team, Vector3 eye, float minRange, float maxRange, out float yaw, out float strength)
    {
        Span<float> sectors = stackalloc float[FlowSectors];
        yaw = 0f;
        strength = 0f;
        if (!FlowView(team, eye, minRange, maxRange, sectors))
            return false;
        int best = -1;
        float bestW = 0f;
        for (int k = 0; k < FlowSectors; k++)
        {
            if (sectors[k] > bestW)
            {
                bestW = sectors[k];
                best = k;
            }
        }
        if (best < 0 || bestW <= 0f)
            return false;
        yaw = YawOfSector(best);
        strength = bestW;
        return true;
    }

    /// <summary>
    /// True when the rear hemisphere (more than 120 deg from <paramref name="forwardYaw"/>)
    /// should be checked: either no teammate is within <see cref="FlowTuning.RearMateRadiusM"/> behind,
    /// or enemy flow heat is present behind, or rear threat sound/damage occurred within <see cref="FlowTuning.RearThreatWindowS"/>.
    /// </summary>
    internal bool IsRearOpen(Agent a, Vector2 position, float forwardYaw)
    {
        FlowTuning ft = FlowT;
        if (_now - a.Perception.LastRearThreatAt <= ft.RearThreatWindowS)
            return true;

        Vector2 fwd = new(MathF.Cos(forwardYaw), MathF.Sin(forwardYaw));
        bool mateBehind = false;
        float r2 = ft.RearMateRadiusM * ft.RearMateRadiusM;
        foreach (Agent other in _agents)
        {
            if (other == a || !other.Alive || other.Team != a.Team || other.EntityIndex < 0)
                continue;
            Vector2 d = PositionOf(other.EntityIndex) - position;
            float d2 = d.LengthSquared();
            if (d2 > 0.25f && d2 <= r2 && Vector2.Dot(d, fwd) < 0f)
            {
                mateBehind = true;
                break;
            }
        }
        if (!mateBehind)
            return true;

        // Even with teammates behind, allow rear checks if enemy flow heat exists in rear sectors.
        if (a.EntityIndex >= 0 && _flowTeams.TryGetValue(a.Team, out TeamFlowGrid? grid))
        {
            float reach = AgentFlowReach(a);
            float reach2 = reach * reach;
            foreach (KeyValuePair<ulong, FlowCell> kv in grid.Cells)
            {
                UnpackFlowKey(kv.Key, out int gx, out int gy);
                Vector2 d = FlowCellCenter(gx, gy) - position;
                float d2 = d.LengthSquared();
                if (d2 < 9f || d2 > reach2)
                    continue;
                if (Vector2.Dot(d, fwd) / MathF.Sqrt(d2) < -0.5f) // > 120 deg
                {
                    FlowCell cell = kv.Value;
                    float recent = DecayValue(cell.Recent, cell.RecentAt, _now, ft.RecentHalfLifeS);
                    float habit = DecayValue(cell.Habit, cell.HabitAt, _now, ft.HabitHalfLifeS);
                    if (recent + habit > 0.15f)
                        return true;
                }
            }
        }
        return false;
    }

    internal float FlowFloat(Agent a) =>
        a.Mind.OwnUnitWith((Ctx.Options.Seed * 0x9E3779B97F4A7C15UL), "flow", a.Draws.Flow++);

    internal float FlowRange(Agent a, float min, float max) => min + (max - min) * FlowFloat(a);

    internal float FlowGaussian(Agent a)
    {
        float u1 = MathF.Max(1e-6f, FlowFloat(a));
        float u2 = FlowFloat(a);
        return MathF.Sqrt(-2f * MathF.Log(u1)) * MathF.Cos(MathF.Tau * u2);
    }

    /// <summary>[guess] A glance further off than this is a far one; eyes that have gone further round one way than this go back the other; and how long that is remembered, seconds.</summary>
    private const float GlanceFarRad = 110f * MathF.PI / 180f, GlanceRoundRad = 200f * MathF.PI / 180f, GlanceTurnFadeS = 4f;

    /// <summary>
    /// Shared smart sweep across 24 sectors weighted by visible enemy flow within weapon reach,
    /// open doorways/lanes when flow is absent, proximity to <paramref name="centerYaw"/> and current scan,
    /// gated rear sectors, and wall-clearance checks. Uses keyed <see cref="FlowFloat"/> draws so the
    /// agent's combat/navigation <c>SimRng</c> stream is untouched.
    /// </summary>
    internal float PickFlowGlance(Agent a, ref EntityRecord me, Vector2 position, float centerYaw,
        float minRange, float maxRange, float? fallbackYaw = null, float maxSpreadRad = MathF.PI, bool useMainRngForOpen = false)
    {
        FlowTuning ft = FlowT;
        Vector3 eye = new(position, me.Z + EyeHeight);
        float facing = me.Yaw;
        Span<float> flow = stackalloc float[FlowSectors];
        bool hasFlow = FlowView(a.Team, eye, minRange, maxRange, flow);
        bool rearOpen = IsRearOpen(a, position, centerYaw);

        int openLanes = 0;
        if (!hasFlow)
        {
            if (a.Nav.LanesAt is not { } at || Vector2.DistanceSquared(at, position) > 4f)
            {
                a.Nav.LanesAt = position;
                a.Nav.OpenLanes = 0;
                for (int k = 0; k < WatchDirections; k++)
                {
                    float laneYaw = k * MathF.Tau / WatchDirections;
                    Vector3 far = eye + new Vector3(MathF.Cos(laneYaw), MathF.Sin(laneYaw), 0f) * LaneReach;
                    if (Nav.MapLineOfSight(eye, far))
                        a.Nav.OpenLanes |= 1 << k;
                }
            }
            openLanes = System.Numerics.BitOperations.PopCount((uint)a.Nav.OpenLanes);
            if (openLanes > 8 && fallbackYaw is { } fb && (useMainRngForOpen ? a.SimRng.NextFloat() : FlowFloat(a)) < 0.7f)
            {
                float fbDiff = MathF.Abs(WrapAngle(fb - centerYaw));
                if (fbDiff <= maxSpreadRad && (rearOpen || fbDiff <= 2f * MathF.PI / 3f) && Nav.WallClearAt(eye, fb, ft.WallClearanceM))
                    return fb;
            }
        }

        // Eyes do not go round and round: far swings are rare, and one that would carry them right round is rarer (2026-12-27).
        bool steady = Nav.CirclingOn;
        float turnedSoFar = steady ? a.Nav.GlanceTurn * MathF.Exp(-(float)(_now - a.Nav.GlanceTurnAt) / GlanceTurnFadeS) : 0f;
        float Swing(float yaw)
        {
            float turn = WrapAngle(yaw - facing);
            return (MathF.Abs(turn) > GlanceFarRad ? 0.35f : 1f) * (MathF.Abs(turnedSoFar + turn) > GlanceRoundRad ? 0.1f : 1f);
        }

        Span<float> weights = stackalloc float[FlowSectors];
        float total = 0f;
        bool useOpenLanes = !hasFlow && openLanes > 0;

        for (int k = 0; k < FlowSectors; k++)
        {
            float yaw = YawOfSector(k);
            float fromCenter = MathF.Abs(WrapAngle(yaw - centerYaw));
            if (fromCenter > maxSpreadRad)
                continue;
            bool isRear = fromCenter > 2f * MathF.PI / 3f; // > 120 deg
            float f = hasFlow ? flow[k] : 0f;

            float w = 0f;
            if (hasFlow || !useOpenLanes)
            {
                if (isRear)
                {
                    if (!rearOpen && f <= 0.1f)
                        continue;
                    w = f * 0.65f + (rearOpen ? 0.04f * (0.5f + 0.5f * a.Mind.CuriosityTrait) : 0f);
                }
                else
                {
                    float proxCenter = MathF.Exp(-(fromCenter * fromCenter) / 1.1f);
                    float fromScan = WrapAngle(yaw - a.Nav.ScanYaw);
                    float proxScan = MathF.Exp(-(fromScan * fromScan) / 0.8f);
                    w = f * 2.5f + 0.35f * proxCenter + 0.15f * proxScan;
                }
                if (MathF.Abs(WrapAngle(yaw - a.Nav.ScanYaw)) < 0.18f && hasFlow)
                    w *= 0.35f;
            }
            else if (k % 2 == 0 && (a.Nav.OpenLanes & (1 << (k / 2))) != 0)
            {
                if (isRear && !rearOpen)
                    continue;
                if (MathF.Abs(WrapAngle(yaw - a.Nav.ScanYaw)) < 0.35f)
                    continue;
                float fromScan = WrapAngle(yaw - a.Nav.ScanYaw);
                w = 0.25f + MathF.Exp(-(fromScan * fromScan) / 0.8f);
            }

            if (steady)
                w *= Swing(yaw);
            if (w <= 0.001f)
                continue;

            weights[k] = w;
            total += w;
        }

        if (useOpenLanes)
        {
            Contact? bestContact = null;
            foreach (Contact c in Ctx.Contacts)
            {
                if (c.Team != a.Team || _now - c.At > 25 || Vector2.DistanceSquared(c.Position, position) > Scaled(60f) * Scaled(60f)
                    || Vector2.DistanceSquared(c.Position, position) < 4f)
                    continue;
                if (bestContact is null || c.At > bestContact.Value.At)
                    bestContact = c;
            }
            if (bestContact is { } contact)
            {
                float cyaw = MathF.Atan2(contact.Position.Y - position.Y, contact.Position.X - position.X);
                float cDiff = MathF.Abs(WrapAngle(cyaw - centerYaw));
                if (cDiff <= maxSpreadRad && (rearOpen || cDiff <= 2f * MathF.PI / 3f)
                    && MathF.Abs(WrapAngle(cyaw - a.Nav.ScanYaw)) >= 0.35f)
                {
                    int ck = SectorOfYaw(cyaw);
                    weights[ck] += 3f;
                    total += 3f;
                }
            }
            if (a.Nav.CameFromSet && rearOpen)
            {
                float cameDiff = MathF.Abs(WrapAngle(a.Nav.CameFromYaw - centerYaw));
                if (cameDiff <= maxSpreadRad && MathF.Abs(WrapAngle(a.Nav.CameFromYaw - a.Nav.ScanYaw)) >= 0.35f)
                {
                    int ak = SectorOfYaw(a.Nav.CameFromYaw);
                    weights[ak] += 0.4f;
                    total += 0.4f;
                }
            }
        }

        if (total <= 0f)
        {
            float fbYaw = fallbackYaw ?? centerYaw;
            return Nav.WallClearAt(eye, fbYaw, ft.WallClearanceM) ? fbYaw
                : Nav.WallClearAt(eye, centerYaw, ft.WallClearanceM) ? centerYaw : a.Nav.ScanYaw;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            bool useMainRng = !hasFlow && useMainRngForOpen && attempt == 0;
            float pick = (useMainRng ? a.SimRng.NextFloat() : FlowFloat(a)) * total;
            int chosen = 0;
            for (int k = 0; k < FlowSectors; k++)
            {
                if (weights[k] <= 0f)
                    continue;
                chosen = k;
                pick -= weights[k];
                if (pick <= 0f)
                    break;
            }
            float saccade = (useMainRng ? a.SimRng.Gaussian() : FlowGaussian(a)) * ft.GlanceSaccadeRad;
            float yaw = WrapAngle(YawOfSector(chosen) + saccade);
            if (Nav.WallClearAt(eye, yaw, ft.WallClearanceM))
            {
                a.Nav.GlanceTurn = turnedSoFar + WrapAngle(yaw - facing);
                a.Nav.GlanceTurnAt = _now;
                return yaw;
            }
            Stats.GlanceWallBlocked++;
            weights[chosen] = 0f;
            total = 0f;
            for (int k = 0; k < FlowSectors; k++)
                total += weights[k];
            if (total <= 0f)
                break;
        }

        // Fallback: open sector with best flow/center/lane weight.
        float bestSectorYaw = centerYaw;
        float bestSectorScore = -1f;
        int openCount = 0;
        for (int k = 0; k < FlowSectors; k++)
        {
            float yaw = YawOfSector(k);
            float fromCenter = MathF.Abs(WrapAngle(yaw - centerYaw));
            if (fromCenter > maxSpreadRad)
                continue;
            if (fromCenter > 2f * MathF.PI / 3f && !rearOpen)
                continue;
            if (!Nav.WallClearAt(eye, yaw, ft.WallClearanceM))
                continue;
            openCount++;
            float sc = (hasFlow ? flow[k] * 3f : (useOpenLanes && k % 2 == 0 && (a.Nav.OpenLanes & (1 << (k / 2))) != 0 ? 2f : 0f))
                + MathF.Exp(-(fromCenter * fromCenter) / 1.4f);
            if (sc > bestSectorScore)
            {
                bestSectorScore = sc;
                bestSectorYaw = yaw;
            }
        }
        return openCount > 0 ? bestSectorYaw : (fallbackYaw ?? centerYaw);
    }

    internal void UpdateFlow()
    {
        FlowRebuildsThisTick = 0;
        FlowTuning ft = FlowT;
        foreach (KeyValuePair<byte, TeamFlowGrid> kv in _flowTeams)
        {
            TeamFlowGrid grid = kv.Value;
            if (grid.PriorsDirty)
                RebuildFlowPriors(kv.Key, grid);
            List<ulong>? remove = null;
            foreach (KeyValuePair<ulong, FlowCell> cellKv in grid.Cells)
            {
                FlowCell c = cellKv.Value;
                if (c.Prior > 0f)
                    continue;
                float heat = CellHeat(in c, out _, out _, out _);
                if (heat < 0.002f)
                {
                    remove ??= [];
                    remove.Add(cellKv.Key);
                }
            }
            if (remove is not null)
                foreach (ulong r in remove)
                    grid.Cells.Remove(r);
        }

        SampleRestAwareness();

        if (Ctx.Recorder.IsActive && _now >= _flowRecordNextAt)
        {
            _flowRecordNextAt = _now + MathF.Max(1f, ft.RecordIntervalS);
            RecordFlow();
        }
    }

    private void SampleRestAwareness()
    {
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || a.Vehicle.Mode != ControlMode.FootShooter)
                continue;
            if (a.Goal is not (Goal.Hold or Goal.Camp or Goal.Objective or Goal.Guard or Goal.None))
                continue;
            ref EntityRecord me = ref _entities[a.EntityIndex];
            if (me.Vx * me.Vx + me.Vy * me.Vy >= 0.09f)
                continue;
            Vector2 pos = new(me.X, me.Y);
            float reach = AgentFlowReach(a);
            if (!TryNearestEnemyOrFlow(a, ref me, pos, reach, out Vector2 target, out bool hasEnemyBehind))
                continue;

            Stats.RestSamples++;
            float desired = MathF.Atan2(target.Y - pos.Y, target.X - pos.X);
            float diff = MathF.Abs(WrapAngle(desired - me.Yaw));
            if (diff <= MathF.PI / 4f) // within 45 deg
                Stats.RestFacingEnemy++;
            if (diff > 2f * MathF.PI / 3f && !hasEnemyBehind) // > 120 deg away with no enemy behind
                Stats.RestLookingBehind++;
        }
    }

    private bool TryNearestEnemyOrFlow(Agent a, ref EntityRecord me, Vector2 pos, float reach, out Vector2 target, out bool anyBehind)
    {
        target = default;
        anyBehind = false;
        float bestD2 = reach * reach;
        bool found = false;
        Vector2 fwd = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (Ctx.EntitySeenTick[i] != _tick)
                continue;
            ref EntityRecord o = ref _entities[i];
            if (o.Kind != EntityKind.Player || (o.Flags & EntityFlags.Alive) == 0 || !Ctx.Hostile[a.Team * 256 + o.Team])
                continue;
            Vector2 d = new(o.X - pos.X, o.Y - pos.Y);
            float d2 = d.LengthSquared();
            if (d2 < 1f || d2 > reach * reach)
                continue;
            if (Vector2.Dot(d, fwd) / MathF.Sqrt(d2) < -0.5f)
                anyBehind = true;
            if (d2 < bestD2)
            {
                bestD2 = d2;
                target = new Vector2(o.X, o.Y);
                found = true;
            }
        }
        return found;
    }

    private void RecordFlow()
    {
        if (!Ctx.Recorder.IsActive || _flowTeams.Count == 0)
            return;
        Utf8JsonWriter w = Ctx.Recorder.StartJson();
        w.WriteStartObject();
        w.WriteNumber("tick"u8, _tick);
        w.WriteNumber("cell_m"u8, MathF.Max(1f, FlowT.CellM));
        w.WriteStartArray("teams"u8);
        bool any = false;
        List<(float Heat, int Cx, int Cy)> hot = _hotCells;
        foreach (KeyValuePair<byte, TeamFlowGrid> kv in _flowTeams)
        {
            hot.Clear();
            foreach (KeyValuePair<ulong, FlowCell> cellKv in kv.Value.Cells)
            {
                FlowCell c = cellKv.Value;
                float heat = CellHeat(in c, out _, out _, out _);
                if (heat < 0.05f)
                    continue;
                UnpackFlowKey(cellKv.Key, out int cx, out int cy);
                hot.Add((heat, cx, cy));
            }
            if (hot.Count == 0)
                continue;
            hot.Sort((x, y) => y.Heat.CompareTo(x.Heat));
            if (hot.Count > 80)
                hot.RemoveRange(80, hot.Count - 80);
            float cellM = MathF.Max(1f, FlowT.CellM);
            any = true;
            w.WriteStartObject();
            w.WriteNumber("team"u8, kv.Key);
            w.WriteStartArray("cells"u8);
            foreach ((float heat, int cx, int cy) in hot)
            {
                w.WriteStartArray();
                w.WriteNumberValue(MathF.Round((cx + 0.5f) * cellM, 1));
                w.WriteNumberValue(MathF.Round((cy + 0.5f) * cellM, 1));
                w.WriteNumberValue(MathF.Round(heat, 2));
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
        if (any)
            Ctx.Recorder.EndJson(MatchRecorder.BlockFlow);
    }

    private readonly List<(float Heat, int Cx, int Cy)> _hotCells = [];
}
