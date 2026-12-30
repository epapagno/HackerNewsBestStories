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
