"""Non-invasive live telemetry tap for the Second-Screen Co-op War Room (/live).

Called on every AdvisorEngine.infer() reply (wrapped in try/except so it can never disrupt inference).
Atomically writes /workspace/spire-advisor/live_state.json with:
  - Full 2-4 player X-Ray (every player's HP, block, energy, combat hand, relics, potions, powers, incoming dmg)
  - Enemies & per-seat intents
  - Ranked AI recommendations split per seat:
      * Combat: joint multi-seat legal moves directly from the forward pass
      * Out-of-combat shared screens (TREASURE relic draft, MAP vote, shared EVENT, REST campfire):
        batched per-teammate perspective scoring so every teammate gets tailored AI picks!
  - 51-bin HL-Gauss value distribution (already computed in out["value_logits"])
  - Full-run V / P(Win) timeline + live Blunder / Brilliancy event feed
"""
from __future__ import annotations

import json
import logging
import re
import threading
import time
from collections import deque
from pathlib import Path
from typing import Any

import numpy as np
import torch

from spire.proto import parse_frame
from spire.schema import (
    GLOBAL_OFFSET,
    N_COLS,
    ActionCol,
    CardCol,
    CreatureCol,
    CreatureKind,
    G,
    IntentCol,
    Kind,
    MapNodeCol,
    OptionCol,
    OptionKind,
    OrbCol,
    PotionCol,
    PowerCol,
    RelicCol,
    SeatCol,
    Table,
    Verb,
    Zone,
)
from spire.tokenize import batch_to

log = logging.getLogger("warroom_tap")

OUT_PATH = Path("/workspace/spire-advisor/live_state.json")
LOC_PATH = Path("/workspace/spire-advisor/vocab/fair-localization-eng.json")

_LOCK = threading.Lock()
_LOC: dict[str, dict[str, str]] | None = None
_SEQ = 0
_CUR_GAME = ""
_LOCAL_SEAT = 0
_TIMELINE: deque[dict[str, Any]] = deque(maxlen=120)
_EVENTS: deque[dict[str, Any]] = deque(maxlen=40)
_LAST_V: float | None = None
_LAST_ROUND: int = -1
_LAST_FLOOR: int = -1
_LAST_KIND: str = ""
_LAST_HANDS: dict[int, list[str]] = {}
_LAST_MOVES_BY_SEAT: dict[int, list[dict[str, Any]]] = {}
_BLUNDERS: dict[int, int] = {}

_BBCODE_RE = re.compile(r"\[/?[a-zA-Z0-9_=#]+\]")


def _loc() -> dict[str, dict[str, str]]:
    global _LOC
    if _LOC is None:
        if LOC_PATH.is_file():
            try:
                _LOC = json.loads(LOC_PATH.read_text(encoding="utf-8")).get("tables", {})
            except Exception:
                _LOC = {}
        else:
            _LOC = {}
    return _LOC


def _pretty(raw: str | None) -> str:
    if not raw:
        return ""
    s = raw
    for pref in ("CARD.", "RELIC.", "POTION.", "MONSTER.", "POWER.", "EVENT.", "ENCHANTMENT."):
        if s.startswith(pref):
            s = s[len(pref):]
    return s.replace("_", " ").title()


def _name(vocab: Any, cat: str, idx: int) -> str:
    try:
        v = vocab.name(cat, int(idx))
        return v or ""
    except Exception:
        return ""


def _loc_card(raw: str) -> str:
    key = raw.removeprefix("CARD.")
    return _loc().get("cards", {}).get(f"{key}.title") or _pretty(raw)


def _loc_monster(raw: str) -> str:
    key = raw.removeprefix("MONSTER.")
    return _loc().get("monsters", {}).get(f"{key}.name") or _pretty(raw)


def _loc_relic(raw: str) -> str:
    key = raw.removeprefix("RELIC.")
    return _loc().get("relics", {}).get(f"{key}.title") or _pretty(raw)


def _loc_potion(raw: str) -> str:
    key = raw.removeprefix("POTION.")
    return _loc().get("potions", {}).get(f"{key}.title") or _pretty(raw)


def _loc_power(raw: str) -> str:
    key = raw.removeprefix("POWER.")
    return _loc().get("powers", {}).get(f"{key}.title") or _pretty(raw)


