namespace BotBrain.Core;

/// <summary>Small, fast, seedable random source. A struct: keep it in a field, not a property.</summary>
public struct Rng(ulong seed)
{
    private ulong _state = seed * 0x9E3779B97F4A7C15UL + 0x632BE59BD9B4E019UL;

    public ulong NextU64()
    {
        ulong z = _state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Uniform in [0, 1).</summary>
    public float NextFloat() => (NextU64() >> 40) * (1f / (1 << 24));

    public float Range(float low, float high) => low + (high - low) * NextFloat();

    public int NextInt(int exclusiveMax) => (int)(NextU64() % (ulong)exclusiveMax);

    public float Gaussian()
    {
        float u = MathF.Max(NextFloat(), 1e-7f), v = NextFloat();
        return MathF.Sqrt(-2 * MathF.Log(u)) * MathF.Cos(2 * MathF.PI * v);
    }

    public float LogNormal(float median, float sigma) => median * MathF.Exp(sigma * Gaussian());
}
