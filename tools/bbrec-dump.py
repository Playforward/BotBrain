#!/usr/bin/env python3
"""Watch a BotBrain match recording (.bbrec) the way a reviewer would.

Reads the recording format documented at the top of
BotBrain.Core/World.Recording.cs (one gzip stream: "BBRC", u32 version,
i32 header length, header JSON, width*height map raster bytes, then blocks
of u8 kind + i32 length + payload).

Writes to stdout:
  - match summary (players, kills, teams, duration)
  - per-agent table (kills, deaths, stillness, sprint, firing, turn rates,
    goals, target switches, time-to-first-hit)
  - turn-rate histogram and goal distribution (human-likeness signals)
  - hunting counts
  - deep traces for a few agents (--agent SLOT, or the 3 deadliest by default)

Options:
  --json FILE   write a machine-readable dump (downsampled per-agent series)
  --png FILE    write a top-down trail image of the whole match

Frames (see RecordFrame in World.Recording.cs, verified against recordings):
  u32 tick, u32 time ms, u16 n, n entities of 29 bytes:
    u32 id, u8 kind, u8 team, u16 flags, f32 x y z, f32 yaw, f32 pitch, u8 health
  u16 m, m agent records of 54 fixed bytes + track list:
    u16 slot, u32 entity, u8 goal, u8 tier, u32 target,
    i16 move x y, i16 look x y, u32 held, u16 ammo,
    f32 steer x y, f32 dest x y, f32 look x y z, u8 n, n * 17 track bytes
Events are 29-byte records (u8 kind, u32 a b c, f32 x y z, f32 value).
"""
import argparse
import gzip
import json
import math
import os
import struct
import sys
import zlib

sys.path.insert(0, os.path.dirname(os.path.realpath(__file__)))
import bbrec_layout

MAGIC = 0x43524242  # "BBRC"

EVENT_KINDS = {
    1: "Damage", 2: "Death", 3: "Shot", 4: "Explosion", 5: "Objective",
    6: "Score", 7: "Order", 8: "Hint", 9: "Revive", 10: "SeatChange",
    11: "ControlMode",
}

# Entity flags (BotBrain.Protocol)
FLAG_FIRING = 64
FLAG_SPRINTING = 128

AGENT_FIXED = 54  # fixed bytes of a frame's agent record
TRACK = 17        # bytes per track: u32 entity, u8 state, f32 x y, f32 age


def ang_diff(a, b):
    """Shortest signed angle from a to b, radians."""
    return (b - a + math.pi) % (2 * math.pi) - math.pi


def pct(values, p):
    if not values:
        return 0.0
    s = sorted(values)
    i = min(len(s) - 1, max(0, int((len(s) - 1) * p)))
    return s[i]


