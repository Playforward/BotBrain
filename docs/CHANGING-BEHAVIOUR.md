# Changing how bots behave

This is the working guide for tuning. It says where each kind of behaviour
lives in the code, what the numbers are today, and how to try a change
safely. The other guides: [adding things bots can do](ADDING-CAPABILITIES.md)
and [adding a game](ADDING-A-GAME.md).

**One thing to know first.** A number here is one of four things. *Derived*:
a share of the map, the guns, the match or the people, on a ruler
(section 2.10), so it fits any game. *Persona*: people differ. *Setting*: a
game's taste, in the tuning file (section 2.7), no rebuild. *Fixed*: maths,
bodies, search budgets, with a name and a reason. A new distance in metres is
almost always the first kind; a test (`FixedDistanceTests`) fails when a file
of the brain gains a fixed one.

## 1. The loop

1. **Record** a match (`--record` in the sandbox or on `BotBrain.Host`).
2. **Look** at it in `viewer/index.html`. Select a bot and compare it with
   a person: the turn-rate chart, the speed chart, the turn histogram.
3. **Find** the behaviour in the table in section 2 and change it.
4. **Check** in the sandbox on the real level, with a recording:

   ```sh
   dotnet test BotBrain.slnx -c Release
   dotnet run --project BotBrain.Sandbox -c Release -- --agents 31 --humans 1 --seconds 180 \
       --map-file maps/<level>-<hash>.bbmap --record recordings
   ```

   Pass `--tuning <path>` to load an external `TuningProfile` JSON (with optional `titles.<title>` overrides) without rebuilding; `MatchRecorder` writes its `tuning_hash` into the recording header. The sandbox prints kills, hit rate, share of time standing still, stuck
   recoveries and time per goal. Those four catch most regressions. Use the
   same `--seed` before and after to compare like with like.
5. **Deploy** (section 4) and play.
6. **Audit the crowd** before and after, on recordings of the same kind:
   `python3 tools/audit-population.py <recordings> --json before.json`,
   then `--compare before.json` on the new ones (`--ci-exit` exits 1 on a
   FAIL). It flags uncanny outliers, clone clusters (mode collapse), niches
   that empty out, and metrics that left their human band. The generic
   bands are in `tools/baselines/human-bands-2010.json`; a game's own
   measured band file goes in through `--baselines`, and
   `python3 tools/test-audit-population.py` runs its tests. Tune toward
   the **bands and the spread**, never toward one player's numbers: the
   people column is informational below 3 people, and bots are never
   fitted to a single person. "Same situation, who does what" in the
   report tells whether bots differ in what they *choose*: compare its
   lifts before and after a change that is meant to make them differ.

The sandbox's bots only ever fight other bots. It tells you whether a
change broke something and what it did to the numbers. Only a recording of
a real match tells you whether it looks human.

## 2. Where each behaviour lives

All paths are under `BotBrain.Core/`. Nothing in this folder may know which
game it is playing.

**Architecture map (since V2-B, 2026-12-24).** `World` only runs the tick: it takes in the frame, lets each part do its share, asks
every kind of game what each player could do, and sends the hands' movements. The rest is in folders:

| Folder | What is there |
|---|---|
| `Architecture/` | What the parts share: `WorldContext` (the facts of the match, and the measures behaviour is scaled by), `BrainPart` (how a part reaches the others), and the contracts `IGenreModule`, `MindFrame`, `PlayerHands`, `IPlayerMind` |
| `Subsystems/` | What any game needs: `EntityStore`, `PerceptionSystem` (seeing, awareness), `NavigationSystem` (routes, moves, barriers, play areas), `CalloutSystem`, `HumanMotor` (thumbs and triggers), `MatchRecorder` |
| `Mind/` | Who a player is and what it wants: `Persona`, `Character`, `MindSystem` (moods, feelings, parties, relations, agendas, sessions, gestures), `SocialSystem`, `RosterStore`, `PopulationDirector` |
| `Modules/` | The kinds of game: `Shooter/`, `Racing/` (all vehicles and mounted guns), `Flight/`, `Moba/` (lanes, towers, abilities), `Platformer/` (courses from the side), `Race/` (a track that is all the ground there is: the line, passing, nitro, heat, mishaps) |

Files keep their old last names: what was `World.Roaming.cs` is `Modules/Shooter/ShooterModule.Roaming.cs`, with the pieces other parts
need in `Subsystems/NavigationSystem.Roaming.cs` and `Architecture/WorldContext.Roaming.cs`.

**The wall.** Code in `Modules/` never names a type from `Mind/` and never reads `a.P`, `a.Char` or `a.Felt`. It reads `a.Mind` (a
`MindFrame`) and `a.Hands` (a `PlayerHands`), and tells the mind what happened through `IPlayerMind` (`Mind.…`). If a trait is missing
there, add it to `MindFrame`, not a way round it. `GenreModuleIsolationTests` fails otherwise. A new kind of game:
ADDING-CAPABILITIES.md section 6.1.

Also at the root: `AgentComponents.cs` (an agent's state, in groups), `Arbitrators.cs` (gaze, movement) and `TuningProfile.cs` (the JSON
overrides, `Archetypes` included).

**Individuality, four layers (2026-12-11; ATTACH-PROTOCOL.md 14.10).** How a
bot feels tonight is `SessionState.cs` (the night per account, its drift
after each match, `SessionDirector` on `BrainServer`) and `MindSystem.Session.cs`
(seating, the effects, distracted pauses and scoreboard looks, tired
log-offs). What it wants this match is `AgendaSystem.cs` and `MindSystem.Agendas.cs` (the draw
and its weights on Decide's options, grudges, the late-match collapse,
leader cadence, order heeding). Its hands are `Persona.AimHandOf` and the
hand styles in `HumanMotor`; its map knowledge `MindSystem.Session.cs`
`FamiliarityOf`. The split-second tells (startle, rubbernecking, fidgets,
the panic spray, crowd-following, orienting beats, friend tag-alongs) are
`MindSystem.Tells.cs`, run from `ShooterModule.Execute.cs` inside its arbitration
(`RunIndividuality`) and after it (`IndividualityButtons`). Their effects on
existing behaviour are folded into the mood multipliers (`MindSystem.Moods.cs`)
and `ApplyIndividualityBias`, so a Steady, play-to-win, measured-hands bot
plays exactly as before. Every number is in the tuning's `individuality`
section; `individuality.enabled: false` turns it all off (the fixtures that
pin an older mechanism do: `Fixtures.WithoutIndividuality()` in the tests).
Sandbox baseline (seed 1, the deathmatch level, 31+1, 180 s), layers off → on: kills
83 → 80, hit 34.0% → 34.5%, still 14% → 17%, stuck recoveries 41 → 28 (off
reproduces the old baseline exactly; seeds 1–3 in ATTACH-PROTOCOL.md 14.10).

### 2.1 Who a bot is: `Persona.cs`, `Persona.Generate`

**Since V2-C (2026-12-24) a player's character is twelve traits** (`PlayerProfile.cs`,
`Persona.Profile`): `Skill`, and from 0 to 1 `Aggression`, `Closeness`, `Patience`,
`Discipline`, `Teamplay`, `Nerve`, `Spite`, `Curiosity`, `Footwork`,
`Stubbornness` and `Volatility`. Each is drawn more often near an end than in the
middle, then leaned by the archetype (`LeansOf`). The archetype also sets
bounds, so nobody is a contradiction: a camper is not aggressive or close, a
rusher is both, a medic plays for the others.

- **To change what kind of people there are**, change `LeansOf` or the bounds in `PlayerProfile.Draw`.
- **Everything else about character follows from the twelve.** The older traits
  (`Boldness`, `Obedience`, `Grudge`, the ten of `Character`...) are still there
  and still what most code reads. Do not draw a new trait: derive it. What
  each one comes to is in `Persona.Generate` and `PlayerProfile.Character`.
- **Eyes and hands** (reaction, aim, view, speed) are not character: they go
  by skill and the seed, and are the same with the profile on or off.
- **How it thinks** (`FocusStyle`, `DuelMentality`, `PushTempo`,
  `PressureResponse`, `ResourceHabit`, `HudAttentionDelayS`) is worked out and
  shown on `MindFrame`. Nothing acts on it yet.
- **Off:** `individuality.unified_profile: false` draws every trait by itself
  and one goal of fourteen, exactly as before.

**When a test wants one kind of player**, search a seed with `Persona.Generate` and say what you
need. A test that passes on one seating and not the next says nothing: try it on ten.

The older way, which still gives the archetype, the skill and the hands:

Each bot gets a persona from a seed. Drawn first is one of ten
**`PlayArchetype` corners**, then `Skill` and the five temperaments
(`Boldness`, `Patience`, `Discipline`, `Curiosity`, `Composure`) are drawn tightly
around that archetype's centre (`StyleSpread = 0.40`, `SkillSpread = 0.85` clamped ±2.6;
except `wildcard`, which draws wider around 0). Shares can be overridden via
`TuningProfile.Archetypes` (`Persona.Generate(seed, tuning)`). The archetype's
lowercase name is on `Persona.Style` and enum on `Persona.Archetype`:

| Archetype (`Style`) | Share | Boldness | Patience | Discipline | Curiosity | Composure | Skill | Fights at |
|---|---|---|---|---|---|---|---|---|
| `rusher` | 12% | +1.55 | −1.35 | −0.65 | +0.45 | −0.65 | +0.05 | 5–14 m |
| `duelist` | 8% | +0.85 | −0.25 | +0.65 | +0.25 | +0.85 | +1.15 | 10–26 m |
| `camper` | 12% | −1.20 | +1.60 | +0.35 | −1.10 | +0.80 | +0.15 | 26–52 m |
| `flanker` | 10% | +0.35 | +0.15 | −0.45 | +1.70 | +0.20 | +0.25 | 10–22 m |
| `medic` | 10% | −0.35 | +0.55 | +1.05 | −0.25 | +0.70 | −0.05 | 12–28 m |
| `breacher` | 14% | +0.55 | −0.30 | +1.35 | −0.30 | +0.10 | +0.05 | 8–20 m |
| `gearhead` | 8% | −0.15 | +0.65 | +0.80 | +0.15 | +0.35 | 0.00 | 16–36 m |
| `menace` | 6% | +0.80 | −0.45 | −0.50 | +0.10 | −0.95 | −0.10 | 14–32 m |
| `casual` | 12% | −0.65 | −0.35 | −0.95 | +0.55 | −0.85 | −1.05 | 12–34 m |
| `wildcard` | 8% | 0.00 | 0.00 | 0.00 | +0.25 | 0.00 | +0.05 | 12–32 m |

**Play-Persona fields on `Persona`:**
- **Combat & movement signatures** (`DrawSignatures`): 1–2 habits weighted by archetype (`spawn_hopper`, `drop_shotter`, `jump_peeker`, `corner_suppressor`, `nade_opener`, `pistol_swapper`, `wingman_waiter`), driving real verb choices when advertised by the body.
- **Causal rookie mistakes:** low-skill bots exhibit concrete mistakes (panicked hipfire / hesitation on aim settle, over-peeking, forgetting gear or open-healing) rather than pure artificial noise.
- **2010 global gamertags & party `ClanTag`:** `Persona.Name` draws across 2010 PSN/Xbox-era gamertag patterns; `SocialGroupSystem.cs` assigns each multi-member party an optional short `ClanTag` emitted on `SeatTake.ClanTag` (`clan_tag` JSON, omitted when null; `Manifest.ProtocolVersion = 0`).
- **The reference game kit alignment:** its body maps `PlayArchetype.Camper` → marksman kit (1), `Menace`/`Gearhead` → machine-gunner kit (2), all others → rifleman (0).

| Value | Today | What it does |
|---|---|---|
| `Reaction` | 0.26 s − 0.035 × skill | Typical time to notice an enemy that comes into view. |
| `PlanInterval` | 0.12 s − 0.015 × skill | How often the aim is re-judged. Between judgements the thumb carries on. |
| `AimTimeConstant` | 0.20 s − 0.03 × skill | How hard the bot pushes to close an aiming error. Lower is snappier. |
| `AimNoise` | 0.18 − 0.05 × skill | Misjudging how far to turn, as a share of the turn. |
| `AimJitter` | 0.004 − 0.001 × skill rad | Small constant aiming error. |
| `Tremor` | 0.015 − 0.004 × skill | Thumb unsteadiness, in stick units. |
| `ThumbSpeed` | 26 + 3 × skill | How fast the thumb reaches the position it is going to. |
| `Pursuit` | 0.6 + 0.12 × skill | How much of a moving target's motion is anticipated. |
| `TriggerSlop` | 1.6 − 0.3 × skill | How far off target the crosshair may be when the bot fires. 1 is on the body. |
| `Aggression` | 0.2 to 0.9, ~60% Boldness + 40% own noise | Willingness to chase an enemy that went out of sight. |
| `Obedience` | 0.3 to 1.0, ~60% Discipline + 40% own noise | How often it goes where its squad goes. |
| `StrafeHabit` | 0.3 to 1.0, + 0.1 × skill | How often it sidesteps in a fight. |
| `BurstDiscipline` | 0 to 1, ~60% Discipline + 40% own noise | Shorter bursts at range. |
| `ScanHabit` | 0.3 to 1.0, ~60% Curiosity + 40% own noise | How much it looks around while moving or holding. |
| `MemorySeconds` | 6 to 14 s, ~60% Composure + 40% own noise | How long it remembers where an enemy was. |
| `FovHalfAngle` | 0.62 to 0.78 rad (71 to 89 degrees wide) | Half the width of what it can see. Was 0.8 to 1.0 until 2026-11-16, which play found too wide. [guess] about what a console shooter's screen shows; not measured from any game. |
| `SpotDistance` | 45 m + 7 × skill, ±7, kept within 26 to 64 m | How far away a person is still easy to pick out (see 2.2, time to notice). |
| `Camper` | about 25% of bots 0.6 to 0.95, the rest 0 to 0.1; the roll follows Patience (a little against Boldness), the level is ~60% Patience + 40% own noise | Chance, on spawning or reaching a roam point, of going to camp (2.3). |
| `PreferredRange` | 8 to 45 m overall, by style: all-rounder 12–35, slayer 8–18, overwatch 22–45, anchor 14–32, objective 12–30, wanderer 12–35 (uniform within the style's band) | The distance it tries to fight at. style-shaped, so snipers actually fight at long range. |
| `Grudge` | 0.05 to 0.7, + 0.2 × `Aggression` | Chance, after being killed, of going back for the killer once it respawns. |
| `Rush` | ~60% Boldness + 40% own noise (mean 0.43), − 0.5 × `Flank`, kept within 0 to 1 | Chance (halved) of heading straight for distant gunfire it hears. |
| `Flank` | about 30% of bots 0.5 to 0.9, the rest 0 to 0.2; the roll follows Curiosity, the levels keep their own draws | Chance that a hunt goes round the side instead of straight at the enemy. |
| `FrontLine` | 0.2 to 0.8 (mean 0.52), ~60% Boldness + 40% own noise | Where it likes to roam: 0 is its own spawn, 1 the enemy's. |
| `AimBias` | 0.007 − 0.0015 × skill rad, ±0.0012, kept within 0.003 to 0.011 | How far off (one sigma, each way) its idea of a target's middle is. Drawn for each new target, walked in while firing (2.4). An angle, so it hardly matters at 10 m and dominates at 80 m. |
| `TriggerFloor` | 0.012 − 0.002 × skill rad, ±0.002, kept within 0.006 to 0.018 | It fires once the crosshair is this close, even if the target is smaller than that (people do not wait for a perfect line-up far away). |
| `HoldFireRange` | 55 to 110 m, ~60% Patience + 40% own noise | Beyond this it does not open fire (it closes in) unless camping or shot at in the last 4 s. |
| `Rotate` | 0.3 to 0.7, ~60% Discipline + 40% own noise | Objective modes: when the objective it plays is lost (or won), the chance it goes to the team's other objective of its kind rather than the nearest one it has any business at (2.3). |
| `LaneSigma` | 0.6 to 1.1, ~60% Curiosity + 40% own noise | how widely a bot spreads its route choices between the near-best lanes — its lane *habits*. With `RouteTilt` this is the "90% predictable in destination, noisy in execution" half: the same bot keeps a few favourite ways, but not the same one every life. |
| `RouteTilt` | 0.05 to 0.95, ~60% Discipline + 40% own noise | 0 prefers the shortest route, 1 the least-turns route (real walkers: only 13–34% take the true shortest, 46% prefer fewer turns). Weighted into roam-point and hunt choice. |
| `HuntScatter` | 2 to 10 m, ~60% Curiosity + 40% own noise | per-bot jitter on a hunt's destination, so hunts do not all converge on one cell (was: top 3 cells took 43% of all hunts). |
| `CampSector` | 0.4 to 1 | how widely a camper spreads over vantage sectors (was: 6 of 12 windows used, all central). |
| `SpeedMult` | lognormal σ 0.16, clamped 0.76 to 1.02 (2026-11-18; was σ 0.13 clamped 0.8 to 1) | a per-bot pace multiplier on its travel speed. [guess at the spread — the research's 2:1 walk ratio is compressed by the body's binary walk/sprint; it was widened modestly, watching the baseline mean speed.] Since 2026-11-22: the centre of the stick's tilt, not a fixed tilt: `PaceDrift` (an Ornstein–Uhlenbeck drift, sd `PaceSigma` 0.08, time constant `PaceTau` 3 s [guess], drawn on `SimRng` — formerly `PaceRng` — advanced every tick in `ShooterModule.Execute.cs`) is added to it, clamped 0.5–1, and to the other walking sticks (blind-corner cap, zone-hold 0.7, close-post 0.55, tailgating 0.85). A sprint pushes the stick fully. |
| `PassingSide` | +1 (65%), −1 (21%), 0 (14%) | the bot's fixed preferred side when meeting a teammate head-on (people: ~70/30 right/left). |
| `RepathTau` | 0.25 to 0.8 s | how long the bot's steering lags its plan — desynchronizes co-traveling bots. |
| `HeadingNoise` | lognormal, clamped 0.005 to 0.3 | per-bot amplitude of heading perturbation while traveling (heavy-tailed across the population — one shared amplitude was a detectable signature). |
| `Wander` | lognormal (median 0.15 + 0.06 × Curiosity, σ 0.7), clamped 0.05 to 0.6, on the primary stream | per-bot lateral wander off the plan line (local zig-zag while the net route stays efficient) — heavy-tailed, so a few bots weave hard and most barely drift. A later change restored the lognormal tail the firsta re-derivation had flattened to a Gaussian. |
| `Sensitivity` | 0.6 to 1.0 | the look sensitivity the player set in the options, as a share of the game's top turn rate [guess about the range — the real the reference game population's spread is unmeasured]. The bot never turns faster than its own top, and the whip and carry happen at the top of its own range. Spread of top turn speed across bots went from 6–9% to about 15%. (2026-11-18: widened to 0.5–1.0 for a turn95 identity gain, then **reverted** — a bisect showed the low end added per-life noise to the strongest match dimension and dropped the same-bot match 12.7% → 9.4%.) |
| `ReloadHabit` | 0 to 1, ~60% Patience + 40% own noise (the spread stays wide and near uniform, so `CalmTopUp` still spans 4 to 26) | from running dry (tops up outside a fight only below about 4 rounds) to topping up compulsively (at 26). `CalmTopUp` = 4 + 22 × it [guess at the spread]. |
| `GunLove` | 0 to 1, its own stream (2026-11-29): 0.4, +0.15 overwatch or anchor, −0.05 slayer, +0.1 Holder, −0.2 Rusher, ±0.08 Patience/Boldness, + 0.2 × noise | how readily it gets on a mounted gun (`VehicleRacingModule.Guns.cs`: the chance per think, every 4–8 s, of walking to a free gun of its side worth having; the share of riders spawned into a bunker who take its gun) and how long it sits on a quiet one (20 + 40 × Camper + 25 × GunLove s) [guess throughout]. |
| `RestLength` | 0.5 to 2.5 s (mean 1.15), ~60% Patience − Boldness + 40% own noise | how long its pauses at roam points run (2.4, Travel). Bold bots rest too little, patient ones too long. |
| `RestRate` | 0.6 to 1.6 (mean 1), Patience up, Boldness down, drawn once at seating in the `Constant` pattern | 2026-11-18: how much more or less often than the average player it stops at a roam arrival *at all* — a multiplier on the roam-pause chance (2.4, Travel), not on the pauses' length. The shared pause lottery alone had made stops uniform across bots (stops/min across-bot CV fell to 0.27 when the latents landed); this puts the per-bot rate back. |
| `SpaceKeep` | 0.6 to 1.4 (mean 1.0), ~60% Discipline + 40% own noise | how much room it keeps from a co-traveler — a multiplier on the soft spacing band (2.4, Travel). The hard 1.5 m give-way rule does not scale with it. |
| `EyeLine` | −2.5° to +0.5° (radians in code) | the habitual height of the crosshair outside a fight — some carry it a little low, watching the ground ahead, some at head height. Added to every resting and travelling look (2.4, Eyes). [guess] No human reference yet. |

`Grudge`, `SpotDistance`, `AimBias`, `TriggerFloor`, the texture traits
(`StrafeHabit`, `FovHalfAngle`, `CampSector`,
`SpeedMult`, `PassingSide`, `RepathTau`, `HeadingNoise`, `EyeLine`,
`Sensitivity`) and the bimodal `Flank`/`Camper` levels come from a second
random stream (`style` in `Persona.Generate`); everything else draws from
the primary stream after the temperament. Before the latents each persona
trait drew independently, and `Grudge`, `Rush`, `FrontLine`, `SpotDistance`,
`Camper`, `AimBias`, `TriggerFloor`, `HoldFireRange` and `Rotate` came from
that second stream so adding them did not change any older trait for a
given seed — the latents re-rolled all of that on 2026-11-18 on purpose. Per-life noise (spawn dawdle and beat, first-roam
lane pick, wander, heading wobble, glances, post slices) comes from a
a third stream (`LifeRng`, now consolidated into `SimRng` alongside `PersonaRng`), so it never shifted the bot's main stream either. **Fixed 2026-11-18:** `LifeRng` was declared `readonly`, and
`Rng` is a struct, so every call drew from a fresh copy and the stream
never advanced — until that fix each bot drew the same
dawdle every life, its heading "wobble" was a fixed tilt and its wander
went one way. New simulation draws use `a.SimRng`, seating draws use `a.PersonaRng`, and stateless persona-keyed intervals use `PersonaHash`.

Bot names come from the two word lists at the top of the same file.

Bot names come from the two word lists at the top of the same file.

