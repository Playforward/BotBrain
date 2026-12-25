using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal sealed class Party(byte team, int id, int target, string? clanTag)
    {
        public readonly byte Team = team;
        public readonly int Id = id;
        /// <summary>The size it is recruiting to, 2 to 4 (3 to 6 for a clan stack).</summary>
        public readonly int Target = target;
        public readonly string? ClanTag = clanTag;
        public readonly List<Agent> Members = [];
        public bool Closed;
        /// <summary>The party's own roam point, drawn like a squad's, and since when it stands.</summary>
        public int RoamTarget = -1;
        public double RoamSince;
        /// <summary>When every living member was first within PartyGatheredReach of the anchor (0 = not gathered); the party lingers PartyDwell past it before moving on.</summary>
        public double GatheredAt;
        /// <summary>A 3–6 player clan stack (MindSystem.Tells.cs): mates rescue each other harder.</summary>
        public bool ClanStack;
        /// <summary>Who leads it now (SocialGroupSystem.cs): looked at again once a second, and when one of them comes back or falls.</summary>
        public Agent? CurrentLead;
    }

    internal readonly List<Party> Parties = [];
    /// <summary>The parties' own draws (starts, joins, target sizes), seeded like _roleRng so a seed seats the same parties.</summary>
    internal Rng PartyRng;
}
