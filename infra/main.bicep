// 整套環境的入口。一個 Resource Group 一套環境（dev 或 prod）。
// Resource Group、部署權限、Azure Policy 和預算屬於平台層（infra/platform），這裡只放 app 自己的資源。
//   az deployment group what-if  -g rg-incident-dev -f infra/main.bicep -p infra/main.dev.bicepparam
//   az deployment group create   -g rg-incident-dev -f infra/main.bicep -p infra/main.dev.bicepparam
//
// CD 分三次部署（deploy.yml）：
//   1. deployApps=false：資料庫、身分、權限、migration Job 等基礎設施（服務還是舊版）
//   2. 跑兩個 migration Job 更新資料表（API 和 Notifier 各有自己的資料庫）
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

@description('告警要寄給誰；空白就不寄信（告警還是會建，在 Azure Monitor 看得到）')
param alertEmail string = ''

@description('退版練習用：true 會讓 /health 故意失敗')
param forceHealthFail bool = false

@description('免費試用用：共用一個現有的 Container Apps 環境（填它的 resource ID）；空白就自己建')
param existingContainerAppsEnvironmentId string = ''

@description('共用環境所在的區域，例如 eastasia')
param existingContainerAppsEnvironmentLocation string = ''

@description('SQL 放在哪個區域；免費方案不是每個區域都有，必要時可以改')
param sqlLocation string = location

@description('API 的 Application ID URI（api://<client-id>），由平台腳本建立，token 的 aud 要是它')
param apiAudience string = ''

@description('Canary：目前正在服務的 API revision（CD 會查好傳進來）')
param canaryStableRevision string = ''

@description('Canary：新版本先拿多少百分比的流量；0 = 新版拿 100%')
param canaryPercent int = 0

@description('告警也送到這個 webhook（例如 Teams 頻道或值班系統）；空白就不送')
@secure()
param alertWebhookUrl string = ''

@description('API 可用率的目標（SLO），例如 99.5 代表每月最多 0.5% 的請求可以失敗')
param availabilitySlo string = '99.5'

@description('API 回應時間的目標：p95 低於這個毫秒數')
param latencySloMs int = 500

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
  }
}

module messaging 'modules/servicebus.bicep' = {
  name: 'messaging'
  params: {
    location: location
    namePrefix: namePrefix
    suffix: suffix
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
    serviceBusNamespaceName: messaging.outputs.namespaceName
    topicName: messaging.outputs.topicName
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
var notifierIsPlaceholder = startsWith(notifierImage, 'mcr.microsoft.com/k8se/quickstart')

// 每個服務各自一個 migration Job：用自己的 image 更新自己的資料庫，並建立自己的資料庫使用者
module apiMigration 'modules/migration.bicep' = if (!apiIsPlaceholder) {
  name: 'api-migration'
  params: {
    location: environment.outputs.location
    namePrefix: namePrefix
    jobSuffix: 'api-migrate'
    connectionStringName: 'Incidents'
    tags: tags
    environmentId: environment.outputs.id
    image: apiImage
    migratorIdentityId: identities.outputs.migrator.id
    migratorClientId: identities.outputs.migrator.clientId
    sqlServerFqdn: sql.outputs.serverFqdn
    databaseName: sql.outputs.databaseNames[0]
    readWriteIdentities: [
      { name: identities.outputs.api.name, clientId: identities.outputs.api.clientId }
    ]
  }
}

module notifierMigration 'modules/migration.bicep' = if (!notifierIsPlaceholder) {
  name: 'notifier-migration'
  params: {
    location: environment.outputs.location
    namePrefix: namePrefix
    jobSuffix: 'notifier-migrate'
    connectionStringName: 'Notifier'
    tags: tags
    environmentId: environment.outputs.id
    image: notifierImage
    migratorIdentityId: identities.outputs.migrator.id
    migratorClientId: identities.outputs.migrator.clientId
    sqlServerFqdn: sql.outputs.serverFqdn
    databaseName: sql.outputs.databaseNames[1]
    readWriteIdentities: [
      { name: identities.outputs.notifier.name, clientId: identities.outputs.notifier.clientId }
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
    serviceBusNamespace: messaging.outputs.fullyQualifiedNamespace
    topicName: messaging.outputs.topicName
    subscriptionName: messaging.outputs.subscriptionName
    apiIdentity: identities.outputs.api
    notifierIdentity: identities.outputs.notifier
    sqlServerFqdn: sql.outputs.serverFqdn
    apiDatabaseName: sql.outputs.databaseNames[0]
    notifierDatabaseName: sql.outputs.databaseNames[1]
    canaryStableRevision: canaryStableRevision
    canaryPercent: canaryPercent
    apiAudience: apiAudience
  }
}

module alerts 'modules/alerts.bicep' = {
  name: 'alerts'
  params: {
    location: location
    namePrefix: namePrefix
    tags: tags
    logAnalyticsWorkspaceName: monitoring.outputs.logAnalyticsWorkspaceName
    serviceBusNamespaceName: messaging.outputs.namespaceName
    alertEmail: alertEmail
    alertWebhookUrl: alertWebhookUrl
    availabilitySlo: availabilitySlo
    latencySloMs: latencySloMs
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
output migrationJobNames array = concat(
  apiIsPlaceholder ? [] : [apiMigration!.outputs.name],
  notifierIsPlaceholder ? [] : [notifierMigration!.outputs.name])
output sqlServerName string = sql.outputs.serverName
output serviceBusNamespace string = messaging.outputs.namespaceName
output logAnalyticsWorkspaceName string = monitoring.outputs.logAnalyticsWorkspaceName
