using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>One of a player's abilities, as the kit catalog tells of it.</summary>
internal sealed record Spell(int Id, string Delivery, float Cost, ResourceKind? Pool, float CooldownS, float ReachM, float SpeedMS, float AreaM, float CastS, float DelayS)
{
    /// <summary>It stops whoever it hits; it only hampers them; it hurts; it mends; it shields; it speeds up; it takes one home.</summary>
    public bool Stops, Hampers, Hurts, Mends, Shields, Speeds, Recalls;
    /// <summary>One to save for the moment: it is long in coming back.</summary>
    public bool Big => CooldownS >= 45;
    public bool AtFoes => Stops || Hampers || Hurts;
    /// <summary>Does it work on whoever stands there, not on what it meets on the way.</summary>
    public bool OnPlace => Delivery is DeliveryKinds.GroundAoe or DeliveryKinds.Place;

    public static Spell? Of(KitEntrySpec k)
    {
        if (k.SlotKind != SlotKinds.Ability)
            return null;
        DeliverySpec d = k.Delivery;
        return new Spell(k.Id, d.Kind, k.Resource.Cost, k.Resource.Kind switch { CostKinds.Mana => ResourceKind.Mana, CostKinds.Energy => ResourceKind.Energy, _ => null }, k.Resource.CooldownS,
            d.RangeM is { Length: > 0 } ? d.RangeM[^1] : MathF.Max(d.ReachM, d.AreaM), d.ProjectileMS, MathF.Max(d.AreaM, d.BlastM), d.CastS, d.DelayS)
        {
            Stops = k.Effect(EffectKinds.Stun) is not null || k.Effect(EffectKinds.Root) is not null,
            Hampers = k.Effect(EffectKinds.Slow) is not null || k.Effect(EffectKinds.Silence) is not null || k.Effect(EffectKinds.Knockback) is not null,
            Hurts = k.Effect(EffectKinds.Damage) is not null, Mends = k.Effect(EffectKinds.Heal) is not null, Shields = k.Effect(EffectKinds.Shield) is not null,
            Speeds = k.Effect(EffectKinds.SpeedBoost) is not null, Recalls = k.Effect(EffectKinds.Recall) is not null,
        };
    }
}

/// <summary>What one player in the lanes is in the middle of.</summary>
internal sealed class Laner
{
    /// <summary>Its lane, by index; and one it has gone over to for a while.</summary>
    public int Lane = -1, Visits = -1;
    public double VisitsUntil, NextVisitAt;
    /// <summary>Whom it is after, whom it looks out for, and which of a wave it hits.</summary>
    public uint Foe, Friend, Mob;

    /// <summary>What it is about to cast, on whom, where it means the thing to land, and since when it has been bringing the cursor there.</summary>
    public Spell? Casting;
    public uint CastOn;
    public Vector2 CastMiss;
    public double CastSince, BusyUntil, NextCastAt;
    /// <summary>The stop it threw last, at whom, and when it will have landed.</summary>
    public uint StopOn;
    public double StopLandsBy;
    /// <summary>Where its cursor is, from itself, m.</summary>
    public Vector2 Cursor;

    /// <summary>Home, by the spell: since when.</summary>
    public double RecallSince = double.NaN, HurtAt = double.NegativeInfinity, TowerOnMeUntil = double.NegativeInfinity, HomeSince = double.NaN;
    /// <summary>Whether it goes in under a tower after somebody, whom, and until when that is settled.</summary>
    public bool Dives;
    public uint DiveOn;
    public double DiveSettledUntil;

    /// <summary>The share of a minion's health one hit of its own takes, as it has seen; what the one it hits had left, and what it bought.</summary>
    public float HitShare = 0.35f, MobHad;
    public double MobHitAt = double.NegativeInfinity;
    public int Bought;
    public float GoldWas, GoldLeft;

    public readonly List<Vector3> Way = [];
    public int WayAt;
    public Vector2 WayTo;
    public double WayFoundAt = double.NegativeInfinity, LastPlayed = double.NegativeInfinity, MetAt;
    public float Side = 1;
    public double SideUntil, SkirtUntil;
    public Vector2 WasAt;
    public double GotOnAt;
    public string Note = "";
}

