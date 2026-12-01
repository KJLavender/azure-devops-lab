#!/usr/bin/env bash
# 對一個已經跑起來的 Incident API 走一遍完整流程，任何一步不對就失敗（exit 1）。
# 用法：scripts/smoke-test.sh http://localhost:5080
#       scripts/smoke-test.sh https://<apim>.azure-api.net/incidents-api "<subscription-key>"
set -euo pipefail

BASE="${1:?usage: smoke-test.sh <base-url> [apim-subscription-key]}"
KEY="${2:-}"
HDR=(-H "Content-Type: application/json")
[[ -n "$KEY" ]] && HDR+=(-H "Ocp-Apim-Subscription-Key: $KEY")

# JSON 從 stdin 傳進 curl，Windows 上中文才不會被轉成 cp950。
post() { curl -s -o /tmp/smoke.json -w "%{http_code}" -X POST "${HDR[@]}" --data-binary @- "$BASE$1"; }
check() { if [[ "$2" == "$3" ]]; then echo "  ok   $1 → HTTP $2"; else echo "  FAIL $1 → HTTP $2 (expected $3)"; cat /tmp/smoke.json; echo; exit 1; fi; }
field() { sed -E "s/.*\"$1\":\"([^\"]*)\".*/\1/" /tmp/smoke.json; }

echo "Smoke test: $BASE"

code=$(curl -s -o /tmp/smoke.json -w "%{http_code}" "${HDR[@]}" "$BASE/health")
check "GET /health" "$code" 200

code=$(post /incidents <<'JSON'
{"title":"機台 A3 溫度過高","description":"超過 90 度"}
JSON
)
check "POST /incidents" "$code" 201
id=$(field id)
[[ "$(field status)" == "Open" ]] || { echo "  FAIL status should be Open"; exit 1; }
echo "       id = $id, title = $(field title)"

code=$(post "/incidents/$id/resolve" <<<'{"resolution":"直接結案"}')
check "Open → Resolved（應該被擋）" "$code" 409

code=$(post "/incidents/$id/assign" <<<'{"assignee":"Alice"}')
check "Open → Assigned" "$code" 200

code=$(post "/incidents/$id/resolve" <<<'{"resolution":"更換風扇"}')
check "Assigned → Resolved" "$code" 200
[[ "$(field status)" == "Resolved" ]] || { echo "  FAIL status should be Resolved"; exit 1; }

echo "All good."
