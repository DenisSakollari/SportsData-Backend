# SportsData — Football Data Backend

[![Backend CI](https://github.com/DenisSakollari/SportsData-Backend/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/DenisSakollari/SportsData-Backend/actions/workflows/ci.yml)

SportsData is a .NET 10 backend for collecting football fixtures from external APIs, normalizing provider-specific data and serving match snapshots through a REST API. The main focus is feed reliability: handling provider failures, differences in coverage and stale data without losing previously collected results.

The project was built to explore backend engineering beyond enterprise workflow automation. The initial implementation and subsequent patches were developed with AI assistance. My work includes local deployment, API configuration, integration debugging, runtime verification and fixing a CI compilation error.

## Features

- Primary and backup adapters for API-Football and Football-Data.org.
- Canonical match identities, status normalization and input validation.
- Automatic provider switching, request timeouts and circuit breaker logic.
- Partial backup coverage with stale snapshot retention.
- SQL Server persistence and Redis caching, with storage fallback on cache failure.
- Background polling and REST endpoints with Swagger/OpenAPI.
- Operations dashboard with provider health, latency, cache metrics and fixture filtering.
- Deterministic simulation mode for testing without API credentials.

## Architecture

```mermaid
flowchart TD
    A[API-Football] --> C[Ingestion worker]
    B[Football-Data.org] --> C
    C --> D[Validation and normalization]
    D --> E[SQL Server]
    E --> F[Redis snapshot cache]
    E --> G[ASP.NET Core REST API]
    F --> G
    G --> H[Operations dashboard]
```

The application uses a modular monolith with one ingestion writer. SQL Server is the persistent source of truth; Redis accelerates snapshot reads. The provider adapters are separated from normalization and storage, so upstream formats can change without changing the public API contract.

| Component | Technology |
| --- | --- |
| Backend | C#, ASP.NET Core 10 |
| Persistence | SQL Server, Entity Framework Core |
| Cache | Redis |
| Dashboard | HTML, CSS, JavaScript |
| Testing | xUnit, Python HTTP smoke test |
| Deployment | Docker, Docker Compose |
| CI | GitHub Actions |

## Getting started

Prerequisites: Git and Docker Desktop (Linux containers; WSL 2 on Windows). SQL Server requires substantial memory; allocate at least 4 GB to Docker if possible.

```powershell
git clone https://github.com/DenisSakollari/SportsData-Backend.git
cd SportsData-Backend
Copy-Item .env.example .env
docker compose up --build -d
```

The default configuration starts in simulation mode, with fictional fixtures and real SQL Server and Redis containers. No external API keys are required. Use a separate local development password in `.env` before first starting the database.

| Interface | URL |
| --- | --- |
| Dashboard | http://localhost:8080 |
| Swagger | http://localhost:8080/swagger |
| Health check | http://localhost:8080/health |
| OpenAPI | http://localhost:8080/openapi/v1.json |

```powershell
docker compose ps
docker compose logs --tail=100 api
docker compose down
```

`docker compose down` stops the services without deleting the database volume. Adding `-v` deletes the volumes and stored match history. The API is bound to localhost; SQL Server and Redis ports are not published by default.

For local debugging without Docker, install the .NET 10 SDK and run `dotnet run --project src/SportsData.Api --urls http://localhost:8080`. This uses in-memory storage and cache by default, so it does not demonstrate persistent storage. `docs/preview.html` is a separate browser-only simulation, not a connected backend.

## Live data configuration

Obtain credentials from [API-Football](https://www.api-football.com/) and [Football-Data.org](https://www.football-data.org/). Update the following values in your private `.env` file while keeping your existing database password:

```dotenv
FEED_MODE=Live
API_FOOTBALL_KEY=your_api_key
FOOTBALL_DATA_KEY=your_backup_token
POLL_SECONDS=1800
STALE_SECONDS=2100
ENRICH_EVENTS=false
```

```powershell
docker compose up -d --force-recreate api
docker compose logs --tail=100 api
```

The default live polling interval is 30 minutes. One primary request per poll is approximately 48 requests per day during continuous operation, excluding restarts and retries. Event enrichment can add a batched details request; enabling it increases usage. Check your provider's current quota and coverage before changing the interval.

The primary adapter fetches fixtures for the current UTC day. The backup requests a bounded date range and may supply fewer competitions or delayed results. Live mode never substitutes fictional scores for real ones. Keep `.env` out of version control and use `.env.example` for shareable configuration.

## Provider failover and data quality

When a provider fails, the ingestion worker attempts the next available provider. The circuit breaker avoids repeated requests to an unhealthy feed. Real backup feeds are allowed to return partial coverage, including an empty successful response. Previously live fixtures that are not covered are retained and marked stale rather than shown as updated. If neither feed is usable, the API serves last-known snapshots where available.

A successful HTTP response does not guarantee fresh upstream data. The API distinguishes the backend observation time from the provider's update timestamp using `isStale`, `freshnessVerified` and `eventsStale` fields. Missing provider timestamps are not invented.

Simulation mode provides a repeatable way to demonstrate goal updates, provider outages, stale data and recovery. Its write endpoints are not registered in live mode.

## REST API

| Method | Endpoint | Purpose |
| --- | --- | --- |
| GET | `/api/matches` | Collected fixtures for the selected mode |
| GET | `/api/matches/live` | Live and half-time match snapshots |
| GET | `/api/matches/{id}` | Match details and freshness |
| GET | `/api/matches/{id}/events` | Timeline and event availability |
| GET | `/api/matches/history?page=1&pageSize=25` | Paginated completed fixtures |
| GET | `/api/leagues` | Available competitions |
| GET | `/api/providers/status` | Provider health and circuit state |
| GET | `/api/system` | Ingestion status and cache counters |
| GET | `/health` | Storage/cache readiness and feed state |
| GET | `/health/live` | Process liveness |

The match response contains a canonical snapshot and its freshness metadata. See Swagger for the complete contract and simulation-only endpoints.

## Testing and verification

With the .NET 10 SDK installed:

```powershell
dotnet test SportsData.slnx
```

With Docker running in simulation mode:

```powershell
python scripts/smoke.py
```

The smoke test changes simulation state; do not run it against a live environment. The CI workflow restores, builds and tests the solution, checks JavaScript syntax and runs the Docker-based HTTP smoke test with SQL Server and Redis.

### Verified locally — 10 December 2026

- Built and started all three services with Docker Compose.
- Retrieved and processed 140 real fixtures in one API-Football ingestion cycle; dashboard reported 140 accepted and 0 rejected.
- Observed healthy SQL Server and Redis containers and successful cached dashboard reads.
- Forced a primary authentication failure (HTTP 403); the backup poll completed in failover mode with zero fixtures. Six previously live fixtures were retained as stale.
- Restored the valid primary key and recreated the API container; primary ingestion returned 140 fixtures again.
- Fixed a missing cache namespace in the test project; GitHub Actions workflow #3 passed (commit `866fa67`).

The backup provider's ability to ingest and reconcile a non-empty real fixture response remains to be verified. The primary recovery check above involved a container restart; automatic recovery without a restart has not been verified against the real providers.

## Development notes

Two issues became apparent during live testing:

**League filtering:** the direct primary API request returned 140 fixtures, but the original dashboard displayed zero. The backend was limited to three leagues. Expanding provider parsing and ingestion coverage, and deriving the league list from stored data, resolved the discrepancy.

**Partial failover:** the original coverage check rejected backup responses that omitted previously live fixtures. The backup provider has narrower coverage, so the logic was updated to accept partial responses and mark uncovered snapshots stale. The change was verified against the real APIs using a deliberately invalid primary key.

## Project structure

```text
src/SportsData.Api/
  Domain/           # Canonical model, identity, validation and freshness
  Providers/        # External API adapters and simulation
  Infrastructure/   # SQL Server, Redis and in-memory implementations
  Services/         # Ingestion, polling, failover and provider monitoring
  wwwroot/          # Operations dashboard
  Program.cs        # DI, configuration and REST endpoints
tests/              # xUnit tests
scripts/            # Startup and HTTP smoke test
docs/               # Architecture notes and standalone preview
compose.yaml        # Local multi-container environment
Dockerfile          # Multi-stage .NET image
.github/workflows/  # Continuous integration
```

## Limitations and next steps

- This is a portfolio implementation, not a production sportsbook or a guaranteed real-time feed. Update frequency and event completeness depend on subscription and polling cadence.
- Canonical IDs use normalized teams, competition and UTC kickoff date with persistent provider-ID mappings. Alias coverage, fixture rescheduling and cross-provider reconciliation need further work.
- History contains collected matches, not a complete historical import. Events are stored inside snapshot JSON, and snapshot reads need database-side pagination and retention before long-running deployments.
- Database initialization uses `EnsureCreated`; production schema changes should use migrations. Provider telemetry is in memory and the deployment assumes a single ingestion writer.
- Public deployment would require authentication, TLS, least-privilege database credentials, secret management, client rate limits and additional load and security testing.
- Next planned work: Kafka event streaming, SignalR notifications, match search and date navigation, richer match details and observability. These are not part of the current release.

External data and branding are subject to the providers' terms. No provider credentials or live data dumps are included in the repository.
