using System.Numerics;
using System.Runtime.CompilerServices;

namespace BotBrain.Maps;

public enum ConcealmentShape : byte
{
    Box = 0,
    Cylinder = 1,
    Sphere = 2,
}

public enum ConcealmentKind : byte
{
    Generic = 0,
    TallGrass = 1,
    Brush = 2,
    Canopy = 3,
    SoftMesh = 4,
}

/// <summary>
/// One game-agnostic optical-attenuation volume: a rotated box, vertical cylinder,
/// or sphere with density <see cref="Density"/> in m^-1 (transmittance e^(-sigma*L)).
/// </summary>
public readonly record struct ConcealmentVolume(
    ConcealmentShape Shape,
    Vector3 Center,
    Vector3 HalfExtents,
    float Yaw,
    float Density,
    ConcealmentKind Kind);

/// <summary>
/// Static soft-concealment volumes (grass, brush, hedgerows, tree canopies)
/// indexed into a 2D ground-plane bucket grid so sight rays visit only nearby
/// volumes with zero per-ray allocations. Thread-safe for parallel queries.
/// </summary>
public sealed class ConcealmentMap
{
    private const uint Magic = 0x43434242; // "BBCC"
    private const int FormatVersion = 1;
    public const float OpaqueOpticalDepth = 4.0f;
    public const float MaxDensity = 3.0f;

    private readonly struct Entry
    {
        public readonly ConcealmentVolume Volume;
        public readonly float CosYaw;
        public readonly float SinYaw;
        public readonly float MinX, MinY, MaxX, MaxY;

        public Entry(ConcealmentVolume volume)
        {
            float density = Math.Clamp(volume.Density, 0f, MaxDensity);
            Vector3 he = Vector3.Max(volume.HalfExtents, Vector3.Zero);
            Volume = volume with { HalfExtents = he, Density = density };
            CosYaw = MathF.Cos(volume.Yaw);
            SinYaw = MathF.Sin(volume.Yaw);
            switch (volume.Shape)
            {
                case ConcealmentShape.Box:
                    float ex = MathF.Abs(CosYaw) * he.X + MathF.Abs(SinYaw) * he.Y;
                    float ey = MathF.Abs(SinYaw) * he.X + MathF.Abs(CosYaw) * he.Y;
                    MinX = volume.Center.X - ex;
                    MaxX = volume.Center.X + ex;
                    MinY = volume.Center.Y - ey;
                    MaxY = volume.Center.Y + ey;
                    break;
                default:
                    float r = he.X;
                    MinX = volume.Center.X - r;
                    MaxX = volume.Center.X + r;
                    MinY = volume.Center.Y - r;
                    MaxY = volume.Center.Y + r;
                    break;
            }
        }
    }

    [ThreadStatic] private static int[]? t_stamp;
    [ThreadStatic] private static int t_gen;

    private readonly ConcealmentVolume[] _volumes;
    private readonly Entry[] _entries;
    private readonly float _bucket, _inverseBucket, _minX, _minY, _maxX, _maxY;
    private readonly int _nx, _ny;
    private readonly int[] _start, _items;

    public int Count => _volumes.Length;
    public ReadOnlySpan<ConcealmentVolume> Volumes => _volumes;

    public ConcealmentMap(IEnumerable<ConcealmentVolume> volumes, float bucketSize = 4f)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        if (bucketSize <= 0f)
            throw new ArgumentOutOfRangeException(nameof(bucketSize));

        List<ConcealmentVolume> valid = [];
        foreach (ConcealmentVolume v in volumes)
        {
            if (v.Density <= 0f)
                continue;
            bool ok = v.Shape switch
            {
                ConcealmentShape.Box => v.HalfExtents.X > 0f && v.HalfExtents.Y > 0f && v.HalfExtents.Z > 0f,
                ConcealmentShape.Cylinder => v.HalfExtents.X > 0f && v.HalfExtents.Z > 0f,
                ConcealmentShape.Sphere => v.HalfExtents.X > 0f,
                _ => false,
            };
            if (!ok)
                continue;
            valid.Add(v with { Density = Math.Clamp(v.Density, 0f, MaxDensity) });
        }

