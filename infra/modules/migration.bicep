// 更新資料表的 Container Apps Job：跟服務用同一個 image，帶 migrate 參數，做完就結束。
// CD 會先部署這個 Job、手動觸發、等它成功，才換新版本的服務。
// 它也負責把服務的 Managed Identity 建成資料庫使用者（只給讀寫權限）。
param location string
param namePrefix string
@description('Job 名稱的後半段，例如 api-migrate')
param jobSuffix string
@description('服務讀的連線字串名稱，例如 Incidents（環境變數 ConnectionStrings__Incidents）')
param connectionStringName string
param tags object
param environmentId string
param image string
param migratorIdentityId string
param migratorClientId string
param sqlServerFqdn string
param databaseName string

@description('要建成資料庫使用者、給讀寫權限的 Managed Identity：[{ name, clientId }]')
param readWriteIdentities array

resource job 'Microsoft.App/jobs@2024-03-01' = {
  name: '${namePrefix}-${jobSuffix}'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: { '${migratorIdentityId}': {} }
  }
  properties: {
    environmentId: environmentId
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 600
      // serverless 資料庫在暫停中時，第一次連線要等它醒來，失敗就再試一次
      replicaRetryLimit: 1
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
    }
    template: {
      containers: [
        {
          name: 'migrate'
          image: image
          args: ['migrate']
          resources: { cpu: json('0.25'), memory: '0.5Gi' }
          env: concat([
            { name: 'AZURE_CLIENT_ID', value: migratorClientId }
            {
              name: 'ConnectionStrings__${connectionStringName}'
              // 沒有密碼：用 Managed Identity 登入（User Id 是這個身分的 client ID）
              value: 'Server=tcp:${sqlServerFqdn},1433;Database=${databaseName};Authentication=Active Directory Managed Identity;User Id=${migratorClientId};Encrypt=True;Connect Timeout=120'
            }
          ], flatten(map(range(0, length(readWriteIdentities)), i => [
            { name: 'Database__GrantReadWrite__${i}__Name', value: readWriteIdentities[i].name }
            { name: 'Database__GrantReadWrite__${i}__ClientId', value: readWriteIdentities[i].clientId }
          ])))
        }
      ]
    }
  }
}

output name string = job.name
