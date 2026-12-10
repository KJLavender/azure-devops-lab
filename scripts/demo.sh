#!/usr/bin/env bash
# 一鍵啟動 Demo（macOS / Linux）：建置 → 啟動 API → 等它準備好 → 打開看板。
# 用法：bash scripts/demo.sh [port]，預設 5080。按 Ctrl+C 結束。
set -euo pipefail

cd "$(dirname "$0")/.."
PORT="${1:-5080}"
URL="http://localhost:$PORT"

echo "==> 建置 API（第一次會比較久）"
dotnet build src/Incidents.Api -c Release -nologo -v q

APP_VERSION="$(git rev-parse --short HEAD 2>/dev/null || echo local)"
export APP_VERSION
echo "==> 啟動 API：$URL（版本 $APP_VERSION）"
(cd src/Incidents.Api && exec dotnet bin/Release/net10.0/Incidents.Api.dll --urls "$URL") &
API_PID=$!
trap 'kill "$API_PID" 2>/dev/null || true' EXIT INT TERM

for _ in $(seq 1 30); do
  curl -sf "$URL/health" >/dev/null && break
  sleep 1
done
curl -sf "$URL/health" >/dev/null || { echo "[錯誤] API 沒有在 30 秒內啟動"; exit 1; }

echo
echo "  看板：$URL/demo/"
echo "  讓 AI 操作：VS Code 打開 .vscode/mcp.json，按 incidents 上面的 Start"
echo "  結束：按 Ctrl+C"
echo
(command -v open >/dev/null && open "$URL/demo/") || (command -v xdg-open >/dev/null && xdg-open "$URL/demo/") || true
wait "$API_PID"
