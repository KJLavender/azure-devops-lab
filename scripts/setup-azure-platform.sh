#!/usr/bin/env bash
# 平台設定：由訂用帳戶的 Owner 跑一次（之後要改權限、政策、預算時再跑，可以重複跑）。
# 用法：scripts/setup-azure-platform.sh <github-owner>/<repo>
# 需要：az login（Owner 權限）、gh（登入過，可以設定 repo 的 secret）。
#
# 做的事：
#   1. 註冊會用到的 Azure resource provider（部署身分只有 RG 權限，沒辦法自己註冊）
#   2. dev、prod 各建一個 GitHub OIDC 部署身分，各自只信任自己那個 GitHub Environment
#   3. 部署 infra/platform/main.bicep：Resource Group、權限、Azure Policy、預算
#   4. 把兩個部署身分的 client ID 存到 GitHub 對應 Environment 的 AZURE_CLIENT_ID，
#      API 的 Application ID URI 存成 API_AUDIENCE
#   另外：API 的 app registration（角色 Incidents.Read / Report / Resolve），
#   並把角色指派給部署身分（跑 smoke test 用）和執行這個腳本的人
set -euo pipefail
export MSYS_NO_PATHCONV=1   # Windows 的 Git Bash 不要改寫 /subscriptions/... 這種路徑

REPO="${1:?usage: setup-azure-platform.sh <owner>/<repo>}"
DEV_LOCATION="${DEV_LOCATION:-eastasia}"
PROD_LOCATION="${PROD_LOCATION:-southeastasia}"
SUB_ID=$(az account show --query id -o tsv | tr -d '\r')
TENANT_ID=$(az account show --query tenantId -o tsv | tr -d '\r')
cd "$(dirname "$0")/.."

echo "==> 1. 註冊 resource providers"
for p in Microsoft.App Microsoft.Sql Microsoft.EventHub Microsoft.ServiceBus Microsoft.Storage \
         Microsoft.OperationalInsights Microsoft.Insights Microsoft.ManagedIdentity \
         Microsoft.ApiManagement Microsoft.Consumption Microsoft.PolicyInsights; do
  az provider register -n "$p" -o none
done

# GitHub 的 token 身分（subject）有兩種格式，兩種都登記：
#   舊：repo:<owner>/<repo>:environment:<env>
#   新：repo:<owner>@<owner-id>/<repo>@<repo-id>:environment:<env>（新建的 repo 會用這種）
OWNER="${REPO%%/*}"; NAME_ONLY="${REPO##*/}"
OWNER_ID=$(gh api "repos/$REPO" --jq .owner.id)
REPO_ID=$(gh api "repos/$REPO" --jq .id)
IDS_PREFIX="repo:$OWNER@$OWNER_ID/$NAME_ONLY@$REPO_ID"

# 建立（或沿用）一個環境的部署身分，印出 "<appId> <service principal object id>"
deployer() { # <env>
  local env="$1" name="github-azure-devops-lab-$1" app_id existing
  app_id=$(az ad app list --display-name "$name" --query "[0].appId" -o tsv | tr -d '\r')
  [[ -n "$app_id" ]] || app_id=$(az ad app create --display-name "$name" --query appId -o tsv | tr -d '\r')
  az ad sp show --id "$app_id" -o none 2>/dev/null || az ad sp create --id "$app_id" -o none
  existing=$(az ad app federated-credential list --id "$app_id" --query "[].name" -o tsv | tr -d '\r')
  for pair in "github-$env|repo:$REPO:environment:$env" "github-$env-ids|$IDS_PREFIX:environment:$env"; do
    local cred="${pair%%|*}" subject="${pair#*|}"
    grep -qx "$cred" <<<"$existing" && continue
    az ad app federated-credential create --id "$app_id" -o none --parameters "{
      \"name\": \"$cred\", \"issuer\": \"https://token.actions.githubusercontent.com\",
      \"subject\": \"$subject\", \"audiences\": [\"api://AzureADTokenExchange\"] }"
  done
  echo "$app_id $(az ad sp show --id "$app_id" --query id -o tsv | tr -d '\r')"
}

echo "==> 2. 部署身分（dev、prod 各一個）"
read -r DEV_APP DEV_SP < <(deployer dev)
read -r PROD_APP PROD_SP < <(deployer prod)
echo "  dev:  $DEV_APP"
echo "  prod: $PROD_APP"

# API 的 app registration：定義角色（app roles），並讓 Azure CLI 可以幫使用者拿 token（本機用 MCP 連雲端時）
# 角色和 scope 的 ID 固定，重跑時才會更新同一個，不會多出新的
ROLE_READ=4c2bb5a1-6f0e-4d3b-9a51-1c0e7d1a0001
ROLE_REPORT=4c2bb5a1-6f0e-4d3b-9a51-1c0e7d1a0002
ROLE_RESOLVE=4c2bb5a1-6f0e-4d3b-9a51-1c0e7d1a0003
SCOPE_USER=4c2bb5a1-6f0e-4d3b-9a51-1c0e7d1a0010
AZURE_CLI=04b07795-8ddb-461a-bbee-02f9e1bf7b46
GRAPH=https://graph.microsoft.com/v1.0

role_json() { # <id> <value> <description>
  printf '{"id":"%s","value":"%s","displayName":"%s","description":"%s","allowedMemberTypes":["User","Application"],"isEnabled":true}' "$1" "$2" "$2" "$3"
}