/// <summary>
/// Lanes, waves, towers and abilities (V2-H): farming a wave or shoving it, trading and going in, minding towers, looking out for others,
/// and home to mend and to buy. It reads a player through <see cref="MindFrame"/> alone: the greedy and proud go in under a tower after
/// somebody nearly dead, the careful wait for the wave; those who play for the others hold the enemy off them.
/// <para>What an enemy team does out of sight the game leaves out of the frame. MobaModule.Lanes.cs has the lanes and the side's plan, .Moves.cs
/// getting about, .Casting.cs the abilities. All numbers [guess].</para>
/// </summary>
internal sealed partial class MobaModule : IGenreModule
{
    internal const int GoalFarm = 1, GoalFight = 2, GoalSiege = 3, GoalBack = 4, GoalRecall = 5, GoalPeel = 6, GoalVisit = 7, GoalHome = 8, GoalWalk = 9;

    public string Id => "moba";

    public bool Matches(Manifest manifest) => manifest.GoalKinds.Contains(GoalKinds.LanePush) && manifest.Controls.Exists(IsMine);
    private static bool IsMine(ControlContract c) => c.Locomotion == Locomotions.Foot && c.Aiming == AimingKinds.GroundCursor2D;
    public bool OwnsControlMode(byte modeId, in ControlContract contract) => IsMine(contract);
    public bool PlaysGoal(string wireKind) => wireKind == GoalKinds.LanePush;
    public object? CreateAgentState(Agent a) => new Laner();

    private sealed record Pad(uint Basic, float CursorM, float WalkMS);

    private readonly Pad?[] _pads = new Pad?[256];
    private Spell[] _spells = [];
    /// <summary>What a player hits with when it casts nothing: how far that reaches.</summary>
    private float _basicReach = 2f;
    /// <summary>What the shop asks, cheapest first; and which kit entry a shop is.</summary>
    private int[] _prices = [];
    private int _shopItem = -1;
    private float _shopReach;
    private bool _read;

    private void Read(WorldContext ctx)
    {
        _read = true;
        foreach (ControlContract c in ctx.Game.Controls)
            if (IsMine(c))
                _pads[c.ModeId] = new Pad(WorldContext.BitOf(c, "basic") is var b && b != 0 ? b : WorldContext.BitOf(c, "fire"), MathF.Max(1f, c.CursorRangeM), MathF.Max(1f, c.Move.WalkMS));
        _spells = [.. ctx.Game.KitCatalog.Select(Spell.Of).OfType<Spell>()];
        if (ctx.Game.KitCatalog.Find(k => k.SlotKind == SlotKinds.Weapon) is { } basic)
            _basicReach = basic.Delivery.RangeM is { Length: > 0 } r ? r[^1] : MathF.Max(2f, basic.Delivery.ReachM);
        if (ctx.Game.KitCatalog.Find(k => k.Effect(EffectKinds.Shop) is not null) is { } shop)
            (_shopItem, _shopReach) = (shop.Id, shop.Delivery.AreaM);
        if (ctx.Game.Progression is { Mode: ProgressionModes.InMatchShop } shelf)
            _prices = [.. shelf.Catalog.Where(i => i.Price > 0).Select(i => i.Price).Order()];
    }

    // ---- What happens ----

    /// <summary>When each player was last hurt by an enemy, and by whom: what anybody on its side can see.</summary>
    private readonly Dictionary<uint, (double At, uint By)> _hurt = [];

    /// <summary>What each player can do, where the game tells it (<see cref="EventKind.Carries"/>); one of whom it tells nothing can do everything in the catalog.</summary>
    private readonly Dictionary<uint, HashSet<int>> _knows = [];

