using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>What a body can do on a course seen from the side: how it runs, leaps, is drawn up by a hook.</summary>
internal readonly record struct CourseLegs(float RunMS, float AirMS, float UpMS, float SecondUpMS, float GravityMS2, float HookReachM, float HookRiseM, float HookMS)
{
    /// <summary>How high it gets with one leap, and with a second in the air.</summary>
    public float RiseM => UpMS * UpMS / (2 * GravityMS2);
    public float SecondRiseM => RiseM + SecondUpMS * SecondUpMS / (2 * GravityMS2);

    /// <summary>How long a leap is in the air until it comes down on something this much higher (or, below 0, lower); 0 when it does not get so high.</summary>
    public float AirS(float higherM, bool twice)
    {
        float top = twice ? SecondRiseM : RiseM;
        if (UpMS <= 0 || higherM > top || twice && SecondUpMS <= 0)
            return 0;
        return UpMS / GravityMS2 + (twice ? SecondUpMS / GravityMS2 : 0) + MathF.Sqrt(2 * (top - higherM) / GravityMS2);
    }

    public static CourseLegs Of(ControlContract mode, float gravity)
    {
        MoveVerb? leap = null, hook = null;
        foreach (MoveVerb v in mode.Moves ?? [])
        {
            if (v.Kind == MoveKinds.Leap && (leap is null || v.UpMS + v.SecondUpMS > leap.UpMS + leap.SecondUpMS))
                leap = v;
            else if (v.Kind == MoveKinds.Pull && (hook is null || v.ReachM > hook.ReachM))
                hook = v;
        }
        float run = mode.Move.WalkMS;
        return new CourseLegs(run, MathF.Max(leap?.AirMaxMS ?? 0, MathF.Max(leap?.RunMS ?? 0, run)), leap?.UpMS ?? 0, leap?.SecondUpMS ?? 0,
            leap is { GravityMS2: > 0 } ? leap.GravityMS2 : gravity > 0 ? gravity : 9.81f, hook?.ReachM ?? 0, hook?.RiseM ?? 0, hook?.SpeedMS ?? 0);
    }
}

/// <summary>How to get from one thing to stand on to the next.</summary>
internal enum CourseStep : byte { None, Drop, Leap, DoubleLeap, Hook, ChangePlane }

/// <param name="From">Where from and to, by index in <see cref="SideScroll25DMap.Platforms"/>.</param>
/// <param name="TakeX">Where to leave the one, and where to come down on the other; for one that moves, as it lay when this was worked out.</param>
/// <param name="CostS">Seconds, and a little for what can go wrong.</param>
internal readonly record struct CourseLink(int From, int To, CourseStep Step, float TakeX, float LandX, float CostS);

/// <summary>
/// The way along a course seen from the side (V2-I): which leap leads from where to where, and in what order. A leap is the game's own, as
/// it tells of it (<see cref="MoveVerb"/>); what moves is where its entity says, and is waited for by where it will be on coming down.
/// </summary>
internal sealed class SideScroll25DNavigator(SideScroll25DMap map) : ISpatialNavigator
{
    /// <summary>Of what a leap can reach, the share that is counted on; and how far in from an edge one leaves and lands, m. [guess]</summary>
    private const float Trusted = 0.85f, EdgeM = 0.35f;
    /// <summary>Feet this near a top are on it, m.</summary>
    internal const float StandsM = 0.3f;

    public SideScroll25DMap Map { get; } = map;

    /// <summary>For what moves: where it is, how fast it goes, and how far it has been seen to go each way.</summary>
    private struct Mover
    {
        public Vector2 At, Velocity, Low, High;
        public bool Known;
    }

    private readonly Mover[] _movers = new Mover[map.Platforms.Length];
    private readonly Dictionary<CourseLegs, CourseLink[][]> _links = [];
    private readonly Dictionary<(CourseLegs, int), (float ToGo, CourseLink Next)[]> _ways = [];

