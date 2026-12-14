using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Incidents.Infrastructure.Outbox;

/// <summary>outbox 的存取：SQL Server 版和記憶體版各一個實作。</summary>
public interface IOutboxStore
{
    /// <summary>
    /// 取出最舊的一批還沒送的訊息交給 <paramref name="send"/>。
    /// 成功 → 標記已送；失敗 → 記下錯誤、訊息留著下次再送，然後把例外往外丟。
    /// <para>
    /// 同一時間只有一個呼叫者能處理（API 開多個 replica 時只有一台在送，順序才不會亂）。
    /// 別人正在處理時直接回 0。
    /// </para>
    /// </summary>
    /// <returns>這次送出的筆數。</returns>
    Task<int> ProcessBatchAsync(
        int maxCount,
        Func<IReadOnlyList<OutboxMessage>, CancellationToken, Task> send,
        CancellationToken ct);

    /// <summary>清掉早就送出的 outbox 訊息和過期的 idempotency key，避免表一直長大。</summary>
    Task<int> CleanupAsync(DateTimeOffset sentBefore, DateTimeOffset keysBefore, CancellationToken ct);
}

/// <summary>把 outbox 的訊息送出去（雲端送 Event Hub，本機寫 log）。</summary>
public interface IEventPublisher
{
    Task PublishAsync(IReadOnlyList<OutboxMessage> messages, CancellationToken ct);
}

public sealed class OutboxOptions
{
    /// <summary>沒有新事件時，多久去資料庫看一次（其他 replica 寫進來的事件靠這個發現）。</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);
    public int BatchSize { get; set; } = 50;
    /// <summary>連續失敗時，等待時間從 1 秒開始加倍，最多等這麼久。</summary>
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan KeepSentMessagesFor { get; set; } = TimeSpan.FromDays(7);
    public TimeSpan KeepIdempotencyKeysFor { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// 同一個程式裡有新事件寫進 outbox 時叫醒 dispatcher，不用等下一次輪詢，
/// 看板和 Notifier 幾乎馬上就能收到。
/// </summary>
public sealed class OutboxSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Notify()
    {
        try { _signal.Release(); }
        catch (SemaphoreFullException) { /* 已經叫過了 */ }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

/// <summary>
/// 背景程式：一直把 outbox 裡還沒送的事件送出去。
/// 送失敗（例如 Event Hub 暫時連不上）時訊息還在資料庫裡，等一下再試，不會掉。
/// 代價是同一個事件可能送兩次（送出去了、但標記已送之前程式掛掉），所以接收端要用 EventId 去重。
/// </summary>
public sealed class OutboxDispatcher(
    IServiceScopeFactory scopes,
    IEventPublisher publisher,
    OutboxSignal signal,
    OutboxOptions options,
    TimeProvider clock,
    ILogger<OutboxDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        var nextCleanup = clock.GetUtcNow();

        while (!stoppingToken.IsCancellationRequested)
        {
            var sent = 0;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var store = scope.ServiceProvider.GetRequiredService<IOutboxStore>();

                sent = await store.ProcessBatchAsync(options.BatchSize, publisher.PublishAsync, stoppingToken);
                if (failures > 0)
                    logger.LogInformation("Outbox is sending again after {Failures} failed attempt(s)", failures);
                failures = 0;

                if (clock.GetUtcNow() >= nextCleanup)
                {
                    var now = clock.GetUtcNow();
                    var removed = await store.CleanupAsync(
                        now - options.KeepSentMessagesFor, now - options.KeepIdempotencyKeysFor, stoppingToken);
                    if (removed > 0) logger.LogInformation("Outbox cleanup removed {Count} old row(s)", removed);
                    nextCleanup = now + options.CleanupInterval;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                failures++;
                logger.LogError(ex, "Outbox dispatch failed (attempt {Failures}); the events stay in the outbox and will be retried", failures);
            }

            try
            {
                if (failures > 0)
                    await Task.Delay(Backoff(failures), clock, stoppingToken);
                else if (sent < options.BatchSize)
                    await signal.WaitAsync(options.PollInterval, stoppingToken);
                // 剛好拿滿一批：後面可能還有，馬上再拿
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private TimeSpan Backoff(int failures)
    {
        var seconds = Math.Min(Math.Pow(2, failures - 1), options.MaxBackoff.TotalSeconds);
        return TimeSpan.FromSeconds(seconds);
    }
}
