// 告警：以 SLO（服務水準目標）為準，而不是「錯誤超過幾次」。
//
// 例如可用率 SLO 99.5%：每月最多 0.5% 的請求可以失敗，這 0.5% 叫「錯誤預算」。
// 看的是錯誤預算燒得多快（burn rate）：
//   - 快速燒：最近 1 小時的錯誤率 > 預算的 14.4 倍 → 這樣下去 2 天多就燒完整個月的預算，要馬上處理
//   - 慢慢燒：最近 6 小時的錯誤率 > 預算的 6 倍 → 不用半夜叫人，但上班要看
// 這樣偶爾幾個錯誤不會一直吵人，真的出事又能很快知道。
param location string
param namePrefix string
param tags object
param logAnalyticsWorkspaceName string
param serviceBusNamespaceName string
param alertEmail string
@secure()
param alertWebhookUrl string
param availabilitySlo string
param latencySloMs int

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' existing = {
  name: logAnalyticsWorkspaceName
}

resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' existing = {
  name: serviceBusNamespaceName
}

var notify = !empty(alertEmail) || !empty(alertWebhookUrl)

// 通知送到哪裡：信箱、或 webhook（Teams 頻道、值班系統）。正式環境通常是值班系統，不是個人信箱
resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = if (notify) {
  name: '${namePrefix}-ag'
  location: 'global'
  tags: tags
  properties: {
    groupShortName: 'incident'
    enabled: true
    emailReceivers: empty(alertEmail) ? [] : [
      { name: 'owner', emailAddress: alertEmail, useCommonAlertSchema: true }
    ]
    webhookReceivers: empty(alertWebhookUrl) ? [] : [
      { name: 'on-call', serviceUri: alertWebhookUrl, useCommonAlertSchema: true }
    ]
  }
}

var actions = notify ? { actionGroups: [actionGroup.id] } : {}

// 只算真的請求：健康檢查不算；4xx 是使用者送錯（例如 409 狀態順序不對），不算服務失敗
var apiRequests = 'AppRequests | where AppRoleName endswith "-api" and Name !has "health"'

var burnRateRules = [
  {
    name: 'fast-burn'
    display: 'API error budget burning fast (1h > 14.4x)'
    severity: 1
    window: 'PT1H'
    frequency: 'PT5M'
    burnRate: '14.4'
  }
  {
    name: 'slow-burn'
    display: 'API error budget burning slowly (6h > 6x)'
    severity: 3
    window: 'PT6H'
    frequency: 'PT30M'
    burnRate: '6'
  }
]

resource burnRate 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = [for rule in burnRateRules: {
  name: '${namePrefix}-slo-${rule.name}'
  location: location
  tags: tags
  properties: {
    displayName: '${namePrefix}: ${rule.display}'
    description: 'Availability SLO ${availabilitySlo}%. Error rate above ${rule.burnRate}x the error budget.'
    severity: rule.severity
    enabled: true
    scopes: [workspace.id]
    evaluationFrequency: rule.frequency
    windowSize: rule.window
    criteria: {
      allOf: [
        {
          // 請求太少時不判斷（例如半夜只有 3 個請求、1 個失敗，不代表服務壞了）
          // 錯誤預算 = 1 - SLO；用 KQL 算（ARM 的運算只支援整數）
          query: '${apiRequests} | summarize total = count(), failed = countif(toint(ResultCode) >= 500) | where total >= 20 and todouble(failed) / total > (1 - ${availabilitySlo} / 100.0) * ${rule.burnRate}'
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 }
        }
      ]
    }
    actions: actions
  }
}]

resource latency 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = {
  name: '${namePrefix}-slo-latency'
  location: location
  tags: tags
  properties: {
    displayName: '${namePrefix}: API p95 latency above ${latencySloMs} ms (15 min)'
    severity: 2
    enabled: true
    scopes: [workspace.id]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      allOf: [
        {
          query: '${apiRequests} | summarize n = count(), p95 = percentile(DurationMs, 95) | where n >= 20 and p95 > ${latencySloMs}'
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 }
        }
      ]
    }
    actions: actions
  }
}

// outbox 一直送不出去：單子有在改，但事件卡在資料庫裡，Notifier 收不到
resource outboxStuck 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = {
  name: '${namePrefix}-outbox-stuck'
  location: location
  tags: tags
  properties: {
    displayName: '${namePrefix}: events are not being sent (outbox keeps failing)'
    severity: 2
    enabled: true
    scopes: [workspace.id]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      allOf: [
        {
          query: 'AppTraces | where Message has "Outbox dispatch failed"'
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 3
          failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 }
        }
      ]
    }
    actions: actions
  }
}

// 有訊息進了 dead-letter：Notifier 處理不了，要有人看是資料有問題還是程式有 bug
resource deadLetters 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: '${namePrefix}-dead-letters'
  location: 'global'
  tags: tags
  properties: {
    description: 'A message was moved to a dead-letter queue.'
    severity: 2
    enabled: true
    scopes: [serviceBus.id]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT5M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'deadlettered'
          criterionType: 'StaticThresholdCriterion'
          metricNamespace: 'Microsoft.ServiceBus/namespaces'
          metricName: 'DeadletteredMessages'
          operator: 'GreaterThan'
          threshold: 0
          timeAggregation: 'Maximum'
        }
      ]
    }
    actions: notify ? [{ actionGroupId: actionGroup.id }] : []
  }
}
