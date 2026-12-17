# Operating the Clustering Repair

## Deployment

Stop the old clustering worker before starting the new worker image. Apply the
`IncrementalTopicClustering` migration, then update the API and both worker
roles together. Existing topics remain present during migration. On startup,
each worker queues a reconciliation job on the `clustering` queue, which
initializes their graph cache in owner batches and preserves their names and
matching identities. Startup does not wait for that job; if job storage is
unavailable, the worker keeps retrying the scheduling in the background.

The default batch window is 120 seconds. The dispatcher runs every minute on
the existing `clustering` queue. Capture completion and deletion write durable
revisions; failures between queue insertion and job recording can duplicate
delivery, but updates are serialized and unchanged inputs avoid AI calls.

Configuration under `Clustering` supports `BatchWindowSeconds` (default 120),
`DispatchBatchSize` (250), and `JobRecoverySeconds` (300). New arrivals do not
extend the first pending window. A mutation arriving during computation remains
pending for the next window. Initial bootstrap and highly connected deletions
can cost more than ordinary insertions.

`POST /api/v1/clusters/rebuild` requests immediate incremental reconciliation.
Use the optional `force=true` query parameter for a full graph repair. Both
return the existing accepted-job response. Forced repair still reuses unchanged
topic metadata. Topic naming is asynchronous; new groups initially use keyword
names. Failed naming leaves usable topics, and stale naming responses cannot
overwrite newer representative content.

## Verification

Run the normal .NET, frontend, and extension suites. The repository also provides
a portable service fixture through [the E2E runner](../../../scripts/run-service-e2e.mjs):

```bash
node scripts/run-service-e2e.mjs
```

Prerequisites are Docker, Node.js 24, installed frontend/extension npm
dependencies, and the project's Playwright Chromium. The fixture selects free
ports, uses a uniquely named Compose project, applies actual migrations, runs
separate Development-mode workers, serves the compiled frontend through Caddy,
and tests an unpacked Chrome extension. Linux requires a display, normally:

```bash
xvfb-run -a node scripts/run-service-e2e.mjs
```

AI responses are deterministic and local; production credentials and paid model
calls are not used. Traces, screenshots, and container logs are written to the
ignored `output/playwright/service-e2e` directory. The fixture removes its
containers and volumes after completion or a test failure.

## Monitoring

The existing observability meter now emits `clustering.comparisons.count`,
`clustering.updates.count`, `clustering.duration.ms`,
`clustering.update.lag.ms`, and `clustering.metadata.count`. Update outcomes
distinguish changed and unchanged work; metadata outcomes include generated,
reused, fallback, and discarded stale results. Owner IDs stay in logs rather
than metric labels. Inspect increasing update lag, failed jobs, or unexpected
comparison/AI activity for unchanged inputs before forcing a rebuild.
