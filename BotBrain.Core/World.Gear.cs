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
public sealed partial class World
{
    private Dictionary<int, GearItem> _gear = [];
    /// <summary>Guns (items with no use) by id, with their class, for the loadout choice.</summary>
    private readonly Dictionary<int, string> _gunClass = [];
    /// <summary>Every manifest item by id, for the kit profile's range/class/effects.</summary>
    private readonly Dictionary<int, ItemSpec> _items = [];

    private void ReadGear(Manifest manifest)
    {
        _gear = GearItem.FromManifest(manifest);
        _items.Clear();
        foreach (ItemSpec spec in manifest.Items)
        {
            _items[spec.Id] = spec;
            if (!_gear.ContainsKey(spec.Id))
                _gunClass[spec.Id] = spec.Class;
        }
    }

    /// <summary>What a kit with only a gun good to <paramref name="reach"/> metres would make of this player.</summary>
    internal KitRole KitRoleForTest(Agent a, float reach)
    {
        const int id = ushort.MaxValue;
        _items[id] = new ItemSpec { Id = id, Class = "lmg", RangeM = [5, reach] };
        KitRole role = KitOf(a, new ChoiceOption { Items = [id] }).Role;
        _items.Remove(id);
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
            if (!_items.TryGetValue(id, out ItemSpec? spec))
                continue;
            if (string.IsNullOrEmpty(spec.Use) && spec.RangeM.Length >= 2
                && (primary is null || spec.RangeM[1] > primary.RangeM[1]))
                primary = spec;
            if (_gear.TryGetValue(id, out GearItem? item)
                && (item.Effects & (GearEffect.Heal | GearEffect.Revive | GearEffect.Repair)) != 0
                && item.Use is GearUse.Ally or GearUse.Structure)
                support = true;
        }
        if (primary is null)
            return support ? new KitProfile(KitRole.Supporter, 0f, 0.95f, 1.1f, 0.65f, 1.7f, true) : KitProfile.Neutral;

        float minR = primary.RangeM[0], maxR = primary.RangeM[1];
        bool longRange = maxR >= ByGun(120f);
        bool closeRange = maxR <= ByGun(40f);
        // A shooter who likes the spot (patient, a camper) sits; the other
        // repositions. Both are the research's snipers [guess].
        bool sitting = a.P.Camper >= 0.5f || a.P.Patience >= 0.6f;
        bool breacher = a.P.Archetype is PlayArchetype.Breacher or PlayArchetype.Medic or PlayArchetype.Gearhead
            || a.P.Cast == CastKind.Holder || a.P.Follows > 0.6f || a.P.Obedience > 0.75f;
        bool atHome = longRange
            ? a.P.Archetype is PlayArchetype.Camper or PlayArchetype.Menace || a.P.Cast == CastKind.Holder
            : !closeRange || a.P.Archetype is PlayArchetype.Rusher or PlayArchetype.Duelist or PlayArchetype.Flanker or PlayArchetype.Breacher
                || a.P.Cast is CastKind.Rusher or CastKind.StatPadder;
        float fit = atHome ? 1f : 0.65f;

        KitRole role;
        float range, camp, objective, hunt, supportMult;
        bool mobile = true;
        if (longRange)
        {
            role = KitRole.Marksman;
            range = Math.Clamp(maxR * 0.6f, ByGun(45f), 95f);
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
        Habits = GearHabits.Of(a.P, _k3Off ? 0f : a.P.Savvy),
        // Its own stream, so gear draws shift nothing older skills read.
        Rng = new Rng(a.P.Seed ^ 0x6EA2C0DEUL),
    };

