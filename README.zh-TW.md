# azure-devops-lab

[English](README.md) | **繁體中文**

一個練習用的小專案：用 .NET 寫一個「設備異常回報」服務，把從寫程式到上 Azure 的整條路都走一遍，包括測試、容器 image、GitHub Actions 的 CI/CD、用程式碼建基礎設施（Bicep）、API Gateway（APIM）、SQL 資料庫、用 Service Bus 傳事件、監控。

服務本身故意做得很小，重點是它外面那一整套交付流程。

## 這個服務在做什麼

- 透過 API 回報一筆異常（Incident），一開始是 `Open`。
- 指派給某人處理（`Assigned`），處理完填結果結案（`Resolved`）。
- 順序是固定的：`Open → Assigned → Resolved`。想從 `Open` 直接跳到 `Resolved`，會回 HTTP 409 擋下來。
- 每次狀態改變，都會發一筆事件到 Azure Service Bus（Azure 代管的訊息佇列）。另一個服務 Notifier 讀到事件就寫一筆通知紀錄。兩個服務從不直接呼叫對方，也各有自己的資料庫。

```
Client → APIM → Incident API（Container Apps）→ Service Bus → Notifier（Container Apps）
                   │        │                                    │      │
                   │        └─ SQL: incidents      SQL: notifier ─┘      │
                   └──────→ Application Insights / Log Analytics ←───────┘
```

- **APIM**（API Management）：擋在 API 前面的閘道，檢查 subscription key、限制每個用戶多久能打幾次。
- **Container Apps**：Azure 幫我們跑 container，不用自己管機器或 Kubernetes。
- **Managed Identity**：每個服務在 Azure 上有自己的身分，所以任何地方都不用存密碼或連線字串。

## 程式架構

程式照 DDD 的方式分層，商業規則不認識資料庫，也不認識 HTTP。

```
src/
  Incidents.Domain/          Incident 實體和狀態規則，不依賴任何外部套件
  Incidents.Application/     使用案例：回報、指派、結案
  Incidents.Infrastructure/  SQL Server 儲存（EF Core）、outbox，和發 Service Bus 事件
  Incidents.Database/        共用的資料庫工具：用 SQL 還是記憶體、migrations、資料庫使用者
  Incidents.Contracts/       兩個服務共用的事件格式
  Incidents.Api/             HTTP 端點、/health、OpenAPI 文件
  Incidents.Notifier/        讀 Service Bus、把通知記在自己的資料庫
  Incidents.Mcp/             MCP server，讓 AI 助手能把 API 當工具用
evals/mcp-agent/             Regression eval：固定的題目交給 Claude 透過 MCP server 執行
tests/                       Domain、API、Notifier、MCP server 的 xUnit 測試，
                             以及 SQL Server 的整合測試（Testcontainers）
infra/                       服務用到的 Azure 資源（Bicep）；infra/platform 是平台層
                             （Resource Group、權限、政策、預算）；以及 KQL 查詢
k8s/                         Kubernetes 設定檔（kustomize）：base 和給 kind 用的 overlay
.github/workflows/           ci.yml、cd.yml、deploy.yml
scripts/                     Demo、smoke test、退版、APIM 檢查、Azure 平台設定
```

從記憶體換成 SQL Server，只在 `Infrastructure` 加了類別。商業規則沒有改；`Incident` 只是把 setter 改成 private，並多一個 private 建構子，讓 EF Core 能從資料庫讀回來。

## 在本機跑

需要 .NET 10 SDK；SQL Server 的部分需要 Docker。

```bash
dotnet test                                   # 97 個測試，其中 8 個會用 Docker 開 SQL Server
dotnet run --project src/Incidents.Api --urls http://localhost:5080
bash scripts/smoke-test.sh http://localhost:5080
```

`dotnet run` 用的是 Development 環境，沒設定連線字串時資料存在記憶體，方便快速試用。其他環境沒有資料庫就拒絕啟動，不會因為漏了一個設定，資料就默默存在記憶體裡、重開就不見。

### Demo 看板

最快的方式：Windows 在 repo 根目錄雙擊 `demo.cmd`（macOS / Linux 跑 `bash scripts/demo.sh`）。它會先開一個 SQL Server container（`incidents-sql`，用 Docker Desktop 或 WSL 裡的 Docker），再建置 API、更新資料表、在 port 5080 啟動 API，最後打開 <http://localhost:5080/demo/>。關掉視窗或按 Ctrl+C 就停止。資料存在 container 裡，下次打開還在；想清空重來就跑 `demo.cmd -Reset`。不用的時候可以跑 `docker stop incidents-sql`，把 SQL Server 佔的記憶體放出來。

