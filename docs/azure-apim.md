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
