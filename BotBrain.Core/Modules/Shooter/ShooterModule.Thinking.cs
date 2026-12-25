using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>Moments that come to every player alike, and are taken by each in its own way.</summary>
internal enum Moment : byte
{
    /// <summary>At a blind corner with a friend by it.</summary>
    Doorway,
    /// <summary>Hit in a fight it is not yet losing.</summary>
    HitInAFight,
    /// <summary>Hit at the edge it peeks from.</summary>
    HitAtTheEdge,
    /// <summary>Shot at with half a magazine or half its health gone.</summary>
    WornDown,
    /// <summary>Two or more enemies for each of its own side there.</summary>
    Outnumbered,
    /// <summary>An enemy down and the magazine not full.</summary>
    AfterAKill,
}

/// <summary>
/// How a player thinks, as things it does (V2-E, part 3; <c>individuality.cognitive_execution</c>). Four habits of mind
/// (<see cref="PlayerProfile"/>) meet the same moment with different acts, not with the same act a little more or less often:
/// <list type="bullet">
/// <item>the proud come out at the same edge again after a hit; the pragmatic get out of the way of it and come out somewhere else;</item>
/// <item>a baiter lets a friend round the corner first, to shoot whoever shoots them; an entry fragger does not slow down;</item>
/// <item>tunnel vision stays on one enemy whatever else shows; a scanner takes whoever is the danger now, and leaves when there are too many;</item>
/// <item>the impulsive reload and throw in the middle of it; the deliberate get behind something, patch up, reload, and come back.</item>
/// </list>
/// Everybody in the middle does as before. Nobody keeps to a habit every time (<see cref="Slips"/>). What was done is counted by habit
/// (<see cref="Chose"/>). All sizes [guess].
/// </summary>
internal sealed partial class ShooterModule
{
    private bool ThinksOn => IndividualityOn && _tuning.Individuality.CognitiveExecution;

    private void Chose(Agent a, Moment moment, string what)
    {
        MindFrame m = a.Mind;
        string habit = moment switch
        {
            Moment.Doorway => m.PushTempo.ToString(),
            Moment.HitInAFight or Moment.HitAtTheEdge => m.DuelMentality.ToString(),
            Moment.WornDown => m.PressureResponse.ToString(),
            Moment.Outnumbered => m.FocusStyle.ToString(),
            _ => m.ResourceHabit.ToString(),
        };
        Stats.NoteChoice(moment.ToString(), habit, what);
        (a.Ways.Note, a.Ways.NoteUntil) = (what, _now + 4);
        Mind.RecordIndividual(a, "choice", what, moment + ": " + habit);
    }

    /// <summary>How long it stays with it once it has done otherwise than it would, or has not, seconds: rolled every tick, no slip would last.</summary>
    private const double SlipHolds = 8;

    /// <summary>
    /// Whether, this once, it does otherwise than it nearly always does: once in seven to ten times, by player. Ask only when it has come
    /// to the moment.
    /// </summary>
    private bool Slips(Agent a, Moment moment)
    {
        int i = (int)moment;
        if (_now >= a.Ways.SlipAskedUntil[i])
        {
            a.Ways.SlipAskedUntil[i] = _now + SlipHolds;
            a.Ways.Slipping[i] = Ctx.IndivFloat(a) < a.Mind.Own("slips", 0.10f, 0.15f);
        }
        return a.Ways.Slipping[i];
    }

    // ---- Whom it looks at ----

    /// <summary>How much nearer the one it is on counts than anybody else: the smaller, the longer it stays on them.</summary>
    internal float HoldsOnTo(Agent a) => !ThinksOn ? 0.6f : a.Mind.FocusStyle switch { FocusStyle.TunnelVision => 0.2f, FocusStyle.Scanner => 0.9f, _ => 0.6f };

    /// <summary>How long it stays on somebody who has gone out of sight, against what it would.</summary>
    private float HoldsOnFor(Agent a) => !ThinksOn ? 1f : a.Mind.FocusStyle switch { FocusStyle.TunnelVision => 1.7f, FocusStyle.Scanner => 0.6f, _ => 1f };

    // ---- In a fight ----

