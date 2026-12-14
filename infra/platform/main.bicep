// 平台層（landing zone 的簡化版）：由訂用帳戶的 Owner 跑一次，之後 CD 只負責把 app 部署進來。
//   scripts/setup-azure-platform.sh 會呼叫這個檔案，不用手動跑。
//
// 這一層負責「誰能做什麼、能放在哪裡、能花多少錢」：
//   - 建立 dev / prod 兩個 Resource Group
//   - dev / prod 的部署身分各自只拿到自己那個 RG 的權限（不是整個訂用帳戶）
//   - 部署身分可以幫 app 指派角色，但只限幾個指定的角色（ABAC 條件）
//   - Azure Policy：不合規的設定直接拒絕部署（例如 SQL 開了密碼登入、Storage 開了金鑰存取）
//   - 預算：花費快到上限時通知訂用帳戶的 Owner
targetScope = 'subscription'

@description('每個環境：名稱、區域、部署身分（GitHub OIDC 的 service principal object ID）')
param environments array
// 例：[{ name: 'dev', location: 'eastasia', deployerPrincipalId: '...' }, { name: 'prod', ... }]

@description('免費試用整個訂用帳戶只能有 1 個 Container Apps 環境，prod 要借用 dev 的')
param shareContainerAppsEnvironment bool = true

@description('每個環境每月的預算（訂用帳戶的幣別）')
param monthlyBudget int = 1000

@description('預算的起始月份（每月 1 號）')
param budgetStartDate string = '${utcNow('yyyy-MM')}-01'

param allowedLocations array = ['eastasia', 'southeastasia']

var tags = { project: 'azure-devops-lab' }

resource groups 'Microsoft.Resources/resourceGroups@2024-03-01' = [for env in environments: {
  name: 'rg-incident-${env.name}'
  location: env.location
  tags: union(tags, { environment: env.name })
}]

// prod 部署到 dev 的 Container Apps 環境時，需要「加入環境」的權限。
// 內建角色裡沒有剛好只有這兩個權限的，所以自訂一個。
resource environmentJoiner 'Microsoft.Authorization/roleDefinitions@2022-04-01' = if (shareContainerAppsEnvironment) {
  name: guid(subscription().id, 'container-apps-environment-joiner')
  properties: {
    roleName: 'Container Apps Environment Joiner (azure-devops-lab)'
    description: 'Read a Container Apps environment and deploy apps or jobs into it. Nothing else.'
    type: 'CustomRole'
    permissions: [
      {
        actions: [
          'Microsoft.App/managedEnvironments/read'
          'Microsoft.App/managedEnvironments/join/action'
        ]
      }
    ]
    assignableScopes: [subscription().id]
  }
}

module access 'rg-access.bicep' = [for (env, i) in environments: {
  name: 'access-${env.name}'
  scope: groups[i]
  params: {
    environmentName: env.name
    deployerPrincipalId: env.deployerPrincipalId
    allowedLocations: allowedLocations
    monthlyBudget: monthlyBudget
    budgetStartDate: budgetStartDate
  }
}]

// prod 的部署身分可以加入 dev 的 Container Apps 環境（只有這個權限）
module prodJoinsDevEnvironment 'joiner.bicep' = if (shareContainerAppsEnvironment) {
  name: 'prod-joins-dev-environment'
  scope: resourceGroup('rg-incident-dev')
  dependsOn: [groups]
  params: {
    principalId: first(filter(environments, e => e.name == 'prod')).deployerPrincipalId
    roleDefinitionId: environmentJoiner.id
  }
}

output resourceGroups array = [for (env, i) in environments: groups[i].name]
