using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Vehicles and structures fought over (2026-12-01, from playtests: bots should
/// fight over vehicles "the way people did": blow up the other side's
/// vehicles and structures, repair their own). Nothing here names a game:
/// <list type="bullet">
/// <item>An enemy vehicle is a target for a launcher whose item lists
/// <c>"vehicle"</c> in its <c>targets</c>, and for a mounted gun whose
/// weapon does. Bots with such a launcher go after an enemy vehicle their
/// team has seen (<see cref="HuntReason.Vehicle"/>).</item>
/// <item>A damaged vehicle of its own side is repaired with a repair item,
/// as a broken structure is (ShooterModule.Gear.cs, Goal.Repair).</item>
/// <item>A structure (an objective with <c>tool: "repair"</c>) of the other
/// side is a thing to set a charge on: hold <c>interact</c> at it, as at any
/// objective. While a charge runs, the body reports the structure's owner as
/// the side that set it (integrity still 1); its own side pulls the charge
/// by holding <c>interact</c> in turn. Destroyed, it is its own side's again
/// with integrity 0, to repair (ATTACH-PROTOCOL 6.3).</item>
/// <item>A leader's strike may go on the other side's standing structure.</item>
/// </list>
/// Every number is a [guess] unless marked.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>How long a vehicle sighting counts for the team, seconds.</summary>
    private const double VehicleSpotLife = 20;
    /// <summary>The furthest and nearest a launcher is fired at a vehicle, metres: a long shot a person would try with an unguided rocket, and clear of its own blast (a blast is as big in any game).</summary>
    private float RocketVehicleReach => Ctx.ByGun(120f);
    private const float RocketVehicleMin = 12f;
    /// <summary>How far a launcher carrier goes after a vehicle its team has seen, metres.</summary>
    private float VehicleHuntRange => Scaled(240f);
    /// <summary>Within this a person in a gun's arc is shot before an enemy vehicle, metres (35 m halved the guns' kills in the first run).</summary>
    internal float GunPersonFirst => Ctx.ByGun(70f);
    /// <summary>A vehicle below this share of its health is worth a repair kit.</summary>
    private const float VehicleRepairBelow = 0.95f;
    /// <summary>How far a carrier of a repair item goes to its side's damaged vehicle, metres.</summary>
    private float VehicleRepairRange => Scaled(150f);
    /// <summary>How far a bot goes to set a charge on an enemy structure, or to pull one from its own, metres.</summary>
    private float ChargeRange => Scaled(320f);
    private float DefuseRange => Scaled(140f);
    /// <summary>The most of a side going to set a charge on one structure at once, and to pull one.</summary>
    private const int ChargeCrew = 4, DefuseCrew = 4;
    /// <summary>How far from a structure's middle a stalled friendly vehicle counts as held up by it.</summary>
    private float VehicleBlockReach(in RepairSiteState r) => Ctx.Beyond(r.Radius, 24f);
    /// <summary>Distance within which any attacker opportunistically plants on an enemy structure.</summary>
    private float OpportunisticChargeRange => Scaled(32f);
    /// <summary>[guess] Someone fighting at a structure of the line before its objective (NavigationSystem.Routes.cs) goes for it from this far.</summary>
    private float LineChargeReach => Scaled(60f);
    /// <summary>The share of a leader's strike thinks that consider the other side's structure (more for a good striker).</summary>
    private const float StructureStrikeShare = 0.2f;
    /// <summary>How long it holds interact at a structure with nothing happening before it gives up, seconds.</summary>
    private const float ChargeGiveUpS = 12f;
    /// <summary>Not at the structure yet and within this far of one spot for this long: it cannot get there, and leaves it a while [guess].</summary>
    private const float ChargeStandM = 4f, ChargeStandS = 20f;

    /// <summary>Per vehicle (index into the world's vehicles), when each team last saw it, and where.</summary>
    private double[][] _vehicleSpotted = [];
    private Vector3[] _vehicleSpottedAt = [];
    private double _nextVehicleSpotAt;
    /// <summary>The most sight lines tried per vehicle and side in one look (the cost cap; each look starts at another agent, so it is not always the same few who look).</summary>
    private const int SpotTries = 8;

    /// <summary>Where a shot or a rocket at a vehicle goes: the middle of its hull.</summary>
    internal Vector3 VehicleAimPoint(VehicleState v) => VehicleAt(v) + new Vector3(0, 0, 1.2f);

    /// <summary>Its half-length, for standing beside it and seeing round its bulk.</summary>
    private static float HullHalf(VehicleState v) => v.Class.Spec.Drive is { } d ? 0.5f * d.LengthM : MathF.Max(1.5f, v.Class.Spec.ReachM * 0.6f);

    /// <summary>
    /// Every 0.75 s: which team's bots can see which enemy vehicle (in
    /// range and in the open). A teammate's sighting is the team's: people
    /// call out vehicles, and a vehicle is easy to make out.
    /// </summary>
    internal void SpotVehicles()
    {
        if (_vehicleList.Count == 0 || _now < _nextVehicleSpotAt)
            return;
        _nextVehicleSpotAt = _now + 0.75;
        if (_vehicleSpotted.Length < _vehicleList.Count)
        {
            int old = _vehicleSpotted.Length;
            Array.Resize(ref _vehicleSpotted, _vehicleList.Count);
            Array.Resize(ref _vehicleSpottedAt, _vehicleList.Count);
            for (int i = old; i < _vehicleSpotted.Length; i++)
            {
                _vehicleSpotted[i] = new double[256];
                Array.Fill(_vehicleSpotted[i], double.NegativeInfinity);
            }
        }
        Span<byte> tries = stackalloc byte[256];
        for (int k = 0; k < _vehicleList.Count; k++)
        {
            VehicleState v = _vehicleList[k];
            if (!Ctx.VehicleAlive(v))
                continue;
            Vector3 aim = VehicleAimPoint(v);
            byte team = _entities[v.EntityIndex].Team;
            tries.Clear();
            int start = _agents.Count == 0 ? 0 : (int)(_tick % (uint)_agents.Count);
            for (int n = 0; n < _agents.Count; n++)
            {
                Agent a = _agents[(start + n) % _agents.Count];
                if (!a.Alive || a.EntityIndex < 0 || !Ctx.HostileTo(a.Team, team) || _now - _vehicleSpotted[k][a.Team] < 0.6
                    || tries[a.Team] >= SpotTries)
                    continue;
                Vector3 eye = Feet(a) + new Vector3(0, 0, EyeHeight);
                if (Vector3.DistanceSquared(eye, aim) > Senses.VehicleSpotRange * Senses.VehicleSpotRange)
                    continue;
                tries[a.Team]++;
                if (!Nav.MapLineOfSight(eye, aim))
                    continue;
                _vehicleSpotted[k][a.Team] = _now;
                _vehicleSpottedAt[k] = aim;
                NoteVehicleTrail(a.Team, v.EntityIndex); // where enemy vehicles drive (ShooterModule.Gear.Throw.cs)
            }
        }
    }

    // ---- Launchers at vehicles ----

    /// <summary>Whether a carried item is a launcher meant for vehicles (its targets list "vehicle").</summary>
    private static bool AntiVehicle(ItemSpec spec) => spec.Targets is { } t && t.Contains("vehicle");

    /// <summary>The first launcher for vehicles it carries with a round left, -1 none.</summary>
    private static int VehicleLauncher(GearState g)
    {
        for (int i = 0; i < g.Carried.Count; i++)
        {
            CarriedGear c = g.Carried[i];
            if (c.Item.Use == GearUse.AimFire && (c.Item.Effects & ~g.Without & GearEffect.Blast) != 0 && c.Left != 0 && AntiVehicle(c.Item.Spec))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// The enemy vehicle to fire this launcher at, if one is in reach and in
    /// sight with no teammate by it: the most hurt first (finish it off), then
    /// the nearest. Its score beats any person's: a rocket is what a vehicle
    /// is for, and people saved them for vehicles.
    /// </summary>
    private bool VehicleRocketTarget(Agent a, ItemSpec spec, Vector2 position, out uint entity, out Vector3 at, out float score)
    {
        entity = 0;
        at = default;
        score = 0;
        float blast = MathF.Max(spec.BlastM, 1f);
        float min = MathF.Max(RocketVehicleMin, 2.5f * blast);
        foreach (VehicleState v in _vehicleList)
        {
            if (!Ctx.VehicleAlive(v) || !Ctx.HostileTo(a.Team, _entities[v.EntityIndex].Team))
                continue;
            Vector3 aim = VehicleAimPoint(v);
            float d = Vector2.Distance(position, Flat(aim));
            if (d < min || d > RocketVehicleReach || !Senses.SeesVehicle(a, v, RocketVehicleReach + 5f))
                continue;
            if (TeammateNear(a, Flat(aim), blast + HullHalf(v) + 2f))
                continue;
            if (FriendsInTheWay(a, spec, position, aim))
            {
                Stats.RocketsWithheld++;
                continue;
            }
            if (WallInTheWay(ref _entities[a.EntityIndex], aim, blast))
            {
                Stats.RocketsBlockedByWall++;
                continue;
            }
            float health = Ctx.VehicleHealth(v);
            float s = 2.2f + (float.IsNaN(health) ? 0 : 0.8f * (1f - health)) + (Ctx.HasDriver(v) ? 0.3f : 0f) - 0.004f * d;
            if (s > score)
            {
                score = s;
                entity = v.Id;
                at = aim;
            }
        }
        return score > 0;
    }

    /// <summary>The chance a launcher carrier, seeing an enemy vehicle in reach, brings the launcher up this look: high, by habit.</summary>
    private static float VehicleRocketChance(Agent a, GearState g) =>
        Math.Clamp(0.5f + 0.35f * g.Habits.Thrower + (a.Mind.Archetype is PlayArchetype.Menace or PlayArchetype.Gearhead or PlayArchetype.Breacher ? 0.1f : 0f) + 0.15f * (a.Mind.Aggression - 0.55f), 0.3f, 0.95f);

    /// <summary>A raised launcher's aim on a vehicle follows the vehicle. False when the entity is no vehicle (a person's track is followed elsewhere).</summary>
    private bool FollowRocketVehicle(GearState g)
    {
        if (!Ctx.VehicleOf.TryGetValue(g.RocketEntity, out int k))
            return false;
        VehicleState v = _vehicleList[k];
        if (v.EntityIndex >= 0 && Ctx.VehicleAlive(v))
            g.RocketAt = VehicleAimPoint(v);
        else
            g.RocketUntil = Math.Min(g.RocketUntil, _now); // gone: put it away
        return true;
    }

    // ---- Going after a vehicle with a launcher ----

    /// <summary>
    /// A launcher carrier with a round left and no fight on goes after an
    /// enemy vehicle its team has seen lately, to a point short of it in
    /// launcher reach: a hunt (Decide weighs it against the rest). The
    /// keenest are the throwers and the bold; the nearer and the more hurt
    /// the vehicle, the likelier.
    /// </summary>
    private void ConsiderVehicleHunt(Agent a, Vector2 position)
    {
        if (_vehicleList.Count == 0 || _now < a.Hunting.NextVehicleAt || a.Gear is not { Forgot: false } g || a.Hunting.Reason is HuntReason.Vehicle or HuntReason.Avenge)
            return;
        a.Hunting.NextVehicleAt = _now + a.SimRng.Range(2f, 4f);
        if (VehicleLauncher(g) < 0)
            return;
        int best = -1;
        float bestScore = 0;
        for (int k = 0; k < _vehicleList.Count && k < _vehicleSpotted.Length; k++)
        {
            VehicleState v = _vehicleList[k];
            if (!Ctx.VehicleAlive(v) || !Ctx.HostileTo(a.Team, _entities[v.EntityIndex].Team) || _now - _vehicleSpotted[k][a.Team] > VehicleSpotLife)
                continue;
            float d = Vector2.Distance(position, PositionOf(v.EntityIndex));
            if (d > VehicleHuntRange || d < RocketVehicleMin)
                continue;
            float health = Ctx.VehicleHealth(v);
            float s = (1f - d / (VehicleHuntRange * 1.2f)) * (1f + (float.IsNaN(health) ? 0 : 0.6f * (1f - health)));
            if (s > bestScore)
            {
                bestScore = s;
                best = k;
            }
        }
        if (best < 0)
            return;
        float keen = 0.35f + 0.45f * g.Habits.Thrower + 0.25f * (a.Mind.Aggression - 0.55f) + (a.Mind.Archetype is PlayArchetype.Menace or PlayArchetype.Gearhead or PlayArchetype.Breacher ? 0.1f : 0f);
        if (a.SimRng.NextFloat() >= keen * bestScore)
            return;
        VehicleState target = _vehicleList[best];
        Vector3 at = VehicleAt(target);
        Vector2 from = Flat(at);
        Vector2 toMe = position - from;
        float dist = toMe.Length();
        // Stop in reach, short of it: far enough off its own blast and the gun's close sweep.
        float stand = Math.Clamp(a.SimRng.Range(35f, 75f), RocketVehicleMin + 5f, RocketVehicleReach - 20f);
        Vector2 point = dist > stand ? from + toMe / dist * stand : position;
        StartHunt(a, HuntReason.Vehicle, point, at.Z, a.SimRng.Range(35f, 60f));
        if (a.Hunting.Reason == HuntReason.Vehicle)
            a.Hunting.Vehicle = target.Id;
    }

    /// <summary>How much it wants to carry on after a vehicle: none once the vehicle is gone or the launcher is empty (the hunt ends).</summary>
    private float VehicleHuntWant(Agent a)
    {
        if (!Ctx.VehicleOf.TryGetValue(a.Hunting.Vehicle, out int k) || !Ctx.VehicleAlive(_vehicleList[k]) || a.Gear is not { } g || VehicleLauncher(g) < 0)
        {
            a.Hunting.Reason = HuntReason.None;
            a.Hunting.Vehicle = 0;
            return 0;
        }
        // A vehicle is worth more than a sound: above the gunfire hunt, below a visible enemy.
        return 0.75f + 0.4f * (a.Gear?.Habits.Thrower ?? 0) + 0.2f * a.Mind.Rush;
    }

    // ---- Mounted guns at vehicles ----

    /// <summary>Whether the gun's weapon is meant for vehicles too (its item's targets list "vehicle").</summary>
    internal bool GunHurtsVehicles(GunSpec? gun) =>
        gun is { Items.Count: > 0 } && Vehicles.GunItems.TryGetValue(gun.Items[0], out ItemSpec? item) && AntiVehicle(item);

    /// <summary>The enemy vehicle in the gun's arc, reach and sight to lay it on (the nearest), -1 none.</summary>
    internal int GunVehicleTarget(Agent a, GunSpec gun, float reach, Vector2 position)
    {
        int best = -1;
        float nearest = float.MaxValue;
        for (int k = 0; k < _vehicleList.Count; k++)
        {
            VehicleState v = _vehicleList[k];
            if (k == a.Vehicle.VehicleIndex || !Ctx.VehicleAlive(v) || !Ctx.HostileTo(a.Team, _entities[v.EntityIndex].Team))
                continue;
            Vector3 aim = VehicleAimPoint(v);
            float d = Vector2.Distance(position, Flat(aim));
            if (d > reach || d >= nearest || !Vehicles.InArc(a, gun, aim, 0.05f))
                continue;
            ref EntityRecord me = ref _entities[a.EntityIndex];
            if (!Nav.MapLineOfSight(new Vector3(me.X, me.Y, me.Z + EyeHeight), aim))
                continue;
            nearest = d;
            best = k;
        }
        return best;
    }

    /// <summary>
    /// The gun laid on an enemy vehicle: the aim through the gun's own hands
    /// onto the middle of the hull, a held error that shrinks as it fires
    /// (the person walks the rounds in), the trigger when the aim is on the
    /// hull. Heat is the seated skill's (VehicleRacingModule.Guns.cs).
    /// </summary>
    internal void GunAtVehicle(Agent a, ref EntityRecord me, Vector2 position, float dt)
    {
        if ((uint)a.Vehicle.GunVehicle >= (uint)_vehicleList.Count || _vehicleList[a.Vehicle.GunVehicle] is not { } v || !Ctx.VehicleAlive(v))
        {
            a.Vehicle.GunVehicle = -1;
            SetGoal(a, Goal.Gun);
            return;
        }
        Stats.GunVehicleSeconds += dt;
        Vector3 aim = VehicleAimPoint(v);
        Vector3 eye = new(me.X, me.Y, me.Z + EyeHeight);
        Vector3 d = aim - eye;
        float range = MathF.Max(1f, d.Length());
        // The error a person starts with and walks in: wider for the unsteady, smaller as the gun keeps firing [guess].
        float settle = (float)Math.Clamp((_now - a.Vehicle.GunNearAt) / 3.0, 0, 1);
        float wander = (0.6f + 2.5f * a.Hands.AimNoise) * (0.4f + 0.6f * settle);
        float t = (float)_now * (0.7f + 0.3f * a.Hands.AimNoise);
        Vector3 off = new(MathF.Sin(t * 1.3f + a.Slot), MathF.Cos(t * 0.9f + 2 * a.Slot), 0.5f * MathF.Sin(t * 1.7f));
        a.Intent.HasLook = true;
        a.Intent.LookPoint = aim + off * wander;
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        float yawError = MathF.Abs(WrapAngle(MathF.Atan2(d.Y, d.X) - me.Yaw));
        float pitchError = MathF.Abs(MathF.Atan2(d.Z, MathF.Sqrt(d.X * d.X + d.Y * d.Y)) - me.Pitch);
        // On the hull: inside its half-width and half-height as seen from here.
        bool on = yawError < MathF.Atan2(1.5f, range) + 0.01f && pitchError < MathF.Atan2(1.1f, range) + 0.01f;
        if (on)
            a.Vehicle.GunNearAt = Math.Max(a.Vehicle.GunNearAt, _now - 0.05);
        else if (_now - a.Vehicle.GunNearAt > 0.5)
            a.Vehicle.GunNearAt = _now; // the walk-in starts again when the aim comes off
        a.Intent.Fire = on;
        a.Vehicle.GunBusyAt = _now;
        if (on)
            Stats.GunVehicleFireSeconds += dt;
    }

    // ---- Repairing a vehicle ----

    /// <summary>
    /// Whether to repair a damaged vehicle of its own side, and which, scored
    /// as a structure's repair is (ShooterModule.Gear.cs RepairScore): an engineer at
    /// heart goes further; nobody starts the instant it is hit (a few seconds
    /// to notice); not one that is moving. Returns the vehicle as a repair
    /// site (<see cref="WorldContext.VehicleSiteBase"/> + its index).
    /// </summary>
    private float VehicleRepairScore(Agent a, GearState g, Vector2 position, out int site)
    {
        site = -1;
        float notice = a.Mind.Own("repair_notice", 3f, 15f) * (1.3f - 0.6f * g.Habits.Engineer) * 0.5f;
        float best = 0;
        for (int k = 0; k < _vehicleList.Count; k++)
        {
            VehicleState v = _vehicleList[k];
            float calloutFactor = Callouts.GetRepairCalloutFactor(a, VehicleSiteBase + k, out bool calloutBypass);
            if (!Ctx.VehicleAlive(v) || _entities[v.EntityIndex].Team != a.Team
                || (!calloutBypass && _now - v.HurtAt < notice && _now - v.HurtAt >= 0 && a.Objectives.RepairSite != VehicleSiteBase + k))
                continue;
            float health = Ctx.VehicleHealth(v);
            bool job = a.Goal == Goal.Repair && a.Objectives.RepairSite == VehicleSiteBase + k;
            if (float.IsNaN(health) || health >= (job ? 0.999f : VehicleRepairBelow) || (!calloutBypass && _now - v.MovingAt < 2) || k == a.Vehicle.VehicleIndex
                || a.Work.NoRouteSite == VehicleSiteBase + k && _now < a.Work.NoRouteUntil || RepairNoRoute(a, VehicleSiteBase + k))
                continue;
            float d = Vector2.Distance(position, PositionOf(v.EntityIndex));
            if (d > VehicleRepairRange)
                continue;
            float score = (0.6f + 0.8f * g.Habits.Engineer) * (1.15f - 0.5f * health) * (1f - MathF.Pow(d / (VehicleRepairRange * 1.1f), 1.5f)) * g.Kit.Support * calloutFactor;
            if (Dangerous(a, PositionOf(v.EntityIndex)))
                score *= g.Habits.UnderFire;
            if (a.Objectives.RepairSite == VehicleSiteBase + k && _now - a.Work.JobAt < _tuning.Gear.JobMemoryS)
                score *= 1.8f;
            if (a.Goal == Goal.Repair && a.Objectives.RepairSite == VehicleSiteBase + k && _now - a.Work.RepairWorkAt < 1)
                score *= 3f;
            if (score > best)
            {
                best = score;
                site = VehicleSiteBase + k;
            }
        }
        return best;
    }

    /// <summary>[guess] Clearance (m) a repair stand keeps off a vehicle's hull.</summary>
    private const float RepairHullClear = 0.9f;
    /// <summary>[guess] How far below a vehicle's own height (its origin) a moving vehicle's repair stand may be; a fixed one's goes down to <see cref="FixedGunBelow"/> (a bunker's origin stands about 4 m above its floor).</summary>
    internal const float RepairStandBelow = 3f;

    /// <summary>
    /// Where to stand to repair a vehicle: outside its hull (its length and width where the game
    /// gives them, turned with it), within its reach, on floor that joins the map, the side nearest
    /// the bot first. Worked out once per vehicle and kept while the vehicle stays put (2026-12-21):
    /// the old stand was 2.15 m from the centre toward the bot, which is inside a 6 m hull seen
    /// from the front and inside a bunker, and it moved with every step the bot took, so the route
    /// was searched again at every steering refresh. False when no such spot exists.
    /// </summary>
    private bool VehicleStand(Agent a, VehicleState v, Vector2 position, out Vector2 stand, out float z)
    {
        Vector3 at = VehicleAt(v);
        Vector2 from = Flat(at);
        if (a.Work.RepairStandFor == v.Id && Vector2.DistanceSquared(a.Work.RepairStandFrom, from) < 1f)
        {
            stand = a.Work.RepairStand;
            z = a.Work.RepairStandZ;
            return a.Work.RepairStandOk;
        }
        float reach = MathF.Max(2.5f, v.Class.Spec.ReachM);
        DriveSpec? drive = v.Class.Spec.Drive;
        float halfLength = 0.5f * (drive?.LengthM ?? 0f), halfWidth = 0.5f * (drive?.WidthM ?? 2.5f);
        if (drive is null)
            halfLength = halfWidth = MathF.Max(halfWidth, 0.5f * reach - RepairHullClear); // a fixed one's size is not given: half its reach [guess]
        float yaw = v.EntityIndex >= 0 ? _entities[v.EntityIndex].Yaw : 0f;
        Vector2 axis = new(MathF.Cos(yaw), MathF.Sin(yaw)), across = new(-axis.Y, axis.X);
        Vector2 toBot = position - from;
        float start = toBot.LengthSquared() > 0.01f ? MathF.Atan2(toBot.Y, toBot.X) : 0f;
        float below = v.Class.Spec.Moves ? RepairStandBelow : FixedGunBelow;
        bool found = false;
        stand = from;
        z = at.Z;
        // Bearings out from the bot's side, alternating left and right of it.
        for (int i = 0; i < 16 && !found; i++)
        {
            float bearing = start + (i % 2 == 0 ? 1 : -1) * ((i + 1) / 2) * (MathF.Tau / 16);
            Vector2 dir = new(MathF.Cos(bearing), MathF.Sin(bearing));
            // Where the ray leaves the hull's box, then the clearance.
            float ax = MathF.Abs(Vector2.Dot(dir, axis)), ac = MathF.Abs(Vector2.Dot(dir, across));
            float exit = MathF.Min(ax > 1e-3f ? halfLength / ax : float.MaxValue, ac > 1e-3f ? halfWidth / ac : float.MaxValue);
            float dist = MathF.Min(exit + RepairHullClear, reach * 0.9f);
            for (float down = 0f; down <= below && !found; down += 1.5f)
            {
                if (!Nav.MapSnapToFloor(new Vector3(from + dir * dist, at.Z - down), out Vector3 floor)
                    || Vector2.Distance(Flat(floor), from) > reach * 0.95f || floor.Z > at.Z + 1.5f || !Connected(floor))
                    continue;
                stand = Flat(floor);
                z = floor.Z;
                found = true;
            }
        }
        a.Work.RepairStandFor = v.Id;
        a.Work.RepairStandFrom = from;
        a.Work.RepairStand = stand;
        a.Work.RepairStandZ = z;
        a.Work.RepairStandOk = found;
        return found;
    }

    private bool VehicleRepairSteer(Agent a, Vector2 position)
    {
        int k = a.Objectives.RepairSite - VehicleSiteBase;
        if ((uint)k >= (uint)_vehicleList.Count || !Ctx.VehicleAlive(_vehicleList[k]))
            return false;
        if (VehicleStand(a, _vehicleList[k], position, out Vector2 stand, out float z) && RouteTo(a, position, stand, z))
            return true;
        NoteRepairNoRoute(a, a.Objectives.RepairSite);
        return false;
    }

    /// <summary>The repair skill on a vehicle: to its side, then the repair item held on it until it is whole, moves off or is gone.</summary>
    private void VehicleRepairSkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        int k = a.Objectives.RepairSite - VehicleSiteBase;
        if ((uint)k >= (uint)_vehicleList.Count || _vehicleList[k] is not { } v || !Ctx.VehicleAlive(v)
            || _entities[v.EntityIndex].Team != a.Team || Ctx.VehicleHealth(v) is var h && (float.IsNaN(h) || h >= 0.999f) || _now - v.MovingAt < 1)
        {
            SetGoal(a, Goal.None);
            a.Objectives.RepairSite = -1;
            a.NeedsDecision = true;
            return;
        }
        Vector3 at = VehicleAt(v);
        float reach = MathF.Max(2.5f, v.Class.Spec.ReachM);
        float d = Vector2.Distance(position, Flat(at));
        if (d > reach)
        {
            Travel(a, ref me, position);
            if (d < 12f) // the last few steps to a vehicle, which is bigger than what LastStepsM is for
            {
                a.Intent.HasLook = true;
                a.Intent.LookPoint = at + new Vector3(0, 0, 1f);
                a.Intent.Sprint = false;
            }
            return;
        }
        if (RepairStalled(a, a.Objectives.RepairSite, h))
            return;
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = false;
        a.Intent.Fire = false;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = at + new Vector3(0, 0, 1f);
        a.Intent.UseItem = true;
        a.Work.RepairWorkAt = _now;
        a.Nav.StuckReference = position;
        a.Nav.StuckCheckAt = _now + 1;
        Stats.VehicleRepairTicks++;
        Callouts.MarkCalloutAnswered(a, v.Id, CalloutKind.NeedRepair);
        if (_now - a.Social.LastRepairBondAt >= RepairBondCooldown)
        {
            a.Social.LastRepairBondAt = _now;
            foreach (int occ in v.Occupant)
            {
                if (occ < 0 || occ == a.EntityIndex)
                    continue;
                ref EntityRecord mate = ref _entities[occ];
                if ((mate.Flags & EntityFlags.Alive) == 0 || mate.Team != a.Team)
                    continue;
                Mind.Relate(a, mate.Id, RepairBondFriend, 0, 0, default, 0);
                if (_agentOfEntity[occ] >= 0)
                {
                    Agent occupant = _agents[_agentOfEntity[occ]];
                    Mind.Relate(occupant, a.EntityId, RepairBondFriend, 0, 0, default, 0);
                    Callouts.ScheduleThanks(occupant, a.EntityId);
                }
            }
        }
    }

    // ---- Charges on structures ----

    /// <summary>A structure is armed: a charge set by the other side is running on it (its owner is not its own side, and it stands whole).</summary>
    private static bool Armed(in RepairSiteState r) => r.Owner != r.Home && r.Integrity >= 1f;

    /// <summary>How many of its side besides it are at a charge on each structure (to set one, to pull one off): one look at everybody, for all of them.</summary>
    private void ChargeCrews(Agent a, Span<int> setting, Span<int> pulling)
    {
        setting.Clear();
        pulling.Clear();
        foreach (Agent o in _agents)
            if (o.Goal == Goal.Charge && o != a && o.Alive && o.Team == a.Team && (uint)o.Objectives.ChargeSite < (uint)setting.Length)
                (o.Objectives.ChargeDefuse ? pulling : setting)[o.Objectives.ChargeSite]++;
    }

    private int ChargeCrewOn(Agent a, int site, bool defuse)
    {
        int n = 0;
        foreach (Agent o in _agents)
            if (o != a && o.Alive && o.Team == a.Team && o.Goal == Goal.Charge && o.Objectives.ChargeSite == site && o.Objectives.ChargeDefuse == defuse)
                n++;
        return n;
    }

    /// <summary>True when an alive friendly ground vehicle sits stopped near <paramref name="at"/>.</summary>
    private bool FriendlyVehicleBlockedNear(byte team, Vector2 at, float radius)
    {
        float r2 = radius * radius;
        foreach (VehicleState v in _vehicleList)
        {
            if (!Ctx.VehicleAlive(v) || !v.Class.Spec.Moves || _entities[v.EntityIndex].Team != team)
                continue;
            if (_now - v.MovingAt > 2 && Vector2.DistanceSquared(Flat(VehicleAt(v)), at) <= r2)
                return true;
        }
        return false;
    }

    /// <summary>Returns the nearest reachable standing hostile structure within <paramref name="radius"/> of <paramref name="at"/>, or -1.</summary>
    internal int BlockingEnemyStructure(byte team, Vector2 at, float radius)
    {
        int best = -1;
        float bestD2 = radius * radius;
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (!r.Reachable || r.Home == NoTeam || !Ctx.HostileTo(team, (byte)r.Home) || r.Owner != r.Home || r.Integrity < 1f)
                continue;
            float d2 = Vector2.DistanceSquared(at, r.Position);
            if (d2 <= bestD2)
            {
                bestD2 = d2;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// Whether to go and set a charge on an enemy structure, or pull one off
    /// its own, and which. Pulling a charge off its own is anyone's business
    /// nearby, and urgent. Setting one is done by saboteurs/scouts, anyone whose
    /// leader marked the structure, or any attacker close to a standing structure
    /// or clearing a structure blocking a friendly vehicle.
    /// </summary>
    internal float ChargeScore(Agent a, Vector2 position, out int site, out bool defuse)
    {
        site = -1;
        defuse = false;
        if (_repairs.Length == 0)
            return 0;
        float best = 0;
        float engineer = a.Gear?.Habits.Engineer ?? 0.3f;
        bool saboteurs = IsScout(a) || a.Plan.Kind == PlanKind.Wreck;
        int marked = MarkedStructureFor(a);
        float chargeReach = ChargeRange * (saboteurs ? ScoutReach : 1f);
        Span<int> setting = stackalloc int[Math.Min(_repairs.Length, 256)], pulling = stackalloc int[setting.Length];
        ChargeCrews(a, setting, pulling);
        bool strict = _tuning.Objectives.GatesOnlyInTheWay, openNear = strict && OpenSiteNear(a, position);
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (!r.Reachable || i == a.Work.NoRouteSite && _now < a.Work.NoRouteUntil)
                continue;
            float d = Vector2.Distance(position, r.Stand);
            bool current = a.Goal == Goal.Charge && a.Objectives.ChargeSite == i;
            if (r.Home == a.Team && Armed(r))
            {
                float defuseReach = DefuseRange * (saboteurs ? ScoutReach : 1f);
                if (d > defuseReach && i != marked || !current && (i < pulling.Length ? pulling[i] : ChargeCrewOn(a, i, true)) >= DefuseCrew)
                    continue;
                float s = (1.1f + 0.4f * a.Mind.Nerve) * MathF.Max(0.15f, 1f - MathF.Pow(d / (defuseReach * 1.1f), 1.3f)) * ValueWeight(r.Value);
                if (i == marked)
                    s *= MarkedBoost;
                // Its own structure, the one it holds: it is there to stop exactly this (ShooterModule.Front.cs).
                if (i == a.Objectives.HoldSite)
                    s *= _tuning.Objectives.HolderDefuse;
                if (current && a.Objectives.ChargeDefuse)
                    s *= 1.6f;
                s *= a.Mind.GrindChargeMult(defuse: true); // grinding defuses (MindSystem.Challenges.cs)
                if (s > best)
                {
                    best = s;
                    site = i;
                    defuse = true;
                }
            }
            else if (r.Home != NoTeam && Ctx.HostileTo(a.Team, (byte)r.Home) && r.Owner == r.Home && r.Integrity >= 1f)
            {
                bool isBarrier = Nav.IsBarrierObjective(r.Id);
                bool vehicleBlocked = d <= Scaled(55f) && FriendlyVehicleBlockedNear(a.Team, r.Position, VehicleBlockReach(r));
                // Owner, 2026-12-21: "some people will seek out those objectives themselves while others
                // will join in when tagged". The seekers are the scouts; the rest go when their leader's mark
                // is heeded, or for one in their way. A barrier counts only when it stands between the bot and
                // the objective it plays: live 2026-12-20, every gate within 45 m drew bots off the
                // push (30% of the attacking side's time in Charge, 70% of it 6-30 m short of a gate).
                bool barrierInWay = isBarrier && d <= Scaled(45f) && InWayToSite(a, position, r.Position) && (!strict || ShutsTheWay(a, r.Position, d));
                // A structure the other side rebuilt after it was down is to be taken care of again (owner,
                // 2026-12-21: "unless the enemies managed to repair a bunker then that should be taken care of").
                bool rebuilt = !double.IsNaN(r.BrokeAt);
                // But a gate put up again is only a gate (2026-12-27: a quarter of the attackers' time went on them, mostly from 70 m
                // off), and with an objective to take close by, the bunker the enemy mended waits until one passes it.
                bool calls = rebuilt && (!strict || !isBarrier || saboteurs || i == marked || barrierInWay || vehicleBlocked);
                float callsFrom = openNear && !saboteurs ? 0.5f * RebuiltChargeReach : RebuiltChargeReach;
                bool chance = _sites.Length > 0 && d <= OpportunisticChargeRange && !(strict && isBarrier && openNear && (a.Goal == Goal.Objective || Ctx.Pushing(a)));
                bool eligible = saboteurs || current || i == marked || (Nav.StaysAtLine(a) && a.Line.Site == i && d <= LineChargeReach) || chance || barrierInWay || vehicleBlocked
                    || (calls && d <= callsFrom);
                if (!eligible || (d > chargeReach && i != marked && !current) || (!current && (i < setting.Length ? setting[i] : ChargeCrewOn(a, i, false)) >= ChargeCrew))
                    continue;
                // What it is worth to them, proximity/blocked-vehicle urgency, and whether it is where the fight is.
                float s = (0.75f + 0.5f * engineer + 0.2f * a.Mind.Savvy) * MathF.Max(0.15f, 1f - MathF.Pow(d / (chargeReach * 1.1f), 1.5f))
                    * ValueWeight(r.Value) * FrontWeight(a.Team, i) * LaneWeight(a, r.Squads)
                    * (a.Mind.Archetype == PlayArchetype.Flanker ? 1.55f : a.Mind.Archetype == PlayArchetype.Breacher ? 1.35f : 1f);
                if (isBarrier)
                    s *= 1.35f;
                if (calls && (!openNear || isBarrier))
                    s *= RebuiltChargeBoost;
                if (d < Scaled(25f))
                    s *= 1.45f;
                if (Vehicles.IdlePost(r)) // blowing up what guards nothing (VehicleRacingModule.Guns.cs)
                    s *= Vehicles.IdlePostWork(a, PlanKind.Wreck);
                s *= PlanChargeMult(a) * a.Mind.GrindChargeMult(defuse: false); // grinding plants or structures (MindSystem.Challenges.cs)
                if (vehicleBlocked)
                    s *= 2.2f;
                if (i == marked)
                    s *= MarkedBoost;
                if (current && !a.Objectives.ChargeDefuse)
                    s *= !double.IsNaN(a.Objectives.ChargeWorkSince) ? 3f : 1.8f;
                if (s > best)
                {
                    best = s;
                    site = i;
                    defuse = false;
                }
            }
        }
        return best;
    }

    /// <summary>[guess] How far a rebuilt enemy structure draws anyone (not only scouts or the tagged), and how much more it is worth.</summary>
    private const float RebuiltChargeBoost = 1.4f;
    private float RebuiltChargeReach => Scaled(120f);

    /// <summary>An attacker with an objective to take that is open to its side and no further off than a structure put up again would draw it from.</summary>
    private bool OpenSiteNear(Agent a, Vector2 position) => PlaysSite(a) && a.Objectives.Role == Role.Attacker
        && StanceOf(a.Objectives.Site, a.Team) == Stance.Take && Vector2.Distance(position, _sites[a.Objectives.Site].Stand) <= RebuiltChargeReach;

    /// <summary>Whether a shut gate really costs the bot a detour: its walk to its objective goes round every shut one, so it says how far that is.</summary>
    private bool ShutsTheWay(Agent a, Vector2 gate, float toGate)
    {
        float detour = _tuning.Objectives.GateDetourM;
        if (detour <= 0 || _map.Nav is null)
            return true;
        float through = toGate + Vector2.Distance(gate, _sites[a.Objectives.Site].Stand);
        return Nav.SiteFlow(a.Objectives.Site, a.Team).DistanceFrom(Feet(a)) > 1.25f * through + detour;
    }

    /// <summary>
    /// Whether a point lies roughly on the way from the bot to the objective it
    /// plays: going by it adds little to the straight walk [guess: a quarter
    /// plus 10 m]. A bot with no objective to play has no way to block.
    /// </summary>
    private bool InWayToSite(Agent a, Vector2 position, Vector2 point)
    {
        if (!PlaysSite(a))
            return false;
        return OnTheWay(position, point, _sites[a.Objectives.Site].Stand, Scaled(10f));
    }

    /// <summary>True when going from <paramref name="from"/> by <paramref name="point"/> to <paramref name="to"/> adds at most a quarter plus <paramref name="spare"/> metres to the straight walk [guess].</summary>
    internal static bool OnTheWay(Vector2 from, Vector2 point, Vector2 to, float spare) =>
        Vector2.Distance(from, point) + Vector2.Distance(point, to) <= Vector2.Distance(from, to) * 1.25f + spare;

    private bool ChargeSteer(Agent a, Vector2 position)
    {
        if ((uint)a.Objectives.ChargeSite >= (uint)_repairs.Length)
            return false;
        ref RepairSiteState r = ref _repairs[a.Objectives.ChargeSite];
        Vector3 place = WorkPlace(a, r);
        // Its own barrier may be run into when it is worked by touch (InChargeReach); never another one on the way.
        if (RouteTo(a, position, Flat(place), place.Z, toWorkOn: Nav.InsideBarrier(r.Id, r.Stand, r.StandZ) ? r.Id : -1))
            return true;
        a.Work.NoRouteSite = a.Objectives.ChargeSite;
        a.Work.NoRouteUntil = _now + 10;
        return false;
    }

    /// <summary>
    /// The charge skill: to the structure, then interact held on it until the
    /// charge is set (the owner turns to its side) or pulled (back to its
    /// own); away again once done. Gives up when nothing happens.
    /// </summary>
    internal void ChargeSkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if ((uint)a.Objectives.ChargeSite >= (uint)_repairs.Length)
        {
            EndCharge(a);
            return;
        }
        ref RepairSiteState r = ref _repairs[a.Objectives.ChargeSite];
        if (ChargeDone(a, r))
        {
            EndCharge(a);
            return;
        }
        float d = Vector2.Distance(position, r.Position);
        if (!InChargeReach(a, r, position))
        {
            a.Objectives.ChargeWorkSince = double.NaN;
            // A gap in the ticks is time spent on something else (a fight): counted afresh.
            if (_now - a.Work.ChargeTravelAt > 1 || Vector2.Distance(position, a.Work.ChargeStoodAt) > ChargeStandM)
            {
                a.Work.ChargeStoodAt = position;
                a.Work.ChargeStoodSince = _now;
            }
            a.Work.ChargeTravelAt = _now;
            if (_now - a.Work.ChargeStoodSince > ChargeStandS)
            {
                Stats.ChargesUnreached++;
                a.Work.NoRouteSite = a.Objectives.ChargeSite;
                a.Work.NoRouteUntil = _now + 60;
                EndCharge(a);
                return;
            }
            Travel(a, ref me, position);
            if (d < LastStepsM && MathF.Abs(r.Height - me.Z) < LastStepsHighM)
            {
                a.Intent.HasLook = true;
                a.Intent.LookPoint = new Vector3(r.Position, r.Height + 1f);
                a.Intent.Sprint = false;
            }
            return;
        }
        if (double.IsNaN(a.Objectives.ChargeWorkSince))
            a.Objectives.ChargeWorkSince = _now;
        else if (_now - a.Objectives.ChargeWorkSince > ChargeGiveUpS)
        {
            // Nothing happened: the game will not have it. Leave it a while.
            a.Work.NoRouteSite = a.Objectives.ChargeSite;
            a.Work.NoRouteUntil = _now + 30;
            EndCharge(a);
            return;
        }
        a.Intent.Move = Vector2.Distance(position, r.Position) > r.Radius * 0.5f ? Vector2.Normalize(r.Position - position) : default;
        a.Intent.Speed = a.Intent.Move == default ? 0 : 0.3f;
        a.Intent.Sprint = false;
        a.Intent.Fire = false;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = _now < a.Combat.StickThreatUntil ? a.Combat.StickThreatPoint : new Vector3(r.Position, r.Height + 0.8f);
        a.Intent.Interact = true;
        if (Ctx.BitCrouch != 0)
            a.Intent.Crouch = true;
        a.Nav.StuckReference = position;
        a.Nav.StuckCheckAt = _now + 1;
        Stats.ChargeTicks++;
    }

    /// <summary>The charge it is on is set, or pulled, or the structure is down.</summary>
    private static bool ChargeDone(Agent a, in RepairSiteState r) =>
        r.Integrity < 1f || (a.Objectives.ChargeDefuse ? !Armed(r) : r.Owner == a.Team);

    /// <summary>Near enough to work a charge. Mending works at any point one touches; a charge goes on from within the game's reach (2026-12-28). Touching counts only where the place to stand is inside the thing itself.</summary>
    private bool InChargeReach(Agent a, in RepairSiteState r, Vector2 position) =>
        Vector2.Distance(position, r.Position) <= r.Radius * 0.9f || Vector2.Distance(position, r.Stand) <= 1f
        || Nav.InsideBarrier(r.Id, r.Stand, r.StandZ) && Nav.TouchesBarrier(r.Id, Feet(a));

    private void EndCharge(Agent a)
    {
        SetGoal(a, Goal.None);
        a.Objectives.ChargeSite = -1;
        a.Objectives.ChargeWorkSince = double.NaN;
        a.Work.ChargeTravelAt = double.NegativeInfinity;
        a.NeedsDecision = true;
        a.Objectives.NextChargeThinkAt = _now + a.SimRng.Range(8f, 20f); // done or refused: back to the fight a while
    }

    internal int RepairSiteByObjectiveId(int objectiveId)
    {
        for (int i = 0; i < _repairs.Length; i++)
            if (_repairs[i].Id == objectiveId)
                return i;
        return -1;
    }

    /// <summary>
    /// If the direct path to <paramref name="to"/> is blocked by a toggleable barrier objective,
    /// tasks the agent to breach a standing hostile barrier or repair a downed friendly barrier.
    /// </summary>
    private bool TryTaskBlockingBarrier(Agent a, Vector3 from, Vector3 to)
    {
        if (_repairs.Length == 0 || _map.Nav?.FindBlockingObjective(from, to, Nav.NavOverlay) is not int objectiveId)
            return false;
        int idx = RepairSiteByObjectiveId(objectiveId);
        if (idx < 0)
            return false;
        ref RepairSiteState r = ref _repairs[idx];
        if (!r.Reachable || (idx == a.Work.NoRouteSite && _now < a.Work.NoRouteUntil))
            return false;
        if (r.Home != NoTeam && Ctx.HostileTo(a.Team, (byte)r.Home) && r.Owner == r.Home && r.Integrity >= 1f
            && (a.Goal == Goal.Charge && a.Objectives.ChargeSite == idx || ChargeCrewOn(a, idx, false) < ChargeCrew))
        {
            StartCharge(a, idx, defuse: false);
            return true;
        }
        if (r.Owner == a.Team && r.Integrity < 1f && a.Gear is { Forgot: false } g && ToolIndex(g, GearEffect.Repair) >= 0)
        {
            a.Objectives.RepairSite = idx;
            a.Work.JobAt = _now;
            a.Nav.HasSteer = false;
            a.Nav.Path.Clear();
            SetGoal(a, Goal.Repair);
            return true;
        }
        return false;
    }

    /// <summary>Takes up a charge job Decide chose.</summary>
    private void StartCharge(Agent a, int site, bool defuse)
    {
        if (a.Goal != Goal.Charge || a.Objectives.ChargeSite != site || a.Objectives.ChargeDefuse != defuse)
        {
            a.Nav.HasSteer = false;
            a.Nav.Path.Clear();
            a.Nav.HuntFlow = null;
            a.Objectives.ChargeWorkSince = double.NaN;
            Ctx.EndCamp(a);
            if (defuse)
                Stats.DefusesStarted++;
            else
                Stats.ChargesStarted++;
        }
        a.Social.CompanyDrift = default;
        a.Objectives.ChargeSite = site;
        a.Objectives.ChargeDefuse = defuse;
        SetGoal(a, Goal.Charge);
    }

    // ---- Strikes on structures ----

    /// <summary>
    /// A leader's strike target among the other side's standing structures:
    /// one not already armed or down, by how sure the leader is of hitting
    /// it (a good striker counts it as worth a big cluster; a poor one less,
    /// and now and then forgets it). Null for none.
    /// </summary>
    /// <summary>[guess] Seconds into the match before a leader's strike may go onto a structure (a mortar battery).</summary>
    private float StructureStrikeAfterS => Ctx.ByMatch(240f);

    private (Vector2 At, float Score)? StructureStrikeTarget(Agent a, float sense, int ability)
    {
        // Not every strike: a structure is one target among the fight's, and
        // the first run (every ready strike on it) kept one side's
        // battery down 751 s of 900 [guess at the share].
        if (_repairs.Length == 0 || a.SimRng.NextFloat() >= StructureStrikeShare + 0.2f * sense)
            return null;
        // Not in the opening: the first strikes of a match went onto both batteries and
        // took them down 12 s in (live, 2026-12-01), ending the mode's strikes for good.
        // People struck what was in front of them first [guess at the wait].
        if (_now - Ctx.StartedAt < StructureStrikeAfterS)
            return null;
        (Vector2 At, float Score)? best = null;
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (r.Home == NoTeam || !Ctx.HostileTo(a.Team, (byte)r.Home) || r.Owner != r.Home || r.Integrity < 1f)
                continue;
            // 20 m: what a strike's blast may reach, as big in any game.
            if (FriendsNear(a.Team, r.Position, 20f) > 0 && sense >= CarelessStriker
                || StrikeShut(a.Team, ability, r.Position)) // the game would not have one there a while ago (ShooterModule.Leaders.cs)
                continue;
            // A good striker picks what is worth most (2026-12-03): the AA before a roadblock.
            float score = (1.2f + 1.8f * sense + 0.4f * a.SimRng.NextFloat()) * (1f + sense * (ValueWeight(r.Value) - 1f));
            if (Vehicles.IdlePost(r)) // a strike is for the enemy, not for a post that guards nothing (VehicleRacingModule.Guns.cs)
                score *= GunT.IdleWork;
            if (best is not { } b || score > b.Score)
                best = (r.Position, score);
        }
        return best;
    }
}
