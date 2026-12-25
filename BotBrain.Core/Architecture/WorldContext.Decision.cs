using System.Diagnostics;
using System.Numerics;
using BotBrain.Maps;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal struct Zone
    {
        public int Id;
        public Vector2 Position;
        public float Height;
        public float Radius;
        public int Owner;
    }

    internal sealed class Squad(byte team, int index)
    {
        public readonly byte Team = team;
        public readonly int Index = index;
        public readonly List<Agent> Members = [];
        public int Zone = -1;
        /// <summary>What its side has asked of it as a whole, where squads are told off as one (TeamPlanner.cs).</summary>
        public TeamTaskState Task = new();
        public int RoamTarget = -1;
        public double RoamSince, RoamUntil;
        /// <summary>The body's number for this squad (-1: the brain's own grouping), and its platoon (-1 none). From unit events (ShooterModule.Leaders.cs).</summary>
        public int BodyId = -1, Platoon = -1;
        /// <summary>Its leader's entity (a person's or a bot's), 0 none.</summary>
        public uint Leader;
        /// <summary>Its own leader's order, and the order its platoon leader gave it.</summary>
        public LeadOrder Order, PlatoonOrder;
    }

    internal Zone[] Zones = [];
    internal FlowField[] ZoneFlow = [];
    internal MapPoint[] RoamPoints = [];
    internal FlowField[]? RoamFlow;
    internal readonly List<Squad> Squads = [];

    internal static bool SeesAnyone(Agent a)
    {
        for (int t = 0; t < MaxTracks; t++)
            if (a.Perception.Tracks[t].State == TrackState.Visible)
                return true;
        return false;
    }
}
