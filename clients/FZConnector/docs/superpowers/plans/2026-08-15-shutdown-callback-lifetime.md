# FZConnector Shutdown Callback Lifetime Plan

**Date:** 2026-08-15

**Issue:** H-003

**Goal:** Prevent pipe-reader callbacks or already-queued UI callbacks from using `CMainFrame` after terminal frame teardown begins.

## Verified race

`ConnectorPipeClient` is app-owned and its reader thread runs until the app member is destroyed. Its session and remote-state callbacks capture a raw `CMainFrame*`, call `frame->CallAfter` from the reader thread, and are never cleared before wx destroys top-level windows. A frame arriving in that interval can call a dead event handler; an earlier queued callback can also run after the frame's engines are torn down.

## Tasks

- [x] Add a native red test for an open/closed callback gate and queued-callback suppression.
- [x] Introduce a small reusable gate that serializes post admission and invalidates its UI target.
- [x] Post reader-thread work through the app-owned handler without dereferencing the frame off the UI thread.
- [x] Add an idempotent app shutdown boundary that closes the gate, disconnects/joins the pipe, clears callbacks, and releases the gate.
- [x] Invoke the boundary after all close vetoes but before engine/frame destruction, with destructor/OnExit fallbacks.
- [x] Extend the integration runner to compile and execute the callback-gate native test.
- [x] Run native tests, real-process shutdown/contracts, repeated stress, native Release build, residue checks, and focused review.
- [x] Commit the FZConnector fix and record exact evidence in the hardening register.

## Closure standard

H-003 closes only when no reader-thread path dereferences `CMainFrame`, shutdown returns only after callback producers have stopped, already-queued UI work observes a closed/null target, the real process still exits cleanly, and review finds no callback or engine-lifetime regression.
