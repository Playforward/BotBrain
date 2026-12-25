using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using BotBrain.Maps;

namespace BotBrain.Core;

/// <summary>
/// Whether two points see each other past a level's triangles: the same yes or no as <see cref="TriangleMesh.LineOfSight"/>, several
/// times faster (V2-G). Two thirds of a tick of 255 bots on a busy machine went there. It goes through the same squares of ground in
/// the same order, with three differences that cannot change the answer: it stops at the first thing in the way rather than looking for the
/// nearest; the triangles of a square lie side by side in memory; and those wholly above or below the line are passed over
/// eight at a time. What is left is tested with the very same sums.
/// </summary>
internal sealed class SightLines
{
    private const float Bucket = 4f, InverseBucket = 1f / Bucket;
    /// <summary>How far past a triangle's top and bottom it is still tested, m: far more than the sums can be off by.</summary>
    private const float Slack = 0.05f;

    /// <summary>One corner and the two edges from it.</summary>
    private readonly record struct Side(Vector3 Corner, Vector3 E1, Vector3 E2);

    private static readonly ConditionalWeakTable<TriangleMesh, SightLines> Known = new();

    private readonly TriangleMesh _mesh;
    private readonly float _minX, _minY, _maxX, _maxY;
    private readonly int _nx, _ny;
    private readonly int[] _start, _items;
    private readonly float[] _low, _high;
    private readonly Side[] _sides;

    /// <summary>One a level, shared by every match on it.</summary>
    public static SightLines Of(TriangleMesh mesh) => Known.GetValue(mesh, m => new SightLines(m));

    private SightLines(TriangleMesh mesh)
    {
        _mesh = mesh;
        ReadOnlySpan<Vector3> v = mesh.Vertices;
        ReadOnlySpan<int> t = mesh.Triangles;
        (_minX, _minY, _maxX, _maxY) = (mesh.Min.X, mesh.Min.Y, mesh.Max.X, mesh.Max.Y);
        _nx = Math.Max(1, (int)MathF.Ceiling((_maxX - _minX) * InverseBucket));
        _ny = Math.Max(1, (int)MathF.Ceiling((_maxY - _minY) * InverseBucket));
        _sides = new Side[mesh.TriangleCount];
        (int X0, int X1, int Y0, int Y1, float Low, float High) Reach(int k, ReadOnlySpan<Vector3> v, ReadOnlySpan<int> t)
        {
            Vector3 a = v[t[k * 3]], b = v[t[k * 3 + 1]], c = v[t[k * 3 + 2]];
            Vector3 min = Vector3.Min(a, Vector3.Min(b, c)), max = Vector3.Max(a, Vector3.Max(b, c));
            return (BucketX(min.X), BucketX(max.X), BucketY(min.Y), BucketY(max.Y), min.Z - Slack, max.Z + Slack);
        }

        // Counted first, then filled.
        _start = new int[_nx * _ny + 1];
        for (int k = 0; k < _sides.Length; k++)
        {
            _sides[k] = new Side(v[t[k * 3]], v[t[k * 3 + 1]] - v[t[k * 3]], v[t[k * 3 + 2]] - v[t[k * 3]]);
            var r = Reach(k, v, t);
            for (int y = r.Y0; y <= r.Y1; y++)
                for (int x = r.X0; x <= r.X1; x++)
                    _start[y * _nx + x + 1]++;
        }
        for (int b = 1; b < _start.Length; b++)
            _start[b] += _start[b - 1];
        _items = new int[_start[^1]];
        _low = new float[_items.Length];
        _high = new float[_items.Length];
        int[] next = _start[..^1];
        for (int k = 0; k < _sides.Length; k++)
        {
            var r = Reach(k, v, t);
            for (int y = r.Y0; y <= r.Y1; y++)
                for (int x = r.X0; x <= r.X1; x++)
                {
                    int at = next[y * _nx + x]++;
                    (_items[at], _low[at], _high[at]) = (k, r.Low, r.High);
                }
        }
    }

