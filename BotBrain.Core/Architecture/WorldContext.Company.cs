using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class WorldContext
{
    internal CompanyTuning CompanyT => Tuning.Social.Company;

    /// <summary>How much of its pull a job of its own is left (a repair, a charge, a spot to sit) when it is away from its friend: a friend's company is worth more than most of them.</summary>
    internal float AwayFromFriend(Agent? lead, Vector2 job) =>
        lead is null || Vector2.DistanceSquared(PositionOf(lead.EntityIndex), job) <= CompanyT.JobM * CompanyT.JobM ? 1f : CompanyT.JobAwayShare;
}