def _tbl(frame: Any, t: Table) -> Any:
    arr = frame.tables[int(t)]
    return arr if arr is not None else ()


def _describe_action(
    frame: Any,
    vocab: Any,
    row_idx: int,
    cards: Any,
    creatures: Any,
    potions: Any,
    options: Any,
    relics: Any,
    map_nodes: Any,
) -> tuple[int, str, str]:
    acts = _tbl(frame, Table.ACTIONS)
    ar = acts[row_idx]
    verb_i = int(ar[ActionCol.VERB])
    seat = int(ar[ActionCol.SEAT])
    verb = Verb(verb_i).name if verb_i in Verb._value2member_map_ else str(verb_i)
    src = int(ar[ActionCol.SRC_ROW])
    tgt = int(ar[ActionCol.TGT_ROW])
    label = verb.replace("_", " ").title()

    if verb == "PLAY_CARD" and 0 <= src < len(cards):
        cr = cards[src]
        cname = _loc_card(_name(vocab, "card", cr[CardCol.CARD_ID]))
        up = f"+{int(cr[CardCol.UPGRADE_LEVEL])}" if int(cr[CardCol.UPGRADE_LEVEL]) > 0 else ""
        cost = int(cr[CardCol.ENERGY_COST])
        label = f"Play {cname}{up} ({cost}E)"
        if 0 <= tgt < len(creatures):
            tcr = creatures[tgt]
            if int(tcr[CreatureCol.KIND]) == int(CreatureKind.ENEMY):
                mname = _loc_monster(_name(vocab, "monster", tcr[CreatureCol.MODEL_ID]))
                label += f" → {mname}"
            else:
                label += f" → Seat {int(tcr[CreatureCol.SEAT])}"
    elif verb in ("USE_POTION", "DISCARD_POTION") and 0 <= src < len(potions):
        pr = potions[src]
        pname = _loc_potion(_name(vocab, "potion", pr[PotionCol.POTION_ID]))
        prefix = "Use" if verb == "USE_POTION" else "Discard"
        label = f"{prefix} {pname}"
        if verb == "USE_POTION" and 0 <= tgt < len(creatures):
            tcr = creatures[tgt]
            if int(tcr[CreatureCol.KIND]) == int(CreatureKind.ENEMY):
                label += f" → {_loc_monster(_name(vocab, 'monster', tcr[CreatureCol.MODEL_ID]))}"
            else:
                label += f" → Seat {int(tcr[CreatureCol.SEAT])}"
    elif verb == "END_TURN":
        label = "End Turn"
    elif verb == "TRAVEL" and 0 <= src < len(map_nodes):
        mr = map_nodes[src]
        pt = _pretty(_name(vocab, "enum:MapPointType", mr[MapNodeCol.POINT_TYPE]))
        label = f"Map: {pt or 'Node'} (r{int(mr[MapNodeCol.ROW])}, c{int(mr[MapNodeCol.COL])})"
    elif verb == "PICK_OFFER_CARD" and 0 <= src < len(cards):
        label = f"Draft {_loc_card(_name(vocab, 'card', cards[src][CardCol.CARD_ID]))}"
    elif verb == "SELECT_CARD" and 0 <= src < len(cards):
        label = f"Select {_loc_card(_name(vocab, 'card', cards[src][CardCol.CARD_ID]))}"
    elif verb == "CHOOSE_OPTION" and 0 <= src < len(options):
        op = options[src]
        op_kind = int(op[OptionCol.KIND])
        ref_tbl = int(op[OptionCol.REF_TABLE])
        ref_row = int(op[OptionCol.REF_ROW])
        if ref_tbl == int(Table.RELICS) and 0 <= ref_row < len(relics):
            rname = _loc_relic(_name(vocab, "relic", relics[ref_row][RelicCol.RELIC_ID]))
            prefix = "Take " if op_kind in (int(OptionKind.TREASURE_RELIC), int(OptionKind.REWARD_ITEM)) else ""
            label = f"{prefix}{rname}"
        elif ref_tbl == int(Table.CARDS) and 0 <= ref_row < len(cards):
            cname = _loc_card(_name(vocab, "card", cards[ref_row][CardCol.CARD_ID]))
            label = f"Card: {cname}"
        elif ref_tbl == int(Table.POTIONS) and 0 <= ref_row < len(potions):
            pname = _loc_potion(_name(vocab, "potion", potions[ref_row][PotionCol.POTION_ID]))
            label = f"Potion: {pname}"
        else:
            ok = _name(vocab, "option_key", op[OptionCol.KEY_ID]) or _name(vocab, "shop_section", op[OptionCol.KEY_ID])
            pretty_ok = _pretty(ok)
            if pretty_ok and "Mend" in pretty_ok and 0 <= tgt < 4:
                label = f"Mend → Seat {tgt}"
            else:
                label = pretty_ok or f"Option #{src + 1}"
    return seat, verb, label


