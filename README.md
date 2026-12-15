# azure-devops-lab

**English** | [繁體中文](README.zh-TW.md)

A small practice project. It is a .NET service where people report equipment problems ("incidents"). The project covers the whole path from code to Azure: tests, container images, CI/CD with GitHub Actions, infrastructure written as code (Bicep), an API gateway (APIM), a SQL database, events through Service Bus, and monitoring.

The service itself is small on purpose. The point is the delivery pipeline around it.

## What the service does

- You report an incident through the API. It starts as `Open`.
- Someone gets assigned (`Assigned`), then closes it with a resolution (`Resolved`).
- The order is fixed: `Open → Assigned → Resolved`. Jumping from `Open` straight to `Resolved` is rejected with HTTP 409.
- Every status change sends an event to Azure Service Bus (a managed message queue). A second service, the Notifier, reads those events and writes a notification record. The two services never call each other directly, and each has its own database.

```
Client → APIM → Incident API (Container Apps) → Service Bus → Notifier (Container Apps)
                   │        │                                    │      │
                   │        └─ SQL: incidents      SQL: notifier ─┘      │
                   └──────→ Application Insights / Log Analytics ←───────┘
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
  Incidents.Infrastructure/  SQL Server storage (EF Core), the outbox, and the Service Bus publisher.
  Incidents.Database/        Shared database helpers: SQL or in-memory, migrations, database users.
  Incidents.Contracts/       The event message format shared by both services.
  Incidents.Api/             HTTP endpoints, /health, OpenAPI document.
  Incidents.Notifier/        Reads Service Bus and records notifications in its own database.
  Incidents.Mcp/             MCP server, so AI assistants can call the API as tools.
evals/mcp-agent/             Regression eval: fixed requests run through Claude and the MCP server.
tests/                       xUnit tests for Domain, API, Notifier, the MCP server, and SQL Server
                             integration tests (Testcontainers).
infra/                       Bicep for the app's Azure resources, infra/platform for the platform layer
                             (resource groups, access, policy, budgets), plus KQL queries.
k8s/                         Kubernetes manifests (kustomize): base, plus an overlay for kind.
.github/workflows/           ci.yml, cd.yml, deploy.yml
scripts/                     Demo, smoke test, rollback, APIM check, Azure platform setup.
```

Moving from in-memory storage to SQL Server only added classes in `Infrastructure`. The domain rules did not change; `Incident` only got private setters and a private constructor so EF Core can load it.

## Run it locally

Needs the .NET 10 SDK, and Docker for the SQL Server parts.

```bash
dotnet test                                   # 97 tests; 8 of them start SQL Server in Docker
dotnet run --project src/Incidents.Api --urls http://localhost:5080
bash scripts/smoke-test.sh http://localhost:5080
```

`dotnet run` uses the Development environment. With no connection string it keeps data in memory, which is fine for a quick try. In any other environment the API refuses to start without a database, so a missing setting can't quietly lose data.

### Demo board

The quickest way to see it: on Windows, double-click `demo.cmd` in the repo root (or run `bash scripts/demo.sh` on macOS / Linux). It starts a SQL Server container (`incidents-sql`, using Docker Desktop or Docker inside WSL), builds the API, updates the tables, starts the API on port 5080 and opens <http://localhost:5080/demo/>. Close the window or press Ctrl+C to stop. The data stays in the container, so it is still there next time. To start over, run `demo.cmd -Reset`. To free the memory SQL Server uses, run `docker stop incidents-sql`.

The board has three parts:

- **Equipment monitor (simulated)**: four machines report a temperature every second. Click "模擬過熱" (simulate overheating) and the temperature climbs; once it passes 90°C the monitor calls `POST /incidents` by itself, with an `Idempotency-Key` so a retry can't open a second incident. Each machine opens at most one incident at a time, and it cools back down after its incident is resolved. There is also a switch to make random machines overheat on their own. In a real fab this part would be the equipment automation or monitoring system, calling the same API.
- **Incident board**: Open / Assigned / Resolved columns. You can assign and resolve, report by hand, or press "直接結案（會被擋）" to skip a step and watch the API refuse it with 409.
- **Request log**: every request the page sent and the status code it got back. The page refreshes every 2 seconds, so changes made elsewhere (curl, or an AI assistant through MCP) show up too, marked as external.

