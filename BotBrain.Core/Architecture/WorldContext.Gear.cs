using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal Dictionary<int, GearItem> Gear = [];
    /// <summary>Every manifest item by id, for the kit profile's range/class/effects.</summary>
    internal readonly Dictionary<int, ItemSpec> Items = [];

    /// <summary>The carried kit for others (use "ally", heal or revive) with uses left; -1 for none. <paramref name="ready"/> also wants it off cooldown.</summary>
    internal int AllyKit(GearState g, bool ready)
    {
        for (int i = 0; i < g.Carried.Count; i++)
        {
            CarriedGear c = g.Carried[i];
            if (c.Item.Use == GearUse.Ally && (c.Item.Effects & ~g.Without & (GearEffect.Heal | GearEffect.Revive)) != 0 && c.Left != 0
                && (!ready || Now >= c.ReadyAt))
                return i;
        }
        return -1;
    }

    /// <summary>A structure its owners can repair: where, where to stand, whose, how whole (1 whole), and when it last broke.</summary>
    internal struct RepairSiteState
    {
        public int Id;
        public Vector2 Position, Stand;
        public float Height, StandZ, Radius, Integrity;
        public bool Reachable;
        public int Owner;
        /// <summary>The side the structure belongs to (the owner while it is down or whole; another side's while their charge runs on it).</summary>
        public int Home;
        public double BrokeAt;
        /// <summary>What it is worth to its side, 0-1 (ObjectiveInfo.Value; 0.5 when the body sent none).</summary>
        public float Value;
        /// <summary>The squads whose area it is (ObjectiveInfo.Squads, ShooterModule.Lanes.cs); null for everyone's.</summary>
        public int[]? Squads;
        /// <summary>Places round it to work from when the floor under it is shut in (<see cref="ShooterModule.PlacesRound"/>), most sheltered from its side's enemy first; null when <see cref="Stand"/> can be walked to.</summary>
        public Vector3[]? Round;
    }

    internal RepairSiteState[] Repairs = [];

    /// <summary>The first carried item for structures with this effect and uses left; -1 for none.</summary>
    internal static int ToolIndex(GearState g, GearEffect effect)
    {
        for (int i = 0; i < g.Carried.Count; i++)
            if (g.Carried[i].Item.Use == GearUse.Structure && (g.Carried[i].Item.Effects & ~g.Without & effect) != 0 && g.Carried[i].Left != 0)
                return i;
        return -1;
    }
}
