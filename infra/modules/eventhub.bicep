// Event Hub（傳事件）+ Storage（Notifier 存讀取進度 checkpoint）
// 兩者都關掉金鑰登入，只能用 Managed Identity（Entra ID）存取，所以沒有連線字串可以外洩。
param location string
param namePrefix string
param suffix string
param environmentName string
param tags object

resource namespace 'Microsoft.EventHub/namespaces@2024-01-01' = {
  name: '${namePrefix}-ehns-${suffix}'
  location: location
  tags: tags
  sku: {
    name: 'Basic'
    tier: 'Basic'
    capacity: 1
  }
  properties: {
    disableLocalAuth: true
    minimumTlsVersion: '1.2'
  }
}

resource hub 'Microsoft.EventHub/namespaces/eventhubs@2024-01-01' = {
  parent: namespace
  name: 'incident-events'
  properties: {
    partitionCount: 2
    messageRetentionInDays: 1
  }
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: take('stinc${environmentName}${suffix}', 24)
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: storage
  name: 'default'
}

resource checkpoints 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'checkpoints'
}

output namespaceName string = namespace.name
output eventHubName string = hub.name
output storageAccountName string = storage.name
output checkpointContainerName string = checkpoints.name
