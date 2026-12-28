# Brain attach protocol (version 1)

Status: version 1, frozen 2026-12-24 (section 5.5 says what that allows).
It is implemented, measured in a sandbox and spoken by two real bodies. The
first is a large team shooter whose game server moves the bots (called "the reference
game" here), the second a small-team shooter where one player's console hosts the match
("the second game"; section 14). Not every word of the vocabulary is played yet: `WELCOME`
tells a body which of its own are not. "BotBrain" is a working name.

Practical guides sit beside this document:
[changing how bots behave](CHANGING-BEHAVIOUR.md),
[adding things bots can do](ADDING-CAPABILITIES.md) and
[adding a game](ADDING-A-GAME.md).

This document defines how a game attaches to the brain. It is the only
interface between the two. If a game can be described with what is in this
document, it needs no brain code of its own.

## 1. Terms

| Term | Meaning |
|---|---|
| Brain | One standalone process that decides what every bot does, in every game. It contains no game names and no game-specific code. |
| Body | The per-game piece that gives the brain eyes and hands in one title. It contains no behaviour. |
| Link | One connection from a body to the brain. |
| World | One live match, inside the brain. All agents in the same match share one world, however many links feed it. |
| Agent | One bot player in a world. |
| Slot | A player seat a body can offer to the brain. |
| Persona | A persistent bot identity (name, traits, habits). Owned by the brain, bound to a slot for one match, reused across games. |
| Human | A real player in the match. The brain never controls one, but needs to know where they are and what they can see. |

There are three kinds of body. The brain cannot tell them apart.

| Kind | How it works | Links | Typical use |
|---|---|---|---|
| Server-side | The match server creates bot players itself and replicates them to real clients. | 1 link, many agents | Titles where we run the match server |
| Headless client | A program that speaks the game's in-match protocol with no game running. | 1 link, 1 or many agents | Peer-to-peer titles whose match traffic is decoded |
| Real client | A running copy of the game, read and driven by the shim. | 1 link per agent | Small-lobby PC titles |

## 2. Rules the design holds to

1. **The brain knows no game.** It knows control modes, objective
   primitives, actions and entity kinds (section 6). A game is a combination
   of those, declared in a manifest.
2. **The body knows no behaviour.** It reports what is true and applies what
   it is told. It never decides, delays, randomises or "humanises" anything.
3. **Per-game work is body code and data only.** If a game needs something
   the vocabularies lack, the vocabulary grows by one entry and every later
   game can use it. Entries are never removed or renumbered.
4. **The game never waits for the brain.** The body sends observations and
   applies the most recent action it has. A late brain looks like a slow
   player, not a frozen match.
5. **One unit system.** Metres, seconds, radians. Right-handed, Z up. Yaw 0
   faces +X and grows counter-clockwise seen from above. Pitch is positive
   looking up. The body converts in both directions.
6. **The body sends ground truth; the brain decides what each agent may
   know.** Field of view, line of sight, delay and memory are applied inside
   the brain, the same way for every game.

## 3. Transport and framing

- TCP on loopback by default. The shim runs inside Wine or Proton, where
  named pipes and Unix sockets do not reliably reach the host, and TCP on
  127.0.0.1 does. A body that runs in the same process as the brain may use
  the same framing over an in-memory pipe.
- Every message is `u32 length`, `u8 type`, then the payload. Little-endian.
- The manifest and other one-off messages carry JSON. Per-tick messages
  (`OBSERVE`, `ACT`) are packed binary records in the field order given in
  section 7, with no padding.
- The brain listens. Bodies connect. Remote bodies are allowed but off by
  default.

## 4. Session flow

```
body                                   brain
 │── HELLO (protocol version, manifest) ──▶│
 │◀─ WELCOME (world id, accepted and rejected vocabulary entries) ─│
 │── SEATS (slots on offer) ──────────────▶│
 │◀─ SEAT_TAKE (slot, persona) ────────────│   brain fills a slot
 │── PHASE (lobby) ───────────────────────▶│
 │── CHOICE (loadout? options, deadline) ─▶│
 │◀─ CHOICE_REPLY (option) ────────────────│   sent when the bot "decides"
 │── PHASE (live) ────────────────────────▶│
 │── OBSERVE (tick n) ────────────────────▶│   every tick
 │◀─ ACT (computed from tick n) ───────────│
 │── EVENT (death, objective change, ...) ▶│   as they happen
 │◀─ SEAT_LEAVE (slot) ────────────────────│   bot quits, like a person would
 │── PHASE (post-match) ──────────────────▶│
```

| Message | Direction | Purpose |
|---|---|---|
| `HELLO` | body → brain | The manifest (section 5), which names the protocol version. |
| `WELCOME` | brain → body | World id, the brain's own `protocol`, and `map_loaded`: true when there is a match to play. `accepted` and `rejected` list what of the manifest the brain plays and what it will ignore, as `control_mode:<name>`, `perception:<mode name>:<kind>` (a way of seeing it has not: it sees as through the player's own eyes), `goal:<kind>` and `capability:<name>`. `errors`, only when the match was not opened, says why in plain words: another protocol version, two kit entries with one id, no map package. The link stays up, and the body may send another `HELLO`. |
| `SEATS` | body → brain | Slots available now, with team and any restrictions. Re-sent when it changes. |
| `SEAT_TAKE` | brain → body | Bind a persona to a slot: display name, account id, cosmetic preferences, (since 2026-11-29) `leadership` (0 to 1), optional `party_id` / `lone_wolf` so out-of-process bodies get party squads and spawns over the wire, optional `clan_tag` (2–4 chars shared by confirmed party members; absent/null for solos or untagged parties), and optional playstyle hints (`archetype`, `skill`, `affinities` 0–1) so decoupled game servers can build matching human-equivalent soldiers without linking `BotBrain.Core`. The body makes that player appear. |
| `SEAT_LEAVE` | brain → body | Remove the bot. The body makes it leave the way a player leaves. |
| `SEAT_LEAVE` | body → brain | The body took the seat back (added 2026-11-16, same payload: a person needed the seat). The brain forgets the bot; the body does not reuse the slot. More bots later come as a new `SEATS` offer, which the brain answers at any time. |
| `PHASE` | body → brain | Where the match is, per world or per agent: `lobby`, `loading`, `spawn_select`, `live`, `dead`, `killcam`, `scoreboard`, `post_match`. |
| `CHOICE` | body → brain | A discrete decision outside real-time play: `ready`, `team`, `loadout`, `spawn_point`, `vote`, `rematch`. Carries the options and a deadline. |
| `CHOICE_REPLY` | brain → body | The option picked. The timing is the brain's: the body applies it on receipt. |
| `OBSERVE` | body → brain | One tick of ground truth (section 7.1). |
| `ACT` | brain → body | Controls for every agent on this link (section 7.2). |
| `EVENT` | body → brain | Things that happen at an instant (section 6.7). |
| `RATE` | brain → body | Ask for a lower observation rate or a different fidelity tier for some agents (section 8). |
| `BYE` | either | Orderly close. The brain sends it to each body when it shuts down (`BrainServer.Shutdown`, since 2026-12-14), then closes the link. |
| `OBJECTIVES` | body → brain | The live goals in full (section 6.3), when the match goes live. Changes after that arrive as `objective` events. |
| `PLAYERS` | body → brain | Non-bot player metadata (`entity`, `name`, `account_id`, `team`) sent on join or change, upserted by entity id and recorded as block 14. |
| `LOADOUT_STATE` (16) | body → brain | One seat's soldier as the game server keeps it (section 5.4): level, currency, skill points, owned ids, awards, recent unlocks, current profile and custom loadouts. Sent when the seat is taken (2026-12-11). |
| `LOADOUT_UPDATE` (17) | brain → body | The player's answer (section 5.4): purchases in order, upgrades, profile picks and custom loadouts. The body applies what its rules accept and skips the rest. |
| `NAV_BARRIERS` (18) | body → brain | Changed barrier blocked states (`states`: id → bool) and active transient dynamic obstacle cylinders (`obstacles`: id, x, y, z, radius_m, height_m). Updated on change, updating the world's per-world nav overlay without mutating shared `NavMap`. |

If a link drops, the body sets its agents' controls to neutral and may remove
them. People disconnect too, so this needs no special handling in the game.

Presence outside matches (bots showing in lobby lists, friends lists and
leaderboards) is between the brain's population director and the lobby
servers. It is a separate interface and not part of this document.

## 5. Manifest

The manifest is what makes a game expressible without brain code. Sent once
in `HELLO`.

