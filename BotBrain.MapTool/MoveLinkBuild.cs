using System.Collections.Concurrent;
using System.Numerics;
using BotBrain.Maps;

namespace BotBrain.MapTool;

/// <summary>
/// Finds where a game's special moves lead: from the edge of every floor, each leap and glide that comes down on
/// another floor, and onto every ledge, each hook thrown from below. Only those worth the button are kept: walking
/// there must be much longer, or not possible at all (then the way down again is asked for instead).
/// </summary>
internal sealed class MoveLinkBuild(TriangleMesh mesh, NavMap nav, NavMap.Body body)
{
    /// <summary>[guess] Walking must be this many times the move's own length, and this many metres more, for the move to be worth having.</summary>
    private const float WorthTimes = 1.5f, WorthMore = 8f;
    /// <summary>Links of one move that start in the same cell this wide and end in another such cell are one link, metres.</summary>
    private const float Apart = 3f;
    /// <summary>How far along an edge the spots looked at are, and how far apart the distances tried, metres.</summary>
    private const float EdgeStep = 1f, AcrossStep = 0.75f;
    /// <summary>The shortest way across, and the least fall worth opening a glider for, metres.</summary>
    private const float LeastAcross = 1.5f, LeastFall = 3f;
    /// <summary>[guess] The share of a leap's best that people count on, and over a drop there is no coming back from.</summary>
    private const float Sure = 0.85f, SureOverPit = 0.6f;
    /// <summary>Where the eyes are, as a share of the body's height, and how far over a ledge a hook is thrown, metres.</summary>
    private const float EyeShare = 0.89f, OverLedge = 0.3f;
    /// <summary>Ways out from an edge that are tried, radians from straight out.</summary>
    private static readonly float[] LeapTurns = [0, 0.5f, -0.5f], HookTurns = [0, 0.5f, -0.5f, 1f, -1f], GlideTurns = [0, 0.4f, -0.4f, 0.8f, -0.8f];

    private readonly record struct Found(int Move, Vector3 From, Vector3 To, float Gain);

    private IReadOnlyList<Vector3> _starts = [];
    private readonly ConcurrentDictionary<long, bool> _wayBack = new();

    public MoveLinkMap Build(IReadOnlyList<MoveShape> moves, IReadOnlyList<Vector3> spawns)
    {
        _starts = spawns;
        List<(Vector3 Edge, Vector2 Outward)> edges = [.. FloorEdges.Of(nav.Mesh, EdgeStep, swimming: false).Where(e => InUse(e.Edge))];
        ConcurrentBag<Found> found = [];
        Parallel.ForEach(edges, e =>
        {
            for (int m = 0; m < moves.Count; m++)
                foreach ((Vector3 from, Vector3 to) in From(moves[m], e.Edge, e.Outward))
                    found.Add(new Found(m, from, to, Vector3.Distance(from, to)));
        });
        // One of each kind between any two cells (the longest), and of those the ones worth it.
        Found[] thinned = [.. found.GroupBy(f => (f.Move, Key(f.From), Key(f.To))).Select(g => g.OrderByDescending(f => f.Gain).ThenBy(f => f.From.X).ThenBy(f => f.From.Y).First())];
        ConcurrentBag<Found> worth = [];
        Parallel.ForEach(thinned, f =>
        {
            float walk = nav.WalkLength(f.From, f.To), straight = Vector3.Distance(f.From, f.To);
            // Nowhere a body could not get away from again: every place must walk back to a start.
            if (walk >= straight * WorthTimes + WorthMore && spawns.Any(s => float.IsFinite(nav.WalkLength(f.To, s))))
                worth.Add(f with { Gain = float.IsFinite(walk) ? walk - straight : float.MaxValue });
        });
        return new MoveLinkMap([.. moves.Select(m => m.Id)], [.. worth.OrderBy(f => f.Move).ThenByDescending(f => f.Gain).ThenBy(f => f.From.X).ThenBy(f => f.From.Y).Select(f => new MoveLink(f.Move, f.From, f.To))]);
    }

    private static (int, int, int) Key(Vector3 p) => ((int)MathF.Floor(p.X / Apart), (int)MathF.Floor(p.Y / Apart), (int)MathF.Floor(p.Z / Apart));

    private bool InUse(Vector3 at) => nav.Floor(at, out _, out _, across: 0.3f, below: 0.4f, above: 0.4f);

    private IEnumerable<(Vector3 From, Vector3 To)> From(MoveShape move, Vector3 edge, Vector2 outward) => move.Kind switch
    {
        MoveKind.Leap => Leaps(move, edge, outward),
        MoveKind.Pull => Hooks(move, edge, outward),
        MoveKind.Glide => Glides(move, edge, outward),
        _ => [], // a burst goes nowhere in particular
    };

    /// <summary>The floor a body coming down from <paramref name="from"/> stands on: the first it meets, with room for it.</summary>
    private bool Landing(Vector2 at, float from, float lowest, out Vector3 land)
    {
        land = default;
        float down = mesh.Raycast(new Vector3(at, from), -Vector3.UnitZ, from - lowest);
        return down < from - lowest
            && nav.Floor(new Vector3(at, from - down), out _, out land, across: 0.2f, below: 0.4f, above: 0.4f)
            && nav.AreaOf(nav.Floor(land, out long polygon, out _) ? polygon : 0) != NavMap.SwimArea
            && mesh.LineOfSight(land + new Vector3(0, 0, 0.1f), land + new Vector3(0, 0, body.Height));
    }

