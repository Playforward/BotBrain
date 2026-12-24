using System.Text;

namespace BotBrain.Core;

/// <summary>
/// Named deterministic hashing for stable persona-derived constants.
/// Replaces magic integer indices in <see cref="Persona.Constant"/> so
/// subsystems can never silently collide on an index.
/// </summary>
public static class PersonaHash
{
    private const ulong FnvOffset = 14695981039346656037UL;
    private const ulong FnvPrime = 1099511628211UL;

    public static ulong Hash(ulong seed, string name, int index = 0)
    {
        ulong h = FnvOffset;
        int byteCount = Encoding.UTF8.GetByteCount(name);
        Span<byte> bytes = byteCount <= 128 ? stackalloc byte[byteCount] : new byte[byteCount];
        int written = Encoding.UTF8.GetBytes(name.AsSpan(), bytes);
        for (int i = 0; i < written; i++)
        {
            h ^= bytes[i];
            h *= FnvPrime;
        }
        ulong z = seed ^ (h + 0x9E3779B97F4A7C15UL + ((ulong)(uint)index * 0xBF58476D1CE4E5B9UL));
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>Uniform in [0, 1).</summary>
    public static float Unit(ulong seed, string name, int index = 0) =>
        (Hash(seed, name, index) >> 40) * (1f / (1 << 24));

    /// <summary>Uniform in [low, high).</summary>
    public static float Float(ulong seed, string name, float low, float high, int index = 0) =>
        low + (high - low) * Unit(seed, name, index);

    /// <summary>Uniform integer in [lowInclusive, highInclusive].</summary>
    public static int Int(ulong seed, string name, int lowInclusive, int highInclusive, int index = 0)
    {
        long span = (long)highInclusive - lowInclusive + 1;
        if (span <= 1)
            return lowInclusive;
        return lowInclusive + (int)(Hash(seed, name, index) % (ulong)span);
    }
}
