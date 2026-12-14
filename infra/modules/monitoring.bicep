// Log Analytics（收 log）+ Application Insights（收 trace / 請求）。告警在 alerts.bicep
param location string
param namePrefix string
param tags object

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${namePrefix}-logs'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: '${namePrefix}-appi'
  location: location
  tags: tags
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: workspace.id
    // 關掉用 instrumentation key 上傳：只有被授權的 Managed Identity 能送資料，
    // 連線字串外流也沒辦法拿來灌假資料
    DisableLocalAuth: true
  }
}

output logAnalyticsWorkspaceName string = workspace.name
output appInsightsName string = appInsights.name
