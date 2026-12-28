using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Getting into a vehicle to be healed or refilled (2026-12-28, <c>gear.refill_aboard</c>). A body says which vehicles do that
/// (<see cref="VehicleSpec.OccupantEffects"/>); until then bots had it only by chance, when they were in one for its gun or a
/// ride. Now one that is hurt, with nothing and nobody by to patch it up, or short of ammunition, walks to the nearest of its
/// side that stands still and has a passenger's seat free, stays until it is full, and gets out. With an enemy in sight only
/// the badly hurt do, into one a few steps off. The way in and out is the one of anybody who boards.
/// </summary>
internal sealed partial class VehicleRacingModule
{
    /// <summary>The longest it is on its way there, seconds [guess].</summary>
    private const double RefillWalkS = 60;
    /// <summary>Not into one that is about to be destroyed: less health than this, and hit just now [guess].</summary>
    private const float RefillHullLeast = 0.3f;
    /// <summary>Aboard for something else, it fills up first when it has less than this of its health, or lacks more than this of its ammunition [guess].</summary>
    private const float FillHurt = 0.8f, FillShort = 0.35f;

    private GearTuning RefillT => _tuning.Gear;

    /// <summary>Some vehicle of this game refills ammunition.</summary>
    internal bool AnyResupply { get; private set; }
    private bool _anyHeal;

    private void ReadRefills(VehicleSpec spec)
    {
        _anyHeal |= Gives(spec, EffectKinds.Heal);
        AnyResupply |= Gives(spec, EffectKinds.Resupply);
    }

    private static bool Gives(VehicleSpec spec, string effect) => spec.OccupantEffects?.Contains(effect) == true;

    /// <summary>Its share of health; 1 when the body does not say.</summary>
    private float HealthShare(Agent a) => _entities[a.EntityIndex].Health is var h && h == 255 ? 1f : h / 254f;

    private bool BeingShotToPieces(VehicleState v) => _now - v.HurtAt < 3 && Ctx.VehicleHealth(v) < RefillHullLeast;

    /// <summary>How much it wants to get into something that heals, among the other goals of Decide, and into which; 0 when it does not.</summary>
    internal float HealWant(Agent a, Vector2 position, out uint vehicle)
    {
        vehicle = 0;
        if (!_anyHeal || !RefillT.RefillAboard || _now < a.Vehicle.NextRefillThinkAt)
            return 0;
        float health = HealthShare(a);
        // Who has been about knows what a vehicle is good for, and the steady go on for longer [guess].
        float savvy = Math.Clamp(a.Mind.Savvy, 0f, 1f);
        if (health >= RefillT.RefillBelow + 0.1f * (savvy - a.Mind.Nerve))
            return 0;
        a.Vehicle.NextRefillThinkAt = _now + 1.5 + 1.5 * a.Mind.OwnUnit("refill", a.Draws.Habit++);
        if (Shooter.CanBeHealedHere(a, position))
            return 0;
        return RefillWant(a, position, (0.5f + 1.5f * (1f - health)) * (0.75f + 0.5f * savvy), EffectKinds.Heal, RefillT.RefillWalkM, desperate: false, out vehicle);
    }

    /// <summary>The best vehicle that does this for it, by how near it is; <paramref name="worth"/> is what one right here would be worth.</summary>
    internal float RefillWant(Agent a, Vector2 position, float worth, string effect, float mostM, bool desperate, out uint vehicle)
    {
        vehicle = 0;
        if (!RefillT.RefillAboard || a.Objectives.Interacting || (effect == EffectKinds.Heal ? !_anyHeal : !AnyResupply))
            return 0;
        float best = 0;
        foreach (VehicleState v in _vehicleList)
        {
            if (!Gives(v.Class.Spec, effect) || !CanRefillIn(a, v))
                continue;
            Vector2 at = Flat(VehicleAt(v));
            float d = Vector2.Distance(position, at);
            if (d >= mostM)
                continue;
            float score = worth * (1f - MathF.Pow(d / mostM, 1.5f)) * Ctx.AwayFromFriend(a.Mind.CompanyLead, at);
            // Inside is out of the fire: only the way there counts, so a fight about one close by is no matter.
            if (score > best && (desperate || d < RefillT.DuckInM || !Shooter.Dangerous(a, at)))
            {
                best = score;
                vehicle = v.Id;
            }
        }
        return best;
    }

    /// <summary>Of its side, whole, standing still, with a passenger's seat nobody else is on the way to; not one it has just left, nor one to be brought in.</summary>
    private bool CanRefillIn(Agent a, VehicleState v)
    {
        if (!Ctx.VehicleAlive(v) || _entities[v.EntityIndex].Team != a.Team || BeingShotToPieces(v)
            || v.Id == a.Vehicle.LeftVehicle && _now < a.Vehicle.LeftVehicleUntil
            || v.Class.Spec.Moves && (_now - v.MovingAt < 1 || Flies(v)) || CarrySiteOf(v) >= 0)
            return false;
        int free = 0;
        for (int s = 0; s < v.Occupant.Length; s++)
            if (v.Occupant[s] < 0 && v.Class.Role[s] == "passenger")
                free++;
        if (free == 0)
            return false;
        foreach (Agent other in _agents)
            if (other != a && other.Alive && other.Goal == Goal.Mount && other.Vehicle.MountVehicle == v.Id && --free == 0)
                return false;
        return true;
    }

