// 整套環境的入口。一個 Resource Group 一套環境（dev 或 prod）。
// Resource Group、部署權限、Azure Policy 和預算屬於平台層（infra/platform），這裡只放 app 自己的資源。
//   az deployment group what-if  -g rg-incident-dev -f infra/main.bicep -p infra/main.dev.bicepparam
//   az deployment group create   -g rg-incident-dev -f infra/main.bicep -p infra/main.dev.bicepparam
//
// CD 分三次部署（deploy.yml）：
//   1. deployApps=false：資料庫、身分、權限、migration Job 等基礎設施（API 還是舊版）
//   2. 跑 migration Job 更新資料表
//   3. deployApps=true：換新版本的 API 和 Notifier；驗證過後再部署 APIM
targetScope = 'resourceGroup'

@description('環境名稱，會放進資源名稱裡')
@allowed(['dev', 'prod'])
param environmentName string

param location string = resourceGroup().location

@description('Incident API 的 container image。第一次可以先用公開的測試 image。')
param apiImage string = 'mcr.microsoft.com/k8se/quickstart:latest'

@description('Notifier 的 container image')
param notifierImage string = 'mcr.microsoft.com/k8se/quickstart:latest'

@description('目前部署的版本（CD 會傳 git commit SHA）')
param appVersion string = 'manual'

@description('要不要部署 API 和 Notifier。false 時只部署基礎設施和 migration Job。')
param deployApps bool = true

@description('要不要建 API Management。APIM 建立比較久，等 API 跑起來再打開。')
param deployApim bool = false

@description('APIM 要求填的管理者信箱')
param apimPublisherEmail string = 'admin@example.com'

@description('告警要寄給誰；空白就不建告警')
param alertEmail string = ''

@description('5 分鐘內失敗請求超過幾次就告警')
param alertFailedRequestThreshold int = 5

@description('退版練習用：true 會讓 /health 故意失敗')
param forceHealthFail bool = false

@description('免費試用用：共用一個現有的 Container Apps 環境（填它的 resource ID）；空白就自己建')
param existingContainerAppsEnvironmentId string = ''

@description('共用環境所在的區域，例如 eastasia')
param existingContainerAppsEnvironmentLocation string = ''

@description('SQL 放在哪個區域；免費方案不是每個區域都有，必要時可以改')
param sqlLocation string = location

var suffix = take(uniqueString(resourceGroup().id), 6)
var namePrefix = 'incident-${environmentName}'
var tags = {
  project: 'azure-devops-lab'
  environment: environmentName
}

module monitoring 'modules/monitoring.bicep' = {
  name: 'monitoring'
  params: {
    location: location
    namePrefix: namePrefix
    tags: tags
    alertEmail: alertEmail
    failedRequestThreshold: alertFailedRequestThreshold
  }
}

module messaging 'modules/eventhub.bicep' = {
  name: 'messaging'
  params: {
    location: location
    namePrefix: namePrefix
    suffix: suffix
    environmentName: environmentName
    tags: tags
  }
}

module identities 'modules/identities.bicep' = {
  name: 'identities'
  params: {
    location: location
    namePrefix: namePrefix
    tags: tags
  }
}

module rbac 'modules/rbac.bicep' = {
  name: 'rbac'
  params: {
    apiPrincipalId: identities.outputs.api.principalId
    notifierPrincipalId: identities.outputs.notifier.principalId
    eventHubNamespaceName: messaging.outputs.namespaceName
    checkpointStorageAccountName: messaging.outputs.storageAccountName
    appInsightsName: monitoring.outputs.appInsightsName
  }
}

module sql 'modules/sql.bicep' = {
  name: 'sql'
  params: {
    location: sqlLocation
    namePrefix: namePrefix
    suffix: suffix
    tags: tags
    adminIdentityName: identities.outputs.migrator.name
    adminClientId: identities.outputs.migrator.clientId
  }
}

module environment 'modules/environment.bicep' = {
  name: 'environment'
  params: {
    location: location
    namePrefix: namePrefix
    tags: tags
    logAnalyticsWorkspaceName: monitoring.outputs.logAnalyticsWorkspaceName
    existingEnvironmentId: existingContainerAppsEnvironmentId
    existingEnvironmentLocation: existingContainerAppsEnvironmentLocation
  }
}

var apiIsPlaceholder = startsWith(apiImage, 'mcr.microsoft.com/k8se/quickstart')

module migration 'modules/migration.bicep' = if (!apiIsPlaceholder) {
  name: 'migration'
  params: {
    location: environment.outputs.location
    namePrefix: namePrefix
    tags: tags
    environmentId: environment.outputs.id
    image: apiImage
    migratorIdentityId: identities.outputs.migrator.id
    migratorClientId: identities.outputs.migrator.clientId
    sqlServerFqdn: sql.outputs.serverFqdn
    databaseName: sql.outputs.databaseName
    readWriteIdentities: [
      { name: identities.outputs.api.name, clientId: identities.outputs.api.clientId }
    ]
  }
}

module apps 'modules/containerapps.bicep' = if (deployApps) {
  name: 'apps'
  dependsOn: [rbac]
  params: {
    location: environment.outputs.location
    namePrefix: namePrefix
    tags: tags
    environmentName: environmentName
    environmentId: environment.outputs.id
    appInsightsName: monitoring.outputs.appInsightsName
    apiImage: apiImage
    notifierImage: notifierImage
    appVersion: appVersion
    forceHealthFail: forceHealthFail
    eventHubNamespaceName: messaging.outputs.namespaceName
    eventHubName: messaging.outputs.eventHubName
    checkpointStorageAccountName: messaging.outputs.storageAccountName
    checkpointContainerName: messaging.outputs.checkpointContainerName
    apiIdentity: identities.outputs.api
    notifierIdentity: identities.outputs.notifier
    sqlServerFqdn: sql.outputs.serverFqdn
    databaseName: sql.outputs.databaseName
  }
}

module apim 'modules/apim.bicep' = if (deployApps && deployApim) {
  name: 'apim'
  params: {
    location: location
    name: '${namePrefix}-apim-${suffix}'
    tags: tags
    publisherEmail: apimPublisherEmail
    backendUrl: apps!.outputs.apiUrl
  }
}

output apiUrl string = deployApps ? apps!.outputs.apiUrl : ''
output apiAppName string = deployApps ? apps!.outputs.apiAppName : ''
output notifierUrl string = deployApps ? apps!.outputs.notifierUrl : ''
output notifierAppName string = deployApps ? apps!.outputs.notifierAppName : ''
output apimGatewayUrl string = deployApps && deployApim ? apim!.outputs.apiBaseUrl : ''
output apimName string = deployApps && deployApim ? apim!.outputs.apimName : ''
output migrationJobName string = apiIsPlaceholder ? '' : migration!.outputs.name
output sqlServerName string = sql.outputs.serverName
output eventHubNamespace string = messaging.outputs.namespaceName
output logAnalyticsWorkspaceName string = monitoring.outputs.logAnalyticsWorkspaceName
