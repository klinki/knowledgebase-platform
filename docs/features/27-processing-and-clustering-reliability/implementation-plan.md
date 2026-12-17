# Processing and Clustering Reliability Fix

**Feature slug:** `27-processing-and-clustering-reliability`  
**Artifact:** `implementation-plan.md`  
**Target:** `docs/features/27-processing-and-clustering-reliability/implementation-plan.md`

## Summary

Repair all verified findings: repeated clustering work, missed import catch-up, unstable topic IDs, Development worker startup, and outdated E2E tests.

Support **10,000 items per user**, with topic updates within **five minutes under healthy operation**. Preserve the existing grouping rules through exact incremental neighbor maintenance. Imports update progressively, and new topics appear immediately with keyword names while AI naming runs separately.

Record the incremental graph design in an ADR before implementation. Retain PostgreSQL, EF Core, Hangfire, and the existing worker separation.

## Clustering and Topic Identity

- Persist three forms of state: per-owner update revisions and scheduling state; indexed insight fingerprints, including isolated items; and directed top-five neighbor relationships with similarity and rank. Index both outgoing and incoming relationships.
- Preserve the current rules: cosine similarity ≥0.72, mutual top-five neighbors, at least six active insights, and published components containing at least three members. Retain UUID tie-breaking and centroid ranking.
- Compare added or changed inputs against the owner’s active inputs, update affected neighbor lists, and refill lists affected by deletions. Walk the resulting sparse graph to determine components; avoid comparisons between unchanged pairs.
- Bootstrap existing collections once. Thereafter, unchanged inputs cause zero vector comparisons and zero metadata AI calls. A manual forced rebuild remains available for repairing cached graph state.
- Match unchanged topics first. For changed groups, retain IDs through deterministic one-to-one matching: highest shared-member count, requiring overlap with at least half the smaller group; break ties by existing creation time and UUID. On splits, the largest matching descendant retains the ID; on merges, the largest contributor does.
- Hash the ordered representative summaries and prompt/model version. Reuse metadata when that hash is unchanged. Publish new groups with keyword-derived names, then generate AI metadata asynchronously. Apply an AI result only if its expected hash still matches the topic.

## Durable Scheduling and Worker Startup

- Mark the owner’s clustering revision dirty **in the same database transaction** as successful insight creation or deletion. Include individual deletion and assistant bulk deletion.
- Coalesce changes into fixed **two-minute windows**. New arrivals must not continually postpone an existing window. A Hangfire dispatcher runs every minute to schedule due owners, including owners with no topic rows.
- Use a PostgreSQL-backed per-owner lock across worker processes. Commit graph changes, topic memberships, and the processed revision atomically. Changes arriving during computation remain dirty for the next window.
- Recover missing or failed dispatches from persisted state. Replace age-based nightly regeneration with paginated input reconciliation that detects missed changes without regenerating unchanged topics.
- Treat legacy `deferClustering` metadata as suppressing immediate work, while still recording completed inputs. Remove the archive CLI’s premature final rebuild request; completion-driven scheduling provides progressive and final catch-up.
- Keep `POST /api/v1/clusters/rebuild` and its existing `202` response. Default requests use incremental reconciliation; add optional `force=true` for full graph repair while retaining metadata reuse.
- Keep core authorization policies in shared infrastructure using `AddAuthorizationCore`; register web authorization in the API. Extract reusable worker registration so tests exercise the actual host configuration with Development dependency validation enabled.

## Test and Acceptance Plan

- Compare incremental output against the existing full-build algorithm across additions, deletions, embedding changes, outliers, threshold boundaries, merges, splits, and minimum-size transitions.
- Verify unchanged updates make no vector comparisons or AI calls; unchanged topics retain their IDs, metadata, timestamps, and working URLs.
- Reproduce the early import rebuild with processing paused. After resume, topics must appear automatically from completed captures, including for an owner starting with no topics.
- Test concurrent workers, duplicate jobs, changes arriving during computation, interrupted dispatch, stale metadata responses, and restart recovery.
- Benchmark initialized 10,000-item collections. A single insertion must compare the new item against existing inputs without invoking the full pairwise builder. Initial bootstrap and deletion-heavy cases receive separate measurements.
- Verify real worker startup in both Development and Production, with dependency validation enabled.
- Repair all six frontend E2E cases around dedicated search, unauthorized redirects, error rendering, and topic query parameters.
- Promote the temporary smoke checks into portable tests using isolated PostgreSQL, actual migrations, API, separate ingestion/clustering workers, the built frontend, and an unpacked Chrome extension. Use deterministic AI responses with call counters and support streamed .NET requests.
- Run these checks in CI, including feature-targeted PRs. Retain browser traces and failure screenshots; use Xvfb for headed extension tests on Linux.

## Compatibility, Rollout, and Defaults

- Preserve capture contracts, owner isolation, existing serialized Hangfire entry points, explicit tags/labels, and read-only topic label suggestions. Automatic classification is outside this repair.
- Add migrations without deleting existing topics. Bootstrap graph state in bounded owner batches and reuse existing topic metadata during initialization.
- Stop old clustering workers before activating the new implementation; migrate and update API and both worker roles together. Reconcile existing inputs after deployment.
- Track update lag, comparison counts, unchanged skips, full rebuilds, metadata reuse, and failures through existing observability.
- Completion requires passing the repaired suites and real-service regression scenarios, plus updating the review checklist and feature documentation. Live model quality, real Telegram delivery, folder organization, and export remain separate work.