    public void OnEvent(WorldContext ctx, in EventRecord ev)
    {
        if (ev.Kind == EventKind.Carries)
        {
            if (!_knows.TryGetValue(ev.A, out HashSet<int>? his))
                _knows[ev.A] = his = [];
            if (ev.Value > 0)
                his.Add((int)ev.C);
            else
                his.Remove((int)ev.C);
            return;
        }
        if (ev.Kind is not (EventKind.Damage or EventKind.Death) || !ctx.EntityIndex.TryGetValue(ev.A, out int victim))
            return;
        Agent? hit = AgentAt(ctx, victim), by = ev.B != 0 && ctx.EntityIndex.TryGetValue(ev.B, out int attacker) ? AgentAt(ctx, attacker) : null;
        if (ev.Kind == EventKind.Damage)
        {
            if (ctx.Entities[victim].Kind == EntityKind.Player && ev.B != 0)
                _hurt[ev.A] = (ctx.Now, ev.B);
            if (hit is not null && ctx.StateOf(hit, this) is Laner r)
            {
                r.HurtAt = ctx.Now;
                (hit.Combat.LastAttacker, hit.Combat.LastAttackedAt) = (ev.B, ctx.Now);
                if (TowerOf(ev.B) >= 0)
                    r.TowerOnMeUntil = ctx.Now + 1.6;
            }
            if (by is not null && ctx.StateOf(by, this) is Laner h && h.Mob == ev.A)
                h.MobHitAt = ctx.Now;
            return;
        }
        if (ctx.Entities[victim].Kind != EntityKind.Player || by is null || !by.Alive || by == hit)
            return;
        // It killed somebody: what that does to it is the mind's business.
        ctx.Mind.RecordEntityKill(ev.B, ev.A);
        ctx.Mind.MoodKill(by);
        ctx.Mind.FeelKill(by, by.Mind.EdgeOf(ev.A, RelationKind.Anger));
        ctx.Mind.PlanKill(by, ev.A);
        ctx.Mind.RememberGoodKill(by);
        ctx.Mind.RelateKill(by, victim, by.Team, ctx.Entities[victim].Team);
    }

    private static Agent? AgentAt(WorldContext ctx, int entity) => ctx.AgentOfEntity[entity] is >= 0 and var i && i < ctx.Agents.Count ? ctx.Agents[i] : null;

    // ---- What is about ----

    private static bool Alive(in EntityRecord e) => (e.Flags & EntityFlags.Alive) != 0;
    private static float Health(in EntityRecord e) => Math.Min(e.Health, (byte)254) / 254f;

    /// <summary>What a player has made out about it, for one decision.</summary>
    private struct Scene
    {
        public Vector2 At;
        public float Hp, Mana;
        /// <summary>Enemies it has noticed, friends beside it, the nearest enemy, and how far off that is.</summary>
        public int Foes, Friends;
        public int Nearest;
        public float NearestM;
    }

    private Scene SceneOf(WorldContext ctx, Agent a, float reach)
    {
        Scene s = new() { At = ctx.PositionOf(a.EntityIndex), Hp = Health(ctx.Entities[a.EntityIndex]), Mana = ctx.ResourceShare(a.EntityId, ResourceKind.Mana), Nearest = -1, NearestM = float.PositiveInfinity };
        foreach (ref Track t in a.Perception.Tracks.AsSpan())
        {
            if (t.State != TrackState.Visible || !ctx.EntityIndex.TryGetValue(t.Entity, out int i) || !Alive(ctx.Entities[i]) || !ctx.InFrame(i))
                continue;
            float away = Vector2.Distance(ctx.PositionOf(i), s.At);
            if (away < reach)
                s.Foes++;
            if (away < s.NearestM)
                (s.Nearest, s.NearestM) = (i, away);
        }
        foreach (Agent o in ctx.Agents)
            if (o != a && o.Alive && o.Team == a.Team && o.EntityIndex >= 0 && Vector2.Distance(ctx.PositionOf(o.EntityIndex), s.At) < reach)
                s.Friends++;
        return s;
    }

    /// <summary>How much of its health it runs at: the patient early, the greedy and the angry late.</summary>
    internal static float RunsAt(in MindFrame mind) => Math.Clamp(0.24f + 0.22f * mind.Patience - 0.14f * mind.Greed - 0.10f * MathF.Max(0f, mind.TiltDrive)
        - (mind.DuelMentality == DuelMentality.EgoDuelist ? 0.06f : 0f) + (mind.DuelMentality == DuelMentality.Pragmatist ? 0.05f : 0f), 0.08f, 0.45f);

    /// <summary>How much it plays for the others here and now: by nature, by what it was asked, and by whom it goes with.</summary>
    private static float LooksOut(in MindFrame mind) => Math.Clamp(0.75f * mind.TeamFocus + (mind.TeamAssignment is { RoleHint: TeamRoleHint.Support } ? 0.15f : 0f)
        + (mind.PartyRole is PartyRole.Follower or PartyRole.Overwatch or PartyRole.Support ? 0.1f : 0f) - 0.15f * mind.Greed + 0.05f, 0f, 1f);