# 建立（或更新）一個環境的 API app registration，印出 "<appId> <service principal object id>"
api_app() { # <env>
  local name="incident-api-$1" app_id object_id roles scope
  app_id=$(az ad app list --display-name "$name" --query "[0].appId" -o tsv | tr -d '\r')
  [[ -n "$app_id" ]] || app_id=$(az ad app create --display-name "$name" --sign-in-audience AzureADMyOrg --query appId -o tsv | tr -d '\r')
  object_id=$(az ad app show --id "$app_id" --query id -o tsv | tr -d '\r')
  roles="[$(role_json $ROLE_READ Incidents.Read 'View incidents'),$(role_json $ROLE_REPORT Incidents.Report 'Report incidents'),$(role_json $ROLE_RESOLVE Incidents.Resolve 'Assign and resolve incidents')]"
  scope='{"id":"'$SCOPE_USER'","value":"access_as_user","type":"User","isEnabled":true,"adminConsentDisplayName":"Use the Incident API","adminConsentDescription":"Call the Incident API as the signed-in user","userConsentDisplayName":"Use the Incident API","userConsentDescription":"Call the Incident API as you"}'
  # 先建角色和 scope，再預先授權 Azure CLI（要指向已經存在的 scope）
  az rest --method patch --url "$GRAPH/applications/$object_id" --headers "Content-Type=application/json" --body \
    '{"identifierUris":["api://'$app_id'"],"appRoles":'"$roles"',"api":{"requestedAccessTokenVersion":2,"oauth2PermissionScopes":['"$scope"']}}' -o none
  az rest --method patch --url "$GRAPH/applications/$object_id" --headers "Content-Type=application/json" --body \
    '{"api":{"preAuthorizedApplications":[{"appId":"'$AZURE_CLI'","delegatedPermissionIds":["'$SCOPE_USER'"]}]}}' -o none
  az ad sp show --id "$app_id" -o none 2>/dev/null || az ad sp create --id "$app_id" -o none
  echo "$app_id $(az ad sp show --id "$app_id" --query id -o tsv | tr -d '\r')"
}

# 把 API 的角色指派給一個身分（service principal 或使用者），已經有就跳過
grant_roles() { # <api sp id> <principal object id>
  local existing
  existing=$(az rest --method get --url "$GRAPH/servicePrincipals/$1/appRoleAssignedTo" \
    --query "value[?principalId=='$2'].appRoleId" -o tsv | tr -d '\r')
  for role in $ROLE_READ $ROLE_REPORT $ROLE_RESOLVE; do
    grep -qx "$role" <<<"$existing" && continue
    az rest --method post --url "$GRAPH/servicePrincipals/$1/appRoleAssignedTo" --headers "Content-Type=application/json" \
      --body '{"principalId":"'$2'","resourceId":"'$1'","appRoleId":"'$role'"}' -o none
  done
}

echo "==> 2b. API 的 app registration 和角色"
ME=$(az ad signed-in-user show --query id -o tsv | tr -d '\r')
read -r DEV_API DEV_API_SP < <(api_app dev)
read -r PROD_API PROD_API_SP < <(api_app prod)
# 部署身分要能跑 smoke test；你自己的帳號可以用 MCP 連雲端的 API
grant_roles "$DEV_API_SP" "$DEV_SP"
grant_roles "$PROD_API_SP" "$PROD_SP"
grant_roles "$DEV_API_SP" "$ME"
grant_roles "$PROD_API_SP" "$ME"
echo "  dev API:  api://$DEV_API"
echo "  prod API: api://$PROD_API"

echo "==> 3. Resource Group、權限、Azure Policy、預算"
ENVIRONMENTS="[{\"name\":\"dev\",\"location\":\"$DEV_LOCATION\",\"deployerPrincipalId\":\"$DEV_SP\"},{\"name\":\"prod\",\"location\":\"$PROD_LOCATION\",\"deployerPrincipalId\":\"$PROD_SP\"}]"
az deployment sub create -n "platform-$(date +%Y%m%d%H%M%S)" -l "$DEV_LOCATION"   -f infra/platform/main.bicep -p environments="$ENVIRONMENTS" -o none

echo "==> 4. GitHub Environment secrets"
gh secret set AZURE_CLIENT_ID --repo "$REPO" --env dev --body "$DEV_APP"
gh secret set AZURE_CLIENT_ID --repo "$REPO" --env prod --body "$PROD_APP"
gh variable set API_AUDIENCE --repo "$REPO" --env dev --body "api://$DEV_API"
gh variable set API_AUDIENCE --repo "$REPO" --env prod --body "api://$PROD_API"
gh secret set AZURE_TENANT_ID --repo "$REPO" --body "$TENANT_ID"
gh secret set AZURE_SUBSCRIPTION_ID --repo "$REPO" --body "$SUB_ID"

cat <<EOF

完成。
- dev / prod 的部署身分只能改各自的 Resource Group（rg-incident-dev / rg-incident-prod）。
- prod 的 Environment 記得在 GitHub → Settings → Environments 勾選 Required reviewers。
- 要讓其他人用 API：Entra 管理中心 → 企業應用程式 → incident-api-<env> → 使用者和群組，
  指派 Incidents.Read / Incidents.Report / Incidents.Resolve。
- 如果之前用過 scripts/setup-azure-oidc.sh 建的舊身分（github-azure-devops-lab），
  它的權限是整個訂用帳戶，確認新的部署成功後就把它刪掉：
    az ad app delete --id \$(az ad app list --display-name github-azure-devops-lab --query "[0].appId" -o tsv)
EOF
