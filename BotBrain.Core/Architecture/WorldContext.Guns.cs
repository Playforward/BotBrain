using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>A vehicle class with its seats laid out one by one.</summary>
    internal sealed class VehicleClass(VehicleSpec spec)
    {
        public readonly VehicleSpec Spec = spec;
        public readonly List<string> Role = [];
        public readonly List<ControlMode> Mode = [];
        /// <summary>Index into the spec's guns, -1 none.</summary>
        public readonly List<int> Gun = [];
        /// <summary>Per seat: out of sight and fire inside the vehicle (a passenger's, or a seat the manifest calls shielded).</summary>
        public readonly List<bool> Inside = [];
    }

    /// <summary>One vehicle of the match, as last reported.</summary>
    internal sealed class VehicleState
    {
        public uint Id;
        public int EntityIndex = -1;
        public VehicleClass Class = null!;
        /// <summary>Entity index of whoever is in each seat, -1 for nobody.</summary>
        public int[] Occupant = [];
        public double HurtAt = double.NegativeInfinity, HeavyHurtAt = double.NegativeInfinity, MovingAt = double.NegativeInfinity;
        /// <summary>When a bot last asked for its wheel (VehicleRacingModule.Driving.cs), and the objective (site) its last drive went for, -1 none.</summary>
        public double WheelClaimAt = double.NegativeInfinity;
        public int DriveSite = -1;
        /// <summary>In a race: the point of the quick way round beside it (-1: not on it), and how far left of the road's middle it is (VehicleRacingModule.Racing.cs).</summary>
        public int CourseAt = -1;
        public float CourseSide;
        /// <summary>Whether its gun has work (GunHasWork), as last worked out, and when that is worked out again.</summary>
        public bool HasWork;
        /// <summary>Where it last stood.</summary>
        public Vector2 At;
        public double WorkCheckAt = double.NegativeInfinity;
        /// <summary>Where it has driven, newest last; when somebody last could not get by it, and when moving it out of the way is worth trying again (VehicleRacingModule.Clearing.cs).</summary>
        public readonly List<Vector3> Trail = [];
        public double InTheWayAt = double.NegativeInfinity, ClearAgainAt = double.NegativeInfinity;
        /// <summary>Where it last stood still and since when; when it last had nobody at the wheel; and how often drivers gave it up at one place, where, and until when nobody bothers with it (VehicleRacingModule.Wedged.cs).</summary>
        public Vector2 StoodAt = new(float.NaN);
        public double StoodSince, NoDriverAt = double.NegativeInfinity;
        public int GiveUps;
        public Vector2 GaveUpAt;
        public double WedgedUntil = double.NegativeInfinity;
        /// <summary>Its health when last looked at, and the share of it lost lately (VehicleRacingModule.BailOut.cs).</summary>
        public float HealthWas = float.NaN, LostLately;
        /// <summary>A fixed gun knocked out: it stands, with no health left. Nobody can man it until it has been made whole.</summary>
        public bool GunOut;
    }

    internal readonly Dictionary<int, VehicleClass> VehicleClasses = [];
    internal readonly Dictionary<uint, int> VehicleOf = [];
    internal readonly List<VehicleState> VehicleList = [];

    /// <summary>A player in a passenger seat or a shielded one: inside the vehicle, out of anyone's sight and fire.</summary>
    private bool Riding(int index)
    {
        ref EntityRecord e = ref Entities[index];
        return VehicleOf.TryGetValue(e.Parent, out int k) && e.Seat < VehicleList[k].Class.Inside.Count
            && VehicleList[k].Class.Inside[e.Seat];
    }

    internal Vector3 VehicleAt(VehicleState v) => new(Entities[v.EntityIndex].X, Entities[v.EntityIndex].Y, Entities[v.EntityIndex].Z);

    internal bool VehicleAlive(VehicleState v) => v.EntityIndex >= 0 && (Entities[v.EntityIndex].Flags & EntityFlags.Alive) != 0;

    internal bool HasDriver(VehicleState v)
    {
        for (int s = 0; s < v.Occupant.Length; s++)
            if (v.Occupant[s] >= 0 && v.Class.Role[s] == "driver")
                return true;
        return false;
    }

    internal GunsTuning GunT => Tuning.Individuality.Guns;
}