    // ---- What it could do ----

    public void Propose(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, ref CandidateBuffer candidates)
    {
        if (_lanes.Length == 0 || _pads[a.ModeId] is null)
            return;
        Laner r = (Laner)ctx.StateOf(a, this)!;
        Fronts(ctx);
        ChooseLane(ctx, a, r, mind);
        float sight = 1.4f * SpellReach();
        Scene s = SceneOf(ctx, a, sight);
        if (s.Nearest >= 0 && ctx.Now > r.MetAt)
        {
            r.MetAt = ctx.Now + 1;
            ctx.Mind.Met(a, ctx.PlaceOf(s.Nearest), seen: true);
        }
        int lane = r.Visits >= 0 ? r.Visits : r.Lane;
        Lane l = _lanes[lane];
        float along = l.Along(s.At, a.Team, out float beside);
        bool home = AtHome(ctx, a, s.At);

        // At home: until it is whole again and has been to the shop.
        if (home)
        {
            r.HomeSince = double.IsNaN(r.HomeSince) ? ctx.Now : r.HomeSince;
            if (s.Hp < 0.92f || s.Mana < 0.8f || ctx.Now - r.HomeSince < 1.2 + mind.HudAttentionDelayS * 0.5)
                candidates.Add(new Candidate(Id, GoalHome, 0.95f, PriorityTiers.Urgent));
        }
        else
            r.HomeSince = double.NaN;
        MindGold(ctx, a, r, home);

        // Out of a tower's way, and out of a fight that is lost.
        float runs = RunsAt(mind);
        int tower = TowerOver(ctx, a.Team, s.At, 0.5f);
        bool covered = tower >= 0 && Cover(ctx, a.Team, tower) >= (mind.Patience > 0.7f && mind.Greed < 0.5f ? 2 : 1) && ctx.Now >= r.TowerOnMeUntil;
        bool dives = r.Dives && ctx.Now < r.DiveSettledUntil && r.DiveOn == r.Foe && s.Hp > 0.6f * runs;
        if (tower >= 0 && !covered && !dives)
            candidates.Add(new Candidate(Id, GoalBack, 0.9f, PriorityTiers.Survival));
        bool lost = s.Hp < runs || s.Foes > s.Friends + 1 && s.NearestM < SpellReach() && mind.RiskAppetite < 0.8f && s.Hp < 0.75f;
        float want = _prices.Length > 0 ? Math.Min(_prices[Math.Min(r.Bought, _prices.Length - 1)], 1.5f * _prices[^1]) : float.PositiveInfinity, gold = ctx.ResourceOf(a.EntityId, ResourceKind.Gold);
        // What it did not spend when it was last there it is saving: that is no reason to go again.
        bool rich = r.Bought < _prices.Length && gold >= want * (1f + 0.8f * mind.Patience * (1f - mind.Greed)) && gold >= r.GoldLeft + 0.7f * want, heavy = rich && gold >= r.GoldLeft + 2f * want;
        bool spent = s.Mana < 0.12f + 0.1f * mind.Patience;
        if (!home && (lost || !double.IsNaN(r.RecallSince) || (rich || spent) && s.Foes == 0 || heavy))
        {
            bool quiet = s.Foes == 0 && ctx.Now - r.HurtAt > 2.5 && FoeWaveNear(ctx, a.Team, s.At) > SpellReach();
            bool going = _recall is not null && ctx.Now - r.RecallSince < _recall.CastS + 0.5; // under way: NaN for not
            if (quiet && _recall is not null && (going || Ready(ctx, a, _recall)))
                candidates.Add(new Candidate(Id, GoalRecall, 0.92f, PriorityTiers.Urgent));
            else
                candidates.Add(new Candidate(Id, GoalBack, 0.88f, lost ? PriorityTiers.Survival : PriorityTiers.Normal));
        }

        // Somebody of its side in trouble.
        float looks = LooksOut(mind);
        if (FriendInNeed(ctx, a, r, s.At, looks) is var friend && friend != 0)
        {
            r.Friend = friend;
            candidates.Add(new Candidate(Id, GoalPeel, Math.Clamp(0.25f + 0.75f * looks, 0f, 1f), looks > 0.55f ? PriorityTiers.Urgent : PriorityTiers.Normal));
        }

        // Somebody to fight.
        if (FoeToFight(ctx, a, r, mind, s, tower, runs, out float fight) is var foe && foe != 0)
        {
            r.Foe = foe;
            candidates.Add(new Candidate(Id, GoalFight, fight, r.Dives && r.DiveOn == foe ? PriorityTiers.Urgent : PriorityTiers.Normal));
        }

        // The tower, while the wave stands before it; the wave; or the way there.
        int next = l.NextFoeTower(ctx, a.Team);
        bool out_ = beside < 1.2f * SpellReach();
        if (next >= 0 && out_ && Cover(ctx, a.Team, next) > 0 && ctx.Now >= r.TowerOnMeUntil && s.Foes <= s.Friends + 1)
            candidates.Add(new Candidate(Id, GoalSiege, Math.Clamp(0.5f + 0.15f * mind.Aggression + 0.1f * mind.Greed - 0.12f * s.Foes, 0.1f, 0.8f)));
        r.Mob = out_ ? MobToHit(ctx, a, r, mind, s, l, along) : 0;
        candidates.Add(new Candidate(Id, r.Visits >= 0 ? GoalVisit : r.Mob != 0 ? GoalFarm : GoalWalk, r.Mob == 0 ? 0.3f : LastHits(mind) && Falls(ctx, r) ? 0.5f + 0.1f * mind.PrecisionVsSpeed : 0.42f));
    }

