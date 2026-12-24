using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal RaceTuning RaceT => Tuning.Race;

    internal bool Race;
    internal float RaceTarget;
    internal float? RaceTimeLeft;
    /// <summary>Set by the first second played after the objectives came; NaN until then.</summary>
    internal double RaceFrom = double.NaN;

    /// <summary>Kills are what this match is about: a score race with nothing to hold, work or carry.</summary>
    internal bool KillRace => Race && Zones.Length == 0 && Sites.Length == 0 && HandCarry.Length == 0;

    /// <summary>A side's score: the body's own count, or its kills where the body keeps none.</summary>
    internal float RaceScore(byte team) => TeamScores.TryGetValue(team, out float score) ? score : MatchKills[team];

    /// <summary>How much of the race is run, 0 to 1: by the leader's score or by the clock, whichever is further.</summary>
    internal float RaceDone()
    {
        float top = 0;
        foreach (byte team in TeamIds)
            top = MathF.Max(top, RaceScore(team));
        float byScore = top / (RaceTarget > 0 ? RaceTarget : RaceT.AssumedTarget);
        float byClock = RaceTimeLeft is { } left && !double.IsNaN(RaceFrom) ? (float)(Now - RaceFrom) / left : 0;
        return Math.Clamp(MathF.Max(byScore, byClock), 0f, 1f);
    }

    internal readonly RacePosture[] PostureOfTeam = new RacePosture[256];
}
