# FZConnector Cross-Process Contract Automation Plan

**Date:** 2026-08-15

**Issue:** H-002

**Goal:** Turn the H-001 real-process regression fixture into a repeatable Windows contract suite for the shipped FZConnector executable, with bounded cleanup and a single documented runner.

## Constraints

- Exercise the exact built `fzconnector.exe`; do not substitute an in-process mock.
- Keep every pipe name and APPDATA/LOCALAPPDATA root test-owned and unique.
- Never launch a real FTP/SFTP connection, external process, or user profile.
- Bound every pipe wait, process wait, and cleanup path.
- Do not claim cancellation coverage unless the real executable exposes a deterministic public trigger.

## Tasks

- [x] Refactor the process fixture only enough to expose raw-frame writes, frame filtering, process identity, and verifiable cleanup.
- [x] Add a real-process handshake/open-session acknowledgement test.
- [x] Add a malformed and wrong-typed JSON recovery test that proves the reader remains usable.
- [x] Add a two-process/two-pipe isolation test with distinct session identifiers.
- [x] Add an explicit fixture teardown test proving the exact process exits and its owned profile root is removed.
- [x] Preserve and run the oversized valid-frame regression test.
- [x] Investigate cancellation/shutdown through the real public protocol; add a deterministic test or record why it belongs to H-003.
- [x] Add `integration_tests/run.ps1` to compile/run the native accumulator test and the real-process .NET suite against explicit executable, data, and runtime inputs.
- [x] Document prerequisites, exact command, coverage, and exclusions in `integration_tests/README.md`.
- [x] Run focused tests, repeated suite stress, native Release build, residue checks, and a final local review.
- [x] Commit FZConnector changes; update the Connector hardening register with the resulting hash.

## Closure Standard

H-002 closes only when the documented runner succeeds against the exact Release executable, all process/profile resources are gone afterward, the suite covers the listed public boundaries, and any unautomated cancellation boundary is explicitly assigned to another open issue without overstating coverage.
