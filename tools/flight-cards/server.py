"""Local, disposable FlightAware card prototype. Python standard library only."""
import argparse
import csv
import json
import re
import threading
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor, wait, FIRST_COMPLETED
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HERE = Path(__file__).resolve().parent
N_NUMBER = re.compile(r"N(?:[1-9][0-9]{0,4}|[1-9][0-9]{0,3}[A-HJ-NP-Z]|[1-9][0-9]{0,2}[A-HJ-NP-Z]{2})\Z")
LOCK = threading.Lock()
CACHE_PATH = HERE / ".cache" / "snapshot.json"
REQUEST_INTERVAL = 0.35
NO_RECENT_DATA = "No confirmed flight in the last 7 days"
STATE = {"cards": {}, "results": {}, "running": False, "checked": 0, "total": 0,
         "started": None, "finished": None, "notice": "", "days": 7,
         "lookups": {}, "cached": 0, "fetched": 0, "cooldownUntil": 0}


def load_inventory(path):
    with path.open(encoding="utf-8-sig", newline="") as stream:
        rows = list(csv.DictReader(stream))
    # This CSV contains US registrations. Fail closed for other values: never
    # submit serials, asset IDs, IP addresses, blanks or placeholder names.
    inventory = {}
    for row in rows:
        tail = row.get("AssociatedTailNumber", "").strip().upper()
        if not N_NUMBER.fullmatch(tail):
            continue
        entry = inventory.setdefault(tail, {"serials": set()})
        serial = row.get("AssociatedSerialNumber", "").strip()
        if serial.casefold() not in ("", "n/a", "none", "unknown"):
            entry["serials"].add(serial.upper())
    return {tail: {key: sorted(values) for key, values in entry.items()}
            for tail, entry in sorted(inventory.items())}


def load_tails(path):
    return list(load_inventory(path))


def number(value):
    return value if isinstance(value, (int, float)) and not isinstance(value, bool) else 0


def airport(value):
    value = value or {}
    return {k: value.get(k) for k in ("icao", "iata", "friendlyName", "friendlyLocation", "TZ")}


