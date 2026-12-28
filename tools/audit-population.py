#!/usr/bin/env python3
"""Audit a crowd of bots across recordings: uncanny tells, clones, missing niches.

    audit-population.py <file_or_dir ...>
        [--baselines baselines/human-bands-2010.json]
        [--out audit-report.md] [--json audit-summary.json]
        [--compare prev-audit.json] [--min-life 20] [--step 0.5]
        [--base http://127.0.0.1:8777] [--ci-exit]

A triage tool: it finds uncanny outliers, mode collapse and regressions
fast, before and after a change. It is not proof of feel; live matches
with people stay the judge of that.

**The anti-cloning boundary.** Bots are never
tuned to imitate one person. This tool compares the bot *population's*
distributions and per-archetype spreads with broad, anonymized human
*bands* (`--baselines`), and never emits per-player imitation weights.
People in a recording are shown only as one anonymized cohort: with fewer
than 3 distinct people the column is labelled informational and is never
graded, and no person ever gets a row of their own.

What it reads (protocol data only, no game named anywhere): the
`.bbrec` blocks documented in BotBrain.Core/World.Recording.cs. Frames
(positions, facing, health, flags), events (damage, shot, explosion,
objective, revive), agent blocks (persona labels: archetype, cast,
manner, skill, lone_wolf), gear uses (item effects from the header's
items), thought blocks (15: the stuck count). Unknown block kinds are
skipped by length; a truncated file (a match still being written) is
read up to where it ends. The file is streamed block by block, so a
5 GB live recording never sits in memory; `--step` is the sampling of the
frames for everything but hit reactions, which are timed on every frame.

Definitions (every threshold not from a band file is marked [guess]):
- A player is alive while up with health > 0 (or flagged alive) and not downed. A down or a death is
  a "death" for K/D (the scoreboards' convention [guess]); the kill goes to
  the last player who damaged the victim in the 6 s before. A life ends
  when the player is dead (health 0, neither downed nor alive) or its
  entity changes; a revive keeps the life.
- Firing: the Firing flag on a sample, or a Shot event.
- First shot: an enemy comes within 30 m after 5 s or more further away,
  and the player has not fired in the 3 s before (a fresh contact, not a
  fight already running); seconds until the player fires, or no shot
  within 10 s.
- Hit reaction: damage taken while facing more than 30 degrees away from
  the attacker; seconds until facing within 30 degrees, timed on every
  frame, or no turn within 3 s (left out). A player already turning that way
  when hit is no reaction to it and is counted apart (`turning_already`):
  one 2 degrees short of the 30 "reacted" in 0.03 s.
- Standoff: a living enemy within 10 m, a clear line between the two, and
  neither fired for 1.5 s. No walls are in a recording, so sight stands in: a
  bot counts while it has that enemy Visible. A person's sight is not recorded,
  but a line is clear both ways: they count while that enemy, a bot, has *them*
  Visible. Samples with no such proof (a wall between, or nobody looking) are
  counted apart and never graded: distance alone once gave one person 79%.
- Decisions (a diagnostic, never graded): in the same situation - coming within
  40 m of an objective it attacks with no enemy in view, an enemy coming into
  view 15-35 m off after 5 s without one, health falling under 40% - what did
  each bot go on to do (the goal it held most over the next seconds; in a fight,
  its fight style)? Two choices by the same bot agree more often than two by
  different bots if bots differ; the same for two bots of one archetype against
  two of different ones. "lift" is that difference over what is left to gain:
  0 = the label tells nothing, 1 = it tells everything; "noise" is its spread
  when the labels are shuffled.
- What a game cannot do is N/A, not FAIL: ADS, crouch, prone and sprint
  shares only from recordings whose manifest actions include `aim`,
  `crouch`, `prone`, `sprint`; the support-medic niche only where some item
  has a heal/repair/revive effect or a Revive event happened. Life lengths are
  graded only from recordings 10+ minutes long; from shorter ones they are
  shown but not graded, with the lives the end cut off counted as "at least
  this long" (Kaplan-Meier), or the long lives would be missing; K/D spread from bots seated 5+ minutes, the low-kill share from
  bots seated 10+ minutes.
- Accuracy: Damage events dealt by bullets / Shot events fired (one Damage per
  hit [guess]), for shooters with Shot events. Damage just after an explosion of
  the same player, close to it, is the blast's, and damage by one who has not
  fired for 2 s is something else's (a mine, a fire): both are counted apart
  (`splash_hits`, `other_hits`), as one grenade into a crowd once made an
  ordinary rifleman hit with 85% of his shots.
- Rusher (a niche), on a map with objectives: of the time within 60 m of the
  objective it attacks, the median distance under the band file's 15 m.
- Engagement distance: while firing, the distance to the bot's target when
  the agent record names a living one, else to the nearest living enemy
  within 45 degrees of its facing.
- Circling: over 3 s, less than 2.5 m gained, though turned 250 degrees one
  way round or walked 5 m; on foot, nobody in sight, not firing, not camping
  or holding. "Round" is
  a loop whose view or path went right round, the rest is to and fro.
- Stranded: 30 s and more within 3 m of one spot, on foot, neither firing nor
  holding interact nor looking about, with a goal that is not to stand there.
- Objectives: an objective is in play when not locked and every objective
  it requires is held by the team attacking it;
  a team attacks the objectives it does not own.
- Behaviour features (clones, separation, fingerprint): see FEATURES.
  Clone and separation distances use the band file's fixed human-scale
  units per feature, never the population's own spread.

Writes Markdown (stdout or --out) and a schema-versioned JSON (--json).
`--compare prev.json` adds a before/after table (also printed to stdout).
`--ci-exit` exits 1 when the verdict is FAIL, else 0.

Standard library only; imports bbrec-dump.py (beside this script) for
the frame layout. The default band file is baselines/human-bands-2010.json
beside this script.
"""
import argparse
import datetime
import gzip
import importlib.util
import json
import math
import os
import random
import statistics as st
import struct
import sys
import time
import zlib
from collections import Counter, defaultdict, deque

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import bbrec_layout
REPO = os.path.dirname(HERE)            # the BotBrain checkout
SERVED = os.path.dirname(REPO)          # the folder --base serves (it holds the checkout)
DEFAULT_BASELINES = os.path.join(HERE, "baselines", "human-bands-2010.json")
_spec = importlib.util.spec_from_file_location("bbrec_dump", os.path.join(HERE, "bbrec-dump.py"))
bd = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(bd)

SCHEMA = "botbrain-audit/1"          # new keys are added to it; none is renamed or removed
MAGIC, AGENT_FIXED, TRACK = bd.MAGIC, bd.AGENT_FIXED, bd.TRACK
ENT = struct.Struct("<IBBHfffffB")          # one 29-byte entity record of a frame
assert ENT.size == 29
AGENT_HEAD = struct.Struct("<HIBBI")
PLAYER, VEHICLE, DEPLOYABLE = 0, 2, 5
F_ALIVE, F_HUMAN, F_DOWNED, F_CROUCH, F_PRONE, F_AIM, F_FIRE, F_SPRINT = 1, 2, 4, 8, 16, 32, 64, 128
F_SEATED = 512
F_CARRIED = 512 | 1024 | 2048 | 4096        # in a seat, on a ladder, swimming, under a canopy: not on its own feet
EV_DAMAGE, EV_DEATH, EV_SHOT, EV_EXPLOSION, EV_OBJECTIVE, EV_REVIVE = 1, 2, 3, 4, 5, 9

# BotBrain persona enums (Persona.cs), game-agnostic.
PLAY_ARCHETYPES = ["Rusher", "Duelist", "Camper", "Flanker", "Medic", "Breacher", "Gearhead", "Menace",
                   "Casual", "Wildcard"]
CASTS = ["Regular", "Holder", "Rusher", "StatPadder"]

KILL_WINDOW_S = 6.0        # last damage this long before a down is the kill
CONTACT_M = 30.0           # first shot: "an enemy comes within" [guess]
CONTACT_GAP_S = 5.0
CONTACT_FRESH_S = 3.0      # a contact counts only if the player has not fired this long before [guess]
FIRST_SHOT_WITHIN_S = 10.0
REACT_DEG = 30.0           # facing within this of the attacker = reacted [guess]
REACT_WITHIN_S = 3.0
TURNING_DEG_S = 20.0       # already turning toward the attacker this fast when hit = no reaction to time [guess]
TURNING_OVER = 4           # ... measured over this many frames before the hit
SPLASH_S, SPLASH_M = 0.3, 15.0  # damage this soon after, and this near, an explosion of the same player is the blast's [guess]
BULLET_S = 2.0             # damage by a player who has not fired for this long is no bullet's (a mine, a fire, a fall) [guess: a slow shot's flight]
STANDOFF_M, STANDOFF_QUIET_S = 10.0, 1.5
BLIND_M = 5.0
CLOUD_R = 8.0              # a Deployable cloud, 8 m across [guess]
RUSHER_NEAR_S = 20.0       # a rusher on an objective map: at least this long within NEAR_M of one it attacks [guess]
NEAR_M = 60.0              # closing speed is measured to an enemy within this [guess]
ENGAGE_CONE_DEG = 45.0
ATTACK_REACH_M = 150.0     # an attacker within this of an objective it attacks counts
AT_OBJ_M = 10.0
FIGHT_RECENT_S = 3.0
OBJ_WORK_SLACK_M = 1.0
BURST_OBJ_M, BURST_IN_M, BURST_WAIT_S = 10.0, 5.0, 20.0
STILL_MS = 0.3
CIRCLE_S, CIRCLE_NET_M = 3.0, 2.5           # going nowhere: this long, and no further off at the end of it ...
CIRCLE_TURN_DEG, CIRCLE_WALK_M = 250.0, 5.0 # ... having turned this far one way round, or walked this much
CIRCLE_STEP_M = 0.3                         # a step shorter than this has no direction to turn [guess]
STRANDED_S, STRANDED_M = 30.0, 3.0          # stranded: this long within this of one spot, neither firing nor working ...
STRANDED_TURN_DEG_S = 8.0                   # ... nor looking about: a guard turns 15-45 deg/s [measured, two live matches 2026-12-26]
STANDING_GOALS = {"Camp", "Hold", "Cover", "Engage", "Repair", "Gun", "Ride", "Drive"}   # standing (or working) is the point of these
CREW_S, CREW_M, ABOARD_M = 60.0, 3.0, 8.0   # an idle crew: aboard this long without a shot, the vehicle within this of one spot;
                                            # a frame does not say which vehicle a player sits in: the nearest of its side within so much [guess]
PACE_MIN_MS = 1.0          # "pace" = mean speed over samples at walking speed or faster [guess]
LOOKBACK_SPEED, LOOKBACK_DEG = 1.5, 120.0
SKILL_LOW, SKILL_HIGH = -0.5, 0.5
APPROACH_M = 40.0          # decisions: "comes up to an objective" [guess]
CONTACT_NEAR_M, CONTACT_FAR_M = 15.0, 35.0   # decisions: a contact "at 25 m" [guess]
UNSEEN_S = 5.0             # decisions: no enemy in view this long before makes a contact new [guess]
HURT_SHARE = 0.4           # decisions: health falling under this share of the most it had in this life
DECIDE_S = {"approach": 6.0, "contact": 3.0, "hurt": 3.0}   # what it does over this long after is its choice [guess]
APPROACH_AGAIN_S = 30.0    # decisions: one approach of the same objective in this time [guess]
DECISIONS_MIN = 30         # fewest choices in a situation before a lift is worked out [guess]
SHUFFLES = 100
GRID = 20.0                # spatial hash cell (m) for neighbour searches
MIN_ALIVE_FOR_BOT_S = 60.0 # a bot alive less than this is left out of features and niches [guess]
SEATED_KD_S = 300.0        # K/D spread: bots seated 5+ minutes; Skill rho: alive 5+ min (or half a shorter recording)
SEATED_LOWKILL_S = 600.0   # low-kill share: bots seated 10+ minutes
LIFE_MIN_REC_S = 600.0     # life lengths only from recordings 10+ minutes long: a shorter one cuts off the long lives [guess]
SUPPORT_EFFECTS = {"heal", "repair", "revive"}
FINGERPRINT_MAX_LIVES_PER_BOT = 6   # with more than 64 bots, at most this many lives each (evenly spread)
SUPPORT_MEDIC_ACTIONS = ("revives", "ally_heals", "repairs")

# Behaviour features. LIFE features are measured per life (fingerprint);
# BOT features add two that only exist per player (support, accuracy).
LIFE_FEATURES = ["engage_dist", "speed", "pace", "still", "stop_rate", "sprint", "ads", "crouch", "prone",
                 "obj_dist", "lookback", "closing", "fire"]
BOT_FEATURES = LIFE_FEATURES + ["support", "accuracy"]

LABEL_NICHES = {   # which persona labels claim a niche (for "label present, 0 observed")
    "rusher": ["archetype=Rusher", "cast=Rusher", "manner=rush"],
    "mid_rifle": ["manner=middle"],
    "overwatch_long": ["archetype=Camper", "cast=Holder|StatPadder", "manner=hangback"],
    "support_medic": ["archetype=Medic"],
    "cautious_rookie": ["skill_band=low"],
}
NICHES = list(LABEL_NICHES)
GRADE_ORDER = {"PASS": 0, "WARN": 1, "FAIL": 2}
# Fewest samples behind a metric before it is graded (fewer: N/A, "low n"). A band may set its own
# "min_n". The unit of n is the metric's own (lives, bots, contacts, samples) [guess, all].
DEFAULT_MIN_N = {
    "first_shot_median_s": 10, "hit_reaction_median_s": 10,
    "accuracy_p10": 5, "accuracy_p50": 5, "accuracy_p90": 5,
    "engagement_dist_p10_m": 5, "engagement_dist_p50_m": 5, "engagement_dist_p90_m": 5,
    "ads_combat_share": 20, "crouch_share": 100, "prone_share": 100, "sprint_share": 100,
    "life_length_p10_s": 10, "life_length_p50_s": 10, "life_length_p90_s": 10,
    "kd_p90_div_p10": 5, "kills_best_div_median": 1, "low_kill_bot_share": 8,
    "standoff_10m_share": 20, "blind_5m_no_smoke_share": 20, "stuck_recoveries_per_bot_min": 3,
    "stranded_bot_share": 3, "circling_per_bot_min": 3, "idle_vehicle_seat_share": 60,
    "idle_at_objective_attacker_share": 20, "work_at_objective_attacker_share": 20,
    "unfollowed_objective_burst_share": 3, "unfollowed_thrown_burst_share": 3, "skill_kills_spearman_rho": 8, "support_low_div_mid_ratio": 6,
    "fingerprint_loo_accuracy": 6, "archetype_separation_d": 1, "clone_cluster_max_share": 4,
}
NICHE_MIN_BOTS = 8


