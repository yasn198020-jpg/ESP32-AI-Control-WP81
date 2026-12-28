# History Sync staged multi-source restore Implementation Plan

> For agentic workers: REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox syntax for tracking.

**Goal:** Restore graph history from all useful peers through durable staging, partial-range acceptance, idempotent merge, and repeated gap discovery.

**Architecture:** Keep the existing manual-only MQTT protocol. Separate target/series/query validation from range-overlap validation, stage verified chunks by transfer, merge only completed transfers into the primary archive, and re-plan from actual primary coverage. Preserve source-specific transfer identity.

**Tech Stack:** Existing Kotlin Android 5.1.1 API-22 implementation and existing C# UWP implementation; no new dependencies.

**Spec:** docs/superpowers/specs/2026-12-28-history-sync-staged-restore-design.md

## Global Constraints
- Android target remains Android 5.1.1 / API 22 and app-kitkat.
- WP10 target remains feature/windows10-mobile-android-ui-port codebase.
- Restore starts only from the user's explicit manual action.
- Do not use HELLO to initiate History Sync.
- Keep partial recovery; never reject valid samples merely because a peer has incomplete coverage.
- Do not claim successful persistence from TX-only log records.

## Review Focus
- Offer target installation ID differs from local ID while series and query match.
- Offer interval is a strict subset or superset of the requested interval.
- Multiple peers return overlapping and disjoint point sets for one series.
- Duplicate chunk delivery occurs before and after transfer completion.
- A process restart occurs after chunk ACK but before transfer completion/merge.

---

### Task 1: Correct offer validation and partial interval negotiation

**Files:**
- Modify: app/src/main/java/com/yasn198020/aicontrol/AppRuntime.kt
- Modify: src/ESP32AIControl.UWP/HistorySyncService.cs
- Tests: add focused range/offer validation tests in each repository's existing test structure.

**Interfaces:**
- Offer carries query identity, target installation ID, series identity, and an available interval clipped to the query.
- Receiver records target mismatch separately from query/series mismatch and accepts any non-empty intersection.

- [ ] Write failing tests for subset, superset, disjoint, and wrong-target offers.
- [ ] Run tests and verify the expected failures.
- [ ] Update source-side offer bounds to the actual intersection envelope and keep point counts tied to the selected points.
- [ ] Update receiver validation to accept overlap while rejecting disjoint or wrong-series offers; include expected/actual target IDs in diagnostics.
- [ ] Run focused tests and full available test/build checks.
- [ ] Commit the task.

### Task 2: Durable transfer staging and idempotent merge

**Files:**
- Modify: Android history persistence and AppRuntime.kt.
- Modify: WP10 history persistence and HistorySyncService.cs.
- Tests: staging durability, duplicate chunks, and merge idempotency.

**Interfaces:**
- A staging area is keyed by profile + source installation + request + series.
- Staging append succeeds before chunk ACK.
- Completed transfers expose their staged points for merge into the primary store.
- Failed/incomplete transfers remain staged for retry/recovery or are retired only after explicit cancellation/expiry cleanup.

- [ ] Write failing tests for staged chunk append, duplicate chunk replay, and merge deduplication.
- [ ] Verify RED.
- [ ] Add persistent staging without changing primary graph readers or display behavior.
- [ ] ACK only after durable staging.
- [ ] Merge completed transfer points into primary history using existing idempotent import rules.
- [ ] Run focused tests and full available test/build checks.
- [ ] Commit the task.

### Task 3: Multi-peer collection and repeated gap passes

**Files:**
- Modify: Android AppRuntime.kt.
- Modify: WP10 HistorySyncService.cs.
- Tests: multiple peers with overlapping and disjoint data; partial coverage and no-source termination.

**Interfaces:**
- One manual query retains all valid offers independently by peer.
- Every available peer may be requested without collapsing different peer/request identities.
- After a source pass, recompute actual missing intervals from primary history and continue only while a new peer/range can add data.
- A partial result is retained when no peer can supply remaining gaps.

- [ ] Write failing tests for two peers contributing distinct timestamps and for a partial final result.
- [ ] Verify RED.
- [ ] Request all valid peers within existing channel limits, sequentially where required by platform constraints.
- [ ] Recompute gaps after merge and prevent duplicate scheduling of already completed peer/range work.
- [ ] Stop cleanly when no new points arrive or all sources are exhausted.
- [ ] Run focused tests and full available test/build checks.
- [ ] Commit the task.

### Task 4: Cross-platform parity and diagnostics

**Files:**
- Modify both platform implementations and relevant tests.

- [ ] Add structured logs for query ID, request ID, peer, target expected/actual, series, requested interval, offered interval, staged count, merged count, remaining gaps, and completion state.
- [ ] Verify no automatic restore initiation was reintroduced.
- [ ] Verify both platforms preserve identical acceptance and merge semantics.
- [ ] Run all available tests and both builds where toolchains are available.
- [ ] Commit the task.

## Completion contract
- No valid overlapping partial offer is rejected due solely to unequal bounds.
- No offer is accepted when its target installation ID is wrong.
- Every chunk ACK follows a successful durable staging write.
- Primary history receives only completed staged transfers, idempotently.
- All available peer contributions are considered, and remaining gaps are recalculated.
- Manual-only initiation remains intact on both platforms.