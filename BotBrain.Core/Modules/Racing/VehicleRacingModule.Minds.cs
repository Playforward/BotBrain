namespace BotBrain.Core;

/// <summary>
/// How a racer thinks (V2-E, <c>individuality.cognitive_execution</c>): the proud brake late to get by whoever is in front, the pragmatic
/// keep to the clean line and leave room. All sizes [guess].
/// </summary>
internal sealed partial class VehicleRacingModule
{
    private DuelMentality RacesAs(Agent a) =>
        IndividualityOn && _tuning.Individuality.CognitiveExecution ? a.Mind.DuelMentality : DuelMentality.Balanced;

    /// <summary>How much of its usual chance of getting a bend wrong is left.</summary>
    private float CleanLine(Agent a) => RacesAs(a) == DuelMentality.Pragmatist ? 0.4f : 1f;

    /// <summary>How much more room it leaves another car than its care alone would, metres.</summary>
    private float RoomToSpare(Agent a) => RacesAs(a) switch { DuelMentality.Pragmatist => 0.4f, DuelMentality.EgoDuelist => -0.25f, _ => 0f };

    /// <summary>Into a bend with somebody just ahead: later on the brake than is wise, more often than not.</summary>
    private bool DivesIn(Agent a, VehicleState v, RacingLine way, float speed)
    {
        if (RacesAs(a) != DuelMentality.EgoDuelist)
            return false;
        foreach (VehicleState o in _vehicleList)
            if (o != v && o.CourseAt >= 0 && way.Ahead(v.CourseAt, o.CourseAt) is > 0 and float gap && gap < 0.8f * speed)
                return Ctx.IndivFloat(a) < 0.7f;
        return false;
    }
}