# ---------------------------------------------------------------- helpers
def percentile(values, p):
    """Linear-interpolated percentile."""
    v = sorted(x for x in values if x is not None)
    if not v:
        return None
    k = (len(v) - 1) * p
    lo = int(k)
    hi = min(lo + 1, len(v) - 1)
    return v[lo] + (v[hi] - v[lo]) * (k - lo)


def median(values):
    return percentile(values, 0.5)


def _rank(values):
    order = sorted(range(len(values)), key=lambda i: values[i])
    ranks = [0.0] * len(values)
    i = 0
    while i < len(order):
        j = i
        while j + 1 < len(order) and values[order[j + 1]] == values[order[i]]:
            j += 1
        for k in range(i, j + 1):
            ranks[order[k]] = (i + j) / 2.0 + 1.0
        i = j + 1
    return ranks


def spearman(xs, ys):
    if len(xs) < 3 or len(xs) != len(ys):
        return None
    rx, ry = _rank(xs), _rank(ys)
    mx, my = sum(rx) / len(rx), sum(ry) / len(ry)
    num = sum((a - mx) * (b - my) for a, b in zip(rx, ry))
    dx = math.sqrt(sum((a - mx) ** 2 for a in rx))
    dy = math.sqrt(sum((b - my) ** 2 for b in ry))
    return num / (dx * dy) if dx > 0 and dy > 0 else None


def wrap(a):
    """An angle in radians as the shorter way round."""
    return (a + math.pi) % (2 * math.pi) - math.pi


def ang_diff_deg(a, b):
    return abs(math.degrees(bd.ang_diff(a, b)))


def seg_near(ax, ay, bx, by, cx, cy, r):
    dx, dy = bx - ax, by - ay
    L = dx * dx + dy * dy
    u = 0.0 if L < 1e-9 else max(0.0, min(1.0, ((cx - ax) * dx + (cy - ay) * dy) / L))
    return math.hypot(ax + u * dx - cx, ay + u * dy - cy) < r


def grade(v, band):
    if v is None or band is None:
        return "N/A"
    wl, ol, oh, wh = (band.get(k) for k in ("warn_low", "ok_low", "ok_high", "warn_high"))
    if (wl is not None and v < wl) or (wh is not None and v > wh):
        return "FAIL"
    if (ol is not None and v < ol) or (oh is not None and v > oh):
        return "WARN"
    return "PASS"


def margin(v, band):
    """Signed distance inside the ok band, in band widths (negative = outside)."""
    if v is None or band is None or (isinstance(v, float) and math.isinf(v)):
        return None
    wl, ol, oh, wh = (band.get(k) for k in ("warn_low", "ok_low", "ok_high", "warn_high"))
    # a floor of 0 with no warn edge below it (shares, counts) is the ideal, not an edge to keep away from
    if ol is not None and wl is None and ol <= 0 and v >= ol:
        ol = None
    if ol is not None and oh is not None:
        w = (oh - ol) or 1e-9
        return min(v - ol, oh - v) / w
    if ol is not None:
        s = (ol - wl) if wl is not None and ol > wl else (abs(ol) or 1.0)
        return (v - ol) / s
    if oh is not None:
        s = (wh - oh) if wh is not None and wh > oh else (abs(oh) or 1.0)
        return (oh - v) / s
    return None


def worst(grades):
    g = [x for x in grades if x in GRADE_ORDER]
    return max(g, key=GRADE_ORDER.get) if g else "N/A"


def fmt(v, unit=""):
    if v is None:
        return "–"
    if isinstance(v, float) and math.isinf(v):
        return "∞"
    if unit in ("share",):
        return "%.1f%%" % (100 * v)
    if isinstance(v, int):
        return str(v)
    return ("%.2f" % v) if abs(v) < 100 else ("%.0f" % v)


def band_text(b, unit=""):
    if not b:
        return "–"
    f = lambda x: "·" if x is None else fmt(x, unit)
    return "%s / %s–%s / %s" % (f(b.get("warn_low")), f(b.get("ok_low")), f(b.get("ok_high")), f(b.get("warn_high")))


def match_label(info, spec):
    """'field=v1|v2' against a bot's labels (case-insensitive)."""
    field, _, vals = spec.partition("=")
    have = info.get(field)
    if have is None:
        return False
    want = {v.strip().lower() for v in vals.split("|")}
    return str(have).lower() in want


# ----------------------------------------------------------- accumulators
class LifeAcc:
    __slots__ = ("t0", "t1", "done", "alive_s", "n", "sprint", "crouch", "prone", "aim", "fire_n",
                 "ads_fire", "still", "speed_sum", "speed_n", "pace_sum", "pace_n", "stops", "lookbacks", "engage", "objd",
                 "attd", "closing", "top_health", "hurt")

    def __init__(self, t0):
        self.t0 = self.t1 = t0
        self.done = False
        self.alive_s = 0.0
        self.n = self.sprint = self.crouch = self.prone = self.aim = 0
        self.fire_n = self.ads_fire = self.still = self.speed_n = self.stops = self.lookbacks = self.pace_n = 0
        self.speed_sum = self.pace_sum = 0.0
        self.engage, self.objd, self.attd, self.closing = [], [], [], []
        self.top_health, self.hurt = 0, False


class Player:
    def __init__(self, key, rec, is_bot, info):
        self.key, self.rec, self.is_bot, self.info = key, rec, is_bot, info
        self.lives = []
        self.cur = None
        self.seated_s = 0.0
        self.kills = self.deaths = self.hits = self.shots = 0
        self.splash_hits = self.other_hits = 0    # damage by blasts, and by neither a shot nor a blast: no part of accuracy
        self.turning_already = 0                  # hits while already turning toward the attacker: no reaction to time
        self.first_shot, self.no_shot = [], 0      # [(latency, t, x, y)]
        self.reactions, self.no_turn = [], 0       # [(rt, t, x, y)]
        self.near10 = self.standoff = self.near5 = self.blind5 = 0
        self.near10_all = self.quiet10_all = 0     # by distance alone, a wall between or not
        self.standoff_long = 0                     # of the standoffs, those with that enemy in clear view for as long already
        self.clear_since = {}                      # that enemy -> when the clear view of it began
        self.decisions = []                        # [(situation, choice, t)]
        self.unseen_since = None                   # no enemy in view since
        self.att_prev = None                       # (objective id, distance) at the last sample
        self.approached = {}                       # objective id -> t of the last approach
        self.deciding = []                         # [(situation, t0, Counter of what it did since)]
        self.at_obj = Counter()                    # fight / work / watch / idle
        self.obj_work_s = 0.0
        self.revives = self.ally_heals = self.repairs = 0
        self.stuck_rises = 0
        self.first_hit = None                      # (t, x, y)
        self.first_seen = self.last_seen = None
        self.first_fire = None
        self.last_kill = None
        self.thought_seen = False
        # sample-to-sample state
        self.prev = None          # (t, entity, x, y)
        self.still_run = 0.0
        self.moved = False
        self.lookback_on = False
        self.near_prev = None     # (enemy entity, distance)
        self.trail = deque(maxlen=64)               # the last CIRCLE_S on its feet: (t, x, y, yaw, step's heading, busy)
        self.circles = Counter()                   # (goal, "round" or "to and fro") -> loops
        self.first_circle = None                   # (t, x, y)
        self.spot = None                           # standing about: [t0, x, y, turned (rad), last yaw, goals]
        self.stranded = []                         # [(t0, seconds, x, y, goal)]
        self.seat = None                           # aboard a vehicle: [t0, vehicle, x, y, goal, shots, a person aboard too]
        self.movers = set()                        # vehicles that moved at some time in the recording (Analyzer.finish)
        self.seat_s = Counter()                    # vehicle -> time aboard it
        self.idle_seat = []                        # [(t0, seconds, vehicle, x, y, goal)]

    # merged over lives
    def alive_s(self):
        return sum(l.alive_s for l in self.lives)


