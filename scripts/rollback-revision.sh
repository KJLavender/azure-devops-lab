#!/usr/bin/env bash
# 退版方法 1：不重新部署，直接把 Container App 的流量切回上一個 revision（版本）。
# 用法：scripts/rollback-revision.sh dev            # 切回上一個 revision
#       scripts/rollback-revision.sh dev <revision> # 切到指定的 revision
set -euo pipefail

ENV="${1:?usage: rollback-revision.sh <dev|prod> [revision-name]}"
RG="rg-incident-$ENV"
APP="incident-$ENV-api"

echo "Revisions of $APP (newest first):"
az containerapp revision list -g "$RG" -n "$APP" \
  --query "sort_by(@, &properties.createdTime)[::-1].{name:name, created:properties.createdTime, active:properties.active, traffic:properties.trafficWeight, health:properties.healthState}" \
  -o table

TARGET="${2:-}"
if [[ -z "$TARGET" ]]; then
  # 上一個 = 依建立時間排序的倒數第二個
  TARGET=$(az containerapp revision list -g "$RG" -n "$APP" \
    --query "sort_by(@, &properties.createdTime)[-2].name" -o tsv)
fi
[[ -n "$TARGET" ]] || { echo "No previous revision found."; exit 1; }

echo "Switching 100% traffic to $TARGET ..."
start=$(date +%s)
# 舊版本如果已經停用就先啟用；本來就是啟用狀態時 az 會報錯，略過即可
if [[ "$(az containerapp revision show -g "$RG" -n "$APP" --revision "$TARGET" --query properties.active -o tsv)" != "true" ]]; then
  az containerapp revision activate -g "$RG" -n "$APP" --revision "$TARGET" -o none
fi
az containerapp ingress traffic set -g "$RG" -n "$APP" --revision-weight "$TARGET=100" -o none

URL="https://$(az containerapp show -g "$RG" -n "$APP" --query properties.configuration.ingress.fqdn -o tsv)"
for i in $(seq 1 30); do curl -sf "$URL/health" > /dev/null && break; sleep 5; done
echo "Now serving: $(curl -s "$URL/")"
echo "Rollback took $(( $(date +%s) - start )) seconds."
echo "注意：下一次 CD 部署會把流量切回最新的 revision。"
