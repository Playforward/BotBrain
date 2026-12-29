using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class PerceptionSystem
{
    /// <summary>Whether this enemy's fire has just told the bot where to look.</summary>
    private bool KnownByFire(Agent a, uint entity) => SeeT.UnderFire && a.Combat.FiredOnBy == entity && _now - a.Combat.FiredOnAt < SeeT.FiredOnS;

    /// <summary>Told by a hit or a near miss: remembered even while already squinting at someone.</summary>
    internal void NoteFiredOn(Agent a, uint shooter)
    {
        a.Combat.FiredOnBy = shooter;
        a.Combat.FiredOnAt = _now;
    }

    /// <summary>The farthest a shooter is guessed at: the old cap, or as far as shots carry.</summary>
    internal float GuessCap => SeeT.UnderFire ? SeeT.FarSight : 80f;

    /// <summary>
    /// An enemy whose fire is known, or who is already made out, past the view range:
    /// the one it is worth looking that far for. -1 when there is none.
    /// </summary>
    private int FarShooter(Agent a, Vector2 eye)
    {
        if (!SeeT.UnderFire || a.Combat.FiredOnBy == 0 || _now - a.Combat.FiredOnAt >= SeeT.FiredOnS || !_entityIndex.TryGetValue(a.Combat.FiredOnBy, out int i))
            return -1;
        ref EntityRecord e = ref _entities[i];
        if (e.Kind != EntityKind.Player || (e.Flags & EntityFlags.Alive) == 0 || Ctx.EntitySeenTick[i] != _tick || !Ctx.Hostile[a.Team * 256 + e.Team])
            return -1;
        float d2 = Vector2.DistanceSquared(eye, new Vector2(e.X, e.Y));
        return d2 > SeeT.ViewRange * SeeT.ViewRange && d2 < SeeT.FarSight * SeeT.FarSight ? i : -1;
    }

    /// <summary>
    /// Noticing made easier by what the bot already knows: someone near fills the
    /// view, so standing still or off to one side hides them less; someone whose
    /// fire gave them away is looked for.
    /// </summary>
    private float EasedNotice(Agent a, uint entity, float difficulty, float distance)
    {
        if (!SeeT.UnderFire)
            return difficulty;
        float near = Math.Clamp(1f - distance / SeeT.NearM, 0f, 1f);
        if (near > 0 && difficulty > 1f)
            difficulty = 1f + (difficulty - 1f) * (1f - SeeT.NearEase * MathF.Sqrt(near));
        if (KnownByFire(a, entity))
        {
            float far = distance / a.P.SpotDistance;
            difficulty = MathF.Min(difficulty, SeeT.FiredOnNotice * (1f + 0.25f * far * far));
        }
        return difficulty;
    }

    /// <summary>
    /// Hit by someone it does not see while its hands or its mind are elsewhere: still
    /// after an enemy who is out of sight, it turns at once; on a job, it looks up from
    /// it when they are near, unless it is the kind that carries on regardless.
    /// </summary>
    internal bool FacesFireAnyway(Agent a)
    {
        if (!SeeT.UnderFire || _now < a.Perception.ThreatLookFrom || _now >= a.Perception.ThreatLookUntil || a.Combat.FiredOnBy == 0 || _now - a.Combat.LastAttackedAt > 2)
            return false;
        if (a.Goal == Goal.Engage)
            return !SeesAnyone(a);
        if (Shooter.FinishesWhatItDoes(a))
            return false;
        return a.Intent.Interact && !SeesAnyone(a)
            && _entityIndex.TryGetValue(a.Combat.FiredOnBy, out int i) && Vector2.DistanceSquared(PositionOf(i), PositionOf(a.EntityIndex)) < Ctx.ByGun(a, 40f) * Ctx.ByGun(a, 40f)
            && PersonaHash.Unit(a.P.Seed ^ a.Combat.FiredOnBy, "looks_up", (int)(_now / 6)) < 0.85f - 0.5f * a.Char.Stubborn;
    }

    /// <summary>Gunfire this close turns heads more surely than a shot at the edge of hearing.</summary>
    internal float HearChance(float chance, float distance) =>
        SeeT.UnderFire ? chance + (0.9f - chance) * MathF.Pow(Math.Clamp(1f - distance / SeeT.NearFireM, 0f, 1f), 0.5f) : chance;

    private const int MaxFalls = 48;

    internal void NoteFall(byte team, Vector2 at)
    {
        if (!SeeT.UnderFire)
            return;
        if (Nav.Falls.Count >= MaxFalls)
            Nav.Falls.Dequeue();
        Nav.Falls.Enqueue((team, at, _now));
    }
}
