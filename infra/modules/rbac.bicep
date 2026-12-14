// 各服務的 Managed Identity 能存取哪些資源。每個角色都只給在需要的那個資源上。
// 部署身分只被允許指派這幾種角色（見 infra/platform/rg-access.bicep 的 ABAC 條件）。
param apiPrincipalId string
param notifierPrincipalId string
param serviceBusNamespaceName string
param topicName string
param appInsightsName string

var roles = {
  serviceBusDataSender: '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39'
  serviceBusDataReceiver: '4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0'
  monitoringMetricsPublisher: '3913510d-42f4-4e42-8a64-420c390055eb'
}

resource namespace 'Microsoft.ServiceBus/namespaces@2024-01-01' existing = {
  name: serviceBusNamespaceName
}

resource topic 'Microsoft.ServiceBus/namespaces/topics@2024-01-01' existing = {
  parent: namespace
  name: topicName
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

// API 只能往這個 topic「送」
resource apiSends 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(topic.id, apiPrincipalId, roles.serviceBusDataSender)
  scope: topic
  properties: {
    principalId: apiPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.serviceBusDataSender)
  }
}

// Notifier 只能從這個 topic「收」
resource notifierReceives 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(topic.id, notifierPrincipalId, roles.serviceBusDataReceiver)
  scope: topic
  properties: {
    principalId: notifierPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roles.serviceBusDataReceiver)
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
