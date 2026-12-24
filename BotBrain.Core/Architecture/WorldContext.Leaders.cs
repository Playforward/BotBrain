using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal struct UnitInfo
    {
        public int Squad, Platoon, Rank;
    }

    internal sealed class PlatoonState(byte team, int number)
    {
        public readonly byte Team = team;
        public readonly int Number = number;
        public uint Leader;
        /// <summary>The commander's order to this platoon.</summary>
        public LeadOrder Order;
    }

    internal readonly Dictionary<uint, UnitInfo> Units = [];
    internal readonly List<PlatoonState> Platoons = [];
    /// <summary>True once the body has told the brain anything about the chain of command.</summary>
    internal bool ChainKnown;
    internal AbilitySpec[] Abilities = [];

    /// <summary>The order a squad works to: its own leader's, else its platoon leader's, else its platoon's from the commander.</summary>
    internal LeadOrder OrderOf(Squad s)
    {
        if (s.Order.Active)
            return s.Order;
        if (s.PlatoonOrder.Active)
            return s.PlatoonOrder;
        if (s.Platoon >= 0)
            foreach (PlatoonState p in Platoons)
                if (p.Team == s.Team && p.Number == s.Platoon && p.Order.Active && !IsBotEntity(p.Leader))
                    return p.Order; // a bot platoon leader passes its commander's order on itself
        return default;
    }

    private bool IsBotEntity(uint id)
    {
        if (id == 0)
            return false;
        foreach (Agent a in Agents)
            if (a.EntityId == id)
                return true;
        return false;
    }
}
