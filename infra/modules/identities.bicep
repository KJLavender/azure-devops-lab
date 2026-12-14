// 每個服務自己的 Managed Identity（user-assigned）。
// 跟 system-assigned 比，好處是可以先建好、先給權限，app 第一次啟動時權限已經生效，
// 不會出現「剛部署完幾分鐘內 403」的情況；app 刪掉重建，身分和權限也還在。
param location string
param namePrefix string
param tags object

resource api 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${namePrefix}-api-id'
  location: location
  tags: tags
}

resource notifier 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${namePrefix}-notifier-id'
  location: location
  tags: tags
}

// 只給 migration Job 用：是 SQL Server 的 Entra 管理員，可以改表結構、建立資料庫使用者。
// API 平常用的身分只有讀寫資料的權限，改不了表。
resource migrator 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${namePrefix}-migrator-id'
  location: location
  tags: tags
}

output api object = { id: api.id, name: api.name, clientId: api.properties.clientId, principalId: api.properties.principalId }
output notifier object = { id: notifier.id, name: notifier.name, clientId: notifier.properties.clientId, principalId: notifier.properties.principalId }
output migrator object = { id: migrator.id, name: migrator.name, clientId: migrator.properties.clientId, principalId: migrator.properties.principalId }
