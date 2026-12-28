#!/usr/bin/env python3
"""Tests for audit-population.py on synthetic recordings (no external data needed).

    python3 tools/test-audit-population.py [-v]

A small scripted
"lane" world writes real `.bbrec` files (the format of
BotBrain.Core/World.Recording.cs): every lane holds two bots of opposite
teams that walk up to their own engagement distance and trade fire, each
attacking an objective at its own offset. A bot's numbers (engagement
distance, speed, sprint, posture, aim, accuracy, reaction, first-shot
delay, look-backs, support) come from its spec, so each detector can be
handed a crowd with a known answer:

1. a cloned crowd -> clone cluster FAIL, identifiability low;
2. two aimbots among 20 normal bots -> named outliers with timestamps;
3. labels for five archetypes but nobody rushing or holding long range ->
   rusher and overwatch_long niches missing;
4. a healthy diverse crowd -> PASS, separation >= 0.4, no clone alarm;
5. one person camping at 80 m beside the healthy crowd -> the people column
   is informational (n < 3) and does not change the bots' grades;
6. --compare healthy vs collapsed -> REGRESSED rows; --ci-exit 1 on FAIL, 0 on PASS;
7. a real recording (AUDIT_SMOKE_BBREC, or a small one in the checkout) ->
   no crash, Markdown + JSON, timing printed;
8. blocks newer than the tool, and a file cut off mid-block;
9. a person quiet 6 m from an enemy is a standoff only with a clear line
   between the two; behind a wall it is counted apart and not graded;
10. a crowd's choices in the same situation: habits by archetype, habits of
   each bot's own, no habits and too few choices are told apart;
11. life lengths of a five-minute recording are shown, never graded;
12. damage by a grenade or a mine is told apart from bullets, and is no part
   of accuracy;
13. a hit on a player already turning toward the attacker times no reaction;
14. how near a player fights to an objective is told without its walk there.

Standard library only.
"""
import glob
import gzip
import importlib.util
import json
import math
import os
import random
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from collections import Counter
from types import SimpleNamespace

HERE = os.path.dirname(os.path.abspath(__file__))
TOOL = os.path.join(HERE, "audit-population.py")
_spec = importlib.util.spec_from_file_location("audit_population", TOOL)
ap = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(ap)

GOALS = ["None", "Engage", "Investigate", "GoZone", "Hold", "Roam", "Hunt", "Camp", "Objective", "Cover",
         "Assist", "Repair", "Mount", "Gun", "Ride", "Drive", "Charge", "Guard", "Resupply"]
ACTIONS = ["fire", "sprint", "reload", "interact", "use_item", "give_up", "aim", "crouch", "prone"]
G = {g: i for i, g in enumerate(GOALS)}
INTERACT = 1 << ACTIONS.index("interact")
VISIBLE = 2
ARCH = {n: i for i, n in enumerate(ap.PLAY_ARCHETYPES)}
CAST = {n: i for i, n in enumerate(ap.CASTS)}
LANE_GAP = 250.0
HITS_TO_KILL = 18
REGEN_PER_S = 0.0   # health back per second between fights
DAWDLE_P, DAWDLE_MEAN_S = 0.3, 50.0  # share of respawns that wait at home, for this long on average (exp., capped 90 s)
CARELESS_P = 0.2      # share of lives that walk in unaware (shot first)
EXPOSED_P, EXPOSED_X = 0.25, 4.0  # share of lives caught in the open, and how much more each hit on them counts
NOTICE_M = 32.0     # bots notice an enemy within max(D + 6, this)
HOME_BACK_M = 25.0


def bot(name, D, off, skill, archetype="Duelist", cast="Regular", manner="middle", lone_wolf=False,
        speed=3.6, sprint=0.4, crouch=0.15, prone=0.0, ads=0.7, acc=None, reaction=0.45, delay=1.0,
        lookback=12.0, stop_every=7.0, support=0.0, strafe=0.6, burst=(1.0, 1.2), work=False, hurt_goal=None):
    return dict(name=name, D=D, off=off, skill=skill, archetype=archetype, cast=cast, manner=manner,
                lone_wolf=lone_wolf, speed=speed, sprint=sprint, crouch=crouch, prone=prone, ads=ads,
                acc=(0.27 + 0.12 * skill) if acc is None else acc, reaction=reaction, delay=delay,
                lookback=lookback, stop_every=stop_every, support=support, strafe=strafe, burst=burst,
                work=work, hurt_goal=hurt_goal)


class SimBot:
    def __init__(self, spec, slot, team, lane_y, D, rng):
        self.s, self.slot, self.team, self.rng = spec, slot, team, rng
        self.eid = 100 + slot
        self.dir = 1.0 if team == 0 else -1.0
        self.fight = (150.0 - self.dir * D / 2.0, lane_y)
        self.home = (self.fight[0] - self.dir * HOME_BACK_M, lane_y)
        self.obj = (self.fight[0], lane_y + self.dir * spec["off"])   # the objective it attacks
        self.x, self.y = self.home
        self.yaw = 0.0 if team == 0 else math.pi
        self.health, self.alive, self.dead_until = 100, True, 0.0
        self.phase = "approach"
        self.notice_at = None
        self.aware = False
        self.turn_at = None
        self.fire_from = None
        self.posture = 0
        self.ads_burst = False
        self.next_shot = 0.0
        self.next_revive = rng.uniform(5, 30)
        self.firing = self.sprinting = self.working = False
        self.goal = G["Roam"]
        self.D = D
        self.phase_seed = rng.uniform(0, 100)
        self.dawdle_until = 0.0
        self.careless = False
        self.exposed = False

    def respawn(self, t):
        self.dawdle_until = t + (min(90.0, self.rng.expovariate(1.0 / DAWDLE_MEAN_S)) if self.rng.random() < DAWDLE_P else 0.0)
        self.careless = self.rng.random() < CARELESS_P
        self.exposed = self.rng.random() < EXPOSED_P
        self.x, self.y = self.home
        self.health, self.alive = 100, True
        self.phase, self.aware, self.notice_at, self.turn_at, self.fire_from = "approach", False, None, None, None
        self.yaw = 0.0 if self.team == 0 else math.pi


def lanes_for(specs):
    """Pair specs two by two (team 0, team 1) into lanes."""
    assert len(specs) % 2 == 0
    return [(specs[i], specs[i + 1]) for i in range(0, len(specs), 2)]


