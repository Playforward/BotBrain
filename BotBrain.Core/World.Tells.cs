using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Layer 4 of individuality: split-second
/// "human hands" tells, and the per-tick part of layers 1–3. Run from the
/// goal executor inside its gaze and move arbitration
/// (<see cref="RunIndividuality"/>, before the arbitrators apply) and once
/// after (<see cref="IndividualityButtons"/>, for buttons and the move lean).
/// <list type="bullet">
/// <item>Friendly-fire startle: a teammate coming round a corner fast, close,
/// in view: a low-composure or tired bot snaps its aim to them for
/// 150–240 ms, then knows them. It never fires: no manifest field says a
/// game blocks friendly fire, so warning shots are not built (0 team kills).</item>
/// <item>Rubbernecking: a look at an ally's death or a blast nearby.</item>
/// <item>Travel fidgets: an aim-button tap on a long quiet leg.</item>
/// <item>The panic sprayer's spray, the lost newbie's crowd-following, a low
/// familiarity's orienting beat at an objective.</item>
/// </list>
/// Every number is a [guess] (<see cref="TellsTuning"/>, <see cref="HandsTuning"/>).
/// </summary>
public sealed partial class World
{
    private TellsTuning TellsT => _tuning.Individuality.Tells;

    internal bool HasAimBit => _bitAim != 0;
    internal uint AimBit => _bitAim;

    /// <summary>Where every player stood half a second and a second ago (snapshots twice a second), for the startle's "out of nowhere".</summary>
    private Dictionary<uint, Vector3> _posOlder = [], _posOld = [];

    /// <summary>Twice a second (World.Tick): the newest snapshot becomes the older one.</summary>
    private void SnapshotPositions()
    {
        if (!IndividualityOn)
            return;
        (_posOlder, _posOld) = (_posOld, _posOlder);
        _posOld.Clear();
        for (int i = 0; i < _entityCount; i++)
        {
            ref EntityRecord e = ref _entities[i];
            if (e.Kind == EntityKind.Player && (e.Flags & EntityFlags.Alive) != 0)
                _posOld[e.Id] = new Vector3(e.X, e.Y, e.Z);
        }
    }

    /// <summary>Inside the goal executor's arbitration: pauses, startles, glances, the panic, the orienting beat.</summary>
    internal void RunIndividuality(Agent a, ref EntityRecord me, Vector2 position, ref GazeArbitrator gaze, ref MovementArbitrator move)
    {
        if (!IndividualityOn)
            return;
        a.AimNoiseMult = SessionAimNoiseMult(a);
        Panic(a);
        if (_now < a.PanicUntil)
            a.AimNoiseMult *= _tuning.Individuality.Hands.PanicAimNoiseMult;
        SessionPause(a, ref me, position, ref gaze, ref move);
        Startle(a, ref me, position, ref gaze);
        if (_now < a.RubberneckUntil && a.Goal is not (Goal.Engage or Goal.Cover) && !SeesAnyone(a))
            gaze.Submit(GazePriority.QuirkGlance, GazeSource.Rubberneck, a.RubberneckPoint);
        Orient(a, position, ref move);
    }

    /// <summary>After arbitration: the panic's held trigger, the fidget's aim tap, the newbie's lean toward the crowd.</summary>
    internal void IndividualityButtons(Agent a, ref EntityRecord me, Vector2 position)
    {
        if (!IndividualityOn)
            return;
        if (_now < a.PanicUntil && a.Goal == Goal.Engage && a.Ammo > 0 && !a.Intent.SwapWeapon && !a.Intent.Melee)
        {
            a.Intent.Fire = true;
            a.Intent.Reload = false;
        }
        // A startle's reflex shot (friendly fire games only): one squeeze as the gun jumps onto the friend.
        if (_now >= a.StartleShotAt && _now < a.StartleShotAt + 0.1 && a.Ammo > 0 && !a.Intent.SwapWeapon && !a.Intent.Melee)
        {
            a.Intent.Fire = true;
            a.Intent.Reload = false;
        }
        Fidget(a);
        FollowCrowd(a, ref me, position);
    }

    // ---- The panic sprayer ----

