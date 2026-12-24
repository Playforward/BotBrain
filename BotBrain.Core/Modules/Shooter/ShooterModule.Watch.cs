using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Restless eyes when still. A standing bot used to turn
/// its eyes by a random radian every 1–3 s, and they moved only 36–44% of
/// the time. People standing look between the places an enemy could come
/// from (a doorway, a lane, where the team last met someone, now and then
/// the way they came), rest on each a moment, and drift a little between.
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>Directions a standing bot considers (every 30°).</summary>
    private const int WatchDirections = 12;
    /// <summary>A direction counts as an open lane if the view along it is clear this far, metres.</summary>
    private const float LaneReach = 15f;

    /// <summary>
    /// The next place to rest the eyes on, powered by <see cref="PickFlowGlance"/>:
    /// visible enemy flow within the agent's weapon reach, open sectors away from walls,
    /// and rear glances only when the rear is open.
    /// </summary>
    private float PickWatch(Agent a, ref Protocol.EntityRecord me, Vector2 position, float otherwise, float? centerOverride = null) =>
        PickFlowGlance(a, ref me, position, centerOverride ?? otherwise, 0f, AgentFlowReach(a), fallbackYaw: otherwise);
}