    /// <summary>Takes in where the things that move are now.</summary>
    public void Follow(WorldContext ctx)
    {
        bool wider = false;
        for (int i = 0; i < Map.Platforms.Length; i++)
        {
            if (!Map.Platforms[i].Moves || !ctx.EntityIndex.TryGetValue(Map.Platforms[i].Entity, out int e))
                continue;
            ref Mover m = ref _movers[i];
            ref EntityRecord r = ref ctx.Entities[e];
            m.At = new Vector2(r.X, r.Z);
            m.Velocity = new Vector2(r.Vx, r.Vz);
            // Half a metre further than ever seen is news; so is the first sight of it.
            if (m.Known && Vector2.Min(m.At, m.Low + new Vector2(0.5f)) is var low && low.X >= m.Low.X && low.Y >= m.Low.Y && m.At.X <= m.High.X && m.At.Y <= m.High.Y)
                continue;
            m.Low = m.Known ? Vector2.Min(m.Low, m.At - new Vector2(0.5f)) : m.At;
            m.High = m.Known ? Vector2.Max(m.High, m.At + new Vector2(0.5f)) : m.At;
            m.Known = wider = true;
        }
        if (wider)
        {
            _links.Clear();
            _ways.Clear();
        }
    }

    // ---- Where things are ----

    public Vector2 Velocity(int platform) => _movers[platform].Velocity;

    /// <summary>Where a platform lies in so many seconds: one that turns back where it has turned before is taken to do so again.</summary>
    private Vector2 Shift(int platform, float inS)
    {
        ref readonly Mover m = ref _movers[platform];
        if (!Map.Platforms[platform].Moves)
            return default;
        return new Vector2(There(m.At.X + m.Velocity.X * inS, m.Low.X, m.High.X), There(m.At.Y + m.Velocity.Y * inS, m.Low.Y, m.High.Y));

        static float There(float at, float low, float high) => Math.Clamp(at > high ? 2 * high - at : at < low ? 2 * low - at : at, low, high);
    }

    public (float Left, float Right) Ends(int platform, float inS = 0)
    {
        float dx = Shift(platform, inS).X;
        return (Map.Platforms[platform].Left + dx, Map.Platforms[platform].Right + dx);
    }

    public float TopAt(int platform, float x, float inS = 0)
    {
        Vector2 d = Shift(platform, inS);
        return Map.Platforms[platform].TopAt(x - d.X) + d.Y;
    }

    /// <summary>What feet stand on; -1 for nothing.</summary>
    public int Under(Vector3 feet)
    {
        int plane = Map.PlaneOf(feet.Y), best = -1;
        float nearest = StandsM;
        for (int i = 0; i < Map.Platforms.Length; i++)
        {
            (float left, float right) = Ends(i);
            if (Map.Platforms[i].Plane == plane && feet.X >= left - StandsM && feet.X <= right + StandsM && MathF.Abs(TopAt(i, feet.X) - feet.Z) is var off && off <= nearest)
                (best, nearest) = (i, off);
        }
        return best;
    }

    /// <summary>The first thing at or below a place, at its depth; -1 for a pit.</summary>
    public int Below(Vector3 at)
    {
        int plane = Map.PlaneOf(at.Y), best = -1;
        float top = float.NegativeInfinity;
        for (int i = 0; i < Map.Platforms.Length; i++)
        {
            (float left, float right) = Ends(i);
            if (Map.Platforms[i].Plane == plane && at.X >= left && at.X <= right && TopAt(i, at.X) is var z && z <= at.Z + StandsM && z > top)
                (best, top) = (i, z);
        }
        return best;
    }

    // ---- From one to the next ----

