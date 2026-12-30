# Hacker News Best Stories API

A .NET 8 REST API that returns the highest-ranked Hacker News stories, combining distributed caching, resilient data retrieval and asynchronous persistence.

The application can run directly with Docker Compose or Kubernetes. Azure API Management (APIM) is an optional gateway implemented for educational purposes, to explore API security, governance and traffic management.

## Architecture

```mermaid
flowchart TD
    C["Client / Postman"] -->|Direct: JWT| A
    C -->|JWT + subscription key| G
    E["Microsoft Entra ID"] -.->|OAuth 2.0 tokens| C
    subgraph AZ["Azure — optional educational lab"]
        G["API Management"]
    end
    G -->|HTTPS / forwarded JWT| A
    subgraph APP["Application — Docker Compose or local Kubernetes"]
        A["ASP.NET Core API"]
        R[("Redis — shared cache")]
        P[("PostgreSQL — persistent ranking")]
        B["Service Bus Emulator"]
        W[".NET Persistence Worker"]
        S[("SQL Server — emulator dependency")]
        A --> R
        A -->|Read / fallback| P
        A -->|Publish snapshot| B
        B --> W
        W -->|EF Core| P
        B -.-> S
    end
    A -->|Fetch ranking| H["Hacker News API"]
```

The API serves a shared ranking from Redis, falls back to PostgreSQL when necessary, and fetches Hacker News when no usable snapshot exists. Stale data can be returned while a coordinated background refresh runs. Refreshed snapshots are sent to the Worker for transactional persistence.

## Services and technologies

| Technology | Responsibility |
| --- | --- |
| ASP.NET Core / .NET 8 | REST API, ranking, authentication and refresh |
| Redis | Distributed cache and refresh coordination |
| PostgreSQL / EF Core 8 | Durable snapshots, fallback and migrations |
| Service Bus Emulator / .NET Worker | Asynchronous persistence |
| SQL Server | Internal dependency of the emulator |
| Docker Compose | Local and VPS container deployment |
| Kubernetes / Traefik | Alternative local orchestration and ingress |
| Hostinger / Easypanel | Hosted Docker Compose environment |
| Microsoft Entra ID | OAuth 2.0 token issuance |
| Azure API Management | Optional educational gateway |

## Design Decisions & Assumptions

- **Availability over strict freshness:** stale rankings are acceptable while a coordinated background refresh runs.
- **Demand-driven refresh:** data is considered fresh for six hours; refreshes are triggered by requests rather than a periodic job.
- **Distributed coordination:** Redis leases prevent concurrent refreshes across API replicas.
- **Resilience:** PostgreSQL and in-process caching provide fallback mechanisms when Redis is unavailable.
- **Eventual consistency:** persistence is decoupled from HTTP requests through asynchronous messaging.
- **Idempotency:** duplicate or older snapshots do not overwrite newer persisted data.
- **Infrastructure independence:** the core API works independently of Azure API Management.
- **Educational scope:** Kubernetes, APIM and Microsoft Entra ID explore orchestration, API governance and authentication patterns.

For implementation details, trade-offs and known limitations, see [Architecture](docs/architecture.md).

## Installation

Requirements: .NET 8 SDK, Docker Desktop and PowerShell. For Kubernetes, also install kubectl and Helm.

```powershell
git clone https://github.com/epapagno/HackerNewsBestStories.git
cd HackerNewsBestStories
Copy-Item .env.example .env
```

Configure PostgreSQL, the emulator password and license acceptance in `.env`. Generate a development JWT and configure the Base64 signing key using the [authentication guide](docs/authentication.md#jwt-bearer-authentication-local-development). Never commit credentials.

```powershell
docker compose config --quiet
dotnet test
docker compose build
docker compose up -d --no-build
docker compose ps -a
curl.exe -i http://localhost:8081/health/ready
```

For the full configuration, migration, upgrade and Kubernetes procedures, see [Installation and deployment](docs/installation.md).

## Usage

### Option 1 — Direct API

Use the local Compose endpoint below, the Kubernetes host `http://epapagno-hackernews.local`, or the authorized hosted backend URL.

```powershell
$token = '<access-token>'
curl.exe -i -H "Authorization: Bearer $token" "http://localhost:8081/api/stories/best?qtyStories=10"
```

The endpoint accepts 1–500 stories. The response is a ranked JSON array. Development Swagger is available at `/swagger` on the API port.

### Option 2 — Azure API Management

APIM was implemented as a hands-on learning exercise, not as a requirement of the core API. It demonstrates Products, subscriptions, rate limiting, JWT validation, request validation, transformations and revisions.

```powershell
$apimUrl = 'https://apim-hackernews.azure-api.net/hackernews'
$token = '<access-token>'
$subscriptionKey = '<subscription-key>'
curl.exe -i -H "Authorization: Bearer $token" -H "Ocp-Apim-Subscription-Key: $subscriptionKey" "$apimUrl/v1/stories/best?limit=10"
```

The gateway supports a limit of 1–100 for its v1 stories operation. Basic and Premium products demonstrate subscription-based rate limits of 5 and 50 calls per minute, respectively. Gateway policies do not apply to direct backend requests.

### Authentication and testing

| Access mode | Direct API | APIM |
| --- | --- | --- |
| Development JWT | Bearer token | Current revision + subscription key |
| Entra Client Credentials | Application role | Revision 3 + subscription key |
| Entra Authorization Code + PKCE | Delegated scope | Revision 4 + subscription key |

Use cURL or Postman with the corresponding credentials. Local credentials can be generated using the authentication guide; hosted access requires authorized credentials. Public self-service access is not implemented.

Response headers on the full stories endpoint identify the data origin, retrieval timestamp and freshness. Test the application with `dotnet test`.

## Technical documentation

| Guide | Contents |
| --- | --- |
| [Architecture](docs/architecture.md) | Data selection, refresh, persistence, Kubernetes topology, migrations and known limitations |
| [Installation](docs/installation.md) | Docker Compose, Kubernetes, troubleshooting and testing |
| [Authentication](docs/authentication.md) | Development JWT, Entra ID and permissions |
| [Azure API Management](docs/azure-apim.md) | Gateway architecture, policies, products, revisions and Postman |
| [API contract](docs/api-contract.md) | Request parameters, response example, headers and status codes |

## Current scope

This is an engineering learning project. Kubernetes runs locally; the hosted backend uses Docker Compose on a VPS. The Service Bus emulator is a development dependency, APIM revision 2 caching is experimental and unvalidated, and direct backend access is not restricted to APIM.
