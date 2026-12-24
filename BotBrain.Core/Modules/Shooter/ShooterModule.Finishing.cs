using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Two kinds of target a person treated differently from a standing enemy:
///
/// <para><b>The downed.</b> In games with a downed state people shot an
/// enemy on the ground so their medics could not bring them back ("finish off
/// your enemies ... it's making sure they won't be revived by their own team").
/// Not everyone did, and nobody did it with a live enemy still shooting at
/// them. A bot finishes a downed enemy in its view, by persona: veterans and
/// the aggressive mostly do, the timid and the busy mostly don't, and never
/// while another enemy is in sight or the shooting is still on around it.</para>
///
/// <para><b>Parachutists.</b> People shot at enemies coming down on
/// parachutes, snipers most of all, and mostly missed: a slow, drifting figure
/// falling across the sky is hard to lead. Marksmen and campers take the
/// long shot at a chute that their ordinary hold-fire range would pass on;
/// everyone's aim error on a chute is drawn much wider and walked in more
/// slowly, so even a veteran misses more than it hits.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>Furthest a downed enemy is worth walking the crosshair onto, metres [guess].</summary>
    private float FinishRange(Agent a) => Ctx.ByGun(a, 30f);
    /// <summary>Longest it keeps at one downed enemy before giving up on it, seconds [guess].</summary>
    private const float FinishPatience = 4f;
    /// <summary>How often a bot looks around for someone to finish, seconds: a scan of every entity.</summary>
    private const float FinishLookEvery = 0.6f;

    /// <summary>
    /// The chance this persona finishes off a downed enemy it sees, 0–1 [guess]:
    /// decision skill (veterans know revives undo kills) and aggression push it
    /// up, timidity down. Deterministic per persona (keyed hash), so the same bot
    /// is the same kind of player every match.
    /// </summary>
    internal static float FinishHabit(MindFrame p) =>
        Math.Clamp(p.Own("finish_off", -0.1f, 0.25f)
            + 0.45f * p.Savvy + 0.55f * (p.Aggression - 0.55f) + 0.06f * p.BoldnessTrait + 0.15f, 0.03f, 0.9f);

    /// <summary>
    /// After nothing upright is in sight: a downed enemy in view and in reach
    /// that this bot is the kind to finish. Takes it as the fight's target (a
    /// track made for it, kept alive by <see cref="PerceptionSystem.KeepFinishTrack"/>) and
    /// returns true.
    /// </summary>
    private bool ConsiderFinish(Agent a, Vector2 position)
    {
        if (a.Combat.FinishEntity != 0 && _now < a.Combat.FinishUntil && a.Goal == Goal.Engage && a.TargetEntity == a.Combat.FinishEntity)
        {
            int held = FindTrack(a, a.Combat.FinishEntity);
            if (held >= 0 && a.Perception.Tracks[held].State == TrackState.Visible)
            {
                a.TargetTrack = held;
                a.Trace.Why = "finishing off a downed enemy";
                return true;
            }
        }
        a.Combat.FinishEntity = 0;
        if (_now < a.Combat.NextFinishLookAt || Ctx.BitFire == 0)
            return false;
        a.Combat.NextFinishLookAt = _now + FinishLookEvery;
        // Never with the shooting still on round it: a person deals with the live ones first.
        if (_now - a.Combat.LastAttackedAt < 2 || a.Combat.Suppression > 2 || a.Ammo == 0)
            return false;
        ref EntityRecord me = ref _entities[a.EntityIndex];
        Vector3 eye = new(position, me.Z + EyeHeight);
        Vector2 facing = new(MathF.Cos(me.Yaw), MathF.Sin(me.Yaw));
        float cosFov = MathF.Cos(a.Hands.FovHalfAngleRad);
        float habit = FinishHabit(a.Mind);
        int best = -1;
        float bestDistance = FinishRange(a);
        for (int i = 0; i < Ctx.EntityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (Ctx.EntitySeenTick[i] != _tick || e.Kind != EntityKind.Player || (e.Flags & EntityFlags.Downed) == 0 || !Ctx.Hostile[a.Team * 256 + e.Team])
                continue;
            Vector2 to = new(e.X - position.X, e.Y - position.Y);
            float d = to.Length();
            if (d >= bestDistance)
                continue;
            if (d > 3f && Vector2.Dot(to / MathF.Max(d, 0.01f), facing) < cosFov)
                continue; // has to be in view: nobody turns round to look for bodies
            // Each downed enemy is its own draw: the same bot finishes some and walks past others.
            if (a.Mind.OwnUnit("finish_draw", (int)(e.Id ^ (uint)(_now / 30))) >= habit)
                continue;
            if (!Nav.MapLineOfSight(eye, new Vector3(e.X, e.Y, e.Z + PerceptionSystem.DownedHeight)))
                continue;
            best = i;
            bestDistance = d;
        }
        if (best < 0)
            return false;
        ref EntityRecord target = ref _entities[best];
        int slot = FindTrack(a, target.Id);
        if (slot < 0)
            slot = PerceptionSystem.AllocateTrack(a, bestDistance);
        if (slot < 0)
            return false;
        a.Perception.Tracks[slot] = new Track
        {
            State = TrackState.Visible,
            Entity = target.Id,
            Awareness = 1f,
            Position = new Vector2(target.X, target.Y),
            Height = target.Z,
            SeenAt = _now,
            VisibleSince = _now,
            Distance = bestDistance,
            Touched = true,
        };
        a.Combat.FinishEntity = target.Id;
        a.Combat.FinishUntil = _now + FinishPatience * HabitRange(a, 0.7f, 1.3f);
        a.TargetTrack = slot;
        a.TargetEntity = target.Id;
        a.Trace.Why = "finishing off a downed enemy";
        Stats.FinishesStarted++;
        SetGoal(a, Goal.Engage);
        return true;
    }

    /// <summary>Whether the track is the downed enemy this agent is finishing (aimed at the ground, not the chest).</summary>
    private static bool Finishing(Agent a, in Track track) => a.Combat.FinishEntity != 0 && track.Entity == a.Combat.FinishEntity;

    /// <summary>
    /// An enemy coming down on a parachute, or falling from a height: in the
    /// air and either dropping faster than a stumble, or well above the floor
    /// under it (bodies that send no vertical speed) [guess: 1 m/s, 3 m]. A jump
    /// is neither.
    /// </summary>
    private bool ChuteTarget(uint entity)
    {
        if (!_entityIndex.TryGetValue(entity, out int i) || (_entities[i].Flags & EntityFlags.Airborne) == 0)
            return false;
        ref EntityRecord e = ref _entities[i];
        // Coming down off a jump is not a parachute (WorldContext.Height.cs): that takes a canopy, or a long way to the floor.
        if (e.Vz < -1f && (!Ctx.HeightOn || (e.Flags & EntityFlags.Parachuting) != 0))
            return true;
        return _map.LandingUnder(new Vector3(e.X, e.Y, e.Z), out float floor, out _) && e.Z - floor > 3f;
    }

    /// <summary>How much wider the held aim error is drawn on a parachutist, and how much slower it is walked in [guess: hit rate on chutes well under half of the ground rate].</summary>
    internal const float ChuteAimSpread = 2.8f, ChuteWalkInSlower = 2.5f;

    /// <summary>
    /// Takes the long shot at a parachutist: a marksman's kit, a camper, or a
    /// holder at its post fires at a chute out to the gun's reach that its
    /// ordinary hold-fire range would leave alone [guess: 150 m].
    /// </summary>
    private bool TakesChuteShot(Agent a, float distance) =>
        distance < 150f
        && (a.Gear is { Kit.Role: KitRole.Marksman } || a.Mind.Archetype == PlayArchetype.Camper || a.Mind.Cast == CastKind.Holder || a.Goal == Goal.Camp);
}
