import io
import json
import tempfile
import threading
import time
import unittest
from pathlib import Path
from unittest.mock import patch

import server


class ScanTests(unittest.TestCase):
    def setUp(self):
        self.original = dict(server.STATE)
        server.STATE.update(cards={}, results={}, lookups={}, running=True, checked=0,
                            total=9, fetched=0, cached=0, cooldownUntil=0)

    def tearDown(self):
        server.STATE.clear()
        server.STATE.update(self.original)

    def test_scan_uses_three_workers_without_exceeding_limit(self):
        lock = threading.Lock()
        counts = {"current": 0, "maximum": 0}

        class Response(io.BytesIO):
            def read(self, *args):
                with lock:
                    counts["current"] += 1
                    counts["maximum"] = max(counts["maximum"], counts["current"])
                threading.Event().wait(.04)
                with lock:
                    counts["current"] -= 1
                return b'trackpollBootstrap = {"flights":{}};'

        with tempfile.TemporaryDirectory() as directory, \
             patch.object(server, "CACHE_PATH", Path(directory) / "cache.json", create=True), \
             patch.object(server, "REQUEST_INTERVAL", 0, create=True), \
             patch.object(server.urllib.request, "urlopen", side_effect=lambda *a, **k: Response()), \
             patch.object(server.time, "sleep"):
            server.collect([f"N{i}" for i in range(1, 10)])
        self.assertEqual(counts["maximum"], 3)
        self.assertEqual(server.STATE["checked"], 9)
        self.assertFalse(server.STATE["running"])

    def test_recent_negative_lookup_is_cached_but_errors_are_retried(self):
        now = time.time()
        server.STATE["results"] = {"N1": "No confirmed flight in the last 7 days",
                                   "N2": "Lookup failed: TimeoutError", "N3": "Shown"}
        server.STATE["lookups"] = {tail: now - 120 for tail in ("N1", "N2", "N3")}
        self.assertEqual(server.due_tails(["N1", "N2", "N3"], now), ["N2", "N3"])
        self.assertIn("N1", server.due_tails(["N1"], now + 901))

    def test_rate_limit_stops_scheduling_and_sets_cooldown(self):
        error = server.urllib.error.HTTPError("https://www.flightaware.com", 429, "limited", {}, None)
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(server, "CACHE_PATH", Path(directory) / "cache.json", create=True), \
             patch.object(server, "REQUEST_INTERVAL", 0, create=True), \
             patch.object(server.urllib.request, "urlopen", side_effect=error) as request:
            server.collect([f"N{i}" for i in range(1, 10)])
        self.assertLessEqual(request.call_count, 3)
        self.assertGreater(server.STATE["cooldownUntil"], time.time())
        self.assertFalse(server.STATE["running"])

    def test_cache_restore_keeps_original_timestamps_and_discards_expired_cards(self):
        now = time.time()
        server.STATE["cards"] = {"N1": {"tail": "N1", "checkedAt": now-600, "lastActivity": now-700},
                                  "N2": {"tail": "N2", "checkedAt": now-9*86400, "lastActivity": now-9*86400}}
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(server, "CACHE_PATH", Path(directory) / "cache.json", create=True):
            server.save_cache()
            server.STATE["cards"] = {}
            server.restore_cache(["N1", "N2"])
        self.assertEqual(list(server.STATE["cards"]), ["N1"])
        self.assertEqual(server.STATE["cards"]["N1"]["checkedAt"], now-600)

    def test_unreadable_page_keeps_last_successful_card(self):
        card = {"tail": "N1", "checkedAt": time.time()-120, "lastActivity": time.time()-180}
        server.STATE["cards"] = {"N1": card}
        with tempfile.TemporaryDirectory() as directory, \
             patch.object(server, "CACHE_PATH", Path(directory) / "cache.json"), \
             patch.object(server.urllib.request, "urlopen", return_value=io.BytesIO(b'<html>No flight data</html>')):
            server.collect(["N1"])
        self.assertEqual(server.STATE["cards"]["N1"], card)
        self.assertEqual(server.STATE["results"]["N1"], "No readable flight data")

    def test_position_time_is_separate_from_fetch_time_and_ignores_future_positions(self):
        now = time.time()
        flight = {"aircraft": {"tail": "N1"}, "flightStatus": "airborne",
                  "track": [{"timestamp": now-180, "coord": [-80, 30]},
                            {"timestamp": now+3600, "coord": [-80, 30]}]}
        html = 'trackpollBootstrap = ' + json.dumps({"flights": {"id": flight}})
        card, _ = server.parse_card(html, "N1", now)
        self.assertEqual(card["positionAt"], now-180)
        self.assertEqual(card["checkedAt"], now)
        self.assertTrue(card["active"])


if __name__ == "__main__":
    unittest.main()