    /// <summary>Ambushed close by someone it has only just seen: the panic sprayer holds the trigger down for a second or two, maybe hops.</summary>
    private void Panic(Agent a)
    {
        if (a.Hand != AimHandStyle.PanicSprayer || a.Goal != Goal.Engage || _now < a.PanicUntil + 3 || a.TargetTrack < 0)
            return;
        ref Track t = ref a.Tracks[a.TargetTrack];
        HandsTuning h = _tuning.Individuality.Hands;
        if (t.State != TrackState.Visible || t.Distance > h.PanicRangeM || _now - t.VisibleSince > h.PanicFreshS)
            return;
        a.PanicUntil = _now + IndivRange(a, 1.0f, 2.0f);
        Stats.PanicSprays++;
        if (_bitJump != 0 && IndivFloat(a) < 0.25f && _now >= a.NextJumpAt)
        {
            a.JumpUntil = _now + 0.12;
            a.NextJumpAt = _now + 1.4;
        }
        RecordIndividual(a, "panic", "spray", $"ambushed at {t.Distance:F1} m");
    }

    // ---- Friendly-fire startle ----

    private void Startle(Agent a, ref EntityRecord me, Vector2 position, ref GazeArbitrator gaze)
    {
        if (_now < a.StartleUntil)
        {
            gaze.Submit(GazePriority.ActiveAction, GazeSource.Startle, a.StartlePoint);
            a.NextPlanAt = Math.Min(a.NextPlanAt, _now); // the hands jump at once
            return;
        }
        if (_now < a.StartleCheckAt || _now < a.NextStartleAt || a.Goal is Goal.Engage or Goal.Cover || SeesAnyone(a))
            return;
        a.StartleCheckAt = _now + 0.1;
        TellsTuning tt = TellsT;
        float range = tt.StartleRangeM;
        int count = QueryNear(position, range);
        for (int i = 0; i < count; i++)
        {
            int idx = _near[i];
            if (idx == a.EntityIndex)
                continue;
            ref EntityRecord mate = ref _entities[idx];
            if (mate.Team != a.Team || (mate.Flags & EntityFlags.Alive) == 0 || (mate.Flags & EntityFlags.InSeat) != 0 || mate.Id == a.StartleEntity)
                continue;
            Vector2 rel = new Vector2(mate.X, mate.Y) - position;
            float d = rel.Length();
            if (d > range || d < 0.5f)
                continue;
            Vector2 vel = new(mate.Vx, mate.Vy);
            float closing = -Vector2.Dot(vel, rel / d);
            if (closing < tt.StartleClosingMS)
                continue;
            float bearing = MathF.Abs(WrapAngle(MathF.Atan2(rel.Y, rel.X) - me.Yaw));
            if (bearing > a.P.FovHalfAngle)
                continue;
            // Out of nowhere: where it really was half a second to a second ago
            // was further off and out of sight (round a corner, through a door)
            // or outside the view. Seen coming, it is no surprise.
            if (!_posOlder.TryGetValue(mate.Id, out Vector3 before))
                continue;
            Vector2 before2 = new(before.X, before.Y);
            Vector2 relBefore = before2 - position;
            Vector3 eye = new(position, me.Z + EyeHeight);
            if (relBefore.Length() < range + 1f)
                continue;
            bool outOfView = MathF.Abs(WrapAngle(MathF.Atan2(relBefore.Y, relBefore.X) - me.Yaw)) > a.P.FovHalfAngle;
            if (!outOfView && MapLineOfSight(eye, new Vector3(before2, before.Z + ChestHeight)))
                continue;
            a.StartleEntity = mate.Id;
            a.NextStartleAt = _now + 20;
            float chance = tt.StartleChance * (1f + MathF.Max(0f, -a.P.Composure)) * (a.P.Composure > 0.5f ? 0.4f : 1f)
                * (a.Session is SessionCondition.Tired or SessionCondition.AlreadyTilted ? 1.6f : 1f);
            if (IndivFloat(a) >= Math.Clamp(chance, 0f, 1f))
                return;
            a.StartleUntil = _now + IndivRange(a, tt.StartleMinS, tt.StartleMaxS);
            a.StartlePoint = new Vector3(mate.X, mate.Y, mate.Z + ChestHeight);
            Stats.Startles++;
            Stats.StartleTicks += (long)MathF.Round((float)(a.StartleUntil - _now) * _tickHz);
            gaze.Submit(GazePriority.ActiveAction, GazeSource.Startle, a.StartlePoint);
            a.NextPlanAt = _now;
            RecordIndividual(a, "startle", mate.Id.ToString(), $"teammate at {d:F1} m round a corner, closing {closing:F1} m/s");
            // Where friends can be hurt, some startles let a round off as the gun jumps (from a playtest, 2026-12-15).
            if (_friendlyFire && a.Ammo > 0 && IndivFloat(a) < Math.Clamp(tt.StartleShotChance * (1f + MathF.Max(0f, -a.P.Composure)), 0f, 0.6f))
            {
                a.StartleShotAt = a.StartleUntil - 0.02;
                Stats.StartleShots++;
                RecordIndividual(a, "startle_shot", mate.Id.ToString(), "a reflex round at a friend");
            }
            return;
        }
    }

