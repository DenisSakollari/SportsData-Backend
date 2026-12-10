# Architecture and engineering notes

```mermaid
flowchart LR
  A[API-Football] --> P[Provider adapters]
  B[Football-Data.org] --> P
  S[Simulation adapters] --> P
  W[Background worker] --> I[Ingestion engine]
  I --> P
  P --> V[Normalize and validate]
  V --> M[Canonical ID and freshness checks]
  M --> D[(SQL Server)]
  D --> R[(Redis snapshot cache)]
  R --> X[REST API]
  D --> X
  X --> U[Operations dashboard / Swagger]
```

## Poll sequence

1. Worker calls `PollAsync`, which serializes work via a semaphore (including simulation commands).
2. `ProviderMonitor` checks enabled state and circuit retry deadline.
3. Adapter performs HTTP requests with a linked cancellation token and per-attempt timeout. HTTP errors, 429 retry deadlines, invalid JSON and API-Football's HTTP-200 application errors are recognized.
4. Engine filters competitions and validates records. A malformed selected fixture or missing previously-live fixture can reject the batch.
5. If a provider fails, the monitor records latency and failure count, opens its circuit on repeated failures or explicit cooldown, and moves to the next provider. No aggressive retry loop.
6. Resolve external IDs using persisted mapping; otherwise derive canonical ID from normalized competition, ordered teams and UTC date. `Merge` guards against old source timestamps, finished-to-live transitions, and obvious delayed-backup clock regressions.
7. Save the accepted batch and provider mappings in one EF Core SaveChanges transaction. Refresh the cache. Expose poll status and match views.
8. If all feeds are unusable, keep last known snapshots, mark live matches stale and serve 503 for the live route only if no live snapshot exists.

## Persistence

`Matches`: internal key, league, status, kickoff, simulation flag, serialized snapshot. Index on simulation flag, status, kickoff.

`ProviderMappings`: composite primary key (provider, external ID), foreign key to Matches. Multiple provider-specific identifiers point to the same canonical match.

Redis key `SportsData:sports:v1:simulation` or `SportsData:sports:v1:live` contains a JSON snapshot list with expiration. Every successful poll refreshes the key; when missing or unavailable, API reads the database. Dashboard metrics report hit/miss/error counts since process startup. The cache is not a data durability layer.

## Provider docs and assumptions

- API-Football v3 daily fixtures and optional batched `ids` details: https://www.api-football.com/documentation-v3
- API-Football quota guidance: https://www.api-football.com/news/post/how-to-optimize-api-sports-calls-and-quota-usage
- Football-Data.org v4 match format and status: https://docs.football-data.org/general/v4/match.html
- Football-Data.org scores: https://docs.football-data.org/general/v4/overtime.html
- SQL Server container guide: https://learn.microsoft.com/sql/linux/quickstart-install-connect-docker

No live credentials were used to validate provider responses. Parser tests use synthetic examples modeled on documented schemas. The free backup can be delayed and its goals/events depend on coverage. Source timestamp availability varies. Real integrations require provider-specific contract validation with valid credentials.

## Production evolution

1. Separate ingestion and query services. Use a transactional outbox so saved snapshots and messages cannot diverge on process crashes.
2. Publish match updates via Kafka, keyed by internal match ID; consumers must be idempotent, handle duplicate messages and preserve ordering per key.
3. Normalize events into relational tables with provider event IDs and correction/version history. Add explicit cross-provider team/competition mappings and reconciliation tooling.
4. Add a midnight/backfill strategy, real provider quota budget counters, stronger per-fixture failover, match coverage checks and source-specific freshness rules.
5. Add structured persistent telemetry and OpenTelemetry metrics/tracing, alert on latency/staleness thresholds, and load test with realistic traffic.
6. Add Kubernetes deployment, readiness/liveness probes, resource limits and rolling updates only after ingestion ownership and distributed concurrency are solved.

No wagering functionality, market pricing, odds settlement, Kafka broker, or Kubernetes cluster is included. These are reasonable follow-on interview discussion topics, not claims about the current implementation.