    private IEnumerable<(Vector3, Vector3)> Leaps(MoveShape move, Vector3 edge, Vector2 outward)
    {
        Vector2 at = new(edge.X, edge.Y);
        bool roomToRun = move.Run > 0 && InUse(edge - new Vector3(outward * 2f, 0));
        if (!roomToRun)
            move = move with { Run = 0 };
        float lowest = -body.MaxDrop, farthest = move.AcrossIn(move.DownAt(lowest));
        foreach (float turn in LeapTurns)
        {
            Vector2 way = Vector2.TransformNormal(outward, Matrix3x2.CreateRotation(turn));
            (Vector3, Vector3)? best = null;
            for (float d = LeastAcross; d <= farthest; d += AcrossStep)
            {
                if (!Landing(at + way * d, edge.Z + move.Top, edge.Z + lowest - 0.1f, out Vector3 land))
                    continue;
                float t = move.DownAt(land.Z - edge.Z + 0.1f);
                if (float.IsNaN(t) || move.AcrossIn(t) * Sure < d || (move.WantsRun(d, t) && move.LeastAcrossIn(t) > d) || !ArcClear(move, edge, land, t)
                    || (move.AcrossIn(t) * SureOverPit < d && OverPit(edge, land)))
                    continue;
                // A drop needs no leap: only up, or further out than one steps off.
                if (land.Z > edge.Z + body.Climb || d > 2f)
                    best = best is { } b && b.Item2.Z > land.Z + body.Climb ? b : (edge, land);
            }
            if (best is { } link)
                yield return link;
        }
    }

    /// <summary>Whether somebody who falls short comes down where there is no way back from: out of the level, or onto floor no start can be walked to from.</summary>
    private bool OverPit(Vector3 from, Vector3 to)
    {
        const float deepest = 200f;
        int steps = Math.Max(2, (int)(Vector3.Distance(from, to) / AcrossStep));
        for (int i = 1; i < steps; i++)
        {
            Vector3 at = Vector3.Lerp(from, to, (float)i / steps) + new Vector3(0, 0, 0.3f);
            float down = mesh.Raycast(at, -Vector3.UnitZ, deepest);
            if (down >= deepest || !nav.Floor(at - new Vector3(0, 0, down), out long polygon, out Vector3 floor, across: 1f, below: 0.5f, above: 0.5f)
                || !_wayBack.GetOrAdd(polygon, _ => _starts.Any(s => float.IsFinite(nav.WalkLength(floor, s)))))
                return true;
        }
        return false;
    }

    private bool ArcClear(MoveShape move, Vector3 from, Vector3 to, float seconds)
    {
        const float Step = 0.1f;
        // From a standstill the way across is gathered on the way up: over a wall one stands right under.
        float across = Vector2.Distance(new(from.X, from.Y), new(to.X, to.Y));
        MoveShape flown = move.WantsRun(across, seconds) ? move : move with { Run = 0 };
        float reached = MathF.Max(0.01f, flown.AcrossIn(seconds));
        Vector3 last = from;
        int steps = Math.Max(2, (int)MathF.Ceiling(seconds / Step));
        for (int i = 1; i <= steps; i++)
        {
            float t = seconds * i / steps;
            Vector3 now = i == steps ? to : new(Vector2.Lerp(new(from.X, from.Y), new(to.X, to.Y), flown.AcrossIn(t) / reached), from.Z + move.HeightAt(t));
            if (!BodyClear(last, now))
                return false;
            last = now;
        }
        return true;
    }

    private bool BodyClear(Vector3 a, Vector3 b)
    {
        Vector3 knee = new(0, 0, 0.3f), head = new(0, 0, body.Height - 0.1f);
        return mesh.LineOfSight(a + knee, b + knee) && mesh.LineOfSight(a + head, b + head);
    }

    /// <summary>Up onto this ledge: from floors below and out from it, near enough for the hook, with the ledge in sight.</summary>
    private IEnumerable<(Vector3, Vector3)> Hooks(MoveShape move, Vector3 ledge, Vector2 outward)
    {
        Vector3 anchor = ledge + new Vector3(0, 0, OverLedge);
        foreach (float turn in HookTurns)
        {
            Vector2 way = Vector2.TransformNormal(outward, Matrix3x2.CreateRotation(turn));
            for (float d = 2 * LeastAcross; d <= move.Reach; d += 2 * LeastAcross)
            {
                if (!Landing(new Vector2(ledge.X, ledge.Y) + way * d, ledge.Z + 0.5f, ledge.Z - move.Rise, out Vector3 from) || ledge.Z - from.Z < LeastAcross)
                    continue;
                Vector3 eye = from + new Vector3(0, 0, body.Height * EyeShare);
                if (Vector3.Distance(eye, anchor) <= move.Reach && mesh.LineOfSight(eye, anchor))
                    yield return (from, ledge);
            }
        }
    }

    /// <summary>Off this edge and down as slowly as the glider goes: the farthest floor each way.</summary>
    private IEnumerable<(Vector3, Vector3)> Glides(MoveShape move, Vector3 edge, Vector2 outward)
    {
        if (move.Speed <= 0 || move.Sink <= 0)
            yield break;
        float slope = move.Sink / move.Speed;
        foreach (float turn in GlideTurns)
        {
            Vector2 way = Vector2.TransformNormal(outward, Matrix3x2.CreateRotation(turn));
            Vector3 last = edge;
            for (float d = AcrossStep; d <= move.Reach; d += AcrossStep)
            {
                Vector3 now = new(new Vector2(edge.X, edge.Y) + way * d, edge.Z - d * slope);
                if (BodyClear(last, now))
                {
                    last = now;
                    continue;
                }
                // Something in the way: the floor, or a wall before it.
                if (edge.Z - now.Z >= LeastFall && Landing(new(last.X, last.Y), last.Z + 0.3f, last.Z - 2f, out Vector3 land))
                    yield return (edge, land);
                break;
            }
        }
    }
}
