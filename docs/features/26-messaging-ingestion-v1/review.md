# Code Review: Messaging Ingestion v1

- **Date:** 2026-08-10
- **Reviewer:** Codex (GPT-5.6)
- **Target branch:** `codex/implement-telegram-bot-connection`
- **Target commit:** `276f7323f8087a06f8b37164a4af74660240464d`
- **Compared with:** `01fb114037f457f64f3a4264b9eb1c93a17b49c2`
- **Specification:** [Messaging Ingestion v1 feature specification](feature-spec.md)

## Scope and Verdict

This review covers the two implementation commits above the feature specification, including the authenticated API, persistence model, worker polling, Angular settings UI, and automated tests.

- [ ] **APPROVE:** Ready to merge.
- [x] **REQUEST CHANGES:** Complete every item in the repair checklist.

## Specification Compliance

- **Authenticated integration API:** Partial pass. Status, link-code issuance, and unlink endpoints exist and are authenticated, but unlink does not invalidate pending link codes.
- **Private-chat text ingestion:** Partial pass. Unsupported update and media shapes are filtered, but normalization can emit an invalid or oversized source URL and can block the cursor on a poison message.
- **Capture mapping:** Partial pass. Note content, Telegram metadata, tag, and label are mapped, but `receivedAt` does not use Telegram's message timestamp and URL extraction does not reliably follow Telegram entities.
- **Persistence:** Fail. The model contains chat links, link codes, and a cursor, but no deployable EF Core migration exists.
- **Duplicate protection and retry:** Fail. The cursor is committed only after the whole batch, so partial failures can duplicate captures or turn a previously consumed link code into a capture on retry.
- **One active chat and multi-user isolation:** Fail. Active bindings are not uniquely enforced, and relinking a chat to another owner leaves the previous owner reporting an active link.
- **Worker long polling:** Fail. The worker project does not compile and the production ingest worker is not given the bot token.
- **Frontend states:** Partial pass. Linked, unlinked, and code-issued states exist, but an expired code remains visible as `0s` and its timer continues running.
- **Automated test plan:** Fail. The three added integration tests do not compile, and the specified filtering, expiry, invalid-code, isolation, deduplication, retry, cursor, normalization, and frontend-state cases are absent.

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

Pending completion of the repair checklist.