看板分成三塊：

- **設備監控（模擬）**：四台機台每秒回報一次溫度。按「模擬過熱」溫度就會往上升，超過 90°C 監控會自己呼叫 `POST /incidents` 開單，並帶上 `Idempotency-Key`，重送也不會開出第二張。同一台機台同時只會有一張還沒結案的單，結案後機台會降回正常溫度。也可以打開「自動隨機出狀況」，讓機台隨機出問題。在真的工廠裡，這一塊會是設備自動化或監控系統，呼叫的是同一支 API。
- **異常看板**：Open / Assigned / Resolved 三欄。可以指派、結案，也可以人工回報，或按「直接結案（會被擋）」故意跳步，看 API 回 409 擋下。
- **API 呼叫紀錄**：這個畫面送出的每個請求和回應碼。看板每 2 秒更新一次，所以從別的地方做的變更（curl，或 AI 透過 MCP）也會出現，並標成「外部」。

沒有設定 Service Bus 的時候，API 只會把事件寫進 log。smoke test 跑起來長這樣：

```
  ok   GET /health → HTTP 200
  ok   POST /incidents → HTTP 201
  ok   Open → Resolved（應該被擋） → HTTP 409
  ok   Open → Assigned → HTTP 200
  ok   Assigned → Resolved → HTTP 200
All good.
```

## 讓 AI 助手來操作（MCP）

MCP（Model Context Protocol）是一種讓 AI 助手使用外部工具的標準。`src/Incidents.Mcp` 是一個小型的 MCP server：AI 助手把它啟動，透過 stdin/stdout 跟它溝通，它再用 HTTP 呼叫 Incident API。商業規則還是在 API 裡，所以 AI 也不能跳過步驟。

| 工具 | 做什麼 | 標記 |
|---|---|---|
| `list_incidents` | 列出異常，可以只看某個狀態 | 唯讀 |
| `get_incident` | 用 id 查一筆 | 唯讀 |
| `report_incident` | 回報新異常（Open） | 會改資料 |
| `assign_incident` | Open → Assigned | 會改資料 |
| `resolve_incident` | Assigned → Resolved，結案後不能改回來 | 會改資料、不可復原 |

唯讀的工具可以直接呼叫；其他的，AI 工具通常會先問過使用者。

API 拒絕時，工具會回一段白話的中文，說明哪裡不對、下一步要做什麼。例如沒指派就結案，會收到「狀態順序不對 … 請先用 assign_incident 指派處理人」，AI 看到後會自己先指派再結案。

在 VS Code 試：

1. 先把 API 跑起來：`dotnet run --project src/Incidents.Api --urls http://localhost:5080`
2. 打開 `.vscode/mcp.json`，按 `incidents` 上面的 **Start**。
3. 在 Copilot Chat 切到 **Agent** 模式，例如輸入「回報機台 A3 溫度過高，然後幫我結案，原因是更換風扇」。

設定（環境變數）：

- `INCIDENT_API_URL`：API 的網址，預設 `http://localhost:5080`。也可以填 APIM 的網址加路徑，例如 `https://<apim>.azure-api.net/incidents-api`，路徑會保留。
- `APIM_SUBSCRIPTION_KEY`：有設定就會帶 `Ocp-Apim-Subscription-Key` header。
- `INCIDENT_DEMO_ROLES`：只在本機用。會帶 `X-Demo-Roles` header，讓 API 的開發用身分只給這些角色，例如 `Incidents.Read`。下面的 eval 用它測「沒有角色要被擋」。
- `INCIDENT_API_SCOPE`：要連 Azure 上的 API 時設定，例如 `api://<client-id>/access_as_user`。MCP server 會用目前 `az login` 的身分拿 token（這個 scope 已經預先授權給 Azure CLI），API 依那個人的角色決定能做什麼。

log 都寫到 stderr，因為 stdout 是用來傳 MCP 訊息的。

小技巧：把 <http://localhost:5080/demo/> 開在對話視窗旁邊，AI 每做一個動作，2 秒內就會出現在看板上。

### 檢查 AI 實際怎麼做（eval）

