using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal AgendaTuning AgendaT => Tuning.Individuality.Agenda;

    /// <summary>Kills over the whole match, per team (the kill feed): a scoreboard every body has.</summary>
    internal readonly int[] MatchKills = new int[256];

    /// <summary>How far behind a team is, 0 (level or ahead) to 1.</summary>
    internal float Deficit(byte team)
    {
        float worst = 0;
        int ours = MatchKills[team], theirs = 0;
        foreach (byte other in TeamIds)
            if (other != team && Hostile[team * 256 + other])
                theirs = Math.Max(theirs, MatchKills[other]);
        if (ours + theirs >= 20)
            worst = MathF.Max(worst, (theirs - ours) / (float)(ours + theirs));
        if (TeamScores.TryGetValue(team, out float own))
        {
            float best = 0;
            foreach ((byte t, float sc) in TeamScores)
                if (t != team && Hostile[team * 256 + t])
                    best = MathF.Max(best, sc);
            float top = MathF.Max(MathF.Abs(best), MathF.Abs(own));
            if (top > 0)
                worst = MathF.Max(worst, (best - own) / top);
        }
        if (Sites.Length > 0)
        {
            int mine = 0, lost = 0;
            foreach (ref readonly Site s in Sites.AsSpan())
            {
                if (s.Owner == team)
                    mine++;
                else if (s.Owner is >= 0 and < 255 && Hostile[team * 256 + (byte)s.Owner])
                    lost++;
            }
            worst = MathF.Max(worst, (lost - mine) / (float)Sites.Length);
        }
        return Math.Clamp(worst, 0f, 1f);
    }

    /// <summary>Which teams are collapsing (trailing decisively, late).</summary>
    internal readonly bool[] Collapsing = new bool[256];
}
