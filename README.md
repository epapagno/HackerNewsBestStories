# Hacker News Best Stories API

Small ASP.NET Core API that returns the best `n` Hacker News stories ordered by score.

## Requirements

- .NET 8 SDK

## Run

From the repository root:

```bash
dotnet restore
dotnet run --project src/HackerNewsBestStories.Api
```

The exact port can vary depending on the local ASP.NET Core configuration. Use the URL printed in the console when the application starts.

You can call the API directly:

```bash
curl "http://localhost:5000/api/stories/best?qtyStories=10"
```

## Swagger

Swagger UI is available when running the application in the Development environment.

After starting the API, open:

```text
http://localhost:<port>/swagger
```

From Swagger UI, expand `GET /api/stories/best`, click **Try it out**, provide a value for `qtyStories` (for example `10`), and execute the request.

Swagger is included to make the API contract easy to inspect and to provide a simple way to test the endpoint without needing an external HTTP client.

## Test

```bash
dotnet test
```

## Endpoint

`GET /api/stories/best?qtyStories={count}`

Example response:

```json
[
  {
    "title": "Example story",
    "uri": "https://example.com/story",
    "postedBy": "user",
    "time": "2026-08-16T10:00:00+00:00",
    "score": 123,
    "commentCount": 42
  }
]
```

`qtyStories` must be between 1 and 500. If Hacker News exposes fewer than `qtyStories` best stories at that moment, the API returns the stories that are available.

## Approach

The Hacker News `beststories` endpoint returns story IDs. I do not assume those IDs are strictly ordered by score, because the API documentation does not make that guarantee. The application therefore:

1. Retrieves the current best-story IDs.
2. Retrieves the details for those stories with bounded parallelism.
3. Sorts the valid stories by `score` descending.
4. Caches that ranked list in memory.
5. Returns the first `n` entries from the cached list.

The same ranked cache is shared for every value of `n`, so a request for `qtyStories=10` followed by `qtyStories=20` does not trigger another Hacker News refresh while the cache is valid.

## Protecting the Hacker News API

The cache uses **stale-while-revalidate**: callers can continue reading the last
successful ranked snapshot while a single refresh runs in the background. The
response format and score ordering remain unchanged.

| Snapshot state | Request behavior |
| --- | --- |
| Fresh (under 60 seconds by default) | Return immediately without contacting Hacker News. |
| Stale but usable (60 to under 360 seconds) | Return immediately and start or join one background refresh. |
| Missing or too old (360 seconds or older) | Wait for the shared refresh; return HTTP 503 if it fails or is in cooldown. |
| Refresh failed | Keep the last successful snapshot and wait 15 seconds before allowing another attempt. Serve it only while it remains usable. |

The stale allowance is **additional** to the fresh duration. Freshness starts
when a refresh completes successfully, not when a caller reads the data. A failed
refresh never extends that timestamp. Refreshes are triggered by demand; there
is no periodic poller making requests when there is no traffic.

The refresh belongs to the application lifetime. A caller disconnecting cancels
only its own wait; it cannot abort the work shared by other callers. Application
shutdown cancels upstream work. Background failures are observed and logged.

Configuration is in `appsettings.json` (or standard ASP.NET Core environment overrides):

| Setting | Default | Purpose |
| --- | --- | --- |
| `HackerNews:CacheSeconds` | 60 | Fresh snapshot lifetime. Must be positive. |
| `HackerNews:MaxStaleSeconds` | 300 | Additional stale allowance. Set to 0 to require fresh data. |
| `HackerNews:RefreshRetrySeconds` | 15 | Minimum pause after a failed refresh. Must be positive. |
| `HackerNews:MaxConcurrency` | 20 | Maximum simultaneous detail requests within one refresh. |
| `HackerNews:TimeoutSeconds` | 10 | Timeout of each upstream HTTP request. |

For a refresh with `m` story IDs, the application makes one IDs request plus at
most `m` detail requests, regardless of how many callers share that refresh.
It does not automatically retry failed HTTP requests. Detail failures are skipped
as before; if all details fail for a nonempty IDs list, the refresh fails and
preserves the previous snapshot. A partially successful refresh can publish a
smaller result set.

The single-refresh guarantee, concurrency bound and cooldown apply **per process**.
Multiple replicas each maintain their own cache and request budget; a distributed
cache with coordinated refresh ownership would be needed to share these limits.
Bounded concurrency is not a strict upstream requests-per-second limit.

### Verifying behavior under concurrency and failure

Run `dotnet test`. The suite includes 500 concurrent cold-cache callers sharing
one refresh, 500 stale-cache callers completing while a simulated upstream is
blocked, and 500 callers during an outage without repeated refresh attempts.
Other checks cover hard expiry, recovery after cooldown, cancellation isolation,
application shutdown and the configured detail concurrency bound.

Tests use a controlled upstream and a manually advanced clock, so no load is sent
to the public Hacker News API. These verify concurrency contracts; they are not
production throughput or latency benchmarks.

## Assumptions

