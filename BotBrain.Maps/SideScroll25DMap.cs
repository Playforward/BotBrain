using System.Numerics;

namespace BotBrain.Maps;

/// <summary>
/// A course seen from the side (V2-I): things to stand on, each at one of a few depths. x runs along it, z is up, y is the depth. It is told
/// by the game in full, so there is no package to load. For whatever in the brain asks about ground seen from above there is
/// <see cref="Ground"/>, an open field as long and as deep as the course.
/// </summary>
public sealed class SideScroll25DMap
{
    /// <param name="Plane">Which depth it is at, by index in <see cref="PlanesY"/>.</param>
    /// <param name="Top">Its top from left to right, x and z. For one that moves (<paramref name="Entity"/> not 0): from where its entity is.</param>
    /// <param name="OneWay">Can be jumped through from below.</param>
    public readonly record struct Platform(int Id, int Plane, Vector2[] Top, bool OneWay, uint Entity)
    {
        public float Left => Top[0].X;
        public float Right => Top[^1].X;
        public bool Moves => Entity != 0;

        /// <summary>How high its top is at a place along it; beyond its ends, as at the end.</summary>
        public float TopAt(float x)
        {
            if (x <= Top[0].X)
                return Top[0].Y;
            for (int i = 1; i < Top.Length; i++)
                if (x <= Top[i].X)
                    return Top[i].X - Top[i - 1].X < 1e-4f ? Top[i].Y : float.Lerp(Top[i - 1].Y, Top[i].Y, (x - Top[i - 1].X) / (Top[i].X - Top[i - 1].X));
            return Top[^1].Y;
        }
    }

    public IReadOnlyList<float> PlanesY { get; }
    public Platform[] Platforms { get; }
    /// <summary>Where players begin.</summary>
    public Vector3[] Starts { get; }
    /// <summary>Whoever falls below this is out until brought back; null: there is always ground.</summary>
    public float? FallZ { get; }
    public GridMap Ground { get; }

    public SideScroll25DMap(IEnumerable<float> planesY, IEnumerable<Platform> platforms, IEnumerable<Vector3> starts, float? fallZ)
    {
        PlanesY = [.. planesY];
        Platforms = [.. platforms.Where(p => p.Top.Length >= 2 && p.Plane >= 0 && p.Plane < PlanesY.Count)];
        Starts = [.. starts];
        FallZ = fallZ;
        if (Platforms.Length == 0)
            throw new ArgumentException("a course with nothing to stand on");
        Ground = FromAbove();
    }

    /// <summary>The depth nearest to a y.</summary>
    public int PlaneOf(float y)
    {
        int best = 0;
        for (int i = 1; i < PlanesY.Count; i++)
            if (MathF.Abs(PlanesY[i] - y) < MathF.Abs(PlanesY[best] - y))
                best = i;
        return best;
    }

    private const float Margin = 4f;

    private GridMap FromAbove()
    {
        // Those that move are told of from where their entity is, which is not known yet: they lie somewhere between the others.
        Platform[] still = [.. Platforms.Where(p => !p.Moves)];
        float left = still.Length > 0 ? still.Min(p => p.Left) : 0, right = still.Length > 0 ? still.Max(p => p.Right) : 1;
        foreach (Vector3 s in Starts)
            (left, right) = (MathF.Min(left, s.X), MathF.Max(right, s.X));
        Vector2 origin = new(MathF.Floor(left - Margin), MathF.Floor(PlanesY.Min() - Margin));
        int width = (int)MathF.Ceiling(right + Margin - origin.X), height = (int)MathF.Ceiling(PlanesY.Max() + Margin - origin.Y);
        List<MapPoint> points = [.. Starts.Select((s, i) => new MapPoint(MapPointKind.Spawn, 0, i + 1, new Vector2(s.X, s.Y), 1f, s.Z))];
        uint sum = 2166136261; // the same course has the same name in every run (FNV)
        foreach (float f in Platforms.SelectMany(p => p.Top.SelectMany(t => new[] { t.X, t.Y }).Append(p.Plane)))
            sum = (sum ^ BitConverter.SingleToUInt32Bits(f)) * 16777619;
        return new GridMap($"course-{sum:x8}", width, height, 1f, new byte[width * height], points, origin);
    }
}
