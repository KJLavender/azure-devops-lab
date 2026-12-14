// 各服務的 Managed Identity 能存取哪些資源。每個角色都只給在需要的那個資源上。
// 部署身分只被允許指派這幾種角色（見 infra/platform/rg-access.bicep 的 ABAC 條件）。
param apiPrincipalId string
param notifierPrincipalId string
param eventHubNamespaceName string
param checkpointStorageAccountName string
param appInsightsName string

var roles = {
  eventHubsDataSender: '2b629674-e913-4c01-ae53-ef4638d8f975'
  eventHubsDataReceiver: 'a638d3c7-ab3a-418d-83e6-5f17a39d4fde'
  storageBlobDataContributor: 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'
  monitoringMetricsPublisher: '3913510d-42f4-4e42-8a64-420c390055eb'
}

resource ehNamespace 'Microsoft.EventHub/namespaces@2024-01-01' existing = {
  name: eventHubNamespaceName
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: checkpointStorageAccountName
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

// API 只能「送」事件
resource apiSendsEvents 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(ehNamespace.id, apiPrincipalId, roles.eventHubsDataSender)
  scope: ehNamespace
  properties: {
    principalId: apiPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.eventHubsDataSender)
  }
}

// Notifier 只能「收」事件
resource notifierReceivesEvents 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(ehNamespace.id, notifierPrincipalId, roles.eventHubsDataReceiver)
  scope: ehNamespace
  properties: {
    principalId: notifierPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.eventHubsDataReceiver)
  }
}

// Notifier 要把讀取進度寫進 Blob
resource notifierWritesCheckpoints 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, notifierPrincipalId, roles.storageBlobDataContributor)
  scope: storage
  properties: {
    principalId: notifierPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.storageBlobDataContributor)
  }
}

// Application Insights 關掉了金鑰上傳，兩個服務都要用自己的身分才能送監控資料
resource telemetry 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principalId in [apiPrincipalId, notifierPrincipalId]: {
  name: guid(appInsights.id, principalId, roles.monitoringMetricsPublisher)
  scope: appInsights
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.monitoringMetricsPublisher)
  }
}]
