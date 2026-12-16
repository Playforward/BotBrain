using System.Numerics;

namespace BotBrain.Maps;

/// <summary>
/// How a route search weighs and gates the navigation mesh's non-walk areas:
/// drops, jumps, ladders, vaults and
/// swimming. A route's cost through a polygon is its length times the cost of
/// that polygon's area; an excluded area is never routed through.
/// <para>Immutable: one instance is shared by every query of a world (and
/// <see cref="Default"/> by every map's default filter).</para>
/// </summary>
public sealed class NavTraversal
{
    /// <summary>Recast areas run 0–63.</summary>
    public const int AreaCount = 64;

    private readonly float[] _cost;

    /// <summary>The costs every map's own filter and flow fields use, and the gates none (every area allowed).</summary>
    public static readonly NavTraversal Default = new();

    /// <summary>Areas never routed through, one bit per area id.</summary>
    public ulong ExcludedAreas { get; }

    /// <summary>
    /// [guess, all] The WO's costs: a drop 1.2, a jump 1.6, a vault 1.4, a
    /// ladder 2.4 (stairs as quick win), swimming 3.2 (bridges and dry land
    /// win unless swimming saves a lot). Everything else 1.
    /// </summary>
    public NavTraversal(float drop = 1.2f, float jump = 1.6f, float ladder = 2.4f, float vault = 1.4f, float swim = 3.2f, ulong excludedAreas = 0)
    {
        _cost = new float[AreaCount];
        Array.Fill(_cost, 1f);
        _cost[NavMap.DropArea] = MathF.Max(0.01f, drop);
        _cost[NavMap.JumpArea] = MathF.Max(0.01f, jump);
        _cost[NavMap.LadderArea] = MathF.Max(0.01f, ladder);
        _cost[NavMap.VaultArea] = MathF.Max(0.01f, vault);
        _cost[NavMap.SwimArea] = MathF.Max(0.01f, swim);
        ExcludedAreas = excludedAreas;
    }

    /// <summary>The multiplier on a route's length through a polygon of <paramref name="area"/>.</summary>
    public float Cost(int area) => (uint)area < AreaCount ? _cost[area] : 1f;

    /// <summary>Whether routes may pass through polygons of <paramref name="area"/>.</summary>
    public bool Allows(int area) => (uint)area >= AreaCount || (ExcludedAreas & (1UL << area)) == 0;

    /// <summary>The bit of an area for <see cref="ExcludedAreas"/>.</summary>
    public static ulong Bit(byte area) => 1UL << area;

    /// <summary>Whether this weighs and gates every area as <see cref="Default"/> does (then no per-world filter is needed).</summary>
    public bool SameAs(NavTraversal other)
    {
        if (ReferenceEquals(this, other))
            return true;
        if (ExcludedAreas != other.ExcludedAreas)
            return false;
        for (int i = 0; i < AreaCount; i++)
            if (_cost[i] != other._cost[i])
                return false;
        return true;
    }

    /// <summary>Whether this is the shared default.</summary>
    public bool IsDefault => SameAs(Default);
}

/// <summary>
/// An off-mesh link of the navigation mesh as the brain and the bodies see it
///: its kind (<see cref="NavMap.DropArea"/>, <see cref="NavMap.JumpArea"/>,
/// <see cref="NavMap.LadderArea"/>, <see cref="NavMap.VaultArea"/>), where it starts and
/// ends in the direction it is being taken (for a two-way link taken from its
/// far end, swapped), and its index (stable for the map's life, for queues).
/// </summary>
public readonly record struct TraversalLink(int Index, byte Area, Vector3 Start, Vector3 End, bool Bidirectional, float Radius)
{
    /// <summary>Going up it (its end is higher than its start).</summary>
    public bool Up => End.Z > Start.Z;

    /// <summary>The ground-plane way across, from start to end (zero for a straight-up ladder).</summary>
    public Vector2 Across => new(End.X - Start.X, End.Y - Start.Y);

    public bool IsLadder => Area == NavMap.LadderArea;
    public bool IsVault => Area == NavMap.VaultArea;
}