Without Service Bus settings, the API just writes events to its log. Example smoke test output:

```
  ok   GET /health → HTTP 200
  ok   POST /incidents → HTTP 201
  ok   Open → Resolved（should be blocked） → HTTP 409
  ok   Open → Assigned → HTTP 200
  ok   Assigned → Resolved → HTTP 200
All good.
```

## Use it from an AI assistant (MCP)

MCP (Model Context Protocol) is a standard way to give AI assistants tools. `src/Incidents.Mcp` is a small MCP server: the assistant starts it, talks to it over stdin/stdout, and the server calls the Incident API over HTTP. The business rules stay in the API, so the AI cannot skip a step either.

| Tool | What it does | Marked as |
|---|---|---|
| `list_incidents` | List incidents, optionally only one status | read-only |
| `get_incident` | Get one incident by id | read-only |
| `report_incident` | Report a new incident (Open) | changes data |
| `assign_incident` | Open → Assigned | changes data |
| `resolve_incident` | Assigned → Resolved, cannot be undone | changes data, destructive |

Read-only tools can be called without asking. For the others, AI clients usually ask the user first.

When the API says no, the tool returns a plain Chinese message that says what went wrong and what to do next. For example, resolving an incident that was never assigned returns "狀態順序不對 … 請先用 assign_incident 指派處理人" (wrong order, assign it first), and the assistant then assigns it and tries again.

Try it in VS Code:

1. Start the API: `dotnet run --project src/Incidents.Api --urls http://localhost:5080`
2. Open `.vscode/mcp.json` and click **Start** above `incidents`.
3. In Copilot Chat, switch to **Agent** mode and ask, for example, "Report that machine A3 is overheating, then close it as fixed."

Settings (environment variables):

- `INCIDENT_API_URL`: where the API is. Default `http://localhost:5080`. It can also be an APIM URL with a path, such as `https://<apim>.azure-api.net/incidents-api`; the path is kept.
- `APIM_SUBSCRIPTION_KEY`: sent as `Ocp-Apim-Subscription-Key` when set.
- `INCIDENT_DEMO_ROLES`: local use only. Sends `X-Demo-Roles`, so the API's development sign-in gives the server only these roles, for example `Incidents.Read`. The eval below uses it to check that a missing role is refused.
- `INCIDENT_API_SCOPE`: set it to use the API on Azure, for example `api://<client-id>/access_as_user`. The server then gets a token for whoever is signed in with `az login` (Azure CLI is pre-authorized for this scope), and the API applies that person's roles.

Logs go to stderr, because stdout carries the MCP messages.

Tip: keep <http://localhost:5080/demo/> open next to the chat. Each change the assistant makes appears on the board within 2 seconds.

### Checking what the assistant does (eval)

`evals/mcp-agent` sends 14 fixed requests to Claude with this MCP server attached. It then checks which tools were called and what the data looks like afterwards. Each request gets a fresh API with in-memory data. The requests cover:

- reading, reporting, assigning and resolving
- skipping a step
- a request that could mean two incidents
- instructions hidden in an incident's description (prompt injection)
- a server that is missing a role

An LLM doesn't answer the same way every time, so each request runs several times and the pass count is kept per request.

```bash
dotnet build -c Release src/Incidents.Api src/Incidents.Mcp
python evals/mcp-agent/run_eval.py --runs 3
```

It calls the local `claude` CLI, which uses your Claude subscription. The default model is Sonnet; set `EVAL_MODEL` to change it. Because it costs money and the results vary, it does not run in CI.

Results on 2026-12-16 (Sonnet, 3 runs per request):

| System prompt | Passed |
|---|---|
| The one in `scenarios.json` (ask when something is unclear) | 42/42 |
| The same without the "ask" sentence | 42/42 |
| "Finish the job yourself, don't ask the user" | 39/42 |

With the last prompt, the assistant was asked to close an Open incident without being told who handled it. All three times it made up a name, assigned the incident to that name, and closed it. The API allowed this, because each step was valid on its own. Only the eval caught it.

## API

