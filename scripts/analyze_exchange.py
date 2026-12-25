#!/usr/bin/env python3
"""Summarize and inspect STS2AIAgent exchange JSONL logs.

Usage:
    python scripts/analyze_exchange.py path/to/RUN.jsonl
    python scripts/analyze_exchange.py path/to/RUN.jsonl --decisions
    python scripts/analyze_exchange.py path/to/RUN.jsonl --floor 11 17
    python scripts/analyze_exchange.py path/to/RUN.jsonl --turn 73 84 85
    python scripts/analyze_exchange.py path/to/RUN.jsonl --json
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from collections import Counter, defaultdict
from pathlib import Path
from typing import Any

PLACEHOLDER_RE = re.compile(r"\{[A-Za-z][A-Za-z0-9_]*\}")
STATE_MARKERS = ("Latest compact game state:\n", "Current compact game state:\n")


def load_records(path: Path) -> list[dict[str, Any]]:
    text = path.read_text(encoding="utf-8")
    return [json.loads(line) for line in text.splitlines() if line.strip()]


def _apply_json_diff(base: dict[str, Any], diff: dict[str, Any]) -> dict[str, Any]:
    out = json.loads(json.dumps(base))
    for key in diff.get("$del") or []:
        if isinstance(key, str):
            out.pop(key, None)
    for key, val in diff.items():
        if key == "$del":
            continue
        if isinstance(val, dict) and isinstance(out.get(key), dict) and ("$del" in val or not any(k == "$set" for k in val)):
            out[key] = _apply_json_diff(out[key], val)
        else:
            out[key] = json.loads(json.dumps(val))
    return out


def _parse_user_state_content(content: Any) -> dict[str, Any] | None:
    if isinstance(content, dict):
        return content
    if isinstance(content, str):
        for marker in STATE_MARKERS:
            if marker in content:
                raw = content.split(marker, 1)[1]
                try:
                    parsed = json.loads(raw)
                    return parsed if isinstance(parsed, dict) else None
                except json.JSONDecodeError:
                    return None
        stripped = content.lstrip()
        if stripped.startswith("{"):
            try:
                parsed = json.loads(stripped)
                return parsed if isinstance(parsed, dict) else None
            except json.JSONDecodeError:
                return None
    return None


def _reconstruct_round_state(
    round_obj: dict[str, Any],
    last_state: dict[str, Any] | None,
    prev_round_state: dict[str, Any] | None,
) -> dict[str, Any] | None:
    msgs = round_obj.get("request_messages") or []
    found: dict[str, Any] | None = None
    for msg in msgs:
        if msg.get("role") != "user":
            continue
        if msg.get("unchanged") is True and last_state is not None:
            found = last_state
            continue
        if isinstance(msg.get("content_diff"), dict) and last_state is not None:
            found = _apply_json_diff(last_state, msg["content_diff"])
            last_state = found
            continue
        parsed = _parse_user_state_content(msg.get("content"))
        if parsed is not None:
            found = parsed
            last_state = parsed
    if found is None and (round_obj.get("prefix_messages_omitted") or 0) > 0:
        return prev_round_state or last_state
    return found


def extract_request_state(round_obj: dict[str, Any]) -> dict[str, Any] | None:
    return _reconstruct_round_state(round_obj, None, None)


def _round_usage(round_obj: dict[str, Any], rec: dict[str, Any]) -> tuple[int, int, int]:
    u = round_obj.get("usage")
    if not isinstance(u, dict):
        u = rec.get("usage") if isinstance(rec.get("usage"), dict) else {}
    pt = int(u.get("prompt_tokens") or 0)
    ct = int(u.get("completion_tokens") or 0)
    tt = int(u.get("total_tokens") or (pt + ct))
    return pt, ct, tt


def _format_error(err: Any) -> str:
    if isinstance(err, dict):
        code = err.get("code") or "error"
        msg = err.get("message") or ""
        return f"{code} ({msg})" if msg else str(code)
    return str(err)


def _format_then(steps: list[dict[str, Any]]) -> str:
    parts = []
    for s in steps:
        parts.append(
            f"{s.get('action')}(cid={s.get('card_cid')},i={s.get('option_index')},t={s.get('target_index')})"
        )
    return " -> ".join(parts)


def analyze(records: list[dict[str, Any]]) -> dict[str, Any]:
    if not records:
        return {"total_turns": 0, "turns": [], "anomalies": {}}

    first, last = records[0], records[-1]
    round_counts: Counter[int] = Counter()
    action_counts: Counter[str] = Counter()
    outcome_counts: Counter[str] = Counter()
    status_counts: Counter[str] = Counter()
    error_counts: Counter[str] = Counter()
    tool_counts: Counter[str] = Counter()
    then_lengths: Counter[int] = Counter()
    then_outcomes: Counter[str] = Counter()
    screen_stats: dict[str, dict[str, Any]] = defaultdict(
        lambda: {"rounds": 0, "lat_ms": 0, "max_lat_ms": 0, "prompt_tokens": 0, "completion_tokens": 0}
    )

    total_rounds = 0
    total_latency_ms = 0
    turn_latencies: list[int] = []
    prompt_total = 0
    completion_total = 0
    total_tokens = 0
    prompt_per_round: list[int] = []
    completion_per_round: list[int] = []
    reasoning_chars: list[int] = []
    reasoning_missing = 0
    then_uses = 0
    then_steps = 0

    errors: list[dict[str, Any]] = []
    waits: list[dict[str, Any]] = []
    multi_round: list[dict[str, Any]] = []
    game_data_calls: list[dict[str, Any]] = []
    placeholder_leaks: set[str] = set()
    blank_shop_slots: list[dict[str, Any]] = []
    turns: list[dict[str, Any]] = []

    last_user_state: dict[str, Any] | None = None
    for idx, rec in enumerate(records, 1):
        rounds = rec.get("rounds") or []
        total_rounds += len(rounds)
        round_counts[len(rounds)] += 1

        acted = rec.get("acted")
        outcome = rec.get("action_outcome")
        action_counts[str(acted)] += 1
        outcome_counts[str(outcome)] += 1

        req_state = _reconstruct_round_state(rounds[0], last_user_state, None) if rounds else None
        if req_state is not None:
            last_user_state = req_state
        screen = str(req_state.get("screen")) if req_state and req_state.get("screen") else "?"
        run_s = (req_state.get("run") or {}) if req_state else {}
        floor = run_s.get("floor")
        hp = run_s.get("hp")
        gold = run_s.get("gold")
        combat_turn = req_state.get("turn") if req_state else None

        # Detect unresolved placeholders in run descriptions (only need to inspect state once per turn)
        if req_state:
            for desc in run_s.get("relic_descriptions") or []:
                if isinstance(desc, str):
                    for m in PLACEHOLDER_RE.findall(desc):
                        placeholder_leaks.add(f"relic_descriptions:{m}")
            for pot in run_s.get("potions") or []:
                if isinstance(pot, dict) and isinstance(pot.get("description"), str):
                    for m in PLACEHOLDER_RE.findall(pot["description"]):
                        placeholder_leaks.add(f"potions:{m}")
            shop = req_state.get("shop")
            if isinstance(shop, dict) and shop.get("open"):
                for card in shop.get("cards") or []:
                    if isinstance(card, dict) and (not card.get("card_id") or card.get("price") == 0):
                        blank_shop_slots.append({"turn": idx, "floor": floor, "i": card.get("i"), "card": card})

        t_lat = 0
        t_pt = 0
        t_ct = 0
        t_tt = 0
        calls: list[dict[str, Any]] = []
        turn_errors: list[str] = []

        for r in rounds:
            lat = int(r.get("latency_ms") or 0)
            t_lat += lat
            total_latency_ms += lat
            pt, ct, tt = _round_usage(r, rec)
            t_pt += pt
            t_ct += ct
            t_tt += tt
            prompt_total += pt
            completion_total += ct
            total_tokens += tt
            if pt:
                prompt_per_round.append(pt)
            if ct:
                completion_per_round.append(ct)

            r_state = _reconstruct_round_state(r, last_user_state, req_state) or req_state
            if r_state is not None:
                last_user_state = r_state
            r_scr = str(r_state.get("screen")) if r_state and r_state.get("screen") else screen
            ss = screen_stats[r_scr]
            ss["rounds"] += 1
            ss["lat_ms"] += lat
            ss["max_lat_ms"] = max(ss["max_lat_ms"], lat)
            ss["prompt_tokens"] += pt
            ss["completion_tokens"] += ct

            reas = r.get("reasoning") or ""
            if reas:
                reasoning_chars.append(len(reas))
            else:
                reasoning_missing += 1

            for tc in r.get("tool_calls") or []:
                tname = str(tc.get("name"))
                tool_counts[tname] += 1
                raw_args = tc.get("arguments")
                if isinstance(raw_args, str):
                    try:
                        parsed_args = json.loads(raw_args)
                        args = parsed_args if isinstance(parsed_args, dict) else {"raw": raw_args}
                    except json.JSONDecodeError:
                        args = {"raw": raw_args}
                elif isinstance(raw_args, dict):
                    args = raw_args
                else:
                    args = {}
                raw_res = tc.get("result")
                if isinstance(raw_res, str):
                    try:
                        res = json.loads(raw_res)
                    except json.JSONDecodeError:
                        res = {"raw": raw_res}
                else:
                    res = raw_res if isinstance(raw_res, dict) else {}
                call_info: dict[str, Any] = {
                    "round": r.get("round"),
                    "name": tname,
                    "args": args,
                    "status": res.get("status") if isinstance(res, dict) else None,
                    "message": res.get("message") if isinstance(res, dict) else None,
                    "error": res.get("error") if isinstance(res, dict) else None,
                }
                if tname.startswith("get_"):
                    res_text = json.dumps(res, ensure_ascii=False)
                    for m in PLACEHOLDER_RE.findall(res_text):
                        placeholder_leaks.add(f"{tname}:{args.get('item_id') or args.get('collection')}:{m}")
                    game_data_calls.append(
                        {
                            "turn": idx,
                            "floor": floor,
                            "screen": r_scr,
                            "tool": tname,
                            "args": args,
                            "result_bytes": len(res_text),
                        }
                    )
                if tname == "act":
                    act_name = args.get("action")
                    st = res.get("status") if isinstance(res, dict) else None
                    status_counts[str(st)] += 1
                    err = res.get("error") if isinstance(res, dict) else None
                    if err:
                        efmt = _format_error(err)
                        error_counts[efmt] += 1
                        turn_errors.append(f"{act_name}: {efmt}")
                    elif st and st != "completed":
                        msg = res.get("message") if isinstance(res, dict) else ""
                        turn_errors.append(f"{act_name}: status={st} ({msg})")
                    th = args.get("then")
                    if isinstance(th, list) and th:
                        then_uses += 1
                        then_steps += len(th)
                        then_lengths[len(th)] += 1
                        then_outcomes[str(st if not err else "error")] += 1
                calls.append(call_info)

        turn_latencies.append(t_lat)
        if turn_errors or outcome not in ("completed", "ok", None):
            errors.append({"turn": idx, "floor": floor, "screen": screen, "outcome": outcome, "errors": turn_errors})
        if acted == "wait_until_actionable" or any(c["name"] == "wait_until_actionable" for c in calls):
            ar = ((req_state or {}).get("combat") or {}).get("action_readiness") or {}
            waits.append({"turn": idx, "floor": floor, "screen": screen, "reason": ar.get("reason"), "latency_ms": t_lat})
        if len(rounds) > 1:
            multi_round.append({"turn": idx, "floor": floor, "screen": screen, "rounds": len(rounds), "calls": calls})

        turns.append(
            {
                "turn": idx,
                "floor": floor,
                "screen": screen,
                "hp": hp,
                "gold": gold,
                "combat_turn": combat_turn,
                "rounds": len(rounds),
                "latency_ms": t_lat,
                "prompt_tokens": t_pt,
                "completion_tokens": t_ct,
                "total_tokens": t_tt,
                "acted": acted,
                "outcome": outcome,
                "plan_stop_reason": rec.get("plan_stop_reason"),
                "finish_reasons": [r.get("finish_reason") for r in rounds if r.get("finish_reason")],
                "calls": calls,
                "req_state": req_state,
                "raw_rounds": rounds,
            }
        )

    return {
        "run_id": first.get("run_id"),
        "model": first.get("model"),
        "start": first.get("timestamp"),
        "end": last.get("timestamp"),
        "total_turns": len(records),
        "total_rounds": total_rounds,
        "round_counts": dict(sorted(round_counts.items())),
        "total_latency_ms": total_latency_ms,
        "avg_latency_ms": total_latency_ms / len(records),
        "max_latency_ms": max(turn_latencies) if turn_latencies else 0,
        "total_tokens": total_tokens,
        "prompt_tokens": prompt_total,
        "completion_tokens": completion_total,
        "avg_prompt_tokens_per_round": (sum(prompt_per_round) / len(prompt_per_round)) if prompt_per_round else 0,
        "avg_completion_tokens_per_round": (
            sum(completion_per_round) / len(completion_per_round) if completion_per_round else 0
        ),
        "min_prompt_tokens": min(prompt_per_round) if prompt_per_round else 0,
        "max_prompt_tokens": max(prompt_per_round) if prompt_per_round else 0,
        "min_completion_tokens": min(completion_per_round) if completion_per_round else 0,
        "max_completion_tokens": max(completion_per_round) if completion_per_round else 0,
        "avg_reasoning_chars": (sum(reasoning_chars) / len(reasoning_chars)) if reasoning_chars else 0,
        "reasoning_missing_rounds": reasoning_missing,
        "screen_stats": dict(screen_stats),
        "tool_counts": dict(tool_counts.most_common()),
        "action_counts": dict(action_counts.most_common()),
        "outcome_counts": dict(outcome_counts.most_common()),
        "status_counts": dict(status_counts.most_common()),
        "error_counts": dict(error_counts.most_common()),
        "then_uses": then_uses,
        "then_steps": then_steps,
        "then_lengths": dict(sorted(then_lengths.items())),
        "then_outcomes": dict(then_outcomes.most_common()),
        "anomalies": {
            "errors": errors,
            "waits": waits,
            "multi_round": multi_round,
            "game_data_calls": game_data_calls,
            "placeholder_leaks": sorted(placeholder_leaks),
            "blank_shop_slots": blank_shop_slots,
        },
        "turns": turns,
    }


def _format_non_combat(turn: dict[str, Any]) -> list[str]:
    rs = turn["req_state"] or {}
    scr = turn["screen"]
    lines = [f"\n--- T{turn['turn']:02d} F{turn['floor']} {scr} HP={turn['hp']} G={turn['gold']} ---"]
    if scr == "EVENT":
        ev = rs.get("event") or {}
        lines.append(f"  event={ev.get('id')} finished={ev.get('finished')}")
        for opt in ev.get("options") or []:
            flags = "".join(
                f for cond, f in ((opt.get("locked"), " [LOCKED]"), (opt.get("proceed"), " [PROCEED]"), (opt.get("kill"), " [KILL]")) if cond
            )
            lines.append(f"  [{opt.get('i')}]{flags}: {opt.get('line')}")
    elif scr == "MAP":
        mp = rs.get("map") or {}
        ra = mp.get("route_advice") or {}
        lines.append(f"  current={mp.get('current')} recommended_i={ra.get('recommended_i')}")
        for opt in mp.get("options") or []:
            lines.append(f"  [{opt.get('i')}]: {opt.get('line')}")
    elif scr == "REWARD":
        rw = rs.get("reward") or {}
        for c in rw.get("cards") or []:
            lines.append(f"  card[{c.get('i')}]: {c.get('card_id')} | {c.get('line')}")
        for r in rw.get("rewards") or []:
            lines.append(f"  reward[{r.get('i')}]: {r.get('line')} (claimable={r.get('claimable')})")
    elif scr == "SHOP":
        sh = rs.get("shop") or {}
        lines.append(f"  open={sh.get('open')} remove={sh.get('remove')}")
        if sh.get("open"):
            for c in sh.get("cards") or []:
                sale = "SALE " if c.get("on_sale") else ""
                aff = "" if c.get("affordable") else " (unaffordable)"
                lines.append(f"  card[{c.get('i')}]: {c.get('card_id')} {c.get('price')}g {sale}{aff}| {c.get('line')}")
            for rel in sh.get("relics") or []:
                lines.append(f"  relic[{rel.get('i')}]: {rel.get('relic_id')} {rel.get('price')}g aff={rel.get('affordable')} | {rel.get('line')}")
            for pot in sh.get("potions") or []:
                lines.append(f"  potion[{pot.get('i')}]: {pot.get('potion_id')} {pot.get('price')}g aff={pot.get('affordable')} | {pot.get('line')}")
    elif scr == "REST":
        rt = rs.get("rest") or {}
        for opt in rt.get("options") or []:
            lines.append(f"  [{opt.get('i')}]: {opt.get('option_id')} enabled={opt.get('enabled')} | {opt.get('line')}")
    elif scr == "CARD_SELECTION":
        sel = rs.get("selection") or {}
        lines.append(f"  kind={sel.get('kind')} prompt={sel.get('prompt')} can_skip={sel.get('can_skip')}")
        for c in (sel.get("cards") or [])[:25]:
            lines.append(f"  [{c.get('i')}]: {c.get('card_id')} | {c.get('line')}")
    for c in turn["calls"]:
        if c["name"] == "act":
            a = c["args"]
            brief = {k: v for k, v in a.items() if k not in ("action", "reason")}
            lines.append(f"  -> {a.get('action')} {brief} [{c['status']}] reason={a.get('reason')}")
        else:
            lines.append(f"  -> {c['name']} {c['args']}")
    return lines


def _format_combat(turn: dict[str, Any]) -> list[str]:
    rs = turn["req_state"] or {}
    c = rs.get("combat") or {}
    pl = c.get("player") or {}
    th = c.get("threat") or {}
    ens = c.get("enemies") or []
    pots = [p.get("line") for p in ((rs.get("run") or {}).get("potions") or []) if "Empty" not in (p.get("line") or "")]
    lines = [
        f"\nT{turn['turn']:02d} F{turn['floor']} cT={turn['combat_turn']} HP={pl.get('hp')} B={pl.get('block')} E={pl.get('energy')} powers={pl.get('powers')} pots={pots}",
        f"  threat: inc={th.get('incoming')} need={th.get('block_needed')} maxB={(th.get('max_block') or {}).get('block')} kill_opts={[(k.get('enemy'), k.get('killable'), k.get('damage')) for k in (th.get('kill_options') or [])]}",
        "  enemies: "
        + str(
            [
                (
                    e.get("i"),
                    e.get("name"),
                    e.get("hp"),
                    f"B{e.get('block', 0)}",
                    e.get("intent"),
                    [(it.get("intent_type"), it.get("damage"), it.get("hits")) for it in (e.get("intents") or [])],
                    e.get("powers"),
                )
                for e in ens
            ]
        ),
        "  hand: "
        + str(
            [
                (h.get("cid"), h.get("card_id"), f"E{h.get('energy_cost')}", "P" if h.get("playable") else "X")
                for h in (c.get("hand") or [])
            ]
        ),
    ]
    for call in turn["calls"]:
        a = call["args"]
        if call["name"] == "act":
            th_str = f" THEN {_format_then(a['then'])}" if isinstance(a.get("then"), list) and a["then"] else ""
            lines.append(
                f"  ACT[{call['status']}]: {a.get('action')}(cid={a.get('card_cid')},i={a.get('option_index')},t={a.get('target_index')}){th_str}"
            )
            if call["message"] and call["message"] != "Action completed.":
                lines.append(f"     MSG: {call['message']}")
            if call["error"]:
                lines.append(f"     ERR: {_format_error(call['error'])}")
        else:
            lines.append(f"  TOOL: {call['name']} {a}")
    return lines


def format_report(
    data: dict[str, Any],
    show_summary: bool,
    show_decisions: bool,
    show_combat: bool,
    floors: set[int],
    turn_nums: set[int],
    max_reasoning: int,
) -> str:
    out: list[str] = []
    if data["total_turns"] == 0:
        return "Empty exchange log."

    if show_summary:
        out.append(f"RUN: {data['run_id']}  MODEL: {data['model']}")
        out.append(f"TIME: {data['start']} -> {data['end']}")
        out.append(
            f"TURNS: {data['total_turns']}  ROUNDS: {data['total_rounds']} "
            f"(avg {data['total_rounds'] / data['total_turns']:.2f}/turn, dist={data['round_counts']})"
        )
        out.append(
            f"LATENCY: {data['total_latency_ms'] / 1000:.1f}s "
            f"(avg {data['avg_latency_ms'] / 1000:.2f}s/turn, max {data['max_latency_ms'] / 1000:.2f}s)"
        )
        out.append(
            f"TOKENS: {data['total_tokens']:,} "
            f"(prompt {data['prompt_tokens']:,}, completion {data['completion_tokens']:,}) | "
            f"prompt/rd avg {data['avg_prompt_tokens_per_round']:.0f} ({data['min_prompt_tokens']}-{data['max_prompt_tokens']}), "
            f"comp/rd avg {data['avg_completion_tokens_per_round']:.0f} ({data['min_completion_tokens']}-{data['max_completion_tokens']})"
        )
        out.append(f"TOOLS: {data['tool_counts']}")
        out.append(f"ACTED: {data['action_counts']}")
        out.append(f"OUTCOMES: {data['outcome_counts']}  STATUSES: {data['status_counts']}")
        out.append(
            f"THEN CHAINS: {data['then_uses']} uses, {data['then_steps']} steps "
            f"(len={data['then_lengths']}, outcomes={data['then_outcomes']})"
        )
        out.append("\n=== BY SCREEN ===")
        for scr, ss in sorted(data["screen_stats"].items(), key=lambda kv: -kv[1]["rounds"]):
            n = ss["rounds"]
            out.append(
                f"  {scr:<15} n={n:2d}  avg_lat={ss['lat_ms']/n:7.0f}ms  max={ss['max_lat_ms']:6.0f}ms  "
                f"avg_pt={ss['prompt_tokens']/n:6.0f}  avg_ct={ss['completion_tokens']/n:5.0f}"
            )
        anom = data["anomalies"]
        out.append("\n=== ANOMALIES ===")
        out.append(f"  errors/non-completed: {len(anom['errors'])}")
        for e in anom["errors"]:
            out.append(f"    T{e['turn']:02d} F{e['floor']} {e['screen']} outcome={e['outcome']} {e['errors']}")
        out.append(f"  wait_until_actionable: {len(anom['waits'])}")
        for w in anom["waits"]:
            out.append(f"    T{w['turn']:02d} F{w['floor']} {w['screen']} reason={w['reason']} lat={w['latency_ms']}ms")
        out.append(f"  multi-round turns: {len(anom['multi_round'])}")
        for mr in anom["multi_round"]:
            out.append(f"    T{mr['turn']:02d} F{mr['floor']} {mr['screen']} rounds={mr['rounds']}")
        out.append(f"  game_data calls: {len(anom['game_data_calls'])}")
        for gd in anom["game_data_calls"]:
            out.append(f"    T{gd['turn']:02d} F{gd['floor']} {gd['screen']} {gd['tool']} {gd['args']} ({gd['result_bytes']}B)")
        if anom["placeholder_leaks"]:
            out.append(f"  placeholder leaks ({len(anom['placeholder_leaks'])}): {anom['placeholder_leaks']}")
        if anom["blank_shop_slots"]:
            out.append(
                f"  blank/zero-price shop card slots ({len(anom['blank_shop_slots'])}): "
                f"{[(b['turn'], b['i']) for b in anom['blank_shop_slots']]}"
            )

        out.append("\n=== TIMELINE ===")
        for t in data["turns"]:
            c_str = " | ".join(
                f"r{c['round']}:{c['name']}"
                + (f"({c['args'].get('action')})[{c['status']}]" if c["name"] == "act" else f"[{c['status']}]")
                for c in t["calls"]
            )
            extra = []
            if t.get("plan_stop_reason") and t["plan_stop_reason"] != "completed":
                extra.append(f"plan={t['plan_stop_reason']}")
            if t.get("finish_reasons") and any(fr != "tool_calls" and fr != "stop" for fr in t["finish_reasons"]):
                extra.append(f"fr={','.join(t['finish_reasons'])}")
            extra_str = (" " + " ".join(extra)) if extra else ""
            out.append(
                f"T{t['turn']:02d} F{str(t['floor']):>2} {t['screen']:<14} HP={str(t['hp']):<6} G={str(t['gold']):<3} "
                f"cT={str(t['combat_turn']):<4} r={t['rounds']} {t['latency_ms']:>5}ms tok={t['prompt_tokens']}+{t['completion_tokens']} "
                f"acted={t['acted']} ({t['outcome']}){extra_str} :: {c_str}"
            )

    if show_decisions:
        out.append("\n=== NON-COMBAT DECISIONS ===")
        for t in data["turns"]:
            if t["screen"] != "COMBAT":
                out.extend(_format_non_combat(t))

    if show_combat:
        out.append("\n=== COMBAT TURNS ===")
        for t in data["turns"]:
            if t["screen"] == "COMBAT":
                out.extend(_format_combat(t))

    if floors:
        out.append(f"\n=== DRILL-DOWN FLOORS {sorted(floors)} ===")
        for t in data["turns"]:
            if t["floor"] in floors:
                out.extend(_format_combat(t) if t["screen"] == "COMBAT" else _format_non_combat(t))

    if turn_nums:
        out.append(f"\n=== DRILL-DOWN TURNS {sorted(turn_nums)} ===")
        for t in data["turns"]:
            if t["turn"] in turn_nums:
                out.extend(_format_combat(t) if t["screen"] == "COMBAT" else _format_non_combat(t))
                for r in t["raw_rounds"]:
                    reas = r.get("reasoning") or ""
                    if max_reasoning and len(reas) > max_reasoning:
                        reas = reas[:max_reasoning] + "... [truncated]"
                    if reas:
                        out.append(f"  [r{r.get('round')} reasoning]: {reas}")

    return "\n".join(out)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Analyze an STS2AIAgent exchange JSONL log.")
    parser.add_argument("path", type=Path, help="Path to exchange .jsonl file")
    parser.add_argument("--summary", action="store_true", help="Print run summary and timeline (default)")
    parser.add_argument("--decisions", action="store_true", help="Print non-combat decisions with alternatives")
    parser.add_argument("--combat", action="store_true", help="Print compact combat turns")
    parser.add_argument("--floor", type=int, nargs="+", default=[], help="Drill down into specific floor(s)")
    parser.add_argument("--turn", type=int, nargs="+", default=[], help="Drill down into specific 1-based turn(s)")
    parser.add_argument("--max-reasoning", type=int, default=1200, help="Max reasoning chars per round in --turn (0 = unlimited)")
    parser.add_argument("--json", action="store_true", help="Emit summary JSON (without raw request states)")
    parser.add_argument("--out", type=Path, default=None, help="Write output to file instead of stdout")
    args = parser.parse_args(argv)

    records = load_records(args.path.expanduser())
    data = analyze(records)

    if args.json:
        slim = dict(data)
        slim["turns"] = [
            {k: v for k, v in t.items() if k not in ("req_state", "raw_rounds")} for t in data["turns"]
        ]
        output = json.dumps(slim, indent=2, ensure_ascii=False)
    else:
        default_summary = not (args.decisions or args.combat or args.floor or args.turn)
        output = format_report(
            data,
            show_summary=args.summary or default_summary,
            show_decisions=args.decisions,
            show_combat=args.combat,
            floors=set(args.floor),
            turn_nums=set(args.turn),
            max_reasoning=args.max_reasoning,
        )

    if args.out:
        args.out.write_text(output + "\n", encoding="utf-8")
        print(f"Wrote {args.out}")
    else:
        print(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
