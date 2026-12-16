using BotBrain.Protocol;

namespace BotBrain.Core;

public enum MatchPhase : byte
{
    Live = 0,
    Lobby = 1,
    Scoreboard = 2,
    PostMatch = 3,
}

/// <summary>
/// Full human match-lifecycle decisions (WO-2026-12-14 Part B):
/// <c>PHASE</c> transitions (<c>lobby</c>, <c>live</c>, <c>scoreboard</c>, <c>post_match</c>)
/// and staggered <c>CHOICE</c> decisions (<c>vote</c>, <c>ready</c>, <c>rematch</c>).
/// All delays and weights are [guess] in <see cref="LifecycleTuning"/>.
/// </summary>
public sealed partial class World
{
    private readonly record struct PendingChoice(double DueAt, ChoiceReply Reply, string? LeaveReason);

    private MatchPhase _phase = MatchPhase.Live;
    private readonly List<PendingChoice> _pendingChoices = [];
    private readonly Dictionary<int, int> _partyVotes = [];
    private readonly Dictionary<int, bool> _partyRematch = [];

    public MatchPhase CurrentPhase => _phase;
    public int PendingChoiceCount => _pendingChoices.Count;

    private float LifecycleFloat(Agent a) =>
        PersonaHash.Unit(a.P.Seed ^ (_options.Seed * 0x9E3779B97F4A7C15UL), "lifecycle", a.LifecycleDraws++);

    private float LifecycleRange(Agent a, float min, float max) => min + (max - min) * LifecycleFloat(a);

    /// <summary>A PHASE message from the body ("downed", "lobby", "live", "scoreboard", "post_match").</summary>
    public void OnPhase(PhaseMessage phase)
    {
        switch (phase.Phase)
        {
            case "downed":
                OnDownedPhase(phase);
                return;
            case "lobby":
                _partyVotes.Clear();
                _partyRematch.Clear();
                SetMatchPhase(MatchPhase.Lobby, phase.Phase);
                return;
            case "scoreboard":
                SetMatchPhase(MatchPhase.Scoreboard, phase.Phase);
                return;
            case "post_match":
                _partyVotes.Clear();
                _partyRematch.Clear();
                SetMatchPhase(MatchPhase.PostMatch, phase.Phase);
                return;
            case "live":
                SetMatchPhase(MatchPhase.Live, phase.Phase);
                return;
        }
    }

    private void SetMatchPhase(MatchPhase next, string wirePhase)
    {
        if (_phase != next)
        {
            _phase = next;
            Stats.PhaseTransitions++;
            RecordJson(BlockLifecycle, new { tick = _tick, phase = wirePhase });
        }
        if (next == MatchPhase.Live)
            ResumeFromPhase();
        else
            SuspendForPhase();
    }

    private void SuspendForPhase()
    {
        foreach (Agent a in _agents)
        {
            a.Intent = default;
            a.Interacting = false;
            a.StuckCheckAt = 0;
            a.StuckRun = 0;
            a.SidestepUntil = 0;
            a.DriveStuckSince = double.NaN;
            a.DriveBestAt = double.NaN;
            a.SentNeutral = false;
            a.FireWanted = false;
            a.FireHeld = false;
            if (a.DriveJob is { } pending)
            {
                if (pending.IsFaulted)
                    _ = pending.Exception;
                else if (!pending.IsCompleted)
                    _ = pending.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                a.DriveJob = null;
            }
        }
    }

    private void ResumeFromPhase()
    {
        foreach (Agent a in _agents)
        {
            a.StuckCheckAt = _now + 1;
            a.StuckRun = 0;
            a.DriveStuckSince = double.NaN;
            a.DriveBestAt = double.NaN;
            a.NeedsDecision = true;
            a.HasSteer = false;
            a.SentNeutral = false;
        }
    }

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
        if (item.LeaveReason is { } reason && _canBrainSeatLeave
            && reply.Slot >= 0 && reply.Slot < _agentBySlot.Length && _agentBySlot[reply.Slot] is { } agent)
        {
            LeaveVoluntarily(agent, reason);
        }
        return true;
    }

    private ChoiceReply? OnLifecycleChoice(ChoiceMessage choice)
    {
        Agent? a = choice.Slot >= 0 && choice.Slot < _agentBySlot.Length ? _agentBySlot[choice.Slot] : null;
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
                if (a.Party >= 0 && _partyVotes.TryGetValue(a.Party, out int partyPick) && (uint)partyPick < (uint)choice.Options.Count)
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
                if (a.Party >= 0)
                    _partyVotes.TryAdd(a.Party, pick);

                float delay = LifecycleRange(a, lt.VoteDelayMinS, lt.VoteDelayMaxS);
                if (a.Session is SessionCondition.Distracted or SessionCondition.Tired)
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
                float mult = a.Session == SessionCondition.LockedIn || a.P.Archetype is PlayArchetype.Rusher or PlayArchetype.Breacher
                    ? 0.65f
                    : a.Session is SessionCondition.Distracted or SessionCondition.Chilling or SessionCondition.Tired || a.P.Archetype == PlayArchetype.Casual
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
                if (a.Session == SessionCondition.Tired)
                    pDecline += lt.RematchTiredDeclineBonus;
                if (a.Session == SessionCondition.AlreadyTilted || a.Mood == Mood.Sulky)
                    pDecline += lt.RematchTiltedDeclineBonus;
                if (a.Session == SessionCondition.LockedIn)
                    pDecline *= 0.4f;
                if (a.Party >= 0 && _partyRematch.TryGetValue(a.Party, out bool mateStay))
                    pDecline = mateStay
                        ? MathF.Max(0.02f, pDecline - lt.RematchPartyFollowBoost * 0.5f)
                        : MathF.Min(0.95f, pDecline + lt.RematchPartyFollowBoost);
                pDecline = Math.Clamp(pDecline, 0.01f, 0.95f);

                bool decline = choice.Options.Count >= 2 && LifecycleFloat(a) < pDecline;
                if (a.Party >= 0)
                    _partyRematch.TryAdd(a.Party, !decline);
                int pick = decline ? declineIdx : acceptIdx;
                string? leaveReason = decline ? (a.Session == SessionCondition.Tired ? "logged_off_tired" : "left_post_match") : null;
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