def write_fixture(path, specs, minutes=12.0, hz=20, seed=1, human=False, squad_size=6, neighbour=None):
    """neighbour: "seen" or "walled": a person of the other side stands 6 m from the first bot all match and never fires;
    that bot sees them, or does not (a wall between)."""
    rng = random.Random(seed)
    lanes = lanes_for(specs)
    bots, pairs = [], []
    for k, (sa, sb) in enumerate(lanes):
        D = (sa["D"] + sb["D"]) / 2.0
        ly = 100.0 + LANE_GAP * k
        a = SimBot(sa, len(bots), 0, ly, D, rng)
        b = SimBot(sb, len(bots) + 1, 1, ly, D, rng)
        bots += [a, b]
        pairs.append((a, b))
    partner = {}
    for a, b in pairs:
        partner[a.slot], partner[b.slot] = b, a
    hum = None
    if human:   # one person camping 80 m beside the first overwatch lane's team-0 bot
        ow = next((a for a, b in pairs if a.D > 45), pairs[0][0])
        hum = {"eid": 900, "x": ow.fight[0], "y": ow.fight[1] - 80.0, "yaw": math.pi / 2, "target": ow}
    near = None
    if neighbour:
        near = {"eid": 901, "of": bots[0]}
    height_m = LANE_GAP * len(lanes) + 200
    cell = 8.0
    W, H = int(400 / cell), int(height_m / cell)
    objectives = []
    for b_ in bots:
        objectives.append({"id": b_.slot, "primitive": "interact", "x": b_.obj[0], "y": b_.obj[1], "z": 0.0,
                           "radius": 2.5, "owner_team": 1 - b_.team, "progress": 1, "requires": [],
                           "attached_entity": 0, "locked": False, "squads": []})
    header = {"title": "fixture", "build": "test", "body_kind": "server_side", "tick_hz": hz, "world_id": 1,
              "seed": seed, "actions": ACTIONS, "items": [], "goals": GOALS,
              "track_states": ["Free", "Noticing", "Visible", "Lost"], "tiers": ["Full", "Reduced"],
              "map": {"id": "fixture_lanes", "hash": "0", "width": W, "height": H, "cell": cell,
                      "origin_x": 0.0, "origin_y": 0.0, "ground_low": 0, "ground_high": 1, "points": [],
                      "floors": False}}
    out = gzip.open(path, "wb", compresslevel=1)
    hb = json.dumps(header).encode()
    out.write(struct.pack("<IIi", ap.MAGIC, 1, len(hb)) + hb + bytes(W * H))

    def block(kind, payload):
        out.write(struct.pack("<Bi", kind, len(payload)) + payload)

    for b_ in bots:
        s = b_.s
        squad = (b_.slot // 2) % max(1, len(lanes) // max(1, squad_size))   # mixed squads
        agent = {"slot": b_.slot, "team": b_.team, "name": s["name"], "squad": squad, "party": -1,
                 "lone_wolf": s["lone_wolf"], "manner": s["manner"], "bot": True,
                 "persona": {"name": s["name"], "archetype": ARCH.get(s["archetype"], 0),
                             "style": s["archetype"].lower(), "cast": CAST.get(s["cast"], 0), "skill": s["skill"]}}
        block(1, json.dumps(agent).encode())
    block(2, json.dumps({"objectives": objectives}).encode())
    if hum:
        block(14, json.dumps({"entity": hum["eid"], "name": "camper", "account_id": "h1", "team": 1}).encode())
    if near:
        block(14, json.dumps({"entity": near["eid"], "name": "neighbour", "account_id": "h2", "team": 1}).encode())
    # newer optional blocks (barriers, lifecycle, traversal, concealment) and an unknown kind: skipped by length
    block(17, json.dumps({"tick": 0, "barriers": [], "states": [], "obstacles": []}).encode())
    block(18, json.dumps({"tick": 0, "phase": "live"}).encode())
    block(20, json.dumps({"tick": 0, "links": {"ladders": [], "vaults": []}}).encode())
    block(22, json.dumps({"tick": 0, "volumes": []}).encode())
    block(99, b"\x00\x01future block\xff")

    dt = 1.0 / hz
    frames = int(minutes * 60 * hz)
    for tick in range(frames):
        t = tick * dt
        events = []
        for b_ in bots:
            s, q = b_.s, partner[b_.slot]
            b_.firing = b_.sprinting = b_.working = False
            if not b_.alive:
                if t >= b_.dead_until:
                    b_.respawn(t)
                else:
                    continue
            dq = math.hypot(q.x - b_.x, q.y - b_.y) if q.alive else None
            if b_.phase in ("wait", "approach") and not b_.aware:
                b_.health = min(100, b_.health + REGEN_PER_S * dt)
            bearing_q = math.atan2(q.y - b_.y, q.x - b_.x)
            # awareness
            if q.alive and dq <= max(b_.D + 6.0, NOTICE_M):
                if b_.notice_at is None:
                    facing = ap.ang_diff_deg(b_.yaw, bearing_q) < 30.0 and not b_.careless
                    b_.notice_at = t + (s["delay"] if facing else 3.0)
                if not b_.aware and (t >= b_.notice_at or (b_.turn_at is not None and t >= b_.turn_at)):
                    b_.aware = True
                    b_.fire_from = t if b_.turn_at is None else t + 0.25
            else:
                b_.notice_at = None
                if not q.alive:
                    b_.aware, b_.turn_at = False, None
            # movement
            moving = None
            if b_.phase == "approach" and t < b_.dawdle_until and not b_.aware:
                b_.goal = G["Hold"]      # still at the spawn
            elif b_.phase == "approach":
                tx, ty = b_.fight
                d = math.hypot(tx - b_.x, ty - b_.y)
                if d < 0.6:
                    b_.phase = "fight" if q.alive else "wait"
                else:
                    paused = s["stop_every"] and ((t + b_.phase_seed) % s["stop_every"]) < 1.0
                    sprint = ((t + b_.phase_seed) % 6.0) < 6.0 * s["sprint"] and not b_.aware
                    v = 0.0 if paused else (6.0 if sprint else s["speed"])
                    step = min(d, v * dt)
                    b_.x += (tx - b_.x) / d * step
                    b_.y += (ty - b_.y) / d * step
                    b_.sprinting = sprint and v > 0
                    moving = math.atan2(ty - b_.y, tx - b_.x)
                b_.goal = G["Roam"]
            elif b_.phase in ("fight", "wait"):
                if not q.alive:
                    b_.phase = "wait"
                elif b_.phase == "wait" and b_.aware:
                    b_.phase = "fight"
                if b_.phase == "wait" and s["work"]:
                    tx, ty = b_.obj
                    d = math.hypot(tx - b_.x, ty - b_.y)
                    if d > 1.2:
                        step = min(d, s["speed"] * dt)
                        b_.x += (tx - b_.x) / d * step
                        b_.y += (ty - b_.y) / d * step
                        moving = math.atan2(ty - b_.y, tx - b_.x)
                    else:
                        b_.working = True
                    b_.goal = G["Objective"]
                elif b_.phase == "wait":
                    # between fights: shift along the lane's side, sprinting some of the time
                    fx, fy = b_.fight
                    side = fy + 6.0 * math.sin((t + b_.phase_seed) * 0.35)
                    d = abs(side - b_.y)
                    sprint = ((t + b_.phase_seed) % 5.0) < 5.0 * s["sprint"]
                    v = 6.0 if sprint else s["speed"]
                    step = min(d, v * dt)
                    if d > 0.05:
                        b_.y += math.copysign(step, side - b_.y)
                        b_.sprinting = sprint and step > 0.1 * v * dt
                    b_.goal = G["Hold"]
                else:
                    if b_.phase == "fight":
                        fx, fy = b_.fight
                        ny = fy + s["strafe"] * 1.5 * math.sin((t + b_.phase_seed) * 0.8)
                        nx = fx
                        b_.x, b_.y = b_.x + (nx - b_.x) * 0.2, b_.y + (ny - b_.y) * 0.2
                    b_.goal = G["Engage"] if b_.phase == "fight" else G["Hold"]
            # facing
            if b_.aware and q.alive:
                b_.yaw = bearing_q
            elif moving is not None:
                look_back = s["lookback"] and ((t + b_.phase_seed) % s["lookback"]) < 0.6
                b_.yaw = moving + (math.pi if look_back else 0.0)
            elif b_.phase == "wait":
                b_.yaw = (0.0 if b_.team == 0 else math.pi) + 2.2
            # posture: per 3 s block, in fight or wait
            if b_.phase in ("fight", "wait"):
                blk = int((t + b_.phase_seed) / 3.0)
                r = random.Random(b_.slot * 100003 + blk).random()
                b_.posture = 2 if r < s["prone"] else (1 if r < s["prone"] + s["crouch"] else 0)
            else:
                b_.posture = 0
            # fire
            if b_.aware and q.alive and b_.fire_from is not None and t >= b_.fire_from:
                on, off = s["burst"]
                ph = (t - b_.fire_from) % (on + off)
                if ph < on:
                    if ph < dt:
                        b_.ads_burst = rng.random() < s["ads"]
                    b_.firing = True
                    if t >= b_.next_shot:
                        b_.next_shot = t + 0.2
                        events.append((3, b_.eid, 0, 0, b_.x, b_.y, 0.0, 0.0))
                        if rng.random() < s["acc"]:
                            events.append((1, q.eid, b_.eid, 0, 0.0, 0.0, 0.0, 100.0 / HITS_TO_KILL))
                            q.health -= (EXPOSED_X if q.exposed else 1.0) * 100.0 / HITS_TO_KILL
                            if not q.aware and q.turn_at is None:
                                q.turn_at = t + q.s["reaction"]
                            if q.health <= 0:
                                q.health, q.alive, q.dead_until = 0, False, t + 8.0
                                q.phase = "dead"
                                b_.aware, b_.turn_at, b_.notice_at = False, None, None
                                b_.phase = "wait"
            if q.turn_at is not None and not q.aware and t >= q.turn_at and q.alive:
                q.aware = True
                q.yaw = math.atan2(b_.y - q.y, b_.x - q.x)
                q.fire_from = t + 0.25
            # support: revives of a teammate
            if s["support"] > 0 and t >= b_.next_revive:
                b_.next_revive = t + 60.0 / s["support"]
                mates = [m for m in bots if m.team == b_.team and m is not b_]
                if mates:
                    events.append((9, rng.choice(mates).eid, b_.eid, 0, b_.x, b_.y, 0.0, 0.0))
        # frame
        ents = []
        for b_ in bots:
            flags = 0
            if b_.alive:
                flags = 1
                flags |= 64 if b_.firing else 0
                flags |= 32 if (b_.firing and b_.ads_burst) else 0
                flags |= 128 if b_.sprinting else 0
                flags |= 8 if b_.posture == 1 else 0
                flags |= 16 if b_.posture == 2 else 0
            ents.append(struct.pack("<IBBHfffffB", b_.eid, 0, b_.team, flags, b_.x, b_.y, 0.0, b_.yaw, 0.0,
                                    max(1, min(255, int(math.ceil(b_.health)))) if b_.alive else 0))
        if hum:
            hf = 3
            hum_fire = (t % 6.0) < 1.0
            if hum_fire:
                hf |= 64 | 32
                if (tick % max(1, int(0.2 * hz))) == 0:
                    events.append((3, hum["eid"], 0, 0, hum["x"], hum["y"], 0.0, 0.0))
            tgt = hum["target"]
            hy = math.atan2(tgt.fight[1] - hum["y"], tgt.fight[0] - hum["x"])
            ents.append(struct.pack("<IBBHfffffB", hum["eid"], 0, 1, hf, hum["x"], hum["y"], 0.0, hy, 0.0, 100))
        if near:
            ents.append(struct.pack("<IBBHfffffB", near["eid"], 0, 1, 3, near["of"].x, near["of"].y - 6.0, 0.0, math.pi / 2, 0.0, 100))
        agents = []
        for b_ in bots:
            q = partner[b_.slot]
            if b_.s["hurt_goal"] and b_.alive and b_.health < 40:
                b_.goal = G[b_.s["hurt_goal"]]
            target = q.eid if (b_.aware and q.alive) else 0
            held = INTERACT if b_.working else 0
            head = struct.pack("<HIBBI", b_.slot, b_.eid, b_.goal, 0, target)
            rest = struct.pack("<hhhhIH", 0, 0, 0, 0, held, 30) + struct.pack("<fffffff", *([0.0] * 7))
            tracks = b""
            if b_.alive and b_.aware and q.alive:
                tracks = struct.pack("<IBfff", q.eid, VISIBLE, q.x, q.y, 0.0)
            if near and neighbour == "seen" and b_ is near["of"] and b_.alive:
                tracks += struct.pack("<IBfff", near["eid"], VISIBLE, b_.x, b_.y - 6.0, 0.0)
            agents.append(head + rest + struct.pack("<B", len(tracks) // 17) + tracks)
        payload = struct.pack("<II", tick, int(t * 1000)) + struct.pack("<H", len(ents)) + b"".join(ents) + \
            struct.pack("<H", len(agents)) + b"".join(agents)
        block(3, payload)
        if events:
            ev = b"".join(struct.pack("<BIIIffff", k, a, b, c, x, y, z, v) for k, a, b, c, x, y, z, v in events)
            block(4, struct.pack("<IH", tick, len(events)) + ev)
    out.close()
    return path


def write_scene(path, seconds, where, happens, hz=30, objective=None, health=lambda entity, t: 100, flags=lambda entity, t: 1, vehicles=lambda t: {}):
    """A small scene told frame by frame: where(t) gives {entity: (team, x, y, yaw_deg)}, happens(tick) the events of that
    tick as (kind, a, b, c, x, y, z, value). Entities 100 and up are bots, slot by slot; vehicles(t) gives {entity: (team, x, y)}."""
    header = {"title": "scene", "tick_hz": hz, "actions": ACTIONS, "items": [], "goals": GOALS,
              "map": {"id": "scene", "width": 50, "height": 50, "cell": 8.0, "origin_x": 0.0, "origin_y": 0.0, "points": [], "floors": False}}
    who = where(0.0)
    with gzip.open(path, "wb", compresslevel=1) as out:
        def block(kind, payload):
            out.write(struct.pack("<Bi", kind, len(payload)) + payload)
        hb = json.dumps(header).encode()
        out.write(struct.pack("<IIi", ap.MAGIC, 1, len(hb)) + hb + bytes(2500))
        for e, at in who.items():
            block(1, json.dumps({"slot": e - 100, "team": at[0], "name": "b%d" % e, "squad": 0, "party": -1, "bot": True,
                                 "persona": {"name": "b%d" % e, "archetype": 0, "cast": 0, "skill": 0.5}}).encode())
        if objective:
            block(2, json.dumps({"objectives": [dict({"id": 1, "primitive": "interact", "z": 0.0, "radius": 2.5, "owner_team": 1,
                                                      "progress": 1, "requires": [], "locked": False}, **objective)]}).encode())
        for tick in range(int(seconds * hz)):
            t = tick / hz
            now = where(t)
            ents = b"".join(struct.pack("<IBBHfffffB", e, 0, team, flags(e, t), x, y, 0.0, math.radians(yaw), 0.0, health(e, t)) for e, (team, x, y, yaw) in now.items())
            hulls = vehicles(t)
            ents += b"".join(struct.pack("<IBBHfffffB", e, 2, team, 1, x, y, 0.0, 0.0, 0.0, 254) for e, (team, x, y) in hulls.items())
            agents = b"".join(struct.pack("<HIBBI", e - 100, e, 0, 0, 0) + struct.pack("<hhhhIH", 0, 0, 0, 0, 0, 30) + struct.pack("<fffffff", *([0.0] * 7))
                              + b"\0" for e in now)
            block(3, struct.pack("<II", tick, int(t * 1000)) + struct.pack("<H", len(now) + len(hulls)) + ents + struct.pack("<H", len(now)) + agents)
            events = happens(tick)
            if events:
                block(4, struct.pack("<IH", tick, len(events)) + b"".join(struct.pack("<BIIIffff", *e) for e in events))
    return path


# ------------------------------------------------------------------ crowds
def healthy_specs(seed=7):
    """24 bots: rushers, overwatch, medics, cautious rookies and mid riflemen, each a little different."""
    r = random.Random(seed)
    j = lambda x, f=0.12: x * (1 + r.uniform(-f, f))
    S = []
    # rusher lanes (low Skill, they work the objective while waiting)
    for k in range(2):
        S.append(bot("Rush%dA" % k, j(8), j(4), -0.6 - 0.2 * k, archetype="Rusher", cast="Rusher", manner="rush",
                     speed=j(4.3 + 0.6 * k), sprint=0.6 - 0.2 * k, crouch=0.05 + 0.15 * k, ads=0.45 + 0.3 * k,
                     delay=j(0.8), work=True, burst=(1.0, 0.9), lookback=5.0 + 9.0 * k, strafe=0.3 + 0.9 * k))
        S.append(bot("Rush%dB" % k, j(8), j(4), -1.2 + 0.1 * k, archetype="Rusher", cast="Rusher", manner="rush",
                     speed=j(3.8 + 0.8 * k), sprint=0.35 + 0.3 * k, crouch=0.2 - 0.12 * k, ads=0.7 - 0.3 * k,
                     delay=j(0.9), work=True, burst=(1.0, 0.9), lookback=12.0 - 6.0 * k, stop_every=4.0 + 5.0 * k))
    # overwatch lanes
    for k in range(2):
        S.append(bot("Over%dA" % k, j(62), j(30), 1.1 - 0.3 * k, archetype="Camper", cast="Holder",
                     manner="hangback", speed=j(3.1), sprint=0.15, crouch=0.15, prone=0.15, ads=0.95,
                     delay=j(1.3), strafe=0.0, stop_every=5.0))
        S.append(bot("Over%dB" % k, j(62), j(30), -0.2 - 0.3 * k, archetype="Camper", cast="Holder",
                     manner="hangback", speed=j(3.0), sprint=0.12, crouch=0.2, prone=0.1, ads=0.9,
                     delay=j(1.4), strafe=0.0, stop_every=5.0))
    # medics (low Skill) against lone-wolf flankers (middle/high Skill)
    for k in range(4):
        S.append(bot("Medic%d" % k, j(24), j(22), -0.7 - 0.15 * k, archetype="Medic", speed=j(3.0), sprint=0.25,
                     crouch=0.25, ads=0.6, delay=j(1.1), support=1.2 + 0.2 * k, strafe=0.2))
        S.append(bot("Wolf%d" % k, j(30), j(26), 0.2 + 0.3 * k, archetype="Flanker", lone_wolf=True,
                     speed=j(4.0 + 0.35 * k), sprint=0.45 + 0.08 * k, crouch=0.02 + 0.04 * k, ads=0.6 + 0.1 * k,
                     delay=j(0.9), strafe=0.4 + 0.3 * k, lookback=4.0 + 3.0 * k, stop_every=5.0 + 2.0 * k,
                     burst=(1.0 + 0.2 * k, 1.2 - 0.15 * k)))
    # cautious rookies (low Skill) against duelists (high Skill)
    for k in range(2):
        S.append(bot("Rookie%d" % k, j(27), j(24), -1.0 - 0.2 * k, archetype="Casual", speed=j(1.25), sprint=0.0,
                     crouch=0.12, ads=0.35, delay=j(1.6), reaction=0.8, stop_every=4.0, lookback=0.0, strafe=0.1))
        S.append(bot("Duel%d" % k, j(27), j(24), 0.9 + 0.3 * k, archetype="Duelist", speed=j(3.8), sprint=0.4,
                     crouch=0.1, ads=0.85, delay=j(0.7), reaction=0.35, strafe=0.8, burst=(1.6, 0.7)))
    # mid riflemen
    for k in range(2):
        S.append(bot("Rifle%dA" % k, j(32), j(28), 0.6 + 0.2 * k, archetype="Breacher", speed=j(3.6), sprint=0.4,
                     crouch=0.18, ads=0.7, delay=j(1.0)))
        S.append(bot("Rifle%dB" % k, j(32), j(28), -0.3 + 0.1 * k, archetype="Wildcard", speed=j(3.4), sprint=0.35,
                     crouch=0.1, ads=0.65, delay=j(1.1), lookback=8.0))
    return S


def clone_specs():
    """24 bots labelled across five archetypes, all playing exactly alike."""
    arch = [("Rusher", "rush", "Rusher"), ("Camper", "hangback", "Holder"), ("Medic", "middle", "Regular"),
            ("Duelist", "middle", "Regular"), ("Casual", "middle", "Regular")]
    S = []
    for i in range(24):
        a, m, c = arch[i % 5]
        S.append(bot("Clone%02d" % i, 28, 20, (i % 7) / 3.0 - 1.0, archetype=a, manner=m, cast=c,
                     lone_wolf=(i % 4 == 0), acc=0.27, speed=3.5, sprint=0.4, crouch=0.1, ads=0.7, delay=1.0,
                     reaction=0.45, lookback=10.0, stop_every=7.0, strafe=0.5))
    return S


def outlier_specs():
    S = healthy_specs()[:20]
    S.append(bot("AimbotA", 30, 24, 0.2, archetype="Duelist", acc=0.95, reaction=0.05, delay=0.05, crouch=0.0,
                 ads=0.0, prone=0.0))
    S.append(bot("AimbotB", 30, 24, 0.1, archetype="Flanker", acc=0.95, reaction=0.05, delay=0.05, crouch=0.0,
                 ads=0.0, prone=0.0))
    return S


def no_niche_specs():
    """Labels claim rushers and overwatch, but everyone fights at 20-35 m, 20-30 m off the objective."""
    r = random.Random(3)
    arch = [("Rusher", "rush", "Rusher"), ("Camper", "hangback", "Holder"), ("Medic", "middle", "Regular"),
            ("Duelist", "middle", "Regular"), ("Flanker", "middle", "Regular")]
    S = []
    for i in range(24):
        a, m, c = arch[i % 5]
        S.append(bot("Mid%02d" % i, r.uniform(20, 35), r.uniform(20, 30), r.uniform(-1.2, 1.2), archetype=a,
                     manner=m, cast=c, speed=r.uniform(3.0, 4.5), sprint=r.uniform(0.2, 0.6),
                     crouch=r.uniform(0.05, 0.2), ads=r.uniform(0.5, 0.9), delay=r.uniform(0.7, 1.4),
                     lookback=r.uniform(6, 14), stop_every=r.uniform(5, 9)))
    return S


def read_json(path):
    with open(path) as f:
        return json.load(f)


# ------------------------------------------------------------------- tests
class BothLayouts(unittest.TestCase):
    """Protocol 1 recordings and older ones come out as the same rows (bbrec_layout.py)."""

    def test_kit(self):
        header = {"kit_catalog": [
            {"id": 1, "slot_kind": "weapon", "class": "rifle", "delivery": {"kind": "hitscan", "fire": "auto", "range_m": [5, 60]},
             "resource": {"kind": "ammo", "mag": 30, "reload_s": 2.4}, "effects": [{"kind": "damage"}]},
            {"id": 5, "slot_kind": "gear", "class": "thrown", "delivery": {"kind": "arc_throw", "blast_m": 8, "cast_s": 0.5},
             "resource": {"kind": "charges", "count": 2}, "effects": [{"kind": "damage", "targets": ["person"]}]},
            {"id": 6, "slot_kind": "gear", "class": "heal_tool", "delivery": {"kind": "ally", "reach_m": 2}, "resource": {"cooldown_s": 3},
             "effects": [{"kind": "heal", "share": 0.5, "duration_s": 4}, {"kind": "revive"}]},
            {"id": 7, "slot_kind": "gear", "class": "", "delivery": {"kind": "ground_aoe", "area_m": 7}, "effects": [{"kind": "resupply"}]},
            {"id": 50200, "slot_kind": "leader_ability", "effects": [{"kind": "damage"}], "leader": {"rank": 2}}]}
        gun, frag, medkit, crates = ap.bbrec_layout.flat_header(header)["items"]
        self.assertEqual((gun["class"], gun["mag"], gun["range_m"], gun.get("use"), gun.get("effects")), ("rifle", 30, [5, 60], None, None))
        self.assertEqual((frag["use"], frag["effects"], frag["targets"], frag["count"], frag["blast_m"], frag["use_s"]), ("throw", ["blast"], ["person"], 2, 8, 0.5))
        self.assertEqual((medkit["use"], medkit["effects"], medkit["heal_share"], medkit["effect_s"], medkit["cooldown_s"]), ("ally", ["heal", "revive"], 0.5, 4, 3))
        self.assertEqual((crates.get("use"), crates["effects"], crates["area_m"]), (None, ["resupply"], 7))
        old = {"items": [{"id": 1, "class": "rifle"}]}
        self.assertEqual(ap.bbrec_layout.flat_header(dict(old)), old)

    def test_goals(self):
        block = ap.bbrec_layout.flat_goals({"goals": [{"kind": "interact_target", "id": 3, "x": 1, "y": 2, "z": 0, "radius": 2, "owner_team": 1, "tool": "repair"},
                                                      {"kind": "score_race", "id": 9, "target": 50}, {"kind": "a_new_one", "id": 10}]})
        self.assertEqual([o["primitive"] for o in block["objectives"]], ["interact", "score_race", "a_new_one"])
        self.assertEqual((block["objectives"][0]["tool"], block["objectives"][0]["owner_team"], block["objectives"][0]["locked"]), ("repair", 1, False))
        self.assertEqual((block["objectives"][1]["x"], block["objectives"][1]["owner_team"], block["objectives"][1]["requires"]), (0, 255, []))
        old = {"objectives": [{"id": 1, "primitive": "carry"}]}
        self.assertEqual(ap.bbrec_layout.flat_goals(dict(old)), old)


class AuditTests(unittest.TestCase):
    tmp = None
    cache = {}

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.mkdtemp(prefix="audit-fixtures-")

    def fixture(self, name, specs, **kw):
        path = os.path.join(self.tmp, name + ".bbrec")
        if not os.path.exists(path):
            write_fixture(path, specs, **kw)
        return path

    def run_audit(self, name, specs, **kw):
        if name not in self.cache:
            path = self.fixture(name, specs, **kw)
            self.cache[name] = ap.audit([path], ap.DEFAULT_BASELINES)
        return self.cache[name]

    def show(self, s):
        return "\n".join("%s %s=%s" % (m["grade"], k, ap.fmt(m["value"], m["unit"]))
                         for k, m in s["metrics"].items() if m["grade"] != "PASS")

    # 1
    def test_1_cloned_crowd_fails_mode_collapse(self):
        s = self.run_audit("clones", clone_specs())
        m = s["metrics"]
        self.assertEqual(m["clone_cluster_max_share"]["grade"], "FAIL", self.show(s))
        self.assertGreaterEqual(m["clone_cluster_max_share"]["value"], 0.6)
        self.assertIn(m["fingerprint_loo_accuracy"]["grade"], ("FAIL", "WARN"), self.show(s))
        self.assertLess(m["fingerprint_loo_accuracy"]["value"], 0.25)
        self.assertEqual(m["archetype_separation_d"]["grade"], "FAIL", self.show(s))
        self.assertEqual(s["verdict"], "FAIL")
        md = ap.markdown(s)
        self.assertIn("Clone cluster", md)

    # 2
    def test_2_uncanny_outliers_are_named_with_timestamps(self):
        s = self.run_audit("outliers", outlier_specs())
        names = [o["bot"] for o in s["outliers"] if o["grade"] == "FAIL"]
        self.assertEqual(set(names[:2]), {"AimbotA", "AimbotB"}, s["outliers"][:4])
        self.assertEqual(set(names), {"AimbotA", "AimbotB"}, "only the aimbots FAIL: %s" % names)
        self.assertEqual(s["metrics"]["uncanny_outlier_bots"]["grade"], "FAIL")
        for o in s["outliers"][:2]:
            got = {f["metric"]: f for f in o["flags"]}
            self.assertIn("bot_accuracy", got)
            self.assertGreater(got["bot_accuracy"]["value"], 0.85)
            self.assertIn("bot_hit_reaction_median_s", got)
            self.assertLess(got["bot_hit_reaction_median_s"]["value"], 0.12)
            self.assertIn("bot_ads_combat_share", got)
            self.assertTrue(all(f["where"] and f["where"][0] is not None for f in o["flags"]))
        md = ap.markdown(s)
        self.assertIn("AimbotA", md)
        self.assertIn("3d.html?file=", md)
        self.assertIn("&t=", md)

    # 3
    def test_3_missing_niches_are_flagged_despite_labels(self):
        s = self.run_audit("noniche", no_niche_specs())
        m = s["metrics"]
        for niche in ("rusher", "overwatch_long"):
            self.assertIn(m["niche_%s_share" % niche]["grade"], ("WARN", "FAIL"), self.show(s))
            self.assertEqual(s["niches"][niche]["observed"], 0)
            self.assertGreater(s["niches"][niche]["labelled"], 0)
        self.assertIn("label present, 0 observed", ap.markdown(s))
        self.assertGreater(s["niches"]["mid_rifle"]["observed"], 20)

    # 4
    def test_4_healthy_diverse_crowd_passes(self):
        s = self.run_audit("healthy", healthy_specs())
        self.assertEqual(s["verdict"], "PASS", self.show(s))
        self.assertGreaterEqual(s["separation"]["min_d"], 0.4, s["separation"])
        self.assertEqual(s["metrics"]["clone_cluster_max_share"]["grade"], "PASS")
        self.assertLessEqual(s["clones"]["max_share"], 0.15)
        self.assertFalse([c for c in s["clones"]["clusters"] if c["size"] >= 4], s["clones"]["clusters"])
        self.assertEqual(s["outliers"], [], s["outliers"][:3])
        for n in ap.NICHES:
            self.assertGreater(s["niches"][n]["observed"], 0, n)
        graded = [k for k, m in s["metrics"].items() if m["grade"] in ap.GRADE_ORDER]
        self.assertGreaterEqual(len(graded), 25, "the fixture should exercise most bands")

    # 5
    def test_5_single_human_is_informational_and_never_grades_bots(self):
        healthy = self.run_audit("healthy", healthy_specs())
        s = self.run_audit("human", healthy_specs(), human=True)
        self.assertEqual(s["humans"]["distinct"], 1)
        self.assertEqual(s["humans"]["mode"], "informational")
        self.assertIn("never tune bots to a single player", s["humans"]["label"])
        self.assertFalse(s["humans"]["graded"])
        self.assertEqual(s["verdict"], "PASS", self.show(s))
        # the person engages at ~80 m, far outside the bots' p50, yet no bot grade moves
        self.assertGreater(s["metrics"]["engagement_dist_p50_m"]["humans"], 70)
        for k, m in s["metrics"].items():
            self.assertEqual(m["grade"], healthy["metrics"][k]["grade"], k)
        md = ap.markdown(s)
        self.assertIn("informational (n < 3", md)
        self.assertNotIn("camper", md)          # no person is named
        js = json.dumps(ap.clean_json(s))
        self.assertNotIn("camper", js)
        self.assertNotIn("acct:h1", js)

    # 6
    def test_6_compare_marks_regressions_and_ci_exit_codes(self):
        healthy = self.fixture("healthy", healthy_specs())
        clones = self.fixture("clones", clone_specs())
        jh = os.path.join(self.tmp, "healthy.json")
        jc = os.path.join(self.tmp, "clones.json")
        base = [sys.executable, TOOL, "--out", os.devnull]
        r1 = subprocess.run(base + [healthy, "--json", jh, "--ci-exit"], capture_output=True, text=True)
        self.assertEqual(r1.returncode, 0, r1.stdout + r1.stderr)
        r2 = subprocess.run(base + [clones, "--json", jc, "--compare", jh, "--ci-exit"], capture_output=True, text=True)
        self.assertEqual(r2.returncode, 1, r2.stdout + r2.stderr)
        self.assertIn("▼ REGRESSED", r2.stdout)
        self.assertIn("new clone cluster", r2.stdout)
        cur = read_json(jc)
        self.assertEqual(cur["schema"], ap.SCHEMA)
        reg = {r["metric"] for r in cur["compare"]["rows"] if r["status"] == "▼ REGRESSED"}
        self.assertTrue({"clone_cluster_max_share", "archetype_separation_d"} <= reg, reg)
        self.assertTrue(any("lost niche" in a for a in cur["compare"]["alarms"]), cur["compare"]["alarms"])
        # and back again: improvements
        r3 = subprocess.run(base + [healthy, "--compare", jc], capture_output=True, text=True)
        self.assertEqual(r3.returncode, 0)
        self.assertIn("▲ IMPROVED", r3.stdout)

    # 8
    def test_8_newer_and_unknown_blocks_and_a_truncated_file(self):
        path = self.fixture("healthy", healthy_specs())
        s = self.run_audit("healthy", healthy_specs())
        blocks = s["recordings"][0]["blocks"]
        for k in ("17", "18", "20", "22", "99"):
            self.assertIn(k, blocks)
        self.assertEqual(s["recordings"][0]["warnings"], [])
        # a match still being written: the gzip stream ends mid-block
        with gzip.open(path, "rb") as f:
            raw = f.read()
        cut = os.path.join(self.tmp, "cut.bbrec")
        with open(cut, "wb") as f:
            f.write(gzip.compress(raw)[: len(gzip.compress(raw)) * 2 // 3])
        t = ap.audit([cut], ap.DEFAULT_BASELINES)
        self.assertTrue(t["recordings"][0]["warnings"], "a cut file says so")
        self.assertGreater(t["recordings"][0]["duration_s"], 100)
        self.assertEqual(t["bots"], 24)

    # 9
    def test_9_a_wall_between_is_no_standoff(self):
        seen = self.run_audit("neighbour-seen", healthy_specs()[:12], minutes=6.0, neighbour="seen")["standoffs"]["people"]
        s = self.run_audit("neighbour-walled", healthy_specs()[:12], minutes=6.0, neighbour="walled")
        walled = s["standoffs"]["people"]
        self.assertGreater(seen["samples"], 200)
        self.assertEqual(seen["clear_line"], seen["samples"])
        self.assertGreater(seen["quiet_share_clear_line"], 0.3)
        self.assertGreater(seen["lasting_share_clear_line"], 0.3)      # they stand there for minutes
        self.assertLess(seen["lasting_share_clear_line"], seen["quiet_share_clear_line"])      # but nothing is lasting as it begins
        # the same two, the same distance, a wall between: nothing is held against the person, and it is still told
        self.assertGreater(walled["samples"], 200)
        self.assertEqual(walled["clear_line"], 0)
        self.assertGreater(walled["quiet_share_by_distance_alone"], 0.3)
        self.assertGreater(walled["quiet_share_no_proof_of_a_line"], 0.3)
        self.assertIsNone(s["metrics"]["standoff_10m_share"].get("humans"))
        self.assertIn("Within 10 m of an enemy, people", ap.markdown(s))

    # 10
    @staticmethod
    def choosers(pick, bots=40, each=8, seed=5):
        """Rows as bot_row() makes them, of bots who chose pick(rng, bot, archetype) each time they were hurt."""
        rng = random.Random(seed)
        rows = []
        for i in range(bots):
            arch = ("Rusher", "Camper", "Medic", "Duelist")[i % 4]
            p = SimpleNamespace(key="b%d" % i, info={"archetype": arch, "manner": "middle", "skill_band": "mid"},
                                decisions=[("hurt", pick(rng, i, arch), 10.0 * k) for k in range(each)])
            rows.append({"player": p})
        return rows

    def test_10_who_chooses_what_in_the_same_situation(self):
        goals = ["Cover", "Engage:Plain", "Engage:Charge", "Objective"]
        lift = lambda pick, **kw: ap.decisions(self.choosers(pick, **kw))["hurt"]["lift"]
        # the archetype decides
        by_kind = lift(lambda r, i, a: {"Rusher": "Engage:Charge", "Camper": "Cover", "Medic": "Cover", "Duelist": "Engage:Plain"}[a])
        self.assertGreater(by_kind["archetype"]["lift"], 0.6)
        self.assertGreater(by_kind["archetype"]["lift"], 5 * by_kind["archetype"]["noise"])
        # every bot has its own habit, whatever its label says
        habit = random.Random(2)
        own = [habit.choice(goals) for _ in range(40)]
        by_bot = lift(lambda r, i, a: own[i] if r.random() < 0.9 else r.choice(goals))
        self.assertGreater(by_bot["bot"]["lift"], 0.5)
        self.assertLess(abs(by_bot["archetype"]["lift"]), 3 * by_bot["archetype"]["noise"])
        # few bots who chose often, each with a habit nobody else has: a bot agreeing with itself is not its archetype's doing
        few = lift(lambda r, i, a: "habit %d" % i, bots=16, each=20)
        self.assertGreater(few["bot"]["lift"], 0.99)
        self.assertLess(few["archetype"]["lift"], 0.01)
        # nobody has any
        dice = lift(lambda r, i, a: r.choice(goals))
        for k in ("bot", "archetype"):
            self.assertLess(abs(dice[k]["lift"]), 3 * dice[k]["noise"], k)
        # too few to say
        self.assertEqual(lift(lambda r, i, a: "Cover", bots=4, each=3), {})

    def test_10b_the_situations_are_found_in_a_recording(self):
        specs = healthy_specs()
        for x in specs:
            x["hurt_goal"] = "Cover" if x["archetype"] in ("Medic", "Camper", "Casual") else "Hunt"
        s = self.run_audit("hurt-habits", specs)
        hurt = s["decisions"]["hurt"]
        self.assertGreater(hurt["choices"], 60)
        for a, c in (("Medic", "Cover"), ("Camper", "Cover"), ("Duelist", "Hunt"), ("Flanker", "Hunt")):
            self.assertGreater(hurt["by"]["archetype"][a]["share"].get(c, 0), 0.8, (a, hurt["by"]["archetype"][a]))
        self.assertGreater(hurt["lift"]["archetype"]["lift"], 0.4)
        self.assertGreater(s["decisions"]["contact"]["choices"], 30)
        self.assertGreater(s["decisions"]["contact"]["share"]["Engage"], 0.5)
        self.assertIn("Same situation, who does what", ap.markdown(s))
        # told, never graded: neither it nor the whole-match fingerprint moves the verdict
        self.assertNotIn("decisions", s["metrics"])
        self.assertTrue(s["metrics"]["fingerprint_loo_accuracy"]["informational"])

    # 11
    def test_10c_the_same_moment_by_how_a_player_thinks(self):
        an = lambda rows: type("A", (), {"moments": self.told(rows)})()
        m = ap.moments([an([("Doorway: Baiter", "waited", 3), ("Doorway: EntryFragger", "went first", 4), ("Doorway: Balanced", "slowed", 2)]),
                        an([("Doorway: Baiter", "went first", 1), ("AfterAKill: Normal", "reloaded", 1)])])
        self.assertEqual(m["Doorway"]["habits"]["Baiter"]["n"], 4)
        self.assertAlmostEqual(m["Doorway"]["opposites_differ"], 0.75)
        self.assertIsNone(m["AfterAKill"]["opposites_differ"])   # only one of the two ends was there
        self.assertIn("| Doorway | 75.0% |", "\n".join(ap.moments_markdown(m)))
        self.assertEqual(ap.moments_markdown({}), [])

    @staticmethod
    def told(rows):
        a = type("A", (), {"moments": ap.defaultdict(ap.Counter)})()
        for note, value, times in rows:
            for _ in range(times):
                ap.Analyzer.on_moment(a, {"what": "choice", "note": note, "value": value})
        ap.Analyzer.on_moment(a, {"what": "tell", "value": "startle"})
        return a.moments

    def test_11_a_short_recording_tells_life_lengths_and_grades_none(self):
        s = self.run_audit("short", healthy_specs(), minutes=5.0)
        full = self.run_audit("healthy", healthy_specs())["metrics"]
        for q in ("p10", "p50"):
            m = s["metrics"]["life_length_%s_s" % q]
            self.assertEqual(m["grade"], "N/A")
            self.assertTrue(m["informational"])
            self.assertIsNotNone(m["value"], q)
            self.assertNotEqual(full["life_length_%s_s" % q]["grade"], "N/A")
            self.assertFalse(full["life_length_%s_s" % q]["informational"])
        # lives the end cut off count as "at least this long"
        self.assertEqual(ap.survival_percentile([10, 20, 30], [], .5), 20)
        self.assertEqual(ap.survival_percentile([10, 20, 30], [25, 40, 50], .5), 30)
        self.assertEqual(ap.survival_percentile([10], [5, 20, 20], .1), 10)
        self.assertIsNone(ap.survival_percentile([10], [5, 20, 20], .5))

    # 12
    def scene(self, name, *a, **kw):
        r = ap.Recording(write_scene(os.path.join(self.tmp, name + ".bbrec"), *a, **kw), 0, 0.5)
        return {p.info["slot"]: p for p in r.run().players.values() if p.info.get("slot") is not None}

    def test_12_a_blast_and_a_mine_are_no_bullets(self):
        shot, damage, blast = 3, 1, 4

        def happens(tick):
            if tick < 300 and tick % 10 == 0:      # 30 shots, every third a hit
                return [(shot, 100, 0, 0, 0.0, 0.0, 0.0, 0.0)] + ([(damage, 101, 100, 0, 0.0, 0.0, 0.0, 5.0)] if tick % 30 == 0 else [])
            if tick == 305:                        # a grenade among four, the explosion told after its damage
                return [(damage, v, 100, 0, 0.0, 0.0, 0.0, 40.0) for v in (101, 102, 103, 104)] + [(blast, 100, 0, 7, 40.0, 10.0, 0.0, 8.0)]
            if tick == 500:                        # a mine, long after its last shot
                return [(damage, 101, 100, 0, 0.0, 0.0, 0.0, 90.0)]
            return []
        players = self.scene("splash", 20, lambda t: {100: (0, 10.0, 10.0, 0.0), **{100 + i: (1, 40.0 + i, 10.0, 180.0) for i in (1, 2, 3, 4)}}, happens)
        p = players[0]
        self.assertEqual((p.shots, p.hits, p.splash_hits, p.other_hits), (30, 10, 4, 1))

    def test_13_already_turning_is_no_reaction(self):
        # Hit from the north three times: standing with its back to it, on its way round to it, and on its way round away from it.
        def yaw(t):
            if t < 5:
                return -90.0 if t < 1.4 else min(90.0, -90.0 + 600 * (t - 1.4))      # hit at 1 s, turns 0.4 s later
            if t < 10:
                return -90.0 if t < 6 else min(90.0, -90.0 + 120 * (t - 6))          # turning from 6 s, hit at 6.95 s, within 30 degrees at 7 s
            return -40.0 if t < 11 else (-40.0 - 60 * (t - 11) if t < 11.5 else min(90.0, -70.0 + 600 * (t - 11.5)))   # hit at 11.4 s, looks away till 11.5 s
        players = self.scene("turning", 15, lambda t: {100: (0, 50.0, 50.0, yaw(t)), 101: (1, 50.0, 90.0, -90.0)},
                                lambda tick: [(3, 101, 0, 0, 50.0, 90.0, 0.0, 0.0), (1, 100, 101, 0, 0.0, 1.0, 0.0, 5.0)] if tick in (30, 209, 342) else [])
        p = players[0]
        self.assertEqual(p.turning_already, 1)
        times = sorted(r[0] for r in p.reactions)
        self.assertEqual(len(times), 2, times)
        self.assertGreater(times[0], 0.1)
        self.assertAlmostEqual(times[1], 0.65, delta=0.1)

    def test_14_a_rusher_is_told_by_where_it_fights_not_by_its_walk(self):
        def stands(near):
            return lambda t: {100: (0, max(200.0 + near, 390.0 - 2.0 * t), 100.0, 180.0), 101: (1, 20.0, 380.0, 0.0)}
        for near, rusher in ((6.0, True), (40.0, False)):
            players = self.scene("walk%d" % near, 150, stands(near), lambda tick: [], hz=4, objective={"x": 200.0, "y": 100.0})
            row = ap.player_row(players[0], 150.0)
            self.assertGreater(row["att_median"], 15.0)
            self.assertGreater(row["att_near_s"], 40)
            self.assertEqual(row["att_near_median"] < 15.0, rusher, row["att_near_median"])

    def test_15_circling_and_standing_stranded(self):
        fires = lambda tick: [(3, 104, 0, 0, 0.0, 0.0, 0.0, 0.0)] if tick % 20 == 0 else []

        def where(t):
            loop = 2 * math.pi * t / 2.8                                      # once round a 1 m circle in 2.8 s
            return {100: (0, 50 + math.cos(loop), 50 + math.sin(loop), math.degrees(loop) + 90),      # circles
                    101: (0, 100 + 3.5 * math.sin(2 * math.pi * t / 3), 50.0, 0.0),                    # paces to and fro
                    102: (0, 150.0, 50.0, 10.0),                                                      # left on a roof
                    103: (0, 200.0, 50.0, 25 * t),                                                    # a guard, looking about
                    105: (0, 10 + 4 * t, 90.0, 0.0)}                                                  # goes somewhere
        players = self.scene("nowhere", 60, where, fires, hz=10)
        loops = {s: Counter(kind for (_g, kind), n in p.circles.items() for _ in range(n)) for s, p in players.items()}
        self.assertGreater(loops[0]["round"], 10, loops)
        self.assertGreater(loops[1]["to and fro"], 10, loops)
        for quiet in (2, 3, 5):
            self.assertEqual(sum(loops[quiet].values()), 0, loops)
        self.assertEqual([s for s, p in players.items() if p.stranded], [2])
        t0, seconds, x, y, _goal = players[2].stranded[0]
        self.assertLess(t0, 1.0)
        self.assertGreater(seconds, 55)
        self.assertEqual((round(x), round(y)), (150, 50))

    def test_16_a_death_or_a_ride_ends_the_stay(self):
        an = ap.Analyzer(0, "x", {"goals": ["Objective"], "actions": ["interact"]}, 0.5)
        p = ap.Player("k", 0, True, {})

        def stay(t0, t1, flags=1, held=0):
            for i in range(int((t1 - t0) * 2)):
                an.on_feet(p, t0 + i / 2, (1, 0, 0, flags, 5.0, 5.0, 0.0, 0.0, 0.0, 100), "Objective", held, None)
        stay(0, 25)
        an.end_life(p, 25, True)
        stay(30, 55)
        stay(55, 90, flags=1 | 512)       # aboard a vehicle
        stay(90, 130, held=1)             # at work
        an.end_life(p, 130, True)
        self.assertEqual(p.stranded, [])
        stay(200, 240)
        an.end_life(p, 240, True)
        self.assertEqual(len(p.stranded), 1)

    def test_17_up_at_health_0_is_up(self):
        # Stops for 4 s and is left a sliver of health, told as 0; then runs on: neither dead nor left standing.
        players = self.scene("sliver", 60, lambda t: {100: (0, 50.0 + 4 * max(0.0, t - 4), 50.0, 0.0), 101: (1, 300.0, 300.0, 0.0)}, lambda tick: [],
                             health=lambda e, t: 0 if e == 100 and 2 <= t < 50 else 100)
        self.assertEqual((players[0].deaths, players[0].stranded), (0, []))

    def test_18_who_lies_downed_is_not_left_standing(self):
        players = self.scene("downed", 60, lambda t: {100: (0, 50.0, 50.0, 0.0), 101: (1, 300.0, 300.0, 0.0)}, lambda tick: [],
                             health=lambda e, t: 0 if e == 100 and 15 <= t < 50 else 100, flags=lambda e, t: 4 if e == 100 and 15 <= t < 50 else 1)
        self.assertEqual((players[0].deaths, players[0].stranded), (1, []))

    def test_19_a_crew_that_sits_in_a_vehicle_going_nowhere(self):
        def hulls(t):
            return {900: (0, 50.0 + 10 * min(t, 5), 50.0),                    # drives 50 m, then stands for good
                    901: (0, 200.0 + 3 * t, 100.0),                           # under way all the while
                    902: (0, 300.0, 300.0),                                   # a mounted gun: it never moves
                    903: (0, 50.0 + 10 * min(t, 5), 200.0),
                    904: (0, 50.0 + 10 * min(t, 5), 250.0),                   # so has this one's, told by its shots alone
                    905: (0, 50.0 + 10 * min(t, 5), 280.0)}                   # this one's fires once, and then never again
        # 903 stands too, but its gunner has something to shoot at
        inside = {100: 900, 101: 901, 102: 902, 103: 903, 104: 900, 106: 904, 107: 905}

        def shots(tick):
            return [(3, e, 0, 0, 0.0, 0.0, 0.0, 0.0) for e, now in ((106, tick % 300 == 0), (107, tick == 200)) if now]

        def where(t):
            h = hulls(t)
            return {**{e: h[v] + (0.0,) for e, v in inside.items()}, 105: (0, 100.0, 53.0, 0.0)}      # 105 stands beside it, on foot
        players = self.scene("crew", 120, where, shots, hz=10, vehicles=hulls,
                             flags=lambda e, t: 1 | (0 if e == 105 or e == 104 and t > 40 else 512) | (64 if e == 103 and int(t) % 20 == 0 else 0))
        sat = {s: ap.idle_seats(p) for s, p in players.items()}
        self.assertEqual([s for s, v in sat.items() if v], [0, 7], sat)                                  # 104 got out after 35 s of it
        _t0, seconds, vehicle, x, y, _goal = sat[0][0]
        self.assertEqual((vehicle, round(x), round(y)), (900, 100, 50))
        self.assertGreater(seconds, 110)
        self.assertAlmostEqual(sat[7][0][1], 100, delta=2)                                           # counted from its last shot

    def test_20_with_a_person_aboard_the_crew_waits_for_them(self):
        hulls = lambda t: {900: (0, 50.0 + 10 * min(t, 5), 50.0)}
        players = self.scene("person", 120, lambda t: {100: hulls(t)[900] + (0.0,), 101: hulls(t)[900] + (0.0,)}, lambda tick: [], hz=10,
                             vehicles=hulls, flags=lambda e, t: 1 | 512 | (2 if e == 101 else 0))
        self.assertEqual(ap.idle_seats(players[0]), [])

    # 7
    def test_7_real_recording_smoke(self):
        path = os.environ.get("AUDIT_SMOKE_BBREC")
        if not path:
            cands = [p for p in glob.glob(os.path.join(ap.REPO, "**", "*.bbrec"), recursive=True)
                     if 20_000 < os.path.getsize(p) < 30_000_000
                     and not p.startswith(self.tmp) and "audit-fixtures-" not in p]
            cands.sort(key=os.path.getmtime, reverse=True)
            path = cands[0] if cands else None
        if not path:
            self.skipTest("no real recording found (set AUDIT_SMOKE_BBREC)")
        out_md = os.path.join(self.tmp, "real.md")
        out_js = os.path.join(self.tmp, "real.json")
        t0 = time.time()
        r = subprocess.run([sys.executable, TOOL, path, "--out", out_md, "--json", out_js],
                           capture_output=True, text=True)
        took = time.time() - t0
        self.assertEqual(r.returncode, 0, r.stderr)
        s = read_json(out_js)
        self.assertEqual(s["schema"], ap.SCHEMA)
        with open(out_md) as f:
            self.assertTrue(f.read().startswith("# Population audit"))
        newer = [k for k in s["recordings"][0]["blocks"] if int(k) >= 15]
        sys.stderr.write("\n  smoke: %s, %.1f s of match, %d bots, blocks >= 15: %s, %.2f s\n" % (
            os.path.basename(path), s["recordings"][0]["duration_s"], s["bots"], ",".join(newer) or "none", took))


if __name__ == "__main__":
    unittest.main()
