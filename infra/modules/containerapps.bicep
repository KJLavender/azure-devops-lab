// Incident API + Notifier。
// 兩個服務都用自己的 user-assigned Managed Identity 存取 SQL、Service Bus、Application Insights，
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
param serviceBusNamespace string
param topicName string
param subscriptionName string
param apiIdentity object
param notifierIdentity object
param sqlServerFqdn string
param apiDatabaseName string
param notifierDatabaseName string

@description('API 的 Application ID URI；空白的話 API 會拒絕啟動（正式環境一定要登入）')
param apiAudience string

@description('Canary：目前正在服務的 revision。空白代表沒有舊版（第一次部署），新版直接拿 100%')
param canaryStableRevision string = ''

@description('Canary：新版本先拿多少百分比的流量；0 代表新版拿 100%（正式上線）')
@minValue(0)
@maxValue(100)
param canaryPercent int = 0

// 公開的測試 image 聽 80 port、沒有 /health；我們自己的 image 聽 8080、有 /health
var apiIsPlaceholder = startsWith(apiImage, 'mcr.microsoft.com/k8se/quickstart')
var notifierIsPlaceholder = startsWith(notifierImage, 'mcr.microsoft.com/k8se/quickstart')

resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

// liveness 只看程式本身；readiness 多看資料庫（連不到時先不分流量，但不重啟）
var probes = [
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

// 沒有密碼：用 Managed Identity 登入（User Id 是這個身分的 client ID）
func sqlConnection(server string, database string, clientId string) string =>
  'Server=tcp:${server},1433;Database=${database};Authentication=Active Directory Managed Identity;User Id=${clientId};Encrypt=True;Connect Timeout=60'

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
        // canary 時：舊版拿大部分，新版拿一小部分；CD 驗證新版沒問題後再部署一次（canaryPercent=0）切到 100%
        traffic: empty(canaryStableRevision) || canaryPercent == 0
          ? [
              { latestRevision: true, weight: 100 }
            ]
          : [
              { revisionName: canaryStableRevision, weight: 100 - canaryPercent }
              { latestRevision: true, weight: canaryPercent }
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
            { name: 'ConnectionStrings__Incidents', value: sqlConnection(sqlServerFqdn, apiDatabaseName, apiIdentity.clientId) }
            { name: 'ServiceBus__FullyQualifiedNamespace', value: serviceBusNamespace }
            { name: 'ServiceBus__TopicName', value: topicName }
            { name: 'Health__ForceFail', value: string(forceHealthFail) }
            // 用 Entra ID 驗證呼叫端的 token；角色（app roles）決定能做什麼
            { name: 'Auth__TenantId', value: subscription().tenantId }
            { name: 'Auth__Audience', value: apiAudience }
          ])
          probes: apiIsPlaceholder ? [] : probes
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
            { name: 'ConnectionStrings__Notifier', value: sqlConnection(sqlServerFqdn, notifierDatabaseName, notifierIdentity.clientId) }
            { name: 'ServiceBus__FullyQualifiedNamespace', value: serviceBusNamespace }
            { name: 'ServiceBus__TopicName', value: topicName }
            { name: 'ServiceBus__SubscriptionName', value: subscriptionName }
          ])
          probes: notifierIsPlaceholder ? [] : probes
        }
      ]
      scale: {
        // 一直開著才能持續收事件。處理過的事件記在資料庫，開兩份也不會重複通知
        minReplicas: 1
        maxReplicas: 2
      }
    }
  }
}

output apiUrl string = 'https://${api.properties.configuration.ingress.fqdn}'
output apiAppName string = api.name
output notifierUrl string = 'https://${notifier.properties.configuration.ingress.fqdn}'
output notifierAppName string = notifier.name