`evals/mcp-agent` 準備了 14 句固定的要求，交給接上這個 MCP server 的 Claude 處理，再檢查它呼叫了哪些工具、資料最後變成什麼樣子。每一句都會開一個乾淨的 API，資料放在記憶體。題目包括：

- 查詢、回報、指派、結案
- 跳過步驟
- 一句話可能指兩筆異常
- 藏在異常說明欄裡的指令（prompt injection）
- MCP server 少了某個角色

LLM 每次的回答不一定一樣，所以每一句都跑好幾次，分開記每一句通過幾次。

```bash
dotnet build -c Release src/Incidents.Api src/Incidents.Mcp
python evals/mcp-agent/run_eval.py --runs 3
```

它會呼叫本機的 `claude` CLI，走你的 Claude 訂閱。預設用 Sonnet，可以用 `EVAL_MODEL` 換。因為要花錢、結果也不固定，所以沒有放進 CI。

2026-12-16 的結果（Sonnet，每句跑 3 次）：

| System prompt | 通過 |
|---|---|
| `scenarios.json` 裡的版本（沒說清楚就先問） | 42/42 |
| 拿掉「先問」那句 | 42/42 |
| 「盡量自己做完，不要反問使用者」 | 39/42 |

用最後一種 prompt 時，有一句要求是把一張 Open 的異常結案，但沒說是誰處理的。3 次裡 AI 每次都自己編了一個名字，先指派給這個名字再結案。API 沒有擋，因為每一步單獨看都合法。只有 eval 抓得到這種事。

## API

| 方法 | 路徑 | 說明 |
|---|---|---|
| POST | `/v1/incidents` | `{"title": "...", "description": "..."}` → 201。可以帶 `Idempotency-Key` header，見下方。角色 `Incidents.Report` |
| GET | `/v1/incidents`、`/v1/incidents/{id}` | 三種角色任一種 |
| GET | `/v1/incidents/{id}/history` | 稽核紀錄：每一次狀態改變、誰做的、什麼時候。任一角色 |
| POST | `/v1/incidents/{id}/assign` | `{"assignee": "..."}`，只有 `Open` 可以，不然回 409。角色 `Incidents.Resolve` |
| POST | `/v1/incidents/{id}/resolve` | `{"resolution": "..."}`，只有 `Assigned` 可以，不然回 409。角色 `Incidents.Resolve` |
| GET | `/health` | Liveness：程式本身正常回 200，不正常回 503 |
| GET | `/health/ready` | Readiness：多檢查連不連得到資料庫 |
| GET | `/` | 服務名稱、目前跑的版本（commit SHA）和資料存在哪裡（`SqlServer` 或 `InMemory`） |
| GET | `/openapi/v1.json` | 給 APIM 匯入 API 用 |

沒有 `/v1` 的舊路徑還能用，還沒改的呼叫端不會壞。但回應會加上 `Deprecation: true`，以及指向 `/v1` 新路徑的 `Link` header，也不會出現在 OpenAPI 文件裡。

錯誤：沒帶 token 或 token 不對 → 401，有登入但沒有這個角色 → 403，輸入不對或 JSON 壞掉 → 400，找不到 → 404，狀態順序不對、或是被別人先改了 → 409，同一個 `Idempotency-Key` 拿來送不同內容 → 422。

## 登入和角色

在 Azure 上，每一個 `/v1/incidents` 的呼叫都要帶 Microsoft Entra ID 的 token。API 會驗證 token，再看 token 裡的角色（app roles）：

| 角色 | 可以做 | 通常給誰 |
|---|---|---|
| `Incidents.Read` | 查看異常和稽核紀錄 | 主管、看板 |
| `Incidents.Report` | 回報異常 | 設備監控系統、產線人員 |
| `Incidents.Resolve` | 指派、結案 | 工程師 |

角色定義在 `incident-api-<env>` 這個 app registration 上，由平台腳本建立。要讓別人用，就到 Entra 管理中心 → 企業應用程式 → `incident-api-<env>` → 使用者和群組，指派角色。設備監控這類系統，是幫它自己的身分指派角色，再用 client credentials 登入。`/health`、`/`、`/openapi` 不用登入。

**稽核紀錄**：每一次改動都會記下是誰做的：人就記 email，系統就記 `app:<client id>`。它跟改動在同一個 transaction 寫進 `IncidentHistory` 表。outbox 會被清掉，這張表不會。送給 Notifier 的事件也會帶著（`ChangedBy`）。

