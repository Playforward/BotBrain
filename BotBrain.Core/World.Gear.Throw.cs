using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Gear items 4–8: things thrown at a point (frag, smoke,
/// flash, gas), mines laid, and what the brain makes of everyone's: running
/// from a grenade that lands close, sight blocked by smoke, a flash that
/// blinds, a gas cloud to get out of, a known mine to keep off. All of it
/// by use and effects; the numbers come from the manifest. Nothing here
/// runs without gear, so a match without gear plays exactly as before.
/// </summary>
public sealed partial class World
{
    /// <summary>Gravity for the brain's own estimate of a throw's reach [guess: the game's is not declared].</summary>
    private const float ThrowGravity = 9.81f;

    /// <summary>How far an item can be thrown on flat ground: its speed and loft, within its fuse.</summary>
    internal static float ThrowReach(ItemSpec spec)
    {
        if (spec.ThrowMS <= 0)
            return 0;
        float best = 0;
        for (int pitch = -10; pitch <= 60; pitch += 5)
        {
            float a = (pitch + spec.LoftDeg) * MathF.PI / 180f;
            float t = MathF.Max(0, 2 * spec.ThrowMS * MathF.Sin(a) / ThrowGravity);
            if (spec.FuseS > 0)
                t = MathF.Min(t, spec.FuseS);
            best = MathF.Max(best, spec.ThrowMS * MathF.Cos(a) * t);
        }
        return best;
    }

    // ---- What is on the ground this tick: projectiles, clouds, mines ----

    private readonly List<(int Index, GearItem Item)> _areas = [];
    private uint _areasTick = uint.MaxValue;
    /// <summary>Only the smoke clouds, for the per-ray sight check: the full list carries every projectile and mine, which sight does not need (2026-11-26).</summary>
    private readonly List<(int Index, GearItem Item)> _smokeAreas = [];
    private uint _smokeAreasTick = uint.MaxValue;

    /// <summary>Projectiles and deployables the body reports this tick, with their item (EntityRecord.HeldItem names it).</summary>
    private List<(int Index, GearItem Item)> Areas()
    {
        if (_areasTick == _tick)
            return _areas;
        _areasTick = _tick;
        _areas.Clear();
        if (_gear.Count == 0)
            return _areas;
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (_entitySeenTick[i] == _tick && e.Kind is EntityKind.Projectile or EntityKind.Deployable && _gear.TryGetValue(e.HeldItem, out GearItem? item))
                _areas.Add((i, item));
        }
        return _areas;
    }

    /// <summary>Smoke clouds only, for <see cref="GearSight"/>: built once a tick from <see cref="Areas"/>.</summary>
    private List<(int Index, GearItem Item)> SmokeAreas()
    {
        if (_smokeAreasTick == _tick)
            return _smokeAreas;
        _smokeAreasTick = _tick;
        _smokeAreas.Clear();
        foreach ((int index, GearItem item) in Areas())
            if (_entities[index].Kind == EntityKind.Deployable && (item.Effects & GearEffect.Smoke) != 0)
                _smokeAreas.Add((index, item));
        return _smokeAreas;
    }

    /// <summary>
    /// Whether smoke stands between an eye and a point, and whether this
    /// agent is blinded. True when sight is not cut off (see <see cref="GearSight"/>).
    /// </summary>
    private bool GearSightClear(Agent a, Vector3 eye, Vector3 target) => GearSight(a, eye, target) > 0;

    /// <summary>Within this, metres, smoke hides nobody: arm's length in a cloud is still seen [guess].</summary>
    internal const float SmokeSeeThrough = 3f;
    /// <summary>This much cloud along the line of sight, metres, hides someone completely; less only thins the view [guess].</summary>
    internal const float SmokeOpaque = 6f;

    /// <summary>
    /// How clear the view from an eye to a point is through smoke, 0 (cut
    /// off) to 1 (clear); 0 while blinded by a flash. A cloud is the item's
    /// area round its middle, a metre up. It thins sight by how much of it
    /// the line passes through (<see cref="SmokeOpaque"/> of cloud hides
    /// completely), not as a wall, and within <see cref="SmokeSeeThrough"/>
    /// smoke hides nobody. Before 2026-11-24 any line passing a cloud was
    /// cut: in a Darien match a bot inside one saw nobody, even an
    /// enemy 2.5 m away at the same console, for minutes.
    /// </summary>
    private float GearSight(Agent a, Vector3 eye, Vector3 target)
    {
        if (a.Gear is { } g && _now < g.BlindUntil)
            return 0;
        if (_gear.Count == 0 || Vector3.DistanceSquared(eye, target) <= SmokeSeeThrough * SmokeSeeThrough)
            return 1;
        float depth = 0;
        foreach ((int index, GearItem item) in SmokeAreas())
        {
            Vector3 c = new(_entities[index].X, _entities[index].Y, _entities[index].Z + 1f);
            depth += Chord(eye, target, c, MathF.Max(1f, item.Spec.AreaM));
        }
        return Math.Clamp(1f - depth / SmokeOpaque, 0f, 1f);
    }

    /// <summary>How much of the segment from a to b lies inside the sphere round c, metres.</summary>
    internal static float Chord(Vector3 a, Vector3 b, Vector3 c, float r)
    {
        Vector3 ab = b - a;
        float len = ab.Length();
        if (len < 1e-4f)
            return 0f;
        Vector3 d = ab / len;
        float t = Vector3.Dot(c - a, d);
        float h2 = Vector3.DistanceSquared(a + d * t, c);
        if (h2 >= r * r)
            return 0;
        float half = MathF.Sqrt(r * r - h2);
        float from = Math.Clamp(t - half, 0f, len), to = Math.Clamp(t + half, 0f, len);
        return to - from;
    }

    private static bool SegmentNear(Vector3 a, Vector3 b, Vector3 c, float r)
    {
        Vector3 ab = b - a;
        float t = Math.Clamp(Vector3.Dot(c - a, ab) / MathF.Max(ab.LengthSquared(), 1e-6f), 0f, 1f);
        return Vector3.DistanceSquared(a + ab * t, c) < r * r;
    }

    /// <summary>
    /// A flash went off (an explosion event naming an item that blinds):
    /// everyone near enough, facing it and in sight is blinded for a few
    /// seconds, less the further and the more side-on [wiki: 1–4 s, facing
    /// away is safe].
    /// </summary>
    private void OnGearExplosion(ref EventRecord e)
    {
        if (_gear.Count == 0 || !_gear.TryGetValue((int)e.C, out GearItem? item) || (item.Effects & GearEffect.Blind) == 0)
            return;
        Vector3 at = new(e.X, e.Y, e.Z);
        float radius = MathF.Max(1f, item.Spec.BlastM > 0 ? item.Spec.BlastM : item.Spec.AreaM);
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || a.Gear is not { } g)
                continue;
            ref EntityRecord me = ref _entities[a.EntityIndex];
            Vector3 eye = new(me.X, me.Y, me.Z + EyeHeight);
            float d = Vector3.Distance(eye, at);
            if (d > radius || !MapLineOfSight(eye, at + new Vector3(0, 0, 0.3f)))
                continue;
            Vector2 to = Vector2.Normalize(new Vector2(at.X - me.X, at.Y - me.Y) + new Vector2(1e-4f, 0));
            float facing = Vector2.Dot(to, new Vector2(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw)));
            if (facing < 0.2f)
                continue;
            float seconds = MathF.Min(MathF.Max(1f, item.Spec.EffectS), 4f) * facing * (1f - 0.7f * d / radius);
            g.BlindUntil = Math.Max(g.BlindUntil, _now + MathF.Max(0.8f, seconds));
            Stats.Blinded++;
        }
    }

    // ---- Keeping alive: grenades, gas, mines ----

    /// <summary>
    /// A grenade landing close, a gas cloud it stands in, a known enemy
    /// mine just ahead: get away, as a person does once they see it (the
    /// game's grenade marker shows a close one [wiki]). Returns true when it
    /// has taken the feet.
    /// <para>Human-cheap (2026-11-26 follow-up): one danger, the nearest, at
    /// a look cadence of a few tenths of a second, not every area every tick;
    /// once reacted to, it commits to one away step for a moment. People see
    /// one grenade and move once, they do not re-evaluate every grenade every
    /// tick [guess at the cadences].</para>
    /// </summary>
    private bool GetClear(Agent a, ref EntityRecord me, Vector2 position)
    {
        GearState g = a.Gear!;
        // Between looks: keep the step it committed to, or wait.
        if (_now < g.DodgeCheckAt)
        {
            if (!g.Dodging || _now >= g.DodgeUntil)
                return false;
            ApplyDodge(a, g, position, me.Z);
            return true;
        }
        // One danger: the nearest live one. A grenade is seen if it is close
        // (the marker) or in sight.
        int nearest = -1;
        float nearestD = float.MaxValue, nearestDanger = 0;
        if (_gear.Count > 0)
        {
            foreach ((int index, GearItem item) in Areas())
            {
                ref EntityRecord e = ref _entities[index];
                Vector2 at = new(e.X, e.Y);
                float d = Vector2.Distance(position, at);
                float danger;
                if (e.Kind == EntityKind.Projectile && (item.Effects & (GearEffect.Blast | GearEffect.Gas)) != 0)
                    danger = MathF.Max(item.Spec.BlastM, item.Spec.AreaM) + 1.5f;
                else if (e.Kind == EntityKind.Deployable && (item.Effects & GearEffect.Gas) != 0)
                    danger = item.Spec.AreaM + 1f;
                else if (e.Kind == EntityKind.Deployable && item.Use == GearUse.Place && e.Team != a.Team && KnowsMine(a, ref e, d))
                    danger = 4f;
                else
                    continue;
                if (d >= danger || d >= nearestD)
                    continue;
                // Within 8 m it is heard to land, in sight or not: the same in any game.
                if (e.Kind == EntityKind.Projectile && d > 8f
                    && !MapLineOfSight(new Vector3(position, me.Z + EyeHeight), new Vector3(at, e.Z + 0.2f)))
                    continue;
                nearest = index;
                nearestD = d;
                nearestDanger = danger;
            }
        }
        if (nearest < 0)
        {
            g.Dodging = false;
            g.DodgeSince = double.NaN;
            g.DodgeEntity = 0;
            // A fixed look cadence by persona, not a draw: the gear stream
            // must not move for a check that comes up empty.
            g.DodgeCheckAt = _now + PersonaHash.Float(a.P.Seed, "dodge_check", 0.25f, 0.4f);
            return false;
        }
        uint id = _entities[nearest].Id;
        if (double.IsNaN(g.DodgeSince) || g.DodgeEntity != id)
        {
            // A new danger: take it in first.
            g.DodgeSince = _now;
            g.DodgeEntity = id;
            g.Dodging = false;
            g.DodgeCheckAt = _now + MathF.Max(0.05f, a.P.Reaction);
            return false;
        }
        // Reaction over: one away step, then hold it a moment.
        Vector2 at2 = new(_entities[nearest].X, _entities[nearest].Y);
        Vector2 off = position - at2;
        Vector2 dir = off.LengthSquared() > 1e-4f ? Vector2.Normalize(off)
            : new Vector2(MathF.Cos(me.Yaw + MathF.PI), MathF.Sin(me.Yaw + MathF.PI));
        // Off the floor's edge or into a wall is no way out: try the sides.
        for (int k = 0; k < 3 && !MapOnFloor(new Vector3(position + dir * 2f, me.Z)); k++)
            dir = new Vector2(-dir.Y, dir.X) * (k == 1 ? -1 : 1);
        g.DodgeDir = dir;
        g.Dodging = true;
        // Inside the blast it keeps its eyes on the thing (a sharp step, re-read
        // often); out at the edge one committed step and a human cadence [guess].
        bool inside = nearestD <= nearestDanger - 1.5f;
        g.DodgeUntil = _now + (inside ? 0.1f : PersonaHash.Float(a.P.Seed, "dodge_until", 0.3f, 0.45f));
        g.DodgeCheckAt = g.DodgeUntil;
        Stats.Dodges++;
        ApplyDodge(a, g, position, me.Z);
        return true;
    }

    /// <summary>Take the committed away step for this tick.</summary>
    private void ApplyDodge(Agent a, GearState g, Vector2 position, float z)
    {
        a.Intent.Move = g.DodgeDir;
        a.Intent.Speed = 1f;
        a.Intent.Sprint = true;
        a.Intent.Fire = false;
        a.Intent.Interact = false;
        a.Intent.UseItem = false;
        a.StuckReference = position;
        a.StuckCheckAt = _now + 1;
        Stats.DodgeTicks++;
    }

    /// <summary>An enemy mine is known when close and in sight [guess: 5 m], or when the bot carries something that reveals [guess: 15 m, the device's own reach, not the map's].</summary>
    private bool KnowsMine(Agent a, ref EntityRecord mine, float d) =>
        d < 5f && MapLineOfSight(Feet(a) + new Vector3(0, 0, EyeHeight), new Vector3(mine.X, mine.Y, mine.Z + 0.2f))
        || a.Gear is { } g && g.Carried.Any(c => (c.Item.Effects & GearEffect.Reveal) != 0) && d < 15f;

    // ---- Using them: throws and mines ----

    /// <summary>What a blast was aimed at (2026-11-26): a seen clump or a covered enemy, our objective's area, or an objective we are taking.</summary>
    private enum BlastAim : byte
    {
        None,
        Clump,
        OurObjective,
        PushObjective,
    }

    /// <summary>How often a throw is considered, seconds: people look for a throw about every half second, not once a second [guess].</summary>
    private const float ThrowLookMin = 0.4f, ThrowLookMax = 0.8f;
    /// <summary>Chance of a frag at a seen clump or a covered enemy, by the thrower habit [guess].</summary>
    private const float ClumpChanceBase = 0.28f, ClumpChanceHabit = 0.5f;
    /// <summary>Chance of a frag into an objective area, by the thrower habit: the clear-then-rush throw is the common one [guess].</summary>
    private const float ObjectiveChanceBase = 0.5f, ObjectiveChanceHabit = 0.45f;
    /// <summary>How near an objective's thing counts as its area: for the loose guard and for enemies holding it, metres past its work radius [guess].</summary>
    private const float ObjectiveAreaPad = 10f;
    /// <summary>An enemy seen this recently near an objective is one defending or working it [guess].</summary>
    private const double ObjectiveSeenS = 6;
    /// <summary>Near an objective, a teammate in the blast is let go this often: imperfect avoidance, as people walked into their own side's grenades [guess].</summary>
    private const float ObjectiveTeamRisk = 0.15f;

    /// <summary>
    /// Whether this is the moment to throw something, and what at, by what
    /// it does: a frag at an enemy group or a covered enemy, or into an
    /// objective's area; a flash at one close behind cover; gas onto an
    /// objective the enemy is working; smoke over a teammate or structure it
    /// is going to under fire. Each by habit, never every time, with a
    /// cooldown of its own.
    /// </summary>
    private bool PlanThrow(Agent a, GearState g, ref EntityRecord me, Vector2 position)
    {
        if (_now < g.NextThrowAt || a.Interacting || a.Intent.UseItem)
            return false;
        g.NextThrowAt = _now + ThrowLookMin + g.Rng.NextFloat() * (ThrowLookMax - ThrowLookMin);
        Vector3 feet = new(position, me.Z);
        for (int k = 0; k < g.Carried.Count; k++)
        {
            CarriedGear c = g.Carried[k];
            if (c.Item.Use != GearUse.Throw || c.Left == 0 || _now < c.ReadyAt)
                continue;
            float reach = ThrowReach(c.Item.Spec);
            GearEffect fx = c.Item.Effects & ~g.Without;
            Vector3? target = null;
            BlastAim aim = BlastAim.None;
            float chance = 0;
            bool nemesisBlast = false;
            if ((fx & GearEffect.Blast) != 0)
            {
                // Never inside its own blast: a step beyond the edge (and no
                // nearer than 8 m) [guess]. Catches the thrower itself too.
                float minRange = MathF.Max(8f, c.Item.Spec.BlastM + 1.5f);
                target = BlastTarget(a, g, feet, reach, c.Item.Spec.BlastM, minRange, objectiveAreas: true, out aim, out nemesisBlast);
                chance = aim switch
                {
                    BlastAim.Clump => ClumpChanceBase + ClumpChanceHabit * g.Habits.Thrower,
                    BlastAim.OurObjective or BlastAim.PushObjective => ObjectiveChanceBase + ObjectiveChanceHabit * g.Habits.Thrower,
                    _ => 0,
                };
            }
            else if ((fx & GearEffect.Blind) != 0)
            {
                target = BlastTarget(a, g, feet, MathF.Min(reach, 22f), 4f, minRange: 6f, objectiveAreas: false, out aim, out nemesisBlast);
                // Chances of the other throwables are scaled to the faster
                // look-in beat, so only the frag's rate changes (2026-11-26).
                chance = 0.06f + 0.14f * g.Habits.Thrower;
            }
            else if ((fx & GearEffect.Gas) != 0)
            {
                target = GasTarget(a, feet, reach);
                chance = 0.08f + 0.11f * g.Habits.Thrower;
            }
            else if ((fx & GearEffect.Smoke) != 0)
            {
                target = SmokeTarget(a, feet, reach, MathF.Max(1f, c.Item.Spec.AreaM));
                chance = 0.08f + 0.19f * g.Habits.Smoker;
            }
            if (target is not { } point)
                continue;
            if (nemesisBlast && (a.P.Boldness >= 0f || a.Mood == Mood.Reckless))
                chance = MathF.Min(0.95f, chance * 2.2f);
            if ((fx & (GearEffect.Smoke | GearEffect.Blind)) != 0 && MaxTrackedEnemyRespect(a) >= StrongRespect)
                chance = MathF.Min(0.95f, chance * 1.7f);
            if ((fx & (GearEffect.Blast | GearEffect.Blind)) != 0
                && (a.P.HasSignature("nade_opener") || a.P.Archetype == PlayArchetype.Menace || a.Mood == Mood.Reckless))
            {
                chance = MathF.Min(0.95f, chance * 1.8f);
            }
            if (IndivThrowMult(a) is float throwMult && throwMult != 1f)
                chance = MathF.Min(0.95f, chance * throwMult); // explosives grinder, collapse chaos (World.Agendas.cs)
            if (g.Rng.NextFloat() >= chance)
                continue;
            // The hand is not exact: further and more rattled throws scatter more [guess at the sizes].
            float d = Vector2.Distance(position, Flat(point));
            // Looser since 2026-12-22 (live Subpen: "a few felt like they exploded right at my feet"; five landed
            // 1.7-5.6 m from one player, from 21-42 m), and more along the throw than across it: people misjudge how far.
            GearTuning gt = _tuning.Gear;
            float sigma = d * MathF.Max(0.04f, gt.ThrowScatter - gt.ThrowSkill * a.P.Skill + 0.02f * MathF.Min(a.Suppression, 5f)) * IndivThrowScatter(a);
            Vector2 lane = d > 0.5f ? (Flat(point) - position) / d : Vector2.UnitX;
            Vector2 miss = (lane * g.Rng.Gaussian() * 1.4f + new Vector2(-lane.Y, lane.X) * g.Rng.Gaussian() * 0.8f) * sigma;
            Vector3 throwAt = point + new Vector3(miss, 0);
            // A frag whose lane is blocked inside its own blast would drop at
            // the thrower's feet (the sandbox's wall stop): do not throw into
            // the wall in front of you [guess].
            if ((fx & GearEffect.Blast) != 0 && !ThrowLaneClear(feet, throwAt))
                continue;
            g.ThrowItem = k;
            g.ThrowAt = throwAt;
            g.ThrowAimUntil = _now + 0.7;
            // Only a frag's aim is counted; a flash also uses BlastTarget's clump.
            g.ThrowAimKind = (fx & GearEffect.Blast) != 0 ? (byte)aim : (byte)0;
            return true;
        }
        return false;
    }

    /// <summary>
    /// A point to throw a blast at, the best of two kinds (2026-11-26):
    /// <list type="bullet">
    /// <item>a seen clump — two or more enemies together, or one seen lately
    /// that has gone behind cover (one in the open is shot, not grenaded);</item>
    /// <item>an objective's area — an enemy group working or guarding one of
    /// ours, or the defenders holding one we are taking. The aim is the
    /// area's ground, not a seen enemy, so a blind clear-then-rush throw is
    /// possible.</item>
    /// </list>
    /// <paramref name="objectiveAreas"/> is false for a flash, which is not a
    /// frag and keeps its old targets. Near an objective the teammate guard
    /// is imperfect (see <see cref="BlastClear"/>); away from them it is
    /// strict. Null for none.
    /// </summary>
    private Vector3? BlastTarget(Agent a, GearState g, Vector3 feet, float reach, float blast, float minRange, bool objectiveAreas, out BlastAim aim, out bool isNemesis)
    {
        aim = BlastAim.None;
        isNemesis = false;
        Vector3? best = null;
        float bestScore = 0;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            bool hidden = track.State == TrackState.Lost && _now - track.SeenAt < 8;
            bool visible = track.State == TrackState.Visible;
            if (!hidden && !visible)
                continue;
            float d = Vector2.Distance(Flat(feet), track.Position);
            if (d < minRange || d > reach * 0.95f)
                continue;
            int with = 0;
            for (int u = 0; u < MaxTracks; u++)
                if (u != t && a.Tracks[u].State is TrackState.Visible or TrackState.Lost
                    && Vector2.Distance(a.Tracks[u].Position, track.Position) < blast * 0.6f)
                    with++;
            if (!hidden && with == 0)
                continue; // one enemy in the open is shot, not grenaded
            if (!BlastClear(a, g, track.Position, blast, NearObjective(track.Position)))
                continue;
            // A visible clump is a first-class target, not a rare habit: it
            // outranks a hidden single, and a hidden pair still ranks above.
            bool nemesis = hidden && EdgeOf(a, track.Entity, RelationKind.Anger) >= StrongAnger;
            float score = (with > 0 ? (visible ? 1.2f : 0.95f) + 0.5f * with : 1f) * (nemesis ? 1.8f : 1f);
            if (score > bestScore)
            {
                bestScore = score;
                best = new Vector3(track.Position, track.Height);
                aim = BlastAim.Clump;
                isNemesis = nemesis;
            }
        }
        if (!objectiveAreas)
            return best;
        for (int s = 0; s < _sites.Length; s++)
        {
            ref Site site = ref _sites[s];
            float d = Vector2.Distance(Flat(feet), site.Position);
            if (d < minRange || d > reach * 0.95f)
                continue;
            int near = 0;
            for (int t = 0; t < MaxTracks; t++)
            {
                ref Track track = ref a.Tracks[t];
                if (track.State is not (TrackState.Visible or TrackState.Lost) || _now - track.SeenAt > ObjectiveSeenS)
                    continue;
                if (Vector2.Distance(track.Position, site.Position) <= site.Radius + ObjectiveAreaPad)
                    near++;
            }
            bool ours = site.Owner == a.Team || site.Owner != NoTeam && !_hostile[a.Team * 256 + site.Owner];
            bool enemyAtWork = site.Worker >= 0 && site.WorkerTeam != a.Team && _now - site.WorkerAt < 3;
            BlastAim kind;
            float score;
            if (ours)
            {
                // Our own objective: an enemy group working it, or holding it against us.
                if (!enemyAtWork && near < 2)
                    continue;
                kind = BlastAim.OurObjective;
                score = 1.9f + 0.35f * near + (enemyAtWork ? 1f : 0f);
            }
            else
            {
                // The other side holds it, settled, and this team can work it:
                // the objective we are about to push. Blind into the area when
                // this bot is playing that site and near it; otherwise only at
                // a seen group. High enough to beat a clump on the same spot:
                // the area, not the seen enemy, is the target.
                if (site.Owner == NoTeam || StanceOf(s, a.Team) != Stance.Take)
                    continue;
                bool onItsWay = a.Site == s && d < Scaled(40f);
                if (near == 0 && !onItsWay)
                    continue;
                kind = BlastAim.PushObjective;
                score = 1.8f + 0.35f * near + (a.Site == s ? 0.7f : 0f);
            }
            // Aim at the ground the area is worked from (the thing itself if
            // no floor is reachable); the hand's scatter spreads it round the area.
            Vector2 at = site.Reachable ? site.Stand : site.Position;
            float atZ = site.Reachable ? site.StandZ : site.Height;
            if (!BlastClear(a, g, at, blast, nearObjective: true))
                continue;
            if (score > bestScore)
            {
                bestScore = score;
                best = new Vector3(at, atZ);
                aim = kind;
            }
        }
        return best;
    }

    /// <summary>
    /// Whether a blast may go here: strictly never with a teammate in it,
    /// except near an objective, where both sides crowd and the guard is
    /// imperfect — still biased to avoid (a mate near the middle always
    /// vetoes, and more mates make it likelier to veto), but sometimes wrong,
    /// as real people were. Strict away from objectives. [guess]
    /// </summary>
    private bool BlastClear(Agent a, GearState g, Vector2 at, float blast, bool nearObjective)
    {
        float nearest = NearestTeammate(a, at, blast + 2f);
        if (nearest >= blast + 2f)
            return true;
        if (!nearObjective)
            return false; // strict away from objectives
        // Near one, still biased to avoid: a mate at the middle is almost
        // never risked, a fringe one now and then, and more mates veto more.
        float closeness = nearest / (blast + 2f);
        int mates = TeammatesNear(a, at, blast + 2f);
        float risk = ObjectiveTeamRisk * closeness / (1f + 0.5f * (mates - 1));
        return g.Rng.NextFloat() < risk;
    }

    /// <summary>
    /// Whether the first few metres of a throw's lane are open: a person does
    /// not throw a frag into the wall in front of them [guess]. The sandbox
    /// drops a throw at the wall it hits, which would put it at the thrower's
    /// feet; live MAG's server arc goes over it, so only the near wall counts.
    /// </summary>
    private bool ThrowLaneClear(Vector3 feet, Vector3 at)
    {
        Vector2 flat = Flat(at) - Flat(feet);
        float d = flat.Length();
        if (d < 0.5f)
            return false;
        Vector2 dir = flat / d;
        Vector3 hand = feet + new Vector3(0, 0, 1.4f);
        // Only the wall right in front: further out, the server's arc (and
        // people) would clear it, and the sandbox's stop is its own stand-in.
        float reach = MathF.Min(d, 5f);
        for (float m = 2f; m < reach; m += 1.5f)
        {
            Vector3 q = new(Flat(feet) + dir * m, feet.Z + (at.Z - feet.Z) * (m / d) + 0.5f);
            if (!MapLineOfSight(hand, q))
                return false;
        }
        return true;
    }

    /// <summary>The nearest teammate within a radius of a point, metres; float.MaxValue for none.</summary>
    private float NearestTeammate(Agent a, Vector2 at, float radius)
    {
        float best = float.MaxValue;
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (i == a.EntityIndex || _entitySeenTick[i] != _tick || e.Kind != EntityKind.Player || e.Team != a.Team || (e.Flags & (EntityFlags.Alive | EntityFlags.Downed)) == 0)
                continue;
            float d = Vector2.Distance(at, new Vector2(e.X, e.Y));
            if (d < best)
                best = d;
        }
        return best < radius ? best : float.MaxValue;
    }

    /// <summary>How many teammates stand within a radius of a point.</summary>
    private int TeammatesNear(Agent a, Vector2 at, float radius)
    {
        int n = 0;
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (i != a.EntityIndex && _entitySeenTick[i] == _tick && e.Kind == EntityKind.Player && e.Team == a.Team && (e.Flags & (EntityFlags.Alive | EntityFlags.Downed)) != 0
                && Vector2.DistanceSquared(at, new Vector2(e.X, e.Y)) < radius * radius)
                n++;
        }
        return n;
    }

    private bool TeammateNear(Agent a, Vector2 at, float radius) => NearestTeammate(a, at, radius) < radius;

    /// <summary>Whether a point is in an objective's area: within its work radius and a short way out [guess].</summary>
    private bool NearObjective(Vector2 at)
    {
        for (int s = 0; s < _sites.Length; s++)
        {
            ref Site site = ref _sites[s];
            float r = site.Radius + ObjectiveAreaPad;
            if (Vector2.DistanceSquared(at, site.Position) <= r * r)
                return true;
        }
        return false;
    }

    /// <summary>Nobody of its own side, the thrower included, may be this near where gas goes down, metres: the cloud's size, the same on any map [guess].</summary>
    private const float GasClearM = 8f;

    /// <summary>Gas onto an objective of this side's that an enemy is working or near [wiki: "preventing the deactivation of pending objectives"].</summary>
    private Vector3? GasTarget(Agent a, Vector3 feet, float reach)
    {
        for (int s = 0; s < _sites.Length; s++)
        {
            ref Site site = ref _sites[s];
            bool enemyAtIt = site.Worker >= 0 && site.WorkerTeam != a.Team && _now - site.WorkerAt < 2;
            float d = Vector2.Distance(Flat(feet), site.Position);
            if (enemyAtIt && d > GasClearM && d < reach * 0.95f && !TeammateNear(a, site.Position, GasClearM))
                return new Vector3(site.Stand, site.StandZ);
        }
        return null;
    }

    // ---- Smoke  ----
    // in a Darien match (2026-11-24) bots threw smoke onto the
    // objectives over and over: both sides, at their own and the enemy's,
    // whenever there was shooting there. A cloud sat within 8 m of A half
    // the match, and every bot inside one was blind. Smoke is a tool for a
    // moment: covering a push across ground a known enemy can see, or
    // getting away. It goes between the thrower and that enemy, a few metres
    // out, never onto a cloud (or a smoke grenade) already there, whoever's.

    /// <summary>How far out from the thrower, at most, smoke goes on the line to the threat, metres [guess].</summary>
    private const float SmokeOut = 8f;
    /// <summary>A threat this recent, seconds, is still one to hide from [guess].</summary>
    private const float SmokeThreatS = 5f;
    /// <summary>Further than this from where it is going, metres, a bot is crossing to it, not there [guess].</summary>
    private const float SmokePushFrom = 12f;

    /// <summary>
    /// Where to throw smoke now, or null: to cover a push (on its way to an
    /// objective it is taking, a teammate to revive or a structure to repair,
    /// still well short of it) or an escape (hurt, or pinned with no cover),
    /// in sight of a known enemy. The cloud goes on the line between them,
    /// near the thrower, and never where smoke already is or is coming.
    /// </summary>
    private Vector3? SmokeTarget(Agent a, Vector3 feet, float reach, float area)
    {
        Vector2 me = Flat(feet);
        bool escape = (_entities[a.EntityIndex].Health < 254 * 0.5f || a.Suppression >= SuppressionPinned) && !a.HasCover;
        bool push = false;
        if (a.Goal == Goal.Assist && PatientIndex(a) is int i and >= 0)
            push = Vector2.Distance(me, PositionOf(i)) > SmokePushFrom;
        else if (a.Goal == Goal.Repair && a.RepairSite >= 0 && a.RepairSite < _repairs.Length)
            push = Vector2.Distance(me, _repairs[a.RepairSite].Position) > SmokePushFrom;
        // Sent to take an objective: on its way there, or fighting on the way (the enemy it sees is who it hides from).
        // 2026-11-24: the attackers now reach the objective's ground (a
        // rusher drives to ~13 m of the stand), where a crossing throw lands
        // on the objective itself — A2's "never onto the objective" broke in
        // the smoke test (1 of 17 clouds within 8 m). The push smoke is for
        // the crossing: none once the thrower is within a cloud's reach of
        // the stand it is taking — that is a fight there, not a crossing.
        else if (a.Goal is Goal.Objective or Goal.Engage && PlaysSite(a) && StanceOf(a.Site, a.Team) == Stance.Take)
            push = Vector2.Distance(me, _sites[a.Site].Stand) > SmokePushFrom + SmokeOut;
        if (!push && !escape)
            return null;
        // The enemy it is hiding from: the nearest one it sees, or saw a moment ago, that can see it.
        Vector3 chest = feet + new Vector3(0, 0, ChestHeight);
        Vector2? threat = null;
        float best = float.MaxValue;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            if (track.State is not (TrackState.Visible or TrackState.Lost) || _now - track.SeenAt > SmokeThreatS)
                continue;
            float d = Vector2.Distance(me, track.Position);
            if (d < ByGun(10f) || d > ByGun(90f) || d >= best)
                continue; // closer than that it is a fight, not a crossing
            if (!MapLineOfSight(new Vector3(track.Position, track.Height + EyeHeight), chest))
                continue; // it is not in their view: nothing to hide
            best = d;
            threat = track.Position;
        }
        if (threat is not { } enemy)
            return null;
        float out_ = MathF.Min(SmokeOut, MathF.Min(0.35f * best, reach * 0.95f));
        Vector2 at = me + Vector2.Normalize(enemy - me) * out_;
        if (SmokeThere(a, at, area))
            return null;
        return new Vector3(at, feet.Z);
    }

    /// <summary>Whether a smoke cloud, a smoke grenade on its way or about to go off, or a teammate's throw just made already covers this spot (clouds closer than 0.6 of their two sizes overlap too much [guess]).</summary>
    private bool SmokeThere(Agent a, Vector2 at, float area)
    {
        foreach ((int index, GearItem item) in Areas())
        {
            if ((item.Effects & GearEffect.Smoke) != 0
                && Vector2.DistanceSquared(at, PositionOf(index)) < (area + MathF.Max(1f, item.Spec.AreaM)) * (area + MathF.Max(1f, item.Spec.AreaM)) * 0.64f)
                return true;
        }
        foreach (Agent other in _agents)
        {
            if (other == a || other.Team != a.Team || other.Gear is not { } og || og.ThrowItem < 0 || _now - og.ThrowAimUntil > 6
                || og.ThrowItem >= og.Carried.Count || (og.Carried[og.ThrowItem].Item.Effects & GearEffect.Smoke) == 0)
                continue;
            if (Vector2.DistanceSquared(at, Flat(og.ThrowAt)) < area * area * 2.56f)
                return true;
        }
        return false;
    }

    // ---- anti-vehicle mines on the routes enemy vehicles use ----

    /// <summary>Where each side has seen enemy vehicles driving lately: a point every so many metres along their tracks, and when.</summary>
    private readonly Dictionary<byte, List<(Vector3 At, double When)>> _vehicleTrails = [];
    /// <summary>Trail points closer than this are one; older than this are forgotten; at most this many per side [guess, all].</summary>
    private float TrailStepM => Scaled(12f);
    private const float TrailLifeS = 240f;
    private const int TrailCap = 64;
    /// <summary>A mine goes down when the bot is this close to a trail point, metres [guess].</summary>
    private const float TrailMineNearM = 5f;

    /// <summary>A vehicle of the other side seen by this team, moving: a point on its route.</summary>
    private void NoteVehicleTrail(byte team, int entityIndex)
    {
        ref EntityRecord e = ref _entities[entityIndex];
        NoteVehicleTrail(team, new Vector3(e.X, e.Y, e.Z), new Vector2(e.Vx, e.Vy));
    }

    internal void NoteVehicleTrail(byte team, Vector3 at, Vector2 velocity)
    {
        if (velocity.LengthSquared() < 4f)
            return; // parked: not a route
        if (!_vehicleTrails.TryGetValue(team, out List<(Vector3 At, double When)>? trail))
            _vehicleTrails[team] = trail = [];
        trail.RemoveAll(p => _now - p.When > TrailLifeS);
        for (int i = 0; i < trail.Count; i++)
        {
            if (Vector2.DistanceSquared(Flat(trail[i].At), Flat(at)) < TrailStepM * TrailStepM)
            {
                trail[i] = (trail[i].At, _now);
                return;
            }
        }
        if (trail.Count >= TrailCap)
            trail.RemoveAt(0);
        trail.Add((at, _now));
    }

    /// <summary>
    /// An anti-vehicle mine (a placed blast whose targets are vehicles) laid
    /// on a route its side has seen enemy vehicles use, when the bot's way
    /// takes it across one and nobody is in sight: the engineer's and the
    /// thrower's habit, a few minutes apart [guess at the rates].
    /// </summary>
    private bool PlanTrailMine(Agent a, GearState g, ref EntityRecord me, Vector2 position)
    {
        if (_now < a.NextTrailMineAt || !_vehicleTrails.TryGetValue(a.Team, out List<(Vector3 At, double When)>? trail) || trail.Count == 0 || SeesAnyone(a))
            return false;
        a.NextTrailMineAt = _now + 1.5;
        for (int k = 0; k < g.Carried.Count; k++)
        {
            CarriedGear c = g.Carried[k];
            if (c.Item.Use != GearUse.Place || c.Left == 0 || _now < c.ReadyAt || (c.Item.Effects & GearEffect.Blast) == 0
                || c.Item.Spec.Targets is not { } targets || !targets.Contains("vehicle"))
                continue;
            int near = -1;
            for (int i = 0; i < trail.Count; i++)
            {
                if (_now - trail[i].When <= TrailLifeS && Vector2.DistanceSquared(Flat(trail[i].At), position) < TrailMineNearM * TrailMineNearM
                    && MathF.Abs(trail[i].At.Z - me.Z) < 2.5f)
                {
                    near = i;
                    break;
                }
            }
            if (near < 0)
                return false;
            a.NextTrailMineAt = _now + 25;
            if (g.Rng.NextFloat() > 0.25f + 0.5f * MathF.Max(g.Habits.Engineer, g.Habits.Thrower))
                return false;
            // Laid within the item's reach (the body checks it), toward the route point.
            Vector2 to = Flat(trail[near].At) - position;
            float reach = MathF.Max(1f, c.Item.Spec.ReachM) * 0.8f;
            Vector3 at = new(to.Length() > reach ? position + Vector2.Normalize(to) * reach : Flat(trail[near].At), me.Z);
            if (!MapOnFloor(at))
                return false;
            Use(a, g, k, 0, at);
            Stats.TrailMines++;
            return true;
        }
        return false;
    }

    /// <summary>A mine laid where it camps or keeps a post, a step in front, once a stay, up to the item's limit [wiki: snipers guard their approaches with them].</summary>
    private bool PlanMine(Agent a, GearState g, ref EntityRecord me, Vector2 position)
    {
        if (!(a.AtCamp || a.HasPost && Vector2.Distance(position, a.PostPoint) < 2f) || _now < g.NextMineAt || SeesAnyone(a))
            return false;
        for (int k = 0; k < g.Carried.Count; k++)
        {
            CarriedGear c = g.Carried[k];
            if (c.Item.Use != GearUse.Place || c.Left == 0 || _now < c.ReadyAt || (c.Item.Effects & GearEffect.Blast) == 0
                || c.Item.Spec.Targets is { } targets && !targets.Contains("person"))
                continue;
            g.NextMineAt = _now + ByLife(60f);
            if (g.Rng.NextFloat() > 0.3f + 0.4f * g.Habits.Thrower)
                return false;
            float watch = a.AtCamp ? a.CampWatch : a.PostLook;
            Vector2 dir = new(MathF.Cos(watch), MathF.Sin(watch));
            float reach = MathF.Max(1f, c.Item.Spec.ReachM);
            Vector2 at = position + dir * reach * 0.8f;
            if (!MapOnFloor(new Vector3(at, me.Z)))
                return false;
            Use(a, g, k, 0, new Vector3(at, me.Z));
            return true;
        }
        return false;
    }

    /// <summary>
    /// The throw itself: turn to face the point for a moment (eyes on it,
    /// as a person lines one up), then let go: the command names the point
    /// the bot means it to land, its own error already in it.
    /// </summary>
    private bool RunThrow(Agent a, GearState g, ref EntityRecord me, Vector2 position)
    {
        if (g.ThrowItem < 0)
            return false;
        Vector3 at = g.ThrowAt;
        a.Intent.HasLook = true;
        a.Intent.LookPoint = at + new Vector3(0, 0, 1f);
        a.Intent.Fire = false;
        a.Intent.Sprint = false;
        float want = MathF.Atan2(at.Y - position.Y, at.X - position.X);
        bool facing = MathF.Abs(WrapAngle(want - me.Yaw)) < 0.35f;
        if (!facing && _now < g.ThrowAimUntil)
            return true;
        int k = g.ThrowItem;
        g.ThrowItem = -1;
        if (k < g.Carried.Count && g.Carried[k].Left != 0)
        {
            GearEffect thrownFx = g.Carried[k].Item.Effects;
            Use(a, g, k, 0, at);
            OnSelfThrowPush(a, Flat(at), thrownFx);
            if (g.ThrowAimKind == (byte)BlastAim.Clump)
            {
                Stats.FragsAtClump++;
                if (NearObjective(Flat(at)))
                    Stats.FragsAtClumpNearObjective++;
            }
            else if (g.ThrowAimKind == (byte)BlastAim.OurObjective)
                Stats.FragsAtOurObjective++;
            else if (g.ThrowAimKind == (byte)BlastAim.PushObjective)
                Stats.FragsAtPushObjective++;
            // The next throw of anything waits a while: nobody empties their
            // pockets. A frag's wait is shorter than before (2026-11-26) so
            // the raised habit shows; how far is [guess] until grenades a life
            // are measured. The other items keep their old wait.
            float wait = g.ThrowAimKind != 0 ? 15f : 20f;
            g.NextThrowAt = _now + g.Rng.LogNormal(wait, 0.5f) * (1.3f - 0.6f * g.Habits.Thrower);
        }
        g.ThrowAimKind = 0;
        return true;
    }

    // ---- Item 5: launchers (aim_fire), at people too (2026-11-22) ----

    /// <summary>How long a raised launcher takes before it can fire, and how close the aim must be, radians [guess].</summary>
    private const float RaiseS = 0.7f, RocketAimRad = 0.03f;

    /// <summary>
    /// Rockets at people (2026-12-15, after a live Baku match: "they
    /// really love rockets and are deadly accurate with them"): how much
    /// rarer than before a bot reaches for one at people, how much rarer
    /// again at a target on the move (faster than <see cref="RocketMovingMs"/>),
    /// and each shot's miss: a spread of this many metres per metre of range,
    /// plus more with the bot's own aim noise [guess, all]. Rockets at
    /// vehicles and guns miss the same way since 2026-12-22: with no miss at all
    /// every one hit, and a live match's turrets were all down in two minutes.
    /// </summary>
    private const float RocketAtPeopleMult = 0.5f, RocketMovingMult = 0.5f, RocketMovingMs = 2f,
        RocketMissPerM = 0.025f, RocketMissNoisePerM = 0.08f;

    /// <summary>
    /// Whether to bring the launcher up, and at whom: when it is the best
    /// tool for the moment, as it was put ("they can be used on
    /// people/bots too"): two or more enemies together, an enemy who has
    /// just gone behind cover (the blast reaches round it), or one standing
    /// at medium range for a sure kill. Never point blank (its own blast),
    /// never with a teammate near the point; by habit (throwers and anchors
    /// more), never every time.
    /// </summary>
    private bool PlanRocket(Agent a, GearState g, ref EntityRecord me, Vector2 position)
    {
        if (g.RocketItem >= 0 || _now < g.NextRocketAt || a.Interacting || a.Intent.UseItem)
            return false;
        g.NextRocketAt = _now + 0.8 + g.Rng.NextFloat() * 0.6;
        int k = -1;
        for (int i = 0; i < g.Carried.Count; i++)
        {
            CarriedGear c = g.Carried[i];
            if (c.Item.Use == GearUse.AimFire && (c.Item.Effects & GearEffect.Blast) != 0 && c.Left != 0 && _now >= c.ReadyAt
                && (c.Item.Spec.Targets is not { } targets || targets.Contains("person") || targets.Contains("vehicle")))
            {
                k = i;
                break;
            }
        }
        if (k < 0)
            return false;
        ItemSpec spec = g.Carried[k].Item.Spec;
        // An enemy vehicle in reach and in sight comes first, and nearly always (World.Armour.cs).
        if (AntiVehicle(spec) && VehicleRocketTarget(a, spec, position, out uint vehicle, out Vector3 vehicleAt, out _)
            && g.Rng.NextFloat() < VehicleRocketChance(a, g))
        {
            RaiseLauncher(a, g, k, vehicle, vehicleAt);
            g.RocketMiss = RocketMissFor(a, g, position, vehicleAt);
            Stats.RocketsAtVehicles++;
            return true;
        }
        if (spec.Targets is { } forWhom && !forWhom.Contains("person"))
            return false;
        float blast = MathF.Max(spec.BlastM, 1f), minRange = MathF.Max(10f, 2.5f * blast);
        uint best = 0;
        Vector3 at = default;
        float bestScore = 0;
        for (int t = 0; t < MaxTracks; t++)
        {
            ref Track track = ref a.Tracks[t];
            bool visible = track.State == TrackState.Visible, hidden = track.State == TrackState.Lost && _now - track.SeenAt < 6;
            if (!visible && !hidden)
                continue;
            float d = Vector2.Distance(position, track.Position);
            if (d < minRange || d > ByGun(a, 90f))
                continue;
            int with = 0;
            for (int u = 0; u < MaxTracks; u++)
                if (u != t && a.Tracks[u].State is TrackState.Visible or TrackState.Lost && Vector2.Distance(a.Tracks[u].Position, track.Position) < blast * 1.2f)
                    with++;
            float score = with > 0 ? 1f + 0.4f * with      // a group
                : hidden ? 0.7f                             // round the cover
                : d is > 20f and < 70f && track.Velocity.LengthSquared() < 4f ? 0.45f   // a sure kill on someone standing
                : 0;
            if (track.Velocity.LengthSquared() > RocketMovingMs * RocketMovingMs)
                score *= RocketMovingMult; // someone walking or running about is a poor rocket target
            if (score <= 0 || TeammateNear(a, track.Position, blast + 2f))
                continue;
            if (score > bestScore)
            {
                bestScore = score;
                best = track.Entity;
                // At the feet for a blast round cover or among several, the chest for a direct hit.
                at = new Vector3(track.Position, track.Height + (visible && with == 0 ? ChestHeight : 0.4f));
            }
        }
        float rocketeer = 0.35f * g.Habits.Thrower
            + (a.P.Archetype is PlayArchetype.Menace or PlayArchetype.Gearhead or PlayArchetype.Breacher ? 0.25f : 0f)
            + 0.15f * (a.P.Aggression - 0.55f)
            + (a.Mood == Mood.Reckless ? 0.25f : 0f);
        float grind = RocketGrind(a) ? 4f : 1f; // grinding launcher kills: twice the old rate at people (World.Challenges.cs)
        if (bestScore <= 0 || g.Rng.NextFloat() >= bestScore * (0.06f + rocketeer) * RocketAtPeopleMult * grind)
            return false;
        RaiseLauncher(a, g, k, best, at);
        // The miss this shot will have, as a person's: wider further out and with shakier hands.
        g.RocketMiss = RocketMissFor(a, g, position, at);
        return true;
    }

    private static Vector3 RocketMissFor(Agent a, GearState g, Vector2 position, Vector3 at)
    {
        float sigma = Vector2.Distance(position, new Vector2(at.X, at.Y)) * (RocketMissPerM + RocketMissNoisePerM * a.P.AimNoise);
        return new Vector3(g.Rng.Gaussian() * sigma, g.Rng.Gaussian() * sigma, g.Rng.Gaussian() * sigma * 0.3f);
    }

    /// <summary>Brings a launcher up at a target: the command names the item with no target and no point.</summary>
    private void RaiseLauncher(Agent a, GearState g, int k, uint best, Vector3 at)
    {
        g.RocketItem = k;
        g.RocketEntity = best;
        g.RocketAt = at;
        g.RocketMiss = default; // PlanRocket sets each shot's own
        g.RocketRaisedAt = _now;
        g.RocketUntil = _now + 4;
        g.RocketFireUntil = 0;
        // Bring it up: the command names the item with no target and no point.
        g.Command = new CommandRecord { Slot = (ushort)a.Slot, Kind = CommandKind.UseItem, Id = (ushort)g.Carried[k].Item.Id, X = float.NaN, Y = float.NaN, Z = float.NaN };
        g.HasCommand = true;
        RecordGear(a, "use", g.Carried[k].Item.Id, 0, null, null, null);
    }

    /// <summary>
    /// A raised launcher: stand, line up on the point through the ordinary
    /// hands (so it misses as a person does, and does not lead a runner),
    /// and squeeze once the raise is done and the aim is close; give up
    /// after a few seconds if it never lines up.
    /// </summary>
    private bool RunRocket(Agent a, GearState g, ref EntityRecord me, Vector2 position)
    {
        if (g.RocketItem < 0)
            return false;
        int k = g.RocketItem;
        if (_now > g.RocketUntil || k >= g.Carried.Count || g.Carried[k].Left == 0)
        {
            g.RocketItem = -1;
            g.NextRocketAt = _now + 8;
            return false;
        }
        int t = FollowRocketVehicle(g) ? -1 : FindTrack(a, g.RocketEntity);
        if (t >= 0 && a.Tracks[t].State == TrackState.Visible)
            g.RocketAt = new Vector3(a.Tracks[t].Position, a.Tracks[t].Height + (g.RocketAt.Z - a.Tracks[t].Height > 1f ? ChestHeight : 0.4f));
        a.Intent.HasLook = true;
        a.Intent.LookPoint = g.RocketAt + g.RocketMiss;
        a.Intent.Sprint = false;
        a.Intent.Reload = false;
        a.Intent.Speed = MathF.Min(a.Intent.Speed, 0.3f);
        a.Intent.Fire = _now < g.RocketFireUntil;
        if (g.RocketFireUntil > 0)
        {
            if (_now >= g.RocketFireUntil)
            {
                // Fired: the count and the reload are spent.
                CarriedGear c = g.Carried[k];
                if (c.Left > 0)
                    c.Left--;
                c.ReadyAt = _now + MathF.Max(MathF.Max(c.Item.Spec.CooldownS, c.Item.Spec.ReloadS), 3f);
                g.Carried[k] = c;
                g.RocketItem = -1;
                g.NextRocketAt = _now + g.Rng.LogNormal(15f, 0.5f);
                Stats.CountGearUse(GearUse.AimFire, c.Item.Effects);
                Stats.RocketsFired++;
            }
            return true;
        }
        Vector3 eye = new(position, me.Z + EyeHeight);
        Vector3 d = g.RocketAt + g.RocketMiss - eye;
        float yawError = MathF.Abs(WrapAngle(MathF.Atan2(d.Y, d.X) - me.Yaw));
        float pitchError = MathF.Abs(MathF.Atan2(d.Z, MathF.Sqrt(d.X * d.X + d.Y * d.Y)) - me.Pitch);
        if (_now - g.RocketRaisedAt >= RaiseS && yawError < RocketAimRad * (1 + a.P.AimNoise * 4) && pitchError < RocketAimRad * 2)
        {
            g.RocketFireUntil = _now + 0.3; // hold the trigger a moment: the hand's delay
            // For the replay: where it fires from and at (the aim point it lined up on).
            RecordGear(a, "fire", g.Carried[k].Item.Id, g.RocketEntity, g.RocketAt, null, null);
        }
        return true;
    }
}