| Field | Content |
|---|---|
| `protocol` | 1. A brain opens no match for any other number. |
| `title`, `build` | Opaque strings. The brain uses them only as keys for tuning data, recorded traces and map packages. |
| `body_kind` | `server_side`, `headless` or `real_client`. Informational. |
| `tick_hz` | Rate at which the body can send `OBSERVE` (30 recommended, 10 minimum). |
| `truth` | `full` if this link sees the whole match, `partial` if it only sees what one client was told. |
| `look_output` | `stick`: the brain sends stick deflection and the game turns the view. `angles`: the brain integrates the declared turn curve itself and sends yaw and pitch. |
| `genres` | Optional: what kind of game it is, most fitting first (`shooter`, `racing`, `moba`, `platformer`). |
| `space` | Where it is played (section 5.1). |
| `controls` | The ways a player is in control of something: on foot, at a gun, in a car (section 5.2). |
| `kit_catalog` | Everything a player can hold, use, cast or call, leaders' abilities included, each with its own `id` (section 5.3). `strike_shared_cooldown_s`: seconds after any strike before the same team may call another (0 none). |
| `goal_kinds` | Which kinds of goal this mode uses (section 6.3). The live ones arrive in `OBJECTIVES`. |
| `progression` | Optional: custom loadouts, unlocks and shops (section 5.4). |
| `teams` | Team ids and, per mode, which teams are hostile to which. Not assumed to be two. Optional `squad_size`, and `friendly_fire_share` (2026-12-15): the share of a hit's damage a teammate takes when the game lets teammates hurt each other (the reference game: 0.5). Absent or 0, the brain plays as if they cannot: no holding fire for a friend in the line, no startle reflex shot. |
| `vehicles` | Vehicle classes, seats and guns as data (section 6.4). |
| `things` | Optional: what else there is about whose size or bite a player reckons with: hazards, switches, minions, towers. Each has `id` (the `appearance` of its entities), `class` (the game's word; an effect's `targets` may name it), `size_m` (`[radius]`, or half the length, width and height), `attack_range_m` (0: only by touch) and `damage_share` (of a player's full health, a hit). |
| `identity_hidden` | True when players cannot be told from non-player characters by looking (section 6.6). |
| `minimap_range_m`, `footstep_range_m` | Optional: how far the game shows gunfire on its map and lets steps be heard. |
| `callouts` | Optional list of snake_case `CalloutNames` the body supports (`spot_enemy`, `need_heal`, `need_revive`, `need_repair`, `need_ammo`, `need_pickup`, `attack_mark`, `defend_mark`, `thanks`; agreed 2026-12-16). Absent or empty: the brain emits zero `CommandKind.Callout` commands while still honoring inbound `EventKind.Callout` events. |
| `capabilities` | Optional things this body can do: `coarse_move`, `abstract_combat`, `los_hint`, `spawn_choice`, `mid_match_join`, `brain_seat_leave`, `staggered_joins`. What players can do is not here: that is `kit_catalog`, `actions` and `moves`. |

### 5.1 `space`

| Field | Content |
|---|---|
| `kinds` | What it is made of: `navmesh_3d`, `spline_track_2d`, `air_volume_3d`, `water_surface`, `sidescroll_25d`. |
| `map` | Map id and content hash. The brain loads the matching map package (section 9) or says it has none. Null for a game that gives its ground right here (`course`, `track`). |
| `course` | A course seen from the side, whole: `planes_y` (the depths players can be at), `platforms` (`id`, `plane`, `top` as `[x, z]` points from left to right, `one_way`, `entity` for one that moves), `starts` as `[x, plane, z]`, `fall_z`. |
| `track` | A track to go round, whole: `centre`, each `[x, y, z, half the width]` in driving order, and `closed`. |
| `gravity_ms2` | How hard things fall (0: 9.81). |
| `barriers` | Optional list of static toggleable barrier volumes (`id`, `x`, `y`, `z`, `half_x`, `half_y`, `half_z`, `yaw`, `initially_blocked`, `blocks_sight`, optional `objective_id`) for gates, roadblocks, and bridges whose blocked state changes mid-match (`NAV_BARRIERS` 18). |
| `play_areas` | Optional (agreed 2026-12-23). The ground each side may stand on, for a game that holds players to it: `team` and `outline`, its corners `[x, y]` in order seen from above, three or more, the last joined to the first; notches are fine. The brain plans each side's routes and places inside its own. A side left out, or the whole field, means anywhere on the map. The body still does the holding, and should let a player go along the border rather than stop it dead (`PlayArea.Slide` in BotBrain.Maps). |

### 5.2 `controls`

A list. The game picks each mode's number and its name; the brain goes by
what the mode *is*, never by either.

| Field | Content |
|---|---|
| `mode_id` | 0 to 254, unique: what `OBSERVE`'s agent records say. 255 is kept for none. `ControlMode` has the usual numbers. |
| `name` | Unique: what a vehicle's seat refers to (`mode`). |
| `locomotion` | `foot`, `wheeled`, `tracked`, `water`, `air`, `turret`, `ride` or `sidescroll`. |
| `aiming` | What the look axes do: `aim_3d`, `ground_cursor_2d` or `none` (section 7.2). |
| `perception_mode` | What a person playing sees in this mode: `fov_3d_los` (through their own eyes), `third_person_los`, `track_radar` or `screen_25d`. Per mode, since the camera changes with it. |
| `view_m` | Optional, for a view that is not looked round in: how much of the world it shows round the player, `[half the width, half the height]` of the screen or `[the reach]` of the radar. |
| `cursor_range_m` | With `ground_cursor_2d`: how far off the cursor is with an axis all the way over. |
| `actions` | Names in bit order (section 6.2). |
| `look` | The stick response: `max_turn_deg_s`, `max_pitch_deg_s`, `deadzone`, `curve_exponent` (where turn rate = max × ((deflection − deadzone) / (1 − deadzone)) ^ exponent), and optional `aim_scale` (multiplier while aiming down sights, default 1). |
| `move` | `walk_ms`, `sprint_ms`, `crouch_ms`; `sprint_forward_only` (the brain then leaves the button alone while the stick points anywhere but ahead); and, optional since 2026-12-16, `climb_ms`, `swim_ms`, `parachute_glide_ms` and `parachute_descent_ms` (0 or absent: the game does not say; the brain falls back to its own [guess] 2.2, 2.4, a glide ratio of 1.15 and 5.5 m/s only where a map or a body needs one). With both canopy speeds the brain knows a chute's exact landing footprint, radius = height above the floor ÷ descent × glide. |
| `body` | Optional: `eye_m`, where a standing body looks and shoots from, metres above its feet, and `chest_m`, the middle of its chest (absent: 1.6 and 1.2; `eye_m` alone: the chest in proportion). |
| `moves` | Optional: what a player can do besides walk, sprint and crouch: jumps, hooks, gliders, dashes, drifts (section 9.2.1). |
| `drive`, `fly` | Optional: the handling of what is driven or flown, where there is only one such thing. A vehicle class's own comes first. |

The brain has one set of hands for each kind of mode. Two modes of one kind
(a car and a boat) are both played when their `actions` are the same; else
the first is, and `WELCOME` says so.

### 5.3 `kit_catalog`

One list for guns, gear, spells and leaders' abilities, with one set of ids
between them (1 to 65535). Leaders' abilities usually start at 50000, clear
of a game's item numbers.

| Field | Content |
|---|---|
| `id` | What events, commands, `held_item` and cooldowns name it by. |
| `slot_kind` | `weapon` (held and fired), `gear` (used), `ability`, `passive` (works by being carried) or `leader_ability`. |
| `class` | For a weapon the kind of gun: `rifle`, `smg`, `shotgun`, `sniper`, `lmg`, `pistol`, `launcher`, `melee`. |
| `label` | Optional, for logs only. |
| `delivery` | How it gets to its target. `kind`: `hitscan`, `projectile`, `arc_throw`, `melee`, `cone`, `line`, `ground_aoe` (works on whoever stands there), `self`, `ally`, `place`, `structure` (held at a goal marked `tool`), `grab_hold` or `passive`. Numbers, where they apply: `fire` (`auto`, `semi`), `range_m`, `projectile_ms`, `blast_m`, `blast_half_m`, `area_m`, `reach_m`, `cone_deg`, `fuse_s`, `throw_ms`, `loft_deg`, `cast_s` (hands busy), `delay_s` (from cast to effect). |
| `resource` | What it costs. `kind`: `ammo`, `cooldown`, `heat`, `mana`, `energy`, `nitro` or `charges`. Numbers: `mag`, `reload_s`, `rounds_per_s`, `cost`, `cooldown_s`, `count` (per life, 0 unlimited), `max_placed`, and a gun's kick `recoil_pitch_deg`, `recoil_yaw_deg`, `recoil_recover_s`. |
| `effects` | What it does, one or more: `kind` (`damage`, `heal`, `revive`, `repair`, `smoke`, `blind`, `gas`, `reveal`, `jam`, `resupply`, `shop`, `recall`, `stun`, `slow`, `silence`, `root`, `knockback`, `shield`, `speed_boost`, `trigger_switch`, `order`), `amount`, `share` (of full health a heal gives), `duration_s`, `targets` (`person`, `vehicle`, `structure`, or a class from `things`). |
| `leader` | For a `leader_ability` (section 6.5). |

A brain that does not know a word leaves that entry, or that effect, out of
its reckoning; it is no error.

Example, trimmed (values are illustrative, not measured; whole ones for a
shooter, a racer, a MOBA and a platformer are in
`BotBrain.Tests/FourGenreFixturesTests.cs`):

```json
{
  "protocol": 1, "title": "example-shooter", "build": "1.05",
  "body_kind": "real_client", "tick_hz": 30, "truth": "partial",
  "look_output": "stick",
  "space": { "kinds": ["navmesh_3d"], "map": { "id": "mp_hub", "hash": "..." } },
  "controls": [
    { "mode_id": 0, "name": "on_foot", "locomotion": "foot", "aiming": "aim_3d",
      "perception_mode": "fov_3d_los",
      "actions": ["fire", "aim", "reload", "jump", "crouch", "sprint",
                  "melee", "interact", "swap_weapon", "throw", "ability_1"],
      "look": { "max_turn_deg_s": 220, "aim_scale": 0.55, "aim_assist": true },
      "move": { "walk_ms": 4.2, "sprint_ms": 6.5, "crouch_ms": 2.0 } }
  ],
  "teams": { "ids": [0, 1], "hostile": [[0, 1]] },
  "kit_catalog": [
    { "id": 12, "slot_kind": "weapon", "class": "rifle",
      "delivery": { "kind": "hitscan", "fire": "auto", "range_m": [5, 60] },
      "resource": { "kind": "ammo", "mag": 30, "reload_s": 2.4, "rounds_per_s": 10 },
      "effects": [ { "kind": "damage" } ] }
  ],
  "goal_kinds": ["capture_zone", "score_race"],
  "identity_hidden": false,
  "capabilities": ["los_hint"]
}
```

### 5.4 Custom loadouts, unlocks and looks (agreed 2026-12-11)

Optional, for a game whose players build their own kits. Without `progression` nothing here happens and the
brain only answers `CHOICE` kind `loadout` as before.

**Who owns what.** The body (the game server) owns every player's record —
bots' exactly as people's: level, currency, skill points, what is
owned, stats, awards and the saved loadouts. It is the only judge of what is
legal. The brain is the player's mind: it is told what exists and what this
soldier has, and answers with what it would buy, build and wear. Nothing of
a game's progression is stored in the brain.

**`manifest.progression`**: `mode` (`pre_spawn`: kits are built between lives, or `in_match_shop`: bought
during the match, anywhere, or only by a `pickup` whose kit entry has the effect `shop`), `slot_count` (custom slots a player keeps),
`budget` (a point pool every loadout must fit, null for none),
`allow_mid_match_edit`, `currency_name` (display only), `categories` and
`catalog`.

- A **category**: `id` (the body's key), `role` (fixed vocabulary: combat
  `primary`, `secondary`, `heavy`, `equipment`, `armor`, `perk`, `attachment`;
  `skill` — owned, never carried; looks `head`, `voice`, `outfit`, `headgear`,
  `facewear`, `emblem`, `calling_card`, `title`, `icon`, `weapon_camo`,
  `medal_showcase`, `cosmetic`), `is_profile_slot` (account-wide, not per
  loadout), `parent_category` and `attach_slot` (for children: attachments,
  an outfit over armour), `min` (0 lets a player drop it), `max`, `unique`.
  A child category's `min` applies only when its parent holds something.
- A **catalog item**: `id` (opaque), `categories`, `teams` (null for all),
  `manifest_item_id` (its `kit_catalog` entry in play), `budget_cost`,
  `unlock_level`, `price`, `skill_point_cost`, `purchase_group` (buying one
  owns the group), `prereq_ids`, `unlock_usage` (`{target_id, metric:
  kills|uses|xp|time_s, threshold}`), `upgrade_tiers`, `required_awards`,
  `compatible_parents` (parents that take this child), `required_children`
  (child category → the item that must fill it unless another compatible one
  does: iron sights), `exclusive_group`, `power_tier` (0 starter .. 1 top),
  `tags` (fixed vocabulary, `LoadoutTags`: what it is for — `assault`, `smg`,
  `sniper`, `shotgun`, `lmg`, `sidearm`, `launcher`, `heal_self`, `medkit`,
  `revive`, `repair`, `frag`, `smoke`, `flash`, `gas`, `mine_ap`, `mine_at`,
  `sensor`, `jammer`, `optic_short|mid|long`, `suppressor`, `foregrip`,
  `bipod`, `ext_mag`, `underbarrel_gl`, `armor_light|med|heavy`, `perk_*` —
  and how it looks — `tactical`, `flashy`, `edgy`, `goofy`, `prestige`,
  `rare`, `camo_dark`, `camo_bright`, `default_starter`), `label` (logs only).
- An item is **usable** when owned, or free (no price, no skill points) with
  its level, prerequisites, awards and usage met. It is **buyable** when not
  usable, priced, every gate met and affordable.

**`LOADOUT_STATE`** (body → brain, JSON): `slot`, `level`, `currency`,
`skill_points`, `budget_override` (a level's own budget), `owned_ids`,
`item_tiers`, `item_usage` (`{kills, uses, xp, time_s}` by id),
`unlocked_awards`, `recent_unlocks` (new since the last match: what a player
shows off), `career_summary` (flavour only), `current_profile_slots`,
`current_loadouts` (`{index, slots: {category: [ids]}, valid}`),
`map_matches` (2026-12-15, optional): matches this soldier has played on each
map, by map id (the map package's id), as the game keeps them; the brain reads
the entry for the map it is on for how well the player knows it (the
game owns the count). Read whether or not the game declared `progression`.
`challenges` (2026-12-15, optional): awards the soldier can still earn, for a
player grinding a challenge, each `{id, kind, tag, career, progress, target}`.
`kind` is the brain's word for what counts: `kills`, `kills_with` (with `tag`
the weapon's catalog tag: `sidearm`, `sniper`, `smg`, `shotgun`, `lmg`,
`assault`, `melee`, `frag`, `launcher`), `headshots`, `long_kills`, `heals`,
`revives`, `repairs`, `plant_charges`, `defuse_charges`, `destroy_structures`,
`vehicle_kills`, `turret_kills`, `mines`, `assists`. `career` true is counted
over every match (a medal), false within one (a ribbon, `progress` 0). The
body leaves out awards play cannot aim at and those already won; `id` is for
logs and the viewer only.

**`LOADOUT_UPDATE`** (brain → body, JSON): `slot`, `buy_ids` (in order; the
body skips what it refuses; buying something already owned is a no-op),
`upgrades` (`{item_id, target_tier}`), `profile_slots`, `loadouts` (only the
slots the brain rebuilt; a slot left out keeps what it has), `preferred_slot`.

**When.** At a seat's join, and with `allow_mid_match_edit` after a mid-match
unlock. The brain answers on the link's thread off the 30 Hz tick; the body
re-offers the loadout `CHOICE` from the saved loadouts.

### 5.5 Versions, and what changed from version 0

Version 1 is frozen. What may still be added: an optional field whose absence
means what it meant before, a new word in a vocabulary, a new kind of entity,
resource, status or event, a new message. What makes it version 2: a field or
word taken away or given another meaning, or any change to the layout of a
record. A body and a brain of different versions do not play together; the
`WELCOME` says so. Recordings hold the manifest's `protocol`, and the viewer
and tools read both.

| Version 0 | Version 1 |
|---|---|
| `control_modes`, a table by name with fixed numbers | `controls`, a list, each with the game's own `mode_id` (5.2) |
| `items` | `kit_catalog`, with `use` now `delivery.kind`, `effects: ["blast"]` now a `damage` effect, `use_s` now `delivery.cast_s`, `effect_s` and `heal_share` now each effect's `duration_s` and `share` (5.3) |
| `abilities`, with ids of their own | in `kit_catalog` as `leader_ability`, sharing one set of ids with items; `strike` is now a `damage` effect (6.5) |
| `objectives` (names) | `goal_kinds` |
| `map`, `barriers`, `play_areas`, `move.gravity_ms2` | in `space` (5.1) |
| `moves` | in the mode's entry in `controls` |
| `loadout_rules` | `progression` |
| message `OBJECTIVES`: `objectives`, each with `primitive` | `goals`, each with `kind`: `hold_zone` → `capture_zone`, `interact` → `interact_target`, `carry` → `carry_item`, `checkpoints` → `course_race`; `score_race` is the same |

`BotBrain.BodyKit/ItemSheet.cs` turns a flat item row, as profiles and
`--gear` files still have them, into a kit entry.

## 6. Vocabularies

### 6.1 Control modes

A control mode is how an agent is steering right now. An agent has exactly
one at a time and changes it when the body says so (entering a vehicle,
mounting a gun). Each mode has its own motor profile and skills inside the
brain. The names below are the usual ones, with the numbers of `ControlMode`;
a game may use its own of both, and the brain tells the kind by `locomotion`
and `aiming` (section 5.2).

| Mode | Axes | Notes |
|---|---|---|
| `foot_shooter` | move x, move y, look x, look y | First- or third-person shooting on foot. |
| `foot_melee_stealth` | move x, move y, look x, look y | Third-person, targets chosen by lock-on, climbing, crowds. |
| `drive` | steer, pedals | Ground vehicles (specified 2026-11-30). Axis 0 is the wheel (+ right, as the move stick's x); axis 1 the pedals: + throttle, − brake, and reverse once stopped (a console's two triggers on one axis); axes 2 and 3 a free look the body may ignore. The vehicle's handling is the manifest's `vehicles[].drive`. |
| `turret` | look x, look y | Fixed or vehicle-mounted gun. Axes 2 and 3 carry the look, as on foot; 0 and 1 are ignored. Its look curve is the mode's own `look`. Agreed 2026-11-29. |
| `ride` | look x, look y | A seat with no gun and no wheel: look only, no actions. Agreed 2026-11-29. |
| `bike_2d` | lean, throttle, brake | Reserved (Trials). Not specified. |
| `fly` | turn, throttle, slide, climb | Aircraft (2026-12-23). Axis 0 turns (+ right); axis 1 is the throttle (one that hovers: forward and back; a wing: from its slowest speed at −1 to its fastest at 1); axis 2 slides sideways (one that hovers only); axis 3 climbs (+ up). The handling is the manifest's `vehicles[].fly` (section 6.4). |

### 6.2 Actions

Actions are named, not buttons. The manifest lists which exist in each mode,
and the body maps them to pad buttons or applies them directly.

`fire`, `aim`, `reload`, `jump`, `crouch`, `prone`, `sprint`, `melee`,
`interact`, `swap_weapon`, `throw`, `use_item`, `handbrake`, `boost`, `horn`,
`enter_exit`, `lock_target`, `high_profile`, `ability_1` … `ability_8`,
`taunt`, `vault`, `climb`, `give_up`.

Each tick an action is either held or not. The brain produces the press and
release timing. An action that needs a target (an ability aimed at an entity
or a point) is sent as a targeted command beside the held set.

Optional `foot_shooter` verbs (all gracefully omitted when absent from
the mode's `actions`):
- `give_up`: ends this life and waits for the next. Held by a downed player with no help coming and, since 2026-12-27, by one on
  its feet who has stood for a while where nothing leads on. A body that has no such thing for people leaves it out.
- `aim`: ADS beyond hipfire range, while peeking cover, or camping (motor scales turn/pitch ceilings by `look.aim_scale`).
- `crouch`: behind cover, while interacting/repairing, or crouched while braced/camping.
- `prone`: long-range stationary camps or marksman holds (falls back to `crouch` if `prone` is absent).
- `jump`: obstacle-clear / stuck recovery steps.
- `melee`: point-blank strike inside ~2.4 m or when the magazine runs dry up close.
- `swap_weapon`: switch to sidearm under close fire with an empty primary magazine, then back when clear.
- `vault` (agreed 2026-12-16): pressed at low cover on a route over it (a `VaultArea` link, section 9.2). A game without it never routes over vault links; a body that mantles on contact may still list it and ignore the press.
- `climb` (agreed 2026-12-16): pressed at a ladder's foot or top to get on, for a game that needs a press. A body that mounts ladders on contact leaves it out; the brain then pushes the stick into the rungs.

### 6.3 Goals

Game modes are built from these. Each live goal has a `kind`, an `id`, and
may be `locked`, name other goals it `requires`, the `squads` it is for and
its `value`. A kind the brain does not know, or does not play, is left alone
and named in its log; the rest of the message counts.

| `kind` | Meaning | Its own fields |
|---|---|---|
| `capture_zone` | Be inside an area to earn or deny. | a place |
| `interact_target` | Stand at a thing and hold an action for a time. | a place, `tool` |
| `carry_item` | Take an item or vehicle and bring it somewhere. | a place (where to), `attached_entity`, `by_hand`, `for_team` |
| `score_race` | First side to a score, or highest when time ends. | `target`, `time_left_s` |
| `course_race` | Pass points in order (played since 2026-12-23, when driving). | `points`: in order, each `[x, y, z, half the width it may be passed in]`; `laps` (absent or 0: once, first to last); `time_left_s`. `locked` until the start. Who passed what comes as `checkpoint` events; without them the brain counts for itself |
| `lane_push` | Walk a lane with its minions and bring down what stands on it. Not played yet. | `from_team`, `to_team`, `waypoints`, `towers` (`entity`, `team`, place, `attack_range_m`, `core`), `wave_every_s`, `next_wave_in_s` |
| `traversal_finish` | Get to the end of a course. Not played yet. | a place, `checkpoints`, `coop_switch_ids` (each set to be held down at once), `players_needed`, `time_left_s` |

A place is `x`, `y`, `z`, `radius`, `owner_team` and `progress`. Kinds with a
name but no fields yet: `eliminate`, `protect`, `survive`.

The notes below use the names of version 0: `hold_zone` is `capture_zone`,
`interact` is `interact_target`, `carry` is `carry_item`.

**`interact`, as built (2026-11-17).** The brain reads three things and
nothing else. `owner_team` is the team whose it is *now* (255 for
nobody's). `progress` says how firmly that owner holds it: 1 when
settled, below 1 while a claim is still running down and the other side
can undo it (a hack holding, a charge armed). `requires` lists the
objectives a team must hold, settled, before it can work this one.
`radius` is how close a body must stand to work it. `locked` (added
2026-11-17; absent means false) says nobody can
work it any more, whoever holds it. The `objective` event carries the same
owner and progress, and the lock as bit 0 of its C field
(`ObjectiveFlags.Locked`; a body that sends 0 means not locked). Which button press does what
(start, undo, retake) is the body's business: the brain holds `interact`
at the objective and watches for the owner or progress to change. The reference game's
mapping from its objective states is in the game's body.
An objective that starts as nobody's has `owner_team` 255, and every side
takes it: the reference game's command posts (2026-11-29) are three of these,
with no `requires`, which each side then holds or takes back.

**Structures: `interact` with `tool: "repair"` (2026-11-22; charges
2026-12-01, no wire change).** A structure belongs to
a side. Whole and untouched, `owner_team` is that side and `progress` 1.
Destroyed, it is still that side's, with `progress` its integrity (0, rising
as its side holds `use_item` with a repair item at it). The other side may
set a charge on it by holding `interact` there, as at any objective; while
the charge runs, `owner_team` is the side that set it and `progress` stays
1; its own side pulls the charge by holding `interact` in turn (back to its
own side, 1) or the charge goes off (its own side, 0). The brain reads "its
own side" as the owner it was first described with, or the owner whenever
`progress` is below 1. Such a structure draws a few saboteurs, not a post's
crowd, and leaders may call strikes on it. The reference game's the command-post mode mortar
batteries are these; a body whose structures cannot
be charged simply never reports another side's owner.

**A structure's `value` (2026-12-03, the one new
wire field).** Optional on any objective with `tool: "repair"`: what the
structure is worth to its side, 0 to 1 (absent weighs as 0.5, the old
behaviour). Repairs, charges, defuses, leaders' strikes and leaders' marks
are weighted by it, and by how near the team's current fighting the
structure stands (`ShooterModule.Structures.cs`). A squad leader may mark a
structure for its squad to repair, defend or destroy with an ordinary
objective order (`C` = the flagged objective id), so a person's order on a
structure works the same way. The reference game's body sets it from what the structure
does (AA 1.0, bunker 0.9, mortar 0.8,
motor pool and bridge 0.6, gate 0.5, sensor 0.4, roadblock 0.3).

**An objective's `squads` (2026-12-04, squad
lanes).** Optional on any objective or structure: the body's squad numbers
(as its unit events give them, `B`) whose area it is. A squad with an area
keeps to it (`ShooterModule.Lanes.cs`): its leader marks structures only there and
orders elsewhere only when nothing there needs doing (×0.05), and its members
weight their own area's objectives, repairs and charges ×3 and others' ×0.1
[guess], and do not rotate out of it when its only objective stops being their
business. Lone wolves ignore it. Absent for everyone's (the old behaviour).
The reference game's body sets it from each level's squad objective lists (each pair of a
platoon's squads shares three objectives, both sides the same), and gives
each structure the squads of the listed objective nearest it [guess]. The same body spawns each bot at its own
squad's points while one is open.

**`score_race`, as built (2026-12-23; two optional fields).** `target` is the
score that ends the match, `time_left_s` the seconds left when the message is
sent; leave out what is not known. The score comes as `score` events, sent as
it changes; a body that sends none has its kills counted. With nothing else to
play in the match (no zone, site or carried thing) it is a *kill race*: players
hold the busy ground, cut off the way back from the enemy's spawn, hunt in
pairs, and go after an enemy they lost sight of; a side in front holds more, a
side behind hunts more. A body that only names `score_race` in its manifest and
sends no objective is played as before.

**`carry` on foot, as built (2026-12-23; two optional fields).** With `by_hand`
true the `attached_entity` is a flag, a battery, a bomb: an entity in the
observation (a `pickup`), taken by walking onto it, whose `parent` is whoever
has it (0: nobody). X, Y, Z and `radius` are where it is brought. `for_team` is
the one side that scores by bringing it there; a thing either side may take is
listed once for each side with the same entity. Keep sending the entity while
it is in play: one not sent for five seconds is forgotten.

**`carry`, as built (2026-12-02, no new wire
fields).** The thing to carry is the objective's `attached_entity` (a
vehicle), the destination is the objective's own position, and `radius` is
how close the vehicle must come. `owner_team` is the side that must stop
it until the vehicle arrives, then the side that brought it (settled,
`locked`); `requires` are what that side must hold, settled, before the
vehicle counts (the reference game: the transport's hack). The brain drives a vehicle
named by a `carry` only while its own side can bring it in, and then
straight into the objective, not parking short; nobody works a `carry` by
hand: the side bringing it clears and holds the place, its owners defend
it. The body says which vehicle opens when: one the game keeps shut simply
refuses the seat. The reference game's vehicle arrivals are these.

**Three or more teams (2026-12-02).** Nothing in an objective is two-sided:
`owner_team` is whichever team holds it, any hostile team may take it, and
a `locked` objective that unlocks (an objective that opens for whoever holds the others, opened for the team
holding two of A, B, C) is simply described again without the lock, with
its new owner. The body sends no `requires` for an objective whose opening
it decides itself.

### 6.4 Entities, items and vehicles

Entity kinds: `player`, `npc`, `vehicle`, `turret`, `projectile`,
`deployable`, `pickup`, `structure`, `objective_marker`, and since version 1
`minion` (9), `hazard` (10), `switch` (11) and `collectable` (12).

Items are described by class and numbers so the brain can reason about any
weapon without knowing its name: class (`rifle`, `smg`, `shotgun`, `sniper`,
`lmg`, `pistol`, `launcher`, `melee`, `thrown`, `heal_tool`, `repair_tool`,
`deployable`), fire mode, magazine size, reload time, useful range band,
projectile speed (0 for instant), blast radius, and optional recoil feedback
(`recoil_pitch_deg`, `recoil_yaw_deg`, `recoil_recover_s`; default 0 for none).

**Gear (2026-11-22).** The fields are those of section 5.3; this passage
says them flat, as the brain keeps them and as data files have them. An item
with a `use` is gear. `use` is how it is operated: `throw`, `aim_fire`
(raised by a "use item" command, then fired with `fire`), `self`, `ally`,
`place`, `structure` (held `use_item` at an objective marked `tool`) or
`passive`. `effects` is what it does: any of `blast`, `smoke`, `blind`,
`gas`, `heal`, `revive`, `repair`, `reveal`, `jam`, and (2026-12-10)
`resupply`. The numbers: `count`
(per life, 0 unlimited), `cooldown_s`, `use_s` (hands busy), `effect_s`
(a heal's time, a cloud's life, a blinding), `fuse_s`, `throw_ms`,
`loft_deg`, `blast_m`, `blast_half_m`, `area_m`, `reach_m`, `heal_share`,
`targets` (`person`, `vehicle`, `structure`), `max_placed`. Since
2026-12-01 the brain acts on `targets`: a launcher listing `vehicle` is
fired at the other side's vehicles (and its carrier goes after one its side
has seen), and a mounted gun whose weapon item lists `vehicle` is laid on
them; a gun item with no `targets` is for people only. The brain
reasons only about these, never an item's name: a new game's gear needs
only a manifest. Using an item is one targeted command (section 7.2):
the item id, a target entity (the user itself for a self heal) and a
point. The loadout is a `CHOICE` of kind `loadout` at every spawn; each
option lists item ids and, in `without`, effects this seat cannot get
(a medkit's `revive` without the skill). Since 2026-12-10 there is also a
`CHOICE` of kind `spawn_point`, offered when the bot is about to respawn:
each option carries `position` (or optional `x`, `y`, `z` in the brain's frame;
a parachute drop's height is in the air), optional `kind` (`base`, `forward`,
`vehicle`, `parachute`), `contested`, and `delay_s`, while `current` is the
spawn the body would pick; the brain answers like a loadout using persona,
`MatchAgenda`, order/objective proximity, enemy threat heat, and party/squad
proximity, and the body uses the pick if the spawn is still open. For lobby
and post-match `CHOICE`s (`vote`, `ready`, `rematch`), the brain replies after
a staggered human delay (about `1–8 s [guess]`); `vote` mixes seeded taste,
repeat-map fatigue and party correlation, while `rematch` declines emit
`SEAT_LEAVE` (`logged_off_tired` or `left_post_match`). `PHASE` transitions
(`lobby`, `loading`, `spawn_select`, `live`, `scoreboard`, `post_match`)
suspend combat/stuck timers outside `live` and resume on `live` (`downed` is
handled per seat for give-up). **Passive gear** (`use: passive`) is the brain's
alone: an item with `reveal` puts enemies moving or firing within its
`reach_m` of the carrier on its side's picture (an item whose `targets`
leave out `person` shows mines only), an item with `jam` hides its side
within its `reach_m` from the other side's reveal gear. **Resupply
points** (2026-12-10) are `pickup` entities: the entity's `held_item` is
an item with the effect `resupply` (no `use`), its `area_m` is how far
from the point a body refills, and the entity's team is the side that may
use it (255: anyone); the body does the refilling. `AgentRecord.Cooldowns` byte i
is the i-th gear item of the loadout (255: none left). `explosion`
events name the thrower (A) and the item (C); `revive` names the patient
(A) and the medic (B).

Vehicles: class, top speed, and seats with a role each (`driver`, `gunner`,
`passenger`). Taking a seat changes the agent's control mode to the one the
seat declares.

**Vehicles and guns, as agreed 2026-11-29.**

- **The manifest's `vehicles`** is a list of classes: `id`, `class`
  (`emplacement`, `wheeled`, `tracked` or `air`), `moves` (false for a fixed
  gun), `health`, `reach_m` (how close a body must be to get in), `seats` and
  `guns`.
  - **Seats:** each seat has `role`, `mode` (`drive`, `turret` or `ride`),
    `gun` (an index into the guns; null means a gun the body gives no aim
    numbers for, which the brain does not take) and `count` (a run of alike
    seats). Seat indexes count every seat.
  - **Guns:** each gun has `items` (manifest item ids: the weapons are
    ordinary items) and `yaw_deg` (relative to the vehicle's facing; null
    means all the way round). It also has `pitch_deg` (up positive) and the
    heat numbers `shots_to_overheat`, `cool_s` and `overheat_s`.
  - **Doors (2026-12-21, optional):** `doors`, a list of `[forward, left, up]`
    offsets in metres from the vehicle's position, turned by its facing, and
    `door_reach_m` (default 2). A class with doors is got into only by
    standing within `door_reach_m` of one (its floor), not anywhere within
    `reach_m`, and the `seat` command that gets out (target 0) names the door
    to leave by in `x` (NaN: any). A game whose people man a gun only by
    changing seats once inside (the reference game) seats a bot that asks for a gun from on
    foot in a free passenger seat first and moves it to the gun a moment
    later. The reference game sends its bunkers' six dismount points as doors. The brain
    walks to the nearest door whose floor joins the map, and leaves by the
    door toward its objective, away from a believed attacker as far as its
    nerve is low, and otherwise by a door each bot likes at each vehicle.
  - **What it gives whoever is aboard (2026-12-28, optional):**
    `occupant_effects`, a list of the kit catalog's own words: `heal`,
    `resupply`. It is for the class: every vehicle of it does this, in every
    seat, while it is not destroyed. The body does the healing and refilling
    and reports it as health and rounds; the brain only decides to get in for
    it (`gear.refill_aboard`). Absent or empty: nothing, as before.
- **A vehicle is an entity** of kind `vehicle`: `appearance` is the class id,
  plus its team, health and facing, and Alive while not destroyed.
- **Whoever is aboard,** person or bot, carries `parent` (the vehicle), `seat`
  and `in_seat`. A gunner's record is the gun: its position is the gun's eye
  less the eye height, and its yaw and pitch are the gun's. A passenger is
  inside: the brain does not see or target it.
- **In the `turret` mode, the agent record** has `ammo_in_mag` as the weapon's
  rounds (65535 for unlimited) and cooldown byte 0 as the heat: 0 cold to 254,
  with 255 meaning overheated and locked.
- **Driving (2026-11-30).** A class with a `drive` seat may carry `drive`:
  `top_speed_ms`, `reverse_speed_ms`, `accel_ms2`, `brake_ms2`,
  `turn_radius_m` (its tightest turn), `max_yaw_deg_s`, `length_m` and
  `width_m`. The brain plans speed, turns and routes from these (a missing
  block means the brain's defaults). Whoever moves the vehicle (the game's
  client, or a server-side body that has none) reports it as the entity's
  position, facing and velocity as before; the brain asks for the driver's
  seat with the seat command and an explicit seat index.
- **Driving, more (2026-12-23), all optional.** In `drive`: `lateral_ms2` (the
  side pull it holds in a bend) and `drift_s` (how long its way takes to follow
  its nose: a boat). A class of `"water"` keeps to the map's `swim` area. The
  `drive` mode's own `actions` may list `fire` (the driver has a gun: the
  class's gun data as for a turret), `boost` and `handbrake`; a button not
  listed is never pressed.
- **Flying (2026-12-23).** A class with a `fly` seat carries `fly`: `hover`
  (true a helicopter, false a wing), `top_speed_ms`, `min_speed_ms` (a wing's
  slowest), `side_speed_ms`, `climb_ms`, `accel_ms2`, `turn_deg_s`,
  `pitch_deg`, `ceiling_z`, `length_m`, `width_m`, `height_m`. The brain flies
  over what the map package has standing; never under a roof or a bridge.
- **Getting in, changing seats and getting out** is one targeted command with
  the reserved item id 255 ("seat"). The target is the vehicle, or 0 to get
  out. X is the seat index, or NaN for any free seat of the role in Y (0
  gunner, 1 passenger). The body applies the game's rules and silently
  refuses what they refuse.

### 6.5 Abilities

Each ability has an effect class (`area_denial`, `self_buff`, `disguise`,
`reveal`, `heal`, `strike`, `possess`, `order`), a target type (`none`,
`self`, `entity`, `point`), a cooldown and a range. `possess` moves the
agent's control to another entity. `order` is a command given to other
players and arrives at them as an event.

**Leaders' abilities, as agreed 2026-11-29** (built: `order`, `reveal`, `strike`).

- **The manifest's `kit_catalog`** lists them with `slot_kind`
  `leader_ability`: an effect `order`, `reveal` or `damage` (a strike), whose
  `targets` say what an entity target may be (`person`, `vehicle`) and whose
  `duration_s` is a strike's length; `resource.cooldown_s`; and `leader`, with
  `target` (`objective`, `entity` or `point`), `rank` (the lowest rank that
  has it: 1 squad leader, 2 platoon leader, 3 commander), `teams` (empty: all),
  `delay_s` (a strike's wait), `radius_m` and `damage` (for judging; the body
  does the harm). A side whose ability differs has an entry, and an id, of its
  own. `KitEntrySpec.ForLeader` makes one.
- **Using one** is a targeted command (`CommandRecord`) whose `Kind` is
  `CommandKind.Ability` and whose `Id` (`u16`) is the ability's. The target
  entity names an objective as `0x80000000 | its id`, or an entity by its id;
  0 is a cancel. For `order`, X is the squad addressed (the body's squad number;
  NaN for the issuer's own squad) and Y, Z are NaN; for `strike`, XYZ is the
  point. The body applies the game's rules (rank, side, cooldowns) and silently
  refuses what they refuse.
- **What comes back:** the body echoes an order or a reveal as an `order`
  event, announces a strike with a `strike` event, and reports its landing as
  `explosion` and `damage` events.
- **The chain of command** is the body's: it appoints leaders and tells the
  brain by `unit` events (6.7). The brain never appoints.

### 6.6 Hidden identity and hints

Two things the brain must be able to *not* know:

- **Hidden identity.** When the manifest sets `identity_hidden`, every
  character carries an appearance id, and the body still reports which ones
  are players. The brain's perception withholds that fact from each agent
  and lets it be inferred from behaviour (running, climbing, changing
  direction oddly).
- **Hints.** Some games tell a player roughly where something is: a compass
  toward a target, a radar ping, a marker placed by a teammate. A hint is a
  bearing or position with an uncertainty, optionally tied to an entity.
  Hints are the only way the brain learns anything the agent cannot see.

### 6.7 Events

`damage` (victim, attacker if known, direction, amount), `death` (victim,
killer, item), `shot` (entity, position; since 2026-12-11 Value, when above
0 and below 1, is how far a suppressed shot carries as a share of a plain
one: heard only that far, never from afar, never on a minimap — 0 or absent
is a plain shot), `explosion` (position, radius),
`objective` (id, new state, progress, owning team, flags: locked), `score` (team, value),
`order` (issuer, objective or point), `hint` (section 6.6), `revive`,
`seat_change`, `control_mode` (agent, new mode, new controlled entity),
`carries` (kind 15, 2026-12-23: A the agent, C the item, Value 1 has it, 0 no
longer; for gear its loadout choice did not name), `checkpoint` (kind 16,
2026-12-23: A the racer or its vehicle, B points passed since the start, laps
and all, C the objective).

As agreed 2026-11-29:
- **`seat_change`** is sent for every player: A the player, B the vehicle (0
  got out), C the seat (255 none).
- **`control_mode`** is sent for agents: A the agent's entity, B the new mode,
  C the entity it now controls. The agent record's mode is the truth each
  tick; the event is the edge.
- **A `damage` event can name a vehicle** as its A.
- **`order`** (kind 7, from a person or a bot, the echo of a bot's own
  included): A the issuer (0 the game), B the squad it is for (the body's
  squad number; 0xFFFFFFFF every squad under the issuer), C the target
  (`0x80000000 | objective id`, an entity, 0 none), XYZ a point (NaN none),
  Value the kind: 0 cancel, 1 objective, 2 entity (a reveal: the squad keeps
  its order and learns where the enemy is), 3 point.
- **`unit`** (kind 12), for every player when it joins and whenever it
  changes: A the player, B its squad (the body's number; 0xFFFFFFFF none),
  C its rank (0 member, 1 squad leader, 2 platoon leader, 3 commander), Value
  its platoon (-1 none).
- **`strike`** (kind 13): A the caller, C the ability id, XYZ the centre,
  Value the radius. It lands after the ability's delay.
- **`callout`** (kind 14, agreed 2026-12-16): a non-verbal ping, spot, or
  context request from a person or bot: A the caller entity (0 the game),
  B the target entity (0 none), C the `CalloutKind` (`1` = `spot_enemy`,
  `2` = `need_heal`, `3` = `need_revive`, `4` = `need_repair`, `5` = `need_ammo`,
  `6` = `need_pickup`, `7` = `attack_mark`, `8` = `defend_mark`, `9` = `thanks`),
  XYZ a world point (NaN none), Value the audience scope (`0` team, `1` squad,
  `2` local proximity).

The brain derives footsteps and other continuous sound from entity speed and
stance. The body does not send them.

## 7. Per-tick records

### 7.1 `OBSERVE`

One message per link per tick. Three lists, and three more only when there is
something in them.

**Entities** (everything this link knows about, sent once, not per agent):

| Field | Type | Notes |
|---|---|---|
| id | u32 | For players, the match-wide player id, so the brain can merge reports from several partial links. |
| kind | u8 | Section 6.4. |
| team | u8 | 255 for none. |
| flags | u16 | alive, human, downed, crouched, prone, aiming, firing, sprinting, airborne, in_seat; since 2026-12-16 climbing (1024: on a ladder or climb), swimming (2048: in swimmable water) and parachuting (4096: under an open canopy or glider; a body may set airborne with it). Bits 13–15 free. |
| position | 3 × f32 | |
| velocity | 3 × f32 | |
| yaw, pitch | 2 × f32 | Where it is looking. |
| appearance | u16 | Character class or model; for a vehicle its class id, for other things their `things` id. |
| held_item | u16 | A `kit_catalog` id. |
| health | u8 | 0 to 255 as a fraction, 255 if unknown. A vehicle or fixed gun that is alive with health 0 is knocked out and still standing: nobody asks for a fixed gun's seat then, until it is whole again. Send 0 only for that; a sliver of health is 1. |
| parent, seat | u32, u8 | Vehicle or turret occupied, if any. |

**Agents** (private state for each agent on this link):

| Field | Type | Notes |
|---|---|---|
| slot | u16 | |
| entity | u32 | Which entity it controls right now. Changes on `possess` or seat change. |
| control_mode | u8 | The mode's `mode_id`. |
| ammo_in_mag, ammo_reserve | u16, u16 | |
| cooldowns | 8 × u8 | Remaining, in tenths of a second, per ability. |
| lock_target | u32 | Entity the game has locked onto, if the mode has lock-on. |
| los_bits | optional | With `los_hint`: which entities the game itself considers visible to this agent. |

**Observers** (one per human): camera position, yaw, pitch, field of view,
and which entity they are spectating or watching in a killcam. The brain uses
this only to decide fidelity (section 8).

**What an entity has besides its body** (version 1). A game without mana,
stuns or spells sends none of this and pays no byte for it. When at least one
of the three lists has a row, the frame goes on after the observers with three
`u16` counts (resources, statuses, cooldowns) and then the rows:

| Row | Fields | Notes |
|---|---|---|
| resource, 13 bytes | entity u32, kind u8, current f32, max f32 | `mana` 1, `energy` 2, `shield` 3, `nitro` 4, `gold` 5, `level` 6, `xp` 7, `heat` 8 |
| status, 13 bytes | entity u32, kind u8, remaining_s f32, intensity f32 | `stunned` 1, `slowed` 2, `silenced` 3, `rooted` 4, `invulnerable` 5, `grabbed` 6, `hazard_active` 7 (it hurts now), `hazard_telegraph` 8 (it is about to). Intensity 0 to 1: the share of speed a slow takes, 1 where there are no degrees |
| cooldown, 10 bytes | entity u32, kit id u16, remaining_s f32 | For what the agent record's 8 bytes cannot hold: they stop at 25.4 s and at eight items |

Rows are the truth of this tick: one that is not sent is over. Today's brain
reads them and does not act on them yet.

Objectives are sent in full when the match goes live and after that only
through `objective` events.

### 7.2 `ACT`

One message per link, sent in answer to every `OBSERVE` and carrying that
observation's tick, then a record for each agent whose controls changed. An
agent at a lower fidelity tier is not in every message; the body keeps its
last record.

A brain that has fallen behind answers only the newest `OBSERVE` it has: one
that a later `OBSERVE` has already followed gets no `ACT` (since 2026-12-23). A
body must not count on one answer for each. Every other message is still taken,
in order.

| Field | Type | Notes |
|---|---|---|
| slot | u16 | |
| from_tick | u32 | The observation this was computed from. |
| axes | 4 × i16 | Meaning depends on control mode. Normalised to ±32767. With `look_output: angles`, the look axes carry absolute yaw and pitch instead. In a mode that aims with `ground_cursor_2d`, axes 2 and 3 are where the cursor is from the player, right and ahead, as a share of the mode's `cursor_range_m`. |
| held | u32 | Bit set of held actions, in the order the manifest listed them for the mode. |
| `command` | optional | 21-byte `CommandRecord`: `slot` (`u16`), `kind` (`u8`: `UseItem = 1`, `Ability = 2`, `Seat = 3`, `Callout = 4`), `id` (`u16`: manifest item, ability, or `CalloutKind` id; `0` for `Seat`), `target_entity` (`u32`), `x y z` (`3 × f32`). |

The body applies the newest record it has. If none arrives for 250 ms it
sets axes to neutral and releases all actions.

## 8. Fidelity tiers

The brain decides how much effort each agent gets from whether a human can
see it, is near it, is being targeted by it, or is spectating it.

| Tier | When | What the brain sends | Needs |
|---|---|---|---|
| Full | A human can observe the agent now or within a few seconds | `ACT` at 30 Hz with the full motor model | nothing |
| Reduced | Humans nearby but not looking | `ACT` at 10 Hz, simplified motor | nothing |
| Coarse | No human can observe it | A route and a speed; fights against other coarse agents are resolved by the brain and reported as damage | `coarse_move`, `abstract_combat` |

A body without the coarse capabilities keeps every agent at Full or Reduced.
That is fine for small lobbies and is the case for every real-client body.

Target budget: 256 agents in one world on one or two desktop cores. The
sandbox measured about 4% of one laptop core with every agent at Full
(section 14), on a map far simpler than a real level.

## 9. Map package

One per map, produced offline by a per-game export tool, stored by the brain
and found by the id and hash in the manifest.

- Navigation graph with typed links: `walk`, `jump`, `drop`, `climb`,
  `ladder`, `vault`, `swim`, `drive`.
- Collision mesh, simplified, for line-of-sight rays.
- Visibility cells: which regions can see which.
- Annotated points: spawns, cover, objective locations, vehicle spawns.
- Optional, added over time: routes and positions taken from recorded human
  play.

With no package the brain still runs: it relies on `los_hint` if offered and
builds walkable space from where it has seen players go. Behaviour is worse
until a package exists.

### 9.1 What the package is today (version 2)

The list above is the design. What is built is smaller:

- A grid of square cells (0.5 m for the reference game's levels) with a world origin.
- Per cell: walkable or not, the ground height, and eight link bits, one per
  neighbour. A link can be one-way, which is how a drop off a ledge is
  stored. Route search and flow fields follow the links, so a bot will jump
  down a platform and will not try to walk back up it.
- Optionally the level's triangles, bucketed on the same ground plane, for
  sight lines and shots in three dimensions.
- Named points: spawns per team, and points of interest that bots roam
  between when the match gives them no objective.

It holds one walkable layer. Upper floors and anything under a roof that is
also walkable on top are not represented. The file is `<id>-<sha256>.bbmap`.

`BotBrain.MapTool build <mesh.soup> <points.json> <out dir>` makes a package
from a triangle soup and a list of spawn points. It flood-fills from the
spawns: a step is allowed when the ground rises or falls by at most 0.45 m
and probes at knee, waist and chest height, also 0.25 m to each side, hit
nothing. A fall of up to 4 m becomes a one-way link. Getting the soup out of
a game is that game's export tool; the brain's side never sees the game's
own formats.

**Tracks (2026-12-25).** A game that is all track has no map package. Its road
is a file of its own, `<id>-<sha256>.bbtrack` (`TrackPackage`; magic `BBTR`,
version 1), which `BotBrain.MapTool track` makes from JSON or CSV and
`DirectoryMapStore.FindTrack` loads. The body reads it and sends the road in
`space.track`, with `map` null; the brain never opens the file, and nothing on
the wire changed for it. It also keeps bank, surfaces, the game's own speeds
and the pits, for the body. ADDING-A-GAME.md section 8.

### 9.2 Typed navigation areas (agreed 2026-12-16)

The navigation mesh (version 3+) carries Recast area ids; a package built before 2026-12-16 has only the first two and loads unchanged.

| Area | Id | What it is | Route cost [guess, `TuningProfile.traversal`] |
|---|---|---|---|
| floor | 0 | walkable polygons | 1.0 |
| drop | 5 (`NavMap.DropArea`) | one-way off-mesh link down a ledge | 1.2 |
| jump | 6 (`NavMap.JumpArea`) | one-way off-mesh link a body jumps | 1.6 |
| ladder | 7 (`NavMap.LadderArea`) | off-mesh link from a ladder's foot to where a climber steps off at the top, two-way unless built one-way | 2.4 |
| vault | 8 (`NavMap.VaultArea`) | off-mesh link over low cover (0.45–1.35 m tall, ≤ 1.2 m through [guess]), one each way | 1.4 |
| swim | 9 (`NavMap.SwimArea`) | polygons on a water surface | 3.2 |

The map tool finds vault links itself (`--vault`, for a game whose bodies vault) and takes ladders and water from the game's exporter (`--traversal <file>`: `{"ladders": [{"bottom", "top", "facing_yaw", "bidirectional"}], "water": [{"min", "max", "surface_z"}]}`, brain axes). Each world weighs the areas by its tuning and leaves out what its game cannot do (no `vault` action: no vault links) through its nav overlay; the shared mesh is never changed. Vehicles never route through swim polygons. Bodies step off only drop and jump links when they walk into them (`NavMap.DropAt`); ladders and vaults are taken with the body kit's own steps.

### 9.2.1 Special moves (version 7, 2026-12-23)

A game lists what its players can do besides walk, sprint and crouch in the
`moves` of the mode in `controls`, and how hard things fall there in
`space.gravity_ms2`. The same list goes to the map tool (`--moves <file>`:
`{"gravity_ms2", "moves": [...]}`), which finds where each one leads.

| Field | For | Meaning |
|---|---|---|
| `id`, `action` | all | its name (the map's links go by it); the action pressed, `id` when absent |
| `kind` | all | `leap` (up and over), `pull` (drawn along a line to a ledge), `glide` (down slowly and far), `burst` (fast along the ground, no links), `drift` (a slide through a bend, no links; not played yet) |
| `item` | all | only for whoever has this item: in their loadout, or by a `carries` event. Absent: everybody |
| `cooldown_s` | all | before the same player can do it again |
| `up_ms`, `second_up_ms` | leap | speed up at the press, and at a second one in the air |
| `run_ms`, `air_accel_ms2`, `air_max_ms`, `gravity_ms2` | leap | speed across it is taken at, steering in the air, its own fall if other than the game's |
| `reach_m`, `rise_m`, `speed_ms` | pull | how far, how far up, how fast |
| `reach_m`, `speed_ms`, `sink_ms` | glide | |
| `speed_mult`, `duration_s` | burst | |

The links are a list of their own in the package, not in the mesh: a body
that knows none of them walks the same map as before, and a package built
without `--moves` stays at its old version. The body flies the move; the
brain presses, steers and looks, and gives a link up for the match when
three tries miss.

### 9.3 Soft concealment volumes (version 5, agreed 2026-12-16)

Maps without soft concealment (`Concealment is null`) stay version `2` or `4` byte-for-byte. When soft concealment is attached (`BotBrain.MapTool --concealment <file.json>`), `GridMap.Serialize()` writes package version `5`, storing a `hasNav` flag before `Nav` (supporting both grid-only and navmesh packages), point heights, and a trailing `ConcealmentMap` chunk (`"BBCC"` magic, format version `1`) holding compact game-agnostic optical-attenuation volumes:

- `Shape`: `Box` (`0`, yaw-rotated around Z), `Cylinder` (`1`, vertical Z), or `Sphere` (`2`).
- `Kind`: `Generic` (`0`), `TallGrass` (`1`), `Brush` (`2`), `Canopy` (`3`), or `SoftMesh` (`4`) (advisory for viewer tinting and posture checks).
- `Center (x, y, z)`, `HalfExtents (hx, hy, hz)` (for cylinder: `hx` = radius, `hz` = half-height; for sphere: `hx` = radius), `Yaw` (radians CCW from `+x`), and `Density` ($\sigma \in (0, 3]\ \text{m}^{-1}$, Beer-Lambert transmittance $T = e^{-\sum \sigma_i \Delta L_i}$).

Volumes are indexed into a 2D ground-plane bucket grid for zero-allocation, thread-safe ray queries in parallel `Look()`. The `--concealment` JSON sidecar schema is `{"volumes": [{"shape", "kind", "center": [x, y, z], "half_extents": [hx, hy, hz], "yaw": 0, "density": 1.6}]}` (or `radius` / `half_height` for cylinders/spheres, brain axes).

## 10. Body kit

Server-side and headless bodies all need the same three things that a real
client gets from the game for free:

1. Turn stick input into movement that stays on the ground and out of walls.
2. Turn a held `fire` into shots that hit or miss against level geometry.
3. Hold per-agent state (health, ammunition, reload timers).

These go in one shared library that reads the same map package as the brain,
so each such body only has to translate between the kit and its game's wire
format. The kit is not part of the brain and makes no decisions.

**Built: `BotBrain.BodyKit`** (no game in it; the first body and BotAgent's bridge
both use it):

| Piece | What it does |
|---|---|
| `AttachClient` | The body's end of this protocol: `Connect(host, port, manifest)` → `Welcome`; `SendSeats`, `SendObserve`, `SendEvents`, `SendPlayers`, `SendChoice`, `SendPhase`, `SendObjectives`, `SendSeatLeave`, `SendBye`; events `SeatTaken`, `SeatLeft`, `ChoiceReplied`, `ActReceived`, `Disconnected`; `TryGetControl` / `GetControlOrNeutral` give a slot's latest sticks and buttons, neutral after `StaleControlMs` (250) without a fresh ACT. Since 2026-12-14, optional `Reconnect` (`ReconnectPolicy`): a link the brain drops is retried in the background with backoff; `Reconnected(Welcome)` fires when it is back, and the body offers its seats again because the brain's world is new; `ReconnectFailed` and `ReconnectGaveUp` report failures; a `BYE` the body sent itself is never retried. Off by default. |
| `FootBodyMotor`, `FootMotorConfig` | A player on foot: `StepLook` (the manifest's look curve), `ComputeWantedVelocity` (walk, sprint, crouch, prone, aimed speeds; side speeds), `StepVelocity`, `WalkOnMesh` / `WalkOnGrid` (stays on the map package's floors, steps, drop links, gravity, a jump as a negative fall speed), `StepJump`. `FootMotorConfig.FromSpecs(move, look)` from the manifest's own specs. |
| `RacingManifestBuilder`, `RacingBodyMotor` (2026-12-25) | For a game that is all track. The first makes the manifest and the `course_race` goal from a track package, a `drive` and what buttons the game has; the second turns ACT into steering, throttle, brake, reverse, handbrake, boost and "put me back", with dead zones, a limit on how fast the wheel moves, and a way out for a car held against a wall. ADDING-A-GAME.md section 8. |
| Traversal steps (2026-12-16) | `FootBodyMotor.StepParachute` (canopy glide by the stick, descent, walls/out-of-bounds guard; the reference game's body uses it), `TryMountLadder` / `StepLadder` / `LetGoOfLadder`, `TryStartVault` / `StepVault`, `InWater` / `SwimVelocity`, with `FootMotorConfig.ClimbSpeed`, `SwimSpeed`, `ParachuteGlide`, `ParachuteDescent`, `VaultTime`, `VaultRise` (from the manifest's move tuning where given). |
| `VelocityEstimator`, `TrappedTracker` | People's velocity from their positions (teleports and respawns cut off), and spawn points or bodies with no way off the mesh. |
| `CoordSpace` | A game's axes, handedness, units and yaw/pitch conventions to and from the brain's (metres, z up, yaw from +x counter-clockwise). |
| `GameProfile`, `MapPackageResolver` | A game's numbers in the sandbox profile format (look, move, guns), and finding a level's map package in a folder or a resource. |

## 11. Paper check against five titles

Each title is written out in protocol terms. Mode lists are from memory and
should be confirmed against each game before its body is built.

### A large team shooter with squads and vehicles (the reference game)

| Aspect | Expression |
|---|---|
| Body | Server-side, inside the game's own server. One link, up to 255 agents. |
| Control modes | `foot_shooter`, `drive`, `turret`. |
| Teams | Two, in one mode three. |
| Team deathmatch | `score_race`. |
| A sabotage mode | Two `interact` objectives, then a third that requires both. |
| Stealing vehicles | `carry` where the carried entity is a vehicle, with a destination. |
| A long assault | A chain of `interact` objectives with prerequisites, plus `eliminate` on support structures and `interact` to repair them. |
| Holding command posts | `hold_zone` × 3 with a time limit. |
| Squad and platoon orders | `order` ability for leaders, `order` event for members. |
| Leader support calls | Abilities with effect `strike` or `reveal`, target `point`. |
| Revive, heal, repair | Items of class `heal_tool` and `repair_tool`. |
| Spawn selection | `CHOICE` of kind `spawn_point`. |
| Scale | Needs `coarse_move` and `abstract_combat`. |

Finding: in this server, clients own their characters. A client sends its
own position, yaw and pitch, and reports its own hits (`ClientUpdate`,
`NetHit`). The server does not move characters or trace shots. A bot here is
therefore a character whose fields the server writes itself, so the body has
to supply movement and shot tracing. Its data holds spawn points
and level objects but no level collision data, so it was the first customer
for the body kit and for a map export tool.

### A small-lobby shooter on PC

| Aspect | Expression |
|---|---|
| Body | Real client through the shim. One link per bot, `truth: partial`. |
| Control modes | `foot_shooter`. |
| Team Deathmatch | `score_race`. |
| Domination | `hold_zone` × 3. |
| Moving zones | `hold_zone` whose active zones change, sent as `objective` events. |
| Arson | Two `interact`, then a `hold_zone` that requires both, reversible by the other side. |
| Revive | `interact` on a downed teammate (`downed` flag). |
| Battle cry | Ability, effect `self_buff`. |
| Lobby | `CHOICE`: `ready`, `loadout`, `vote`. |

Finding: nothing new needed. Merging partial views by player id is what
makes a full lobby of shim bodies behave as one world.

### A driving game with its own modes (PC)

| Aspect | Expression |
|---|---|
| Body | Real client through the shim. |
| Control modes | `drive`. |
| Races | `checkpoints`. |
| Tag | `carry` with no destination: hold the item as long as possible. |
| Follow the leader | `hold_zone` attached to a moving entity. |
| Cops and robbers | `eliminate` for one side, `survive` for the other. |
| Changing cars from afar | Ability with effect `possess`, target `entity`. The agent's controlled entity changes and the body reports it. |

Finding: forced three additions. Zones can be attached to entities, `carry`
can have no destination, and an agent's controlled entity can change
mid-match.

### A stealth game with crowds (PC)

| Aspect | Expression |
|---|---|
| Body | Real client through the shim. |
| Control modes | `foot_melee_stealth`. |
| Teams | Free-for-all in one mode (every player its own team), two teams elsewhere. |
| Free-for-all | `eliminate` with a target assigned per agent, plus `survive` against unknown pursuers. |
| Hunters and hunted | `eliminate` for the hunting team, `survive` for the hiding team, roles swap by `objective` event. |
| Chest Capture | `interact` and `protect`. |
| Escort | `protect` and `eliminate` on moving non-player characters. |
| Crowds and lookalikes | `identity_hidden`, with `appearance` on every character. |
| Compass and proximity meter | `hint` events with a bearing and uncertainty. |
| Abilities | Effect classes `area_denial`, `disguise`, `self_buff`, `reveal`. |
| Climbing | `climb`, `vault`, `drop` links in the map package. |

Finding: forced hidden identity, hints and typed navigation links. Acting
like a crowd member convincingly is a large piece of brain work inside
`foot_melee_stealth`, but it is not a protocol gap: the body already reports
how crowd characters move, and the brain can copy them.

### An open-world crime game (PC)

Added 2026-11-16. The interest here is one game whose modes are different
kinds of play: racing, shooting, objective modes and co-operative missions.

| Aspect | Expression |
|---|---|
| Body | Real client. A plug-in inside each bot's copy of the game reads players, vehicles and mission state through the game's own script functions and feeds a virtual controller. One link per bot, `truth: partial`. |
| Control modes | `foot_shooter` on foot, `drive` in a driver's seat, `turret` for a passenger shooting from a window. The mode changes every time the character gets in or out, reported per agent per tick. |
| Deathmatch, Team Deathmatch | `score_race`. |
| Race | `checkpoints`, in `drive`. |
| Race with weapons | `checkpoints`, with weapons and with getting out allowed: `drive` and `foot_shooter` in one match. |
| Turf War | `hold_zone`. |
| Odd jobs | A stream of short jobs sent as they are handed out: `eliminate` a target, `carry` a car or package to a place. |
| Cops against robbers | Crooks: `protect` the boss and reach the getaway (`checkpoints` with one point). Cops: `eliminate` the boss. |
| Co-operative missions | Every bot on one team. A chain of objectives linked by `requires`: `eliminate` computer-controlled enemies, `protect` a character, `carry` or escort to a place, `interact`. |
| Computer-controlled characters | Entities of kind `npc` with a team: hostile in missions, police hostile to whoever is wanted, bystanders on a neutral team. |
| Free Mode | No objectives. |
| Lobby | `CHOICE`: `ready`, `team`, vehicle for a race. |

Findings:

1. **Nothing new on the wire.** Mixing kinds of play needs no new message
   (see "One match, several kinds of play" below).
2. **The map package cannot hold a city.** The city is several
   kilometres across. A half-metre grid would be over a hundred million
   cells. This game needs a road graph for driving and a navigation mesh
   for walking. The game ships both as its own path data, so the exporter
   reads those instead of flood-filling triangles. This is the largest new
   piece and it is in the map package, not the protocol.
3. **One copy of the game per bot limits the count.** The game is heavy. An
   ordinary PC runs a few copies, not a lobby's worth. That is a property
   of real-client bodies; the only way round it is a program that speaks
   the game's network protocol itself, which is a far larger job than any
   body so far.
4. **Free Mode has no objective**, and a person with nothing to do is the
   hardest thing to imitate. Roaming between points of interest, as on
   foot today, is the starting point.

### One match, several kinds of play

The brain is not built per genre. It is built along two axes that do not
depend on each other, and a game mode is one choice on each:

- **How the character is controlled right now**: the control mode, per
  agent, per tick. It selects the model of the hands and the movement
  skills.
- **What there is to achieve right now**: the live objectives, per match,
  changing as the match goes. They select the goals.

| | `score_race` | `hold_zone` | `checkpoints` | `eliminate` / `protect` / `carry` / `interact` chain |
|---|---|---|---|---|
| `foot_shooter` | deathmatch | zone modes | a foot race | an objective mode, a co-op mission on foot |
| `drive` | vehicle combat | a moving zone to stay near | a race | a getaway, a delivery, an escort |
| both, switching | deathmatch with cars | | a race you may leave your car in | a mission: drive there, fight, drive back |

So such a bot is not three bots. It is one agent whose control mode
changes when it gets into a car and whose objectives are whatever the mode
has sent. The same persona carries across: someone reckless on foot is
reckless at the wheel.

What this needs in the brain that is not built, in the order to build it:

1. Read each agent's control mode every tick and pick skills and hands by
   it. (Today the brain reads only `foot_shooter` and refuses a game
   without it.)
2. The `drive` mode, proved in the sandbox on a track first: a road graph
   in the map package, the `checkpoints` objective, a driving skill, and a
   model of steering and pedals. Shared with the driving game.
3. Deciding to get in and out, and which seat.
4. The remaining objective kinds: `eliminate`, `carry`, `protect`,
   `interact`.
5. Computer-controlled characters as things to fight, guard or ignore.
6. One world from several links, each bot's game seeing only part of the
   match. Shared with every real-client game.
7. The city-scale map.

Items 1, 4 and 6 are also needed by the shooters above,
so they come first whatever the order of games.

### Result

All five are expressible with no title-specific message or field. The
open-world game added nothing to the wire and one requirement to the map
package (a road graph and a navigation mesh in place of a grid for large
maps). The first four added these to the draft:

1. Teams are ids with a hostility table, not "us and them".
2. `hold_zone` can follow an entity; `carry` can lack a destination.
3. The entity an agent controls can change (`possess`, vehicle seats).
4. Hidden identity and hints.
5. Typed navigation links.
6. Spawn choice as a `CHOICE`.
7. The body kit, because a match server may not simulate movement at all.

## 12. Open decisions

1. **Brain language.** C# fits the existing servers and lets a server-side
   body run the brain in the same process later as an optimisation. The
   protocol does not depend on the choice.
2. **Sandbox first.** Done; see section 14.
3. **Coarse tier hand-off.** How an agent moves from Coarse to Full without
   a visible snap when a human turns toward it. Needs a rule for how far
   ahead "about to be observed" looks.
4. **Scoring style.** Some games reward how a kill is made, not just that
   it happened. Whether that is an objective parameter or per-title tuning
   data is undecided.
5. **Map export.** One tool per engine. Order of work follows the order of
   titles.
6. **Recording.** Matches are now recorded from the brain's side (section
   14.5), in a format of their own, not as raw protocol frames. Still
   open: recording a person's real pad input from their client, which is
   the data for tuning the hands against.

## 13. Prior work to build from

Surveyed 2026-11-15. "Checked" means the fact was confirmed by a search that
day. "From memory" means it was not re-checked and should be before relying
on it. No published project covers the whole brain; these are parts.

### 13.1 Libraries to use directly

| Library | Use | Licence | Status |
|---|---|---|---|
| [DotRecast](https://github.com/ikpil/DotRecast) | Navigation mesh building and path queries in C#. A port of Recast/Detour. | zlib | Checked. Releases into 2026. |
| [Recast/Detour](https://github.com/recastnavigation/recastnavigation) | The C++ original, for the map export tools if they are not C#. | zlib | From memory. |
| [Fluid HTN](https://github.com/ptrefall/fluid-hierarchical-task-network) | Hierarchical task planner in C#, for squad and individual plans. | MIT | Checked (README badge). |
| [BepuPhysics v2](https://github.com/bepu/bepuphysics2) | Fast rays against level meshes in C#, for line of sight and the body kit's shots. | Apache 2.0 | From memory. |

### 13.2 Designs to port

| Source | What to take | Licence | Status |
|---|---|---|---|
| The multiplayer bots of two console shooters: [Verweij's thesis](https://www.guerrilla-games.com/read/a-hierarchically-layered-multiplayer-bot-system-for-a-first-person-shooter), the studio's 2009 slides, Game AI Pro chapter 29 | Commander, squad leader and individual layers, with orders passed down and a task planner per bot. Shipped with 14 bots per side, so it shows structure, not scale. | Papers only | Checked. |
| Quake III Arena bot: [van Waveren's thesis](https://www.cs.rochester.edu/u/brown/242/docs/QuakeIII.pdf), [code review](https://fabiensanglard.net/quake3/a.i.php), source in [ioquake3](https://github.com/ioquake/ioq3) | Per-bot character files of numeric traits (reaction time, aim accuracy, aggression, camping and others) as the starting persona vocabulary; goal selection by fuzzy weights. | GPL (C source) | Thesis checked. Trait names and botlib licence from memory. |
| [UT^2](http://nn.cs.utexas.edu/?ut2) (BotPrize 2012 co-winner) | Replay of recorded human traces for movement, combined with tuned combat behaviour. Judged human 52% of the time against 40% for real humans. | Source available, licence not checked | Result checked. |
| MirrorBot (BotPrize 2012 co-winner) | Briefly mirroring a nearby non-threatening player's movement. | Paper only | Checked. |
| [Game AI Pro](https://www.gameaipro.com/) (all chapters free) | Tactical position selection, influence maps, perception systems, racing lines. Game AI Pro 3 chapter 17 covers Driver San Francisco's own AI. | Papers only | Checked. |
| TORCS and Speed Dreams driver robots | Reference racing drivers for the `drive` mode. | GPL | From memory. |

### 13.3 Learned approaches, for later

These need recorded play we do not have yet. The protocol already carries
what they need, so a hand-built skill can be replaced by a learned one
without changing a body.

| Source | Relevance | Status |
|---|---|---|
| [Human-like Bots for Tactical Shooters Using Compute-Efficient Sensors](https://arxiv.org/abs/2501.00078) (Riot Games, modl.ai, 2025) | Imitation learning from 48.6 hours of play by 28 people, ray-cast sensors instead of pixels, inference on modest CPUs. About a third of participants took the bots for humans. Closest match to our observation design. | Checked. |
| [Learning to Move Like Professional Counter-Strike Players](https://arxiv.org/abs/2408.13934) (MLMove, 2024), code at [mlmove.github.io](https://mlmove.github.io) | Learned movement model beside a rule-based module for everything else. 123 hours of data for one map and one mode. | Checked. |
| [Counter-Strike Deathmatch with Large-Scale Behavioural Cloning](https://arxiv.org/abs/2104.04258) (2021), [code](https://github.com/TeaPearce/Counter-Strike_Behavioural_Cloning) | Pixels to actions. Not our route, useful as a baseline. | Paper checked, licence not confirmed. |
| [NitroGen](https://arxiv.org/abs/2601.02427) (NVIDIA, 2026), [code](https://github.com/MineDojo/NitroGen) | Open pixels-to-gamepad model across 1,000+ games. Needs rendered frames per bot, so it does not fit the 256-agent budget. Non-commercial licence. | Checked. |

### 13.4 Measuring human-likeness

| Source | Use | Status |
|---|---|---|
| [Navigation Turing Test](https://arxiv.org/abs/2105.09637) (Microsoft, ICML 2021), [code](https://github.com/microsoft/NTT) | Train a classifier on human and bot traces to predict which is which, and use what it keys on as the list of tells to fix. | Checked. |

### 13.5 Motor model

| Source | Use | Status |
|---|---|---|
| Do, Chang and Lee, "A Simulation Model of Intermittently Controlled Point-and-Click Behaviour", CHI 2021 ([DOI](https://doi.org/10.1145/3411764.3445514)) | Aiming at still and moving targets as intermittent control with perception, click timing and device effects. | Checked. |
| Martín, Gollee, Müller and Murray-Smith, ["Intermittent control as a model of mouse movements"](https://arxiv.org/abs/2103.08558), 2021 | Evidence that corrections happen in bursts, not continuously. | Checked. |
| Harris and Wolpert 1998 (noise grows with movement speed); Meyer et al. 1988 (aiming as a first move plus corrections) | The two classic results behind overshoot-and-correct aiming. | From memory. |

### 13.6 Reference only until the licence is known

| Source | Why it is interesting | Status |
|---|---|---|
| [fun-bots](https://github.com/Joe91/fun-bots) (Battlefield 3 on Venice Unleashed) | Community bots for a revived game that follow paths recorded from players and drive vehicles. Closest project in spirit. | No licence visible on the repository page. |

### 13.7 Not found

1. **Thumbstick aiming.** The motor studies above are about mice. Aiming
   with a pad and aim assist will be fitted to our own recordings.
2. **Population and personas across games.** Nothing on persistent
   identities, schedules and quitting behaviour shared between titles.
3. **Scale.** Nothing on 256 agents with fidelity tied to what humans can
   see.

### 13.8 Licence note

The brain is under the Source First License (LICENSING.md), which does not go
together with the GPL: no GPL code (for example a port of the Quake III bot)
may go into it. Ideas and published numbers may. Bodies talk to the brain over a
socket and are separate programs, so they are generally understood to keep their
own licences. This is the common reading, not legal advice.

## 14. Sandbox results

Measured 2026-11-15 on a 12th Gen Intel Core i7-1260P laptop, .NET 10,
Release build, brain on one thread.

### 14.1 What was run

A sandbox world stands in for a game: a generated 512 m square town on a
1 m grid, two teams, three zones to hold, one rifle. It is a server-side
body speaking this protocol over TCP on loopback. Each match is ten
simulated minutes at 30 Hz with 256 players.

| Run | Bots | Stand-in humans | Fidelity | Brain per tick, mean | 99th percentile | Share of one core |
|---|---|---|---|---|---|---|
| A | 255 | 1 | all Full (worst case) | 1.23 ms | 2.34 ms | 3.7% |
| B | 255 | 1 | tiered | 0.80 ms | 1.64 ms | 2.4% |
| C | 248 | 8 | tiered | 1.03 ms | 2.05 ms | 3.1% |
| E | 255 | 1 | all Full, brain as a separate process, real-time pacing, 60 s | 1.40 ms | 3.20 ms | 4.2% |

The tick budget at 30 Hz is 33.3 ms. Peak memory for brain and sandbox
together in one process was 67 MB.

In run A the time per tick went: perception 0.63 ms, skills and motor
0.40 ms, decisions 0.08 ms, encoding and decoding 0.07 ms, taking in the
observation 0.04 ms, events 0.01 ms. The brain cast about 30,000 rays a
second, for sight and for steering.

### 14.2 What the numbers do and do not show

- **The brain is not the constraint.** 256 agents at full fidelity cost a
  few percent of one core. The cost of a title will be decided by its body.
- **Rays here are cheap.** A grid ray costs well under a microsecond. Rays
  against a real level mesh will cost several times more. At 30,000 a
  second that is still a small share of a core, but it has not been
  measured.
- **Tiering saves about a third**, not more, because only Full and Reduced
  exist. The Coarse tier is not built.
- **The first tick after the process starts takes 30 to 45 ms**, once,
  while code is compiled. In the real-time run the bots' controls were late
  for the first 19 ticks (0.6 s) and never after.
- **One setting matters.** With the .NET default the first route search of
  a match ran in unoptimised code and took 30 to 40 ms mid-match.
  `TieredCompilationQuickJitForLoops=false` removes that. Any process that
  hosts the brain needs the same setting.
- **Nothing here measures human-likeness.** The bots cross the map, notice
  enemies after a reaction time, aim through a thumb model, fight, and
  take zones. Hit rate was 30%, which is probably too high for pad players
  at these ranges and has not been tuned against any recording.

### 14.3 What is implemented

| Area | State |
|---|---|
| Version 1 (2026-12-24) | Spoken by the brain, the sandbox, the reference game's body and the second game's bridge. The brain reads the manifest and the goals once, in `BotBrain.Core/ManifestIntake.cs`, into the flat rows its behaviour has always used. Read but not played: most of `things`. |
| Lanes (V2-H, 2026-12-25) | Sandbox only: `lane_push`, `ground_cursor_2d`, `third_person_los`, abilities by delivery and effect, mana, statuses, cooldowns, `in_match_shop` (`Modules/Moba/`, `--moba-arena`). **Fog of war is the body's:** leave out of a side's OBSERVE what that side does not see, which takes one link a side. Tell what each hero can cast with `Carries`; without it everybody can cast the whole catalog. |
| Side-scrolling courses (V2-I, 2026-12-25) | Sandbox only: `sidescroll`, `screen_25d`, `space.course` in place of a map package, `traversal_finish`, leaps and hooks by `MoveVerb`, `hazard_active`/`hazard_telegraph`, switches, collectables, `grab_hold` (`Modules/Platformer/`, `--platformer-arena`). Which switches open which door is not told: the brain takes the nearest [guess]. |
| Racing on a track (V2-K, 2026-12-25) | Sandbox only: `space.track` in place of a map package, `track_radar`, cars as entities of their own (`wheeled`, kind `Vehicle`), `course_race` with laps, `drive` with grip and drift, the moves `drift` and `burst`, nitro, heat, `reset` (`Modules/Race/`, `--racing-arena`). **Only where the track is all the ground there is:** with a `map` beside it, driving is what it is in any other game (`Modules/Racing/`). Pedals go out on their axis and, where the game lists them, as the buttons `throttle` and `brake`. A missed checkpoint is not gone back for. |
| Framing, `HELLO`, `WELCOME`, `SEATS`, `SEAT_TAKE`, `OBJECTIVES`, `PLAYERS`, `OBSERVE`, `ACT`, `EVENT`, `BYE` | Implemented (including `SEAT_TAKE.party_id`/`lone_wolf`/`archetype`/`skill`/`affinities`, `PLAYERS` human metadata -> recording block 14, explicit `CommandKind` + `ushort Id` on 21-byte `CommandRecord`, and strict binary framing/trailer checks; `ProtocolVersion` remains `0` pre-alpha). |
| `SEAT_LEAVE` | Body → brain acted on (`World.RemoveAgent`). Brain → body (with optional `reason`, e.g. `"rage_quit"`) sent when body advertises `"brain_seat_leave"` capability (the reference game does). |
| `CHOICE` kind `loadout`, `CHOICE_REPLY`, the "use item" targeted command | Implemented 2026-11-22: loadout picks at every spawn; item uses: heals, revives, repair, throws and mines (section 6.4). |
| `CHOICE` kind `spawn_point` | Implemented 2026-12-10 (`ChoiceOption.position`; brain `ShooterModule.SpawnChoice.cs`, sandbox `--spawn-choice`, and the reference game's body), and upgraded 2026-12-15 with optional `ChoiceOption` metadata (`x`, `y`, `z`, `kind`, `contested`, `delay_s`): scored universally by persona, `MatchAgenda`, order/objective distance, enemy threat heat, and party/squad proximity (`TuningProfile.Lifecycle`). |
| Lifecycle `CHOICE` (`vote`, `ready`, `rematch`), `PHASE` handling | Implemented 2026-12-15 (`MindSystem.Lifecycle.cs`, `World.cs`, `BrainServer.cs`): `lobby`/`loading`/`spawn_select`/`scoreboard`/`post_match` suspend combat/stuck ticks and return neutral `ActRecord`; `vote`/`ready`/`rematch` stagger replies (`1–8 s [guess]`), apply repeat-map fatigue and party correlation, and `rematch` declines emit `SEAT_LEAVE` (`logged_off_tired` / `left_post_match`). The reference game emits `scoreboard` on match end. `RATE` and `CHOICE` `team` remain defined, not acted on (`PHASE` `downed` handles give-up). |
| Dynamic nav barriers & obstacles (2026-12-15) | Implemented: `SpaceSpec.Barriers` (`BarrierSpec`), `DynamicObstacleSpec`, `NAV_BARRIERS` (18), per-world `NavOverlay` / `NavOverlaySnapshot` using Detour `IDtQueryFilter` (`NavMap.cs`, `NavMap.Vehicles.cs`, `GridMap.cs`) without mutating shared `NavMap`; route/flow-field invalidation & reroute for foot and vehicles (`NavigationSystem.Barriers.cs`, `VehicleRacingModule.Driving.cs`), `Breachable` objective-linked cost (`NavigationTuning`). Sandbox (`SandboxBarriers.cs`) and the reference game (gates, bridges, wrecked moving vehicles); viewer blocks 17 (`barriers`) and 18 (`lifecycle`). |
| Play areas (2026-12-23) | Implemented: `SpaceSpec.PlayAreas` (`PlayAreaSpec`), `PlayArea` and `NavOverlay.SnapshotFor(team)` in BotBrain.Maps, per-side walking fields in `NavigationSystem.PlayAreas.cs`, recording block 23, drawn dashed in the viewer with the points. The reference game sends its levels' boundaries. Sandbox: `--play-areas <file>`, and `--areas-untold` to hold the bodies without telling the brain. Without the field everything is as before |
| Control modes | `foot_shooter`; `turret` and `ride` since 2026-11-29 (section 6.4: mounted guns, seats, the seat command; brain `VehicleRacingModule.Guns.cs`, sandbox `SandboxVehicles.cs`, the reference game's body); `drive` since 2026-11-30 (6.1, 6.4: brain `VehicleRacingModule.Driving.cs`, the kinematic vehicle `BotBrain.Maps/GroundVehicle.cs` and hull-fit routes `NavMap.Vehicles.cs`, sandbox `SandboxVehicles.cs`, the reference game's body). Since 2026-12-08 `BrainServer.Open()` accepts `"drive"` and opens a world when any supported control mode is present. |
| Objective primitives | `hold_zone`; `interact` with roles (section 14.8); `carry` since 2026-12-02 (6.3: a vehicle driven into the objective; the vehicle-stealing mode); `score_race` since 2026-12-23 (6.3; until then accepted and ignored); `carry` on foot since 2026-12-23. Three teams play the same objectives (the reference game's the three-team mode, 2026-12-02). |
| Perception | Field of view (about 80 degrees), line of sight against the collision mesh plus optional `.bbmap` v5 `ConcealmentMap` Beer-Lambert optical attenuation (`RayTransmittance`, posture-aware chest/head heights for standing, crouched, and prone targets; zero overhead on non-concealment maps), close-range reveal (`< 4.5 m`), muzzle-flash (`1.4 s`), sprint (`> 2.2 m/s`), and squad-ping breakthroughs `[guess]`, continuous `Awareness` accumulator (`0..1`) slowed by partial foliage and blocked below `OpaqueThreshold` (`0.15`), smooth decay on brief occlusion (`1.5 s` half-life on LOS occlusion inside FOV, `0.25 s` out of FOV `[guess]`), loose suppressive bursts (`1.5–3.0 s`, `±3.5°`) at the frozen last-seen flash/contact spot without tracking hidden movement, tactical bush-edge preference (`ConcealmentSpotBonus`), immediate bailout from foliage to solid hard cover when hit, reaction delay that grows with distance, angle off centre and stillness, four tracked enemies, memory that fades, alerts from being hit and from nearby gunfire, distant gunfire out to 160 m, a team's shared memory of where it met the enemy (contacts). |
| Decisions | Fight, chase a remembered enemy, hunt (back to its killer, toward distant gunfire, by persona, some round the side), camp at a vantage point (by persona), go to a zone, hold a zone, roam toward the fight when there is no objective. Squads of eight spread over zones once a second. With `interact` objectives: a role per bot (seeker, defender, attacker), an objective per bot, working it (holding `interact`), guarding a teammate at work, keeping a post round a defended one (14.8). |
| Motor | Aim re-planned from a noisy error estimate, thumb as a damped spring, tremor, anticipation of moving targets, trigger delay, bursts. Outside fights the look's pitch follows the ground and the bot's crosshair habit, with glances up at high places. Each persona's own top turn rate (sensitivity), flicks that overshoot and come back, strafers read a beat late. |
| Bodies among bodies | Personal space: give way within 1.5 m, pass on a persona side, shuffle off when crowded, no sprinting up a teammate's back; posts and cover spots never shared. Every life starts with a 0.4–2.5 s beat at spawn. Slowing and looking round blind corners, looks behind, sprinting in bursts; fighting from cover with peeks. Standing eyes rest on lanes, doorways and the last contact and drift; reload habits per persona, giving ground when caught empty; hearing a sprinting enemy within 15 m. |
| Team plan | Since V2-J (2026-12-24), once a second: each kind of game says what its side wants done and the side's players are shared out over it, friends together, leaders' orders first, some doing as they like (`Mind/TeamPlanner.cs`). Objectives, zones, structures; in a race a teammate covers its side's first car. Nothing new on the wire. |
| Personas | Generated from a seed: 10 `PlayArchetype` corners (`rusher` .. `wildcard`), combat/movement signatures, moods (`WarmUp`, `Confident`, `Reckless`, `Sulky`, `Bored`, `OnFire`, since V2-D `Shaken` — block 10), since V2-E own ways of fighting and of thinking that show in what they do in the same moment (block 16 `choice`), since V2-F beliefs and memories of their own and side-quests (block 15 `beliefs`, `spots`, `quest`; block 16 `quest`, `quest_step`, `quest_end`), earned memories, and optional `RosterStore` SQLite persistence of minds only (since 2026-12-15, the body owns player records: the regulars, their skill drift and relationships, since V2-F the places they did well at on their last eight levels, recurring friend cliques with shared `ClanTag`, and `PopulationDirector` staggered bursts / solo-first yielding; careers, levels and stats are the game server's, and an old roster's `player_records` table is left unread). |
| Relationships | Within a match, each bot keeps at most six directed edges (`Friend` / `Anger` / `Respect`, 0–1) fed by kills, assists, savior rescues, ally heals, vehicle repairs, ≥10 s crew time, human crouch/jump greetings, dynamic K/D respect, and vehicle-steal friction. Wired into nemesis target priority, counter-loadouts, cover frags, smoke/flash caution, flanking, buddy medic rescue urgency, buddy/party site cohesion, vehicle boarding waits, and nemesis payback closure; recorded as block 11 and persisted across matches/titles with time decay when `RosterStore` is configured. |
| Fidelity | Full and Reduced. No Coarse. |
| Worlds | One link per world. Merging several partial links into one world is not built. |
| Maps | Grid package with heights, one-way links and a triangle mesh for sight (section 9.1). One walkable layer. Built from a triangle soup by `BotBrain.MapTool`. |
| Bodies | The sandbox, and the reference game's body inside its server (section 14.4). Since 2026-12-04 the sandbox can play at a game's own pace with `--profile` (`SandboxProfile.cs`: look, move, respawn, regen, body types, guns with damage, falloff, pellets, bursts and aimed spread; each gun a loadout the brain picks). the second game's profile is written from its database (ADDING-A-GAME.md 4.1). |
| Recording | Every match can be written to a file and replayed in `viewer/index.html` (section 14.5), including each team's contacts, each hunt (14.6), each camp (14.7), each bot's style / temperament / quirks / party in its agent block, its mood changes (block 10), its relationship edges (block 11), since 2026-12-10 what it is thinking twice a second (block 15: why it chose its goal, its options' scores, its planned route; 14.5.1), and since 2026-12-15 dynamic barrier/obstacle updates (block 17), non-live match phase transitions (block 18), and team enemy-flow heat cells every 5 s (block 19 `flow`), since 2026-12-16 traversal (block 20 `traversal`: once the map's ladder and vault links, then once a second each chute's landing zone, each climber, swimmer and vault in flight), callouts (block 21 `callouts`: direction, kind, caller, slot, target, point, scope, responders), and static soft-concealment volumes once at match start (block 22 `concealment`, drawn under `#tConceal`), all drawn by the viewer. |
| Non-verbal tactical pings & callouts (2026-12-16) | Implemented in protocol/brain/sandbox: additive `CommandKind.Callout = 4`, `EventKind.Callout = 14`, `CalloutKind` (`1..9`), optional `Manifest.Callouts` (`callouts`), and `.bbrec` block `21` (`callouts`) plus `callout_note` in thought block `15`. Brain `CalloutSystem.cs` (`CalloutTuning`): outbound spots/requests/thanks with per-bot cooldowns (`8–16 s`), `10 s` target spot dedup, `35 m / 4 s` bubble cap, and legal perception only; inbound reactions with `1–2` responder caps (`2–3` for marks), `1.6×` human weighting, `0.35–1.1 s` reaction delay, `World.Flow` + non-tracking `SpotEnemy` awareness, APC `NeedPickup` pauses (`4.5–7.0 s`, aborted on full/AT fire), and `World.Relations` / crouch-nod boosts. Sandbox `QueueCallout`/`EchoCallouts`/`CapturedCallouts`; tests `CalloutTests`. The reference game's body: the squad-message packets are researched but not decoded, so callouts are not wired there yet. |
| Live inspector | Since 2026-12-10 (`LiveInspector.cs`, `BrainOptions.InspectPort`, `--inspect`): every match the brain plays can be watched in the viewer while it is played, with what each bot is thinking (block 15, live only), barriers/lifecycle/flow blocks (17–19). Section 14.5.1. |
| Enemy-flow awareness, smart sweep & marksman overwatch (2026-12-15) | Implemented, no wire change (`ShooterModule.Flow.cs`, `FlowTuning`): per-team decaying Recent (`45 s`) / Habit (`240 s`) grids with route priors, objective-flip dampening, and 3D-cached budgeted `FlowView` (24 sectors); resting gaze anchored within weapon reach; shared `PickFlowGlance` with `3 m` `WallClearAt`, `IsRearOpen` rear gating, unified `checks_behind` (`10–25 s`), and demoted/wall-checked `Rubberneck`; marksman overwatch scoring (`60–150 m`), prone/crouch LOS stance check, and kill/hit repositioning; unreachable `Mount` 8 s stall timeout and standing attacker A* / temporary site-skip fallback. Recorded in block 19 (`flow`), visualised via `#tFlow` in `viewer/index.html`, measured in `BrainStats` and `live-report.py`. |
| Vertical & non-walk traversal (2026-12-16) | Implemented (additive protocol): typed areas 5–9 (section 9.2) with per-world costs and gates, `EntityFlags` `climbing`/`swimming`/`parachuting`, actions `vault`/`climb`, the move tuning's traversal speeds. Brain `NavigationSystem.Traversal.cs` (`TraversalTuning`): under a canopy a landing zone in the glide footprint scored for safety (team flow heat, known enemies' sightlines, hard cover within 8 m) and the role's fit (rushers 15–30 m from the objective, marksmen 45–80 m and high, supports by their mates), steered to, turned to the likely threat in time to land facing it; ladders queued (one each way, a second 2.2 m behind), mounted, climbed, bailed off when hit low or hurt; low cover vaulted (the cautious hold behind hot cover up to 3 s); swimmers never shoot, crouch or sprint and make for the shore away from a shooter. Bots in the air or on a ladder make no new decisions. Sandbox `--traversal` (ladders, vaults, swimming, steered chutes by the body kit); the reference game sends `parachuting` and its canopy speeds and steers by the kit (ladders and vaults not wired yet). Tests `TraversalTests`. |
| Vehicles | Guns and seats (2026-11-29): bots get on a free gun of their side, aim and fire it through its own curve, arc and heat, ride and get out. Driving since 2026-11-30; since 2026-12-08 background driving jobs are cooperatively cancelled on `World.Close()` and collected non-blockingly on the tick thread. Since 2026-12-01 vehicles and structures are fought over (`ShooterModule.Armour.cs`): launchers and anti-vehicle guns at the other side's vehicles (by item `targets`), launcher carriers go after a vehicle their side has seen, repair kits on their side's damaged vehicles, charges set on and pulled off structures, leaders' strikes on the other side's structure (6.3, 6.4). |
| World hygiene | Expired non-player transient entities not seen for 5 s (`EntityEvictSeconds [guess]`) are periodically compacted out of the entity table (`World.cs`), and `Outnumbered()` (`ShooterModule.Suppression.cs`) counts only live players seen on the current tick. |
| Leadership | Since 2026-11-29 (brain `ShooterModule.Leaders.cs`, sandbox `SandboxLeaders.cs` with `--leaders`, and the reference game's body): the body appoints squad, platoon and commander leaders (unit events); bot leaders order their squads to objectives (or, with none, to places), platoon leaders order squads, a commander points platoons (inside the brain only); leaders reveal seen enemies and call strikes; followers take an order by Obedience (lone wolves and seekers never). Persona traits `Leadership`, `ReadsFight`, `Initiative`, `StrikeSense`. Recorded as block 13. |
| Habits (2026-12-10) | Finishing off a downed enemy in view by persona (`ShooterModule.Finishing.cs`); parachutists taken as targets with a much wider aim error, the long shot taken by marksmen and campers; a medic deals with an enemy standing over the body before the revive and leaves a body deep among enemies; attackers push in behind a teammate's grenade into their objective, a few teammates flock to their side's objective under attack, a winning side's bold bots push up to the losing side's spawn edge (`ShooterModule.Pushes.cs`); resupply (`ShooterModule.Supply.cs`, goal `Resupply`; since 2026-12-15 a bot out of rounds with no sidearm breaks off a fight for it, or for cover with no point known); passive gear (`ShooterModule.Gear.Passive.cs`); anti-vehicle mines laid where the side has seen enemy vehicles drive (`ShooterModule.Gear.Throw.cs`). Built and unit-tested; the reference game not played. |
| Extended on-foot verbs in the reference game (2026-12-10) | `aim`, `crouch`, `prone`, `jump`, `melee`, `swap_weapon` declared as foot_shooter bits 6–11 and carried out by its body: stance speeds and turn rates, the jump, the stance's and aim's gun cone, crouched/prone body and eye heights for bullets and sight [guess at the heights], knife hits, a swap that keeps each gun's rounds. The other consoles see posture [log] and Jumpfall; aiming down sights is not replicated by the reference game; the knife's swing is not sent [unknown]. People's crouch and prone now reach the brain from the same bits (the earlier `Arg1 == 1` reading was wrong). The reference game has no clan tag field, so `SeatTake.ClanTag` is not shown there. |
| Game adapters in BotAgent's bridge (2026-12-10) | `IGameAdapter` (`BotAgent/bridge/IGameAdapter.cs`): `Match` seats, walks and observes bots for any game; the adapter declares actions and teams and writes the game's movement and action messages. One file in `Adapters/` holds all of the second game's part (player info, equip, shots, reloads, the player update, jumps and launch pads), unchanged in behaviour (offline runs before and after match). Chosen by `--adapter` or game.json bridge "adapter" (default: the game folder's name). |
| BotAgent relay version 2 (2026-12-10) | The bridge packs a tick's seat messages into batches that fit the agent's buffer (relay type 11; 32 the second game bots in about 6 packets, not 32), and resends one-offs (loadout, weapon change, reload, seat close) until the agent acks them (type 12), once each and in order per seat, movement never waiting. Pooled send buffer (under 512 bytes allocated a tick in a test), `--track FILE` opt-in (no CSV by default), a health line every 30 s (bots, batching, resends, controls held neutral, world age). `BotAgent/docs/RELAY-PROTOCOL.md`. Not yet run on the console: the agent patch needs installing. |
| Custom loadouts, shopping, unlocks, looks (2026-12-11) | Implemented (section 5.4): `BotBrain.Core/Loadouts/` (`LoadoutMind`, `PurchasePlanner`, `LoadoutPlanner`, `ProfileCosmeticPlanner`, `LoadoutValidator`, `LoadoutScorer`), `MindSystem.Loadouts.cs`, `Persona.Aesthetic`, tuning `loadouts`; `AttachClient.SendLoadoutState` / `LoadoutUpdateReceived`; sandbox `--loadout-demo pool34|class|pick10` and `SandboxLoadouts.StandInServer` (a stand-in game server owning records). The reference game's body has all of it too; tests only, not played. |
| Suppressed shots (2026-12-11) | `shot` Value (6.7) honoured in `OnShot`; the reference game sends it for bots and people with a suppressor fitted. |
| Human individuality, 4 layers (2026-12-11) | Implemented, no wire change (section 14.10): tonight's `SessionCondition` per account carried across a server's matches (`SessionState.cs`, `MindSystem.Session.cs`; tired log-offs `"logged_off_tired"` with `brain_seat_leave`), a per-match `MatchAgenda`, the late-match scoreboard collapse and leader cadence (`MindSystem.Agendas.cs`), `AimHandStyle` in the motor and per-bot map familiarity, the friendly-corner startle, rubbernecking, fidgets, clan stacks of 3–6 and friend tag-alongs (`MindSystem.Tells.cs`); tuning `individuality`; blocks 15 and 16. Unit-tested and sandbox-run; not played. |
| Feelings, tastes and own business (2026-12-21) | No wire change (`MindSystem.Feelings.cs`, tuning `individuality.feelings`): anger, fear and pride per bot, scaled by temperament, that move how it attacks and defends one step while strong; stable tastes in what to do and which objective to play; its own pace and line on far, quiet walks to an objective; short spells on its own business; campers find a spot by their objective. Block 15 `feelings`, block 16 `feeling` and `own_business`. Unit-tested and sandbox-run; not played. |
| Match goals, plans, fighting styles, characters (2026-12-21) | No wire change (`ShooterModule.Plans.cs`, `ShooterModule.FightStyles.cs`, `Character.cs`, tuning `individuality.plans`): six more `MatchAgenda` values, a plan for the next minute or two chosen because of it (take, patrol, hunt one player, raid, prowl, fix, wreck, stick with a mate, hold a spot, wander), eight ways of using the feet in a fight, ten more traits per bot, and defenders who walk round a quiet objective. Block 1 `character`, block 15 `plan`, `plan_note` and `fight`, block 16 `plan` and `plan_end`. Unit-tested and sandbox-run; not played. |
| Own ways, the first line (2026-12-22) | No wire change (`NavigationSystem.Routes.cs`, tuning `individuality.routes`): each player searches its own way over a far walk by taste, crowd and danger, bent and wide round corners; attackers fight round the valuable structures before their objective first; block 15 `path` shows the own way. Unit-tested and sandbox-run; not played. |
| Route storms, repair trips, objective switches, vehicle routes (2026-12-21) | No wire change. `RouteTo` backs off per bot and leg after a failed search (1 s doubling to 30 s; three in a row from one spot: no searches until it moves 6 m), objective walks with no walk on the objective's field skip the search, objective report lines give each side's reachability from its spawn floors (`walked to from spawns`), repair stands lie outside the hull on connected floor and are kept per vehicle, repair sites with no route wait 10/30/90 s in a four-site memory, news about another objective moves a bot only for more urgent business (the 35–70 s recheck drifts 25% + 30% × `Follows`), guns with a stand on another floor are not walked to, vehicle routes are cast at bumper height and searched round solid things and steep legs the walkers' mesh crosses (`GridMap.VehicleRoute`), the hull's ground probe reads each point's own floor and steps over collision seams (`GroundVehicle`), and the worst tick gives its compile time. `BrainStats` lines `routes`, `armour` (repair trips with no way), `objectives` (kept their own), `guns` (floor too far), `driving` (solid things routed round), `stalls` (compiling). |
| Hidden identity, hints, abilities other than leaders' strikes, `CHOICE` kind `team`, `RATE` | Not built. |

### 14.4 First real level and first real body (2026-11-15)

**A real level, offline.** A deathmatch level of the reference game was exported from
the disc's collision data (2.4 million triangles before the play area is
cut out) and built into a package of about 7 MB. The sandbox then ran a
64-player match on it for five simulated minutes: 182 kills, the brain at
about 4.5% of one core, perception about 1.2 ms a tick. Rays against the
real mesh cost roughly four times what grid rays did, as section 14.2
expected, and the total stays small.

Two faults showed up only on real geometry and are fixed:

- Bots got stuck constantly (9,897 recoveries in one match). The map
  builder treated a bot as a point while movement gave it a 0.35 m radius.
  The builder now probes to each side and built maps use a 0.1 m body
  radius. 59 recoveries after.
- With no objective, bots walked to the squad's roam point and stood there
  (43% of bot time spent still). Each bot now picks its own next point on
  arrival. 11% after.

**The first body.** The reference game's clients own their characters and report their own
hits, so the body lives in the game server: a bot is a seat with no
connection whose character the server moves, replicates and damages. It
runs the brain in the same process over loopback TCP, steps the bots at
30 Hz on the map package, traces their shots against the level mesh, and
sends each bot's position, facing, stance and held weapon to the clients
three times in ten ticks, which is the rate real clients send at.

An automated test with a test client covers seating, spawning, movement and
damage both ways. **It has not been played by a person yet.** Not known
until it is: whether the real client accepts characters that have no
client behind them, whether pitch is the right way up, and whether the
held-weapon fields are enough for other players to see a bot firing.

**What that body does not do:** grenades, vehicles, reviving (all three
since done: see the table in 14.3), colliding with other characters, capturing objectives
(deathmatch has none). Bots hear a person's gun only when a shot of
theirs hits something the server is told about. Bot weapons fire ten
rounds a second from a 30-round magazine whatever the gun.

**Any host needs the code optimised from first use.** That game's server
does not have `TieredCompilationQuickJitForLoops=false`, so route search,
flow fields and the ray loops are marked `AggressiveOptimization` and no
longer depend on the host's setting.

### 14.5 Recording and the replay viewer (2026-11-16)

The reference game's bots were played against by a person for the first time on this
date: the client accepted them and they fought. The person could not tell
from inside the match whether they moved like people. That is what the
recording is for.

**What is recorded.** With `BrainOptions.RecordDirectory` set, the brain
writes one `.bbrec` file per match, from its own side of the protocol, so
every body's matches record the same way:

- each frame, every entity the body reported: position, facing, flags,
  health;
- each frame, for every bot: goal, fidelity tier, target, the four stick
  axes and held buttons as sent, the point it is steering at, where it is
  headed, the point it is trying to look at, and each enemy it is tracking
  (noticing, visible or remembered, and where it thinks they are);
- every event batch as it arrived;
- once: the manifest's look and move settings, each bot's persona, the
  objectives, and the map seen from above.

The layout is in `BotBrain.Core/World.Recording.cs`. Every tick is recorded
up to 64 players and every third tick above that
(`BrainOptions.RecordEveryTicks` overrides). A 3-minute match of 32 players
at 30 frames a second came to 4.5 MB and cost 0.05 ms a tick.

**What the viewer shows.** `viewer/index.html` is one file with no
dependencies. It draws the match from above with a timeline of kills, and
for a selected player a trail, the turn rate and speed around the current
moment, and how their turn rates are distributed over the whole match next
to another player's or all the people's. For a bot it adds the destination,
the tracked enemies, the stick positions, the turn rate the stick asked for
against the turn rate that happened, and the goal over time.

It can also follow a player (F, or a click on their row; Esc lets go), and
lists the match's moments: runs of kills, objectives changing hands, revenge
and grudges, moods, callouts, and what looks wrong (stuck, standing idle).
`[` and `]` step through them, H opens the list, and each has a tick on the
timeline. For a bot a card tells what it is after and how it feels. `/` finds
a player by name. The 3D page (`viewer/3d.html`) follows too; there
`{` and `}` step from shot to shot. All of it is worked out in the page from
what a recording has always held: no recording needs making again.

**What it cannot show.** Names are shown where the body sent PLAYERS;
otherwise people are "Player" and a number. A person's sticks are unknown; only what their
character did is. A body that reports people at a lower rate than its tick
(the reference game's clients send ten updates a second) gives stepped curves for them;
the chart's "measured over" setting smooths that.

**First thing it showed.** In the sandbox, a bot acquiring a target goes
from no turn to the body's top turn rate and stays pinned there until it
arrives. Nothing has been changed in response yet.

### 14.5.1 Watching a match live (2026-12-10)

A recording answers "what happened" after the match. To ask "why are six
bots standing beside that bunker" while it happens, the brain can serve
the viewer itself and stream each match into it.

**Turning it on.** `BrainOptions.InspectPort` (`--inspect [PORT]` on
`BotBrain.Host` and `BotBrain.Sandbox`, default port 24801). The brain logs the
address; open it in a browser. It listens on loopback unless
`InspectAddress` (`--inspect-bind any`) says otherwise: the stream shows
every player's position, so only open it to a network you trust. It needs
no file recording: with or without `RecordDirectory`, the same blocks go
to both, so a recording replayed later shows the same thoughts.

**What it serves** (`BotBrain.Core/LiveInspector.cs`, plain HTTP and one
WebSocket, nothing to install):

| Path | What |
|---|---|
| `/` | `viewer/index.html`, built into `BotBrain.Core.dll` (a viewer change needs a rebuild to show here) |
| `/worlds` | JSON: `{inspector: 1, window_s, worlds: [{id, title, build, map, started_utc, viewers}]}` |
| `/live?world=N` | WebSocket. The match in the `.bbrec` format, uncompressed: the recording's start (magic, version, header, map from above, floors), then whole blocks as the brain writes them. No `world` means the newest match. The socket closes with "match ended" when the body goes away. |

A viewer that joins late first gets the recording's start, every block
that describes the match (agents, objectives, players, contacts, hunts,
camps, roles, moods, edges, gear, orders), every objective event, and the
last `InspectWindowSeconds` (120) of frames, events and thoughts, so it can
rewind that far. The brain's tick never waits on a viewer: blocks are
copied into each viewer's queue, and a viewer more than 32 MB behind is
dropped ("too far behind").

**Block 15, thought** (written twice a second into the recording file and
to live viewers; skipped only when there is neither): for each living bot, its goal; `why`, the
rule that settled its last decision ("enemy in sight", "pinned, staying in
cover", "weighed its options"...) and `decided_s` ago; `scores`, each
option's score when it weighed them; `tracks`, what it believes about each
player it tracks (state, awareness while noticing, seconds since seen);
`path`, the rest of its planned route as points, with `via` path, flow or
none (a flow field has no points to draw); its stuck count, suppression
(on the scale the block carries: `suppression_max`, pinned at
`suppression_pinned`),
mood, role and objective, hunt, which part of the brain is steering its
eyes and its feet (`gaze`, `move`), ammo and seat. Since 2026-12-11 (the
individuality layers, 14.10): `session`, how it feels tonight
(`SessionCondition`: `Steady`, `LockedIn`, `Tired`, `AlreadyTilted`,
`Distracted`, `Chilling`); `agenda`, what it wants this match
(`MatchAgenda`: `PlayToWin`, `ChallengeGrinder`, `LostNewbie`,
`GrudgeHunter`, `BacklineDuelist`, `VehicleDevotee`, `StatProtector`,
`JustVibing`, and since 2026-12-21 `TopScorer`, `Strategist`, `Raider`,
`Watchdog`, `Fixer`, `Sidekick`); since 2026-12-24 `motivation`
(`MatchMotivation`), what it is there for where `agenda` names a job; `plan` and `plan_note`, what it is set on
for the next minute or two (`PlanKind`), and `fight` while it fights
(`FightStyle`); `hand` (`AimHandStyle`); since 2026-12-21 `feelings`
(`anger`, `fear` and `pride`, 0 to 1, and since 2026-12-24 `restless`;
`shift`, -1 back, 1 forward; and `manner`, how it attacks now); since
2026-12-24 `part`, its part among its friends at a fight (`PartyRole`:
`Point`, `Flanker`, `Overwatch`, `Support`); and, only while one runs,
`session_note` ("distracted pause", "checking the scoreboard": standing
still on purpose, not stuck) and `agenda_note` ("grudge: hunting its
killer", "late-match collapse: desperate push" / "pulling back to save its
ratio" / "reckless chaos"). All absent when the layers are off
(`individuality.enabled` false in the tuning). The viewer's Thinking panel
shows Tonight, Agenda and Hands next to Mood, the notes in amber, and the
map rings a bot in a distracted pause with an amber dashed circle and "…".

**Block 16, individual** (since 2026-12-11; readers that do not know it
skip it): JSON `tick, slot, what, value, note` for each individuality
event — `seated` (value the session; note the night's length, the agenda,
the hands, the map familiarity), `pause` / `pause_end`, `startle` (value the
teammate's entity), `panic`, `grudge` / `grudge_end`, `collapse` (value the
response), `plan` / `plan_end` (value the `PlanKind`; note what, or why it
ended), `left` (value the reason: `logged_off_tired`, `rage_quit`). The
agent block (1) also carries `session`, `session_matches`, `agenda`,
`grind`, `hand`, `familiarity`, `cadence` and `clan_stack` as seated, and since
2026-12-24 `motivation`, `role` (the job, absent for none) and, in `persona`,
`Profile`: the twelve traits and the way of thinking. All three are absent with
`individuality.unified_profile` off.

**Block 19, flow** (since 2026-12-15; written every `FlowTuning.RecordIntervalS = 5 s` when any team flow cell has heat >= `0.05` and streamed to live viewers via `LiveInspector`): JSON `{tick, cell_m, teams: [{team, cells: [[x, y, heat], ...]}]}` (top 80 hottest cells per team). Drawn by `#tFlow` in `viewer/index.html` and summarized by `ShooterModule.Flow.cs` / `BrainStats`.

**What the viewer does with it.** Served by an inspector (or opened with
`?inspect=host:port`) it shows a match picker and connects to the newest
match. It keeps the window itself and re-reads it a few times a second
with the same reader it uses for files, so every overlay, chart and table
works live; the table's numbers cover the window. It plays a second behind
the newest frame; pausing or scrubbing leaves the live edge, `● Live` (or
`l`) goes back. A selected bot gets a "Thinking (live)" panel and its
planned route on the map; a recording file opened later shows the same
"Thinking" panel and route. When a match ends the viewer waits for the next
one and opens it.

**Cost.** Without a viewer: the recording work (as with a file; 32 players
measured about 0.05 ms a tick) and up to the window's frames in memory, about
13 MB for 32 players at 30 frames a second. With a viewer or a file: the thought
block twice a second (in a file about 15% more: a 3-minute sandbox match
of 32 players went from 5.2 to 6.0 MB). In the browser, re-reading a full two-minute window of 32
players took about 125 ms, so the view refreshes about once a second at
worst.

### 14.6 Roaming toward the fight, and hunting (2026-11-16)

Seen in a recording: bots "constantly sweeping the back where
there is nothing". Measured on the sandbox sample: 10 of 17 roam points sat
on the rim of the play area (the 130 m cut around the spawn line, not the
level's real edge), 65% of roam trips went there, bots roamed 91% of the
time and had no enemy within 60 m 83% of the time.

Real players instead go back for whoever killed them,
head for gunfire, or flank.

Changed: the map tool places roam points only on the ways between the two
sides; the brain weights its choice by route, front line and the team's
recent contacts; and bots hunt (revenge, gunfire, some round the side).
Details and numbers to tune are in CHANGING-BEHAVIOUR.md 2.1 to 2.4 and 2.8.
Following a route search was also fixed: a bot that cut a corner kept
steering at a waypoint behind it and stuck there (179 stuck recoveries in
hunts before the fix, 5 after).

Sandbox, the deathmatch level, 31 bots, 180 s, seed 1:

| | Before | After |
|---|---|---|
| Kills | 50 | 138 |
| Time more than 80 m off the spawn line | 27% | 0.1% |
| Time with no enemy within 60 m | 83% | 47% |
| Fighting / roaming / hunting | 5% / 91% / 0 | 14% / 32% / 47% |
| Standing still | 9% | 3% |
| Stuck recoveries | 28 | 18 |
| Brain, mean / p99 per tick | 0.40 / 3.1 ms | 1.2 / 10 ms |

The extra cost is perception: bots now meet, so more of them have enemies
in view to cast rays at. A one-off perception spike of 60 to 76 ms showed
up at a different tick on each run of the same match (and not on every
run), so it is the machine (collection or compilation), not the logic, but
it is worth watching at 256 players.

Recording: block 5 holds each team's contacts when they change (at most
once a second) and block 6 each hunt as it starts. Version stays 1: readers
skip blocks they do not know. The viewer draws contacts as fading crosses
in the knowing team's colour (with "Map points"), names the hunt in the
bot's panel ("going back for its killer, round the side") and draws the
flank route.

**Not known until played:** whether it looks like people. Hunting is 47% of
bot time in the sandbox, which may be too much once real people are in the
match.

**First real match (a person against bots, 11 min, 4 a side, 2026-11-16).** Bots
kept off the back: after the first 15 s of a life, 0 to 9% of their time
in the rear fifth of their own side. 35 hunts, 28 of them ending in a
fight. Hunting was 27% of bot time (roaming 55%). What still gave them
away, against the person in the same match: bots stood still 0 to 4% of the
time where the person did 20%, sprinted 70 to 81% against 40%, paused 3 to
9 times in 11 minutes against 95, and turned up to about 210°/s against
141. Not changed yet.

### 14.7 Human eyesight and campers (2026-11-16)

From play: bots "got too good of vision", seeing too far and too wide; and
some bots should camp at points with good sight lines.

**Eyesight, measured in that match:** half of the bots' first sightings
were beyond 55 m, a quarter beyond 89 m, one in ten beyond 110 m, and a
quarter more than 34° off the centre of view. Changed: the field of view
narrowed (CHANGING-BEHAVIOUR.md 2.1), and noticing takes longer with
distance, angle off centre and stillness, and much less for someone firing
(2.2). Sandbox (the same level and seed): 90th percentile of first sightings 100 m
→ 58 m, beyond 90 m 15% → 1%.

**Blocked by objects?** Yes, by everything the level's collision mesh
holds: walls, buildings, rocks, tree trunks. Optional soft-concealment
volumes (bushes, tall grass, foliage, canopies) are now supported in
`.bbmap` version `5` (`ConcealmentMap`, section 9.3) and evaluated in
`PerceptionSystem.Looking.cs`. A game that keeps its foliage only in its visible geometry
needs it exported into `--concealment` JSON first.

**Campers:** the map tool finds vantage points; campers walk to one, face
its best sight line and wait (CHANGING-BEHAVIOUR.md 2.3 and 2.8). The
three deathmatch packages were rebuilt with 12 each. Sandbox: 13 camps
in 3 minutes, camping 12% of bot time, the longest holds over two minutes.

Sandbox, the deathmatch level, 31 bots, 180 s, seed 1, against 14.6's "after": kills 138 →
129, accuracy 34% → 38% (fights are closer), standing still 3% → 10%,
stuck recoveries 18 → 10, brain 1.2 → 1.0 ms a tick.

**A one-off slow tick** of 60 to 95 ms, about 14 s into a fresh process,
is .NET re-optimising code (it goes away with tiered compilation off or
with re-optimisation brought forward), not the bots. Once a process.

Recording: block 7 holds each camp as it starts (spot and watch
direction). The viewer draws vantage points as blue triangles with "Map
points", says "camping" and draws the watch direction.

### 14.8 Objective roles, and Sabotage (2026-11-17)

Objective play was added so Sabotage could be tested, with this
shape: a few bots who only play for kills; the rest split into defenders
and attackers, never exactly half and half (the bigger part 51 to 57%);
defenders go to their side's objectives; an objective lost, a player
either goes to defend the other one or goes for the nearest objective;
attackers the same, the other way round. It draws on
research into how people really play. Code: `ShooterModule.Objectives.cs`.

**Roles.** Per team, from a plan drawn once per match: seekers 6 to 14%
[guess: "a small number"; no study measures it], and of the
rest the team's natural side (defending, for the team that starts with
more objectives) gets 51 to 57%. Roles are given one bot at a time
against whole-number targets, so the natural side always has the
majority, and a bot that joins later takes whatever the team is short of.
A side whose natural role is attack keeps no defender seats while it owns
nothing it can lose (owner, 2026-12-21: no rear guard once there is nothing
in the back to hold); they come back, in proportion to what it holds at risk against what it
can still take, when it holds an objective the other side can still work,
and go again when that locks
(`RebalanceStakes`, CHANGING-BEHAVIOUR.md).
Once the objectives a chain end requires are all locked (Sabotage: A and
B, when C opens), the seekers join in for the rest of the match (a design
rule, 2026-11-22). Before that only a couple of defenders fall
back to the chain end, as the last requirement's claim runs down.

**Which objective.** What each objective is to a team (its *stance*):
take (the other side's, settled, workable), stop (the other side's claim
running down), guard (our claim running down), hold (ours, and the other
side can work it now), calm (ours, nobody can work it yet), locked.
Defenders want stop, guard, hold, and a little calm; attackers want stop,
guard, take. With nothing of its own kind anywhere (the attacking team's
defenders at the start), a bot does the other kind's. Choosing is
weighted: urgent ones first, spread over teammates, nearer likelier, the
current one four times as likely to be kept. Bots think again 0.4 to 2.5
s after an objective changes [guess], and every 35 to 70 s anyway. When
its objective stops being its business, persona `Rotate` (0.3 to 0.7)
decides: the team's other objective of its kind, or the nearest it has
any business at (for a defender that is usually the one just lost: it
goes to retake it).

**Doing it.** Work it: walk to the spot, hold `interact`, eyes mostly on
the work with a glance round now and then. One worker per objective;
teammates stand guard 3 to 10 m out. Defending: a post 6 to 22 m out
(further for the more aggressive), facing where the team last met the
enemy near there, else toward the enemy's spawns, moved every 6 to 18 s.
Campers camp near their objective; attackers camp at 40% of their usual
chance. A hunt leading more than 60 m from the bot's objective pulls at a
third of its strength. Holding `interact` 12 s with no change means the
game refused (the reference game locks the first two once C opens): the team leaves that
objective until it next changes, four minutes at most.

**Where a bot stands.** The nearest walkable cell within 12 m whose ground
is within 2.5 m of the objective's own height. If that is outside the
reach the body gave, the objective is "not workable": bots fight round it
and never work it. The brain logs this per objective when the match
starts.

**What the research says** (sources checked 2026-11-17):

- The BotPrize Turing tests in Unreal Tournament. The 2011 judges called
  bot-like: firing too soon after first sight, staying locked on while
  dodging, knowing the level (where to go), aim too good. They called
  human-like: spending time observing, running past an enemy without
  shooting, poor tracking, stopping to shoot. Judges expect opponents of
  similar skill. ([UT^2 slides, Schrum, Karpov, Miikkulainen](https://nn.cs.utexas.edu/downloads/slides/schrum.cec2011ws.pdf);
  [2012 result: 52% judged human, people 40%](https://news.utexas.edu/?p=128581))
- DeepMind's Capture the Flag agents (Quake III) learned home-base
  defence, following teammates and camping the opponent's base. Humans
  took 559 ms from first sight to a tag attempt and hit 48%; the agents
  took 258 ms and hit 80%. ([Jaderberg et al. 2019](https://ar5iv.arxiv.org/html/1807.01281))
- A 2025 study of bots in an attack/defend bomb mode compared them with
  28 people over 48.6 hours. The bots moved faster and more steadily than
  people. On defence the bots covered the map "much more evenly" than
  people, who keep to fewer places. Fights clustered near the bomb site.
  ([arXiv 2501.00078](https://arxiv.org/html/2501.00078v1))
- In Counter-Strike, defenders camp hiding spots near the objective and
  attackers rush it. [unverified: a search summary credited this to a
  256-player LAN study; the paper was not opened.] Movement learned from professional rounds was rated more human than
  hand-written bots ([Durst et al. 2024](https://arxiv.org/abs/2408.13934)).
- A game's own developers on such a mode: the side that makes a focused charge at
  the objective usually wins; long firefights about 100 m out lose even
  with a good kill ratio (a common mistake); smoke 80 to 100 m out to
  regroup; a few attackers round the back of C can break the defenders'
  spawn (their published tips, 2010).
- No study measures how many players ignore objectives. The figures
  found are forum guesses and one unsourced blog figure (87%). The
  seekers' share is a design choice.
- People respawn and come back one at a time ("staggering"); Overwatch 2
  added group respawn to soften it ([esports.gg](https://esports.gg/news/overwatch/overwatch-2-now-live-with-group-respawn)).

What came from that: defenders keep a post near the objective rather than
spreading over the map; nobody plays an objective from 100 m; workers keep
their eyes on the work, which leaves them open as people are; and bots
react to an objective change after a moment, not at once. Not done yet,
and the next things the research points at: running past an enemy to
reach an objective under threat (BotPrize's "human" sign); attackers
grouping before a push and smoke; a few attackers going round the back of
C; bots chasing the best-known routes less, since "knowing where to go"
read as a bot.

**Three real levels.** Two use the usual radius; the second
needed `--radius 180`, as its defenders spawn 130 m off the line between
the sides. The packages were checked against the brain's stand-spot rule:

| Level | A | B | C |
|---|---|---|---|
| first | workable | workable | not: indoors, nearest ground at its height 11.8 m off |
| second | workable | not: on a floor the map lacks | not: the console is 8 m above the ground beside it |
| third | not: upper floor, 6 m above the street outside | not: same | not: 5.7 m from the nearest ground |

So bots can take and retake uplinks on two levels, and nowhere can they
arm or defuse C. A person can arm C; bots then fight round it but cannot
defuse. Fixing it meant interiors and upper floors in the map
("rooms above rooms"): the navigation mesh, added 2026-11-17.

**Sandbox**, 63 bots and the stand-in person, 600 s, seed 1, `--objectives`
from the level's `<level>.objectives.json` (the sandbox plays the uplinks' rules:
hack 3 s, hold 20 s, undo 3 s, retake):

| | first | second |
|---|---|---|
| roles | 5 seekers, 28 defenders, 30 attackers | the same |
| uplinks | A at 23 s, B at 27 s, both settled by 47 s, then locked | A changed hands 16 times; B and C not workable |
| kills, accuracy | 535, 37% | 597, 43% |
| standing still | 27% | 17% |
| stuck recoveries | 143 (128 on objectives) | 92 (78) |
| brain | 3.4 ms a tick (perception 3.2) | 1.7 ms |

On the first the attackers start nearer the uplinks than the defenders
(about 140 m against 175 m, the level's own spawn points), and in the
sandbox nobody spawns forward, so the uplinks fall fast. Deathmatch is
unchanged: the baseline command gives the same numbers to the last digit.

Recording: block 8 holds each bot's role and objective whenever either
changes. The viewer draws each objective in its current owner's colour
(a solid ring and a percentage while a claim runs down), says "playing the
objective", and shows the role and objective in the player panel.

**Changed the same day, after watching a recording** (two
things seen: both sides spawned at once; too many defenders sat at C
before it opened, and too many attackers stayed on A and B when C needed
taking):

- *Spawning.* The game spawns in waves: the defenders' first
  at 20 s, the attackers' at 35 s, then every 20 s, both teams. Its
  server does this for bots and people alike. The sandbox did not: it now
  takes `waves` from the objectives file.
- *Too many at a quiet objective.* Teammates were spread evenly over every
  objective a bot had business at, so C before it opened (weight 0.25)
  drew as many defenders as A or B. Each objective's share of the team is
  now in proportion to its weight. And the end of a chain (an objective
  that requires others) counts double once it can be taken or must be held.
- *Attackers left on A and B.* The game locks A and B for good the moment the
  attackers hold both, and opens C.
  The brain had no way to know, so objectives gained a `locked` flag (above).
  A locked objective is nobody's business, so after the lock both sides'
  role players all go to C. Changing the shares as the
  match goes on falls out of this: a role with nothing of its own to do
  does the other's.

The first level again (600 s, seed 7, waves on): attackers hack both uplinks
at 63 s; the defenders undo B at 77 s and retake A at 112 s; the attackers
undo that; both settle and lock at 130 s. At 60 s, 5 of the defending
team's 30 role players are at C; at 200 s all 27 and 30 are. The second
(900 s): A taken 24 times, 15 undone. Deathmatch baseline
unchanged.

**Forward spawns in the sandbox (2026-11-22).** What locks A and B
also opens four drop zones for the attackers on all three levels. The objectives files now carry them
(`forward_spawns`), and the sandbox drops 75% of attacker respawns there
once C opens, by parachute, as the game's body does since 2026-11-18. The third
level: C armed on seed 3 (it wasn't before), not on seed 1; attackers
still die a median 38–45 m short of C, as without them, because the drop
zones are 170 m out.

**Defence in depth (2026-11-22, sandbox only).** Once
A and B lock, the whole defending team plays C, and every defender's post
was 6–22 m from it: a median 18 of 31 inside 25 m, attackers mown down in
columns 40 m short, C armed on 1 of 4 bench runs. Now the ring round an
objective holds about 8 [guess] close posts; the rest (by a stable
per-player lean, patient ones close, bold ones out) take deep posts beside
the enemy's routes in, 25–70 m along them [guess], facing out, walked to by
a searched path. Nothing in the protocol changed. Open: whether the game's real defenders
held C or its approaches after the lock.

### 14.9 Being shot at: near misses and suppression (2026-11-18)

Bots react to bullets landing near them, as a
person does to the reference game's HUD: a white marker for a miss, yellow for a near
miss, red for a hit, each pointing toward the fire. Code:
`ShooterModule.Suppression.cs`. No wire change: the brain already gets the shot
event (who, from where) and every player's aim.

**Research.** Millikan, Wong and Grieger, "Suppression of Dismounted
Soldiers: Towards Improving Dynamic Threat Assessment in Closed Loop
Combat Simulations", MODSIM 2013 (DSTO), describe the Close Action
Environment (CAEn) wargame's suppression model, which this follows. Each
enemy shot landing near adds 4 to a level that tops out at 10 and drains
2 a second. Over a threshold, the chance of being pinned is the level's
share of the top. A pinned soldier drops flat, or moves to the nearest
spot out of the enemy's line of sight, and recovers at a tenth of the
top. Their tests found the move to cover gave a more realistic ebb and
flow of the fight. US Army field trials (DTIC AD0519874) found
suppression falls off linearly as the miss gets wider, and rises with
the volume of fire and the crack of passing rounds. No study was found
that measures how fast game players turn to a damage marker.

**What bots do.**
- A bullet that passes a bot within 1.5 m is a near miss (yellow); within
  4 m, a miss (white) [guess]. It
  counts only if no wall stopped it first and it did not hit that bot.
  If the bot can't already see the shooter, it turns toward the fire
  after its reaction time. Further markers during the turn change where
  it looks but don't restart it. It also gets an alert there, which can
  send it to look for the shooter.
- Each shot raises suppression: 4 for a miss at 0 m, falling to none at
  5 m, times 1.5 − the persona's new `Nerve` (0.05 to 0.95, bolder
  players more [guess]). Pinned, a bot runs to cover (goal `Cover`). The
  soldiers' numbers kept bots in cover 12% of a Sabotage match. Game
  players respawn and fight back more, so fewer go [guess]: 26 to 68%
  against a shooter they can't see; against one they can, mostly only
  when hurt. While fighting, each near miss shakes its aim a little.
- Since 2026-11-18 a bot fights from cover. It remembers who
  pinned it (the shooter's id now comes through `AddSuppression`). It
  runs a long way to cover facing the run, and a step or two facing the
  fire. Once settled it makes 2 to 4 peeks: a step back out to where it
  was pinned, where a shooter it sees is fought with the normal aim and
  trigger while cover is kept, then a duck back. It leaves when the
  peeks are spent or the shooter has been quiet for 3 s. Since 2026-11-18
  a spot the fire still reaches 1.5 s after the bot got down is fought
  from at once rather than hidden in for the full 6 s. The pinning
  numbers above are unchanged.
- Since 2026-11-18, two bots never pick the same cover spot:
  a spot within 1.2 m of one a living teammate holds or is running to is
  skipped. With every spot held, it has none and fights on
  (`Stats.CoverNone`, as before).
- A bot working an objective (holding interact) ignores near misses; a
  hit still interrupts it, as before. Without that rule, claims on the
  open test field fell from 10 to 8 over 8 seeds; with it there were 13.

**Measured** (the deathmatch level, 31 bots and 1 sitting human, 180 s,
seeds 1-3; before → after):
- Kills: 125/111/124 → 118/115/107.
- Hit rate: 43.6/40.6/39.6% → 43.6/43.3/40.4%.
- Standing still: 12/15/12% → 11/14/16%.
- About 550-600 near misses and 180-285 misses a match; 73-107 moves to
  cover; 2-5% of the time in cover.
- A sabotage level (63 bots, 600 s): 10% of the time in cover, uplinks
  taken as before.
- Unchanged: kills on seed 1 are within 6%, and the brain tests pass.
  The open-field Sabotage test's floor for time on objectives went from
  a tenth to a twelfth: objective time 11% → 9%, fighting 83% → 87%.

**Found on the way.** Guards work out which ways the enemy comes from
with route searches. Those ran mid-match, the first time anyone guarded
an objective: a 120-420 ms stall on the sabotage level. They now run when the
objectives arrive, which makes setup about 0.6 s longer. The worst tick
there fell to 93 ms.

**Limit in the reference game.** People's clients do their own hit detection and tell
the server only when a shot hits someone. The server
never hears a person's misses, so bots get the white and yellow markers
only from bots' fire. From people they get only red, plus near misses
on anyone standing next to the one hit. Open [research]: whether the
client also reports bullets that strike walls or ground.
The message carries the shooter's position and the impact point, and
the server already reads a non-character target, but every sample so
far is a hit on a character.

### 14.10 Human individuality: four layers (2026-12-11)

No wire change (`Manifest.ProtocolVersion` stays 0); every number is a
[guess] in the tuning's `individuality` section (`TuningProfile.cs`), and
`individuality.enabled: false` turns every layer off. New draws use a keyed
hash (`World.IndivFloat`), never `PersonaRng`/`SimRng`.

1. **Who they are** (layer 1). `Persona.AimHandOf` draws an `AimHandStyle`
   (shares 55/15/18/12%): `MeasuredTracker` is the motor as before;
   `LeftStickAimer` lets the right stick go soft within 0.06 rad of the
   target (gain 0.6) and strafes toward it, dragging the crosshair;
   `HighSensOverflicker` latches an aim point 12% past a big flick (over
   0.35 rad) and whips to it 25% faster, then comes back — capped at the
   game's top turn rate; `PanicSprayer` holds the trigger 1–2 s when an enemy
   it has just seen is under 8 m, with a 1.6× looser aim. Map familiarity
   (0..1, from skill and the matches the game says the soldier has played on
   this map, LOADOUT_STATE `map_matches`, or a keyed draw until it says): under 0.3 keeps to the main ways (side ways ×0.5),
   slows round blind corners, leans toward teammates ahead and takes a beat at
   an objective; over 0.7 takes the side way more (×1.3) and camps more.
2. **How they feel tonight** (layer 2). `SessionDirector` on `BrainServer`
   keeps each account's night across matches (45 min idle timeout), drawn by
   persona (casual and wildcard chill and get distracted more, low composure
   arrives tilted, high skill locks in) and by how long the night has run.
   After each match a night may drift; past four matches tiredness creeps in.
   Tired: +80–160 ms to notice, a 1.2× looser aim, chases and hunts less, may
   log off at a death. Locked in: notices 10% sooner, tighter aim, more
   objective. Already tilted: tilts after one quick death, rage quits sooner.
   Distracted: a 4–12 s still stand, eyes down, shortly after a spawn or at a
   stop on a quiet way, never in a fight, under fire or lately hit; ended at
   once by danger; never counted as stuck. Chilling: stops more, less
   objective. Anyone may take a 2–3 s scoreboard look at a quiet stop.
3. **What they want this match** (layer 3). One `MatchAgenda` per bot from
   persona, session and what its team already has: weights on the options
   Decide weighs (grudge hunters hunt ×1.9 while a grudge runs, lost newbies
   hunt and camp less, backline duelists camp ×1.8 and close in less, stat
   protectors break off a fight when hurt under 40%, vibing players ignore
   orders more). A grudge hunter killed by someone it did not see goes back
   for them for 3–5 lives. The scoreboard collapse: after 8 minutes, a side
   trailing by 35% (whole-match kills, the body's team scores, or objective
   ownership, whichever is worst) splits — play-to-win veterans and the
   locked-in push desperately, ratio protectors pull back, the wild and the
   chilling go to chaos, and a tilted player may quit. Leaders have a
   cadence (hyperactive ×0.6 between orders, distracted ×1.8).
4. **Split-second tells** (layer 4). A teammate who was out of sight or out
   of view half a second ago and now comes within 6 m, closing fast, in
   view: a 150–240 ms aim snap to them, by composure and tonight. Never a
   shot: no manifest field says a game blocks friendly fire, so warning
   shots are not built. A look at an ally's death or a blast within 40 m;
   an aim-button tap on a quiet leg (with the `aim` action); shakier throws
   for the low-composure or tired; 3–6 player clan stacks (a tagged party,
   35%, one a team) rescue each other harder; a bot whose human teammate is
   a good friend from past matches may tag along with them.

Sandbox (`--agents 31 --humans 1 --seconds 180`, the deathmatch level), layers off → on
(off reproduces the old baseline exactly): seed 1 kills 83 → 80, hit rate
34.0% → 34.5%, standing still 14% → 17%, stuck recoveries 41 → 28, path
failures 38 → 34, brain time per tick unchanged. Over seeds 1–3: kills
230 → 220, enemies noticed −16% (tired and distracted players notice later),
stuck recoveries 100 → 97, path failures 88 → 112 (seed 2 alone 27 → 55: to
watch). Party mates share a night and lean to one agenda (65% [guess]), so a
party stays a party. Tests:
`IndividualityTests.cs`, and the live inspector test checks block 15's
`session` and `agenda` live and in the file.
