using System.Security.Cryptography;
using System.Text;
using Incidents.Domain;

namespace Incidents.Application;

/// <summary>
/// 三個使用案例：回報、指派、結案。
/// 流程都一樣：拿出 Incident → 讓 Domain 判斷能不能做 → 存回去。
/// 事件不在這裡送：Repository 存資料時會把事件一起寫進 outbox，背景程式再送出去。
/// </summary>
public sealed class IncidentService(IIncidentRepository repository, TimeProvider clock)
{
    public const int IdempotencyKeyMaxLength = 100;

    /// <param name="idempotencyKey">
    /// 呼叫端自己產生的一把 key（例如設備監控用「機台 + 這次過熱的時間」）。
    /// 網路斷線後重送同一個請求時帶同一把 key，就不會開出兩張單。
    /// </param>
    /// <param name="by">誰回報的（登入的人或系統），會記進稽核紀錄。</param>
    public async Task<ReportResult> ReportAsync(
        string title, string description, string by, string? idempotencyKey = null, CancellationToken ct = default)
    {
        IdempotencyRecord? key = null;
        if (idempotencyKey is not null)
        {
            if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > IdempotencyKeyMaxLength)
                throw new DomainException($"Idempotency-Key 要是 1 到 {IdempotencyKeyMaxLength} 個字。");

            var hash = RequestHash(title, description);
            var replay = await ReplayAsync(idempotencyKey, hash, ct);
            if (replay is not null) return replay;
            key = new IdempotencyRecord(idempotencyKey, hash, Guid.Empty, clock.GetUtcNow());
        }

        var incident = Incident.Report(title, description, by, clock.GetUtcNow());
        try
        {
            await repository.AddAsync(incident, key is null ? null : key with { IncidentId = incident.Id }, ct);
        }
        catch (DuplicateIdempotencyKeyException)
        {
            // 兩個重送的請求幾乎同時到：另一個先存成功了，這個就回傳它建立的那筆
            return await ReplayAsync(key!.Key, key.RequestHash, ct)
                   ?? throw new InvalidOperationException("Idempotency key 存在但找不到紀錄。");
        }
        return new ReportResult(IncidentDto.From(incident), Replayed: false);
    }

    public async Task<IncidentDto> AssignAsync(Guid id, string assignee, string by, CancellationToken ct = default)
    {
        var incident = await LoadAsync(id, ct);
        incident.Assign(assignee, by, clock.GetUtcNow());
        await repository.UpdateAsync(incident, ct);
        return IncidentDto.From(incident);
    }

    public async Task<IncidentDto> ResolveAsync(Guid id, string resolution, string by, CancellationToken ct = default)
    {
        var incident = await LoadAsync(id, ct);
        incident.Resolve(resolution, by, clock.GetUtcNow());
        await repository.UpdateAsync(incident, ct);
        return IncidentDto.From(incident);
    }

    public async Task<IncidentDto> GetAsync(Guid id, CancellationToken ct = default) =>
        IncidentDto.From(await LoadAsync(id, ct));

    public async Task<IReadOnlyList<IncidentDto>> ListAsync(CancellationToken ct = default) =>
        (await repository.ListAsync(ct)).Select(IncidentDto.From).ToList();

    public async Task<IReadOnlyList<IncidentHistoryEntry>> HistoryAsync(Guid id, CancellationToken ct = default)
    {
        await LoadAsync(id, ct); // 不存在就 404
        return await repository.HistoryAsync(id, ct);
    }

    private async Task<Incident> LoadAsync(Guid id, CancellationToken ct) =>
        await repository.GetAsync(id, ct) ?? throw new IncidentNotFoundException(id);

    private async Task<ReportResult?> ReplayAsync(string key, string hash, CancellationToken ct)
    {
        var existing = await repository.FindIdempotencyKeyAsync(key, ct);
        if (existing is null) return null;
        if (existing.RequestHash != hash) throw new IdempotencyKeyReusedException(key);
        return new ReportResult(IncidentDto.From(await LoadAsync(existing.IncidentId, ct)), Replayed: true);
    }

    private static string RequestHash(string title, string description) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{title?.Trim()}\n{description?.Trim()}")));
}
