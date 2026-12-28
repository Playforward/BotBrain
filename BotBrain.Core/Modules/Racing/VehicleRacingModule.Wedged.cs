using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Vehicles that go nowhere (2026-12-27). In a live match two crews sat in vehicles jammed in a corner for 28 and 23 minutes:
/// a fight anywhere within a gun's reach, walls or not, kept its gunner there; a driver shuffling the hull to and fro kept the
/// riders; and when one driver gave up the next took the wheel. Now a crew stays at a parked vehicle only for what its gun can
/// see or what comes close, and one that several drivers have given up at the same place is left alone for a while. A person
/// at the wheel is trusted, and so is a vehicle that has to be brought in. All of it off with <c>driving.leave_the_parked</c>.
/// </summary>
internal sealed partial class VehicleRacingModule
{
    /// <summary>Its own length: nearer than this is the same place, and half as far again is somewhere else.</summary>
    private float LengthOf(VehicleState v) => Ctx.DriveOf(v.Class).LengthM;

    private bool MindsParked(VehicleState v) => DriveT.LeaveTheParked && FootMode && _course is null && v.Class.Spec.Moves && !Flies(v) && !Floats(v);

    /// <summary>Several drivers gave it up where it stands: nobody bothers with it for now.</summary>
    internal bool Wedged(VehicleState v) => _now < v.WedgedUntil && MindsParked(v);

    /// <summary>It has a driver who gets it no further, however the hull shuffles: a person who sits in it would see that.</summary>
    private bool GoingNowhere(VehicleState v) => MindsParked(v) && !HasHumanDriver(v) && CarrySiteOf(v) < 0
        && (Wedged(v) || _now - Math.Max(v.StoodSince, v.NoDriverAt) > DriveT.NowhereS);

    /// <summary>A vehicle that could go and does not: nobody drives it, or nobody gets it anywhere.</summary>
    private bool Parked(VehicleState v) => MindsParked(v) && !HasHumanDriver(v) && CarrySiteOf(v) < 0
        && (!Ctx.HasDriver(v) || GoingNowhere(v));

    /// <summary>How long this gunner sits at a parked vehicle's gun with nothing in sight; a driver on the way buys it a little more, once.</summary>
    private double ParkedQuiet(Agent a, VehicleState v)
    {
        float patience = Math.Clamp((0.5f * a.Mind.Camper + 0.4f * a.Mind.GunLove + 0.25f * (1f - a.Mind.Restless)) * a.Mind.Own("parked_quiet", 0.8f, 1.2f, a.Spawn.Lives), 0f, 1f);
        if (Wedged(v))
            return DriveT.WedgedQuietS + (DriveT.WedgedQuietMostS - DriveT.WedgedQuietS) * patience;
        return DriveT.ParkedQuietS + (DriveT.ParkedQuietMostS - DriveT.ParkedQuietS) * patience + (DriverComing(v) ? 10 : 0);
    }

    /// <summary>Every tick: where it stands and since when. Somewhere else, or with a person at the wheel, what held it is no longer counted.</summary>
    private void NoteStanding(VehicleState v)
    {
        if (!Ctx.HasDriver(v))
            v.NoDriverAt = _now;
        if (!(Vector2.Distance(v.At, v.StoodAt) < LengthOf(v))) // or never looked at yet
        {
            v.StoodAt = v.At;
            v.StoodSince = _now;
        }
        if (v.GiveUps > 0 && (Vector2.Distance(v.At, v.GaveUpAt) > 1.5f * LengthOf(v) || HasHumanDriver(v)))
            Unwedge(v);
    }

    private static void Unwedge(VehicleState v)
    {
        v.GiveUps = 0;
        v.WedgedUntil = double.NegativeInfinity;
    }

    /// <summary>A driver gives it up here. The next one who does so at the same place is the last for a while.</summary>
    private void NoteGivenUp(Agent a, VehicleState v)
    {
        if (!MindsParked(v) || CarrySiteOf(v) >= 0)
            return;
        if (v.GiveUps == 0 || Vector2.Distance(v.At, v.GaveUpAt) > LengthOf(v))
        {
            v.GiveUps = 0;
            v.GaveUpAt = v.At;
        }
        if (++v.GiveUps < DriveT.WedgedAfter)
            return;
        v.WedgedUntil = _now + DriveT.WedgedS + DriveT.WedgedMoreS * a.SimRng.NextFloat();
        Stats.VehiclesWedged++;
    }
}
