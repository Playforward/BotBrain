using System.Numerics;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    /// <summary>
    /// The small drift of eyes at rest: a 2–5° adjustment every 0.3–0.7 s,
    /// added to wherever the look rests (radians, yaw then pitch).
    /// </summary>
    internal Vector2 EyeDrift(Agent a)
    {
        if (Now >= a.Nav.DriftNextAt)
        {
            a.Nav.DriftNextAt = Now + a.SimRng.Range(0.3f, 0.7f);
            a.Nav.Drift = new Vector2(Math.Clamp(a.SimRng.Gaussian() * 0.06f, -0.09f, 0.09f), Math.Clamp(a.SimRng.Gaussian() * 0.02f, -0.04f, 0.04f));
        }
        return a.Nav.Drift;
    }
}
