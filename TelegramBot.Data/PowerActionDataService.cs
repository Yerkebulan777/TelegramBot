using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;

namespace TelegramBot.Data;

/// <summary>Очередь действий над питанием машины Worker: Server ставит, Worker забирает и закрывает.</summary>
public sealed class PowerActionDataService(
    IConfiguration configuration,
    ILogger<PowerActionDataService> logger)
    : DataAccessBase(ResolveConnectionString(configuration), logger)
{
    private const string StalePendingMessage = "Worker не ответил за 5 минут — действие не выполнено.";
    private const string StaleProcessingMessage = "Worker не подтвердил выполнение за 5 минут.";

    /// <summary>Ставит действие. <c>null</c> — активное действие уже есть (отмена не дублируется).</summary>
    public async Task<long?> CreateAsync(
        string kind, long userId, long? scheduleId = null, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
            SqlQueries.PowerActions.Insert,
            new
            {
                Kind = kind,
                ScheduleId = scheduleId,
                UserId = userId,
                AbortKind = PowerActionKinds.Abort,
                MaxAgeSeconds = (int)PowerActionRules.Expiry.TotalSeconds
            },
            cancellationToken: cancellationToken));
    }

    /// <summary>Забирает одно ожидающее действие; отмену — раньше остальных.</summary>
    public async Task<PowerActionItem?> ClaimPendingAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return await conn.QuerySingleOrDefaultAsync<PowerActionItem>(new CommandDefinition(
            SqlQueries.PowerActions.ClaimPending,
            new { MaxAgeSeconds = (int)PowerActionRules.Expiry.TotalSeconds },
            cancellationToken: cancellationToken));
    }

    public Task MarkDoneAsync(long actionId, string message, CancellationToken cancellationToken = default) =>
        WriteOutcomeAsync(SqlQueries.PowerActions.MarkDone, actionId, message, cancellationToken);

    public Task MarkFailedAsync(long actionId, string message, CancellationToken cancellationToken = default) =>
        WriteOutcomeAsync(SqlQueries.PowerActions.MarkFailed, actionId, message, cancellationToken);

    /// <summary>Не выполнено и не завершено за срок действия — закрывается ошибкой, чтобы показать администратору.</summary>
    public async Task<int> ExpireStaleAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return await conn.ExecuteAsync(new CommandDefinition(
            SqlQueries.PowerActions.ExpireStale,
            new
            {
                MaxAgeSeconds = (int)PowerActionRules.Expiry.TotalSeconds,
                PendingMessage = StalePendingMessage,
                ProcessingMessage = StaleProcessingMessage
            },
            cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<PowerActionItem>> GetUnreportedAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return (await conn.QueryAsync<PowerActionItem>(new CommandDefinition(
            SqlQueries.PowerActions.GetUnreported, cancellationToken: cancellationToken))).AsList();
    }

    public async Task MarkReportedAsync(long actionId, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        _ = await conn.ExecuteAsync(new CommandDefinition(
            SqlQueries.PowerActions.MarkReported, new { ActionId = actionId }, cancellationToken: cancellationToken));
    }

    /// <summary>Перезагрузка или выключение, которые ещё можно отменить.</summary>
    public async Task<PowerActionItem?> GetAbortableAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return await conn.QuerySingleOrDefaultAsync<PowerActionItem>(new CommandDefinition(
            SqlQueries.PowerActions.GetAbortable,
            new { WindowSeconds = PowerActionRules.CountdownSeconds },
            cancellationToken: cancellationToken));
    }

    private async Task WriteOutcomeAsync(string sql, long actionId, string message, CancellationToken cancellationToken)
    {
        try
        {
            await using var conn = await CreateOpenConnectionAsync(cancellationToken);
            var affected = await conn.ExecuteAsync(new CommandDefinition(
                sql, new { ActionId = actionId, Message = message }, cancellationToken: cancellationToken));
            if (affected == 0)
            {
                Logger.LogWarning("Power action outcome not written: id={ActionId}, not processing", actionId);
            }
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Power action outcome failed: id={ActionId}", actionId);
        }
    }
}
