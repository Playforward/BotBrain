namespace BotBrain.Protocol;

/// <summary>Where a game is played (<see cref="Manifest.Space"/>).</summary>
public sealed class SpaceSpec
{
    /// <summary>What it is made of: any of <see cref="SpaceKinds"/>.</summary>
    public List<string> Kinds { get; set; } = [];
    /// <summary>The map package (<c>.bbmap</c>) of a level with walkable ground in three dimensions. Null for a game that gives its ground here (<see cref="Course"/>, <see cref="Track"/>).</summary>
    public MapRef? Map { get; set; }
    /// <summary>A course seen from the side, in full: no map package is needed.</summary>
    public CourseSpec? Course { get; set; }
    /// <summary>A track to go round, in full: no map package is needed.</summary>
    public TrackSpec? Track { get; set; }
    /// <summary>
    /// The ground each side may stand on, for a game that holds players to it (agreed 2026-12-23); null or no
    /// entry for a side that may go anywhere on the map. The brain plans a side's ways and places inside its own.
    /// </summary>
    public List<PlayAreaSpec>? PlayAreas { get; set; }
    /// <summary>Optional static toggleable volumes (gates, bridges, roadblocks) whose blocked state changes mid-match.</summary>
    public List<BarrierSpec>? Barriers { get; set; }
    /// <summary>How hard things fall, m/s²: games often fall faster than the earth's 9.81, which is taken when this is 0.</summary>
    public float GravityMS2 { get; set; }
}

/// <summary>The usual values of <see cref="SpaceSpec.Kinds"/>.</summary>
public static class SpaceKinds
{
    public const string NavMesh3D = "navmesh_3d", SplineTrack2D = "spline_track_2d", AirVolume3D = "air_volume_3d", WaterSurface = "water_surface", SideScroll25D = "sidescroll_25d";
}

/// <summary>A course seen from the side: x runs along it, z is up, and y is which of a few depths a thing is at.</summary>
public sealed class CourseSpec
{
    /// <summary>The y of each depth players can be at, the nearest to the camera first.</summary>
    public List<float> PlanesY { get; set; } = [];
    public List<PlatformSpec> Platforms { get; set; } = [];
    /// <summary>Where players begin, each [x, plane, z].</summary>
    public List<float[]> Starts { get; set; } = [];
    /// <summary>Whoever falls below this height is out until brought back; null: there is always ground.</summary>
    public float? FallZ { get; set; }
}

/// <summary>A thing to stand on in a <see cref="CourseSpec"/>.</summary>
public sealed class PlatformSpec
{
    public int Id { get; set; }
    /// <summary>Which of <see cref="CourseSpec.PlanesY"/> it is at, by index.</summary>
    public int Plane { get; set; }
    /// <summary>Its top from left to right, two or more points [x, z], metres. For one that moves: from its entity's position.</summary>
    public List<float[]> Top { get; set; } = [];
    /// <summary>Can be jumped through from below.</summary>
    public bool OneWay { get; set; }
    /// <summary>For one that moves: the entity that says where it is and how fast it goes; 0 for one that stands still.</summary>
    public uint Entity { get; set; }
}

/// <summary>A track by its middle line.</summary>
public sealed class TrackSpec
{
    /// <summary>Points along the middle in driving order, each [x, y, z, half the width], metres.</summary>
    public List<float[]> Centre { get; set; } = [];
    /// <summary>The last point leads back to the first.</summary>
    public bool Closed { get; set; }
}

public sealed class MapRef
{
    public string Id { get; set; } = "";
    public string Hash { get; set; } = "";
}

/// <summary>One side's play area (<see cref="SpaceSpec.PlayAreas"/>): an outline seen from above, the last corner joined to the first.</summary>
public sealed class PlayAreaSpec
{
    public int Team { get; set; }
    /// <summary>Corners in order round it, each [x, y], three or more. It may have notches, but does not cross itself.</summary>
    public List<float[]> Outline { get; set; } = [];
}

/// <summary>A toggleable volume declared in <see cref="SpaceSpec.Barriers"/> (destructible gates, roadblocks, bridges).</summary>
public sealed class BarrierSpec
{
    public int Id { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public float Z { get; set; }
    public float HalfX { get; set; }
    public float HalfY { get; set; }
    public float HalfZ { get; set; }
    public float Yaw { get; set; }
    public bool InitiallyBlocked { get; set; }
    public int? ObjectiveId { get; set; }
    /// <summary>Whether this barrier blocks sight and bullets when blocked (true for gates/fortifications, false for destroyed bridges).</summary>
    public bool BlocksSight { get; set; } = true;
}
