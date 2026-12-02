# Hacker News Best Stories API

ASP.NET Core .NET 8 API returning the top requested Hacker News stories, with distributed caching, asynchronous persistence with Entity Framework Core 8 and PostgreSQL, and local Docker Compose / Kubernetes deployment.

## API contract

`GET /api/stories/best?qtyStories=10`

- Request between 1 and 500 stories; fewer may be returned if the provider supplies fewer.
- Ranking: score descending, publication time descending, ID ascending.
- HTTP 400 for invalid quantity; HTTP 503 when no usable snapshot can be obtained through the normal refresh path.
- Response body remains a JSON array.

```json
[
  {
    "id": 123,
    "title": "Example story",
    "uri": "https://example.com/story",
    "postedBy": "user",
    "time": "2026-08-16T10:00:00+00:00",
    "score": 123,
    "commentCount": 42
  }
]
```

| Response header | Meaning |
| --- | --- |
| X-Data-Origin | Cache, Local (PostgreSQL), or External (Hacker News) |
| X-Data-Fetched-At | Original retrieval timestamp in UTC |
| X-Data-Is-Stale | Whether the freshness interval has elapsed |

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

```text
src/
  HackerNewsBestStories.Api/
  HackerNewsBestStories.Worker/
  HackerNewsBestStories.Data/
    Entities/
      StoryEntity.cs
      RankingMetadataEntity.cs
    Configurations/
      StoryConfiguration.cs
      RankingMetadataConfiguration.cs
    Repositories/
      IRankingRepository.cs
      RankingRepository.cs
      RankingSnapshot.cs
    Migrations/
      20261202010000_InitialRanking.cs
      HackerNewsDbContextModelSnapshot.cs
    HackerNewsDbContext.cs
tests/
  HackerNewsBestStories.Tests/
```

The API and Worker reference Data, which has no dependency on either executable project. Both use the same `IRankingRepository` with `ReadAsync` and `SaveAsync`. The API retains its snapshot adapter to map database entities to API models and preserve cache contracts. The Worker maps the Service Bus message into a typed `RankingSnapshot`.

```mermaid
flowchart TD
    A[API snapshot adapter] -->|ReadAsync| R[IRankingRepository]
    W[Worker] -->|SaveAsync| R
    subgraph DATA[HackerNewsBestStories.Data]
        R --> RR[RankingRepository]
        RR --> F[IDbContextFactory]
        F --> C[HackerNewsDbContext]
    end
    C --> P[(PostgreSQL)]
```

The provider is Npgsql.EntityFrameworkCore.PostgreSQL 8.0.11. Each repository operation creates and disposes its own DbContext through IDbContextFactory; no DbContext is shared between concurrent operations. Read queries use AsNoTracking, LINQ ordering and RepeatableRead to keep metadata and stories consistent. Writes use Serializable transactions, tracked entities and SaveChangesAsync. Equal or older timestamps are ignored; conflicting transactions fail without acknowledging the message. Redis and Service Bus continue to use their respective SDKs.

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

## Getting started (local development)

The API serves the ranking from Cache, Local persistence or External provider.
Successful refreshes publish the full ranking to Service Bus; the worker commits
the relational stories and ranking_metadata tables before acknowledging messages.

### Docker Compose