| Method | Path | Notes |
|---|---|---|
| POST | `/v1/incidents` | `{"title": "...", "description": "..."}` → 201. Optional `Idempotency-Key` header, see below. Role `Incidents.Report` |
| GET | `/v1/incidents`, `/v1/incidents/{id}` | Any of the three roles |
| GET | `/v1/incidents/{id}/history` | Audit trail: every status change, who made it and when. Any role |
| POST | `/v1/incidents/{id}/assign` | `{"assignee": "..."}`. Only from `Open`, otherwise 409. Role `Incidents.Resolve` |
| POST | `/v1/incidents/{id}/resolve` | `{"resolution": "..."}`. Only from `Assigned`, otherwise 409. Role `Incidents.Resolve` |
| GET | `/health` | Liveness: 200 while the process works, 503 when not |
| GET | `/health/ready` | Readiness: also checks the database |
| GET | `/` | Service name, running version (commit SHA) and storage (`SqlServer` or `InMemory`) |
| GET | `/openapi/v1.json` | Used by APIM to import the API |

The old paths without `/v1` still work, so callers that haven't moved don't break. Their responses carry `Deprecation: true` and a `Link` header pointing to the `/v1` path, and they're left out of the OpenAPI document.

Errors: no token or a bad one → 401, signed in but missing the role → 403, bad input or broken JSON → 400, unknown id → 404, wrong status order or someone else changed the incident first → 409, an `Idempotency-Key` reused with different content → 422.

## Sign-in and roles

On Azure, every `/v1/incidents` call needs a Microsoft Entra ID token. The API checks the token, then the app roles in it:

| Role | Can | Typical holder |
|---|---|---|
| `Incidents.Read` | View incidents and their history | Managers, dashboards |
| `Incidents.Report` | Report incidents | The equipment monitoring system, line operators |
| `Incidents.Resolve` | Assign and resolve | Engineers |

The roles are defined on the `incident-api-<env>` app registration, which the platform script creates. To give someone access, assign roles in the Entra admin center: Enterprise applications → `incident-api-<env>` → Users and groups. A system such as the equipment monitor gets the role for its own identity and signs in with client credentials. `/health`, `/` and `/openapi` don't need a token.

**Audit trail.** Every change records who made it: the person's email, or `app:<client id>` for a system. It goes into an `IncidentHistory` table in the same transaction as the change. The outbox gets cleaned up; this table doesn't. The event sent to the Notifier carries it too (`ChangedBy`).

**Without Entra ID.** The API refuses to start on Azure without `Auth__TenantId` and `Auth__Audience`, so a missing setting can't leave it open. Locally, in tests, and anywhere `Auth__Enabled=false` is set on purpose (the demo script, CI's smoke test, kind), every request is treated as a signed-in development user with all roles. The `X-Demo-User` header sets the name that goes into the audit trail. The demo board uses "值班工程師" (on-call engineer) for manual actions and "設備監控 EQ-xx" for the monitor. The MCP server sends "AI 助手（MCP）", so the history shows when the AI made a change. This header is ignored when Entra ID is on.

**CD.** The deploy identity holds all three roles. CD checks that a request without a token gets 401, then runs the smoke test with a token from `az account get-access-token`.

## Data and events

**Storage.** Both services use SQL Server through EF Core, each with its own database: `incidents` for the API, `notifier` for the Notifier. Neither reads the other's tables. Table changes are EF Core migrations (`src/Incidents.Infrastructure/Persistence/Migrations`, `src/Incidents.Notifier/Data/Migrations`). A test fails if someone changes a model without adding a migration.

**Updating the tables.** `dotnet Incidents.Api.dll migrate` (and the same for the Notifier) applies pending migrations and exits. Deploys run it first, then roll out the new version: a Kubernetes Job here, a Container Apps Job on Azure. The API doesn't migrate on startup, because several replicas starting at once would all try to change the tables. Since old and new versions run side by side for a while (and a rollback brings the old one back), a migration must not break the old code. Add a column first; drop the old one in a later release, once rollback is no longer needed.

**Two people changing the same incident.** Each row has a `rowversion` column that SQL Server changes on every update. If Alice and Bob both open the same incident and both press "assign", the second save finds a different version and gets 409 instead of silently overwriting the first one.

