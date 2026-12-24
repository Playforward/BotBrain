using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal ConcealmentTuning ConcealT => Tuning.Concealment;

    internal static int FindTrack(Agent a, uint entity)
    {
        for (int t = 0; t < MaxTracks; t++)
        {
            if (a.Perception.Tracks[t].State != TrackState.Free && a.Perception.Tracks[t].Entity == entity)
                return t;
        }
        return -1;
    }
}
