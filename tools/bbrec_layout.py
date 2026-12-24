"""One way to read a recording's kit and goals, whichever protocol its match was played over.

Protocol 1 recordings hold the manifest's `kit_catalog` in their header and
`{"goals": [{"kind": ...}]}` in block 2; older ones a flat `items` list and
`{"objectives": [{"primitive": ...}]}`. The tools here ask the older, flat
questions ("what does item 14 do", "which goals are held by hand"), so that is
what both come out as. The two viewers have the same two functions in
JavaScript (`flatItems`, `flatGoals`): change them together.
"""

# A delivery's way of being used, as the brain takes it (BotBrain.Core/ManifestIntake.cs, UseOf).
USES = {"arc_throw": "throw", "hitscan": "aim_fire", "projectile": "aim_fire", "self": "self", "ally": "ally",
        "place": "place", "structure": "structure", "passive": "passive"}

PRIMITIVES = {"interact_target": "interact", "capture_zone": "hold_zone", "carry_item": "carry", "course_race": "checkpoints"}

# What the older format said of a goal that is nowhere, or that nobody owns: a race to a score, say.
EMPTY = {"x": 0, "y": 0, "z": 0, "radius": 0, "owner_team": 255, "progress": 0, "attached_entity": 0, "by_hand": False, "locked": False}


def flat_item(k):
    """One kit entry as a flat row, without what it does not say."""
    if not isinstance(k, dict):
        return k
    d, r, fx, gun = k.get("delivery") or {}, k.get("resource") or {}, k.get("effects") or [], k.get("slot_kind") == "weapon"
    row = {"id": k.get("id"), "class": k.get("class"), "label": k.get("label"), "fire": d.get("fire"),
           "use": None if gun else USES.get(d.get("kind")),
           "effects": None if gun or not fx else ["blast" if e.get("kind") == "damage" else e.get("kind") for e in fx],
           "targets": next((e["targets"] for e in fx if e.get("targets") is not None), None),
           "use_s": d.get("cast_s"), "effect_s": max((e.get("duration_s") or 0 for e in fx), default=0),
           "heal_share": next((e.get("share") for e in fx if e.get("kind") == "heal"), None)}
    for part, names in ((r, ("mag", "count", "max_placed", "reload_s", "rounds_per_s", "cooldown_s", "recoil_pitch_deg", "recoil_yaw_deg", "recoil_recover_s")),
                        (d, ("range_m", "projectile_ms", "blast_m", "blast_half_m", "area_m", "reach_m", "fuse_s", "throw_ms", "loft_deg"))):
        row.update((n, part.get(n)) for n in names)
    return {n: v for n, v in row.items() if v is not None}


def flat_header(header):
    """The header, with `items` in it; what leaders can call is no item and stays in `kit_catalog`."""
    if "kit_catalog" in header and "items" not in header:
        header["items"] = [flat_item(k) for k in header["kit_catalog"] or [] if k.get("slot_kind") != "leader_ability"]
    return header


def flat_goals(block):
    """Block 2, with `objectives` in it, each with its `primitive`."""
    if "goals" in block and "objectives" not in block:
        block["objectives"] = [{**EMPTY, "requires": [], **g, "primitive": PRIMITIVES.get(g.get("kind"), g.get("kind"))} for g in block["goals"] or []]
    return block
