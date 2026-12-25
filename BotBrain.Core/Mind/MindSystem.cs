namespace BotBrain.Core;

/// <summary>
/// Who each agent is and how it feels (V2-B): its character, moods and feelings, whom it knows and goes about with,
/// what it wants from the match, how it is tonight. It says how much an agent wants a thing; what there is to want
/// in this kind of game, and how to go about it, is the genre module's.
/// </summary>
internal sealed partial class MindSystem(BrainParts parts) : BrainPart(parts), IPlayerMind
{
    internal readonly SocialSystem Social = new();
    /// <summary>What each side wants, and who goes (TeamPlanner.cs).</summary>
    internal readonly TeamPlanner Teams = new(parts);
    internal double Now => _now;

    public void NoticeTeam(Agent a)
    {
        if (a.Task.Coming is { } c)
            (a.Task.Taken, a.Task.Coming) = (c, null);
    }

    public void WeighMood(Agent a) => a.SocialBias = Social.ComputeBias(World, a);

    public void GetBored(Agent a, string why)
    {
        if (EmotionsOn)
            SetRestlessness(a, 0.8f, why);
        else
            SetMood(a, Mood.Bored, why);
    }

    public void BoredomSpent(Agent a, string how)
    {
        if (EmotionsOn)
            SetRestlessness(a, 0f, how);
        else
            SetMood(a, Mood.Steady, how);
    }

    public void LogOff(Agent a) => Ctx.Options.Sessions?.LoggedOff(a.Social.AccountId);
}
