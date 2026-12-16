using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Restless eyes when still. A standing bot used to turn
/// its eyes by a random radian every 1–3 s, and they moved only 36–44% of
/// the time. People standing look between the places an enemy could come
/// from (a doorway, a lane, where the team last met someone, now and then
/// the way they came), rest on each a moment, and drift a little between.
/// </summary>
public sealed partial class World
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

    /// <summary>
    /// The small drift of eyes at rest: a 2–5° adjustment every 0.3–0.7 s,
    /// added to wherever the look rests (radians, yaw then pitch).
    /// </summary>
    private Vector2 EyeDrift(Agent a)
    {
        if (_now >= a.DriftNextAt)
        {
            a.DriftNextAt = _now + a.SimRng.Range(0.3f, 0.7f);
            a.Drift = new Vector2(Math.Clamp(a.SimRng.Gaussian() * 0.06f, -0.09f, 0.09f), Math.Clamp(a.SimRng.Gaussian() * 0.02f, -0.04f, 0.04f));
        }
        return a.Drift;
    }
}
