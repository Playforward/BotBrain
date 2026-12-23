using System.Numerics;
using DotRecast.Detour;

namespace BotBrain.Maps;

/// <summary>
/// The ground one side may stand on: an outline seen from above (even-odd rule), whose border its players cannot cross.
/// The body holds its players to it (<see cref="Slide"/>); the brain plans inside it (<see cref="NavOverlay.SetPlayAreas"/>).
/// </summary>
public sealed class PlayArea
{
    private readonly Vector2 _min, _max;

    public PlayArea(IEnumerable<Vector2> outline)
    {
        Outline = [.. outline];
        if (Outline.Length < 3)
            throw new ArgumentException("a play area needs three corners or more", nameof(outline));
        _min = Outline.Aggregate(Vector2.Min);
        _max = Outline.Aggregate(Vector2.Max);
    }

    public Vector2[] Outline { get; }

    public bool Inside(Vector2 p) => p.X >= _min.X && p.Y >= _min.Y && p.X <= _max.X && p.Y <= _max.Y && Inside(Outline, p);

    public static bool Inside(ReadOnlySpan<Vector2> outline, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
            if ((outline[i].Y > p.Y) != (outline[j].Y > p.Y)
                && p.X < (outline[j].X - outline[i].X) * (p.Y - outline[i].Y) / (outline[j].Y - outline[i].Y) + outline[i].X)
                inside = !inside;
        return inside;
    }

    /// <summary>Where along a straight step it first meets the border (0 to 1), and which way the border runs there; false when it does not.</summary>
    private static bool Meets(ReadOnlySpan<Vector2> outline, Vector2 from, Vector2 to, out Vector2 along)
    {
        Vector2 step = to - from;
        float nearest = float.MaxValue;
        along = default;
        for (int i = 0, j = outline.Length - 1; i < outline.Length; j = i++)
        {
            Vector2 edge = outline[i] - outline[j];
            float length = edge.Length(), cross = step.X * edge.Y - step.Y * edge.X;
            if (length < 1e-4f || MathF.Abs(cross) < 1e-9f)
                continue;
            Vector2 w = outline[j] - from;
            float t = (w.X * edge.Y - w.Y * edge.X) / cross, u = (w.X * step.Y - w.Y * step.X) / cross;
            if (t < -1e-3f || t >= nearest || t > 1.001f || u < 0f || u > 1f)
                continue;
            (nearest, along) = (t, edge / length);
        }
        return nearest < float.MaxValue;
    }

    /// <summary>Whether a straight walk from inside leaves the area on its way. One that starts outside is free: it has to get back in.</summary>
    public bool Leaves(Vector2 from, Vector2 to) => Inside(from) && (!Inside(to) || Meets(Outline, from, to, out _));

    /// <summary>
    /// A step from inside that would end outside, turned along the border it meets: the part of the step that runs along
    /// it. The start, when that leaves too (a corner) or the start is not inside.
    /// </summary>
    public static Vector2 Slide(ReadOnlySpan<Vector2> outline, Vector2 from, Vector2 to)
    {
        if (Inside(outline, to))
            return to;
        if (!Meets(outline, from, to, out Vector2 along))
            return from;
        Vector2 slid = from + along * Vector2.Dot(to - from, along);
        return Inside(outline, slid) ? slid : from;
    }

    /// <summary>The place nearest to one outside that is inside by a margin; itself when it is inside already, or when there is none so near.</summary>
    public Vector2 PullInside(Vector2 p, float margin = 0.5f)
    {
        if (Inside(p))
            return p;
        float best = float.MaxValue;
        Vector2 at = p;
        for (int i = 0, j = Outline.Length - 1; i < Outline.Length; j = i++)
        {
            Vector2 edge = Outline[i] - Outline[j];
            float length2 = edge.LengthSquared();
            Vector2 on = length2 < 1e-6f ? Outline[j] : Outline[j] + edge * Math.Clamp(Vector2.Dot(p - Outline[j], edge) / length2, 0f, 1f);
            float d = Vector2.DistanceSquared(p, on);
            if (d < best)
                (best, at) = (d, on);
        }
        // Straight on over the border; on it already, or at a corner that leads out again, any way in.
        Vector2 into = at - p;
        if (into.LengthSquared() > 1e-6f && at + Vector2.Normalize(into) * margin is var over && Inside(over))
            return over;
        for (int k = 0; k < 8; k++)
        {
            (float sin, float cos) = MathF.SinCos((k + 0.5f) * MathF.PI / 4f);
            if (at + new Vector2(cos, sin) * margin is var beside && Inside(beside))
                return beside;
        }
        return p;
    }

    /// <summary>[guess] How much further than the straight way a stretch may go round the border; past it the stretch stays as it is, and the body goes along the border itself.</summary>
    private const float RoundM = 60f;