# ---------------------------------------------------------------- analyser
class Analyzer:
    """Everything is computed online while the recording streams."""

    def __init__(self, rec_index, path, header, step_s):
        self.moments = defaultdict(Counter)        # (moment, habit) -> what it did
        self.rec, self.path, self.header = rec_index, path, header
        self.dt = step_s
        self.goals = header.get("goals") or []
        self.goal_obj = self.goals.index("Objective") if "Objective" in self.goals else None
        actions = header.get("actions") or []
        self.interact_bit = (1 << actions.index("interact")) if "interact" in actions else None
        self.items = {it["id"]: it for it in header.get("items") or [] if isinstance(it, dict) and "id" in it}
        self.agent_json = {}       # slot -> latest agent block
        self.slot_key = {}         # slot -> player key now
        self.meta = {}             # entity -> block 14 json
        self.players = {}          # key -> Player
        self.entity_key = {}       # entity -> key (latest)
        self.vehicles, self.vehicle_home, self.vehicles_moved, self.with_person = [], {}, set(), set()
        self.driven = set()        # entities an agent has driven
        self.objectives = []       # [{id, x, y, z, radius, requires, owner, locked}]
        self.obj_by_id = {}
        self.state = {}            # entity -> (alive, dead, team, x, y, z, flags)
        self.last_fire = {}        # entity -> t
        self.last_shot = {}        # entity -> t of its last Shot event, known before the damage of the same batch
        self.last_blast = {}       # entity -> (t, x, y) of its last explosion, likewise
        self.last_damager = {}     # victim entity -> (attacker entity, t)
        self.pending_contacts = defaultdict(list)   # entity -> [(t, x, y)]
        self.last_near30 = {}      # (e, enemy) -> t
        self.pair_d = {}           # (e, enemy) -> (t, distance) at the last sample, enemies within NEAR_M
        self.bursts = []           # explosions at uncrowded in-play objectives, waiting for an attacker [obj id, team, t0]
        self.burst_followed, self.burst_unfollowed, self.burst_crowded = 0, 0, 0
        self.thrown_followed, self.thrown_unfollowed = 0, 0
        self.prev_stuck = {}
        self.fight = {}            # slot -> (t, fight style) from the latest thought
        self.has_thought = False
        self.has_shots = False
        self.has_revive = False
        self.t_end = 0.0
        self.actions = set(actions)
        self.support_gear = any(SUPPORT_EFFECTS & set(it.get("effects") or []) for it in self.items.values())

    def caps(self):
        """What this game can do at all (the manifest's actions and gear), so a metric it cannot show is N/A."""
        c = set(a for a in ("aim", "crouch", "prone", "sprint") if a in self.actions)
        if self.support_gear or self.has_revive:
            c.add("support")
        return c

    # ---- identity
    def bot_key(self, slot):
        return self.slot_key.get(slot)

    def on_agent(self, a):
        slot = a.get("slot")
        if slot is None:
            return
        self.agent_json[slot] = a
        name = a.get("name") or ("slot %d" % slot)
        key = "r%d:b%d:%s" % (self.rec, slot, name)
        self.slot_key[slot] = key
        is_bot = bool(a.get("bot", True))
        if key not in self.players:
            per = a.get("persona") or {}
            arch = per.get("archetype")
            arch = PLAY_ARCHETYPES[arch] if isinstance(arch, int) and 0 <= arch < len(PLAY_ARCHETYPES) \
                else (str(per.get("style", "")).capitalize() or None)
            cast = per.get("cast")
            cast = CASTS[cast] if isinstance(cast, int) and 0 <= cast < len(CASTS) else cast
            skill = per.get("skill")
            band = None
            if isinstance(skill, (int, float)):
                band = "low" if skill <= SKILL_LOW else ("high" if skill > SKILL_HIGH else "middle")
            info = {"name": name, "slot": slot, "team": a.get("team"), "squad": a.get("squad"),
                    "archetype": arch, "cast": cast, "manner": a.get("manner"),
                    "lone_wolf": bool(a.get("lone_wolf", False)), "skill": skill, "skill_band": band,
                    "style": per.get("style"),
                    "motive": a.get("motivation"), "job": a.get("role") or ("none" if a.get("motivation") else None)}
            info.update({k: (per.get("profile") or {}).get(k) for k in THINKS_BY})
            if is_bot:
                self.players[key] = Player(key, self.rec, True, info)
            else:   # a stand-in person driven by a bot:false agent
                self.players[key] = Player(key, self.rec, False, {"identity": "agent:%s" % name})

    def human_key(self, eid):
        m = self.meta.get(eid)
        ident = None
        if m:
            ident = m.get("account_id") or m.get("name")
        ident = ("acct:%s" % ident) if ident else ("r%d:e%d" % (self.rec, eid))
        key = "r%d:h:%s" % (self.rec, ident)
        if key not in self.players:
            self.players[key] = Player(key, self.rec, False, {"identity": ident})
        return key

    # ---- objectives
    def on_objectives(self, j):
        self.objectives = []
        for o in bbrec_layout.flat_goals(j).get("objectives", []) or []:
            ob = {"id": o.get("id"), "x": o.get("x", 0.0), "y": o.get("y", 0.0), "z": o.get("z", 0.0),
                  "radius": o.get("radius", 2.5), "requires": list(o.get("requires") or []),
                  "owner": o.get("owner_team", 255), "locked": bool(o.get("locked"))}
            self.objectives.append(ob)
        self.obj_by_id = {o["id"]: o for o in self.objectives}

    def in_play_for(self, o, team):
        """Objective o is attacked by `team` now."""
        if o["locked"] or o["owner"] == team:
            return False
        for r in o["requires"]:
            ro = self.obj_by_id.get(r)
            if ro is not None and ro["owner"] != team:
                return False
        return True

    # ---- events
    def on_event(self, t, kind, a, b, c, x, y, z, value):
        if kind == EV_DAMAGE:
            if b and b != a:
                self.last_damager[a] = (b, t)
                k = self.entity_key.get(b)
                if k:
                    p = self.players[k]
                    how = self.hit_by(t, a, b)
                    if how != "bullet":
                        if how == "splash":
                            p.splash_hits += 1
                        else:
                            p.other_hits += 1
                        return
                    p.hits += 1
                    if p.first_hit is None:
                        s = self.state.get(b)
                        p.first_hit = (t, s[3], s[4]) if s else (t, None, None)
        elif kind == EV_SHOT:
            if a:
                self.has_shots = True
                k = self.entity_key.get(a)
                if k:
                    self.players[k].shots += 1
                self.fired(a, t)
        elif kind == EV_EXPLOSION:
            if a and self.objectives:
                s = self.state.get(a)
                if s:
                    team = s[2]
                    for o in self.objectives:
                        if math.hypot(x - o["x"], y - o["y"]) > BURST_OBJ_M or not self.in_play_for(o, team):
                            continue
                        crowded = any(st_[0] and st_[2] == team and math.hypot(st_[3] - o["x"], st_[4] - o["y"]) <= BURST_IN_M
                                      for st_ in self.state.values())
                        if crowded:
                            self.burst_crowded += 1
                        else:
                            self.bursts.append([o["id"], team, t, ((self.items.get(c) or {}).get("throw_ms") or 0) > 0])
        elif kind == EV_OBJECTIVE:
            o = self.obj_by_id.get(a)
            if o is not None:
                o["owner"] = b
                o["locked"] = bool(c & 1)
        elif kind == EV_REVIVE:
            self.has_revive = True
            k = self.entity_key.get(b)
            if k:
                self.players[k].revives += 1

    def hit_by(self, t, victim, by):
        """What a damage event was: "splash" (the same player's explosion just before, close to the victim), "bullet", or
        "other" (nothing of theirs was fired lately). Recordings without shots call it all bullets, as nothing tells."""
        blast = self.last_blast.get(by)
        if blast and t - blast[0] <= SPLASH_S:
            v = self.state.get(victim)
            if v is None or math.hypot(v[3] - blast[1], v[4] - blast[2]) <= SPLASH_M:
                return "splash"
        if self.has_shots and t - max(self.last_fire.get(by, -1e9), self.last_shot.get(by, -1e9)) > BULLET_S:
            return "other"
        return "bullet"

    def fired(self, e, t):
        self.last_fire[e] = t
        k = self.entity_key.get(e)
        if k:
            p = self.players[k]
            if p.first_fire is None:
                s = self.state.get(e)
                p.first_fire = (t, s[3] if s else None, s[4] if s else None)
            for (tc, cx, cy) in self.pending_contacts.pop(e, []):
                p.first_shot.append((max(0.0, t - tc), tc, cx, cy))

    def on_gear(self, t, g):
        if g.get("what") != "use":
            return
        effects = set((self.items.get(g.get("item")) or {}).get("effects") or [])
        k = self.bot_key(g.get("slot"))
        if not k or not effects:
            return
        p = self.players[k]
        if "repair" in effects:
            p.repairs += 1
        elif "heal" in effects:
            tgt = g.get("target")
            own = [e for e, kk in self.entity_key.items() if kk == k]
            if tgt and tgt not in own:
                s = self.state.get(tgt)
                if s is not None and s[6] & F_DOWNED:
                    return      # a revive use: its Revive event counts it
                p.ally_heals += 1

    def on_moment(self, j):
        """Block 16 "choice" (V2-E, 2026-12-24): a moment that comes to everybody, whose habit met it, and what it did."""
        moment, _, habit = (j.get("note") or "").partition(": ")
        if j.get("what") == "choice" and habit:
            self.moments[(moment, habit)][j.get("value")] += 1

    def on_thought(self, t, j):
        self.has_thought = True
        for ag in j.get("agents") or []:
            slot, stuck = ag.get("slot"), ag.get("stuck")
            if slot is None or not isinstance(stuck, (int, float)):
                continue
            k = self.bot_key(slot)
            if k:
                self.players[k].thought_seen = True
            prev = self.prev_stuck.get(slot)
            if prev is not None and stuck > prev and k:
                self.players[k].stuck_rises += int(stuck - prev)
            self.prev_stuck[slot] = stuck
        for ag in j.get("agents") or []:
            if ag.get("slot") is not None:
                self.fight[ag["slot"]] = (t, ag.get("fight"))

    def on_turning_already(self, victim):
        k = self.entity_key.get(victim)
        if k:
            self.players[k].turning_already += 1

    def on_reaction(self, victim, t_event, rt, x, y):
        k = self.entity_key.get(victim)
        if k:
            if rt is None:
                self.players[k].no_turn += 1
            else:
                self.players[k].reactions.append((rt, t_event, x, y))

    # ---- frames
    def start_life(self, p, t):
        p.cur = LifeAcc(t)
        p.lives.append(p.cur)
        p.prev = None
        p.near_prev = None
        p.still_run = 0.0
        p.moved = False
        p.deciding, p.att_prev, p.unseen_since = [], None, None
        p.trail.clear()

    def end_life(self, p, t, completed):
        self.leave_spot(p, t)
        self.leave_seat(p, t)
        if p.cur is not None:
            p.cur.t1 = t
            p.cur.done = completed
            p.cur = None

    # ---- going nowhere: loops, and bots left where nothing can get them off
    def leave_spot(self, p, t):
        """The end of a stay on one spot: long, and neither a post nor work, it was stranded there."""
        s, p.spot = p.spot, None
        if s is None:
            return
        long = t - s[0]
        goal = s[5].most_common(1)[0][0] if s[5] else None
        if long >= STRANDED_S and goal not in STANDING_GOALS and math.degrees(s[3]) / long < STRANDED_TURN_DEG_S:
            last = p.stranded[-1] if p.stranded else None
            if last and s[0] - (last[0] + last[1]) <= STRANDED_S and math.hypot(last[2] - s[1], last[3] - s[2]) <= 2 * STRANDED_M:
                p.stranded[-1] = (last[0], t - last[0], last[2], last[3], last[4])      # a shot fired or a step taken in between
            else:
                p.stranded.append((s[0], long, s[1], s[2], goal))

    def leave_seat(self, p, t):
        """The end of a spell aboard a vehicle at one place without a shot: if it was long, the bot sat there for nothing."""
        s, p.seat = p.seat, None
        if s is not None and t - s[0] >= CREW_S and not s[5]:
            p.idle_seat.append((s[0], t - s[0], s[1], s[2], s[3], s[4]))

    def look_at_vehicles(self, ents):
        """Where every vehicle stands this sample, which have ever moved (a mounted gun never does), and which have a person aboard."""
        self.vehicles = [(eid, e[2], e[4], e[5]) for eid, e in ents.items() if e[1] == VEHICLE and e[9] > 0]
        for eid, _team, x, y in self.vehicles:
            home = self.vehicle_home.setdefault(eid, (x, y))
            if eid not in self.vehicles_moved and math.hypot(x - home[0], y - home[1]) >= CREW_M:
                self.vehicles_moved.add(eid)
        self.with_person = set()
        for eid, e in ents.items():
            if e[1] == PLAYER and e[3] & F_HUMAN and e[3] & F_SEATED:
                v = self.vehicle_of(e)
                if v:
                    self.with_person.add(v[0])

    def vehicle_of(self, e):
        near = [(math.hypot(v[2] - e[4], v[3] - e[5]), v) for v in self.vehicles if v[1] == e[2]]
        d, v = min(near, default=(None, None))
        return v if v and d <= ABOARD_M else None

    def on_seat(self, p, t, eid, e, goal):
        """One sample of a living bot in a seat, or not: does what it sits in go anywhere, and does the bot do anything there?"""
        v = self.vehicle_of(e) if e[3] & F_SEATED else None
        s = p.seat
        # A shot begins a new spell. A frame's firing flag is not enough: a game may leave it out for a mounted gun (seen 2026-12-27).
        fired = e[3] & F_FIRE or s is not None and self.last_shot.get(eid, -1e9) > s[0]
        if s is not None and (v is None or fired or s[1] != v[0] or math.hypot(v[2] - s[2], v[3] - s[3]) >= CREW_M):
            self.leave_seat(p, t)
            s = None
        if v is None:
            return
        p.seat_s[v[0]] += self.dt
        if s is None:
            s = p.seat = [t, v[0], v[2], v[3], goal, False]
        s[4] = goal
        s[5] = s[5] or v[0] in self.with_person

    def on_feet(self, p, t, e, goal, held, sees):
        """One sample of a living bot: is it going round in circles, or left standing?"""
        x, y, yaw, flags = e[4], e[5], e[7], e[3]
        if flags & F_CARRIED:
            p.trail.clear()
            self.leave_spot(p, t)
            return
        firing = bool(flags & F_FIRE)
        trail = p.trail
        heading = None
        if trail:
            dx, dy = x - trail[-1][1], y - trail[-1][2]
            if math.hypot(dx, dy) >= CIRCLE_STEP_M:
                heading = math.atan2(dy, dx)
        trail.append((t, x, y, yaw, heading, firing or bool(sees)))
        while t - trail[0][0] > CIRCLE_S + 1e-6:
            trail.popleft()
        if t - trail[0][0] >= CIRCLE_S - 0.5 * self.dt and math.hypot(x - trail[0][1], y - trail[0][2]) < CIRCLE_NET_M \
                and goal not in ("Camp", "Hold") and not any(s[5] for s in trail):
            turned = went = walked = 0.0
            before = trail[0]
            for s in list(trail)[1:]:
                walked += math.hypot(s[1] - before[1], s[2] - before[2])
                turned += wrap(s[3] - before[3])
                if s[4] is not None and before[4] is not None:
                    went += wrap(s[4] - before[4])
                before = s
            if math.degrees(abs(turned)) >= CIRCLE_TURN_DEG or walked >= CIRCLE_WALK_M:
                round_ = math.degrees(max(abs(turned), abs(went))) >= CIRCLE_TURN_DEG
                p.circles[(goal, "round" if round_ else "to and fro")] += 1
                if p.first_circle is None:
                    p.first_circle = (trail[0][0], x, y)
                trail.clear()          # the next loop is counted from here
        working = self.interact_bit is not None and bool(held & self.interact_bit)
        s = p.spot
        if s is not None and (firing or working or math.hypot(x - s[1], y - s[2]) >= STRANDED_M):
            self.leave_spot(p, t)
            s = None
        if s is None:
            if not firing and not working:
                p.spot = [t, x, y, 0.0, yaw, Counter({goal: 1})]
        else:
            s[3] += abs(wrap(yaw - s[4]))
            s[4] = yaw
            s[5][goal] += 1

    def seen(self, p, t):
        if p.first_seen is None:
            p.first_seen = t
        p.last_seen = t
        p.seated_s = p.last_seen - p.first_seen + self.dt

    def on_sample(self, t, ents, agents):
        dt = self.dt
        self.t_end = t
        ent_slot = {}
        for slot, (entity, goal, target, held, vis) in agents.items():
            ent_slot[entity] = slot
            self.driven.add(entity)
            k = self.bot_key(slot)
            if k is None:
                self.on_agent({"slot": slot})
                k = self.bot_key(slot)
            old = self.players[k]
            # a slot handed a new entity: the old life is over
            if old.prev is not None and old.prev[1] != entity and old.cur is not None:
                self.end_life(old, t, True)
            self.entity_key[entity] = k
            self.seen(old, t)
        # people: player entities no agent drives
        players = []
        for eid, e in ents.items():
            if e[1] != PLAYER:
                continue
            if eid in ent_slot:
                k = self.entity_key[eid]
            elif eid in self.driven:
                k = self.entity_key[eid]      # a bot's body its agent record left out (dead, or an old body)
            else:
                k = self.entity_key.get(eid)
                if k is None or self.players[k].is_bot:
                    k = self.human_key(eid)
                    self.entity_key[eid] = k
                self.seen(self.players[k], t)
            players.append((eid, e, self.players[k]))

        clouds = [(e[4], e[5]) for e in ents.values() if e[1] == DEPLOYABLE]
        # state transitions: downs, deaths, lives
        alive = []
        new_state = {}
        for eid, e, p in players:
            flags, health = e[3], e[9]
            # up at health 0 is up: a sliver of health rounds to 0 (2026-12-27, a game server that left some; they counted as stranded)
            is_alive = (health > 0 or flags & F_ALIVE) and not (flags & F_DOWNED)
            is_dead = health == 0 and not (flags & (F_DOWNED | F_ALIVE))
            prev = self.state.get(eid)
            was_alive = prev[0] if prev else False
            if was_alive and not is_alive:            # a down or a death
                p.deaths += 1
                self.leave_seat(p, t)
                self.leave_spot(p, t)                 # who lies waiting for a medic is not left standing
                p.trail.clear()
                dmg = self.last_damager.get(eid)
                if dmg and t - dmg[1] <= KILL_WINDOW_S + dt:
                    kk = self.entity_key.get(dmg[0])
                    if kk and kk != p.key:
                        killer = self.players[kk]
                        killer.kills += 1
                        s = self.state.get(dmg[0])
                        killer.last_kill = (t, s[3] if s else e[4], s[4] if s else e[5])
                self.pending_contacts.pop(eid, None)
            own_body = p.prev is None or p.prev[1] == eid
            if is_dead and p.cur is not None and own_body:
                self.end_life(p, t, True)
            if is_alive and p.cur is None:
                self.start_life(p, t)
            new_state[eid] = (is_alive, is_dead, e[2], e[4], e[5], e[6], flags)
            if is_alive:
                alive.append((eid, e, p))
        # entities gone from the frame: their lives end (not completed: left)
        for eid in list(self.state):
            if eid not in new_state and eid in self.entity_key:
                p = self.players[self.entity_key[eid]]
                if p.cur is not None and p.prev is not None and p.prev[1] == eid:
                    self.end_life(p, t, False)
        self.state = new_state

        # spatial hash of the living
        grid = defaultdict(list)
        for idx, (eid, e, p) in enumerate(alive):
            grid[(int(e[4] // GRID), int(e[5] // GRID))].append(idx)

        def neighbours(i, radius):
            e = alive[i][1]
            cx, cy = int(e[4] // GRID), int(e[5] // GRID)
            r = int(math.ceil(radius / GRID))
            for gx in range(cx - r, cx + r + 1):
                for gy in range(cy - r, cy + r + 1):
                    for j in grid.get((gx, gy), ()):
                        if j != i:
                            yield j

        self.look_at_vehicles(ents)
        att_cache = {}     # team -> objectives it attacks now (ids), worked out once a sample
        for i, (eid, e, p) in enumerate(alive):
            life = p.cur
            if life is None:
                continue
            x, y, z, yaw, flags, team = e[4], e[5], e[6], e[7], e[3], e[2]
            life.alive_s += dt
            life.t1 = t
            life.n += 1
            life.sprint += bool(flags & F_SPRINT)
            life.crouch += bool(flags & F_CROUCH)
            life.prone += bool(flags & F_PRONE)
            life.aim += bool(flags & F_AIM)
            # speed, stops, look-backs
            speed = None
            if p.prev is not None and p.prev[1] == eid and t > p.prev[0]:
                pdt = t - p.prev[0]
                if pdt <= 3 * dt + 1e-6:
                    speed = math.hypot(x - p.prev[2], y - p.prev[3]) / pdt
            if speed is not None:
                life.speed_sum += speed
                life.speed_n += 1
                if speed >= PACE_MIN_MS:
                    life.pace_sum += speed
                    life.pace_n += 1
                if speed < STILL_MS:
                    life.still += 1
                    p.still_run += dt
                    if p.moved and p.still_run >= 0.5 - 1e-6:
                        life.stops += 1
                        p.moved = False
                else:
                    p.still_run = 0.0
                    p.moved = True
                if speed >= LOOKBACK_SPEED:
                    heading = math.atan2(y - p.prev[3], x - p.prev[2])
                    back = ang_diff_deg(yaw, heading) > LOOKBACK_DEG
                    if back and not p.lookback_on:
                        life.lookbacks += 1
                    p.lookback_on = back
                else:
                    p.lookback_on = False
            p.prev = (t, eid, x, y)
            # firing
            firing = bool(flags & F_FIRE)
            if firing:
                life.fire_n += 1
                life.ads_fire += bool(flags & F_AIM)
                self.fired(eid, t)
            # neighbours: nearest enemy within NEAR_M, contacts within 30 m
            nearest, nd = None, None
            for j in neighbours(i, NEAR_M):
                ej = alive[j][1]
                if ej[2] == team:
                    continue
                d = math.hypot(ej[4] - x, ej[5] - y)
                if d <= NEAR_M and (nd is None or d < nd):
                    nearest, nd = j, d
                if d > CONTACT_M + 10.0:
                    continue
                pair = (eid, ej[0])
                prev_d = self.pair_d.get(pair)
                self.pair_d[pair] = (t, d)
                if d <= CONTACT_M:
                    last = self.last_near30.get(pair)
                    if last is None or t - last > CONTACT_GAP_S:
                        # when it crossed 30 m: interpolated between this sample and the last
                        tc = t
                        if prev_d and t - prev_d[0] <= 1.5 * dt and prev_d[1] > CONTACT_M > d - 1e-9:
                            tc = prev_d[0] + (t - prev_d[0]) * (prev_d[1] - CONTACT_M) / (prev_d[1] - d)
                        lf = self.last_fire.get(eid)
                        if lf is None or tc - lf > CONTACT_FRESH_S:
                            self.pending_contacts[eid].append((tc, x, y))
                    self.last_near30[pair] = t
            if nearest is not None:
                enemy = alive[nearest]
                if p.near_prev is not None and p.near_prev[0] == enemy[0]:
                    life.closing.append((p.near_prev[1] - nd) / dt)
                p.near_prev = (enemy[0], nd)
                if nd < STANDOFF_M:
                    lf_i, lf_j = self.last_fire.get(eid), self.last_fire.get(enemy[0])
                    quiet = (lf_i is None or t - lf_i > STANDOFF_QUIET_S) and \
                            (lf_j is None or t - lf_j > STANDOFF_QUIET_S)
                    p.near10_all += 1
                    p.quiet10_all += quiet
                    # no walls are recorded, so sight stands in for a clear line: a bot's own of that enemy, or, for a
                    # person (whose sight is not recorded), that enemy's of them. No proof, no standoff.
                    slot_i, slot_j = ent_slot.get(eid), ent_slot.get(enemy[0])
                    if slot_i is not None:
                        clear = enemy[0] in (agents[slot_i][4] or ())
                    else:
                        clear = slot_j is not None and eid in (agents[slot_j][4] or ())
                    if clear:
                        since = p.clear_since.get(enemy[0], t)
                        p.clear_since = {enemy[0]: since}
                        p.near10 += 1
                        if quiet:
                            p.standoff += 1
                            p.standoff_long += t - since >= STANDOFF_QUIET_S
                    else:
                        p.clear_since = {}
                else:
                    p.clear_since = {}
                if p.is_bot and nd < BLIND_M:
                    ex, ey = enemy[1][4], enemy[1][5]
                    if not any(seg_near(x, y, ex, ey, cx, cy, CLOUD_R) for cx, cy in clouds):
                        p.near5 += 1
                        slot = ent_slot.get(eid)
                        if slot is not None and not agents[slot][4]:
                            p.blind5 += 1
            else:
                p.near_prev = None
            # expire contacts that drew no shot
            pend = self.pending_contacts.get(eid)
            if pend:
                keep = [c for c in pend if t - c[0] <= FIRST_SHOT_WITHIN_S]
                p.no_shot += len(pend) - len(keep)
                self.pending_contacts[eid] = keep
            # engagement distance while firing
            if firing:
                d_eng = None
                slot = ent_slot.get(eid)
                if slot is not None:
                    tgt = agents[slot][2]
                    if tgt and tgt in new_state and new_state[tgt][0] and new_state[tgt][2] != team:
                        s = new_state[tgt]
                        d_eng = math.hypot(s[3] - x, s[4] - y)
                if d_eng is None:
                    for ej_eid, ej, _pj in alive:
                        if ej[2] == team:
                            continue
                        d = math.hypot(ej[4] - x, ej[5] - y)
                        if d_eng is not None and d >= d_eng:
                            continue
                        if ang_diff_deg(yaw, math.atan2(ej[5] - y, ej[4] - x)) <= ENGAGE_CONE_DEG:
                            d_eng = d
                if d_eng is not None:
                    life.engage.append(d_eng)
            # objectives
            if self.objectives:
                dmin, att_d, att_o = None, None, None
                attacked = att_cache.get(team)
                if attacked is None:
                    attacked = att_cache[team] = {id(o) for o in self.objectives if self.in_play_for(o, team)}
                for o in self.objectives:
                    d = math.hypot(o["x"] - x, o["y"] - y)
                    if dmin is None or d < dmin:
                        dmin = d
                    if (att_d is None or d < att_d) and id(o) in attacked:
                        att_d, att_o = d, o
                life.objd.append(dmin)
                if att_d is not None and att_d <= ATTACK_REACH_M:
                    life.attd.append(att_d)
                slot = ent_slot.get(eid)
                working = False
                if slot is not None and self.goal_obj is not None and agents[slot][1] == self.goal_obj:
                    held = agents[slot][3]
                    if self.interact_bit is None or (held & self.interact_bit):
                        working = any(math.hypot(o["x"] - x, o["y"] - y) <= o["radius"] + OBJ_WORK_SLACK_M
                                      for o in self.objectives)
                if working:
                    p.obj_work_s += dt
                if p.is_bot and att_d is not None and att_d <= AT_OBJ_M:
                    lf = self.last_fire.get(eid)
                    if lf is not None and t - lf <= FIGHT_RECENT_S:
                        p.at_obj["fight"] += 1
                    elif working and att_d <= att_o["radius"] + OBJ_WORK_SLACK_M:
                        p.at_obj["work"] += 1
                    elif slot is not None and agents[slot][4]:
                        p.at_obj["watch"] += 1
                    else:
                        p.at_obj["idle"] += 1
            if p.is_bot:
                slot = ent_slot.get(eid)
                if slot is not None:
                    a = agents[slot]
                    self.on_seat(p, t, eid, e, self.goals[a[1]] if a[1] < len(self.goals) else None)
                    self.on_feet(p, t, e, self.goals[a[1]] if a[1] < len(self.goals) else None, a[3], a[4])
                self.decide(p, life, t, eid, e, ent_slot.get(eid), agents, ents, att_cache.get(team), x, y)
        # objective bursts: did an attacker go in?
        if self.bursts:
            keep = []
            inside_cache = {}
            for b in self.bursts:
                key = (b[0], b[1])
                inside = inside_cache.get(key)
                if inside is None:
                    o = self.obj_by_id.get(b[0])
                    inside = inside_cache[key] = o is not None and any(
                        e[2] == b[1] and math.hypot(e[4] - o["x"], e[5] - o["y"]) <= BURST_IN_M for _eid, e, _p in alive)
                if inside:
                    self.burst_followed += 1
                    self.thrown_followed += b[3]
                elif t - b[2] > BURST_WAIT_S:
                    self.burst_unfollowed += 1
                    self.thrown_unfollowed += b[3]
                else:
                    keep.append(b)
            self.bursts = keep

    def decide(self, p, life, t, eid, e, slot, agents, ents, attacked, x, y):
        """The same situations for every bot, and what each made of them (see "Decisions" at the top)."""
        if slot is None:
            p.deciding, p.att_prev, p.unseen_since = [], None, None
            return
        _entity, goal, _target, _held, vis = agents[slot]
        name = self.goals[goal] if goal < len(self.goals) else str(goal)
        if name in ("Gun", "Ride", "Drive"):        # in a seat: other choices altogether
            p.deciding, p.att_prev, p.unseen_since = [], None, None
            return
        choice = name
        if name == "Engage":
            style = self.fight.get(slot)
            if style is not None and style[1] and t - style[0] <= 1.0 + self.dt:
                choice = "Engage:" + style[1]
        keep = []
        for sit, t0, did in p.deciding:
            if t - t0 <= DECIDE_S[sit] + 1e-6:
                did[choice] += 1
                keep.append((sit, t0, did))
            elif did:
                p.decisions.append((sit, max(did, key=did.get), t0))
        p.deciding = keep

        # hurt: once a life
        life.top_health = max(life.top_health, e[9])
        if not life.hurt and e[9] < HURT_SHARE * life.top_health:
            life.hurt = True
            p.deciding.append(("hurt", t, Counter()))
        # contact: an enemy in view after a while without
        if vis:
            if p.unseen_since is not None and t - p.unseen_since >= UNSEEN_S:
                near = min((math.hypot(ents[v][4] - x, ents[v][5] - y) for v in vis
                            if v in ents and ents[v][1] == PLAYER and ents[v][2] != e[2]), default=None)
                if near is not None and CONTACT_NEAR_M <= near <= CONTACT_FAR_M:
                    p.deciding.append(("contact", t, Counter()))
            p.unseen_since = None
        elif p.unseen_since is None:
            p.unseen_since = t
        # approach: up to an objective it attacks, nobody in view
        best = None
        for o in self.objectives:
            if attacked and id(o) in attacked:
                d = math.hypot(o["x"] - x, o["y"] - y)
                if best is None or d < best[1]:
                    best = (o["id"], d)
        if best and p.att_prev and best[0] == p.att_prev[0] and p.att_prev[1] > APPROACH_M >= best[1] and not vis \
                and t - p.approached.get(best[0], -1e9) > APPROACH_AGAIN_S:
            p.approached[best[0]] = t
            p.deciding.append(("approach", t, Counter()))
        p.att_prev = best

    def finish(self):
        for p in self.players.values():
            if p.cur is not None:
                self.end_life(p, self.t_end, False)
            p.movers = self.vehicles_moved
        for e, pend in self.pending_contacts.items():
            k = self.entity_key.get(e)
            if k:
                self.players[k].no_shot += sum(1 for c in pend if self.t_end - c[0] > FIRST_SHOT_WITHIN_S)


# ---------------------------------------------------------------- streaming
class Recording:
    """Streams one .bbrec into an Analyzer. Never holds the whole file."""

    def __init__(self, path, rec_index, step_s):
        self.path, self.rec_index, self.step_s = path, rec_index, step_s
        self.blocks = Counter()
        self.warnings = []
        self.analyzer = None

    def run(self):
        t_start = time.time()
        with gzip.open(self.path, "rb") as f:
            return self._run(f, t_start)

    def _run(self, f, t_start):
        read = f.read
        head = read(12)
        if len(head) < 12:
            raise ValueError("%s: too short for a .bbrec" % self.path)
        magic, version, hlen = struct.unpack("<IIi", head)
        if magic != MAGIC:
            raise ValueError("%s: not a .bbrec (magic %#x)" % (self.path, magic))
        header = bbrec_layout.flat_header(json.loads(read(hlen)))
        self.header, self.version = header, version
        m = header["map"]
        read(m["width"] * m["height"])
        hz = header.get("tick_hz") or 30
        self.hz = hz
        step_frames = max(1, int(round(self.step_s * hz)))
        an = self.analyzer = Analyzer(self.rec_index, self.path, header, step_frames / hz)
        t0 = None
        last_tick, last_t = 0, 0.0
        frame_no = 0
        last_frame = None
        last_ents = None
        watches = {}        # victim -> [attacker, t_event, x, y]
        older = deque(maxlen=TURNING_OVER + 1)
        hints = {}          # entity -> its index in the last frame's entity table

        def tick_time(tick):
            return last_t + (tick - last_tick) / hz

        def decode_ents(p):
            (n,) = struct.unpack_from("<H", p, 8)
            ents = {}
            for e in ENT.iter_unpack(p[10:10 + 29 * n]):
                ents[e[0]] = e
            return ents, 10 + 29 * n

        while True:
            try:
                h = read(5)
                if len(h) < 5:
                    break
                kind = h[0]
                (length,) = struct.unpack_from("<i", h, 1)
                p = read(length)
            except (EOFError, OSError, zlib.error) as ex:
                self.warnings.append("stream ended early (%s): read up to there" % ex.__class__.__name__)
                break
            if len(p) < length:
                self.warnings.append("truncated block kind %d: read up to there" % kind)
                break
            self.blocks[kind] += 1
            try:
                if kind == 3:
                    tick, tms = struct.unpack_from("<II", p, 0)
                    if t0 is None:
                        t0 = tms
                    last_tick, last_t = tick, (tms - t0) / 1000.0
                    sample = frame_no % step_frames == 0
                    frame_no += 1
                    older.append(p)
                    last_frame, last_ents = p, None
                    if sample:
                        ents, off = decode_ents(p)
                        last_ents = ents
                        if watches:
                            self.step_watches(watches, ents, last_t, an)
                        an.on_sample(last_t, ents, self.decode_agents(p, off, header))
                    elif watches:
                        # between samples only the watched players are read (a 256-player
                        # match has a reaction open on nearly every frame)
                        last_ents = LazyEnts(p, hints)
                        self.step_watches(watches, last_ents, last_t, an)
                elif kind == 4:
                    (tick,) = struct.unpack_from("<I", p, 0)
                    (n,) = struct.unpack_from("<H", p, 4)
                    te = tick_time(tick)
                    # what did the damage may be written after it in the same batch: known before any of it is read
                    for i in range(n):
                        ek, a = struct.unpack_from("<BI", p, 6 + 29 * i)
                        if ek == EV_EXPLOSION and a:
                            an.last_blast[a] = (te,) + struct.unpack_from("<ff", p, 6 + 29 * i + 13)
                        elif ek == EV_SHOT and a:
                            an.has_shots = True
                            an.last_shot[a] = te
                    off = 6
                    for _ in range(n):
                        ek, a, b, c = struct.unpack_from("<BIII", p, off)
                        x, y, z, value = struct.unpack_from("<ffff", p, off + 13)
                        off += 29
                        an.on_event(te, ek, a, b, c, x, y, z, value)
                        if ek == EV_DAMAGE and b and b != a and a not in watches:
                            if last_ents is None and last_frame is not None:
                                last_ents = LazyEnts(last_frame, hints)
                            v = last_ents.get(a) if last_ents else None
                            s = last_ents.get(b) if last_ents else None
                            if v and s and v[1] == PLAYER and v[9] > 0:
                                bearing = math.atan2(s[5] - v[5], s[4] - v[4])
                                if ang_diff_deg(v[7], bearing) > REACT_DEG:
                                    if self.turning_toward(older, a, v, bearing, hz):
                                        an.on_turning_already(a)
                                    else:
                                        watches[a] = [b, te, v[4], v[5]]
                elif kind == 1:
                    an.on_agent(json.loads(p))
                elif kind == 2:
                    an.on_objectives(json.loads(p))
                elif kind == 12:
                    g = json.loads(p)
                    an.on_gear(tick_time(g.get("tick", last_tick)), g)
                elif kind == 14:
                    j = json.loads(p)
                    if "entity" in j:
                        an.meta[j["entity"]] = j
                elif kind == 16 and b'"choice"' in p:
                    an.on_moment(json.loads(p))
                elif kind == 15:
                    j = json.loads(p)
                    an.on_thought(tick_time(j.get("tick", last_tick)), j)
                # every other kind (5-11, 13, 17-22, and any newer) is skipped by length
            except (ValueError, KeyError, IndexError, struct.error) as ex:
                self.warnings.append("bad block kind %d: %s" % (kind, ex))
        an.finish()
        self.duration = last_t
        self.runtime_s = time.time() - t_start
        return an

    @staticmethod
    def decode_agents(p, off, header):
        (m,) = struct.unpack_from("<H", p, off)
        off += 2
        states = header.get("track_states") or []
        visible = states.index("Visible") if "Visible" in states else 2
        agents = {}
        for _ in range(m):
            slot, entity, goal, _tier, target = AGENT_HEAD.unpack_from(p, off)
            (held,) = struct.unpack_from("<I", p, off + 20)
            off += AGENT_FIXED
            nt = p[off]
            off += 1
            vis = None
            for k in range(nt):
                if p[off + 4] == visible:
                    if vis is None:
                        vis = set()
                    vis.add(struct.unpack_from("<I", p, off)[0])
                off += TRACK
            agents[slot] = (entity, goal, target, held, vis)
        return agents

    @staticmethod
    def turning_toward(older, victim, now, bearing, hz):
        """Whether a player was already turning toward a bearing over the last few frames before it was hit."""
        if len(older) <= TURNING_OVER:
            return False
        before = LazyEnts(older[0], {}).get(victim)
        if before is None:
            return False
        turned = ang_diff_deg(before[7], bearing) - ang_diff_deg(now[7], bearing)
        return turned / (TURNING_OVER / hz) >= TURNING_DEG_S

    @staticmethod
    def step_watches(watches, ents, t, an):
        for victim in list(watches):
            att, te, vx, vy = watches[victim]
            v, s = ents.get(victim), ents.get(att)
            if v is None or s is None or v[9] == 0:
                del watches[victim]
                continue
            if t < te:
                continue
            bearing = math.atan2(s[5] - v[5], s[4] - v[4])
            if ang_diff_deg(v[7], bearing) <= REACT_DEG:
                an.on_reaction(victim, te, t - te, vx, vy)
                del watches[victim]
            elif t - te > REACT_WITHIN_S:
                an.on_reaction(victim, te, None, vx, vy)
                del watches[victim]


class LazyEnts:
    """A frame's entity table read one entity at a time (dict-like .get), by the index it had last time."""
    _ID = struct.Struct("<I25x")

    def __init__(self, p, hints):
        self.p, self.hints = p, hints
        (self.n,) = struct.unpack_from("<H", p, 8)
        self.index = None

    def get(self, eid):
        i = self.hints.get(eid)
        if i is not None and i < self.n and struct.unpack_from("<I", self.p, 10 + 29 * i)[0] == eid:
            return ENT.unpack_from(self.p, 10 + 29 * i)
        if self.index is None:
            self.index = {e[0]: k for k, e in enumerate(self._ID.iter_unpack(self.p[10:10 + 29 * self.n]))}
            self.hints.update(self.index)
        i = self.index.get(eid)
        return None if i is None else ENT.unpack_from(self.p, 10 + 29 * i)


# ------------------------------------------------------------ feature math
def life_features(l, fill=None):
    n = max(1, l.n)
    mins = max(l.alive_s, 1e-9) / 60.0
    v = {
        "engage_dist": median(l.engage) if len(l.engage) >= 3 else None,
        "speed": l.speed_sum / l.speed_n if l.speed_n else None,
        "pace": l.pace_sum / l.pace_n if l.pace_n >= 3 else None,
        "still": l.still / l.speed_n if l.speed_n else None,
        "stop_rate": l.stops / mins,
        "sprint": l.sprint / n,
        "ads": l.ads_fire / l.fire_n if l.fire_n >= 3 else None,
        "crouch": l.crouch / n,
        "prone": l.prone / n,
        "obj_dist": median(l.objd) if l.objd else None,
        "lookback": l.lookbacks / mins,
        "closing": (sum(l.closing) / len(l.closing)) if len(l.closing) >= 3 else None,
        "fire": l.fire_n / n,
    }
    return v


def merge_lives(lives):
    m = LifeAcc(lives[0].t0 if lives else 0.0)
    for l in lives:
        m.alive_s += l.alive_s
        for a in ("n", "sprint", "crouch", "prone", "aim", "fire_n", "ads_fire", "still", "speed_n", "pace_n", "stops",
                  "lookbacks"):
            setattr(m, a, getattr(m, a) + getattr(l, a))
        m.speed_sum += l.speed_sum
        m.pace_sum += l.pace_sum
        m.engage += l.engage
        m.objd += l.objd
        m.attd += l.attd
        m.closing += l.closing
    return m


def player_row(p, recording_s):
    """Per-player numbers used by every engine."""
    m = merge_lives(p.lives)
    feats = life_features(m)
    alive_min = m.alive_s / 60.0
    support_actions = p.revives + p.ally_heals + p.repairs
    feats["support"] = (support_actions / alive_min) if alive_min > 0 else None
    feats["accuracy"] = (p.hits / p.shots) if p.shots >= 1 else None
    completed = [l.t1 - l.t0 for l in p.lives if l.done and l.t1 > l.t0]
    cut_off = [l.t1 - l.t0 for l in p.lives if not l.done and l.t1 > l.t0]
    return {
        "player": p, "merged": m, "features": feats, "alive_s": m.alive_s, "seated_s": p.seated_s,
        "lives": completed, "lives_cut_off": cut_off, "kd": p.kills / max(1, p.deaths),
        "kills_per_alive_min": (p.kills / alive_min) if alive_min > 0 else None,
        "support_index_per_min": ((p.obj_work_s + support_actions) / alive_min) if alive_min > 0 else None,
        "support_actions_per_min": feats["support"],
        "att_median": median(m.attd),
        "att_s": len(m.attd),
        "att_near_median": median([d for d in m.attd if d <= NEAR_M]),
        "att_near_s": sum(d <= NEAR_M for d in m.attd),
        "recording_s": recording_s,
    }


# ------------------------------------------------------------- population
def population_metrics(rows, analyzers, durations, for_bots=True):
    """Every band metric that can be computed from these rows (one cohort)."""
    out = {}
    if not rows:
        return out
    dur_of = {i: d for i, d in enumerate(durations)}
    caps = {a.rec: a.caps() for a in analyzers}
    can = lambda r, c: c in caps.get(r["player"].rec, ())

    def thr(base, r):
        return min(base, 0.5 * dur_of.get(r["player"].rec, base * 2))

    fs = [x for r in rows for (x, *_rest) in r["player"].first_shot]
    out["first_shot_median_s"] = (median(fs), len(fs))
    rt = [x for r in rows for (x, *_rest) in r["player"].reactions]
    out["hit_reaction_median_s"] = (median(rt), len(rt))
    acc = [r["player"].hits / r["player"].shots for r in rows if r["player"].shots >= 30]
    for q, p in (("p10", .1), ("p50", .5), ("p90", .9)):
        out["accuracy_" + q] = (percentile(acc, p), len(acc))
    eng = [r["features"]["engage_dist"] for r in rows if r["features"]["engage_dist"] is not None]
    for q, p in (("p10", .1), ("p50", .5), ("p90", .9)):
        out["engagement_dist_%s_m" % q] = (percentile(eng, p), len(eng))
    aim_rows = [r for r in rows if can(r, "aim")]
    fire = sum(r["merged"].fire_n for r in aim_rows)
    out["ads_combat_share"] = ((sum(r["merged"].ads_fire for r in aim_rows) / fire) if fire else None, fire)
    for k, a in (("crouch_share", "crouch"), ("prone_share", "prone"), ("sprint_share", "sprint")):
        rs = [r for r in rows if can(r, a)]
        n = sum(r["merged"].n for r in rs)
        out[k] = ((sum(getattr(r["merged"], a) for r in rs) / n) if n else None, n)
    lives = [x for r in rows if dur_of.get(r["player"].rec, 0) >= LIFE_MIN_REC_S for x in r["lives"]]
    for q, p in (("p10", .1), ("p50", .5), ("p90", .9)):
        out["life_length_%s_s" % q] = (percentile(lives, p), len(lives))
    if not lives:      # only short recordings: said, not graded (see audit())
        ended = [x for r in rows for x in r["lives"]]
        cut = [x for r in rows for x in r["lives_cut_off"]]
        for q, p in (("p10", .1), ("p50", .5), ("p90", .9)):
            out["life_length_%s_s" % q] = (survival_percentile(ended, cut, p), len(ended), True)
    kd_rows = [r for r in rows if r["seated_s"] >= SEATED_KD_S]
    kds = [r["kd"] for r in kd_rows]
    if len(kds) >= 5:
        p10, p90 = percentile(kds, .1), percentile(kds, .9)
        out["kd_p90_div_p10"] = ((p90 / p10) if p10 > 0 else math.inf, len(kds))
    else:
        out["kd_p90_div_p10"] = (None, len(kds))
    squads = defaultdict(list)
    for r in rows:
        info = r["player"].info
        if info.get("squad") is not None:
            squads[(r["player"].rec, info.get("team"), info.get("squad"))].append(r["player"].kills)
    ratios = [max(k) / max(st.median(k), 1) for k in squads.values() if len(k) >= 4]
    out["kills_best_div_median"] = (median(ratios), len(ratios))
    lk_rows = [r for r in rows if r["seated_s"] >= SEATED_LOWKILL_S]
    low = [r for r in lk_rows if r["player"].kills * 1200.0 / max(r["seated_s"], 1e-9) <= 1.0]
    out["low_kill_bot_share"] = ((len(low) / len(lk_rows)) if lk_rows else None, len(lk_rows))
    n10 = sum(r["player"].near10 for r in rows)
    out["standoff_10m_share"] = ((sum(r["player"].standoff for r in rows) / n10) if n10 else None, n10)
    if for_bots:
        n5 = sum(r["player"].near5 for r in rows)
        out["blind_5m_no_smoke_share"] = ((sum(r["player"].blind5 for r in rows) / n5) if n5 else None, n5)
        th_rows = [r for r in rows if r["player"].thought_seen]
        mins = sum(r["alive_s"] for r in th_rows) / 60.0
        out["stuck_recoveries_per_bot_min"] = ((sum(r["player"].stuck_rises for r in th_rows) / mins) if mins > 0 else None,
                                               len(th_rows))
        out["stranded_bot_share"] = ((sum(bool(r["player"].stranded) for r in rows) / len(rows)) if rows else None, len(rows))
        idle = sum(s[1] for r in rows for s in idle_seats(r["player"]))
        aboard = sum(n for r in rows for v, n in r["player"].seat_s.items() if v in r["player"].movers)
        out["idle_vehicle_seat_share"] = ((idle / aboard) if aboard > 0 else None, int(aboard))
        mins = sum(r["alive_s"] for r in rows) / 60.0
        out["circling_per_bot_min"] = ((sum(sum(r["player"].circles.values()) for r in rows) / mins) if mins > 0 else None, len(rows))
        at = Counter()
        for r in rows:
            at.update(r["player"].at_obj)
        tot = sum(at.values())
        out["idle_at_objective_attacker_share"] = ((at["idle"] / tot) if tot else None, tot)
        out["work_at_objective_attacker_share"] = ((at["work"] / tot) if tot else None, tot)
        fol = sum(a.burst_followed for a in analyzers)
        unf = sum(a.burst_unfollowed for a in analyzers)
        out["unfollowed_objective_burst_share"] = ((unf / (fol + unf)) if fol + unf else None, fol + unf)
        # Rockets at a bunker or a vehicle by an objective are no call to go in: what was thrown by hand, on its own.
        fol, unf = sum(a.thrown_followed for a in analyzers), sum(a.thrown_unfollowed for a in analyzers)
        out["unfollowed_thrown_burst_share"] = ((unf / (fol + unf)) if fol + unf else None, fol + unf)
        sk_rows = [r for r in rows if isinstance(r["player"].info.get("skill"), (int, float))
                   and r["alive_s"] >= thr(SEATED_KD_S, r) and r["kills_per_alive_min"] is not None]
        out["skill_kills_spearman_rho"] = (spearman([r["player"].info["skill"] for r in sk_rows],
                                                    [r["kills_per_alive_min"] for r in sk_rows]), len(sk_rows))
        bands = defaultdict(lambda: [0.0, 0.0])
        for r in rows:
            b = r["player"].info.get("skill_band")
            if b and r["alive_s"] > 0:
                p = r["player"]
                bands[b][0] += p.obj_work_s + p.revives + p.ally_heals + p.repairs
                bands[b][1] += r["alive_s"] / 60.0
        low_s = bands["low"][0] / bands["low"][1] if bands.get("low") and bands["low"][1] > 0 else None
        mid_s = bands["middle"][0] / bands["middle"][1] if bands.get("middle") and bands["middle"][1] > 0 else None
        if low_s is None or mid_s is None:
            rail = None
        elif mid_s > 0:
            rail = low_s / mid_s
        else:
            rail = 9.99 if low_s > 0 else 1.0
        out["support_low_div_mid_ratio"] = (rail, sum(1 for r in rows if r["player"].info.get("skill_band") in ("low", "middle")))
    return out


def survival_percentile(ended, cut_off, p):
    """The length by which share p of lives has ended, where some were still going when the recording ended
    (Kaplan-Meier). None where too few ended to say."""
    left, alive = len(ended) + len(cut_off), 1.0
    ends, cuts = Counter(ended), Counter(cut_off)
    for x in sorted(set(ends) | set(cuts)):
        if ends[x]:
            alive *= 1.0 - ends[x] / left
            if 1.0 - alive >= p - 1e-9:
                return x
        left -= ends[x] + cuts[x]
    return None


def idle_seats(p):
    """The spells a bot sat in a vehicle that could go and did not, without a shot. A mounted gun, which never moves, is a post."""
    return [s for s in p.idle_seat if s[2] in p.movers]


def going_nowhere(rows):
    """Who was stranded, where and for how long, how the loops divide by goal, and who sat in a vehicle that went nowhere."""
    loops, minutes = defaultdict(Counter), sum(r["alive_s"] for r in rows) / 60.0
    for r in rows:
        for (goal, kind), n in r["player"].circles.items():
            loops[goal or "None"][kind] += n
    stranded = [{"bot": p.info.get("name"), "slot": p.info.get("slot"), "recording": p.rec, "seconds": round(sum(s[1] for s in p.stranded), 1),
                 "stays": [{"t": round(s[0], 1), "seconds": round(s[1], 1), "x": round(s[2], 1), "y": round(s[3], 1), "goal": s[4]} for s in p.stranded]}
                for p in (r["player"] for r in rows) if p.stranded]
    crews = sorted(({"bot": p.info.get("name"), "slot": p.info.get("slot"), "recording": p.rec, "vehicle": s[2] & 0xFFFFFF, "goal": s[5],
                     "t": round(s[0], 1), "seconds": round(s[1], 1), "x": round(s[3], 1), "y": round(s[4], 1)}
                    for p in (r["player"] for r in rows) for s in idle_seats(p)), key=lambda c: -c["seconds"])
    worst_ = sorted((r["player"] for r in rows if r["player"].circles), key=lambda p: -sum(p.circles.values()))[:5]
    return {"stranded": sorted(stranded, key=lambda s: -s["seconds"]), "idle_crews": crews, "loops": sum(sum(c.values()) for c in loops.values()),
            "round": sum(c["round"] for c in loops.values()), "bot_minutes": round(minutes, 1),
            "by_goal": {g: dict(c) for g, c in sorted(loops.items(), key=lambda x: -sum(x[1].values()))},
            "most_loops": [{"bot": p.info.get("name"), "slot": p.info.get("slot"), "recording": p.rec, "loops": sum(p.circles.values()),
                            "where": list(p.first_circle)} for p in worst_]}


def standoffs(rows):
    """Samples with a living enemy within 10 m: how many had a clear line, and how quiet each kind was."""
    near = sum(r["player"].near10_all for r in rows)
    clear = sum(r["player"].near10 for r in rows)
    quiet = sum(r["player"].quiet10_all for r in rows)
    quiet_clear = sum(r["player"].standoff for r in rows)
    return {"samples": near, "clear_line": clear, "clear_line_share": (clear / near) if near else None,
            "quiet_share_clear_line": (quiet_clear / clear) if clear else None,
            "lasting_share_clear_line": (sum(r["player"].standoff_long for r in rows) / clear) if clear else None,
            "quiet_share_no_proof_of_a_line": ((quiet - quiet_clear) / (near - clear)) if near > clear else None,
            "quiet_share_by_distance_alone": (quiet / near) if near else None}


# ---------------------------------------------------------- diversity engines
def agreement(counters):
    """(pairs that agree, pairs) within each counter of choices, added up."""
    same = sum(c * (c - 1) for k in counters for c in k.values())
    n = [sum(k.values()) for k in counters]
    return same, sum(x * (x - 1) for x in n)


def lift(same, other):
    return (same - other) / (1.0 - other) if same is not None and other is not None and other < 1.0 else None


# What two bots are compared by. "motive" and "job" are in recordings since 2026-12-24 (a dash before).
# The five ways of thinking are in the persona's profile since then too.
THINKS_BY = ("focus", "duel", "tempo", "pressure", "resources")
DECIDE_BY = ("archetype", "manner", "skill_band", "motive", "job") + THINKS_BY


def moments(analyzers):
    """Each moment by habit of mind: how often each act, and how often two of the opposite habits did something different."""
    all_of = defaultdict(Counter)
    for a in analyzers:
        for k, c in a.moments.items():
            all_of[k].update(c)
    out = {}
    for (m, h), c in sorted(all_of.items()):
        n = sum(c.values())
        out.setdefault(m, {"habits": {}, "opposites_differ": None})["habits"][h] = {"n": n, "share": {w: v / n for w, v in c.most_common()}}
    for m, d in out.items():
        ends = [v["share"] for h, v in d["habits"].items() if h not in ("Balanced", "Normal")]
        if len(ends) == 2:
            d["opposites_differ"] = 1.0 - sum(v * ends[1].get(w, 0.0) for w, v in ends[0].items())
    return out


def moments_markdown(mom):
    if not mom:
        return []
    L = ["### The same moment, by how a player thinks (told only)", "",
         "| Moment | Opposites differ | Habit | Times | What it did |", "|---|---|---|---|---|"]
    for m, d in mom.items():
        for i, (h, v) in enumerate(d["habits"].items()):
            L.append("| %s | %s | %s | %d | %s |" % (m if i == 0 else "", fmt(d["opposites_differ"], "share") if i == 0 and d["opposites_differ"] is not None else "",
                                                     h, v["n"], ", ".join("%s %s" % (w, fmt(x, "share")) for w, x in list(v["share"].items())[:4])))
    return L + [""]


def decisions(bot_rows, seed=1):
    """In the same situation, who does what (see "Decisions" at the top). Never graded."""
    out = {}
    for sit in DECIDE_S:
        made = [(r["player"].key, r["player"].info, c) for r in bot_rows for s, c, _t in r["player"].decisions if s == sit]
        total = Counter(c for _k, _i, c in made)
        res = {"choices": len(made), "bots": len({k for k, _i, _c in made}),
               "share": {c: n / len(made) for c, n in total.most_common()}, "by": {}, "lift": {}}

        def lifts(keys, labels, picks):
            """(same bot against others, same label against others with every pair of one bot's left out)."""
            all_same, all_pairs = agreement([Counter(picks)])
            per_bot, per_label = defaultdict(Counter), defaultdict(Counter)
            for k, l, c in zip(keys, labels, picks):
                per_bot[k][c] += 1
                per_label[l][c] += 1
            bs, bp = agreement(per_bot.values())
            ls, lp = agreement(per_label.values())
            rate = lambda a, b: a / b if b > 0 else None
            return (lift(rate(bs, bp), rate(all_same - bs, all_pairs - bp)),
                    lift(rate(ls - bs, lp - bp), rate(all_same - ls, all_pairs - lp)),
                    rate(bs, bp), rate(all_same - bs, all_pairs - bp))

        for field in DECIDE_BY:
            groups = defaultdict(Counter)
            for _k, info, c in made:
                groups[str(info.get(field))][c] += 1
            res["by"][field] = {g: {"n": sum(c.values()), "share": {k: v / sum(c.values()) for k, v in c.most_common(5)}}
                                for g, c in sorted(groups.items(), key=lambda x: -sum(x[1].values()))}
        if len(made) >= DECISIONS_MIN:
            rng = random.Random(seed)
            keys, picks = [k for k, _i, _c in made], [c for _k, _i, c in made]
            order = sorted(set(keys))
            for field in DECIDE_BY:
                labels = [str(i.get(field)) for _k, i, _c in made]
                of = dict(zip(keys, labels))
                bot, label, same, other = lifts(keys, labels, picks)
                if "bot" not in res["lift"]:
                    # shuffled over the choices: what a crowd with no habits at all would show
                    noise = []
                    for _ in range(SHUFFLES):
                        mixed = picks[:]
                        rng.shuffle(mixed)
                        noise.append(lifts(keys, labels, mixed)[0])
                    noise = [x for x in noise if x is not None]
                    res["lift"]["bot"] = {"lift": bot, "noise": st.pstdev(noise) if len(noise) > 1 else None,
                                          "same": same, "others": other}
                # shuffled over the bots: bots with habits of their own, whatever their label
                noise = []
                for _ in range(SHUFFLES):
                    mixed = [of[k] for k in order]
                    rng.shuffle(mixed)
                    new = dict(zip(order, mixed))
                    noise.append(lifts(keys, [new[k] for k in keys], picks)[1])
                noise = [x for x in noise if x is not None]
                res["lift"][field] = {"lift": label, "noise": st.pstdev(noise) if len(noise) > 1 else None}
        out[sit] = res
    return out


def fill_missing(vectors, names):
    """None -> the population median of that feature (contributes no variance)."""
    for k in names:
        have = [v[k] for v in vectors if v[k] is not None]
        pop = median(have) if have else 0.0
        for v in vectors:
            if v[k] is None:
                v[k] = pop


def fingerprint(bot_rows, min_life):
    """Leave one life out: is the nearest other life (z-scored) the same bot?"""
    lives = []
    cap = FINGERPRINT_MAX_LIVES_PER_BOT if len(bot_rows) > 64 else None
    for r in bot_rows:
        mine = [l for l in r["player"].lives if l.alive_s >= min_life]
        if cap and len(mine) > cap:      # big crowds: an even spread of each bot's lives, so it stays fast
            step = len(mine) / cap
            mine = [mine[int(k * step)] for k in range(cap)]
        for l in mine:
            lives.append((r["player"].key, life_features(l)))
    per = Counter(k for k, _ in lives)
    usable = [(k, v) for k, v in lives if per[k] >= 2]
    bots = len({k for k, _ in usable})
    if bots < 3 or len(usable) < 6:
        return {"accuracy": None, "chance": None, "kappa": None, "lives": len(usable), "bots": bots}
    vecs = [v for _, v in usable]
    fill_missing(vecs, LIFE_FEATURES)
    mean = {k: st.mean(v[k] for v in vecs) for k in LIFE_FEATURES}
    sd = {k: (st.pstdev([v[k] for v in vecs]) or 1.0) for k in LIFE_FEATURES}
    z = [[(v[k] - mean[k]) / sd[k] for k in LIFE_FEATURES] for v in vecs]
    keys = [k for k, _ in usable]
    hits = 0
    for i in range(len(z)):
        best, bk = None, None
        zi = z[i]
        for j in range(len(z)):
            if i == j:
                continue
            d = sum((a - b) ** 2 for a, b in zip(zi, z[j]))
            if best is None or d < best:
                best, bk = d, keys[j]
        hits += bk == keys[i]
    acc = hits / len(z)
    chance = st.mean((per[k] - 1) / (len(usable) - 1) for k in keys)
    kappa = (acc - chance) / (1 - chance) if chance < 1 else None
    return {"accuracy": acc, "chance": chance, "kappa": kappa, "lives": len(usable), "bots": bots}


def scaled_vectors(bot_rows, scales):
    vecs = [dict(r["features"]) for r in bot_rows]
    fill_missing(vecs, BOT_FEATURES)
    names = [k for k in BOT_FEATURES if isinstance(scales.get(k), (int, float)) and scales[k] > 0]
    return [[v[k] / scales[k] for k in names] for v in vecs], names


def clones(bot_rows, scales, radius):
    """Greedy single-linkage clusters of bots closer than `radius` (RMS scaled units)."""
    n = len(bot_rows)
    if n < 4:
        return {"max_share": None, "clusters": [], "bots": n}
    vecs, names = scaled_vectors(bot_rows, scales)
    k = len(names)
    parent = list(range(n))

    def find(i):
        while parent[i] != i:
            parent[i] = parent[parent[i]]
            i = parent[i]
        return i

    nn = []
    for i in range(n):
        best = None
        for j in range(n):
            if i == j:
                continue
            d = math.sqrt(sum((a - b) ** 2 for a, b in zip(vecs[i], vecs[j])) / k)
            if best is None or d < best:
                best = d
            if j > i and d < radius:
                parent[find(i)] = find(j)
        nn.append(best)
    groups = defaultdict(list)
    for i in range(n):
        groups[find(i)].append(i)
    big = sorted((g for g in groups.values() if len(g) >= 2), key=len, reverse=True)
    max_size = len(big[0]) if big else 0
    clusters = []
    for g in big:
        if len(g) < max(3, int(0.1 * n)) and g is not big[0]:
            continue
        clusters.append({"size": len(g), "share": len(g) / n,
                         "bots": [bot_rows[i]["player"].info.get("name") for i in g][:12],
                         "archetypes": dict(Counter(str(bot_rows[i]["player"].info.get("archetype")) for i in g))})
    return {"max_share": (max_size / n) if max_size >= 2 else 0.0, "clusters": clusters, "bots": n,
            "nearest_median": median(nn), "radius": radius, "features": names}


def separation(bot_rows, scales, pairs):
    """Bias-corrected distance between two persona groups' mean behaviour, in fixed human-scale units.

    d^2 = sum_f [(mA - mB)^2 - sA^2/nA - sB^2/nB] / k, each feature divided by its scale: an unbiased
    estimate of the squared centroid distance, ~0 for groups that only differ by chance (clones, or
    labels that do not change behaviour). d = sqrt(max(0, d^2)).
    """
    if not bot_rows:
        return {"min_d": None, "pairs": []}
    vecs, names = scaled_vectors(bot_rows, scales)
    k = len(names)
    res = []
    for a_spec, b_spec in pairs:
        A = [vecs[i] for i, r in enumerate(bot_rows) if match_label(r["player"].info, a_spec)]
        B = [vecs[i] for i, r in enumerate(bot_rows) if match_label(r["player"].info, b_spec)]
        row = {"a": a_spec, "b": b_spec, "n_a": len(A), "n_b": len(B), "d": None, "top": []}
        if len(A) >= 2 and len(B) >= 2:
            tot, per = 0.0, []
            for f in range(k):
                xa, xb = [v[f] for v in A], [v[f] for v in B]
                ma, mb = st.mean(xa), st.mean(xb)
                term = (ma - mb) ** 2 - st.variance(xa) / len(xa) - st.variance(xb) / len(xb)
                tot += term
                per.append((ma - mb, names[f]))
            row["d"] = math.sqrt(max(0.0, tot / k))
            row["top"] = ["%s %+.2f" % (nm, dv) for dv, nm in sorted(per, key=lambda x: -abs(x[0]))[:3]]
        res.append(row)
    ds = [r["d"] for r in res if r["d"] is not None]
    return {"min_d": min(ds) if ds else None, "pairs": res}


def niches(bot_rows, rules, rec_has_objectives):
    paces = [r["features"]["pace"] for r in bot_rows if r["features"]["pace"] is not None]
    pop_pace = median(paces) or 0.0
    counts, members = Counter(), defaultdict(list)
    for r in bot_rows:
        f = r["features"]
        eng = f["engage_dist"]
        got = set()
        if rec_has_objectives.get(r["player"].rec):
            # Where it fights once it has got there. Until 2026-12-25 the walk from the spawn counted too, and on a map
            # with a walk of 100 m no player could be one, however deep it stood in the objective.
            if r["att_near_median"] is not None and r["att_near_median"] < rules["rusher_obj_m"] \
                    and r["att_near_s"] * r["player_dt"] >= RUSHER_NEAR_S:
                got.add("rusher")
        elif eng is not None and eng < rules["rusher_engage_m"]:
            got.add("rusher")
        if eng is not None and rules["mid_low_m"] <= eng <= rules["mid_high_m"]:
            got.add("mid_rifle")
        if eng is not None and eng > rules["overwatch_m"]:
            got.add("overwatch_long")
        if (f["support"] or 0.0) >= rules["support_per_min"]:
            got.add("support_medic")
        if f["pace"] is not None and f["pace"] < rules["rookie_speed_ratio"] * pop_pace \
                and f["sprint"] < rules["rookie_sprint_max"]:
            got.add("cautious_rookie")
        for g in got:
            counts[g] += 1
            members[g].append(r["player"].info.get("name"))
    n = len(bot_rows)
    out = {}
    for name in NICHES:
        labelled = sum(1 for r in bot_rows if any(match_label(r["player"].info, s) for s in LABEL_NICHES[name]))
        out[name] = {"observed": counts[name], "share": (counts[name] / n) if n else None,
                     "labelled": labelled, "examples": members[name][:6]}
    return out


def outliers(bot_rows, per_bot, caps=None):
    """Per-bot bands: the bots with uncanny numbers, most extreme first."""
    found = []
    for r in bot_rows:
        p = r["player"]
        vals = {}
        if p.shots >= per_bot.get("bot_accuracy", {}).get("min_n", 30):
            vals["bot_accuracy"] = (p.hits / p.shots, p.first_hit)
        fs = sorted(p.first_shot)
        if len(fs) >= per_bot.get("bot_first_shot_median_s", {}).get("min_n", 3):
            vals["bot_first_shot_median_s"] = (median([x[0] for x in fs]), fs[0][1:])
        rt = sorted(p.reactions)
        if len(rt) >= per_bot.get("bot_hit_reaction_median_s", {}).get("min_n", 3):
            vals["bot_hit_reaction_median_s"] = (median([x[0] for x in rt]), rt[0][1:])
        m = r["merged"]
        if m.fire_n >= per_bot.get("bot_ads_combat_share", {}).get("min_n", 20) and \
                (caps is None or "aim" in caps.get(p.rec, ())):
            vals["bot_ads_combat_share"] = (m.ads_fire / m.fire_n, p.first_fire)
        if p.kills + p.deaths >= per_bot.get("bot_kd", {}).get("min_n", 5):
            vals["bot_kd"] = (p.kills / max(1, p.deaths), p.last_kill)
        flags, score = [], 0.0
        for k, (v, where) in vals.items():
            b = per_bot.get(k)
            g = grade(v, b)
            if g in ("WARN", "FAIL"):
                mg = margin(v, b) or 0.0
                score += (2.0 if g == "FAIL" else 1.0) + min(5.0, abs(mg))
                flags.append({"metric": k, "value": v, "grade": g, "where": where})
        if flags:
            found.append({"bot": p.info.get("name"), "slot": p.info.get("slot"), "recording": p.rec,
                          "archetype": p.info.get("archetype"), "skill": p.info.get("skill"),
                          "grade": worst(f["grade"] for f in flags), "score": score, "flags": flags,
                          "hits": {"bullet": p.hits, "splash": p.splash_hits, "other": p.other_hits, "shots": p.shots},
                          "turning_already": p.turning_already})
    found.sort(key=lambda o: (-GRADE_ORDER[o["grade"]], -o["score"]))
    return found


def group_table(bot_rows, field):
    groups = defaultdict(list)
    for r in bot_rows:
        groups[str(r["player"].info.get(field))].append(r)
    rows = []
    for g, rs in sorted(groups.items(), key=lambda x: -len(x[1])):
        f = lambda k: median([r["features"][k] for r in rs if r["features"][k] is not None])
        rows.append({"group": g, "n": len(rs), "engage_dist": f("engage_dist"), "speed": f("pace"),
                     "sprint": f("sprint"), "crouch": f("crouch"), "ads": f("ads"),
                     "attack_obj_dist": median([r["att_median"] for r in rs if r["att_median"] is not None]),
                     "kills_per_min": median([r["kills_per_alive_min"] for r in rs if r["kills_per_alive_min"] is not None]),
                     "kd": median([r["kd"] for r in rs]), "accuracy": f("accuracy"), "support_per_min": f("support")})
    return rows


# ------------------------------------------------------------------- audit
def find_recordings(paths):
    out = []
    for p in paths:
        if os.path.isdir(p):
            for root, _dirs, files in os.walk(p):
                out += [os.path.join(root, f) for f in sorted(files) if f.endswith(".bbrec")]
        else:
            out.append(p)
    return out


def load_baselines(path):
    with open(path) as f:
        b = json.load(f)
    b.setdefault("bands", {})
    b.setdefault("per_bot", {})
    b.setdefault("feature_scales", {})
    return b


def audit(paths, baselines_path, min_life=20.0, step_s=0.5, base="http://127.0.0.1:8777"):
    bl = load_baselines(baselines_path)
    files = find_recordings(paths)
    if not files:
        raise SystemExit("no .bbrec files found in %s" % " ".join(paths))
    recs, analyzers = [], []
    for i, path in enumerate(files):
        r = Recording(path, i, step_s)
        an = r.run()
        recs.append(r)
        analyzers.append(an)
    durations = [r.duration for r in recs]
    all_rows = []
    for r, an in zip(recs, analyzers):
        for p in an.players.values():
            row = player_row(p, r.duration)
            row["player_dt"] = an.dt
            all_rows.append(row)
    bots_all = [r for r in all_rows if r["player"].is_bot]
    bots = [r for r in bots_all if r["alive_s"] >= MIN_ALIVE_FOR_BOT_S]
    humans = [r for r in all_rows if not r["player"].is_bot and r["seated_s"] > 0]
    identities = {r["player"].info.get("identity") for r in humans}
    distinct_humans = len(identities)
    cohort_mode = "cohort" if distinct_humans >= 3 else ("informational" if distinct_humans else "none")

    pop = population_metrics(bots_all, analyzers, durations, for_bots=True)
    hum = population_metrics(humans, analyzers, durations, for_bots=False) if humans else {}
    fp = fingerprint(bots_all, min_life)
    scales = {k: v for k, v in bl["feature_scales"].items() if isinstance(v, (int, float))}
    radius = (bl.get("clone_radius") or {}).get("value", 0.3)
    cl = clones(bots, scales, radius)
    pairs = (bl.get("separation_pairs") or {}).get("pairs") or []
    sep = separation(bots, scales, pairs)
    rules = dict((bl.get("niche_rules") or {}))
    rules.pop("source", None)
    rec_obj = {an.rec: bool(an.objectives) for an in analyzers}
    ni = niches(bots, rules, rec_obj)
    ol = outliers(bots_all, bl["per_bot"], {an.rec: an.caps() for an in analyzers})

    values = {k: v for k, v in pop.items()}
    values["fingerprint_loo_accuracy"] = (fp["kappa"], fp["lives"])
    values["archetype_separation_d"] = (sep["min_d"], sum(1 for p_ in sep["pairs"] if p_["d"] is not None))
    values["clone_cluster_max_share"] = (cl["max_share"], cl["bots"])
    support_possible = any("support" in an.caps() for an in analyzers)
    for name, nd in ni.items():
        ok = bool(bots) and (name != "support_medic" or support_possible)
        values["niche_%s_share" % name] = (nd["share"] if ok else None, len(bots) if ok else 0)
        nd["possible"] = ok

    metrics = {}
    for key, band in bl["bands"].items():
        v, n, *short = values.get(key, (None, 0))
        # shown and never counted: a band marked so, and life lengths from recordings too short to grade
        told_only = bool(band.get("informational")) or bool(short)
        min_n = band.get("min_n", NICHE_MIN_BOTS if key.startswith("niche_") else DEFAULT_MIN_N.get(key, 1))
        g = grade(v, band) if (n or 0) >= min_n and not short else "N/A"
        if key == "kills_best_div_median" and v == 0:
            g = "N/A"      # nobody scored: nothing to compare
        h = hum.get(key, (None, 0))
        metrics[key] = {"value": v, "n": n, "grade": g, "group": band.get("group", "other"),
                        "unit": band.get("unit", ""), "source": band.get("source", "[guess]"),
                        "band": {k: band.get(k) for k in ("warn_low", "ok_low", "ok_high", "warn_high")},
                        "humans": h[0], "humans_n": h[1], "note": band.get("note", ""), "min_n": min_n,
                        "low_n": v is not None and (n or 0) < min_n, "informational": told_only}
        if band.get("measured") is not None:
            metrics[key]["measured"] = band["measured"]
    og = worst(o["grade"] for o in ol) if ol else ("PASS" if bots_all else "N/A")
    metrics["uncanny_outlier_bots"] = {
        "value": sum(1 for o in ol if o["grade"] == "FAIL"), "n": len(bots_all), "grade": og,
        "group": "tells", "unit": "bots", "source": "per_bot bands (%s)" % ", ".join(
            sorted({b.get("source", "[guess]") for b in bl["per_bot"].values()}) or ["[guess]"]),
        "band": {"warn_low": None, "ok_low": None, "ok_high": 0, "warn_high": 0},
        "humans": None, "humans_n": 0,
        "note": "bots outside a per-bot band: FAIL beyond a warn edge, WARN beyond an ok edge (count shown = FAIL bots)"}

    graded = [m for m in metrics.values() if m["grade"] in GRADE_ORDER and not m.get("informational")]
    pts = {"PASS": 1.0, "WARN": 0.5, "FAIL": 0.0}
    health = 100.0 * sum(pts[m["grade"]] for m in graded) / len(graded) if graded else None
    div = [m for m in graded if m["group"] in ("diversity", "niches")]
    diversity = 100.0 * sum(pts[m["grade"]] for m in div) / len(div) if div else None
    verdict = worst(m["grade"] for m in graded)

    rec_info = []
    for r, an in zip(recs, analyzers):
        nb = sum(1 for p in an.players.values() if p.is_bot)
        rec_info.append({"path": os.path.abspath(r.path), "map": r.header.get("map", {}).get("id"),
                         "title": r.header.get("title"), "duration_s": round(r.duration, 1),
                         "bots": nb, "people": sum(1 for p in an.players.values() if not p.is_bot),
                         "blocks": {str(k): v for k, v in sorted(r.blocks.items())},
                         "has_shot_events": an.has_shots, "has_thought": an.has_thought,
                         "objectives": len(an.objectives), "runtime_s": round(r.runtime_s, 2),
                         "capabilities": sorted(an.caps()),
                         "warnings": r.warnings[:5]})
    match_min = sum(durations) / 60.0
    bot_min = sum(r["seated_s"] for r in bots_all) / 60.0
    summary = {
        "schema": SCHEMA,
        "generated_utc": datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds"),
        "tool": "audit-population.py",
        "baselines": {"path": os.path.abspath(baselines_path), "name": bl.get("name")},
        "settings": {"min_life_s": min_life, "step_s": step_s, "min_alive_for_bot_s": MIN_ALIVE_FOR_BOT_S},
        "recordings": rec_info,
        "bots": len(bots_all), "bots_with_features": len(bots),
        "match_minutes": round(match_min, 2), "bot_minutes": round(bot_min, 2),
        "humans": {"distinct": distinct_humans, "mode": cohort_mode,
                   "label": {"cohort": "anonymized cohort (n=%d)" % distinct_humans,
                             "informational": "informational (n < 3 — never tune bots to a single player)",
                             "none": "no people in these recordings"}[cohort_mode],
                   "graded": False},
        "metrics": metrics,
        "fingerprint": fp,
        "clones": cl,
        "separation": sep,
        "niches": ni,
        "decisions": decisions(bots_all),
        "moments": moments(analyzers),
        "going_nowhere": going_nowhere(bots_all),
        "standoffs": {"bots": standoffs(bots_all), "people": standoffs(humans) if humans else None},
        "outliers": [dict(o, flags=[dict(f, where=list(f["where"]) if f["where"] else None) for f in o["flags"]])
                     for o in ol[:25]],
        "per_archetype": group_table(bots, "archetype"),
        "per_skill_band": group_table(bots, "skill_band"),
        "per_manner": group_table(bots, "manner"),
        "health_score": round(health, 1) if health is not None else None,
        "diversity_score": round(diversity, 1) if diversity is not None else None,
        "verdict": verdict,
        "counts": dict(Counter(m["grade"] for m in metrics.values())),
    }
    summary["_links"] = {"base": base}
    return summary


# ------------------------------------------------------------------ compare
def compare(prev, cur):
    rows = []
    keys = list(cur["metrics"]) + [k for k in prev.get("metrics", {}) if k not in cur["metrics"]]
    for k in keys:
        a, b = prev.get("metrics", {}).get(k), cur["metrics"].get(k)
        if a is None or b is None:
            rows.append({"metric": k, "before": a and a.get("value"), "after": b and b.get("value"),
                         "grade_before": a and a.get("grade"), "grade_after": b and b.get("grade"),
                         "status": "new" if a is None else "gone", "unit": (b or a).get("unit", "")})
            continue
        ga, gb = a.get("grade"), b.get("grade")
        status = "= STABLE"
        if ga in GRADE_ORDER and gb in GRADE_ORDER and ga != gb:
            status = "▲ IMPROVED" if GRADE_ORDER[gb] < GRADE_ORDER[ga] else "▼ REGRESSED"
        elif ga in GRADE_ORDER and gb in GRADE_ORDER:
            ma, mb = margin(a.get("value"), b.get("band")), margin(b.get("value"), b.get("band"))
            if ma is not None and mb is not None:
                if mb - ma > 0.1:
                    status = "▲ IMPROVED"
                elif mb - ma < -0.1:
                    status = "▼ REGRESSED"
        rows.append({"metric": k, "before": a.get("value"), "after": b.get("value"), "grade_before": ga,
                     "grade_after": gb, "status": status, "unit": b.get("unit", "")})
    alarms = []
    pc, cc = prev.get("clones") or {}, cur.get("clones") or {}
    if len(cc.get("clusters") or []) > len(pc.get("clusters") or []) or \
            (cc.get("max_share") or 0) > (pc.get("max_share") or 0) + 0.1:
        alarms.append("new clone cluster: largest now %s of bots (was %s)" % (
            fmt(cc.get("max_share"), "share"), fmt(pc.get("max_share"), "share")))
    for name, nd in (cur.get("niches") or {}).items():
        before = (prev.get("niches") or {}).get(name, {})
        if (before.get("observed") or 0) > 0 and (nd.get("observed") or 0) == 0:
            alarms.append("lost niche: %s (was %d bots, now 0)" % (name, before.get("observed")))
    return {"against": prev.get("_source_path"), "rows": rows, "alarms": alarms,
            "health_before": prev.get("health_score"), "health_after": cur.get("health_score"),
            "diversity_before": prev.get("diversity_score"), "diversity_after": cur.get("diversity_score"),
            "verdict_before": prev.get("verdict"), "verdict_after": cur.get("verdict")}


# ----------------------------------------------------------------- markdown
GROUP_TITLES = [("combat", "Combat & reaction"), ("survival", "Survival & tempo"),
                ("tells", "Uncanny tells"), ("teamplay", "Teamplay & Skill rails"),
                ("diversity", "Diversity & identifiability"), ("niches", "Niche coverage (observed behaviour)")]


def viewer_link(base, rec_path, where):
    if not where or where[0] is None:
        return ""
    t = where[0]
    rel = "/" + os.path.relpath(rec_path, SERVED) if rec_path.startswith(SERVED + os.sep) else rec_path
    at = ""
    if len(where) >= 3 and where[1] is not None:
        at = "&at=%.1f,%.1f" % (where[1], where[2])
    return " [t=%d:%02d](%s/%s/viewer/3d.html?file=%s&t=%.1f%s)" % (
        int(t) // 60, int(t) % 60, base, os.path.basename(REPO), rel, max(0.0, t - 2), at)


def compare_markdown(cmp):
    lines = ["## Before vs after", "",
             "Against `%s`: verdict %s → %s, health %s → %s, diversity %s → %s." % (
                 cmp.get("against") or "previous audit", cmp["verdict_before"], cmp["verdict_after"],
                 fmt(cmp["health_before"]), fmt(cmp["health_after"]),
                 fmt(cmp["diversity_before"]), fmt(cmp["diversity_after"])), ""]
    if cmp["alarms"]:
        lines += ["**Alarms:**", ""] + ["- %s" % a for a in cmp["alarms"]] + [""]
    lines += ["| Metric | Before | After | Grade | Change |", "|---|---|---|---|---|"]
    order = {"▼ REGRESSED": 0, "▲ IMPROVED": 1, "new": 2, "gone": 3, "= STABLE": 4}
    for r in sorted(cmp["rows"], key=lambda r: order.get(r["status"], 5)):
        lines.append("| %s | %s | %s | %s → %s | %s |" % (
            r["metric"], fmt(r["before"], r["unit"]), fmt(r["after"], r["unit"]),
            r["grade_before"], r["grade_after"], r["status"]))
    return lines + [""]


DECISION_TITLES = {"approach": "Coming up to an objective it attacks, nobody in view", "contact": "An enemy comes into view 15-35 m off",
                   "hurt": "Health falls under 40%"}


def decisions_markdown(dec):
    L = ["### Same situation, who does what (told only)", "",
         "Lift: how much more two choices agree when the same bot, or two bots of the same kind, made them (0 = no more than "
         "anyone's, 1 = always). Within about two noises of 0 it says nothing.", "",
         "| Situation | Choices | Bots | Same bot | Same archetype | Same manner | Same Skill band | Same motive | Same job | Same focus | Same duel | Same tempo | Same pressure | Same resources | Most chosen |", "|" + "---|" * 15]
    for sit, d in dec.items():
        cells = []
        for k in ("bot",) + DECIDE_BY:
            v = d["lift"].get(k)
            cells.append("–" if not v or v["lift"] is None else "%+.3f (noise %s)" % (v["lift"], "–" if v["noise"] is None else "%.3f" % v["noise"]))
        L.append("| %s | %d | %d | %s | %s |" % (DECISION_TITLES.get(sit, sit), d["choices"], d["bots"], " | ".join(cells),
                                                 ", ".join("%s %s" % (c, fmt(v, "share")) for c, v in list(d["share"].items())[:4]) or "–"))
    L.append("")
    for sit, d in dec.items():
        rows = [(g, v) for g, v in d["by"].get("archetype", {}).items() if v["n"] >= 5]
        if d["choices"] < DECISIONS_MIN or not rows:
            continue
        L += ["%s, by archetype:" % DECISION_TITLES.get(sit, sit), "", "| Archetype | Choices | What it chose |", "|---|---|---|"]
        L += ["| %s | %d | %s |" % (g, v["n"], ", ".join("%s %s" % (c, fmt(x, "share")) for c, x in v["share"].items())) for g, v in rows]
        L.append("")
    return L


def markdown(s, cmp=None):
    base = s["_links"]["base"]
    hm = s["humans"]
    L = ["# Population audit", "",
         "**Verdict: %s** · health %s/100 · diversity %s/100 · %d bots (%d with 60 s+ alive) over %d recording(s), "
         "%.1f match-minutes, %.1f bot-minutes." % (
             s["verdict"], fmt(s["health_score"]), fmt(s["diversity_score"]), s["bots"], s["bots_with_features"],
             len(s["recordings"]), s["match_minutes"], s["bot_minutes"]), "",
         "Baselines: `%s` (%s). Grades: PASS inside the ok band, WARN between an ok and a warn edge, FAIL beyond a "
         "warn edge; band shown as warn_low / ok_low–ok_high / warn_high. A triage tool: live play with people "
         "is the judge of feel." % (os.path.basename(s["baselines"]["path"]), s["baselines"]["name"]), "",
         "**People:** %s. The people column is never graded and no person gets a row: bots are compared with "
         "anonymized human bands, never fitted to a player." % hm["label"], ""]
    L += ["## Recordings", "", "| Recording | Map | Length | Bots | People | Blocks 15–22 | Shots | Read in |",
          "|---|---|---|---|---|---|---|---|"]
    for r in s["recordings"]:
        newer = ",".join(k for k in r["blocks"] if 15 <= int(k) <= 22) or "–"
        L.append("| %s | %s | %d:%02d | %d | %d | %s | %s | %.1f s |" % (
            os.path.basename(r["path"]), r["map"], int(r["duration_s"]) // 60, int(r["duration_s"]) % 60,
            r["bots"], r["people"], newer, "yes" if r["has_shot_events"] else "no", r["runtime_s"]))
        for w in r["warnings"]:
            L.append("|  ↳ warning: %s |||||||" % w)
    L.append("")
    hcol = "People (%s)" % ("cohort" if hm["mode"] == "cohort" else "informational")
    for g, title in GROUP_TITLES:
        rows = [(k, m) for k, m in s["metrics"].items() if m["group"] == g]
        if not rows:
            continue
        L += ["## %s" % title, "", "| Metric | Bots | n | Band | Grade | %s | Source |" % hcol,
              "|---|---|---|---|---|---|---|"]
        for k, m in rows:
            src = m["source"] + (" (measured %s)" % fmt(m["measured"], m["unit"]) if m.get("measured") is not None else "")
            hv = fmt(m["humans"], m["unit"]) if hm["mode"] != "none" and m["humans"] is not None else "–"
            gtxt = ("N/A (n < %d)" % m["min_n"]) if m.get("low_n") else m["grade"]
            if m.get("informational"):
                gtxt = "told only" + ("" if m["grade"] == "N/A" else ": " + m["grade"])
            L.append("| %s | %s | %s | %s | **%s** | %s | %s |" % (
                k, fmt(m["value"], m["unit"]), m["n"], band_text(m["band"], m["unit"]), gtxt, hv, src))
        L.append("")
        if g == "tells":
            for who, so in (s.get("standoffs") or {}).items():
                if so and so["samples"]:
                    L.append("- **Within 10 m of an enemy, %s:** %d samples, a clear line shown in %s of them. Quiet: %s with a "
                             "clear line (the standoff; %s with the enemy in clear view for %.1f s and more already, the rest only "
                             "just seen), %s without proof of one (walls, or nobody looking), %s by distance alone." % (
                                 who, so["samples"], fmt(so["clear_line_share"], "share"),
                                 fmt(so["quiet_share_clear_line"], "share"), fmt(so["lasting_share_clear_line"], "share"),
                                 STANDOFF_QUIET_S, fmt(so["quiet_share_no_proof_of_a_line"], "share"),
                                 fmt(so["quiet_share_by_distance_alone"], "share")))
            go = s.get("going_nowhere")
            if go:
                L.append("- **Circling:** %d loops of %g s in %s bot-minutes with no enemy in sight, %d of them going round, the rest to and fro. "
                         "By goal (round / to and fro): %s." % (go["loops"], CIRCLE_S, fmt(go["bot_minutes"]), go["round"], ", ".join(
                             "%s %d / %d" % (k, c.get("round", 0), c.get("to and fro", 0)) for k, c in list(go["by_goal"].items())[:8]) or "none"))
                for w in go["most_loops"][:3]:
                    L.append("  - most: %s (slot %s), %d loops, the first%s" % (
                        w["bot"], w["slot"], w["loops"], viewer_link(base, s["recordings"][w["recording"]]["path"], w["where"])))
                L.append("- **Stranded:** %s" % ("nobody." if not go["stranded"] else "%d bots, %.0f s in all." % (
                    len(go["stranded"]), sum(x["seconds"] for x in go["stranded"]))))
                for x in go["stranded"]:
                    a = x["stays"][0]
                    L.append("  - **%s** (slot %s) %.0f s, at (%.0f, %.0f), goal %s%s" % (
                        x["bot"], x["slot"], x["seconds"], a["x"], a["y"], a["goal"],
                        viewer_link(base, s["recordings"][x["recording"]]["path"], (a["t"], a["x"], a["y"]))))
                crews = go.get("idle_crews", [])
                L.append("- **Sat in a vehicle that went nowhere** (%g s and more within %g m, no person aboard, no shooting): %s" % (
                    CREW_S, CREW_M, "nobody." if not crews else "%d spells of %d bots, %.0f s in all." % (
                        len(crews), len({(c["recording"], c["slot"]) for c in crews}), sum(c["seconds"] for c in crews))))
                for c in crews[:10]:
                    L.append("  - **%s** (slot %s) %.0f s, goal %s, in vehicle %d at (%.0f, %.0f)%s" % (
                        c["bot"], c["slot"], c["seconds"], c["goal"], c["vehicle"], c["x"], c["y"],
                        viewer_link(base, s["recordings"][c["recording"]]["path"], (c["t"], c["x"], c["y"]))))
            L.append("")
            ol = s["outliers"]
            L += ["### Top uncanny outliers", ""]
            if not ol:
                L += ["- none outside the per-bot bands", ""]
            for o in ol[:5]:
                rec = s["recordings"][o["recording"]]["path"]
                parts = []
                for f in o["flags"]:
                    parts.append("%s %s (%s)%s" % (f["metric"].replace("bot_", ""), fmt(f["value"]), f["grade"],
                                                   viewer_link(base, rec, f["where"])))
                L.append("- **%s** %s (slot %s, %s, Skill %s): %s" % (
                    o["grade"], o["bot"], o["slot"], o["archetype"], fmt(o["skill"]), "; ".join(parts)))
            L.append("")
        if g == "diversity":
            fp, cl, sep = s["fingerprint"], s["clones"], s["separation"]
            L += ["- **Fingerprint:** nearest other life is the same bot %s of the time (chance %s, %d lives from %d bots)."
                  % (fmt(fp["accuracy"], "share"), fmt(fp["chance"], "share"), fp["lives"], fp["bots"])]
            if cl.get("clusters"):
                for c in cl["clusters"]:
                    L.append("- **Clone cluster:** %d bots (%s) play within %.2f human-scale units of each other: %s; archetypes %s"
                             % (c["size"], fmt(c["share"], "share"), cl["radius"], ", ".join(c["bots"]), c["archetypes"]))
            else:
                L.append("- **Clones:** no cluster of 3+ bots within %.2f human-scale units (median nearest neighbour %s)."
                         % (cl.get("radius") or 0, fmt(cl.get("nearest_median"))))
            L += ["", "| Persona pair | n | d | Most different |", "|---|---|---|---|"]
            for p in sep["pairs"]:
                L.append("| %s vs %s | %d / %d | %s | %s |" % (
                    p["a"], p["b"], p["n_a"], p["n_b"], fmt(p["d"]) if p["d"] is not None else "– (needs 2+ each)",
                    ", ".join(p["top"]) or "–"))
            L.append("")
        if g == "diversity":
            L += decisions_markdown(s.get("decisions") or {})
            L += moments_markdown(s.get("moments") or {})
        if g == "niches":
            L += ["| Niche | Observed | Share | Labelled for it | Examples |", "|---|---|---|---|---|"]
            for name, nd in s["niches"].items():
                note = " ⚠ label present, 0 observed" if nd["labelled"] and not nd["observed"] and nd.get("possible", True) else ""
                if not nd.get("possible", True):
                    note = " (N/A: no support gear or revives in these recordings)"
                L.append("| %s | %d | %s | %d%s | %s |" % (name, nd["observed"], fmt(nd["share"], "share"),
                                                            nd["labelled"], note, ", ".join(nd["examples"]) or "–"))
            L.append("")
    for title, key in (("Per archetype", "per_archetype"), ("Per Skill band", "per_skill_band"), ("Per manner", "per_manner")):
        L += ["## %s" % title, "",
              "| Group | n | Engage m | Pace m/s | Sprint | Crouch | ADS | Attack-obj m | Kills/min | K/D | Accuracy | Support/min |",
              "|---|---|---|---|---|---|---|---|---|---|---|---|"]
        for r in s[key]:
            L.append("| %s | %d | %s | %s | %s | %s | %s | %s | %s | %s | %s | %s |" % (
                r["group"], r["n"], fmt(r["engage_dist"]), fmt(r["speed"]), fmt(r["sprint"], "share"),
                fmt(r["crouch"], "share"), fmt(r["ads"], "share"), fmt(r["attack_obj_dist"]),
                fmt(r["kills_per_min"]), fmt(r["kd"]), fmt(r["accuracy"], "share"), fmt(r["support_per_min"])))
        L.append("")
    if cmp:
        L += compare_markdown(cmp)
    return "\n".join(L)


def clean_json(o):
    if isinstance(o, float):
        return None if (math.isinf(o) or math.isnan(o)) else round(o, 6)
    if isinstance(o, dict):
        return {k: clean_json(v) for k, v in o.items()}
    if isinstance(o, (list, tuple)):
        return [clean_json(v) for v in o]
    return o


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("recordings", nargs="+", help=".bbrec files or folders (searched recursively)")
    ap.add_argument("--baselines", default=DEFAULT_BASELINES, help="band file (default: baselines/human-bands-2010.json beside this script)")
    ap.add_argument("--out", help="write the Markdown report here (default: stdout)")
    ap.add_argument("--json", help="write the schema-versioned summary here")
    ap.add_argument("--compare", help="a previous --json summary to diff against")
    ap.add_argument("--min-life", type=float, default=20.0, help="seconds alive for a life to count in the fingerprint")
    ap.add_argument("--step", type=float, default=0.5, help="frame sampling, seconds (hit reactions use every frame)")
    ap.add_argument("--base", default="http://127.0.0.1:8777", help="where the folder holding the BotBrain checkout is served, for viewer links")
    ap.add_argument("--ci-exit", action="store_true", help="exit 1 when the verdict is FAIL")
    args = ap.parse_args(argv)
    s = audit(args.recordings, args.baselines, args.min_life, args.step, args.base)
    cmp = None
    if args.compare:
        with open(args.compare) as f:
            prev = json.load(f)
        prev["_source_path"] = args.compare
        cmp = compare(prev, s)
        s["compare"] = cmp
    text = markdown(s, cmp)
    if args.out:
        with open(args.out, "w") as f:
            f.write(text + "\n")
        print("verdict %s · health %s · diversity %s · %d bots · report %s" % (
            s["verdict"], fmt(s["health_score"]), fmt(s["diversity_score"]), s["bots"], args.out))
        for r in s["recordings"]:
            print("  %s: %d bots, %d:%02d, read in %.1f s" % (os.path.basename(r["path"]), r["bots"],
                                                             int(r["duration_s"]) // 60, int(r["duration_s"]) % 60,
                                                             r["runtime_s"]))
        bad = [(k, m) for k, m in s["metrics"].items() if m["grade"] in ("WARN", "FAIL")]
        for k, m in sorted(bad, key=lambda x: -GRADE_ORDER[x[1]["grade"]]):
            print("  %s %s = %s" % (m["grade"], k, fmt(m["value"], m["unit"])))
        if cmp:
            print("\n".join(compare_markdown(cmp)))
    else:
        print(text)
    if args.json:
        with open(args.json, "w") as f:
            json.dump(clean_json(s), f, indent=1)
            f.write("\n")
    if args.ci_exit:
        return 1 if s["verdict"] == "FAIL" else 0
    return 0


if __name__ == "__main__":
    sys.exit(main())