class Rec:
    def __init__(self, path):
        with gzip.open(path, "rb") as f:
            self.data = f.read()
        magic, version, hlen = struct.unpack_from("<IIi", self.data, 0)
        if magic != MAGIC:
            sys.exit(f"not a .bbrec (magic {magic:#x})")
        self.version = version
        self.header = bbrec_layout.flat_header(json.loads(self.data[12:12 + hlen]))
        m = self.header["map"]
        self.width, self.height = m["width"], m["height"]
        self.raster = self.data[12 + hlen:12 + hlen + self.width * self.height]
        self.body_start = 12 + hlen + self.width * self.height

        # parsed state
        self.agents = {}     # slot -> {"team","name","persona",...}
        self.goals = self.header.get("goals", [])
        self.track_states = self.header.get("track_states", [])
        self.objectives = None
        self.frames = 0
        self.series = {}     # slot -> list of samples
        self.entity_slot = {}   # entity id -> slot (current)
        self.slot_entity = {}   # slot -> entity id (current)
        self.events = []
        self.hunts, self.camps, self.roles = [], [], []
        self.contacts = 0
        self.t0 = self.t1 = None
        # Event timing: events carry only a tick, frames carry (tick, time ms).
        # Calibrate the event clock from deaths: a Death event for entity V at
        # tick T must coincide with V's health reaching 0 in the frames (the
        # frame block of tick T shows the state before tick T's events, so the
        # drop lands one frame later). offset = median over deaths of
        # (health-drop time - tick * 1000 / tick_hz), minus the frames' own
        # tick->ms base, and is then used for ALL event timing.
        self.frame_base = []      # tms - tick * 1000 / tick_hz, per frame
        self.health_hist = {}     # entity id -> [(tick, tms, health)]
        self.death_offsets = []   # ms, one per clean death alignment
        self.event_lag_ms = 0.0   # calibrated event-clock lag, tick base
        self.event_calibrated = False
        self.death_events = 0
        # Events name entities; attribute them to the slot holding that entity at
        # that moment (events are interleaved with frames, so the mapping moves
        # on when an agent respawns with a new entity id).
        self.kills, self.deaths = {}, {}          # slot -> count
        self.dmg_dealt, self.dmg_taken = {}, {}   # slot -> amount
        self.unknown_events = 0
        self.reactions = {}       # slot -> [seconds]
        self.pending_reactions = {}   # slot -> [(event tick, visible tick, fresh)]
        self.reactions_fresh = {} # slot -> [seconds], fresh acquisitions only
        self.reactions_re = {}    # slot -> [seconds], mid-fight re-acquisitions
        self.visible_since = {}   # slot -> {victim entity: (tick, fresh)}
        self.prev_vis = {}        # slot -> set of entities Visible the frame before
        self.floors = False

    def parse(self):
        pos = self.body_start
        data, n = self.data, len(self.data)
        while pos + 5 <= n:
            kind = data[pos]
            (length,) = struct.unpack_from("<i", data, pos + 1)
            if pos + 5 + length > n:
                print(f"warning: truncated block kind {kind} at {pos}",
                      file=sys.stderr)
                break
            p = data[pos + 5:pos + 5 + length]
            pos += 5 + length
            try:
                if kind == 1:      # agent: one JSON object per block
                    a = json.loads(p)
                    self.agents[a["slot"]] = a
                elif kind == 2:
                    self.objectives = bbrec_layout.flat_goals(json.loads(p))
                elif kind == 3:
                    self.parse_frame(p)
                elif kind == 4:
                    self.parse_events(p)
                elif kind == 5:
                    self.contacts += 1
                elif kind == 6:
                    self.hunts.append(json.loads(p))
                elif kind == 7:
                    self.camps.append(json.loads(p))
                elif kind == 8:
                    self.roles.append(json.loads(p))
                elif kind == 9:
                    self.floors = True
                # unknown kinds are skipped by length, per the format
            except (ValueError, KeyError, struct.error) as e:
                print(f"warning: bad block kind {kind}: {e}", file=sys.stderr)

    def parse_frame(self, p):
        tick, tms = struct.unpack_from("<II", p, 0)
        if self.t0 is None:
            self.t0 = tms
        self.t1 = tms
        self.frames += 1
        self.frame_base.append(tms - tick * 1000.0 /
                               (self.header.get("tick_hz") or 30))
        off = 8
        ents = {}
        (n,) = struct.unpack_from("<H", p, off); off += 2
        for _ in range(n):
            eid, ekind, team, flags = struct.unpack_from("<IBBH", p, off)
            x, y, z, yaw, pitch = struct.unpack_from("<fffff", p, off + 8)
            (health,) = struct.unpack_from("<B", p, off + 28)
            off += 29
            ents[eid] = (x, y, z, yaw, pitch, health, flags, team)
            self.health_hist.setdefault(eid, []).append((tick, tms, health))
        (m,) = struct.unpack_from("<H", p, off); off += 2
        seen_by_slot = {}
        for _ in range(m):
            slot, entity, goal, tier, target = struct.unpack_from(
                "<HIBBI", p, off)
            held, ammo = struct.unpack_from("<IH", p, off + 20)
            off += AGENT_FIXED
            (nt,) = struct.unpack_from("<B", p, off); off += 1
            tracks = []
            for _ in range(nt):
                te, st = struct.unpack_from("<IB", p, off)
                tracks.append((te, st))
                off += TRACK
            self.slot_entity[slot] = entity
            self.entity_slot[entity] = slot
            self.sample(slot, entity, tms, ents.get(entity), goal, target,
                        held, ammo, tracks)
            seen = set()
            for te, st in tracks:
                if st < len(self.track_states) and \
                        self.track_states[st] == "Visible":
                    seen.add(te)
                    if te not in self.visible_since.setdefault(slot, {}):
                        # Fresh acquisition: the frame before, the agent had
                        # no Visible tracks at all (reacting to a new sight);
                        # anything else is a mid-fight re-acquisition.
                        fresh = not self.prev_vis.get(slot)
                        self.visible_since[slot][te] = (tick, fresh)
            # A target that is no longer Visible is not waiting for a hit any more.
            for te in list(self.visible_since.get(slot, {})):
                if te not in seen:
                    del self.visible_since[slot][te]
            seen_by_slot[slot] = seen
        # remember this frame's Visible set as "the frame before" for the next
        for slot in list(self.prev_vis):
            if slot not in seen_by_slot:   # absent this frame (dead): reset
                self.prev_vis[slot] = set()
        self.prev_vis.update(seen_by_slot)

    def sample(self, slot, entity, tms, ent, goal, target, held, ammo, tracks):
        s = self.series.setdefault(slot, [])
        prev = s[-1] if s else None
        dt = (tms - prev["t"]) / 1000.0 if prev else 0.0
        if ent is None:
            speed = turn = 0.0
            health, flags, x, y, yaw = 0, 0, None, None, None
        else:
            x, y, z, yaw, pitch, health, flags, team = ent
            speed = turn = 0.0
            # Only compare positions across the same living entity: an id can be
            # reused, and a respawn (dead frames report 0,0) would look like a
            # jump across the map.
            if prev and prev["x"] is not None and dt > 0 \
                    and prev["entity"] == entity and prev["health"] > 0:
                speed = math.hypot(x - prev["x"], y - prev["y"]) / dt
                turn = abs(math.degrees(ang_diff(prev["yaw"], yaw))) / dt
        vis = sum(1 for _, st in tracks
                  if st < len(self.track_states)
                  and self.track_states[st] == "Visible")
        s.append({
            "t": tms, "dt": dt, "entity": entity,
            "x": x, "y": y, "yaw": yaw, "speed": speed, "turn": turn,
            "health": health,
            "firing": bool(flags & FLAG_FIRING) if ent else False,
            "sprint": bool(flags & FLAG_SPRINTING) if ent else False,
            "goal": goal, "target": target,
            "target_slot": self.entity_slot.get(target) if target else None,
            "vis": vis,
            "held": held, "ammo": ammo,
        })

    def parse_events(self, p):
        (tick,) = struct.unpack_from("<I", p, 0)
        (n,) = struct.unpack_from("<H", p, 4)
        off = 6
        hz = self.header.get("tick_hz") or 30
        for _ in range(n):
            # EventRecord on the wire is 29 bytes (Pack = 1): u8 kind,
            # u32 a, b, c, f32 x y z, f32 value.
            kind, a, b, c = struct.unpack_from("<BIII", p, off)
            value, = struct.unpack_from("<f", p, off + 25)
            off += 29
            victim, attacker = self.entity_slot.get(a), self.entity_slot.get(b)
            self.events.append((tick, kind, a, b, c, value, victim, attacker))
            if kind == 1:      # damage: A victim, B attacker
                if victim is not None:
                    self.dmg_taken[victim] = self.dmg_taken.get(victim, 0.0) + value
                if attacker is not None:
                    self.dmg_dealt[attacker] = self.dmg_dealt.get(attacker, 0.0) + value
                    t0 = self.visible_since.get(attacker, {}).pop(a, None)
                    if t0 is not None:
                        self.pending_reactions.setdefault(attacker, []).append(
                            (tick, t0[0], t0[1]))
            elif kind == 2:    # death: A victim, B killer
                if attacker is not None:
                    self.kills[attacker] = self.kills.get(attacker, 0) + 1
                elif b:
                    self.unknown_events += 1
                if victim is not None:
                    self.deaths[victim] = self.deaths.get(victim, 0) + 1
                if a:
                    self.death_events += 1

    def calibrate_events(self):
        """Time the event clock from deaths: a Death event for entity V at
        tick T must coincide with V's health reaching 0 in the frames.

        A frame's own time base can differ from tick * 1000 / tick_hz (a live
        body may stamp wall-clock ms), so work relative to the frames' median
        tick->ms base. A death whose health drop cannot be found within 1 s is
        dropped from calibration, not averaged in. Fewer than 5 clean
        alignments: leave the offset at 0 and say so.
        """
        hz = self.header.get("tick_hz") or 30
        base = self.frame_base
        self.frame_base_ms = sorted(base)[len(base) // 2] if base else 0.0
        for tick, kind, a, b, c, value, victim, attacker in self.events:
            if kind != 2 or not a:
                continue
            hist = self.health_hist.get(a)
            if not hist:
                continue
            event_ms = tick * 1000.0 / hz + self.frame_base_ms
            prev = None
            drop = None
            for ftick, ftms, hp in hist:
                if ftms < event_ms - 1000.0:
                    if hp > 0:
                        prev = hp
                    continue
                if ftms > event_ms + 1000.0:
                    break
                if hp == 0 and prev is not None:
                    drop = ftms
                    break
                if hp > 0:
                    prev = hp
            if drop is not None:
                self.death_offsets.append(drop - event_ms)
        offs = self.death_offsets
        if len(offs) >= 5:
            s = sorted(offs)
            mid = s[len(s) // 2]
            # each offset is already drop time minus the event tick's nominal
            # time on the frames' own base, i.e. the lag in tick terms
            self.event_lag_ms = mid if len(s) % 2 \
                else 0.5 * (s[len(s) // 2 - 1] + mid)
            self.event_calibrated = True

    def finish_reactions(self):
        """Convert pending visible->hit samples with the calibrated clock."""
        hz = self.header.get("tick_hz") or 30
        for slot, samples in self.pending_reactions.items():
            for tick, vis_tick, fresh in samples:
                dt = (tick - vis_tick) / hz + self.event_lag_ms / 1000.0
                self.reactions.setdefault(slot, []).append(dt)
                key = self.reactions_fresh if fresh else self.reactions_re
                key.setdefault(slot, []).append(dt)


def stats_for(r, snap_threshold):
    duration = ((r.t1 or 0) - (r.t0 or 0)) / 1000.0
    stats = {}
    for slot, s in r.series.items():
        alive = [x for x in s if x["health"] > 0]
        moving = [x for x in alive if x["x"] is not None]
        speeds = [x["speed"] for x in moving]
        turns = [x["turn"] for x in moving]
        turning = [t for t in turns if t > 5]
        firing = [x for x in moving if x["firing"]]
        sprint = [x for x in moving if x["sprint"]]
        still = [x for x in moving if x["speed"] < 0.3]
        goals = {}
        for x in alive:
            g = r.goals[x["goal"]] if x["goal"] < len(r.goals) else f"?{x['goal']}"
            goals[g] = goals.get(g, 0) + 1
        switches = 0
        last = 0
        for x in alive:
            if x["target"] and last and x["target"] != last:
                switches += 1
            if x["target"]:
                last = x["target"]
        # sustained near-top turns ("snaps"): runs >= 0.5 s near the
        # match's own observed ceiling (bots pin at the sim's max rate)
        snaps = 0
        run = 0.0
        in_run = False
        for x in moving:
            if x["turn"] >= snap_threshold:
                if in_run:
                    run += x["dt"]
                else:
                    in_run, run = True, x["dt"]
                if run >= 0.5:
                    snaps += 1
                    in_run = False
                    run = 0.0
            else:
                in_run, run = False, 0.0
        stats[slot] = {
            "name": r.agents.get(slot, {}).get("name", f"slot{slot}"),
            "team": r.agents.get(slot, {}).get("team"),
            "bot": r.agents.get(slot, {}).get("persona") is not None,
            "kills": r.kills.get(slot, 0),
            "deaths": r.deaths.get(slot, 0),
            "dmg_dealt": r.dmg_dealt.get(slot, 0.0),
            "dmg_taken": r.dmg_taken.get(slot, 0.0),
            "samples": len(alive),
            "still_pct": 100.0 * len(still) / len(moving) if moving else 0,
            "sprint_pct": 100.0 * len(sprint) / len(moving) if moving else 0,
            "firing_pct": 100.0 * len(firing) / len(moving) if moving else 0,
            "speed_mean": sum(speeds) / len(speeds) if speeds else 0,
            "turn_max": max(turns) if turns else 0,
            "turn_p95": pct(turns, 0.95),
            "turn_mean": sum(turning) / len(turning) if turning else 0,
            "turn_snaps": snaps,
            "goal_changes": sum(1 for a, b in zip(alive, alive[1:])
                                if a["goal"] != b["goal"]),
            "target_switches": switches,
            "ttfh": sorted(r.reactions.get(slot, [])),
            "ttfh_fresh": sorted(r.reactions_fresh.get(slot, [])),
            "ttfh_re": sorted(r.reactions_re.get(slot, [])),
            "goals": goals,
        }
    return stats, duration


def main():
    ap = argparse.ArgumentParser(description="watch a .bbrec like a reviewer")
    ap.add_argument("rec")
    ap.add_argument("--json", help="write a JSON dump here")
    ap.add_argument("--png", help="write a top-down trail image here")
    ap.add_argument("--agent", type=int, action="append",
                    help="deep-trace this slot (repeatable; default: 3 deadliest)")
    args = ap.parse_args()

    r = Rec(args.rec)
    r.parse()
    r.calibrate_events()
    r.finish_reactions()

    # snap threshold: relative to the match's own observed turn ceiling,
    # so a sim whose top rate is 222 deg/s still catches pin-at-max turns
    bots = [sl for sl in r.series
            if r.agents.get(sl, {}).get("persona") is not None]
    all_turns = [x["turn"] for sl in bots for x in r.series[sl]
                 if x["health"] > 0 and x["x"] is not None]
    ceiling = pct(all_turns, 0.999)
    snap_threshold = max(120.0, 0.85 * ceiling)
    stats, duration = stats_for(r, snap_threshold)

    out = []
    w = out.append
    m = r.header.get("map", {})
    w(f"MATCH  {r.header.get('title')}  seed {r.header.get('seed')}  "
      f"{r.header.get('tick_hz')} Hz  {duration:.0f} s  "
      f"map {m.get('id')} ({m.get('width')}x{m.get('height')} cells, "
      f"navmesh={r.floors})")
    w(f"        turn ceiling p99.9 {ceiling:.0f} deg/s; snap bar "
      f"{snap_threshold:.0f} deg/s for >=0.5 s")
    w(f"        {len(r.agents)} agents, {r.frames} frames, "
      f"{r.contacts} contact updates, {len(r.roles)} role changes")
    w(f"        events: " + ", ".join(
        f"{EVENT_KINDS.get(k, k)}={sum(1 for e in r.events if e[1] == k)}"
        for k in sorted(set(e[1] for e in r.events))))
    if r.event_calibrated:
        s = sorted(r.death_offsets)
        w(f"        event clock offset: {r.event_lag_ms / 1000.0:+.2f} s "
          f"(calibrated from {len(s)} deaths; p10/p90 "
          f"{s[int(len(s) * 0.1)] / 1000.0:+.2f}/{s[int(len(s) * 0.9)] / 1000.0:+.2f} s)")
    else:
        w(f"        event clock offset: +0.00 s (not calibrated: "
          f"{len(r.death_offsets)} clean death alignments of "
          f"{r.death_events} deaths, need >= 5)")
    scores = [(e[2], e[5]) for e in r.events if e[1] == 6]
    if scores:
        w(f"        score: {scores[-1]} (team, score)")
    w("")
    w("PER AGENT  (bots have personas; the stand-in human is bot=False)")
    w(f"{'slot':>4} {'team':>4} {'bot':>5} {'name':<15} {'k':>3} {'d':>3} "
      f"{'dmgout':>6} {'still%':>6} {'spr%':>5} {'fire%':>6} {'spd':>5} "
      f"{'tmax':>5} {'t95':>4} {'snap':>4} {'gch':>4} {'tsw':>4}")
    for slot in sorted(stats):
        s = stats[slot]
        w(f"{slot:>4} {str(s['team']):>4} {str(s['bot']):>5} "
          f"{str(s['name'])[:15]:<15} {s['kills']:>3} {s['deaths']:>3} "
          f"{s['dmg_dealt']:>6.0f} {s['still_pct']:>6.1f} "
          f"{s['sprint_pct']:>5.1f} {s['firing_pct']:>6.1f} "
          f"{s['speed_mean']:>5.1f} {s['turn_max']:>5.0f} {s['turn_p95']:>4.0f} "
          f"{s['turn_snaps']:>4} {s['goal_changes']:>4} "
          f"{s['target_switches']:>4}")
    w("        spd m/s mean; tmax/t95 top and 95th pct turn speed deg/s; "
      "snap = sustained >=0.5 s at/above the snap bar (see match header); "
      "gch goal changes; tsw target switches")
    w("")

    if all_turns:
        buckets = [(0, 10), (10, 45), (45, 120), (120, 240), (240, 360),
                   (360, 540), (540, 1e9)]
        w("TURN-RATE HISTOGRAM (bots, deg/s, % of alive samples)")
        w("   " + "  ".join(
            f"{a}-{('<' + str(b)) if b < 1e8 else 'inf'}:"
            f"{100.0 * sum(1 for t in all_turns if a <= t < b) / len(all_turns):.1f}%"
            for a, b in buckets))
    goal_tot = {}
    for sl in bots:
        for x in r.series[sl]:
            if x["health"] <= 0:
                continue
            g = r.goals[x["goal"]] if x["goal"] < len(r.goals) else "?"
            goal_tot[g] = goal_tot.get(g, 0) + 1
    tot = sum(goal_tot.values()) or 1
    w("")
    w("GOAL DISTRIBUTION (bots, % of alive samples): " + ", ".join(
        f"{g}={100.0 * v / tot:.1f}" for g, v in
        sorted(goal_tot.items(), key=lambda kv: -kv[1])))
    reasons = {}
    for h in r.hunts:
        key = h.get("reason", "?") + (" (round the side)"
                                      if h.get("via") else "")
        reasons[key] = reasons.get(key, 0) + 1
    w("")
    w("HUNTING: " + (", ".join(f"{k}={v}" for k, v in
                                sorted(reasons.items(), key=lambda kv: -kv[1]))
                     or "none"))
    w("")
    w("TIME TO FIRST HIT after a target becomes visible (s: median p10/p90 n)")
    w("        fresh = the agent had no Visible tracks the frame before "
      "(reacting to a new sight); re-acquired = mid-fight, crosshair already near")
    fresh_all = sorted(v for sl in stats for v in stats[sl]["ttfh_fresh"])
    re_all = sorted(v for sl in stats for v in stats[sl]["ttfh_re"])
    if fresh_all:
        w(f"   fresh:        {pct(fresh_all, 0.5):.2f}  "
          f"{pct(fresh_all, 0.1):.2f} / {pct(fresh_all, 0.9):.2f}  "
          f"n={len(fresh_all)}")
    else:
        w("   fresh:        none")
    if re_all:
        w(f"   re-acquired:  {pct(re_all, 0.5):.2f}  "
          f"{pct(re_all, 0.1):.2f} / {pct(re_all, 0.9):.2f}  "
          f"n={len(re_all)}")
    w("   per bot (fresh acquisitions only):")
    for slot in sorted(stats):
        s = stats[slot]
        v = s["ttfh_fresh"]
        mark = ""
        if not v:            # no fresh samples: fall back to all, marked
            v = s["ttfh"]
            mark = " (all)" if v else ""
        if v:
            w(f"   {slot:>3} {s['name']!s:<15} "
              f"{pct(v, 0.5):.2f}  {pct(v, 0.1):.2f} / {pct(v, 0.9):.2f}  "
              f"n={len(v)}{mark}")
    if any(not stats[sl]["ttfh_fresh"] and stats[sl]["ttfh"] for sl in stats):
        w("   (all) = this bot had no fresh acquisitions; all samples shown")

    # deep traces
    slots = args.agent
    if not slots:
        ranked = sorted(stats, key=lambda k: -(stats[k]["kills"]
                                               + stats[k]["deaths"]))
        slots = [k for k in ranked[:3] if stats[k]["bot"]] or ranked[:3]
    for slot in slots:
        s = r.series.get(slot)
        if not s:
            continue
        st = stats.get(slot, {})
        w("")
        w(f"TRACE slot {slot} {st.get('name', '')}  (~0.5 s a line: goal, "
          f"target, m/s, deg/s, F=firing S=sprint, vis tracks, hp)")
        last_t = None
        started = False
        for x in s:
            if not started:
                if x["health"] <= 0:   # skip the pre-spawn wait at match start
                    continue
                started = True
            if last_t is not None and x["t"] - last_t < 500:
                continue
            last_t = x["t"]
            g = r.goals[x["goal"]] if x["goal"] < len(r.goals) else "?"
            flags = ("F" if x["firing"] else "-") + ("S" if x["sprint"] else "-")
            name = ""
            if x["target_slot"] is not None:
                name = f" -> {r.agents.get(x['target_slot'], {}).get('name', '?')}"
            w(f"   {(x['t'] - r.t0) / 1000.0:>7.1f} {g:<12} "
              f"t={x['target'] or '-':<5} "
              f"{x['speed']:>5.1f} {x['turn']:>6.0f} {flags} "
              f"vis={x['vis']} hp={x['health']:>3}{name}")

    print("\n".join(out))

    if args.json:
        dump = {
            "header": r.header,
            "duration_s": duration,
            "event_clock_offset_s": round(r.event_lag_ms / 1000.0, 3),
            "event_clock_calibrated": r.event_calibrated,
            "event_clock_deaths": len(r.death_offsets),
            "agents": [
                {"slot": slot,
                 **{k: r.agents.get(slot, {}).get(k)
                    for k in ("name", "team", "persona")},
                 **stats.get(slot, {})}
                for slot in sorted(r.agents)],
            "hunts": r.hunts, "camps": r.camps, "roles": r.roles,
            "events": [
                {"tick": e[0], "time_s": round(e[0] / (r.header.get("tick_hz")
                                                        or 30)
                                               + r.event_lag_ms / 1000.0, 2),
                 "kind": EVENT_KINDS.get(e[1], e[1]),
                 "a": e[2], "b": e[3], "c": e[4], "value": e[5],
                 "a_name": (r.agents.get(e[6], {}).get("name")
                            if e[6] is not None else None),
                 "b_name": (r.agents.get(e[7], {}).get("name")
                            if e[7] is not None else None)}
                for e in r.events],
            "series": {
                str(slot): [
                    {k: (round(v, 3) if isinstance(v, float) else v)
                     for k, v in x.items()} for x in s[::10]]
                for slot, s in r.series.items()},
        }
        with open(args.json, "w") as f:
            json.dump(dump, f, separators=(",", ":"))
        print(f"\nJSON dump: {args.json}", file=sys.stderr)

    if args.png:
        draw_trails(r, args.png)
        print(f"Trail image: {args.png}", file=sys.stderr)


def draw_trails(r, path):
    """Top-down image: map heights in grey, per-agent trails in team colours,
    hunts as orange dots, camps as cyan dots."""
    w, h = r.width, r.height
    raster = r.raster
    m = r.header["map"]
    cell, ox, oy = m["cell"], m["origin_x"], m["origin_y"]

    def pix(x, y):
        return (x - ox) / cell, (y - oy) / cell

    # pick the y orientation that lands trails on walkable cells most often
    def walkable_hit(flip):
        hit = total = 0
        for slot, s in r.series.items():
            for x in s[::60]:
                if x["x"] is None:
                    continue
                cx, cy = pix(x["x"], x["y"])
                cx, cy = int(cx), int(cy)
                if flip:
                    cy = h - 1 - cy
                if 0 <= cx < w and 0 <= cy < h:
                    total += 1
                    if raster[cy * w + cx]:
                        hit += 1
        return hit / total if total else 0

    flip = walkable_hit(True) > walkable_hit(False)

    img = bytearray()
    for v in raster:
        if v == 0:
            img += bytes((14, 14, 18))
        else:
            g = min(230, 30 + v)
            img += bytes((g, g, min(255, g + 6)))

    def blend(px, py, col, k=0.75):
        cx, cy = int(px), int(py)
        if flip:
            cy = h - 1 - cy
        if 0 <= cx < w and 0 <= cy < h:
            i = (cy * w + cx) * 3
            for c in range(3):
                img[i + c] = int(img[i + c] * (1 - k) + col[c] * k)

    team_col = {0: (255, 90, 90), 1: (90, 160, 255)}
    for slot, s in r.series.items():
        col = team_col.get(r.agents.get(slot, {}).get("team"),
                           (255, 255, 255))
        prev = None
        for x in s[::6]:
            if x["x"] is None or x["health"] <= 0:
                prev = None
                continue
            p = pix(x["x"], x["y"])
            if prev:
                steps = max(1, int(math.hypot(p[0] - prev[0], p[1] - prev[1])))
                for i in range(steps + 1):
                    blend(prev[0] + (p[0] - prev[0]) * i / steps,
                          prev[1] + (p[1] - prev[1]) * i / steps, col, 0.5)
            prev = p
    for hnt in r.hunts:
        px, py = pix(hnt["x"], hnt["y"])
        blend(px, py, (255, 160, 40), 1.0)
    for c in r.camps:
        px, py = pix(c["x"], c["y"])
        blend(px, py, (60, 230, 230), 1.0)

    def chunk(tag, data):
        return (struct.pack(">I", len(data)) + tag + data +
                struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF))
    raw = b"".join(b"\x00" + bytes(img[y * w * 3:(y + 1) * w * 3])
                   for y in range(h))
    png = (b"\x89PNG\r\n\x1a\n" +
           chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)) +
           chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))
    with open(path, "wb") as f:
        f.write(png)


if __name__ == "__main__":
    main()