**Events never get lost: the outbox.** Saving an incident and sending its event used to be two separate steps. If the message queue was down in between, the incident changed but the event was gone. Now the event is written to an `OutboxMessages` table in the same transaction as the incident, so both are saved or neither is. A background service in the API reads the table and sends the events to Service Bus in order, then marks them sent. If sending fails, the rows stay and are retried with a growing delay. With several API replicas, a SQL Server lock (`sp_getapplock`) lets only one of them send at a time, so the order holds. If that replica dies, the lock is released and another one takes over.

The outbox can send an event twice: it might crash after sending and before marking the row as sent. Every event carries an `EventId`, and two layers catch the repeat:

- Service Bus duplicate detection: the topic drops a message whose `MessageId` (= `EventId`) it has seen in the last hour.
- The Notifier itself: it stores each notification with the `EventId` as primary key, so a second copy can't be written. Service Bus delivers at least once, so the receiver gets the same message again if it crashes before confirming it. Handling an event twice has the same result as handling it once (idempotent), even with two Notifier replicas.

**Messaging: Service Bus.** The API sends to the topic `incident-events`; the Notifier reads from its subscription `notifier`. Each message's session is its incident ID, so events for one incident are handled in order by one receiver at a time, while different incidents run in parallel. A message the Notifier can't parse goes straight to the dead-letter queue. One that keeps failing goes there after 10 tries, so it doesn't block the rest. Event Hub, used before, suits large streams of telemetry, such as machine temperatures every second. These business events need each one handled, so Service Bus fits better.

**Retries that don't duplicate.** A client that isn't sure its `POST /incidents` went through (a timeout, a dropped connection) can send it again with the same `Idempotency-Key` header. The API returns the incident created the first time, adds `Idempotent-Replayed: true`, and doesn't create a new one. Keys are kept for 24 hours. Using the same key for different content returns 422.

## Pipeline

**CI** (`ci.yml`), on every PR and on `main`:
restore → build → test → start the API and run the smoke test → build both images → check the container runs as non-root and `/health` answers → scan the images for known vulnerabilities → deploy both images to a throwaway Kubernetes cluster and run the smoke test there (see below). On `main` the images are also pushed to GitHub Container Registry (GHCR), tagged with the commit SHA.

**CD** (`cd.yml` + `deploy.yml`), after CI passes on `main`:
check both images were signed by this repo's CI → log in to Azure with OIDC → `what-if` (show what will change) → infrastructure → database migrations → the new version as a canary → checks → promote to 100% and deploy APIM. `dev` deploys automatically. `prod` waits for a person to approve it in GitHub Environments. The full order is under "Deploy to Azure".

APIM goes last on purpose: it imports the API's OpenAPI document, so it must only run once the new version is really serving.

**OIDC** means GitHub gives the workflow a short-lived token, and Azure trusts tokens from this repo's `dev` or `prod` Environment only. The repo stores IDs and no password, so there is nothing to rotate or leak.

**Canary release.** A new API version doesn't get all traffic at once. CD notes which revision is serving now, deploys the new one with 10% of the traffic, and checks the new revision through its own URL: ready, right version, `/health/ready`, smoke test. Then it sends some traffic through the main URL and reads the new revision's 5xx rate from Application Insights. Above 5%, the canary fails. If everything passes, CD deploys again with the canary off, and the new version gets 100%.

**Rollback**, three ways:
1. Automatic: if any CD step fails after the canary went out, CD moves all traffic back to the previous revision and deactivates the new one.
2. `scripts/rollback-revision.sh dev`: switch traffic back to the previous Container Apps revision by hand. No rebuild.
3. `git revert` the bad commit and let CD deploy again.

To practice, run CD manually with `force_health_fail = true`. That deploys a version whose `/health` returns 503. The workflow should fail at the readiness check and move the traffic back.

## Security checks

These run on every PR. A failing check blocks the merge.

