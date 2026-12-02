// Container Apps 環境 + Incident API + Notifier
// 兩個服務都用 System-assigned Managed Identity，靠 Azure RBAC 拿權限，不放任何金鑰。
param location string
param namePrefix string
param tags object
param environmentName string
param logAnalyticsWorkspaceName string
param appInsightsName string
param apiImage string
param notifierImage string
param appVersion string
param forceHealthFail bool
param eventHubNamespaceName string
param eventHubName string
param checkpointStorageAccountName string
param checkpointContainerName string

@description('不是空的就不建新的 Container Apps 環境，改用這個現有的（免費試用整個訂用帳戶只能有 1 個環境）')
param existingEnvironmentId string = ''

@description('用現有環境時，app 要跟環境放同一個區域，例如 eastasia')
param existingEnvironmentLocation string = ''

// 內建角色的 ID（Azure 全域固定）
var roleEventHubsDataSender = '2b629674-e913-4c01-ae53-ef4638d8f975'
var roleEventHubsDataReceiver = 'a638d3c7-ab3a-418d-83e6-5f17a39d4fde'
var roleStorageBlobDataContributor = 'ba92f5b4-2d11-453d-a403-e96b0029c9fe'

// 公開的測試 image 聽 80 port、沒有 /health；我們自己的 image 聽 8080、有 /health
var apiIsPlaceholder = startsWith(apiImage, 'mcr.microsoft.com/k8se/quickstart')
var notifierIsPlaceholder = startsWith(notifierImage, 'mcr.microsoft.com/k8se/quickstart')

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: logAnalyticsWorkspaceName
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

resource ehNamespace 'Microsoft.EventHub/namespaces@2024-01-01' existing = {
  name: eventHubNamespaceName
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: checkpointStorageAccountName
}

var useExistingEnvironment = !empty(existingEnvironmentId)
var appLocation = useExistingEnvironment ? existingEnvironmentLocation : location

resource env 'Microsoft.App/managedEnvironments@2024-03-01' = if (!useExistingEnvironment) {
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

var environmentId = useExistingEnvironment ? existingEnvironmentId : env.id

var healthProbes = [
  {
    type: 'Liveness'
    httpGet: { path: '/healthz', port: 8080 }
    initialDelaySeconds: 5
    periodSeconds: 10
  }
  {
    type: 'Readiness'
    httpGet: { path: '/healthz', port: 8080 }
    initialDelaySeconds: 3
    periodSeconds: 5
  }
]

resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${namePrefix}-api'
  location: appLocation
  tags: tags
  identity: { type: 'SystemAssigned' }
  properties: {
    managedEnvironmentId: environmentId
    configuration: {
      // Multiple：舊版本（revision）會保留，退版時可以直接把流量切回去
      activeRevisionsMode: 'Multiple'
      ingress: {
        external: true
        targetPort: apiIsPlaceholder ? 80 : 8080
        transport: 'auto'
        traffic: [
          {
            latestRevision: true
            weight: 100
          }
        ]
      }
      secrets: [
        {
          name: 'appinsights-connection-string'
          value: appInsights.properties.ConnectionString
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'APP_VERSION', value: appVersion }
            { name: 'OTEL_SERVICE_NAME', value: 'incident-api' }
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', secretRef: 'appinsights-connection-string' }
            { name: 'EventHub__FullyQualifiedNamespace', value: '${ehNamespace.name}.servicebus.windows.net' }
            { name: 'EventHub__Name', value: eventHubName }
            { name: 'Health__ForceFail', value: string(forceHealthFail) }
          ]
          probes: apiIsPlaceholder ? [] : healthProbes
        }
      ]
      scale: {
        // dev 沒人用時縮到 0 省錢；prod 至少留 1 個
        minReplicas: environmentName == 'prod' ? 1 : 0
        maxReplicas: 2
      }
    }
  }
}

resource notifier 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${namePrefix}-notifier'
  location: appLocation
  tags: tags
  identity: { type: 'SystemAssigned' }
  properties: {
    managedEnvironmentId: environmentId
    configuration: {
      activeRevisionsMode: 'Single'
      // 只為了展示 /notifications 才開對外；API 和 Notifier 之間沒有直接呼叫
      ingress: {
        external: true
        targetPort: notifierIsPlaceholder ? 80 : 8080
        transport: 'auto'
      }
      secrets: [
        {
          name: 'appinsights-connection-string'
          value: appInsights.properties.ConnectionString
        }
      ]
    }
    template: {
      containers: [
        {
          name: 'notifier'
          image: notifierImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: [
            { name: 'APP_VERSION', value: appVersion }
            { name: 'OTEL_SERVICE_NAME', value: 'incident-notifier' }
            { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', secretRef: 'appinsights-connection-string' }
            { name: 'EventHub__FullyQualifiedNamespace', value: '${ehNamespace.name}.servicebus.windows.net' }
            { name: 'EventHub__Name', value: eventHubName }
            { name: 'EventHub__CheckpointContainerUri', value: '${storage.properties.primaryEndpoints.blob}${checkpointContainerName}' }
          ]
          probes: notifierIsPlaceholder ? [] : healthProbes
        }
      ]
      scale: {
        // 一直開著才能持續收事件
        minReplicas: 1
        maxReplicas: 1
      }
    }
  }
}

// API 只能「送」事件
resource apiSendsEvents 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(ehNamespace.id, api.id, roleEventHubsDataSender)
  scope: ehNamespace
  properties: {
    principalId: api.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleEventHubsDataSender)
  }
}

// Notifier 只能「收」事件
resource notifierReceivesEvents 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(ehNamespace.id, notifier.id, roleEventHubsDataReceiver)
  scope: ehNamespace
  properties: {
    principalId: notifier.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleEventHubsDataReceiver)
  }
}

// Notifier 要把讀取進度寫進 Blob
resource notifierWritesCheckpoints 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, notifier.id, roleStorageBlobDataContributor)
  scope: storage
  properties: {
    principalId: notifier.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', roleStorageBlobDataContributor)
  }
}

output apiUrl string = 'https://${api.properties.configuration.ingress.fqdn}'
output apiAppName string = api.name
output notifierUrl string = 'https://${notifier.properties.configuration.ingress.fqdn}'
output notifierAppName string = notifier.name
