# Hacker News Best Stories API

A .NET 8 REST API that returns the highest-ranked Hacker News stories. The project explores distributed caching, resilience, concurrency control, asynchronous persistence, containerized deployment and authentication using a working API.

The core application runs independently of Azure API Management (APIM). APIM was added as a separate educational lab to practice API governance and gateway policies.

## Architecture and services

| Service / technology | Responsibility |
| --- | --- |
| ASP.NET Core / .NET 8 | REST API, ranking, authentication and distributed refresh |
| Hacker News API | External source of stories |
| Redis | Shared cache, refresh coordination and distributed lease |
| PostgreSQL | Durable ranking snapshot and fallback data |
| Entity Framework Core 8 | Relational data access and migrations |
| Azure Service Bus emulator | Asynchronous snapshot delivery |
| .NET Worker | Transactional snapshot persistence |
| SQL Server | Internal dependency of the Service Bus emulator, not the application database |
| Docker / Docker Compose | Containerized application and dependencies, locally and on the VPS |
| Kubernetes / Traefik | Alternative local orchestration, replicas and ingress |
| Hostinger VPS / Easypanel | Hosted Docker Compose deployment |
| Microsoft Entra ID | Optional OAuth 2.0 token issuance for M2M and delegated access |
| Azure API Management | Optional educational gateway in front of the hosted API |

## Usage options

| Access path | Endpoint example | Credentials |
| --- | --- | --- |
| Direct — Docker Compose | `http://localhost:8081/api/stories/best?qtyStories=10` | Bearer JWT |
| Direct — Kubernetes | `http://epapagno-hackernews.local/api/stories/best?qtyStories=10` | Bearer JWT |
| Direct — hosted backend | `https://<backend-host>/api/stories/best?qtyStories=10` | Bearer JWT |
| Through Azure APIM | `https://apim-hackernews.azure-api.net/hackernews/v1/stories/best?limit=10` | Bearer JWT and APIM subscription key |

Direct access uses the application's own API contract and authentication. APIM adds a gateway-managed contract, subscription policies, rate limits and transformations. These gateway controls do not apply to direct backend calls. The hosted backend URL is intentionally a placeholder here; no credentials are published.

