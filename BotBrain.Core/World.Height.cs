using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>Up and down: what "near" means where floors lie over each other, and how somebody rising or falling is led (<see cref="HeightTuning"/>).</summary>
public sealed partial class World
{
    private HeightTuning HeightT => _tuning.Height;
    private bool HeightOn => _tuning.Height.Enabled;

    /// <summary>What falls, falls at this where the game does not say (<see cref="SpaceSpec.GravityMS2"/>), m/s².</summary>
    private const float EarthGravity = 9.81f;
    private readonly float _gravity;
    private float Gravity => _gravity > 0 ? _gravity : EarthGravity;

    /// <summary>
    /// How far apart two places are, squared, with the height between them counted as the way round it is: ground that
    /// rises no more than a slope does counts for nothing. A height not known (NaN) counts for nothing either.
    /// </summary>
    internal float ApartSquared(Vector2 a, float za, Vector2 b, float zb)
    {
        float across2 = Vector2.DistanceSquared(a, b);
        if (!HeightOn || float.IsNaN(za) || float.IsNaN(zb))
            return across2;
        float rise = MathF.Abs(za - zb);
        if (rise <= HeightT.StoreyM * 0.5f)
            return across2;
        float across = MathF.Sqrt(across2);
        float climb = rise - MathF.Max(HeightT.StoreyM * 0.5f, HeightT.SlopeShare * across);
        if (climb <= 0)
            return across2;
        float apart = across + HeightT.ClimbCounts * climb;
        return apart * apart;
    }

    private float RoamZ(int point) => HeightOn ? _map.PointAt(_roamPoints[point]).Z : float.NaN;
    private float HeightOf(Agent a) => a.EntityIndex >= 0 ? _entities[a.EntityIndex].Z : float.NaN;

    internal int ContactCount => _contacts.Count;

    /// <summary>Which floor's cell of the enemy map a report belongs to: the one it is within a storey of, else a new one over the same ground.</summary>
    private ulong FlowKeyFor(TeamFlowGrid grid, int cx, int cy, float z)
    {
        if (!HeightOn || float.IsNaN(z))
            return FlowKey(cx, cy);
        for (int floor = 0; floor < FlowFloors; floor++)
        {
            ulong key = FlowKey(cx, cy, floor);
            if (!grid.Cells.TryGetValue(key, out FlowCell c) || MathF.Abs(c.Z - z) < HeightT.StoreyM)
                return key;
        }
        return FlowKey(cx, cy, FlowFloors - 1);
    }

    /// <summary>How fast an enemy goes up or down: what the body says, else what was seen since the last look (a body that sends no vertical speed).</summary>
    private float RiseOf(in EntityRecord other, in Track track)
    {
        if (!HeightOn || (other.Flags & (EntityFlags.Airborne | EntityFlags.Climbing | EntityFlags.Parachuting)) == 0 && MathF.Abs(other.Vz) < AirborneRiseMs)
            return 0;
        if (other.Vz != 0)
            return other.Vz;
        float since = (float)(_now - track.SeenAt);
        return track.State == TrackState.Visible && since is > 0 and < 0.5f ? (other.Z - track.Height) / since : 0;
    }

    /// <summary>[guess] Up or down faster than this, m/s, somebody is off the ground whatever the body's flags say: nobody takes stairs like that.</summary>
    private const float AirborneRiseMs = 4.5f;

    /// <summary>How much higher than last seen somebody is by now: on up or down as they went, and falling as things fall.</summary>
    private float RisenBy(in Track track, float seconds)
    {
        if (track.Rise == 0 || seconds <= 0)
            return 0;
        return track.Rise * seconds - (track.Falls ? 0.5f * Gravity * seconds * seconds : 0);
    }

    /// <summary>
    /// The bullet's time to somebody, for a gun whose shots can be seen to travel: how far ahead of them to aim, and how
    /// well this player judges it. 0 for a gun that hits at once, or that the game says nothing of.
    /// </summary>
    private float ShotLeadS(Agent a, in EntityRecord me, float distance)
    {
        if (!HeightOn || a.Mode != ControlMode.FootShooter || !_items.TryGetValue(me.HeldItem, out ItemSpec? gun) || gun.Use is not null || gun.ProjectileMS <= 0)
            return 0;
        return distance / gun.ProjectileMS * Math.Clamp(0.75f + 0.15f * a.P.Skill, 0.2f, 1.05f); // [guess] most lead too little
    }

    /// <summary>
    /// A step in a fight with somebody on another floor: nearer only while they can still be looked at without craning.
    /// Right under a ledge a person backs out to where they can see, and moves along it.
    /// </summary>
    private Vector2 NotUnderThem(Agent a, in EntityRecord me, Vector2 position, Vector2 move)
    {
        if (!HeightOn || a.TargetTrack < 0)
            return move;
        ref Track track = ref a.Tracks[a.TargetTrack];
        float rise = MathF.Abs(track.Height - me.Z);
        Vector2 to = track.Position - position;
        float across = to.Length();
        if (rise < HeightT.StoreyM || across < 0.01f || rise < across * MathF.Tan(HeightT.SteepestDeg * MathF.PI / 180f))
            return move;
        to /= across;
        float nearer = Vector2.Dot(move, to);
        if (nearer <= 0)
            return move;
        Vector2 along = move - to * nearer;
        return along - to * MathF.Max(0.5f * nearer, 0.1f);
    }
}
