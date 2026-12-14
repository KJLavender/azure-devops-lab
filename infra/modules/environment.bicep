// Container Apps 環境（app 和 Job 跑在這裡）。
// 免費試用整個訂用帳戶只能有 1 個環境，所以 prod 可以改用 dev 建好的那個。
param location string
param namePrefix string
param tags object
param logAnalyticsWorkspaceName string

@description('不是空的就不建新的環境，改用這個現有的')
param existingEnvironmentId string = ''

@description('用現有環境時，app 要跟環境放同一個區域')
param existingEnvironmentLocation string = ''

var useExisting = !empty(existingEnvironmentId)

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: logAnalyticsWorkspaceName
}

resource env 'Microsoft.App/managedEnvironments@2024-03-01' = if (!useExisting) {
  name: '${namePrefix}-env'
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: workspace.properties.customerId
        sharedKey: workspace.listKeys().primarySharedKey
      }
    }
  }
}

output id string = useExisting ? existingEnvironmentId : env.id
output location string = useExisting ? existingEnvironmentLocation : location
