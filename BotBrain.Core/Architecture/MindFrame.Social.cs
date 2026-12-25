using System.Numerics;

namespace BotBrain.Core;

/// <summary>What the mind makes of the moment: its feelings and mood, what it is after in this match, and those it knows.</summary>
internal readonly partial struct MindFrame
{
    /// <summary>What it is there for; ask <see cref="After"/> before going by it.</summary>
    public MatchMotivation Motivation => _a!.Wants.Motive;
    /// <summary>Whether it is there for that.</summary>
    public bool After(MatchMotivation m) => _a!.Wants.After(m);
    /// <summary>The job the kind of game gave it on top; null for none.</summary>
    public JobLean? Job => _a!.Wants.Job;
    public uint GrudgeEntity => _a!.Wants.GrudgeEntity;
    public int GrudgeLivesLeft => _a!.Wants.GrudgeLivesLeft;
    /// <summary>What a lost cause has done to it.</summary>
    public CollapseResponse Collapse => _a!.Wants.Collapse;

    public float Anger => _a!.Felt.Anger;
    public float Fear => _a!.Felt.Fear;
    /// <summary>The step a strong feeling moves it by, kept until the push has faded.</summary>
    public int FeltShift => _a!.Felt.Shift;

    public bool IsSulky => _a!.Social.Mood == Mood.Sulky;
    public bool IsReckless => _a!.Social.Mood == Mood.Reckless;
    public bool IsBored => _a!.Social.Mood == Mood.Bored;
    public bool IsOnFire => _a!.Social.Mood == Mood.OnFire;

    /// <summary>Whether the layers of tonight were drawn for it (off: every one neutral).</summary>
    public bool Individual => _a!.Tonight.Individual;
    /// <summary>How well it knows this map, 0 to 1.</summary>
    public float Familiarity => _a!.Tonight.Familiarity;
    /// <summary>It sat down tonight in a bad temper already.</summary>
    public bool StartedTilted => _a!.Tonight.Session == SessionCondition.AlreadyTilted;

    /// <summary>
    /// The squad layer's messiness: an order is weighed through the
    /// follower's agenda — a player out for a grudge, vibing or guarding its
    /// ratio hears it less; a play-to-win player and a lost newbie (who
    /// wants telling) more.
    /// </summary>
    public float AgendaHeedMult => MindSystem.AgendaHeedMult(_a!);

    /// <summary>Which band this player's posts are drawn in: the style where it fixes one, temperament otherwise, one lean per persona for the whole match. Static over the persona, so the shares are checkable over drawn personas.</summary>
    public PostBand BandOf => MindSystem.BandOf(_p);

    /// <summary>A leader's think interval multiplier (ShooterModule.Leaders.cs NextLeadThink).</summary>
    public float CadenceMult => Self.CadenceMult(_a!);

    /// <summary>
    /// The friend it goes with: null for a solo, a bot in a seat, and the one who leads. The lead is the living
    /// member on foot who has been out there longest, so the ones who come back join the ones who are there;
    /// of those who came out together, the one least given to following.
    /// </summary>
    public Agent? CompanyLead => Self.CompanyLead(_a!);

    /// <summary>How near is near enough, by who it is and whether they are walking: some hang on a friend's heels, some keep a few strides.</summary>
    public float CompanyNear => Self.CompanyNear(_a!);

    /// <summary>How long it stays put at a post, against the usual: the restless a third of it, the settled longer.</summary>
    public float DwellMult => Self.DwellMult(_a!);

    /// <summary>The value of one component of the edge about the entity, 0 when there is none.</summary>
    public float EdgeOf(uint entity, RelationKind kind) => MindSystem.EdgeOf(_a!, entity, kind);

    /// <summary>Which way it is being pushed right now: above 0 forward, below 0 back, about -1 to 1.</summary>
    public float FeltDrive => Self.FeltDrive(_a!);

    /// <summary>Where it stands when it defends, by what it wants from the match: out where the enemy comes from, or close in.</summary>
    public PostBand GoalBand(PostBand own) => Self.GoalBand(_a!, own);

    /// <summary>Assist and repair scores (ShooterModule.Gear.cs): a grinder at its own challenge, even at some risk.</summary>
    public float GrindAssistMult => Self.GrindAssistMult(_a!);

    /// <summary>Charge scores (ShooterModule.Armour.cs): planting for a plant or structure grinder, defusing for a defuse grinder [guess].</summary>
    public float GrindChargeMult(bool defuse) => Self.GrindChargeMult(_a!, defuse);

    public float GrindRepairMult => Self.GrindRepairMult(_a!);

    public bool HeadshotGrind => Self.HeadshotGrind(_a!);

    /// <summary>
    /// How likely this player is to wander off when nothing presses, 0 to
    /// about 0.8: loners, flankers and those here for fun often, those who
    /// play for the team hardly ever.
    /// </summary>
    public float Independence => Self.Independence(_a!);

    /// <summary>Gear's throw chance (ShooterModule.Gear.Throw.cs): an explosives grinder and a collapsing wild side throw more.</summary>
    public float IndivThrowMult => Self.IndivThrowMult(_a!);

    /// <summary>A throw's scatter: a rattled, low-composure or tired hand misses wider.</summary>
    public float IndivThrowScatter => Self.IndivThrowScatter(_a!);

    public bool KnifeGrind => Self.KnifeGrind(_a!);

    public bool LongRangeGrind => Self.LongRangeGrind(_a!);

    /// <summary>How it attacks right now: its own manner (<see cref="MannerOf"/>), one step on or back while a feeling is strong.</summary>
    public AttackManner MannerNow => Self.MannerNow(_a!);

    /// <summary>The teammate it is set on going about with, or the one it would choose: a friend first, else someone good who is close.</summary>
    public Agent? MateToStickWith => Self.MateToStickWith(_a!);

    public float MaxTrackedEnemyRespect => MindSystem.MaxTrackedEnemyRespect(_a!);

    /// <summary>
    /// The weight a remembered place puts on a roam or camp point, applied
    /// multiplicatively in the point's weight: a timid bot's avoidance and a
    /// bold bot's contest of its death spots, and the pull of its earned
    /// good places, each fading with age, each capped. Internal for the
    /// rusher-exemption test (a rusher re-takes its death route; a timid bot does
    /// not).
    /// </summary>
    public float HeatAt(Vector2 at, float z = float.NaN) => Self.BeliefsOn ? Self.DangerAt(_a!, at, z) : Self.Ctx.HeatAt(_a!.Team, at, z);

    /// <summary>Whether it goes by its own beliefs of where the enemy is, and not by its side's reports.</summary>
    public bool OwnBeliefs => Self.BeliefsOn;

    /// <summary>Whether it knows of an enemy within <paramref name="reach"/> of a place lately: of its own knowledge, or its side's as before.</summary>
    public bool EnemyKnownNear(Vector2 at, float reach, float z = float.NaN) =>
        Self.BeliefsOn ? Self.BelievesEnemyBy(_a!, at, reach, Self.Ctx.ContactFade, z) : Self.Ctx.ContactNear(_a!.Team, at, reach, z);

    /// <summary>The place it believes worst between two distances off, nearer ones counting for more, with a throw of the dice; false for none.</summary>
    public bool WorstBelief(Vector2 from, float least, float most, float falls, out Vector3 at) => Self.WorstBelief(_a!, from, least, most, falls, out at);

    /// <summary>Where it last learned of the enemy between two distances off, within so many seconds; null for nowhere.</summary>
    public Vector2? FreshestBelief(Vector2 from, float least, float most, float seconds) => Self.FreshestBelief(_a!, from, least, most, seconds);

    /// <summary>Whether it goes by its episodes of the match (EpisodicMemorySystem.cs).</summary>
    public bool Episodes => Self.EpisodesOn;

    /// <summary>Whether it remembers any place at all.</summary>
    public bool RemembersPlaces => Self.EpisodesOn ? _a!.Knows.Spots.Count > 0 : _a!.Social.DeathNoteCount > 0 || _a.Social.GoodNoteCount > 0;

    /// <summary>How much it is a player for a side-quest, 0 to 1.</summary>
    public float QuestAppetite(SideQuestKind kind) => Self.QuestAppetite(_a!, kind);

    /// <summary>Who has killed it most this match and is not paid back: where they last were, and how often.</summary>
    public bool Nemesis(out uint entity, out Vector3 at, out int times) => Self.NemesisOf(_a!, out entity, out at, out times);

    /// <summary>Whether they are good friends, where that counts for more (MindSystem.Chemistry.cs).</summary>
    public bool GoodFriends(uint entity) => Self.GoodFriends(_a!, entity);

    public float MemoryFactor(Vector2 at) => Self.MemoryFactor(_a!, at);

    /// <summary>Camp patience: reckless will not sit, sulky sits it out much longer.</summary>
    public float MoodCampPatienceMult => Self.MoodCampPatienceMult(_a!);

    /// <summary>How much fire it takes to pin a tilted bot down: reckless/on-fire ducks at a higher threshold, sulky sooner.</summary>
    public float MoodDuckMult => Self.MoodDuckMult(_a!);

    /// <summary>Hunt pull: warm-up less sure, confident/on-fire and reckless push, sulky avoids the fight it would have taken.</summary>
    public float MoodHuntMult => Self.MoodHuntMult(_a!);

    /// <summary>How readily a rattled bot gives ground: reckless less, sulky more.</summary>
    public float MoodLeaveMult => Self.MoodLeaveMult(_a!);

    /// <summary>The roam-pause chance: a confident/on-fire or reckless bot pushes on; a sulky one stops more.</summary>
    public float MoodPauseMult => Self.MoodPauseMult(_a!);

    /// <summary>Closing on a target beyond preferred range: confident/on-fire and reckless push in, warm-up and sulky hold back.</summary>
    public float MoodPushMult => Self.MoodPushMult(_a!);

    /// <summary>How long a roam pause runs: reckless/on-fire stops shorter, sulky longer.</summary>
    public float MoodRestMult => Self.MoodRestMult(_a!);

    /// <summary>A party mate in a fight right now, nearest first — the callout's source. O(4): the party is 2–4.</summary>
    public Agent? NearestPartyMate(Vector2 position) => Self.NearestPartyMate(_a!, position);

    /// <summary>
    /// The nemesis avoidance (ShooterModule.Roaming.cs <c>ChooseRoamPoint</c> and
    /// ShooterModule.Camping.cs <c>ConsiderCamping</c>, the memory-file pattern): a
    /// timid bot's point weights shrink near the last-known position of its
    /// strongest anger edge, the harder the stronger and fresher it is. A
    /// bold bot feels nothing — its anger hunts instead of avoiding — and a
    /// stale or cold grudge avoids nothing.
    /// </summary>
    public float NemesisFactor(Vector2 at) => Self.NemesisFactor(_a!, at);

    /// <summary>Who the bot would obey on the squad layer: a lone wolf takes no orders. Its objective behaviour is unchanged.</summary>
    public float ObeyOrder => Self.ObeyOrder(_a!);

    /// <summary>
    /// Its line on that walk: a lean to its own side of the shared way, so a
    /// team spreads over the ground instead of walking one another's
    /// footsteps, plus its wander and, for those with the habits, the walls
    /// and the weave. Never off the floor.
    /// </summary>
    public Vector2 OwnWalkLine(Vector2 position, float z, Vector2 direction) => Self.OwnWalkLine(_a!, position, z, direction);

    /// <summary>Its pace on that walk: half way to its own roaming pace, quicker when it is up for it, slower when it is not.</summary>
    public float OwnWalkPace => Self.OwnWalkPace(_a!);

    /// <summary>The party's living members' mean position, or null when nobody is out there.</summary>
    public Vector2? PartyCentroid => Self.PartyCentroid(_a!);

    public Vector2 PartyDrift(Vector2 position) => Self.PartyDrift(_a!, position);

    /// <summary>How much it would like each kind of plan, before what is possible right now.</summary>
    public void PlanWants(Span<float> w) => Self.PlanWants(_a!, w);

    /// <summary>The respected enemy's caution (ShooterModule.Skills.cs <c>Engage</c>): against a respected target the bot closes a little less, so it holds its preferred range a touch further out [guess].</summary>
    public float RespectCautionMult(uint entity) => MindSystem.RespectCautionMult(_a!, entity);

    public bool RocketGrind => Self.RocketGrind(_a!);

    /// <summary>Grinding sidearm kills: the sidearm comes out and stays out while it has rounds.</summary>
    public bool SidearmGrind => Self.SidearmGrind(_a!);

    /// <summary>
    /// Ambient co-travel drift: the lean a party member adds to
    /// its steer direction while its movement is just travel — a Roam, the
    /// leg of a Hunt (its last stretch is the hunt's own), a zone or post
    /// approach — toward its nearest LIVING own-party mate when that mate
    /// stands PartyDriftNear to PartyDriftFar off. A few degrees of lean on
    /// the steering-refresh cadence (Travel), never a retarget: the road
    /// still goes to the goal, so the drift loses to any real destination,
    /// and it does nothing below the near edge, where the SpaceKeep band and
    /// the personal-space rules own the range. Own-party only, 2–4 bots:
    /// never a team-wide drift (the herd stays broken), a lone wolf (never
    /// partied) feels nothing, and two parties crossing pull only each to
    /// its own. Never while fighting, pinned, chasing or working an
    /// objective's interact — those goals do not reach the callers, and the
    /// hunt's last stretch is gated there.
    /// </summary>
    public bool StrongBuddyPos(Vector2 position, out Vector2 buddyPos, out float pull, out int buddySite) => Self.StrongBuddyPos(_a!, position, out buddyPos, out pull, out buddySite);

    /// <summary>
    /// A stable leaning per player and kind of thing to do, drawn from the
    /// persona seed: two players of one archetype weigh the same choice
    /// differently, every time. Centred on 1.
    /// </summary>
    public float Taste(string what, float spread, int index = 0) => Self.Taste(_a!, what, spread, index);

    /// <summary>A trait as it is right now: its own, moved by how it feels and by a slow drift of its own through the match.</summary>
    public float TraitNow(float trait, float withDrive = 0f) => Self.TraitNow(_a!, trait, withDrive);

    public bool TurretGrind => Self.TurretGrind(_a!);

    /// <summary>Walking to a vehicle (VehicleRacingModule.Guns.cs): a devotee goes further for one and keeps it.</summary>
    public float VehicleDevoteeMult => Self.VehicleDevoteeMult(_a!);

    /// <summary>The patient, watching styles that prefer the defender seat (as <see cref="ShooterModule.BalanceRoles"/> reads them).</summary>
    public bool WantsDefendSeat => MindSystem.WantsDefendSeat(_a!);

    /// <summary>What it does at a fight with its friends, whether or not it is at one now.</summary>
    public PartyRole PartRole => _a!.Social.PartRole;
    /// <summary>Off on its own for this life.</summary>
    public bool HasGoneOff => MindSystem.GoneOff(_a!);
    /// <summary>Whether friends split up at a fight at all.</summary>
    public bool FriendRolesOn => Self.FriendRolesOn;

    public bool WithCompany => MindSystem.WithCompany(_a!);
}
