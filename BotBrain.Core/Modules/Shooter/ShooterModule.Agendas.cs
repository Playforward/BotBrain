using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>How promptly a leader gives orders.</summary>
public enum LeaderCadence : byte
{
    Balanced,
    Hyperactive,
    Distracted,
}

/// <summary>
/// Layer 3 of individuality: a personal
/// agenda drawn per bot at match start from its persona, tonight's session
/// and what its team already has; the late-match scoreboard collapse; and
/// uneven leaders. Game-agnostic: the score is read from kills, the body's
/// score events and objective ownership, all already in the world. Every
/// number is a [guess] (<see cref="AgendaTuning"/>).
/// </summary>
internal sealed partial class ShooterModule
{
    internal bool TeamCollapsing(byte team) => Ctx.Collapsing[team];
}
