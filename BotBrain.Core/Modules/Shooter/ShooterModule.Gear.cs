using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Gear (vocabulary agreed 2026-11-22):
/// what a bot carries and when it uses it. The brain knows each item only by
/// its <c>use</c>, its <c>effects</c> and its numbers, and picks what is best
/// for the moment by persona; a new game's gear needs only a manifest.
///
/// Built so far: the loadout choice at each spawn (<c>CHOICE</c> kind
/// "loadout"), and item 1, the self heal. With no gear in the manifest none
/// of this runs and no random stream moves, so a match without gear plays
/// exactly as before.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>Guns (items with no use) by id, with their class, for the loadout choice.</summary>
    private readonly Dictionary<int, string> _gunClass = [];

    internal void ReadGear()
    {
        Ctx.Gear = GearItem.Of(Ctx.ManifestItems);
        Ctx.Items.Clear();
        foreach (ItemSpec spec in Ctx.ManifestItems)
        {
            Ctx.Items[spec.Id] = spec;
            if (!Ctx.Gear.ContainsKey(spec.Id))
                _gunClass[spec.Id] = spec.Class;
        }
    }

    /// <summary>What a kit with only a gun good to <paramref name="reach"/> metres would make of this player.</summary>
    internal KitRole KitRoleForTest(Agent a, float reach)
    {
        const int id = ushort.MaxValue;
        Ctx.Items[id] = new ItemSpec { Id = id, Class = "lmg", RangeM = [5, reach] };
        KitRole role = KitOf(a, new ChoiceOption { Items = [id] }).Role;
        Ctx.Items.Remove(id);
        return role;
    }

    /// <summary>
    /// The kit profile: a long primary
    /// is a marksman's far range and vantage, off the objective; a close one is
    /// a brawler's or breacher's; a healing/repair item makes a supporter. The
    /// style still chose the kit; a mismatch is played sensibly but less at
    /// home (the lean is damped). Every number here is a [guess].
    /// </summary>
    private KitProfile KitOf(Agent a, ChoiceOption option)
    {
        ItemSpec? primary = null;
        bool support = false;
        foreach (int id in option.Items)
        {
            if (!Ctx.Items.TryGetValue(id, out ItemSpec? spec))
                continue;
            if (string.IsNullOrEmpty(spec.Use) && spec.RangeM.Length >= 2
                && (primary is null || spec.RangeM[1] > primary.RangeM[1]))
                primary = spec;
            if (Ctx.Gear.TryGetValue(id, out GearItem? item)
                && (item.Effects & (GearEffect.Heal | GearEffect.Revive | GearEffect.Repair)) != 0
                && item.Use is GearUse.Ally or GearUse.Structure)
                support = true;
        }
        if (primary is null)
            return support ? new KitProfile(KitRole.Supporter, 0f, 0.95f, 1.1f, 0.65f, 1.7f, true) : KitProfile.Neutral;

        float minR = primary.RangeM[0], maxR = primary.RangeM[1];
        bool longRange = maxR >= Ctx.ByGun(120f);
        bool closeRange = maxR <= Ctx.ByGun(40f);
        // A shooter who likes the spot (patient, a camper) sits; the other
        // repositions. Both are the research's snipers [guess].
        bool sitting = a.Mind.Camper >= 0.5f || a.Mind.PatienceTrait >= 0.6f;
        bool breacher = a.Mind.Archetype is PlayArchetype.Breacher or PlayArchetype.Medic or PlayArchetype.Gearhead
            || a.Mind.Cast == CastKind.Holder || a.Mind.Follows > 0.6f || a.Mind.Obedience > 0.75f;
        bool atHome = longRange
            ? a.Mind.Archetype is PlayArchetype.Camper or PlayArchetype.Menace || a.Mind.Cast == CastKind.Holder
            : !closeRange || a.Mind.Archetype is PlayArchetype.Rusher or PlayArchetype.Duelist or PlayArchetype.Flanker or PlayArchetype.Breacher
                || a.Mind.Cast is CastKind.Rusher or CastKind.StatPadder;
        float fit = atHome ? 1f : 0.65f;

        KitRole role;
        float range, camp, objective, hunt, supportMult;
        bool mobile = true;
        if (longRange)
        {
            role = KitRole.Marksman;
            range = Math.Clamp(maxR * 0.6f, Ctx.ByGun(45f), 95f);
            camp = 1.4f + (sitting ? 0.45f : 0f);
            objective = 0.45f;
            hunt = 0.8f;
            supportMult = support ? 1.5f : 1f;
            mobile = !sitting;
        }
        else if (closeRange)
        {
            role = breacher ? KitRole.Breacher : KitRole.Brawler;
            range = Math.Clamp(minR + 8f, 6f, 18f);
            camp = 0.6f;
            objective = breacher ? 1.5f : 0.85f;
            hunt = breacher ? 0.95f : 1.45f;
            supportMult = support ? 1.6f : 1f;
        }
        else
        {
            role = support ? KitRole.Supporter : KitRole.Generalist;
            range = 0f;
            camp = 0.95f;
            objective = support ? 1.1f : 1f;
            hunt = support ? 0.65f : 1f;
            supportMult = support ? 1.7f : 1f;
        }
        // The style/kit mismatch: a person out of their role, not broken.
        camp = 1f + (camp - 1f) * fit;
        objective = 1f + (objective - 1f) * fit;
        hunt = 1f + (hunt - 1f) * fit;
        supportMult = 1f + (supportMult - 1f) * fit;
        return new KitProfile(role, range, camp, objective, hunt, supportMult, mobile);
    }

    private GearState NewGear(Agent a) => new()
    {
        Habits = a.Mind.KitHabits(Ctx.K3Off ? 0f : a.Mind.Savvy),
        // Its own stream, so gear draws shift nothing older skills read.
        Rng = new Rng(a.Mind.Seed ^ 0x6EA2C0DEUL),
    };

    /// <summary>
    /// A choice from the body. For "loadout": keep the last loadout most
    /// times (people mostly do), otherwise pick one weighted by how well it
    /// suits this player. Returns the reply to send, or null.
    /// </summary>
    public ChoiceReply? OnChoice(ChoiceMessage choice)
    {
        if (choice.Kind == "spawn_point")
            return OnSpawnChoice(choice); // ShooterModule.SpawnChoice.cs
        if (choice.Kind is "vote" or "ready" or "rematch")
            return Mind.OnLifecycleChoice(choice); // MindSystem.Lifecycle.cs
        if (choice.Kind != "loadout" || choice.Options.Count == 0)
            return null;
        Agent? a = choice.Slot >= 0 && choice.Slot < Ctx.AgentBySlot.Length ? Ctx.AgentBySlot[choice.Slot] : null;
        if (a is null)
            return null;
        GearState g = a.Gear ??= NewGear(a);
        g.Offered = choice.Options;
        int pick;
        float loyalty = (a.Mind.IsReckless || a.Mind.IsSulky) ? g.Habits.LoadoutLoyalty * 0.25f : g.Habits.LoadoutLoyalty;
        bool counterAdapting = a.Social.NemesisCounterEntity != 0
            && (a.Social.NemesisLongRangeKills >= 2 || a.Social.NemesisVehicleKills >= 2)
            && a.Mind.EdgeOf(a.Social.NemesisCounterEntity, RelationKind.Anger) >= StrongAnger
            && (a.Mind.Skill >= 0f || a.Mind.IsReckless);
        if (counterAdapting)
            loyalty = 0f;
        if (g.Loadout >= 0 && g.Loadout < choice.Options.Count && g.Rng.NextFloat() < loyalty)
            pick = g.Loadout;
        else
        {
            Span<float> weights = choice.Options.Count <= 16 ? stackalloc float[choice.Options.Count] : new float[choice.Options.Count];
            float total = 0;
            for (int i = 0; i < choice.Options.Count; i++)
                total += weights[i] = LoadoutWeight(a, g, choice.Options[i]);
            float roll = g.Rng.NextFloat() * total;
            pick = choice.Options.Count - 1;
            for (int i = 0; i < choice.Options.Count; i++)
            {
                roll -= weights[i];
                if (roll < 0)
                {
                    pick = i;
                    break;
                }
            }
        }
        bool changed = pick != g.Loadout;
        g.Loadout = pick;
        g.Kit = KitOf(a, choice.Options[pick]);
        if (changed)
        {
            Stats.LoadoutChanges++;
            Ctx.RecordGear(a, "loadout", -1, 0, null, choice.Options[pick].Items, choice.Options[pick].Label);
        }
        return new ChoiceReply { Slot = choice.Slot, Kind = choice.Kind, Option = pick };
    }

    /// <summary>
    /// How much a loadout suits this player [guess at the weights]: the gun
    /// by style, and each piece of gear by the player's habits.
    /// </summary>
    private float LoadoutWeight(Agent a, GearState g, ChoiceOption option)
    {
        float w = 1f;
        GearHabits h = g.Habits;
        PlayArchetype arch = a.Mind.Archetype;
        GearEffect without = Without(option);
        bool heals = false;
        foreach (int id in option.Items)
        {
            if (_gunClass.TryGetValue(id, out string? gun))
            {
                w *= gun switch
                {
                    "sniper" => arch == PlayArchetype.Camper ? 5.0f : arch is PlayArchetype.Rusher or PlayArchetype.Breacher ? 0.15f : 0.3f + 0.6f * a.Mind.Camper,
                    "lmg" => arch == PlayArchetype.Menace ? 4.5f : arch == PlayArchetype.Gearhead ? 2.0f : 0.5f,
                    "shotgun" or "smg" => arch == PlayArchetype.Rusher ? 3.5f : arch == PlayArchetype.Breacher ? 2.5f : arch == PlayArchetype.Camper ? 0.2f : 1.0f,
                    _ => arch == PlayArchetype.Camper ? 0.5f : 1.5f,
                };
                if (a.Mind.IsReckless)
                    w *= gun is "shotgun" or "smg" ? 3.0f : gun == "launcher" ? 2.5f : gun == "sniper" ? 0.2f : 1.0f;
                else if (a.Mind.IsSulky)
                    w *= gun == "sniper" ? 3.5f : gun == "lmg" ? 2.0f : gun is "shotgun" or "smg" ? 0.3f : 1.0f;
                continue;
            }
            if (!Ctx.Gear.TryGetValue(id, out GearItem? item))
                continue;
            GearEffect effects = item.Effects & ~without;
            if ((effects & GearEffect.Heal) != 0 && item.Use is GearUse.Self or GearUse.Ally)
                heals = true;
            if (item.Use == GearUse.Ally && (effects & (GearEffect.Heal | GearEffect.Revive)) != 0)
                w *= (0.15f + 1.8f * h.Medic * h.Medic * ((effects & GearEffect.Revive) != 0 ? 1f : 0.6f))
                    * (arch == PlayArchetype.Medic ? 3.0f : 1f);
            else if ((effects & GearEffect.Repair) != 0)
                w *= (0.3f + 2f * h.Engineer * (HasRepairWork() ? 1f : 0.35f)) * RepairKitPull(a)
                    * (arch == PlayArchetype.Gearhead ? 3.0f : 1f);
            else if (item.Use == GearUse.Throw && (effects & GearEffect.Blast) != 0)
                w *= (0.6f + h.Thrower) * (a.Mind.IsReckless || arch == PlayArchetype.Menace ? 2.5f : 1f);
            else if (item.Use == GearUse.AimFire && (effects & GearEffect.Blast) != 0)
                w *= a.Mind.IsReckless ? 2.5f : arch == PlayArchetype.Menace ? 1.8f : 1f;
            else if ((effects & GearEffect.Smoke) != 0)
                w *= 0.7f + 0.6f * h.Smoker;
            else if (item.Use == GearUse.Self && (effects & GearEffect.Heal) != 0)
                w *= _tuning.Gear.HealKitPull;
        }
        // Veterans want a way to patch themselves up in the kit (a kit for others
        // heals its carrier too, SelfHeal); rookies don't think about it [guess:
        // a veteran at Savvy 0.6 weighs a healing kit about twice a kit without].
        if (heals && !Ctx.K3Off)
            w *= 1f + 1.6f * a.Mind.Savvy;
        if (a.Social.NemesisCounterEntity != 0 && a.Mind.EdgeOf(a.Social.NemesisCounterEntity, RelationKind.Anger) >= StrongAnger
            && (a.Mind.Skill >= 0f || a.Mind.IsReckless))
        {
            if (a.Social.NemesisLongRangeKills >= 2)
            {
                bool hasCounter = false;
                foreach (int id in option.Items)
                    hasCounter |= (_gunClass.TryGetValue(id, out string? gcls) && gcls == "sniper")
                        || (Ctx.Gear.TryGetValue(id, out GearItem? it) && (it.Effects & ~without & GearEffect.Smoke) != 0);
                if (hasCounter)
                    w *= 2.2f;
            }
            if (a.Social.NemesisVehicleKills >= 2)
            {
                bool hasAv = false;
                foreach (int id in option.Items)
                    hasAv |= (_gunClass.TryGetValue(id, out string? gcls) && gcls == "launcher")
                        || (Ctx.Gear.TryGetValue(id, out GearItem? it) && (it.Effects & ~without & GearEffect.Blast) != 0 && it.Use is GearUse.AimFire or GearUse.Throw);
                if (hasAv)
                    w *= 2.5f;
            }
        }
        return MathF.Max(w, 0.01f);
    }

    /// <summary>
    /// How far a carrier of a repair item goes to its side's broken structure,
    /// metres (200 until 2026-12-02: a side's spawns on one level are 120-200 m
    /// from its own battery, which left the far ones out); and how a structure
    /// left down pulls harder: from <see cref="StructureDownS"/> after it broke it
    /// gains half its pull every <see cref="StructureDownS"/>, up to
    /// <see cref="StructureUrgencyMax"/> times (150 s after it broke) [guess].
    /// </summary>
    private const float StructureDownS = 30f, StructureUrgencyMax = 3f;
    private float StructureRepairRange => Scaled(320f);

    /// <summary>Whether this match has anything a repair tool works.</summary>
    private bool HasRepairWork()
    {
        // Posts that guard nothing are no work (VehicleRacingModule.Guns.cs).
        foreach (ref readonly RepairSiteState r in _repairs.AsSpan())
            if (!Vehicles.IdlePost(r))
                return true;
        foreach (var c in Ctx.VehicleClasses.Values)
            if (c.Spec.Moves)
                return true;
        return false;
    }

    private static GearEffect Without(ChoiceOption option) => GearItem.ParseEffects(option.Without);

    /// <summary>A new life: the chosen loadout's gear, full counts, and whether it forgets its gear this life.</summary>
    internal void GearSpawned(Agent a)
    {
        if (a.Gear is not { } g)
            return;
        g.Carried.Clear();
        g.BusyUntil = 0;
        g.HealWantSince = double.NaN;
        g.OpenRolled = g.OpenAllowed = false;
        g.HasCommand = false;
        g.ThrowItem = -1;
        g.ThrowAimKind = 0;
        g.RocketItem = -1;
        g.BlindUntil = 0;
        g.DodgeSince = double.NaN;
        g.DodgeCheckAt = 0;
        g.DodgeUntil = 0;
        g.DodgeEntity = 0;
        g.Dodging = false;
        if (g.Loadout < 0 || g.Loadout >= g.Offered.Count)
            return;
        ChoiceOption option = g.Offered[g.Loadout];
        g.Without = Without(option);
        int index = 0;
        foreach (int id in option.Items)
        {
            if (!Ctx.Gear.TryGetValue(id, out GearItem? item))
                continue;
            g.Carried.Add(new CarriedGear { Item = item, Left = item.Spec.Count > 0 ? item.Spec.Count : -1, CooldownIndex = index++ });
        }
        g.Forgot = g.Rng.NextFloat() < g.Habits.ForgetChance;
        if (g.Forgot)
            Stats.GearForgottenLives++;
    }

    /// <summary>What the body says is left: a cooldown byte of 255 means none left, others are tenths of a second.</summary>
    internal static void ReadCooldowns(GearState g, ulong cooldowns, double now)
    {
        for (int i = 0; i < g.Carried.Count; i++)
        {
            CarriedGear c = g.Carried[i];
            if (c.CooldownIndex >= 8)
                continue;
            int b = (int)((cooldowns >> (8 * c.CooldownIndex)) & 0xFF);
            if (b == 255)
                c.Left = 0;
            else if (b > 0)
                c.ReadyAt = Math.Max(c.ReadyAt, now + b / 10.0);
            g.Carried[i] = c;
        }
    }

    /// <summary>
    /// The gear skill, after the goal's own skill has set the hands: while an
    /// item is in use the hands are busy (no shooting, no sprint, a slow
    /// walk at most); otherwise it decides whether this is the moment to use
    /// something. Item 1: patch itself up when hurt and it feels safe enough.
    /// </summary>
    internal void RunGear(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.Gear is not { } g)
            return;
        if (g.Busy(_now))
        {
            a.Intent.Fire = false;
            a.Intent.Reload = false;
            a.Intent.Sprint = false;
            a.Intent.Interact = false;
            a.Intent.Speed = MathF.Min(a.Intent.Speed, BusyWalk);
            a.Nav.StuckReference = position;
            a.Nav.StuckCheckAt = _now + 1;
            a.Trace.LastMoveSource = MoveSource.GearBusy;
            return;
        }
        // Getting clear of a grenade, gas or a mine comes first, gear or none.
        if (GetClear(a, ref me, position))
        {
            a.Trace.LastMoveSource = MoveSource.GrenadeDodge;
            return;
        }
        if (g.Forgot || g.Carried.Count == 0)
            return;
        if (RunThrow(a, g, ref me, position) || RunRocket(a, g, ref me, position))
        {
            a.Trace.LastGazeSource = GazeSource.GearAction;
            return;
        }
        SelfHeal(a, g, ref me);
        Callouts.TryRunAmmoCalloutResponse(a, ref me, position);
        if (!g.HasCommand && !PlanMine(a, g, ref me, position) && !PlanTrailMine(a, g, ref me, position) && !PlanRocket(a, g, ref me, position))
            PlanThrow(a, g, ref me, position);
    }

    /// <summary>How fast a bot with its hands busy may still walk, as a share of the stick [guess].</summary>
    private const float BusyWalk = 0.35f;
    /// <summary>Below this share of health a bot in a fight may heal where it stands, if it is that kind of player.</summary>
    private const float DesperateHealth = 0.25f;

    private void SelfHeal(Agent a, GearState g, ref EntityRecord me)
    {
        if (me.Health == 255 || HandsFull(a))
            return;
        float health = me.Health / 254f;
        // A kit for healing others heals its carrier too (a medkit does in some games), when there is no self-only one.
        int k = Ready(g, GearEffect.Heal, GearUse.Self);
        if (k < 0)
            k = Ready(g, GearEffect.Heal, GearUse.Ally);
        float healAt = MathF.Min(0.92f, g.Habits.HealAt + _tuning.Gear.HealSooner);
        if (k < 0 || health >= healAt)
        {
            g.HealWantSince = double.NaN;
            if (health >= healAt)
                g.OpenRolled = false;
            return;
        }
        bool fighting = a.Goal == Goal.Engage || SeesAnyone(a);
        bool lull = !fighting && _now - a.Combat.LastAttackedAt >= g.Habits.SafeAfter * _tuning.Gear.HealWait;
        bool tucked = !lull && TuckedToHeal(a);
        lull |= tucked;
        bool open = false;
        if (!lull && health < DesperateHealth)
        {
            // The mistake some people make: patching up in the open, in the fight.
            if (!g.OpenRolled)
            {
                g.OpenRolled = true;
                g.OpenAllowed = g.Rng.NextFloat() < g.Habits.OpenHealer;
            }
            open = g.OpenAllowed;
        }
        if (!lull && !open)
        {
            g.HealWantSince = double.NaN;
            return;
        }
        if (double.IsNaN(g.HealWantSince))
            g.HealWantSince = _now;
        if (_now - g.HealWantSince < g.Habits.HealHesitation)
            return;
        Use(a, g, k, a.EntityId, null);
        if (open)
            Stats.GearHealsInFight++;
        if (tucked)
            Stats.CoverHeals++;
    }

    /// <summary>
    /// A veteran down behind cover (not out on a peek), not hit for a moment,
    /// treats that as its lull and heals there, even with the fight still on:
    /// it broke off to heal (<see cref="VeteranBreakOff"/>). A rookie waits
    /// for the shooting to stop, or heals in the open.
    /// </summary>
    private bool TuckedToHeal(Agent a)
    {
        if (Ctx.K3Off || a.Mind.Savvy < _tuning.Gear.TuckedSavvy && !StillPatchingUp(a) || !a.Combat.HasCover || a.Combat.CoverPeeking || _now - a.Combat.LastAttackedAt < TuckedQuietS)
            return false;
        return Vector2.DistanceSquared(PositionOf(a.EntityIndex), new Vector2(a.Combat.CoverPoint.X, a.Combat.CoverPoint.Y)) < 0.8f * 0.8f;
    }

    /// <summary>How long without a hit before a veteran in cover heals there, seconds [guess].</summary>
    private const float TuckedQuietS = 0.8f;

    /// <summary>Somebody can see to its wounds without its going anywhere: itself, or a teammate close by with a kit that is ready.</summary>
    internal bool CanBeHealedHere(Agent a, Vector2 position)
    {
        if (a.Gear is { } own && (Ready(own, GearEffect.Heal, GearUse.Self) >= 0 || Ready(own, GearEffect.Heal, GearUse.Ally) >= 0))
            return true;
        int count = Ctx.QueryNear(position, _tuning.Gear.HealerNearM);
        for (int i = 0; i < count; i++)
            if (_agentOfEntity[Ctx.Near[i]] is int k and >= 0 && _agents[k] is { Alive: true, Gear: { } gear } other && other != a && other.Team == a.Team
                && Ready(gear, GearEffect.Heal, GearUse.Ally) >= 0)
                return true;
        return false;
    }

    /// <summary>The first carried item with these effects and this use that has uses left and is ready; -1 for none.</summary>
    private int Ready(GearState g, GearEffect effect, GearUse use)
    {
        for (int i = 0; i < g.Carried.Count; i++)
        {
            CarriedGear c = g.Carried[i];
            if (c.Item.Use == use && (c.Item.Effects & ~g.Without & effect) != 0 && c.Left != 0 && _now >= c.ReadyAt)
                return i;
        }
        return -1;
    }

    /// <summary>Uses carried item <paramref name="k"/> on a target or at a point: the command goes out with this tick's controls.</summary>
    internal void Use(Agent a, GearState g, int k, uint target, Vector3? at)
    {
        CarriedGear c = g.Carried[k];
        ItemSpec spec = c.Item.Spec;
        g.Command = new CommandRecord
        {
            Slot = (ushort)a.Slot,
            Kind = CommandKind.UseItem,
            Id = (ushort)c.Item.Id,
            TargetEntity = target,
            X = at?.X ?? float.NaN,
            Y = at?.Y ?? float.NaN,
            Z = at?.Z ?? float.NaN,
        };
        g.HasCommand = true;
        if (c.Left > 0)
            c.Left--;
        c.ReadyAt = _now + spec.CooldownS;
        g.Carried[k] = c;
        g.BusyUntil = _now + MathF.Max(spec.UseS, 0.3f);
        g.BusyWith = c.Item.Effects;
        g.HealWantSince = double.NaN;
        if (target != 0 && target == a.EntityId)
            Stats.CountGearUse(GearUse.Self, c.Item.Effects & GearEffect.Heal); // a kit for others used on oneself
        else
            Stats.CountGearUse(c.Item.Use, c.Item.Effects);
        Ctx.RecordGear(a, "use", c.Item.Id, target, at, null, null);
    }

    // ---- Item 2: heal and revive a teammate  ----

    /// <summary>How long an assist or repair job is remembered through an interruption (a fight on the way), seconds [guess].</summary>
    private const double JobMemoryS = 12;

    /// <summary>How close a hurt, standing teammate must be, in sight, for a medic to notice [guess].</summary>
    private float HurtNoticedM => Scaled(25f);
    /// <summary>A standing teammate below this share of health is worth a heal [guess].</summary>
    private const float HurtShare = 0.6f;
    /// <summary>
    /// With K3 on (2026-11-29): a medic tends a hurt teammate sooner and
    /// from further, at every skill (support stays open to all) [guess].
    /// </summary>
    private const float TendShare = 0.72f;
    private float TendNoticedM => Scaled(35f);
    /// <summary>Gunfire within this of the patient in the last few seconds makes going there dangerous.</summary>
    private const float DangerS = 3f;
    private float DangerM => Ctx.ByGun(25f);

    /// <summary>
    /// Whether to go and help a teammate, and whom: a downed one (revive,
    /// when its kit can) before a hurt one (heal), the nearer the better, by
    /// how much of a medic this player is; going in while there is still
    /// shooting round the patient is for those with the nerve for it. Zero
    /// for a bot without a usable kit for others (and every bot without gear).
    /// </summary>
    private float AssistScore(Agent a, Vector2 position, out uint patient)
    {
        patient = 0;
        if (a.Gear is not { Forgot: false } g)
            return 0;
        int k = Ctx.AllyKit(g, ready: false);
        if (k < 0)
            return 0;
        GearEffect effects = g.Carried[k].Item.Effects & ~g.Without;
        bool canRevive = (effects & GearEffect.Revive) != 0, canHeal = (effects & GearEffect.Heal) != 0;
        Vector3 eye = Feet(a) + new Vector3(0, 0, EyeHeight);
        float best = 0;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (Ctx.EntitySeenTick[i] != _tick || e.Kind != EntityKind.Player || e.Team != a.Team || i == a.EntityIndex)
                continue;
            if (e.Id == a.Work.NoRouteEntity && _now < a.Work.NoRouteUntil)
                continue;
            bool downed = (e.Flags & EntityFlags.Downed) != 0;
            bool alive = (e.Flags & EntityFlags.Alive) != 0;
            float d = Vector2.Distance(position, new Vector2(e.X, e.Y));
            float urgency;
            float calloutFactor = Callouts.GetAssistCalloutFactor(a, e.Id, d, out bool calloutBypass, out float calloutMaxHp);
            if (calloutFactor <= 0f)
                continue;
            float maxAssistRange = calloutBypass ? MathF.Max(_tuning.Gear.DownedKnownM, CalloutT.HealReviveRangeM) : 0f;
            if (downed && canRevive)
            {
                bool squadmate = SameSquad(a, e.Id);
                if (d > MathF.Max(squadmate ? _tuning.Gear.SquadDownedKnownM : _tuning.Gear.DownedKnownM, maxAssistRange))
                    continue;
                urgency = 1f;
            }
            else if (alive && canHeal && e.Health != 255)
            {
                float healthCap = calloutBypass ? MathF.Max(Ctx.K3Off ? HurtShare : TendShare, calloutMaxHp) : (Ctx.K3Off ? HurtShare : TendShare);
                if (e.Health >= healthCap * 254)
                    continue;
                if (!calloutBypass && (d > (Ctx.K3Off ? HurtNoticedM : TendNoticedM) || !Nav.MapLineOfSight(eye, new Vector3(e.X, e.Y, e.Z + ChestHeight))))
                    continue;
                if (calloutBypass && d > CalloutT.HealReviveRangeM)
                    continue;
                urgency = 0.8f * (1f - e.Health / 254f);
            }
            else
                continue;
            // Anyone with a kit helps a teammate right beside them; going far for one is a medic's habit.
            float friend = a.Mind.EdgeOf(e.Id, RelationKind.Friend);
            if (_agentOfEntity[i] >= 0 && a.Social.Party >= 0 && _agents[_agentOfEntity[i]].Social.Party == a.Social.Party)
                friend = MathF.Max(friend, a.Social.ClanStack && IndividualityOn ? _tuning.Individuality.Tells.ClanStackFriend : PartySeedFriend);
            float score = urgency * (0.55f + 0.8f * g.Habits.Medic) * MathF.Max(0.1f, 1f - MathF.Pow(d / Scaled(90f), 1.5f))
                * g.Kit.Support * (a.Mind.Archetype == PlayArchetype.Medic ? 1.65f : 1f) * (1f + 1.8f * friend) * a.Mind.GrindAssistMult * calloutFactor;
            if (friend >= 0.45f && a.Mind.GoodFriends(e.Id)) // MindSystem.Chemistry.cs
                score *= 1.35f;
            if (HelpsSooner(a) is var sooner and not 1f) // ShooterModule.Tiers.cs
                score *= sooner;
            // Close by, and nobody known to stand over the body: a rescue to see through.
            GearTuning rescue = _tuning.Gear;
            bool sure = rescue.SureRescues && downed && d <= rescue.SureRescueM && BelievedEnemies(a, new Vector2(e.X, e.Y), OverBodyM, 3f) == 0;
            if (sure)
                score *= rescue.SureRescueWorth;
            if (Dangerous(a, new Vector2(e.X, e.Y)) && !(sure && FriendlySmokeNear(a.Team, new Vector2(e.X, e.Y), 0f)))
            {
                float nerve = friend > 0f ? Math.Clamp(g.Habits.UnderFire + 0.45f * friend, 0f, 1f) : g.Habits.UnderFire;
                score *= sure ? MathF.Max(nerve, rescue.SureRescueNerve) : nerve;
            }
            if (downed)
            {
                // Kill first, near not deep (as good medics do): an enemy it knows is standing over the
                // body is dealt with before the revive, and a body out among several enemies is left.
                // Only the reckless medic goes in anyway, and both often die [guess at the shares].
                Vector2 body = new(e.X, e.Y);
                float reckless = g.Habits.UnderFire;
                if (BelievedEnemies(a, body, OverBodyM, 3f) > 0)
                    score *= reckless * reckless;
                if (BelievedEnemies(a, body, DeepM, 8f) >= 2)
                    score *= 0.6f * reckless;
            }
            // A job begun is kept: a fight on the way interrupts it, it does not cancel it.
            if (a.Work.AssistEntity == e.Id && _now - a.Work.JobAt < _tuning.Gear.JobMemoryS)
                score *= sure ? rescue.SureRescueKeep : 1.8f;
            if (score > best)
            {
                best = score;
                patient = e.Id;
            }
        }
        return best;
    }

    /// <summary>
    /// a supporter puts a downed
    /// teammate at arm's length first, unless the enemy is on top of them.
    /// This is the kit's lean, not a skill decision (K3 is a separate order).
    /// </summary>
    private bool SupportGoesFirst(Agent a, Vector2 position, float nearestVisible, out uint patient)
    {
        patient = 0;
        if (SeesRescueThrough(a, position, nearestVisible, out patient))
            return true;
        if (a.Gear is not { } g || g.Kit.Role != KitRole.Supporter)
            return false;
        if (AssistScore(a, position, out patient) <= 0 || !_entityIndex.TryGetValue(patient, out int i))
            return false;
        ref EntityRecord e = ref _entities[i];
        if ((e.Flags & EntityFlags.Downed) == 0)
            return false;
        float d = Vector2.Distance(position, new Vector2(e.X, e.Y));
        return d <= 4f && nearestVisible >= 10f && BelievedEnemies(a, new Vector2(e.X, e.Y), OverBodyM, 3f) == 0;
    }

    /// <summary>
    /// A rescue goes on, or a medic sets out on one close by, with an enemy in sight (2026-12-27: any enemy in view, however far,
    /// ended it, and in a big fight there is always one). Not with one near either of them, and not while it is being hit.
    /// </summary>
    private bool SeesRescueThrough(Agent a, Vector2 position, float nearestVisible, out uint patient)
    {
        patient = 0;
        GearTuning t = _tuning.Gear;
        if (!t.SureRescues || a.Gear is not { Forgot: false } g || nearestVisible < t.SureRescueClearM || a.Combat.Suppression >= SuppressionPinned
            || _now - a.Combat.LastAttackedAt < t.SureRescueUnhitS || Ctx.AllyKit(g, ready: false) < 0)
            return false;
        if (AssistScore(a, position, out patient) <= 0 || !_entityIndex.TryGetValue(patient, out int i) || (_entities[i].Flags & EntityFlags.Downed) == 0)
            return false;
        // One it is on already, or a medic by habit: the more of one, the further it sets out.
        bool begun = a.Work.AssistEntity == patient && _now - a.Work.JobAt < t.JobMemoryS;
        float reach = begun ? t.SureRescueM : g.Kit.Role == KitRole.Supporter ? t.SureRescueM * g.Habits.Medic : 0f;
        Vector2 body = PositionOf(i);
        if (Vector2.DistanceSquared(position, body) > reach * reach || BelievedEnemies(a, body, OverBodyM, 3f) > 0)
            return false;
        Stats.RescuesSeenThrough++;
        return true;
    }

    /// <summary>An enemy this close to a downed body is "standing over it", metres; several this close put the body deep in their ground [guess, both].</summary>
    private const float OverBodyM = 10f, DeepM = 25f;
    /// <summary>This close to what it came to work on (a patient, a structure, a supply point) a player stops running and has eyes on it: the last few steps, the same on any map.</summary>
    private const float LastStepsM = 10f;
    /// <summary>And on the same floor: over or under it there is a walk still to go, with the eyes on that, metres.</summary>
    private const float LastStepsHighM = 2.5f;

    /// <summary>
    /// How many enemies this agent believes are within <paramref name="reach"/>
    /// of a place: seen now, or seen no longer than <paramref name="fresh"/>
    /// seconds ago, from where it last saw them.
    /// </summary>
    private int BelievedEnemies(Agent a, Vector2 at, float reach, float fresh)
    {
        int count = 0;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Perception.Tracks[t];
            if (track.State is not (TrackState.Visible or TrackState.Lost) || Finishing(a, track))
                continue;
            if (track.State == TrackState.Lost && _now - track.SeenAt >= fresh)
                continue;
            if (Vector2.DistanceSquared(track.Position, at) < reach * reach)
                count++;
        }
        return count;
    }

    /// <summary>Gunfire from the other side near a place lately, as heard: the shooting that downed someone may still be going on.</summary>
    internal bool Dangerous(Agent a, Vector2 at)
    {
        if (_now - a.Combat.LastAttackedAt < DangerS || a.Combat.Suppression > 2)
            return true;
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            if (_now - Ctx.ShotAt[i] > DangerS || !Ctx.Hostile[a.Team * 256 + _entities[i].Team])
                continue;
            if (Vector2.DistanceSquared(at, PositionOf(i)) < DangerM * DangerM)
                return true;
        }
        return false;
    }

    /// <summary>The patient's index while it still needs this bot (downed for a revive, or hurt and standing); -1 otherwise.</summary>
    private int PatientIndex(Agent a)
    {
        if (!_entityIndex.TryGetValue(a.Work.AssistEntity, out int i) || Ctx.EntitySeenTick[i] != _tick)
            return -1;
        ref EntityRecord e = ref _entities[i];
        bool downed = (e.Flags & EntityFlags.Downed) != 0, alive = (e.Flags & EntityFlags.Alive) != 0;
        return downed || alive && e.Health < 254 ? i : -1;
    }

    /// <summary>Steering toward the patient (Travel's refresh, Goal.Assist).</summary>
    private bool AssistSteer(Agent a, Vector2 position)
    {
        int i = PatientIndex(a);
        if (i < 0)
            return false;
        // A body down against a wall lies where routes cannot end: aim for the walkable spot nearest it.
        Vector3 to = new(PositionOf(i), _entities[i].Z);
        if (Nav.MapSnapToFloor(to, out Vector3 floor))
            to = floor;
        Vector2 at = Flat(to);
        if (a.Nav.PathGoal != at && Vector2.DistanceSquared(a.Nav.PathGoal, at) > 4f)
        {
            a.Nav.Path.Clear();
            a.Nav.HuntFlow = null;
        }
        if (RouteTo(a, position, at, to.Z))
            return true;
        a.Work.NoRouteEntity = a.Work.AssistEntity; // no way there: leave them a while
        a.Work.NoRouteUntil = _now + 6;
        return false;
    }

    /// <summary>
    /// The assist skill: run to the patient (Travel), then, within the kit's
    /// reach and in sight, stop, look down at them, take a beat, and use the
    /// kit on them. A revive or heal through a wall is not possible: the
    /// game wants sight [wiki], and so does this.
    /// </summary>
    internal void Assist(Agent a, ref EntityRecord me, Vector2 position)
    {
        int i = PatientIndex(a);
        GearState? g = a.Gear;
        int k = g is null ? -1 : Ctx.AllyKit(g, ready: false);
        if (i < 0 || g is null || k < 0)
        {
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
            return;
        }
        ref EntityRecord patient = ref _entities[i];
        Vector2 at = new(patient.X, patient.Y);
        bool downed = (patient.Flags & EntityFlags.Downed) != 0;
        Vector3 body = new(at, patient.Z + (downed ? 0.3f : ChestHeight));
        float reach = MathF.Max(1f, g.Carried[k].Item.Spec.ReachM);
        float d = Vector2.Distance(position, at);
        bool sees = Nav.MapLineOfSight(new Vector3(position, me.Z + EyeHeight), body);
        if (d > reach * 0.8f || !sees)
        {
            a.Work.AssistAtSince = double.NaN;
            Travel(a, ref me, position);
            a.Intent.HasLook = true;
            if (d < LastStepsM)
            {
                a.Intent.LookPoint = body; // eyes on the patient for the last few steps
                a.Intent.Sprint = false;
            }
            return;
        }
        // There: stop, eyes on them, a beat, then the kit.
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = false;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = body;
        a.Nav.StuckReference = position;
        a.Nav.StuckCheckAt = _now + 1;
        if (double.IsNaN(a.Work.AssistAtSince))
            a.Work.AssistAtSince = _now;
        if (_now - a.Work.AssistAtSince < 0.25f + 0.5f * g.Habits.HealHesitation || _now < g.Carried[k].ReadyAt || g.Busy(_now))
            return;
        Use(a, g, k, patient.Id, null);
        Callouts.MarkCalloutAnswered(a, patient.Id, downed ? CalloutKind.NeedRevive : CalloutKind.NeedHeal);
        if (downed)
            Stats.Revives++;
        else
        {
            Stats.AllyHeals++;
            Mind.Relate(a, patient.Id, AllyHealFriend, 0, 0, default, 0);
            if (_agentOfEntity[i] >= 0)
            {
                Agent healedAgent = _agents[_agentOfEntity[i]];
                Mind.Relate(healedAgent, a.EntityId, AllyHealFriend, 0, 0, default, 0);
                Mind.TriggerThankYou(healedAgent, a.EntityId);
                Callouts.ScheduleThanks(healedAgent, a.EntityId);
            }
        }
        SetGoal(a, Goal.None);
        a.NeedsDecision = true;
    }

    /// <summary>A revive/heal builds friendship both ways [guess].</summary>
    private const float ReviveFriend = 0.20f, AllyHealFriend = 0.20f;

    /// <summary>A revive event (A patient, B medic): the patient's next coming back to life (Ingest) is a revive, not a spawn; and the two like each other a bit more.</summary>
    internal void OnRevive(ref EventRecord e)
    {
        Agent? patient = _entityIndex.TryGetValue(e.A, out int p) && _agentOfEntity[p] >= 0 ? _agents[_agentOfEntity[p]] : null;
        Agent? medic = _entityIndex.TryGetValue(e.B, out int m) && _agentOfEntity[m] >= 0 ? _agents[_agentOfEntity[m]] : null;
        if (patient is not null)
        {
            patient.Work.RevivePending = true;
            patient.Social.LastReviverEntity = e.B;
            if (e.B != 0)
                Mind.Relate(patient, e.B, ReviveFriend, 0, 0, default, 0);
        }
        if (medic is not null && e.A != 0)
            Mind.Relate(medic, e.A, ReviveFriend, 0, 0, default, 0);
        Mind.TrackReviveStats(e.B);
    }

    /// <summary>
    /// Got back up where it fell: no spawn beat, no new loadout, its gear
    /// as it was ("the same amount of ammo/equipment as when they died"
    /// [a game's wiki]). A short beat to get its bearings [guess].
    /// </summary>
    internal void OnAgentRevived(Agent a)
    {
        uint reviver = a.Social.LastReviverEntity;
        a.Social.LastReviverEntity = 0;
        a.Work.RevivePending = false;
        Stats.RevivesReceived++;
        Mind.Feel(a, "picked up again", anger: -0.3f * a.Mind.Anger, fear: -0.4f * a.Mind.Fear, pride: 0.12f); // MindSystem.Feelings.cs
        a.Spawn.BeatUntil = _now + Math.Clamp(0.7 + 0.15 * a.Mind.PatienceTrait, 0.3, 1.5);
        a.Spawn.ReadyUntil = a.Spawn.BeatUntil;
        a.Spawn.LastZ = _entities[a.EntityIndex].Z;
        a.Spawn.Yaw = a.Spawn.LookYaw = _entities[a.EntityIndex].Yaw;
        a.Spawn.LookPitch = a.Hands.EyeLine;
        a.Spawn.LookUntil = a.Spawn.BeatUntil;
        if (a.Gear is { } g)
        {
            g.BusyUntil = 0;
            g.HealWantSince = double.NaN;
        }
        Mind.TriggerThankYou(a, reviver);
        Callouts.ScheduleThanks(a, reviver);
    }

    // ---- Item 3: repair  ----

    /// <summary>For tests: where the bot in a slot goes to work the structure with this objective id.</summary>
    internal Vector3 WorkPlaceById(int slot, int id) => WorkPlace(_agents.First(a => a.Slot == slot), _repairs[RepairSiteByObjectiveId(id)]);

    /// <summary>
    /// Where to work a structure from when the floor nearest it does not join the map (2026-12-22): a
    /// bunker's own floor lies inside its solid walls, so every walk to mend one failed and none was ever
    /// rebuilt, live or simulated. Places on the open ground round it within the game's reach. Null when
    /// the nearest floor joins, or nothing round it does.
    /// </summary>
    private Vector3[]? PlacesRound(Vector2 at, float height, float radius, Vector3 stand, int home)
    {
        if (_map.Nav is null || _sites.Length == 0 || Connected(stand))
            return null;
        List<Vector3> found = [];
        for (int k = 0; k < 16; k++)
        {
            (float sin, float cos) = MathF.SinCos(k * MathF.PI / 8f);
            foreach (float share in (ReadOnlySpan<float>)[0.65f, 0.75f, 0.85f])
            {
                Vector2 want = at + new Vector2(cos, sin) * radius * share;
                if (Nav.MapSnapToFloor(new Vector3(want, height), out Vector3 floor) && Vector2.DistanceSquared(Flat(floor), want) < 0.25f
                    && MathF.Abs(floor.Z - height) <= 3f && Nav.MapStandable(floor) && Connected(floor))
                {
                    found.Add(floor);
                    break;
                }
            }
        }
        if (found.Count == 0)
            return null;
        Vector2 enemy = NearestEnemySpawn((byte)home, at);
        return [.. found.OrderByDescending(p => Vector2.DistanceSquared(Flat(p), enemy))];
    }

    /// <summary>Where this bot goes to work a structure: its own of the places round it, on the sheltered side to mend or make safe its side's, on the near side to blow up the other's.</summary>
    private Vector3 WorkPlace(Agent a, in RepairSiteState r)
    {
        if (r.Round is not { Length: > 0 } round)
            return new Vector3(r.Stand, r.StandZ);
        float u = a.Mind.OwnUnit("work_place", r.Id) * 0.5f + (r.Home == a.Team ? 0f : 0.5f);
        return round[Math.Min((int)(u * round.Length), round.Length - 1)];
    }

    internal void SetRepairs(ObjectivesMessage message)
    {
        List<RepairSiteState> list = [];
        foreach (ObjectiveInfo o in message.Objectives)
        {
            if (o.Tool != "repair")
                continue;
            Vector2 at = new(o.X, o.Y);
            float radius = MathF.Max(0.5f, o.Radius);
            (Vector2 stand, float standZ, bool reachable) = StandFor(at, o.Z, radius);
            list.Add(new RepairSiteState
            {
                Id = o.Id, Position = at, Stand = stand, StandZ = standZ, Reachable = reachable, Height = o.Z, Radius = radius,
                Owner = o.OwnerTeam, Home = o.OwnerTeam, Integrity = o.Progress, BrokeAt = o.Progress < 1 ? _now : double.NaN,
                Value = o.Value ?? 0.5f,
                Squads = o.Squads is { } squads ? [.. squads] : null,
                Round = PlacesRound(at, o.Z, radius, new Vector3(stand, standZ), o.OwnerTeam),
            });
        }
        _repairs = [.. list];
        _strikeRefusals.Clear();
        Nav.FirstLine.Clear();
    }

    internal void OnRepairEvent(int id, int owner, float integrity)
    {
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (r.Id != id)
                continue;
            bool wasArmed = Armed(r);
            NoteStrikesReopen(r, owner, integrity);
            if (r.Integrity >= 1 && integrity < 1)
                r.BrokeAt = _now;
            if (integrity < 1)
                r.Home = owner; // down or being repaired: it is its own side's (ShooterModule.Armour.cs)
            r.Owner = owner;
            r.Integrity = integrity;
            if (!wasArmed && Armed(r))
                HearArmed(r.Home);
        }
    }

    /// <summary>
    /// Whether to go and repair one of the team's broken structures, and
    /// which: an engineer at heart goes further and sooner; nobody starts the
    /// instant a thing breaks (a person has to notice and decide: a few
    /// seconds to a quarter of a minute, by persona [guess]); a structure
    /// someone is fighting over is for those with the nerve for it. Zero
    /// without a repair tool (and for every bot without gear).
    /// </summary>
    private float RepairScore(Agent a, Vector2 position, out int structure)
    {
        structure = -1;
        if (_repairs.Length == 0 && _vehicleList.Count == 0 || a.Gear is not { Forgot: false } g || ToolIndex(g, GearEffect.Repair) < 0)
            return 0;
        float notice = a.Mind.Own("repair_notice", 3f, 15f) * (1.3f - 0.6f * g.Habits.Engineer);
        float best = 0;
        // A scout goes further for its side's downed structures, and into the fight (ShooterModule.Structures.cs).
        bool scout = IsScout(a);
        float reach = StructureRepairRange * (scout ? ScoutReach : 1f) * PlanRepairReach(a);
        int marked = MarkedStructureFor(a);
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            bool current = a.Goal == Goal.Repair && a.Objectives.RepairSite == i;
            float calloutFactor = Callouts.GetRepairCalloutFactor(a, i, out bool calloutBypass);
            if (r.Owner != a.Team || r.Integrity >= 1 || !r.Reachable || (!calloutBypass && !current && _now - r.BrokeAt < (i == marked ? 0 : notice))
                || i == a.Work.NoRouteSite && _now < a.Work.NoRouteUntil || RepairNoRoute(a, i))
                continue;
            float d = Vector2.Distance(position, r.Stand);
            if (d > reach && i != marked && !calloutBypass && !current)
                continue;
            // Anyone carrying a kit fixes their side's thing nearby; going far for it is an engineer's habit.
            float score = (0.55f + 0.8f * g.Habits.Engineer) * (1.1f - 0.4f * r.Integrity) * MathF.Max(0.15f, 1f - MathF.Pow(d / (reach * 1.1f), 1.5f))
                * g.Kit.Support * (a.Mind.Archetype == PlayArchetype.Gearhead ? 1.65f : 1f) * calloutFactor;
            // What it is worth, and whether it is where the fight is (2026-12-03).
            float front = FrontWeight(a.Team, i);
            score *= ValueWeight(r.Value) * front;
            if (Nav.IsBarrierObjective(r.Id) && front > 1f)
                score *= 1.4f;
            if (Vehicles.IdlePost(r)) // mending what guards nothing (VehicleRacingModule.Guns.cs)
                score *= Vehicles.IdlePostWork(a, PlanKind.Fix);
            // Its own squad's area first (ShooterModule.Lanes.cs).
            score *= LaneWeight(a, r.Squads);
            if (i == marked)
                score *= MarkedBoost;
            if (Dangerous(a, r.Position))
                score *= scout ? MathF.Max(g.Habits.UnderFire, ScoutNerve) : g.Habits.UnderFire;
            // A structure left down pulls harder the longer it stays down: the side notices it is
            // still out (a mortar battery down means no strikes). Live 2026-12-01: a battery
            // blown in ground the other side held was set off for, the repairers died on the way,
            // and with spawns 120-200 m off nobody chose it again for 45 minutes [guess at the rate].
            if (!double.IsNaN(r.BrokeAt))
                score *= 1f + Math.Clamp((float)(_now - r.BrokeAt - StructureDownS) / StructureDownS / 2f, 0f, StructureUrgencyMax - 1f);
            if (a.Objectives.RepairSite == i && _now - a.Work.JobAt < _tuning.Gear.JobMemoryS)
                score *= 1.8f;
            score *= a.Mind.GrindRepairMult * PlanRepairMult(a); // a repair grinder (MindSystem.Agendas.cs), or its plan (ShooterModule.Plans.cs)
            // At it already: a repair begun is finished (only a fight, above Decide's choices, breaks it off).
            if (a.Goal == Goal.Repair && a.Objectives.RepairSite == i && _now - a.Work.RepairWorkAt < 1)
                score *= 3f;
            if (score > best)
            {
                best = score;
                structure = i;
            }
        }
        // Its side's damaged vehicles too (ShooterModule.Armour.cs).
        if (_vehicleList.Count > 0 && VehicleRepairScore(a, g, position, out int vehicle) is float v && v > best)
        {
            best = v;
            structure = vehicle;
        }
        return best;
    }

    private bool RepairSteer(Agent a, Vector2 position)
    {
        if (a.Objectives.RepairSite >= VehicleSiteBase)
            return VehicleRepairSteer(a, position);
        if (a.Objectives.RepairSite < 0 || a.Objectives.RepairSite >= _repairs.Length)
            return false;
        ref RepairSiteState r = ref _repairs[a.Objectives.RepairSite];
        Vector3 place = WorkPlace(a, r);
        // A repair is worked from wherever one touches the thing: its own barrier may be run into, no other.
        if (RouteTo(a, position, Flat(place), place.Z, toWorkOn: r.Id))
            return true;
        NoteRepairNoRoute(a, a.Objectives.RepairSite); // no way there: leave it a while
        return false;
    }

    /// <summary>[guess] The first wait after finding no way to a repair site, and the factor it grows by each time running, to at most the cap.</summary>
    private const float RepairNoRouteFirstS = 10f, RepairNoRouteGrowth = 3f, RepairNoRouteMaxS = 90f;

    /// <summary>Whether a repair site (a structure's index, or <see cref="WorldContext.VehicleSiteBase"/> + a vehicle's) is left alone for now: no way to it lately.</summary>
    private bool RepairNoRoute(Agent a, int site)
    {
        for (int i = 0; i < a.Work.RepairNoRouteSite.Length; i++)
            if (a.Work.RepairNoRouteSite[i] == site)
                return _now < a.Work.RepairNoRouteUntil[i];
        return false;
    }

    /// <summary>No way to a repair site: it is left alone 10 s, then 30, then 90 if it keeps happening; the memory holds four sites, the stalest given up first.</summary>
    private void NoteRepairNoRoute(Agent a, int site)
    {
        int slot = -1, oldest = 0;
        for (int i = 0; i < a.Work.RepairNoRouteSite.Length; i++)
        {
            if (a.Work.RepairNoRouteSite[i] == site)
            {
                slot = i;
                break;
            }
            if (a.Work.RepairNoRouteUntil[i] < a.Work.RepairNoRouteUntil[oldest])
                oldest = i;
        }
        if (slot < 0)
        {
            slot = oldest;
            a.Work.RepairNoRouteSite[slot] = site;
            a.Work.RepairNoRouteStrikes[slot] = 0;
        }
        int strikes = Math.Min(a.Work.RepairNoRouteStrikes[slot] + 1, 8);
        a.Work.RepairNoRouteStrikes[slot] = (byte)strikes;
        a.Work.RepairNoRouteUntil[slot] = _now + MathF.Min(RepairNoRouteMaxS, RepairNoRouteFirstS * MathF.Pow(RepairNoRouteGrowth, strikes - 1));
        Stats.RepairNoRoutes++;
    }

    /// <summary>
    /// Stuck on the way to a structure or a vehicle to mend, or to a charge: the way is looked for again from where it
    /// stands; three times running and the job is left alone a while. Live 2026-12-28, three stood 40 s against a gate one of them had just mended.
    /// </summary>
    private void WorkTripStuck(Agent a)
    {
        a.Nav.Path.Clear();
        a.Nav.HuntFlow = null;
        if (a.Nav.StuckRun < 3)
            return;
        if (a.Goal == Goal.Repair)
        {
            a.Work.RepairStandFor = 0;
            if (a.Objectives.RepairSite >= 0)
                NoteRepairNoRoute(a, a.Objectives.RepairSite);
            a.Objectives.RepairSite = -1;
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
        }
        else if (double.IsNaN(a.Objectives.ChargeWorkSince))
        {
            (a.Work.NoRouteSite, a.Work.NoRouteUntil) = (a.Objectives.ChargeSite, _now + 20);
            Stats.ChargesUnreached++;
            EndCharge(a);
        }
        else
            return;
        a.Nav.StuckRun = 0;
        Stats.WorkTripsGivenUp++;
    }

    /// <summary>
    /// The repair skill: to the structure (Travel), then stand at it holding
    /// the repair tool on it, eyes on it, until it is whole; the gun stays
    /// down meanwhile (the hands are on the tool), as a person repairing is
    /// "highly vulnerable" [wiki].
    /// </summary>
    internal void RepairSkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.Objectives.RepairSite >= VehicleSiteBase && a.Gear is { } kit && ToolIndex(kit, GearEffect.Repair) >= 0)
        {
            VehicleRepairSkill(a, ref me, position);
            return;
        }
        if (a.Objectives.RepairSite < 0 || a.Objectives.RepairSite >= _repairs.Length || a.Gear is null || ToolIndex(a.Gear, GearEffect.Repair) < 0)
        {
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
            return;
        }
        ref RepairSiteState r = ref _repairs[a.Objectives.RepairSite];
        if (r.Integrity >= 1 || r.Owner != a.Team)
        {
            SetGoal(a, Goal.None);
            a.Objectives.RepairSite = -1;
            a.NeedsDecision = true;
            return;
        }
        float d = Vector2.Distance(position, r.Position);
        if (d > r.Radius * 0.9f && Vector2.Distance(position, r.Stand) > 1f && !Nav.TouchesBarrier(r.Id, Feet(a)))
        {
            Travel(a, ref me, position);
            if (d < LastStepsM && MathF.Abs(r.Height - me.Z) < LastStepsHighM)
            {
                a.Intent.HasLook = true;
                a.Intent.LookPoint = new Vector3(r.Position, r.Height + 1f);
                a.Intent.Sprint = false;
            }
            return;
        }
        if (RepairStalled(a, a.Objectives.RepairSite, r.Integrity))
            return;
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = false;
        a.Intent.Fire = false;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = new Vector3(r.Position, r.Height + 1f);
        a.Intent.UseItem = true;
        if (Ctx.BitCrouch != 0)
            a.Intent.Crouch = true;
        a.Work.RepairWorkAt = _now;
        a.Nav.StuckReference = position;
        a.Nav.StuckCheckAt = _now + 1;
        Stats.RepairTicks++;
        Callouts.MarkCalloutAnswered(a, 0, CalloutKind.NeedRepair);
    }

    /// <summary>How long a repair may be worked with nothing gained before it is given up, and for how long, s [guess].</summary>
    private const float RepairStallS = 10f, RepairStallLeaveS = 45f;

    /// <summary>
    /// Whether the repair at work has made no progress for <see cref="RepairStallS"/>:
    /// the body is not taking it (live 2026-12-05: a bunker's gun 4.6 m up
    /// inside the bunker, out of the body's reach from the ground, "repaired" by
    /// bots standing at it for the last four minutes of the match:
    /// "all the bots just sitting there doing nothing"). Then it is left alone
    /// for a while, as one with no way to it, and the bot thinks again.
    /// </summary>
    private bool RepairStalled(Agent a, int site, float health)
    {
        bool fresh = a.Work.RepairWatchSite != site || _now - a.Work.RepairWorkAt > 1;
        if (fresh || health > a.Work.RepairWatchHealth + 0.001f)
        {
            a.Work.RepairWatchSite = site;
            a.Work.RepairWatchHealth = health;
            a.Work.RepairWatchAt = _now;
            return false;
        }
        if (_now - a.Work.RepairWatchAt < RepairStallS)
            return false;
        a.Work.NoRouteSite = site;
        a.Work.NoRouteUntil = _now + RepairStallLeaveS;
        a.Work.RepairWatchSite = -1;
        SetGoal(a, Goal.None);
        a.Objectives.RepairSite = -1;
        a.NeedsDecision = true;
        Stats.RepairsStalled++;
        return true;
    }

    // ---- Giving up while downed (2026-11-22) ----

    /// <summary>How close the next wave must be to give up for it, s [guess]; how near a teammate who can revive must be to wait for them [guess].</summary>
    private const float WaveCloseS = 5f;
    private float MedicNearM => Scaled(40f);
    /// <summary>[guess] Someone running to it who can be there within this many seconds is waited for, wave or no wave.</summary>
    private const float ComingS = 6f;

    /// <summary>Downed phase handler (MindSystem.Lifecycle.cs routes "downed" here).</summary>
    internal void OnDownedPhase(PhaseMessage phase)
    {
        if (phase.Slot is not int slot || slot < 0 || slot >= Ctx.AgentBySlot.Length || Ctx.AgentBySlot[slot] is not { } a)
            return;
        a.Work.DownedAt = _now;
        a.Work.WaveAt = phase.RespawnInS is float s ? _now + s : double.NaN;
        a.Work.GaveUp = a.Work.WaitedForMedic = false;
        a.Work.DownedThinkAt = _now + a.Mind.Own("downed_think", 1f, 3f);
    }

    /// <summary>
    /// Downed: after a short think (1–3 s by persona [guess]) it gives up
    /// when its team's next wave is close, or when no teammate who could
    /// revive it is near, as people played: "give up when downed if
    /// respawn timer is close to spawning or if not a single medic is
    /// near". Otherwise it waits, and thinks again every second (the wave
    /// comes closer, a medic leaves). Somebody already running to it and a few
    /// seconds away is waited for even then: live 2026-12-26 half of the downed
    /// were gone in 2.5 s, and three rescues in four ended with nobody left to
    /// rescue. Holds give_up once it decides.
    /// </summary>
    internal void DownedThink(Agent a, ActFrame act)
    {
        if (double.IsNaN(a.Work.DownedAt))
        {
            // Never told (a body without the downed phase): think from now, wave unknown.
            a.Work.DownedAt = _now;
            a.Work.DownedThinkAt = _now + a.Mind.Own("downed_think", 1f, 3f);
        }
        if (!a.Work.GaveUp && _now >= a.Work.DownedThinkAt)
        {
            bool waveClose = !double.IsNaN(a.Work.WaveAt) && a.Work.WaveAt - _now <= WaveCloseS;
            bool coming = RescuerComing(a);
            if (!coming && (waveClose || !ReviverNear(a)))
            {
                a.Work.GaveUp = true;
                Stats.GaveUp++;
                if (waveClose)
                    Stats.GaveUpForWave++;
            }
            else
            {
                if (!a.Work.WaitedForMedic)
                    Stats.WaitedForMedic++;
                a.Work.WaitedForMedic = true;
                a.Work.DownedThinkAt = _now + 1;
            }
        }
        a.Motor.Sent = new ActRecord { Slot = (ushort)a.Slot, FromTick = _tick, Held = a.Work.GaveUp ? Ctx.BitGiveUp : 0 };
        act.Add(a.Motor.Sent);
        a.Motor.SentNeutral = !a.Work.GaveUp;
    }

    /// <summary>
    /// A teammate near who could get it up: a bot carrying a kit that
    /// revives (and not having forgotten it), or one already on its way to
    /// it, or a living person on its team. A person's kit isn't known here,
    /// so any person near counts, as a downed player waits for a teammate
    /// who might be a medic; it still gives up when the wave is close.
    /// Until 2026-12-17 people did not count, and a bot downed among people
    /// gave up within 1–3 s, before anyone could revive it (owner: "I can't
    /// revive bots").
    /// </summary>
    private bool ReviverNear(Agent a)
    {
        Vector2 at = PositionOf(a.EntityIndex);
        foreach (Agent o in _agents)
        {
            if (o == a || !o.Alive || o.Team != a.Team || o.EntityIndex < 0 || o.Gear is not { Forgot: false } g
                || Vector2.Distance(PositionOf(o.EntityIndex), at) > MedicNearM)
                continue;
            if (o.Goal == Goal.Assist && o.Work.AssistEntity == a.EntityId)
                return true;
            if (Ctx.AllyKit(g, ready: false) is int k and >= 0 && (g.Carried[k].Item.Effects & ~g.Without & GearEffect.Revive) != 0)
                return true;
        }
        return PersonNear(a.Team, at, MedicNearM);
    }

    /// <summary>Whether a teammate has set out to get it up and can be there within <see cref="ComingS"/>.</summary>
    private bool RescuerComing(Agent a)
    {
        Vector2 at = PositionOf(a.EntityIndex);
        float reach = Ctx.SprintMs * ComingS;
        foreach (Agent o in _agents)
        {
            if (o.Goal == Goal.Assist && o.Work.AssistEntity == a.EntityId && o.Alive && o.Team == a.Team && o.EntityIndex >= 0
                && Vector2.Distance(PositionOf(o.EntityIndex), at) <= reach)
                return true;
        }
        return false;
    }

    /// <summary>Whether a living person (not a bot) of <paramref name="team"/> is within <paramref name="range"/> of <paramref name="at"/>.</summary>
    private bool PersonNear(int team, Vector2 at, float range)
    {
        foreach ((uint id, PlayerIdentity _) in Ctx.Players)
        {
            if (!_entityIndex.TryGetValue(id, out int hi) || _agentOfEntity[hi] >= 0)
                continue;
            ref EntityRecord h = ref _entities[hi];
            if (h.Team == team && (h.Flags & EntityFlags.Alive) != 0 && Vector2.Distance(PositionOf(hi), at) <= range)
                return true;
        }
        return false;
    }

    /// <summary>Puts this tick's gear command, if any, beside the controls.</summary>
    internal static void EmitGear(Agent a, ActFrame act)
    {
        if (a.Gear is not { HasCommand: true } g)
            return;
        act.AddCommand(g.Command);
        g.HasCommand = false;
    }
}
