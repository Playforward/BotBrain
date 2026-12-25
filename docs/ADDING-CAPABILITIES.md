# Adding things bots can do

How to give bots a new action, a new kind of objective, vehicles, and
similar. The other guides: [changing how bots behave](CHANGING-BEHAVIOUR.md)
and [adding a game](ADDING-A-GAME.md). The vocabulary this builds on is in
[ATTACH-PROTOCOL.md](ATTACH-PROTOCOL.md), section 6.

## 1. Every capability crosses the same four places

A bot can only do what all four of these agree on. Work through them in
this order.

1. **The vocabulary.** A name in the protocol, the same for every game:
   an action (`crouch`), a kind of goal (`interact_target`), a control
   mode (`drive`), an event. Section 6 of the spec already names most of
   what shooters and racers need. Add a name only when nothing there fits.
2. **The body.** The game's side says it has the thing (in the manifest),
   reports what the brain needs to know about it (entities, objectives,
   events), and makes it happen when the brain asks.
3. **The brain.** Perception learns about it, `Decide` weighs it, a skill
   carries it out, the motor step turns it into held actions or commands.
4. **The recording and viewer.** What the bot believed and chose gets
   written, or nobody can tune it afterwards.

The brain never learns a game's name for anything. If MAG calls it a
"bunker" and another game calls it a "terminal", both are an `interact`
objective with a duration.

**What is built and what is only named.** Today the brain drives one
control mode (`foot_shooter`), three actions (`fire`, `sprint`, `reload`)
and one kind of goal (`capture_zone`). Everything else in section 6 of
the spec is a reserved name with a field on the wire and no code behind it.

