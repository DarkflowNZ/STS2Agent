#!/usr/bin/env python3
"""Unit tests for scripts/analyze_exchange.py."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT_PATH = Path(__file__).with_name("analyze_exchange.py")
spec = importlib.util.spec_from_file_location("analyze_exchange", SCRIPT_PATH)
assert spec and spec.loader
analyze_exchange = importlib.util.module_from_spec(spec)
sys.modules["analyze_exchange"] = analyze_exchange
spec.loader.exec_module(analyze_exchange)


def _msg_state(state: dict) -> list[dict]:
    return [
        {"role": "system", "id": "s1", "content": "sys"},
        {"role": "user", "content": "Latest compact game state:\n" + json.dumps(state)},
    ]


class AnalyzeExchangeTests(unittest.TestCase):
    def _sample_records(self) -> list[dict]:
        return [
            {
                "run_id": "TEST1",
                "model": "test-model",
                "timestamp": "2026-01-01T00:00:00+00:00",
                "acted": "buy_card",
                "action_outcome": "completed",
                "rounds": [
                    {
                        "round": 1,
                        "latency_ms": 1200,
                        "usage": {"prompt_tokens": 1000, "completion_tokens": 200, "total_tokens": 1200},
                        "reasoning": "Buying card 0.",
                        "request_messages": _msg_state(
                            {
                                "screen": "SHOP",
                                "run": {
                                    "floor": 4,
                                    "hp": "70/80",
                                    "gold": 100,
                                    "relic_descriptions": ["Heal {Heal} HP."],
                                    "potions": [],
                                },
                                "shop": {
                                    "open": True,
                                    "cards": [
                                        {"i": 0, "card_id": "INFLAME", "price": 50, "affordable": True, "line": "Inflame"},
                                        {"i": 1, "card_id": "", "price": 0, "affordable": False, "line": " [0 Energy] | 0g"},
                                    ],
                                },
                            }
                        ),
                        "tool_calls": [
                            {
                                "name": "act",
                                "arguments": {"action": "buy_card", "option_index": 0, "reason": "Good scaling."},
                                "result": {"status": "completed", "message": "Action completed."},
                            }
                        ],
                    }
                ],
            },
            {
                "run_id": "TEST1",
                "model": "test-model",
                "timestamp": "2026-01-01T00:01:00+00:00",
                "acted": "end_turn",
                "action_outcome": "completed",
                "rounds": [
                    {
                        "round": 1,
                        "latency_ms": 2000,
                        "usage": {"prompt_tokens": 1500, "completion_tokens": 300, "total_tokens": 1800},
                        "reasoning": "Look up potion first.",
                        "request_messages": _msg_state(
                            {
                                "screen": "COMBAT",
                                "turn": 2,
                                "run": {"floor": 5, "hp": "60/80", "gold": 50, "relic_descriptions": [], "potions": []},
                                "combat": {
                                    "player": {"hp": "60/80", "block": 0, "energy": 0, "powers": []},
                                    "threat": {"incoming": 10, "block_needed": 10, "max_block": {"block": 0}, "kill_options": []},
                                    "enemies": [{"i": 0, "name": "Slime", "hp": "20/20", "block": 0, "intent": "HIT", "intents": []}],
                                    "hand": [],
                                },
                            }
                        ),
                        "tool_calls": [
                            {
                                "name": "get_game_data_item",
                                "arguments": {"collection": "potions", "item_id": "EXPLOSIVE_AMPOULE"},
                                "result": {"description": "Deal {Damage} damage."},
                            }
                        ],
                    },
                    {
                        "round": 2,
                        "latency_ms": 1000,
                        "usage": {"prompt_tokens": 1600, "completion_tokens": 100, "total_tokens": 1700},
                        "reasoning": "No legal cards left.",
                        "request_messages": [],
                        "tool_calls": [
                            {
                                "name": "act",
                                "arguments": {"action": "play_card", "card_cid": 99, "then": [{"action": "end_turn"}]},
                                "result": {"error": {"code": "invalid_action", "message": "Not available"}},
                            },
                            {
                                "name": "act",
                                "arguments": {"action": "end_turn", "reason": "Done."},
                                "result": {"status": "completed", "message": "Action completed."},
                            },
                        ],
                    },
                ],
            },
            {
                "run_id": "TEST1",
                "model": "test-model",
                "timestamp": "2026-01-01T00:02:00+00:00",
                "acted": "return_to_main_menu",
                "action_outcome": "completed",
                "rounds": [],
            },
        ]

    def test_analyze_aggregates_and_anomalies(self) -> None:
        data = analyze_exchange.analyze(self._sample_records())
        self.assertEqual(data["total_turns"], 3)
        self.assertEqual(data["total_rounds"], 3)
        self.assertEqual(data["prompt_tokens"], 4100)
        self.assertEqual(data["completion_tokens"], 600)
        self.assertEqual(data["total_tokens"], 4700)
        self.assertEqual(data["then_uses"], 1)
        self.assertEqual(data["then_steps"], 1)

        anom = data["anomalies"]
        self.assertEqual(len(anom["errors"]), 1)
        self.assertEqual(len(anom["multi_round"]), 1)
        self.assertEqual(len(anom["game_data_calls"]), 1)
        self.assertEqual(len(anom["blank_shop_slots"]), 1)
        self.assertIn("relic_descriptions:{Heal}", anom["placeholder_leaks"])
        self.assertIn("get_game_data_item:EXPLOSIVE_AMPOULE:{Damage}", anom["placeholder_leaks"])

    def test_cli_modes_and_json_output(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            log = Path(tmp) / "run.jsonl"
            log.write_text("\n".join(json.dumps(r) for r in self._sample_records()), encoding="utf-8")
            out_json = Path(tmp) / "out.json"
            rc = analyze_exchange.main([str(log), "--json", "--out", str(out_json)])
            self.assertEqual(rc, 0)
            payload = json.loads(out_json.read_text(encoding="utf-8"))
            self.assertEqual(payload["run_id"], "TEST1")
            self.assertNotIn("req_state", payload["turns"][0])

            report = analyze_exchange.format_report(
                analyze_exchange.analyze(self._sample_records()),
                show_summary=False,
                show_decisions=True,
                show_combat=False,
                floors={5},
                turn_nums={2},
                max_reasoning=50,
            )
            self.assertIn("NON-COMBAT DECISIONS", report)
            self.assertIn("INFLAME", report)
            self.assertIn("DRILL-DOWN FLOORS [5]", report)
            self.assertIn("No legal cards left.", report)

    def test_compacted_jsonl_diff_unchanged_and_string_args(self) -> None:
        compacted = [
            {
                "run_id": "COMP1",
                "model": "m",
                "timestamp": "2026-01-01T00:00:00+00:00",
                "acted": "play_card",
                "action_outcome": "completed",
                "rounds": [
                    {
                        "round": 1,
                        "latency_ms": 500,
                        "request_messages": [
                            {"role": "system", "id": "s1", "content": "sys"},
                            {
                                "role": "user",
                                "content": {
                                    "screen": "COMBAT",
                                    "turn": 1,
                                    "run": {"floor": 7, "hp": "65/80", "gold": 40},
                                },
                            },
                        ],
                        "tool_calls": [
                            {
                                "name": "act",
                                "arguments": json.dumps({"action": "play_card", "card_index": 0}),
                                "result": {"status": "completed"},
                            }
                        ],
                    }
                ],
            },
            {
                "run_id": None,
                "model": None,
                "timestamp": "2026-01-01T00:00:10+00:00",
                "acted": "end_turn",
                "action_outcome": "completed",
                "rounds": [
                    {
                        "round": 1,
                        "latency_ms": 400,
                        "request_messages": [
                            {"role": "system", "ref": "s1"},
                            {"role": "user", "content_diff": {"turn": 2, "run": {"hp": "60/80"}}},
                        ],
                        "tool_calls": [],
                    },
                    {
                        "round": 2,
                        "latency_ms": 300,
                        "prefix_messages_omitted": 2,
                        "request_messages": [],
                        "tool_calls": [],
                    },
                ],
            },
            {
                "run_id": None,
                "model": None,
                "timestamp": "2026-01-01T00:00:20+00:00",
                "acted": "end_turn",
                "action_outcome": "completed",
                "rounds": [
                    {
                        "round": 1,
                        "latency_ms": 200,
                        "request_messages": [{"role": "user", "unchanged": True}],
                        "tool_calls": [],
                    }
                ],
            },
        ]
        data = analyze_exchange.analyze(compacted)
        self.assertEqual(data["turns"][0]["screen"], "COMBAT")
        self.assertEqual(data["turns"][0]["floor"], 7)
        self.assertEqual(data["turns"][1]["screen"], "COMBAT")
        self.assertEqual(data["turns"][1]["floor"], 7)
        self.assertEqual(data["turns"][1]["combat_turn"], 2)
        self.assertEqual(data["turns"][1]["hp"], "60/80")
        self.assertEqual(data["turns"][2]["screen"], "COMBAT")
        self.assertEqual(data["turns"][2]["combat_turn"], 2)


if __name__ == "__main__":
    unittest.main()
