# SportsData — football feed resilience lab
[![Backend CI](https://github.com/DenisSakollari/SportsData-Backend/actions/workflows/ci.yml/badge.svg)](https://github.com/DenisSakollari/SportsData-Backend/actions/workflows/ci.yml)

A C# / ASP.NET Core 10 portfolio project for a sports-data backend. It ingests football fixtures from API-Football and Football-Data.org, maps their formats into a canonical match model, fails over when a feed is unusable, persists snapshots in SQL Server, caches reads in Redis and exposes REST endpoints with an operations dashboard. Simulation mode works without an API subscription.

**Status:** implementation delivered as source code. The browser-only preview was exercised separately; the .NET build, xUnit suite and Docker/SQL/Redis integration must still be run locally or in the supplied GitHub Actions workflow. This is a portfolio implementation, not a production sportsbook or a claim of guaranteed real-time delivery.

## Quick start (Windows — recommended)

1. Install [Docker Desktop](https://www.docker.com/products/docker-desktop/). Use Linux containers / WSL 2. Allocate at least 4 GB of memory to Docker if possible; SQL Server needs substantial RAM. Start Docker Desktop.
2. Extract the ZIP and open the **SportsDataBackend** folder in VS Code. Open Terminal > New Terminal (PowerShell).
3. Run:

```powershell
Copy-Item .env.example .env
# Optional: open .env and replace the local example SQL password with your own.
docker compose up --build -d
docker compose logs -f api
```

4. Once the application starts and a poll completes, open **http://localhost:8080**. Press Ctrl+C to leave the log viewer; this does not stop containers. Open **http://localhost:8080/swagger** to exercise the actual REST API. The JSON schema is at `/openapi/v1.json`.

No API key is required for simulation. The default Docker configuration runs **actual SQL Server and Redis**, with fictional sports data. The dashboard will identify the database and cache in use. The SQL port and Redis port are not published; the API is exposed only on localhost.

Useful commands:

```powershell
docker compose ps
docker compose logs --tail=100 api
docker compose stop
docker compose up -d
docker compose down
```

`docker compose down -v` additionally deletes the SQL volume and its match history. Only use it to intentionally reset local data (for example, after changing the SQL SA password). `scripts/start.ps1` is an optional wrapper; if Windows blocks scripts, use the manual commands above rather than changing system-wide execution policy.

## Try without Docker

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). From the extracted project root:

```powershell
dotnet restore SportsData.slnx
dotnet run --project src/SportsData.Api --urls http://localhost:8080
```

This runs the C# backend with **in-memory storage and cache**. It is useful for debugging but data will be lost on restart. The Docker path is needed to demonstrate real SQL Server and Redis. Alternatively, open `docs/preview.html` directly in your browser for a standalone UI-only walkthrough. That preview has no backend connection, does not test .NET or a database, and uses simulated cache/storage metrics.

## Demonstration script (2–3 minutes)

1. Open the dashboard. Notice four fictional fixtures, the active primary feed, polling latency and cache statistics.
2. Open Inter–Juventus to inspect the timeline. Click **Simulate Inter goal**; the score and event list update.
3. Click **Disable primary**. The backup becomes active. Its differing provider ID and team spelling resolve to the same internal match ID.
4. Click **Disable backup**. The feed becomes unavailable; the last stored live scores remain visible and are marked stale. New goals are not published while both feeds are down.
5. Click **Restore primary**. Polling resumes; the dashboard reports recovery. Restore backup too.
6. Open Swagger. Call `/api/matches/live`, `/api/providers/status`, `/api/matches/history`, and `/health`. Show the `isStale`, `freshnessVerified` and `eventsStale` fields.

The simulation starts with a 67th-minute fictional match. Goal injection is deliberately capped at minute 89; restart the application to reset the simulated score. Simulated data is isolated from real data by mode-specific IDs/cache keys. Repeated calendar dates accumulate demonstration records in SQL.

## Connect real providers

- API-Football: https://www.api-football.com/ — create an account and copy the direct API-Sports key. Documentation: https://www.api-football.com/documentation-v3
- Football-Data.org: https://www.football-data.org/ — create an account and copy your token. Documentation: https://docs.football-data.org/general/v4/match.html

In your private `.env` (already ignored by Git):

```dotenv
FEED_MODE=Live
API_FOOTBALL_KEY=your_key_here
FOOTBALL_DATA_KEY=your_token_here
POLL_SECONDS=1800
STALE_SECONDS=2100
ENRICH_EVENTS=true
```

Restart with `docker compose up -d --force-recreate api`. At least one key is required; both are needed for true external-provider failover. Live mode never silently falls back to fictional data, and the demo write endpoints are not registered in live mode.

The default live polling cadence is **30 minutes**, intentionally conservative. API-Football requests a UTC-day fixture list and optionally one batched detail request for up to 20 live/completed matches, so the default makes roughly 48–96 requests per day before restarts and exceptional retries. Check your actual plan and coverage; do not shorten the interval blindly. Football-Data.org may return delayed data and limited events depending on subscription. Set `ENRICH_EVENTS=false` to conserve calls, at the expense of timelines. A paid plan can support shorter polling, subject to its limits. Live results are near-real-time **only within the cadence and provider freshness**; no guarantee of upstream latency is made. Use simulation for a fast demo. Never commit keys or distribute licensed provider data without permission.

## Endpoints

| Method | Path | Description |
| --- | --- | --- |
| GET | `/api/system` | Active feed, provider health, cache counters, ingestion status |
| GET | `/api/providers/status` | Request/failure counts, circuit state, latency, retry time |
| GET | `/api/matches` | All stored fixtures for the selected mode |
| GET | `/api/matches/live` | Live and half-time fixtures; 503 if no snapshot and feed unavailable |
| GET | `/api/matches/{id}` | Canonical match detail and freshness |
| GET | `/api/matches/{id}/events` | Timeline, availability, stale flag |
| GET | `/api/matches/history?league=Serie%20A&page=1&pageSize=25` | Completed fixtures collected by this backend, paginated |
| GET | `/api/leagues` | Configured competitions |
| GET | `/health/live` | Process liveness |
| GET | `/health` | Storage/cache readiness and feed state |
| GET | `/openapi/v1.json` | OpenAPI contract |
| POST | `/api/demo/primary-down` | Simulation only: fail primary |
| POST | `/api/demo/primary-up` | Simulation only: restore primary |
| POST | `/api/demo/backup-down` | Simulation only: fail backup |
| POST | `/api/demo/backup-up` | Simulation only: restore backup |
| POST | `/api/demo/goal` | Simulation only: add fictional goal |

The canonical response is a `MatchView` containing `match` (the snapshot), `isStale`, `freshnessVerified`, `eventsStale`, `ageSeconds`. `observedAt` is the backend observation timestamp; `sourceUpdatedAt` is supplied only when the upstream provider exposes it. A newly fetched HTTP response is not necessarily fresh upstream data. The project never fabricates a missing source timestamp.

## Tests and verification

```powershell
dotnet test SportsData.slnx
# With Docker running and the simulation backend ready:
python scripts/smoke.py http://localhost:8080
```

The xUnit suite covers aliases and stable IDs, status mapping, validation, stale data, old update rejection, parser fixtures, rate-limit application errors, circuit recovery and an in-memory integration flow. `scripts/smoke.py` checks the real HTTP interface, failover, score updates, stale data, history and recovery. It changes simulation state, so run only against a demo environment. `.github/workflows/ci.yml` builds and tests the solution and then runs the SQL Server/Redis compose smoke test.

## Repository structure

```
SportsDataBackend/
  src/SportsData.Api/
    Domain/           # Canonical model, validation, identity and freshness
    Providers/        # API-Football, Football-Data.org, deterministic simulation
    Infrastructure/   # EF Core SQL Server, Redis and in-memory alternatives
    Services/         # Polling, failover, circuit breaker and observability
    wwwroot/          # Responsive HTML/CSS/JS operations dashboard
    Program.cs        # Dependency injection, OpenAPI, HTTP endpoints
  tests/              # xUnit unit and in-memory integration tests
  scripts/            # Local startup and HTTP smoke test
  docs/               # Architecture, demo guide and standalone preview
  compose.yaml        # API + SQL Server + Redis
  Dockerfile          # Multi-stage .NET image
  .github/workflows/  # CI pipeline
```

## Design decisions and limitations

- Single modular ASP.NET Core application and one ingestion writer, instead of pretending a small demo requires multiple deployed microservices. Interfaces permit separation later. Kafka, Kubernetes and real betting/settlement systems are not implemented in this version.
- Provider matching is deterministic: competition + normalized team names + UTC kickoff date; persistent provider-ID mappings handle subsequent changes. Alias coverage is intentionally limited and date changes or same-day duplicate fixtures can require operator-managed mappings in production. Only Serie A, Premier League and Champions League are supported by the supplied real adapters.
- Upstream providers can differ in freshness, coverage and event semantics. Validation and fallback are batch-level; missing previously live fixtures trigger failover for the same UTC day. This is not a comprehensive reconciliation engine. A day-boundary match may remain stale until an explicit refresh/backfill strategy is added. Only collected matches appear in history; there is no full historical import.
- The last known match timeline is retained when a provider omits events; a partial timeline may replace it if the new provider returns one. Final result corrections are accepted except older timestamped updates; reopening a finished match is blocked. The score can decrease after VAR, so do not treat every decrease as corruption.
- SQL Server holds canonical match snapshots and provider-ID mappings. Timeline events are serialized inside the snapshot JSON, not separate queryable event rows. Provider telemetry counters are in memory. `EnsureCreated` is used for easy demo startup; use migrations for schema evolution. Queries/cache currently load all collected snapshots; add database-side pagination, retention and indexing before long-running deployment.
- Cache is best effort; storage is authoritative, and reads fall back to storage when Redis fails. API readiness distinguishes storage availability and initial data collection; upstream outages are reported separately. This project is not distributed-consensus safe and should run one API replica.
- Docker uses a development SQL login and local network; before any public deployment add authentication/authorization, TLS, least-privilege credentials, secret management, access logs, security review, production observability and rate limits per client. Live endpoints are read-only; demo mutations are deliberately local-only by default. Do not expose them publicly.
- Build/package versions are pinned to known compatible releases; verify and update to supported security patches before production use. External API calls, Docker, C# compilation and tests require local verification.

See `docs/ARCHITECTURE.md` for the detailed implementation design and `docs/INTERVIEW.md` for how to describe it accurately in interviews.