    /// <summary>The nearest player of its side who is being hurt and is low, or cannot move, close enough to do something about; 0 for nobody.</summary>
    private uint FriendInNeed(WorldContext ctx, Agent a, Laner r, Vector2 at, float looks)
    {
        uint best = 0;
        float most = 0.35f;
        for (int i = 0; i < ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            if (e.Kind != EntityKind.Player || e.Team != a.Team || e.Id == a.EntityId || !Alive(e) || !ctx.InFrame(i) || !_hurt.TryGetValue(e.Id, out (double At, uint By) hurt) || ctx.Now - hurt.At > 2.5
                || !ctx.EntityIndex.TryGetValue(hurt.By, out int by) || ctx.Entities[by].Kind != EntityKind.Player)
                continue;
            float away = Vector2.Distance(ctx.PositionOf(i), at);
            if (away > 1.3f * SpellReach())
                continue;
            float need = 1f - Health(e) + (ctx.Has(e.Id, StatusKind.Stunned) || ctx.Has(e.Id, StatusKind.Rooted) ? 0.4f : 0f) + 0.3f * looks + (e.Id == r.Friend ? 0.1f : 0f)
                + 0.3f * a.Mind.EdgeOf(e.Id, RelationKind.Friend) - 0.3f * away / SpellReach();
            if (need > most)
                (best, most) = (e.Id, need);
        }
        return best;
    }

    /// <summary>
    /// Whom it would fight, and how much it wants to: who is nearly dead or cannot move, how it stands itself, who is with whom, what it
    /// believes and remembers of the place. Somebody under their own tower only with the wave there, or by going in regardless.
    /// </summary>
    private uint FoeToFight(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in Scene s, int towerHere, float runs, out float score)
    {
        score = 0;
        uint best = 0;
        float reach = 1.3f * SpellReach();
        foreach (ref Track t in a.Perception.Tracks.AsSpan())
        {
            if (t.State != TrackState.Visible || !ctx.EntityIndex.TryGetValue(t.Entity, out int i) || !Alive(ctx.Entities[i]) || !ctx.InFrame(i) || ctx.Has(t.Entity, StatusKind.Invulnerable))
                continue;
            Vector3 there = ctx.PlaceOf(i);
            Vector2 at = new(there.X, there.Y);
            float away = Vector2.Distance(at, s.At), hp = Health(ctx.Entities[i]);
            if (away > reach)
                continue;
            float wants = 0.27f + 0.48f * mind.Aggression + 0.25f * (s.Hp - hp) + 0.1f * (s.Friends + 1 - s.Foes) + 0.15f * mind.TiltDrive - 0.2f * mind.PrivateDangerAt(there)
                + 0.12f * mind.EpisodicValenceAt(there) - 0.12f * away / reach + (hp < 0.25f ? 0.15f + 0.15f * mind.Greed : 0f)
                + (ctx.Has(t.Entity, StatusKind.Stunned) || ctx.Has(t.Entity, StatusKind.Rooted) ? 0.15f : 0f) + (t.Entity == mind.GrudgeEntity ? 0.12f : 0f) + (t.Entity == r.Foe ? 0.05f : 0f);
            // With mana to spare, at somebody in reach: a spell costs nothing much.
            wants += away < SpellReach() && s.Mana > (mind.ResourceHabit == ResourceHabit.Compulsive ? 0.85f : 0.55f) ? 0.12f : 0f;
            if (s.Hp < runs)
                wants -= 0.5f;
            int over = TowerOver(ctx, a.Team, at, 0f);
            if (over >= 0 && Cover(ctx, a.Team, over) == 0 && !Settle(ctx, a, r, mind, t.Entity, hp, s.Hp, runs))
            {
                // From outside the tower's reach, if it can; not one step in.
                if (away > 0.95f * SpellReach() || towerHere >= 0)
                    continue;
                wants -= 0.1f;
            }
            else if (over >= 0 && r.Dives && r.DiveOn == t.Entity)
                wants = MathF.Max(wants, 0.75f);
            if (wants > score)
                (best, score) = (t.Entity, wants);
        }
        score = Math.Clamp(score, 0f, 1f);
        return score > 0.2f ? best : 0;
    }

