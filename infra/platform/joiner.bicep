// 讓一個身分可以把 app 部署進這個 RG 裡的 Container Apps 環境
targetScope = 'resourceGroup'

param principalId string
param roleDefinitionId string

resource assignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(resourceGroup().id, principalId, roleDefinitionId)
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: roleDefinitionId
    description: 'prod deploys into the shared dev Container Apps environment (free trial allows only one)'
  }
}
