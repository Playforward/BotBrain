using System.Numerics;

namespace BotBrain.Maps;

/// <summary>
/// The open air over a level, coarsely (2026-12-23): how high the highest solid thing stands in each square of a wide
/// grid. Whatever flies keeps above that, or between tall things over low ground. It knows nothing of what is under a
/// roof: an aircraft flies over a bridge or a hangar, never through one.
/// </summary>
public sealed class AirMap
{
    private readonly float[] _top;
    public int Width { get; }
    public int Height { get; }
    public float Cell { get; }
    public Vector2 Origin { get; }
    /// <summary>The highest solid thing of the level.</summary>
    public float Highest { get; }

    private AirMap(Vector2 origin, int width, int height, float cell, float[] top) =>
        (Origin, Width, Height, Cell, _top, Highest) = (origin, width, height, cell, top, top.Max());

    /// <summary>Squares across the longer side of the level at most: a level of 2 km gets squares of about 16 m.</summary>
    private const int MostAcross = 128;

    /// <param name="hull">How wide the widest thing that flies here is, metres: a square is never smaller.</param>
    public static AirMap Build(GridMap map, float hull)
    {
        Vector2 min = map.Mesh is { } m ? new(m.Min.X, m.Min.Y) : map.Origin;
        Vector2 max = map.Mesh is { } n ? new(n.Max.X, n.Max.Y) : map.Origin + new Vector2(map.WorldWidth, map.WorldHeight);
        Vector2 size = max - min;
        float cell = MathF.Max(MathF.Max(1f, hull), MathF.Max(size.X, size.Y) / MostAcross);
        int w = Math.Max(1, (int)MathF.Ceiling(size.X / cell)), h = Math.Max(1, (int)MathF.Ceiling(size.Y / cell));
        float[] top = new float[w * h];
        const int probes = 5; // each way across a square: a mast between them is missed, a building is not
        Parallel.For(0, h, y =>
        {
            for (int x = 0; x < w; x++)
            {
                float highest = float.NegativeInfinity;
                for (int k = 0; k < probes * probes; k++)
                {
                    Vector2 at = min + new Vector2(x + (k % probes + 0.5f) / probes, y + (k / probes + 0.5f) / probes) * cell;
                    highest = MathF.Max(highest, TopAt(map, at));
                }
                top[y * w + x] = highest;
            }
        });
        // Where there is nothing at all (off the level's edge), the level's lowest square stands in.
        float lowest = top.Where(float.IsFinite).DefaultIfEmpty(0).Min();
        for (int i = 0; i < top.Length; i++)
            if (!float.IsFinite(top[i]))
                top[i] = lowest;
        return new AirMap(min, w, h, cell, top);
    }

    private static float TopAt(GridMap map, Vector2 at)
    {
        if (map.Mesh is not { } mesh)
            return map.GroundAt(at) + (map.Collides(at.X, at.Y) ? GridWallM : 0);
        float from = mesh.Max.Z + 1f, reach = from - mesh.Min.Z + 1f;
        float d = mesh.Raycast(new Vector3(at, from), -Vector3.UnitZ, reach);
        return d < reach ? from - d : float.NegativeInfinity;
    }

    /// <summary>A level kept as a grid only does not say how high its walls are.</summary>
    private const float GridWallM = 6f;

    /// <summary>The highest solid thing in the square at a point; off the level, in the nearest one.</summary>
    public float Top(Vector2 at)
    {
        (int x, int y) = CellAt(at);
        return _top[y * Width + x];
    }

    private (int X, int Y) CellAt(Vector2 at) =>
        (Math.Clamp((int)MathF.Floor((at.X - Origin.X) / Cell), 0, Width - 1), Math.Clamp((int)MathF.Floor((at.Y - Origin.Y) / Cell), 0, Height - 1));

    private Vector2 Middle(int cell) => Origin + new Vector2(cell % Width + 0.5f, cell / Width + 0.5f) * Cell;

    /// <summary>The highest solid thing in the squares along a line and beside it.</summary>
    public float TopAlong(Vector2 from, Vector2 to)
    {
        float length = Vector2.Distance(from, to), highest = float.NegativeInfinity;
        Vector2 side = length > 1e-3f ? new Vector2(-(to - from).Y, (to - from).X) / length * 0.5f * Cell : default;
        int steps = Math.Max(1, (int)MathF.Ceiling(2f * length / Cell));
        for (int i = 0; i <= steps; i++)
        {
            Vector2 at = Vector2.Lerp(from, to, (float)i / steps);
            highest = MathF.Max(highest, MathF.Max(Top(at), MathF.Max(Top(at + side), Top(at - side))));
        }
        return highest;
    }

    /// <summary>
    /// A way through the air: points to fly by, each at a height that clears everything by <paramref name="clear"/> metres,
    /// under <paramref name="ceiling"/>. It goes round what is high rather than over it when that is the shorter
    /// (<paramref name="climbCost"/>: metres along that a metre up is worth). False when tall things shut it in.
    /// </summary>
    public bool Route(Vector3 from, Vector3 to, float clear, float ceiling, float climbCost, List<Vector3> path)
    {
        path.Clear();
        (int sx, int sy) = CellAt(new(from.X, from.Y));
        (int gx, int gy) = CellAt(new(to.X, to.Y));
        int start = sy * Width + sx, goal = gy * Width + gx;
        float[] cost = new float[_top.Length];
        int[] by = new int[_top.Length];
        Array.Fill(cost, float.PositiveInfinity);
        cost[start] = 0;
        by[start] = -1;
        PriorityQueue<int, float> open = new();
        open.Enqueue(start, 0);
        while (open.TryDequeue(out int at, out float promised) && at != goal)
        {
            if (promised > cost[at] + Vector2.Distance(Middle(at), Middle(goal)) + 1e-2f)
                continue;
            for (int k = 0; k < 9; k++)
            {
                int x = at % Width + k % 3 - 1, y = at / Width + k / 3 - 1, next = y * Width + x;
                if (k == 4 || x < 0 || y < 0 || x >= Width || y >= Height || (_top[next] + clear > ceiling && next != goal))
                    continue;
                float total = cost[at] + Vector2.Distance(Middle(at), Middle(next)) + climbCost * MathF.Max(0, _top[next] - _top[at]);
                if (total >= cost[next])
                    continue;
                cost[next] = total;
                by[next] = at;
                open.Enqueue(next, total + Vector2.Distance(Middle(next), Middle(goal)));
            }
        }
        if (start != goal && float.IsInfinity(cost[goal]))
            return false;
        List<Vector2> squares = [new(to.X, to.Y)];
        for (int at = start == goal ? -1 : by[goal]; at >= 0 && at != start; at = by[at])
            squares.Add(Middle(at));
        squares.Reverse();
        // Straight on as far as nothing on the straight stands higher than on the way round.
        Vector2 here = new(from.X, from.Y);
        for (int i = 0; i < squares.Count;)
        {
            int j = i;
            float highest = TopAlong(here, squares[i]);
            for (int k = i + 1; k < squares.Count; k++)
            {
                highest = MathF.Max(highest, TopAlong(squares[k - 1], squares[k]));
                if (TopAlong(here, squares[k]) <= highest + 1f)
                    j = k;
            }
            path.Add(new Vector3(squares[j], MathF.Min(ceiling, TopAlong(here, squares[j]) + clear)));
            here = squares[j];
            i = j + 1;
        }
        return true;
    }
}
