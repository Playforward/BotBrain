using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Everybody's own way across the map, and the line that comes before the
/// objective.
/// <para><b>Own ways.</b> A field gives everyone who goes to one place the one
/// shortest way, so a side ran it in single file. A far walk is now searched for
/// the player itself, over ground it likes more or less: a taste for places that
/// is its own (part habit, part this life), ground its teammates have lately
/// taken counted against, places the enemy was lately met avoided by the careful
/// and hardly by the bold. A party shares its taste, so friends go together;
/// someone on their own branches out. The way found is then bent, so nobody
/// walks a ruled line over open ground. The shared field remains for the last
/// stretch, for grid maps and whenever a way is lost.</para>
/// <para><b>The first line.</b> An attacker's objective often lies behind the
/// valuable structures the other side holds (bunkers, air defence), on the way
/// there from its spawns. Most
/// attackers fight round those first, moving from place to place, and go on once
/// enough of them are down, or they are fed up with waiting. A few run past.</para>
/// <para>Draws are keyed hashes, never SimRng. All sizes [guess]. With
/// <c>individuality.routes.enabled</c> off nothing here runs.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>The walk to its objective, its own way: to its way in if it has one, else to the thing itself.</summary>
    private bool OwnWayToSite(Agent a, Vector2 position, float z)
    {
        if (!Nav.RoutesOn || !PlaysSite(a))
            return false;
        ref Site s = ref _sites[a.Objectives.Site];
        if (!s.Reachable)
            return false;
        PickWayInOnce(a, position, z);
        bool hurried = StanceOf(a.Objectives.Site, a.Team) == Stance.Stop || Ctx.Pushing(a);
        float direct = Nav.SiteFlow(a.Objectives.Site, a.Team).DistanceFrom(new Vector3(position, z));
        return float.IsFinite(direct) && (a.Objectives.HasWayIn
            ? Nav.OwnWaySteer(a, position, Flat(a.Objectives.WayIn), a.Objectives.WayIn.Z, direct, hurried, shared: true)
            : Nav.OwnWaySteer(a, position, s.Stand, s.StandZ, direct, hurried, shared: true));
    }

    /// <summary>
    /// How far every side walks from its spawns to each structure valuable enough to come before an objective. A walk
    /// over the whole map for each, so done when the objectives come, one per core, not on some bot's tick.
    /// </summary>
    internal void MeasureLineWalks()
    {
        Nav.FirstLine.Clear();
        Nav.LineWalks = Nav.FirstLineOn
            ? Nav.LineWalksOf(_repairs, [.. _sites.Select(s => s.Flow)], Nav.NavOverlay, Nav.SideFieldSets.Keys.ToDictionary(t => t, t => Nav.BarrierOverlay!.SnapshotFor(t)), new ParallelOptions())
            : [];
    }

    /// <summary>
    /// The valuable structures of the side that holds an objective, in its
    /// area, that stand well out from it on this side's way there: what its
    /// attack meets first. Which way it comes is not known for a side with no
    /// spawn it can walk there from: then any that stand well out.
    /// </summary>
    internal int[] FirstLineOf(int site, int team)
    {
        if (Nav.FirstLine.TryGetValue((site, team), out int[]? known))
            return known;
        FlowField toSite = Nav.SiteFlow(site, team);
        List<Vector3> spawns = Ctx.SpawnFloors().GetValueOrDefault(team) ?? [];
        bool comes = spawns.Any(p => float.IsFinite(NavigationSystem.WalkFrom(toSite, p)));
        Site s = _sites[site];
        List<(int I, float Out)> found = [];
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (r.Home != s.FirstOwner || r.Value < RouteT.LineValue
                || r.Squads is { } mine && s.Squads is { } its && !mine.Intersect(its).Any())
                continue;
            float d = Vector2.Distance(r.Position, s.Position);
            if (d >= Scaled(40f) && (!comes || Nav.OnTheApproach(i, toSite, spawns, team)))
                found.Add((i, d));
        }
        float furthest = found.Count > 0 ? found.Max(f => f.Out) : 0;
        int[] line = [.. found.Where(f => f.Out >= 0.5f * furthest).Select(f => f.I)];
        return Nav.FirstLine[(site, team)] = line;
    }

    /// <summary>Still up and theirs, whether or not there is a place to work on it: it can be fought round all the same.</summary>
    private static bool InPlace(in RepairSiteState r, byte home) => r.Home == home && r.Owner == home && r.Integrity > 0.05f;

    /// <summary>
    /// An attacker at the first line in front of its objective: to a place by
    /// one of the structures still standing, a look about there, on to the
    /// next. The fights, the charges and the rockets are decided above this.
    /// False once the way is open (enough of the line down for this player),
    /// it has had enough, is past it already, or never cared.
    /// </summary>
    private bool AtFirstLine(Agent a, ref EntityRecord me, Vector2 position)
    {
        bool on = Nav.FirstLineOn && !a.Line.Done && StanceOf(a.Objectives.Site, a.Team) == Stance.Take && !Ctx.Pushing(a) && !a.Objectives.Interacting && Nav.HeedsFirstLine(a);
        int[] line = on ? FirstLineOf(a.Objectives.Site, a.Team) : [];
        int up = 0;
        float nearest = float.MaxValue, meanOut = 0;
        ref Site s = ref _sites[a.Objectives.Site];
        foreach (int i in line)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (InPlace(r, (byte)s.FirstOwner))
                up++;
            nearest = MathF.Min(nearest, Vector2.Distance(position, r.Position));
            meanOut += Vector2.Distance(r.Position, s.Position) / line.Length;
        }
        // How much of it has to be down before it goes on: a third for the hasty, most of it for the thorough.
        float need = 0.3f + 0.3f * a.Mind.TeamFocus + 0.2f * a.Mind.OwnUnit("first_line_need");
        if (up == 0 || line.Length - up >= need * line.Length || Vector2.Distance(position, s.Position) < 0.65f * meanOut)
        {
            Nav.LeaveFirstLine(a);
            return false;
        }
        if (nearest < Scaled(70f))
        {
            // Time spent there counts, over all its lives; the stubborn hold on longest.
            a.Line.Spent += Ctx.TickDt;
            if (a.Line.Spent > RouteT.LineMinS + (RouteT.LineMaxS - RouteT.LineMinS) * (0.6f * a.Mind.Stubbornness + 0.4f * a.Mind.OwnUnit("first_line_wait")))
            {
                a.Line.Done = true;
                Stats.FirstLineFedUp++;
                Nav.LeaveFirstLine(a);
                return false;
            }
        }
        bool valid = (uint)a.Line.Site < (uint)_repairs.Length && Array.IndexOf(line, a.Line.Site) >= 0 && InPlace(_repairs[a.Line.Site], (byte)s.FirstOwner);
        if (!valid || _now >= a.Line.Until)
        {
            if (!valid || Ctx.IndivFloat(a) < 0.15f + 0.35f * a.Mind.Restless)
                a.Line.Site = PickLineSite(a, line, (byte)s.FirstOwner, position);
            if (a.Line.Site < 0 || !PickLinePlace(a, position))
            {
                // Nowhere to stand by it: the objective for now.
                Nav.LeaveFirstLine(a);
                a.Line.Until = _now + 5;
                return false;
            }
            if (!a.Line.There)
                Stats.FirstLineStays++;
            a.Line.There = true;
            a.Nav.HasSteer = false;
        }
        if (!a.Line.There)
            return false; // none found a moment ago
        Stats.FirstLineTicks++;
        return AtItsPlace(a, ref me, position, _repairs[a.Line.Site].Position, nearest);
    }

    /// <summary>Walks to the place it picked (<c>LinePlace</c>), stands there a moment and looks about, toward <paramref name="watch"/> when nothing is known.</summary>
    private bool AtItsPlace(Agent a, ref EntityRecord me, Vector2 position, Vector2 watch, float nearest)
    {
        a.Line.SeenAt = _now;
        if (Vector2.DistanceSquared(position, a.Line.Place) > 2.25f)
        {
            if (a.Nav.StuckRun >= 3)
            {
                a.Line.Until = 0;
                a.Nav.StuckRun = 0;
            }
            Travel(a, ref me, position);
            if (nearest < Scaled(30f) && a.Mind.MannerNow != AttackManner.Rush)
                a.Intent.Sprint = false;
            return true;
        }
        // There: a look about, over at the structure and where they come from.
        if (!a.Line.Arrived)
        {
            a.Line.Arrived = true;
            a.Line.Until = _now + IndivRange(a, 2.5f, 9f) * a.Mind.DwellMult;
        }
        a.Nav.StuckReference = position;
        a.Nav.StuckCheckAt = _now + 1;
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = false;
        if (Ctx.BitCrouch != 0 && a.Mind.OwnUnit("line_crouch") > a.Mind.Aggression)
            a.Intent.Crouch = true;
        if (_now >= a.Nav.ScanUntil)
        {
            Vector2 at = watch - position;
            float reach = AgentFlowReach(a);
            float centre = FlowBearing(a.Team, new Vector3(position, me.Z + EyeHeight), 0f, reach, out float yaw, out float strength) && strength > 0.05f
                ? yaw : MathF.Atan2(at.Y, at.X);
            a.Nav.ScanYaw = PickFlowGlance(a, ref me, position, centre, 0f, reach);
            a.Nav.ScanUntil = _now + IndivRange(a, 0.8f, 2.4f) / (0.5f + a.Mind.ScanHabit);
            NewScanPitch(a, position, me.Z, 20f);
        }
        Vector2 drift = Ctx.EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Nav.ScanYaw + drift.X, a.Nav.ScanPitch + drift.Y);
        return true;
    }

    /// <summary>Which structure of the line: near, not already swarmed by its side, to its taste, and where its friends are.</summary>
    private int PickLineSite(Agent a, int[] line, byte home, Vector2 position)
    {
        int best = -1;
        float bestScore = 0;
        foreach (int i in line)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (!InPlace(r, home))
                continue;
            int there = 0, friends = 0;
            foreach (Agent o in _agents)
                if (o != a && o.Alive && o.Team == a.Team && Nav.StaysAtLine(o) && o.Line.Site == i)
                {
                    there++;
                    if (a.Social.Party >= 0 && o.Social.Party == a.Social.Party)
                        friends++;
                }
            float score = a.Mind.Taste("taste_line", 0.5f, r.Id) * LaneWeight(a, r.Squads) * (0.7f + 0.6f * Ctx.IndivFloat(a))
                * (1f + 1.5f * friends) / (1f + 0.25f * there) / (1f + Vector2.Distance(position, r.Position) / Scaled(90f));
            if (score > bestScore)
                (best, bestScore) = (i, score);
        }
        return best;
    }

    /// <summary>A place to fight from by that structure: in close for those who rush, well off for those who hang back, on this side of it or round the side.</summary>
    private bool PickLinePlace(Agent a, Vector2 position)
    {
        ref RepairSiteState r = ref _repairs[a.Line.Site];
        (float low, float high) = a.Mind.MannerNow switch
        {
            AttackManner.Rush => (6f, 18f),
            AttackManner.HangBack => (Scaled(32f), Scaled(60f)),
            _ => (Scaled(14f), Scaled(34f)),
        };
        Vector2 here = position - r.Position;
        return PickPlaceBy(a, position, new Vector3(r.Position, r.Reachable ? r.StandZ : r.Height), r.Height, low, high,
            MathF.Atan2(here.Y, here.X), 0.5f + 0.7f * a.Mind.Sly);
    }

    /// <summary>A free place to stand between two distances of something, about a direction from it, that joins the objective.</summary>
    private bool PickPlaceBy(Agent a, Vector2 position, Vector3 by, float otherZ, float low, float high, float toward, float wide)
    {
        for (int attempt = 0; attempt < 14; attempt++)
        {
            float yaw = toward + (Ctx.IndivFloat(a) + Ctx.IndivFloat(a) - 1f) * 2f * wide;
            Vector2 want = Flat(by) + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * IndivRange(a, low, high);
            float z = (attempt % 3) switch { 0 => by.Z, 1 => Feet(a).Z, _ => otherZ };
            if (!Nav.MapSnapToFloor(new Vector3(want, z), out Vector3 floor) || Vector2.DistanceSquared(Flat(floor), want) > 3f * 3f
                || !Nav.MapStandable(floor, team: a.Team) || InVehicleHull(Flat(floor)) || !float.IsFinite(Nav.SiteFlow(a.Objectives.Site, a.Team).DistanceFrom(floor)))
                continue;
            bool taken = false;
            foreach (Agent o in _agents)
                taken |= o != a && Nav.StaysAtLine(o) && o.Team == a.Team && Vector2.DistanceSquared(o.Line.Place, Flat(floor)) < 4f * 4f;
            if (taken)
                continue;
            a.Line.Place = Flat(floor);
            a.Line.PlaceZ = floor.Z;
            a.Line.Arrived = false;
            // Given up if it takes much longer than the walk.
            a.Line.Until = _now + 10 + Vector2.Distance(position, a.Line.Place) / 2f;
            return true;
        }
        return false;
    }

    // ---- Something to be brought in. ----

    /// <summary>The vehicle a side is bringing to an objective, while there is one and it is not there yet.</summary>
    private bool CarriedFor(int site, byte team, out Vector3 at)
    {
        at = default;
        if ((uint)site >= (uint)_sites.Length || _sites[site].Carry == 0 || !Nav.FirstLineOn || StanceOf(site, team) != Stance.Take)
            return false;
        foreach (VehicleState v in _vehicleList)
            if (v.Id == _sites[site].Carry && v.EntityIndex >= 0) // a wreck too: it is put right where it lies
            {
                at = VehicleAt(v);
                return Vector2.Distance(Flat(at), _sites[site].Position) > _sites[site].Radius + 4f;
            }
        return false;
    }

    /// <summary>
    /// Its objective is where a vehicle is to be brought: it goes with the
    /// vehicle, not to the place it is to arrive at, where a crowd of its side
    /// used to stand and wait, far from the fight the vehicle has to come
    /// through. False when there is none to go with.
    /// </summary>
    private bool GoesWithCarried(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!CarriedFor(a.Objectives.Site, a.Team, out Vector3 at))
        {
            Nav.LeaveFirstLine(a);
            return false;
        }
        ref Site s = ref _sites[a.Objectives.Site];
        if (!a.Line.There || a.Line.Site >= 0 || _now >= a.Line.Until || Vector2.DistanceSquared(a.Line.By, Flat(at)) > Scaled(20f) * Scaled(20f))
        {
            if (_now < a.Line.Until && !a.Line.There)
                return false; // found nowhere a moment ago
            // To either side of it, out of its way; the bold further out.
            Vector2 way = s.Position - Flat(at);
            float side = MathF.Atan2(way.Y, way.X) + (Ctx.IndivFloat(a) < 0.5f ? 1.4f : -1.4f);
            if (!PickPlaceBy(a, position, at, Feet(a).Z, 7f, Scaled(16f + 18f * a.Mind.Aggression), side, 0.35f + 0.25f * a.Mind.Restless))
            {
                Nav.LeaveFirstLine(a);
                a.Line.Until = _now + 5;
                return false;
            }
            if (!a.Line.There || a.Line.Site >= 0)
                Stats.CarriedStays++;
            a.Line.There = true;
            a.Line.Site = -1;
            a.Line.By = Flat(at);
            a.Nav.HasSteer = false;
        }
        Stats.CarriedTicks++;
        return AtItsPlace(a, ref me, position, s.Position, Vector2.Distance(position, Flat(at)));
    }
}
