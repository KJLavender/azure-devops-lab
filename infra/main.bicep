// 整套環境的入口。一個 Resource Group 一套環境（dev 或 prod）。
//   az deployment group what-if  -g rg-incident-dev -f infra/main.bicep -p infra/main.dev.bicepparam
//   az deployment group create   -g rg-incident-dev -f infra/main.bicep -p infra/main.dev.bicepparam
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

module apps 'modules/containerapps.bicep' = {
  name: 'apps'
  params: {
    location: location
    namePrefix: namePrefix
    tags: tags
    environmentName: environmentName
    logAnalyticsWorkspaceName: monitoring.outputs.logAnalyticsWorkspaceName
    appInsightsName: monitoring.outputs.appInsightsName
    apiImage: apiImage
    notifierImage: notifierImage
    appVersion: appVersion
    forceHealthFail: forceHealthFail
    eventHubNamespaceName: messaging.outputs.namespaceName
    eventHubName: messaging.outputs.eventHubName
    checkpointStorageAccountName: messaging.outputs.storageAccountName
    checkpointContainerName: messaging.outputs.checkpointContainerName
    existingEnvironmentId: existingContainerAppsEnvironmentId
    existingEnvironmentLocation: existingContainerAppsEnvironmentLocation
  }
}

module apim 'modules/apim.bicep' = if (deployApim) {
  name: 'apim'
  params: {
    location: location
    name: '${namePrefix}-apim-${suffix}'
    tags: tags
    publisherEmail: apimPublisherEmail
    backendUrl: apps.outputs.apiUrl
  }
}

output apiUrl string = apps.outputs.apiUrl
output apiAppName string = apps.outputs.apiAppName
output notifierUrl string = apps.outputs.notifierUrl
output notifierAppName string = apps.outputs.notifierAppName
output apimGatewayUrl string = deployApim ? apim!.outputs.apiBaseUrl : ''
output apimName string = deployApim ? apim!.outputs.apimName : ''
output eventHubNamespace string = messaging.outputs.namespaceName
output logAnalyticsWorkspaceName string = monitoring.outputs.logAnalyticsWorkspaceName