    /// <summary>
    /// What it does about being hit, worn down or outnumbered, before it fights on: true when it has gone for cover. Each hit is weighed
    /// once.
    /// </summary>
    internal bool ThinksBetterOfIt(Agent a, Vector3 from, uint shooter, float nearest)
    {
        if (!ThinksOn || a.Vehicle.Mode != ControlMode.FootShooter || a.Combat.HasCover || a.Objectives.Interacting || SeesItThrough(a, nearest))
            return false;
        MindFrame m = a.Mind;
        byte health = _entities[a.EntityIndex].Health;
        float left = health == 255 ? 1f : health / 254f;
        bool hit = a.Combat.LastAttackedAt > a.Ways.HitWeighed && _now - a.Combat.LastAttackedAt < 1;
        if (!hit && !(m.FocusStyle == FocusStyle.Scanner && _now >= a.Combat.BreakOffAt))
            return false;
        // Out of the way: only from somebody who is not on top of it, and not again at once.
        bool mayGo = _now >= a.Combat.BreakOffAt && nearest > Ctx.ByGun(a, 8f) && !Ctx.Pushing(a);
        if (!mayGo)
        {
            if (hit)
                a.Ways.HitWeighed = _now;
            return false; // nobody can do otherwise than fight on
        }
        bool GetsBehind() => _now >= a.Combat.CoverSearchAt && TakeCoverFrom(a, from, shooter, fromBush: true);
        if (Outnumbered(a))
        {
            bool wants = m.FocusStyle != FocusStyle.Balanced && (m.FocusStyle == FocusStyle.Scanner) != Slips(a, Moment.Outnumbered);
            bool goes = wants && GetsBehind();
            if (hit || goes)
                Chose(a, Moment.Outnumbered, goes ? "got out" : "fought on");
            if (goes)
                return Broke(a);
        }
        if (!hit)
            return false;
        a.Ways.HitWeighed = _now;
        int magazine = MagazineOf(a);
        bool low = magazine > 0 && a.Ammo <= 0.6f * magazine && a.Reserve > 0;
        if (low || left < 0.55f)
        {
            // For once neither the one nor the other: it fights on.
            PressureResponse takesIt = m.PressureResponse != PressureResponse.Balanced && Slips(a, Moment.WornDown) ? PressureResponse.Balanced : m.PressureResponse;
            bool wants = takesIt == PressureResponse.Deliberate && (m.DuelMentality != DuelMentality.EgoDuelist || left < 0.35f);
            bool goes = wants && GetsBehind();
            if (goes)
                a.Ways.SettleUntil = _now + SettleSeconds;
            bool snaps = low && nearest > Ctx.ByGun(a, 12f) && takesIt == PressureResponse.Impulsive && a.Ways.SnapEntity != a.TargetEntity;
            if (snaps)
                (a.Ways.SnapEntity, a.Ways.SnapUntil) = (a.TargetEntity, _now + SnapSeconds);
            // Nothing to reload: at them, while it lasts.
            bool rushes = !snaps && takesIt == PressureResponse.Impulsive && nearest < Ctx.ByGun(a, 30f) && a.Gear?.Kit.Role != KitRole.Marksman;
            if (rushes)
                (a.Ways.RushUntil, a.Ways.BackUntil) = (_now + RushSeconds, 0);
            if (takesIt == PressureResponse.Impulsive && a.Gear is { } g)
                g.NextThrowAt = Math.Min(g.NextThrowAt, _now); // something to throw, now
            Chose(a, Moment.WornDown, goes ? "got behind something to patch up" : snaps ? "reloaded in the open" : rushes ? "went at them" : wants ? BacksOff(a) : "fought on");
            if (goes)
                return Broke(a);
        }
        else
        {
            bool wants = m.DuelMentality != DuelMentality.Balanced && (m.DuelMentality == DuelMentality.Pragmatist) != Slips(a, Moment.HitInAFight);
            bool goes = wants && GetsBehind();
            if (goes)
                a.Ways.OtherEdge = FindOtherEdge(a, from);
            Chose(a, Moment.HitInAFight, goes ? a.Ways.OtherEdge ? "went for another angle" : "got behind something" : wants ? BacksOff(a) : "fought on");
            if (goes)
                return Broke(a);
        }
        return false;
    }

    /// <summary>Nothing to get behind: it gives ground, shooting, and lets them come.</summary>
    private string BacksOff(Agent a)
    {
        a.Ways.BackUntil = _now + BackSeconds;
        a.Ways.RushUntil = 0;
        return "backed off";
    }

    private bool Broke(Agent a)
    {
        a.Combat.BreakOffAt = _now + 8;
        Stats.BreakOffs++;
        SetGoal(a, Goal.Cover);
        return true;
    }

