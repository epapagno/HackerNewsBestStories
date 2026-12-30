## Distributed architecture

The API shares a ranked snapshot across replicas. The in-process cache remains a fallback when Redis is unavailable.

### Component overview

```mermaid
flowchart LR
    C[HTTP consumer] --> A[ASP.NET Core API replicas]
    A --> D[[Data source selection]]
    D -->|Shared cache| R[(Redis)]
    D -->|External refresh| H[Hacker News API]
    D -->|Persistent fallback via EF Core| P[(PostgreSQL)]
    A -->|Publish refreshed snapshot| B[Service Bus emulator]
    B -->|Deliver message| W[Persistence Worker]
    W -->|Transactional write via EF Core| P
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
    W->>P: Begin Serializable transaction via EF Core
    W->>P: Compare fetched_at
    alt Newer snapshot
        W->>P: Add or update tracked stories and metadata
        W->>P: Remove stories outside ranking and SaveChangesAsync
    else Older or duplicate snapshot
        Note over W,P: Keep existing ranking
    end
    W->>P: Commit transaction
    W->>B: Complete message after successful commit
```

If persistence or commit fails, the Worker does not complete the message; normal Service Bus redelivery applies. If broker publication fails, the API logs the error and can still serve the Redis snapshot. Automatic replay of failed publications is not implemented.

### Kubernetes topology

```mermaid
flowchart TD
    C[Consumer - epapagno-hackernews.local] --> LB[Traefik LoadBalancer]
    subgraph INFRA[Namespace epapagno-infrastructure]
        LB --> I[Traefik Ingress controller]
    end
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

## Technical decisions

| Component | Rationale |
| --- | --- |
| Redis | Shared ranking and token-owned refresh lease across API replicas |
| PostgreSQL | Durable latest ranking, with transactional replacement and timestamp-based idempotency |
| EF Core 8 | Shared relational data access using one repository, LINQ and migrations |
| Service Bus emulator | Decouple persistence from HTTP reads without an Azure subscription |
| Worker | Independent consumer; acknowledges messages only after database commit |
| Demand-driven refresh | Avoid upstream traffic when no requests arrive |

### Configuration

Defaults from the API options and appsettings.json:

| Setting (HackerNews section) | Default |
| --- | --- |
| CacheSeconds | 21600 (6 hours) |
| RefreshRetryWithDataSeconds | 10800 (3 hours) |
| RefreshRetrySeconds | 15 |
| RefreshLeaseSeconds | 600 |
| MaxConcurrency | 20 |
| MaxRequestedStories | 500 |
| TimeoutSeconds | 10 |
| MaxStaleSeconds | 300 (additional stale allowance for legacy in-process fallback only) |

ASP.NET Core environment variables can override these settings using double underscores. Distributed snapshots remain available after logical expiry. Bounded concurrency is not a requests-per-second quota.

## Data access and EF Core migrations

### Project structure

| Project | Responsibility |
| --- | --- |
| API | HTTP endpoints, ranking retrieval, distributed cache and message publication. |
| Worker | Background message consumption and ranking persistence. |
| Data | Shared EF Core entities, DbContext, repository and migrations. |
| Tests | Unit and HTTP authentication tests. |

API and Worker depend on Data through the shared repository. Reads use RepeatableRead transactions; writes use Serializable transactions and ignore older or duplicate snapshots. Each operation uses its own DbContext.

### PostgreSQL connection string

Both the API and Worker configure Entity Framework Core using `GetConnectionString("Postgres")`. The configuration key is `ConnectionStrings:Postgres` in .NET configuration, or `ConnectionStrings__Postgres` as an environment variable.

| Execution environment | PostgreSQL host | Port |
| --- | --- | --- |
| Docker Compose | postgres | 5432 |
| Kubernetes | epapagno-postgres | 5432 |
| Local .NET process | localhost | 5432, if PostgreSQL is exposed on that port |

Docker Compose constructs the connection string for both services from the variables in .env:

```yaml
ConnectionStrings__Postgres: Host=postgres;Database=${POSTGRES_DB};Username=${POSTGRES_USER};Password=${POSTGRES_PASSWORD}
```

For Kubernetes, set the following value in the epapagno-application-secret, replacing the placeholders with the credentials used by epapagno-postgres-secret:

```text
Host=epapagno-postgres;Port=5432;Database=<database_name>;Username=<database_username>;Password=<database_password>
```

For local .NET execution against a PostgreSQL instance reachable from the host, set the environment variable in the current PowerShell session:

```powershell
$env:ConnectionStrings__Postgres = 'Host=localhost;Port=5432;Database=<database_name>;Username=<database_username>;Password=<database_password>'
```

The current Compose file does not publish PostgreSQL's port to the host. A local .NET process therefore requires a separately reachable PostgreSQL instance or an explicit local port mapping. Do not use the Docker service hostname from a host-side process. Keep real credentials out of tracked configuration files and use the same credentials for the API, Worker and database. For existing PostgreSQL volumes, changing .env alone does not recreate users or reset passwords.

### Initial migration and upgrade procedure

The Worker runs Database.MigrateAsync() before it starts consuming Service Bus messages. The API does not run migrations.

- On a fresh database, the initial migration creates stories and ranking_metadata.
- On an existing database, it adopts the previous tables without dropping data, provided their schema matches the previous release. Back up the database and verify the schema before upgrading.
- EF Core records the applied migration in __EFMigrationsHistory. The initial migration contains compatibility DDL (CREATE TABLE IF NOT EXISTS); runtime ranking reads and writes no longer contain handwritten SQL.
- Automatic rollback of this initial adoption migration is intentionally unsupported. Restore a verified backup if a rollback is required.
- Keep exactly one migration-running Worker and avoid overlapping Worker deployments (EF Core 8). PostgreSQL must be reachable and the configured database user must have schema creation/alteration permissions. A failed migration prevents the consumer from starting.

Do not remove the PostgreSQL volume or PVC merely to apply a migration. The existing connection string key remains ConnectionStrings__Postgres. No EF CLI installation is required to run the included migration.

## Known limitations

- Service Bus emulator is for local development; messages may not survive restarts. SQL Server adds memory overhead.
- Failed broker publications are logged but not automatically replayed; PostgreSQL may lag Redis. DLQ replay is deferred.
- When Redis is unreachable, a PostgreSQL hit is returned without scheduling a refresh; otherwise the legacy in-process cache is used.
- Empty upstream rankings can replace existing data; this edge case needs review.
- The persistence timestamp is stored in PostgreSQL but not exposed in HTTP headers.
- Unit tests do not replace integration tests for PostgreSQL concurrency, duplicate/older messages, existing-schema adoption and distributed failure scenarios.
- Compose uses startup ordering rather than full dependency readiness checks for PostgreSQL and Service Bus. CI/CD test gating and stronger startup coordination are follow-up work.
