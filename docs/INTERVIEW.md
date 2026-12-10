# Portfolio and interview guide

## Project summary (use after locally verifying the implementation)

**SportsData — Football Feed Resilience Backend** | Personal portfolio project

- Developed a C# / ASP.NET Core REST backend to ingest football fixture data from two external provider adapters, map heterogeneous payloads into a canonical domain model and persist collected results.
- Implemented automatic provider failover, configurable timeout and circuit-breaker behavior, stale-data handling and deterministic simulation for failure demonstrations.
- Added SQL Server persistence through Entity Framework Core, Redis-backed snapshot caching, Swagger documentation, Docker Compose deployment, xUnit tests and CI configuration.

Do not describe real-provider connectivity, Docker tests or CI as passed until you have actually run and verified them. Do not claim production throughput, uptime or measured latency without evidence. If you only tested the in-memory demo, say so.

## Questions you should be able to answer

**Why two adapters?** Their schemas and identifiers differ. Adapters isolate provider-specific parsing from the shared business model and make synthetic test cases possible.

**How do you avoid duplicates?** Persist a provider-to-canonical ID mapping; initially derive an ID from normalized competition, ordered teams and kickoff date. Explain why this is not enough for all real-world scheduling edge cases.

**What happens when the primary fails?** A bounded request times out or returns an error; record the failure, respect retry-after, try the backup, and keep last known snapshots if neither is usable. Repeated failures open the circuit. Distinguish provider availability from upstream data freshness.

**Why Redis and SQL Server?** Redis is a fast snapshot read layer, SQL Server is durable history and identity storage. The database remains the source of truth; reads fall back when Redis is unavailable.

**Why not a microservice per component?** The first version is a small modular application with a single ingestion writer, fewer deployment dependencies, and well-defined interfaces. Split when independent scaling or deployment is needed; use Kafka and an outbox to make the ingestion-to-query boundary reliable.

**How do you test reliability?** Synthetic provider JSON parser tests, validation tests, circuit tests, deterministic simulation of both feeds failing, stale-cache behavior, and an HTTP smoke test against the container stack. Discuss limits of tests and the need to verify with licensed providers.

**What would you add for a sportsbook?** A distinct market service with audited state transitions and pricing inputs, stale-feed suspension rules, idempotent settlement processing, permissioned controls, stronger provider reconciliation and operational monitoring. This portfolio does not implement those financial operations.
