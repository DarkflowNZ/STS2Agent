"""Regression tests for security and correctness fixes from the codebase audit."""

from __future__ import annotations

import asyncio
import http.client
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from urllib import error, request

from sts2_mcp.client import Sts2Client
from sts2_mcp.http_pool import KeepAlivePool, open_pooled_or_urlopen
from sts2_mcp.knowledge import Sts2KnowledgeBase, _normalize_segment
from sts2_mcp.network_server import NetworkServerConfig, _is_loopback_origin, _is_trusted_host_header, create_network_app
from sts2_mcp.turn_plan import parse


class AuditFixTests(unittest.TestCase):
    def test_network_host_and_origin_guards(self) -> None:
        self.assertTrue(_is_trusted_host_header("127.0.0.1:8765", 8765))
        self.assertTrue(_is_trusted_host_header("localhost:8765", 8765))
        self.assertTrue(_is_trusted_host_header("[::1]:8765", 8765))
        self.assertFalse(_is_trusted_host_header("evil.example:8765", 8765))
        self.assertFalse(_is_trusted_host_header("127.0.0.1:9999", 8765))
        self.assertFalse(_is_trusted_host_header("127.0.0.1@evil.example:8765", 8765))
        self.assertTrue(_is_loopback_origin("http://127.0.0.1:3000"))
        self.assertFalse(_is_loopback_origin("https://attacker.example"))

    def test_constant_time_token_verifier(self) -> None:
        server, _, _ = create_network_app(NetworkServerConfig(bearer_token="top-secret"))
        self.assertIsNotNone(server.auth)
        ok = asyncio.run(server.auth.verify_token("top-secret"))  # type: ignore[union-attr]
        bad = asyncio.run(server.auth.verify_token("wrong-token"))  # type: ignore[union-attr]
        self.assertIsNotNone(ok)
        self.assertIsNone(bad)

    def test_http_pool_wraps_stale_exception_and_skips_post(self) -> None:
        pool = KeepAlivePool("http://127.0.0.1:18088")

        class _ResetConn:
            def __init__(self, *args, **kwargs) -> None:
                self.timeout = 1.0
                self.sock = None

            def request(self, *args, **kwargs) -> None:
                raise http.client.RemoteDisconnected("closed")

            def close(self) -> None:
                pass

        with patch("sts2_mcp.http_pool.http.client.HTTPConnection", _ResetConn):
            with self.assertRaises(error.URLError):
                pool.request("GET", "http://127.0.0.1:18088/state", None, {}, 1.0)

        called = []

        def _fake_urlopen(req, timeout=None):
            called.append(req.get_method())
            return "ok"

        with patch("sts2_mcp.http_pool._DEFAULT_URLOPEN", _fake_urlopen):
            req = request.Request("http://127.0.0.1:18088/strategy", data=b"{}", method="POST")
            result = open_pooled_or_urlopen(pool, req, "POST", b"{}", {}, 1.0, _fake_urlopen, action_post=False)
        self.assertEqual(result, "ok")
        self.assertEqual(called, ["POST"])

    def test_client_close_and_context_manager(self) -> None:
        with Sts2Client(base_url="http://127.0.0.1:18088") as client:
            self.assertEqual(client.base_url, "http://127.0.0.1:18088")

    def test_knowledge_blocks_windows_device_names_and_newlines(self) -> None:
        self.assertEqual(_normalize_segment("CON", "fallback"), "_con")
        self.assertEqual(_normalize_segment("nul.txt", "fallback"), "_nul.txt")
        self.assertLessEqual(len(_normalize_segment("a" * 300, "fallback")), 120)
        with tempfile.TemporaryDirectory() as tmp:
            store = Sts2KnowledgeBase(Path(tmp))
            entry = store.resolve_event_entry_by_id("CON", create_if_missing=True, title="Safe\n## Injected")
            self.assertTrue(entry.path.name.startswith("_con"))
            text = entry.path.read_text(encoding="utf-8")
            self.assertIn("title: Safe ## Injected", text)
            self.assertNotIn("\n## Injected\n", text)

    def test_turn_plan_rejects_uint32_overflow_cid(self) -> None:
        plan = parse({"action": "play_card", "card_cid": 4294967296})
        self.assertIsNone(plan.first.card_cid)
        self.assertTrue(any("out of range" in w for w in plan.warnings))


if __name__ == "__main__":
    unittest.main()