    /// <summary>
    /// In under a tower after somebody nearly dead, with no wave to take the shots: greed and pride say yes, a cool head no. It makes up its
    /// mind once and sticks to that for a while.
    /// </summary>
    private bool Settle(WorldContext ctx, Agent a, Laner r, in MindFrame mind, uint foe, float foeHp, float hp, float runs)
    {
        if (r.DiveOn == foe && ctx.Now < r.DiveSettledUntil)
            return r.Dives;
        if (foeHp > 0.2f)
            return r.Dives = false;
        float keen = DiveKeen(mind, hp, runs);
        (r.DiveOn, r.DiveSettledUntil, r.Dives) = (foe, ctx.Now + a.SimRng.Range(6f, 10f), a.SimRng.NextFloat() < keen);
        return r.Dives;
    }

    internal static float DiveKeen(in MindFrame mind, float hp, float runs) => Math.Clamp(1.3f * mind.Greed - 0.6f + mind.DuelMentality switch { DuelMentality.EgoDuelist => 0.3f, DuelMentality.Pragmatist => -0.3f, _ => 0f }
        + 0.35f * MathF.Max(0f, mind.TiltDrive) + (mind.IsReckless ? 0.25f : 0f) + 0.2f * (mind.RiskAppetite - 0.5f) - (hp < runs + 0.15f ? 0.4f : 0f), 0f, 0.95f);

    /// <summary>
    /// Which of the wave it hits: the weakest in reach. Whoever takes its time waits for the last hit and takes the gold; the rest hit away
    /// and push the wave on.
    /// </summary>
    private uint MobToHit(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in Scene s, Lane l, float along)
    {
        uint best = 0;
        float weakest = float.PositiveInfinity, far = 1.6f * _basicReach;
        foreach (int i in _mobs)
        {
            ref EntityRecord e = ref ctx.Entities[i];
            if (!ctx.HostileTo(a.Team, e.Team) || !Alive(e))
                continue;
            float away = Vector2.Distance(new Vector2(e.X, e.Y), s.At);
            if (away > far && l.Along(new Vector2(e.X, e.Y), a.Team, out _) > along + far)
                continue;
            float score = Health(e) + 0.25f * MathF.Max(0, away - _basicReach) / _basicReach + (e.Id == r.Mob ? -0.05f : 0f);
            if (away < 2 * far && score < weakest)
                (best, weakest) = (e.Id, score);
        }
        return best;
    }

    /// <summary>Waits for the last hit of a minion rather than hitting away at the wave.</summary>
    private static bool LastHits(in MindFrame mind) => 0.55f * mind.PrecisionVsSpeed + 0.35f * mind.Patience - 0.2f * mind.Aggression + 0.15f * MathF.Max(0f, -mind.TiltDrive) > 0.35f;
    /// <summary>The one it watches will fall in a hit or two: not the moment to look away.</summary>
    private static bool Falls(WorldContext ctx, Laner r) => ctx.EntityIndex.TryGetValue(r.Mob, out int i) && Health(ctx.Entities[i]) < 2.2f * r.HitShare;

