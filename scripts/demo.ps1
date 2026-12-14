# 一鍵啟動 Demo（Windows）：準備 SQL Server → 建置 → 更新資料表 → 啟動 API → 打開看板。
# 用法：雙擊 repo 根目錄的 demo.cmd，或在 PowerShell 執行 scripts\demo.ps1 [-Port 5080] [-NoBrowser] [-Reset]
# 結束：關掉這個視窗，或按 Ctrl+C。資料存在 SQL Server container 裡，下次啟動還在；加 -Reset 會清空重來。
param([int]$Port = 5080, [switch]$NoBrowser, [switch]$Reset)

# 用 Continue：PowerShell 5.1 在 Stop 模式下，外部程式（docker、wsl）只要往 stderr 寫字就會被當成錯誤中斷。
# 每個外部程式都改看 $LASTEXITCODE 判斷成功與否。
$ErrorActionPreference = "Continue"
$repo = Split-Path -Parent $PSScriptRoot
$apiDir = Join-Path $repo "src\Incidents.Api"
$url = "http://localhost:$Port"
$sqlName = "incidents-sql"
$sqlPort = 14333
$sqlImage = "mcr.microsoft.com/mssql/server:2025-latest"
# 本機 SQL Server 的密碼：第一次啟動時隨機產生，存在使用者自己的資料夾，不放進 repo
$stateDir = Join-Path $env:LOCALAPPDATA "azure-devops-lab"
$passwordFile = Join-Path $stateDir "sql-password.txt"

function Write-Step($text) { Write-Host "`n>> $text" -ForegroundColor Cyan }
function Stop-WithError($text) { Write-Host "`n[錯誤] $text" -ForegroundColor Red; exit 1 }

