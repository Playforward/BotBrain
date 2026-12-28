using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Running out of ammunition and going to get more. A body reports each
/// resupply point as a <c>pickup</c> entity whose item (its
/// <see cref="EntityRecord.HeldItem"/>) has the effect <c>resupply</c>; the
/// item's <c>area_m</c> is how far from it the refill reaches. Its team is the
/// side that may use it (255: anyone). The body does the refilling; the brain
/// only decides to go and stand there.
///
/// <para>As people did: the pull grows as the reserve falls. A veteran tops
/// up between fights, at half its reserve; a rookie runs on until it is nearly
/// dry and goes then, or never thinks of it and fights on with the sidearm. A
/// point near a fight is no place to go, a far one is not worth the walk
/// unless the reserve is gone [guess at every number].</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>The manifest's resupply items: id to the radius of their refill.</summary>
    private Dictionary<int, float>? _supplyItems;
    /// <summary>A resupply item that states no area refills within this, metres [guess].</summary>
    private const float DefaultSupplyAreaM = 4f;
    /// <summary>Furthest a resupply point is worth walking to, metres [guess].</summary>
    private float SupplyWalkM => Scaled(180f);
    /// <summary>Longest it stands at a point waiting to fill up, seconds [guess: a refill of 10% a second].</summary>
    private const float SupplyStandS = 12f;
    /// <summary>A dry bot this close to the enemy, in a game with a knife, goes in with the knife rather than turn its back, metres [guess].</summary>
    private const float DryKnifeM = 4f;
    /// <summary>Longest a rookie fights on (or just stands there) with an empty gun before it thinks of going; a veteran goes at once, seconds [guess].</summary>
    private const float DryHesitateS = 2.5f;

    private Dictionary<int, float> SupplyItems()
    {
        if (_supplyItems is not null)
            return _supplyItems;
        _supplyItems = [];
        foreach (ItemSpec spec in Ctx.ManifestItems)
            if (spec.Effects?.Contains("resupply") == true)
                _supplyItems[spec.Id] = spec.AreaM > 0 ? spec.AreaM : DefaultSupplyAreaM;
        return _supplyItems;
    }

    /// <summary>The reserve it carries when full, as seen this life (the most it has had on the primary).</summary>
    internal static void NoteFullReserve(Agent a)
    {
        if (!a.Combat.UsingSidearm && a.Reserve > a.Supply.ReserveFull)
            a.Supply.ReserveFull = a.Reserve;
    }

    /// <summary>Notes when the gun in its hands has no rounds at all, and when that gun is the sidearm (on foot, alive).</summary>
    internal void NoteDry(Agent a, ControlMode mode)
    {
        if (mode != ControlMode.FootShooter)
            return;
        if (a.Ammo != 0 || a.Reserve != 0)
        {
            a.Supply.DryAt = double.NaN;
            return;
        }
        if (double.IsNaN(a.Supply.DryAt))
            a.Supply.DryAt = _now;
        // Only once the swap has settled: just after it, the rounds read may still be the primary's.
        if (a.Combat.UsingSidearm && _now >= a.Combat.SwapWeaponUntil + SwapSettleS)
            a.Supply.SidearmDry = true;
    }

    /// <summary>
    /// Decide's visible-enemy preemption, first: out of rounds with nothing
    /// to fall back on, an enemy in sight is no reason to stay. It goes for
    /// a resupply point, or, with none known, out of the enemy's sight.
    /// A rookie fights on a moment with the empty gun first; a veteran goes
    /// at once. Cornered at knife reach (a game with a knife), it knifes.
    /// True when it broke off (the goal is set).
    /// </summary>
    private bool DryBreakOff(Agent a, Vector2 position, ref Track held)
    {
        if (!Ctx.OutOfRounds(a))
            return false;
        if (Ctx.BitMelee != 0 && held.Distance < DryKnifeM)
            return false;
        float savvy = Math.Clamp(a.Mind.Savvy, 0f, 1f);
        float hesitate = DryHesitateS * (1f - savvy) * a.Mind.OwnUnit("dry_hesitate");
        if (!double.IsNaN(a.Supply.DryAt) && _now - a.Supply.DryAt < hesitate)
            return false;
        float supply = SupplyScore(a, position, out uint point, desperate: true);
        bool going = a.Goal == Goal.Resupply || a.Goal == Goal.Mount && a.Vehicle.MountToRefill;
        if (supply > 0 && point != 0 && StartSupply(a, point))
        {
            if (!going)
                Stats.DryToSupply++;
            a.Trace.Why = "out of rounds, enemy in sight, going for ammunition";
            return true;
        }
        // No point known: out of its sight, rather than strafe with nothing to shoot.
        if (a.Goal == Goal.Cover && a.Combat.HasCover)
        {
            a.Trace.Why = "out of rounds, enemy in sight, staying hidden";
            return true;
        }
        if (_now < a.Combat.BreakOffAt || _now < a.Combat.CoverSearchAt)
            return false;
        a.Combat.BreakOffAt = _now + 8;
        if (!TakeCoverFrom(a, new Vector3(held.Position, held.Height + ChestHeight), held.Entity))
            return false;
        a.Combat.CoverPeeksLeft = 0; // nothing to peek out and shoot with
        SetGoal(a, Goal.Cover);
        Stats.DryToCover++;
        a.Trace.Why = "out of rounds, enemy in sight, breaking off";
        return true;
    }

    /// <summary>How short of ammunition it is, 0 (full) to 1 (nothing left for the primary).</summary>
    internal static float AmmoNeed(Agent a)
    {
        if (a.Supply.ReserveFull <= 0)
            return 0f;
        if (a.Combat.UsingSidearm)
            return 1f; // it is on the sidearm because the primary ran dry
        return Math.Clamp(1f - (float)a.Reserve / a.Supply.ReserveFull, 0f, 1f);
    }

    /// <summary>
    /// How much it wants to go and resupply, compared like the other goals in
    /// Decide, and where (the pickup entity); 0 when it doesn't.
    /// <paramref name="desperate"/>: out of rounds in a fight (DryBreakOff):
    /// it thinks of it now, and a point near the fight only counts for less.
    /// </summary>
    private float SupplyScore(Agent a, Vector2 position, out uint point, bool desperate = false)
    {
        point = 0;
        if (!desperate && a.Goal != Goal.Resupply && _now < a.Supply.NextThinkAt)
            return 0;
        a.Supply.NextThinkAt = _now + HabitRange(a, 1.5f, 3f);
        Dictionary<int, float> items = SupplyItems();
        if (items.Count == 0 && !Vehicles.AnyResupply)
            return 0;
        float need = AmmoNeed(a);
        // Veterans top up at about half; rookies wait until nearly dry (or the sidearm) [guess].
        float savvy = Math.Clamp(a.Mind.Savvy, 0f, 1f);
        float threshold = 0.85f - 0.35f * savvy;
        if (need < threshold && !(a.Goal == Goal.Resupply && need > 0.05f))
            return 0;
        float best = 0;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (Ctx.EntitySeenTick[i] != _tick || e.Kind != EntityKind.Pickup || !items.ContainsKey(e.HeldItem))
                continue;
            if (e.Team != 255 && e.Team != a.Team)
                continue;
            Vector2 at = new(e.X, e.Y);
            float d = Vector2.Distance(position, at);
            if (d > SupplyWalkM)
                continue;
            bool dangerous = Dangerous(a, at);
            if (dangerous && !desperate && HabitFloat(a) > 0.2f + 0.3f * (1f - savvy))
                continue; // a veteran won't walk into the fight for rounds; a rookie might
            float score = (0.5f + 0.9f * need) * (1f - MathF.Pow(d / SupplyWalkM, 1.5f)) * (0.7f + 0.5f * savvy);
            if (dangerous && desperate)
                score *= 0.5f; // with nothing to shoot, any point will do, a quiet one first [guess]
            if (a.Supply.Entity == e.Id && a.Goal == Goal.Resupply)
                score *= 1.5f; // a walk begun is kept
            if (score > best)
            {
                best = score;
                point = e.Id;
            }
        }
        // A vehicle of its side that refills whoever is aboard does as well (VehicleRacingModule.Refill.cs).
        float aboard = Vehicles.RefillWant(a, position, (0.5f + 0.9f * need) * (0.7f + 0.5f * savvy), EffectKinds.Resupply, SupplyWalkM, desperate, out uint vehicle);
        if (aboard > best)
            (best, point) = (aboard, vehicle);
        return best;
    }

    /// <summary>Starts the walk to a resupply point, or to a vehicle that refills (Decide's winner); false when there is no getting in there.</summary>
    private bool StartSupply(Agent a, uint point)
    {
        if (Ctx.VehicleOf.ContainsKey(point))
            return Vehicles.StartRefill(a, point);
        if (a.Goal != Goal.Resupply || a.Supply.Entity != point)
        {
            a.Nav.Path.Clear();
            a.Nav.HuntFlow = null;
            a.Supply.AtSince = double.NaN;
            a.Nav.HasSteer = false;
            Stats.SupplyTrips++;
        }
        a.Supply.Entity = point;
        SetGoal(a, Goal.Resupply);
        return true;
    }

    /// <summary>The steering for the walk there (ShooterModule.Skills.cs Travel).</summary>
    private bool SupplySteer(Agent a, Vector2 position)
    {
        if (!_entityIndex.TryGetValue(a.Supply.Entity, out int i))
            return false;
        ref EntityRecord e = ref _entities[i];
        return RouteTo(a, position, new Vector2(e.X, e.Y), e.Z);
    }

    /// <summary>
    /// The resupply skill: walk to the point, then stand inside its reach,
    /// eyes about, until the reserve is back up (the body refills it) or it
    /// has waited long enough.
    /// </summary>
    internal void SupplySkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!_entityIndex.TryGetValue(a.Supply.Entity, out int i) || Ctx.EntitySeenTick[i] != _tick)
        {
            EndSupply(a);
            return;
        }
        ref EntityRecord e = ref _entities[i];
        float area = SupplyItems().GetValueOrDefault(e.HeldItem, DefaultSupplyAreaM);
        float d = Vector2.Distance(position, new Vector2(e.X, e.Y));
        // Once there, it is there until it is out of the reach: a friend's nudge at a small point
        // must not send it off to arrive again, and its wait with it (2026-12-28: 61 s at one).
        if (d > (double.IsNaN(a.Supply.AtSince) ? area * 0.7f : area))
        {
            a.Supply.AtSince = double.NaN;
            Travel(a, ref me, position);
            if (d < LastStepsM)
                a.Intent.Sprint = false;
            return;
        }
        if (double.IsNaN(a.Supply.AtSince))
        {
            a.Supply.AtSince = _now;
            a.Supply.SidearmDry = false; // the point refills the sidearm too [guess]
            Stats.SupplyArrivals++;
        }
        a.Nav.StuckReference = position;
        a.Nav.StuckCheckAt = _now + 1;
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        LookAround(a, ref me, position);
        // A full reserve again (or as full as it gets), or tired of waiting: done.
        if (AmmoNeed(a) < 0.05f && !a.Combat.UsingSidearm || _now - a.Supply.AtSince > SupplyStandS)
            EndSupply(a);
    }

    private void EndSupply(Agent a)
    {
        a.Supply.Entity = 0;
        a.Supply.AtSince = double.NaN;
        a.Supply.NextThinkAt = _now + 8;
        SetGoal(a, Goal.None);
        a.NeedsDecision = true;
    }
}