    /// <summary>
    /// A choice from the body. For "loadout": keep the last loadout most
    /// times (people mostly do), otherwise pick one weighted by how well it
    /// suits this player. Returns the reply to send, or null.
    /// </summary>
    public ChoiceReply? OnChoice(ChoiceMessage choice)
    {
        if (choice.Kind == "spawn_point")
            return OnSpawnChoice(choice); // World.SpawnChoice.cs
        if (choice.Kind is "vote" or "ready" or "rematch")
            return OnLifecycleChoice(choice); // World.Lifecycle.cs
        if (choice.Kind != "loadout" || choice.Options.Count == 0)
            return null;
        Agent? a = choice.Slot >= 0 && choice.Slot < _agentBySlot.Length ? _agentBySlot[choice.Slot] : null;
        if (a is null)
            return null;
        GearState g = a.Gear ??= NewGear(a);
        g.Offered = choice.Options;
        int pick;
        float loyalty = a.Mood is Mood.Reckless or Mood.Sulky ? g.Habits.LoadoutLoyalty * 0.25f : g.Habits.LoadoutLoyalty;
        bool counterAdapting = a.NemesisCounterEntity != 0
            && (a.NemesisLongRangeKills >= 2 || a.NemesisVehicleKills >= 2)
            && EdgeOf(a, a.NemesisCounterEntity, RelationKind.Anger) >= StrongAnger
            && (a.P.Skill >= 0f || a.Mood == Mood.Reckless);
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
            RecordGear(a, "loadout", -1, 0, null, choice.Options[pick].Items, choice.Options[pick].Label);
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
        PlayArchetype arch = a.P.Archetype;
        GearEffect without = Without(option);
        bool heals = false;
        foreach (int id in option.Items)
        {
            if (_gunClass.TryGetValue(id, out string? gun))
            {
                w *= gun switch
                {
                    "sniper" => arch == PlayArchetype.Camper ? 5.0f : arch is PlayArchetype.Rusher or PlayArchetype.Breacher ? 0.15f : 0.3f + 0.6f * a.P.Camper,
                    "lmg" => arch == PlayArchetype.Menace ? 4.5f : arch == PlayArchetype.Gearhead ? 2.0f : 0.5f,
                    "shotgun" or "smg" => arch == PlayArchetype.Rusher ? 3.5f : arch == PlayArchetype.Breacher ? 2.5f : arch == PlayArchetype.Camper ? 0.2f : 1.0f,
                    _ => arch == PlayArchetype.Camper ? 0.5f : 1.5f,
                };
                if (a.Mood == Mood.Reckless)
                    w *= gun is "shotgun" or "smg" ? 3.0f : gun == "launcher" ? 2.5f : gun == "sniper" ? 0.2f : 1.0f;
                else if (a.Mood == Mood.Sulky)
                    w *= gun == "sniper" ? 3.5f : gun == "lmg" ? 2.0f : gun is "shotgun" or "smg" ? 0.3f : 1.0f;
                continue;
            }
            if (!_gear.TryGetValue(id, out GearItem? item))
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
                w *= (0.6f + h.Thrower) * (a.Mood == Mood.Reckless || arch == PlayArchetype.Menace ? 2.5f : 1f);
            else if (item.Use == GearUse.AimFire && (effects & GearEffect.Blast) != 0)
                w *= a.Mood == Mood.Reckless ? 2.5f : arch == PlayArchetype.Menace ? 1.8f : 1f;
            else if ((effects & GearEffect.Smoke) != 0)
                w *= 0.7f + 0.6f * h.Smoker;
            else if (item.Use == GearUse.Self && (effects & GearEffect.Heal) != 0)
                w *= _tuning.Gear.HealKitPull;
        }
        // Veterans want a way to patch themselves up in the kit (a kit for others
        // heals its carrier too, SelfHeal); rookies don't think about it [guess:
        // a veteran at Savvy 0.6 weighs a healing kit about twice a kit without].
        if (heals && !_k3Off)
            w *= 1f + 1.6f * a.P.Savvy;
        if (a.NemesisCounterEntity != 0 && EdgeOf(a, a.NemesisCounterEntity, RelationKind.Anger) >= StrongAnger
            && (a.P.Skill >= 0f || a.Mood == Mood.Reckless))
        {
            if (a.NemesisLongRangeKills >= 2)
            {
                bool hasCounter = option.Items.Any(id =>
                    (_gunClass.TryGetValue(id, out string? gcls) && gcls == "sniper")
                    || (_gear.TryGetValue(id, out GearItem? it) && (it.Effects & ~without & GearEffect.Smoke) != 0));
                if (hasCounter)
                    w *= 2.2f;
            }
            if (a.NemesisVehicleKills >= 2)
            {
                bool hasAv = option.Items.Any(id =>
                    (_gunClass.TryGetValue(id, out string? gcls) && gcls == "launcher")
                    || (_gear.TryGetValue(id, out GearItem? it) && (it.Effects & ~without & GearEffect.Blast) != 0 && it.Use is GearUse.AimFire or GearUse.Throw));
                if (hasAv)
                    w *= 2.5f;
            }
        }
        return MathF.Max(w, 0.01f);
    }