    /// <summary>Sets out for it, or goes on there. False when there is nowhere to get in from; it then does not think of it for a while.</summary>
    internal bool StartRefill(Agent a, uint vehicle)
    {
        if (a.Goal == Goal.Mount && a.Vehicle.MountToRefill && a.Vehicle.MountVehicle == vehicle)
            return true;
        if (!Ctx.VehicleOf.TryGetValue(vehicle, out int k) || _vehicleList[k].EntityIndex < 0
            || !StartMount(a, _vehicleList[k], -1, PositionOf(a.EntityIndex)))
        {
            a.Vehicle.LeftVehicle = vehicle;
            a.Vehicle.LeftVehicleUntil = _now + FlowT.MountBanS;
            return false;
        }
        a.Vehicle.MountToRefill = true;
        Stats.RefillTrips++;
        return true;
    }

    /// <summary>
    /// An enemy in sight, and it is badly hurt: into something that heals a few steps off, unless that lies toward them or they
    /// are upon it. Those who know better do it more, the aggressive less [guess]. Once on the way there it goes on.
    /// </summary>
    internal bool DuckIn(Agent a, Vector2 position, Vector2 enemy)
    {
        if (!_anyHeal || !RefillT.RefillAboard || HealthShare(a) >= RefillT.DuckInBelow || Ctx.Pushing(a) || Shooter.TooProudToLeave(a))
            return false;
        float distance = Vector2.Distance(position, enemy);
        if (a.Goal == Goal.Mount && a.Vehicle.MountToRefill)
            return distance > FlankRange * 0.35f && MountStillGood(a);
        if (distance < FlankRange * 0.7f || _now < a.Vehicle.NextDuckInAt)
            return false;
        a.Vehicle.NextDuckInAt = _now + 4;
        if (a.Mind.OwnUnit("duck_in", a.Draws.Habit++) >= 0.45f + 0.5f * Math.Clamp(a.Mind.Savvy, 0f, 1f) - 0.3f * a.Mind.Aggression)
            return false;
        if (RefillWant(a, position, 1f, EffectKinds.Heal, RefillT.DuckInM, desperate: true, out uint vehicle) <= 0)
            return false;
        Vector2 there = Flat(VehicleAt(_vehicleList[Ctx.VehicleOf[vehicle]])) - position;
        if (Vector2.Dot(there, enemy - position) > 0.5f * there.Length() * distance || !StartRefill(a, vehicle))
            return false;
        Stats.DuckedIn++;
        return true;
    }

    /// <summary>On the way there: whether it still lacks something the vehicle gives, and the vehicle still stands there.</summary>
    private bool StillWorthFilling(Agent a, VehicleState v) =>
        (!v.Class.Spec.Moves || _now - v.MovingAt >= 1) && !BeingShotToPieces(v) && Lacks(a, v, FillHurt, 0.2f);

    private bool Lacks(Agent a, VehicleState v, float healthBelow, float ammoAbove) =>
        Gives(v.Class.Spec, EffectKinds.Heal) && HealthShare(a) < healthBelow
        || Gives(v.Class.Spec, EffectKinds.Resupply) && ShooterModule.AmmoNeed(a) > ammoAbove;

    /// <summary>In or out of a seat: what it got in for, and a new stay.</summary>
    private void NoteBoarded(Agent a, ControlMode to, uint vehicle)
    {
        bool aboard = to is ControlMode.Ride or ControlMode.Turret;
        bool forIt = aboard && a.Vehicle.MountToRefill && a.Vehicle.MountVehicle == vehicle;
        if (forIt)
            Stats.RefillsBoarded++;
        a.Vehicle.SeatedToRefill = forIt;
        a.Vehicle.MountToRefill = false;
        a.Vehicle.FillingSince = double.NaN;
    }

    /// <summary>
    /// Aboard something that heals or refills, and not full yet: it stays, whatever else would have it get out, for
    /// <see cref="GearTuning.RefillMostS"/> at the most. One in for something else only bothers when it is hurt or short.
    /// </summary>
    private bool Filling(Agent a, VehicleState v)
    {
        if (!RefillT.RefillAboard || v.Class.Spec.OccupantEffects is null || BeingShotToPieces(v))
            return false;
        bool begun = !double.IsNaN(a.Vehicle.FillingSince);
        if (!(begun || a.Vehicle.SeatedToRefill ? Lacks(a, v, RefillT.RefilledAt, 0.05f) : Lacks(a, v, FillHurt, FillShort)))
        {
            if (begun)
                Stats.RefillsFull++;
            a.Vehicle.FillingSince = double.NaN;
            a.Vehicle.SeatedToRefill = false;
            return false;
        }
        if (!begun)
            a.Vehicle.FillingSince = _now;
        return _now - a.Vehicle.FillingSince < RefillT.RefillMostS;
    }
}