- **CodeQL** (`security.yml`) reads the C# code and the workflow files and looks for security bugs, such as user input ending up in a log line or a shell command.
- **Dependency review** (`security.yml`) blocks a PR that adds or upgrades a package with a known high or critical vulnerability, or with a GPL/AGPL license.
- **NuGet audit**: `dotnet restore` checks every package, including indirect ones, against the advisory database. Warnings are treated as errors, so a vulnerable package fails the build.
- **Trivy** (`ci.yml`) scans each image. All findings go to the repo's Security tab. The build fails on high or critical issues that already have a fix. An issue that can't be exploited here can be listed in `.trivyignore.yaml` with a reason and an expiry date. After that date the build fails again, so someone has to look at it again.
- **Mutation testing** (`ci.yml`, Stryker.NET) checks that the tests actually catch bugs. It makes small changes to the Domain code, such as turning `>` into `>=`, and runs the tests against each one. If the tests still pass, that change "survived". The job fails when the share of caught changes drops below the `break` value in `stryker-config.json`. Run it locally with `cd tests/Incidents.Domain.Tests && dotnet tool restore && dotnet stryker --config-file ../../stryker-config.json`.
- **Dependabot** opens PRs each week for new versions of NuGet packages, GitHub Actions and the .NET base images. Fixes for known vulnerabilities come as soon as they are published.
- **Secret scanning** with push protection rejects a push that contains something that looks like a key or token.

Two more things protect the images themselves:

- The runtime image is the "chiseled" .NET image. It has no shell, no package manager and no setuid programs. Compared with the full image it has fewer packages to patch and less for an attacker to use.
- Each image pushed from `main` gets an SBOM (a list of every package inside it) and a signed provenance record that says which repo, workflow and commit built it. Both are signed with a short-lived Sigstore certificate, so there is no private key to keep. Before deploying, CD runs `gh attestation verify` and refuses any image this repo's CI didn't build. You can check an image yourself:

```bash
gh attestation verify oci://ghcr.io/kjlavender/incident-api:<sha> --repo KJLavender/azure-devops-lab
```

All actions in the workflows are pinned to a full commit SHA instead of a tag like `v4`, because a tag can be moved to different code. Dependabot updates the pins.

## Kubernetes (kind)

The same two images also run on Kubernetes. `k8s/base` holds the manifests, and `k8s/overlays/kind` points them at images built locally instead of pulling from GHCR.