def _score_shared_macro_for_teammates(
    frame: Any,
    loaded_model: Any,
    kind_name: str,
    acting_seat: int,
    n_seats: int,
    seats_t: Any,
    row_meta: dict[int, tuple[str, str]],
) -> dict[int, list[dict[str, Any]]]:
    """Batch-score shared out-of-combat choices (TREASURE relics, MAP vote, shared EVENT, REST) for teammates."""
    out_moves: dict[int, list[dict[str, Any]]] = {}
    if n_seats <= 1 or acting_seat < 0:
        return out_moves
    if kind_name not in ("TREASURE", "MAP", "REST", "EVENT"):
        return out_moves

    other_seats = [
        s for s in range(n_seats)
        if s != acting_seat and s < len(seats_t) and bool(seats_t[s][SeatCol.ALIVE])
    ]
    if not other_seats:
        return out_moves

    # Identify shared non-potion action rows
    acts_t = _tbl(frame, Table.ACTIONS)
    shared_rows = [
        r for r in range(len(acts_t))
        if r in row_meta and row_meta[r][0] not in ("USE_POTION", "DISCARD_POTION")
    ]
    if len(shared_rows) < 2:
        return out_moves

    act_off = frame.offsets[int(Table.ACTIONS)]
    act_rows = frame.rows[int(Table.ACTIONS)]
    act_cols = N_COLS[int(Table.ACTIONS)]
    opt_off = frame.offsets[int(Table.OPTIONS)]
    opt_rows = frame.rows[int(Table.OPTIONS)]
    opt_cols = N_COLS[int(Table.OPTIONS)]
    rel_off = frame.offsets[int(Table.RELICS)]
    rel_rows = frame.rows[int(Table.RELICS)]
    rel_cols = N_COLS[int(Table.RELICS)]

    cloned_frames = []
    for s in other_seats:
        buf = bytearray(frame.payload)
        w = np.frombuffer(buf, dtype="<i4")
        w[GLOBAL_OFFSET // 4 + int(G.ACTING_SEAT)] = s
        if act_rows > 0:
            aview = w[act_off : act_off + act_rows * act_cols].reshape(act_rows, act_cols)
            aview[:, int(ActionCol.SEAT)] = s
        if opt_rows > 0:
            oview = w[opt_off : opt_off + opt_rows * opt_cols].reshape(opt_rows, opt_cols)
            mask = oview[:, int(OptionCol.SEAT)] == acting_seat
            oview[mask, int(OptionCol.SEAT)] = s
        if rel_rows > 0:
            rview = w[rel_off : rel_off + rel_rows * rel_cols].reshape(rel_rows, rel_cols)
            omask = (rview[:, int(RelicCol.ZONE)] == 2) & (rview[:, int(RelicCol.SEAT)] == acting_seat)
            rview[omask, int(RelicCol.SEAT)] = s
        cloned_frames.append(parse_frame(bytes(buf), verify_hashes=False))

    enc_s = loaded_model.tok.encode_batch(cloned_frames, sort=True)
    batch_s = loaded_model.tok.collate_encoded(enc_s, 0, len(cloned_frames))

    prev_box = loaded_model.raw_score_box[0]
    try:
        loaded_model.raw_score_box[0] = None
        with torch.inference_mode():
            out_s = loaded_model.net(batch_to(batch_s, loaded_model.device, non_blocking=False))
        logits_np = out_s["logits"].detach().float().cpu().numpy()
    finally:
        loaded_model.raw_score_box[0] = prev_box

    for idx, s in enumerate(other_seats):
        # Filter out self-Mend on REST if present
        valid_rows = []
        for r in shared_rows:
            verb, lbl = row_meta[r]
            if kind_name == "REST" and f"Mend → Seat {s}" in lbl:
                continue
            valid_rows.append(r)
        if not valid_rows:
            continue
        row_logits = np.array([float(logits_np[idx, r]) for r in valid_rows], dtype=np.float64)
        finite = np.isfinite(row_logits)
        if not finite.any():
            continue
        valid_rows = [r for r, ok in zip(valid_rows, finite) if ok]
        row_logits = row_logits[finite]
        max_l = float(np.max(row_logits))
        probs = np.exp(row_logits - max_l)
        probs = probs / max(1e-9, float(np.sum(probs)))
        order = np.argsort(-row_logits)
        recs = []
        for oi in order[:6]:
            r = valid_rows[int(oi)]
            verb, lbl = row_meta[r]
            recs.append({
                "row": r,
                "seat": s,
                "verb": verb,
                "label": lbl,
                "prob": round(float(probs[int(oi)]) * 100.0, 1),
                "delta_logit": round(float(row_logits[int(oi)] - max_l), 2),
                "banned": False,
            })
        out_moves[s] = recs
    return out_moves


def tap_inference(frame: Any, loaded_model: Any, out: dict[str, Any], resp: dict[str, Any], game_id: str = "") -> None:
    global _SEQ, _CUR_GAME, _LOCAL_SEAT, _LAST_V, _LAST_ROUND, _LAST_FLOOR, _LAST_KIND, _LAST_HANDS, _LAST_MOVES_BY_SEAT, _BLUNDERS

    gv = frame.gvals
    vocab = loaded_model.vocab
    n_seats = max(1, int(gv[G.N_SEATS]))
    acting_seat = int(gv[G.ACTING_SEAT])
    if acting_seat >= 0:
        _LOCAL_SEAT = acting_seat
    kind_i = int(gv[G.KIND])
    kind_name = Kind(kind_i).name if kind_i in Kind._value2member_map_ else str(kind_i)
    act = int(gv[G.ACT_INDEX]) + 1
    floor = int(gv[G.TOTAL_FLOOR])
    combat_round = int(gv[G.COMBAT_ROUND])

    seats_t = _tbl(frame, Table.SEATS)
    cre_t = _tbl(frame, Table.CREATURES)
    intents_t = _tbl(frame, Table.INTENTS)
    powers_t = _tbl(frame, Table.POWERS)
    cards_t = _tbl(frame, Table.CARDS)
    relics_t = _tbl(frame, Table.RELICS)
    potions_t = _tbl(frame, Table.POTIONS)
    orbs_t = _tbl(frame, Table.ORBS)
    options_t = _tbl(frame, Table.OPTIONS)
    map_t = _tbl(frame, Table.MAP_NODES)

    # Powers by creature row
    pws_by_cre: dict[int, dict[str, int]] = {}
    for pr in powers_t:
        cr_i = int(pr[PowerCol.OWNER_ROW])
        pname = _loc_power(_name(vocab, "power", pr[PowerCol.POWER_ID]))
        amt = int(pr[PowerCol.AMOUNT])
        if pname:
            pws_by_cre.setdefault(cr_i, {})[pname] = amt

    # Intents by creature row + incoming damage per seat
    intents_by_cre: dict[int, list[dict[str, Any]]] = {}
    incoming = [0] * n_seats
    for it in intents_t:
        ow = int(it[IntentCol.OWNER_ROW])
        itype = _pretty(_name(vocab, "enum:IntentType", it[IntentCol.INTENT_TYPE]))
        hits = int(it[IntentCol.HITS])
        dmgs = [int(it[IntentCol.DMG_SEAT0 + s]) for s in range(min(4, n_seats))]
        intents_by_cre.setdefault(ow, []).append({
            "type": itype,
            "hits": hits,
            "dmg": dmgs if (dmgs and dmgs[0] >= 0) else None,
        })
        if 0 <= ow < len(cre_t) and bool(cre_t[ow][CreatureCol.ALIVE]) and dmgs and dmgs[0] >= 0:
            for s in range(min(4, n_seats)):
                if dmgs[s] > 0:
                    incoming[s] += dmgs[s] * max(1, hits)

    enemies_ui = []
    for r, cr in enumerate(cre_t):
        if int(cr[CreatureCol.KIND]) == int(CreatureKind.ENEMY):
            enemies_ui.append({
                "name": _loc_monster(_name(vocab, "monster", cr[CreatureCol.MODEL_ID])),
                "hp": int(cr[CreatureCol.HP]),
                "max_hp": int(cr[CreatureCol.MAX_HP]),
                "block": int(cr[CreatureCol.BLOCK]),
                "alive": bool(cr[CreatureCol.ALIVE]),
                "powers": pws_by_cre.get(r, {}),
                "intents": intents_by_cre.get(r, []),
            })

    hands: list[list[dict[str, Any]]] = [[] for _ in range(n_seats)]
    decks_raw: list[dict[tuple[str, int, int], int]] = [{} for _ in range(n_seats)]
    for cr in cards_t:
        s = int(cr[CardCol.SEAT])
        if not (0 <= s < n_seats):
            continue
        z = int(cr[CardCol.ZONE])
        if z == int(Zone.HAND):
            title = _loc_card(_name(vocab, "card", cr[CardCol.CARD_ID]))
            hands[s].append({
                "title": title,
                "upgrade": int(cr[CardCol.UPGRADE_LEVEL]),
                "cost": int(cr[CardCol.ENERGY_COST]),
                "playable": bool(int(cr[CardCol.HAND_FLAGS]) & 1),
            })
        elif z == int(Zone.DECK):
            title = _loc_card(_name(vocab, "card", cr[CardCol.CARD_ID]))
            key = (title, int(cr[CardCol.UPGRADE_LEVEL]), int(cr[CardCol.ENERGY_COST]))
            decks_raw[s][key] = decks_raw[s].get(key, 0) + max(1, int(cr[CardCol.COUNT]))
    decks: list[list[dict[str, Any]]] = [
        [
            {"title": k[0], "upgrade": k[1], "cost": k[2], "count": cnt}
            for k, cnt in sorted(dmap.items(), key=lambda kv: (-kv[1], kv[0][0]))
        ]
        for dmap in decks_raw
    ]

    relics: list[list[str]] = [[] for _ in range(n_seats)]
    for rr in relics_t:
        s = int(rr[RelicCol.SEAT])
        if 0 <= s < n_seats and int(rr[RelicCol.ZONE]) == 1:
            relics[s].append(_loc_relic(_name(vocab, "relic", rr[RelicCol.RELIC_ID])))

    potions: list[list[str]] = [[] for _ in range(n_seats)]
    for pr in potions_t:
        s = int(pr[PotionCol.SEAT])
        if 0 <= s < n_seats and int(pr[PotionCol.ZONE]) == 1:
            potions[s].append(_loc_potion(_name(vocab, "potion", pr[PotionCol.POTION_ID])))

    orbs: list[list[str]] = [[] for _ in range(n_seats)]
    for ob in orbs_t:
        s = int(ob[OrbCol.SEAT])
        if 0 <= s < n_seats:
            orbs[s].append(_pretty(_name(vocab, "orb", ob[OrbCol.ORB_ID])))

    # Ranked moves split per seat
    moves_by_seat: dict[int, list[dict[str, Any]]] = {s: [] for s in range(n_seats)}
    row_meta: dict[int, tuple[str, str]] = {}
    all_moves = []
    for a in resp.get("actions", []):
        r_idx = int(a["row"])
        s, verb, label = _describe_action(frame, vocab, r_idx, cards_t, cre_t, potions_t, options_t, relics_t, map_t)
        row_meta[r_idx] = (verb, label)
        rec = {
            "row": r_idx,
            "seat": s,
            "verb": verb,
            "label": label,
            "prob": round(float(a.get("prob", 0.0)) * 100.0, 1),
            "delta_logit": round(float(a.get("delta_logit", 0.0)), 2),
            "banned": bool(a.get("banned", False)),
        }
        all_moves.append(rec)
        if 0 <= s < n_seats and len(moves_by_seat[s]) < 6:
            moves_by_seat[s].append(rec)

    # Out-of-combat shared screens: score tailored recommendations for every teammate!
    try:
        mate_moves = _score_shared_macro_for_teammates(
            frame, loaded_model, kind_name, acting_seat, n_seats, seats_t, row_meta
        )
        for s, recs in mate_moves.items():
            if not moves_by_seat.get(s):
                moves_by_seat[s] = recs
    except Exception as _me:
        log.warning("teammate macro scoring skipped: %s", _me)

    # HL-Gauss 51-bin value distribution (already computed in out["value_logits"]!)
    val_probs: list[float] = []
    val_centers: list[float] = []
    if "value_logits" in out and hasattr(loaded_model.net, "val_centers"):
        vp = torch.softmax(out["value_logits"][0].detach().float(), dim=-1).cpu().numpy()
        vc = loaded_model.net.val_centers.detach().float().cpu().numpy()
        val_probs = [round(float(x), 5) for x in vp]
        val_centers = [round(float(x), 3) for x in vc]

    cur_v = float(resp.get("value", 0.0))
    cur_pwin = round(float(resp.get("pwin", 0.5)) * 100.0, 1)

    with _LOCK:
        if game_id and game_id != _CUR_GAME:
            _CUR_GAME = game_id
            _TIMELINE.clear()
            _EVENTS.clear()
            _BLUNDERS = {s: 0 for s in range(n_seats)}
            _LAST_V = None
            _LAST_HANDS = {}
            _LAST_MOVES_BY_SEAT = {}

        _SEQ += 1
        delta_v = 0.0
        if _LAST_V is not None and floor == _LAST_FLOOR and kind_name == "COMBAT" and _LAST_KIND == "COMBAT" and combat_round == _LAST_ROUND:
            delta_v = round(cur_v - _LAST_V, 3)
            cur_hands = {s: [c["title"] for c in hands[s]] for s in range(n_seats)}
            actor_s = -1
            played_title = ""
            for s in range(n_seats):
                old_h = _LAST_HANDS.get(s, [])
                if len(old_h) > len(cur_hands.get(s, [])):
                    rem = list(cur_hands.get(s, []))
                    for title in old_h:
                        if title in rem:
                            rem.remove(title)
                        else:
                            actor_s = s
                            played_title = title
                            break
                    if actor_s >= 0:
                        break

            if actor_s >= 0:
                prev_m = _LAST_MOVES_BY_SEAT.get(actor_s, [])
                best_lbl = prev_m[0]["label"] if prev_m else ""
                best_dl = prev_m[0]["delta_logit"] if prev_m else 0.0
                matched_dl = None
                for m_rec in prev_m:
                    if played_title and played_title in m_rec["label"]:
                        matched_dl = m_rec["delta_logit"]
                        break
                gap = (matched_dl - best_dl) if matched_dl is not None else 0.0
                if (gap <= -2.2 and delta_v <= -0.03) or delta_v <= -0.10:
                    _BLUNDERS[actor_s] = _BLUNDERS.get(actor_s, 0) + 1
                    _EVENTS.appendleft({
                        "seq": _SEQ,
                        "floor": floor,
                        "round": combat_round,
                        "seat": actor_s,
                        "tag": "?? BLUNDER",
                        "tone": "rose",
                        "delta_v": delta_v,
                        "text": f"Seat {actor_s} played {played_title} (AI wanted {best_lbl})",
                    })
                elif delta_v >= 0.10:
                    _EVENTS.appendleft({
                        "seq": _SEQ,
                        "floor": floor,
                        "round": combat_round,
                        "seat": actor_s,
                        "tag": "!! BRILLIANT",
                        "tone": "green",
                        "delta_v": delta_v,
                        "text": f"Seat {actor_s} played {played_title} (+{delta_v:.2f} V swing)",
                    })
                elif abs(delta_v) >= 0.06:
                    _EVENTS.appendleft({
                        "seq": _SEQ,
                        "floor": floor,
                        "round": combat_round,
                        "seat": actor_s,
                        "tag": "PLAY",
                        "tone": "blue" if delta_v >= 0 else "amber",
                        "delta_v": delta_v,
                        "text": f"Seat {actor_s} played {played_title}",
                    })

        if not _TIMELINE or abs(_TIMELINE[-1]["v"] - cur_v) > 1e-4 or _TIMELINE[-1]["fl"] != floor:
            _TIMELINE.append({
                "seq": _SEQ,
                "fl": floor,
                "r": combat_round,
                "k": kind_name,
                "v": round(cur_v, 3),
                "pwin": cur_pwin,
            })

        _LAST_V = cur_v
        _LAST_ROUND = combat_round
        _LAST_FLOOR = floor
        _LAST_KIND = kind_name
        _LAST_HANDS = {s: [c["title"] for c in hands[s]] for s in range(n_seats)}
        _LAST_MOVES_BY_SEAT = moves_by_seat

        seats_ui = []
        for s, sr in enumerate(seats_t):
            cr_row = int(sr[SeatCol.CREATURE_ROW])
            hp = int(sr[SeatCol.HP])
            mhp = int(sr[SeatCol.MAX_HP])
            blk = int(sr[SeatCol.BLOCK])
            inc = incoming[s] if s < len(incoming) else 0
            unblk = max(0, inc - blk)
            seats_ui.append({
                "seat": s,
                "character": _pretty(_name(vocab, "character", sr[SeatCol.CHARACTER_ID])),
                "hp": hp,
                "max_hp": mhp,
                "block": blk,
                "incoming": inc,
                "unblocked": unblk,
                "lethal": bool(unblk >= hp and hp > 0 and kind_name == "COMBAT"),
                "energy": int(sr[SeatCol.ENERGY]),
                "max_energy": int(sr[SeatCol.MAX_ENERGY]),
                "gold": int(sr[SeatCol.GOLD]),
                "alive": bool(sr[SeatCol.ALIVE]),
                "ready": bool(sr[SeatCol.READY_TO_END_TURN]),
                "hand_count": int(sr[SeatCol.HAND_COUNT]),
                "draw_count": int(sr[SeatCol.DRAW_COUNT]),
                "discard_count": int(sr[SeatCol.DISCARD_COUNT]),
                "powers": pws_by_cre.get(cr_row, {}),
                "hand": hands[s],
                "deck": decks[s],
                "relics": relics[s],
                "potions": potions[s],
                "orbs": orbs[s],
                "blunders": _BLUNDERS.get(s, 0),
                "moves": moves_by_seat.get(s, []),
            })

        payload = {
            "active": True,
            "seq": _SEQ,
            "ts": time.time(),
            "game": game_id,
            "act": act,
            "floor": floor,
            "round": combat_round,
            "kind": kind_name,
            "n_seats": n_seats,
            "acting_seat": acting_seat,
            "local_seat": _LOCAL_SEAT,
            "hold_for_ally": bool(
                kind_name == "COMBAT"
                and all_moves
                and all_moves[0]["seat"] != _LOCAL_SEAT
                and moves_by_seat.get(_LOCAL_SEAT)
                and all_moves[0]["prob"] >= moves_by_seat[_LOCAL_SEAT][0]["prob"] * 1.15
            ),
            "model": resp.get("model"),
            "version": resp.get("version"),
            "pwin": cur_pwin,
            "value": round(cur_v, 3),
            "delta_v": delta_v,
            "floors_pred": round(float(resp.get("floors_pred", 0.0)), 1),
            "hp_pred": round(float(resp["hp_pred"]) * 100.0, 0) if resp.get("hp_pred") is not None else None,
            "entropy": round(float(resp.get("entropy", 0.0)), 2),
            "entropy_norm": round(float(resp.get("entropy_norm", 0.0)), 2),
            "infer_ms": round(float(resp.get("infer_ms", 0.0)), 1),
            "val_centers": val_centers,
            "val_probs": val_probs,
            "seats": seats_ui,
            "enemies": enemies_ui,
            "top_global": all_moves[:6],
            "timeline": list(_TIMELINE),
            "events": list(_EVENTS),
        }

    tmp = OUT_PATH.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(payload), encoding="utf-8")
    tmp.replace(OUT_PATH)
    try:
        ftmp = OUT_PATH.with_name("last_frame.bin.tmp")
        ftmp.write_bytes(bytes(frame.payload))
        ftmp.replace(OUT_PATH.with_name("last_frame.bin"))
    except Exception:
        pass
