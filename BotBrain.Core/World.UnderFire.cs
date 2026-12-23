using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Being shot at: the senses and the first reaction, whoever fires and from
/// however far. What a bot then does about it, going after them, going round or
/// carrying on, is its own temper's business, in the grudges (World.Relations.cs),
/// the hunts (World.Roaming.cs) and the ways it takes (World.Routes.cs).
/// <para>A hit or a bullet close by says where to look and that there is someone to
/// find, so whoever fired it is made out much sooner than a stranger once the eyes
/// are on them, even past the usual view range. Ground where its side has just
/// been falling is known to the whole side, and minded as each one minds danger.</para>
/// <para>All sizes [guess]. With <c>perception.under_fire</c> off nothing here runs.</para>
/// </summary>
public sealed partial class World
{
    private PerceptionTuning SeeT => _tuning.Perception;

    /// <summary>Whether this enemy's fire has just told the bot where to look.</summary>
    private bool KnownByFire(Agent a, uint entity) => SeeT.UnderFire && a.FiredOnBy == entity && _now - a.FiredOnAt < SeeT.FiredOnS;

    /// <summary>Told by a hit or a near miss: remembered even while already squinting at someone.</summary>
    private void NoteFiredOn(Agent a, uint shooter)
    {
        a.FiredOnBy = shooter;
        a.FiredOnAt = _now;
    }

    /// <summary>The farthest a shooter is guessed at: the old cap, or as far as shots carry.</summary>
    private float GuessCap => SeeT.UnderFire ? SeeT.FarSight : 80f;

    /// <summary>
    /// An enemy whose fire is known, or who is already made out, past the view range:
    /// the one it is worth looking that far for. -1 when there is none.
    /// </summary>
    private int FarShooter(Agent a, Vector2 eye)
    {
        if (!SeeT.UnderFire || a.FiredOnBy == 0 || _now - a.FiredOnAt >= SeeT.FiredOnS || !_entityIndex.TryGetValue(a.FiredOnBy, out int i))
            return -1;
        ref EntityRecord e = ref _entities[i];
        if (e.Kind != EntityKind.Player || (e.Flags & EntityFlags.Alive) == 0 || _entitySeenTick[i] != _tick || !_hostile[a.Team * 256 + e.Team])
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
    private bool FacesFireAnyway(Agent a)
    {
        if (!SeeT.UnderFire || _now < a.ThreatLookFrom || _now >= a.ThreatLookUntil || a.FiredOnBy == 0 || _now - a.LastAttackedAt > 2)
            return false;
        if (a.Goal == Goal.Engage)
            return !SeesAnyone(a);
        return a.Intent.Interact && !SeesAnyone(a)
            && _entityIndex.TryGetValue(a.FiredOnBy, out int i) && Vector2.DistanceSquared(PositionOf(i), PositionOf(a.EntityIndex)) < ByGun(a, 40f) * ByGun(a, 40f)
            && PersonaHash.Unit(a.P.Seed ^ a.FiredOnBy, "looks_up", (int)(_now / 6)) < 0.85f - 0.5f * a.Char.Stubborn;
    }

    /// <summary>Gunfire this close turns heads more surely than a shot at the edge of hearing.</summary>
    private float HearChance(float chance, float distance) =>
        SeeT.UnderFire ? chance + (0.9f - chance) * MathF.Pow(Math.Clamp(1f - distance / SeeT.NearFireM, 0f, 1f), 0.5f) : chance;

    /// <summary>
    /// Hit by someone it cannot see and is too far from to answer: it mostly gets out
    /// of the line at once, the bold a little less often.
    /// </summary>
    private void HitFromAfar(Agent a, uint shooter, Vector3 from, bool sees)
    {
        if (!SeeT.UnderFire || sees || a.Mode != ControlMode.FootShooter || a.HasCover || a.Interacting || _now < a.CoverSearchAt
            || Vector2.Distance(PositionOf(a.EntityIndex), Flat(from)) < ByHeldGun(_entities[a.EntityIndex], a.P.HoldFireRange))
            return;
        if (PersonaHash.Unit(a.P.Seed, "out_of_line", (int)(_now * 2)) < 0.95f - 0.35f * a.P.Aggression)
            TakeCoverFrom(a, from, shooter);
    }

    private const int MaxFalls = 48;
    /// <summary>Where each side's players have lately fallen, whatever killed them.</summary>
    private readonly Queue<(byte Team, Vector2 At, double When)> _falls = [];

    private void NoteFall(byte team, Vector2 at)
    {
        if (!SeeT.UnderFire)
            return;
        if (_falls.Count >= MaxFalls)
            _falls.Dequeue();
        _falls.Enqueue((team, at, _now));
    }

    /// <summary>The ground its side has just been falling on, for a way's danger: weighed there by how much this player minds it.</summary>
    private void AddFallHeat(Agent a, List<(Vector2, float)> heat)
    {
        foreach ((byte team, Vector2 at, double when) in _falls)
            if (team == a.Team && _now - when < 3 * SeeT.FallFadeS)
                heat.Add((at, 0.5f * MathF.Exp(-(float)((_now - when) / SeeT.FallFadeS))));
    }
}
