# 一鍵啟動 Demo（Windows）：建置 → 啟動 API → 等它準備好 → 打開看板。
# 用法：雙擊 repo 根目錄的 demo.cmd，或在 PowerShell 執行 scripts\demo.ps1 [-Port 5080] [-NoBrowser]
# 結束：關掉這個視窗，或按 Ctrl+C。資料存在記憶體，每次啟動都是乾淨的。
param([int]$Port = 5080, [switch]$NoBrowser)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$apiDir = Join-Path $repo "src\Incidents.Api"
$url = "http://localhost:$Port"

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

# 2. 如果之前的 API 還開著，先關掉，讓資料從乾淨的狀態開始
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

# 3. 建置
Write-Step "建置 API（第一次會比較久）"
& $dotnet build $apiDir -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { Stop-WithError "建置失敗，請看上面的錯誤訊息。" }

# 4. 啟動。版本號用目前的 commit，看板右上角會顯示
$env:APP_VERSION = "local"
try { $sha = git -C $repo rev-parse --short HEAD 2>$null; if ($sha) { $env:APP_VERSION = $sha } } catch { }
Write-Step "啟動 API：$url（版本 $env:APP_VERSION）"
$dll = Join-Path $apiDir "bin\Release\net10.0\Incidents.Api.dll"
$api = Start-Process -FilePath $dotnet -ArgumentList "`"$dll`" --urls $url" `
    -WorkingDirectory $apiDir -NoNewWindow -PassThru

try {
    # 5. 等 /health 回 200
    $ready = $false
    for ($i = 0; $i -lt 30 -and -not $api.HasExited; $i++) {
        try { if ((Invoke-WebRequest "$url/health" -UseBasicParsing -TimeoutSec 2).StatusCode -eq 200) { $ready = $true; break } } catch { }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { Stop-WithError "API 沒有在 30 秒內啟動，請看上面的訊息。" }

    # 6. 打開看板
    if (-not $NoBrowser) { Start-Process "$url/demo/" }
    Write-Host ""
    Write-Host "==================================================" -ForegroundColor Green
    Write-Host "  看板已打開：$url/demo/" -ForegroundColor Green
    Write-Host "  讓 AI 操作：VS Code 打開 .vscode\mcp.json，按 incidents 上面的 Start" -ForegroundColor Green
    Write-Host "  結束：關掉這個視窗，或按 Ctrl+C" -ForegroundColor Green
    Write-Host "==================================================" -ForegroundColor Green
    Write-Host ""
    Wait-Process -Id $api.Id
}
finally {
    if (-not $api.HasExited) { Stop-Process -Id $api.Id -Force -ErrorAction SilentlyContinue }
}
