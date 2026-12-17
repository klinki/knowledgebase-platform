# Project Functionality and Clustering Review — 2026-10-10

## Scope and Verdict

Reviewed the current Telegram implementation branch at `61b15c1`, including the
existing backend/CLI integration suites, frontend and extension tests, real
service startup, classification, topic clustering, and the stated feature plans.
This is a verification report. No application behavior has been changed.

The platform has its core features implemented, but it cannot yet be described
as fully verified. The existing frontend browser suite is failing, the worker
fails to start in Development, and clustering has correctness and efficiency
gaps described below. Five real-service smoke scenarios pass with the worker in
Production mode; the known negative behaviors were reproduced separately.

## Executed Baseline Checks

- Backend PostgreSQL integration tests: **121 passed**.
- Backend unit and worker tests: **110 passed**.
- Archive CLI unit tests: **13 passed**.
- Archive CLI HTTP integration tests: **6 passed**, using simulated HTTP responses.
- Angular unit/component/service tests: **72 passed across 19 files**.
- Extension unit/integration tests: **72 passed across 5 files**.
- Existing frontend Playwright suite: **11 passed, 6 failed**.
- Existing extension Playwright suite: **7 passed**, all file/static checks.
- Angular production build and extension build: **passed**.
- Actual EF Core migration chain on a disposable PostgreSQL 18/pgvector
  database: **13 migrations applied successfully**.
- Additional real-service Playwright smoke suite: **5 passed**.

Used .NET SDK 10.0.401 and the bundled Node.js 24.19.0 runtime. The workstation's
default Node.js 26 was not used for Angular verification. Missing locked npm
dependencies and the Chromium revision required by Playwright were installed.
Sandbox socket/network errors were rerun with the appropriate access and are
not counted as product failures. Angular still emits existing stylesheet budget
warnings.

## Real-Service Smoke Verification

Used the real API, the Production-mode Hangfire worker, the compiled production
Angular frontend, PostgreSQL/pgvector, and an unpacked Manifest V3 Chrome
extension. A temporary local HTTP server hosted the built frontend and proxied
its API requests. AI chat/embedding responses came from a deterministic local
OpenAI-compatible stub; no paid model calls were made.

The five passing scenarios exercised:

- Browser authentication, form-based capture creation, asynchronous worker
  processing, persisted category/value labels, and capture detail rendering.
- Admin pause/resume, six deferred captures, an early clustering job, the actual
  nightly owner-selection query, manual rebuilding, and unchanged-input rebuilding.
- Topic detail, semantic search with the actual topic filter in the request,
  result-to-capture navigation, and cross-user 404 responses for foreign records.
- Assistant search returning six items, explicit delete confirmation, cancellation,
  and verification that all six captures remain present.
- Chrome loading the unpacked extension, browser-assisted device authorization,
  extraction of 625 characters from a webpage, submission through the extension
  background worker, and successful backend processing of that capture.

This validates service wiring and browser flows with deterministic AI data. It
does not assess live model relevance, language quality, real Telegram delivery,
or the deployed Caddy/production host. The worker's Development failure remains
an actual product finding rather than a passing smoke check.

## F1 — High — Each normal capture triggers a full owner clustering rebuild

The [capture processing service](../../../../backend/src/SentinelKnowledgebase.Application/Services/CaptureService.cs)
queues `RebuildOwnerClustersAsync` after each successful non-deferred capture.
The [clustering service](../../../../backend/src/SentinelKnowledgebase.Application/Services/InsightClusteringService.cs)
then loads all of that owner's active insight embeddings, compares every pair,
reconstructs every component, and requests fresh metadata for every cluster.

There is no changed-input checkpoint, metadata cache, or debounce/coalescing of
sequential queued rebuilds. The per-owner semaphore only prevents overlapping
execution in the same worker process; it does not eliminate repeated queued
work. The nightly schedule also rebuilds unchanged clusters once their timestamp
is old enough. Pair comparison costs O(n² × embedding dimensions) per rebuild.

This behavior matches the original v1 plan's full-rebuild design, but the costly
behavior described by the user remains present. Existing embeddings are reused;
clustering does not regenerate each capture's extraction or embedding.

Every rebuild creates fresh cluster UUIDs and deletes the preceding clusters.
An unchanged-input rebuild can therefore invalidate topic-detail bookmarks and
topic-scoped search links.

With six unchanged insights, the real-service reproduction increased cluster
metadata requests from 1 to 2 while insight-extraction and embedding requests
both remained at 7. The cluster ID changed and the old topic API URL returned
404. This distinguishes repeated clustering/metadata work from per-capture
re-extraction.

## F2 — High — An import's single rebuild can run before processing, without catch-up

The [archive mapper](../../../../cli/src/SentinelKnowledgebase.ImportCLI/TwitterLikeCaptureMapper.cs)
sets `deferClustering = true`. The
[archive import service](../../../../cli/src/SentinelKnowledgebase.ImportCLI/TwitterLikesImportService.cs)
requests one clustering job after its HTTP submission batches finish, which is
an improvement over rebuilding after every imported capture. However, accepted
submission is asynchronous: the CLI does not wait for capture processing to
complete. A paused or backlogged ingestion worker, especially with the separate
production clustering worker, lets that one job run against incomplete inputs.

Processing removes the defer flag after completion and does not enqueue another
owner rebuild. The
[stale-owner query](../../../../backend/src/SentinelKnowledgebase.Infrastructure/Repositories/InsightClusterRepository.cs)
starts from the clusters table and selects owners with old `LastComputedAt`
values. Owners with processed insights but no cluster rows cannot enter that
result set.