    /// <summary>
    /// How far a carrier of a repair item goes to its side's broken structure,
    /// metres (200 until 2026-12-02: a side's spawns on MAG's Valor are 120-200 m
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
        // Posts that guard nothing are no work (World.Guns.cs).
        foreach (ref readonly RepairSiteState r in _repairs.AsSpan())
            if (!IdlePost(r))
                return true;
        return _vehicleClasses.Values.Any(c => c.Spec.Moves);
    }

    private static GearEffect Without(ChoiceOption option) => GearItem.ParseEffects(option.Without);

    /// <summary>A new life: the chosen loadout's gear, full counts, and whether it forgets its gear this life.</summary>
    private void GearSpawned(Agent a)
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
            if (!_gear.TryGetValue(id, out GearItem? item))
                continue;
            g.Carried.Add(new CarriedGear { Item = item, Left = item.Spec.Count > 0 ? item.Spec.Count : -1, CooldownIndex = index++ });
        }
        g.Forgot = g.Rng.NextFloat() < g.Habits.ForgetChance;
        if (g.Forgot)
            Stats.GearForgottenLives++;
    }

    /// <summary>What the body says is left: a cooldown byte of 255 means none left, others are tenths of a second.</summary>
    private static void ReadCooldowns(GearState g, ulong cooldowns, double now)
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
            a.StuckReference = position;
            a.StuckCheckAt = _now + 1;
            a.LastMoveSource = MoveSource.GearBusy;
            return;
        }
        // Getting clear of a grenade, gas or a mine comes first, gear or none.
        if (GetClear(a, ref me, position))
        {
            a.LastMoveSource = MoveSource.GrenadeDodge;
            return;
        }
        if (g.Forgot || g.Carried.Count == 0)
            return;
        if (RunThrow(a, g, ref me, position) || RunRocket(a, g, ref me, position))
        {
            a.LastGazeSource = GazeSource.GearAction;
            return;
        }
        SelfHeal(a, g, ref me);
        TryRunAmmoCalloutResponse(a, ref me, position);
        if (!g.HasCommand && !PlanMine(a, g, ref me, position) && !PlanTrailMine(a, g, ref me, position) && !PlanRocket(a, g, ref me, position))
            PlanThrow(a, g, ref me, position);
    }

    /// <summary>How fast a bot with its hands busy may still walk, as a share of the stick [guess].</summary>
    private const float BusyWalk = 0.35f;
    /// <summary>Below this share of health a bot in a fight may heal where it stands, if it is that kind of player.</summary>
    private const float DesperateHealth = 0.25f;

    private void SelfHeal(Agent a, GearState g, ref EntityRecord me)
    {
        if (me.Health == 255 || a.Interacting)
            return;
        float health = me.Health / 254f;
        // A kit for healing others heals its carrier too (MAG's medkit does [C]), when there is no self-only one.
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
        bool lull = !fighting && _now - a.LastAttackedAt >= g.Habits.SafeAfter * _tuning.Gear.HealWait;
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
        if (_k3Off || a.P.Savvy < _tuning.Gear.TuckedSavvy || !a.HasCover || a.CoverPeeking || _now - a.LastAttackedAt < TuckedQuietS)
            return false;
        return Vector2.DistanceSquared(PositionOf(a.EntityIndex), new Vector2(a.CoverPoint.X, a.CoverPoint.Y)) < 0.8f * 0.8f;
    }

    /// <summary>How long without a hit before a veteran in cover heals there, seconds [guess].</summary>
    private const float TuckedQuietS = 0.8f;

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
    private void Use(Agent a, GearState g, int k, uint target, Vector3? at)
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
        RecordGear(a, "use", c.Item.Id, target, at, null, null);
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
    private float DangerM => ByGun(25f);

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
        int k = AllyKit(g, ready: false);
        if (k < 0)
            return 0;
        GearEffect effects = g.Carried[k].Item.Effects & ~g.Without;
        bool canRevive = (effects & GearEffect.Revive) != 0, canHeal = (effects & GearEffect.Heal) != 0;
        Vector3 eye = Feet(a) + new Vector3(0, 0, EyeHeight);
        float best = 0;
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (_entitySeenTick[i] != _tick || e.Kind != EntityKind.Player || e.Team != a.Team || i == a.EntityIndex)
                continue;
            if (e.Id == a.NoRouteEntity && _now < a.NoRouteUntil)
                continue;
            bool downed = (e.Flags & EntityFlags.Downed) != 0;
            bool alive = (e.Flags & EntityFlags.Alive) != 0;
            float d = Vector2.Distance(position, new Vector2(e.X, e.Y));
            float urgency;
            float calloutFactor = GetAssistCalloutFactor(a, e.Id, d, out bool calloutBypass, out float calloutMaxHp);
            if (calloutFactor <= 0f)
                continue;
            float maxAssistRange = calloutBypass ? MathF.Max(_tuning.Gear.DownedKnownM, CalloutT.HealReviveRangeM) : 0f;
            if (downed && canRevive)
            {
                bool squadmate = _agentOfEntity[i] >= 0 && _agents[_agentOfEntity[i]].Squad == a.Squad;
                if (d > MathF.Max(squadmate ? _tuning.Gear.SquadDownedKnownM : _tuning.Gear.DownedKnownM, maxAssistRange))
                    continue;
                urgency = 1f;
            }
            else if (alive && canHeal && e.Health != 255)
            {
                float healthCap = calloutBypass ? MathF.Max(_k3Off ? HurtShare : TendShare, calloutMaxHp) : (_k3Off ? HurtShare : TendShare);
                if (e.Health >= healthCap * 254)
                    continue;
                if (!calloutBypass && (d > (_k3Off ? HurtNoticedM : TendNoticedM) || !MapLineOfSight(eye, new Vector3(e.X, e.Y, e.Z + ChestHeight))))
                    continue;
                if (calloutBypass && d > CalloutT.HealReviveRangeM)
                    continue;
                urgency = 0.8f * (1f - e.Health / 254f);
            }
            else
                continue;
            // Anyone with a kit helps a teammate right beside them; going far for one is a medic's habit.
            float friend = EdgeOf(a, e.Id, RelationKind.Friend);
            if (_agentOfEntity[i] >= 0 && a.Party >= 0 && _agents[_agentOfEntity[i]].Party == a.Party)
                friend = MathF.Max(friend, a.ClanStack && IndividualityOn ? _tuning.Individuality.Tells.ClanStackFriend : PartySeedFriend);
            float score = urgency * (0.55f + 0.8f * g.Habits.Medic) * MathF.Max(0.1f, 1f - MathF.Pow(d / Scaled(90f), 1.5f))
                * g.Kit.Support * (a.P.Archetype == PlayArchetype.Medic ? 1.65f : 1f) * (1f + 1.8f * friend) * GrindAssistMult(a) * calloutFactor;
            if (Dangerous(a, new Vector2(e.X, e.Y)))
                score *= friend > 0f ? Math.Clamp(g.Habits.UnderFire + 0.45f * friend, 0f, 1f) : g.Habits.UnderFire;
            if (downed)
            {
                // Kill first, near not deep (MAG's medics): an enemy it knows is standing over the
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
            if (a.AssistEntity == e.Id && _now - a.JobAt < _tuning.Gear.JobMemoryS)
                score *= 1.8f;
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

    /// <summary>An enemy this close to a downed body is "standing over it", metres; several this close put the body deep in their ground [guess, both].</summary>
    private const float OverBodyM = 10f, DeepM = 25f;
    /// <summary>This close to what it came to work on (a patient, a structure, a supply point) a player stops running and has eyes on it: the last few steps, the same on any map.</summary>
    private const float LastStepsM = 10f;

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
            ref Track track = ref a.Tracks[t];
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
    private bool Dangerous(Agent a, Vector2 at)
    {
        if (_now - a.LastAttackedAt < DangerS || a.Suppression > 2)
            return true;
        for (int i = 0; i < _entityCount; i++)
        {
            if (_now - _shotAt[i] > DangerS || !_hostile[a.Team * 256 + _entities[i].Team])
                continue;
            if (Vector2.DistanceSquared(at, PositionOf(i)) < DangerM * DangerM)
                return true;
        }
        return false;
    }

    /// <summary>The carried kit for others (use "ally", heal or revive) with uses left; -1 for none. <paramref name="ready"/> also wants it off cooldown.</summary>
    private int AllyKit(GearState g, bool ready)
    {
        for (int i = 0; i < g.Carried.Count; i++)
        {
            CarriedGear c = g.Carried[i];
            if (c.Item.Use == GearUse.Ally && (c.Item.Effects & ~g.Without & (GearEffect.Heal | GearEffect.Revive)) != 0 && c.Left != 0
                && (!ready || _now >= c.ReadyAt))
                return i;
        }
        return -1;
    }

    /// <summary>The patient's index while it still needs this bot (downed for a revive, or hurt and standing); -1 otherwise.</summary>
    private int PatientIndex(Agent a)
    {
        if (!_entityIndex.TryGetValue(a.AssistEntity, out int i) || _entitySeenTick[i] != _tick)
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
        if (MapSnapToFloor(to, out Vector3 floor))
            to = floor;
        Vector2 at = Flat(to);
        if (a.PathGoal != at && Vector2.DistanceSquared(a.PathGoal, at) > 4f)
        {
            a.Path.Clear();
            a.HuntFlow = null;
        }
        if (RouteTo(a, position, at, to.Z))
            return true;
        a.NoRouteEntity = a.AssistEntity; // no way there: leave them a while
        a.NoRouteUntil = _now + 6;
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
        int k = g is null ? -1 : AllyKit(g, ready: false);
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
        bool sees = MapLineOfSight(new Vector3(position, me.Z + EyeHeight), body);
        if (d > reach * 0.8f || !sees)
        {
            a.AssistAtSince = double.NaN;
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
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
        if (double.IsNaN(a.AssistAtSince))
            a.AssistAtSince = _now;
        if (_now - a.AssistAtSince < 0.25f + 0.5f * g.Habits.HealHesitation || _now < g.Carried[k].ReadyAt || g.Busy(_now))
            return;
        Use(a, g, k, patient.Id, null);
        MarkCalloutAnswered(a, patient.Id, downed ? CalloutKind.NeedRevive : CalloutKind.NeedHeal);
        if (downed)
            Stats.Revives++;
        else
        {
            Stats.AllyHeals++;
            Relate(a, patient.Id, AllyHealFriend, 0, 0, default, 0);
            if (_agentOfEntity[i] >= 0)
            {
                Agent healedAgent = _agents[_agentOfEntity[i]];
                Relate(healedAgent, a.EntityId, AllyHealFriend, 0, 0, default, 0);
                TriggerThankYou(healedAgent, a.EntityId);
                ScheduleThanks(healedAgent, a.EntityId);
            }
        }
        SetGoal(a, Goal.None);
        a.NeedsDecision = true;
    }

    /// <summary>A revive/heal builds friendship both ways [guess].</summary>
    private const float ReviveFriend = 0.20f, AllyHealFriend = 0.20f;

    /// <summary>A revive event (A patient, B medic): the patient's next coming back to life (Ingest) is a revive, not a spawn; and the two like each other a bit more.</summary>
    private void OnRevive(ref EventRecord e)
    {
        Agent? patient = _entityIndex.TryGetValue(e.A, out int p) && _agentOfEntity[p] >= 0 ? _agents[_agentOfEntity[p]] : null;
        Agent? medic = _entityIndex.TryGetValue(e.B, out int m) && _agentOfEntity[m] >= 0 ? _agents[_agentOfEntity[m]] : null;
        if (patient is not null)
        {
            patient.RevivePending = true;
            patient.LastReviverEntity = e.B;
            if (e.B != 0)
                Relate(patient, e.B, ReviveFriend, 0, 0, default, 0);
        }
        if (medic is not null && e.A != 0)
            Relate(medic, e.A, ReviveFriend, 0, 0, default, 0);
        TrackReviveStats(e.B);
    }

    /// <summary>
    /// Got back up where it fell: no spawn beat, no new loadout, its gear
    /// as it was (MAG: "the same amount of ammo/equipment as when they died"
    /// [wiki]). A short beat to get its bearings [guess].
    /// </summary>
    private void OnAgentRevived(Agent a)
    {
        uint reviver = a.LastReviverEntity;
        a.LastReviverEntity = 0;
        a.RevivePending = false;
        Stats.RevivesReceived++;
        Feel(a, "picked up again", anger: -0.3f * a.Anger, fear: -0.4f * a.Fear, pride: 0.12f); // World.Feelings.cs
        a.SpawnBeatUntil = _now + Math.Clamp(0.7 + 0.15 * a.P.Patience, 0.3, 1.5);
        a.SpawnReadyUntil = a.SpawnBeatUntil;
        a.SpawnLastZ = _entities[a.EntityIndex].Z;
        a.SpawnYaw = a.SpawnLookYaw = _entities[a.EntityIndex].Yaw;
        a.SpawnLookPitch = a.P.EyeLine;
        a.SpawnLookUntil = a.SpawnBeatUntil;
        if (a.Gear is { } g)
        {
            g.BusyUntil = 0;
            g.HealWantSince = double.NaN;
        }
        TriggerThankYou(a, reviver);
        ScheduleThanks(a, reviver);
    }

    // ---- Item 3: repair  ----

    /// <summary>For tests: where the bot in a slot goes to work the structure with this objective id.</summary>
    internal Vector3 WorkPlaceById(int slot, int id) => WorkPlace(_agents.First(a => a.Slot == slot), _repairs[RepairSiteByObjectiveId(id)]);

    /// <summary>A structure its owners can repair: where, where to stand, whose, how whole (1 whole), and when it last broke.</summary>
    private struct RepairSiteState
    {
        public int Id;
        public Vector2 Position, Stand;
        public float Height, StandZ, Radius, Integrity;
        public bool Reachable;
        public int Owner;
        /// <summary>The side the structure belongs to (the owner while it is down or whole; another side's while their charge runs on it).</summary>
        public int Home;
        public double BrokeAt;
        /// <summary>What it is worth to its side, 0-1 (ObjectiveInfo.Value; 0.5 when the body sent none).</summary>
        public float Value;
        /// <summary>The squads whose area it is (ObjectiveInfo.Squads, World.Lanes.cs); null for everyone's.</summary>
        public int[]? Squads;
        /// <summary>Places round it to work from when the floor under it is shut in (<see cref="PlacesRound"/>), most sheltered from its side's enemy first; null when <see cref="Stand"/> can be walked to.</summary>
        public Vector3[]? Round;
    }

    private RepairSiteState[] _repairs = [];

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
                if (MapSnapToFloor(new Vector3(want, height), out Vector3 floor) && Vector2.DistanceSquared(Flat(floor), want) < 0.25f
                    && MathF.Abs(floor.Z - height) <= 3f && MapStandable(floor) && Connected(floor))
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
        float u = PersonaHash.Unit(a.P.Seed, "work_place", r.Id) * 0.5f + (r.Home == a.Team ? 0f : 0.5f);
        return round[Math.Min((int)(u * round.Length), round.Length - 1)];
    }

    private void SetRepairs(ObjectivesMessage message)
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
        _firstLine.Clear();
    }

    private void OnRepairEvent(int id, int owner, float integrity)
    {
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            if (r.Id != id)
                continue;
            bool wasArmed = Armed(r);
            if (r.Integrity >= 1 && integrity < 1)
                r.BrokeAt = _now;
            if (integrity < 1)
                r.Home = owner; // down or being repaired: it is its own side's (World.Armour.cs)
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
        float notice = PersonaHash.Float(a.P.Seed, "repair_notice", 3f, 15f) * (1.3f - 0.6f * g.Habits.Engineer);
        float best = 0;
        // A scout goes further for its side's downed structures, and into the fight (World.Structures.cs).
        bool scout = IsScout(a);
        float reach = StructureRepairRange * (scout ? ScoutReach : 1f) * PlanRepairReach(a);
        int marked = MarkedStructureFor(a);
        for (int i = 0; i < _repairs.Length; i++)
        {
            ref RepairSiteState r = ref _repairs[i];
            bool current = a.Goal == Goal.Repair && a.RepairSite == i;
            float calloutFactor = GetRepairCalloutFactor(a, i, out bool calloutBypass);
            if (r.Owner != a.Team || r.Integrity >= 1 || !r.Reachable || (!calloutBypass && !current && _now - r.BrokeAt < (i == marked ? 0 : notice))
                || i == a.NoRouteSite && _now < a.NoRouteUntil || RepairNoRoute(a, i))
                continue;
            float d = Vector2.Distance(position, r.Stand);
            if (d > reach && i != marked && !calloutBypass && !current)
                continue;
            // Anyone carrying a kit fixes their side's thing nearby; going far for it is an engineer's habit.
            float score = (0.55f + 0.8f * g.Habits.Engineer) * (1.1f - 0.4f * r.Integrity) * MathF.Max(0.15f, 1f - MathF.Pow(d / (reach * 1.1f), 1.5f))
                * g.Kit.Support * (a.P.Archetype == PlayArchetype.Gearhead ? 1.65f : 1f) * calloutFactor;
            // What it is worth, and whether it is where the fight is (2026-12-03).
            float front = FrontWeight(a.Team, i);
            score *= ValueWeight(r.Value) * front;
            if (IsBarrierObjective(r.Id) && front > 1f)
                score *= 1.4f;
            if (IdlePost(r)) // mending what guards nothing (World.Guns.cs)
                score *= IdlePostWork(a, PlanKind.Fix);
            // Its own squad's area first (World.Lanes.cs).
            score *= LaneWeight(a, r.Squads);
            if (i == marked)
                score *= MarkedBoost;
            if (Dangerous(a, r.Position))
                score *= scout ? MathF.Max(g.Habits.UnderFire, ScoutNerve) : g.Habits.UnderFire;
            // A structure left down pulls harder the longer it stays down: the side notices it is
            // still out (a mortar battery down means no strikes). Live 2026-12-01, Valor: a battery
            // blown in ground the other side held was set off for, the repairers died on the way,
            // and with spawns 120-200 m off nobody chose it again for 45 minutes [guess at the rate].
            if (!double.IsNaN(r.BrokeAt))
                score *= 1f + Math.Clamp((float)(_now - r.BrokeAt - StructureDownS) / StructureDownS / 2f, 0f, StructureUrgencyMax - 1f);
            if (a.RepairSite == i && _now - a.JobAt < _tuning.Gear.JobMemoryS)
                score *= 1.8f;
            score *= GrindRepairMult(a) * PlanRepairMult(a); // a repair grinder (World.Agendas.cs), or its plan (World.Plans.cs)
            // At it already: a repair begun is finished (only a fight, above Decide's choices, breaks it off).
            if (a.Goal == Goal.Repair && a.RepairSite == i && _now - a.RepairWorkAt < 1)
                score *= 3f;
            if (score > best)
            {
                best = score;
                structure = i;
            }
        }
        // Its side's damaged vehicles too (World.Armour.cs).
        if (_vehicleList.Count > 0 && VehicleRepairScore(a, g, position, out int vehicle) is float v && v > best)
        {
            best = v;
            structure = vehicle;
        }
        return best;
    }

    /// <summary>The first carried item for structures with this effect and uses left; -1 for none.</summary>
    private static int ToolIndex(GearState g, GearEffect effect)
    {
        for (int i = 0; i < g.Carried.Count; i++)
            if (g.Carried[i].Item.Use == GearUse.Structure && (g.Carried[i].Item.Effects & ~g.Without & effect) != 0 && g.Carried[i].Left != 0)
                return i;
        return -1;
    }

    private bool RepairSteer(Agent a, Vector2 position)
    {
        if (a.RepairSite >= VehicleSiteBase)
            return VehicleRepairSteer(a, position);
        if (a.RepairSite < 0 || a.RepairSite >= _repairs.Length)
            return false;
        ref RepairSiteState r = ref _repairs[a.RepairSite];
        Vector3 place = WorkPlace(a, r);
        if (RouteTo(a, position, Flat(place), place.Z, allowBreachable: true))
            return true;
        NoteRepairNoRoute(a, a.RepairSite); // no way there: leave it a while
        return false;
    }

    /// <summary>[guess] The first wait after finding no way to a repair site, and the factor it grows by each time running, to at most the cap.</summary>
    private const float RepairNoRouteFirstS = 10f, RepairNoRouteGrowth = 3f, RepairNoRouteMaxS = 90f;

    /// <summary>Whether a repair site (a structure's index, or <see cref="VehicleSiteBase"/> + a vehicle's) is left alone for now: no way to it lately.</summary>
    private bool RepairNoRoute(Agent a, int site)
    {
        for (int i = 0; i < a.RepairNoRouteSite.Length; i++)
            if (a.RepairNoRouteSite[i] == site)
                return _now < a.RepairNoRouteUntil[i];
        return false;
    }

    /// <summary>No way to a repair site: it is left alone 10 s, then 30, then 90 if it keeps happening; the memory holds four sites, the stalest given up first.</summary>
    private void NoteRepairNoRoute(Agent a, int site)
    {
        int slot = -1, oldest = 0;
        for (int i = 0; i < a.RepairNoRouteSite.Length; i++)
        {
            if (a.RepairNoRouteSite[i] == site)
            {
                slot = i;
                break;
            }
            if (a.RepairNoRouteUntil[i] < a.RepairNoRouteUntil[oldest])
                oldest = i;
        }
        if (slot < 0)
        {
            slot = oldest;
            a.RepairNoRouteSite[slot] = site;
            a.RepairNoRouteStrikes[slot] = 0;
        }
        int strikes = Math.Min(a.RepairNoRouteStrikes[slot] + 1, 8);
        a.RepairNoRouteStrikes[slot] = (byte)strikes;
        a.RepairNoRouteUntil[slot] = _now + MathF.Min(RepairNoRouteMaxS, RepairNoRouteFirstS * MathF.Pow(RepairNoRouteGrowth, strikes - 1));
        Stats.RepairNoRoutes++;
    }

    /// <summary>
    /// The repair skill: to the structure (Travel), then stand at it holding
    /// the repair tool on it, eyes on it, until it is whole; the gun stays
    /// down meanwhile (the hands are on the tool), as a person repairing is
    /// "highly vulnerable" [wiki].
    /// </summary>
    internal void RepairSkill(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (a.RepairSite >= VehicleSiteBase && a.Gear is { } kit && ToolIndex(kit, GearEffect.Repair) >= 0)
        {
            VehicleRepairSkill(a, ref me, position);
            return;
        }
        if (a.RepairSite < 0 || a.RepairSite >= _repairs.Length || a.Gear is null || ToolIndex(a.Gear, GearEffect.Repair) < 0)
        {
            SetGoal(a, Goal.None);
            a.NeedsDecision = true;
            return;
        }
        ref RepairSiteState r = ref _repairs[a.RepairSite];
        if (r.Integrity >= 1 || r.Owner != a.Team)
        {
            SetGoal(a, Goal.None);
            a.RepairSite = -1;
            a.NeedsDecision = true;
            return;
        }
        float d = Vector2.Distance(position, r.Position);
        if (d > r.Radius * 0.9f && Vector2.Distance(position, r.Stand) > 1f && !TouchesBarrier(r.Id, Feet(a)))
        {
            Travel(a, ref me, position);
            if (d < LastStepsM)
            {
                a.Intent.HasLook = true;
                a.Intent.LookPoint = new Vector3(r.Position, r.Height + 1f);
                a.Intent.Sprint = false;
            }
            return;
        }
        if (RepairStalled(a, a.RepairSite, r.Integrity))
            return;
        a.Intent.Move = default;
        a.Intent.Speed = 0;
        a.Intent.Sprint = false;
        a.Intent.Fire = false;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = new Vector3(r.Position, r.Height + 1f);
        a.Intent.UseItem = true;
        if (_bitCrouch != 0)
            a.Intent.Crouch = true;
        a.RepairWorkAt = _now;
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
        Stats.RepairTicks++;
        MarkCalloutAnswered(a, 0, CalloutKind.NeedRepair);
    }

    /// <summary>How long a repair may be worked with nothing gained before it is given up, and for how long, s [guess].</summary>
    private const float RepairStallS = 10f, RepairStallLeaveS = 45f;

    /// <summary>
    /// Whether the repair at work has made no progress for <see cref="RepairStallS"/>:
    /// the body is not taking it (live 2026-12-05, Baku: a bunker's gun 4.6 m up
    /// inside the bunker, out of the body's reach from the ground, "repaired" by
    /// bots standing at it for the last four minutes of the match:
    /// "all the bots just sitting there doing nothing"). Then it is left alone
    /// for a while, as one with no way to it, and the bot thinks again.
    /// </summary>
    private bool RepairStalled(Agent a, int site, float health)
    {
        bool fresh = a.RepairWatchSite != site || _now - a.RepairWorkAt > 1;
        if (fresh || health > a.RepairWatchHealth + 0.001f)
        {
            a.RepairWatchSite = site;
            a.RepairWatchHealth = health;
            a.RepairWatchAt = _now;
            return false;
        }
        if (_now - a.RepairWatchAt < RepairStallS)
            return false;
        a.NoRouteSite = site;
        a.NoRouteUntil = _now + RepairStallLeaveS;
        a.RepairWatchSite = -1;
        SetGoal(a, Goal.None);
        a.RepairSite = -1;
        a.NeedsDecision = true;
        Stats.RepairsStalled++;
        return true;
    }

    // ---- Giving up while downed (2026-11-22) ----

    /// <summary>How close the next wave must be to give up for it, s [guess]; how near a teammate who can revive must be to wait for them [guess].</summary>
    private const float WaveCloseS = 5f;
    private float MedicNearM => Scaled(40f);

    /// <summary>Downed phase handler (World.Lifecycle.cs routes "downed" here).</summary>
    private void OnDownedPhase(PhaseMessage phase)
    {
        if (phase.Slot is not int slot || slot < 0 || slot >= _agentBySlot.Length || _agentBySlot[slot] is not { } a)
            return;
        a.DownedAt = _now;
        a.WaveAt = phase.RespawnInS is float s ? _now + s : double.NaN;
        a.GaveUp = false;
        a.DownedThinkAt = _now + PersonaHash.Float(a.P.Seed, "downed_think", 1f, 3f);
    }

    /// <summary>
    /// Downed: after a short think (1–3 s by persona [guess]) it gives up
    /// when its team's next wave is close, or when no teammate who could
    /// revive it is near, as people played: "give up when downed if
    /// respawn timer is close to spawning or if not a single medic is
    /// near". Otherwise it waits, and thinks again every second (the wave
    /// comes closer, a medic leaves). Holds give_up once it decides.
    /// </summary>
    private void DownedThink(Agent a, ActFrame act)
    {
        if (double.IsNaN(a.DownedAt))
        {
            // Never told (a body without the downed phase): think from now, wave unknown.
            a.DownedAt = _now;
            a.DownedThinkAt = _now + PersonaHash.Float(a.P.Seed, "downed_think", 1f, 3f);
        }
        if (!a.GaveUp && _now >= a.DownedThinkAt)
        {
            bool waveClose = !double.IsNaN(a.WaveAt) && a.WaveAt - _now <= WaveCloseS;
            if (waveClose || !ReviverNear(a))
            {
                a.GaveUp = true;
                Stats.GaveUp++;
            }
            else
            {
                if (_now - a.DownedAt < 1.5)
                    Stats.WaitedForMedic++;
                a.DownedThinkAt = _now + 1;
            }
        }
        a.Sent = new ActRecord { Slot = (ushort)a.Slot, FromTick = _tick, Held = a.GaveUp ? _bitGiveUp : 0 };
        act.Add(a.Sent);
        a.SentNeutral = !a.GaveUp;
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
            if (o.Goal == Goal.Assist && o.AssistEntity == a.EntityId)
                return true;
            if (AllyKit(g, ready: false) is int k and >= 0 && (g.Carried[k].Item.Effects & ~g.Without & GearEffect.Revive) != 0)
                return true;
        }
        return PersonNear(a.Team, at, MedicNearM);
    }

    /// <summary>Whether a living person (not a bot) of <paramref name="team"/> is within <paramref name="range"/> of <paramref name="at"/>.</summary>
    private bool PersonNear(int team, Vector2 at, float range)
    {
        foreach ((uint id, PlayerIdentity _) in _players)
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
    private static void EmitGear(Agent a, ActFrame act)
    {
        if (a.Gear is not { HasCommand: true } g)
            return;
        act.AddCommand(g.Command);
        g.HasCommand = false;
    }
}
