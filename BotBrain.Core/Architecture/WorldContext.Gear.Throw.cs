using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    // ---- What is on the ground this tick: projectiles, clouds, mines ----

    private readonly List<(int Index, GearItem Item)> _areas = [];
    private uint _areasTick = uint.MaxValue;
    /// <summary>Only the smoke clouds, for the per-ray sight check: the full list carries every projectile and mine, which sight does not need (2026-11-26).</summary>
    private readonly List<(int Index, GearItem Item)> _smokeAreas = [];
    private uint _smokeAreasTick = uint.MaxValue;

    /// <summary>Projectiles and deployables the body reports this tick, with their item (EntityRecord.HeldItem names it).</summary>
    internal List<(int Index, GearItem Item)> Areas()
    {
        if (_areasTick == Tick)
            return _areas;
        _areasTick = Tick;
        _areas.Clear();
        if (Gear.Count == 0)
            return _areas;
        for (int i = 0; i < EntityCount; i++)
        {
            ref EntityRecord e = ref Entities[i];
            if (EntitySeenTick[i] == Tick && e.Kind is EntityKind.Projectile or EntityKind.Deployable && Gear.TryGetValue(e.HeldItem, out GearItem? item))
                _areas.Add((i, item));
        }
        return _areas;
    }

    /// <summary>Smoke clouds only, for <see cref="PerceptionSystem.GearSight"/>: built once a tick from <see cref="Areas"/>.</summary>
    internal List<(int Index, GearItem Item)> SmokeAreas()
    {
        if (_smokeAreasTick == Tick)
            return _smokeAreas;
        _smokeAreasTick = Tick;
        _smokeAreas.Clear();
        foreach ((int index, GearItem item) in Areas())
            if (Entities[index].Kind == EntityKind.Deployable && (item.Effects & GearEffect.Smoke) != 0)
                _smokeAreas.Add((index, item));
        return _smokeAreas;
    }

    /// <summary>Within this, metres, smoke hides nobody: arm's length in a cloud is still seen [guess].</summary>
    internal const float SmokeSeeThrough = 3f;
    /// <summary>This much cloud along the line of sight, metres, hides someone completely; less only thins the view [guess].</summary>
    internal const float SmokeOpaque = 6f;

    /// <summary>How much of the segment from a to b lies inside the sphere round c, metres.</summary>
    internal static float Chord(Vector3 a, Vector3 b, Vector3 c, float r)
    {
        Vector3 ab = b - a;
        float len = ab.Length();
        if (len < 1e-4f)
            return 0f;
        Vector3 d = ab / len;
        float t = Vector3.Dot(c - a, d);
        float h2 = Vector3.DistanceSquared(a + d * t, c);
        if (h2 >= r * r)
            return 0;
        float half = MathF.Sqrt(r * r - h2);
        float from = Math.Clamp(t - half, 0f, len), to = Math.Clamp(t + half, 0f, len);
        return to - from;
    }
}
