// Azure SQL：只能用 Microsoft Entra 身分登入，沒有 SQL 帳號密碼。
// 管理員是 migration 專用的 Managed Identity；API 的身分由 migration Job 建成資料庫使用者，只有讀寫權限。
param location string
param namePrefix string
param suffix string
param tags object
param adminIdentityName string
param adminClientId string

resource server 'Microsoft.Sql/servers@2023-08-01' = {
  name: '${namePrefix}-sql-${suffix}'
  location: location
  tags: tags
  properties: {
    minimalTlsVersion: '1.2'
    // 公開端點 + 只允許 Azure 內部的連線。正式環境會關掉公開端點，改用 Private Endpoint，
    // 但 Container Apps 環境要先放進 VNet，免費試用的共用環境做不到，所以先這樣。
    publicNetworkAccess: 'Enabled'
    administrators: {
      administratorType: 'ActiveDirectory'
      principalType: 'Application'
      login: adminIdentityName
      // 應用程式和 Managed Identity 當管理員時，這裡填的是 client ID
      sid: adminClientId
      tenantId: subscription().tenantId
      azureADOnlyAuthentication: true
    }
  }
}

// 0.0.0.0 這條規則代表「Azure 裡的服務」，不是整個網路
resource allowAzureServices 'Microsoft.Sql/servers/firewallRules@2023-08-01' = {
  parent: server
  name: 'AllowAllWindowsAzureIps'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

// Serverless + 免費方案：每個資料庫每月 100,000 vCore 秒、32 GB（一個訂用帳戶最多 10 個免費資料庫）。
// 用完就自動暫停到下個月（AutoPause），不會開始計費。
// 注意：API 的 readiness 每 5 秒檢查一次資料庫，資料庫會一直醒著，免費額度大約兩三天會用完。
// 正式環境會用固定規格（provisioned）或付費的 serverless，這裡只是為了不花錢。
@description('每個服務一個資料庫，彼此不讀對方的表')
param databaseNames array = ['incidents', 'notifier']

resource databases 'Microsoft.Sql/servers/databases@2023-08-01' = [for name in databaseNames: {
  parent: server
  name: name
  location: location
  tags: tags
  sku: {
    name: 'GP_S_Gen5_2'
    tier: 'GeneralPurpose'
    family: 'Gen5'
    capacity: 2
  }
  properties: {
    useFreeLimit: true
    freeLimitExhaustionBehavior: 'AutoPause'
    autoPauseDelay: 60
    minCapacity: json('0.5')
    maxSizeBytes: 34359738368
    // 本機備援就好（跨區備援要另外付費）；還原到任一時間點的備份是內建的，預設保留 7 天
    requestedBackupStorageRedundancy: 'Local'
  }
}]

output serverName string = server.name
output serverFqdn string = server.properties.fullyQualifiedDomainName
output databaseNames array = [for (name, i) in databaseNames: databases[i].name]
