# Code Review: Messaging Ingestion v1

The latest assessment is [round 2, dated 2026-09-30](#round-2--2026-09-30). Both review rounds and their repair history are retained below.

- **Date:** 2026-08-10
- **Completed:** 2026-08-11
- **Reviewer:** Codex (GPT-5.6)
- **Target branch:** `codex/implement-telegram-bot-connection`
- **Target commit:** `276f7323f8087a06f8b37164a4af74660240464d`
- **Compared with:** `01fb114037f457f64f3a4264b9eb1c93a17b49c2`
- **Specification:** [Messaging Ingestion v1 feature specification](feature-spec.md)

## Scope and Verdict

This review assesses the two original implementation commits above the feature specification and tracks the subsequent repair commits across the authenticated API, persistence model, worker polling, Angular settings UI, and automated tests.

- [x] **APPROVE:** Ready to merge.
- [ ] **REQUEST CHANGES:** Complete every item in the repair checklist.

## Specification Compliance

- **Authenticated integration API:** Pass. Status, concurrent link-code issuance, unlink, pending-code invalidation, and ownership transfer are authenticated and covered.
- **Private-chat text ingestion:** Pass. Private text is accepted; group, media-only, inline, unlinked, and post-unlink updates are ignored while the cursor advances.
- **Capture mapping:** Pass. Telegram text, entity-aware URLs, timestamps, bounded display metadata, tags, and labels map to the existing note capture contract.
- **Persistence:** Pass. Deployable migrations create the Telegram schema, idempotency ledger, and filtered uniqueness constraints, with a current EF model snapshot.
- **Duplicate protection and retry:** Pass. Each update and cursor checkpoint commit atomically, captured messages are uniquely reserved, pending processing enqueue is retryable, and replay/transient-failure tests remain duplicate-free.
- **One active chat and multi-user isolation:** Pass. Filtered unique indexes and serialized link-code lifecycle changes enforce active owner/chat/code integrity and isolated capture ownership.
- **Worker long polling:** Pass. The worker builds, receives validated production configuration, resumes from its cursor, retries failed cycles, and keeps the bot token out of framework request logs.
- **Frontend states:** Pass. Linked, unlinked, issued-code, expired-code, refresh, and unlink interactions are implemented and covered.
- **Automated test plan:** Pass. Backend unit, worker, PostgreSQL integration, normalization, and Angular state coverage now exercise every automated scenario listed in the feature specification.

## Findings

### F1 — High — The branch does not build or compile its Telegram integration tests

**Status:** Resolved in the F1 repair commit. The worker and Telegram integration test project now compile.

- **Evidence:** [Worker startup](../../../backend/src/SentinelKnowledgebase.Worker/Program.cs) references `TelegramIntegrationOptions` without importing its namespace. `dotnet build` fails at line 21 with `CS0246` and `CS0103`.
- **Evidence:** [Integration test fixture](../../../backend/tests/SentinelKnowledgebase.IntegrationTests/IntegrationTestFixture.cs) exposes a public method returning the internal `FakeTelegramApiHttpClientFactory`. The Telegram test project fails with `CS0050`.
- **Impact:** The worker cannot be shipped, and the added backend tests cannot run in CI.
- **Required repair:** Restore a clean solution build and make the Telegram integration test assembly compile.

### F2 — High — Production migrations cannot create the Telegram schema

**Status:** Resolved in the F2 repair commit. A deterministic migration creates the Telegram link, code, and cursor tables, and the EF model has no pending changes.

- **Evidence:** [Application database model](../../../backend/src/SentinelKnowledgebase.Infrastructure/Data/ApplicationDbContext.cs) registers three Telegram entities, but the implementation range contains no migration or model-snapshot update under [backend migrations](../../../backend/src/SentinelKnowledgebase.Migrations/Migrations/).
- **Evidence:** The cursor seed uses `DateTimeOffset.UtcNow` in `OnModelCreating`, which would make generated seed data change whenever the model is scaffolded.
- **Impact:** The production migrator completes without creating the Telegram tables, after which every linking or polling database query fails at runtime.
- **Required repair:** Add a deterministic EF Core migration and snapshot for all Telegram persistence required by the final implementation.

### F3 — High — Production configuration disables polling and may expose the bot token

**Status:** Resolved in the F3 repair commit. Production passes the token only to the ingest worker, option ranges are validated at startup, and the token-bearing Telegram client has framework request logging removed.

- **Evidence:** [Production compose configuration](../../../deploy/docker-compose.prod.yml) does not pass a Telegram bot token to `worker-ingest`, so the hosted service exits immediately in production.
- **Evidence:** [Telegram polling](../../../backend/src/SentinelKnowledgebase.Application/Services/Telegram/TelegramIntegrationService.cs) creates the default logged `HttpClient` and places the secret bot token in the request path. Default HTTP client logging can therefore record the credential.
- **Evidence:** Poll timeout, limit, cadence, link-code TTL, and capture-length options are accepted without startup validation.
- **Impact:** The feature is unavailable in the documented production deployment, invalid values can destabilize polling, and diagnostic logs can disclose the bot credential.
- **Required repair:** Wire the token only into the ingest worker, document the environment setting, validate option ranges, and use a Telegram client whose request logging cannot emit the token.

### F4 — High — Polling is not idempotent across partial failures or restarts

**Status:** Resolved in the F4 repair commit. Each update now locks and advances the cursor in the same transaction as link consumption or capture creation, while a unique captured-message record prevents replay and retains retryable processing-enqueue state.

- **Evidence:** [Polling implementation](../../../backend/src/SentinelKnowledgebase.Application/Services/Telegram/TelegramIntegrationService.cs) creates captures and consumes link codes inside the loop but advances `LastProcessedUpdateId` only after every update succeeds.
- **Evidence:** No processed-update or message identifier is stored despite the specification requiring duplicate protection by `update_id` or message identifiers.
- **Impact:** If a later update, database save, or enqueue operation fails, the next poll replays earlier updates. Captures can be duplicated; a replayed link-code message can become a normal capture after its first pass consumed the code. A failure after capture creation can also leave processing enqueue state ambiguous.
- **Required repair:** Process each update transactionally with the cursor, persist an idempotency record for accepted captures, and make pending processing enqueue retryable without creating another capture.

### F5 — High — Active chat ownership and unlink semantics violate isolation requirements

**Status:** Resolved in the F5 repair commit. Partial unique indexes enforce one active owner, chat, and link code; owner-row locking serializes link-code lifecycle changes; relinking transfers chat ownership; and unlink consumes every pending code.

- **Evidence:** [Link-code consumption](../../../backend/src/SentinelKnowledgebase.Application/Services/Telegram/TelegramIntegrationService.cs) unlinks active chats only for the new owner. It does not unlink an existing owner of the same Telegram chat.
- **Evidence:** [Telegram chat indexes](../../../backend/src/SentinelKnowledgebase.Infrastructure/Data/ApplicationDbContext.cs) are non-unique, so concurrent requests can leave multiple active chats for one Sentinel user or one chat active for multiple users.
- **Evidence:** Unlinking a user leaves their unconsumed link codes valid, allowing a later bot message to relink the account after the user chose to disconnect it.
- **Impact:** Status can claim that two users own the same chat while ingestion routes to only the newest record. This breaks owner isolation, one-active-chat behavior, and the requirement that unlink stop future ingestion.
- **Required repair:** Enforce unique active owner/chat constraints, transfer chat ownership consistently during relink, consume pending codes during unlink, and make link-code consumption single-use under concurrency.

### F6 — Medium — Capture normalization can produce invalid data and inaccurate metadata

**Status:** Resolved in the F6 repair commit. A focused normalizer now honors Telegram URL and text-link entities in message order, validates URL and content limits, trims fallback URL punctuation, uses the Telegram message timestamp, and assembles bounded sender/chat display names.

- **Evidence:** [URL extraction](../../../backend/src/SentinelKnowledgebase.Application/Services/Telegram/TelegramIntegrationService.cs) uses `https?://\S+`, which includes trailing punctuation, ignores Telegram URL entities, and can exceed the capture contract's 2,048-character `SourceUrl` limit.
- **Evidence:** Internal ingestion bypasses API validation, so an invalid URL can reach a length-constrained database column and repeatedly prevent cursor advancement.
- **Evidence:** `receivedAt` is set to local processing time instead of the Telegram message timestamp, and available sender/chat names are only partially assembled.
- **Impact:** One valid Telegram text message can poison the polling loop, and stored metadata can misrepresent when and by whom the message was received.
- **Required repair:** Introduce a testable normalizer that honors Telegram entities, validates capture-contract limits, uses Telegram timestamps, and assembles available display data.

### F7 — Medium — The settings UI never transitions a pending code to an expired state

**Status:** Resolved in the F7 repair commit. The Angular settings flow now stops its timer at expiry, renders a distinct expired-code state, resets that state on status changes, and tests unlinked, issued, linked, unlink, and expired interactions.

- **Evidence:** [Settings countdown](../../../frontend/src/app/features/settings/settings.component.ts) clamps the remaining seconds to zero but leaves the interval running and retains the pending code.
- **Evidence:** [Settings template](../../../frontend/src/app/features/settings/settings.component.html) continues to render `Expires in 0s` rather than an expiry state.
- **Impact:** The UI implies that an unusable code is still pending and performs unnecessary timer work until navigation destroys the component.
- **Required repair:** Stop the timer at expiry, render an explicit expired state, and cover issued, linked, unlinked, expired, and unlink interactions.

### F8 — Medium — Required acceptance and regression coverage is missing

**Status:** Resolved in the F8 repair commit. Backend integration coverage now exercises code expiry/invalidity/single use, update filtering, unlinked and post-unlink behavior, multi-user isolation, cursor offsets, API recovery, replay safety, and partial failures; worker tests cover retry and disabled polling; normalizer and Angular state tests cover the remaining unit/UI cases.

- **Evidence:** [Telegram integration tests](../../../backend/tests/SentinelKnowledgebase.IntegrationTests/TelegramIntegrationsControllerTests.cs) cover only a happy-path link/capture flow, endpoint status, and link deactivation, and currently do not compile.
- **Evidence:** [Settings tests](../../../frontend/src/app/features/settings/settings.component.spec.ts) only exercise pre-existing language preference behavior; Telegram service calls are stubs without assertions.
- **Impact:** Most of the specification's failure modes can regress without CI detection, including filtering, invalid/expired codes, unlink behavior, multi-user isolation, normalization, duplicate protection, cursor resumption, transient failures, and all Telegram UI states.
- **Required repair:** Add focused unit and integration coverage for the remaining backend, worker, and frontend acceptance scenarios after the correctness repairs are in place.

## Repair Checklist

- [x] **F1:** Restore worker and Telegram integration-test compilation.
- [x] **F2:** Add deterministic, deployable Telegram persistence migrations.
- [x] **F3:** Harden and wire Telegram production configuration without logging the bot token.
- [x] **F4:** Make per-update ingestion, cursor advancement, and capture enqueue idempotent and restart-safe.
- [x] **F5:** Enforce active binding ownership, single-use linking, and unlink invalidation.
- [x] **F6:** Normalize Telegram text, URLs, timestamps, and display metadata to the capture contract.
- [x] **F7:** Implement and test an explicit frontend link-code expiry state.
- [x] **F8:** Complete the feature-spec backend, worker, and frontend regression coverage.

## Baseline Verification

- `git diff --check 01fb114...HEAD`: passed.
- API project build: passed with pre-existing dependency/security warnings.
- Worker project build: failed with `CS0246` and `CS0103` in Telegram option registration.
- Existing backend unit tests: 90 passed.
- Telegram integration tests: compilation failed with `CS0050` in the test fixture.
- Frontend tests: 65 passed, including one settings test that does not assert Telegram behavior.
- Frontend production build: not assessed because the available Node.js 26 runtime is unsupported by Angular 21 and aborts during the production build; Angular's test build succeeds.

## Final Verification

- `git fetch origin master`: `origin/master` remains `ce8273d`; it is the branch merge base, so no rebase was required (`0` master-only commits).
- `git diff --check 01fb114...HEAD`: passed.
- Full .NET solution build: passed with pre-existing package-vulnerability and nullable-analysis warnings.
- Backend unit and worker tests: 98 passed.
- PostgreSQL-backed backend integration tests: 117 passed, including all 14 Telegram integration tests.
- EF Core pending-model check: passed with no changes since the latest migration.
- Generated Telegram binding-integrity migration SQL: passed inspection.
- Frontend tests: 68 passed across 19 files.
- Angular 21 production build: passed under Node.js 24 with pre-existing stylesheet-budget and local LMDB cache warnings.
- Production Docker Compose configuration: passed.
- Live Telegram bot/manual-chat scenarios were not run because no production bot token or Telegram chat was placed in scope; the fake Bot API integration suite covers the equivalent automated flows.

## Round 2 — 2026-09-30

- **Reviewer:** Codex (GPT-6).
- **Target:** `10f0862` on `codex/implement-telegram-bot-connection`, including the original implementation and every round-1 repair.
- **Specification:** [Messaging Ingestion v1](feature-spec.md).
- **Verdict:** Approve after repairs. All five additional findings below were reproduced, fixed individually, and verified.

### Scope and assumptions

This round rechecks API authentication and ownership, code lifecycle and expiry, PostgreSQL constraints and transactions, polling/cursor recovery, processing dispatch, capture normalization, deployment wiring, and Angular request/timer lifecycle. Findings describe behavior at the target commit; repair status will be updated without rewriting the original evidence.

The single configured deployment bot remains the v1 model. Live bot credentials are not required for the regression tests. Processing dispatch is an at-least-once handoff to the existing Hangfire pipeline: the capture/cursor transaction prevents duplicate captures, but a process failure between queue insertion and recording its job ID can enqueue the same capture again. This review does not claim exactly-once external job dispatch.

### R2-1 — High — An HTTP timeout permanently stops the polling worker

- **Evidence:** [Hosted polling loop](../../../backend/src/SentinelKnowledgebase.Worker/TelegramPollingHostedService.cs) catches every `OperationCanceledException` and exits, regardless of whether the host's stopping token was cancelled.
- **Reproduction:** Have `PollAndIngestAsync` throw `TaskCanceledException` with an inner `TimeoutException` while the stopping token remains active. The newly parameterized worker test never observes a second poll and fails its bounded retry assertion; the existing HTTP-error variant passes.
- **Impact:** A normal HTTP timeout disables Telegram ingestion until the worker process restarts, violating transient-error recovery.
- **Repair:** Exit only for requested host shutdown, retry request timeouts, and test both timeout recovery and cancellation during an active request/cadence delay.
- **Status:** Resolved. Cancellation exits only when the host stopping token is cancelled; request timeouts retry, and cancellation during both polling and cadence completes cleanly. Five worker test cases pass.

### R2-2 — Medium — Entity URLs are changed by prose punctuation trimming

- **Evidence:** [Capture normalizer](../../../backend/src/SentinelKnowledgebase.Application/Services/Telegram/TelegramCaptureNormalizer.cs) applies `TrimTrailingPunctuation` to both regex matches and explicit Telegram entity targets.
- **Reproduction:** Valid `url`/`text_link` targets ending in `!`, `?`, or `)` are stored without their final character. Three focused entity-target tests fail against the current implementation.
- **Impact:** Captures can point at a different path or query from the link the user sent. Telegram already supplies exact entity boundaries, so guessing punctuation is inappropriate for those targets.
- **Repair:** Preserve authoritative entity targets, keep punctuation cleanup for plain-text fallback detection, validate limits/schemes, and cover entity ordering and schemeless domain URLs.
- **Status:** Resolved. Entity targets retain their exact punctuation, plain-text fallback still trims prose punctuation, bare-domain entities gain HTTPS, and invalid ranges/schemes/oversized targets are rejected. All 15 normalizer tests pass.

### R2-3 — High — A stale cursor discards a legitimate new update sequence

- **Evidence:** [Polling service](../../../backend/src/SentinelKnowledgebase.Application/Services/Telegram/TelegramIntegrationService.cs) always sends the persisted offset and unconditionally skips IDs at or below its checkpoint.
- **Protocol:** Telegram can choose a new random update ID after at least a week without updates, and retains pending updates for no more than 24 hours. See the official [Update contract](https://core.telegram.org/bots/api#update) and [update delivery contract](https://core.telegram.org/bots/api#getting-updates).
- **Reproduction:** Seed an eight-day-old checkpoint, return a valid linked private message with a lower ID, and poll. The integration test expects one capture but gets zero; the fresh-checkpoint replay variant passes.
- **Impact:** An inactive deployment silently ignores legitimate messages when the random sequence restarts below its old checkpoint.
- **Repair:** Resynchronize an offset older than Telegram's retention window, accept the first update of the new sequence transactionally, and retain fresh-cursor/message-ledger duplicate protection.
- **Status:** Resolved. Checkpoints older than the 24-hour update-retention window omit the offset and accept a recovered sequence under the cursor lock. Three PostgreSQL cases cover fresh suppression, two-day/eight-day recovery, replay in a new scope, and subsequent offset resumption.

### R2-4 — Medium — The poller inherits a persistent subscription that can exclude messages

- **Evidence:** [Polling request](../../../backend/src/SentinelKnowledgebase.Application/Services/Telegram/TelegramIntegrationService.cs) omits `allowed_updates`. The official [getUpdates contract](https://core.telegram.org/bots/api#getupdates) states that omission reuses the bot's previous subscription setting.
- **Reproduction:** The new request-contract test fails because `allowed_updates=["message"]` is absent. A bot previously configured for only callbacks/inline queries will keep that filter even after Sentinel is configured with its token.
- **Impact:** A deployment can successfully poll yet never receive the private text or link-code messages this feature requires.
- **Repair:** Explicitly request `message` updates and retain local filtering for unsupported contexts and previously queued update types.
- **Status:** Resolved. Every getUpdates request now explicitly sends the JSON message subscription. The request-contract regression and all 18 Telegram integration cases pass, including local unsupported-update filtering.

### R2-5 — Medium — A late settings response starts a timer after component destruction

- **Evidence:** [Settings status loading](../../../frontend/src/app/features/settings/settings.component.ts) always applies an awaited response and calls `startCountdown`. `ngOnDestroy` clears only the timer that exists at that instant.
- **Reproduction:** Begin refresh, destroy the component, then resolve the status response with a pending code. The new Angular test observes a new 1,000 ms countdown interval after destruction.
- **Impact:** Navigating away while a request is in flight leaves a discarded settings component updating until the code expires, potentially for the configured 24-hour maximum TTL.
- **Repair:** Ignore responses after destruction, avoid later status requests from an initialization/mutation continuation, and verify existing code/expiry/unlink states remain correct.
- **Status:** Resolved. DestroyRef guards both starting status requests and applying awaited responses. Navigation no longer restarts a countdown or triggers a later status refresh after link/unlink completion; the existing visible state tests remain green.

### Round-2 repair checklist

- [x] **R2-1:** Retry HTTP timeouts and exit polling only for host shutdown.
- [x] **R2-2:** Preserve exact Telegram entity URLs while validating the capture contract.
- [x] **R2-3:** Recover stale polling cursors without weakening fresh replay protection.
- [x] **R2-4:** Explicitly subscribe to message updates.
- [x] **R2-5:** Prevent late settings responses from restarting destroyed timers.

### Checks that passed during diagnosis

- PostgreSQL expired-code renewal: replacement is issued successfully and exactly one code remains active. The suspected unique-index ordering failure did not reproduce and is not a finding.
- Fresh-cursor replay suppression and ordinary HTTP-error retry still pass.
- The new failing tests cover transitions absent from the original round's successful regression matrix.

### Round-2 final verification

- Full .NET solution build: passed under SDK 10.0.401, with pre-existing nullable-analysis warnings.
- Backend unit/worker tests: 110 passed, including all five timeout/shutdown and 15 normalization cases.
- PostgreSQL integration tests: 121 passed, including all 18 Telegram cases.
- Frontend tests: 72 passed across 19 files, including eight settings cases.
- `npm run build`: passed under supported Node.js 24.21.0. Existing stylesheet-budget and local LMDB cache warnings remain.
- Actual migration smoke test: all 13 migrations applied to an isolated PostgreSQL 18/pgvector database; no pending EF model changes. A populated upgrade reconciled conflicting owner/chat/code rows and all three active uniqueness constraints rejected duplicates.
- Production Docker Compose configuration, Prettier for touched TypeScript files, and `git diff --check`: passed.
- Current-master check on 2026-09-30: fetched `origin/master` at `ce8273d`, which is already the branch merge base. No rebase was required.
- Live Telegram chat testing remains unperformed; the Bot API response scenarios were exercised with the fake API against real PostgreSQL. The disposable migration database was removed after verification.

### Round-2 commits

- `9f520b7`: initial review and open checklist, committed before implementation repairs.
- `65a9e9c`: R2-1 timeout/shutdown fix, regression tests, and review update.
- `2552074`: R2-2 entity URL preservation, regression tests, and review update.
- `b0f8261`: R2-3 stale-cursor recovery, PostgreSQL tests, and review update.
- `c11c925`: R2-4 explicit message subscription, request test, and review update.
- `0d3d186`: R2-5 settings lifecycle guard, navigation tests, and review update.

## Round 3 (PR #4 review, 2026-12-16)

### R3-1: Reused update ids can silently drop new messages

- **Evidence:** `TelegramIngestedMessages` used `TelegramUpdateId` as its primary key and the ingestion duplicate check matched on it. Telegram may restart its update sequence after a week of inactivity, which the stale-cursor recovery (R2-3) already expects, so a new message can repeat a stored update id.
- **Impact:** The duplicate check returned early for the new message while the cursor advanced, so the message never became a capture and nothing reported it.
- **Repair:** Deduplicate only on the permanent `(TelegramChatId, TelegramMessageId)` unique key. The table now has a generated `Id` primary key; `TelegramUpdateId` remains as a diagnostic column. Migration `TelegramIngestedMessageSurrogateKey` backfills distinct ids for existing rows.
- **Status:** Resolved. A PostgreSQL integration test ingests a message, simulates a sequence restart that repeats its update id, and verifies the second message is captured; it fails against the previous check. A populated upgrade from `TelegramBindingIntegrity` assigned distinct ids and moved the primary key.

### R3-2: Short link codes can collide and are guessable

- **Evidence:** Link codes were `SNT-` plus 8 hex characters sliced from a GUID (32 bits). `IX_TelegramLinkCodes_Code` is unique across every code ever issued, and issuing had no collision handling.
- **Impact:** As codes accumulate, a collision makes `POST /link-code` fail with a 500 error. A 32-bit active code is also a weak bearer secret for linking a chat to an account.
- **Repair:** `TelegramLinkCodeGenerator` draws 16 characters from a cryptographic random source over an unambiguous base32 alphabet (80 bits), formatted `SNT-XXXX-XXXX-XXXX-XXXX` within the 32-character column. Issuing regenerates on the rare collision instead of failing.
- **Status:** Resolved. Unit tests cover the format, length limit and uniqueness over 10,000 codes; the issuing integration test asserts the new format. The collision retry path is not exercised directly because the generator is not injectable.

### Round-3 checklist

- [x] **R3-1:** Deduplicate Telegram messages by chat and message id, not update id.
- [x] **R3-2:** Issue long, cryptographically random link codes and regenerate on collision.