- `uri` maps directly to Hacker News' optional `url` field, so it can be `null` for stories such as Ask HN posts that do not have an external URL.
- `commentCount` maps to the Hacker News `descendants` field.
- Deleted, dead, null, or malformed story records are skipped.
- When two stories have the same score, newer stories are returned first to keep ordering deterministic.
- A maximum caller value of 500 is used as a defensive API limit. If fewer best-story IDs are available, the API returns the available set.

## What I would improve with more time

- Add integration tests around the HTTP endpoint and error responses.
- Add an explicit upstream requests-per-second budget if a provider quota requires it; the existing concurrency limit and failed-refresh cooldown serve different purposes.
- Use a distributed cache such as Redis if the API needed to run on multiple instances, so every instance does not refresh Hacker News independently.
- Coordinate those refreshes across instances with a message bus (MassTransit over RabbitMQ) if the system grew event-driven: a single worker would own the refresh and publish a `BestStoriesRefreshed` event that each instance consumes to update its local cache, extending the per-process single-refresh guarantee to the whole cluster instead of every replica polling Hacker News on its own. This stays off the synchronous read path, which remains a direct in-process call so request latency is not coupled to a broker.
- Expose cache age and refresh metrics so freshness and upstream protection can be monitored in production.
- Measure throughput and latency with an HTTP load test against a simulated upstream before tuning cache duration or concurrency.
- Add container/deployment configuration if the target environment required it.


## Distributed architecture

The diagrams below describe the distributed implementation. The in-process cache remains a fallback when Redis is unavailable.

### Component overview

```mermaid
flowchart LR
    C[HTTP consumer] --> A[ASP.NET Core API replicas]
    A --> D[[Data source selection]]
    D -->|Shared cache| R[(Redis)]
    D -->|External refresh| H[Hacker News API]
    D -->|Persistent fallback| P[(PostgreSQL)]
    A -->|Publish refreshed snapshot| B[Service Bus emulator]
    B -->|Deliver message| W[Persistence Worker]
    W -->|Transactional write| P
    B -->|Internal dependency| S[(SQL Server)]
```