| Thing | On the wire | In the brain | In the MAG body |
|---|---|---|---|
| `fire`, `sprint`, `reload` | Yes | Yes | Yes |
| `interact` (held action) | Yes | Yes (`ShooterModule.Objectives.cs`) | Yes, at Sabotage's objectives (`BotGame.Interact`) |
| `jump`, `crouch`, `prone`, `aim`, `melee`, `swap_weapon` | Yes (any action name) | Yes (`ShooterModule.Skills.cs`, `MindSystem.Gestures.cs`: ADS beyond hip range, crouch/prone when braced or camping, jump-peeks and stuck jumps, knife at point blank, sidearm when dry under pressure) | Yes since 2026-12-10 (`BotStance.cs`): MAG's crouch 2.7/2.2 m/s and prone 1.0 m/s, turn rates and jump 3.5 m/s with no shot for 0.9 s after [data, character.zpr]; the gun's crouch/prone cone, and aimed vs hip [data, weapons.lua]; posture sent in the state's top bits and a jump or fall as Jumpfall, as people's consoles do [log]; knife = slot 2, 100 damage within 2 m [reach guess], no swing animation sent [unknown]; aiming is not replicated by the game. BotAgent's GCI adapter: not yet (research) |
| Gear: "use item" (`CommandRecord`: item, target, point) | Yes | Self heal, heal and revive a teammate (goal Assist), repair (goal Repair, held `use_item`), throws (frag, smoke, flash, gas), mines; dodging, smoke and flash in perception (`World.Gear*.cs`, 2026-11-22). Since 2026-12-10 also passive gear (`reveal`, `jam`: `ShooterModule.Gear.Passive.cs`) and anti-vehicle mines on routes the side has seen enemy vehicles use | Heal, revive, repair through the person's paths; throws only with `ReplicateProjectiles` (E0b); mines placed (`BotPlaceMine`); passive gear in the heavy kit by armory level (`BotGear.HeavyWithSensor`) |
| Resupply points (2026-12-10) | Yes (no new field: a `pickup` entity whose `held_item` has the effect `resupply`, its `area_m` the refill reach) | Yes (`ShooterModule.Supply.cs`, goal `Resupply`): the pull grows as the reserve falls, veterans top up at half, rookies near dry; out of rounds with no sidearm, an enemy in sight no longer holds it (2026-12-15) | Yes (`BotSupply.cs`): the levels' supply points from `Data/mag-supply-points.json`, 10% of a full reserve a second within its reach [data]; anyone may use them, from any side of its ring of crates (2026-12-10) |
| `throw`, abilities (aimed at a point or a player) | Yes (`CommandRecord`) | No: never filled | No |
| `hold_zone` | Yes | Yes | Not sent |
| `score_race` (2026-12-23) | Yes: optional `target`, `time_left_s` (ATTACH-PROTOCOL 6.3) | Yes (`ShooterModule.Race.cs`), when it comes as an objective; only named in the manifest it changes nothing | Named only (Suppression), so not played as a race. BotAgent's bridge sends it for GCI (`game.json` bridge `race`) |
| `carry` on foot (2026-12-23) | Yes: optional `by_hand`, `for_team`; `parent` of the thing is its carrier | Yes (`ShooterModule.HandCarry.cs`, goal `Carry`) | No body sends it yet; the sandbox does (`--mode carry`) |
| `interact` objective | Yes | Yes: roles, choice, working it (ATTACH-PROTOCOL.md 14.8) | Sent for Sabotage, Interdiction, and since 2026-12-02 Domination (chains from the level's scripts), Acquisition (transport hacks) and Escalation (three teams) (`BotObjectives.cs`) |
| `carry` (2026-12-02) | Yes (no new fields: `attached_entity` the vehicle, the objective's position the destination; ATTACH-PROTOCOL 6.3) | Yes: a carry is a site nobody works by hand; its vehicle is driven in only while the side can bring it (`VehicleRacingModule.Driving.cs` `Deliverable`) | Yes: Acquisition's arrivals, the transport as attached entity (`BotObjectives.Chains`); the server's own arrival check counts a bot's drive |
| `eliminate`, `protect`, `survive` | Names only (6.3) | No | No |
| Special moves: double jumps, hooks, gliders, dashes (2026-12-23) | Yes (`controls[].moves`, `carries` event; ATTACH-PROTOCOL 9.2.1) | Yes (`NavigationSystem.Moves.cs`, tuning `moves`): takes one when it saves enough walking, by persona | No body declares any yet. Sandbox: `--moves <file>` on a map built with the same file |
| `checkpoints` (2026-12-23) | Yes (`points`, `laps`, `locked`, `checkpoint` event) | Yes, in `drive` (`VehicleRacingModule.Racing.cs`, `RacingLine.cs`, tuning `racing`): racing line, braking, passing, mistakes and pace by driver. On foot: no | No. Sandbox: `--course <file>` |
| Driving for its own sake, driver's gun, boost, handbrake (2026-12-23) | Yes (`drive` actions, `lateral_ms2`, `drift_s`) | Yes (`VehicleRacingModule.DriveReasons.cs`, `VehicleRacingModule.WheelGun.cs`, `VehicleRacingModule.Handling.cs`, tuning `driving`) | No |
| Boats (2026-12-23) | Yes (class `water`) | Yes: the same driving, routed over the map's water only | No |
| `fly`: helicopters and planes (2026-12-23) | Yes (`fly` mode, `vehicles[].fly`) | Yes (`FlightModule.Flying.cs`, `AirMap.cs`, tuning `flying`): take off, cruise, attack runs, break off, land by the objective | No |
| `turret`, `ride` control modes, vehicles, seats (2026-11-29) | Yes (manifest `vehicles`; `AgentRecord.ControlMode`, heat in cooldown byte 0; `EntityRecord.Parent`, `.Seat`, `InSeat`; the seat command, item id 255; `seat_change`, `control_mode` events) | Yes (`VehicleRacingModule.Guns.cs`): who gets on a gun (`GunLove`, defenders by their objective, riding with a person who drives), the gun's own look curve and arc, heat by discipline, getting off (quiet, losing, flanked, a ride going nowhere) | Yes (`BotTurret.cs`, `BotGame.Seated`/`DoSeats`): mount and dismount by the person's rules, the turret's aim and rounds sent as a gunner's client reports them [guess at their meaning], the turret weapon's spread and damage, heat; built and unit-tested, not played |
| `drive` control mode (2026-11-30) | Yes (axis 0 wheel, axis 1 pedals; manifest `vehicles[].drive` handling) | Yes (`VehicleRacingModule.Driving.cs`): who takes the wheel (`DriveLove`; a rider in a vehicle nobody drives, or a bot on foot near one), where to (the team's objective, vehicles spread over them), parking short of it out of its sight, pure-pursuit steering on a hull-fit route (`NavMap.VehicleRoute`), following, overtaking and giving way, backing off when stuck; out or onto the gun once parked | Yes (`BotDrive.cs`, `BotGame.Drive.cs`): the server moves a bot-driven vehicle on the mesh (`GroundVehicle`, shared with the sandbox), sends position, rotation and throttle as a driver's client does, run-overs through the person's rule; respawns prefer an APC driven forward. Built and unit-tested, not played |
| Vehicles and structures fought over (2026-12-01) | No new fields: item `targets` (`vehicle`) on launchers and gun weapons; a `tool: "repair"` structure's owner while a charge runs on it (ATTACH-PROTOCOL 6.3) | Yes (`ShooterModule.Armour.cs`): launchers at the other side's vehicles in sight, carriers hunt one their side has seen (`HuntReason.Vehicle`), guns laid on vehicles when no person within 70 m, repair kits on their side's damaged vehicles (goal Repair), charges set by a few saboteurs and pulled by the owners (goal `Charge`), leaders' strikes on the other side's structure | Yes (`MagGameComponent.Armour.cs`, `BotGame.Repair`/`Interact`, `BotObjectives`, `BotTurret`): vehicle repair for people and bots, a strike destroys the other side's battery [guess], battery down = that side's strikes off, interact at a battery arms or pulls a charge; built and unit-tested, not played |
| Loadout choice at each spawn | Yes (`CHOICE` kind `loadout`, `CHOICE_REPLY`) | Yes: kept by habit, else weighted by gun class and gear habits (`ShooterModule.Gear.cs`) | Yes: the soldier's own five saved loadouts, labelled by what they carry (`BotGearRunner.cs`); since 2026-12-11 built by the brain (next row) |
| Custom loadouts, shopping, unlocks, looks (2026-12-11) | Yes (manifest `progression`, `LOADOUT_STATE` 16 / `LOADOUT_UPDATE` 17; ATTACH-PROTOCOL 5.4) | Yes (`Loadouts/`: `LoadoutMind` → `PurchasePlanner` (savings, prerequisite chains, purchase groups, upgrades), `LoadoutPlanner` (slot + budget search with trade-offs, required children, stickiness), `ProfileCosmeticPlanner` (permanent face/voice, earned flexing by `Persona.Aesthetic`), `LoadoutValidator`; tuning `loadouts`) | Yes: `BotLoadoutCatalog.cs` (armory, skills, attachments, armour ↔ uniform ↔ apparel, budget 34 / 3400), `MagLoadoutValidator.cs` (22 slots), `BotSoldierRules.cs` + `BotCharacterStore.cs` (bots' soldiers saved in `<DataDir>/mag-bot-characters.json`, after-match XP, CP, career, ribbons, medals) |
| Suppressed shots (2026-12-11) | Yes (`shot` event Value: share of a plain shot's reach, 0 = full) | Yes: heard only that far, no far hearing, no minimap (`PerceptionSystem.Looking.cs` `OnShot`) | Yes: a suppressor in the gun's muzzle slot, 0.35 [guess] × the skill (`BotGear.Loudness`), for bots' and people's shots |
| Leaders: chain of command, orders, reveals, strikes | Yes (`SEAT_TAKE` leadership, `leader_ability` kit entries, events `unit`, `order`, `strike`; 2026-11-29) | Yes: orders by reading the fight, heeded by Obedience, reveals, strikes on known clusters (`ShooterModule.Leaders.cs`) | Yes: appointment, squad leader / mark / platoon FRAGO in the squad object, people's 0x217 read, strikes (`MagGameComponent.Leaders.cs`); the HUD side is unverified live |
| Spawn point (2026-12-10, upgraded 2026-12-15) | Yes (`CHOICE` kind `spawn_point`, `ChoiceOption.{position, x, y, z, kind, contested, delay_s}`) | Yes (`ShooterModule.SpawnChoice.cs`, `LifecycleTuning`): scored universally from persona, `MatchAgenda`, FRAGO/objective proximity, enemy threat heat, and party/squad proximity | Yes: offered at each death, with spatial coords, `base`/`forward`/`vehicle`/`parachute` kind, enemy-contested check, and wave delay (`BotSupply.cs`) |
| Human individuality: session, agenda, hands, tells (2026-12-11) | No new fields (`brain_seat_leave` reasons `logged_off_tired`, `rage_quit`; the `aim` action for fidgets) | Yes (`SessionState.cs`, `MindSystem.Session.cs`, `MindSystem.Agendas.cs`, `MindSystem.Tells.cs`, `HumanMotor` hand styles; ATTACH-PROTOCOL 14.10; tuning `individuality`) | Nothing new: bots leave through the existing seat leave |
| Feelings, tastes, own business (2026-12-21) | No new fields | Yes (`MindSystem.Feelings.cs`; ATTACH-PROTOCOL 14.3, CHANGING-BEHAVIOUR "Feelings, tastes and own business") |
| Match goals, plans, fighting styles, characters (2026-12-21) | No new fields | Yes (`ShooterModule.Plans.cs`, `ShooterModule.FightStyles.cs`, `Character.cs`; ATTACH-PROTOCOL 14.3, CHANGING-BEHAVIOUR "Match goals, plans and fighting styles") | Nothing new: plans use the objectives, repair sites and structures the game already sends |
| Own ways across the map, the line before an objective (2026-12-22) | No new fields | Yes (`NavigationSystem.Routes.cs`; CHANGING-BEHAVIOUR "Own ways and the first line") | A navigation mesh; `value` on the structures that matter, `squads` where areas have their own |
| Lobby & post-match lifecycle (`vote`, `ready`, `rematch`, `PHASE`) (2026-12-15) | Yes (`CHOICE`, `CHOICE_REPLY`, `PHASE` `lobby`/`live`/`scoreboard`/`post_match`, `SEAT_LEAVE` reasons `logged_off_tired`/`left_post_match`) | Yes (`MindSystem.Lifecycle.cs`, `World.cs`): suspends combat/stuck ticks outside `live`; staggered replies (`1–8 s [guess]`), repeat-map fatigue, party correlation, session-aware rematch declines | `BotGame.cs` emits `PHASE` `"scoreboard"` when `_game.Ended`; lobby voting/ready/rematch choices ready for future body wiring |
| Dynamic nav barriers & obstacles (2026-12-15) | Yes (`Manifest.Barriers`, `DynamicObstacleSpec`, `NAV_BARRIERS` 18, `AttachClient.SendNavBarriers`) | Yes (`NavOverlay` / `IDtQueryFilter` over immutable `NavMap`, `NavigationSystem.Barriers.cs`, `VehicleRacingModule.Driving.cs`, block 17): invalidates/reroutes intersecting infantry paths, flow fields and vehicle routes; objective-linked barriers get finite `Breachable` cost | Yes (`BotBarriers.cs`, `SandboxBarriers.cs`): syncs MAG gates/fortifications, bridges, and wrecked moving vehicles into `NAV_BARRIERS` |
| Other lobby choices (`team`) | Named (`CHOICE`, `CHOICE_REPLY`) | Not acted on | No: the server picks |
| Ladders, vaults, swimming, canopy steering (2026-12-16) | Yes (`EntityFlags` `climbing` 1024 / `swimming` 2048 / `parachuting` 4096; actions `vault`, `climb`; move `climb_ms`, `swim_ms`, `parachute_glide_ms`, `parachute_descent_ms`; navmesh areas 7 ladder, 8 vault, 9 swim; ATTACH-PROTOCOL 9.2) | Yes (`NavigationSystem.Traversal.cs`, tuning `traversal`): landing zones by safety and role, ladder queue/climb/bail-out, vault press with cautious holds, no gun in the water and shore escapes; per-world route costs and gates | Canopy only: `parachuting` for people and bots, glide 7.5 / descent 6.5 m/s in the manifest [measured 2026-12-15], `BotMotor.Descend` on the body kit's `StepParachute`. Ladders and ledges: not wired yet. Sandbox: all four with `--traversal` |
| Soft concealment & foliage occlusion (2026-12-16) | No wire change (`.bbmap` v5 `ConcealmentMap` + `--concealment` JSON sidecar; `.bbrec` block `22`; ATTACH-PROTOCOL 9.3) | Yes (`ConcealmentMap`, `PerceptionSystem.Looking.cs`, `ShooterModule.Skills.cs`, `ShooterModule.Camping.cs`, `ShooterModule.Suppression.cs`, tuning `concealment`): Beer-Lambert attenuation, posture-aware grass, muzzle/sprint/close/order breakthroughs, loose bush suppression, tactical edge bonus, hard-cover bailout | Not wired yet (MAG vegetation research pending extracted `.clv` inspection). Sandbox: `--foliage-arena` |
| Upper floors | Yes since M11: the navigation mesh (map package version 3+) | Yes (`GridMap` height questions answer from the mesh) | Yes |

## 2. A new held action (crouch, jump, aim, melee)

The smallest kind of addition. Crouch as the example.

**Body.**
- Add the name to the control mode's `Actions` list in the manifest. Its
  position in the list is its bit in `ActRecord.Held`. Append, never
  reorder: the brain reads the list, but your own body's constants depend
  on the order (MAG: `BitFire`, `BitSprint`, `BitReload` in `BotGame.cs`).
- Apply it each tick where the body moves the bot (MAG: `Step`, `Walk`),
  and tell the clients (MAG: the character's state field in `Replicate`).
- Report it back: set the matching `EntityFlags` bit (`Crouched`) on the
  bot's entity, and on people's entities too, so bots can see people
  crouch.
- If it changes speed or height, put the number in the manifest
  (`MoveSpec.CrouchMS` exists) and use the lower height in the body's own
  hit test.

**Brain** (`BotBrain.Core`).
- `World.cs`: next to `_bitFire`, add `_bitCrouch = BitOf(mode, "crouch")`.
  A game that does not list the action gives 0, and the bot simply never
  does it. That is how one brain serves games with different actions.
- `Agent.cs`: add `Crouch` to `Intent`.
- `ShooterModule.Skills.cs`: set `a.Intent.Crouch` in the skill where it belongs
  (in `Hold` while standing guard, in `Engage` behind low cover), by a
  persona habit, not always. Then OR `_bitCrouch` into `held` in
  `RunMotor`.
- If it should affect what bots see (a crouched enemy behind a wall),
  `Perceive` in `PerceptionSystem.Looking.cs` uses chest and head heights: lower
  them when the entity's `Crouched` flag is set.
- `Persona.cs`: add the habit if people differ in it.

**Viewer.** Held actions show as chips automatically, from the manifest's
list. Nothing to do.

**Test.** Add the action to the sandbox (`Simulation.BuildManifest`,
`ApplyAct`, movement) so the sandbox exercises it, and a case in
`BotBrain.Tests/BrainTests.cs`.

## 3. An action aimed at something (grenades, abilities)

These are not held buttons. The spec sends them as a command beside the
held set: `CommandRecord` (slot, command id, target entity, a point). The
record exists and `ActFrame` carries a list of them, but the brain never
adds one and no body reads them.

- **Body:** declare the item in the manifest's `Items` (class `thrown`,
  blast radius, projectile speed). Read `act.Commands` where it reads
  `act.Records`, and perform the throw: for a server-side body that means
  simulating the projectile and its blast itself. Report the projectile as
  an entity (`EntityKind.Projectile`) and the blast as an `Explosion`
  event, so bots can run from them.
- **Brain:** a place in `Engage` that decides to throw (enemy remembered
  behind cover, in range, not too close), fills a `CommandRecord` on the
  `ActFrame` in `RunMotor`, and a cooldown. Reacting to an incoming grenade
  is a new case in `OnEvents`.

## 4. A new kind of objective

`interact` was the first one built after `hold_zone` (2026-11-17), and it
is the pattern to follow. What it means on the wire is in
ATTACH-PROTOCOL.md section 6.3; how the brain plays it is 14.8.

**Body.**
- List the kind in the manifest's `GoalKinds`, and any action it
  needs in the control mode's `Actions` (here `interact`).
- Send `OBJECTIVES` when the match goes live: one entry per live
  goal with its `kind`, position, radius, `owner_team`, `progress`,
  `requires` and `locked`. The brain is told the order ("take A and B, then C" is C
  requiring A and B); it never learns the mode's name.
- Send an `Objective` event whenever one changes hands or progresses.
  MAG's body polls each objective's state every tick and sends one when the
  owner changes, the progress moves by a twentieth, or it settles
  (`BotObjectives.Poll`).
- Make the action work for a bot: when a bot holds the action within
  reach, run the same path the game runs for a person. MAG:
  `MagGameComponent.BotWork` starts a step under the same checks as a
  person's `NetMessageObjectiveMessage` (`WhyNotActivate`, `WhyNotDeactivate`),
  and `BotLetGo` releases it as a person's release does. The body calls
  them outside its own lock, because a step's change can set off a blast
  whose damage comes back into the body.

**Brain** (where `interact` went, for the next kind):
- `BotBrain.Protocol/Goals.cs`: a class for the kind, and its line in the
  converter. `BotBrain.Core/ManifestIntake.cs` (`ObjectiveInfo`): what the
  brain keeps of it, and `Plays`, which is what `WELCOME` accepts.
- `ShooterModule.Decision.cs` `SetObjectives` hands the message to each
  primitive's reader (`SetSites` for `interact`); `OnObjective` passes
  events on (`OnSiteEvent`).
- `Agent.cs`: the goal (`Goal.Objective`) and the agent's state for it
  (role, objective, post, working).
- `Decide`: score it against chasing, hunting and camping (`SitePull`),
  and pick it.
- A skill (`PlaySite`), added to `RunSkill`; the held action added to
  `RunMotor`.
- `World.Recording.cs`: `DestinationOf`, and a block for what is new to
  decide (block 8, role and objective).
- Stats: a line in `BrainStats.Report`.

**Viewer** (`viewer/index.html`): the goal's name in `GOAL` and
`GOAL_TEXT`, and whatever the new block shows (the role in the player
panel; objectives drawn in their owner's colour from the objective events).

**Sandbox**: `InteractObjectives.cs` plays a file of objectives
(`--objectives`) by simple rules, so the brain can be tried without the
game. Any new kind wants the same. Since 2026-11-22 the file can
also hold `forward_spawns`: points that open with an objective (Sabotage's
attacker drop zones open with C, as MAG's `ObjectiveControl` script opens
them once A and B are held), taken by `forward_share` of a team's
respawns (0.75, the MAG body's `ForwardShare` [guess]) and parachuted into
straight down at 5.5 m/s (the MAG body's `ParachuteSpeed` [guess]). The
summary's `final` line says when C opened and how long attackers spent
within 10 m of it.

**MAG, the other modes.** Only Sabotage is described to the brain.
Acquisition (vehicles to steal), Domination (a chain of objectives with
bunkers, AA and repairs) and Escalation (three teams, neutral objectives
that belong to whoever takes them) each need their own look at the
server's objective table before `BotObjectives` sends them. And most of
MAG's objectives are indoors or on upper floors that the one-layer map
did not have (14.8); the navigation mesh (since 2026-11-17) adds them.

## 5. Vehicles and mounted guns

The largest addition, because it is a second way of controlling a
character, not one more button. A vehicle seat changes the agent's control
mode (`drive`, `turret`); each mode has its own axes, its own skills and
its own model of the hands.

**Protocol: already has room.** `AgentRecord.ControlMode` says which mode
an agent is in this tick. A vehicle is an entity of kind `Vehicle`. A
rider's entity names it in `Parent` with a `Seat` number. `SeatChange` and
`ControlMode` events exist. `enter_exit` is a named action.

**What is built (2026-11-29 guns, 2026-11-30 driving).** The brain picks
its skills and look curve per agent by `AgentRecord.ControlMode`
(`VehicleRacingModule.Guns.cs`); `turret` and `ride` came first, `drive` last.

`drive` (`VehicleRacingModule.Driving.cs`):
- **The wheel.** Axis 0 steers (+ right), axis 1 is the pedals (+ throttle,
  − brake then reverse). The hands reach toward the wanted wheel and pedal
  at the persona's speed, with a little tremor on the wheel; the motor
  sends them as the move axes (`RunMotor`).
- **Who drives.** A vehicle of its side that moves, with nobody at the
  wheel, further than 110 m [guess] from every objective its team must
  take: a rider in it climbs over (one roll per seat, `DriveLove`), or a
  bot on foot within 25 m walks to it (`ConsiderGun`, the same walk as to a
  gun). A claim on the wheel holds others off for 4 s.
- **Where to.** The objectives the team must take or stop; only with none
  of those, the ones it holds under threat. A team's vehicles spread over
  them (a savvy driver more). The parking spot is on the way people walk
  there, 30–75 m short (careful drivers further), out of the objective's
  sight where possible, with room for the hull. Won on the way: on to the
  next. Then out to fight, or onto the gun.
- **The route.** `NavMap.VehicleRoute`: the walkers' mesh with drop links
  off and openings narrower than the hull made expensive (150 m), points
  every 2 m moved off walls. Pure pursuit on it, slowing for bends and the
  stop, whiskers that nudge away from a hull edge running into something,
  following a vehicle ahead, going round a standing one, giving way to one
  crossing; stuck or stalled: back off and route again; in the end, give up.
  Where a nose got stuck, the floor costs every later route of that width
  as much as a narrow opening (`NavMap.MarkVehicleStuck`).
- **Off the tick.** A route search on a big level takes tens to hundreds of
  milliseconds (Valor), so plans are worked out on a worker thread from a
  snapshot and taken up 1.5 s after asking (waited for only if not done),
  which keeps a sandbox match the same each run.

**Body.** A real-client body gets vehicle physics from the game. A
server-side body moves the vehicle itself: `BotBrain.Maps/GroundVehicle.cs`
is a kinematic vehicle on the mesh (speed, turning radius, top yaw rate,
sliding along walls, stopping when its leading end meets the level's own
geometry at bumper height or another hull; resting on, and tilting with, the
collision ground, not the mesh's floor)
that the sandbox and the MAG body both use, so what the sandbox shows is
what the server does. The MAG body sends the vehicle's position, rotation
and throttle as a driver's client does (`BotGame.Drive.cs`).

**Not done.** Bots stepping out of a vehicle's way and treating vehicles as
targets (V3); helicopters; a road graph. The mesh is the road: narrow
openings are only discouraged, so a driver can still try one and back out.

## 6. Other things that are map work, not behaviour

- **Upper floors, stairs with rooms above, bridges:** the map package
  stores one ground height per cell. Bots cannot go under something they
  can also walk on top of. This needs a layered map or a navigation mesh
  in `BotBrain.Maps`.
- **Ladders, vaults, climbing:** link types reserved in the spec; the map
  builder makes `walk` and one-way `drop` links only.
- **Cover:** the builder makes no cover points. `Hold` picks random spots
  in a zone and `Engage` sidesteps in the open.
- **The level's real boundary:** for MAG the builder cuts at a radius
  around the spawns, because the boundary is not decoded.

### 6.1 A new kind of game

Another way of playing altogether (lanes and towers, a side-scrolling course) is a module: a class that implements `IGenreModule`
(`BotBrain.Core/Architecture/IGenreModule.cs`). Nothing else in the brain has to change; the `ToyModule` in
`BotBrain.Tests/GenreModuleIsolationTests.cs` is a whole one in 50 lines, with a control mode, a goal and a button the brain has never heard of.

| It says | With |
|---|---|
| whether a game is of its kind | `Matches`, from the manifest, before any goal has arrived |
| which control modes are its to play | `OwnsControlMode` |
| which goal kinds it plays, so the body is not told nobody does | `PlaysGoal` |
| what it keeps for each player | `CreateAgentState`, read back with `ctx.StateOf(a, this)` |
| what a player could do now | `Propose`: goal ids of its own, scores 0 to 1, a priority tier |
| how that is done with the sticks | `Execute`, for the proposal that won |
| what its side wants done, if anything (optional) | `UpdateTeamPlan`: one `TeamObjectiveSlot` for each thing, once a second |
| who suits which of those (optional) | `FitTeamSlots`: a weight (0: not for it), how far, what for |
| where a player is already, and what a leader ordered it (optional) | `TeamGoalOf`, `TeamOrderOf` |
| that whole squads are sent, not players (optional) | `TeamsBySquad` |

- **Several at once.** Every active module proposes for every player. The one that owns the player's control mode wins unless another's
  proposal has `OverrideControlMode`; then the higher tier goes first, then the score, with a little in hand for what is under way (`Arbiter`).
- **What its side asks of a player** comes back as `mind.TeamAssignment` (null: nothing, or it goes its own way). Give it weight in `Propose`; the planner moves nobody by itself.
- **The player's character** comes in as `MindFrame` (what it wants) and `PlayerHands` (how well it does it). Use them, or every bot of the new kind plays alike.
- **Hand it over** in `BrainOptions.Modules`, and nowhere else: the server answers HELLO from that list (`BrainOptions.ModulesFor`) and the
  match is played from it, so a body whose modes and goals only this module plays is let in, and told so in `WELCOME`.
- **Whole examples:** `Modules/Moba/`, `Modules/Platformer/` and `Modules/Race/`, with an arena each in `BotBrain.Sandbox` that has the game's rules.
- **What the game counts** (mana, gold, stunned, cooldowns) is on `ctx`: `ResourceOf`, `ResourceShare`, `Has`, `StatusLeft`, `CooldownLeft`. A number the game never told is NaN.
- **`EveryTick`** for a kind of game where a leap is missed at a lower rate; **`Says`** for a few words on what a player is doing, for the recording and the viewer.
- **Finding the way:** `ctx.Ground`, the walking map; or, for a game that tells of its course (`space.course`), `ctx.Course`, or of its track (`space.track`), `ctx.Track` with the quick way round for each kind of car (`Track.For`); then no map package is needed.
- **Not free yet:** a `perception_mode` the protocol does not have is seen as through a player's own eyes (`WELCOME` lists it), and of a goal kind the protocol does not have, only its id and kind arrive.

## 7. Checklist for any addition

- [ ] The name is in the spec's vocabulary (section 6), added if new.
- [ ] The body lists it in the manifest, reports it, and applies it.
- [ ] A game that does not list it still works: the brain's bit or
      objective list comes out empty and the bot never tries.
- [ ] `WELCOME` accepts it (`BrainServer.Open`).
- [ ] The decision is scored in `Decide`, with the current goal favoured.
- [ ] The behaviour varies by persona where people vary.
- [ ] It is written to the recording and drawn in the viewer.
- [ ] The sandbox does it, and a test covers it.
- [ ] The table in section 1 of this file and section 14.3 of the spec are
      updated.
