using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Friends at a fight (V2-D). On the way they keep together (ShooterModule.Company.cs). Within <see cref="FightReach"/> of an objective
/// both sides want they stop going by their lead and each does its part, which follows from who they are
/// (SocialGroupSystem.cs): Point goes in or stands where it would by itself, the Flanker goes round and comes in from the side, Overwatch
/// covers from a way back, Support stays by the lead. When it is over they are together again as before.
/// <para>Only where they go: how anybody aims, shoots or moves in a fight is not touched. Distances are the work order's, all [guess].
/// Off: <see cref="SocialTuning.AsymmetricRoles"/>.</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>How near an objective they split up; a little further before they are company again, so nobody goes to and fro at the edge.</summary>
    private float FightReach => Scaled(45f);
    private const float FightReachOut = 1.2f;
    /// <summary>How far to the side a flanker goes round, and how far from the objective Overwatch stands.</summary>
    private float RoundMin => Scaled(18f);
    private float RoundMax => Scaled(32f);
    private float CoverMin => Scaled(22f);
    private float CoverMax => Scaled(40f);
    /// <summary>A way round that takes longer than this is given up.</summary>
    private float RoundSeconds => Ctx.ByLife(14f);

    private static bool OwnGround(Agent a) => a.Social.PlaysPart is PartyRole.Point or PartyRole.Flanker or PartyRole.Overwatch;

    /// <summary>Once a decision, on foot: whether it is at a fight with its friends, and so what it does there.</summary>
    private void ConsiderPart(Agent a, Vector2 position)
    {
        if (!a.Mind.FriendRolesOn || a.Social.Party < 0)
            return;
        Mind.MayGoOff(a);
        PartyRole was = a.Social.PlaysPart, now = AtFightWithFriends(a, position) ? a.Mind.PartRole : PartyRole.Solo;
        if (now is not (PartyRole.Point or PartyRole.Flanker or PartyRole.Overwatch or PartyRole.Support))
            now = PartyRole.Solo;
        if (now == was)
            return;
        a.Social.PlaysPart = now;
        if (was == PartyRole.Solo)
            Stats.FriendParts[(int)(now - PartyRole.Point)]++;
        // Somewhere else to stand: out to its own place, or back by the others. One that would stay where it is stays there.
        if (a.Objectives.Role == Role.Defender && (now is PartyRole.Flanker or PartyRole.Overwatch || was is PartyRole.Flanker or PartyRole.Overwatch))
        {
            a.Objectives.HasPost = a.Objectives.PostDeep = false;
            a.Objectives.PostNextDrawAt = Math.Min(a.Objectives.PostNextDrawAt, _now);
            a.Nav.HasSteer = false;
        }
    }

    private bool AtFightWithFriends(Agent a, Vector2 position)
    {
        if (!PlaysSite(a) || a.Objectives.Role is not (Role.Defender or Role.Attacker) || !a.Mind.WithCompany || a.Mind.HasGoneOff)
            return false;
        ref Site s = ref _sites[a.Objectives.Site];
        float reach = Ctx.BySite(s, 45f) * (a.Social.PlaysPart == PartyRole.Solo ? 1f : FightReachOut);
        return s.Carry == 0 && Vector2.DistanceSquared(position, s.Stand) <= reach * reach && FoughtOver(a, ref s) && FriendAtSite(a);
    }

    /// <summary>Whether both sides want it now: work to do there, or an enemy known to be by it.</summary>
    private bool FoughtOver(Agent a, ref Site s) => StanceOf(a.Objectives.Site, a.Team) switch
    {
        Stance.Take or Stance.Stop or Stance.Guard => true,
        Stance.Hold => Ctx.BelievedEnemyNear(a, s.Position, AttackReach, 4f) || Ctx.ContactNear(a.Team, s.Position, AttackReach, s.StandZ),
        _ => false,
    };

    /// <summary>
    /// Whether a friend plays the same objective, on its way or there. Waiting for one to be there too was tried (2026-12-24): three
    /// full-size matches gave no sign that friends keep closer for it.
    /// </summary>
    private bool FriendAtSite(Agent a)
    {
        foreach (Agent m in _agents)
            if (m != a && m.Social.Party == a.Social.Party && m.Team == a.Team && m.Objectives.Site == a.Objectives.Site && m.Mind.WithCompany && !m.Mind.HasGoneOff)
                return true;
        return false;
    }

    /// <summary>
    /// A flanker on the attack: once a life at one objective it goes out to the side of the way its friends take, and in from there.
    /// False when it has been round, there is no way, or it is nobody's flanker.
    /// </summary>
    private bool GoRound(Agent a, ref EntityRecord me, ref Site s, Vector2 position)
    {
        if (a.Social.PlaysPart != PartyRole.Flanker || Ctx.Pushing(a))
            return false;
        if (a.Social.WrapSite != a.Objectives.Site || a.Social.WrapLife != a.Spawn.Lives)
        {
            a.Social.WrapSite = a.Objectives.Site;
            a.Social.WrapLife = a.Spawn.Lives;
            a.Social.WrapUntil = 0;
            if (DrawWayRound(a, ref s, position, me.Z))
            {
                a.Social.WrapUntil = _now + RoundSeconds;
                Stats.FriendWraps++;
            }
        }
        if (_now >= a.Social.WrapUntil)
            return false;
        if (Vector2.DistanceSquared(position, a.Social.WrapPoint) < 3f * 3f || !RouteTo(a, position, a.Social.WrapPoint, a.Social.WrapZ))
        {
            a.Social.WrapUntil = 0;
            a.Nav.HasSteer = a.Objectives.HasWayIn = false; // in from here, not back to the way the others took
            return false;
        }
        Vector2 step = a.Nav.Steer - position;
        if (step.LengthSquared() < 1e-4f)
            step = a.Social.WrapPoint - position;
        Vector2 direction = Vector2.Normalize(step);
        CheckStuck(a, position, ref direction);
        a.Intent.Move = direction;
        a.Intent.Speed = 1f;
        // Eyes on where it is going, and across at the objective now and then, as anybody walking past one.
        float along = MathF.Atan2(direction.Y, direction.X);
        if (_now >= a.Nav.ScanUntil)
        {
            float at = MathF.Atan2(s.Stand.Y - position.Y, s.Stand.X - position.X);
            a.Nav.ScanYaw = PickFlowGlance(a, ref me, position, along, 0f, AgentFlowReach(a), fallbackYaw: FlowFloat(a) < 0.4f ? at : along, maxSpreadRad: 0.65f);
            a.Nav.ScanUntil = _now + FlowRange(a, 0.7f, 2f) / (0.5f + a.Mind.ScanHabit);
            a.Nav.ScanPitch = ScanPitchFor(a, position, me.Z, a.Nav.ScanYaw, 20f);
        }
        Vector2 drift = Ctx.EyeDrift(a);
        a.Intent.HasLook = true;
        a.Intent.LookPoint = Ctx.LookAlong(position, me.Z, a.Nav.ScanYaw + drift.X, a.Nav.ScanPitch + drift.Y);
        return true;
    }

    private bool DrawWayRound(Agent a, ref Site s, Vector2 position, float z)
    {
        // The way the friends come: their lead's side of it when there is one, else its own.
        Vector2 from = (a.Mind.CompanyLead is { } lead ? PositionOf(lead.EntityIndex) : position) - s.Stand;
        if (from.LengthSquared() < 4f)
            from = position - s.Stand;
        if (from.LengthSquared() < 4f)
            return false;
        float bearing = MathF.Atan2(from.Y, from.X), side = a.Mind.Own("round_side", -1f, 1f, a.Spawn.Lives) < 0 ? -1f : 1f;
        float far = Vector2.Distance(position, s.Stand);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            float across = RoundMin + (RoundMax - RoundMin) * a.Mind.Own("round_across", 0f, 1f, 8 * a.Spawn.Lives + attempt);
            float r = MathF.Max(across, far * (0.9f - 0.06f * attempt));
            float turn = MathF.Asin(Math.Clamp(across / r, 0f, 1f)) * (attempt % 2 == 0 ? side : -side);
            Vector2 candidate = s.Stand + new Vector2(MathF.Cos(bearing + turn), MathF.Sin(bearing + turn)) * r;
            if (!Nav.MapSnapToFloor(new Vector3(candidate, z), out Vector3 floor) || !Nav.MapStandable(floor, team: a.Team) || !PostRoute(a, new Vector3(position, z), Flat(floor), floor.Z))
                continue;
            if (a.Nav.Path.Count > 0 && RouteLength(a, position) > 3f * Vector2.Distance(position, candidate))
                continue; // the long way round the whole place is no way round
            a.Social.WrapPoint = Flat(floor);
            a.Social.WrapZ = floor.Z;
            return true;
        }
        return false;
    }

    private static float RouteLength(Agent a, Vector2 from)
    {
        float length = 0;
        foreach (Vector3 p in a.Nav.Path)
        {
            length += Vector2.Distance(from, Flat(p));
            from = Flat(p);
        }
        return length;
    }

    /// <summary>A defender's place by its part: Overwatch back where it sees the fight, the flanker out to one side of the way they come. False: it stands where it would by itself.</summary>
    private bool DrawPartPost(Agent a, ref Site s, Vector2 position, float z)
    {
        if (a.Social.PlaysPart == PartyRole.Support)
            return CompanyAtSite(a) is { Objectives.HasPost: true } lead && PostBeside(a, lead) && SetPartBand(a, ref s);
        if (a.Social.PlaysPart is not (PartyRole.Flanker or PartyRole.Overwatch))
            return false;
        bool cover = a.Social.PlaysPart == PartyRole.Overwatch;
        float toward = ThreatYaw(a.Team, a.Objectives.Site, s.Stand);
        float side = a.Mind.Own("round_side", -1f, 1f, a.Spawn.Lives) < 0 ? -1f : 1f;
        for (int attempt = 0; attempt < 12; attempt++)
        {
            float u = a.Mind.Own("part_far", 0f, 1f, 16 * a.Spawn.Lives + attempt), v = a.Mind.Own("part_turn", -1f, 1f, 16 * a.Spawn.Lives + attempt);
            float r = cover ? CoverMin + (CoverMax - CoverMin) * u : RoundMin + (RoundMax - RoundMin) * u;
            float yaw = cover ? toward + 2.2f * v : toward + (attempt % 3 == 2 ? -side : side) * (1.25f + 0.3f * v);
            Vector2 candidate = s.Stand + new Vector2(MathF.Cos(yaw), MathF.Sin(yaw)) * r;
            if (!Nav.MapSnapToFloor(new Vector3(candidate, s.StandZ), out Vector3 floor) || !Nav.MapStandable(floor, team: a.Team) || PostTaken(a, Flat(floor)))
                continue;
            float look = ThreatYaw(a.Team, a.Objectives.Site, Flat(floor));
            if (cover)
            {
                if (!SeesTheFight(a, new Vector3(Flat(floor), floor.Z + EyeHeight), ref s, out Vector3 at))
                    continue;
                look = MathF.Atan2(at.Y - floor.Y, at.X - floor.X);
            }
            if (!PostRoute(a, new Vector3(position, z), Flat(floor), floor.Z))
                continue;
            a.Objectives.PostPoint = Flat(floor);
            a.Objectives.PostZ = floor.Z;
            a.Objectives.PostLook = look;
            a.Objectives.HasPost = a.Objectives.PostDeep = true;
            a.Objectives.PeekUntil = 0;
            return SetPartBand(a, ref s);
        }
        return false;
    }

    private bool SetPartBand(Agent a, ref Site s)
    {
        a.Objectives.Band = BandForPost(a, a.Objectives.PostDeep, Vector2.Distance(a.Objectives.PostPoint, s.Stand));
        a.Objectives.PostDrift = false;
        a.Objectives.PostFallBack = 0;
        return true;
    }
}
