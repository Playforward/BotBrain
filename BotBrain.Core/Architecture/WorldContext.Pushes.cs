using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal CommitTuning CommitT => Tuning.Commit;

    /// <summary>Whether it is pushing in on an ordnance, smoke, kill, or wave cue.</summary>
    internal bool Pushing(Agent a) => Now < a.Objectives.PushCueUntil && a.Objectives.Role == Role.Attacker && PlaysSite(a);
    /// <summary>How far short of an enemy spawn point the push stops, metres [guess: games kill or punish whoever goes further].</summary>
    internal const float SpawnEdgeM = 28f;
}
