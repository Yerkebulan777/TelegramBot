using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using TelegramBot.Data.Models;

namespace TelegramBot.Data;

/// <summary>
/// Хранение вопросов /ask: список моделей с успешным экспортом DATA и дневной лимит
/// вопросов под advisory-локом (по образцу CreateSessionWithCommandsAsync).
/// </summary>
public sealed class AskDataService(
    IConfiguration configuration,
    ILogger<AskDataService> logger)
    : DataAccessBase(ResolveConnectionString(configuration), logger)
{
    /// <summary>Модели пользователя с последним успешным экспортом DATA, отсортированные по свежести.</summary>
    public async Task<IReadOnlyList<ModelDataExport>> GetLatestDataExportsAsync(long userId, int limit)
    {
        await using var conn = await CreateOpenConnectionAsync();
        var rows = await conn.QueryAsync<ModelDataExport>(
            SqlQueries.Ask.GetLatestDataExports,
            new { UserId = userId, Limit = limit });

        return rows.ToList().AsReadOnly();
    }

    /// <summary>
    /// Регистрирует вопрос /ask под advisory-локом с проверкой дневного лимита до INSERT.
    /// Возвращает false, если лимит исчерпан (транзакция откатывается без вставки).
    /// </summary>
    public async Task<bool> TryRegisterQuestionAsync(long userId, string filePath, int maxQuestionsPerDay)
    {
        // 0 — /ask отключён конфигурацией, а не «без лимита».
        if (maxQuestionsPerDay <= 0)
        {
            return false;
        }

        await using var conn = await CreateOpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await conn.ExecuteAsync(SqlQueries.Ask.AcquireAskLock, new { UserId = userId }, tx);

        var askedToday = await conn.QuerySingleAsync<int>(
            SqlQueries.Ask.CountQuestionsByUserSince,
            new { UserId = userId, SinceUtc = DateTime.UtcNow.AddDays(-1) },
            tx);

        if (askedToday >= maxQuestionsPerDay)
        {
            await tx.RollbackAsync();
            Logger.LogWarning(
                "Ask rejected: daily question limit for user {UserId}, asked={Asked}, limit={Limit}",
                userId, askedToday, maxQuestionsPerDay);
            return false;
        }

        _ = await conn.ExecuteAsync(
            SqlQueries.Ask.InsertAskQuestion,
            new { UserId = userId, FilePath = filePath },
            tx);

        await tx.CommitAsync();
        return true;
    }
}
