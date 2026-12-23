using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Decision skill and the minimap:
/// Skill reaching decisions. Everything here reads <see cref="Persona.Savvy"/>
/// (0 to 1, the median player near 0.2: decisions skew to the rookie end, the
/// hands stay symmetric). Every number is a [guess]. Support work is not
/// touched: nothing here gates reviving, healing, repairing or objective work.
/// </summary>
public sealed partial class World
{
    /// <summary>An enemy firing within this of a teammate becomes a brief, accurate team contact (the minimap), metres [guess: 50-80 m].</summary>
    private const float MinimapRange = 65f;
    /// <summary>How fast reported fire goes cold, seconds to a third, and how far one report's heat reaches, metres [guess].</summary>
    private const float FireFade = 20f, FireReach = 40f;
    /// <summary>One shooter is reported to the minimap at most this often, seconds.</summary>
    private const float MinimapEvery = 1.5f;
    /// <summary>Veterans break off a fight at or above this Savvy [guess].</summary>
    private const float VeteranSavvy = 0.45f;

    private readonly Dictionary<uint, double> _mapReportAt = [];

    /// <summary>How much enemy fire the team has lately reported near a place: 0 for none, up to 2.</summary>
    internal float FireHeatAt(byte team, Vector2 position, float z = float.NaN)
    {
        float heat = 0;
        foreach (Contact c in _contacts)
        {
            if (c.Team != team || c.Fire <= 0f)
                continue;
            float age = (float)(_now - c.At);
            float d2 = ApartSquared(c.Position, c.Z, position, z);
            heat += MathF.Min(c.Fire, 3f) / 3f * MathF.Exp(-age / FireFade - d2 / (FireReach * FireReach));
        }
        return MathF.Min(heat, 2f);
    }

    /// <summary>
    /// How a roam pick leans on a place where the team has reported a lot of
    /// enemy fire (N4): a veteran reads the minimap and stays out of the meat
    /// grinder; a rookie is drawn toward the noise. 1 where nothing is reported.
    /// </summary>
    private float FireHeatFactor(Agent a, Vector2 at)
    {
        float heat = _k3Off ? 0f : FireHeatAt(a.Team, at);
        if (heat <= 0f)
            return 1f;
        if (a.P.Archetype == PlayArchetype.Flanker)
            return MathF.Exp(-2.2f * heat);
        float s = a.P.Savvy;
        return MathF.Exp(-1.5f * s * heat) * (1f + 0.8f * (1f - s) * heat);
    }

    /// <summary>
    /// The minimap (N4): a shot from <paramref name="source"/> that a living
    /// enemy of the shooter is close enough to (and so would see on its map)
    /// makes a brief contact for that team at the shooter's position, nearly
    /// exact, counted as fire. Per shooter, not per bullet.
    /// </summary>
    private void NoteMinimap(uint shooterId, byte shooterTeam, Vector2 source)
    {
        if (_k3Off) return;
        if (_mapReportAt.TryGetValue(shooterId, out double last) && _now - last < MinimapEvery)
            return;
        int count = QueryNear(source, _minimapRange);
        Span<byte> done = stackalloc byte[256];
        done.Clear();
        for (int i = 0; i < count; i++)
        {
            int ai = _agentOfEntity[_near[i]];
            if (ai < 0)
                continue;
            Agent a = _agents[ai];
            if (!a.Alive || !_hostile[a.Team * 256 + shooterTeam] || done[a.Team] != 0)
                continue;
            done[a.Team] = 1;
            _mapReportAt[shooterId] = _now;
            // Almost exact: a dot on a map, not an ear.
            AddContact(a.Team, source + new Vector2(a.SimRng.Gaussian(), a.SimRng.Gaussian()) * 2f, seen: false, fire: 1f);
        }
    }

    // ---- Fight picking (veterans) --------------------------------------------

    /// <summary>
    /// A veteran does not take every fight: hurt, outnumbered in view, or
    /// short of rounds with the enemy not yet on top of it, it breaks to cover
    /// (the Holder's way, generalised) and fights from there. Rookies never
    /// do: they take every fight and push on while hurt. False for a rookie.
    /// </summary>
    internal bool VeteranBreakOff(Agent a, Vector3 from, uint shooter, float nearest)
    {
        if (_k3Off || a.P.Savvy < VeteranSavvy || _now < a.BreakOffAt || _now < a.CoverSearchAt || nearest < 6f)
            return false;
        byte health = _entities[a.EntityIndex].Health;
        bool hurt = health != 255 && health < 0.5f * 254f;
        int enemies = 0;
        for (int t = 0; t < MaxTracks; t++)
            if (a.Tracks[t].State == TrackState.Visible)
                enemies++;
        bool outnumbered = false;
        if (enemies >= 2)
        {
            Vector2 position = PositionOf(a.EntityIndex);
            int allies = 1, count = QueryNear(position, Scaled(25f));
            for (int i = 0; i < count; i++)
            {
                int ai = _agentOfEntity[_near[i]];
                if (ai >= 0 && _agents[ai] != a && _agents[ai].Alive && _agents[ai].Team == a.Team)
                    allies++;
            }
            outnumbered = enemies > allies;
        }
        bool dry = a.Reserve > 0 && a.Ammo <= 5 && nearest > 10f;
        if (!(hurt || outnumbered || dry))
            return false;
        a.BreakOffAt = _now + 8;
        if (!TakeCoverFrom(a, from, shooter))
            return false;
        SetGoal(a, Goal.Cover);
        Stats.BreakOffs++;
        return true;
    }

    // ---- Pre-aim -------------------------------------------------------------

    /// <summary>
    /// Where a veteran's eyes rest while travelling (N4 and K3 angles): where
    /// fire was last heard from, else the team's freshest nearby contact. A
    /// rookie looks where it walks. Null when it has nothing to look at.
    /// </summary>
    private Vector3? PreAimLook(Agent a, Vector2 position, float z)
    {
        bool flowState = a.Mood == Mood.OnFire;
        if (_k3Off || (!flowState && a.P.Savvy < 0.3f))
            return null;
        if (_now < a.PreAimUntil)
            return a.PreAimPoint;
        if (_now < a.NextPreAimAt)
            return null;
        a.NextPreAimAt = _now + a.SimRng.Range(1.2f, 3.0f);
        if (!flowState && a.SimRng.NextFloat() > a.P.Savvy)
            return null;
        Vector2? at = null;
        if (_now - a.HeardAt < 6.0)
            at = new Vector2(a.HeardPoint.X, a.HeardPoint.Y);
        else
        {
            double freshest = 0;
            foreach (Contact c in _contacts)
            {
                if (c.Team == a.Team && _now - c.At < 20 && c.At > freshest
                    && Vector2.DistanceSquared(c.Position, position) is > 100f and var off && off < Scaled(70f) * Scaled(70f))
                {
                    freshest = c.At;
                    at = c.Position;
                }
            }
        }
        if (at is not { } p)
            return null;
        a.PreAimPoint = new Vector3(p, z + EyeHeight * 0.95f);
        a.PreAimUntil = _now + a.SimRng.Range(0.9f, 1.8f);
        Stats.PreAims++;
        return a.PreAimPoint;
    }

    // Synthetic freeze/blind timers (StallUntil, IgnoreFoesUntil) were retired;
    // rookie mistakes are now causal and legible (low EyeLine, slow Sensitivity, TrackSlots=2,
    // open mid-fight reloads, distant full-auto sprays, and numb damage reaction).
}
