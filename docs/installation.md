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

## Testing

Run with the .NET 8 SDK:

```powershell
dotnet test
```

Tests use xUnit and Moq and cover caching, fallback, refresh concurrency, retries, cancellation and Worker acknowledgment ordering. TestHost exercises the actual JWT middleware and protected controller. For real infrastructure checks, follow the deployment validation steps above.
