using BotBrain.Protocol;

namespace BotBrain.Core;

internal sealed partial class MindSystem
{
    internal readonly record struct PendingChoice(double DueAt, ChoiceReply Reply, string? LeaveReason);
    private readonly List<PendingChoice> _pendingChoices = [];
    internal readonly Dictionary<int, int> PartyVotes = [];
    internal readonly Dictionary<int, bool> PartyRematch = [];
    public int PendingChoiceCount => _pendingChoices.Count;

    private float LifecycleFloat(Agent a) =>
        PersonaHash.Unit(a.P.Seed ^ (Ctx.Options.Seed * 0x9E3779B97F4A7C15UL), "lifecycle", a.Draws.Lifecycle++);

    private float LifecycleRange(Agent a, float min, float max) => min + (max - min) * LifecycleFloat(a);

    /// <summary>Drains the next due staggered lifecycle choice reply (and emits any associated voluntary leave).</summary>
    public bool TryDequeueChoiceReply(out ChoiceReply reply)
    {
        int dueIndex = -1;
        double earliest = double.MaxValue;
        for (int i = 0; i < _pendingChoices.Count; i++)
        {
            if (_pendingChoices[i].DueAt <= _now && _pendingChoices[i].DueAt < earliest)
            {
                earliest = _pendingChoices[i].DueAt;
                dueIndex = i;
            }
        }
        if (dueIndex < 0)
        {
            reply = default!;
            return false;
        }
        PendingChoice item = _pendingChoices[dueIndex];
        _pendingChoices.RemoveAt(dueIndex);
        reply = item.Reply;
        if (item.LeaveReason is { } reason && Ctx.CanBrainSeatLeave
            && reply.Slot >= 0 && reply.Slot < Ctx.AgentBySlot.Length && Ctx.AgentBySlot[reply.Slot] is { } agent)
        {
            LeaveVoluntarily(agent, reason);
        }
        return true;
    }

