using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using TelegramBot.Core.Models;
using TelegramBot.Data.Models;

namespace TelegramBot.Data;

/// <summary>Итог мягкого удаления сессии. Сообщения уже поставлены на удаление.</summary>
public sealed record SessionDeleteResult(bool Deleted, IReadOnlyList<TrackedMessageReference> Messages);

/// <summary>
/// Service for session data persistence and notifications.
/// </summary>
public sealed class SessionDataService(
    IConfiguration configuration,
    ILogger<SessionDataService> logger)
    : DataAccessBase(ResolveConnectionString(configuration), logger)
{
    private sealed record InsertedRow(string CommandText, string FilePath);

    /// <summary>
    /// Создаёт сессию с командами в одной транзакции. Дубликат определяется парой
    /// (команда, файл) и отсекается точечно уникальным индексом idx_commands_active_unique
    /// через ON CONFLICT DO NOTHING — остальные пары из того же запроса всё равно встают в очередь
    /// (напр. если DWG для файла уже в очереди, а PDF для того же файла — нет, PDF всё равно queued).
    /// SessionId задан только при <see cref="SessionCreateStatus.Created"/>.
    /// Транзакция берёт user-level advisory lock и пересчитывает лимит до INSERT.
    /// </summary>
    public async Task<SessionCreateResult> CreateSessionWithCommandsAsync(
        IReadOnlyList<CommandQueueItem> commandPairs,
        long userId,
        string username,
        string rootPath,
        string? projectName = null,
        string? correlationId = null,
        int maxFilesPerUserPerDay = 0)
    {
        var pairs = commandPairs
            .DistinctBy(pair => (pair.CommandText, pair.FilePath))
            .ToArray();

        if (pairs.Length == 0 || string.IsNullOrWhiteSpace(rootPath))
        {
            throw new ArgumentException("Command pairs and root path must not be empty");
        }

        var distinctFileCount = pairs.Select(pair => pair.FilePath).Distinct(StringComparer.Ordinal).Count();

        await using var conn = await CreateOpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await conn.ExecuteAsync(SqlQueries.Sessions.AcquireUserQueueLock, new { UserId = userId }, tx);

        if (maxFilesPerUserPerDay > 0)
        {
            var queuedToday = await conn.QuerySingleAsync<int>(
                SqlQueries.Sessions.CountQueuedFilesByUserSince,
                new { UserId = userId, SinceUtc = DateTime.UtcNow.AddDays(-1) },
                tx);
            if (distinctFileCount > maxFilesPerUserPerDay - queuedToday)
            {
                await tx.RollbackAsync();
                Logger.LogWarning(
                    "Session rejected: daily file limit for user {UserId}, queued={Queued}, requested={Requested}, limit={Limit}",
                    userId, queuedToday, distinctFileCount, maxFilesPerUserPerDay);
                return SessionCreateResult.DailyLimitExceeded(queuedToday);
            }
        }

        correlationId ??= Guid.NewGuid().ToString("N");
        var sessionId = await conn.QuerySingleAsync<int>(
            SqlQueries.Sessions.Insert,
            new { UserId = userId, Username = username, CorrelationId = correlationId, ProjectName = projectName, FilesAmount = distinctFileCount },
            tx);

        var totalRows = pairs.Length;
        var commandTexts = new string[totalRows];
        var filePaths = new string[totalRows];
        var orders = new int[totalRows];
        var priorities = new int[totalRows];
        var modelPaths = new string?[totalRows];

        for (var i = 0; i < totalRows; i++)
        {
            commandTexts[i] = pairs[i].CommandText;
            filePaths[i] = pairs[i].FilePath;
            orders[i] = i + 1;
            priorities[i] = pairs[i].Priority;
            modelPaths[i] = pairs[i].ModelPaths;
        }

        // ON CONFLICT DO NOTHING отсекает только конфликтующие (команда, файл)-пары —
        // остальные пары из этого же запроса вставляются штатно.
        var insertedRows = (await conn.QueryAsync<InsertedRow>(SqlQueries.Commands.InsertBatch,
            new { SessionId = sessionId, CommandTexts = commandTexts, FilePaths = filePaths, RootPath = rootPath, Orders = orders, Priorities = priorities, ModelPaths = modelPaths },
            tx)).ToList();

        var insertedPairs = insertedRows.Select(r => (r.CommandText, r.FilePath)).ToHashSet();
        var skipped = pairs
            .Select(pair => (Command: pair.CommandText, pair.FilePath))
            .Where(pair => !insertedPairs.Contains(pair))
            .ToArray();
        var conflicts = skipped.Length == 0
            ? new Dictionary<(string, string), CommandConflict>()
            : (await conn.QueryAsync<CommandConflict>(SqlQueries.Commands.GetActiveConflicts,
                new
                {
                    SessionId = sessionId,
                    CommandTexts = skipped.Select(p => p.Command).ToArray(),
                    FilePaths = skipped.Select(p => p.FilePath).ToArray()
                }, tx)).ToDictionary(c => (c.Command, c.FilePath));
        // A conflicting command can finish between INSERT and this SELECT.
        var skippedPairs = skipped.Select(p => conflicts.GetValueOrDefault(p)
            ?? new CommandConflict { Command = p.Command, FilePath = p.FilePath }).ToArray();

        if (insertedRows.Count == 0)
        {
            await tx.RollbackAsync();
            Logger.LogWarning("Session rejected: all (command, file) pairs already active for user {UserId}", userId);
            return SessionCreateResult.AllDuplicates(skippedPairs);
        }

        var queuedFileCount = insertedRows.Select(r => r.FilePath).Distinct().Count();
        if (skippedPairs.Length > 0)
        {
            _ = await conn.ExecuteAsync(SqlQueries.Sessions.UpdateFilesAmount,
                new { SessionId = sessionId, FilesAmount = queuedFileCount },
                tx);
        }

        await tx.CommitAsync();
        Logger.LogInformation("Session created: session={SessionId}, correlationId={CorrelationId}, skipped={SkippedCount}", sessionId, correlationId, skippedPairs.Length);
        return SessionCreateResult.Created(sessionId, queuedFileCount, skippedPairs);
    }

    private const int StatusCommandHistoryLimit = 15;

    /// <summary>
    /// Возвращает отфильтрованный список сессий владельца.
    /// В той же транзакции оставляет последние <see cref="StatusCommandHistoryLimit"/> команд.
    /// </summary>
    public async Task<List<SessionsList>> GetSessionsListFilteredAsync(
        long userId, string filter, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateOpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        var trimmed = await TrimStatusHistoryAsync(conn, tx, userId);
        var result = (await conn.QueryAsync<SessionsList>(new CommandDefinition(
            SqlQueries.Sessions.GetListFiltered,
            new { UserId = userId, Filter = filter },
            tx,
            cancellationToken: cancellationToken))).ToList();
        await tx.CommitAsync(cancellationToken);
        LogStatusTrim(userId, trimmed);
        return result;
    }

    /// <summary>Оставляет последние <see cref="StatusCommandHistoryLimit"/> команд каждому пользователю.</summary>
    public async Task<int> TrimAllStatusHistoryAsync()
    {
        await using var conn = await CreateOpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        var trimmed = await TrimStatusHistoryAsync(conn, tx, userId: null);
        await tx.CommitAsync();
        LogStatusTrim(userId: null, trimmed);
        return trimmed;
    }

    /// <summary>Возвращает статус сессии владельца или null, если сессии нет / чужая / удалена.</summary>
    public async Task<SessionStatus?> GetSessionsStatusAsync(int sessionId, long userId)
    {
        await using var conn = await CreateOpenConnectionAsync();
        return await conn.QuerySingleOrDefaultAsync<SessionStatus>(
            SqlQueries.Sessions.GetStatus, new { SessionId = sessionId, UserId = userId });
    }

    /// <summary>Возвращает готовую сводку завершения сессии для уведомления.</summary>
    public async Task<SessionCompletionSummary> GetSessionCompletionSummaryAsync(int sessionId)
    {
        await using var conn = await CreateOpenConnectionAsync();

        var summary = await conn.QuerySingleOrDefaultAsync<SessionCompletionSummary>(
            SqlQueries.Sessions.GetCompletionSummary,
            new { SessionId = sessionId })
            ?? throw new KeyNotFoundException($"Session {sessionId} not found");

        summary.Commands = [.. await conn.QueryAsync<SessionCommandInfo>(
            SqlQueries.Commands.GetCommandsForCompletion,
            new { SessionId = sessionId })];
        return summary;
    }

    /// <summary>Возвращает команды сессии владельца.</summary>
    public async Task<List<SessionCommands>> GetSessionsCommandsAsync(int sessionId, long userId)
    {
        await using var conn = await CreateOpenConnectionAsync();
        var result = await conn.QueryAsync<SessionCommands>(
            SqlQueries.Commands.GetBySession, new { SessionId = sessionId, UserId = userId });
        return result.ToList();
    }

    /// <summary>Одна команда владельца (опционально в заданной сессии) без загрузки всей сессии.</summary>
    public async Task<SessionCommands?> GetSessionCommandAsync(int commandId, long userId, int? sessionId = null)
    {
        await using var conn = await CreateOpenConnectionAsync();
        return await conn.QuerySingleOrDefaultAsync<SessionCommands>(
            SqlQueries.Commands.GetByIdForOwner, new { CommandId = commandId, SessionId = sessionId, UserId = userId });
    }

    /// <summary>
    /// Мягкое удаление сессии владельца и постановка её сообщений на удаление в одной транзакции.
    /// Отказ, если есть processing.
    /// </summary>
    public async Task<SessionDeleteResult> DeleteSessionAsync(int sessionId, long userId)
    {
        try
        {
            await using var conn = await CreateOpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();
            try
            {
                // Тот же порядок lock, что у terminal completion: без него DeleteSession ↔ Complete — AB-BA deadlock.
                _ = await conn.ExecuteAsync(
                    SqlQueries.Commands.AcquireSessionCompletionLock,
                    new { SessionId = sessionId },
                    tx);

                var affected = await conn.ExecuteAsync(
                    SqlQueries.Sessions.SoftDelete,
                    new { SessionId = sessionId, UserId = userId },
                    tx);

                if (affected == 0)
                {
                    await tx.RollbackAsync();
                    Logger.LogWarning("Failed to delete session {SessionId}: not found, not owned, or processing", sessionId);
                    return new SessionDeleteResult(false, []);
                }

                _ = await conn.ExecuteAsync(SqlQueries.Commands.SoftDeleteBySession,
                    new { SessionId = sessionId }, tx);
                var messages = (await conn.QueryAsync<TrackedMessageReference>(
                    SqlQueries.TrackedMessages.ScheduleDeletionBySession,
                    new { SessionId = sessionId },
                    tx)).ToList();
                await tx.CommitAsync();
                return new SessionDeleteResult(true, messages);
            }
            catch
            {
                await tx.RollbackAsync();
                throw;
            }
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Failed to delete session {SessionId}", sessionId);
            return new SessionDeleteResult(false, []);
        }
    }

    /// <summary>Проверяет, есть ли активные команды в сессии.</summary>
    public async Task<bool> CheckCommandsStatusAsync(int sessionId)
    {
        await using var conn = await CreateOpenConnectionAsync();
        var count = await conn.ExecuteScalarAsync<int>(
            SqlQueries.Commands.CountActive, new { SessionId = sessionId });
        return count > 0;
    }

    /// <summary>Возвращает SessionId по CommandId, только если команда принадлежит userId.</summary>
    public async Task<int?> GetSessionIdByCommandAsync(int commandId, long userId)
    {
        await using var conn = await CreateOpenConnectionAsync();
        return await conn.QuerySingleOrDefaultAsync<int?>(
            SqlQueries.Commands.GetSessionIdByCommandId, new { CommandId = commandId, UserId = userId });
    }

    /// <summary>
    /// null в <paramref name="userId"/> — все пользователи.
    /// Возвращает число помеченных команд. Пустые сессии закрываются вторым оператором той же транзакции.
    /// </summary>
    private async Task<int> TrimStatusHistoryAsync(
        NpgsqlConnection conn, NpgsqlTransaction transaction, long? userId)
    {
        var commandSessionIds = (await conn.QueryAsync<int>(
            SqlQueries.Sessions.SoftDeleteExcessCommands,
            new { UserId = userId, KeepCount = StatusCommandHistoryLimit },
            transaction)).ToArray();

        if (commandSessionIds.Length == 0)
        {
            return 0;
        }

        _ = await conn.QuerySingleAsync<int>(
            SqlQueries.Sessions.SoftDeleteSessionsWithoutCommands,
            new { SessionIds = commandSessionIds.Distinct().ToArray() },
            transaction);
        return commandSessionIds.Length;
    }

    private void LogStatusTrim(long? userId, int deletedCommands)
    {
        if (deletedCommands <= 0)
        {
            return;
        }

        Logger.LogInformation(
            "Trimmed status history: user={UserId}, commands={Count}, keep={Keep}",
            userId, deletedCommands, StatusCommandHistoryLimit);
    }

    /// <summary>Физически удаляет Deleted сессии и их строки старше cutoff (порядок по FK).</summary>
    public async Task<int> PurgeDeletedOlderThanAsync(DateTime cutoffUtc)
    {
        await using var conn = await CreateOpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        _ = await conn.ExecuteAsync(SqlQueries.Sessions.PurgeNotificationOutboxByDeletedSession, new { CutoffUtc = cutoffUtc }, tx);
        _ = await conn.ExecuteAsync(SqlQueries.Sessions.PurgeTrackedMessagesByDeletedSession, new { CutoffUtc = cutoffUtc }, tx);
        _ = await conn.ExecuteAsync(SqlQueries.Sessions.PurgeCommandsByDeletedSession, new { CutoffUtc = cutoffUtc }, tx);
        var purged = await conn.ExecuteAsync(SqlQueries.Sessions.PurgeDeletedSessions, new { CutoffUtc = cutoffUtc }, tx);

        await tx.CommitAsync();

        if (purged > 0)
        {
            Logger.LogInformation("Purged deleted sessions physically: count={Count}, cutoff={CutoffUtc}", purged, cutoffUtc);
        }

        return purged;
    }

    /// <summary>Мягкое удаление неактивных сессий старше cutoff.</summary>
    public async Task<int> SoftDeleteInactiveSessionsOlderThanAsync(DateTime cutoffUtc)
    {
        try
        {
            await using var conn = await CreateOpenConnectionAsync();
            var deletedCount = await conn.QuerySingleAsync<int>(
                SqlQueries.Sessions.SoftDeleteInactiveOlderThan,
                new { CutoffUtc = cutoffUtc });

            if (deletedCount > 0)
            {
                Logger.LogInformation("Auto-cleaned inactive sessions: count={Count}, cutoff={CutoffUtc}",
                    deletedCount, cutoffUtc);
            }

            return deletedCount;
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "Failed to auto-clean inactive sessions older than {CutoffUtc}", cutoffUtc);
            return 0;
        }
    }

}