    // ---- Rubbernecking ----

    /// <summary>
    /// An ally died or something blew up near the bots of a team: some who
    /// are not fighting take a look (the kill feed, an explosion event).
    /// Cheap: once per event, over the agents.
    /// </summary>
    private void Rubberneck(Vector3 at, byte team, bool anyTeam)
    {
        if (!IndividualityOn)
            return;
        TellsTuning tt = TellsT;
        float r2 = tt.RubberneckRangeM * tt.RubberneckRangeM;
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || (!anyTeam && a.Team != team) || a.Goal is Goal.Engage or Goal.Cover
                || a.Mode != ControlMode.FootShooter || _now < a.RubberneckUntil + 4 || _now < a.RubberneckNextAt)
                continue;
            Vector2 p = PositionOf(a.EntityIndex);
            float d2 = Vector2.DistanceSquared(p, new Vector2(at.X, at.Y));
            if (d2 > r2 || d2 < 9f || SeesAnyone(a))
                continue;
            Vector3 eye = new(p, _entities[a.EntityIndex].Z + EyeHeight);
            float yawTo = MathF.Atan2(at.Y - p.Y, at.X - p.X);
            if (!WallClearAt(eye, yawTo, MathF.Min(FlowT.WallClearanceM, MathF.Sqrt(d2))))
            {
                Stats.RubberneckWallBlocked++;
                continue;
            }
            if (IndivFloat(a) >= tt.RubberneckChance * (0.6f + 0.4f * a.P.Curiosity))
                continue;
            a.RubberneckUntil = _now + IndivRange(a, 0.6f, 1.0f);
            a.RubberneckNextAt = _now + FlowT.RubberneckCooldownS;
            a.RubberneckPoint = at + new Vector3(0, 0, ChestHeight);
            Stats.Rubbernecks++;
        }
    }

    // ---- Fidgets ----

    private void Fidget(Agent a)
    {
        if (_bitAim == 0)
            return;
        if (_now < a.FidgetUntil)
        {
            a.Intent.Aim = true;
            a.Intent.Sprint = false;
            return;
        }
        if (_now < a.NextFidgetAt)
            return;
        a.NextFidgetAt = _now + 3;
        if (a.Goal is not (Goal.Roam or Goal.GoZone or Goal.Hunt) || _now - a.QuietSince < TellsT.FidgetQuietS || SeesAnyone(a) || a.Intent.Reload)
            return;
        if (IndivFloat(a) >= TellsT.FidgetChance)
            return;
        a.FidgetUntil = _now + IndivRange(a, 0.25f, 0.5f);
        Stats.Fidgets++;
    }

    // ---- Map familiarity and the lost newbie ----

    /// <summary>
    /// A player who does not know the map takes a beat (about 0.8 s at no
    /// familiarity) at an objective the first time it reaches it in a life:
    /// where is the console, which way is in.
    /// </summary>
    private void Orient(Agent a, Vector2 position, ref MovementArbitrator move)
    {
        if (_now < a.OrientUntil)
        {
            move.Submit(MovePriority.PauseBeat, MoveSource.Orienting, default, 0f, false, cancelInteract: true, resetStuck: true);
            return;
        }
        if (a.Familiarity >= 0.3f && a.Agenda != MatchAgenda.LostNewbie)
            return;
        if (a.Goal != Goal.Objective || (uint)a.Site >= (uint)_sites.Length || a.Site == a.OrientSite || SeesAnyone(a))
            return;
        if (Vector2.DistanceSquared(position, _sites[a.Site].Stand) > 12f * 12f)
            return;
        a.OrientSite = a.Site;
        float beat = 0.8f * (1.2f - a.Familiarity) * (a.Agenda == MatchAgenda.LostNewbie ? 1.3f : 1f);
        a.OrientUntil = _now + Math.Clamp(beat, 0.3f, 1.4f);
        Stats.OrientBeats++;
    }

    /// <summary>
    /// The lost newbie (and, a little, anyone who barely knows the map)
    /// leans its walk toward the nearest teammate ahead of it — following
    /// the crowd. Never off the floor, never on an objective's last steps.
    /// </summary>
    private void FollowCrowd(Agent a, ref EntityRecord me, Vector2 position)
    {
        float pull = a.Agenda == MatchAgenda.LostNewbie ? 0.45f : a.Familiarity < 0.3f ? 0.2f : 0f;
        if (pull <= 0 || a.Intent.Speed <= 0 || a.Intent.Move.LengthSquared() < 0.01f
            || a.Goal is not (Goal.Roam or Goal.GoZone or Goal.Hunt or Goal.Objective) || a.Interacting)
            return;
        if (a.Goal == Goal.Objective && (uint)a.Site < (uint)_sites.Length && Vector2.DistanceSquared(position, _sites[a.Site].Stand) < BySite(_sites[a.Site], 20f) * BySite(_sites[a.Site], 20f))
            return;
        Vector2 dir = Vector2.Normalize(a.Intent.Move);
        int count = QueryNear(position, Scaled(30f));
        float best = float.MaxValue;
        Vector2 toward = default;
        for (int i = 0; i < count; i++)
        {
            int idx = _near[i];
            if (idx == a.EntityIndex)
                continue;
            ref EntityRecord mate = ref _entities[idx];
            if (mate.Team != a.Team || (mate.Flags & EntityFlags.Alive) == 0)
                continue;
            Vector2 rel = new Vector2(mate.X, mate.Y) - position;
            float d2 = rel.LengthSquared();
            if (d2 < 36f || d2 >= best || Vector2.Dot(rel, dir) <= 0)
                continue;
            best = d2;
            toward = rel / MathF.Sqrt(d2);
        }
        if (best == float.MaxValue)
            return;
        Vector2 leaned = Vector2.Normalize(dir * (1f - pull) + toward * pull);
        if (MapOnFloor(new Vector3(position + leaned * 2f, me.Z)))
        {
            a.Intent.Move = leaned;
            Stats.CrowdLeanTicks++;
        }
    }

    /// <summary>
    /// The side way: a player who knows the map takes it more, one who does
    /// not keeps to the main ways, a lost newbie hardly ever leaves them, and
    /// a vibing player goes round for the fun of it [guess].
    /// </summary>
    private float FlankLean(Agent a) => !a.Individual ? 1f
        : (a.Familiarity < 0.3f ? 0.5f : a.Familiarity > 0.7f ? 1.3f : 1f)
        * a.Agenda switch { MatchAgenda.LostNewbie => 0.3f, MatchAgenda.JustVibing => 1.2f, _ => 1f };

    // ---- Silent bonds: a human friend from past matches ----

    /// <summary>
    /// At a spawn: a bot that counts a human teammate as a good friend
    /// (revived, carried it, across matches via the roster) may tag along
    /// with them for a while (World.Gestures.cs ApplyTagAlong).
    /// </summary>
    private void FriendTagAlong(Agent a)
    {
        if (!IndividualityOn || a.LoneWolf || a.TagAlongHuman != 0 || _players.Count == 0)
            return;
        foreach ((uint id, PlayerIdentity _) in _players)
        {
            if (!_entityIndex.TryGetValue(id, out int hi) || _agentOfEntity[hi] >= 0)
                continue;
            ref EntityRecord h = ref _entities[hi];
            if (h.Team != a.Team || (h.Flags & EntityFlags.Alive) == 0)
                continue;
            float friend = EdgeOf(a, id, RelationKind.Friend);
            if (friend < 0.5f || IndivFloat(a) >= 0.5f * friend)
                continue;
            a.TagAlongHuman = id;
            a.TagAlongUntil = _now + IndivRange(a, 25f, 50f);
            Stats.FriendTagAlongs++;
            return;
        }
    }
}
