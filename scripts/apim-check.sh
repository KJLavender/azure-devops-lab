#!/usr/bin/env bash
# 第 8 天的驗收：不帶 key 會被拒絕、打太快會被限流。
# 用法：scripts/apim-check.sh <dev|prod>
set -euo pipefail

ENV="${1:?usage: apim-check.sh <dev|prod>}"
RG="rg-incident-$ENV"
APIM=$(az apim list -g "$RG" --query "[0].name" -o tsv)
[[ -n "$APIM" ]] || { echo "No APIM in $RG (deployApim=false?)"; exit 1; }

GATEWAY=$(az apim show -g "$RG" -n "$APIM" --query gatewayUrl -o tsv)
BASE="$GATEWAY/incidents-api"
SUB_ID=$(az account show --query id -o tsv)
KEY=$(az rest --method post \
  --url "https://management.azure.com/subscriptions/$SUB_ID/resourceGroups/$RG/providers/Microsoft.ApiManagement/service/$APIM/subscriptions/demo/listSecrets?api-version=2023-09-01-preview" \
  --query primaryKey -o tsv)

echo "1) 不帶 key："
code=$(curl -s -o /dev/null -w "%{http_code}" "$BASE/health")
echo "   HTTP $code（預期 401）"

echo "2) 帶 key："
code=$(curl -s -o /dev/null -w "%{http_code}" -H "Ocp-Apim-Subscription-Key: $KEY" "$BASE/health")
echo "   HTTP $code（預期 200）"

echo "3) 連打 15 次（限流是每分鐘 10 次）："
for i in $(seq 1 15); do
  printf "%s " "$(curl -s -o /dev/null -w "%{http_code}" -H "Ocp-Apim-Subscription-Key: $KEY" "$BASE/health")"
done
echo
echo "   預期後面幾次是 429"