    private int BucketX(float x) => Math.Clamp((int)((x - _minX) * InverseBucket), 0, _nx - 1);
    private int BucketY(float y) => Math.Clamp((int)((y - _minY) * InverseBucket), 0, _ny - 1);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool Clear(Vector3 a, Vector3 b)
    {
        Vector3 d = b - a;
        float length = d.Length();
        if (length < 1e-4f)
            return true;
        Vector3 direction = d / length;
        float limit = length - 1e-3f;
        Interlocked.Increment(ref _mesh.RaysCast);
        float enter = 0, exit = length;
        if (!Clip(a.X, direction.X, _minX, _maxX, ref enter, ref exit) || !Clip(a.Y, direction.Y, _minY, _maxY, ref enter, ref exit))
            return true;

        Vector3 p = a + direction * enter;
        int bx = BucketX(p.X), by = BucketY(p.Y);
        int stepX = direction.X > 0 ? 1 : -1, stepY = direction.Y > 0 ? 1 : -1;
        float deltaX = direction.X != 0 ? Bucket / MathF.Abs(direction.X) : float.PositiveInfinity;
        float deltaY = direction.Y != 0 ? Bucket / MathF.Abs(direction.Y) : float.PositiveInfinity;
        float nextX = direction.X > 0 ? (_minX + (bx + 1) * Bucket - a.X) / direction.X
            : direction.X < 0 ? (_minX + bx * Bucket - a.X) / direction.X : float.PositiveInfinity;
        float nextY = direction.Y > 0 ? (_minY + (by + 1) * Bucket - a.Y) / direction.Y
            : direction.Y < 0 ? (_minY + by * Bucket - a.Y) / direction.Y : float.PositiveInfinity;

        float best = length, came = enter;
        ref float low = ref MemoryMarshal.GetArrayDataReference(_low), high = ref MemoryMarshal.GetArrayDataReference(_high);
        while (true)
        {
            // How high the line is over this square: what it meets there lies in between.
            float leave = MathF.Min(nextX, nextY), over = MathF.Min(leave, exit);
            float z0 = a.Z + direction.Z * came, z1 = a.Z + direction.Z * over, bottom = MathF.Min(z0, z1), top = MathF.Max(z0, z1);
            Vector256<float> bottoms = Vector256.Create(bottom), tops = Vector256.Create(top);
            int bucket = by * _nx + bx, k = _start[bucket], end = _start[bucket + 1];
            for (; k + 8 <= end; k += 8)
            {
                uint may = (Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref low, (nuint)k), tops)
                    & Vector256.GreaterThanOrEqual(Vector256.LoadUnsafe(ref high, (nuint)k), bottoms)).ExtractMostSignificantBits();
                for (; may != 0; may &= may - 1)
                {
                    float t = Hit(_sides[_items[k + BitOperations.TrailingZeroCount(may)]], a, direction);
                    if (t >= 0 && t < best)
                    {
                        if (t < limit)
                            return false;
                        best = t;
                    }
                }
            }
            for (; k < end; k++)
            {
                if (_low[k] > top || _high[k] < bottom)
                    continue;
                float t = Hit(_sides[_items[k]], a, direction);
                if (t >= 0 && t < best)
                {
                    if (t < limit)
                        return false;
                    best = t;
                }
            }
            if (best <= leave || leave >= exit)
                return true;
            came = leave;
            if (nextX < nextY)
            {
                bx += stepX;
                nextX += deltaX;
                if ((uint)bx >= (uint)_nx)
                    return true;
            }
            else
            {
                by += stepY;
                nextY += deltaY;
                if ((uint)by >= (uint)_ny)
                    return true;
            }
        }
    }

    private static bool Clip(float origin, float direction, float min, float max, ref float enter, ref float exit)
    {
        if (direction == 0)
            return origin >= min && origin <= max;
        float t0 = (min - origin) / direction, t1 = (max - origin) / direction;
        if (t0 > t1)
            (t0, t1) = (t1, t0);
        enter = MathF.Max(enter, t0);
        exit = MathF.Min(exit, t1);
        return enter <= exit;
    }

    /// <summary>As <see cref="TriangleMesh"/> works it out, step for step.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Hit(in Side side, Vector3 origin, Vector3 direction)
    {
        Vector3 h = Vector3.Cross(direction, side.E2);
        float a = Vector3.Dot(side.E1, h);
        if (MathF.Abs(a) < 1e-9f)
            return -1;
        float f = 1f / a;
        Vector3 s = origin - side.Corner;
        float u = f * Vector3.Dot(s, h);
        if (u < 0 || u > 1)
            return -1;
        Vector3 q = Vector3.Cross(s, side.E1);
        float v = f * Vector3.Dot(direction, q);
        if (v < 0 || u + v > 1)
            return -1;
        float distance = f * Vector3.Dot(side.E2, q);
        return distance > 1e-4f ? distance : -1;
    }
}