**Signature quirks (2026-11-18).** After every trait (the quirk
draw is the last draw on the primary stream — verified: no seed's earlier
persona value moved), a bot draws **0, 1 or 2 quirks**: none 45%, one 40%,
two 15% [guess at the spread]. Each quirk is uniform over the nine below,
never twice on one bot, so each is shared by about (0.40 + 2×0.15)/9 ≈ 7.8%
of bots — rare enough that a person can say "that's the guy who…". They are
on the persona (`Quirks`, serialized into the recording's persona JSON;
empty for most bots). The count shares and the ≤10% per-quirk share are
test bounds (the ≤10% bound runs over 4000 seeds: on a 400-seed sample a
uniform draw flirts with it).

| Quirk | What it does | Hook |
|---|---|---|
| `reload_after_kill` | Tops the magazine up after every kill, whatever was left — unless someone is visible and the fight goes on. The body ignores it at a full mag. | The post-kill beat (2.4). |
| `checks_behind` | One ≥150° look round (0.7 s) every 3–7 s [guess] of not-fighting time, on any goal that is not a fight — roam legs, holds, posts, camp approaches (repaired 2026-11-18: it used to hook the Roam goal alone, and carriers measured in the wild looked round only every 49–157 s, statistically the same as everyone else). Everyone already looks back on long quiet runs (2.4). Cadence per bot, from the persona seed. | `RunSkill`, over every non-fighting goal (2.4). |
| `wall_hugger` | While traveling, the wander leans toward the nearer wall: walkability sampled 2, 4 and 8 m out to each side on the steering-refresh cadence, the wander biased that way — it skims wall lines and building edges. | `Travel` texture. |
| `zigzag_open` | On open ground (nothing blocking 2–8 m either side) the heading sways on purpose: a sine of period 2–3.5 s and reach 9–16 m, applied as about reach/12 of the steer direction [guess at the mapping; reach raised twice on 2026-11-18 — at 4–8 m the sway sat inside the wander noise in the wild]. In corridors it walks normally. | `Travel` texture. |
| `favourite_spot` | On the first life with a roam pick of its own, that point is fixed for the match (`Agent.FavouriteRoam`, survives respawn like `CampAvoid`). On its own picks it wins outright 85% of the time, and 70% of the time even against the squad's roam point on a no-zone map (drawn per life on `SimRng`); it never overrides a zone order — a bot sent to a zone goes there. Repaired 2026-11-18: the earlier ×6 weighted pull could not beat the lane habits' spread in the wild (carriers revisited their busiest cell no more than anyone else), and the squad's roam orders swallowed what was left. | `PickRoamTarget` / `ChooseRoamPoint`. |
| `high_ground` | Camp spots, posts and roam points whose floor stands ≥3 m above their surroundings [guess at the height] get ×2.5 weight for this bot only (worked out once per map from eight floor samples around each point). | `ConsiderCamping`, `Post` (extra tries at high spots), `ChooseRoamPoint`. |
| `prefire_corners` | About to round a blind corner whose far leg the team has had a contact at in the last 90 s [guess] and ≥6 rounds in the magazine: a 0.2–0.45 s burst (2–4 rounds) fires just before the corner, at most one per ~3 s. No contact history there: nothing. | `Travel` corner block. |
| `follows_mate` | With no objective order (seekers count; a defender still defends) and no fight, ~60% [guess] of its roam picks land 8–15 m off the nearest living teammate's position — the roam point nearest such a spot, never on top of them. | `PickRoamTarget`. |
| `map_gazer` | While roaming quietly (no believed enemy fresh within 15 m), on its own schedule — first stop 30–70 s in, then about one a minute (exponential), never sooner than 15 s [guess] — it stops dead 2–4 s on the roam-pause mechanism, eyes slightly down and still, then makes one sharp 60–120° turn (a look turn; the next roam pick is biased that way). No new goal. Repaired 2026-11-18: the schedule is the bot's own (drawn per life on `SimRng`, checked on the travel cadence), not a prize inside the glance refresh and the roam-pause lottery it used to sit behind (carriers fired 0–1 stops in ~9 alive minutes). | `Travel` roam pause. |

Adding the quirks re-rolled **nothing**: the quirks are appended after every existing
draw, and `Persona.Generate(seed)`'s pre-quirk fields are unchanged (all
shared fields identical for 2000 seeds against the pre-edit file).


To make the whole population better or worse, shift how `skill` is drawn.
To change one trait for everyone, change its line. A persona is not saved
between matches: the same seat and brain seed give the same persona, and
the reference game seeds the brain from the clock.

### 2.2 What a bot knows: `PerceptionSystem.Looking.cs`

A bot is sent the truth about everyone and this file withholds most of it.