    /// <summary>
    /// How to get from one to another as they lie now (or, for one that moves, <paramref name="ever"/> anywhere it has been seen): null when no
    /// leap reaches.
    /// </summary>
    public CourseLink? Between(int from, int to, in CourseLegs legs, bool ever)
    {
        ref readonly SideScroll25DMap.Platform a = ref Map.Platforms[from], b = ref Map.Platforms[to];
        int planes = Math.Abs(a.Plane - b.Plane);
        if (from == to || planes > 1 || a.Moves && !_movers[from].Known || b.Moves && !_movers[to].Known)
            return null;
        (float al, float ar) = Ends(from);
        (float bl, float br) = Ends(to);
        float lowest = 0, slackA = 0, slackB = 0;
        if (ever)
        {
            slackA = a.Moves ? _movers[from].High.X - _movers[from].Low.X : 0;
            slackB = b.Moves ? _movers[to].High.X - _movers[to].Low.X : 0;
            (al, ar) = a.Moves ? (a.Left + _movers[from].Low.X, a.Right + _movers[from].High.X) : (al, ar);
            (bl, br) = b.Moves ? (b.Left + _movers[to].Low.X, b.Right + _movers[to].High.X) : (bl, br);
            lowest = (a.Moves ? _movers[from].High.Y - _movers[from].Low.Y : 0) + (b.Moves ? _movers[to].High.Y - _movers[to].Low.Y : 0);
        }
        float overlapLeft = MathF.Max(al, bl) + EdgeM, overlapRight = MathF.Min(ar, br) - EdgeM;
        float wait = slackA + slackB > 0 || lowest > 0 ? 1.5f : 0;
        if (overlapRight >= overlapLeft)
        {
            // One above, below or behind the other.
            float x = (overlapLeft + overlapRight) / 2, up = TopAt(to, x) - TopAt(from, x) - lowest;
            if (planes == 1)
                return up <= 0.05f ? new(from, to, CourseStep.ChangePlane, x, x, 0.4f + wait)
                    : up <= Trusted * legs.RiseM ? new(from, to, CourseStep.Leap, x, x, 0.9f + wait)
                    : up <= Trusted * legs.SecondRiseM ? new(from, to, CourseStep.DoubleLeap, x, x, 1.4f + wait)
                    : null;
            if (up > 0 && b.OneWay)
                return up <= Trusted * legs.RiseM ? new(from, to, CourseStep.Leap, x, x, 0.9f + wait)
                    : up <= Trusted * legs.SecondRiseM ? new(from, to, CourseStep.DoubleLeap, x, x, 1.4f + wait) : null;
            if (up < 0)
            {
                // Off the end of the upper one that the lower goes on beyond.
                if (br > ar + 2 * EdgeM)
                    return new(from, to, CourseStep.Drop, ar - EdgeM, ar + 2 * EdgeM, 0.6f + wait);
                if (bl < al - 2 * EdgeM)
                    return new(from, to, CourseStep.Drop, al + EdgeM, al - 2 * EdgeM, 0.6f + wait);
                return null;
            }
            // Solid, and overhead: up beside its end.
            if (al < bl - 2 * EdgeM)
                return Leap(from, to, MathF.Min(ar, bl) - 2 * EdgeM, bl + EdgeM, lowest, wait, legs);
            return ar > br + 2 * EdgeM ? Leap(from, to, MathF.Max(al, br) + 2 * EdgeM, br - EdgeM, lowest, wait, legs) : null;
        }
        return bl > ar - 2 * EdgeM ? Leap(from, to, ar - EdgeM, bl + EdgeM, lowest, wait, legs) : Leap(from, to, al + EdgeM, br - EdgeM, lowest, wait, legs);
    }

    private CourseLink? Leap(int from, int to, float takeX, float landX, float lowest, float wait, in CourseLegs legs)
    {
        float across = MathF.Abs(landX - takeX), up = TopAt(to, landX) - TopAt(from, takeX) - lowest;
        if (up <= Trusted * legs.RiseM && across <= Trusted * legs.AirMS * legs.AirS(up, twice: false))
            return new(from, to, CourseStep.Leap, takeX, landX, 0.3f + across / legs.AirMS + wait);
        if (up <= Trusted * legs.SecondRiseM && across <= Trusted * legs.AirMS * legs.AirS(up, twice: true))
            return new(from, to, CourseStep.DoubleLeap, takeX, landX, 0.8f + across / legs.AirMS + wait);
        if (legs.HookReachM > 0 && Map.Platforms[from].Plane == Map.Platforms[to].Plane && up <= Trusted * legs.HookRiseM && MathF.Sqrt(across * across + up * up) <= Trusted * legs.HookReachM)
            return new(from, to, CourseStep.Hook, takeX, landX, 1.2f + across / MathF.Max(1f, legs.HookMS) + wait);
        return null;
    }

    /// <summary>
    /// Whether a leap from here and now comes down on another platform, where that will be by then: <paramref name="landX"/> is where. The
    /// share of its reach that is counted on, <paramref name="trusted"/>, is the player's to say: the sure of themselves leap for less.
    /// </summary>
    public bool Reaches(Vector3 feet, int to, in CourseLegs legs, bool twice, float trusted, out float landX, out float airS)
    {
        airS = legs.AirS(TopAt(to, feet.X) - feet.Z, twice);
        for (int again = 0; again < 2; again++) // what goes up or down is somewhere else by then, and so is the time it takes
            airS = legs.AirS(TopAt(to, feet.X, airS) - feet.Z, twice);
        (float left, float right) = Ends(to, airS);
        landX = right - left <= 2 * EdgeM ? (left + right) / 2 : Math.Clamp(feet.X, left + EdgeM, right - EdgeM);
        float across = landX - feet.X;
        return airS > 0 && MathF.Abs(across) <= trusted * legs.AirMS * airS;
    }

