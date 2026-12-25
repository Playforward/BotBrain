using System.Numerics;
using System.Runtime.CompilerServices;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Compacted entity storage, observer table, and uniform spatial hash grid
/// for O(1) cell neighborhood queries with zero per-tick allocations.
/// </summary>
internal sealed class EntityStore
{
    public const float BucketSize = WorldContext.BucketSize;

    public EntityRecord[] Entities = new EntityRecord[512];
    public uint[] SeenTick = new uint[512];
    public double[] SeenAt = new double[512];
    public int[] AgentOfEntity = new int[512];
    public double[] ShotAt = new double[512];
    public int Count;
    public readonly Dictionary<uint, int> Index = [];

    public readonly int BucketsX, BucketsY;
    public readonly int[] BucketStart;
    public int[] BucketItems = new int[512];
    public int[] Near = new int[512];

    public ObserverRecord[] Observers = new ObserverRecord[8];
    public int ObserverCount;

    private readonly float _originX, _originY;
    private double _nextEvictAt;

    public EntityStore(float originX, float originY, float worldWidth, float worldHeight)
    {
        _originX = originX;
        _originY = originY;
        BucketsX = Math.Max(1, (int)MathF.Ceiling(worldWidth / BucketSize));
        BucketsY = Math.Max(1, (int)MathF.Ceiling(worldHeight / BucketSize));
        BucketStart = new int[BucketsX * BucketsY + 1];
    }

    public void EnsureCapacity(int index)
    {
        if (index < Entities.Length)
            return;
        int next = index * 2;
        Array.Resize(ref Entities, next);
        Array.Resize(ref SeenTick, next);
        Array.Resize(ref SeenAt, next);
        Array.Resize(ref AgentOfEntity, next);
        Array.Resize(ref ShotAt, next);
        Array.Resize(ref BucketItems, next);
        Array.Resize(ref Near, next);
    }

    public void IngestEntities(ObserveFrame frame, double now)
    {
        for (int i = 0; i < frame.EntityCount; i++)
        {
            ref EntityRecord record = ref frame.Entities[i];
            if (!Index.TryGetValue(record.Id, out int index))
            {
                index = Count++;
                EnsureCapacity(index);
                Index[record.Id] = index;
                AgentOfEntity[index] = -1;
                ShotAt[index] = double.NegativeInfinity;
            }
            Entities[index] = record;
            SeenTick[index] = frame.Tick;
            SeenAt[index] = now;
        }
    }

    public void EvictIfDue(World world, uint tick, double now, double evictInterval, float evictSeconds)
    {
        if (now < _nextEvictAt)
            return;
        _nextEvictAt = now + evictInterval;
        int i = 0;
        while (i < Count)
        {
            uint id = Entities[i].Id;
            if (SeenTick[i] == tick
                || now - SeenAt[i] <= evictSeconds
                || Entities[i].Kind == EntityKind.Player
                || AgentOfEntity[i] >= 0
                || world.Ctx.IsVehicleEntity(id)
                || world.Ctx.IsEntityTracked(id))
            {
                i++;
                continue;
            }
            Index.Remove(id);
            int last = --Count;
            if (i < last)
            {
                Entities[i] = Entities[last];
                SeenTick[i] = SeenTick[last];
                SeenAt[i] = SeenAt[last];
                ShotAt[i] = ShotAt[last];
                int movedAgent = AgentOfEntity[last];
                AgentOfEntity[i] = movedAgent;
                AgentOfEntity[last] = -1;
                uint movedId = Entities[i].Id;
                Index[movedId] = i;
                world.OnEntityCompacted(movedId, movedAgent, last, i);
            }
            else
            {
                AgentOfEntity[last] = -1;
            }
        }
    }

    public void SetObservers(ObserveFrame frame)
    {
        if (Observers.Length < frame.ObserverCount)
            Observers = new ObserverRecord[frame.ObserverCount];
        Array.Copy(frame.Observers, Observers, frame.ObserverCount);
        ObserverCount = frame.ObserverCount;
    }

    private int[] _cursor = [];

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void RebuildSpatialHash(World world)
    {
        Array.Clear(BucketStart);
        for (int i = 0; i < Count; i++)
        {
            if (world.Ctx.IsLivePlayer(i))
                BucketStart[BucketOf(Entities[i].X, Entities[i].Y) + 1]++;
        }
        for (int b = 1; b < BucketStart.Length; b++)
            BucketStart[b] += BucketStart[b - 1];
        if (_cursor.Length != BucketStart.Length)
            _cursor = new int[BucketStart.Length];
        int[] cursor = _cursor;
        BucketStart.CopyTo(cursor);
        for (int i = 0; i < Count; i++)
        {
            if (world.Ctx.IsLivePlayer(i))
                BucketItems[cursor[BucketOf(Entities[i].X, Entities[i].Y)]++] = i;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int BucketOf(float x, float y)
    {
        int bx = Math.Clamp((int)((x - _originX) / BucketSize), 0, BucketsX - 1);
        int by = Math.Clamp((int)((y - _originY) / BucketSize), 0, BucketsY - 1);
        return by * BucketsX + bx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int QueryNear(Vector2 position, float radius) => QueryNear(position, radius, Near);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public int QueryNear(Vector2 position, float radius, int[] near)
    {
        int x0 = Math.Clamp((int)((position.X - radius - _originX) / BucketSize), 0, BucketsX - 1);
        int x1 = Math.Clamp((int)((position.X + radius - _originX) / BucketSize), 0, BucketsX - 1);
        int y0 = Math.Clamp((int)((position.Y - radius - _originY) / BucketSize), 0, BucketsY - 1);
        int y1 = Math.Clamp((int)((position.Y + radius - _originY) / BucketSize), 0, BucketsY - 1);
        float r2 = radius * radius;
        int count = 0;
        for (int by = y0; by <= y1; by++)
        {
            for (int bx = x0; bx <= x1; bx++)
            {
                int bucket = by * BucketsX + bx;
                for (int k = BucketStart[bucket]; k < BucketStart[bucket + 1]; k++)
                {
                    int index = BucketItems[k];
                    float dx = Entities[index].X - position.X, dy = Entities[index].Y - position.Y;
                    if (dx * dx + dy * dy <= r2)
                        near[count++] = index;
                }
            }
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector2 PositionOf(int entityIndex) => new(Entities[entityIndex].X, Entities[entityIndex].Y);
}