Use cURL, Postman or Development Swagger (direct API only). To run the application yourself, follow [Installation and deployment](#installation-and-deployment). To obtain a local development JWT, follow [JWT Bearer authentication](#jwt-bearer-authentication-local-development). Hosted access requires authorized credentials; automated public access is not implemented.

### Direct request (PowerShell)

```powershell
$token = '<access-token>'
curl.exe -i -H "Authorization: Bearer $token" "http://localhost:8081/api/stories/best?qtyStories=10"
```

### Request through APIM (PowerShell)

```powershell
$apimUrl = 'https://apim-hackernews.azure-api.net/hackernews'
$token = '<access-token>'
$subscriptionKey = '<subscription-key>'
curl.exe -i -H "Authorization: Bearer $token" -H "Ocp-Apim-Subscription-Key: $subscriptionKey" "$apimUrl/v1/stories/best?limit=10"
```

The current gateway revision accepts the legacy JWT; revisions 3 and 4 demonstrate Entra Client Credentials and Authorization Code with PKCE respectively. See [Azure API Management](#azure-api-management-apim) for revision-specific instructions.

## Contents

- [Distributed architecture](#distributed-architecture)
- [Technical decisions](#technical-decisions)
- [API contract](#api-contract)
- [Installation and deployment](#installation-and-deployment)
- [JWT Bearer authentication](#jwt-bearer-authentication-local-development)
- [Multi-scheme authentication and authorization](#multi-scheme-authentication-and-authorization)
- [Azure API Management (educational lab)](#azure-api-management-apim)
- [Data access and EF Core migrations](#data-access-and-ef-core-migrations)
- [Testing](#testing)
- [Known limitations](#known-limitations)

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

## API contract

`GET /api/stories/best?qtyStories=10`

- Request between 1 and 500 stories; fewer may be returned if the provider supplies fewer.
- Ranking: score descending, publication time descending, ID ascending.
- HTTP 401 for missing/invalid JWT, HTTP 403 for insufficient permissions.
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

## Installation and deployment

Run from the repository root in PowerShell. Requirements: .NET 8 SDK, Docker Desktop, and (for Kubernetes) kubectl and Helm. Stop if a step fails.

### Docker Compose

**1. Configure:** generate a token and configure JWT_SIGNING_KEY as described above; copy .env.example to .env if absent. Set POSTGRES_USER, POSTGRES_PASSWORD, POSTGRES_DB and a strong MSSQL_SA_PASSWORD. Review the [emulator license](https://github.com/Azure/azure-service-bus-emulator-installer/blob/main/EMULATOR_EULA.txt) and SQL Server terms before setting ACCEPT_EULA=Y. Never commit credentials.

**2. Validate and build:**

```powershell
Test-Path .env
docker compose config --quiet
dotnet test
docker compose build
```

**3. Start:** back up PostgreSQL before upgrades; skip the stop command on fresh deployments.

```powershell
docker compose stop worker
docker compose up -d --no-build
docker compose ps -a
```

```powershell
docker compose logs --tail=80 servicebus
docker compose logs --tail=80 worker
docker compose logs --since=2m worker
docker compose exec redis redis-cli ping
curl.exe -i http://localhost:8081/health/ready
```

Expect six running services and successful creation of story-snapshots. First-run image downloads may take several minutes.

**4. Check migrations:**

```powershell
docker compose exec postgres sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \\dt'
docker compose exec postgres sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT * FROM \\\"__EFMigrationsHistory\\\";\"'
```

Expect three tables and migration 20261202010000_InitialRanking.

**5. Test persistence:**

```powershell
curl.exe -i -H "Authorization: Bearer $token" "http://localhost:8081/api/stories/best?qtyStories=10"
docker compose logs --since=2m worker
docker compose exec postgres sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT * FROM ranking_metadata;\"'
docker compose exec postgres sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT count(*) FROM stories;\"'
curl.exe -i -H "Authorization: Bearer $token" "http://localhost:8081/api/stories/best?qtyStories=10"
```

Wait for asynchronous persistence before checking rows. Expect the full ranking (up to 500), not just ten stories.

**6. Test cache recovery:** only against a fresh persisted ranking in this local test environment.

```powershell
docker compose exec redis redis-cli DEL 'hackernews:{best}:snapshot'
curl.exe -i -H "Authorization: Bearer $token" "http://localhost:8081/api/stories/best?qtyStories=10"
curl.exe -i -H "Authorization: Bearer $token" "http://localhost:8081/api/stories/best?qtyStories=10"
```

Expect Local, then Cache. Stop with docker compose down (without -v to retain PostgreSQL data).

### Kubernetes (Docker Desktop kind)

**1. Build and import images:**

```powershell
kubectl get nodes
docker compose down
docker build -t epapagno-hackernews-api:2.1 -f dockerfile .
docker build -t epapagno-persistence-worker:2.0 -f worker.dockerfile .
docker save -o hackernews-2.1.tar epapagno-hackernews-api:2.1 epapagno-persistence-worker:2.0
docker cp hackernews-2.1.tar desktop-control-plane:/root/hackernews-2.1.tar
docker exec desktop-control-plane ctr -n k8s.io images import /root/hackernews-2.1.tar
docker exec desktop-control-plane ctr -n k8s.io images ls | Select-String "epapagno"
```

**2. Create namespace and Secrets:** also create epapagno-jwt-secret as described above after creating the namespace; replace placeholders; use matching database credentials. Accept licenses before setting ACCEPT_EULA=Y. Skip Secret creation if already configured.

```powershell
kubectl apply -f k8s/namespace.yaml
kubectl create secret generic epapagno-postgres-secret --from-literal=POSTGRES_USER='<username>' --from-literal=POSTGRES_PASSWORD='<password>' --from-literal=POSTGRES_DB='<database>' -n epapagno-hackernews
kubectl create secret generic epapagno-application-secret --from-literal='ConnectionStrings__Postgres=Host=epapagno-postgres;Port=5432;Database=<database>;Username=<username>;Password=<password>' -n epapagno-hackernews
kubectl create secret generic epapagno-emulator-secret --from-literal=ACCEPT_EULA=Y --from-literal=MSSQL_SA_PASSWORD='<strong-dedicated-password>' -n epapagno-hackernews
```

**3. Deploy:** for upgrades, back up PostgreSQL, scale the old Worker to zero and wait for its Pod to terminate. Avoid overlapping migration-running Workers in EF Core 8. Skip the following commands for fresh installations.

```powershell
kubectl scale deployment/epapagno-persistence-worker --replicas=0 -n epapagno-hackernews
kubectl wait --for=delete pod -l app=epapagno-persistence-worker -n epapagno-hackernews --timeout=120s
```

```powershell
kubectl apply -f k8s/ -n epapagno-hackernews
kubectl get pods,svc,pvc -n epapagno-hackernews
kubectl get pods -n epapagno-hackernews -o wide
```

Expect seven Pods, including two API replicas. Use fresh image tags for releases.

```powershell
kubectl get events -n epapagno-hackernews --sort-by=.lastTimestamp
kubectl logs deployment/epapagno-servicebus -n epapagno-hackernews --tail=80
kubectl logs deployment/epapagno-persistence-worker -n epapagno-hackernews --since=2m
```

**4. Verify migrations:**

```powershell
kubectl exec epapagno-postgres-0 -n epapagno-hackernews -- sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \\dt'
kubectl exec epapagno-postgres-0 -n epapagno-hackernews -- sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT * FROM \\\"__EFMigrationsHistory\\\";\"'
```

**5. Install Traefik:** skip installation if the matching controller already exists.

```powershell
helm list -A
helm repo add traefik https://traefik.github.io/charts
helm repo update traefik
helm install epapagno-traefik traefik/traefik --namespace epapagno-infrastructure --create-namespace --set ingressClass.enabled=true --set ingressClass.name=epapagno-traefik --set ingressClass.isDefaultClass=false --set providers.kubernetesIngress.ingressClass=epapagno-traefik --set service.spec.type=LoadBalancer
kubectl get pods,svc -n epapagno-infrastructure
kubectl get ingress -n epapagno-hackernews
```

Tested with Traefik v3.8.0; chart version was not recorded. Pin a verified chart version for reproducible deployments. The tested chart uses service.spec.type. Expect Traefik Ready 1/1.

**6. Configure hostname:** open the Windows hosts file as administrator:

```powershell
notepad C:\Windows\System32\drivers\etc\hosts
```

Add:

```text
127.0.0.1 epapagno-hackernews.local
```

```powershell
kubectl apply -f k8s/ingress.yaml -n epapagno-hackernews
curl.exe -i -H "Authorization: Bearer $token" "http://epapagno-hackernews.local/api/stories/best?qtyStories=10"
```

**7. Verify persistence:**

```powershell
kubectl exec epapagno-postgres-0 -n epapagno-hackernews -- sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT count(*) FROM stories;\"'
kubectl exec epapagno-postgres-0 -n epapagno-hackernews -- sh -c 'psql -U $POSTGRES_USER -d $POSTGRES_DB -c \"SELECT * FROM ranking_metadata;\"'
```

**8. Verify cache recovery:** only after confirming a fresh persisted ranking.

```powershell
kubectl exec deployment/epapagno-redis -n epapagno-hackernews -- redis-cli DEL 'hackernews:{best}:snapshot'
curl.exe -i -H "Authorization: Bearer $token" "http://epapagno-hackernews.local/api/stories/best?qtyStories=10"
curl.exe -i -H "Authorization: Bearer $token" "http://epapagno-hackernews.local/api/stories/best?qtyStories=10"
```

Expect Local, then Cache.

### Troubleshooting

| Symptom | Action |
| --- | --- |
| Service Bus EULA error | Review terms; set ACCEPT_EULA=Y if accepted. |
| SQL Server login failure | Check shared MSSQL_SA_PASSWORD. |
| Emulator queue configuration error | TTL PT1H, duplicate history PT5M, in infra/servicebus/Config.json and k8s/servicebus.yaml. |
| Worker startup connection errors | Check recent logs after queue creation; SDK retries. |
| Pods stuck creating | Inspect kubectl describe pod and events; large images may still be downloading. |
| Traefik probe failures | Inspect infrastructure events and previous Traefik container logs. |
| HTTP 503 | Check upstream connectivity and API logs. |

After correcting the Compose queue configuration, recreate only Service Bus:

```powershell
docker compose up -d --force-recreate --no-deps --no-build servicebus
```

Do not delete PostgreSQL volumes or PVCs to resolve broker failures. Emulator SQL databases may be recreated on startup; redact credentials in logs.

### Swagger

Enabled only in Development. Use /swagger on the API port. Kubernetes Ingress routes only /api/stories; use a temporary Service port-forward for Swagger.

## JWT Bearer authentication (local development)

The legacy development authentication option requires a signed JWT with issuer dotnet-user-jwts, audience hackernews-api and scope stories:read. Invalid or missing tokens return HTTP 401; valid tokens without the required scope return HTTP 403. Health endpoints remain anonymous.

1. Generate a development token on the host:

```powershell
dotnet user-jwts create --project src/HackerNewsBestStories.Api --issuer dotnet-user-jwts --audience hackernews-api --scope stories:read --valid-for 1h
```

Copy only the token into a local PowerShell variable:

```powershell
$token = '<access-token>'
```

2. Obtain the Base64 signing key from the project's user secrets without printing it:

```powershell
$keyLine = dotnet user-secrets list --project src/HackerNewsBestStories.Api | Where-Object { $_ -match '^Authentication:Schemes:Bearer:SigningKeys:\d+:Value = ' }
$key = ($keyLine -split ' = ',2)[1]
```

Use a fresh development signing key if multiple issuers are present; do not share or commit tokens or keys. The CLI may update appsettings.Development.json with local issuer/audience settings; review git diff before committing.

3. For Docker Compose, set JWT_SIGNING_KEY to the Base64 key in .env (or set $env:JWT_SIGNING_KEY = $key in the current PowerShell session). For Kubernetes, create the additional API-only Secret before applying manifests:

```powershell
kubectl create secret generic epapagno-jwt-secret --from-literal="JWT_SIGNING_KEY=$key" -n epapagno-hackernews
```

All API replicas must use the same key. The Worker does not receive it. For local .NET Development execution, the API reads the key directly from user secrets. Missing or invalid signing configuration prevents API startup.

4. Test with and without a token:

```powershell
curl.exe -i "http://localhost:8081/api/stories/best?qtyStories=10"
curl.exe -i -H "Authorization: Bearer $token" "http://localhost:8081/api/stories/best?qtyStories=10"
```

Use http://epapagno-hackernews.local for Kubernetes. In Development Swagger, select Authorize and paste the JWT without the Bearer prefix.

This is a development authentication setup, also used in the isolated cloud lab described below, not an OAuth server or user-login system. HTTP is for isolated local testing; production requires HTTPS and a trusted identity provider with asymmetric signing and key rotation. Do not distribute the symmetric signing key to consumers.

## Multi-scheme authentication and authorization

The same protected stories endpoint supports three access modes through two ASP.NET Core JWT Bearer authentication schemes and a single authorization policy (`StoriesRead`). Existing development clients remain compatible while Microsoft Entra ID supports machine-to-machine and delegated user access.

| Access mode | Authentication scheme | Signing algorithm | Required permission |
| --- | --- | --- | --- |
| Legacy development JWT | `Bearer` | HS256 | `scope: stories:read` |
| OAuth 2.0 Client Credentials | `EntraId` | RS256 | `roles: Stories.Read` |
| OAuth 2.0 Authorization Code with PKCE | `EntraId` | RS256 | `scp: Stories.Read.Delegated` |

```mermaid
flowchart TD
    L["Development JWT"] --> B["Bearer - HS256"]
    M["Client Credentials"] --> E["EntraId - RS256"]
    U["Authorization Code + PKCE"] --> E
    B --> S["Legacy scope"]
    E --> R["Application role + M2M client ID"]
    E --> D["Delegated scope + interactive client ID"]
    S --> P["StoriesRead - OR"]
    R --> P
    D --> P
    P --> A["Protected stories endpoint"]
```

Authentication validates the token signature, issuer, audience and lifetime. Authorization then requires an authenticated identity satisfying one complete branch of the policy; claims from different identities are not combined. The current Entra implementation expects v1.0 access tokens (issuer `https://sts.windows.net/<tenant-id>/`, audience `api://<api-client-id>`, client claim `appid`). It obtains public signing keys through the Entra authority metadata. The M2M branch explicitly rejects tokens containing `scp`; the delegated branch checks the space-separated scope and the separate interactive client ID.

### Entra ID app registrations

| Registration | Purpose | Permission |
| --- | --- | --- |
| `hackernews-api` | Protected resource, exposes application role and delegated scope | Defines both permissions |
| `hackernews-client` | Confidential M2M client, Client Credentials using a client secret | Application role `Stories.Read` |
| `hackernews-interactive-client` | Public client, Authorization Code with PKCE (S256), no client secret | Delegated scope `Stories.Read.Delegated` |

The API registration exposes `api://<api-client-id>`. Grant the corresponding API permissions to each client and obtain consent as required by the tenant. Client Credentials requests use `api://<api-client-id>/.default`; interactive requests use `api://<api-client-id>/Stories.Read.Delegated`. For Postman browser authorization, register its exact callback URI (`https://oauth.pstmn.io/v1/browser-callback` in the tested setup) under Mobile and desktop applications. Both flows use the tenant-specific OAuth 2.0 v2.0 endpoints; the access token version is determined by the resource configuration, not the endpoint version.

### Backend configuration

Entra ID is opt-in. The existing legacy signing key remains mandatory. The interactive client ID is optional: leaving it empty disables delegated access without disabling M2M authentication. Use distinct client IDs for the two clients.

```powershell
dotnet user-secrets set "EntraId:Enabled" "true" --project src/HackerNewsBestStories.Api
dotnet user-secrets set "EntraId:TenantId" "<tenant-id>" --project src/HackerNewsBestStories.Api
dotnet user-secrets set "EntraId:ApiClientId" "<api-client-id>" --project src/HackerNewsBestStories.Api
dotnet user-secrets set "EntraId:ConsumerClientId" "<m2m-client-id>" --project src/HackerNewsBestStories.Api
dotnet user-secrets set "EntraId:InteractiveClientId" "<interactive-client-id>" --project src/HackerNewsBestStories.Api
```

For Docker Compose and Easypanel, use the corresponding environment variables:

```dotenv
EntraId__Enabled=true
EntraId__TenantId=<tenant-id>
EntraId__ApiClientId=<api-client-id>
EntraId__ConsumerClientId=<m2m-client-id>
EntraId__InteractiveClientId=<interactive-client-id>
```

Both Compose files map these variables into the API container. Restart the application after changing configuration. No Entra client secret is needed by the backend to validate incoming tokens. Keep environment-specific identifiers outside tracked configuration and never commit access tokens, client secrets or signing keys. User Secrets are a local development configuration source, not an encrypted vault.

## Azure API Management (APIM)

Azure API Management is an optional gateway implemented for educational, hands-on purposes. It demonstrates API governance, security policies, subscription-based access, throttling, transformations and revisions without changing the core application. The cloud lab uses APIM Consumption (Spain Central) in front of the ASP.NET Core API hosted on a Hostinger VPS with Easypanel and Docker Compose. APIM is not required to install or consume the API directly.

### Gateway architecture

```mermaid
flowchart TD
    T["Development JWT issuer"] -.->|Access token| C["Postman / API consumers"]
    EID["Microsoft Entra ID"] -.->|M2M or delegated access token| C
    C -->|HTTPS - JWT + subscription key| G
    subgraph AZ["Azure API Management - Consumption"]
        G["API Gateway"] --> P["Products, subscriptions and rate limiting"]
        P --> A["Revision-specific JWT validation and authorization"]
        A --> V["Parameter validation and transformations"]
        V --> B["Backend configuration"]
        E["Revision 2 - experimental caching"] -.-> X["External Redis - not connected"]
    end
    B -->|HTTPS - forward JWT| VPS["VPS Hosting"]
```

APIM and the application validate the JWT independently. The gateway forwards the original Bearer token to the backend. The subscription key identifies an APIM subscription for product access and rate limiting; it is not a replacement for JWT authentication. Redis used by the application remains private to Docker and is not exposed as an APIM cache.

### Products and traffic management

| Product | Rate limit | Example subscriptions |
| --- | --- | --- |
| Hacker News Basic | 5 calls per 60 seconds | Client A, Client B |
| Hacker News Premium | 50 calls per 60 seconds | Client C |

Limits are applied per subscription through product-scoped policies, not per JWT or individual primary/secondary key. Clients A and B have independent counters. The Basic product exposes `X-RateLimit-Limit` and `X-RateLimit-Remaining`; throttled requests return HTTP 429 with `Retry-After`.

### Gateway API contract

Gateway base URL: `https://apim-hackernews.azure-api.net/hackernews`

| Method | Path (relative to base URL) | Purpose |
| --- | --- | --- |
| GET | `/api/stories/best?qtyStories=10` | Original backend-compatible contract |
| GET | `/v1/stories/best?limit=10` | Gateway-managed contract; integer limit 1–100, default 10 |
| GET | `/v1/stories/summary?limit=10` | Reduced response containing id, title and score |

The v1 stories operation validates parameters against the API schema, rewrites the URI to `/api/stories/best`, maps `limit` to `qtyStories` and removes the original parameter before forwarding. The summary operation uses a Liquid response transformation. The `/v1` path is defined manually; native APIM API version sets are not implemented yet.

### Calling the gateway

For the current revision, generate a short-lived JWT using the development authentication procedure above and the signing configuration shared by the lab backend and APIM. Obtain a subscription key from an authorized APIM subscription; do not commit or share credentials.

PowerShell example:

```powershell
$apimUrl = 'https://apim-hackernews.azure-api.net/hackernews'
$token = '<access-token>'
$subscriptionKey = '<subscription-key>'

curl.exe -i -H "Authorization: Bearer $token" -H "Ocp-Apim-Subscription-Key: $subscriptionKey" "$apimUrl/v1/stories/best?limit=5"
```

For Postman, configure collection variables `apimUrl`, `token`, `subscriptionKey` and `qtyStories` (for example, 5). Set Bearer Token authentication to `{{token}}`, add `Ocp-Apim-Subscription-Key: {{subscriptionKey}}` and send `GET {{apimUrl}}/v1/stories/best?limit={{qtyStories}}`. Keep actual tokens and keys local and out of shared exports.

| Test | Expected result |
| --- | --- |
| Valid subscription, JWT and scope | HTTP 200 |
| Missing or invalid JWT with valid subscription | HTTP 401 |
| Valid JWT without stories:read | HTTP 403 |
| Invalid limit on v1 stories operation | HTTP 400 |
| Exceed product rate limit | HTTP 429 |

### Policies and lifecycle

- API scope: `validate-jwt` for legacy tokens or `validate-azure-ad-token` for Entra tokens; revision-specific permission and client checks; `set-backend-service`; error handling.
- Product scope: subscription-based `rate-limit` policies for Basic and Premium.
- Operation scope: `validate-parameters`, `rewrite-uri`, `set-query-parameter`, request/response headers and Liquid transformation where applicable.
- Diagnostic headers on the v1 stories operation include `X-Request-Id`, `X-Product` and `X-API-Version`. APIM Trace can be used to inspect policy execution.
- Revision 1 remains current. Revisions 3 and 4 isolate the Entra authorization flows; revision 2 remains an experimental external caching proof of concept.

To target revision 2 explicitly, use `GET {{apimUrl}};rev=2/v1/stories/best?limit=5` with the same credentials. Both revision routes were tested before introducing experimental caching policies. The external Redis connection has not been configured; cache hits, misses and TTL have not been validated. Do not promote revision 2 as a working caching deployment.

### Authentication by revision

| Revision | Gateway validation | Required access mode |
| --- | --- | --- |
| 1 (current) | `validate-jwt` | Legacy JWT with `stories:read` |
| 2 (experimental) | `validate-jwt` | Legacy JWT; external cache not connected |
| 3 | `validate-azure-ad-token` | M2M client ID and application role `Stories.Read` |
| 4 | `validate-azure-ad-token` | Interactive client ID and delegated scope `Stories.Read.Delegated` |

For Entra revisions, APIM references tenant, audience and client IDs through Plain named values. It validates the token and allowed application ID, then checks the corresponding permission. The original access token is forwarded to the shared backend for independent authentication and authorization.

Use the same subscription header for each revision and select the corresponding access token in Postman.

| Request | Token | Expected result |
| --- | --- | --- |
| `GET {{apimUrl}}/v1/stories/best?limit=5` | Legacy JWT | 200 |
| `GET {{apimUrl}};rev=3/v1/stories/best?limit=5` | Client Credentials | 200 |
| `GET {{apimUrl}};rev=4/v1/stories/best?limit=5` | Authorization Code + PKCE | 200 |
| Revision 3 | Interactive client token | 401 |
| Revision 4 | M2M client token | 401 |
| Matching revision and authenticated client, missing required permission | Valid token without permission | 403 |

These are expected regression outcomes for a valid subscription, within its rate limit and with a healthy backend. The lab confirmed successful delegated access locally and after deployment; the table is not a record of automated regression execution.

### Security boundaries

Legacy HS256 tokens are retained for development and lab compatibility alongside Entra ID. The backend remains independently reachable over HTTPS, so APIM subscription limits and transformations are not enforced on direct backend requests. Backend access restrictions remain follow-up work. PKCE protects authorization-code exchange at the identity provider; APIM and the API validate the resulting access token, not the PKCE verifier. Detailed gateway errors are useful for lab diagnostics but should not expose internal details to production consumers. Never publish signing keys, client secrets or subscription keys.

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

## Testing

Run with the .NET 8 SDK:

```powershell
dotnet test
```

Tests use xUnit and Moq and cover caching, fallback, refresh concurrency, retries, cancellation and Worker acknowledgment ordering. TestHost exercises the actual JWT middleware and protected controller. For real infrastructure checks, follow the deployment validation steps above.

## Known limitations

- Service Bus emulator is for local development; messages may not survive restarts. SQL Server adds memory overhead.
- Failed broker publications are logged but not automatically replayed; PostgreSQL may lag Redis. DLQ replay is deferred.
- When Redis is unreachable, a PostgreSQL hit is returned without scheduling a refresh; otherwise the legacy in-process cache is used.
- Empty upstream rankings can replace existing data; this edge case needs review.
- The persistence timestamp is stored in PostgreSQL but not exposed in HTTP headers.
- Unit tests do not replace integration tests for PostgreSQL concurrency, duplicate/older messages, existing-schema adoption and distributed failure scenarios.
- Compose uses startup ordering rather than full dependency readiness checks for PostgreSQL and Service Bus. CI/CD test gating and stronger startup coordination are follow-up work.
