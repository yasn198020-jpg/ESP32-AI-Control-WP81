# History Sync staged multi-source restore

## Intent
A manually initiated restore must collect useful historical samples from every responding peer without losing partial ranges. The receiver must not require peers to expose identical archive boundaries.

## Goals
- Accept an offer only when its target installation ID matches the receiver; log expected and actual IDs on rejection.
- Validate the offer's series and query identity separately from its interval.
- Accept a peer's available interval when it intersects the requested interval, and clamp every requested/received point to the requested graph interval.
- Stage received chunks durably before ACK. Do not write uncommitted chunks directly into the primary graph archive.
- After a transfer is complete, reconcile staged points against the primary archive by series, timestamp, numeric value, and raw value; preserve existing values on conflicts and avoid duplicates.
- Recalculate missing intervals after each source pass and continue manually initiated discovery while useful sources remain.
- Keep source installation IDs, device IDs, widget IDs, request IDs, query IDs, and intervals independent. Do not treat different request IDs as one transfer.
- Keep Android 5.1.1 and Windows 10 Mobile behavior equivalent.

## Non-goals
- No automatic restore on connect, inventory changes, or legacy HELLO.
- No changes to the ESP HELLO protocol.
- No deletion or rewriting of existing primary history except idempotent append of missing samples.
- No requirement that the union of peers fully cover a requested interval; partial recovery is a valid result.

## Architecture
A manual restore session discovers catalogs, broadcasts queries, collects peer offers, and downloads available ranges independently. Each incoming transfer writes verified chunks to a durable staging area keyed by profile, peer, request, device, and widget. ACK is sent only after the staging write succeeds. At transfer completion, the staged points are reconciled into the primary archive idempotently; the staged transfer is then retired. The next pass computes actual remaining gaps from the primary archive and queries peers again.

## Compatibility and invariants
- Preserve the existing protocol version and existing message types.
- Keep the manual-only initiation rule and retain Android scheduleHistoryRestoreGapDiscovery.
- Keep the existing chunk hash, chunk index, total-count, retry, and cancellation checks.
- A partial interval is valid if it overlaps the requested interval; points outside the requested interval are rejected.
- target_mismatch is exclusively an installation-address mismatch; interval/series mismatch must use a distinct reason.
- A completed transfer means all chunks are staged, validated, merged, and the final completion ACK is sent. Never infer persistence from TX-only logs.