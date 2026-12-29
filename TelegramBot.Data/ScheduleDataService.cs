using System.Data;
using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;

namespace TelegramBot.Data;

/// <summary>
/// Хранит расписания и срабатывает их. Действие и сдвиг строки — одна транзакция: сбой между ними
/// не теряет и не удваивает срабатывание. Здесь же — бездействие за компьютером: его публикует Worker,
/// а читает Server перед срабатыванием (ADR-018).
/// </summary>
public sealed class ScheduleDataService(
    IConfiguration configuration,
    ILogger<ScheduleDataService> logger)
    : DataAccessBase(ResolveConnectionString(configuration), logger)
{
    public async Task<long> CreateAsync(
        ScheduleDraft draft, DateTime nextDueAt, long createdByUserId, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("Kind", draft.Kind);
        parameters.Add("ActionKind", draft.ActionKind);
        parameters.Add("DaysOfWeek", draft.DaysOfWeek);
        parameters.Add("LocalDueTime", draft.LocalDueTime is { } localTime ? localTime : null, DbType.Time);
        parameters.Add("NextDueAt", nextDueAt);
        parameters.Add("CreatedByUserId", createdByUserId);

        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return await conn.ExecuteScalarAsync<long>(new CommandDefinition(
            SqlQueries.Schedules.Insert, parameters, cancellationToken: cancellationToken));
    }

    public async Task<bool> DeleteAsync(long scheduleId, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return await conn.ExecuteAsync(new CommandDefinition(
            SqlQueries.Schedules.Delete, new { ScheduleId = scheduleId }, cancellationToken: cancellationToken)) > 0;
    }

    public async Task<IReadOnlyList<ScheduleItem>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return (await conn.QueryAsync<ScheduleItem>(new CommandDefinition(
            SqlQueries.Schedules.List, cancellationToken: cancellationToken))).AsList();
    }

    /// <summary>
    /// Срабатывает наступившие расписания — только при подтверждённом бездействии за компьютером
    /// (<see cref="ScheduleIdleGate"/>). За компьютером работают — задание переносится, максимум
    /// <see cref="ScheduleRules.MaxPostpones"/> раз, исчерпаны — пропускается. Опоздавшее больше чем на
    /// <paramref name="missedGrace"/> не выполняется: выключение через час после времени — сюрприз, а не расписание.
    /// Еженедельное сдвигается, разовое удаляется.
    /// </summary>
    public async Task<IReadOnlyList<ScheduleFireResult>> FireDueAsync(
        TimeSpan missedGrace, DateTime nowUtc, TimeZoneInfo zone, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var conn = await CreateOpenConnectionAsync(cancellationToken);
            await using var tx = await conn.BeginTransactionAsync(cancellationToken);
            var due = (await conn.QueryAsync<ScheduleItem>(new CommandDefinition(
                SqlQueries.Schedules.ClaimDue, transaction: tx, cancellationToken: cancellationToken))).AsList();
            if (due.Count == 0)
            {
                return [];
            }

            // Итог видит действующий администратор; создатель — запасной адрес.
            var admin = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                SqlQueries.RuntimeSettings.GetRootPathAdministratorUserId, transaction: tx, cancellationToken: cancellationToken));
            var adminUserId = long.TryParse(admin, out var parsed) && parsed > 0 ? parsed : (long?)null;

            // Бездействие и порог читаем, только когда есть наступившие: пустой тик обходится одним запросом.
            var idle = await ReadIdleAsync(conn, tx, cancellationToken);
            var idleThreshold = ParseIdleThreshold(await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                SqlQueries.RuntimeSettings.GetScheduleIdleMinutes, transaction: tx, cancellationToken: cancellationToken)));

            var results = new List<ScheduleFireResult>(due.Count);
            foreach (var schedule in due)
            {
                var userId = adminUserId ?? schedule.CreatedByUserId;
                DateTime? nextDueAt = null;
                var broken = false;
                if (schedule.Kind == ScheduleKinds.Weekly && schedule.LocalDueTime is { } localTime)
                {
                    try
                    {
                        nextDueAt = ScheduleCalculator.GetNextWeeklyUtc(schedule.DaysOfWeek, localTime, zone, nowUtc);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidTimeZoneException)
                    {
                        // Следующее срабатывание не считается (DaysOfWeek = 0 — только правкой БД). Строку удаляем:
                        // иначе её исключение каждый тик откатывало бы всю пачку, и остальные расписания стоят.
                        broken = true;
                        Logger.LogError(ex, "Broken schedule removed: id={ScheduleId}, days={DaysOfWeek}",
                            schedule.ScheduleId, schedule.DaysOfWeek);
                    }
                }

                var (outcome, missReason) = broken
                    ? (ScheduleOutcome.Missed, (ScheduleMissReason?)null)
                    : ScheduleIdleGate.Evaluate(
                        idle, idleThreshold, schedule.NextDueAt < nowUtc - missedGrace, schedule.PostponeCount);

                if (outcome == ScheduleOutcome.Postpone)
                {
                    // Бездействие не подтвердилось, попытки не исчерпаны: попытка повторится через PostponeInterval.
                    _ = await conn.ExecuteAsync(new CommandDefinition(
                        SqlQueries.Schedules.Postpone,
                        new { schedule.ScheduleId, NextDueAt = nowUtc + ScheduleRules.PostponeInterval }, tx,
                        cancellationToken: cancellationToken));
                    results.Add(new ScheduleFireResult(schedule, outcome, null, userId));
                    continue;
                }

                long? actionId = null;
                if (outcome == ScheduleOutcome.Fire)
                {
                    actionId = await conn.ExecuteScalarAsync<long?>(new CommandDefinition(
                        SqlQueries.PowerActions.Insert,
                        new
                        {
                            Kind = schedule.ActionKind,
                            ScheduleId = (long?)schedule.ScheduleId,
                            UserId = userId,
                            AbortKind = PowerActionKinds.Abort,
                            MaxAgeSeconds = (int)PowerActionRules.Expiry.TotalSeconds
                        },
                        tx,
                        cancellationToken: cancellationToken));
                }

                if (nextDueAt is { } next)
                {
                    _ = await conn.ExecuteAsync(new CommandDefinition(
                        SqlQueries.Schedules.Advance, new { schedule.ScheduleId, NextDueAt = next }, tx,
                        cancellationToken: cancellationToken));
                }
                else
                {
                    _ = await conn.ExecuteAsync(new CommandDefinition(
                        SqlQueries.Schedules.Delete, new { schedule.ScheduleId }, tx, cancellationToken: cancellationToken));
                }

                results.Add(new ScheduleFireResult(schedule, outcome, actionId, userId)
                {
                    Broken = broken,
                    MissReason = missReason
                });
            }

            await tx.CommitAsync(cancellationToken);
            return results;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to fire due schedules");
            return [];
        }
    }

    /// <summary>Порог бездействия из настроек; записи нет или она испорчена — значение по умолчанию.</summary>
    public async Task<TimeSpan> GetIdleThresholdAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var conn = await CreateOpenConnectionAsync(cancellationToken);
            return ParseIdleThreshold(await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                SqlQueries.RuntimeSettings.GetScheduleIdleMinutes, cancellationToken: cancellationToken)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Failed to read schedule idle threshold");
            return ScheduleRules.DefaultIdleThreshold;
        }
    }

    public async Task SetIdleThresholdAsync(
        TimeSpan threshold, long updatedByUserId, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        _ = await conn.ExecuteAsync(new CommandDefinition(
            SqlQueries.RuntimeSettings.UpsertScheduleIdleMinutes,
            new { Minutes = (int)Math.Round(threshold.TotalMinutes), UpdatedByUserId = updatedByUserId },
            cancellationToken: cancellationToken));
    }

    /// <summary>Публикует бездействие в сессии Worker; <c>null</c> — ввод определить не удалось.</summary>
    public async Task PublishIdleAsync(TimeSpan? idlePeriod, CancellationToken cancellationToken = default)
    {
        var parameters = new DynamicParameters();
        parameters.Add("IdleSeconds", idlePeriod is { } idle ? idle.TotalSeconds : null, DbType.Double);
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        _ = await conn.ExecuteAsync(new CommandDefinition(
            SqlQueries.WorkerIdleState.Upsert, parameters, cancellationToken: cancellationToken));
    }

    /// <summary>Последняя публикация Worker; <c>null</c> — Worker ещё не публиковал.</summary>
    public async Task<WorkerIdleState?> GetIdleAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        return await ReadIdleAsync(conn, null, cancellationToken);
    }

    private static async Task<WorkerIdleState?> ReadIdleAsync(
        NpgsqlConnection conn, NpgsqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var row = await conn.QuerySingleOrDefaultAsync<IdleRow>(new CommandDefinition(
            SqlQueries.WorkerIdleState.Get,
            new { MaxAgeSeconds = (int)ScheduleRules.HeartbeatMaxAge.TotalSeconds },
            transaction,
            cancellationToken: cancellationToken));
        return row is null ? null : new WorkerIdleState(row.IsFresh, row.IdleSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null);
    }

    internal static TimeSpan ParseIdleThreshold(string? value) =>
        int.TryParse(value, out var minutes) && minutes is > 0 and <= 1440
            ? TimeSpan.FromMinutes(minutes)
            : ScheduleRules.DefaultIdleThreshold;

    private sealed class IdleRow
    {
        public bool IsFresh { get; set; }

        public double? IdleSeconds { get; set; }
    }

    /// <summary>
    /// Захватывает session-level advisory lock планировщика между репликами Server; <c>null</c> — его держит другая.
    /// </summary>
    public async Task<SenderLockHolder?> TryAcquireSchedulerLockAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var conn = await TryOpenLockedConnectionAsync(AdvisoryLockIds.Scheduler, cancellationToken);
            return conn is null ? null : new SenderLockHolder(conn, AdvisoryLockIds.Scheduler, Logger);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Failed to acquire scheduler advisory lock");
            return null;
        }
    }
}

/// <summary>
/// Итог проверки одного наступившего расписания. <see cref="ActionId"/> — <c>null</c>, когда оно перенесено,
/// пропущено, повреждено или уже есть активное действие.
/// </summary>
public sealed record ScheduleFireResult(ScheduleItem Schedule, ScheduleOutcome Outcome, long? ActionId, long UserId)
{
    /// <summary>Следующее срабатывание для строки не считалось, и строка удалена.</summary>
    public bool Broken { get; init; }

    public ScheduleMissReason? MissReason { get; init; }
}