Run commands from the repository root in PowerShell. Copy .env.example to .env only if it does not already exist. Set PostgreSQL credentials and a strong, dedicated MSSQL_SA_PASSWORD. Review the [emulator license](https://github.com/Azure/azure-service-bus-emulator-installer/blob/main/EMULATOR_EULA.txt) and SQL Server terms before setting ACCEPT_EULA=Y. Never commit .env or share logs containing passwords.

#### 1. Validate and build

```powershell
Test-Path .env
docker compose config --quiet
dotnet test
docker compose build
```

Expected: .env exists, Compose configuration is valid, 26 tests pass and both application images build. Run these steps separately and stop if any fails; no automatic CI/CD test gate is currently assumed for this local workflow.

#### 2. Start the infrastructure

For an upgrade, back up PostgreSQL and stop the existing Worker before starting the updated version. Skip the stop command on a fresh deployment.

```powershell
docker compose stop worker
docker compose up -d --no-build
docker compose ps -a
```

The -d flag runs services in the background. --no-build reuses the images built above. The first run may download large infrastructure images. Six services should eventually be running: API, Worker, PostgreSQL, Redis, SQL Server and Service Bus. Container status Up does not by itself prove application readiness.

```powershell
docker compose logs --tail=80 servicebus
docker compose logs --tail=80 worker
docker compose logs --since=2m worker
docker compose exec redis redis-cli ping
curl.exe -i http://localhost:8081/health/ready
```

Expected: Service Bus reports "Emulator Service is Successfully Up!" and creates story-snapshots; Redis returns PONG. The API health endpoint returns HTTP 200 (it is not a dependency readiness check). Initial Worker ConnectionRefused or MessagingEntityNotFound errors can occur while Service Bus initializes; check that errors stop once the queue exists. The SDK retries connections. Follow logs with docker compose logs -f; Ctrl+C stops log following, not the detached services.

#### 3. Verify EF Core migrations

The following commands run psql inside the PostgreSQL container using the configured database credentials. The backslash in the psql meta-command must survive the shell. List the tables:

```powershell
docker compose exec postgres sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \\dt'
docker compose exec postgres sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT * FROM \\\"__EFMigrationsHistory\\\";\"'
```

Expected tables: stories, ranking_metadata and __EFMigrationsHistory. Expected migration ID: 20261202010000_InitialRanking. This migration and its history entry were confirmed during the local Compose deployment. Empty ranking tables are normal before the first successful refresh.

#### 4. Verify the complete data flow

```powershell
curl.exe -i "http://localhost:8081/api/stories/best?qtyStories=10"
docker compose logs --since=2m worker
docker compose exec postgres sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT * FROM ranking_metadata;\"'
docker compose exec postgres sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT count(*) FROM stories;\"'
curl.exe -i "http://localhost:8081/api/stories/best?qtyStories=10"
```

Expected on a cold start with both stores empty and a successful upstream refresh: HTTP 200, X-Data-Origin: External, then Cache on a subsequent request. Wait for asynchronous persistence before querying PostgreSQL. Metadata should contain the original fetched timestamp and the story count should match the full persisted ranking (up to 500), not just the requested ten. HTTP 200 alone does not establish that the message was persisted.

To verify EF Core reads, only after confirming a fresh, nonempty persisted ranking, remove the specific Redis snapshot key in this disposable local test environment. This deliberately invalidates that cached ranking; do not use FLUSHALL or delete the PostgreSQL volume.

```powershell
docker compose exec redis redis-cli DEL 'hackernews:{best}:snapshot'
curl.exe -i "http://localhost:8081/api/stories/best?qtyStories=10"
curl.exe -i "http://localhost:8081/api/stories/best?qtyStories=10"
```

Expected: Local on recovery, then Cache after Redis hydration, with the original fetched timestamp. A failed upstream request prevents cold-start end-to-end validation; do not report the persistence path as passed without checking actual rows.

#### Troubleshooting Service Bus Emulator

| Symptom | Action |
| --- | --- |
| EULA not accepted | Review license terms and set ACCEPT_EULA=Y if accepted. |
| SQL Server login failure | Ensure MSSQL_SA_PASSWORD is strong and identical for both SQL Server and the emulator. |
| TTL exceeds one hour | Config.json uses DefaultMessageTimeToLive=PT1H. |
| Duplicate detection window exceeds five minutes | Config.json uses DuplicateDetectionHistoryTimeWindow=PT5M, even with RequiresDuplicateDetection=false. |
| Worker cannot connect during startup | Inspect recent logs after the emulator has created the queue. |
| Emulator terminates with exit 139 | Inspect the preceding exception; the exit code alone is not a diagnosis. |

The local queue config is infra/servicebus/Config.json; Kubernetes uses the matching ConfigMap in k8s/servicebus.yaml. The lock duration is one minute and maximum delivery count is ten. The emulator may log its SQL password in plaintext; redact logs and rotate exposed credentials. It can recreate its internal SQL databases on startup; do not assume queued messages survive a restart.

After correcting only the queue configuration, recreate only Service Bus:

```powershell
docker compose up -d --force-recreate --no-deps --no-build servicebus
```

If changing SQL Server credentials in this disposable environment, recreation of SQL Server and Service Bus loses their internal state (SQL Server has no configured persistent volume). It does not remove PostgreSQL's named volume. Do not remove volumes to fix unrelated broker errors.

To stop the local environment without deleting containers or PostgreSQL data:

```powershell
docker compose stop
```

### Kubernetes (Docker Desktop kind)

Prerequisites: Docker Desktop with a running kind-based Kubernetes cluster, kubectl, Helm and the .NET 8 SDK. Run the commands from the repository root in PowerShell. This walkthrough was validated on the single-node desktop-control-plane cluster.

#### 1. Prepare the cluster and images

```powershell
kubectl get nodes
docker compose down
docker build -t epapagno-hackernews-api:2.0 -f dockerfile .
docker build -t epapagno-persistence-worker:2.0 -f worker.dockerfile .
docker save -o hackernews-2.0.tar epapagno-hackernews-api:2.0 epapagno-persistence-worker:2.0
docker cp hackernews-2.0.tar desktop-control-plane:/root/hackernews-2.0.tar
docker exec desktop-control-plane ctr -n k8s.io images import /root/hackernews-2.0.tar
docker exec desktop-control-plane ctr -n k8s.io images ls | Select-String "epapagno"
```

Stopping Compose is recommended when running both environments on a resource-constrained machine. Do not add -v: preserve its PostgreSQL volume. Compose and Kubernetes have independent databases. The k8s.io namespace above belongs to containerd, not to the Kubernetes API. The manifests use local application images with imagePullPolicy: Never. Import these images into every eligible node if using a multi-node cluster.

#### 2. Create the namespace and Secrets

```powershell
kubectl apply -f k8s/namespace.yaml
kubectl create secret generic epapagno-postgres-secret --from-literal=POSTGRES_USER='<username>' --from-literal=POSTGRES_PASSWORD='<password>' --from-literal=POSTGRES_DB='<database>' -n epapagno-hackernews
kubectl create secret generic epapagno-application-secret --from-literal='ConnectionStrings__Postgres=Host=epapagno-postgres;Port=5432;Database=<database>;Username=<username>;Password=<password>' -n epapagno-hackernews
kubectl create secret generic epapagno-emulator-secret --from-literal=ACCEPT_EULA=Y --from-literal=MSSQL_SA_PASSWORD='<strong-dedicated-password>' -n epapagno-hackernews
```

Replace all placeholders with your own credentials. Kubernetes credentials may differ from Compose credentials, but the application connection string must match the PostgreSQL Secret. Use ACCEPT_EULA=Y only after accepting the applicable license terms. Do not commit credentials or paste secrets into shared logs. On existing installations, reuse the existing Secrets or deliberately manage credential rotation; the create commands are for a fresh namespace.

#### 3. Deploy the application

For an upgrade, back up PostgreSQL and stop the old Worker before applying migrations. Skip these two commands on a fresh deployment:

```powershell
kubectl scale deployment/epapagno-persistence-worker --replicas=0 -n epapagno-hackernews
kubectl wait --for=delete pod -l app=epapagno-persistence-worker -n epapagno-hackernews --timeout=120s
```

The manifests restore one Worker replica. The current Worker Deployment uses the default rolling-update strategy; do not allow overlapping migration-running Workers during upgrades (EF Core 8). Use a new image tag and update the manifests for subsequent releases, or recreate existing Pods when reusing local image tags.

```powershell
kubectl apply -f k8s/ -n epapagno-hackernews
kubectl get pods,svc,pvc -n epapagno-hackernews
kubectl get pods -n epapagno-hackernews -o wide
```

Expect seven Pods: two API replicas and one each for the Worker, PostgreSQL, Redis, SQL Server and Service Bus. The first deployment may take several minutes while Kubernetes pulls infrastructure images. Investigate prolonged startup with:

```powershell
kubectl get events -n epapagno-hackernews --sort-by=.lastTimestamp
kubectl logs deployment/epapagno-servicebus -n epapagno-hackernews --tail=80
kubectl logs deployment/epapagno-persistence-worker -n epapagno-hackernews --since=2m
```

Service Bus should report successful startup and creation of story-snapshots. Temporary Worker connection errors and startup restarts were observed while dependencies were initializing; the Worker recovered once dependencies were available. Check recent logs and readiness instead of assuming Running alone proves functionality. The emulator configuration uses TTL PT1H and duplicate detection history PT5M, as in Compose.

#### 4. Verify EF Core migrations

```powershell
kubectl exec epapagno-postgres-0 -n epapagno-hackernews -- sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \\dt'
kubectl exec epapagno-postgres-0 -n epapagno-hackernews -- sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT * FROM \\\"__EFMigrationsHistory\\\";\"'
```

Expect stories, ranking_metadata and __EFMigrationsHistory, with migration ID 20261202010000_InitialRanking. The Worker applies the migration automatically. The PostgreSQL PVC is independent of the Compose volume.

#### 5. Install the Traefik Ingress Controller

The application Ingress requires a controller and does not install one itself. If the matching controller is not already present, install Traefik in a separate infrastructure namespace:

```powershell
helm list -A
helm repo add traefik https://traefik.github.io/charts
helm repo update traefik
helm install epapagno-traefik traefik/traefik --namespace epapagno-infrastructure --create-namespace --set ingressClass.enabled=true --set ingressClass.name=epapagno-traefik --set ingressClass.isDefaultClass=false --set providers.kubernetesIngress.ingressClass=epapagno-traefik --set service.spec.type=LoadBalancer
kubectl get pods,svc -n epapagno-infrastructure
kubectl get ingress -n epapagno-hackernews
```

The tested installation ran Traefik v3.8.0. The Helm chart version was not recorded; this command uses the available chart rather than pinning a specific release. For reproducible deployments, record and pin the chart version after verifying its schema. Use service.spec.type=LoadBalancer for the tested chart; the older service.type key failed schema validation. If Traefik is already installed, inspect its release and IngressClass rather than installing a duplicate.

Wait for the Traefik Pod to be Ready (1/1). If startup probes fail, inspect events and previous container logs:

```powershell
kubectl get events -n epapagno-infrastructure --sort-by=.lastTimestamp
kubectl logs deployment/epapagno-traefik -n epapagno-infrastructure --previous --tail=80
```

Initial probe failures recovered in the tested environment without changing the probes. The LoadBalancer must be accessible from Windows on port 80.

#### 6. Configure the local hostname

The application manifest k8s/ingress.yaml matches host epapagno-hackernews.local, path prefix /api/stories and IngressClass epapagno-traefik.

Open the Windows hosts file from an elevated PowerShell session:

```powershell
notepad C:\Windows\System32\drivers\etc\hosts
```

Add this entry for the local Docker Desktop LoadBalancer:

```text
127.0.0.1 epapagno-hackernews.local
```

This is local hostname resolution, not public DNS. Traffic flows through Traefik, the application Ingress and the API ClusterIP Service to the API Pods. No application Pod restart is needed for Ingress rule changes.

```powershell
kubectl apply -f k8s/ingress.yaml -n epapagno-hackernews
curl.exe -i "http://epapagno-hackernews.local/api/stories/best?qtyStories=10"
```

Expect HTTP 200 after a successful refresh. The first request against empty stores can take significantly longer than subsequent cached requests.

#### 7. Validate persistence and cache recovery

After a successful upstream refresh, allow asynchronous persistence to finish, then inspect PostgreSQL:

```powershell
kubectl exec epapagno-postgres-0 -n epapagno-hackernews -- sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT count(*) FROM stories;\"'
kubectl exec epapagno-postgres-0 -n epapagno-hackernews -- sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT * FROM ranking_metadata;\"'
```

In the manual validation, 200 stories were persisted even though the request asked for ten. The ranking size depends on the provider, up to 500.

Only in the local test environment, after confirming a fresh persisted ranking, invalidate the specific Redis key and repeat the request twice:

```powershell
kubectl exec deployment/epapagno-redis -n epapagno-hackernews -- redis-cli DEL 'hackernews:{best}:snapshot'
curl.exe -i "http://epapagno-hackernews.local/api/stories/best?qtyStories=10"
curl.exe -i "http://epapagno-hackernews.local/api/stories/best?qtyStories=10"
```

Expect X-Data-Origin: Local, followed by Cache once Redis is hydrated. This validates EF Core reads and shared-cache recovery with two API replicas deployed. It does not by itself prove which replica served each request or validate concurrent refresh coordination.

### Swagger

Swagger UI is enabled in the Development environment only. Set ASPNETCORE_ENVIRONMENT=Development for the API and open /swagger on its exposed HTTP port. The current Kubernetes Ingress only routes /api/stories; accessing Swagger through that Ingress requires an additional route or a temporary Service port-forward.

## Testing

With the .NET 8 SDK installed:

```powershell
dotnet restore
dotnet build
dotnet test
```

The test suite uses xUnit and Moq: 22 logical scenarios and 26 test executions, covering the original service behavior, distributed cache and fallback, concurrency, retry cooldown, partial upstream failures, HTTP 503 and Worker acknowledgment ordering. The local build and all 26 tests passed after the EF Core refactor (reported by the repository owner). These unit tests do not execute the real EF Core repository. Manual integration validation confirmed migrations, ranking writes and reads, and cache recovery in both Docker Compose and Kubernetes. Concurrent PostgreSQL writes, duplicate/older message handling against real PostgreSQL and adoption of a pre-existing schema remain unverified.

### Manual integration results

The following results were reported during the local deployment walkthrough:

| Check | Docker Compose | Kubernetes |
| --- | --- | --- |
| Application images build | Passed | Passed |
| Infrastructure and application startup | Passed | Passed (seven application Pods) |
| Initial EF Core migration and history entry | Passed | Passed |
| Successful Hacker News retrieval | Passed | Passed |
| Asynchronous persistence via Service Bus and Worker | Passed (200 stories) | Passed (200 stories) |
| Redis cache response | Passed | Passed |
| EF Core read after Redis snapshot deletion (Local) | Passed | Passed |
| Redis rehydration (next response: Cache) | Passed | Passed |
| Traefik access via epapagno-hackernews.local | Not applicable | Passed |

All 26 unit tests also passed. Cold requests were noticeably slower than cached requests; no formal performance benchmark was conducted. Startup ordering, production readiness, concurrent replica behavior and failure scenarios are separate from these functional checks.

### Distributed validation checklist

- Empty stores: External response, then Cache on subsequent requests.
- Verify both Docker images build, Worker startup migrations succeed, and __EFMigrationsHistory contains the initial migration.
- Verify Worker logs and relational rows in PostgreSQL after a successful refresh.
- Delete the Redis snapshot in a test environment and verify Local recovery.
- Verify stale responses preserve the original retrieval timestamp.
- Verify older or duplicate messages cannot replace a newer ranking (manual integration check; not covered by the current unit tests).
- Verify concurrent replicas coordinate refreshes and upstream failures preserve existing data.
- Verify HTTP 503 when no usable data exists and refresh fails.
- Verify response headers in Swagger.

## Known limitations

- Service Bus emulator is for local development; messages may not survive restarts. SQL Server adds memory overhead.
- Failed broker publications are logged but not automatically replayed; PostgreSQL may lag Redis. DLQ replay is deferred.
- When Redis is unreachable, a PostgreSQL hit is returned without scheduling a refresh; otherwise the legacy in-process cache is used.
- Empty upstream rankings can replace existing data; this edge case needs review.
- The persistence timestamp is stored in PostgreSQL but not exposed in HTTP headers.
- The main persistence and cache recovery flow was manually validated in Compose and Kubernetes. Real PostgreSQL concurrent writes, duplicate/older messages, existing-schema adoption and comprehensive distributed failure tests remain pending. No production throughput claims are made.
- Compose uses startup ordering rather than full dependency readiness checks for PostgreSQL and Service Bus. CI/CD test gating and stronger startup coordination are follow-up work.