The **Data source selection** subprocess in the component overview is detailed in the [decision flow below](#data-source-selection).

### Data source selection

```mermaid
flowchart TD
    A[Incoming request] --> B{Redis reachable?}
    B -->|Yes| C{Redis contains ranking?}
    C -->|Yes| D{Age under 6 hours?}
    D -->|Yes| E[Return Cache - fresh]
    D -->|No| F[Return Cache - stale]
    F -.-> G[Schedule coordinated refresh]
    C -->|No| H{PostgreSQL contains ranking?}
    H -->|Yes| I[Return Local - fresh or stale]
    I -.-> J[Restore Redis and refresh if stale]
    H -->|No| K[Wait for distributed refresh]
    K --> L{Refresh outcome?}
    L -->|Own successful fetch| M[Return External]
    L -->|Another replica publishes| N[Return Cache]
    L -->|No snapshot available| O[HTTP 503]
    B -->|No| P{PostgreSQL contains ranking?}
    P -->|Yes| Q[Return Local - fresh or stale]
    P -->|No| R[Use in-process fallback]
    R --> S{Usable local cache or successful fetch?}
    S -->|Cached ranking| T[Return Cache]
    S -->|Successful upstream fetch| M
    S -->|Neither| O
```

| Response origin | Selection condition | Background behavior |
| --- | --- | --- |
| Cache (Redis) | Shared snapshot exists, regardless of age | Refresh on demand if at least six hours old, subject to lease and cooldown |
| Local (PostgreSQL) | Redis misses or is unavailable and PostgreSQL has a snapshot | Restore Redis when reachable; refresh if stale |
| External (Hacker News) | No usable snapshot and the request's refresh successfully fetches the ranking | Attempt to update Redis and publish for persistence when using the distributed path |
| Cache (in-process fallback) | Redis unavailable, PostgreSQL has no snapshot, and the process has a usable local snapshot | Legacy per-process refresh policy |
| HTTP 503 | No usable snapshot and refresh fails or no shared snapshot becomes available | Retry subject to the applicable cooldown |

A stale response keeps its original fetched timestamp. Background refresh does not change the origin of the response already returned. A fresh PostgreSQL snapshot can hydrate Redis without contacting Hacker News. When Redis is unreachable, the current implementation returns a PostgreSQL snapshot without scheduling a refresh.

### Request and cache refresh

```mermaid
flowchart TD
    A[GET best stories] --> B{Redis available?}
    B -->|No| C{PostgreSQL snapshot?}
    C -->|Yes| D[Return persisted ranking]
    C -->|No| E[In-process fallback]
    B -->|Yes| F{Redis snapshot?}
    F -->|Yes| G{Fresh under 6 hours?}
    G -->|Yes| H[Return requested stories]
    G -->|No| I[Return stale ranking and schedule refresh]
    F -->|No| J{PostgreSQL snapshot?}
    J -->|Yes| K[Return persisted ranking and schedule cache recovery]
    J -->|No| L[Wait for shared refresh]
    I -.-> M{Cooldown active?}
    K -.-> M
    L --> M
    M -->|Yes| N[Skip upstream refresh]
    M -->|No| O{Acquire Redis lease?}
    O -->|No| Q[Another replica owns refresh]
    O -->|Yes| T[Recheck shared data and restore from PostgreSQL if needed]
    T --> U{Fresh snapshot available?}
    U -->|Yes| V[Reuse snapshot]
    U -->|No| X[Fetch Hacker News ranking]
    X --> Y{Refresh successful?}
    Y -->|Yes| Z[Replace Redis snapshot and attempt publication]
    Y -->|No| AA[Preserve previous data and set retry cooldown]
```

The distributed refresh cooldown is three hours when data exists and 15 seconds otherwise. Cold callers may receive HTTP 503 if no snapshot becomes available. Freshness is logical: Redis does not delete the ranking after six hours.

### Asynchronous persistence

```mermaid
sequenceDiagram
    participant A as API
    participant R as Redis
    participant B as Service Bus
    participant W as Worker
    participant P as PostgreSQL
    A->>R: Publish snapshot under owned lease
    R-->>A: Accepted
    A->>B: Send complete ranking
    B-->>W: Deliver snapshot
    W->>P: Begin transaction and acquire advisory lock
    W->>P: Compare fetched_at
    alt Newer snapshot
        W->>P: Upsert stories and metadata
        W->>P: Delete stories outside ranking
    else Older or duplicate snapshot
        Note over W,P: Keep existing ranking
    end
    W->>P: Commit transaction
    W->>B: Complete message
```

If broker publication fails, the API logs the error and can still serve the Redis snapshot. Automatic replay of failed publications is not implemented.

### Kubernetes topology

```mermaid
flowchart TD
    C[Consumer] --> I[Ingress controller]
    subgraph NS[Namespace epapagno-hackernews]
        I --> AS[API ClusterIP Service]
        AS --> A1[API Pod 1]
        AS --> A2[API Pod 2]
        A1 & A2 --> RS[Redis Service]
        RS --> R[Redis Pod]
        A1 & A2 --> BS[Service Bus Service]
        BS --> B[Emulator Pod]
        B --> SS[SQL Server Service]
        SS --> S[SQL Server Pod]
        A1 & A2 --> PS[PostgreSQL headless Service]
        W[Worker Pod] --> BS
        W --> PS
        PS --> P[PostgreSQL StatefulSet Pod]
        P --> PVC[PersistentVolumeClaim]
        CFG[Application ConfigMap and Secret] -.-> A1 & A2 & W
    end
    PVC --> PV[(PersistentVolume)]
```

The ingress controller and storage provisioner are cluster infrastructure; they are not installed by these application manifests.

## Distributed deployment (local development)

The API serves the ranking from Cache, Local persistence or External provider.
Successful refreshes publish the full ranking to Service Bus; the worker commits
the relational stories and ranking_metadata tables before acknowledging messages.

### Docker Compose

Copy .env.example to .env, supply PostgreSQL credentials and a strong SQL Server
password, and accept the emulator and SQL Server license terms before setting
ACCEPT_EULA=Y. Run:

```powershell
docker compose config --quiet
docker compose up --build -d
docker compose ps
curl.exe -i "http://localhost:8081/api/stories/best?qtyStories=10"
```

### Kubernetes (Docker Desktop kind)

Use a dedicated namespace, epapagno-hackernews. Create the namespace first:

```powershell
kubectl apply -f k8s/namespace.yaml
```

Create the following Secrets in that namespace using your own credentials.
Do not commit real secrets.

| Secret | Required keys |
| --- | --- |
| epapagno-postgres-secret | POSTGRES_USER, POSTGRES_PASSWORD, POSTGRES_DB |
| epapagno-application-secret | ConnectionStrings__Postgres |
| epapagno-emulator-secret | ACCEPT_EULA, MSSQL_SA_PASSWORD |

The PostgreSQL connection string must use Host=epapagno-postgres and match
the PostgreSQL Secret. ACCEPT_EULA must be Y only after accepting the terms.

Build and import both local images:

```powershell
docker build -t epapagno-hackernews-api:2.0 -f dockerfile .
docker build -t epapagno-persistence-worker:2.0 -f worker.dockerfile .
docker save -o hackernews-2.0.tar epapagno-hackernews-api:2.0 epapagno-persistence-worker:2.0
docker cp hackernews-2.0.tar desktop-control-plane:/root/hackernews-2.0.tar
docker exec desktop-control-plane ctr -n k8s.io images import /root/hackernews-2.0.tar
kubectl apply -n epapagno-hackernews -f k8s/
kubectl get pods,svc,pvc -n epapagno-hackernews
```

### Validation checklist

- Build and run unit tests before deploying.
- First request on empty stores: External; subsequent requests: Cache.
- Verify worker logs and relational rows in PostgreSQL.
- Delete only the Redis snapshot in a test environment and verify Local recovery.
- Verify old or duplicate messages cannot replace a newer ranking.
- Verify stale responses preserve the original retrieval timestamp.
- Verify the API returns 503 when no usable data exists and the provider fails.
- Verify the three X-Data-* headers in Swagger.

The emulator is for local development only. DLQ replay and recovery of failed
broker publications are deferred. Do not assume emulator messages survive restarts.
