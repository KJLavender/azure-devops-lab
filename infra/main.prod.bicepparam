using 'main.bicep'

param environmentName = 'prod'
param deployApim = true
param alertEmail = ''
param alertFailedRequestThreshold = 5
// Southeast Asia 目前不接受建立新的 SQL Server（區域容量限制）。prod 的服務跑在 East Asia 的共用環境，
// SQL 放同一區延遲也比較低
param sqlLocation = 'eastasia'
