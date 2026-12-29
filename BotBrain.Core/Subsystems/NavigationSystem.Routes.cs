using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class NavigationSystem
{
    internal bool RoutesOn => IndividualityOn && RouteT.Enabled && _map.Nav is not null;
    internal bool FirstLineOn => IndividualityOn && RouteT.Enabled && RouteT.FirstLine;

    // ---- Own ways. ----

    private const float WayCell = 8f;
    /// <summary>Where each side's players have lately set out to walk: a count per cell, fading.</summary>
    private readonly WalkedCells _waysTaken = new();
    internal int WalkedSquares => _waysTaken.Count;

    private static (int, int) WayCellOf(Vector2 p) => ((int)MathF.Floor(p.X / WayCell), (int)MathF.Floor(p.Y / WayCell));

    /// <summary>Smooth noise over the ground, 0 to 1, its own for every seed.</summary>
    internal static float GroundTaste(ulong seed, Vector2 p, float cell)
    {
        float fx = p.X / cell, fy = p.Y / cell;
        int x = (int)MathF.Floor(fx), y = (int)MathF.Floor(fy);
        float tx = fx - x, ty = fy - y;
        tx = tx * tx * (3 - 2 * tx);
        ty = ty * ty * (3 - 2 * ty);
        static float At(ulong s, int x, int y)
        {
            ulong h = s ^ ((ulong)(uint)x * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL);
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            return (h >> 40) / (float)(1 << 24);
        }
        float low = At(seed, x, y) * (1 - tx) + At(seed, x + 1, y) * tx, high = At(seed, x, y + 1) * (1 - tx) + At(seed, x + 1, y + 1) * tx;
        return low * (1 - ty) + high * ty;
    }

    /// <summary>How far from the shortest way this player strays, 0.2 to 3: the nosy, the sly, flankers and loners most.</summary>
    internal float Strays(Agent a)
    {
        float s = 0.5f + 0.8f * a.Char.Nosy + 0.6f * a.Char.Sly + PersonaHash.Float(a.P.Seed, "way_strays", -0.2f, 0.6f);
        if (a.P.Archetype == PlayArchetype.Flanker)
            s += 1f;
        else if (a.P.Archetype == PlayArchetype.Rusher)
            s *= 0.6f;
        if (a.Social.LoneWolf)
            s += 0.8f;
        else if (a.Social.Party < 0)
            s += 0.3f;
        return Math.Clamp(s * RouteT.Stray, 0.2f, 3f);
    }

    /// <summary>How much it minds going where the enemy was lately met: 0 for the bold, about 2 for the timid and the sly.</summary>
    private float MindsDanger(Agent a) =>
        Math.Clamp(1.5f * (1f - a.P.Nerve) + 0.8f * a.Char.Sly - 0.6f * a.P.Aggression - 0.5f * Mind.FeltDrive(a), 0f, 2f);

    /// <summary>
    /// Steers a far walk along the player's own way, asking for one first. False
    /// while it has none (close by, still being worked out, no way): the caller
    /// steers as it did before.
    /// </summary>
    /// <param name="shared">There is a shared way right to that place, which it walks until its own has come: its own is not worth turning round for.</param>
    internal bool OwnWaySteer(Agent a, Vector2 position, Vector2 to, float toZ, float direct = 0f, bool hurried = false, int? breach = null, bool shared = false)
    {
        if (!RoutesOn)
            return false;
        TickPart was = Stats.Turn(TickPart.Navigation);
        bool steers = SteerOwnWay(a, position, to, toZ, direct, hurried, breach, shared) || !shared && WaitsForOwnWay(a, position);
        Stats.Turn(was);
        return steers;
    }

    private bool SteerOwnWay(Agent a, Vector2 position, Vector2 to, float toZ, float direct, bool hurried, int? breach, bool shared)
    {
        float left = Vector2.Distance(position, to);
        if (a.Way.Points.Count > 0)
        {
            if (a.Nav.StuckRun >= 2 || (Vector2.DistanceSquared(a.Way.To, to) > 6f * 6f && !WayStillServes(a, position, to, toZ, left, direct, hurried, breach))
                || left < RouteT.HandOverM && !(NavT.KeepsItsWay && WayLeft(a, position) > 1.5f * RouteT.HandOverM))
                DropOwnWay(a, a.Nav.StuckRun >= 2 ? 10f : 0f);
            else if (FollowOwnWay(a, position))
            {
                if (!hurried && a.Way.Job is null && EnemyOnTheWay(a, position))
                {
                    // It walks on along the old one until the new one is there.
                    Stats.OwnWayNews++;
                    AskOwnWay(a, position, to, toZ, direct, false, breach);
                }
                CollectOwnWay(a, to, shared);
                return true;
            }
            else
            {
                Stats.OwnWayLost++;
                DropOwnWay(a, 1f * (1 << Math.Min(a.Way.Losses++, 4)));
            }
        }
        if (a.Way.Job is not null)
            return CollectOwnWay(a, to, shared) && FollowOwnWay(a, position);
        if (left >= RouteT.FromM && _now >= a.Way.RetryAt)
            AskOwnWay(a, position, to, toZ, direct, hurried, breach); // sets off the usual way meanwhile
        return false;
    }

    private NavigationTuning NavT => _tuning.Navigation;

    /// <summary>How far it still is along its own way: near as the crow flies is not near when the way goes round.</summary>
    private static float WayLeft(Agent a, Vector2 position)
    {
        float left = 0;
        Vector2 from = position;
        for (int i = Math.Max(1, a.Way.Index); i < a.Way.Points.Count; i++)
        {
            left += Vector2.Distance(from, Flat(a.Way.Points[i]));
            from = Flat(a.Way.Points[i]);
        }
        return left;
    }

    /// <summary>
    /// Where it is going has moved a little for how far off it is: it walks on along the way it has while a new one is
    /// worked out. Dropping it turned it onto the shared way and, half a second on, back onto its own (2026-12-28).
    /// </summary>
    private bool WayStillServes(Agent a, Vector2 position, Vector2 to, float toZ, float left, float direct, bool hurried, int? breach)
    {
        if (!NavT.KeepsItsWay || left < RouteT.FromM || Vector2.Distance(a.Way.To, to) > 0.35f * left)
            return false;
        if (a.Way.Job is null)
            AskOwnWay(a, position, to, toZ, direct, hurried, breach);
        return a.Way.Job is not null;
    }

    /// <summary>
    /// Whether a way that has just come would turn it round, when it is walking already: it set off by the shared way half a
    /// second ago. A player goes on the way they took; the commonest cause of all of pacing to and fro (2026-12-28).
    /// </summary>
    internal bool TurnsItRound(Agent a, Vector2 position)
    {
        if (!NavT.KeepsItsWay)
            return false;
        Vector2 going = new(_entities[a.EntityIndex].Vx, _entities[a.EntityIndex].Vy);
        float speed = going.Length(), ahead = 0;
        if (speed < WalkingMS)
            return false;
        Vector2 at = position;
        for (int i = Math.Max(1, a.Way.Index); i < a.Way.Points.Count; i++)
        {
            // Where the way has it some steps on, whatever little hooks it makes at first.
            Vector2 next = Flat(a.Way.Points[i]);
            float leg = Vector2.Distance(at, next);
            if (ahead + leg >= AtHandM)
            {
                Vector2 there = Vector2.Lerp(at, next, (AtHandM - ahead) / leg) - position;
                return Vector2.Dot(there, going) < BackCos * there.Length() * speed;
            }
            ahead += leg;
            at = next;
        }
        return false;
    }

    private static void DropOwnWay(Agent a, float waitS, double now)
    {
        a.Way.Points.Clear();
        a.Way.Index = 0;
        a.Way.Job = null;
        a.Way.RetryAt = now + waitS;
    }

    internal void DropOwnWay(Agent a, float waitS) => DropOwnWay(a, waitS, _now);

    /// <summary>[guess] Ticks from asking to taking up an own way (half a second), and the most asked for at once.</summary>
    private const uint OwnWayTicks = 15;
    private const int OwnWaysAtOnce = 8;
    private readonly Queue<uint> _ownWaysDue = [];

    /// <summary>What one search needs to know, copied when it is asked for: the worker must not look at the world.</summary>
    internal sealed record WayTaste(ulong Habit, ulong Life, float Strays, float Crowd, float Minds, Vector2 KilledFrom, bool Sore,
        WalkedNow Taken, (Vector2 At, float Weight)[] Heat, float HeatReach, float SoreReach, float HabitShare = 0.6f)
    {
        /// <summary>What it believes and what it remembers, all eight of each as they were when it asked (V2-F), and the time then: a copy, never the player's own.</summary>
        public BeliefRing Beliefs { get; init; }
        public MemoryRing Spots { get; init; }
        public double Now { get; init; }
        public float BeliefFade { get; init; } = 25f;
        /// <summary>How much dearer the middle of a place is that it died at twice, and how far that reaches.</summary>
        public float TrapCost { get; init; }
        public float TrapReach { get; init; } = 12f;

        /// <summary>The enemy as it knows of them, and the traps, as places with a weight.</summary>
        private ((Vector2 At, float Weight)[] Heat, Vector2[] Traps) Known()
        {
            BeliefRing beliefs = Beliefs;
            MemoryRing spots = Spots;
            List<(Vector2, float)> heat = [.. Heat];
            for (int i = 0; i < beliefs.Count; i++)
                heat.Add((Flat(beliefs.Held[i].At), beliefs.Held[i].Danger * MathF.Exp(-(float)(Now - beliefs.Held[i].LearnedAt) / BeliefFade)));
            List<Vector2> traps = [];
            for (int i = 0; TrapCost > 0 && i < spots.Count; i++)
                if (spots.Held[i].Trap)
                    traps.Add(Flat(spots.Held[i].At));
            return ([.. heat], [.. traps]);
        }

        /// <summary>The level in 4 m squares, row by row, 0 where not worked out yet (a cost is 1 or more). One a thread: a search asks for tens of thousands.</summary>
        [ThreadStatic] private static float[]? _cells;

        /// <summary>How many times its length a stretch counts, worked out once per 4 m of ground.</summary>
        public Func<Vector2, float> Cost(GridMap map, float scale)
        {
            int left = (int)MathF.Floor(map.Origin.X / 4f), low = (int)MathF.Floor(map.Origin.Y / 4f);
            int wide = (int)(map.WorldWidth / 4f) + 2, size = wide * ((int)(map.WorldHeight / 4f) + 2);
            if (_cells is null || _cells.Length < size)
                _cells = new float[size];
            else
                Array.Clear(_cells, 0, size);
            float[] cells = _cells;
            ((Vector2 At, float Weight)[] known, Vector2[] traps) = Known();
            return p =>
            {
                int x = (int)MathF.Floor(p.X / 4f), y = (int)MathF.Floor(p.Y / 4f), column = x - left, i = (y - low) * wide + column;
                bool kept = (uint)column < (uint)wide && (uint)i < (uint)size; // floor beyond the map's edge is worked out each time
                if (kept && cells[i] > 0)
                    return cells[i];
                Vector2 at = new(x * 4f + 2f, y * 4f + 2f);
                float taste = HabitShare * GroundTaste(Habit, at, 45f) + (1f - HabitShare) * GroundTaste(Life, at, 28f);
                (int X, int Y) square = WayCellOf(at);
                float cost = 1f + Strays * scale * 2f * Math.Clamp((taste - 0.25f) * 2f, 0f, 1f)
                    + Crowd * MathF.Min(Taken.At(square.X, square.Y), 6f) * 0.35f;
                float heat = 0;
                foreach ((Vector2 h, float w) in known)
                    heat += w * MathF.Exp(-Vector2.DistanceSquared(h, at) / (HeatReach * HeatReach));
                cost += Minds * MathF.Min(heat, 2f);
                foreach (Vector2 trap in traps)
                    cost += TrapCost * MathF.Exp(-Vector2.DistanceSquared(trap, at) / (TrapReach * TrapReach));
                if (Sore)
                    cost += 1.5f * MathF.Exp(-Vector2.DistanceSquared(at, KilledFrom) / (SoreReach * SoreReach));
                if (kept)
                    cells[i] = cost;
                return cost;
            };
        }
    }

    private void AskOwnWay(Agent a, Vector2 position, Vector2 to, float toZ, float direct, bool hurried, int? breach)
    {
        while (_ownWaysDue.Count > 0 && _ownWaysDue.Peek() <= _tick)
            _ownWaysDue.Dequeue();
        if (Ctx.Closed || _ownWaysDue.Count >= OwnWaysAtOnce)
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
        bool together = a.Social.Party >= 0 && !a.Social.LoneWolf;
        // Friends share a taste, so they set out the same way; its own is half habit, half this life.
        ulong habit = PersonaHash.Hash(together ? (ulong)a.Social.Party * 7919UL + Ctx.Options.Seed : a.P.Seed, "way_habit");
        WalkedNow taken = WalkedNow.Rent(a.Team); // given back when the search is done
        _waysTaken.CopyTo(taken, a.Team, _now, RouteT.CrowdFadeS);
        float minds = hurried ? 0f : MindsDanger(a);
        List<(Vector2, float)> heat = [];
        bool own = Mind.BeliefsOn;
        if (minds > 0.05f && !own)
            foreach (Contact c in Ctx.Contacts)
                if (c.Team == a.Team && _now - c.At < 3 * Ctx.ContactFade)
                    heat.Add((c.Position, MathF.Exp(-(float)(_now - c.At) / Ctx.ContactFade)));
        if (minds > 0.05f && !own)
            AddFallHeat(a, heat); // PerceptionSystem.UnderFire.cs
        float strays = Strays(a) * (hurried ? 0.25f : 1f);
        WayTaste taste = new(habit, PersonaHash.Hash(habit, "way_life", together ? (int)(_now / 90) : a.Spawn.Lives), strays,
            RouteT.Crowd * (together ? 0.5f : a.Social.LoneWolf ? 1.6f : 1f), minds, a.Plan.KilledFrom,
            a.Plan.KilledFrom != default && !hurried && a.Char.Stubborn < 0.6f && a.Char.Spiteful < 0.7f, taken, [.. heat], Ctx.ContactReach, Scaled(25f),
            HabitShare: _tuning.Individuality.StickySignatures ? 0.85f : 0.6f)
        {
            Beliefs = own && minds > 0.05f ? a.Knows.Beliefs : default, Spots = Mind.EpisodesOn ? a.Knows.Spots : default, Now = _now, BeliefFade = Ctx.ContactFade,
            // In a hurry it takes its chances; the stubborn and the spiteful mind it a little all the same.
            TrapCost = !Mind.EpisodesOn || hurried ? 0f : MindSystem.LearnsFromTraps(a) ? 3f : 1f, TrapReach = Scaled(12f),
        };
        if (!(direct > 0) || !float.IsFinite(direct))
            direct = 1.3f * Vector2.Distance(position, to);
        // Out of the way, not the grand tour.
        float longest = direct * (1.3f + 0.25f * strays) + 15f;
        float wave = PersonaHash.Float(a.P.Seed, "way_wave", 35f, 80f);
        float swing = RouteT.BendM * (0.25f + PersonaHash.Unit(a.P.Seed, "way_swing")), phase = IndivRange(a, 0f, wave);
        Vector3 feet = Feet(a), end = new(to, toZ);
        GridMap map = _map;
        NavOverlaySnapshot? overlay = OverlayOf(a.Team, feet);
        Stats.PathRequests++;
        a.Way.To = to;
        a.Way.JobTick = _tick + OwnWayTicks;
        _ownWaysDue.Enqueue(a.Way.JobTick);
        a.Way.Job = Ctx.InBackground(() =>
        {
            try
            {
                return SearchOwnWay(map, overlay, feet, end, breach, taste, longest, swing, wave, phase, ct);
            }
            finally
            {
                taste.Taken.GiveBack();
            }
        }, ct);
    }

    /// <summary>A way on open floor; else, for work on a structure, over the floor a shut barrier marks, as <see cref="MapFindPathToWork"/>.</summary>
    private static bool FindWay(NavMap nav, Vector3 from, Vector3 to, List<Vector3> corners, CancellationToken ct, NavOverlaySnapshot? overlay, int? breach, Func<Vector2, float> taste) =>
        nav.FindPath(from, to, corners, ct, overlay, taste: taste)
        || breach is int own && nav.FindPath(from, to, corners, ct, overlay, allowBreachable: true, taste: taste) && !ThroughAnotherBarrier(overlay, from, corners, own);

    /// <summary>On a worker thread: the way by this taste, a tamer one if that is too long, bent.</summary>
    private static List<Vector3>? SearchOwnWay(GridMap map, NavOverlaySnapshot? overlay, Vector3 feet, Vector3 end, int? breach, WayTaste taste,
        float longest, float swing, float wave, float phase, CancellationToken ct)
    {
        List<Vector3> corners = [];
        NavMap nav = map.Nav!;
        if (!FindWay(nav, feet, end, corners, ct, overlay, breach, taste.Cost(map, 1f)))
        {
            // A structure's own place can be floor that joins nothing (inside it): beside it does, on this side first.
            // Asking about floor that joins nothing costs no search.
            Vector3 beside = default;
            float yaw = MathF.Atan2(feet.Y - end.Y, feet.X - end.X);
            for (int k = 0; k < 24 && beside == default; k++)
            {
                float turn = yaw + (k % 8 + 1) / 2 * (k % 2 == 0 ? 1 : -1) * MathF.PI / 4;
                Vector3 want = end + new Vector3(MathF.Cos(turn), MathF.Sin(turn), 0) * (4f + 4f * (k / 8));
                if (map.SnapToFloor(want, out Vector3 floor, overlay) && Vector3.DistanceSquared(floor, want) < 4f * 4f
                    && FindWay(nav, feet, floor, corners, ct, overlay, breach, taste.Cost(map, 1f)))
                    beside = floor;
            }
            if (beside == default)
                return null;
            end = beside;
        }
        float length = 0;
        Vector3 at = feet;
        foreach (Vector3 c in corners)
        {
            length += Vector3.Distance(at, c);
            at = c;
        }
        // Too long a way round: a tamer one.
        if (length > longest && !FindWay(nav, feet, end, corners, ct, overlay, breach, taste.Cost(map, 0.35f)))
            return null;
        KeepOffCorners(map, overlay, corners, feet);
        List<Vector3> way = BendWay(map, overlay, corners, feet, swing, wave, phase);
        overlay?.KeepInside(feet, way); // a bend by the border of its side's ground may lean over it
        return way;
    }

    /// <summary>
    /// The mesh turns a route exactly at the edge of what can be walked, where a
    /// step to the side is a wall. A person takes the corner wide: about a metre
    /// off it where there is room.
    /// </summary>
    private static void KeepOffCorners(GridMap map, NavOverlaySnapshot? overlay, List<Vector3> corners, Vector3 feet)
    {
        if (corners.Count < 2)
            return;
        Vector3[] was = [.. corners];
        // A corner's place that far to the outside of its turn, by the route as it was (a corner cut at a slant is two, close
        // together); itself when there is no turn or no room, or at a ledge or ladder.
        Vector3 Off(int i, float d)
        {
            Vector3 at = was[i];
            if (i + 1 >= was.Length || map.Nav!.TraversalLinkAt(at, 1f, out _))
                return at;
            Vector2 come = Flat(at) - Flat(i > 0 ? was[i - 1] : feet), go = Flat(was[i + 1]) - Flat(at);
            if (come.LengthSquared() < 0.01f || go.LengthSquared() < 0.01f)
                return at;
            Vector2 off = Vector2.Normalize(come) - Vector2.Normalize(go);
            if (off.LengthSquared() < 1e-4f)
                return at;
            Vector2 want = Flat(at) + Vector2.Normalize(off) * d;
            return map.SnapToFloor(new Vector3(want, at.Z), out Vector3 floor, overlay) && Vector2.DistanceSquared(Flat(floor), want) <= 0.01f ? floor : at;
        }
        // A corner stands on its wall's edge, where a straight walk right up to it just fails: to a hand's breadth short of it.
        bool Walk(Vector3 from, Vector3 to)
        {
            float far = Vector2.Distance(Flat(from), Flat(to));
            return far < 0.2f || map.ClearPath(from, Vector3.Lerp(from, to, 1 - 0.15f / far), overlay);
        }
        for (int i = 0; i + 1 < was.Length; i++)
        {
            Vector3 before = i > 0 ? corners[i - 1] : feet;
            for (float d = 1.2f; d > 0.3f; d -= 0.4f)
            {
                Vector3 floor = Off(i, d);
                if (floor == was[i])
                    continue;
                if (MathF.Abs(floor.Z - was[i].Z) < 0.5f && Walk(before, floor) && Walk(floor, was[i + 1]))
                {
                    corners[i] = floor;
                    break;
                }
            }
        }
        // Those it can now walk straight past go.
        for (int i = corners.Count - 2; i >= 0; i--)
            if (!map.Nav!.TraversalLinkAt(corners[i], 1f, out _) && map.ClearPath(i > 0 ? corners[i - 1] : feet, corners[i + 1], overlay))
                corners.RemoveAt(i);
    }

    /// <summary>Takes up the way asked for once its tick has come; true when it now has one to the place it wants.</summary>
    private bool CollectOwnWay(Agent a, Vector2 to, bool shared)
    {
        if (a.Way.Job is not { } job || _tick < a.Way.JobTick)
            return false;
        if (!job.IsCompleted && Ctx.Options.WaitForDriveRoutes)
            System.Threading.Tasks.Task.WaitAny([job], 5000);
        if (!job.IsCompleted)
            return false;
        a.Way.Job = null;
        List<Vector3>? way = job.IsCompletedSuccessfully ? job.Result : null;
        _ = job.Exception;
        if (way is not { Count: > 1 })
        {
            Stats.PathFailures++;
            Stats.OwnWayFails++;
            a.Way.RetryAt = _now + 20;
            return false;
        }
        if (Vector2.DistanceSquared(a.Way.To, to) > 6f * 6f)
            return false; // wants to be elsewhere by now
        a.Way.Points.Clear();
        a.Way.Points.AddRange(way);
        // It has walked on since it asked: joined where it is by now, not back at the start.
        Vector2 here = Flat(Feet(a));
        float close = float.MaxValue, walked = 0;
        for (int k = 1; k < way.Count && walked < 25f; k++)
        {
            Vector2 start = Flat(way[k - 1]), leg = Flat(way[k]) - start;
            float t = leg.LengthSquared() < 0.01f ? 1 : Math.Clamp(Vector2.Dot(here - start, leg) / leg.LengthSquared(), 0, 1);
            float d = Vector2.Distance(here, start + leg * t);
            if (d < close - 0.5f)
                (close, a.Way.Index) = (d, k);
            walked += leg.Length();
        }
        if (shared && TurnsItRound(a, here))
        {
            Stats.OwnWaysBack++;
            DropOwnWay(a, IndivRange(a, 8f, 16f));
            return false;
        }
        a.Way.ThinkAt = _now + IndivRange(a, 4f, 9f);
        Stats.OwnWays++;
        // It counts as taken from now on.
        (int, int) last = (int.MinValue, 0);
        Vector3 from = Feet(a);
        foreach (Vector3 p in way)
        {
            int steps = Math.Max(1, (int)(Vector3.Distance(from, p) / (WayCell * 0.5f)));
            for (int i = 1; i <= steps; i++)
            {
                Vector2 on = Flat(Vector3.Lerp(from, p, i / (float)steps));
                (int X, int Y) cell = WayCellOf(on);
                if (cell == last)
                    continue;
                last = cell;
                _waysTaken.Walked(a.Team, cell.X, cell.Y, _now, RouteT.CrowdFadeS);
            }
            from = p;
        }
        return true;
    }

    /// <summary>
    /// The route's corners with places between them on the long straights,
    /// swung to one side and the other, as wide as this player's habit. Only
    /// where the floor allows; the corners themselves stay.
    /// </summary>
    private static List<Vector3> BendWay(GridMap map, NavOverlaySnapshot? overlay, List<Vector3> corners, Vector3 feet, float swing, float wave, float walked)
    {
        List<Vector3> way = [feet];
        Vector3 from = feet, previous = feet;
        foreach (Vector3 corner in corners)
        {
            Vector2 along = Flat(corner) - Flat(from);
            float length = along.Length();
            int parts = (int)(length / 9f);
            Vector2 side = length > 0.1f ? new Vector2(-along.Y, along.X) / length : default;
            int kept = way.Count;
            for (int k = 1; k < parts; k++)
            {
                float t = k / (float)parts;
                Vector3 straight = Vector3.Lerp(from, corner, t);
                float room = MathF.Min(1f, MathF.Min(t, 1 - t) * length / 14f);
                float off = swing * room * MathF.Sin((walked + t * length) * MathF.Tau / wave);
                for (int half = 0; half < 2; half++, off *= 0.45f)
                {
                    Vector2 want = Flat(straight) + side * off;
                    if (!map.SnapToFloor(new Vector3(want, straight.Z), out Vector3 floor, overlay) || Vector2.DistanceSquared(Flat(floor), want) > 1f
                        || !map.ClearPath(previous, floor, overlay))
                        continue;
                    way.Add(floor);
                    previous = floor;
                    break;
                }
            }
            // The corner must be in reach from the last bend; bends that spoil that go.
            while (way.Count > kept && !map.ClearPath(way[^1], corner, overlay))
                way.RemoveAt(way.Count - 1);
            way.Add(corner);
            walked += length;
            from = previous = corner;
        }
        return way;
    }

    /// <summary>
    /// On along the way; the place it has got to on it never goes back. The
    /// first entry is where it was asked from, so every place has a leg to it.
    /// </summary>
    private bool FollowOwnWay(Agent a, Vector2 position)
    {
        Vector3 feet = Feet(a);
        List<Vector3> way = a.Way.Points;
        a.Way.Index = Math.Max(1, a.Way.Index);
        if (way.Count < 2)
            return false;
        while (a.Way.Index < way.Count - 1)
        {
            float d2 = Vector2.DistanceSquared(position, Flat(way[a.Way.Index]));
            Vector3 next = way[a.Way.Index + 1];
            // Down off the ledge this was the edge of: behind it, though it is right beside.
            if (d2 < 3f * 3f && way[a.Way.Index].Z - feet.Z > 0.4f && next.Z < feet.Z + 0.4f && Vector2.DistanceSquared(position, Flat(next)) < 3f * 3f)
            {
                a.Way.Index++;
                continue;
            }
            // Round the corner before it counts as passed: what lies behind it is in reach from here, or it is right on it.
            if (d2 >= 0.2f && !(d2 < 5f * 5f && MapClearPath(feet, way[a.Way.Index + 1], team: a.Team)))
                break;
            a.Way.Index++;
        }
        if (MapOpenLine(feet, way[a.Way.Index]))
        {
            a.Nav.Steer = Flat(way[a.Way.Index]);
            return true;
        }
        // On a leg it is on the way, whatever a straight look says (an edge to step down, a gate to open, a slope): on to its
        // end. A little beside one, back onto it just ahead.
        int leg = -1;
        float beside = 6f, along = 0, off = 0;
        Vector3 nearestOn = default;
        for (int k = a.Way.Index; k < Math.Min(way.Count, a.Way.Index + 5); k++)
        {
            Vector2 from = Flat(way[k - 1]), to = Flat(way[k]) - from;
            float length = to.Length(), t = length < 0.1f ? 1 : Math.Clamp(Vector2.Dot(position - from, to) / (length * length), 0, 1);
            Vector3 on = Vector3.Lerp(way[k - 1], way[k], t);
            float d = Vector2.Distance(position, Flat(on));
            if (d < beside && MathF.Abs(on.Z - feet.Z) < 2.5f)
                (leg, beside, nearestOn, along, off) = (k, d, on, length < 0.1f ? 1 : MathF.Min(1, t + 2f / length), MathF.Abs(on.Z - feet.Z));
        }
        // On a shelf below or above the way it is not beside it, however near it looks from above.
        if (leg > 0 && (off < 0.5f || beside >= 0.8f))
        {
            bool onIt = beside < 0.8f && a.Nav.StuckRun == 0; // stuck there once: the straight look was right
            // Over a ledge it goes down where the way does: in line with it first.
            Vector3 edge = way[leg - 1];
            if (onIt && Vector2.DistanceSquared(position, Flat(edge)) is > 0.36f and < 3f * 3f && MathF.Abs(edge.Z - feet.Z) < 1f
                && edge.Z - way[leg].Z > 0.4f && _map.Nav!.TraversalLinkAt(edge, 0.3f, out _, NavMap.IsWalkOffLink))
            {
                if (!MapOpenLine(feet, edge))
                    return false; // cannot get to where it goes down: another way from here
                a.Way.Index = leg;
                a.Nav.Steer = Flat(edge);
                return true;
            }
            Vector3 ahead = onIt ? way[leg] : Vector3.Lerp(way[leg - 1], way[leg], along);
            bool reach = onIt || MapOpenLine(feet, ahead);
            if (!reach)
            {
                ahead = nearestOn;
                reach = beside > 0.3f && MapOpenLine(feet, ahead);
            }
            if (reach)
            {
                a.Way.Index = leg;
                a.Nav.Steer = Flat(ahead);
                return true;
            }
        }
        // Knocked wide (a fight, a push): the nearest place further on that it can walk straight to.
        int best = -1;
        float nearest = 40f;
        for (int k = a.Way.Index + 1; k < Math.Min(way.Count, a.Way.Index + 8); k++)
        {
            float d = Vector2.Distance(position, Flat(way[k]));
            if (d < nearest && MapOpenLine(feet, way[k]))
                (best, nearest) = (k, d);
        }
        if (best < 0)
            return false;
        a.Way.Index = best;
        a.Nav.Steer = Flat(way[best]);
        return true;
    }

    /// <summary>Now and then, for those who mind: the enemy has been met on the way ahead since it was chosen, so another is looked for.</summary>
    private bool EnemyOnTheWay(Agent a, Vector2 position)
    {
        if (_now < a.Way.ThinkAt)
            return false;
        a.Way.ThinkAt = _now + IndivRange(a, 5f, 12f);
        if (Ctx.IndivFloat(a) >= 0.5f * MindsDanger(a))
            return false;
        for (int i = a.Way.Index + 1; i < Math.Min(a.Way.Points.Count, a.Way.Index + 10); i++)
        {
            Vector2 p = Flat(a.Way.Points[i]);
            if (Vector2.DistanceSquared(p, position) < Scaled(30f) * Scaled(30f))
                continue; // too late to go round
            if (Mind.BeliefsOn)
            {
                if (Mind.BelievesEnemyBy(a, p, Scaled(20f), 8f))
                    return true;
                continue;
            }
            foreach (Contact c in Ctx.Contacts)
                if (c.Team == a.Team && _now - c.At < 8 && Vector2.DistanceSquared(c.Position, p) < Scaled(20f) * Scaled(20f))
                    return true;
        }
        return false;
    }

    // ---- The first line. ----

    /// <summary>Per objective and attacking side, the structures that come before it; worked out again with every objectives message and every gate that opens or shuts.</summary>
    internal readonly Dictionary<(int Site, int Team), int[]> FirstLine = [];
    /// <summary>Per side and structure (its index), a place by it and how far the walk there is from each of the side's spawns, in the order of <see cref="WorldContext.SpawnFloors"/>.</summary>
    internal Dictionary<(int Team, int Repair), (Vector3 Place, float[] FromSpawn)> LineWalks = [];
    /// <summary>[guess] Going by a structure may make the walk from spawn to objective this many times longer before it no longer lies on the way.</summary>
    private const float LineDetour = 1.35f;

    /// <summary>The walks themselves, from what is given and nothing the match changes: any thread, once <see cref="WorldContext.SpawnFloors"/> is known.</summary>
    internal Dictionary<(int Team, int Repair), (Vector3 Place, float[] FromSpawn)> LineWalksOf(RepairSiteState[] structures, FlowField[] toSites,
        NavOverlaySnapshot? everyone, Dictionary<int, NavOverlaySnapshot> sides, ParallelOptions cores)
    {
        Dictionary<(int Team, int Repair), (Vector3 Place, float[] FromSpawn)> found = [];
        if (toSites.Length == 0)
            return found;
        List<(int Team, int Repair, Vector3 Place)> walks = [];
        foreach (int team in Ctx.SpawnFloors().Keys)
            for (int i = 0; i < structures.Length; i++)
            {
                ref RepairSiteState r = ref structures[i];
                if (r.Value >= RouteT.LineValue && FloorBy(r, toSites, everyone) is { } place)
                    walks.Add((team, i, place));
            }
        (Vector3 Place, float[] FromSpawn)[] measured = new (Vector3, float[])[walks.Count];
        Parallel.For(0, walks.Count, cores, k =>
        {
            (int team, _, Vector3 place) = walks[k];
            if (sides.TryGetValue(team, out NavOverlaySnapshot? view))
                place = OwnSideOf(team, place, view);
            FlowField to = _map.BuildFlowField(place, view ?? everyone);
            measured[k] = (place, [.. Ctx.SpawnFloors()[team].Select(p => float.IsNaN(p.Z) ? float.PositiveInfinity : to.DistanceFrom(p))]);
        });
        for (int k = 0; k < walks.Count; k++)
            found[(walks[k].Team, walks[k].Repair)] = measured[k];
        return found;
    }

    /// <summary>Floor by a structure that joins the map: where it is worked from, or further out for one that cannot be (it is fought round all the same); null when there is none near.</summary>
    private Vector3? FloorBy(in RepairSiteState r, FlowField[] toSites, NavOverlaySnapshot? overlay)
    {
        if (r.Round is { Length: > 0 } round)
            return round[0];
        Vector3 stand = new(r.Stand, r.StandZ);
        if (Joins(toSites, stand))
            return stand;
        for (int k = 0; k < 24; k++)
        {
            (float sin, float cos) = MathF.SinCos(k % 8 * MathF.PI / 4);
            Vector3 want = new(r.Position + new Vector2(cos, sin) * (r.Radius + 4f * (k / 8)), r.Height);
            if (_map.SnapToFloor(want, out Vector3 floor, overlay) && Vector2.DistanceSquared(Flat(floor), Flat(want)) < 4f * 4f && Joins(toSites, floor))
                return floor;
        }
        return null;
    }

    /// <summary>Whether some objective can be walked to from a place.</summary>
    private static bool Joins(FlowField[] toSites, Vector3 p) => toSites.Any(f => float.IsFinite(f.DistanceFrom(p)));

    /// <summary>
    /// Whether a structure lies on a side's way to an objective: from one of its spawns at least, it is nearer than the
    /// objective and going by it is no great detour. One spawn is enough, as a side's spawns can lie far apart, some
    /// already past the line.
    /// </summary>
    internal bool OnTheApproach(int repair, FlowField toSite, List<Vector3> spawns, int team)
    {
        if (!LineWalks.TryGetValue((team, repair), out (Vector3 Place, float[] FromSpawn) walk))
            return false;
        float onward = toSite.DistanceFrom(walk.Place);
        for (int p = 0; p < spawns.Count; p++)
        {
            float direct = WalkFrom(toSite, spawns[p]);
            if (float.IsFinite(direct) && walk.FromSpawn[p] < direct && walk.FromSpawn[p] + onward <= LineDetour * direct)
                return true;
        }
        return false;
    }

    internal static float WalkFrom(FlowField to, Vector3 spawn) => float.IsNaN(spawn.Z) ? float.PositiveInfinity : to.DistanceFrom(spawn);

    /// <summary>Whether this player bothers with the first line at all: most do; those out for the enemy's rear, loners and flankers often run past.</summary>
    internal bool HeedsFirstLine(Agent a)
    {
        float past = a.Wants.Job?.RunsPast ?? (a.Wants.After(MatchMotivation.PlayToWin) ? 0.05f : a.Wants.After(MatchMotivation.LostNewbie) ? 0.25f : 0.1f);
        if (a.Social.LoneWolf || a.P.Archetype == PlayArchetype.Flanker)
            past += 0.2f;
        return PersonaHash.Unit(a.P.Seed, "first_line") >= past;
    }

    /// <summary>At the line, or away from it for a moment (a fight, a charge); not someone who has gone on to other things.</summary>
    internal bool StaysAtLine(Agent a) => a.Line.There && a.Alive && _now - a.Line.SeenAt < 20;

    internal void LeaveFirstLine(Agent a)
    {
        if (!a.Line.There)
            return;
        a.Line.There = false;
        a.Line.Site = -1;
        a.Line.Until = 0;
        a.Nav.HasSteer = false;
        a.Nav.Path.Clear();
        a.Nav.HuntFlow = null;
        DropOwnWay(a, 0f);
    }
}
