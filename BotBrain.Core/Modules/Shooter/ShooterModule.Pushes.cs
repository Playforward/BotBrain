using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Three ways a crowd of people moved that no one bot's goal explains
/// (from what players of a large team game wrote about it):
///
/// <para><b>Clear the room, then go in.</b> Attackers threw what they had
/// into an objective and went in behind it; a teammate's grenade going off in
/// the objective was the cue to push. An attacker of that objective who hears
/// a friendly blast go off in its area pushes in for a few seconds: the
/// hang-back gives up its hold, cover is left, the objective pulls harder
/// than a hunt or a chase. Not everyone answers the cue.</para>
///
/// <para><b>Flocking, within limits.</b> People flocked to wherever the action
/// was. When an objective of its side starts being taken, some teammates who
/// are idle or nearby head there: the bold and the undisciplined go, those
/// with a post and the disciplined stay. A few, not everyone, so the other
/// objective can be left thin now and then, as people did.</para>
///
/// <para><b>Pressure on the enemy's spawn.</b> A winning side's bold players
/// pushed right up to the losing side's spawn edge. The brain reads "winning"
/// from the kills it hears (the last two minutes, game-agnostic: no score
/// semantics needed), and a bold bot of the winning side, not tied to an
/// objective it owes, sometimes takes a hunt to a point short of an enemy
/// spawn. It stops short of the spawn itself: games make the spawn area
/// deadly or out of bounds [guess at the distance].</para>
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>The habits' draws (this file, ShooterModule.Supply.cs, ShooterModule.SpawnChoice.cs, ShooterModule.Finishing.cs): a keyed hash of the persona and a per-bot count, apart from the bot's two random streams.</summary>
    private static float HabitFloat(Agent a) => a.Mind.OwnUnit("habit", a.Draws.Habit++);
    private static float HabitRange(Agent a, float low, float high) => low + (high - low) * HabitFloat(a);

    // ---- clear the room, then go in --------------------------------------

    internal enum PushTrigger : byte { Ordnance, Smoke, Kill, Wave }

    private readonly Dictionary<int, double> _lastWavePushAt = [];
    private readonly Dictionary<int, double> _siteStagedSince = [];
    private readonly HashSet<uint> _cuedSmokeClouds = [];

    private void ResetPushState()
    {
        _lastWavePushAt.Clear();
        _siteStagedSince.Clear();
        _cuedSmokeClouds.Clear();
    }

    /// <summary>True for camper/overwatch/stat-protector/marksman personas that should keep holding lanes instead of suicide-rushing consoles.</summary>
    private bool IsOverwatchOnly(Agent a) =>
        a.Mind.Archetype == PlayArchetype.Camper
        || a.Mind.Cast == CastKind.StatPadder
        || (IndividualityOn && (Does(a, ShooterRole.BacklineDuelist) || a.Mind.After(MatchMotivation.StatProtector)))
        || (a.Gear is { } g && g.Kit.Role == KitRole.Marksman);

    private float PushAnswerChance(Agent a, PushTrigger trigger, bool isThrower)
    {
        if (IsOverwatchOnly(a))
            return 0f;
        CommitTuning ct = CommitT;
        if (isThrower)
            return Math.Clamp(ct.SelfThrowFollowBase + ct.SelfThrowFollowBold * a.Mind.BoldnessTrait, 0.35f, 0.98f);
        float chance = 0.45f + 0.35f * a.Mind.Rush + 0.15f * a.Mind.BoldnessTrait + 0.30f * (a.Mind.Aggression - 0.55f);
        if (a.Mind.Archetype is PlayArchetype.Breacher or PlayArchetype.Rusher || (IndividualityOn && a.Mind.After(MatchMotivation.PlayToWin)))
            chance += 0.10f;
        if (a.Mind.Skill <= -0.5f)
            chance += ct.LowSkillPushBonus;
        if (a.Mind.MannerNow == AttackManner.HangBack)
            chance *= 0.5f;
        if (trigger == PushTrigger.Kill)
            chance *= 0.85f;
        return Math.Clamp(chance, 0.10f, 0.95f);
    }

    private void GrantPushCue(Agent a, int site, PushTrigger trigger, bool its = false)
    {
        if (a.EntityIndex < 0 || (uint)site >= (uint)_sites.Length)
            return;
        if (!HearsOfPushLater(a, site, trigger, its)) // ShooterModule.Timing.cs
            PushIn(a, site, trigger);
    }

    private void PushIn(Agent a, int site, PushTrigger trigger)
    {
        CommitTuning ct = CommitT;
        float dist = Vector2.Distance(PositionOf(a.EntityIndex), _sites[site].Stand);
        float dur = Math.Clamp(dist / MathF.Max(0.5f, ct.PushSpeedMps) + ct.PushPadS, ct.PushMinS, ct.PushMaxS);
        a.Objectives.PushCueUntil = Math.Max(a.Objectives.PushCueUntil, _now + dur);
        a.Objectives.BackHold = false;
        a.Combat.HasCover = false;
        a.Combat.CoverPeeking = false;
        a.NeedsDecision = true;
        Stats.PushCues++;
        switch (trigger)
        {
            case PushTrigger.Ordnance: Stats.PushOrdnance++; break;
            case PushTrigger.Smoke: Stats.PushSmoke++; break;
            case PushTrigger.Kill: Stats.PushKill++; break;
            case PushTrigger.Wave: Stats.PushWave++; break;
        }
    }

    private int FindTakeSiteNear(byte team, Vector2 at, float area)
    {
        float r2 = area * area;
        for (int i = 0; i < _sites.Length; i++)
        {
            if (StanceOf(i, team) == Stance.Take && Vector2.DistanceSquared(at, _sites[i].Stand) < r2)
                return i;
        }
        return -1;
    }

    private void CueSiteAttackers(byte team, int site, PushTrigger trigger, int throwerEntityIndex = -1, bool together = false)
    {
        CommitTuning ct = CommitT;
        float hear2 = ct.CueHearM * ct.CueHearM, near2 = ct.PushTogetherM * ct.PushTogetherM;
        int need = !together ? 0 : trigger == PushTrigger.Smoke ? ct.PushTogetherSmoke : ct.PushTogether, going = 0;
        _mightPush.Clear();
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || a.Team != team || a.Objectives.Role != Role.Attacker || a.Objectives.Site != site)
                continue;
            float d2 = Vector2.DistanceSquared(PositionOf(a.EntityIndex), _sites[site].Stand);
            if (d2 > hear2)
                continue;
            bool isThrower = throwerEntityIndex >= 0 && a.EntityIndex == throwerEntityIndex;
            if (Ctx.Pushing(a) && (isThrower || d2 <= near2))
                going++;
            if (isThrower && Ctx.Pushing(a))
                continue;
            float answer = PushAnswerChance(a, trigger, isThrower);
            if (answer <= 0f)
                continue;
            if (HabitFloat(a) < answer)
            {
                going += d2 <= near2 ? 1 : 0;
                GrantPushCue(a, site, trigger, isThrower);
            }
            else if (need > 0 && d2 <= near2 && !Ctx.Pushing(a) && a.Combat.Suppression < SuppressionPinned && _entities[a.EntityIndex].Health >= ct.PushBreakOffHealth * 254f)
                _mightPush.Add((a, answer - MathF.Sqrt(d2) / ct.PushTogetherM));
        }
        if (need <= 0 || going >= need || _mightPush.Count == 0)
            return;
        // Nobody goes in alone: the most willing and nearest of those who stayed come with them.
        _mightPush.Sort(static (x, y) => y.Score != x.Score ? y.Score.CompareTo(x.Score) : x.Agent.Slot.CompareTo(y.Agent.Slot));
        for (int k = 0; k < _mightPush.Count && going < need; k++, going++)
        {
            Stats.PushTogethers++;
            GrantPushCue(_mightPush[k].Agent, site, trigger);
        }
        _mightPush.Clear();
    }

    private readonly List<(Agent Agent, float Score)> _mightPush = [];

    /// <summary>
    /// Ordnance went off (PerceptionSystem.Looking.cs OnEvents): blast, smoke, flash, or gas
    /// landing near an objective it attacks cues nearby attackers (and the thrower) to push in.
    /// </summary>
    internal void OnPushCue(ref EventRecord e)
    {
        if (_sites.Length == 0 || e.A == 0 || !_entityIndex.TryGetValue(e.A, out int thrower))
            return;
        byte team = _entities[thrower].Team;
        Vector2 at = new(e.X, e.Y);
        bool isSmoke = Ctx.Gear.TryGetValue((int)e.C, out GearItem? item) && (item.Effects & GearEffect.Smoke) != 0;
        PushTrigger trigger = isSmoke ? PushTrigger.Smoke : PushTrigger.Ordnance;
        float area = isSmoke ? MathF.Max(CommitT.CueAreaM, CommitT.SmokeSurgeRadiusM) : CommitT.CueAreaM;
        int site = FindTakeSiteNear(team, at, area);
        if (site < 0)
            return;
        // A rocket was meant for a gun or a vehicle: only what is thrown by hand is there to clear the way in.
        CueSiteAttackers(team, site, trigger, thrower, together: CommitT.PushBehindRockets || item is { Use: GearUse.Throw });
    }

    /// <summary>Gives the thrower itself a strong chance to follow its own offensive throw or smoke onto the site.</summary>
    private void OnSelfThrowPush(Agent a, Vector2 landAt, GearEffect fx)
    {
        if (_sites.Length == 0 || a.EntityIndex < 0 || a.Objectives.Role != Role.Attacker || !PlaysSite(a)
            || StanceOf(a.Objectives.Site, a.Team) != Stance.Take || IsOverwatchOnly(a))
            return;
        if ((fx & (GearEffect.Blast | GearEffect.Blind | GearEffect.Gas | GearEffect.Smoke)) == 0)
            return;
        bool isSmoke = (fx & GearEffect.Smoke) != 0;
        Vector2 stand = _sites[a.Objectives.Site].Stand;
        float area = isSmoke ? MathF.Max(CommitT.CueAreaM, CommitT.SmokeSurgeRadiusM) : CommitT.CueAreaM;
        bool towardStand = isSmoke
            && Vector2.DistanceSquared(landAt, stand) < Vector2.DistanceSquared(PositionOf(a.EntityIndex), stand)
            && Vector2.DistanceSquared(landAt, stand) <= CommitT.CueHearM * CommitT.CueHearM;
        if (Vector2.DistanceSquared(landAt, stand) > area * area && !towardStand)
            return;
        PushTrigger trigger = isSmoke ? PushTrigger.Smoke : PushTrigger.Ordnance;
        float answer = PushAnswerChance(a, trigger, isThrower: true);
        if (answer > 0f && HabitFloat(a) < answer)
            GrantPushCue(a, a.Objectives.Site, trigger, its: true);
    }

    /// <summary>Room-clear kill cue: a teammate killing a defender near a Take site cues nearby attackers to push in.</summary>
    private void OnSiteKillCue(byte killerTeam, Vector2 victimPos)
    {
        if (_sites.Length == 0)
            return;
        int site = FindTakeSiteNear(killerTeam, victimPos, CommitT.KillCueSiteRadiusM);
        if (site < 0)
            return;
        float hear2 = CommitT.KillCueHearM * CommitT.KillCueHearM;
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || a.Team != killerTeam || a.Objectives.Role != Role.Attacker || a.Objectives.Site != site)
                continue;
            if (Vector2.DistanceSquared(PositionOf(a.EntityIndex), _sites[site].Stand) > hear2)
                continue;
            float answer = PushAnswerChance(a, PushTrigger.Kill, isThrower: false);
            if (answer <= 0f || HabitFloat(a) >= answer)
                continue;
            GrantPushCue(a, site, PushTrigger.Kill);
        }
    }

    private bool FriendlySmokeNear(byte team, Vector2 pos, float pad)
    {
        if (Ctx.Gear.Count == 0)
            return false;
        foreach ((int index, GearItem item) in Ctx.SmokeAreas())
        {
            ref EntityRecord se = ref _entities[index];
            if (se.Team != team)
                continue;
            float r = pad + MathF.Max(1f, item.Spec.AreaM);
            if (Vector2.DistanceSquared(pos, new Vector2(se.X, se.Y)) <= r * r)
                return true;
        }
        return false;
    }

    /// <summary>True when an attacker is inside or right behind friendly smoke within surge distance of a Take site.</summary>
    private bool InSmokeSurge(Agent a, Vector2 position) =>
        _sites.Length > 0 && a.Objectives.Role == Role.Attacker && PlaysSite(a)
        && StanceOf(a.Objectives.Site, a.Team) == Stance.Take && !IsOverwatchOnly(a)
        && Vector2.DistanceSquared(position, _sites[a.Objectives.Site].Stand) <= CommitT.SmokeSurgeRadiusM * CommitT.SmokeSurgeRadiusM
        && FriendlySmokeNear(a.Team, position, CommitT.SmokeSurgeBehindM);

    /// <summary>1 Hz check: newly deployed friendly smoke clouds near a Take site and attackers covered by smoke trigger smoke surges.</summary>
    internal void UpdateSmokePushCues()
    {
        if (_sites.Length == 0 || Ctx.Gear.Count == 0)
            return;
        foreach ((int index, GearItem _) in Ctx.SmokeAreas())
        {
            ref EntityRecord se = ref _entities[index];
            if (!_cuedSmokeClouds.Add(se.Id))
                continue;
            int site = FindTakeSiteNear(se.Team, new Vector2(se.X, se.Y), CommitT.SmokeSurgeRadiusM);
            if (site >= 0)
                CueSiteAttackers(se.Team, site, PushTrigger.Smoke, together: true);
        }
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || Ctx.Pushing(a))
                continue;
            if (InSmokeSurge(a, PositionOf(a.EntityIndex)))
                GrantPushCue(a, a.Objectives.Site, PushTrigger.Smoke, its: true); // it stands in it
        }
    }

    /// <summary>
    /// 1 Hz wave critical-mass trigger: when enough attackers are stalled outside a Take site
    /// with nobody inside and no push active recently, synchronize a wave of 2–4 pushers.
    /// </summary>
    internal void ConsiderWavePush()
    {
        if (_sites.Length == 0)
            return;
        CommitTuning ct = CommitT;
        float min2 = ct.WaveStagedMinM * ct.WaveStagedMinM;
        float max2 = ct.WaveStagedMaxM * ct.WaveStagedMaxM;
        float inside2 = ct.WaveInsideClearM * ct.WaveInsideClearM;
        List<(Agent Agent, float Score)> staged = [];

        foreach (byte team in Ctx.TeamIds)
        {
            for (int site = 0; site < _sites.Length; site++)
            {
                int key = team * _sites.Length + site;
                if (StanceOf(site, team) != Stance.Take || !_sites[site].Reachable)
                {
                    _siteStagedSince.Remove(key);
                    continue;
                }
                if (_lastWavePushAt.TryGetValue(key, out double lastPush) && _now - lastPush < ct.WaveCooldownS)
                {
                    _siteStagedSince.Remove(key);
                    continue;
                }
                Vector2 stand = _sites[site].Stand;
                bool anyoneInside = false;
                int stagedCount = 0;
                staged.Clear();
                foreach (Agent a in _agents)
                {
                    if (!a.Alive || a.EntityIndex < 0 || a.Team != team)
                        continue;
                    Vector2 pos = PositionOf(a.EntityIndex);
                    float d2 = Vector2.DistanceSquared(pos, stand);
                    if (d2 < inside2)
                    {
                        anyoneInside = true;
                        break;
                    }
                    if (a.Objectives.Role != Role.Attacker || a.Objectives.Site != site || d2 < min2 || d2 > max2)
                        continue;
                    stagedCount++;
                    if (IsOverwatchOnly(a) || Ctx.Pushing(a))
                        continue;
                    float dist = MathF.Sqrt(d2);
                    AttackManner manner = a.Mind.MannerNow;
                    float score = (manner == AttackManner.Rush ? 1.5f : manner == AttackManner.Middle ? 0.8f : 0f)
                        + (a.Mind.Archetype == PlayArchetype.Breacher ? 0.6f : 0f)
                        + (IndividualityOn && a.Mind.After(MatchMotivation.PlayToWin) ? 0.5f : 0f)
                        + 0.5f * a.Mind.BoldnessTrait
                        + (a.Mind.Skill <= -0.5f ? 0.4f : 0f)
                        - dist / MathF.Max(1f, ct.WaveStagedMaxM);
                    staged.Add((a, score));
                }
                if (anyoneInside || stagedCount < ct.WaveMinStaged || staged.Count < ct.WavePusherMin)
                {
                    _siteStagedSince.Remove(key);
                    continue;
                }
                if (!_siteStagedSince.TryGetValue(key, out double since))
                {
                    _siteStagedSince[key] = _now;
                    continue;
                }
                if (_now - since < ct.WaveStallS)
                    continue;
                staged.Sort(static (x, y) => y.Score.CompareTo(x.Score));
                int take = Math.Min(staged.Count, ct.WavePusherMax);
                for (int k = 0; k < take; k++)
                    GrantPushCue(staged[k].Agent, site, PushTrigger.Wave);
                _lastWavePushAt[key] = _now;
                _siteStagedSince.Remove(key);
            }
        }
    }

    // ---- flocking --------------------------------------------------------

    /// <summary>Teammates further than this from the objective under attack don't hear the call of it, metres [guess].</summary>
    private const float FlockReachM = 160f;
    /// <summary>How long a flocker keeps at it before thinking again, seconds [guess].</summary>
    private float FlockSeconds => Ctx.ByLife(45f);

    /// <summary>
    /// An objective's state changed (ShooterModule.Objectives.cs OnSiteEvent): for
    /// each team now having to stop the other side's claim on one of its own,
    /// a few of its idle or nearby bots head there.
    /// </summary>
    private void Flock(int site)
    {
        foreach (byte team in Ctx.TeamIds)
        {
            if (StanceOf(site, team) != Stance.Stop)
                continue;
            Vector2 stand = _sites[site].Stand;
            int eligible = 0;
            foreach (Agent a in _agents)
                if (a.Alive && a.Team == team && a.EntityIndex >= 0)
                    eligible++;
            // A wave of a few: about one in eight of the side, at least two [guess].
            int cap = Math.Max(2, eligible / 8), sent = 0;
            foreach (Agent a in _agents)
            {
                if (sent >= cap)
                    break;
                if (!a.Alive || a.EntityIndex < 0 || a.Team != team || a.Vehicle.Mode != ControlMode.FootShooter || a.Objectives.Site == site)
                    continue;
                if (a.Goal is Goal.Engage or Goal.Assist or Goal.Repair or Goal.Charge or Goal.Drive or Goal.Mount)
                    continue;
                if (a.Objectives.HasPost && a.Mind.DisciplineTrait > -0.5f)
                    continue; // a post is kept, unless it is a careless player's
                float d = Vector2.Distance(PositionOf(a.EntityIndex), stand);
                if (d > Scaled(FlockReachM) || d < Scaled(12f))
                    continue;
                bool idle = a.Goal is Goal.None or Goal.Roam or Goal.Camp || !OwesItsSite(a);
                float go = Math.Clamp(0.28f - 0.14f * a.Mind.DisciplineTrait + 0.12f * a.Mind.BoldnessTrait + 0.25f * (a.Mind.Aggression - 0.55f)
                    + (idle ? 0.15f : 0f) - 0.25f * (d / Scaled(FlockReachM)), 0.02f, 0.7f);
                if (HabitFloat(a) >= go)
                    continue;
                sent++;
                Stats.Flocks++;
                if (TimingOn)
                    (a.Ways.FlockAt, a.Ways.FlockSite) = (HearsOfSite(a, site), site); // ShooterModule.Timing.cs
                else
                    FlockTo(a, site);
            }
        }
    }

    /// <summary>Off to an objective of its side that is under attack.</summary>
    private void FlockTo(Agent a, int site)
    {
        if (a.Objectives.Role is Role.Defender or Role.Attacker)
        {
            // An objective player switches to it: it goes to stop the claim like its defenders.
            a.Objectives.FlockSite = a.Objectives.Site;
            a.Objectives.FlockUntil = _now + FlockSeconds * HabitRange(a, 0.7f, 1.3f);
            a.Objectives.Site = site;
            a.Objectives.HasPost = false;
            a.Objectives.BackHold = false;
            a.Nav.HasSteer = false;
            a.Objectives.SiteReviewAt = a.Objectives.FlockUntil;
            a.NeedsDecision = true;
            Ctx.RecordRole(a);
        }
        else
            StartHunt(a, HuntReason.Flock, _sites[site].Stand, _sites[site].StandZ, FlockSeconds);
    }

    // ---- pressure on the enemy's spawn -------------------------------------

    /// <summary>Kills heard in the last while, by the killer's team and the victim's: what "winning" is read from.</summary>
    private readonly Queue<(double At, byte Killer, byte Victim)> _recentKills = new();
    /// <summary>How far back the kill count looks, seconds; the lead that counts as winning (ratio and least kills) [guess, all].</summary>
    private const float WinRatio = 1.6f, WinLeastKills = 8f;
    private float WinWindowS => Ctx.ByMatch(120f);

    private void CountKillForWinning(byte killer, byte victim)
    {
        _recentKills.Enqueue((_now, killer, victim));
        while (_recentKills.Count > 0 && _now - _recentKills.Peek().At > WinWindowS)
            _recentKills.Dequeue();
    }

    /// <summary>The enemy team this team is clearly beating right now, or -1: its kills against them over the last two minutes well ahead of theirs against it.</summary>
    internal int LosingEnemyOf(byte team)
    {
        while (_recentKills.Count > 0 && _now - _recentKills.Peek().At > WinWindowS)
            _recentKills.Dequeue();
        int best = -1;
        float bestRatio = 0;
        foreach (byte other in Ctx.TeamIds)
        {
            if (other == team || !Ctx.Hostile[team * 256 + other])
                continue;
            int ours = 0, theirs = 0;
            foreach ((double _, byte k, byte v) in _recentKills)
            {
                if (k == team && v == other)
                    ours++;
                else if (k == other && v == team)
                    theirs++;
            }
            float ratio = ours / MathF.Max(1f, theirs);
            if (ours >= WinLeastKills && ratio >= WinRatio && ratio > bestRatio)
            {
                bestRatio = ratio;
                best = other;
            }
        }
        return best;
    }

    /// <summary>
    /// Every so often, a bold bot of a winning side with nothing it owes an
    /// objective pushes up toward the losing side's spawn. A hunt (ShooterModule.Roaming.cs) to a
    /// point short of the enemy spawn nearest its own side; it fights whatever comes out.
    /// </summary>
    private void ConsiderSpawnPress(Agent a, Vector2 position)
    {
        if (_now < a.Objectives.NextPressThinkAt || a.Hunting.Reason != HuntReason.None)
            return;
        a.Objectives.NextPressThinkAt = _now + HabitRange(a, 8f, 16f);
        if (OwesItsSite(a) || a.Goal is Goal.Camp or Goal.Assist or Goal.Repair or Goal.Charge)
            return;
        // The bold and the aggressive; people did this a lot [guess at the shares].
        float press = Math.Clamp(0.1f + 0.2f * a.Mind.BoldnessTrait + 0.5f * (a.Mind.Aggression - 0.55f) + 0.15f * a.Mind.Rush, 0f, 0.55f);
        if (press <= 0 || HabitFloat(a) >= press)
            return;
        int loser = LosingEnemyOf(a.Team);
        if (loser < 0)
            return;
        // The enemy spawn nearest this bot, approached from its own side.
        MapPoint? spawn = null;
        float nearest = float.MaxValue;
        foreach (MapPoint p in _map.PointsOf(MapPointKind.Spawn))
        {
            if (p.Team != loser)
                continue;
            float d = Vector2.DistanceSquared(position, p.Position);
            if (d < nearest)
            {
                nearest = d;
                spawn = p;
            }
        }
        if (spawn is not { } s)
            return;
        Vector2 from = position - s.Position;
        float length = from.Length();
        if (length < Scaled(SpawnEdgeM) + 10f)
            return; // already there
        Vector3 floor = _map.PointAt(s);
        Vector2 dir = from / length;
        // Somewhere along the edge, not all at one spot [guess: within 12 m either side].
        Vector2 edge = s.Position + dir * (Scaled(SpawnEdgeM) + MathF.Max(0, s.Radius)) + new Vector2(-dir.Y, dir.X) * Scaled(HabitRange(a, -12f, 12f));
        Stats.SpawnPushes++;
        StartHunt(a, HuntReason.SpawnPress, edge, floor.Z, HabitRange(a, 45f, 90f));
    }
}
