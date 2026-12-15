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
        HoldMult = world.MoodHoldMult(a),
        ChaseMult = world.MoodChaseMult(a),
        HuntMult = world.MoodHuntMult(a),
        PushMult = world.MoodPushMult(a),
        DuckMult = world.MoodDuckMult(a),
        PauseMult = world.MoodPauseMult(a),
        RestMult = world.MoodRestMult(a),
        CampMult = world.MoodCampPatienceMult(a),
        NoticeMult = world.MoodNoticeMult(a),
    };
}
