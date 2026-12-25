using System.Numerics;

namespace BotBrain.Core;

/// <summary>
/// Things of its own a player takes into its head (V2-F, part 3; <c>individuality.side_quests</c>). Here: who is given to which, how one
/// begins, moves on and ends. How each is done in a game of guns is ShooterModule.SideQuests.cs. At most one at a time, 25 to 75 seconds, then
/// a while without. All sizes [guess].
/// </summary>
internal sealed partial class MindSystem
{
    public bool QuestsOn => IndividualityOn && _tuning.Individuality.SideQuests;

    public const float QuestLeastS = 25f, QuestMostS = 75f;

    /// <summary>How much it is a player for this kind of thing, 0 (never) to 1; it is asked once each time the occasion comes.</summary>
    internal float QuestAppetite(Agent a, SideQuestKind kind)
    {
        float spite = a.P.Profile?.Spite ?? a.Char.Spiteful;
        return kind switch
        {
            SideQuestKind.SneakyRevenge => spite < 0.55f || MannerNow(a) == AttackManner.Rush && a.Char.Sly < 0.5f ? 0f : 0.45f + 0.5f * a.Char.Sly,
            SideQuestKind.JoyrideImpulse => a.Wants.After(MatchMotivation.PlayToWin) ? 0f
                : a.Char.Nosy >= 0.65f || a.P.Archetype == PlayArchetype.Wildcard || VehicleDevoteeMult(a) > 1f ? 0.6f : 0f,
            SideQuestKind.OpportunisticBackstab => MannerNow(a) == AttackManner.Rush ? 0.1f : 0.15f + 0.7f * a.Char.Sly,
            SideQuestKind.CornerAmbush => a.Social.Mood == Mood.Reckless ? 0f : 0.3f + 0.4f * a.Char.Sly + 0.25f * (a.P.Profile?.Patience ?? 0.5f),
            _ => 0f,
        };
    }

    public bool StartQuest(Agent a, SideQuestKind kind, uint target, Vector3 waypoint, float seconds, string note)
    {
        if (!QuestsOn || a.Quest.Active)
            return false;
        a.Quest.Now = new SideQuest
        {
            Kind = kind, Stage = SideQuestStage.Setup, TargetEntity = target, Waypoint = waypoint, ExpiresAt = _now + Math.Clamp(seconds, QuestLeastS, QuestMostS),
        };
        a.Quest.WaitUntil = a.Quest.SeatedAt = a.Quest.NearerAt = 0;
        Stats.Quests[(int)kind]++;
        QuestNote(a, note);
        RecordIndividual(a, "quest", kind.ToString(), note);
        return true;
    }

    public void QuestExecute(Agent a, string note)
    {
        if (a.Quest.Now.Stage != SideQuestStage.Setup)
            return;
        a.Quest.Now.Stage = SideQuestStage.Execute;
        Stats.QuestsExecuted[(int)a.Quest.Now.Kind]++;
        QuestNote(a, note);
        RecordIndividual(a, "quest_step", a.Quest.Now.Kind.ToString(), note);
    }

    public void EndQuest(Agent a, bool done, string why)
    {
        if (!a.Quest.Active)
            return;
        SideQuestKind kind = a.Quest.Now.Kind;
        a.Quest.Now.Stage = done ? SideQuestStage.Complete : SideQuestStage.Abandon;
        if (done)
        {
            Stats.QuestsDone[(int)kind]++;
            Feel(a, why, pride: 0.15f);
        }
        a.Quest.WaitUntil = 0;
        a.Quest.NextAt = _now + (kind == SideQuestKind.OpportunisticBackstab ? Ctx.IndivRange(a, 10f, 25f) : Ctx.IndivRange(a, 40f, 100f));
        Stats.NoteChoice("quest over", kind.ToString(), (done ? "done: " : "") + why);
        QuestNote(a, why);
        RecordIndividual(a, "quest_end", kind.ToString(), (done ? "done: " : "given up: ") + why);
        if (a.Hunting.Reason == HuntReason.SideQuest)
            a.Hunting.Reason = HuntReason.None;
        a.NeedsDecision = true;
    }

    private void QuestNote(Agent a, string note) => (a.Quest.Note, a.Quest.NoteUntil) = (note, _now + 5);

    /// <summary>A kill: that was what it was after, or as good as.</summary>
    public void QuestKill(Agent a, uint victim)
    {
        if (!a.Quest.Active)
            return;
        switch (a.Quest.Now.Kind)
        {
            case SideQuestKind.SneakyRevenge or SideQuestKind.OpportunisticBackstab when a.Quest.Now.TargetEntity == victim:
                EndQuest(a, true, "got them");
                break;
            // It does not know whether the one it means is still about: somebody comes, and that will do.
            case SideQuestKind.CornerAmbush or SideQuestKind.SneakyRevenge when a.Quest.WaitUntil > 0:
                EndQuest(a, true, "somebody walked into it");
                break;
        }
    }

    public void QuestDeath(Agent a) => EndQuest(a, false, "died at it");

    /// <summary>Who has killed it the most this match and is not yet paid back, where they last were, and how often: false for nobody.</summary>
    internal bool NemesisOf(Agent a, out uint entity, out Vector3 at, out int times)
    {
        (entity, at, times) = (0, default, 0);
        // Whom it is angriest at may have got it once and its friends the rest: here it is the one it keeps dying to that counts.
        int i = -1;
        for (int k = 0; k < a.Social.EdgeCount; k++)
            if (a.Social.Edges[k].Anger > 0 && a.Social.Edges[k].KilledMe > 0 && (i < 0 || a.Social.Edges[k].KilledMe > a.Social.Edges[i].KilledMe
                || a.Social.Edges[k].KilledMe == a.Social.Edges[i].KilledMe && a.Social.Edges[k].Anger > a.Social.Edges[i].Anger))
                i = k;
        if (i < 0)
            return false;
        ref RelationEdge e = ref a.Social.Edges[i];
        (entity, at, times) = (e.Entity, new Vector3(e.LastKnown, e.LastKnownZ), e.KilledMe);
        // An old rival from other nights needs to do it only once (part 4).
        if (RosterMemoryOn && a.Social.SeededEntities.Contains(entity) && Rivalry(e) >= StrongBond)
            times++;
        return times > 0 && e.LastKnownAt > 0;
    }
}