    public ChoiceReply? OnLifecycleChoice(ChoiceMessage choice)
    {
        Agent? a = choice.Slot >= 0 && choice.Slot < Ctx.AgentBySlot.Length ? Ctx.AgentBySlot[choice.Slot] : null;
        if (a is null || choice.Options.Count == 0)
            return null;

        LifecycleTuning lt = _tuning.Lifecycle;
        switch (choice.Kind)
        {
            case "vote":
            {
                Span<float> weights = choice.Options.Count <= 32 ? stackalloc float[choice.Options.Count] : new float[choice.Options.Count];
                float total = 0f;
                for (int i = 0; i < choice.Options.Count; i++)
                {
                    ChoiceOption opt = choice.Options[i];
                    string key = opt.Kind ?? opt.Label ?? i.ToString();
                    float w = PersonaHash.Float(a.P.Seed, "vote_pref:" + key, 0.4f, 1.6f); // [guess]
                    if ((!string.IsNullOrEmpty(_map.Id) && key.Contains(_map.Id, StringComparison.OrdinalIgnoreCase))
                        || string.Equals(opt.Kind, "repeat", StringComparison.OrdinalIgnoreCase))
                        w *= lt.VoteRepeatPenalty;
                    weights[i] = w;
                }
                if (a.Social.Party >= 0 && PartyVotes.TryGetValue(a.Social.Party, out int partyPick) && (uint)partyPick < (uint)choice.Options.Count)
                    weights[partyPick] *= lt.VotePartyBoost;
                for (int i = 0; i < choice.Options.Count; i++)
                    total += weights[i];

                float roll = LifecycleFloat(a) * total;
                int pick = choice.Options.Count - 1;
                for (int i = 0; i < choice.Options.Count; i++)
                {
                    roll -= weights[i];
                    if (roll < 0f)
                    {
                        pick = i;
                        break;
                    }
                }
                if (a.Social.Party >= 0)
                    PartyVotes.TryAdd(a.Social.Party, pick);

                float delay = LifecycleRange(a, lt.VoteDelayMinS, lt.VoteDelayMaxS);
                if (a.Tonight.Session is SessionCondition.Distracted or SessionCondition.Tired)
                    delay = MathF.Min(lt.VoteDelayMaxS + 1.5f, delay + 1.2f); // [guess]
                _pendingChoices.Add(new PendingChoice(_now + delay, new ChoiceReply { Slot = choice.Slot, Kind = choice.Kind, Option = pick }, null));
                Stats.VoteChoices++;
                return null;
            }
            case "ready":
            {
                int pick = 0;
                for (int i = 0; i < choice.Options.Count; i++)
                {
                    if (choice.Options[i].Kind is "ready" or "accept" or "yes")
                    {
                        pick = i;
                        break;
                    }
                }
                float mult = a.Tonight.Session == SessionCondition.LockedIn || a.P.Archetype is PlayArchetype.Rusher or PlayArchetype.Breacher
                    ? 0.65f
                    : a.Tonight.Session is SessionCondition.Distracted or SessionCondition.Chilling or SessionCondition.Tired || a.P.Archetype == PlayArchetype.Casual
                        ? 1.35f
                        : 1.0f;
                float delay = Math.Clamp(LifecycleRange(a, lt.ReadyDelayMinS, lt.ReadyDelayMaxS) * mult, lt.ReadyDelayMinS, lt.ReadyDelayMaxS);
                _pendingChoices.Add(new PendingChoice(_now + delay, new ChoiceReply { Slot = choice.Slot, Kind = choice.Kind, Option = pick }, null));
                Stats.ReadyChoices++;
                return null;
            }
            case "rematch":
            {
                int acceptIdx = 0;
                int declineIdx = choice.Options.Count >= 2 ? 1 : 0;
                for (int i = 0; i < choice.Options.Count; i++)
                {
                    if (choice.Options[i].Kind is "accept" or "stay" or "rematch" or "yes")
                        acceptIdx = i;
                    else if (choice.Options[i].Kind is "decline" or "leave" or "no")
                        declineIdx = i;
                }
                float pDecline = lt.RematchBaseDeclineChance;
                if (a.Tonight.Session == SessionCondition.Tired)
                    pDecline += lt.RematchTiredDeclineBonus;
                if (a.Tonight.Session == SessionCondition.AlreadyTilted || a.Social.Mood == Mood.Sulky)
                    pDecline += lt.RematchTiltedDeclineBonus;
                if (a.Tonight.Session == SessionCondition.LockedIn)
                    pDecline *= 0.4f;
                if (a.Social.Party >= 0 && PartyRematch.TryGetValue(a.Social.Party, out bool mateStay))
                    pDecline = mateStay
                        ? MathF.Max(0.02f, pDecline - lt.RematchPartyFollowBoost * 0.5f)
                        : MathF.Min(0.95f, pDecline + lt.RematchPartyFollowBoost);
                pDecline = Math.Clamp(pDecline, 0.01f, 0.95f);

                bool decline = choice.Options.Count >= 2 && LifecycleFloat(a) < pDecline;
                if (a.Social.Party >= 0)
                    PartyRematch.TryAdd(a.Social.Party, !decline);
                int pick = decline ? declineIdx : acceptIdx;
                string? leaveReason = decline ? (a.Tonight.Session == SessionCondition.Tired ? "logged_off_tired" : "left_post_match") : null;
                if (decline)
                    Stats.RematchDeclines++;
                float delay = LifecycleRange(a, lt.RematchDelayMinS, lt.RematchDelayMaxS);
                _pendingChoices.Add(new PendingChoice(_now + delay, new ChoiceReply { Slot = choice.Slot, Kind = choice.Kind, Option = pick }, leaveReason));
                Stats.RematchChoices++;
                return null;
            }
            default:
                return null;
        }
    }
}
