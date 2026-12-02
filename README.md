# azure-devops-lab

**English** | [繁體中文](README.zh-TW.md)

A small practice project. It is a .NET service where people report equipment problems ("incidents"). The project covers the whole path from code to Azure: tests, container images, CI/CD with GitHub Actions, infrastructure written as code (Bicep), an API gateway (APIM), events through Event Hub, and monitoring.

The service itself is small on purpose. The point is the delivery pipeline around it.

## What the service does

- You report an incident through the API. It starts as `Open`.
- Someone gets assigned (`Assigned`), then closes it with a resolution (`Resolved`).
- The order is fixed: `Open → Assigned → Resolved`. Jumping from `Open` straight to `Resolved` is rejected with HTTP 409.
- Every status change sends an event to Azure Event Hub (a managed message queue). A second service, the Notifier, reads those events and writes a notification record. The two services never call each other directly.

```
Client → APIM → Incident API (Container Apps) → Event Hub → Notifier (Container Apps)
                        │                                        │
                        └──────→ Application Insights / Log Analytics ←┘
```

- **APIM** (API Management): a gateway in front of the API. It checks the subscription key and limits how often a client can call.
- **Container Apps**: Azure runs our container images without us managing servers or Kubernetes.
- **Managed Identity**: each app gets its own Azure identity, so no passwords or connection strings are stored anywhere.

## Code layout

The code is split into layers (DDD style). The business rules know nothing about databases or HTTP.

```
src/
  Incidents.Domain/          Incident entity and the status rules. No outside packages.
  Incidents.Application/     Use cases: report, assign, resolve.
  Incidents.Infrastructure/  Storage (in-memory for now) and the Event Hub publisher.
  Incidents.Contracts/       The event message format shared by both services.
  Incidents.Api/             HTTP endpoints, /health, OpenAPI document.
  Incidents.Notifier/        Reads Event Hub and records notifications.
tests/                       xUnit tests for Domain, API and Notifier.
infra/                       Bicep files for all Azure resources, plus KQL queries.
.github/workflows/           ci.yml, cd.yml, deploy.yml
scripts/                     Smoke test, rollback, APIM check, OIDC setup.
```

Swapping the in-memory storage for a real database only means writing a new class in `Infrastructure`. Domain and Application do not change.

## Run it locally

Needs the .NET 10 SDK.

```bash
dotnet test                                   # 28 tests
dotnet run --project src/Incidents.Api --urls http://localhost:5080
bash scripts/smoke-test.sh http://localhost:5080
```

Without Event Hub settings, the API just writes events to its log. Example smoke test output:

```
  ok   GET /health → HTTP 200
  ok   POST /incidents → HTTP 201
  ok   Open → Resolved（should be blocked） → HTTP 409
  ok   Open → Assigned → HTTP 200
  ok   Assigned → Resolved → HTTP 200
All good.
```

## API

| Method | Path | Notes |
|---|---|---|
| POST | `/incidents` | `{"title": "...", "description": "..."}` → 201 |
| GET | `/incidents`, `/incidents/{id}` | |
| POST | `/incidents/{id}/assign` | `{"assignee": "..."}`. Only from `Open`, otherwise 409 |
| POST | `/incidents/{id}/resolve` | `{"resolution": "..."}`. Only from `Assigned`, otherwise 409 |
| GET | `/health` | 200 when healthy, 503 when not |
| GET | `/` | Service name and running version (commit SHA) |
| GET | `/openapi/v1.json` | Used by APIM to import the API |

Errors: bad input or broken JSON → 400, unknown id → 404, wrong status order → 409.

## Pipeline

**CI** (`ci.yml`), on every PR and on `main`:
restore → build → test → start the API and run the smoke test → build both images → check the container runs as non-root and `/health` answers. On `main` the images are also pushed to GitHub Container Registry (GHCR), tagged with the commit SHA.

**CD** (`cd.yml` + `deploy.yml`), after CI passes on `main`:
log in to Azure with OIDC → `what-if` (show what will change) → deploy Bicep → wait for `/health` → check the running version is the new commit → smoke test → check the Notifier got the events. `dev` deploys automatically. `prod` waits for a person to approve it in GitHub Environments.

**OIDC** means GitHub gives the workflow a short-lived token, and Azure trusts tokens from this repo only. The repo stores three IDs and no password, so there is nothing to rotate or leak.

**Rollback**, two ways:
1. `scripts/rollback-revision.sh dev`: switch traffic back to the previous Container Apps revision. No rebuild.
2. `git revert` the bad commit and let CD deploy again.

To practice, run CD manually with `force_health_fail = true`. That deploys a version whose `/health` returns 503, and the workflow should fail at the health check.

## Deploy to Azure

Azure charges by usage. Set a budget alert first, and delete the resource groups when you finish each session.

1. `az login`, then `bash scripts/setup-azure-oidc.sh <owner>/azure-devops-lab`. It prints three IDs.
2. In the GitHub repo, add secrets `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`. Create Environments `dev` and `prod`, and add required reviewers to `prod`. Then set the repo variable `AZURE_DEPLOY_ENABLED` to `true`. Until then, CD skips itself, so merges don't fail just because Azure isn't connected yet.
3. Push to `main`. After the first CI run, set both GHCR packages (`incident-api`, `incident-notifier`) to public so Container Apps can pull them.
4. Run the CD workflow, or wait for the next push.
5. Clean up: `az group delete -n rg-incident-dev --yes` (and `rg-incident-prod`).

Regions: dev goes to `AZURE_LOCATION` (default `eastasia`) and prod to `AZURE_LOCATION_PROD` (default `southeastasia`). A free trial subscription allows only one Container Apps environment in total. With the repo variable `SHARE_CONTAINERAPPS_ENV=true`, prod runs its two apps in dev's environment; everything else (Event Hub, Storage, monitoring, APIM, identities) stays separate. Prod's container console logs then land in dev's Log Analytics workspace, while its traces still go to prod's Application Insights. On a normal subscription, leave the variable unset and each environment gets its own. Optional: Put an email in `alertEmail` in `infra/main.*.bicepparam` to get the "too many failed requests in 5 minutes" alert.

## Status

| Part | Status |
|---|---|
| Domain rules, API, Notifier, error handling | Done, covered by 28 tests |
| Smoke test against the running API | Passed locally |
| Publish output that the Dockerfile uses; version and `/health` switch | Checked locally |
| Bicep (`lint`, `build`, both param files) | Compiles with no warnings |
| Workflows | Pass `actionlint` |
| CI catches a bad PR | Tried in PR #2: removing the status rule made 3 tests fail and CI went red |
| `main` is protected | Merging needs a PR with all three checks green. A direct push to `main` was tried and rejected |
| Docker image build, non-root check, push to GHCR | Passed in GitHub Actions (container runs as UID 1654, `/health` OK, version = commit SHA) |
| Deploy to Azure, OIDC, prod approval, rollback timing, APIM key and rate limit, Event Hub flow, alert | Written, **not yet run on Azure** |

## Known limits

- Data lives in memory. A restart clears it, and it only works with one API replica.
- The event is sent after saving. If Event Hub is down at that moment, the change is saved but the event is lost. The usual fix is an "outbox" table. Not done here.
- The Notifier has public ingress only so `/notifications` can be shown in a demo.
- The APIM `rate-limit` policy and tier features change over time. Check the Azure docs before relying on them.