If the one requested rebuild produces no clusters, an owner who subsequently
finishes importing enough related items can remain without topics until they
request another rebuild or process a later non-deferred capture. An owner whose
earlier inputs produced no qualifying cluster has the same catch-up gap. A
successful later manual rebuild does not resolve the scheduling defect.

The disposable real-service reproduction paused capture processing, accepted six
deferred captures, and waited until their requested clustering job succeeded.
After resuming processing, all six insights completed but the owner still had
zero clusters and was absent from the actual nightly selection query. This
establishes the missed catch-up behavior without relying on timing probability.

## F3 — High — The worker cannot start in Development

Starting the real worker with `DOTNET_ENVIRONMENT=Development` fails while
building its dependency injection container. Shared
[infrastructure registration](../../../../backend/src/SentinelKnowledgebase.Infrastructure/DependencyInjection.cs)
adds ASP.NET authorization services. Development validation attempts to construct
`AuthorizationPolicyCache`, which requires an `EndpointDataSource` that is absent
from the generic worker host. The exception is raised at `builder.Build()` in
the [worker entry point](../../../../backend/src/SentinelKnowledgebase.Worker/Program.cs).

In the first live browser run, authentication and capture submission succeeded,
but the accepted capture remained Pending for the entire 60-second processing
check because the worker had exited. The same worker successfully starts and
processes captures in Production mode. Current worker unit tests exercise the
polling service, not complete
host construction with Development validation enabled.

## F4 — Medium — Existing frontend E2E contracts are stale

The six failures in [frontend browser tests](../../../../frontend/e2e/) are:

- Unauthorized-request redirect expects the removed dashboard search input and
  the older semantic-search endpoint.
- Three dashboard search tests expect search controls/results to stay on the
  dashboard, although the implemented feature uses the dedicated Search page.
- Dashboard error-state test looks for the old `search-error` selector.
- Topic navigation mock matches an exact URL without the paging/sorting query
  string now sent by the topic detail page; the browser displays a load error.

These failures do not establish that the corresponding current product flows
are broken. They establish that the suite cannot serve as an accurate regression
gate until its fixtures and acceptance expectations are updated.

## Classification and Clustering Behavior

Classification currently consists of explicit content types, tags, and
category/value label assignments supplied through capture clients or subsequent
user/assistant actions. Capture processing copies assigned tags and labels to
the processed insight. The LLM extracts title, summary, key insights, action
items, source title, and author; it does not run a separate automatic tag/label
classifier over the entire vault.

Topic discovery uses stored summary embeddings. It requires at least six
processed insights for the owner; edges connect mutual top-five neighbors with
cosine similarity at least 0.72. Only connected components with at least three
members become topics. Members are ranked by centroid similarity. Metadata is
generated from up to five representative summaries, with local keyword fallback
when generation fails. Topics expose a suggested `Topic` label, but v1 does not
write that suggestion into the editable labels system automatically.

Already Completed or Processing captures are skipped by ordinary capture
processing. Repeated full-vault work occurs in topic rebuilding, rather than in
the normal per-capture extraction guard.

## Completeness and Coverage Limits

The source and integration suites cover authenticated capture CRUD and bulk
ingestion, user isolation, labels/tags, language settings, processing controls,
vector search, topic browsing/search, assistant bulk actions, and Telegram's fake
Bot API flows. The frontend E2E tests mock the backend. The existing extension
E2E tests never request a browser fixture and only inspect generated files.
Passing these suites alone does not prove a browser-to-worker pipeline works.

Live production deployment health, real Telegram bot interaction, and real model
classification/retrieval quality are outside the completed baseline checks.
Folder organization and Markdown/PDF export remain unimplemented backlog items;
WhatsApp and Signal are intentionally deferred. The global status document and
older bug records lag behind the implementation.

## Repair Checklist

- [x] **F1:** Coalesce owner rebuild requests, skip unchanged inputs, and reuse
  unchanged cluster metadata; add regression coverage for repeated unchanged jobs.
- [x] **F1:** Preserve topic identity where membership is unchanged so saved topic
  links survive refreshes.
- [x] **F2:** Ensure deferred processing schedules a catch-up rebuild even when
  the owner has no persisted cluster rows; cover fresh imports and empty results.
- [x] **F3:** Repair worker host registration and add a Development startup test.
- [x] **F4:** Update all six outdated frontend E2E cases without dropping their
  current user-facing authentication, search, error, and topic coverage.
- [x] Add durable real-service browser and installed-extension capture tests to
  the standard suite; keep external AI/Telegram dependencies explicit.

## Local Evidence

Logs, TRX results, browser traces, screenshots, and the disposable smoke harness
are under `/private/tmp/sentinel-validation-20261010`. Temporary service resources
are removed after each run. Test accounts and AI credentials are disposable;
the existing service on port 5000 is not used.

## Repair Resolution — 2026-10-10

The [processing and clustering repair](../../27-processing-and-clustering-reliability/reviews/2026-10-10-implementation-verification.md)
implements every checklist item above. Normal updates maintain exact neighbors
incrementally; durable completion/deletion revisions prevent missed catch-up;
unchanged topics retain IDs and metadata; and Development startup is validated.
All 17 frontend browser cases and all five portable service/extension scenarios
pass. Earlier findings remain above as the recorded pre-repair evidence.
