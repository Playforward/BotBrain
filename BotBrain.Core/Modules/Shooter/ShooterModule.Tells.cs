using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// Layer 4 of individuality: split-second
/// "human hands" tells, and the per-tick part of layers 1–3. Run from the
/// goal executor inside its gaze and move arbitration
/// (<see cref="MindSystem.RunIndividuality"/>, before the arbitrators apply) and once
/// after (<see cref="MindSystem.IndividualityButtons"/>, for buttons and the move lean).
/// <list type="bullet">
/// <item>Friendly-fire startle: a teammate coming round a corner fast, close,
/// in view: a low-composure or tired bot snaps its aim to them for
/// 150–240 ms, then knows them. It never fires: no manifest field says a
/// game blocks friendly fire, so warning shots are not built (0 team kills).</item>
/// <item>Rubbernecking: a look at an ally's death or a blast nearby.</item>
/// <item>Travel fidgets: an aim-button tap on a long quiet leg.</item>
/// <item>The panic sprayer's spray, the lost newbie's crowd-following, a low
/// familiarity's orienting beat at an objective.</item>
/// </list>
/// Every number is a [guess] (<see cref="TellsTuning"/>, <see cref="HandsTuning"/>).
/// </summary>
internal sealed partial class ShooterModule
{
    /// <summary>
    /// The side way: a player who knows the map takes it more, one who does
    /// not keeps to the main ways, a lost newbie hardly ever leaves them, and
    /// a vibing player goes round for the fun of it [guess].
    /// </summary>
    private float FlankLean(Agent a) => !a.Mind.Individual ? 1f
        : (a.Mind.Familiarity < 0.3f ? 0.5f : a.Mind.Familiarity > 0.7f ? 1.3f : 1f)
        * (a.Mind.After(MatchMotivation.LostNewbie) ? 0.3f : a.Mind.After(MatchMotivation.JustVibing) ? 1.2f : 1f);
}
