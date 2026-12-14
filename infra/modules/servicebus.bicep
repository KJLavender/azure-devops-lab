// Service Bus：API 把狀態改變事件送到 topic，Notifier 從自己的 subscription 收。
// 選 Service Bus 而不是 Event Hub：這些是「每一筆都要處理到」的業務事件，量很小。
// Service Bus 有 dead-letter、自動重試、重複偵測、依 session 保證順序；
// Event Hub 比較適合大量的遙測資料（例如機台每秒的溫度）。
// 關掉金鑰登入（disableLocalAuth），只能用 Managed Identity 存取。
param location string
param namePrefix string
param suffix string
param tags object

resource namespace 'Microsoft.ServiceBus/namespaces@2024-01-01' = {
  name: '${namePrefix}-sb-${suffix}'
  location: location
  tags: tags
  // topic 和重複偵測要 Standard 以上
  sku: {
    name: 'Standard'
    tier: 'Standard'
  }
  properties: {
    disableLocalAuth: true
    minimumTlsVersion: '1.2'
  }
}

resource topic 'Microsoft.ServiceBus/namespaces/topics@2024-01-01' = {
  parent: namespace
  name: 'incident-events'
  properties: {
    // MessageId（= EventId）一樣的訊息，1 小時內只收一次。
    // outbox 重送同一個事件（送出去了、但還沒標記已送就掛掉）時，重複的那個會直接被丟掉
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT1H'
    defaultMessageTimeToLive: 'P14D'
    supportOrdering: true
  }
}

resource notifierSubscription 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2024-01-01' = {
  parent: topic
  name: 'notifier'
  properties: {
    // session = IncidentId：同一張單的事件照順序、一次只給一個接收者
    requiresSession: true
    lockDuration: 'PT1M'
    // 一直處理失敗的訊息，試 10 次後移到 dead-letter，不會卡住後面的訊息
    maxDeliveryCount: 10
    deadLetteringOnMessageExpiration: true
    defaultMessageTimeToLive: 'P14D'
  }
}

output namespaceName string = namespace.name
output fullyQualifiedNamespace string = '${namespace.name}.servicebus.windows.net'
output topicName string = topic.name
output subscriptionName string = notifierSubscription.name
