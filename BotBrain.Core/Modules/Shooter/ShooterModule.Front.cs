using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Holding the front line (2026-12-05, from a playtest: "My defending team just
/// immediately gave up the defending front line and sat with the hands in
/// pocket in the back by the target cars. We need to build in a better
/// defensive"). A defender's
/// posts were drawn only round its objective: in a mode where that stands
/// deep in the rear, the whole defence stood there and
/// the structures out front (its spawn bunkers, gates, the AA) were only
/// repair and charge work.
///
/// Now each defender has a duty, by persona: the front (most), another of
/// its side's structures, or the objective itself (from playtests: 60% at the
/// front; the other 40% "defending the other objectives like AA bridges and
/// gates, making repairs, or ignoring everything and only hunting for kills":
/// the hunters are the team's seekers, and repairing is done by anyone with
/// a kit whatever its duty). The front is, in each squad's area (ShooterModule.Lanes.cs)
/// or over the whole side, the side's standing structures worth holding that
/// lie within <see cref="FrontDepth"/> of the one nearest the enemy's spawn:
/// when they fall the next line becomes the front by itself. A holder posts a
/// few metres off its structure on the enemy's side, facing the way they come,
/// and moves now and then; fighting, repairing, pulling charges and hunting
/// come before holding, as they come before playing an objective.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>A defender's duty: the front (about 60% of the side with the seekers), another structure, the objective [guess at the split of the rest].</summary>
    private const float FrontShare = 0.67f, GuardShare = 0.22f;
    /// <summary>Structures worth holding at the front: bunkers, gates, the AA... not a roadblock [guess: value 0.5 and up].</summary>
    private const float FrontMinValue = 0.5f, GuardMinValue = 0.3f;
    /// <summary>A holder's post: this far from the structure, metres [guess].</summary>
    private const float HoldInner = 3f, HoldOuter = 12f;

    private const byte DutyFront = 1, DutyGuard = 2, DutyObjective = 3;
    /// <summary>How far below a fixed gun its gunner may stand (a bunker's gun on the bunker) [guess]; a body may allow the same.</summary>
    internal const float FixedGunBelow = 6f;
    /// <summary>How much more a holder of an armed structure wants to pull the charge than anyone else near (from playtests: defenders "should be trying to kill bomb planters and disarming bombs fast") [guess].</summary>
    private const float HolderDefuse = 3f;

    private readonly Dictionary<byte, (double At, bool[] Front)> _frontLines = [];

    /// <summary>A defender's duty for the match, by persona (one draw per persona; holders lean to the front, anchors and objective players back).</summary>
    private byte DutyOf(MindFrame p)
    {
        float u = p.Own("front_duty", 0f, 1f);
        if (p.Cast == CastKind.Holder || p.Archetype == PlayArchetype.Gearhead)
            u *= 0.5f;
        else if (p.Archetype == PlayArchetype.Medic)
            u = 0.45f + 0.55f * u;
        return u < _tuning.Objectives.FrontShare ? DutyFront : u < _tuning.Objectives.FrontShare + _tuning.Objectives.GuardShare ? DutyGuard : DutyObjective;
    }

    /// <summary>Whether a structure stands for its own side: theirs, not down, not under the other side's charge.</summary>
    private static bool Standing(in RepairSiteState r, byte team) => r.Home == team && r.Owner == team && r.Integrity > 0.05f && r.Reachable;

    /// <summary>
    /// Whether there is something to hold at a structure: it stands, or it is a valuable one of its side's that
    /// lies in ruins while a teammate works on it (2026-12-22, live: "my team instantly gave up on the
    /// front lines"; a fallen bunker was nobody's to hold, so whoever went to rebuild it stood there alone).
    /// </summary>
    private bool Holdable(int i, byte team)
    {
        ref RepairSiteState r = ref _repairs[i];
        if (Standing(r, team))
            return true;
        if (!Nav.FirstLineOn || r.Home != team || r.Owner != team || r.Integrity >= 1f || !r.Reachable || r.Value < RouteT.LineValue)
            return false;
        foreach (Agent o in _agents)
            if (o.Alive && o.Team == team && o.Goal == Goal.Repair && o.Objectives.RepairSite == i && Vector2.DistanceSquared(PositionOf(o.EntityIndex), r.Position) < CoverRepairM * CoverRepairM)
                return true;
        return false;
    }

    /// <summary>[guess] How near its ruined post a repairer has to be for the front's holders to come and cover it.</summary>
    private float CoverRepairM => Scaled(60f);

    /// <summary>How near the nearest of the enemy's spawn points is to a point, straight [guess: straight, not walked].</summary>
    private float EnemyDistance(byte team, Vector2 at) => Vector2.Distance(at, NearestEnemySpawn(team, at));

    /// <summary>Which structures are a side's front now, per squad area (or the whole side); worked out at most every 2 s.</summary>
    private bool[] FrontOf(byte team)
    {
        if (_frontLines.TryGetValue(team, out var cached) && _now - cached.At < 2 && cached.Front.Length == _repairs.Length)
            return cached.Front;
        bool[] front = new bool[_repairs.Length];
        // How far out each structure stands: from what the side defends (its objectives, a carried
        // objective's vehicle), the farther the more forward. Without one, how near the enemy's spawns
        // are (a side's spawn points include drop zones and forward points deep in the other side's
        // ground, 2026-12-05: so the enemy's spawns alone picked rear motor pools).
        List<Vector2> anchors = DefendedPlaces(team);
        float Out(int i)
        {
            if (anchors.Count == 0)
                return -EnemyDistance(team, _repairs[i].Position);
            float nearest = float.MaxValue;
            foreach (Vector2 p in anchors)
                nearest = MathF.Min(nearest, Vector2.Distance(p, _repairs[i].Position));
            return nearest;
        }
        Dictionary<string, float> outermost = [];
        string Lane(int i) => _repairs[i].Squads is { } s ? string.Join(",", s) : "";
        for (int i = 0; i < _repairs.Length; i++)
        {
            if (!Holdable(i, team) || _repairs[i].Value < _tuning.Objectives.FrontMinValue)
                continue;
            float d = Out(i);
            string lane = Lane(i);
            if (!outermost.TryGetValue(lane, out float n) || d > n)
                outermost[lane] = d;
        }
        for (int i = 0; i < _repairs.Length; i++)
            if (Holdable(i, team) && _repairs[i].Value >= _tuning.Objectives.FrontMinValue && outermost.TryGetValue(Lane(i), out float n)
                && Out(i) >= n - _tuning.Objectives.FrontDepth)
                front[i] = true;
        _frontLines[team] = (_now, front);
        return front;
    }

    /// <summary>
    /// Whether this defender holds a structure now instead of playing its
    /// objective, choosing (again) which when it has none, it fell, it is no
    /// longer the front, or every half minute or so.
    /// </summary>
    private bool HoldsStructure(Agent a)
    {
        if (_repairs.Length == 0 || LentTo(a) >= 0)
            return false;
        if (a.Objectives.HoldDuty == 0)
            a.Objectives.HoldDuty = DutyOf(a.Mind);
        // Its friend's structure, or none when they hold none (ShooterModule.Company.cs).
        if (a.Mind.CompanyLead is { } lead)
        {
            int with = CompanyHold(a, lead);
            if (with != a.Objectives.HoldSite)
            {
                a.Objectives.HoldSite = with;
                a.Objectives.HasPost = false;
                a.Nav.HasSteer = false;
            }
            return with >= 0;
        }
        if (a.Objectives.HoldDuty == DutyObjective)
            return false;
        if (a.Objectives.HoldSite < 0 && GunT.Enabled && IndividualityOn && AllIdlePosts(a.Team))
            return false; // nothing worth holding: its posts guard nothing (VehicleRacingModule.Guns.cs)
        bool[] front = FrontOf(a.Team);
        // Nothing to hold, or no post found at the last one: the objective until it thinks again.
        if (a.Objectives.HoldSite < 0 && _now < a.Objectives.HoldReviewAt)
            return false;
        bool valid = (uint)a.Objectives.HoldSite < (uint)_repairs.Length && Holdable(a.Objectives.HoldSite, a.Team)
            && (a.Objectives.HoldDuty != DutyFront || front[a.Objectives.HoldSite]);
        if (!valid || _now >= a.Objectives.HoldReviewAt || PlanIsNews(a))
        {
            int before = a.Objectives.HoldSite;
            NoticePlan(a);
            a.Objectives.HoldSite = PlannedHold(a, front) is var planned and >= 0 ? planned : PickHold(a, front);
            a.Objectives.HoldReviewAt = _now + (a.Objectives.HoldSite >= 0 ? a.SimRng.Range(25f, 50f) : 10f);
            if (a.Objectives.HoldSite != before)
            {
                a.Objectives.HasPost = false;
                a.Nav.HasSteer = false;
                if (a.Objectives.HoldSite >= 0)
                    Stats.HoldPicks++;
            }
        }
        return a.Objectives.HoldSite >= 0;
    }

    /// <summary>Whether everything a side has to hold is posts that guard nothing.</summary>
    private bool AllIdlePosts(byte team)
    {
        bool any = false;
        foreach (ref readonly RepairSiteState r in _repairs.AsSpan())
        {
            if (r.Home != team)
                continue;
            if (!Vehicles.IdlePost(r))
                return false;
            any = true;
        }
        return any;
    }

    /// <summary>The structure to hold: a front one (its own squad's area first), or another worth keeping; spread over holders, nearer ones likelier.</summary>
    private int PickHold(Agent a, bool[] front)
    {
        bool hasNonFront = false;
        if (a.Objectives.HoldDuty == DutyGuard)
        {
            for (int i = 0; i < _repairs.Length; i++)
            {
                ref RepairSiteState r = ref _repairs[i];
                if (Standing(r, a.Team) && !front[i] && r.Value >= _tuning.Objectives.GuardMinValue
                    && !(i == a.Work.NoRouteSite && _now < a.Work.NoRouteUntil))
                {
                    hasNonFront = true;
                    break;
                }
            }
        }
        Vector2 from = Flat(Feet(a));
        int best = -1;
        float bestScore = 0;
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (!Holdable(i, a.Team) || i == a.Work.NoRouteSite && _now < a.Work.NoRouteUntil)
                continue;
            bool wanted = (a.Objectives.HoldDuty == DutyFront || !hasNonFront) ? front[i] : !front[i] && r.Value >= _tuning.Objectives.GuardMinValue;
            if (!wanted)
                continue;
            int holders = 0;
            foreach (Agent o in _agents)
                if (o != a && o.Alive && o.Team == a.Team && o.Objectives.HoldSite == i)
                    holders++;
            float score = (a.Objectives.HoldDuty == DutyFront ? 1f : ValueWeight(r.Value)) * LaneWeight(a, r.Squads)
                / (1f + holders) / (1f + Vector2.Distance(from, r.Stand) / Scaled(200f)) * a.SimRng.Range(0.8f, 1.2f);
            if (i == a.Objectives.HoldSite)
                score *= 1.5f; // keeps what it holds unless something is clearly better
            else if (_tuning.Navigation.KeepsItsWay && Nav.WayLeadsBack(a, from, r.Stand))
                score *= 0.3f; // walked past it already
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// Holding a structure: to a post a few metres off it on the enemy's side
    /// (a fresh one every 8-20 s), then standing it, eyes on the way the enemy
    /// comes. A fight, a charge to pull or a repair is decided above this.
    /// </summary>
    internal void GuardSkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if ((uint)a.Objectives.HoldSite >= (uint)_repairs.Length || !Holdable(a.Objectives.HoldSite, a.Team))
        {
            a.Objectives.HoldSite = -1;
            a.Objectives.HasPost = false;
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
            return;
        }
        ref RepairSiteState r = ref _repairs[a.Objectives.HoldSite];
        Vector2 enemy = NearestEnemySpawn(a.Team, r.Position);
        float toward = MathF.Atan2(enemy.Y - r.Stand.Y, enemy.X - r.Stand.X);
        KeepPostOnTheWay(a, position); // ShooterModule.Circling.cs
        if (!a.Objectives.HasPost || _now >= a.Objectives.PostUntil)
        {
            a.Objectives.HasPost = false;
            if (a.Mind.CompanyLead is { Objectives.HasPost: true, Goal: Goal.Guard } friend && friend.Objectives.HoldSite == a.Objectives.HoldSite && PostBeside(a, friend))
                a.Objectives.PostDeep = false;
            // From the structure's stand spot when the map walks from it; from the structure itself when
            // the spot is sealed (a bunker's floor inside its walls, solid on the maps since 2026-12-05).
            Vector2 centre = r.Round is null && Connected(new Vector3(r.Stand, r.StandZ)) ? r.Stand : r.Position;
            bool fromStand = centre == r.Stand;
            // The restless and the bold go out to meet them, and come back (NavigationSystem.Routes.cs).
            float sortie = Nav.FirstLineOn && a.Mind.Cast != CastKind.Holder && Ctx.IndivFloat(a) < 0.2f + 0.6f * a.Mind.TraitNow(a.Mind.Restless, 0.3f)
                ? RouteT.SortieM * (0.4f + 0.6f * a.Mind.Aggression) : 0f;
            for (int attempt = 0; attempt < 20 && !a.Objectives.HasPost; attempt++)
            {
                float further = attempt < 12 ? sortie : 0f;
                float yaw = toward + a.SimRng.Gaussian() * 0.9f;
                Vector2 candidate = centre + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * a.SimRng.Range(fromStand ? _tuning.Objectives.HoldInner : _tuning.Objectives.HoldInner + 4f, _tuning.Objectives.HoldOuter + (fromStand ? 0f : 4f)) + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * further;
                if (!Nav.MapSnapToFloor(new Vector3(candidate, r.StandZ + 1f), out Vector3 floor) || MathF.Abs(floor.Z - r.StandZ) > 3f
                    || !Nav.MapStandable(floor, team: a.Team) || PostTaken(a, candidate) || !Connected(floor)
                    || fromStand && further == 0f && !Nav.MapClearPath(new Vector3(r.Stand, r.StandZ), floor, team: a.Team))
                    continue;
                a.Objectives.PostPoint = new Vector2(floor.X, floor.Y);
                a.Objectives.PostZ = floor.Z;
                float spawnYaw = MathF.Atan2(enemy.Y - floor.Y, enemy.X - floor.X);
                a.Objectives.PostLook = FlowBearing(a.Team, new Vector3(a.Objectives.PostPoint, a.Objectives.PostZ + EyeHeight), 0f, AgentFlowReach(a), out float postFlowYaw, out float str) && str > 0.05f
                    ? postFlowYaw : spawnYaw;
                a.Objectives.HasPost = true;
                a.Objectives.PostDeep = false;
            }
            if (!a.Objectives.HasPost)
            {
                // Nowhere to stand by it: this structure is left a while, and the bot thinks again.
                a.Work.NoRouteSite = a.Objectives.HoldSite;
                a.Work.NoRouteUntil = _now + 30;
                a.Objectives.HoldReviewAt = _now + 10;
                a.Objectives.HoldSite = -1;
                SetGoal(a, Goal.None);
                a.NeedsDecision = true;
                return;
            }
            a.Objectives.PostUntil = _now + a.SimRng.Range(8f, 20f);
            a.Nav.HasSteer = false;
        }
        if (Vector2.Distance(position, a.Objectives.PostPoint) > 1.2f)
        {
            // A post it keeps sticking on the way to is let go; another is drawn.
            if (a.Nav.StuckRun >= 2)
            {
                a.Objectives.HasPost = false;
                a.Nav.StuckRun = 0;
                a.Nav.Path.Clear();
                return;
            }
            Travel(a, ref me, position);
            if (Vector2.Distance(position, r.Position) < 25f)
                a.Intent.Sprint = false;
            return;
        }
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = false;
        float reach = AgentFlowReach(a);
        Vector3 eye = new(position, me.Z + EyeHeight);
        bool hasFlow = FlowBearing(a.Team, eye, 0f, reach, out float flowYaw, out float flowStr) && flowStr > 0.05f;
        if (_now >= a.Nav.ScanUntil)
        {
            float center = hasFlow ? flowYaw : a.Objectives.PostLook;
            a.Nav.ScanYaw = PickFlowGlance(a, ref me, position, center, 0f, reach);
            a.Nav.ScanUntil = _now + a.SimRng.Range(1f, 3f) / (0.5f + a.Mind.ScanHabit);
            NewScanPitch(a, position, me.Z, 20f);
        }
        a.Perception.WatchingHotLane = hasFlow;
        Vector2 drift = Ctx.EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Nav.ScanYaw + drift.X, a.Nav.ScanPitch + drift.Y);
        Stats.GuardTicks++;
    }

    /// <summary>Whether a point's floor joins the rest of the map: an objective's walking field reaches it.</summary>
    internal bool Connected(Vector3 p)
    {
        if (_sites.Length == 0)
            return true;
        foreach (Site s in _sites)
            if (float.IsFinite(s.Flow.DistanceFrom(p)))
                return true;
        return false;
    }

    /// <summary>Where a side's defended things are: the objectives it holds, a carried objective's vehicle where it is now.</summary>
    private List<Vector2> DefendedPlaces(byte team)
    {
        List<Vector2> places = [];
        foreach (Site s in _sites)
        {
            if (s.Owner != team)
                continue;
            if (s.Carry != 0)
            {
                if (_entityIndex.TryGetValue(s.Carry, out int e))
                    places.Add(new Vector2(_entities[e].X, _entities[e].Y));
            }
            else
                places.Add(s.Position);
        }
        return places;
    }

    private MapPoint[]? _spawnPoints;

    /// <summary>The enemy's spawn point nearest a point (every one of every hostile side's).</summary>
    private Vector2 NearestEnemySpawn(byte team, Vector2 at)
    {
        Vector2 best = at;
        float bestDistance = float.MaxValue;
        _spawnPoints ??= [.. _map.PointsOf(MapPointKind.Spawn)];
        foreach (MapPoint p in _spawnPoints)
        {
            if (p.Team == team || !Ctx.HostileTo(team, p.Team))
                continue;
            float d = Vector2.DistanceSquared(at, p.Position);
            if (d < bestDistance)
            {
                bestDistance = d;
                best = p.Position;
            }
        }
        return best;
    }
}
