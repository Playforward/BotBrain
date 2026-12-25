using System.Numerics;
using BotBrain.Protocol;

namespace BotBrain.Core;

/// <summary>
/// What a kind of game tells the minds of its players, and what it leaves to them (V2-B): what happened to whom, and the
/// moments a player is a person rather than a piece (a pause, a glance, a wave). What a mind wants is read from
/// <see cref="MindFrame"/>.
/// </summary>
internal interface IPlayerMind
{
    /// <summary>It looks at what its side wants now, rather than when it would have next (TeamPlanner.cs).</summary>
    void NoticeTeam(Agent a);
    /// <summary>Its mood's lean on what it weighs, kept on the agent for the decision (<see cref="Agent.SocialBias"/>).</summary>
    void WeighMood(Agent a);

    /// <summary>It has had enough of standing about.</summary>
    void GetBored(Agent a, string why);

    /// <summary>It did something about being bored.</summary>
    void BoredomSpent(Agent a, string how);

    /// <summary>One of a party came back or fell: who leads it, and who does what.</summary>
    void PartyChanged(Agent a);

    /// <summary>Whether it has had enough of its friends for this life; thought about once in one.</summary>
    void MayGoOff(Agent a);

    /// <summary>It left the match, and its evening is over.</summary>
    void LogOff(Agent a);

    void AddGoodNote(Agent a, Vector2 at);

    /// <summary>
    /// A death (OnAgentDied, after the relationship web had its say): a
    /// grudge hunter killed by someone it did not see (from cover or the
    /// side) locks onto that killer's area for 3–5 lives, whatever the web
    /// decided. A new grudge needs the old one spent.
    /// </summary>
    void AgendaDeath(Agent a, int killer, Vector2 at);

    /// <summary>The kill feed: a grudge hunter that gets its killer is avenged.</summary>
    void AgendaKill(Agent a, uint victimId);

    /// <summary>At a spawn: one life of the grudge spent; while it lasts the revenge hunt is owed.</summary>
    void AgendaSpawned(Agent a);

    /// <summary>The agenda's and the night's lean on the options Decide weighs (after DecisionEngine.ComputeBias).</summary>
    void ApplyIndividualityBias(Agent a, ref AgentBias bias);

    void ApplySocialGestureButtons(Agent a);

    void ApplyTagAlong(Agent a, ref EntityRecord me, Vector2 position, ref Vector2 direction);

    /// <summary>
    /// A death on a collapsing side: a tilted player there may rage quit, so
    /// a fresh join can take the seat (with the body's brain_seat_leave).
    /// </summary>
    bool CollapseDeath(Agent a);

    void DriverWaitGlance(Agent a, byte team, Vector2 vehiclePos);

    void EndPlan(Agent a, string why);

    /// <summary>Something happened: the amounts are before temperament (negative ones, relief, are taken as they are).</summary>
    void Feel(Agent a, string cause, float anger = 0, float fear = 0, float pride = 0);

    /// <summary>Its own death. Killed again by the same player, or moments after spawning, stings more; those who saw it fall feel it too.</summary>
    void FeelDeath(Agent a);

    /// <summary>Fire close by, in the suppression's own amount.</summary>
    void FeelFire(Agent a, float amount);

    void FeelKill(Agent a, float angerAtThem);

    /// <summary>An objective changed hands: the side that lost it stews, the side that took it swells; most of all those who were playing it.</summary>
    void FeelObjective(int site, int was, int owner);

    bool FeelingsOn { get; }

    /// <summary>
    /// At a spawn: a bot that counts a human teammate as a good friend
    /// (revived, carried it, across matches via the roster) may tag along
    /// with them for a while (MindSystem.Gestures.cs ApplyTagAlong).
    /// </summary>
    void FriendTagAlong(Agent a);

    /// <summary>After arbitration: the panic's held trigger, the fidget's aim tap, the newbie's lean toward the crowd.</summary>
    void IndividualityButtons(Agent a, ref EntityRecord me, Vector2 position);

