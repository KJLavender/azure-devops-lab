// Incident API + Notifier。
// 兩個服務都用自己的 user-assigned Managed Identity 存取 SQL、Event Hub、Storage、Application Insights，
// 設定裡沒有任何密碼或金鑰（連 secret 都不需要）。
param location string
param namePrefix string
param tags object
param environmentName string
param environmentId string
param appInsightsName string
param apiImage string
param notifierImage string
param appVersion string
param forceHealthFail bool
param eventHubNamespaceName string
param eventHubName string
param checkpointStorageAccountName string
param checkpointContainerName string
param apiIdentity object
param notifierIdentity object
param sqlServerFqdn string
param databaseName string

// 公開的測試 image 聽 80 port、沒有 /health；我們自己的 image 聽 8080、有 /health
var apiIsPlaceholder = startsWith(apiImage, 'mcr.microsoft.com/k8se/quickstart')
var notifierIsPlaceholder = startsWith(notifierImage, 'mcr.microsoft.com/k8se/quickstart')

resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: checkpointStorageAccountName
}

// liveness 只看程式本身；readiness 多看資料庫（連不到時先不分流量，但不重啟）
var apiProbes = [
  {
    type: 'Liveness'
    httpGet: { path: '/health', port: 8080 }
    initialDelaySeconds: 5
    periodSeconds: 10
  }
  {
    type: 'Readiness'
    httpGet: { path: '/health/ready', port: 8080 }
    initialDelaySeconds: 3
    periodSeconds: 5
    // serverless 資料庫從暫停中醒來要大約一分鐘
    failureThreshold: 10
  }
]

var notifierProbes = [
  {
    type: 'Liveness'
    httpGet: { path: '/health', port: 8080 }
    initialDelaySeconds: 5
    periodSeconds: 10
  }
  {
    type: 'Readiness'
    httpGet: { path: '/health', port: 8080 }
    initialDelaySeconds: 3
    periodSeconds: 5
  }
]

// 兩個服務共用的設定。App Insights 的連線字串只是「資料要送去哪」，關掉金鑰上傳後不算密碼
var telemetryEnv = [
  { name: 'APP_VERSION', value: appVersion }
  { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
  // 版本號也送進 Application Insights，查詢時可以分開看每個版本的錯誤率
  { name: 'OTEL_RESOURCE_ATTRIBUTES', value: 'service.version=${appVersion},deployment.environment=${environmentName}' }
]

resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: '${namePrefix}-api'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${apiIdentity.id}': {} }
  }
  properties: {
    managedEnvironmentId: environmentId
    configuration: {
      // Multiple：舊版本（revision）會保留，退版時可以直接把流量切回去
      activeRevisionsMode: 'Multiple'
      ingress: {
        external: true
        targetPort: apiIsPlaceholder ? 80 : 8080
        transport: 'auto'
        allowInsecure: false
        traffic: [
          {
            latestRevision: true
            weight: 100
          }
        ]
      }
    }
    template: {
      containers: [
        {
          name: 'api'
          image: apiImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: concat(telemetryEnv, [
            { name: 'OTEL_SERVICE_NAME', value: 'incident-api' }
            // DefaultAzureCredential 用這個決定要用哪一個 user-assigned identity
            { name: 'AZURE_CLIENT_ID', value: apiIdentity.clientId }
            {
              name: 'ConnectionStrings__Incidents'
              value: 'Server=tcp:${sqlServerFqdn},1433;Database=${databaseName};Authentication=Active Directory Managed Identity;User Id=${apiIdentity.clientId};Encrypt=True;Connect Timeout=60'
            }
            { name: 'EventHub__FullyQualifiedNamespace', value: '${eventHubNamespaceName}.servicebus.windows.net' }
            { name: 'EventHub__Name', value: eventHubName }
            { name: 'Health__ForceFail', value: string(forceHealthFail) }
          ])
          probes: apiIsPlaceholder ? [] : apiProbes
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
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${notifierIdentity.id}': {} }
  }
  properties: {
    managedEnvironmentId: environmentId
    configuration: {
      activeRevisionsMode: 'Single'
      // 只為了展示 /notifications 才開對外；API 和 Notifier 之間沒有直接呼叫
      ingress: {
        external: true
        targetPort: notifierIsPlaceholder ? 80 : 8080
        transport: 'auto'
        allowInsecure: false
      }
    }
    template: {
      containers: [
        {
          name: 'notifier'
          image: notifierImage
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: concat(telemetryEnv, [
            { name: 'OTEL_SERVICE_NAME', value: 'incident-notifier' }
            { name: 'AZURE_CLIENT_ID', value: notifierIdentity.clientId }
            { name: 'EventHub__FullyQualifiedNamespace', value: '${eventHubNamespaceName}.servicebus.windows.net' }
            { name: 'EventHub__Name', value: eventHubName }
            { name: 'EventHub__CheckpointContainerUri', value: '${storage.properties.primaryEndpoints.blob}${checkpointContainerName}' }
          ])
          probes: notifierIsPlaceholder ? [] : notifierProbes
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

output apiUrl string = 'https://${api.properties.configuration.ingress.fqdn}'
output apiAppName string = api.name
output notifierUrl string = 'https://${notifier.properties.configuration.ingress.fqdn}'
output notifierAppName string = notifier.name