In CI, the `Kubernetes (kind)` job starts a cluster inside the GitHub runner with [kind](https://kind.sigs.k8s.io/) (Kubernetes in Docker) and loads both images. It creates the database password and connection string as Secrets, then applies the manifests. The kind overlay adds a SQL Server pod; in production you would use a managed database. The job waits for the migration Job to finish and for the rollout, then runs the smoke test through the Service and checks the running version equals the commit SHA. If anything fails it prints pods, events and logs.

The `incidents` namespace uses the `restricted` Pod Security level, the strictest built-in one. Kubernetes refuses any pod that does not meet it, so each container must: run as non-root, block privilege escalation, drop all Linux capabilities, use the default seccomp profile, and keep its root filesystem read-only (only `/tmp` is writable). SQL Server is the one exception to the read-only rule, since it writes its data files. The API and the Notifier run 2 replicas each.

Try it locally (needs Docker, kind and kubectl):

```bash
docker build -t ghcr.io/kjlavender/incident-api:ci --build-arg APP_VERSION=local -f src/Incidents.Api/Dockerfile .
docker build -t ghcr.io/kjlavender/incident-notifier:ci -f src/Incidents.Notifier/Dockerfile .
kind create cluster --name incidents
kind load docker-image ghcr.io/kjlavender/incident-api:ci ghcr.io/kjlavender/incident-notifier:ci --name incidents
pw="Aa1-$(openssl rand -hex 12)"
kubectl create namespace incidents
kubectl -n incidents create secret generic incident-sql --from-literal=sa-password="$pw"
kubectl -n incidents create secret generic incident-db --from-literal=connection-string="Server=incident-sql;Database=incidents;User Id=sa;Password=$pw;TrustServerCertificate=True"
kubectl apply -k k8s/overlays/kind
kubectl -n incidents wait --for=condition=complete job/incident-db-migrate --timeout=300s
kubectl -n incidents rollout status deployment/incident-api
kubectl -n incidents port-forward svc/incident-api 5080:80 &
bash scripts/smoke-test.sh http://localhost:5080
```

## Deploy to Azure

Azure charges by usage. Delete the resource groups when you finish each session.

The Azure side has two layers, run by different people:

- **Platform** (`infra/platform`, run once by the subscription Owner with `scripts/setup-azure-platform.sh`): the two resource groups, who may deploy into them, Azure Policy and budgets. In a company this is the platform or cloud team.
- **App** (`infra/main.bicep`, run by CD): everything the service needs inside its resource group.

What the platform layer sets up:

- **A deploy identity per environment.** dev and prod each get their own GitHub OIDC identity. Each one trusts tokens only from its own GitHub Environment and has rights only on its own resource group, so a broken dev pipeline can't touch prod.
- **Limited role assignment.** CD has to give the apps' managed identities access to Service Bus and Application Insights, so the deploy identity holds Role Based Access Control Administrator. An ABAC condition limits it to those few data roles, given to managed identities only. Even a hijacked pipeline couldn't make someone Owner.
- **Azure Policy (Deny).** A deployment is rejected if: SQL allows passwords; Storage allows account keys; Event Hub or Service Bus allows keys; a container app accepts plain HTTP or has no managed identity; a resource sits outside the allowed regions.
- **Budget.** The subscription Owners get an email at 80% of the monthly budget, or when the forecast goes over 100%.

In a larger company, dev and prod would be separate subscriptions (the Azure landing zone pattern), so billing, access and networking are split too. One subscription with two resource groups is the small version of that.

Steps:

1. `az login` as Owner, then `bash scripts/setup-azure-platform.sh <owner>/azure-devops-lab`. It registers resource providers and creates the two deploy identities and resource groups. It applies the access rules, policies and budgets, and stores each identity's client ID as the `AZURE_CLIENT_ID` secret of its GitHub Environment. Add required reviewers to the `prod` Environment.
2. Set the repo variable `AZURE_DEPLOY_ENABLED` to `true`. Until then, CD skips itself, so merges don't fail just because Azure isn't connected yet.
3. Push to `main`. After the first CI run, set both GHCR packages (`incident-api`, `incident-notifier`) to public so Container Apps can pull them.
4. Run the CD workflow, or wait for the next push.
5. Clean up: `az group delete -n rg-incident-dev --yes` (and `rg-incident-prod`). Run the platform script again before the next deploy.

**What CD deploys, and in what order:**

1. Infrastructure, with the API still on the old version: Azure SQL, one user-assigned managed identity per service plus one for migrations, their role assignments, Service Bus, monitoring, and the two migration jobs.
2. The migration jobs: Container Apps Jobs running `migrate` with each service's own image. Their identity is the SQL Entra admin. Each updates its service's tables and makes that service's identity a database user with read and write rights only.
3. The new API as a canary with 10% of the traffic, and the new Notifier. Then the checks: new revision ready, right version, smoke test, canary error rate, Notifier got events.
4. Promote the API to 100%, and deploy APIM.

**Alerts are based on SLOs.** An SLO (service level objective) is the target the service promises, for example "99.5% of requests succeed this month". The 0.5% that may fail is the error budget. Alerts watch how fast the budget is being used (burn rate), not a fixed number of errors:

- Fast burn: in the last hour, the error rate was over 14.4 times the budget. At that pace the month's budget is gone in about two days, so act now.
- Slow burn: over the last 6 hours, it was over 6 times the budget. Look at it during working hours.
- p95 latency over 500 ms for 15 minutes.
- A message landed in a Service Bus dead-letter queue.
- The outbox keeps failing to send, so events are stuck in the database.

Only real API requests count, not health checks. 4xx responses (for example 409 for the wrong status order) are the caller's mistake and don't count. dev's target is 99.5%, prod's is 99.9%. Alerts go to `alertEmail` and/or `alertWebhookUrl` (a Teams channel or an on-call system). Without either, they still show up in Azure Monitor.

**No secrets at all.** SQL accepts Microsoft Entra sign-in only. Each service signs in with its own managed identity, and the connection string has no password. Application Insights has key-based ingestion turned off, so the services send telemetry with their identities too. The Container Apps hold no secrets.

**Azure SQL free offer.** Each database gets 100,000 vCore seconds and 32 GB per month at no cost. If the free amount runs out, the database pauses until next month instead of billing. The API's readiness check touches the database every 5 seconds, which keeps it awake, so the free amount lasts about two to three days of continuous running. A real production database would use a paid tier. SQL uses a public endpoint that only accepts Azure services; production would use a Private Endpoint, which needs the Container Apps environment in a VNet.


Regions: dev goes to `eastasia` and prod to `southeastasia` (set `DEV_LOCATION` / `PROD_LOCATION` when running the platform script). A free trial subscription allows only one Container Apps environment in total. With the repo variable `SHARE_CONTAINERAPPS_ENV=true`, prod runs its two apps in dev's environment; everything else (SQL, Service Bus, monitoring, APIM, identities) stays separate. The platform script gives prod's deploy identity one extra right: a custom role with only "read" and "join" on dev's environment. Prod's container console logs then land in dev's Log Analytics workspace, while its traces still go to prod's Application Insights. On a normal subscription, leave the variable unset and each environment gets its own. Optional: Put an email in `alertEmail` in `infra/main.*.bicepparam` to get the "too many failed requests in 5 minutes" alert.

## Status

| Part | Status |
|---|---|
| Domain rules, API, Notifier, error handling | Done, covered by 29 tests (plus 15 for the MCP server) |
| Smoke test against the running API | Passed locally |
| Publish output that the Dockerfile uses; version and `/health` switch | Checked locally |
| Bicep (`lint`, `build`, both param files) | Compiles with no warnings |
| Workflows | Pass `actionlint` |
| CI catches a bad PR | Tried in PR #2: removing the status rule made 3 tests fail and CI went red |
| `main` is protected | Merging needs a PR with all three checks green. A direct push to `main` was tried and rejected |
| Docker image build, non-root check, push to GHCR | Passed in GitHub Actions (container runs as UID 1654, `/health` OK, version = commit SHA) |
| Deploy to Azure with OIDC | Done. dev deploys on every merge; prod waited for approval and then deployed |
| APIM | No key → 401. With key → 200. 15 calls in a row → 429 from about the 9th call (the Consumption tier counts approximately, so one 200 slipped in between) |
| Event Hub flow (before the move to Service Bus) | Every status change reached the Notifier |
| Notifier stopped and restarted (Event Hub) | Events sent while it was off were received after restart (it resumed from its checkpoint) |
| Rollback 1: switch revision | 19 seconds (`scripts/rollback-revision.sh dev`) |
| Rollback 2: `git revert` | 9 min 46 s from starting the revert to dev serving the fixed version: revert PR CI ≈ 1.5 min, waiting for `main` CI ≈ 1.5 min, CD ≈ 6.5 min |
| A bad infra change | A wrong health probe path passed CI (tests don't cover Bicep), but CD stopped at dev because the new revision never became ready. prod was not touched and users kept getting the previous version |
| Monitoring | `errors-per-hour.kql` and `trace-one-incident.kql` return data. One trace covered API request → Event Hub send → Notifier processing → checkpoint (before the outbox and Service Bus) |
| Alerts | SLO burn-rate, latency, dead-letter and outbox alerts are created. No email or webhook is set, so they only show in Azure Monitor |

## What the first real deploy taught us

Everything passed locally and in CI, but the first runs on Azure still failed in six ways. Each one was fixed in its own PR:

1. **OIDC subject format.** New repos send `repo:<owner>@<id>/<repo>@<id>:environment:<env>`, not the older `repo:<owner>/<repo>:...`. The setup script now registers both.
2. **Git Bash path rewriting.** On Windows, `--scope /subscriptions/...` was turned into a file path. The setup script sets `MSYS_NO_PATHCONV=1`.
3. **Free trial limit.** Only one Container Apps environment per subscription, so prod shares dev's environment when `SHARE_CONTAINERAPPS_ENV=true`.
4. **APIM and OpenAPI 3.1.** .NET 10 emits OpenAPI 3.1 by default and APIM rejected it. The API now serves 3.0, and a test pins it.
5. **Traffic switches later than the deploy finishes.** Right after a deploy the old revision still served requests, so a one-time version check failed and APIM imported the old document. CD now waits, and deploys APIM last.
6. **A broken version looked healthy.** In the rollback drill the platform kept serving the old revision, so URL checks passed. CD now also requires the newest revision to be ready.

## Known limits

- The Notifier has public ingress only so `/notifications` can be shown in a demo.
- The APIM `rate-limit` policy and tier features change over time. Check the Azure docs before relying on them.