    /// <summary>A stop to look about on that walk, as often and as long as it rests elsewhere: drawn with the glances.</summary>
    void MaybeStopOnTheWay(Agent a);

    /// <summary>
    /// The boredom check, from the roam branch of <c>Decide</c>: quiet
    /// means no believed enemy, no fresh team contact, and nothing heard
    /// for <see cref="BoredQuiet"/> seconds (hearing resets
    /// <c>QuietSince</c> in the shot handlers). The entry is rolled — a
    /// curious bot is likelier to spend the quiet — once per 30 s of
    /// continued quiet, from the mood stream, so two quiet bots do not
    /// turn together. It takes some action somewhere in the match to be
    /// bored about: a corner of a match with no action at all stays
    /// habit-driven (no team has ever known a fight).
    /// </summary>
    void MoodBoredom(Agent a, Vector2 position);

    /// <summary>
    /// Where the team last knew action, from <c>AddContact</c> (kills,
    /// alerts, gunfire heard): the only memory a bored bot aims by, since
    /// the contact list itself expires after a minute.
    /// </summary>
    void MoodContact(byte team, Vector2 position);

    /// <summary>
    /// A death (ShooterModule.Roaming.cs <c>OnAgentDied</c>). Confidence and OnFire end at
    /// once. Quick deaths tilt: two lives under <see cref="QuickDeathLife"/>,
    /// or three deaths inside <see cref="TiltDeathWindow"/>, whichever comes
    /// first — a life that ran long resets the quick-death count (a good
    /// stretch). Low Composure rages recklessly; high Composure sulks until 1–2
    /// kills break the funk.
    /// </summary>
    void MoodDeath(Agent a);

    /// <summary>
    /// Expiry, from <c>Decide</c> (once a decision cycle per agent — never a
    /// scan): only ends what an event began. Warm-up has no clock; it ends
    /// with the life count.
    /// </summary>
    void MoodExpire(Agent a);

    /// <summary>
    /// The kill feed (PerceptionSystem.Looking.cs <c>OnKill</c>). A kill breaks a
    /// tilt outright — the one mood an event of the bot's own undoes — and
    /// two inside the window make the bot push for a while. A kill and the
    /// streak feeling that follows cannot both hold.
    /// </summary>
    void MoodKill(Agent a);

    void MoodNemesisPayback(Agent a);

    /// <summary>
    /// A spawn (ShooterModule.Roaming.cs <c>OnAgentSpawned</c>, after the life
    /// count moved): the quiet clock starts over, and the first life or two
    /// are the warm-up — the spawn beat runs a third longer, drawn the
    /// life's own way as before. A mood already running keeps running.
    /// </summary>
    void MoodSpawned(Agent a);

    ChoiceReply? OnLifecycleChoice(ChoiceMessage choice);

    /// <summary>A death: the stubborn go again, the others think of something else.</summary>
    void PlanDeath(Agent a);

    /// <summary>A plan came off: it is pleased, and on to the next.</summary>
    void PlanDone(Agent a, string why);

    /// <summary>A kill: that was the one it wanted.</summary>
    void PlanKill(Agent a, uint victim);

    /// <summary>An objective changed hands: done, for those of the side that took it who were set on that.</summary>
    void PlanObjective(int site, int owner);

    bool PlansOn { get; }

    // ---- What it knows for itself, and is up to on the side (V2-F) ----

    /// <summary>It saw or heard the enemy there itself, or was killed from there.</summary>
    void Met(Agent a, Vector3 at, bool seen, bool killed = false);

    /// <summary>A spot called out within its earshot.</summary>
    void WasTold(Agent a, Vector3 at);

    /// <summary>Its moment to look at the map in the corner, if it has come.</summary>
    void GlanceAtMap(Agent a, Vector2 position);

    /// <summary>The map before it comes back in.</summary>
    void LookAtSpawnMap(Agent a);