        _volumes = [.. valid];
        _entries = new Entry[_volumes.Length];
        _bucket = bucketSize;
        _inverseBucket = 1f / bucketSize;

        if (_volumes.Length == 0)
        {
            _nx = _ny = 1;
            _start = [0, 0];
            _items = [];
            return;
        }

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        for (int i = 0; i < _volumes.Length; i++)
        {
            Entry e = new(_volumes[i]);
            _entries[i] = e;
            _volumes[i] = e.Volume;
            minX = MathF.Min(minX, e.MinX);
            minY = MathF.Min(minY, e.MinY);
            maxX = MathF.Max(maxX, e.MaxX);
            maxY = MathF.Max(maxY, e.MaxY);
        }
        _minX = minX;
        _minY = minY;
        _maxX = maxX;
        _maxY = maxY;
        _nx = Math.Max(1, (int)MathF.Ceiling((maxX - minX) * _inverseBucket));
        _ny = Math.Max(1, (int)MathF.Ceiling((maxY - minY) * _inverseBucket));

        _start = new int[_nx * _ny + 1];
        for (int i = 0; i < _entries.Length; i++)
        {
            Bounds(in _entries[i], out int x0, out int y0, out int x1, out int y1);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    _start[y * _nx + x + 1]++;
        }
        for (int b = 1; b < _start.Length; b++)
            _start[b] += _start[b - 1];
        _items = new int[_start[^1]];
        int[] cursor = (int[])_start.Clone();
        for (int i = 0; i < _entries.Length; i++)
        {
            Bounds(in _entries[i], out int x0, out int y0, out int x1, out int y1);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    _items[cursor[y * _nx + x]++] = i;
        }
    }

    private void Bounds(in Entry e, out int x0, out int y0, out int x1, out int y1)
    {
        x0 = BucketX(e.MinX);
        x1 = BucketX(e.MaxX);
        y0 = BucketY(e.MinY);
        y1 = BucketY(e.MaxY);
    }

    private int BucketX(float x) => Math.Clamp((int)((x - _minX) * _inverseBucket), 0, _nx - 1);
    private int BucketY(float y) => Math.Clamp((int)((y - _minY) * _inverseBucket), 0, _ny - 1);

    /// <summary>
    /// Beer-Lambert optical transmittance exp(-sum(sigma_i * chord_i)) in [0, 1] along
    /// segment [<paramref name="from"/>, <paramref name="to"/>]. Thread-safe, zero allocations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public float RayTransmittance(Vector3 from, Vector3 to)
    {
        if (_volumes.Length == 0)
            return 1f;
        Vector3 d = to - from;
        float len = d.Length();
        if (len < 1e-4f)
            return 1f;
        Vector3 dir = d / len;

        float enter = 0f, exit = len;
        if (!Clip(from.X, dir.X, _minX, _maxX, ref enter, ref exit)
            || !Clip(from.Y, dir.Y, _minY, _maxY, ref enter, ref exit))
            return 1f;

        int[]? stamp = t_stamp;
        if (stamp is null || stamp.Length < _volumes.Length)
        {
            stamp = new int[_volumes.Length];
            t_stamp = stamp;
            t_gen = 0;
        }
        int gen = ++t_gen;
        if (gen == 0)
        {
            Array.Clear(stamp);
            gen = t_gen = 1;
        }

        Vector3 p = from + dir * enter;
        int bx = BucketX(p.X), by = BucketY(p.Y);
        int stepX = dir.X > 0f ? 1 : -1, stepY = dir.Y > 0f ? 1 : -1;
        float deltaX = dir.X != 0f ? _bucket / MathF.Abs(dir.X) : float.PositiveInfinity;
        float deltaY = dir.Y != 0f ? _bucket / MathF.Abs(dir.Y) : float.PositiveInfinity;
        float nextX = dir.X > 0f ? (_minX + (bx + 1) * _bucket - from.X) / dir.X
            : dir.X < 0f ? (_minX + bx * _bucket - from.X) / dir.X : float.PositiveInfinity;
        float nextY = dir.Y > 0f ? (_minY + (by + 1) * _bucket - from.Y) / dir.Y
            : dir.Y < 0f ? (_minY + by * _bucket - from.Y) / dir.Y : float.PositiveInfinity;

        float opticalDepth = 0f;
        while (true)
        {
            int bucket = by * _nx + bx;
            for (int k = _start[bucket]; k < _start[bucket + 1]; k++)
            {
                int idx = _items[k];
                if (stamp[idx] == gen)
                    continue;
                stamp[idx] = gen;
                float chord = Chord(in _entries[idx], from, dir, len);
                if (chord > 0f)
                {
                    opticalDepth += _entries[idx].Volume.Density * chord;
                    if (opticalDepth >= OpaqueOpticalDepth)
                        return MathF.Exp(-opticalDepth);
                }
            }
            float leave = MathF.Min(nextX, nextY);
            if (leave >= exit)
                break;
            if (nextX < nextY)
            {
                bx += stepX;
                nextX += deltaX;
                if ((uint)bx >= (uint)_nx)
                    break;
            }
            else
            {
                by += stepY;
                nextY += deltaY;
                if ((uint)by >= (uint)_ny)
                    break;
            }
        }
        return opticalDepth <= 0f ? 1f : MathF.Exp(-opticalDepth);
    }

    /// <summary>Local concealment coverage in [0, 1] at a 3D point (e.g. crouched/prone chest height).</summary>
    public float ConcealmentAt(Vector3 point)
    {
        if (_volumes.Length == 0
            || point.X < _minX || point.X > _maxX
            || point.Y < _minY || point.Y > _maxY)
            return 0f;
        int bucket = BucketY(point.Y) * _nx + BucketX(point.X);
        float sumDensity = 0f;
        for (int k = _start[bucket]; k < _start[bucket + 1]; k++)
        {
            ref readonly Entry e = ref _entries[_items[k]];
            if (Contains(in e, point))
                sumDensity += e.Volume.Density;
        }
        return sumDensity <= 0f ? 0f : 1f - MathF.Exp(-sumDensity);
    }

    private static bool Contains(in Entry e, Vector3 point)
    {
        Vector3 rel = point - e.Volume.Center;
        Vector3 he = e.Volume.HalfExtents;
        switch (e.Volume.Shape)
        {
            case ConcealmentShape.Box:
                if (MathF.Abs(rel.Z) > he.Z)
                    return false;
                float lx = rel.X * e.CosYaw + rel.Y * e.SinYaw;
                float ly = -rel.X * e.SinYaw + rel.Y * e.CosYaw;
                return MathF.Abs(lx) <= he.X && MathF.Abs(ly) <= he.Y;
            case ConcealmentShape.Cylinder:
                return MathF.Abs(rel.Z) <= he.Z && rel.X * rel.X + rel.Y * rel.Y <= he.X * he.X;
            case ConcealmentShape.Sphere:
                return rel.LengthSquared() <= he.X * he.X;
            default:
                return false;
        }
    }

    private static float Chord(in Entry e, Vector3 origin, Vector3 dir, float len)
    {
        Vector3 rel = origin - e.Volume.Center;
        Vector3 he = e.Volume.HalfExtents;
        switch (e.Volume.Shape)
        {
            case ConcealmentShape.Box:
            {
                float t0 = 0f, t1 = len;
                if (!Clip(rel.Z, dir.Z, -he.Z, he.Z, ref t0, ref t1))
                    return 0f;
                float ox = rel.X * e.CosYaw + rel.Y * e.SinYaw;
                float oy = -rel.X * e.SinYaw + rel.Y * e.CosYaw;
                float dx = dir.X * e.CosYaw + dir.Y * e.SinYaw;
                float dy = -dir.X * e.SinYaw + dir.Y * e.CosYaw;
                if (!Clip(ox, dx, -he.X, he.X, ref t0, ref t1)
                    || !Clip(oy, dy, -he.Y, he.Y, ref t0, ref t1))
                    return 0f;
                return MathF.Max(0f, t1 - t0);
            }
            case ConcealmentShape.Cylinder:
            {
                float t0 = 0f, t1 = len;
                if (!Clip(rel.Z, dir.Z, -he.Z, he.Z, ref t0, ref t1))
                    return 0f;
                float r2 = he.X * he.X;
                float a = dir.X * dir.X + dir.Y * dir.Y;
                if (a < 1e-10f)
                    return rel.X * rel.X + rel.Y * rel.Y <= r2 ? MathF.Max(0f, t1 - t0) : 0f;
                float b = rel.X * dir.X + rel.Y * dir.Y;
                float c = rel.X * rel.X + rel.Y * rel.Y - r2;
                float disc = b * b - a * c;
                if (disc <= 0f)
                    return 0f;
                float s = MathF.Sqrt(disc);
                t0 = MathF.Max(t0, (-b - s) / a);
                t1 = MathF.Min(t1, (-b + s) / a);
                return t1 > t0 ? t1 - t0 : 0f;
            }
            case ConcealmentShape.Sphere:
            {
                float r2 = he.X * he.X;
                float b = Vector3.Dot(rel, dir);
                float c = rel.LengthSquared() - r2;
                float disc = b * b - c;
                if (disc <= 0f)
                    return 0f;
                float s = MathF.Sqrt(disc);
                float t0 = MathF.Max(0f, -b - s);
                float t1 = MathF.Min(len, -b + s);
                return t1 > t0 ? t1 - t0 : 0f;
            }
            default:
                return 0f;
        }
    }

    private static bool Clip(float origin, float direction, float min, float max, ref float enter, ref float exit)
    {
        if (direction == 0f)
            return origin >= min && origin <= max;
        float t0 = (min - origin) / direction, t1 = (max - origin) / direction;
        if (t0 > t1)
            (t0, t1) = (t1, t0);
        enter = MathF.Max(enter, t0);
        exit = MathF.Min(exit, t1);
        return enter <= exit;
    }

    public void Write(BinaryWriter w)
    {
        w.Write(Magic);
        w.Write(FormatVersion);
        w.Write(_volumes.Length);
        foreach (ConcealmentVolume v in _volumes)
        {
            w.Write((byte)v.Shape);
            w.Write((byte)v.Kind);
            w.Write(v.Center.X);
            w.Write(v.Center.Y);
            w.Write(v.Center.Z);
            w.Write(v.HalfExtents.X);
            w.Write(v.HalfExtents.Y);
            w.Write(v.HalfExtents.Z);
            w.Write(v.Yaw);
            w.Write(v.Density);
        }
    }

    public static ConcealmentMap Read(BinaryReader r)
    {
        if (r.ReadUInt32() != Magic || r.ReadInt32() != FormatVersion)
            throw new InvalidDataException("not a concealment map");
        int count = r.ReadInt32();
        if (count < 0 || count > 1_000_000)
            throw new InvalidDataException("concealment volume count out of range");
        ConcealmentVolume[] volumes = new ConcealmentVolume[count];
        for (int i = 0; i < count; i++)
        {
            byte shapeByte = r.ReadByte();
            byte kindByte = r.ReadByte();
            if (shapeByte > (byte)ConcealmentShape.Sphere || kindByte > (byte)ConcealmentKind.SoftMesh)
                throw new InvalidDataException("invalid concealment volume enum");
            Vector3 center = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            Vector3 half = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float yaw = r.ReadSingle();
            float density = r.ReadSingle();
            volumes[i] = new ConcealmentVolume((ConcealmentShape)shapeByte, center, half, yaw, density, (ConcealmentKind)kindByte);
        }
        return new ConcealmentMap(volumes);
    }
}