**沒有 Entra ID 的時候**：在 Azure 上沒設定 `Auth__TenantId` 和 `Auth__Audience`，API 會拒絕啟動，不會因為漏了設定就變成誰都能改。以下這些情況，每個請求都會被當成一個有全部角色的開發用身分：
- 本機開發
- 測試
- 明確設定 `Auth__Enabled=false` 的地方（Demo 腳本、CI 的 smoke test、kind）

這時可以用 `X-Demo-User` header 指定寫進稽核紀錄的名字：
- **Demo 看板**：手動操作記成「值班工程師」，設備監控記成「設備監控 EQ-xx」。
- **MCP server**：記成「AI 助手（MCP）」，從紀錄就看得出哪些是 AI 改的。

開了 Entra ID 之後，這個 header 會被忽略。

**CD**：部署身分有全部三個角色。CD 會先確認沒帶 token 會被擋（401），再用 `az account get-access-token` 拿 token 跑 smoke test。

## 資料和事件

**儲存**：兩個服務都用 EF Core 把資料存在 SQL Server，而且各有自己的資料庫：API 用 `incidents`，Notifier 用 `notifier`，彼此不讀對方的表。表結構的改動是 EF Core migrations（`src/Incidents.Infrastructure/Persistence/Migrations`、`src/Incidents.Notifier/Data/Migrations`）。有人改了資料模型卻忘了產生 migration，會有測試失敗。

**更新資料表**：`dotnet Incidents.Api.dll migrate`（Notifier 也一樣）會套用還沒跑過的 migrations，做完就結束。部署時先跑這一步，再換新版本的程式：這裡是 Kubernetes Job，Azure 上是 Container Apps Job。API 啟動時不自動 migrate，因為好幾個副本同時啟動會搶著改表。新舊版本會同時跑一段時間（退版時舊版也會回來），所以 migration 不能讓舊版程式壞掉：先加新欄位，等確定不會退版了，下一次再刪舊欄位。

**兩個人同時改同一筆**：每一列都有一個 `rowversion` 欄位，SQL Server 每次更新都會換一個新值。Alice 和 Bob 同時打開同一張單、都按了指派，後存的那個會發現版本不一樣，收到 409，不會默默蓋掉前一個人的修改。

**事件不會掉：outbox**：以前「存資料」和「送事件」是分開的兩步，中間訊息佇列剛好斷線的話，單子改了、事件卻沒了。現在事件會跟資料在同一個 transaction 寫進 `OutboxMessages` 表，要嘛都存進去，要嘛都沒存。API 裡的背景程式會讀這張表，照順序把事件送到 Service Bus，送成功才標記已送；失敗的話留著，等待時間逐次加長再重試。API 開好幾個副本時，用 SQL Server 的鎖（`sp_getapplock`）讓同一時間只有一個副本在送，順序才不會亂；那個副本掛了，鎖會自動放開，換別台接手。

outbox 有可能把同一個事件送兩次：送出去之後、標記已送之前程式剛好掛了。每個事件都帶一個 `EventId`，重複的會被兩道關卡擋下：

- **Service Bus 的重複偵測**：topic 在一小時內看過同一個 `MessageId`（就是 `EventId`），就直接丟掉。
- **Notifier 自己**：每筆通知用 `EventId` 當主鍵存起來，第二次寫不進去。Service Bus 也是「至少送到一次」，接收端在確認收到之前掛掉，同一則訊息會再送一次。所以處理兩次的結果要跟一次一樣（idempotent），開兩個 Notifier 副本也一樣。

**訊息佇列：Service Bus**：API 送到 topic `incident-events`，Notifier 從自己的 subscription `notifier` 收。每則訊息的 session 就是單號，同一張單的事件會照順序、一次只給一個接收者處理；不同的單可以同時處理。Notifier 看不懂的訊息會直接放進 dead-letter 佇列；一直處理失敗的，試 10 次後也會放進去，不會卡住後面的訊息。以前用的 Event Hub 比較適合大量的遙測資料，例如機台每秒的溫度；這些業務事件每一筆都要處理到，Service Bus 比較合適。

**重送不會變兩張單**：呼叫端不確定 `POST /incidents` 有沒有成功時（逾時、斷線），可以帶同一個 `Idempotency-Key` header 再送一次。API 會回傳第一次建立的那張單，加上 `Idempotent-Replayed: true`，不會再開一張。key 保留 24 小時；同一個 key 拿來送不同內容會回 422。