    /// <summary>The proud do not leave a duel they are not clearly losing, whatever they know better.</summary>
    internal bool TooProudToLeave(Agent a) =>
        ThinksOn && a.Mind.DuelMentality == DuelMentality.EgoDuelist && _entities[a.EntityIndex].Health is 255 or >= 90;

    /// <summary>How long it takes over patching up at the most, how long a reload in the open holds its fire, how long it goes at them for and how long it gives ground, seconds.</summary>
    private const float SettleSeconds = 8f, SnapSeconds = 2.5f, RushSeconds = 4f, BackSeconds = 3f;

    /// <summary>The impulsive, reloading with somebody shooting at it: true while that goes on.</summary>
    private bool SnapReloads(Agent a)
    {
        if (_now >= a.Ways.SnapUntil || a.Reserve <= 0)
            return false;
        if (MagazineOf(a) is > 0 and var magazine && a.Ammo > 0.6f * magazine)
        {
            a.Ways.SnapUntil = 0; // done
            return false;
        }
        return true;
    }

    /// <summary>The chance of a throw with bullets coming in, against what it would be.</summary>
    private float ThrowsUnderFire(Agent a) =>
        !ThinksOn || _now - a.Combat.LastAttackedAt > 2.5 && a.Combat.Suppression <= 2f ? 1f
        : a.Mind.PressureResponse switch { PressureResponse.Impulsive => 2.4f, PressureResponse.Deliberate => 0.4f, _ => 1f };

    // ---- In cover ----

    /// <summary>Behind cover until it has seen to itself: the deliberate, for a while.</summary>
    private bool StillPatchingUp(Agent a)
    {
        if (!ThinksOn || a.Combat.CoverPeeking || _now >= a.Ways.SettleUntil)
            return false;
        int magazine = MagazineOf(a);
        if (SomebodyAtTheDoor(a))
            return false;
        bool reload = magazine > 0 && a.Ammo < 0.9f * magazine && a.Reserve > 0;
        bool heal = _entities[a.EntityIndex].Health is not 255 and < 180 && a.Gear is { } g && Ready(g, GearEffect.Heal, GearUse.Self) >= 0;
        if (reload || heal)
            return true;
        a.Ways.SettleUntil = 0;
        return false;
    }

    /// <summary>One it saw a moment ago, close by: no time to sit behind something.</summary>
    private bool SomebodyAtTheDoor(Agent a) => BelievedEnemies(a, PositionOf(a.EntityIndex), Ctx.ByGun(a, 12f), 4f) > 0;

    /// <summary>Hit at the edge it peeks from: true when it does not come out there again.</summary>
    private bool LeavesTheEdge(Agent a)
    {
        if (!ThinksOn || !a.Combat.CoverPeeking || a.Combat.LastAttackedAt <= a.Ways.HitWeighed)
            return false;
        a.Ways.HitWeighed = _now;
        switch (a.Mind.DuelMentality)
        {
            case not DuelMentality.Balanced when Slips(a, Moment.HitAtTheEdge):
                Chose(a, Moment.HitAtTheEdge, "as it was");
                return false;
            case DuelMentality.EgoDuelist when !SomebodyAtTheDoor(a):
                // Again, and the same way: twice or three times more.
                if (a.Combat.CoverPeeksLeft < 2)
                    a.Combat.CoverPeeksLeft = 2;
                a.Combat.CoverUntil = Math.Max(a.Combat.CoverUntil, _now + CoverMaxSeconds);
                Chose(a, Moment.HitAtTheEdge, "came out there again");
                return false;
            case DuelMentality.Pragmatist:
                a.Ways.OtherEdge = FindOtherEdge(a, a.Perception.ThreatPoint + new Vector3(0, 0, EyeHeight - ChestHeight));
                a.Combat.CoverPeeksLeft = a.Ways.OtherEdge ? 1 : 0;
                Chose(a, Moment.HitAtTheEdge, a.Ways.OtherEdge ? "went for another angle" : "gave it up");
                return true;
            default:
                Chose(a, Moment.HitAtTheEdge, "as it was");
                return false;
        }
    }

