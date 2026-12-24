namespace BotBrain.Core;

/// <summary>
/// Getting about: which way to go and why, the fields and paths over the map, what is shut or open now, whose ground it is,
/// and the ways of moving a game has besides walking (ladders, vaults, jumps, hooks).
/// </summary>
internal sealed partial class NavigationSystem(BrainParts parts) : BrainPart(parts), ISpatialNavigator
{
}