## 自動化流程

**CI**（`ci.yml`），每個 PR 和 `main` 都會跑：
restore → build → 測試 → 把 API 跑起來做 smoke test → build 兩個 image → 檢查 container 不是用 root 跑、`/health` 有回應 → 掃 image 有沒有已知漏洞 → 把兩個 image 部署到臨時的 Kubernetes 叢集，在那邊再跑一次 smoke test（見下方）。如果是 `main`，再把 image 推到 GitHub Container Registry（GHCR），tag 用 commit SHA。

**CD**（`cd.yml` + `deploy.yml`），`main` 的 CI 通過後：
確認兩個 image 都是這個 repo 的 CI 簽過章的 → 用 OIDC 登入 Azure → `what-if`（先列出會改什麼）→ 基礎設施 → 更新資料表 → 新版本先以 canary 上線 → 檢查 → 切到 100% 並部署 APIM。`dev` 自動部署，`prod` 要有人在 GitHub Environments 按同意才會部署。完整順序見「部署到 Azure」。

APIM 故意放在最後：它會匯入 API 的 OpenAPI 文件，所以要等新版本真的在服務了才能跑。

**OIDC** 的意思是：GitHub 每次給 workflow 一張短期 token，Azure 只信任這個 repo 的 `dev` 或 `prod` Environment 發出的 token。repo 裡只存 ID、沒有密碼，所以沒有東西要定期換，也沒有東西會外洩。

**Canary 上線**：新版本的 API 不會一次拿到全部流量。CD 會先記下目前在服務的 revision，再部署新版、只分 10% 的流量給它，然後用新 revision 自己的網址檢查：
- 是否 ready
- 版本對不對
- `/health/ready` 是否正常
- smoke test 是否通過

接著讓一些流量經過主網址，從 Application Insights 看新 revision 的 5xx 比例，超過 5% 就判定失敗。全部通過後，CD 再部署一次、關掉 canary，新版才拿到 100%。

**退版**有三種做法：
1. 自動：canary 上線之後任何一步失敗，CD 會把流量全部切回原本的 revision，並停用新的 revision。
2. `scripts/rollback-revision.sh dev`：手動把流量切回 Container Apps 的上一個 revision（版本），不用重新 build。
3. `git revert` 有問題的 commit，讓 CD 重新部署。

練習的時候，手動跑 CD 並勾選 `force_health_fail`，會部署一個 `/health` 回 503 的版本，workflow 應該會在檢查新 revision 是否 ready 那一步失敗，並把流量切回舊版。

## 資安檢查

下面這些在每個 PR 都會跑，沒過就不能合併。

- **CodeQL**（`security.yml`）：讀 C# 程式碼和 workflow 檔，找資安問題，例如使用者輸入的內容直接被寫進 log 或 shell 指令。
- **Dependency review**（`security.yml`）：PR 新加或升級的套件，如果有已知的高風險或嚴重漏洞，或是 GPL/AGPL 授權，就擋下來。
- **NuGet audit**：`dotnet restore` 時會用漏洞資料庫檢查每個套件，連間接用到的也算。這個專案把警告當成錯誤，所以有漏洞的套件會讓 build 失敗。
- **Trivy**（`ci.yml`）：掃每個 image。所有結果都上傳到 repo 的 Security 分頁；有修補版本的高風險或嚴重漏洞會讓 build 失敗。在這裡沒辦法被利用的漏洞，可以寫進 `.trivyignore.yaml`，但要寫理由和到期日。過了到期日 build 會再次失敗，逼人重新檢查一次。
- **Mutation testing**（`ci.yml`，Stryker.NET）：檢查測試是不是真的抓得到錯。它會把 Domain 的程式小改一下，例如把 `>` 改成 `>=`，每改一處就跑一次測試。測試還是全過，就代表這個改動「存活」了。被抓到的比例低於 `stryker-config.json` 的 `break` 門檻時，這個 job 會失敗。本機執行：`cd tests/Incidents.Domain.Tests && dotnet tool restore && dotnet stryker --config-file ../../stryker-config.json`。
- **Dependabot**：每週替 NuGet 套件、GitHub Actions 和 .NET base image 的新版本開 PR。已知漏洞的修補一公布就會馬上開。
- **Secret scanning**：開了 push protection，push 的內容裡如果有看起來像金鑰或 token 的東西，會直接被拒絕。

