#!/usr/bin/env bash
# 第 5 天：建立讓 GitHub Actions 用 OIDC 登入 Azure 的身分。只需要跑一次。
# 用法：scripts/setup-azure-oidc.sh <github-owner>/<repo>
# 需要：已經 az login，而且你對這個 subscription 有 Owner 權限。
set -euo pipefail
# Windows 的 Git Bash 會把 /subscriptions/... 當成檔案路徑改寫，關掉這個行為
export MSYS_NO_PATHCONV=1

REPO="${1:?usage: setup-azure-oidc.sh <owner>/<repo>}"
NAME="github-azure-devops-lab"
SUB_ID=$(az account show --query id -o tsv | tr -d '\r')
TENANT_ID=$(az account show --query tenantId -o tsv | tr -d '\r')

# 可以重跑：已經有同名的 App 就沿用，不再新建
APP_ID=$(az ad app list --display-name "$NAME" --query "[0].appId" -o tsv | tr -d '\r')
if [[ -z "$APP_ID" ]]; then
  echo "Creating app registration $NAME ..."
  APP_ID=$(az ad app create --display-name "$NAME" --query appId -o tsv | tr -d '\r')
else
  echo "Reusing app registration $NAME ($APP_ID)"
fi
az ad sp create --id "$APP_ID" -o none 2>/dev/null || true

# 只信任這個 repo 的 dev / prod 兩個 GitHub Environment 發出的 token
EXISTING=$(az ad app federated-credential list --id "$APP_ID" --query "[].name" -o tsv | tr -d '\r')
for ENV in dev prod; do
  grep -qx "github-$ENV" <<<"$EXISTING" && continue
  az ad app federated-credential create --id "$APP_ID" --parameters "{
    \"name\": \"github-$ENV\",
    \"issuer\": \"https://token.actions.githubusercontent.com\",
    \"subject\": \"repo:$REPO:environment:$ENV\",
    \"audiences\": [\"api://AzureADTokenExchange\"]
  }" -o none
done

# CD 要能建立資源（Contributor），也要能幫 Container Apps 設定 Event Hub / Storage 權限
# （Role Based Access Control Administrator）。
# 每天會刪掉整個 Resource Group，所以權限給在 subscription 層級；
# 正式環境建議再加上條件，限制只能指派需要的那幾個角色。
for ROLE in "Contributor" "Role Based Access Control Administrator"; do
  az role assignment create --assignee "$APP_ID" --role "$ROLE" --scope "/subscriptions/$SUB_ID" -o none
done

cat <<EOF

完成。到 GitHub repo → Settings → Secrets and variables → Actions 加上這三個 secret
（都不是密碼，只是 ID）：

  AZURE_CLIENT_ID       = $APP_ID
  AZURE_TENANT_ID       = $TENANT_ID
  AZURE_SUBSCRIPTION_ID = $SUB_ID

再到 Settings → Environments 建立 dev 和 prod，prod 勾選 Required reviewers。
EOF