# 1. 找一個有 .NET 10 SDK 的 dotnet（系統安裝的，或裝在使用者資料夾的）
Write-Step "檢查 .NET 10 SDK"
$dotnet = $null
$candidates = @((Get-Command dotnet -ErrorAction SilentlyContinue).Source, (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"))
foreach ($c in $candidates) {
    if ($c -and (Test-Path $c) -and ((& $c --list-sdks) -match "^10\.")) { $dotnet = $c; break }
}
if (-not $dotnet) { Stop-WithError "找不到 .NET 10 SDK。請到 https://dotnet.microsoft.com/download 安裝 .NET 10 SDK。" }
$env:DOTNET_ROOT = Split-Path $dotnet
Write-Host "  使用 $dotnet"

# 2. 找 Docker：先找 Docker Desktop，沒開的話改用 WSL 裡的 Docker
Write-Step "檢查 Docker"
$script:dockerCmd = $null
$dockerExe = (Get-Command docker -ErrorAction SilentlyContinue).Source
if (-not $dockerExe -and (Test-Path "C:\Program Files\Docker\Docker\resources\bin\docker.exe")) {
    $dockerExe = "C:\Program Files\Docker\Docker\resources\bin\docker.exe"
}
if ($dockerExe) {
    & $dockerExe info *> $null
    if ($LASTEXITCODE -eq 0) { $script:dockerCmd = @($dockerExe); Write-Host "  使用 Docker Desktop" }
}
if (-not $script:dockerCmd -and (Get-Command wsl -ErrorAction SilentlyContinue)) {
    wsl docker info *> $null
    if ($LASTEXITCODE -eq 0) { $script:dockerCmd = @("wsl", "docker"); Write-Host "  使用 WSL 裡的 Docker" }
}
if (-not $script:dockerCmd) { Stop-WithError "找不到可以用的 Docker。請先打開 Docker Desktop，等它顯示 running 後再執行一次。" }
function Invoke-Docker {
    $exe = $script:dockerCmd[0]
    $pre = @($script:dockerCmd | Select-Object -Skip 1)
    & $exe @pre @args
}

# 3. SQL Server container：已經有就直接啟動（資料還在），沒有就建一個
$exists = (Invoke-Docker ps -a --filter "name=^$sqlName$" --format "{{.Names}}") -eq $sqlName
if ($Reset -and $exists) {
    Write-Step "清空資料：刪掉舊的 SQL Server container"
    Invoke-Docker rm -f $sqlName | Out-Null
    $exists = $false
}
if ($exists -and -not (Test-Path $passwordFile)) {
    Write-Step "找不到之前的密碼，重新建立 SQL Server container"
    Invoke-Docker rm -f $sqlName | Out-Null
    $exists = $false
}
if (-not $exists) {
    Write-Step "建立 SQL Server container（第一次要下載 image，大約 1～3 分鐘）"
    # 只用英文字母和數字（避免特殊字元在 WSL 指令裡被誤解），三種字元都有，符合 SQL Server 的密碼規則
    $chars = [char[]]"abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789"
    $password = "Aa1" + (-join (1..21 | ForEach-Object { $chars | Get-Random }))
    New-Item -ItemType Directory -Force $stateDir | Out-Null
    Set-Content -Path $passwordFile -Value $password -NoNewline -Encoding ascii
    Invoke-Docker run -d --name $sqlName -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=$password" `
        -p "${sqlPort}:1433" $sqlImage | Out-Null
    if ($LASTEXITCODE -ne 0) { Stop-WithError "SQL Server container 建立失敗，請看上面的訊息。" }
} else {
    Write-Step "啟動 SQL Server container（之前的資料還在）"
    Invoke-Docker start $sqlName | Out-Null
}
$password = (Get-Content $passwordFile -Raw).Trim()
# 本機用 sa 帳號比較簡單；雲端是用 Managed Identity 登入 Azure SQL，沒有密碼。
# 用 127.0.0.1 不用 localhost：localhost 會先試 IPv6，WSL 的 Docker 只轉 IPv4，會卡很久才失敗
# 本機 Demo 不用登入：API 用一個開發用的假身分，看板會用 X-Demo-User 告訴 API 是誰做的
$env:Auth__Enabled = "false"
$env:ConnectionStrings__Incidents = "Server=127.0.0.1,$sqlPort;Database=incidents;User Id=sa;Password=$password;TrustServerCertificate=True"

# 4. 如果之前的 API 還開著，先關掉
$listening = Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue | Select-Object -First 1
if ($listening) {
    $proc = Get-Process -Id $listening.OwningProcess -ErrorAction SilentlyContinue
    if ($proc -and $proc.ProcessName -in @("Incidents.Api", "dotnet")) {
        Write-Step "關掉之前開著的 API（PID $($proc.Id)）"
        Stop-Process -Id $proc.Id -Force
        Start-Sleep -Seconds 1
    } else {
        Stop-WithError "port $Port 被 $($proc.ProcessName) 佔用。請先關掉它，或改用其他 port：scripts\demo.ps1 -Port 5090"
    }
}

# 5. 建置
Write-Step "建置 API（第一次會比較久）"
& $dotnet build $apiDir -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { Stop-WithError "建置失敗，請看上面的錯誤訊息。" }
$dll = Join-Path $apiDir "bin\Release\net10.0\Incidents.Api.dll"

# 6. 更新資料表（migrations）。SQL Server 剛啟動時還連不上，最多等 90 秒
Write-Step "更新資料表（等 SQL Server 準備好）"
$migrated = $false
for ($i = 0; $i -lt 18; $i++) {
    Push-Location $apiDir
    try { & $dotnet $dll migrate *> $null } finally { Pop-Location }
    if ($LASTEXITCODE -eq 0) { $migrated = $true; break }
    Start-Sleep -Seconds 5
}
if (-not $migrated) {
    Push-Location $apiDir
    try { & $dotnet $dll migrate } finally { Pop-Location }
    Stop-WithError "資料表更新失敗。可以試試 demo.cmd -Reset 重建資料庫。"
}
Write-Host "  資料表已經是最新版"

# 7. 啟動。版本號用目前的 commit，看板右上角會顯示
$env:APP_VERSION = "local"
try { $sha = git -C $repo rev-parse --short HEAD 2>$null; if ($sha) { $env:APP_VERSION = $sha } } catch { }
Write-Step "啟動 API：$url（版本 $env:APP_VERSION）"
$api = Start-Process -FilePath $dotnet -ArgumentList "`"$dll`" --urls $url" `
    -WorkingDirectory $apiDir -NoNewWindow -PassThru

try {
    # 8. 等 /health/ready 回 200（程式起來了、也連得到資料庫）
    $ready = $false
    for ($i = 0; $i -lt 30 -and -not $api.HasExited; $i++) {
        try { if ((Invoke-WebRequest "$url/health/ready" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200) { $ready = $true; break } } catch { }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { Stop-WithError "API 沒有在 30 秒內準備好，請看上面的訊息。" }

    # 9. 打開看板
    if (-not $NoBrowser) { Start-Process "$url/demo/" }
    Write-Host ""
    Write-Host "==================================================" -ForegroundColor Green
    Write-Host "  看板已打開：$url/demo/" -ForegroundColor Green
    Write-Host "  資料存在 SQL Server（container：$sqlName），關掉再開資料還在" -ForegroundColor Green
    Write-Host "  想清空資料：demo.cmd -Reset" -ForegroundColor Green
    Write-Host "  讓 AI 操作：VS Code 打開 .vscode\mcp.json，按 incidents 上面的 Start" -ForegroundColor Green
    Write-Host "  結束：關掉這個視窗，或按 Ctrl+C" -ForegroundColor Green
    Write-Host "==================================================" -ForegroundColor Green
    Write-Host ""
    Wait-Process -Id $api.Id
}
finally {
    if (-not $api.HasExited) { Stop-Process -Id $api.Id -Force -ErrorAction SilentlyContinue }
}