    private CourseLink[][] Links(in CourseLegs legs)
    {
        if (_links.TryGetValue(legs, out CourseLink[][]? known))
            return known;
        List<CourseLink>[] into = [.. Map.Platforms.Select(_ => new List<CourseLink>())];
        for (int a = 0; a < into.Length; a++)
            for (int b = 0; b < into.Length; b++)
                if (Between(a, b, legs, ever: true) is { } link)
                    into[b].Add(link); // by where it leads, which is how a way is worked out
        return _links[legs] = [.. into.Select(l => l.ToArray())];
    }

    /// <summary>The next leap of the way from one platform to another; null when there is none, or it is the same one.</summary>
    public CourseLink? Next(int from, int to, in CourseLegs legs) => from == to || from < 0 || to < 0 ? null : Way(to, legs)[from] is { ToGo: < float.PositiveInfinity } way ? way.Next : null;

    /// <summary>How long the way takes, s, running included; infinite for none.</summary>
    public float ToGoS(int from, float x, int to, float toX, in CourseLegs legs)
    {
        if (from < 0 || to < 0)
            return float.PositiveInfinity;
        if (from == to)
            return MathF.Abs(toX - x) / legs.RunMS;
        (float ToGo, CourseLink Next) way = Way(to, legs)[from];
        return way.ToGo + (float.IsFinite(way.ToGo) ? MathF.Abs(way.Next.TakeX - x) / legs.RunMS : 0);
    }

    private (float ToGo, CourseLink Next)[] Way(int to, in CourseLegs legs)
    {
        if (_ways.TryGetValue((legs, to), out (float ToGo, CourseLink Next)[]? known))
            return known;
        CourseLink[][] links = Links(legs);
        (float ToGo, CourseLink Next)[] way = new (float, CourseLink)[Map.Platforms.Length];
        Array.Fill(way, (float.PositiveInfinity, default));
        way[to] = (0, default);
        PriorityQueue<int, float> open = new();
        open.Enqueue(to, 0);
        while (open.TryDequeue(out int at, out float cost))
        {
            if (cost > way[at].ToGo)
                continue;
            foreach (CourseLink l in links[at])
            {
                // From where one comes down to where one leaves again.
                float next = cost + l.CostS + (at == to ? 0 : MathF.Abs(way[at].Next.TakeX - l.LandX) / legs.RunMS);
                if (next < way[l.From].ToGo)
                {
                    way[l.From] = (next, l);
                    open.Enqueue(l.From, next);
                }
            }
        }
        return _ways[(legs, to)] = way;
    }

    // ---- What the brain asks of any ground ----

    public FlowField MapBuildFlowField(Vector3 target) => Map.Ground.BuildFlowField(target);

    public bool MapFindPath(Vector3 from, Vector3 to, List<Vector3> path, int maxNodes, bool allowBreachable = false, int team = WorldContext.NoTeam)
    {
        path.Clear();
        int a = Below(from), b = Below(to);
        if (a < 0 || b < 0 || _links.Count == 0)
            return false;
        CourseLegs legs = _links.Keys.First();
        for (int steps = 0; a != b && steps < Map.Platforms.Length; steps++)
        {
            if (Next(a, b, legs) is not { } link)
                return false;
            path.Add(new Vector3(link.TakeX, Map.PlanesY[Map.Platforms[a].Plane], TopAt(a, link.TakeX)));
            path.Add(new Vector3(link.LandX, Map.PlanesY[Map.Platforms[link.To].Plane], TopAt(link.To, link.LandX)));
            a = link.To;
        }
        path.Add(to);
        return a == b;
    }

    public bool MapClearPath(Vector3 a, Vector3 b, int team = WorldContext.NoTeam) => Under(a) is >= 0 and var on && on == Under(b);
    public bool MapLineOfSight(Vector3 a, Vector3 b) => true; // seen from the side, nothing is behind anything
    public float MapRaycast(Vector3 origin, Vector3 direction, float maxDistance) => maxDistance;
    public bool MapOpenLine(Vector3 a, Vector3 b) => true;
    public bool MapStandable(Vector3 feet, int team = WorldContext.NoTeam) => Under(feet) >= 0;
    public bool MapOnFloor(Vector3 feet) => Under(feet) >= 0;

    public bool MapSnapToFloor(Vector3 point, out Vector3 floor)
    {
        int on = Below(point);
        floor = on < 0 ? point : point with { Z = TopAt(on, point.X) };
        return on >= 0;
    }
}
