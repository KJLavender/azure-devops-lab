// 一個環境的 Resource Group：部署身分的權限、Azure Policy、預算
targetScope = 'resourceGroup'

param environmentName string
param deployerPrincipalId string
param allowedLocations array
param monthlyBudget int
param budgetStartDate string

var roles = {
  contributor: 'b24988ac-6180-42a0-ab88-20f7382dd24c'
  rbacAdministrator: 'f58310d9-a9f6-439a-9e8d-f62e7b41a168'
  // 下面是 app 需要、部署身分可以幫忙指派的角色
  eventHubsDataSender: '2b629674-e913-4c01-ae53-ef4638d8f975'
  eventHubsDataReceiver: 'a638d3c7-ab3a-418d-83e6-5f17a39d4fde'
  serviceBusDataSender: '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39'
  serviceBusDataReceiver: '4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0'
  storageBlobDataContributor: 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
  monitoringMetricsPublisher: '3913510d-42f4-4e42-8a64-420c390055eb'
}

var assignableRoles = join([
  roles.eventHubsDataSender
  roles.eventHubsDataReceiver
  roles.serviceBusDataSender
  roles.serviceBusDataReceiver
  roles.storageBlobDataContributor
  roles.monitoringMetricsPublisher
], ', ')

// 部署身分：可以建立、修改這個 RG 裡的資源
resource deployerContributor 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(resourceGroup().id, deployerPrincipalId, roles.contributor)
  properties: {
    principalId: deployerPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.contributor)
    description: 'GitHub Actions (${environmentName}) deploys app resources into this resource group'
  }
}

// 部署身分：可以幫 app 的 Managed Identity 指派角色，但有條件——
// 只能指派上面列的幾個資料存取角色，而且只能指派給 service principal（Managed Identity）。
// 就算 pipeline 被入侵，也沒辦法把 Owner 或 Contributor 給別人。
resource deployerRbacAdmin 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(resourceGroup().id, deployerPrincipalId, roles.rbacAdministrator)
  properties: {
    principalId: deployerPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.rbacAdministrator)
    description: 'Can grant only data-plane roles to managed identities'
    conditionVersion: '2.0'
    condition: '((!(ActionMatches{\'Microsoft.Authorization/roleAssignments/write\'})) OR (@Request[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${assignableRoles}} AND @Request[Microsoft.Authorization/roleAssignments:PrincipalType] ForAnyOfAnyValues:StringEqualsIgnoreCase {\'ServicePrincipal\'})) AND ((!(ActionMatches{\'Microsoft.Authorization/roleAssignments/delete\'})) OR (@Resource[Microsoft.Authorization/roleAssignments:RoleDefinitionId] ForAnyOfAnyValues:GuidEquals {${assignableRoles}}))'
  }
}

// Azure Policy：部署時直接檢查，不合規就拒絕（Deny）
var denyPolicies = [
  {
    name: 'sql-entra-only'
    // Azure SQL logical servers should have Microsoft Entra-only authentication enabled during creation
    id: 'abda6d70-9778-44e7-84a8-06713e6db027'
  }
  {
    name: 'storage-no-shared-key'
    // Storage accounts should prevent shared key access
    id: '8c6a50c6-9ffd-4ae7-986f-5fa6111f9a54'
  }
  {
    name: 'eventhub-no-local-auth'
    // Azure Event Hub namespaces should have local authentication methods disabled
    id: '5d4e3c65-4873-47be-94f3-6f8b953a3598'
  }
  {
    name: 'servicebus-no-local-auth'
    // Azure Service Bus namespaces should have local authentication methods disabled
    id: 'cfb11c26-f069-4c14-8e36-56c394dae5af'
  }
  {
    name: 'containerapps-https-only'
    // Container Apps should only be accessible over HTTPS
    id: '0e80e269-43a4-4ae9-b5bc-178126b8a5cb'
  }
  {
    name: 'containerapps-managed-identity'
    // Managed Identity should be enabled for Container Apps
    id: 'b874ab2d-72dd-47f1-8cb5-4a306478a4e7'
  }
]

resource denyAssignments 'Microsoft.Authorization/policyAssignments@2024-04-01' = [for p in denyPolicies: {
  name: 'incident-${environmentName}-${p.name}'
  properties: {
    displayName: 'incident-${environmentName}: ${p.name}'
    policyDefinitionId: tenantResourceId('Microsoft.Authorization/policyDefinitions', p.id)
    parameters: {
      effect: { value: 'Deny' }
    }
  }
}]

// 只能放在指定的區域
resource allowedLocationsAssignment 'Microsoft.Authorization/policyAssignments@2024-04-01' = {
  name: 'incident-${environmentName}-allowed-locations'
  properties: {
    displayName: 'incident-${environmentName}: allowed locations'
    // Allowed locations
    policyDefinitionId: tenantResourceId('Microsoft.Authorization/policyDefinitions', 'e56962a6-4747-49cd-b67b-bf8b01975c4c')
    parameters: {
      listOfAllowedLocations: { value: allowedLocations }
    }
  }
}

// 預算：實際花費到 80%、或預估會超過 100% 時，寄信給訂用帳戶的 Owner
resource budget 'Microsoft.Consumption/budgets@2023-11-01' = {
  name: 'incident-${environmentName}-monthly'
  properties: {
    category: 'Cost'
    amount: monthlyBudget
    timeGrain: 'Monthly'
    timePeriod: { startDate: budgetStartDate }
    notifications: {
      actual80: {
        enabled: true
        operator: 'GreaterThan'
        threshold: 80
        thresholdType: 'Actual'
        contactEmails: []
        contactRoles: ['Owner']
      }
      forecast100: {
        enabled: true
        operator: 'GreaterThan'
        threshold: 100
        thresholdType: 'Forecasted'
        contactEmails: []
        contactRoles: ['Owner']
      }
    }
  }
}