    /// <summary>Gold that went while it stood in the shop has been spent.</summary>
    private void MindGold(WorldContext ctx, Agent a, Laner r, bool home)
    {
        float gold = ctx.ResourceOf(a.EntityId, ResourceKind.Gold);
        if (float.IsNaN(gold))
            return;
        if (home && _prices.Length > 0 && r.GoldWas - gold >= 0.9f * _prices[0])
            for (float went = r.GoldWas - gold; r.Bought < _prices.Length && went >= 0.9f * _prices[0]; went -= _prices[Math.Min(r.Bought++, _prices.Length - 1)]) { }
        r.GoldWas = gold;
        if (home)
            r.GoldLeft = gold;
    }

    // ---- What it does ----

    public void Execute(WorldContext ctx, Agent a, in MindFrame mind, in PlayerHands hands, in Candidate winner, ref ActRecord act)
    {
        if (_lanes.Length == 0 || _pads[a.ModeId] is not { } pad)
            return;
        Laner r = (Laner)ctx.StateOf(a, this)!;
        Fronts(ctx);
        Vector2 at = ctx.PositionOf(a.EntityIndex);
        if (ctx.Now - r.LastPlayed > 1)
            (r.Casting, r.BusyUntil, r.RecallSince, r.WasAt, r.GotOnAt, r.Dives, r.Visits) = (null, 0, double.NaN, at, ctx.Now, false, -1);
        r.LastPlayed = ctx.Now;
        a.Nav.HasSteer = false;
        Act(ctx, a, r, mind, hands, pad, winner, at, ref act);
        SetCursor(ctx, a, r, pad, ref act);
    }

    private void Act(WorldContext ctx, Agent a, Laner r, in MindFrame mind, in PlayerHands hands, Pad pad, in Candidate winner, Vector2 at, ref ActRecord act)
    {
        if (winner.GoalId != GoalRecall)
            r.RecallSince = double.NaN;
        if (ctx.Has(a.EntityId, StatusKind.Stunned))
        {
            r.Casting = null;
            r.Note = "stunned";
            Point(ctx, r, pad, hands, r.Cursor, ref act);
            return;
        }
        if (r.Casting is not null)
        {
            Cast(ctx, a, r, mind, hands, pad, at, ref act);
            return;
        }
        if (ctx.Now < r.BusyUntil)
        {
            Point(ctx, r, pad, hands, r.Cursor, ref act);
            return; // in the middle of it
        }
        switch (winner.GoalId)
        {
            case GoalHome:
                r.Note = "home, mending and buying";
                (Vector2 rest, _) = Home(ctx, a);
                Go(ctx, a, r, hands, pad, at, rest, 1.5f, ref act);
                Point(ctx, r, pad, hands, act, a, ref act);
                break;
            case GoalRecall:
                Recall(ctx, a, r, hands, pad, ref act);
                break;
            case GoalBack:
                FallBack(ctx, a, r, mind, hands, pad, at, ref act);
                break;
            case GoalPeel when r.Friend != 0 && ctx.EntityIndex.TryGetValue(r.Friend, out int friend):
                LookOut(ctx, a, r, mind, hands, pad, at, friend, ref act);
                break;
            case GoalFight when r.Foe != 0 && ctx.EntityIndex.TryGetValue(r.Foe, out int foe) && ctx.InFrame(foe):
                r.Note = r.Dives && r.DiveOn == r.Foe ? "in under the tower after somebody" : "fighting";
                Fight(ctx, a, r, mind, hands, pad, at, foe, ref act);
                break;
            case GoalSiege when _lanes[r.Visits >= 0 ? r.Visits : r.Lane].NextFoeTower(ctx, a.Team) is >= 0 and var tower:
                Siege(ctx, a, r, mind, hands, pad, at, tower, ref act);
                break;
            case GoalFarm or GoalVisit when r.Mob != 0 && ctx.EntityIndex.TryGetValue(r.Mob, out int mob) && ctx.InFrame(mob):
                Farm(ctx, a, r, mind, hands, pad, at, mob, ref act);
                break;
            default:
                r.Note = r.Visits >= 0 ? "over to another lane" : "to its lane";
                WalkLane(ctx, a, r, mind, hands, pad, at, ref act);
                break;
        }
    }

    public string? Says(WorldContext ctx, Agent a) => ctx.StateOf(a, this) is Laner { Note.Length: > 0 } r ? r.Note : null;
}