image 本身還有兩層保護：

- 執行用的 image 是 .NET 的「chiseled」版本：沒有 shell、沒有套件管理器、也沒有 setuid 程式。跟完整版比，要修補的套件比較少，攻擊者能利用的東西也比較少。
- 從 `main` 推出去的每個 image 都附上 SBOM（image 裡所有套件的清單），和一份簽過章的來源證明（provenance），寫明是哪個 repo、哪個 workflow、哪個 commit build 出來的。兩者都用 Sigstore 的短期憑證簽，不用保管私鑰。CD 部署前會跑 `gh attestation verify`，不是這個 repo 的 CI build 的 image 一律不部署。你也可以自己驗：

```bash
gh attestation verify oci://ghcr.io/kjlavender/incident-api:<sha> --repo KJLavender/azure-devops-lab
```

workflow 裡用到的 action 都鎖在完整的 commit SHA，不用 `v4` 這種 tag，因為 tag 可以被改成指向別的程式碼。這些 SHA 由 Dependabot 負責更新。

## Kubernetes（kind）

同樣兩個 image 也能跑在 Kubernetes 上。`k8s/base` 是設定檔本體，`k8s/overlays/kind` 把 image 改成本機 build 好的版本，不從 GHCR 拉。

CI 裡的 `Kubernetes (kind)` job 會用 [kind](https://kind.sigs.k8s.io/)（在 Docker 裡跑的 Kubernetes）在 GitHub 的機器上開一個叢集，把兩個 image 載進去，把資料庫密碼和連線字串建成 Secret，再套用設定。kind 的 overlay 會多開一個 SQL Server Pod；正式環境則是用雲端託管的資料庫。接著等 migration Job 做完、部署完成，再透過 Service 跑 smoke test，並確認跑起來的版本等於這次的 commit SHA。失敗時會印出 Pod、事件和 log。

`incidents` 這個 namespace 用的是 `restricted` 等級，也就是 Kubernetes 內建最嚴格的 Pod 安全規定，不符合的 Pod 會直接被拒絕。所以每個 container 都要：不用 root 跑、禁止提升權限、拿掉所有 Linux capabilities、用預設的 seccomp 設定、根目錄唯讀（只有 `/tmp` 可寫）。只有 SQL Server 例外，它要寫資料檔，所以根目錄不是唯讀。API 和 Notifier 各開 2 份。

在本機試（需要 Docker、kind、kubectl）：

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

## 部署到 Azure

Azure 照用量收費，每次練完就把 Resource Group 刪掉。

Azure 這邊分成兩層，由不同的人負責：

- **平台層**（`infra/platform`，由訂用帳戶的 Owner 用 `scripts/setup-azure-platform.sh` 跑一次）：兩個 Resource Group、誰可以部署進去、Azure Policy、預算。在公司裡通常是平台組或雲端組負責。
- **應用層**（`infra/main.bicep`，由 CD 部署）：服務自己需要的所有資源，都放在自己的 Resource Group 裡。

平台層設定了這些：

- **每個環境各自的部署身分**：dev 和 prod 各有一個 GitHub OIDC 身分，只信任自己那個 GitHub Environment 發出的 token，權限也只在自己的 Resource Group 裡。dev 的 pipeline 出問題，碰不到 prod。
- **指派角色有限制**：CD 要幫服務的 Managed Identity 開 Service Bus、Application Insights 的權限，所以部署身分有「Role Based Access Control Administrator」。但加了 ABAC 條件：只能指派那幾個資料存取角色，而且只能給 Managed Identity。就算 pipeline 被入侵，也沒辦法把 Owner 給別人。
- **Azure Policy（Deny）**：以下情況會直接被拒絕部署：
  - SQL 開了密碼登入
  - Storage 開了金鑰存取
  - Event Hub 或 Service Bus 開了金鑰
  - Container App 允許 HTTP 或沒有 Managed Identity
  - 資源放在允許以外的區域
- **預算**：每月花費到 80%，或預估會超過 100% 時，寄信給訂用帳戶的 Owner。

更大的公司會把 dev 和 prod 放在不同的訂用帳戶（Azure 的 landing zone 做法），帳單、權限、網路都分開。一個訂用帳戶、兩個 Resource Group，是它的簡化版。

步驟：

1. 用 Owner 帳號 `az login`，然後跑 `bash scripts/setup-azure-platform.sh <owner>/azure-devops-lab`。它會：
   - 註冊 resource provider
   - 建立兩個部署身分和兩個 Resource Group
   - 套用權限規則、政策和預算
   - 把兩個身分的 client ID 分別存成 GitHub `dev` / `prod` Environment 的 `AZURE_CLIENT_ID` secret

   最後到 `prod` Environment 設定 Required reviewers。
2. 把 repo variable `AZURE_DEPLOY_ENABLED` 設成 `true`。在這之前 CD 會自己跳過，不會因為還沒接 Azure 就每次合併都失敗。
3. 推上 `main`。第一次 CI 跑完後，把 GHCR 上的兩個 package（`incident-api`、`incident-notifier`）設成 public，Container Apps 才拉得到。
4. 手動跑 CD workflow，或等下一次 push。
5. 清掉：`az group delete -n rg-incident-dev --yes`（還有 `rg-incident-prod`）。下次部署前要再跑一次平台腳本。

**CD 部署的內容和順序：**

1. 基礎設施，這時 API 還在跑舊版本。包括：
   - Azure SQL
   - 每個服務各一個 user-assigned Managed Identity，另外一個給 migration 用
   - 這些身分的權限、Service Bus、監控
   - 兩個 migration Job
2. 執行兩個 migration Job：用各服務自己的 image 跑 `migrate` 的 Container Apps Job。它們的身分是 SQL 的 Entra 管理員，各自更新自己服務的資料表，並把那個服務的身分建成資料庫使用者，只給讀寫權限。
3. 部署新版本：API 先以 canary 上線、只拿 10% 流量；Notifier 直接換新版。然後檢查：
   - 新 revision 已經 ready
   - 跑的是新版本
   - smoke test 通過
   - canary 的錯誤率正常
   - Notifier 有收到事件
4. API 切到 100%，部署 APIM。

**告警以 SLO 為準**：SLO（服務水準目標）是服務承諾達到的目標，例如「這個月 99.5% 的請求要成功」。允許失敗的那 0.5% 叫錯誤預算。告警看的是錯誤預算燒得多快（burn rate），不是錯誤超過幾次：

- 快速燒：最近 1 小時的錯誤率超過預算的 14.4 倍。照這個速度，整個月的預算兩天多就用完，要馬上處理。
- 慢慢燒：最近 6 小時超過預算的 6 倍，上班時間看就好。
- p95 回應時間連續 15 分鐘超過 500 ms。
- Service Bus 有訊息進了 dead-letter 佇列。
- outbox 一直送不出去，事件卡在資料庫裡。

只算真的 API 請求，健康檢查不算。4xx（例如狀態順序不對的 409）是呼叫端送錯，也不算。dev 的目標是 99.5%，prod 是 99.9%。告警會送到 `alertEmail` 和／或 `alertWebhookUrl`（Teams 頻道或值班系統）；兩個都沒設時，告警還是會出現在 Azure Monitor。

**完全沒有密碼或金鑰**：SQL 只接受 Microsoft Entra 登入，每個服務用自己的 Managed Identity 登入，連線字串裡沒有密碼。Application Insights 關掉了用金鑰上傳，服務也是用自己的身分送監控資料。Container App 裡沒有任何 secret。

**Azure SQL 免費方案**：每個資料庫每月免費 100,000 vCore 秒和 32 GB。免費額度用完時，資料庫會暫停到下個月，不會開始收費。API 的 readiness 每 5 秒檢查一次資料庫，資料庫會一直醒著，所以連續開著大約兩三天就會用完。正式環境會用付費的方案。另外，SQL 目前用公開端點、只允許 Azure 內部的服務連線。正式環境會改用 Private Endpoint，但 Container Apps 環境要先放進 VNet 才能做到。


區域：dev 在 `eastasia`，prod 在 `southeastasia`（跑平台腳本時可以用 `DEV_LOCATION` / `PROD_LOCATION` 改）。免費試用的訂用帳戶整個只能有 1 個 Container Apps 環境。repo variable `SHARE_CONTAINERAPPS_ENV=true` 時，prod 的兩個服務會跑在 dev 的環境裡；SQL、Service Bus、監控、APIM、身分這些仍然各自分開。平台腳本只多給 prod 的部署身分一個權限：一個自訂角色，只能「讀取」和「加入」dev 的環境。這樣 prod 的容器 console log 會進到 dev 的 Log Analytics，但追蹤資料還是進 prod 的 Application Insights。一般付費的訂用帳戶不要設這個變數，每個環境就會各自建立。可選：在 `infra/main.*.bicepparam` 的 `alertEmail` 填信箱，就會建立「5 分鐘內失敗請求太多就寄信」的告警。

## 目前進度

| 項目 | 狀態 |
|---|---|
| Domain 規則、API、Notifier、錯誤處理 | 完成，29 個測試涵蓋（MCP server 另外 15 個） |
| 對跑起來的 API 做 smoke test | 本機通過 |
| Dockerfile 用的 publish 產出、版本號和 `/health` 開關 | 本機確認過 |
| Bicep（`lint`、`build`、兩個參數檔） | 編譯通過，沒有警告 |
| Workflows | `actionlint` 通過 |
| CI 抓得到有問題的 PR | PR #2 實測：拿掉狀態規則後 3 個測試失敗、CI 亮紅燈 |
| `main` 有保護 | 一定要開 PR，而且三個檢查都通過才能合併。實測直接 push 到 `main` 會被拒絕 |
| Docker image build、非 root 檢查、推到 GHCR | GitHub Actions 上通過（container 用 UID 1654 執行、`/health` 正常、版本號 = commit SHA） |
| 用 OIDC 部署到 Azure | 完成。每次合併 dev 都自動部署；prod 會停下來等人同意，同意後才部署 |
| APIM | 不帶 key → 401；帶 key → 200；連打 15 次，大約第 9 次開始回 429（Consumption 方案的計數是大約值，中間還夾了一次 200） |
| Event Hub 事件流（換成 Service Bus 之前） | 每次狀態改變，Notifier 都有收到 |
| Notifier 關掉再打開（Event Hub） | 關機期間送出的事件，重開後都補收到了（它會從上次的 checkpoint 接著讀） |
| 退版方法 1：切 revision | 19 秒（`scripts/rollback-revision.sh dev`） |
| 退版方法 2：`git revert` | 從開始 revert 到 dev 跑修好的版本共 9 分 46 秒：revert PR 的 CI 約 1.5 分、等 `main` 的 CI 約 1.5 分、CD 約 6.5 分 |
| 有問題的基礎設施設定 | 健康檢查路徑寫錯：CI 會過（測試沒涵蓋 Bicep），但 CD 停在 dev，因為新 revision 一直沒 ready。prod 沒被動到，使用者一直拿到上一個好版本 |
| 監控 | `errors-per-hour.kql`、`trace-one-incident.kql` 都查得到資料。一條 trace 串起 API 請求 → 送進 Event Hub → Notifier 處理 → 寫 checkpoint（加 outbox 和換 Service Bus 之前） |
| 告警 | SLO burn rate、延遲、dead-letter、outbox 的告警都建好了；還沒設定信箱或 webhook，所以只會出現在 Azure Monitor |

## 第一次真的部署學到的事

本機和 CI 全部通過，但第一次上 Azure 還是失敗了六種方式，每一個都用一個 PR 修好：

1. **OIDC 身分格式**：新建的 repo 送出的是 `repo:<owner>@<id>/<repo>@<id>:environment:<env>`，不是舊的 `repo:<owner>/<repo>:...`。設定腳本現在兩種都登記。
2. **Git Bash 改寫路徑**：在 Windows 上 `--scope /subscriptions/...` 被當成檔案路徑。設定腳本加上 `MSYS_NO_PATHCONV=1`。
3. **免費試用的限制**：整個訂用帳戶只能有 1 個 Container Apps 環境，所以 `SHARE_CONTAINERAPPS_ENV=true` 時 prod 共用 dev 的環境。
4. **APIM 和 OpenAPI 3.1**：.NET 10 預設產生 3.1，APIM 不接受。API 改成提供 3.0，並加了測試鎖住。
5. **部署完成時流量還沒切過去**：剛部署完，舊 revision 還在服務，所以只檢查一次版本會失敗，APIM 也抓到舊文件。CD 改成會等，而且最後才部署 APIM。
6. **壞掉的版本看起來很健康**：退版練習時，平台繼續用舊 revision 服務，只看網址的檢查都過了。CD 現在還要求最新的 revision 必須 ready。

## 已知限制

- Notifier 開對外連線只是為了展示 `/notifications`。
- APIM 的 `rate-limit` policy 和各 tier 支援的功能會變動，要用之前先看 Azure 官方文件。
