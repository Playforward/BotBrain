using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Three ways a crowd of people moved that no one bot's goal explains
/// (docs/MAG-PLAYER-DISCOURSE.md):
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
public sealed partial class World
{
    /// <summary>The habits' draws (this file, World.Supply.cs, World.SpawnChoice.cs, World.Finishing.cs): a keyed hash of the persona and a per-bot count, apart from the bot's two random streams.</summary>
    private static float HabitFloat(Agent a) => PersonaHash.Unit(a.P.Seed, "habit", a.HabitDraws++);
    private static float HabitRange(Agent a, float low, float high) => low + (high - low) * HabitFloat(a);

    // ---- clear the room, then go in --------------------------------------

    /// <summary>A friendly blast this close to the objective it attacks is the cue; the attacker must be within the second distance to answer it, metres [guess].</summary>
    private const float CueAreaM = 18f, CueHearM = 80f;

    /// <summary>
    /// A blast went off (World.Perception.cs OnEvents): when a teammate threw
    /// it into an objective, its attackers there push in behind it, by
    /// persona.
    /// </summary>
    private void OnPushCue(ref EventRecord e)
    {
        if (_sites.Length == 0 || e.A == 0 || !_entityIndex.TryGetValue(e.A, out int thrower))
            return;
        byte team = _entities[thrower].Team;
        Vector2 at = new(e.X, e.Y);
        int site = -1;
        for (int i = 0; i < _sites.Length; i++)
        {
            if (StanceOf(i, team) == Stance.Take && Vector2.DistanceSquared(at, _sites[i].Stand) < CueAreaM * CueAreaM)
            {
                site = i;
                break;
            }
        }
        if (site < 0)
            return;
        foreach (Agent a in _agents)
        {
            if (!a.Alive || a.EntityIndex < 0 || a.Team != team || a.Role != Role.Attacker || a.Site != site)
                continue;
            if (Vector2.DistanceSquared(PositionOf(a.EntityIndex), _sites[site].Stand) > CueHearM * CueHearM)
                continue;
            // The rushers and the bold answer it most; the hang-backs and the timid sometimes [guess].
            float answer = Math.Clamp(0.45f + 0.35f * a.P.Rush + 0.15f * a.P.Boldness + 0.3f * (a.P.Aggression - 0.55f), 0.1f, 0.95f);
            if (HabitFloat(a) >= answer)
                continue;
            a.PushCueUntil = _now + HabitRange(a, 3f, 7f);
            a.BackHold = false;
            a.NeedsDecision = true;
            Stats.PushCues++;
        }
    }

    /// <summary>Whether it is pushing in on a teammate's throw.</summary>
    private bool Pushing(Agent a) => _now < a.PushCueUntil && a.Role == Role.Attacker && PlaysSite(a);

    // ---- flocking --------------------------------------------------------

    /// <summary>Teammates further than this from the objective under attack don't hear the call of it, metres [guess].</summary>
    private const float FlockReachM = 160f;
    /// <summary>How long a flocker keeps at it before thinking again, seconds [guess].</summary>
    private const float FlockSeconds = 45f;

    /// <summary>
    /// An objective's state changed (World.Objectives.cs OnSiteEvent): for
    /// each team now having to stop the other side's claim on one of its own,
    /// a few of its idle or nearby bots head there.
    /// </summary>
    private void Flock(int site)
    {
        foreach (byte team in _teamIds)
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
                if (!a.Alive || a.EntityIndex < 0 || a.Team != team || a.Mode != ControlMode.FootShooter || a.Site == site)
                    continue;
                if (a.Goal is Goal.Engage or Goal.Assist or Goal.Repair or Goal.Charge or Goal.Drive or Goal.Mount)
                    continue;
                if (a.HasPost && a.P.Discipline > -0.5f)
                    continue; // a post is kept, unless it is a careless player's
                float d = Vector2.Distance(PositionOf(a.EntityIndex), stand);
                if (d > FlockReachM || d < 12f)
                    continue;
                bool idle = a.Goal is Goal.None or Goal.Roam or Goal.Camp || !OwesItsSite(a);
                float go = Math.Clamp(0.28f - 0.14f * a.P.Discipline + 0.12f * a.P.Boldness + 0.25f * (a.P.Aggression - 0.55f)
                    + (idle ? 0.15f : 0f) - 0.25f * (d / FlockReachM), 0.02f, 0.7f);
                if (HabitFloat(a) >= go)
                    continue;
                sent++;
                Stats.Flocks++;
                if (a.Role is Role.Defender or Role.Attacker)
                {
                    // An objective player switches to it: it goes to stop the claim like its defenders.
                    a.FlockSite = a.Site;
                    a.FlockUntil = _now + FlockSeconds * HabitRange(a, 0.7f, 1.3f);
                    a.Site = site;
                    a.HasPost = false;
                    a.BackHold = false;
                    a.HasSteer = false;
                    a.SiteReviewAt = a.FlockUntil;
                    a.NeedsDecision = true;
                    RecordRole(a);
                }
                else
                    StartHunt(a, HuntReason.Flock, stand, _sites[site].StandZ, FlockSeconds);
            }
        }
    }

    // ---- pressure on the enemy's spawn -------------------------------------

    /// <summary>Kills heard in the last while, by the killer's team and the victim's: what "winning" is read from.</summary>
    private readonly Queue<(double At, byte Killer, byte Victim)> _recentKills = new();
    /// <summary>How far back the kill count looks, seconds; the lead that counts as winning (ratio and least kills) [guess, all].</summary>
    private const float WinWindowS = 120f, WinRatio = 1.6f, WinLeastKills = 8f;
    /// <summary>How far short of an enemy spawn point the push stops, metres [guess: games kill or punish whoever goes further].</summary>
    private const float SpawnEdgeM = 28f;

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
        foreach (byte other in _teamIds)
        {
            if (other == team || !_hostile[team * 256 + other])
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
    /// objective pushes up toward the losing side's spawn. A hunt (World.Roaming.cs) to a
    /// point short of the enemy spawn nearest its own side; it fights whatever comes out.
    /// </summary>
    private void ConsiderSpawnPress(Agent a, Vector2 position)
    {
        if (_now < a.NextPressThinkAt || a.Hunt != HuntReason.None)
            return;
        a.NextPressThinkAt = _now + HabitRange(a, 8f, 16f);
        if (OwesItsSite(a) || a.Goal is Goal.Camp or Goal.Assist or Goal.Repair or Goal.Charge)
            return;
        // The bold and the aggressive; MAG's people did this a lot [guess at the shares].
        float press = Math.Clamp(0.1f + 0.2f * a.P.Boldness + 0.5f * (a.P.Aggression - 0.55f) + 0.15f * a.P.Rush, 0f, 0.55f);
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
        if (length < SpawnEdgeM + 10f)
            return; // already there
        Vector3 floor = _map.PointAt(s);
        Vector2 dir = from / length;
        // Somewhere along the edge, not all at one spot [guess: within 12 m either side].
        Vector2 edge = s.Position + dir * (SpawnEdgeM + MathF.Max(0, s.Radius)) + new Vector2(-dir.Y, dir.X) * HabitRange(a, -12f, 12f);
        Stats.SpawnPushes++;
        StartHunt(a, HuntReason.SpawnPress, edge, floor.Z, HabitRange(a, 45f, 90f));
    }
}