| Behaviour | Where | Today |
|---|---|---|
| How far it can see | `ViewRange` in `World.cs` | 120 m |
| How far it hears gunfire | `HearRange` in `World.cs` | 60 m |
| Close quarters, any direction (A4) | `Audible`, `CloseSense`, `LoudSense` in `PerceptionSystem.Looking.cs` | 2026-11-24: an enemy in line of sight is noticed whichever way the bot faces when it is heard or felt: within 1.5 m (touch), moving within 5 m, running (over 3 m/s) or firing within 10 m [guess, all]. Noticing it takes at most 1.5× a plain reaction (a still one within 5 m, 3×) [guess], instead of the field of view's edge term (up to about 50× for someone right behind). Before, anything behind beyond 3 m was never seen. |
| An enemy at the objective (A3) | `WorkingNear`, `WorkWatch` in `PerceptionSystem.Looking.cs` | 2026-11-24: an enemy standing within an objective's reach (give or take a step) is noticed whichever way the bot faces by any bot within 25 m of it [guess], at most 0.6× a plain reaction [guess]. The body does not say who is interacting (no wire field); standing at it is the sign. Guards now look back at the objective on 10% of their new looks (`ObjectiveGlance`, was 30%) and out along the ways in the rest. |
| Sight through smoke (gear) | `GearSight` in `ShooterModule.Gear.Throw.cs` | 2026-11-24: within 3 m (`SmokeSeeThrough` [guess]) smoke hides nobody; beyond, a cloud (the item's `area_m` round its middle, a metre up) thins the view by how much of it the line crosses, 6 m of cloud hiding completely (`SmokeOpaque` [guess]); a figure partly hidden takes up to 3× longer to notice [guess]. Before, any line passing a cloud was cut, and in a live match bots inside clouds at a console never saw an enemy 2.5 m away. A flash still blinds outright. |
| When it throws smoke (gear) | `SmokeTarget`, `SmokeThere` in `ShooterModule.Gear.Throw.cs` | 2026-11-24: only to cover a push (on its way to an objective it is sent to take, or fighting on the way; to a teammate to revive or a structure to repair; still more than 12 m from it [guess]) or an escape (below half health or pinned, with no cover), with a known enemy 10–90 m off, seen in the last 5 s [guess], who can see it. The cloud goes on the line to that enemy, at most 8 m out [guess], never onto a cloud or smoke grenade already there (whoever's) or a teammate's throw just aimed. Before: 70% of the way to the objective whenever there had been shooting there, by both sides, so a cloud sat on one level's A half the match. |
| How many enemies it keeps track of | `MaxTracks` in `World.cs` | 4 |
| What counts as seen | `Perceive` | Inside the field of view (or within 3 m), with a clear line to the chest or the head. |
| Time to notice | `Perceive`, `NoticeDifficulty`, `LoseSight` | Continuous `Awareness` accumulator (`0..1` on `Track`), updated each perception beat (`dt`) on foot and in turrets (`BestDifficulty` takes the lowest instantaneous difficulty seen during the current sighting, reset on `LoseSight`). Drawn around `Reaction`, times: 1 + (distance / `SpotDistance`)² (twice as long at `SpotDistance`, five times at double it); 1 + (angle off centre / 26°)²; 2.5 for someone standing still, 1.4 walking, 1 running; ×1.6 crouched, ×3 prone. Someone firing (the `Firing` flag, or a shot heard from them in the last second): the distance term drops to 0.3 of itself and movement counts 0.6. Close-threat reflex (2026-12-08): an enemy firing or sprinting within `CloseThreatRange` = 8 m `[guess]` in front multiplies difficulty by `CloseThreatMult` = 0.4 `[guess]`. When sight is lost while `Noticing`, `Awareness` decays smoothly rather than wiping on the first missed tick: half-life `AwarenessHalfLife` = 1.5 s `[guess]` on LOS occlusion inside FOV, `OutOfViewHalfLife` = 0.25 s `[guess]` out of FOV, freeing the slot below `AwarenessFloor` = 0.02 `[guess]`. Before 2026-11-16 distance and the edge of view added at most +50% each, and bots picked people out at 110 m. Since 2026-11-23 someone at an objective (within its reach + 1.5 m, 3.5 m up or down: `AtObjective`) stands out almost like someone firing: distance term 0.3 of itself, standing still counts as walking (1.4) [guess]; it is the one place everyone watches. |
| Noticing someone it remembers | `Perceive` | 0.6 × the normal time. |
| Forgetting | `Perceive` | After `MemorySeconds` out of sight. At once if they die. |
| Being shot | `OnDamage` | Knows the direction within about 15°, and guesses the distance to within ±40%. |
| Hearing a shot | `OnShot` | One bot in four within range reacts, with an 8 m error in where it was. Bots already fighting ignore it. |
| Being shot at (the HUD's white, yellow and red markers) | `ShooterModule.Suppression.cs` (`CheckNearMisses`, `FiredAt`, `AddSuppression`), spec 14.9 | Each shot is followed along the shooter's aim; a bot it passes within 1.5 m of (near miss, yellow) or 4 m (miss, white) [guess], with no wall first, and that it did not hit, reacts: unless it already sees the shooter or is working an objective, it looks toward the fire after a reaction time for 0.8 to 1.8 s (95% of near misses, 60% of misses) and gets an alert there (bearing within about 9° or 17°). A hit (red) does the same through `OnDamage`. Every one adds to a suppression level (CAEn: 4 a shot, less the wider the miss, times 1.5 − `Nerve`; top 10, drains 2 a second); from 4 up the chance of being pinned is the level / 10. Pinned, it runs to the nearest spot within 6.5 m out of the shooter's sight that no teammate holds or is running to (within 1.2 m, `CoverSpacing`; goal `Cover`). a spot more than 3 m off is run to facing the run (only a short step until it faces within about 60°); a step or two is taken facing the fire. Once settled (or once the spot plainly is not working: fire still arriving 1.5 s after the minimum stay) it fights from cover: 2–4 peeks, each a step back out to where it was pinned for 1.5–2.5 s (once a second longer if it sees someone), with `Engage` allowed to run there while cover is kept, then 0.8–2 s ducked; it stays down while the level is above 4; it leaves when the peeks are spent, when whoever pinned it has neither fired nor hit it for 3 s (`CoverQuietSeconds`), or after 10 s of peeking (`CoverPeekMaxSeconds`) and stays 1 to 2.5 s and until the level is down to 1 (at most 6 s; an enemy within 10 m ends it). Against a shooter it cannot see, 26 to 68% of pinned bots take cover (the timid more); against one it can, `(1 − Aggression)` × 0.25, or × 0.8 when below half health. How readily all of that happens is the bot's own (2026-11-18): a stable per-bot `CoverDrive` (drawn once at seating in the `Constant` pattern, from `Nerve` and `Boldness`) scales both the duck threshold (× 1.35 − 0.75 × `CoverDrive`) and the leave chance (× 0.45 + 1.1 × `CoverDrive`), each crossing 1.0 at 0.5 so the population mean holds — nervy timid bots duck at the first serious rattle, bold composed ones need more; a bot below half health ducks at the ordinary threshold whatever its temperament (the hurt-bot exemption: losing the duel is losing the duel). While fighting, each shot past knocks its aim belief off by up to one `AimBias`. A camper near-missed by someone it cannot see leaves its spot. **Shoot back first:** pinned by a shooter it can see, with rounds in the gun, a bot breaks for cover only if it is losing — below half health, or `Outnumbered` (two or more enemies in view for each live friendly player reported on the current tick within 15 m, itself included [guess]) — or its `Nerve` is under 0.4 (`LowNerve` [guess]); otherwise it fights on (`Stats.CoverAnswered`). Cover is still never more than 6.5 m off (`FindCover`'s rings [guess: about 6 m]). A cover spot must be hidden from every enemy it can see, not only the shooter, and a bot that reaches its spot and finds an enemy in view who can see its chest there (`Exposed`, checked every 0.3 s) leaves it and fights (`Stats.CoverExposed`). Both numbers are [guess]. |
| Hearing distant gunfire | `HearFarGunfire` in `ShooterModule.Roaming.cs`, `FarHearRange` | Out to 160 m, each bot at most every 2 s, if it is not fighting, investigating or hunting. Error 3 m + 8% of the distance. Goes to it with chance `Rush` / 2. |
| What the team knows | `AddContact` in `ShooterModule.Roaming.cs` | Every enemy a bot sees, every alert (hit or heard) and every teammate's killer becomes a contact for the bot's team: a place, fading over 25 s, forgotten after 60 s, at most 48. Contacts within 15 m merge. Shared by the whole team, standing in for callouts and the kill feed. |
| Hearing footsteps | `HearFootsteps`, `FootstepRange` | an enemy within 15 m [guess] who is sprinting (the body's `Sprinting` flag, or faster than halfway between the manifest's walk and sprint speeds: the reference game flags only bots) and is not in view is heard: 40–90% a second by `ScanHabit`, through a wall within 60% of the range. The bot turns there after its reaction time for at least 2 s (`LookToward`) and gets an alert. Not while fighting, working an objective, or for 2 s after the last one. |
| How often it looks | `World.Tick` | Every 3rd tick at full effort, every 6th otherwise. |

Note for every body: a shot event is read with the shooter's aim from the frame before (events come in before the frame), about 33 ms old.

### 2.3 What a bot decides to do: `ShooterModule.Decision.cs`

`Decide` runs for each bot about four times a second, and at once when
something changes. It picks one goal:

1. **Fight** if any enemy is visible. The nearest one, except that the
   current target counts as 40% closer than it is, so the bot does not
   switch on small differences. Since 2026-11-18 a fight, once
   begun, holds for 2 + 2.5 × `Aggression` s of commitment: the same
   target blinking out of sight for a moment does not end the fight, and
   during the hold the bot keeps its feet moving rather than freezing —
   ping-ponging Engage↔Investigate every second read as a state
   machine, not a player (median Engage episode 0.8 → 1.7 s, flips
   218 → 31 in the baseline match).
2. Otherwise compare **chasing** a remembered enemy, **hunting**, and
   **the objective**:
   - chase = (0.35 + 0.5 × `Aggression`) × how fresh the memory is;
   - hunt = (0.6 + 0.4 × `Grudge`) for revenge or (0.5 + 0.4 × `Rush`) for
     gunfire, times 0.5 to 1 as the hunt's time runs out (see below);
   - objective = 0.45 + 0.3 × `Obedience` with zones to hold, or 0.45 when
     roaming;
   - whichever the bot is already doing is multiplied by 1.15.
3. With an objective: **go to** its zone, then **hold** inside 70% of the
   zone's radius. With none: **roam** (below).

**Roaming** (`ShooterModule.Roaming.cs`). A roam point is drawn at random by weight,
not evenly. For each team, `LayoutFor` works out how far each point is out
of the way between its spawns and the enemy's (walking distances, from the
route fields the points already have) and how far forward it is. Weight =
route × (0.15 + 0.85 × closeness to the bot's `FrontLine`) × (1 + 4 × heat),
where route falls off past 25% longer than the direct way (`RouteSpread`)
and heat is how close the team's recent contacts are (35 m reach). Squads
use front line 0.5. Before this, choice was even, and on the reference game's levels most
points were on the empty rim of the play area (see 2.8). Three of the
signature quirks (2.1) weigh in here: `favourite_spot` returns
its own picks to one fixed point (outright 85% of the time on its own
roams, repaired 2026-11-18), `follows_mate` lands most picks 8–15 m
off the nearest living teammate, and `high_ground` fancies points that
stand above their surroundings.

**Friends walk together and fight in parts** (V2-D, 2026-12-24,
`ShooterModule.FriendRoles.cs`, who gets which part in `SocialGroupSystem.cs`
`FriendRoles`; tuning `social.asymmetric_roles`, `false` leaves only the
company described next). Further than `Scaled(45 m)` from an objective that is
fought over they are company, as below. Nearer, each has a part (`PartyRole`),
by its traits: `Point` goes in, `Flanker` goes round (18-32 m to the side),
`Overwatch` holds back with a view (22-40 m), `Support` stays by the lead. Of
three friends at most one covers and one goes round; somebody always goes in.
Only at objectives: not at structures, in transports, zones or fights met on
the way. Now and then a friend goes off by itself for the rest of a life
(`MayGoOff`): the reckless, the bored, the very stubborn. **Never pull friends
apart on the way to make the parts show**: walking together is what they
are friends for. Measure how far apart they are in recordings.

**Friends go about together** (2026-12-23, `ShooterModule.Company.cs`, tuning
`social.company`; `enabled: false` leaves only the leans described next).
One friend of a party leads (`Party.CurrentLead`, settled at a spawn, a death
and once a second): the living member on foot from the earliest spawn wave,
then the best leader, so those who come back join those who are there. The
others:

- play the lead's objective (`CompanySite`) or hold its structure
  (`CompanyHold`), and take posts, hang-back spots, walks round and ways in
  by the lead's;
- roam where the lead roams, and go after it when they fall more than
  `slack_m` further behind than they like (`ConsiderCompany`, the hunt
  `Company`), up to `reach_m`;
- mostly leave jobs, guns and camp spots further than `job_m` from the lead
  (`job_away_share`), and make no plans that take them off alone;
- pick the spawn near a living friend, or the one a waiting friend has just
  picked (`spawn_together`).

The lead eases off, or stops a moment, for a friend close behind
(`EaseForCompany`). `CompanyBusy` lists what comes first: a fight, work in
hand, a push, an order, an objective being taken. Party members get one kind
of role when seats are dealt or moved (`AlignPartyRoles`), never on mere
news. Nothing here draws from `SimRng`. All numbers [guess].

**Parties and lone wolves** (2026-11-19, `SocialGroupSystem.cs`). Drawn once at seating, from a world-level
seeded stream in the `_roleRng` pattern: a free seat opens a party on an
18% roll [guess] and takes the next 2–4 seats of its team for sure, so
about 30–40% of bots play in parties (a single match lands anywhere from
about 16% to 40% by luck of the rolls); a party is real once a second
member joins it, and its opener seats as a solo until then. Parties keep
loose company (the anchor and the lean below act only with `asymmetric_roles` off): each party holds a roam anchor of its own, drawn like a
squad's, that stands until the whole living party has gathered at it and
lingered ~40 s [guess] (or 120 s at the outside, or when a member's fight
pulls it); members follow the anchor on ~85% of their roam picks [guess],
and a mate in a fight within ~70 m is a callout — it wins the pick a
little more often than a squad order does (Obedience + 0.2) [guess]. The
SpaceKeep spacing band and personal space stand, so company means near,
not on top. Ambient company (2026-11-19): while
a member's movement is just travel (roam, the far leg of a hunt, the walk
to a zone or post — never mid-fight, pinned, camping or working), a
living own-party mate 25–70 m off [guess] leans the steer toward them at
up to 0.35 of the steer direction [guess] on the steering cadence — it
bends the road and loses to every real destination, so fights still
scatter a party (measured: own-party 8–25 m company 20.7→34.1% on the deathmatch level,
25.1→28.0% on the sabotage level; mates >25 m apart fell 75→56% and 68→60%). A
member respawning with living mates spends a ~60 s regroup window
[guess] on its first roam pick toward the live anchor, else the party
centroid — the brain half of "spawn together"; a believed enemy or an
objective order wins before it is ever reached. When a party member dies
to a known killer, living mates hunt
for the killer's last-known position at once (HuntReason.Avenge, want
0.7 + 0.3 × `Grudge` [guess], higher than the plain revenge's), dead ones
go back for the killer when they respawn, and the chance is `Grudge` +
0.3 + 0.1 × `Boldness` [guess] — avenge is a one-shot per mate and the
hook the later relationship web (recording block kind 11) hangs on.
Changed 2026-11-19 (T12): a mate with live objective business does not
peel to avenge — working a claim, stopping an enemy one, or holding its
post at its assigned site comes first; a Calm site (nobody can contest
it) releases it, and the dead mate's respawn avenge is untouched (its
hunt points back at the death spot). Measured on a sabotage level:
with the mid-match front inside the 60 m FarFromSite damp, avenging
hunts took 13–18% of the objective players' time, the defence drifted
20–40 m off its posts, and C was never worked again after it opened;
after the gate, avenge hunts 441 → 14, and C was claimed and undone
mid-match again (t12-syr). Also 2026-11-19: a Calm site is nobody's
business at all (was a 0.25 watch for the holding side) — nobody waits
at a chain end (C) before its requirements fall, by design.
With one exception (same day, and kept on
2026-11-22 as the kind of thinking ahead other modes will need): when the
LAST requirement's claim is almost captured (the attackers hold it at
≥ 0.6 [guess at the threshold], settling at 1.0), the chain end reads as
Hold for its defenders, so a couple may rotate back to defend it early,
like a team falling back as the last uplink's hack runs; attackers still
never touch a locked chain end. The claim crossing that threshold is
itself news and wakes the site reviews (the deepening is the moment to
fall back), and the rotation rides the same Hold weight through the
match's churn (site refusals, role changes) — tune the weight up after
playing if the fallback should be harder. **2026-11-22, a design
rule:** "Once A and B is locked all defenders only focus and defend C ...
no defenders should defend A and B after the lock. The same for
attackers on the opposite end." Once a chain end's requirements are all
locked, every seeker on every side takes a role for good
(`CallEveryoneToTheEnd`: the chain end's owner defends, the rest attack)
and no new bot is made a seeker (`EndInPlay`); the locked requirements
are `Done` for everyone, as before. Test:
`Defenders_pre_defend_C_only_when_the_last_uplink_is_almost_captured_and_everyone_plays_it_after_the_lock`.
Party membership is on the agent (`Agent.Party`, never the persona;
`ResetForSpawn` clears neither it nor wolfhood), shared by the squad when
squad assignment can fit the whole party in one eight, and in the
recording's agent block as `party` (+ `lone_wolf`); old viewers ignore
the extra JSON members. The rest play solo, and a solo whose Obedience is
below 0.45 [guess] is a lone wolf: it ignores squad orders (its own pick
of zone outright; its objective behaviour is unchanged), keeps a co-travel
band ~2.2× its SpaceKeep-scaled one [guess] — from standing teammates too
— weighs roam points that would put it within ~22 m of a teammate at
×0.35 [guess], and takes mild odd routes (half the wanderer style's).

**Camping** (`ShooterModule.Camping.cs`). A bot with a high `Camper` may, on
spawning or on reaching a roam point, pick a spot to camp at: one of the
map's vantage points (2.8) that no teammate holds, weighted toward a little
behind its `FrontLine` and toward nearer ones (with objectives: near the
zone it was sent to; not before it has been sent to one). It walks there,
then stands still, facing the direction from the spot that sees the most
open ground 10 to 50 m out and leans toward the enemy's side (worked out
once per team at match setup, 24 directions) — since 2026-11-17,
though, if the team knows where an enemy was lately, the watch direction
at arrival points at the freshest contact instead of the default bearing
(a player watches a lane something might come down). It looks about within
±50° of that every 1.2 to 3.5 s and over its shoulder one look in twenty.
It stays 40 to 120 s × (0.5 + `Camper`). Camp patience: a bot
whose camp has *seen* nothing for 20 + 45 × `Camper` s gets one re-look —
the watch direction swings to the team's freshest contact, or a nudge if
there is none — and if that also shows nothing the spot is given up and it
moves on. It leaves early if it is shot by someone it cannot see, or
killed there (that spot is then avoided for 90 s), or stuck three times on
the way. Then no new camp for 15 to 40 s. An opening cap (2026-11-18): at most 2 + t/8 bots may hold a camp at once (t = seconds into
the match), so the opening's camps trickle in over the first minutes
instead of piling up — measured on the deathmatch level 600 s, 16–17 bots camped at once
in the first 30 s, now a peak of 3–4, at about −15% of total camps
(inside the baseline's own seed-to-seed spread; the steady state after
the first two minutes, 4–8 campers, is untouched). A camper the cap
holds back simply re-rolls at its next roam arrival, ~15 s later.
Score in `Decide`: 0.55 + 0.35 × `Camper`, so a camper mostly stays put
rather than chasing what it heard. Fighting from the spot it does not
close in and sidesteps a third as often. A map with no vantage points
falls back to its interest points, weighted by route.

**Hunting.** A hunt is a trip to a place where an enemy is believed to be:

- *Revenge.* When a bot dies, whoever hurt it in the last 4 s is its killer
  (the reference game's body sends damage but no death events, so death is read from the
  alive flag). With chance `Grudge` it hunts where the killer stood, ±4 m,
  for 60 to 100 s after respawning.
- *Gunfire.* Distant gunfire (2.2), for 30 to 50 s.
- *Flanking.* With chance `Flank`, a hunt first goes to a point to one side
  of the line to the target: 45% of the distance (20 to 45 m) out, 40% of
  that short of it. Then on to the target.

A hunt ends on arrival, when its time is up, when it is stuck three times
running, or when a visible enemy or a fresher memory wins in `Decide`. Legs
over 50 m (`HuntSearchRange`) follow the route field of the roam point
nearest the leg's end, then a route search for the last stretch. The last
30 m of the final leg are walked, eyes on the target.

**Objective roles** (`ShooterModule.Objectives.cs`; the design and the research
behind it are in ATTACH-PROTOCOL.md 14.8). Only with `interact`
objectives. Each team draws a plan once a match:

| Value | Today | What it does |
|---|---|---|
| `SeekerShareLow`, `High` | 6 to 14% of the team | Seekers: play for kills, ignore objectives (they roam and hunt as in a match with none). Until a chain end's requirements lock: then every seeker joins the play for it (a design rule, 2026-11-22; see the objectives part of 2.3, `CallEveryoneToTheEnd`). [guess] "A small number". a slayer is preferred for the role whenever the team can still take one (they play for kills), and an overwatch, anchor or objective bot never takes it while an objective seat is open — the count of seekers is unchanged. |
| `MajorShareLow`, `High` | 51 to 57% of the rest | The team's natural side (defending for the team that starts with more objectives). Whole-number targets keep it a majority, never level. [guess] |
| Stake (`HasStake`, `RebalanceStakes`, `ShooterModule.Objectives.cs`) | a side whose natural role is attack has **no defender seats** while it owns nothing it can lose (no settled objective of its own that an enemy can work: stance Hold, the Sabotage pre-empt included; a claim still running does not count, both roles guard their own claims); once it does, the seats come back in proportion to what it holds at risk against what it can still take (`StakeShare`: held ÷ (held + takeable) of the split above; all of it with nothing left to take), and go again when that locks | Owner, 2026-12-21, after live match (the attacking side kept 43-49% defenders a median 151 m from their objective): "if all bunkers are destroyed there is no need to defend the back unless the enemies managed to repair a bunker then that should be taken care of". Re-checked at every objective change; patient styles (Holder, camper, gearhead, medic) take the seats first and leave them last; a 0.4-2.5 s HUD beat (keyed draw). Stats: `seats moved with the stake` on the objectives line. A side whose natural role is defence is unchanged. |
| Charges on the other side's structures (`ChargeScore`, `ShooterModule.Armour.cs`) | who goes: scouts on their own (`IsScout`, 5.5-30% by persona, reach 320 m × `ScoutReach`); the rest when they heed their leader's mark (a leader marks a gate only if it stops them or a vehicle of theirs, `GateWorthAMark`) (`HeedChance` by `Obedience`), for one within 32 m, for a stopped friendly vehicle, or for a **barrier within 45 m only when it stands between the bot and the objective it plays** (`OnTheWay`: the detour by it at most a quarter plus 10 m [guess]); and anyone for a structure the other side **rebuilt** after it was down, within 120 m, worth ×1.4 (leaders' marks ×1.4 too) [guess]. Since 2026-12-27 (`objectives.gates_only_in_the_way`) a **barrier** put up again draws only whom it stops, a barrier is in the way only if the walk round it is `gate_detour_m` 20 m longer than through it (the bot's walking field goes round every shut one), and an attacker within 120 m of an objective it can take leaves a rebuilt bunker further than 60 m off alone | Owner, 2026-12-21: "some people will seek out those objectives themselves while others will join in when tagged to get extra xp"; a repaired bunker "should be taken care of", and AA, radar and the like in the back still destroyed (scouts and marks). Before: every gate within 45 m drew bots off the push (live 2026-12-20: 30% of the attacking side's time in Charge, 70% of it 6-30 m short of a gate). |
| `RoleWeight` | stop 3, guard 1.6, hold 1 (defenders), take 1 (attackers), calm 0.25 (defenders) | How much a role wants an objective in each stance. |
| `FallbackWeight` | defenders take 1; attackers hold 1, calm 0.25 | With nothing of its own kind anywhere, the other kind's business. |
| `ChooseSite` weighting | × 1 / (1 + teammates on it / its share) × 1 / (1 + walking distance / 150 m); the current one × 4. Its share = role players × its weight / all weights. | Spread over objectives in proportion to how much each matters (C before it opens gets a few), nearer likelier, sticky. One the map cannot stand anyone at (not workable) × 0.3 when it wants working. |
| Chain | × 2 for an objective that requires others, when it can be taken or must be held | The end of a chain (Sabotage's C) is what the rest were for. |
| Locked | an objective the body flags locked has no weight for anyone | The reference game locks A and B once C opens. |
| Review | 0.4 to 2.5 s after any objective changes; every 35 to 70 s anyway | When bots think again about which objective. |
| `SitePull` (score in `Decide`) | (0.5 + 0.3 × `Obedience`) × 1.6 stop, 1.25 guard, 0.8 calm, 1 otherwise | Against chase, hunt and camp. A hunt leading over 60 m (`FarFromSite`) from its objective is scored at 0.35 of itself. |
| `GiveUpWorkSeconds`, `RefusedSeconds` | 12 s, 240 s | Holding interact that long with nothing changing: the team leaves it until it next changes, or 240 s. |
| Camping | attackers at 40% of `Camper`; spots weighted toward the objective (35 m) | Defenders camp near what they defend. |

Three repairs (2026-11-18) to how the
objectives are played: **an enemy at a site is a reason to work it, not to
wait** — only a *teammate* at work stands a bot down, so the opposing side
now goes and undoes a claim instead of standing and watching it run; **work
counts from anywhere within the site's own reach** (its radius round the
thing itself), not only at the stand cell — the stand point often lies at
the console's collider, where a body cannot stand, and bots used to hover
just outside the old gate holding the Objective goal and never `interact`;
and **a one-time role trade** (`BalanceRoles`) once every agent has a role:
a patient, watching style (overwatch, anchor, objective) that drew an
attack seat swaps with an eager style (slayer, wanderer) that drew a defend
seat. Counts are unchanged — a swap is a swap — but the seats now match the
styles (before, attack seats filled in arrival order, 77% of them the
patient styles, which then camped and covered instead of pushing the
console). All-rounders are neutral and never traded.

Squads (`AssignSquad`, `UpdateSquads`, `SetSquadZone`): eight to a squad.
Once a second squads are spread over the zones, two on a zone the team does
not hold for every one on a zone it does. A bot ignores the order and picks
the nearest zone it does not own with probability (1 − `Obedience`) / 2.
When roaming, a squad moves to a new point every 40 to 90 s, or after 8 s
if the team's contacts are somewhere else (the hottest point has heat 0.6
or more and the squad's has under a fifth of that). Obedient members follow
the squad's point; each bot picks its own when it arrives
(`PickRoamTarget`).

- **Feelings and moods are one thing since V2-D** (`EmotionEngine.cs`, tuning `individuality.unified_emotions`). Four levels, 0 to 1: `Anger`, `Fear`, `Pride`, `Restlessness`. What happens adds to them by temperament, and time takes it off.
  - *The mood is read off the levels* (`EmotionEngine.MoodOf`), first match first: tilted (`Reckless` for the hot, `Sulky` for the cold), `OnFire`, `Shaken`, `Confident`, `Bored`, `WarmUp`, `Steady`. Each has a level to get in at and a lower one to get out at (`MoodBand`), so a mood does not flicker.
  - *What it changes* goes through one number, `Drive` (forward above 0, back below), and one function a decision (`EmotionEngine.Chase`, `Hunt`, `Push`...). To change how much a feeling matters, change those; do not add a multiplier by mood beside them.
  - *A sulk takes away the wish, not the style:* `Unwilling` lowers what a cold angry player wants; `ColdLean` is how far it changes how it plays. Above about 0.35 a sulking rusher gives up its way in.
  - *Fewer players sulk* than before: two deaths used to tilt anyone, now only those who take it that hard.
  - *Off* (`false`): the older moods (`MindSystem.Moods.cs`) and feelings (`MindSystem.Feelings.cs`), each by itself.
- **Living relationships & community persistence (`MindSystem.Relations.cs`, `RosterStore.cs`, `PopulationDirector.cs`).** `Friend`, `Anger`, and `Respect` edges feed directly into nemesis target priority, counter-loadouts, cover frags, smoke/flash caution, flanking, buddy medic rescue priority, buddy/party site cohesion, shared vehicle boarding waits, and payback closure. Pass `--roster <path>` to persist regulars, friend cliques, each regular's skill drift and decayed relationships across matches via SQLite (minds only since 2026-12-15, the body owns player records: no careers, levels or stats; map familiarity comes from the game's LOADOUT_STATE `map_matches`), with opt-in `brain_seat_leave` rage-quits and solo-first human seat yielding.
- **Habits added 2026-12-10 (all [guess] unless marked; every draw is a keyed hash of the persona and a per-bot count, `World.HabitFloat`, so no older random stream moves).**
  - *Finishing off the downed* (`ShooterModule.Finishing.cs`): `FinishHabit` = hash(−0.1–0.25) + 0.45 × Savvy + 0.55 × (Aggression − 0.55) + 0.06 × Boldness + 0.15, clamped 0.03–0.9; one draw per downed enemy (renewed every 30 s). Only with nobody upright in sight, not hit for 2 s, not suppressed; `FinishRange` 30 m, `FinishPatience` 4 s, looks every `FinishLookEvery` 0.6 s, aims at `DownedHeight` 0.35 m. An upright enemy counts as 4 × nearer than the body.
  - *Parachutists* (same file): an enemy `airborne` and falling faster than 1 m/s, or 3 m above the floor under it. Held aim error × `ChuteAimSpread` 2.8, walked in `ChuteWalkInSlower` 2.5 × slower. Marksman kits, campers and holders fire at one out to 150 m past their hold-fire range.
  - *Lying downed* (`DownedThink`, same file): after 1-3 s of thought it gives up when its next wave is under 5 s off or nobody who could revive it is within 40 m. Since 2026-12-26 a teammate already running to it who can be there in `ComingS` 6 s is waited for, wave or no wave.
  - *Medics* (`ShooterModule.Gear.cs` `AssistScore`): an enemy believed within `OverBodyM` 10 m of a downed teammate (seen, or lost under 3 s) scales the revive by `UnderFire`²; two or more within `DeepM` 25 m (lost under 8 s) by 0.6 × `UnderFire`. A supporter never revives first with an enemy over the body.
  - *A rescue seen through* (`SeesRescueThrough`, `RescueSmoke`, same files; `gear.sure_rescues`, 2026-12-27): a downed teammate within `SureRescueM` 25 m with no enemy known within `OverBodyM` of the body is worth × 1.5, a rescue begun is kept × 3 (else × 1.8), and shooting near the body takes off at most 30%. It also goes on with an enemy in sight, while that enemy is `SureRescueClearM` 20 m off or more and the medic has not been hit for 2 s; before, any enemy in view, however far, ended it. A medic by habit sets out that way too. On the way it may put smoke between the body and whoever has it in view (0.3, + 0.5 for a smoker by habit). In paired matches 1.4 to 1.7 times as many got up, with lives about as long.
  - *Push cue* (`ShooterModule.Pushes.cs`): a friendly blast within `CueAreaM` 18 m of an objective its side is taking; attackers of it within `CueHearM` 80 m answer with 0.45 + 0.35 × Rush + 0.15 × Boldness + 0.3 × (Aggression − 0.55) (0.1–0.95), pushing for 3–7 s: no hang-back hold, no staying in cover, objective × 1.6, hunt × 0.4, camp × 0.3, chase × 0.5.
  - *Flocking* (same file): on an enemy claim against one of its side's objectives, at most max(2, side / 8) bots go; each eligible one (not fighting or busy, no post unless Discipline ≤ −0.5, 12–160 m away) with 0.28 − 0.14 × Discipline + 0.12 × Boldness + 0.25 × (Aggression − 0.55) + 0.15 if idle − 0.25 × distance / 160 (0.02–0.7). Objective players switch site for 45 s (× 0.7–1.3); others hunt there (`HuntReason.Flock`, want 0.85 + 0.3 × Rush).
  - *Spawn push* (same file): "winning" = over the last `WinWindowS` 120 s at least `WinLeastKills` 8 kills on a side and `WinRatio` 1.6 × its kills back. Every 8–16 s a bot owing no objective and not camping or helping draws 0.1 + 0.2 × Boldness + 0.5 × (Aggression − 0.55) + 0.15 × Rush (0–0.55); the hunt (`HuntReason.SpawnPress`, want 0.6 + 0.4 × Rush, 45–90 s) goes to `SpawnEdgeM` 28 m + the spawn's radius short of the enemy spawn nearest it, 12 m either side.
  - *Resupply* (`ShooterModule.Supply.cs`): need = 1 − reserve / the most it carried on foot this life (1 on the sidearm; a mounted gun's endless rounds do not count, 2026-12-28). Goes at need ≥ 0.85 − 0.35 × Savvy; score (0.5 + 0.9 × need) × (1 − (d / 180)^1.5) × (0.7 + 0.5 × Savvy); a point near shooting is skipped by veterans, sometimes taken by rookies. Stops within 0.7 × `area_m` and stands until refilled or 12 s; once there, a nudge inside `area_m` does not begin the wait again (2026-12-28). `area_m` must be no more than the smallest point's real reach, or bots stop short and wait for nothing.
    Out of rounds in a fight (2026-12-15): no rounds in the magazine or reserve, and no sidearm (no `swap_weapon` action, already on it, or it was seen dry this life, judged 1.5 s after a swap), only once it carried rounds this life: an enemy in sight no longer holds it (`DryBreakOff`, first in Decide's visible-enemy preemption). After (1 − Savvy) × 2.5 s × a persona hash it goes for a resupply point (no think wait; a point near shooting counts half, never skipped), or with none known takes cover from the enemy with no peeks (8 s between tries). At knife reach (< 4 m, a game with `melee`) it knifes instead. Counters `DryToSupply`, `DryToCover` on the habits line [guess, all].
  - *Spawn choice* (`ShooterModule.SpawnChoice.cs`): the offered spawn weighs 3, others 1; a death within 15 s of spawning counts against spawns within 30 m for 240 s; two or more such deaths multiply the weight by 0.08^(deaths − 1) unless the persona is stubborn (hash < 0.2 + 0.1 × Grudge − 0.08 × Discipline, 0.05–0.45).
  - *Passive gear* (`ShooterModule.Gear.Passive.cs`): a sweep every 2 s; `reveal` shows enemies moving faster than 1.2 m/s or firing within the item's `reach_m` (default 40 m) as a team contact, 3 m off; `jam` hides its side within its reach.
  - *Mines on vehicle routes* (`ShooterModule.Gear.Throw.cs`): a point every 12 m where the side saw an enemy vehicle moving faster than 2 m/s, kept 240 s (64 a side); a bot within 5 m of one with an anti-vehicle mine (a placed `blast` whose `targets` are `vehicle`) and nobody in sight lays it with 0.25 + 0.5 × max(Engineer, Thrower), then waits 25 s.

### 2.4 How a bot carries a goal out: `Subsystems/ShooterModule.Execute.cs`, `Arbitrators.cs`, `WorldContext.Goals.cs`, `ShooterModule.Skills.cs`, `MindSystem.Gestures.cs`

| Skill | Behaviour | Today |
|---|---|---|
| `Engage` | Where it aims | At the chest plus its held error (`AimBias` × distance). While the trigger is held the error shrinks by e every 1.5 s (`AimWalkInSeconds`); a new target, or 2 s away from this one, draws a new error. |
| | When to fire | Crosshair within 0.45 m sideways and 0.7 m up or down of where it aims, times `TriggerSlop`, or within `TriggerFloor` if that is wider. Not beyond `HoldFireRange` unless camping or shot at in the last 4 s. The reaction is spent once, at notice (`PerceptionSystem.Looking.cs`): since 2026-11-27 the old second `Reaction`-scaled dwell after `Visible` is gone, so the first shot waits only on this bot's own hands — the turn (`ThumbSpeed`), the aim settle (`AimTimeConstant`, `AimNoise`) and the trigger gate above. A camper already watching the spot starts with its crosshair there (the old pre-aimed-camp nuance, now a starting position rather than a shorter timer); a mid-fight re-acquisition keeps whatever sight it already banked. |
| | Bursts | Held for 1.5 × (1.25 − 0.5 × `BurstDiscipline`) s inside 15 m (2026-11-18: the discipline shapes close range too — a 0-discipline sprayer holds the trigger about 1.9 s, a 1.0 tapper about 1.1 s; the population mean hold stays about 1.5 s, a tapper's shorter hold balancing a sprayer's longer one, and the close hit-rate band held). 15 to 40 m (`LongRange`): 0.8 s − 0.5 × `BurstDiscipline`, then a 0.12 to 0.35 s pause. Beyond 40 m: 0.12 + 0.25 × (1 − `BurstDiscipline`) s (2 to 4 rounds; the discipline's term was already in this band), then 0.3 to 0.7 s to re-aim. |
| | Sidestepping | A new choice every 0.4 to 1.4 s: left, right, or stand, by `StrafeHabit`. |
| | Range | Closes in when beyond `PreferredRange`; backs off inside 6 m. |
| | Lost sight | Keeps aiming where they were until the next decision. for the first second out of sight (`LostStrafeSeconds` [guess]) the blink-strafe goes on; after it the strafe stops — a bot with `Aggression` over 0.55 walks toward where they were seen at 0.4–0.6 stick, the rest hold, eyes on it. Strafing at nobody was 13–22% of fight time, now 1–3%. |
| | Feet (`FightMove`) | Every fight move goes through one place. A step is checked about 1 m ahead (`StepProbe`) with the height-taking `ClearPath`, and on a grid package also walked as the body walks (`GridMap.Move`) and back again (a step down a one-way ledge can leave a bot in a pocket with no route out: three statues on the deathmatch level in one bench run), cached 0.25 s while the way holds. A blocked step is never pushed into: a bot that can shoot plants its feet with chance 0.65 − 0.5 × `Aggression` [guess]; otherwise it slides round (the strafe's side, the far side, then back off), and keeps that answer 0.6–1.4 s. The stick's pressure is 0.72 + 0.2 × `Aggression` + 1.6 × the pace drift, clamped 0.45–1 [guess]; its angle wanders by `StepDrift` (sigma about 14°, tau 2.5 s [guess], `SimRng` — formerly `StepRng`). Before: 157–932 s a match of legs running into a railing or low wall toward a visible enemy (wedged fight seconds); now 0–4. Moving fight frames at one speed 43–47% → 6%. Cost: aim within 1° rose 32–50% → 43–56% (steadier feet, steadier aim). |
| `Travel` | Speed | Sprint is a choice, not the default: a bot jogs when it has a believed enemy within ~45 m, a team contact within ~30 m, any suppression level on it, or is on a camp approach; and it pauses now and then at roam points to look — each pause is drawn lognormal around the bot's `RestLength` (0.5 to 2.5 s), σ 0.55 per life from `SimRng`, clamped 0.4 to 6 s (was a fixed 0.5–1.6 s at first, then heavy-tailed; a long move still earns a longer rest). Since 2026-11-18
the chance itself is the bot's own too — `RestRate` (0.6 to 1.6,
Patience up, Boldness down, drawn once at seating) multiplies the
roam-arrival pause chance, so a patient bot stops at most arrivals and a
bold one pushes on for minutes, while the multiplier's mean of 1 keeps the
population's stops/min median where it was (before: a shared lottery, and
stops uniform across bots). Always sprinting (the old rule) left the match 60% full-sprint with no middle band of rest. On top of that, the per-bot texture: its `SpeedMult` pace, `HeadingNoise` and `Wander` perturb the line (local zig-zag, net efficiency), the steering lags the plan by `RepathTau`, teammates passing head-on split by `PassingSide`, and a soft spacing term keeps co-travelers apart — its 12 m band (about 5–15 m apart) is scaled by `SpaceKeep` (0.6 to 1.4, how much room the bot keeps; the hard 1.5 m give-way rule in ShooterModule.Space.cs does not scale with it). |
| | Spawn exit | `OnAgentSpawned`, the overlay in `RunSkill`: every life, whatever it is headed for (objective, hunt, camp, roam), starts with a beat of getting oriented — feet still, eyes a little either side of the way it came in facing (`SpawnLook`), then in the last 0.35 s the skill's own look turns it to the way out. Length per life: log-normal around 0.6 + 0.8 × (1 − `Aggression`) s, kept within 0.4–2.5 s (median about 1 s). A body still falling (dropped in from the air: the reference game's parachute drop zones) starts the beat when it lands. The spawn dawdle stays on top for roaming lives: about 15% wait 4–16 s. Both end at first sight, first shot or being shot at, and a fight or being pinned is never held back. Spawn to first step was 0.03 s (Sabotage) and 0.17 s (the deathmatch level) at the median. `map_gazer` rides the roam pause: about once a minute of quiet roaming a stop of 2–4 s, eyes down and still, then one sharp turn to a fresh heading. |
| | Personal space | `ShooterModule.Space.cs`: every goal, standing or moving, gives way to anyone within 1.5 m on the same floor (`BodySpace`) — steering off them, harder the closer, lighter in a fight; head on, it passes on its `PassingSide`; standing with someone under about 0.8 m, it shuffles aside at a fifth of its speed. A bot working an objective is never pushed. Behind a teammate within 4 m going the same way it does not sprint (`TailGap`), so columns open up. On the way to an objective the soft spacing applies too. Worked out on the perception beat. Inside another player (same instant) fell from 10% to 0.6–0.9% on the sabotage level and from 2% to 0.3–0.5% on the deathmatch level; teammates within 3 m 51% → 36–38% (columns on the way in fixed; bunching round an objective remains). Costs about 50% more stuck recoveries (bots giving way near walls). |
| | Hunt arrival | a hunt's destination is scattered by `HuntScatter`, and on arrival the bot does an area-restricted search — tight turns (mean ~65°) around the spot for a few seconds, then a long straight leg elsewhere (after finding a resource, human turning jumps 19.9°→65.5°). Hunts no longer lock onto one cell (top-3-cell share 43% → ~30%). |
| | Eyes | Looks where it is going, with a glance aside (about ±35° × `ScanHabit`) lasting 0.4 to 1.0 s every few seconds. Smaller while sprinting. `ShooterModule.Gaze.cs`: the pitch follows the ground — the floor 10 m ahead, or the next waypoint's floor on a searched route (stairs) — plus the bot's `EyeLine`; a glance has its own small pitch, and 35% × `ScanHabit` of glances go up instead, to a vantage or interest point 3 m or more above the bot's floor, 12–60 m away, in front and in sight (`HighGlance`), or to where an enemy was last seen upstairs. Closing on a remembered enemy, it looks at that floor's height. Before, every look was drawn at eye height and the pitch sat within 2° of level 94–96% of the time outside fights. |
| | Route | Steering point refreshed every 0.25 s. `wall_hugger` and `zigzag_open` ride the travel texture on Roam and Hunt legs: the wander leans to the nearer wall, or sways deliberately on open ground (2.1). |
| | Corners | `LookForCorner`, worked out when the steering point is refreshed: a bend of more than about 40° within 8 m (`CornerReach`) whose far leg the bot cannot see — off the sprint, to 60–90% speed (the careful slower, by `Aggression`), eyes along the far leg before the feet get there, and the corner taken 0.8 m wide where the floor allows. Not when closing on a known enemy. `prefire_corners`: a bot with the quirk fires a short burst down the far leg just before the corner when the team lately met an enemy there and it has ≥6 rounds. |
| | Long runs | a look behind for 0.4–0.8 s every 8–20 s of quiet travel (by `ScanHabit`), at a jog; an unbroken sprint lasts 3–7 s × (0.8 + 0.4 × `Aggression`), then 0.5–1.5 s at a jog [guess about whether the reference game limits sprinting]. players with `SpeedMult` below 0.8, who never sprinted on their own legs (4–5 a 63-bot match), now start a burst with chance 0.15 + 0.35 × `Aggression` [guess] and otherwise wait 4–10 s to try again. Share of sprint time in unbroken sprints of 8 s or more: 35–37% → about 0%. `checks_behind`: on ordinary roam legs and while holding a post, a look round every 3–7 s of quiet on top of this. |
| | Following a route search (investigate, hunt) | Skips ahead to the furthest of the next three waypoints it can walk straight to. If the next waypoint is out of sight (it cut the corner it just rounded), it goes back to that corner; if that is out of sight too, it searches again from where it stands. |
| `CheckStuck` | Stuck | Less than 0.5 m of progress in a second: step sideways for half a second and re-route. A route search is thrown away and done again from here. Stuck three times running: a hunt or an investigation is given up. |
| `WayOff` | No way from here | 2026-11-22 (bots standing frozen): where the field the goal walks by gives the bot's own spot as the way on (its spot has no route: a body pressed into a corner the mesh route turns at, or into the foot of a ledge whose grid cell is the top's), `Travel` used to return before the stuck check, and the bot stood for minutes with its eyes frozen. Now it steps to the spot within 0.75–1.5 m that has a route (nearest to the goal): first level floor (within 0.6 m [guess]) a straight walk away, else, on a grid package only, lower floor (a drop off a ledge; on a mesh the body goes down only by the mesh's drop links, which the field already uses); with neither, or after two stuck recoveries running, it asks for a new decision once a second (another goal may have a route). A true pocket of a grid package keeps the bot (seen on one level). The sandbox body may walk off a ledge from a spot with no route to either side's spawns (`Simulation.NoWayOut`), as a game body drops. |
| `Hold` | Position | A new spot inside the zone every 3 to 9 s, walked to at 70% speed. |
| `PlaySite` (ShooterModule.Objectives.cs) | Working | Something to take or stop and nobody at it: walk (no sprint inside 12 m) to the stand spot, then hold `interact`, creeping onto the spot at 30% speed. Eyes on the work, a 0.4 to 0.9 s glance round 30% × `ScanHabit` of the time. |
| | Guarding a worker | A post 3 to 10 m out (`GuardInner`, `GuardOuter`). |
| | The way in | An attacker sent to take an objective (stance Take, any role) that is more than 70 m (walking) from it first heads for one of its ways in: points 45 m out (`WayInRadius` [guess]) at 16 bearings, on the floor, from which the objective's own field leads in within 2.2 × 45 m (`WaysIn`, found once per objective). It picks one per life and objective: ways no more than 1.15 + 0.4 × `RouteTilt` times the straight way's length [guess], weighted exp(−(detour − 1) / 0.12), by its own lanes (`LaneSigma` × a stable per-bot draw per way), and down by 1 + 1.5 × the teammates already on a way within 30° [guess]. The way there is a searched route (`RouteTo`, the tick's path budget); within 8 m it is reached and the field takes over. Before, every attacker walked the one field: one route, one behind another (a column of 12 on the sabotage level). |
| | Following on the way in | On the way in and more than 25 m from the objective, a bot within its following gap (8 to 12 m by player [guess]) behind a teammate going the same way drops to 0.35–0.7 stick and steps out of their line to its `PassingSide` (`ShooterModule.Space.cs`). |
| | Defending | A post 6 m to 10 + 12 × `Aggression` m out, facing where the team last met the enemy within 90 m, else the enemy's spawns (`ThreatYaw`); a new post every 6 to 18 s; one in a straight, clear walk from the objective. Further off than the post + 10 m: travel back. a post within 4 m of one a teammate holds or is walking to is refused (`PostTaken`, `PostSpacing`; 16 tries instead of 10); guards' posts the same. Before, defenders were a ball round C. Slices of the threat side per defender were tried and dropped: no spacing gained (teammates within 3 m 30% either way) and about twice the stuck recoveries walking to flank and back posts. **Defence in depth:** with the whole team on one objective (Sabotage's C after A and B lock) a median 18 of 31 defenders stood within 25 m of it. Now a defender whose next post is due counts the teammates holding close posts (within `CloseRing` 25 m): at `CloseCap` 8 [guess] or more it goes deep; from `CloseSoft` 4 its own lean decides (a stable per-persona draw against 0.3 + 0.45 × `Patience` − 0.3 × `Aggression`, clamped 0.1–0.85 [guess]: patient players hold the objective, bold ones go out). A deep post (`PickDeepPost`) is beside one of the enemy's routes in (`ApproachRoutes`: the routes `Approaches` already searched, from each group of their spawns, kept whole), 25 to 40 + 30 × `Aggression` m along it [guess], 20 m or more from the objective in a straight line, facing out along the route, held 15–40 s [guess]. It is chosen once the bot is within `DeepChooseWalk` 80 m [guess] walk of the objective (from a fresh spawn it comes in on the objective's field first), so it heads straight out from there; the way there is a searched path (`DeepWay`, at most one search per 2 s per bot), and a deep post stuck on twice is let go (since then, a close post too: guards twitching 1–2 m from posts they could not reach, 400 s each). On a sabotage level: defenders within 25 m of C 17–18 → 7–8, stuck recoveries down, C contested and armed in some matches. **2026-11-23:** a guard at a post looks back at the objective it guards on 30% of its new looks (`ObjectiveGlance` [guess], within 40 m): in a sabotage match, attackers guarding A faced away from a defender retaking it 81% of the time and never targeted one. In a test scene (six guards, an enemy stepping onto their point) the time until a guard sees him went from a median 12.5 s (4 of 10 never in 15 s) to 0.7 s. **2026-11-24 — the CloseCap/CloseSoft knob is retired:** the defender's persona now draws one of three standing bands (ShooterModule.Objectives.cs `BandOf`, checked over drawn personas in `DefenceTests`): **on the objective** ~55% [guess] — anchor and objective styles and the rest, posts 1–5 m round the stand spot at 2.5 m spacing [guess: the kill-bonus crowd stands tighter than the 4 m post]; **just off it** ~30% [guess] — overwatch and the patient, 5–25 m out facing a way in; **forward** ~15% [guess] — slayer and the bold, out along `ApproachRoutes` (the deep post, 25–40+30×`Aggression` m). A band with no free post is served by the next one out (the crowded-site behaviour the counts used to decide). **Under believed attack** (own belief or a team contact within `AttackReach` 40 m of the objective): the post's eyes work the way the attacker comes (the freshest belief or contact, `ThreatBearing`), pre-aimed, with a 1–2 m sidestep every 2.5–5 s [guess]; a post a believed attacker has come within `OverrunReach` 12 m of [guess] is given up for the next band in (a guard re-draws its close ring) with the contact already called out. A visible enemy was already Engaged before any site scoring (Decide); the idle was the unseen half. **Quiet defence (M3):** no attacker seen or heard within `SiteAttackReach` 60 m of the objective for `QuietDriftAfter` 60 s [guess] — tracked per objective from contacts and gunfire (`NoteSiteAttack`, no new per-tick scan) — and the on-objective band's next posts drift forward along the ways in, `QuietDriftNear` 30 to `QuietDriftFar` 90 m [guess], the bold first (`QuietDriftStagger` 40 s [guess]) and furthest; the off and forward bands hold theirs. First contact snaps the drifters back the same tick. |
| `LookAround` | Scanning | `ShooterModule.Watch.cs`: rests 0.6–2.5 s (shorter with `ScanHabit`) on one of the places an enemy could come from: the open lanes round it (12 directions, a clear view 15 m out, worked out once per stop; nearer the current look first), where the team last met the enemy within 60 m (3×), now and then the way it came; in the open (more than 8 lanes open) mostly the old small wander; between looks the eyes drift 2–5° every 0.3–0.7 s. Posts take a lane or contact a quarter of the time and drift too. Before: turned to a new direction every 1 to 3 s (faster with `ScanHabit`). each look's pitch is the ground that way at the bot's `EyeLine`, with a little scatter, and 20% × `ScanHabit` of new looks go to a high place nearby (`NewScanPitch`); posts scan the same way, and a camper's look rests on the ground it watches (down from a roof, up a hill). |
| `RunSkill` | Reloading | tops up below its own `ReloadHabit` point (4 to 26 rounds); uneasy (shot at in the last 3 s, rattled, or a believed enemy within 50 m), only below 8 or its own point if lower. Caught empty in a fight, it gives ground and sidesteps while it reloads. Before: a persona- and situation-varying threshold. Never at a full sprint: a bot jogs or stops to reload (reloading while sprinting was a visible impossibility, 16 of 115 reloads). Reloads when empty in a fight. |
| | After a kill | A persona-scaled beat: a moment with the body — reload if low, look around, then move. Killers used to sprint off at the next target instantly; now the killer's next 3 s read 42% still (was 18%) and 12% sprinting. `reload_after_kill`: a bot with the quirk tops the magazine up here after every kill, whatever was left, unless it stays fighting. |
| | Optional FPS verbs (`foot_shooter`) | When advertised in the manifest (`Manifest.ProtocolVersion = 0`), `ShooterModule.Execute.cs` drives `aim` (ADS), `crouch`, `prone`, `jump`, `melee`, and `swap_weapon` for drop-shotting, jump-peeking, melee finishers, sidearm switches, and spawn hops. |
| `Gestures` (`MindSystem.Gestures.cs`) | 2010 non-verbal cues | Out-of-combat social gestures (`MoveSource.SocialGesture`): revive/heal `ThankYou` crouch-nod (~50%), `MirrorCrouch`/`MirrorJump` echo of nearby humans + casual `ApplyTagAlong` on spawn, ~15% `NemesisTaunt` on settling a strong grudge, spawn hops, and boarding `DriverWaitGlance` toward approaching teammates. |

**Arm's length (2026-12-14).** In a game with a `melee` action, inside
`MeleeReach` (2.4 m [guess]) of the enemy it fights, `Engage` drops the
give-ground step it takes inside 6 m and the circling strafe, and steps in
(0.4 of the stick) to knife; personal space (`ShooterModule.Space.cs`) no longer
pushes it away from that enemy. Within 1.8 m the knife is certain, from 1.8
to 2.4 m a roll by Aggression, once every 0.95 s (`ShooterModule.Skills.cs`).

### 2.5 The hands: `Subsystems/HumanMotor.cs` (`RunMotor`)

This is where "does it look like a thumb on a stick" is decided.

- Every `PlanInterval` (±30%) the bot judges how far off its aim is, with
  `AimNoise` and `AimJitter` added, and turns that into a wanted turn rate:
  error ÷ `AimTimeConstant`, plus `Pursuit` × how fast the target is
  crossing its view.
- `StickFor` turns the rate into a stick position by inverting the game's
  own dead zone and response curve from the manifest. The rate is capped at
  the game's top turn rate.
- The stick does not jump there. `Spring` moves it like a damped spring at
  `ThumbSpeed`, and `Tremor` shakes it, more the further it is pushed.
- The move stick follows what the skill wants with a 0.07 s lag.
- The trigger goes down 0.05 to 0.12 s after the bot wants to fire, and
  comes up 0.03 to 0.1 s after it wants to stop.

**Fixed 2026-11-17.** A bot that spots an enemy to one side
used to go to the game's top turn rate and stay pinned there until it
arrived — the cause was in the first bullet: any error larger than top
rate × `AimTimeConstant` (about 44° at 220°/s and 0.2 s) asks for more
than the top rate, so the stick sat on its stop. Now, when the plan asks
for the top of the range (demand above 0.95), the thumb rises over a
couple of ticks to a persona peak (0.88 + 0.12 × `Rotate`), holds for
0.1 + 0.1 × `Rotate` s, then eases off to a carry (0.78 + 0.05 ×
`Rotate`) below the stop until the demand drops — nobody holds the stick
on its stop. Ordinary pushes below the top of the range go straight where
the plan wants them, unchanged. The pinned-at-ceiling snaps are gone
(86 → 0 in the baseline match, per-bot max now 186–215 by `Rotate`
instead of 222 for everyone); the *mid-band* share of time above 45°/s
(~18%) is untouched — two attempts to slow ordinary steering broke three
brain tests, so that half needs its own look later.

**2026-11-18: a thumb, not a servo.**
- *Own top speed.* The planned turn rate is capped at `Sensitivity` × the
  game's top, in yaw and pitch.
- *Flicks overshoot.* Engaging a new target more than 10° off
  (`FlickAngle`), the aim point is put past them by 3–16% of the flick
  (less for the skilled, ×0.6–1.4 per flick, at most 10°, `MaxOvershoot`).
  Until the crosshair crosses them the turn keeps at least a quarter of
  the bot's top rate (`FlickFloor`), so it is thrown, not glided in; once
  across, the overshoot eases out over about 0.12 s (`OvershootSettle`).
  With the thumb's own follow-through a 17° flick at 15 m goes 3–5° past
  and costs about half a second before the first shot.
- *Strafers read late.* The target's sideways sweep is read through a lag
  of 0.06–0.26 s by skill (`LagYawRate` in `Engage`), so a strafer who
  turns back is overshot and caught up with.
- **Recoil compensation:** when the body supplies optional recoil numbers in a kit entry's `resource` (`RecoilPitchDeg`, `RecoilYawDeg`, `RecoilRecoverS`), per-shot kick accumulates on `PerceptionSystem.Looking.cs` (`OnShot`) and `HumanMotor.RunMotor` pulls against it proportional to `Skill` once `RecoilShots >= 2`, resetting after `RecoilLastShotAt` settles.
- Fires on the believed target, not the overshoot point: crossing a
  target can pull the trigger, as people do.

### 2.6 How much effort a bot gets: `UpdateFidelity` in `World.cs`

A bot runs at full effort while a person is within 30 m, or within 150 m
with a clear line to it, or is its target, and for 2 s after. Otherwise its
hands update every third tick and it looks half as often. This is only
about cost. If bots look worse at a distance, check here first.

### 2.7 Limits and external tuning: `BrainOptions` in `World.cs`, `TuningProfile.cs`

`TuningProfile` (`--tuning <path>` in the sandbox) loads external JSON overrides at startup (including `Archetypes` share overrides and optional case-insensitive `titles.<title>` per-game overrides) and records a `tuning_hash` in `.bbrec` headers so behaviour can be tuned without rebuilding.

**Presets** (`TuningPresets.cs`, `--preset <name>` in the Host and the sandbox) are four small tuning files for the
whole crowd: `balanced` (nothing changed), `chill_pub`, `rookie_friendly`, `sweaty_ranked`. A preset goes underneath:
the `--tuning` file wins over it, and a game's `titles` entry over both. Judge one by a match with the standard brain
on the other side (`DemoAndPresetTests.Meet`), not by a match where everybody has it: rookies among themselves hit as
often as anybody. Sandbox, 24 matches of 12 against 12, two standard sides 0.90 kills to 1: `chill_pub` 0.84 (hits 26%
of its shots against 31%), `rookie_friendly` 0.72 (25% against 31%), `sweaty_ranked` 1.14 (31% against 30%). How they
feel to a person has not been tried.

`MaxPathRequestsPerTick` (2) and `MaxPathNodes` (6000) bound route
searches. A bot whose chase would need a longer search gives up the chase.
Raising them makes distant chases more likely and slow ticks possible.

### 2.8 Where roam points and camp spots are: the map builder

The map tool places 16 interest points (`MeshMapOptions.InterestPoints`) as
far apart as possible, but only where walking from one side's spawn to the
other's through that place is at most 35% longer than the direct way
(`InterestRouteSlack`) and at least 20 m from either spawn
(`InterestSpawnClearance`). Distances are walked outward from each spawn
(`GridMap.DistancesFrom`), because spawn platforms can be left and not
climbed back onto. Without spawns of two sides it spreads over everything,
and the tool says so.

It also finds 12 vantage points (`VantagePoints`) for campers: from cells on
the same routes, every 3 m, it counts how much of the routes (a sample
every 6 m, 10 to 70 m away) it can see from eye height to chest height, and
adds up to 36% for solid things within 1.2 m (something at its back). Spots
walled in on six sides or more are refused. The best, at least 25 m apart,
are kept. About 30 s a level, using every core.

Changing these means rebuilding the map packages.

### 2.9 Things that are the game's, not the brain's

The body decides how fast a character moves and turns and what a bullet
does. In the reference game's body these are:

| Value | Today |
|---|---|
| `RunSpeed`, `SprintSpeed` | 4.2 and 5.8 m/s (measured from players: 4.17 and 5.82) |
| `Look` | 220°/s turn, 140°/s pitch, dead zone 0.1, curve exponent 2. **Guessed, not measured from the game.** |
| `Magazine` | 30 rounds, whatever the gun |
| Fire rate, bullet spread | The bot's gun from the game's own weapon data: its refire time, and a cone that widens with each shot and while moving and closes again. How the game uses those fields is a [guess]. An unknown gun shoots like the default rifle. |
| Reload time | 2.4 s, in `Weapon` |
| Objective reach | 2.5 m across, 3 m up or down. [guess] The client decides a person's reach; the server does not check it. |
| Objectives sent | Uplinks A and B, then C requiring both; the body also maps the game's objective states to owner and progress. |
| Kit by style | Since 2026-12-11 a bot builds its own five loadouts (`BotBrain.Core/Loadouts/`): items are scored by tags against the persona (`LoadoutScorer`: archetype favourites, gear habits, cast, a personal taste ±`loadouts.jitter`, power tier ×`loadouts.power_tier_bonus`, familiarity), slot 0 is the signature build and the others the persona's leaning themes (support, anti-vehicle, long range, close quarters, assault). A saved build stays unless `loadouts.stickiness_margin` better, boredom (`loadouts.boredom_chance`) or something new was just bought. Shopping saves for a dream item within `loadouts.savings_lookahead_levels`. Looks by `Persona.Aesthetic` (Tactical, ShowOff, Edgy2010, Goofy, DefaultPurist). All weights [guess], in `TuningProfile.Loadouts`. The reference game's body reads the persona only for a new soldier's starting level, never for its kit. |
| Level, skill points, skills | From the rebuilt persona [guess at the shape, both]: level = clamp(round(35 + 13 × `Skill` + Gaussian σ 5 from the persona's own stream), 1, the version's maximum) — a −2-skill bot lands around 9, a 0-skill one around 35, a +2-skill one clamps at the top; skill points = 10 + level; the faction-eligible skills of the skill table are shuffled deterministically from the persona's seed and bought in that order while the points last (too dear now: skipped, a cheaper one later still fits), the bitset set on the soldier and the points left unspent. The client sees the skills with the respawn, so the character's own modifiers apply; the body's movement constants do not. Levels show in the lobby record, not in the reference game's in-game character info. |

The body's squads and spawn picks also honour the brain's parties (2026-11-19,
SocialGroupSystem.cs, in process over no wire): once every seat of a game is
taken, the body reads the roster (`BrainServer.PartiesFor`, answered from a
copy of the world's party fields) and puts each party of two or more into
ONE squad — the first squad of the bot's team with room for the whole of it
(eight seats to a squad), everyone else keeping the squad `SeatBot` gave
them; a party that fits nowhere stays as seated. A respawning bot with
living party members takes, of the points the usual rule already allows
(forward share and every per-team gate untouched), the one nearest its
party's living centroid, so party mates spawn together [guess; to be checked by
playing]. With an external `BrainHost` the roster is another
process's: the query answers null, said once in the log, and squads and
spawns stay exactly as before.

If bots turn faster or slower than players can, fix `Look` here. The brain
plans its stick movements from these numbers, so wrong numbers make every
bot wrong in the same way. How many bots join
is the body's to say: so many a side, or the game type's whole team. In the
reference game bots arrive when the first person connects to the
game (while they load). A person placed on a team takes a bot's seat
within a second (a dead bot, else the newest); a team left short is
topped up after 10 s, four bots a second.

### 2.10 Rulers: `WorldContext.Rulers.cs`, `RulerTuning.cs`, `BodyHeights.cs`

Each is 1 in a match as big as the numbers were set for, less in a smaller
one, never more. The report and the sandbox print all five at the end.

| Ruler | Measured from | 1 from | For | In code |
|---|---|---|---|---|
| Map | the span of the interest points | 230 m (`pace.map_reference_m`) | how far off something is worth going to | `Scaled(m)`; from an objective's own edge `BySite(site, m)` |
| Gun | the middle rifle (`class: rifle`, `range_m[1]`) | 80 m (`rulers.rifle_reference_m`) | what is a long or a close fight, kit roles | `ByGun(m)`; in a player's own fight `ByGun(a, m)`, by the gun it holds |
| Lives | seconds alive for each death, 20 usual lives assumed first | 60 s (`rulers.life_reference_s`) | moods, what is fresh | `ByLife(s)` |
| Match | `time_left_s` of an objective, where the game sends it | 1200 s (`rulers.match_reference_s`) | what is remembered, what starts late | `ByMatch(s)` |
| Sides | the biggest side, 30 s in | 32 (`rulers.side_reference`) | head counts | `BySide(n)` |

- A setting marked `[ScalesWith(...)]` shrinks with its ruler too, unless the
  game set it for itself under `titles`: that is already right for it.
- `rulers.fire_reach` (0, off): no shot from the feet at someone further off
  than this many times the held gun's range, unless fired on. On for the second game (1.5). Tried
  on the reference game and left off (2026-12-23): shotgun users lost about a tenth of their kills.
- Heights come from the game's `body.eye_m` and `body.chest_m`; without them
  1.6 and 1.2 m.
- Not on a ruler, on purpose: a blast, a reach, how far a footstep carries,
  how near is dangerously close, how far a search looks (`HuntSearchRange`).
- Turn one off with a reference of 0. All off is the brain before them, to the
  shot (checked in the sandbox, 2026-12-23).

### 2.11 Getting about: height, moves, vehicles (2026-12-23)

| What | Code | Tuning, and its off switch |
|---|---|---|
| Fights on more than one floor: leading somebody who rises or falls, reports and heat by floor, what a climb costs | `WorldContext.Height.cs` | `height.enabled` |
| Special moves a game lists | `NavigationSystem.Moves.cs` | `moves.enabled`; `least_saved_m`, `most_saved_m`: how much walking it must save |
| Driving with no objective, how far ahead to look | `VehicleRacingModule.DriveReasons.cs`, `VehicleRacingModule.Handling.cs` | `driving.own_reasons`, `driving.steer_ahead_s` |
| Narrow ways: a driver backs out to where two hulls fit before it gives up, one of two that meet gives way, a hull somebody cannot get by is moved, players on foot walk round a hull (2026-12-25) | `VehicleRacingModule.Clearing.cs` | `driving.clear_the_way` |
| Getting out of a vehicle that is being shot to pieces, each of the crew at its own moment (2026-12-25): the timid at about a third of its health, the bold at an eighth, never for a stray bullet | `VehicleRacingModule.BailOut.cs` | `BrainOptions.BailOutUnderFire` (on) |
| Guns fired from the wheel or the stick | `VehicleRacingModule.WheelGun.cs` | with the two above and below |
| Races | `VehicleRacingModule.Racing.cs`, `RacingLine.cs` | `racing.enabled`; `slow_pace`, `quick_pace` |
| Aircraft | `FlightModule.Flying.cs` | `flying.enabled`; `low_lengths`, `high_lengths` |

Numbers over many seeds: `VEHICLE_SURVEY=12 dotnet
BotBrain.Tests/bin/Release/net10.0/BotBrain.Tests.dll -class
BotBrain.Tests.VehicleSurvey -showliveoutput`.

## 3. Rules for a change

- **No game knowledge in `BotBrain.Core`.** If a behaviour depends on the
  game, the game's body puts a number in the manifest and the brain reads
  it.
- **Use the bot's own random source** (`a.SimRng` during ticks, `a.PersonaRng` at seating, `World._partyRng` for paired party rolls, or keyed `PersonaHash`), never `Random` or the
  clock, so a match with the same seed plays out the same way.
- **Vary by persona, not by constant,** where people differ. A constant
  makes every bot do the same thing at the same moment, which is the most
  visible kind of fake.
- **Record what you add.** If a new decision or belief matters for
  understanding a bot, write it in `World.Recording.cs` and draw it in the
  viewer, or the next tuning pass is blind to it.
- **Watch the cost.** The sandbox prints time per tick by phase. 256 bots
  must stay well inside 33 ms.

## 4. Deploying a change

The brain is a library (`BotBrain.Core`, `BotBrain.Maps`, `BotBrain.Protocol`) and a program that
serves it (`BotBrain.Host`). A body that attaches over the network needs only the host replaced. A
game server that runs the brain in its own process needs the three libraries, built in **Release**:

```sh
dotnet test
dotnet build BotBrain.Host -c Release
```

Build the **project file** of whatever refers to the brain, not a solution that leaves the brain's
projects out: MSBuild builds a reference outside the solution in its default **Debug**
configuration, and an unoptimised brain is several times slower. Check that the
`BotBrain.Core.dll` you deploy is byte for byte the one in `BotBrain.Core/bin/Release/net10.0/`.

If the server is running, do not copy over a file it has loaded. Copy to a
new name in the same folder and rename it over the old one; the running
server keeps the old file and the new one loads at the next start.

## One-way pockets (2026-12-14)

A grid map's links can let a body drop off a ledge into floor it cannot
walk back out of. `GridMap.InOneWayPocket` marks those cells: the main
ground is the largest set of cells that all walk to each other, and a
pocket cell is one the main ground walks to but that cannot walk back. It
is worked out once per map, from the links, when a `World` is made. A map
without links, or a navigation mesh, has none.

Routes never enter a pocket (nothing in one reaches anywhere else), but
the wander, a corner cut, a shove or combat footwork can step off the
edge. `World.KeepOffPockets` (`ShooterModule.Space.cs`, called last in
`ShooterModule.Execute.cs`) refuses any step that would land in a pocket within 0.6 or
1.2 m: it turns the step up to 90° along the edge, or stops. A bot already
in a pocket moves freely. Roam points and camp spots inside pockets are
left out (`EnsureRoamFields`, `EnsureCampPoints`). The sandbox's paths
line counts the refused steps ("steps kept out of one-way pockets").

Measured (the deathmatch level, 31+1, 180 s, seeds 1–6): path failures 198 → 138, enemies
noticed 3245 → 3507, kills 462 → 461, accuracy 30.4 → 30.7%, stuck
recoveries 182 → 217. One frozen bot per affected match is gone (seed 2's
slot 9 stood 150 s in a pocket at (202, 325)). Things that were tried and
dropped: refusing only shoves off ledges (+32% stucks) and stepping out of
the pocket cell (the body cannot leave by the map's own links).

## Rockets at people, and guns by sites (2026-12-15)

After a live match ("they really love rockets and are deadly accurate with them"):

- `PlanRocket` (`ShooterModule.Gear.Throw.cs`) reaches for a launcher at people at
  `RocketAtPeopleMult` (0.5) of the old chance, and at a target moving faster
  than `RocketMovingMs` (2 m/s) at `RocketMovingMult` (0.5) of that again.
  Each shot at a person draws a miss once, when the launcher is raised:
  Gaussian, σ = range × (`RocketMissPerM` 0.025 + `RocketMissNoisePerM` 0.08
  × the persona's AimNoise) in x and y, a third of that in height. The bot
  lines up on the point plus the miss. Rockets at vehicles and
  guns take the same miss (since 2026-12-22), not the rarity.
  All [guess]. Sandbox (the deathmatch level, the reference game's kits as `--gear`, seeds
  1–3): rockets 23 → 9, kills 223 → 222.
- `DefendsNear` (`VehicleRacingModule.Guns.cs`), the "a site we defend is near this gun"
  reason to man a fixed gun, counts only sites whose stance for the bot's
  side is Guard, Hold or Calm. Locked sites (Done) and enemy sites (Take,
  Stop, Locked) no longer count.

## Friendly fire (2026-12-15)

Only in a game whose manifest says teammates can be hurt
(`teams.friendly_fire_share` > 0; the reference game sends its levels'
FriendlyFireDamageMultiplier, 0.5). `ShooterModule.FriendlyFire.cs`:

- **A friend in the line of fire.** When a bot would fire, it checks whether
  a living teammate on foot stands on the line from its eye to the aim point,
  short of the target: within 0.65 m of the line, the line passing below the
  friend's top (1.8 m standing, 1.2 crouched, 0.5 prone). It looks again only
  every `Persona.Reaction` (clamped 0.12–0.6 s), so a friend who steps in
  mid-burst takes rounds. A newly blocked line is fired through by chance
  0.03 + 0.3 × max(0, 0.5 − BurstDiscipline), ×2.5 while panicking, reckless or
  on a tilted night, at most 0.6 [guess, all].
- **Startle reflex shot.** A startle (MindSystem.Tells.cs) lets a round off as the
  gun jumps onto the friend with chance `tells.startle_shot_chance` (0.12) ×
  (1 + max(0, −Composure)), at most 0.6 [guess].
- **Hit by a teammate.** No alert or cover from it: a look at the friend and
  the friendship stings (PerceptionSystem.Looking.cs). This holds in every game.

The body decides what a shot hits. The reference game's bot bullets now hit whoever is first
in the line, teammates included, and the reference game applies its share.
Brain summary line `friendly`.

## Challenge grinders chase the game's awards (2026-12-15)

A bot whose agenda is ChallengeGrinder picks an award from its soldier's
`challenges` (MindSystem.Challenges.cs `ChooseChallenge`). Weight: a career medal
0.25 + 2 × done², a one-match ribbon 1 / (1 + target / 8), times a persona fit
(medics to heals and revives ×3, gearheads to repairs ×3, campers to sniper
×2.5, rushers/breachers/flankers to SMG, shotgun and knife ×2, duelists and
pistol swappers to sidearm ×2.5 …) [guess, all]. What it then does:

| Grind | Play |
|---|---|
| `kills_with` sidearm | the pistol comes out between fights and stays out while it has rounds; out of rounds, the rifle for 30 s |
| `kills_with` melee | rushes in for the knife within 10 m, never gives ground up close |
| `kills_with` frag / `destroy_structures` | throws 1.5× (as the persona's explosives focus did) |
| `kills_with` launcher | rockets at people at twice the old rate (4× the new one) |
| `kills_with` other weapons | the loadout slot carrying that weapon |
| `headshots` | aims 0.3 m higher (the head) |
| `long_kills` | fires out to 1.8 × its usual hold-fire range; a scoped slot |
| `heals`, `revives` / `repairs` | assist / repair scores ×1.6, as before |
| `plant_charges` / `defuse_charges` | charge or defuse scores ×1.8; pushes 1.25× |
| `vehicle_kills` / `turret_kills` | as a vehicle devotee / gun love +0.6 |
| `kills`, `assists` | pushes 1.25× |

The opening loadout slot follows the grind (`LoadoutMind.WantsFor`). A game
that sends no `challenges` keeps the persona's own medic, repair or
explosives focus. The reference game builds the list from its award table
(48 ribbons and 66 medals, minus the ones play can't aim
at and the medals won).

## Dynamic navigation barriers (`NavigationTuning`, 2026-12-15)

`TuningProfile.Navigation` (all `[guess]`):

| Field | Default | Meaning |
|---|---|---|
| `BreachableCostM` | `200` | Equivalent extra route distance applied to barriers linked to a destroyable `ObjectiveId` (`NavArea.Breachable`). |
| `BarrierReplanRadiusM` | `25` | Radius around a newly changed barrier where active foot paths / vehicle routes trigger reroutes. |
| `UrgentDriveRerouteTicks` | `6` | Delay ticks for urgent mid-drive reroute when a dynamic barrier blocks the route. |

## Universal spawn choice & match lifecycle (`LifecycleTuning`, 2026-12-15)

`TuningProfile.Lifecycle` (all `[guess]`):

| Field | Default | Meaning |
|---|---|---|
| `SpawnDefaultWeight` | `3` | Base score weight for standard open spawns. |
| `SpawnVehicleDevoteeMult` | `3.5` | Preference multiplier on `vehicle` spawns for `VehicleDevotee` agendas. |
| `SpawnContestedCautiousMult` | `0.08` | Penalty multiplier on `contested` spawns for `StatProtector` / cautious bots. |
| `SpawnObjectiveProximityBoost` | `1.5` | Score bonus toward active order / team objective proximity. |
| `SpawnPartyProximityBoost` | `0.8` | Score bonus toward living party mates' centroid. |
| `SpawnSquadProximityBoost` | `0.35` | Score bonus toward living squadmates' centroid. |
| `VoteRepeatPenalty` | `0.35` | Multiplier reducing score of repeating the map just played. |
| `VotePartyBoost` | `4.5` | Bonus toward options already picked by party mates in the same world. |
| `VoteDelayMinS` / `VoteDelayMaxS` | `1.0` / `6.0` | Staggered human reply window for `"vote"` choices, seconds. |
| `ReadyDelayMinS` / `ReadyDelayMaxS` | `1.0` / `8.0` | Staggered human reply window for `"ready"` choices, seconds. |
| `RematchDelayMinS` / `RematchDelayMaxS` | `1.0` / `8.0` | Staggered human reply window for `"rematch"` choices, seconds. |
| `RematchBaseDeclineChance` | `0.08` | Baseline chance to decline a rematch and leave (`left_post_match`). |
| `RematchTiredDeclineBonus` | `0.55` | Added decline probability when `SessionCondition` is `Tired` (`logged_off_tired`). |
| `RematchTiltedDeclineBonus` | `0.40` | Added decline probability when `SessionCondition` is `AlreadyTilted`. |
| `RematchPartyFollowBoost` | `0.45` | Correlation push toward matching party mates' stay/decline decision. |

## Enemy-flow awareness, smart sweep & marksman overwatch (`FlowTuning`, 2026-12-15)

No wire change. Gives bots a team-level picture of where enemies are coming from (`ShooterModule.Flow.cs`), eliminates wall-staring and excessive rear-spinning sweeps (`PickFlowGlance`), upgrades marksman overwatch/stance/repositioning (`ShooterModule.Camping.cs`, `ShooterModule.Objectives.cs`), and prevents unreachable-mount / standing-attacker stalls (`VehicleRacingModule.Guns.cs`, `ShooterModule.Skills.cs`, `ShooterModule.Objectives.cs`).

- **Per-team enemy-flow grid (`ShooterModule.Flow.cs`):** Coarse spatial cells (`CellM = 8 m`) per team holding strictly team-known enemy traffic across two decaying layers — `Recent` (`45 s` half-life) and `Habit` (`240 s` half-life) from visible sightings (`SeenWeight = 1.0`), heard gunfire (`HeardWeight = 0.5`), sensor reveals (`SensorWeight = 0.7`), teammate deaths (`DeathWeight = 1.0`), and kills (`KillWeight = 0.5`) — seeded with static approach/route priors (`PriorWeight = 0.2`) before contact. Capturing an objective dampens recent/habit heat near the site (`ObjectiveFlipDampenRadiusM = 65 m`, `ObjectiveFlipDampenFactor = 0.15`) so defenders rotate toward incoming counter-attacks instead of staring back down their own assault route.
- **3D-cached budgeted `FlowView` & resting facing:** Evaluates 24 compass sectors between `[minRange, maxRange]` clamped to weapon/kit reach (`DefaultReachMinM = 60 m`, `DefaultReachMaxM = 150 m`, marksman × `2` up to `150 m`), cached by 3D cell `(team, cx, cy, cz, rangeBucket)` (`CacheZStepM = 3 m`, `CacheTtlS = 5 s`) with `MaxFlowRebuildsPerTick = 8` raycast rebuilds per tick. Used by `LookAround`, `Guard`, `Post`, `Camp`, and `HoldBack` so resting eyes anchor on active enemy flow (`WatchingHotLane` elevates active lane watching to `GazePriority.TaskLook`). Recorded every `RecordIntervalS = 5 s` as Block `19` (`flow`) and streamed live (`LiveInspector`), drawn under the viewer's `#tFlow` overlay.
- **Smart sweep & gaze hygiene:** `PickFlowGlance` weights visible flow sectors (`×2.5`), proximity to center/current scan, or (when flow is absent) open `15 m` lanes/doorways (`WatchDirections = 12`, `LaneReach = 15 m`) and local contacts, preserving `a.SimRng` draw parity on open ground while isolating glance RNG in `FlowFloat` (`FlowDraws`). Every candidate glance must pass `WallClearAt(..., WallClearanceM = 3 m)`, and rear sectors (`> 120°`) are gated by `IsRearOpen` (allowed only when no teammate is within `RearMateRadiusM = 25 m` behind, enemy flow heat lies behind, or rear damage/near-miss occurred within `RearThreatWindowS = 10 s`). `checks_behind` is unified in `ShooterModule.Execute.cs` (widened to `10–25 s` [guess] with `IsRearOpen` + `WallClearAt`) and removed from `Post`, while `Rubberneck` is demoted to `GazePriority.QuirkGlance` with `RubberneckCooldownS = 6 s` and `WallClearAt` wall-rejection.
- **Marksman overwatch & Part E stall guards:** `OverwatchSpotScore` scores perches for `60–150 m` flow visibility, attacking-marksman LOS onto the target objective, chest-height peek cover (`CoverRayM = 3 m`), and avoids heavy enemy-habit traffic; `ApplyOverwatchStance` selects prone (`ProneEyeRatio = 0.25`) or crouch (`CrouchEyeRatio = 0.68`) when sight to the target/lane holds; campers/overwatches reposition after `2–3` kills or when hit (`OverwatchShiftKillsMin..Max`, `OverwatchRescoreS = 45 s`, `OverwatchShiftDeg = 60°`). Unreachable `Mount` walks abort after `MountStallTimeoutS = 8 s` without `MountProgressDeltaM = 1.5 m` progress (`MountBanS = 30 s` cooldown), and stalled `Goal.Objective` attackers fall back to `WayOffReaches` (`3.0 m` tier) and direct A* or temporary site skip (`NoRouteObjectiveUntil`).

`TuningProfile.Flow` (`FlowTuning`, all `[guess]`):

| Field | Default | Meaning |
|---|---|---|
| `CellM` | `8` | Flow grid cell edge size, metres. |
| `RecentHalfLifeS` / `HabitHalfLifeS` | `45` / `240` | Exponential decay half-lives for recent combat vs. habitual routes, seconds. |
| `SeenWeight` / `HeardWeight` / `SensorWeight` / `DeathWeight` / `KillWeight` | `1.0` / `0.5` / `0.7` / `1.0` / `0.5` | Weights added per team-known enemy event. |
| `PriorWeight` | `0.2` | Seed weight along objective/repair/front route priors before contact. |
| `ObjectiveFlipDampenRadiusM` / `ObjectiveFlipDampenFactor` | `65` / `0.15` | Radius and multiplier dampening old heat around newly captured objectives. |
| `CacheTtlS` / `CacheZStepM` / `MaxFlowRebuildsPerTick` | `5` / `3` / `8` | 3D `FlowView` cache lifetime, vertical quantization, and per-tick raycast cap. |
| `DefaultReachMinM` / `DefaultReachMaxM` / `MarksmanReachMult` / `MarksmanReachMaxM` | `60` / `150` / `2` / `150` | Weapon-reach clamp bounds and marksman multiplier for `AgentFlowReach`. |
| `WallClearanceM` / `GlanceSaccadeRad` | `3` / `0.15` | Minimum wall clearance for glances/rubbernecks, and saccade jitter radians. |
| `RearMateRadiusM` / `RearThreatWindowS` / `ChecksBehindMinS`..`MaxS` | `25` / `10` / `10`..`25` | Rear-open mate guard, rear threat memory window, and `checks_behind` cadence. |
| `RubberneckCooldownS` | `6` | Minimum seconds between ambient rubberneck turns per bot. |
| `OverwatchMinM` / `OverwatchMaxM` / `OverwatchRescoreS` / `OverwatchShiftDeg` | `60` / `150` / `45` / `60` | Marksman overwatch distance band and bearing-shift rescore cadence. |
| `CrouchEyeRatio` / `ProneEyeRatio` / `CoverRayM` / `OverwatchShiftKillsMin`..`Max` | `0.68` / `0.25` / `3` / `2`..`3` | Overwatch stance eye ratios, chest-cover probe distance, and kill reposition count. |
| `MountStallTimeoutS` / `MountBanS` / `MountProgressDeltaM` | `8` / `30` / `1.5` | Abort timeout, cooldown ban, and progress delta for unreachable `Mount` walks. |

## Attack commitment under fire (`CommitTuning`, 2026-12-16)

No wire change. Fixes objective-play stalls where attackers stopped short of consoles under distant fire, dropped plants/defuses on sight of distant enemies, ignored smoke/flash/room-clear cues, or locked out an entire team after one bot wedged:

- **A job begun is finished** (`commit.finish_work`, on; `FinishesWork`, `AtWork`, 2026-12-29). A bot with interact held at an objective to take or stop, or on a structure's charge, goes on until it is done, whoever turns up or shoots. It tells its side of the enemy, looks at them, and decides again the tick the work ends, so it fights at once. No cover, grenade, kit or half-shut line takes it off (`HandsFull`); only the game not taking the work does, after 12 s. On the way there nothing has changed. The bail rules below count only with it off.
- **Stick plant/defuse & refusal isolation (`ShooterModule.Decision.cs`, `ShooterModule.Objectives.cs`):** `StickInteract` keeps a worker holding `Interact` on `Stance.Take`/`Stop` against distant/occluded enemies or when teammates cover within `StickCoverRadiusM` (`12 m`), while keeping crouch/prone alert posture and glancing toward `StickThreatPoint`. Workers bail immediately to `Goal.Engage` when an enemy closes inside `StickBailRangeM` (`12 m`, persona-scaled `9–18 m`), deals fresh damage (`<= 1.2 s`) dropping health below `StickBailHealth` (`0.55`), fires in clear LOF without cover teammates, or when an uncovered `StatPadder`/`StatProtector` spots an enemy. Single-bot `GiveUpWorkSeconds` sets only a personal `InteractCooldownUntil`; `_refused` team-wide lockout requires `RefuseDistinctWorkers` (`2`) distinct workers within `RefuseWindowS` (`60 s`).
- **Broadened push cues & coordinated wave entry (`ShooterModule.Pushes.cs`, `ShooterModule.Gear.Throw.cs`, `PerceptionSystem.Looking.cs`, `ShooterModule.Suppression.cs`):** Four triggers set distance-scaled `PushCueUntil` (`Clamp(dist / 3.5 + 3, 6, 14) s`): friendly ordnance (`blast`/`blind`/`gas`), friendly `smoke` clouds/throws (`SmokeSurgeRadiusM = 25 m`, `SmokeSurgeBehindM = 10 m`), teammate kills within `KillCueSiteRadiusM` (`20 m`) of a `Take` site (`KillCueHearM = 45 m`), and 1 Hz `ConsiderWavePush` when `>= 3` attackers are staged `12–60 m` outside an empty `Take` site for `WaveStallS` (`6 s`, `25 s` wave cooldown via `_lastWavePushAt`). Throwers follow their own throws (`0.75 + 0.20 * Boldness`). Active pushes suppress `ConsiderGun`, `VeteranBreakOff` / pinning unless health `< 0.30`, and sprint down to `4 m`. `IsOverwatchOnly` excludes `Camper`, `StatPadder`, `BacklineDuelist`, `StatProtector`, and `Marksman` kits.
- **Going in together behind a grenade** (`CommitTuning.PushTogether`, `PushTogetherSmoke`; **off by default**, 2026-12-27): when fewer than so many of those waiting within `PushTogetherM` 45 m would follow a blast or a cloud, the most willing go with them. Built, measured and left off: over eight paired matches no more thrown blasts were followed up (better in three, worse in five), and the attackers worked 20-60% less at their objectives. Why is not known.
- **Assault advance & cover-the-planter (`ShooterModule.Skills.cs`, `ShooterModule.Objectives.cs`):** Replaces binary mute `RusherDriving` with `AssaultAdvancing`: attackers that are `Pushing(a)`, `InSmokeSurge`, or `Rush` within `AssaultEngageRadiusM` (`45 m`) keep firing (`Goal.Engage`) while biasing `FightMove` along the objective flow field (`AssaultAdvanceBias = 1.25`), suppressing the `< 6 m` backpedal and `PreferredRange` standoff; `ShouldBypassSideSkirmish` lets `Rush`/`Breacher` pushers within `15 m` of an unworked console run onto it while hip-firing at distant (`> 20 m` off-line) skirmishers. When `someoneElse` is working a site, up to `CoverPlanterMax` (`2`) nearby attackers within `15 m` hold tight `4–9 m` flow-facing cover posts (`CoveringPlanter`) ready to step onto the console immediately. Low-Skill (`<= -0.5`) bots get `LowSkillSitePullBonus` (`0.25`) and `LowSkillPushBonus` (`0.15`) to keep the support rail `>= 1.0×`.
- **Diagnostics (`BrainStats.cs`):** Breaks down `PushCues` into `PushOrdnance`/`PushSmoke`/`PushKill`/`PushWave` plus `InteractStuck`, `InteractBailed`, and `AssaultAdvanceTicks` (`commit` summary line).

Sandbox verification (a sabotage level, 600 s, seed 1, `63+1`, live kits, Before -> After): `A` & `B` locked + **`C` armed and attackers won at `583 s`** (`C` opened at `134 s` vs `547 s`; `38` player-seconds `< 10 m` of `C` vs `0 s`); `M5` unfollowed bursts `< 20 s` dropped **`87.5% -> 50.0%`**; `M4` manner `< 10 m` **`rush 1.5% > middle 0.7% > hang-back 0.1%`**; attackers `< 10 m` on takeable objective working **`6.4% -> 12.7%`**; low/middle support rail **`4.37×`** (`>= 1.0×`). Deathmatch level baseline (`180 s`, seed 1, `31+1`): `91` kills, `36.9%` accuracy, `15%` still, `43` stucks (unchanged), `1.793 ms/tick`.

`TuningProfile.Commit` (`CommitTuning`, all `[guess]`):

| Field | Default | Meaning |
|---|---|---|
| `FinishWork` | `true` | Work begun is finished before a fight; off: the `Stick*` numbers below decide, and a charge is let go at once. |
| `StickBailRangeM` / `StickBailRangeBoldDeltaM` | `12` / `1.5` | Base enemy bail distance while interacting and boldness reduction per unit. |
| `StickBailRangeMinM` / `StickBailRangeMaxM` | `9` / `18` | Clamp bounds for dynamic stick-interact bail distance, metres. |
| `StickRecentHitWindowS` / `StickBailHealth` / `StickCoverRadiusM` | `1.2` / `0.55` / `12` | Recent-damage window, health bail threshold, and covering-teammate radius. |
| `RefuseDistinctWorkers` / `RefuseWindowS` | `2` / `60` | Distinct failed workers within window required before team-wide `_refused` lockout. |
| `CueAreaM` / `CueHearM` | `18` / `80` | Site radius for ordnance/smoke push cues and attacker hearing reach, metres. |
| `SelfThrowFollowBase` / `SelfThrowFollowBold` | `0.75` / `0.20` | Probability base and boldness weight for throwers following their own throw. |
| `KillCueSiteRadiusM` / `KillCueHearM` | `20` / `45` | Defender-death radius from a `Take` site and attacker hearing reach for kill push cues. |
| `WaveMinStaged` / `WaveStagedMinM`..`MaxM` / `WaveInsideClearM` | `3` / `12`..`60` / `10` | Minimum staged attackers, staging ring, and inner-clear check for wave pushes. |
| `WaveStallS` / `WaveCooldownS` / `WavePusherMin`..`Max` | `6` / `25` / `2`..`4` | Stall duration, wave cooldown, and synchronized wave pusher count. |
| `SmokeSurgeRadiusM` / `SmokeSurgeBehindM` | `25` / `10` | Site radius and friendly-smoke proximity for smoke-cover surge cues. |
| `PushMinS`..`MaxS` / `PushSpeedMps` / `PushPadS` | `6`..`14` / `3.5` / `3` | Distance-scaled push window `Clamp(dist / PushSpeedMps + PushPadS, Min, Max)`. |
| `PushBreakOffHealth` / `PushSprintStopM` | `0.30` / `4` | Health threshold below which pushers may break off, and sprint cut-off radius. |
| `AssaultEngageRadiusM` / `AssaultAdvanceBias` | `45` / `1.25` | `Rush` assault-advance radius from `Take` site and forward flow bias in `Engage`. |
| `AssaultBypassSiteDistM` / `AssaultBypassSideDistM` | `15` / `20` | Max console distance and min off-line enemy offset to bypass side skirmishes. |
| `CoverPlanterRangeM` / `CoverPlanterMax` / `CoverPlanterInnerM`..`OuterM` | `15` / `2` / `4`..`9` | Range, max backups, and cover-ring bounds around an active planter. |
| `LowSkillSitePullBonus` / `LowSkillPushBonus` | `0.25` / `0.15` | Objective pull and push-cue bonuses for low-Skill (`<= -0.5`) bots. |

## Vertical & non-walk traversal (`TraversalTuning`, 2026-12-16)

Additive protocol: `EntityFlags` `Climbing`/`Swimming`/`Parachuting`, `MoveSpec` traversal speeds, `vault`/`climb` actions, `.bbmap` areas 7–9, `.bbrec` block 20. Brain `NavigationSystem.Traversal.cs`; map areas and costs in ATTACH-PROTOCOL 9.2.

- **Canopy (`RunParachute`).** Under `Parachuting` the goal waits and no new decision is made. A landing zone is picked once per drop inside the glide footprint (radius = height ÷ descent × glide, from the manifest's speeds, else `FallbackGlideRatio` × height) and looked at again every `LzReviewS`; dropped for a new one when its score falls by `LzCompromisedDrop`. Score: minus `LzHeatWeight` × the team's enemy-flow heat h/(1+h), minus `LzSeenWeight` for each known enemy within `LzEnemyRangeM` that sees it (up to six), plus `LzCoverBonus` for a spot within `LzCoverRadiusM` out of the threat's sight, minus the role's misfit (rushers/breachers `RusherLand*`, marksmen/campers `MarksmanLand*` plus height, others `DefaultLand*`; supports lose `LzMatesWeight` per 15 m from their nearest mate), minus `LzSteerCostPerM` a metre. It turns to the likely threat (flow bearing, else the nearest known enemy, else the objective) early enough, at its own turn rate, to be facing it for the last `LandReadyS`.
- **Ladders (`RunLadder`, `ApproachLadder`).** A route over a ladder link is queued for within `LadderQueueM` of its foot: nobody going the other way, at most `LadderMaxClimbers` going this way, the next `LadderSpacingM` behind; the nearer of two at the foot goes first. After `LadderWaitMaxS` it gives the ladder up for `LadderAvoidS` and decides again. On the rungs: stick forward up, back down, no gun. Hit within `LadderBailNearFootM` of the foot or below `LadderBailHealth`, it lets go (a jump, where the game has one), keeps off ladders for `LadderBailCooldownS` and takes cover from its attacker.
- **Vaults (`ConsiderVault`).** Within `VaultReachM` of a vault link on its route, facing within `VaultFacingDeg`, it presses `vault` (no more than once per `VaultCooldownS`; aim, crouch and prone off for `VaultBusyS`). Rushers, flankers and breachers go straight over; campers, marksmen and the unaggressive (`Aggression` < 0.35) hold crouched behind it up to `VaultHesitateMaxS` while the far side's heat is at least `VaultHotHeat`.
- **Swimming (`RunSwim`).** No fire, aim, reload, crouch, prone, sprint, melee, gear or interact in the water. Hit within `SwimUnderFireS`, it makes for the nearest dry floor within `SwimShoreSearchM`, a shore away from the shooter counting nearer. A straight walk from dry land never enters water (`NavMap.StraightWalk`): the route decides whether to swim.

Measured in `BrainStats` (`traversal` line: canopy landings and metres steered, ladder climbs/bails/give-ups/queued ticks, vaults and hesitant ticks, swimming ticks and shore escapes) and recorded in block 20.

`TuningProfile.Traversal` (`TraversalTuning`, all `[guess]`):

| Field | Default | Meaning |
|---|---|---|
| `DropCost` / `JumpCost` / `VaultCost` / `LadderCost` / `SwimCost` | `1.2` / `1.6` / `1.4` / `2.4` / `3.2` | Route length multiplier through each area (floor 1). A world with these defaults and no gate uses the map's own filter. |
| `AllowLadders` / `AllowSwimming` | `true` / `true` | Off: no route uses that area. (Vaults are off for a game without the `vault` action.) |
| `FallbackGlideRatio` / `FallbackDescentMS` | `1.15` / `5.5` | Footprint radius per metre of height, and descent rate, when the game gives no canopy speeds. |
| `LzReviewS` / `LzCompromisedDrop` | `2` / `1.5` | How often the landing zone is re-scored, and the score drop that makes it pick again. |
| `RusherLandMinM`..`MaxM` / `MarksmanLandMinM`..`MaxM` / `DefaultLandMinM`..`MaxM` | `15`..`30` / `45`..`80` / `20`..`45` | Each role's distance band round the objective. |
| `LzCoverRadiusM` / `LzEnemyRangeM` / `LandReadyS` | `8` / `120` / `2` | Cover reach round a landing zone, enemies that count, seconds facing the threat before touchdown. |
| `LzHeatWeight` / `LzSeenWeight` / `LzCoverBonus` / `LzRoleWeight` / `LzMatesWeight` / `LzSteerCostPerM` | `3` / `2.5` / `1.5` / `1` / `1` / `0.01` | Landing-zone score weights. |
| `LadderMaxClimbers` / `LadderSpacingM` / `LadderQueueM` | `2` / `2.2` / `2.5` | Climbers one way at once, gap behind the first, queueing reach. |
| `LadderWaitMaxS` / `LadderAvoidS` | `4` / `20` | Longest wait at a busy ladder, and how long it is then left. |
| `LadderBailNearFootM` / `LadderBailHealth` / `LadderBailCooldownS` | `2.5` / `0.45` / `6` | Bail-out when hit on the rungs. |
| `VaultReachM` / `VaultFacingDeg` / `VaultCooldownS` / `VaultBusyS` | `1.3` / `35` / `1.5` / `0.9` | The vault press. |
| `VaultHotHeat` / `VaultHesitateMaxS` | `0.6` / `3` | The cautious hold behind hot cover. |
| `SwimUnderFireS` / `SwimShoreSearchM` | `3` / `25` | Shore escape under fire. |
| `FallbackClimbMS` / `FallbackSwimMS` | `2.2` / `2.4` | Speeds assumed when the game gives none (reference; bodies use their own). |
| `RecordIntervalS` | `1` | Block 20's period. |

## Soft concealment & foliage occlusion (`ConcealmentTuning`, 2026-12-16)

`.bbmap` v5 and `.bbrec` block `22`; no wire change. On maps without a `ConcealmentMap`, `Look()` and `FoliageSight()` take a zero-allocation fast-path no-op.

- **Beer-Lambert foliage attenuation & posture (`BotBrain.Maps/ConcealmentMap.cs`, `PerceptionSystem.Looking.cs`):** Parallel `Look()` casts solid `LineOfSight` to posture-scaled chest/head heights (`Prone` at `0.35 m`, `Crouched` at `0.85 m` / `1.05 m`, standing at `1.20 m` / `1.55 m`) and evaluates `RayTransmittance` ($T = e^{-\sum \sigma_i \Delta L_i}$, taking the clearer of chest and head). Standing enemies in `1.0 m` tall grass protrude cleanly while prone stationary enemies disappear.
- **Breakthroughs & partial awareness:** Point-blank distance (`< 4.5 m`) reveals linearly; firing (`Firing` flag or `_shotAt` within `1.4 s`) floors transmittance to `0.65`; sprinting/jogging (`> 2.2 m/s`) scales optical depth by `0.55`; active squad entity/point pings floor transmittance to `0.30`. Below `OpaqueThreshold` (`0.15`), passive sight is blocked (`ConcealedLost` latched on `Visible -> Lost`); partial brush (`0.15..0.95`) slows awareness buildup (`1 / Clamp(t, 0.20, 1.0)`).
- **Loose bush suppression & soft-vs-hard cover (`ShooterModule.Skills.cs`, `ShooterModule.Camping.cs`, `ShooterModule.Objectives.cs`, `ShooterModule.Suppression.cs`):** Aggressive/non-marksman bots whose target vanished into opaque foliage (or fired inside opaque foliage within `45 m`) fire a short loose burst (`1.5–3.0 s`, `±3.5°` scatter via `PersonaHash`) at the **frozen last-seen spot** without tracking silent crawls. Marksmen/campers/flankers score `ConcealmentSpotBonus` (`+0.45`) for crouch/prone foliage cover with clear outward sight (`>= 0.45`), while taking hits inside foliage breaks immediately to solid wall cover (`FindCover` expanded out to `12 m`).

`TuningProfile.Concealment` (`ConcealmentTuning`, all `[guess]`):

| Field | Default | Meaning |
|---|---|---|
| `OpaqueThreshold` | `0.15` | Transmittance below which passive sight is blocked. |
| `CloseRevealM` | `4.5` | Distance within which foliage reveals linearly up to 1.0. |
| `MuzzleRevealS` / `MuzzleMinTransmittance` | `1.4` / `0.65` | Muzzle-flash reveal duration (s) and transmittance floor while firing. |
| `MoveSpeedMps` / `MoveOpticalScale` | `2.2` / `0.55` | Speed threshold for movement breakthrough and optical-depth scale. |
| `SpottedMinTransmittance` / `SpottedWindowS` | `0.30` / `8.0` | Transmittance floor and recency window for squad-pinged targets. |
| `PartialClampMin` | `0.20` | Minimum transmittance divisor slowing awareness buildup in partial brush. |
| `ProneChestHeight` / `CrouchChestHeight` / `CrouchHeadHeight` | `0.35` / `0.85` / `1.05` | Posture sample heights above ground, metres. |
| `CrouchAimHeight` / `ProneAimHeight`, `CrouchGunHeight` / `ProneGunHeight` (constants, `PerceptionSystem.Posture.cs`) | `0.8` / `0.22`, `1.1` / `0.35` | Where a fight aims on a low body, and where a low bot's gun is, metres. |
| `BushSuppressRangeM` / `BushSuppressMinS`..`MaxS` / `BushSuppressScatterDeg` | `45` / `1.5`..`3.0` / `3.5` | Max range, burst duration range (s), and aim scatter (deg) for loose bush suppression. |
| `BushSuppressMinAggression` | `0.40` | Minimum aggression for generalist riflemen to suppress bushes. |
| `ConcealmentBonus` / `OutwardMinTransmittance` / `OutwardProbeM` | `0.45` / `0.45` / `20` | Max camp/post/overwatch bonus, outward sight floor, and probe distance (m). |

## Non-verbal tactical pings & callouts (`CalloutTuning`, 2026-12-16)

Brain, Sandbox harness and `CalloutTests` (2026-12-16); `.bbrec` block `21` `callouts`, `BrainStats` `callouts` counters, and `callout_note` in thought block `15`. Bodies opt into outbound `CommandKind.Callout` commands by listing snake_case names in `Manifest.Callouts`; bodies with null/empty `Manifest.Callouts` receive zero `CommandKind.Callout` commands while still honoring inbound `EventKind.Callout` events.

- **Outbound bot callouts (`CalloutSystem.cs`):** Legal perception only (`SpotEnemy` on `Awareness >= 0.75` or `SeesVehicle` for vehicles, turrets, snipers `> 40 m`, flankers `> 20 m`, suppressed `< 10 m`), per-bot `8–16 s` cooldown, `10 s` team target dedup on `SpotEnemy`, `35 m / 4 s` local radio bubble cap, downed `NeedRevive` after `1.2–3.0 s`, hurt `NeedHeal` (`< 45%` HP), `NeedRepair` (`< 65%` vehicle HP or damaged structure), `NeedAmmo` (dry weapon), `NeedPickup` (`> 70 m` from objective near moving transport), and delayed `Thanks` (`0.6–1.6 s`) after revive/heal/repair/pickup.
- **Inbound reactions & anti-swarming:** Fixed-capacity `64`-entry zero-GC ring ledger assigns at most `1–2` nearest willing responders (`1` for `NeedPickup`/`NeedAmmo`, `2–3` for `AttackMark`/`DefendMark`), boosting human callers (`HumanPriority = 1.6×`) and `Friend`/`Respect` buddies with a `0.35–1.1 s` reaction delay while strongly filtering out `LoneWolf` responders on distant non-emergency pings. `SpotEnemy` freezes coordinates at callout time (never wallhack-tracks relocated targets after expiry), feeds `World.Flow` + glances, and speeds `Noticing` only within `8 m` of the spotted point. `NeedPickup` pauses a nearby bot APC driver (`4.5–7.0 s`) unless seats are full or the vehicle takes lethal AT fire. `Thanks` and answered requests boost `World.Relations` (`Friend`/`Respect`) and trigger safe `World.Gestures` crouch-nods.

`TuningProfile.Callouts` (`CalloutTuning`, all `[guess]`):

| Field | Default | Meaning |
|---|---|---|
| `CooldownMinS` / `CooldownMaxS` | `8` / `16` | Per-bot outbound callout cooldown range scaled by persona teamplay, s. |
| `SpotDedupS` / `BubbleRadiusM` / `BubbleIntervalS` | `10` / `35` / `4` | Team `SpotEnemy` target dedup window (s) and non-spot radio bubble radius/interval. |
| `SpotAwarenessMin` / `SpotSniperMinM` / `SpotFlankMinM` / `SpotPointBlankM` | `0.75` / `40` / `20` / `10` | Minimum noticing awareness, sniper/flank range gates, and point-blank suppression, m. |
| `NeedHealBelow` / `NeedHealRangeM` / `NeedReviveRangeM` | `0.45` / `30` / `45` | Health share trigger and nearest medic/human proximity checks, m. |
| `NeedReviveDelayMinS`..`MaxS` / `ThanksDelayMinS`..`MaxS` | `1.2`..`3.0` / `0.6`..`1.6` | Human-like delay before calling `NeedRevive` or `Thanks`, s. |
| `NeedRepairVehicleBelow` / `NeedRepairRangeM` / `NeedAmmoRangeM` | `0.65` / `40` / `25` | Vehicle HP repair threshold and teammate proximity gates, m. |
| `NeedPickupObjectiveMinM` / `NeedPickupTransportRangeM` | `70` / `40` | Min objective distance and passing transport radius for `NeedPickup`, m. |
| `ThanksHealDelta` / `ThanksChanceHuman` / `ThanksChanceBot` | `0.20` / `0.85` / `0.60` | Health restoration share for automatic thanks and emit probabilities. |
| `HumanPriority` / `ReactionDelayMinS`..`MaxS` | `1.6` / `0.35`..`1.1` | Scoring multiplier for `EntityFlags.Human` callers and responder reaction delay, s. |
| `MaxRequestResponders` / `MaxMarkResponders` | `2` / `3` | Hard anti-swarming cap on claimed bots per request or tactical mark. |
| `SpotTtlS` / `SpotGlanceRangeM` / `SpotGlanceDurationS` / `SpotFlowWeight` | `10` / `65` / `1.8` / `2.4` | Spot lifetime, teammate glance distance/duration, and `World.Flow` heat injection. |
| `SpotRelocateToleranceM` / `SpotNoticeMult` | `8` / `0.55` | Radius around frozen spot granting faster noticing (prevents wallhack tracking). |
| `HealReviveRangeM` / `HealReviveTtlS` / `AssistBoost` / `AssistOverflowDampen` | `50` / `14` / `2.6` / `0.12` | Inbound heal/revive range, ledger TTL, claimed score boost, and overflow dampen. |
| `RepairRangeM` / `RepairTtlS` / `RepairBoost` / `RepairOverflowDampen` | `45` / `16` / `2.8` / `0.18` | Inbound repair range, ledger TTL, claimed score boost, and overflow dampen. |
| `PickupRangeM` / `PickupPauseMinS`..`MaxS` / `PickupAbortDamage` / `PickupAbortHealthBelow` | `55` / `4.5`..`7.0` / `25` / `0.45` | APC pickup pause hail radius, stop window, and lethal AT fire abort thresholds. |
| `AmmoRangeM` / `AmmoTtlS` / `MarkRangeM` / `MarkTtlMinS`..`MaxS` / `MarkScoreBoost` | `35` / `14` / `65` / `15`..`25` / `1.15` | Ammo carrier and `AttackMark`/`DefendMark` responder bounds and TTLs. |
| `ThanksFriend` / `ThanksRespect` / `AnswerFriend` / `AnswerRespect` / `ThanksNodChance` | `0.08` / `0.05` / `0.10` / `0.04` / `0.45` | `World.Relations` gains on `Thanks` and answered requests, plus safe nod chance. |

## Route storms, repair trips, objective switches and vehicle routes (2026-12-21)

From the 2026-12-21 simulation round. No wire change, no new tuning fields; the constants are `[guess]` and live where named.

- **Route search backoff (`ShooterModule.Roaming.cs` `RouteTo`, `RouteHeldBack`, `NoteRouteFailed`).** A failed search for a leg is not repeated for that leg from about the same spot for `RouteBackoffFirst` 1 s, doubling with each failure in a row to `RouteBackoffMax` 30 s. Three failures in a row (`RouteCutOffStreak`) from within `RouteBackoffMove` 6 m read as a bot with no way off its spot: it searches no leg until it moves 6 m or the wait ends. A leg within `RouteSameLeg` 4 m is the same leg. A held-back ask returns "no route" at once, as a failed search would, so every caller's own fallback still runs.
- **Objective walks (`ShooterModule.Skills.cs`).** A bot whose objective's own flow field has no walk from where it stands skips the search (`RouteNoWalk`) and takes the existing no-route fallback.
- **Per-side reachability log (`ShooterModule.Objectives.cs` `SideReach`).** Each objective's report line now ends with `walked to from spawns: team 0 a/b, team 1 c/d (n with no floor)`, from each spawn point's floor (the mesh within 4 m of its own height, else the floor under it).
- **Repair stands and no-route memory (`ShooterModule.Armour.cs` `VehicleStand`, `ShooterModule.Gear.cs` `NoteRepairNoRoute`).** A vehicle's repair stand is outside its hull's box (length and width from `drive`, turned with the vehicle; a fixed one counts as half its reach across), within reach, on floor that `Connected` says joins the map, nearest the bot's side first, down to `FixedGunBelow` 6 m below a fixed one's origin (`RepairStandBelow` 3 m for a moving one). It is worked out once and kept while the vehicle stays within 1 m. A repair site with no route is left alone for `RepairNoRouteFirstS` 10 s, then ×`RepairNoRouteGrowth` 3 each time running, to `RepairNoRouteMaxS` 90 s. Four sites are remembered at once; before, one slot let a bot alternate between two unreachable vehicles every 10 s.
- **Objective switches (`ShooterModule.Objectives.cs` `ReviewSite`).** A review prompted by news about another objective keeps the bot's own objective unless the new pick is more urgent for its role (`RoleWeight`: Stop 3 > Guard 1.6 > Hold/Take 1) or is an order. The 35–70 s recheck moves it to an equally urgent one only `SiteDriftShare` 0.25 of the time, plus `SiteDriftFollows` 0.3 × `Follows` (a keyed draw, `HabitFloat`). A first pick (a new role) no longer counts as a switch. Stats: `SiteStays`.
- **Mounting from another floor (`VehicleRacingModule.Guns.cs` `ConsiderGun`).** A gun is not walked to when the only stand in reach is more than `FixedGunBelow` (fixed) or 3 m (moving) above or below it (`MountsOtherFloor`).
- **Vehicle routes against solid things (`BotBrain.Maps/GridMap.cs` `VehicleRoute`, `FirstSolidOnRoute`).** Each route leg is cast at bumper height (0.7 m over the ground) down its middle. Where it meets the level's collision, or a 2 m leg climbs or drops more than `tan(22°)` × its length + 0.3 m, the floor within the half width + `VehicleSolidMargin` 1.5 m of that point is avoided, and the route is searched again, up to `VehicleRouteRounds` 6 times. The points met are marked on the map for every later route of that width (`MarkVehicleStuck`, on the brain's thread, at collect time). The walkers' mesh crosses thin things a hull cannot: a 35 m diagonal fence at one level's gate wedged drivers again and again. Casting the hull's edges as well was tried: it found 500–650 "solid" points a match, from walls the body slides along, and bent every later route.
- **The hull's ground probe (`BotBrain.Maps/GroundVehicle.cs` `Off`).** Each test point's ground is probed from its own nav-floor height, not the vehicle middle's. Where the collision probe falls through a seam to more than 0.5 m under the nav floor, the nav floor is used. Before, a bank of more than about 21° (a gate) and a seam in a bridge (another level) stopped hulls dead on routes the planner allowed. This is shared body code: a game whose body uses it gets it at its next build.
- **Stalls.** The worst-tick line gives the tick's compile time (`compiling code`), and the `stalls` line counts slow ticks that were mostly compiling. The first spawn wave's 0.45–0.96 s tick is first-use compilation (570 of 674 ms on Panama), not brain work; a second match in the same process has no such tick. Since 2026-12-25 a host compiles the brain before it listens (`BrainWarmup.cs`), in about a second; a first match with 255 bots then had its slowest tick at 35–52 ms instead of 261–301. `--no-warmup` leaves it out.

## Feelings, tastes and own business (`FeelingsTuning`, 2026-12-21)

`MindSystem.Feelings.cs`, tuning `individuality.feelings`; `enabled: false` there
gives the brain as it was before. All sizes are [guess]. All draws are keyed
hashes, never `SimRng`, except the ordinary roll inside `ConsiderCamping`.

Why it exists: in 72 recorded sandbox matches a bot's archetype explained
about 9% of how it differed from the others of its side and role. With an
objective to play, a bot never roamed, and the camping, wide routes, favourite
spots, pauses and own pace were nearly all reached only from roaming.

- **Feelings.** Anger, fear and pride, 0 to 1, rise with deaths (more from the
  same killer), a teammate falling within 15 m, near misses, kills,
  objectives won or lost and being revived, and halve every 18–50 s or so.
  `TemperamentOf` says how strongly a persona takes each: low `Composure`
  angers, low `Nerve` scares. Anger drives a hot-headed player on and a
  composed one back.
- **What they do.** A push or fright of `shift_at` moves `MannerNow` and
  `BandNow` one step (a camper that snaps comes out; a rusher that has had
  enough hangs back) until it fades to `shift_end_at`. Use those two, not
  `MannerOf`/`BandOf`, for anything a bot does now: the latter are only its
  own nature. Chase, hunt, push, camp, ducking and pace lean with
  `FeltDrive` as well.
- **Tastes.** A stable like or dislike per bot for hunting, chasing, camping
  and objectives (`taste_spread`), and for particular objectives
  (`site_taste_spread`).
- **The walk to work.** More than `own_walk_from_m` from its objective, with
  nothing pressing, a bot walks at its own pace, on its own side of the way,
  with its own habits and stops. Its eyes stay on the way ahead: when they
  followed the lean, bots noticed enemies late.
- **Own business.** On such a walk an independent player (`Independence`)
  may go off roaming for 30–75 s, at most `errand_team_share` of a side at once,
  never against an order it heeds or with a claim to stop. One with
  `Camper` at or over `camper_at` looks for a spot by its objective instead.
- **Far hunts.** `FarHuntShare`: how much of a hunt far from its objective is
  left, 0.2 (medic, breacher) to 0.9 (menace); it was 0.35 for all.

- **Others have it in hand.** An errand, a camp search and the larger far-hunt
  share all wait for `CrewHasIt`: `crew_at_least` others, and `crew_share` of
  those sent, on the objective. Without it, held-out matches lost 39% of their
  time at work on objectives.

**Too much fear makes everyone the same.** The first sizes had medics
frightened for half the match, and nobody pushed. Check the `feelings` line
in the match summary: pushes and frights should come out about even.

## Match goals, plans and fighting styles (`PlansTuning`, 2026-12-21)

`ShooterModule.Plans.cs`, `ShooterModule.FightStyles.cs`, `Character.cs`, tuning
`individuality.plans`; `enabled: false` there gives the brain as it was
before. All sizes are [guess]. All draws are keyed hashes, never `SimRng`.

A bot's goals come in three layers:

1. **What it wants from the match**, in two parts since V2-C, drawn once in `DrawAgenda`:
   - **What it is there for** (`MatchMotivation`, eight that make sense in any
     game: to win, top the board, settle a grudge...), by who it is:
     `AgendaSystem.Weigh`.
   - **The job it gives itself**, if any (`ShooterModule.Roles.cs`: raider, watchdog,
     fixer, strategist, backline duelist, vehicle devotee). The kind of game picks it and
     hands the mind a `JobLean`: how it attacks and defends, what it would rather do.
     The mind never asks which job it is. Beside a job the motive counts half.
     Another kind of game sets `MindSystem.JobFor` to its own.

   `MatchAgenda`, one name of fourteen, is what recordings and reports show: the
   job where there is one, else the motive. Base weights: `goal_weights`, in that order.
2. **What it is set on for the next minute or two** (`PlanKind`, picked in
   `PickPlan` from the weights in `PlanWants`). A plan ends when it comes off,
   when its time is up, after too many deaths at it (more for the stubborn),
   or when its side needs it back. The next is rarely the same one.
3. **What it does right now** (`Goal`), weighed in `Decide` as before.

A plan away from the objective cuts the objective's pull to
`away_objective`, rather than nudging the other scores up: nudging did
nothing measurable. Its legs are ordinary hunts (`HuntReason.Plan`), and
only go where the bot has a reason to look: its own last sight of an enemy,
its side's contacts, the map.

**What keeps a side on its objectives.** `MayGoAway`: at most `away_share` of a
side is away at once (fewer when it is losing), only while `CrewHasIt`, never
against an order it heeds. `PlanCalledBack`: most come back when an objective
has to be stopped from falling. Raise `away_share` for looser matches.

- **Characters.** `Character` has ten traits, the ends more common than the
  middle, which follow from the profile (2.1). `TraitNow` moves a trait with the bot's
  feelings and a slow drift. Read traits through it where it matters now.
- **Round the objective.** `TryPatrol`: with no attack on, a restless
  defender walks to another place round its objective and looks about, instead
  of standing at its post. At most `patrol_share` of them at once; Holders
  stay put.
- **Fighting styles.** `FightNow` picks one per enemy from `FightWants`;
  `StyleFeet` moves the feet. Aim and trigger are untouched, except that a
  stalker holds fire until it is close or seen. Marksmen, campers, knifers and
  a bot already pushing in keep their own footwork.
- **Letting them be.** `LetsThemBe`: a busy, dutiful player may ignore an enemy
  far off who is not shooting at it.

**Check after changing any of it:** the `plans` and `fights` lines in the match
summary, stuck recoveries, and objective claims. More walking means more
places to get stuck: `RoomToStand` and `PatrolStuck` are there for that.

## The same moment, other people (V2-E, 2026-12-24)

Two players in the same place with the same thing happening do different
things, and the same player does the same thing next week. Four parts, each
with a switch in `individuality` (all on; all off plays V2-D frame for
frame). Every number is a [guess].

| Part | Switch | Where |
|---|---|---|
| Its own way of fighting, range and routes | `sticky_signatures` | `ShooterModule.Footwork.cs` |
| Newcomers, those who rush, shooting on the move | `skill_tier_habits` | `ShooterModule.Tiers.cs` |
| How it thinks, as things it does | `cognitive_execution` | `ShooterModule.Thinking.cs`, `VehicleRacingModule.Minds.cs` |
| Everybody in its own time, reload habits | `desynced_timing` | `ShooterModule.Timing.cs` |

- **Feet in a fight** come from one place, `ComputeFightMove`. The first
  rule that applies has them: the edge it peeks from, an empty gun, the
  knife, going in, feet planted, a marksman's distance, its way of fighting,
  its range. Add a rule there, in its place in the order, not after it.
- **Its own way:** `OwnStyles` gives each player a first and a second way of
  fighting; it uses the first 72% of the time where that makes sense.
- **How it thinks** meets a moment that comes to everybody (`Moment`):

| Moment | One end | The other end |
|---|---|---|
| Hit in an even duel, or at the edge it peeks from | the proud fight on, or come out there again | the pragmatic go for another angle, or back off |
| A blind corner with a friend by it | an entry fragger goes first | a baiter waits 1.0-2.2 s for the friend |
| Outnumbered | tunnel vision fights on, on the same enemy | a scanner gets out |
| Half a magazine or half its health gone | the impulsive go at them, or reload in the open | the deliberate get behind something, heal, reload, come back |
| After a kill, magazine part empty | the compulsive reload | the forgetful go on |

- **Nobody keeps to a habit every time** (`Slips`): once in seven to ten
  times, by player, it does otherwise, and stays with that for 8 s. Ask only
  when the player has come to the moment. Reloading needs both
  `desynced_timing` and `cognitive_execution`.
- **A new moment:** add it to `Moment`, say in `Chose` which habit it is
  about, and call `Chose` only where the player really could do either:
  otherwise the report counts people who had no choice.
- **Distances in `Decide`** are weighted by how hard a player holds on to
  its target (`HoldsOnTo`). Use `held.Distance` for a real distance.
- **Shooting on the move** shakes 1.8 times as much, for everybody in
  proportion (`HandsOnTheMove`). No least amount: with one, skilled hands shook
  like poor ones and won 66% of clean duels instead of 79%.
- **News** (an objective changing hands, a call to push, orders) is taken in
  after `HudAttentionDelayS`, 0.3-5 s. Whoever threw the grenade, or stands
  in the smoke, knows at once.
- **See it:** the match report's `moment` lines, the auditor's "The same
  moment, by how a player thinks", and "Who it is" and "Its way" in the
  viewer.

## What a side wants, and who goes (V2-J, 2026-12-24)

Once a second each side shares its players out over what it wants done
(`Mind/TeamPlanner.cs`), so that nobody swarms one place while another stands
empty. Switch: `team_planner.enabled` (on; off plays V2-F frame for frame).
Every number is a [guess].

- **The planner knows no kind of game.** Each module says what its side wants
  as slots (`TeamObjectiveSlot`: goal id, place, priority, how many, whether it
  can wait) and how each player suits them (`TeamFit`). Never put a rule for one
  kind of game in the planner: put it in that module's slots and fits.
- **Who goes together:** a party, else one player at a time, with a lean toward
  where the rest of the squad goes (`squad_together`). With several zones to
  hold, whole squads, each member heeding it by its obedience.
- **It asks, it does not command.** A leader's order comes first. A player
  notices after its own `HudAttentionDelayS`, and some do as they like for
  about a minute (`ignore_loner`, `ignore_vibing`, `ignore_most`). Those are
  counted where they are and the rest are shared out round them.
- **Nobody is sent to and fro:** a place must be `slack` over its share, only
  `moves_at_once` parties go a second, and nobody within `stay_s` of being sent.
  What cannot wait (`Urgent`) skips all three.
- **In a shooter nobody is called off an objective halfway** for one no more
  urgent (`FitTeamSlots`): the side sends people elsewhere between lives.
  Without this, attackers on one level worked at objectives about a quarter less.
- **An attacker on its way turns round for a claim only if that is nearer** than
  where it is going (`FitTeamSlots`). Without this every claim took attackers off
  theirs twice as often, and 9% fewer objectives changed hands. Respawning
  players and defenders answer a claim anywhere.
- **While the one a party goes by is dead, a friend who is out there decides**
  (`TeamPlanner.Gather`), so nobody is called off what they are busy with.
- **Two kinds of game in one match:** a player is planned for by the module that
  has its hands, if that wants anything done. A car in a race is not sent to a
  zone on foot.

| Module | Its slots | Where |
|---|---|---|
| Shooter | objectives by how they stand (one being lost counts most and cannot wait), zones, structures worth holding | `ShooterModule.TeamPlan.cs` |
| Racing | the side's first car, for one teammate within 3 s behind it | `VehicleRacingModule.TeamRacing.cs` |

- **In a race** that teammate stays behind the first car instead of passing it, and leans to the
  side a rival would come by. It gives up when the first car is slow.
- **See it:** `team plan` in the match report; "Its side wants" in the viewer.

Tests: `TeamPlannerTests.cs`.

## What a player knows, remembers and is up to (V2-F, 2026-12-24)

Two of one side thirty metres apart have seen different things and lived
through different things, and act on that. Four parts, each with a switch in
`individuality` (all on; all off plays V2-E frame for frame). Every number is
a [guess].

| Part | Switch | Where |
|---|---|---|
| Where it believes the enemy is | `private_beliefs` | `Mind/PrivateBeliefSystem.cs` |
| Where things went well or badly for it this match | `episodic_memory` | `Mind/EpisodicMemorySystem.cs` |
| Things of its own it takes into its head | `side_quests` | `Mind/SideQuestSystem.cs`, `ShooterModule.SideQuests.cs` |
| What a regular takes from night to night | `roster_memory` | `Mind/MindSystem.Chemistry.cs`, `Mind/RosterStore.cs` |

- **Ask the player, not its side.** For what one player does, use
  `a.Mind.HeatAt`, `EnemyKnownNear`, `WorstBelief`, `FreshestBelief`. The
  side's reports (`Ctx.HeatAt`, `Ctx.Contacts`) are for what a side decides
  as one: squads, the flow picture.
- **How it learns:** what it sees and hears, and where it was killed from
  (`AddContact(..., by: a)`); what a friend of its party tells it, at most
  every 3 s; a spot called out near it; gunfire on its minimap when it looks
  there, every 2-9 s by player; three places off the map before it comes back
  in. A new way to learn of the enemy must say `by`, or nobody knows of it.
- **Eight beliefs.** One within 10 m of a known place renews it. When all
  eight are taken the one that matters least by now goes: danger, fading to a
  third in 20 s.
- **Eight places.** One within 12 m of a known place is counted there. When
  all eight are taken the one with the least said for or against it goes, the
  older of two. **A place with two kills or two deaths is never pushed out**: when
  all eight are such places, the new one is not remembered.
- **A place it died at twice** costs it four times as much to walk over, unless it is in
  a hurry; twice as much for the stubborn and the spiteful, who go back.
- **Route searches** run on worker threads and get a copy of both lists
  (`WayTaste`), never the player's own.
- **Side-quests**, one at a time, 25-75 s, then a while without:

| Quest | When | What it does |
|---|---|---|
| `SneakyRevenge` | killed twice by the same player, spiteful enough | wide round to their side, creeps in, waits 12-22 s |
| `CornerAmbush` | killed twice at its spawn | into a corner off that line, waits 20-35 s |
| `OpportunisticBackstab` | an unseen back at 13-30 m | holds its fire until 8-12 m, or they turn, or it gets no nearer for 2.5 s |
| `JoyrideImpulse` | an empty vehicle within 25 m on a long walk | takes the wheel |

- **What ends one:** its objective being taken, an order, a push, its death. A
  fight comes first, and the quest waits. It does not know when somebody else
  has killed the one it is after, so it still goes there and waits.
- **A new quest:** a value in `SideQuestKind`, who is given to it in
  `QuestAppetite`, its occasion and its steps in the kind of game's module. End it with
  `EndQuest`, always with a reason: the report counts them.
- **From night to night:** a regular's two best places on each of its last
  eight levels, in the roster (`map_favorites`, a column added when missing). Two who know
  each other well nod at a spawn, help each other first and answer each other's
  calls sooner. Never how somebody plays.
- **See it:** the match report's `knows` and `on the side` lines and its
  `quest over` moment; "On the side" in the viewer, and for the selected
  player red discs (believes the enemy there; a ring: was told) and `+`/`−`
  with kills/deaths at places it remembers.

## Own ways and the first line (`RoutesTuning`, 2026-12-22)

`NavigationSystem.Routes.cs`, tuning `individuality.routes`. With `enabled` off the old
brain is reproduced exactly. It needs a map with a navigation mesh.

**Why.** Everyone sent to one place followed the same field, which holds one
shortest way. A side therefore ran across the map in single file.

**Own ways.** A walk over `from_m` (45 m) is searched for the player itself, on
a worker thread, over ground it likes more or less (`WayTaste`):

- **Taste:** smooth noise over the ground, part habit and part this life.
  `Strays` sets its strength: the nosy, the sly, flankers and loners stray
  furthest. A party shares its taste, so friends walk together.
- **Crowd:** ground teammates have lately set out over counts against (`crowd`,
  `crowd_fade_s`).
- **Danger:** places the enemy was lately met, and where it last died.
  `MindsDanger`: the timid go round, the bold hardly care. If the enemy is met
  on the way ahead, some look for another way.
- **Length:** a way that is too long is searched again with a weaker taste. In a
  hurry (an objective to stop, a push) the taste counts a quarter.
- **Bends:** long straights are swung to the sides (`bend_m`) and corners taken
  about a metre wide, where the floor allows.

`FollowOwnWay` never goes back along a way. Letting it do so made bots walk to
and fro between two corners, which doubled the stuck recoveries.

**What a search costs.** About 7 ms on a big level (135 ms before 2026-12-22,
late). `NavMap.Search.cs` does it on flat arrays with a heap, and finds the
same routes as DotRecast's own search, polygon for polygon (`RouteSearchTests`).
Do not call `DtNavMeshQuery.FindPath` or its sliced search: DotRecast 2026.3.1
sorts its whole open list for nearly every polygon it takes. `WayTaste.Cost` is
asked tens of thousands of times a search, so it stays a lookup by 4 m square.

**The first line.** `FirstLineOf` an objective is the valuable structures
(`line_value`) of the side that holds it, well out from it and on the attackers'
way: from one of their spawns at least, nearer to walk to than the objective and
no more than 1.35 times the walk there when gone by. What stands behind the
objective or off to the side is not in it. Attackers go to places round those first (`AtFirstLine`), close in or well off by manner, and
may set charges there. They go on when enough of the line is down for them,
after `line_min_s` to `line_max_s` spent there, or when already past it.
`HeedsFirstLine`: roughly one in ten runs past, more of the raiders, flankers
and loners. Restless and bold defenders of such a structure go out up to
`sortie_m` further to meet the enemy.

**Something to be brought in.** An objective that names a vehicle (`carry`) is
played where the vehicle is (`GoesWithCarried`): beside it, out of its path, and
at its wreck too. While it is on its way the objective pulls harder
(`carried_pull`). Before, that side stood where the vehicle was to arrive, and a
spread-out attack left it with one or two people.

**Check after changing any of it:** the `own ways` line in the match summary
(few lost, almost none not found), stuck recoveries, and that attackers still
win some matches.

## A quiet objective lends its defenders (`ShooterModule.Lending.cs`, 2026-12-28)

Once a second, for a side that defends more than one objective: where enemies known to the side outnumber those at an
objective, a quiet one lends its spare defenders. `lend_garrison` (3) always stay, at most `lend_share` (0.67) of the rest go,
from within `lend_reach_m`; the keenest and nearest first, friends with their friend. They go back when it is over. Nobody goes
against a person's order. Off: `objectives.lend_defenders`. Tests: `LendingTests`.

## Strikes and people in the squad (2026-12-28)

- **Each platoon has its own wait** between strikes (`_strikeReadyAt`), and after it each leader takes its own time to look for a
  target again (`StrikeLookAgain`): one wait for the whole side made strikes come by the clock.
- **A strike asked for is only asked for** (2026-12-29, `AskForStrike`). A game announces every strike it takes with a `strike` event;
  until then nobody runs from it, nothing is counted as landing, and those who share the wait hold back 3 s at most.
  `OnStrikeEvent` starts the waits and warns people. A body that never sends the event has its strikes taken for refused.
- **Refused** (`NoteStrikeRefused`): no event in 1.5 s. The leader has its strike back in 8 s, nobody else waits, and the whole
  side leaves the ground within `Scaled(140)` of the place alone for that kind of strike, 150 s. Two refusals more than
  `Scaled(100)` apart and the kind is out everywhere. What fires it may be down for one platoon only, so a platoon the game has
  taken one from since goes on.
- **What opens it again** (`NoteStrikesReopen`): a structure of the other side going down, or one of its own mended. Not gates.
- **People count as squadmates:** `SameSquad` and `SamePlatoon` take any entity, not only bots. A person who is down is noticed after
  the time a bot takes to call, and rescued like one (`NoticeDownedPeople`). Ask these two, never compare agents' squads, or
  people are left out. Tests: `SquadmateTests`, `LeaderTests`.
- **A gate is worked by touch** only where the place to stand is inside the gate itself (`InsideBarrier`).

## Fixed guns that guard nothing

Where every objective starts out nobody's, a side's fixed guns by its spawn guard nothing. A bot used to man them, mend
them, blow up the other side's, take a repair kit while one was down, and strike them, and a side without any won
nearly every match. `VehicleRacingModule.Guns.cs`, tuning `individuality.guns` (off: as before):

- **What counts:** `NothingToGuard`: the gun's side has no objective of its own still in play, and none is within
  `near_m` (100 m). A side with something to defend keeps its guns: they are its line. `IdlePost`: a structure with such
  a gun on it (`post_m`). A structure without a gun (a mortar battery) has a use of its own and is not touched.
- **At the gun:** it has work (`GunHasWork`) only for an enemy met close by; one the gunner itself sees keeps it there too.
  Without work nearly everyone leaves within seconds (`idle_s`), a camper up to 45 s later, the restless sooner.
- **The structure:** `idle_work` (0.02) of the usual wish to charge, mend, mark or strike it, or to take a repair kit for
  it. Engineers at heart, and bots whose plan is to fix or wreck, keep a little more (`idle_keen`, 0.3). At 0.1 and 0.8 it
  tipped such a mode again as soon as something else changed.

Tests: `GunTests.A_gun_that_guards_nothing_is_left_when_the_fight_is_elsewhere`, `A_bunker_is_an_idle_post_only_when_it_guards_nothing`.

## Getting stuck

A stuck recovery (`CheckStuck`) is the last resort: a second lost, then a step to a random side. These keep it rare
(about 0.1 per 1,000 seconds of walking; it was 7):

- **Corners stand off the walls** (`KeepOffCorners`, on every mesh route, `MapFindPath`). A mesh route turns exactly on
  the wall's edge, from where the next stretch cannot be seen.
- **A corner is passed** once what lies behind it can be walked to (`FollowPath`). Between two corners the walker is on
  its way whatever a straight look says; off it, it searches anew. Never steer back to the last corner to look again.
- **Feeling a wall** (`NavigationSystem.Walls.cs`, `FeelTheWall`): pushing with nothing gained for 0.3 s, it slides along, or lines
  up with a ledge it can step off, and drops a route it cannot see the next point of. It runs after every skill, so a new
  skill gets it for nothing.
- **What counts:** under 0.4 m walked in a second, or walked and back on the same spot two seconds running. Turning round
  once does not. The clock starts afresh after standing still (`StuckGapS`): a skill that stands on purpose just does not call it.
- **On a shelf** below or above its own way a walker is not on it (`FollowOwnWay`), and it steps off a ledge in line with it.
- **Nearly there and crowded,** it stops where it is (`ApplyBodySpace`).
- **A parked vehicle ahead** (`MindHulls`, `VehicleRacingModule.Clearing.cs`, `navigation.minds_hulls`, 2026-12-28): the map knows
  of no hulls, so routes lead through them. A walker sees one within 3.2 m across its way and goes round it. Before, it was
  held up against it for a second first: nine in ten stuck bots of the reference game's full matches stood at one. A body
  has to let people slide along a hull's side, whichever way it is parked.
- **To work on a structure** (`RouteTo`'s `toWorkOn`, `MapFindPathToWork`, 2026-12-29): open floor first. A shut barrier marks whole the
  floor polygons it touches, many metres round, so the place to work is often on marked floor; that is walked only when the way goes
  through no shut barrier but the structure's own. Never search with `allowBreachable` alone: it leads through every gate.
- **A trip to mend or to charge** is given up after three stucks running (`WorkTripStuck`) and left alone a while.

A skill that asks `RouteTo` must walk to `a.Steer`, not straight at the place. Tests: `NavBarriersTests` (work and gates), `RoutesTests` (corners, walls, a
field of blocks), `IndividualityTests.A_first_step_after_standing_still_is_no_stuck`.

## Left standing, and going round (`NavigationTuning`, 2026-12-27)

- **Where a canopy comes down** (`GridMap.OpenLanding`, the landing zones in `ShooterModule.Traversal.cs`): open sky, floor
  one can walk, and a way on from it to the main ground (`NavMap.LeadsToMainGround`). The body steers off a roof in time
  or slides off it (`FootBodyMotor.StepParachute`). Something under a roof is no landing place, whatever the map says.
- **Left standing** (`ShooterModule.Stranded.cs`): after `StrandedEscapeS` with somewhere to go and no way there, straight
  for the nearest ground that leads on, over an edge if need be; after `StrandedRedeployS`, `give_up`, on its feet. A body
  that has left the mesh walks by the plain geometry (`WalkOffMesh`); before, it could never move again.
- **Floor a gate has cut off:** a shut barrier closes every whole piece of floor it touches, so a scrap beside it may have
  no way to anything though nothing solid is near. A bot there first drops what it wanted; if there is still no way, it goes
  straight for the nearest floor that has one (`NearestWayOn`). The map alone calls such a spot good: ask the walking
  field, not `LeadsToMainGround`.
- **Going round** (`NavigationSystem.Circling.cs`, `ShooterModule.Circling.cs`): built, measured, and **off by default**
  (`stop_circling`). Over eight paired matches loops came out level (0.63 -> 0.63 and 0.74 -> 0.75 a minute). There is no
  one cause to take away: about four in ten are slow shuffling in a fight, a quarter a new job on the way, a tenth another
  route, the rest looking for an enemy or going back for a friend. Only the height guard on a charge's or repair's last steps
  (`LastStepsHighM`) is always on.
- **An objective with no way in from far out** takes points near it instead, and only those that lead in (`BearingWays`).

- **Keeping one's way** (`navigation.keeps_its_way`, 2026-12-28, **off by default**). What the auditor calls circling is nearly always one turn
  round while walking: something else to do lies behind. So: a job just begun is kept for `job_keep_s`, one just left is not gone
  back to for `job_left_s` (`KeepsAtIt`; what cannot wait does not: `CannotWait`); what the way leads back to is worth
  `turn_round_worth` of itself (`WayLeadsBack` goes by the route, not by where the thing lies); its own way coming late does
  not turn it round when it has a shared one; a post's time runs from getting there; a far walk goes by a roam point on the
  way, not past the place (`OnTheWayTo`). In the sandbox a fifth less turning round, in full
  matches with real bodies nothing (0.68 -> 0.64 and 0.70 -> 0.74 a bot-minute, four pairs): do not turn it on without new pairs.
- **People turn round too:** by one rule for both (what is seen left out), 1.2 times a minute of moving against the bots' 2.0, over
  eight live recordings and 44 minutes of one person moving. None at all is not the aim.
- **Compare loops only between matches played at the same load.** With the machine busy the brain drops frames and bots turn
  round less: the same brain had 0.49 at 1,700 dropped frames and 0.71 at 140.

`tools/audit-population.py` counts both: `stranded_bot_share`, `circling_per_bot_min`, with names and times. Tests:
`StrandedTests`, `CirclingTests`.

## Vehicles that go nowhere (`driving.leave_the_parked`, 2026-12-27)

In a live match two crews sat in vehicles jammed in a corner for 28 and 23 minutes. `VehicleRacingModule.Wedged.cs`:

- **Parked** is a vehicle that could go and does not: nobody at the wheel, or a bot there that has not got it a hull's length
  further in `nowhere_s` (15 s), however it shuffles. A person at the wheel is trusted, and a vehicle to bring in is not counted.
- **Its gunner** stays for what the gun can see and for `parked_quiet_s` to `parked_quiet_most_s` (12-25 s, by `Camper`,
  `GunLove`, `Restless`) after; a fight the side has somewhere within the gun's reach no longer keeps it there. A driver on the
  way buys 10 s, once. A rider takes the free gun, and someone on foot walks to it, only if it has work (`GunHasWork`).
- **Wedged:** `wedged_after` (2) drivers gave it up within a hull's length: nobody takes it for `wedged_s` (45-90 s), and who
  is aboard gets out in 3-6 s unless there is something to shoot at. Moved away, or destroyed, it is a vehicle like any other.

The match report says how many left for that (`guns … quiet: n from a parked vehicle, n from a wedged one`);
`tools/audit-population.py` counts what is left (`idle_vehicle_seat_share`: 60 s and more without a shot in a vehicle that stayed
within 3 m, no person aboard). A mounted gun is a post and is not counted. Tests: `ParkedVehicleTests`.

## Into a vehicle to be healed or refilled (`gear.refill_aboard`, 2026-12-28)

A body may say that a kind of vehicle heals or refills whoever is aboard (`occupant_effects`). `VehicleRacingModule.Refill.cs`; every
number is a [guess]:

- **Healing** is one of the goals weighed in `Decide` (`HealWant`): below `refill_below` 0.55 + 0.1 × (`Savvy` − `Nerve`) of its health,
  with no healing kit of its own ready and no teammate with one within `healer_near_m` 15 m. Worth (0.5 + 1.5 × what it lacks) × (0.75 + 0.5 × `Savvy`) ×
  (1 − (d / `refill_walk_m` 55 m)^1.5). One near shooting is left alone, unless it is within `duck_in_m`: inside is out of the fire.
- **Ammunition** goes with the resupply points (`SupplyScore`): the same need, worth and distance, whichever is the better.
- **With an enemy in sight** (`DuckIn`) only below `duck_in_below` 0.35, within `duck_in_m` 15 m, not toward the enemy, not with them
  within 8 m, and only some do: 0.45 + 0.5 × `Savvy` − 0.3 × `Aggression`, asked every 4 s.
- **Which vehicle:** its own side's, standing still, not about to be destroyed, with a passenger's seat that nobody else is on the way to.
  The way in is everybody's (`StartMount`: the nearest door that joins the map), and it turns back when it is healed on the way or the vehicle leaves.
- **How long** (`Filling`): until `refilled_at` 0.95 of its health and a full reserve, `refill_most_s` 12 s at the most; then out as any
  rider, by the door it picks. Neither the rider's beat nor the parked gunner's rule has it out before. Whoever is aboard for something
  else fills up first too when below 0.8 of its health or lacking over 0.35 of its ammunition.

The match report's `guns` line says how many set out, got in and left full. Tests: `RefillAboardTests`.

## A rocket minds its friends (`gear.rockets_mind_friends`, 2026-12-27)

`FriendsInTheWay` (`ShooterModule.Gear.Throw.cs`) is asked when a launcher would be raised and again as it is fired: nobody of
the shooter's side within 2 m of the line, no vehicle of theirs on it (its width and 1.5 m, where it is and where it will be when
the rocket gets there), none within the blast and 3 m of the target. Raised already, the shot waits for them to pass, and the
launcher is put away after its usual four seconds. Tests: `GateAndRocketTests`, `ArmourTests`.

## A rocket minds the walls (`gear.rockets_mind_walls`, 2026-12-27)

Bots fire at where an enemy went out of sight up to six seconds ago, so a wall is often in between. `WallInTheWay`
(`ShooterModule.Gear.Throw.cs`), asked when a launcher would be raised, at people and at vehicles: no wall or shut gate within
the least range (10 m, or 2.5 times the blast) from the eye or from the lower gun, nor one further than three quarters of the
blast short of the point. A wall right by the enemy is left alone: that is the shot round its cover. A visible group whose feet
are hidden is aimed at the chest. `WallBeforeTheBarrel` asks again as it is fired, with the shot's own miss and along the
barrel; blocked, it waits and is put away after four seconds. A miss that goes low still goes into the ground.
The match report says how many (`a wall in the way: n not raised, n not fired`). Tests: `RocketWallTests`.

## Steady hands (`SteadinessTuning`, 2026-12-22)

The game's gun may be exact through a sight whatever the feet do; the person holding it is not. `ShooterModule.Steady.cs`, on foot
only (off: as before):

- **Shake:** `StepSteadiness` works out how unsteady the hands are (one standard deviation, radians): `move_rad` at a run
  with the sight up, `move_scoped_rad` through a scope, `hip_rad` and `hip_move_rad` from the hip. Less crouched or prone,
  less for skilled hands; it comes at once and settles a moment after stopping. It drifts where the bot believes its
  target is, so the trigger does not know.
- **Still and aimed** the standing misjudgement counts less (`still_bias`).
- **Waiting:** past `long_m` most wait for the gun to be up, and through a scope for the feet to stop (`WaitsForSteady`); the hasty do not.
- **Planting the feet:** past about `plant_m` for a burst at a time (`PlantsFeet`): marksmen nearly always, others by
  discipline, fewer under fire, nobody while pushing.

On a range (`SteadyTests`, where only feet and sight differ), 25 m: aimed and still 92%, strafing 64 -> 39%, through a scope
30%, from the hip 87 -> 35%. In matches much else moves with the feet (who is under fire, how the target runs), so judge a change here on the range.

## Rebuilding the front, throws and healing

- **Where a structure is worked from** (`ShooterModule.Gear.cs`, `PlacesRound`, `WorkPlace`). The floor nearest a structure can be
  shut in: a bunker's own floor lies inside its solid walls. Then up to 16 places on the open ground round it, within the
  game's reach, take its place: its own side works on the sheltered half, the other side on the near half. Give structures
  their true reach in the manifest: with too small a radius no such place exists and nobody ever rebuilds it.
- **Covering a rebuild** (`ShooterModule.Front.cs`, `Holdable`). A valuable structure in ruins counts as part of the front while a
  teammate mends it, so holders come and stand guard.
- **Throws** (`gear.throw_scatter` 0.115 m of miss per metre, `throw_skill` 0.03 less per point of Skill): 1.4 times as much
  along the throw as the base, 0.8 across it.
- **Healing** (`gear.heal_sooner`, `heal_wait`, `tucked_savvy`): from more health left, after a shorter wait, and in cover
  without being a veteran. `gear.heal_kit_pull` is how much more a kit that heals is picked at a spawn; that matters most,
  because a bot with no kit cannot heal at all.
- **Strikes a game refuses:** see "Strikes and people in the squad".

## Each side's own ground (`NavigationSystem.PlayAreas.cs`)

A game may hold a side's players to part of the level (`space.play_areas` in the manifest). The brain then keeps a view of the
floor per side, with everything outside its area shut, and walking fields per side to every objective, zone and roam point.

- Ask the map with the bot's team: `MapFindPath(..., team: a.Team)`, `MapClearPath`, `MapStandable`, `StepOpen`; and
  `SiteFlow(site, team)`, `RoamFlow(team)`, `ZoneFlow(zone, team)` instead of the shared fields. The shared ones know no side.
- A floor the border runs across is walked when a third of it or more lies inside. Routes over such floors are then kept
  inside (`KeepInside`): corners moved in, and taken round a corner of the border where a straight stretch would clip it.
- A bot outside its area (thrown there, let out of a vehicle) plans by the shared floor until it is back in.
- An objective outside a side's area is come up to at the nearest place inside.
- Seeing, shooting and strikes do not care about the border.

## Being shot at (`PerceptionSystem.UnderFire.cs`)

- A hit or a near miss marks its shooter for `perception.fired_on_s` seconds (`FiredOnBy`): they are made out much sooner once
  looked at, and even beyond `view_range`, up to `far_sight`. It never makes anyone visible through a wall or behind the bot's back.
- Someone within `near_m` is made out sooner even standing still or off to one side (`near_ease`).
- A bot still after an enemy it has lost sight of turns to whoever hits it; one at work looks up when they are near, the stubborn less often.
- Hit by someone unseen and too far to answer, most take cover at once.
- Where a side's players fall is known to that side for a while (`fall_fade_s`); own ways weigh it by how much the bot minds danger.
- There is no special case for snipers: going after one is the ordinary grudge and hunt, and differs by bot.
- `perception.under_fire` off: as before all of this.

## Quick matches with one thing to win by (2026-12-23)

All sizes [guess], tuned in the sandbox only, not yet played live.

- **Kill race** (`ShooterModule.Race.cs`, `RaceTuning`). On when the body sends a `score_race` objective and there is nothing to
  hold, work or carry. `RaceWants` turns what a player would have wanted of an objective into two plans of its own,
  `HoldArea` (the busy ground, four places about it, then wherever is worth holding by then) and `CutOff` (68% of the way
  to the enemy's spawn), and gives everybody some `Prowl` and `StickWith`; a player with a mate who is hunting goes to the
  same fight. `Chase` (2) is how much more it goes after an enemy it lost sight of, `WoundedChase` (1.8) more again for
  one it hit in the last 7 s.
- **The scoreboard.** From 35% of the match (score or clock), a lead or gap of 8% of the target makes a side `Ahead`
  (holds) or `Behind` (hunts), by how dutiful each player is; let go at half the margin. The late collapse
  (MindSystem.Agendas.cs) starts at 60% of the race instead of after 480 s.
- **Zones** (`ShooterModule.ZonePlans.cs`, `PlansTuning.Zones`, `ZoneAwayShare` 0.5). Plans run where the objective is a zone:
  up to half a side is off it, as long as somebody is on it; a zone that is not theirs with nobody on it calls them back.
- **Carried on foot** (`ShooterModule.HandCarry.cs`, `HandCarryTuning`). Nearest half of a side fetches a loose thing, a third goes
  with a carrier, two thirds go after an enemy who has it, ahead of him on his way. A carrier fights only within 9 m.
- **Map size** (section 2.10, `PaceTuning.MapReferenceM` 230). Distances about the map (how far off a fight is worth
  going to, when two reports are one place, how far off a spawn to stop) shrink with the span of the interest points, to
  no less than 0.45. The smallest level they were set on spans 237 m, so those stay at exactly 1.
- Try them: `--mode race|zone|carry` in the sandbox, with `--verbs`: without a jump, bodies wedge under ledges the routes
  jump up to.

## How fast a game is played (`PaceTuning`, 2026-12-23)

`TuningProfile.Pace` holds the numbers that make a player careful or quick: how near an enemy has to be before nobody
sprints, how long a sprint lasts, how a blind corner is taken, how soon a gun is topped up, how fast someone is made out and
shot at, how strongly teammates pull together, and how often a runner jumps. The defaults are the older numbers, set on big
maps with long sight lines, and play exactly as before. A quick game on small maps sets its own in a tuning file, under its
manifest title, so that no other game on the same Host is touched:

```json
{ "titles": { "<title>": { "pace": { "careful_enemy_m": 9, "run_corners": true, "reaction": 0.6, "run_hop_s": 7 } } } }
```

- Jumping needs the title's manifest to offer `jump`. The first jump of a life only starts the count, so a team that has just
  spawned does not jump as one.
- `trigger_ease` over 1 opens fire on the way onto the target: quicker, with more misses.
- `flank_shared`: with a teammate already after the same spot, the next one comes at it from the side.
- Not a switch, for every game: the top-up point is never above what the gun's magazine holds. Counted in a rifle's rounds, a
  shotgun with six held the reload for good, and a bot that reloads does not sprint.

Tests: `PaceTests.cs`.

## Keeping a tick cheap (V2-G, 2026-12-25)

256 bots have 33 ms a tick, on a machine that also runs the game's server. `ScalePerfTests` counts what a tick leaves for the garbage collector and fails when that grows. If it fails, find what allocates; do not raise the number.

- **See whether two points see each other** with `Nav.MapLineOfSight` only. It goes through `SightLines`, which gives the same answer as the mesh's own look, six times faster or more on the levels tried.
- **In code that runs in a tick:** no LINQ, no lambda that uses something from round it (the closure is made each time the method is entered, even if that line never runs), no `foreach` over an interface's list, no text built for a note that may not be needed.
- **Recording:** write a block that comes often straight into `Recorder.StartJson()` and close it with `EndJson(kind)`. The names, their order and what is left out when null are the format: the old recordings must stay readable. `RecordJson` with an anonymous object is fine for rare things.
- **The disk is never the tick's business:** compression and the file are `RecordingWriter`'s, on a thread of its own. Written by the match itself, a busy disk held up every bot for seconds. Anything new that writes a file during a match goes the same way.
- **Never write over old memory to save an allocation** when it has lain untouched for long (the inspector's window): on a machine short of memory it is on the disk by then, and the tick waits for it. Map a fresh page.
- **Who is near:** `Ctx.QueryNear` leaves out players riding in a vehicle. A loop over all agents does not. Swapping one for the other changes play.
- **What the report says:** `parts` is each part of the tick on its own (a route asked for by a skill counts as navigation), `memory` the bytes a tick and the collections.