    /// <summary>Up again: whether somebody it knows well stands by it is looked at in a moment.</summary>
    void MayNodAtSpawn(Agent a);

    bool QuestsOn { get; }

    /// <summary>It sets out on something of its own; false when it is up to something already.</summary>
    bool StartQuest(Agent a, SideQuestKind kind, uint target, Vector3 waypoint, float seconds, string note);

    /// <summary>The first step is done: now for the thing itself.</summary>
    void QuestExecute(Agent a, string note);

    void EndQuest(Agent a, bool done, string why);

    void QuestKill(Agent a, uint victim);

    void QuestDeath(Agent a);

    void RecordEntityKill(uint killerEntity, uint victimEntity);

    void RecordIndividual(Agent a, string what, string value, string? note = null);

    /// <summary>
    /// Moves one bot's edge about the entity by the given deltas, in the
    /// direction the events ran. Composure scales every gain [guess: how
    /// attached it gets — an uncomposed bot bonds hard and grudge hard, a
    /// composed one is milder both ways]; the decay, not the gains, is
    /// where forgiving lives. Components stay clamped 0–1; an all-negative
    /// move about an entity with no edge makes nothing. Records what moved.
    /// </summary>
    void Relate(Agent a, uint entity, float dFriend, float dAnger, float dRespect,
        Vector2 lastKnown, float lastKnownZ);

    /// <summary>
    /// A death (ShooterModule.Roaming.cs <c>OnAgentDied</c>): the anger edge to the
    /// killer jumps — more for repeat killers, scaled by the victim's
    /// <c>Grudge</c> — and respect rises for being beaten by a skilled or
    /// dominating opponent. Tracks long-range and vehicle nemesis deaths for
    /// counter-loadout adaptation.
    /// </summary>
    void RelateDeath(Agent a, int killer, Vector2 at);

    /// <summary>
    /// Decay, from the decision cadence (Decide, like MoodExpire — never a
    /// per-tick scan): each edge fades with time apart since it was last
    /// touched, strong edges slower ((1.35 − value)/scale a second), and not
    /// at all while the pair is together (<see cref="TogetherReach"/>) —
    /// playing together is what keeps a friendship. A composed bot's anger
    /// fades faster [guess: Composure is how fast it forgives]. What a pass
    /// moves by <see cref="RecordStep"/> is written, so the viewer sees the
    /// ebb as well as the flow.
    /// </summary>
    void RelateDecay(Agent a);

    /// <summary>
    /// A teammate's bullet (PerceptionSystem.Looking.cs <c>OnDamage</c>): friendship
    /// sours a little. The last-known position is untouched — a teammate is
    /// no nemesis.
    /// </summary>
    void RelateFriendlyFire(Agent victim, int attacker);

    /// <summary>
    /// A kill (PerceptionSystem.Looking.cs <c>OnKill</c>, killer <paramref name="a"/>,
    /// victim's entity): killing them back settles the anger; a bot that
    /// helped in the last seconds made the play together; so did a teammate
    /// fighting an enemy of the same side right alongside.
    /// </summary>
    void RelateKill(Agent a, int victim, int killerTeam, int victimTeam);

    /// <summary>
    /// An objective was taken (ShooterModule.Objectives.cs <c>OnSiteEvent</c>): the
    /// bots of the taking team that were playing it won together.
    /// </summary>
    void RelateObjectiveWin(int site, byte team);

    /// <summary>
    /// A party is seeded high at the match's start (SocialGroupSystem.cs
    /// <c>DrawParty</c>): every pair of mates opens with a strong friendship.
    /// Drawn at the pair's first spawn after both have entity ids — edges are
    /// keyed by entity id, which a seating agent does not have yet — and
    /// idempotent, so both directions are in place once both mates have
    /// spawned.
    /// </summary>
    void RelatePartySeed(Agent a);

    void RelateSavior(uint killerEntity, int killerIndex, int victimIndex, byte killerTeam);