def parse_card(html, tail, now):
    match = re.search(r"trackpollBootstrap\s*=\s*", html)
    if not match:
        return None, "No readable flight data"
    data, _ = json.JSONDecoder().raw_decode(html[match.end():].lstrip())
    candidates = []
    for root in (data.get("flights") or {}).values():
        if root.get("blocked") or root.get("blockedForUser"):
            continue
        for flight in [root] + (root.get("activityLog", {}).get("flights") or []):
            aircraft = flight.get("aircraft") or {}
            if not isinstance(aircraft, dict):
                continue
            identity = str(aircraft.get("tail") or flight.get("ident") or "").upper()
            if identity != tail or flight.get("blocked") or flight.get("blockedForUser"):
                continue
            departure = flight.get("takeoffTimes") or {}
            arrival = flight.get("landingTimes") or {}
            # Page-fetch time and scheduled flights are NOT evidence of activity.
            events = [number(departure.get("actual")), number(arrival.get("actual"))]
            track = flight.get("track") or []
            events.extend(number(p.get("timestamp")) for p in track)
            activity = max((t for t in events if 0 < t <= now + 60), default=0)
            if activity < now - STATE["days"] * 86400:
                continue
            candidates.append((activity, flight))
    if not candidates:
        return None, "No confirmed flight in the last 7 days"
    activity, flight = max(candidates, key=lambda item: item[0])
    status = flight.get("flightStatus") or "unknown"
    departure, arrival = flight.get("takeoffTimes") or {}, flight.get("landingTimes") or {}
    track = flight.get("track") or []
    last_track = max((number(p.get("timestamp")) for p in track
                      if 0 < number(p.get("timestamp")) <= now + 60), default=0)
    active = (status in ("enroute", "airborne") and not arrival.get("actual")
              and last_track >= now - 20 * 60)
    points = [p["coord"] for p in track if isinstance(p.get("coord"), list)
              and len(p["coord"]) == 2 and all(isinstance(v, (float, int)) for v in p["coord"])]
    if len(points) > 100:
        points = points[::max(1, len(points) // 100)] + [points[-1]]
    aircraft = flight.get("aircraft") or {}
    owner = " ".join(str(aircraft.get("owner") or "").split())
    if owner.casefold() in ("", "unknown", "unknown owner", "n/a"):
        owner = None
    return {"tail": tail, "type": aircraft.get("type"), "aircraft": aircraft.get("friendlyType"),
            "owner": owner,
            "origin": airport(flight.get("origin")), "destination": airport(flight.get("destination")),
            "status": status, "active": active, "lastActivity": activity, "checkedAt": now,
            "departure": departure, "arrival": arrival, "track": points,
            "positionAt": last_track or None,
            "url": "https://www.flightaware.com/live/flight/" + tail}, "Shown"


def save_cache():
    with LOCK:
        body = json.dumps({key: STATE[key] for key in
                           ("cards", "results", "lookups", "finished", "cooldownUntil")})
    try:
        CACHE_PATH.parent.mkdir(parents=True, exist_ok=True)
        temporary = CACHE_PATH.with_suffix(".tmp")
        temporary.write_text(body, encoding="utf-8")
        temporary.replace(CACHE_PATH)
    except OSError as error:
        print(f"Could not save local snapshot: {type(error).__name__}", flush=True)


def restore_cache(tails):
    try:
        data = json.loads(CACHE_PATH.read_text(encoding="utf-8"))
        cutoff = time.time() - STATE["days"] * 86400
        allowed = set(tails)
        cards = {tail: card for tail, card in data.get("cards", {}).items()
                 if tail in allowed and isinstance(card, dict)
                 and number(card.get("lastActivity")) >= cutoff}
        with LOCK:
            STATE["cards"] = cards
            for key in ("results", "lookups"):
                STATE[key] = {tail: value for tail, value in data.get(key, {}).items() if tail in allowed}
            STATE["finished"] = data.get("finished")
            STATE["cooldownUntil"] = number(data.get("cooldownUntil"))
    except (OSError, ValueError, TypeError, AttributeError):
        pass  # A missing or invalid local cache must not prevent a fresh scan.


def due_tails(tails, now):
    due = []
    for tail in tails:
        reason = STATE["results"].get(tail, "")
        ttl = 900 if reason == NO_RECENT_DATA else 60 if reason == "Shown" else 0
        if now - number(STATE["lookups"].get(tail)) >= ttl:
            due.append(tail)
    # Refresh the visible fleet before looking for newly qualifying aircraft.
    return sorted(due, key=lambda tail: (tail not in STATE["cards"], tail))


def collect(tails):
    stop = threading.Event()
    launch_lock = threading.Lock()
    next_launch = [0.0]

    def lookup(tail):
        # Bound concurrency AND request starts; cease queued work on 403/429.
        with launch_lock:
            if stop.wait(max(0, next_launch[0] - time.monotonic())):
                return None
            next_launch[0] = time.monotonic() + REQUEST_INTERVAL
        if stop.is_set():
            return None
        try:
            request = urllib.request.Request("https://www.flightaware.com/live/flight/" + tail,
                                             headers={"User-Agent": "ConnectorFlightCardsPrototype/0.1"})
            with urllib.request.urlopen(request, timeout=20) as response:
                html = response.read(4_000_000).decode("utf-8", errors="replace")
            checked_at = time.time()
            card, reason = parse_card(html, tail, checked_at)
            return tail, card, reason, checked_at
        except urllib.error.HTTPError as error:
            if error.code in (403, 429):
                stop.set()
                retry = (error.headers or {}).get("Retry-After", "")
                delay = max(300, int(retry)) if retry.isdigit() else 300
                with LOCK:
                    STATE["cooldownUntil"] = max(STATE["cooldownUntil"], time.time() + delay)
                    STATE["notice"] = "FlightAware limited this scan. Paused before further lookups."
            return tail, None, "Lookup failed: HTTP " + str(error.code), time.time()
        except Exception as error:
            return tail, None, "Lookup failed: " + type(error).__name__, time.time()

    iterator = iter(tails)
    with ThreadPoolExecutor(max_workers=3) as pool:
        pending = set()

        def fill():
            while len(pending) < 3 and not stop.is_set():
                tail = next(iterator, None)
                if tail is None:
                    break
                pending.add(pool.submit(lookup, tail))

        fill()
        while pending:
            finished, pending = wait(pending, return_when=FIRST_COMPLETED)
            for task in finished:
                result = task.result()
                if result is None:
                    continue
                tail, card, reason, checked_at = result
                with LOCK:
                    if card:
                        STATE["cards"][tail] = card
                    elif reason == NO_RECENT_DATA:
                        STATE["cards"].pop(tail, None)
                    # Errors/unreadable pages retain the last successful card.
                    STATE["results"][tail] = reason
                    STATE["lookups"][tail] = checked_at
                    STATE["checked"] += 1
                    STATE["fetched"] += 1
                print(f"{STATE['checked']}/{STATE['total']} {tail}: {reason}", flush=True)
            fill()
    with LOCK:
        STATE["finished"] = time.time()
    save_cache()
    with LOCK:
        STATE["running"] = False


def refresh():
    now = time.time()
    with LOCK:
        if STATE["running"]:
            return
        if now < STATE["cooldownUntil"]:
            STATE["notice"] = "FlightAware lookups are paused briefly after a rate limit."
            return
        due = due_tails(TAILS, now)
        cached = len(TAILS) - len(due)
        STATE.update(running=True, checked=cached, cached=cached, fetched=0, started=now, notice="")
    threading.Thread(target=collect, args=(due,), daemon=True).start()


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path == "/api/cards":
            with LOCK:
                payload = dict(STATE)
                payload["cards"] = [dict(card, **INVENTORY.get(card["tail"], {}))
                                    for card in STATE["cards"].values()]
                payload["results"] = dict(STATE["results"])
            body = json.dumps(payload).encode()
            content_type = "application/json"
        elif self.path in ("/", "/index.html"):
            body = (HERE / "index.html").read_bytes()
            content_type = "text/html; charset=utf-8"
        else:
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Content-Security-Policy", "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; frame-ancestors 'none'")
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        # Only this local page may trigger a scan. No cross-site refreshes.
        if self.path != "/api/refresh" or self.headers.get("Origin") != BASE_URL:
            self.send_error(403)
            return
        refresh()
        self.send_response(204)
        self.end_headers()

    def log_message(self, *_):
        pass


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--csv", type=Path, default=HERE.parent.parent / "Testing_env/Reports/aircraft_ip_report.csv")
    parser.add_argument("--port", type=int, default=8766)
    args = parser.parse_args()
    INVENTORY = load_inventory(args.csv)
    TAILS = list(INVENTORY)
    STATE["total"] = len(TAILS)
    BASE_URL = f"http://127.0.0.1:{args.port}"
    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    print(f"{BASE_URL} — {len(TAILS)} distinct tail candidates", flush=True)
    restore_cache(TAILS)
    refresh()
    server.serve_forever()
