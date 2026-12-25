using System.Collections.Concurrent;

namespace BotBrain.Core;

/// <summary>
/// Where each side's players have lately set out to walk: a count per square of ground, fading. A flat table asked by one number
/// (side and square), so that neither a look nor a copy of it leaves anything for the garbage collector (V2-G). Squares whose count
/// has faded to nothing go when the table would grow.
/// </summary>
internal sealed class WalkedCells
{
    private long[] _keys = new long[1024];
    private (float Count, double At)[] _cells = new (float, double)[1024];

    public int Count { get; private set; }
    public int Capacity => _keys.Length;

    /// <summary>Never 0, which marks a free place.</summary>
    internal static long Key(byte team, int x, int y) => ((long)(team + 1) << 48) | ((long)(x & 0xFFFFFF) << 24) | (long)(y & 0xFFFFFF);

    internal static int Home(long key, int mask)
    {
        ulong h = (ulong)key * 0x9E3779B97F4A7C15UL;
        return (int)(h >> 40) & mask;
    }

    private int Find(long key)
    {
        int mask = _keys.Length - 1, i = Home(key, mask);
        while (_keys[i] != 0 && _keys[i] != key)
            i = (i + 1) & mask;
        return i;
    }

    private static float Faded((float Count, double At) c, double now, float fadeS) => c.Count * MathF.Exp(-(float)(now - c.At) / fadeS);

    /// <summary>One more player goes over this square.</summary>
    public void Walked(byte team, int x, int y, double now, float fadeS)
    {
        long key = Key(team, x, y);
        int i = Find(key);
        if (_keys[i] == key)
        {
            _cells[i] = (Faded(_cells[i], now, fadeS) + 1f, now);
            return;
        }
        if (4 * (Count + 1) > 3 * _keys.Length)
        {
            Tidy(now, fadeS);
            i = Find(key);
        }
        _keys[i] = key;
        _cells[i] = (1f, now);
        Count++;
    }

    /// <summary>Drops what no longer counts for anything: past what a route looks at, and too little to change the next count by the smallest step.</summary>
    private void Tidy(double now, float fadeS)
    {
        long[] keys = _keys;
        (float, double)[] cells = _cells;
        bool Spent((float Count, double At) c) => now - c.At >= 3 * fadeS && Faded(c, now, fadeS) + 1f == 1f;
        int left = 0;
        for (int i = 0; i < keys.Length; i++)
            if (keys[i] != 0 && !Spent(cells[i]))
                left++;
        int size = 2 * left >= keys.Length ? 2 * keys.Length : keys.Length;
        _keys = new long[size];
        _cells = new (float, double)[size];
        Count = left;
        for (int i = 0; i < keys.Length; i++)
            if (keys[i] != 0 && !Spent(cells[i]))
            {
                int to = Find(keys[i]);
                (_keys[to], _cells[to]) = (keys[i], cells[i]);
            }
    }

    /// <summary>One side's squares as they count now, for a search on another thread.</summary>
    public void CopyTo(WalkedNow copy, byte team, double now, float fadeS)
    {
        copy.Clear();
        for (int i = 0; i < _keys.Length; i++)
            if (_keys[i] != 0 && (int)(_keys[i] >> 48) == team + 1 && now - _cells[i].At < 3 * fadeS)
                copy.Add(_keys[i], Faded(_cells[i], now, fadeS));
    }
}

/// <summary>A copy of one side's squares (<see cref="WalkedCells"/>), lent to one search and given back.</summary>
internal sealed class WalkedNow
{
    /// <summary>Kept for the next search: at most as many as are ever asked for at once.</summary>
    private const int Kept = 16;
    private static readonly ConcurrentQueue<WalkedNow> Free = new();

    private long[] _keys = new long[256];
    private float[] _counts = new float[256];
    private int _count;
    private byte _team;

    public static WalkedNow Rent(byte team)
    {
        WalkedNow n = Free.TryDequeue(out WalkedNow? free) ? free : new WalkedNow();
        n._team = team;
        return n;
    }

    public void GiveBack()
    {
        if (Free.Count < Kept)
            Free.Enqueue(this);
    }

    public void Clear()
    {
        if (_count > 0)
            Array.Clear(_keys);
        _count = 0;
    }

    public void Add(long key, float count)
    {
        if (2 * (_count + 1) > _keys.Length)
        {
            (long[] keys, float[] counts) = (_keys, _counts);
            (_keys, _counts, _count) = (new long[2 * keys.Length], new float[2 * keys.Length], 0);
            for (int k = 0; k < keys.Length; k++)
                if (keys[k] != 0)
                    Add(keys[k], counts[k]);
        }
        int mask = _keys.Length - 1, i = WalkedCells.Home(key, mask);
        while (_keys[i] != 0)
            i = (i + 1) & mask;
        (_keys[i], _counts[i]) = (key, count);
        _count++;
    }

    /// <summary>How many went over a square lately; 0 where nobody did.</summary>
    public float At(int x, int y)
    {
        long key = WalkedCells.Key(_team, x, y);
        int mask = _keys.Length - 1, i = WalkedCells.Home(key, mask);
        while (_keys[i] != 0)
        {
            if (_keys[i] == key)
                return _counts[i];
            i = (i + 1) & mask;
        }
        return 0f;
    }
}
