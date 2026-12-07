# Flight cards prototype

Run `python tools/flight-cards/server.py` from the repository root, then open
http://127.0.0.1:8766. Requires Python 3.10+ and outbound HTTPS.

The local server reads `Testing_env/Reports/aircraft_ip_report.csv`; override it
with `--csv PATH`. It scans distinct US aircraft registrations with three workers,
spacing request starts by at least 350 ms,
skips non-tail inventory values before any request, and shows aircraft with
confirmed flight activity within seven days. The local CSV is an older inventory
snapshot (February 25, 2026); flight data comes from the current public pages.

Cards wrap to the window width, expand on click, and link directly to FlightAware.
CSV system serial numbers sit next to the tail. Duplicate rows merge into one
card and distinct serials are retained. Owner/company names come from the matched
aircraft's FlightAware owner field, never the CSV Program. Company sections
group matching owner names without regard to capitalization. Missing owner,
serial, airport, track and timing fields are omitted. The listed owner is not
independently verified as operator.
Inactive aircraft are grey. A current enroute status plus a track position within
20 minutes is required for the bright in-flight state. Checks never turn scheduled
flights or page fetch times into flight activity. Device IPs, credentials, owner
addresses, and raw page responses are not retained by the prototype. The local
CSV serials are never sent to FlightAware.

One initial scan runs automatically. Refresh checks visible tails first, reuses
successful checks for 60 seconds, and reuses confirmed no-recent-flight results
for 15 minutes. Errors are retried on the next requested scan. The page polls the
local snapshot every three seconds. While open, it requests a FlightAware scan
every five minutes, measured from the shared last scan start. An overdue scan runs
on opening or returning to the page. Closing the page stops its timer; multiple
views share the backend scan state. A refresh icon beside Last checked also starts
a scan. Running scans, rate-limit cooldowns, and a 30-second retry guard prevent
repeated requests. HTTP 403/429 stops new work
and imposes a minimum five-minute cooldown (longer for numeric Retry-After).
Failures and unreadable pages retain the last successful card and its original
timestamps. A valid result confirming no recent flight removes that card.

The last snapshot is cached locally in the ignored `.cache/snapshot.json` so a
restart shows existing cards immediately. Expired cards are discarded on restore.
Stop the Python process to end. No remote background schedule is installed.

Cards are grouped under FlightAware owner headings. Companies with in-flight
aircraft come first, A–Z, followed by the remaining companies A–Z. Other aircraft
comes last within its activity group for missing owners. In-flight aircraft are shown by default.
Each company heading toggles the rest of its recent aircraft without affecting other
companies. Search and filter controls are removed. Headings remain available when
a company has no in-flight aircraft. Owner and aircraft type appear only in card details.
The browser retains each card's DOM node and expanded state. Existing cards never
reorder during polling unless their owner changes; new aircraft append within their company. Collapsing a company hides inactive cards without
destroying them. Last position is the latest valid FlightAware track timestamp. Cards show only
FlightAware event times; the application scan time appears once at the top as
Last checked. Cached results retain their original source timestamps. Last position
uses the viewer's local time zone; flight event times use the corresponding airport zone.

Verification: `python -m unittest discover -s tools/flight-cards -p test_server.py`.
The first measured full scan after the concurrency change fetched all 91 tails
in 38.6 seconds versus 189.2 seconds sequentially, with zero lookup errors.

This is a standalone prototype, not integrated into or deployed with The Connector.
It reads FlightAware's public page bootstrap JSON, an undocumented page format
that may change. Fleet-scale repeated operation and refresh policy still need
validation. No API subscription or login is used.
