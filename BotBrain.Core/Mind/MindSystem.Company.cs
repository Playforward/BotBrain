using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    /// <summary>
    /// The friend it goes with: null for a solo, a bot in a seat, and the one who leads. The lead is the living
    /// member on foot who has been out there longest, so the ones who come back join the ones who are there;
    /// of those who came out together, the one least given to following.
    /// </summary>
    internal Agent? CompanyLead(Agent a)
    {
        if (a.Social.Party < 0 || a.Social.LoneWolf || !CompanyT.Enabled || !WithCompany(a))
            return null;
        Agent lead = a;
        foreach (Agent m in _agents)
            if (m != a && m.Social.Party == a.Social.Party && m.Team == a.Team && WithCompany(m) && LeadsOver(m, lead))
                lead = m;
        return lead == a ? null : lead;
    }

    internal static bool WithCompany(Agent m) => m.Alive && m.EntityIndex >= 0 && m.Vehicle.Mode == ControlMode.FootShooter;

    private static bool LeadsOver(Agent m, Agent n)
    {
        // Those of one spawn wave came out together, whoever's body stood there first.
        int wave = ((int)(m.Social.SpawnedAt / 8)).CompareTo((int)(n.Social.SpawnedAt / 8));
        int follows = m.P.Follows.CompareTo(n.P.Follows);
        return wave != 0 ? wave < 0 : follows != 0 ? follows < 0 : m.Slot < n.Slot;
    }

    /// <summary>How near is near enough, by who it is and whether they are walking: some hang on a friend's heels, some keep a few strides.</summary>
    internal float CompanyNear(Agent a) => PersonaHash.Float(a.P.Seed, "company_near", CompanyT.NearMinM, CompanyT.NearMaxM);
}
