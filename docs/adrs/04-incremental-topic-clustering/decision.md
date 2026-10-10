# ADR 04: Exact Incremental Topic Clustering

**Date:** 2026-10-10  
**Status:** Accepted

## Context

Clustering currently compares every pair of an owner's embeddings after each
capture and replaces every topic ID. The archive import's final job can run
before ingestion finishes, leaving new owners without topics. The approved
[repair plan](../../features/27-processing-and-clustering-reliability/implementation-plan.md)
targets 10,000 items per owner and progressive updates within five minutes.

## Options Considered

- Batch full rebuilds and cache names: simpler, but changed collections still
  require quadratic comparisons.
- Approximate centroid assignment or approximate neighbor search: potentially
  faster, but changes the existing grouping rules.
- Maintain the exact top-five neighbor graph incrementally: preserves grouping
  behavior while comparing pairs only when their inputs or candidate lists change.

## Decision

Persist owner revisions, indexed input fingerprints, and ranked directed
neighbors in PostgreSQL. Capture completion and deletion mark revisions in the
same transaction as the data change. Hangfire dispatches fixed two-minute update
windows; PostgreSQL advisory locks serialize work per owner across processes.
Nightly reconciliation detects changes, rather than renaming unchanged topics.

The algorithm retains mutual top-five edges at cosine similarity at least 0.72,
the six-insight eligibility threshold, and three-member minimum components.
Retain topic identities through deterministic membership matching. AI metadata
is produced independently and guarded by a representative-summary fingerprint.

## Consequences

- Single additions compare against existing inputs once; unchanged updates make
  no vector comparisons or AI requests.
- Initial bootstrap and deletion of highly connected inputs can still require
  substantial comparisons. The exact full builder remains a recovery path.
- Durable revisions and pending job records permit at-least-once dispatch and
  recovery without losing mutations that arrive during computation.
- Metadata publication is conditional on its current fingerprint. A failure
  between an external AI response and persistence may repeat that external call;
  this design does not promise exactly-once AI execution.
- Graph cache tables add operational state, but introduce no new database,
  queue provider, or approximate grouping semantics.
