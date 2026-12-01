// API Management（Consumption tier：用多少付多少、建立比較快）
// 所有請求都要帶 subscription key，而且有限流。
param location string
param name string
param tags object
param publisherEmail string
param backendUrl string

@description('每個 subscription key 在 renewalPeriod 秒內最多幾次')
param rateLimitCalls int = 10
param rateLimitRenewalPeriod int = 60

resource apim 'Microsoft.ApiManagement/service@2023-09-01-preview' = {
  name: name
  location: location
  tags: tags
  sku: {
    name: 'Consumption'
    capacity: 0
  }
  properties: {
    publisherEmail: publisherEmail
    publisherName: 'azure-devops-lab'
  }
}

// 直接從 API 自己提供的 OpenAPI 文件匯入，端點有變就重跑一次部署
resource api 'Microsoft.ApiManagement/service/apis@2023-09-01-preview' = {
  parent: apim
  name: 'incidents-api'
  properties: {
    displayName: 'Incident API'
    path: 'incidents-api'
    protocols: ['https']
    serviceUrl: backendUrl
    subscriptionRequired: true
    format: 'openapi+json-link'
    value: '${backendUrl}/openapi/v1.json'
  }
}

resource policy 'Microsoft.ApiManagement/service/apis/policies@2023-09-01-preview' = {
  parent: api
  name: 'policy'
  properties: {
    format: 'rawxml'
    // 注意：Bicep 的 ''' 多行字串不能放 ${}，所以這裡用一般字串
    value: '<policies><inbound><base /><rate-limit calls="${rateLimitCalls}" renewal-period="${rateLimitRenewalPeriod}" /></inbound><backend><base /></backend><outbound><base /></outbound><on-error><base /></on-error></policies>'
  }
}

// 給展示用的 subscription；key 不放在 output，用 portal 或 az rest 取
resource demoSubscription 'Microsoft.ApiManagement/service/subscriptions@2023-09-01-preview' = {
  parent: apim
  name: 'demo'
  properties: {
    displayName: 'Demo client'
    scope: '/apis/${api.name}'
    state: 'active'
  }
}

output apimName string = apim.name
output apiBaseUrl string = '${apim.properties.gatewayUrl}/${api.properties.path}'
