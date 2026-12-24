namespace BotBrain.Core;

/// <summary>
/// Compact, inspectable summary of social and emotional multipliers for an agent
/// (mood, warm-up streak state, and match experience).
/// </summary>
internal readonly struct SocialBias
{
    public float HoldMult { get; init; }
    public float ChaseMult { get; init; }
    public float HuntMult { get; init; }
    public float PushMult { get; init; }
    public float DuckMult { get; init; }
    public float PauseMult { get; init; }
    public float RestMult { get; init; }
    public float CampMult { get; init; }
    public float NoticeMult { get; init; }

    public static SocialBias Identity => new()
    {
        HoldMult = 1f,
        ChaseMult = 1f,
        HuntMult = 1f,
        PushMult = 1f,
        DuckMult = 1f,
        PauseMult = 1f,
        RestMult = 1f,
        CampMult = 1f,
        NoticeMult = 1f,
    };
}

/// <summary>
/// Computes per-agent <see cref="SocialBias"/> snapshots from moods and match experience.
/// </summary>
internal sealed class SocialSystem
{
    public SocialBias ComputeBias(World world, Agent a) => new()
    {
        HoldMult = world.Mind.MoodHoldMult(a),
        ChaseMult = world.Mind.MoodChaseMult(a),
        HuntMult = world.Mind.MoodHuntMult(a),
        PushMult = world.Mind.MoodPushMult(a),
        DuckMult = world.Mind.MoodDuckMult(a),
        PauseMult = world.Mind.MoodPauseMult(a),
        RestMult = world.Mind.MoodRestMult(a),
        CampMult = world.Mind.MoodCampPatienceMult(a),
        NoticeMult = world.Mind.MoodNoticeMult(a),
    };
}
