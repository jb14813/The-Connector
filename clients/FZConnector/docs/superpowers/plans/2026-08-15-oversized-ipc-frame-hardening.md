# Oversized IPC Frame Hardening Implementation Plan

> **Execution:** Complete this plan sequentially in the current isolated worktree. Do not begin the next hardening-register item until every checkbox and closure gate below has fresh evidence.

**Goal:** Keep FZConnector connected when The Connector sends a valid named-pipe message larger than 1 MiB, while enforcing the same bounded 64 MiB protocol limit used by The Connector.

**Architecture:** Retain Windows message-mode named-pipe framing. Replace the one-shot fixed-buffer receive assumption with a bounded message reader that assembles `ERROR_MORE_DATA` fragments, dispatches exactly one JSON document per completed pipe message, and drains/rejects an oversized message without allocating beyond the cap or poisoning the next frame. Verify behavior against the real GUI executable through an isolated .NET integration harness.

**Tech Stack:** C++17, Win32 overlapped named pipes, wxWidgets, nlohmann/json, .NET 9, xUnit.

**Register:** The Connector `docs/reviews/2026-08-15-hardening-register.md`, issue H-001.

---

## Files

- **Create** `integration_tests/FZConnector.IpcIntegrationTests/FZConnector.IpcIntegrationTests.csproj` — Windows-only real-process integration test project.
- **Create** `integration_tests/FZConnector.IpcIntegrationTests/OversizedFrameTests.cs` — launch actual FZConnector, perform named-pipe handshake, send a >1 MiB valid message, then require a valid subsequent response.
- **Create** `integration_tests/FZConnector.IpcIntegrationTests/FzConnectorProcessFixture.cs` — bounded process/pipe ownership, framed read/write helpers, and cleanup.
- **Create** `integration_tests/native/pipe_message_accumulator_tests.cpp` — pure native cap/order/overflow test.
- **Create** `src/engine/connector/pipe_message_accumulator.h` — bounded fragment accumulator shared by production and the native test.
- **Modify** `src/engine/connector/pipe_client.cpp` — assemble message fragments, apply 64 MiB cap, and keep frame boundaries intact.
- **Modify** `src/engine/Makefile.am` and `src/engine/Makefile.in` — distribute the new production header.
- **Modify** `.gitignore` — exclude integration-test build output.
- **Modify** The Connector hardening register — record red evidence, fix, green evidence, independent review, and commit.

---

## Task 1: Build the real-process regression harness

- [x] Add a Windows `net9.0` xUnit project with no production-project dependency.
- [x] Require `FZCONNECTOR_TEST_EXE` to identify the exact executable under test.
- [x] Start a unique message-mode `NamedPipeServerStream`, launch the executable with `--ipc-pipe=\\.\pipe\<unique>`, and keep all process/pipe state test-owned.
- [x] Prepend the staged FZConnector directory to child `PATH` and set its working/data directory so the executable resolves the same runtime dependencies/resources as the staged sidecar.
- [x] Bound connect, read, process-exit, and cleanup waits; kill only the exact test-owned process tree in failure cleanup.
- [x] Parse the real `hello` frame to prove the expected process reached the pipe.

## Task 2: Prove the defect red on untouched 6.99.6

- [x] Send one valid `welcome` JSON message whose encoded pipe frame is above 1 MiB.
- [x] Send a valid `open_session` message immediately afterward.
- [x] Require the exact `session_ack` response and matching session identifier.
- [x] Run against the baseline worktree executable before production edits.
- [x] Record the expected failure: the current reader disconnects at `ERROR_MORE_DATA`, so the second request is not acknowledged.
- [x] Confirm the test fails for the intended reason, not process discovery, dependency, timeout, or cleanup setup.

## Task 3: Implement bounded message-fragment assembly

- [x] Define the receive chunk size and a 64 MiB maximum message size near the reader implementation.
- [x] For both immediate and overlapped completion, treat `ERROR_MORE_DATA` as a successful fragment with more bytes remaining.
- [x] Append fragments only while the total remains within the cap.
- [x] If the cap is exceeded, stop appending but continue draining fragments until the current message boundary; then reject that frame and read the next message.
- [x] Treat broken/disconnected/cancelled pipe results consistently with current shutdown behavior.
- [x] Dispatch exactly once only after a complete, non-oversized message is assembled.
- [x] Keep connection setup, send serialization, JSON handler behavior, and GUI/session semantics unchanged.

## Task 4: Turn the regression green

- [x] Rebuild the native Release executable from the changed source without committing unrelated regenerated autotools output.
- [x] Re-run the one integration test against that exact executable.
- [x] Verify the >1 MiB message is accepted and the following `open_session` receives its exact `session_ack` on the same pipe/process.
- [x] Run the integration test repeatedly to expose cleanup or timing instability.

## Task 5: Focused verification and review

- [x] Run `git diff --check` and inspect the complete diff.
- [x] Run the integration test project in Release.
- [x] Run a fresh native Release incremental build.
- [x] Verify `fzconnector.exe --version` remains 6.99.6 until the dedicated release/version task.
- [x] Revert the production receive change temporarily or otherwise demonstrate the regression test is mutation-sensitive, then restore and re-run green.
- [x] Review message-mode semantics, cap arithmetic, fragment ordering, shutdown cancellation, process cleanup, and absence of unbounded allocation.
- [x] Record exact commands/results in H-001 of the hardening register.
- [x] Commit only H-001 code/tests/docs to the FZConnector hardening branch.

## H-001 Closure Gate

- [x] Real baseline red captured.
- [x] Minimal bounded production fix complete.
- [x] Real fixed executable green.
- [x] Repeated focused suite stable.
- [x] Native Release build clean.
- [x] No process, pipe, temp, source-generation, or staged-sidecar residue.
- [x] Independent source/diff review has no Critical, Important, or Minor finding.
- [x] Connector register updated from `In progress` to `Closed` with the FZConnector commit hash.