    /// <summary>
    /// The places to go by on a straight stretch between two places inside that crosses ground outside on its way: the
    /// border's own corners between where it leaves and where it comes back, a little inside. None when it does not
    /// leave, or the way round is long. A floor the border runs across is walked, so a route over it can clip a corner.
    /// </summary>
    public List<Vector2> Round(Vector2 from, Vector2 to, float margin = 0.9f)
    {
        List<Vector2> by = [];
        if (!Inside(from) || !Inside(to))
            return by;
        int n = Outline.Length, first = -1, last = -1;
        float firstAt = float.MaxValue, lastAt = float.MinValue;
        Vector2 step = to - from;
        for (int i = 0; i < n; i++) // side i: from corner i to the next
        {
            Vector2 c = Outline[i], edge = Outline[(i + 1) % n] - c, w = c - from;
            float cross = step.X * edge.Y - step.Y * edge.X;
            if (MathF.Abs(cross) < 1e-9f)
                continue;
            float t = (w.X * edge.Y - w.Y * edge.X) / cross, u = (w.X * step.Y - w.Y * step.X) / cross;
            if (t is < 0f or > 1f || u is < 0f or > 1f)
                continue;
            if (t < firstAt)
                (firstAt, first) = (t, i);
            if (t > lastAt)
                (lastAt, last) = (t, i);
        }
        if (first < 0 || first == last)
            return by;
        // Round one way or the other, whichever is shorter.
        Vector2 leave = from + step * firstAt, back = from + step * lastAt;
        List<Vector2> up = [], down = [];
        for (int i = (first + 1) % n; ; i = (i + 1) % n)
        {
            up.Add(Outline[i]);
            if (i == last)
                break;
        }
        for (int i = first; i != last; i = (i + n - 1) % n)
            down.Add(Outline[i]);
        float Length(List<Vector2> way)
        {
            float length = 0;
            Vector2 at = leave;
            foreach (Vector2 p in way)
            {
                length += Vector2.Distance(at, p);
                at = p;
            }
            return length + Vector2.Distance(at, back);
        }
        float upLength = Length(up), downLength = Length(down);
        if (MathF.Min(upLength, downLength) > Vector2.Distance(leave, back) + RoundM)
            return by;
        foreach (Vector2 corner in upLength <= downLength ? up : down)
            by.Add(PullInside(corner, margin));
        // Those it can go straight past are not needed (a corner that leads away from the way).
        for (int i = by.Count - 1; i >= 0; i--)
            if (!Leaves(i > 0 ? by[i - 1] : from, i + 1 < by.Count ? by[i + 1] : to))
                by.RemoveAt(i);
        return by;
    }

    /// <summary>
    /// Whether a floor of the mesh is out of this area: less than a third of it lies inside (its corners, the middles of
    /// its sides and its own middle asked) [guess at the share]. A drop or ladder is, when either end is.
    /// </summary>
    internal bool Excludes(DtMeshTile tile, DtPoly poly)
    {
        Vector2 Corner(int k) => new(tile.data.verts[poly.verts[k] * 3], tile.data.verts[poly.verts[k] * 3 + 2]);
        if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
            return !Inside(Corner(0)) || !Inside(Corner(1));
        int inside = 0, asked = 1;
        Vector2 middle = default;
        for (int k = 0; k < poly.vertCount; k++)
        {
            Vector2 a = Corner(k), b = Corner((k + 1) % poly.vertCount);
            middle += a / poly.vertCount;
            asked += 2;
            inside += (Inside(a) ? 1 : 0) + (Inside((a + b) / 2) ? 1 : 0);
        }
        inside += Inside(middle) ? 1 : 0;
        return inside * 3 < asked;
    }
}

/// <summary>A side's <see cref="PlayArea"/> on one map: which of the map's floors and cells lie outside it.</summary>
public sealed class PlayAreaMarks
{
    public PlayArea Area { get; }
    internal readonly HashSet<long> Polygons = [];
    private readonly bool[] _cells;

    public PlayAreaMarks(GridMap map, PlayArea area)
    {
        Area = area;
        _cells = [];
        if (map.Nav is { } nav)
        {
            for (int t = 0; t < nav.Mesh.GetMaxTiles(); t++)
            {
                DtMeshTile? tile = nav.Mesh.GetTile(t);
                if (tile?.data?.header is not { } header)
                    continue;
                long first = nav.Mesh.GetPolyRefBase(tile);
                for (int p = 0; p < header.polyCount; p++)
                    if (NavMap.InUse(tile.data.polys[p]) && area.Excludes(tile, tile.data.polys[p]))
                        Polygons.Add(first | (long)p);
            }
            return;
        }
        _cells = new bool[map.Width * map.Height];
        for (int c = 0; c < _cells.Length; c++)
            _cells[c] = !area.Inside(map.CellCenter(c));
    }

    public bool CellOut(int cell) => (uint)cell < (uint)_cells.Length && _cells[cell];

    /// <summary>Whether any floor or cell of the map lies outside it: a side whose area holds the whole map needs no fields of its own.</summary>
    public bool Any => Polygons.Count > 0 || Array.IndexOf(_cells, true) >= 0;
}