    /// <summary>
    /// Another edge to come out at: a spot near its cover that sees them, a few steps from where it was hit, reached without crossing their
    /// view for long. Sets the peek point. False when there is none.
    /// </summary>
    private bool FindOtherEdge(Agent a, Vector3 from)
    {
        Vector3 cover = a.Combat.CoverPoint;
        Vector2 at = new(cover.X, cover.Y), old = new(a.Combat.CoverPeekPoint.X, a.Combat.CoverPeekPoint.Y);
        float turn = a.Mind.Own("other_edge", 0f, MathF.PI / 5, a.Spawn.Lives);
        for (int ring = 1; ring <= 3; ring++)
        {
            for (int k = 0; k < 10; k++)
            {
                (float sin, float cos) = MathF.SinCos(turn + k * MathF.PI / 5);
                Vector2 to = at + new Vector2(cos, sin) * (2.2f * ring);
                if (Vector2.DistanceSquared(to, old) < 3.5f * 3.5f || CoverTaken(a, to))
                    continue;
                Vector3 spot = new(to, _map.FloorHeight(to, cover.Z));
                if (MathF.Abs(spot.Z - cover.Z) > 1.5f || !Nav.MapOnFloor(spot) || !Nav.MapClearPath(cover, spot, team: a.Team)
                    || !Nav.MapLineOfSight(from, spot + new Vector3(0, 0, ChestHeight)))
                    continue;
                a.Combat.CoverPeekPoint = spot;
                return true;
            }
        }
        return false;
    }

    // ---- At a corner with a friend ----

    /// <summary>How near a friend counts as going round the corner with it, metres: a few steps.</summary>
    private const float DoorFriendM = 7.5f;

    /// <summary>
    /// A blind corner just ahead: how it takes it. Made up once for each corner. True while it stands there; <paramref name="runs"/>
    /// when it goes round without slowing.
    /// </summary>
    internal bool AtTheCorner(Agent a, Vector2 position, bool blind, bool hurried, out bool runs)
    {
        runs = false;
        if (!blind || !(ThinksOn || TiersOn) || _now < a.Spawn.ReadyUntil) // still at its spawn, going nowhere yet
            return false;
        if (Vector2.DistanceSquared(a.Ways.CornerAt, a.Nav.CornerAt) > 4f * 4f || _now - a.Ways.CornerDecidedAt > 15)
        {
            a.Ways.CornerAt = a.Nav.CornerAt;
            a.Ways.CornerDecidedAt = _now;
            a.Ways.CornerUntil = 0;
            a.Ways.CornerRuns = false;
            if (a.Goal == Goal.Camp || a.Combat.Suppression > 0 || SeesAnyone(a))
                return false;
            Agent? friend = ThinksOn ? FriendAtTheCorner(a, position) : null;
            if (friend is not null)
            {
                PushTempo tempo = a.Mind.PushTempo;
                if (tempo != PushTempo.Balanced && Slips(a, Moment.Doorway))
                    tempo = PushTempo.Balanced;
                a.Ways.CornerRuns = tempo == PushTempo.EntryFragger;
                if (tempo == PushTempo.Baiter && !hurried)
                    a.Ways.CornerUntil = _now + IndivRange(a, 1f, 2.2f);
                Chose(a, Moment.Doorway, a.Ways.CornerRuns ? "went first" : a.Ways.CornerUntil > _now ? "let a friend go first" : "slowed for it");
            }
            if (TiersOn && a.Mind.Newcomer && !hurried && a.Ways.CornerUntil <= _now && Ctx.IndivFloat(a) < 0.7f)
            {
                a.Ways.CornerUntil = _now + IndivRange(a, 0.5f, 1.4f);
                Stats.CornerStops++;
            }
        }
        runs = a.Ways.CornerRuns;
        return _now < a.Ways.CornerUntil && a.Combat.Suppression <= 0 && !SeesAnyone(a);
    }

    private Agent? FriendAtTheCorner(Agent a, Vector2 position)
    {
        int count = Ctx.QueryNear(position, DoorFriendM);
        for (int i = 0; i < count; i++)
        {
            int k = _agentOfEntity[Ctx.Near[i]];
            if (k < 0 || _agents[k] is var m && (m == a || !m.Alive || m.Team != a.Team || m.EntityIndex < 0 || m.Vehicle.Mode != ControlMode.FootShooter))
                continue;
            Agent mate = _agents[k];
            ref EntityRecord e = ref _entities[mate.EntityIndex];
            Vector2 toCorner = a.Nav.CornerAt - PositionOf(mate.EntityIndex), going = new(e.Vx, e.Vy);
            // On its way there too, and not itself standing back for somebody.
            if (_now >= mate.Ways.CornerUntil && going.LengthSquared() > 1f && (toCorner.LengthSquared() < 3f * 3f || Vector2.Dot(going, toCorner) > 0))
                return mate;
        }
        return null;
    }
}
