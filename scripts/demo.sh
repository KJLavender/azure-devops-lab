#!/usr/bin/env bash
# 一鍵啟動 Demo（macOS / Linux）：準備 SQL Server → 建置 → 更新資料表 → 啟動 API → 打開看板。
# 用法：bash scripts/demo.sh [port] [--reset]，預設 5080。按 Ctrl+C 結束。
# 資料存在 SQL Server container 裡，下次啟動還在；加 --reset 會清空重來。需要 Docker。
set -euo pipefail

cd "$(dirname "$0")/.."
PORT=5080
RESET=false
for arg in "$@"; do
  case "$arg" in
    --reset) RESET=true ;;
    *) PORT="$arg" ;;
  esac
done
URL="http://localhost:$PORT"
SQL_NAME=incidents-sql
SQL_PORT=14333
STATE_DIR="${XDG_STATE_HOME:-$HOME/.local/state}/azure-devops-lab"
PASSWORD_FILE="$STATE_DIR/sql-password"

command -v docker >/dev/null && docker info >/dev/null 2>&1 || { echo "[錯誤] 找不到可以用的 Docker，請先啟動 Docker"; exit 1; }

exists=$(docker ps -a --filter "name=^${SQL_NAME}$" --format '{{.Names}}')
if [[ -n "$exists" && ( "$RESET" == true || ! -f "$PASSWORD_FILE" ) ]]; then
  echo "==> 刪掉舊的 SQL Server container"
  docker rm -f "$SQL_NAME" >/dev/null
  exists=""
fi
if [[ -z "$exists" ]]; then
  echo "==> 建立 SQL Server container（第一次要下載 image，大約 1～3 分鐘）"
  mkdir -p "$STATE_DIR"
  # 密碼隨機產生，只存在自己的使用者資料夾
  printf 'Aa1%s' "$(openssl rand -hex 12)" > "$PASSWORD_FILE"
  chmod 600 "$PASSWORD_FILE"
  docker run -d --name "$SQL_NAME" -e ACCEPT_EULA=Y -e "MSSQL_SA_PASSWORD=$(cat "$PASSWORD_FILE")" \
    -p "$SQL_PORT:1433" mcr.microsoft.com/mssql/server:2025-latest >/dev/null
else
  echo "==> 啟動 SQL Server container（之前的資料還在）"
  docker start "$SQL_NAME" >/dev/null
fi
# 本機 Demo 不用登入：API 用一個開發用的假身分，看板會用 X-Demo-User 告訴 API 是誰做的
export Auth__Enabled=false
export ConnectionStrings__Incidents="Server=127.0.0.1,$SQL_PORT;Database=incidents;User Id=sa;Password=$(cat "$PASSWORD_FILE");TrustServerCertificate=True"

echo "==> 建置 API（第一次會比較久）"
dotnet build src/Incidents.Api -c Release -nologo -v q
DLL=bin/Release/net10.0/Incidents.Api.dll

echo "==> 更新資料表（等 SQL Server 準備好）"
migrated=false
for _ in $(seq 1 18); do
  if (cd src/Incidents.Api && dotnet "$DLL" migrate >/dev/null 2>&1); then migrated=true; break; fi
  sleep 5
done
[[ "$migrated" == true ]] || { (cd src/Incidents.Api && dotnet "$DLL" migrate) || true; echo "[錯誤] 資料表更新失敗，可以試試 --reset"; exit 1; }

APP_VERSION="$(git rev-parse --short HEAD 2>/dev/null || echo local)"
export APP_VERSION
echo "==> 啟動 API：$URL（版本 $APP_VERSION）"
(cd src/Incidents.Api && exec dotnet "$DLL" --urls "$URL") &
API_PID=$!
trap 'kill "$API_PID" 2>/dev/null || true' EXIT INT TERM

for _ in $(seq 1 30); do
  curl -sf "$URL/health/ready" >/dev/null && break
  sleep 1
done
curl -sf "$URL/health/ready" >/dev/null || { echo "[錯誤] API 沒有在 30 秒內準備好"; exit 1; }

echo
echo "  看板：$URL/demo/"
echo "  資料存在 SQL Server（container：$SQL_NAME），關掉再開資料還在；想清空：bash scripts/demo.sh --reset"
echo "  讓 AI 操作：VS Code 打開 .vscode/mcp.json，按 incidents 上面的 Start"
echo "  結束：按 Ctrl+C"
echo
(command -v open >/dev/null && open "$URL/demo/") || (command -v xdg-open >/dev/null && xdg-open "$URL/demo/") || true
wait "$API_PID"