    void RelateVehicleCrew(Agent a, VehicleState v);

    /// <summary>
    /// A death (ShooterModule.Roaming.cs <c>OnAgentDied</c>): the place joins the
    /// death list, flagged when the bot was crossing open ground when it
    /// happened — the open crossings are the ones a timid route detours
    /// harder (the plan's mistake (a)).
    /// </summary>
    void RememberDeath(Agent a);

    /// <summary>
    /// A kill the bot earned (PerceptionSystem.Looking.cs <c>OnKill</c>): the spot
    /// it fought from and won at went well, and that is where a player goes
    /// back to. (The plan's literal reading — the victim falling
    /// within reach of a point the bot had *chosen* — measured 2 fires in a
    /// 600 s wild match: by the time a fight starts, the bot's roam target
    /// has usually moved on. The killer's own position is the chosen spot in
    /// every sense that matters; marked here so the deviation is visible.)
    /// </summary>
    void RememberGoodKill(Agent a);

    /// <summary>
    /// Heavily suppressed while crossing open ground (ShooterModule.Suppression.cs
    /// <c>AddSuppression</c>): not a death, but the same mistake — the place
    /// joins the death list as an open note with the shorter life, so the
    /// route detours it for a while even though the bot lived.
    /// </summary>
    void RememberOpenMistake(Agent a);

    /// <summary>
    /// Caught reloading outside cover and hit during it (PerceptionSystem.Looking.cs
    /// <c>OnDamage</c>): for the next two minutes the bot tops up a little
    /// earlier (<see cref="ShooterModule.TopUpRounds"/> in ShooterModule.Skills.cs reads
    /// <c>ReloadWaryUntil</c>).
    /// </summary>
    void RememberReloadMistake(Agent a);

    /// <summary>
    /// An ally died or something blew up near the bots of a team: some who
    /// are not fighting take a look (the kill feed, an explosion event).
    /// Cheap: once per event, over the agents.
    /// </summary>
    void Rubberneck(Vector3 at, byte team, bool anyTeam);

    /// <summary>Inside the goal executor's arbitration: pauses, startles, glances, the panic, the orienting beat.</summary>
    void RunIndividuality(Agent a, ref EntityRecord me, Vector2 position, ref GazeArbitrator gaze, ref MovementArbitrator move);

    void RunSocialGesture(Agent a, Vector2 position, ref GazeArbitrator gaze, ref MovementArbitrator move);

    /// <summary>
    /// Which side of a heading has the nearer wall, sampled 2, 4 and 8 m out
    /// to each side on walkability (wall_hugger steers by it; zigzag_open
    /// calls ground with no blocked sample either side "open"). Nearer counts
    /// more. Runs on the steering-refresh cadence, never per tick.
    /// </summary>
    void SampleSides(Agent a, Vector2 position, float z, Vector2 heading);

    void SeedPersistedRelationsFor(Agent a);

    /// <summary>
    /// A death (ShooterModule.Roaming.cs OnAgentDied): a tired player deep into the
    /// night may log off here, between lives, as people did ("one more" was
    /// over). Only with the body's brain_seat_leave, one a team per
    /// <see cref="SessionTuning.LeaveSpacingS"/>. Returns whether it left.
    /// </summary>
    bool SessionDeath(Agent a);

    /// <summary>
    /// A stat protector backs off a fight early when hurt (Decide's
    /// visible-enemy branch): low health and the enemy not on top of it.
    /// </summary>
    bool StatProtectorBreakOff(Agent a, float nearest);

    void TrackKillStats(uint killerEntity, uint victimEntity, int killerIndex, int victimIndex);

    void TrackObjectiveWinStats(int site, byte team);

    void TrackReviveStats(uint medicEntity);

    void TriggerThankYou(Agent a, uint helperEntity);

    void TryStartNemesisTaunt(Agent a, int victimEntityIndex, float angerBeforeKill);
}
