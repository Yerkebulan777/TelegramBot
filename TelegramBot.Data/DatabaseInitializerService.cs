using Dapper;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TelegramBot.Core.Config;

namespace TelegramBot.Data;

/// <summary>
/// Инициализирует схему PostgreSQL при старте как hosted service.
/// Не блокирует старт процесса: схема создаётся в фоне с retry, потому что
/// Docker/Postgres часто ещё не слушают сразу после входа. Остальные hosted-сервисы
/// ждут <see cref="SchemaReadyGate"/> и не ходят в БД до успеха.
/// </summary>
public sealed class DatabaseInitializerService(
    IConfiguration configuration,
    IOptions<FileSystemOptions> fileSystemOptions,
    UncRootPathValidator uncRootPathValidator,
    SchemaReadyGate schemaReadyGate,
    ILogger<DatabaseInitializerService> logger)
    : BackgroundService
{
    private static readonly TimeSpan[] RetryBackoff =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var attempt = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await InitializeSchemaAsync(stoppingToken);
                schemaReadyGate.MarkReady();
                logger.LogInformation("Database schema initialized");
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                attempt++;
                var delay = RetryBackoff[(attempt - 1) % RetryBackoff.Length];
                logger.LogWarning(ex,
                    "Database schema init attempt {Attempt} failed, retrying in {Delay}s",
                    attempt, delay.TotalSeconds);
                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task InitializeSchemaAsync(CancellationToken ct)
    {
        var hasLegacyRootPath = uncRootPathValidator.TryValidate(
            fileSystemOptions.Value.RootPath,
            out var legacyRootPath,
            out _);

        await using var conn = await DataAccessBase.OpenConnectionAsync(
            DataAccessBase.ResolveConnectionString(configuration), ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        try
        {
            // Ждём lock без лимита: иначе Npgsql обрывает команду через 30 с, пока другой процесс держит схему.
            _ = await conn.ExecuteAsync(new CommandDefinition(
                SqlQueries.Schema.AcquireSchemaInitLock, transaction: tx, commandTimeout: 0, cancellationToken: ct));
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreateSessionsTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.EnsureSessionsColumns, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreateCommandsTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.EnsureCommandsColumns, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreateTrackedMessagesTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.MakeTrackedMessagesSessionNullable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.EnsureTrackedMessageLifecycle, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreateNotificationOutboxTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.EnsureNotificationOutboxColumns, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreateRuntimeSettingsTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreateProcessLaunchStateTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreateSchedulesTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.EnsureSchedulesColumns, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreatePowerActionsTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.CreateWorkerIdleStateTable, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Ask.CreateAskQuestionsTable, transaction: tx);
            _ = await conn.ExecuteAsync(new CommandDefinition(SqlQueries.Schema.CreateIndexes, transaction: tx, commandTimeout: 0));
            _ = await conn.ExecuteAsync(new CommandDefinition(SqlQueries.Schema.DropDeadIndexes, transaction: tx, commandTimeout: 0));
            _ = await conn.ExecuteAsync(new CommandDefinition(SqlQueries.Ask.CreateAskQuestionIndexes, transaction: tx, commandTimeout: 0));
            _ = await conn.ExecuteAsync(SqlQueries.Commands.SoftDeleteLegacyCancelled, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.TrackedMessages.ScheduleDeliveredCompletions, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.TrackedMessages.ScheduleMessagesOfDeletedSessions, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.AddCommandsStatusCheck, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.AddSessionsStatusCheck, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.AddNotificationOutboxStatusCheck, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.AddSchedulesKindCheck, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.AddSchedulesActionKindCheck, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.AddPowerActionsKindCheck, transaction: tx);
            _ = await conn.ExecuteAsync(SqlQueries.Schema.AddPowerActionsStatusCheck, transaction: tx);

            if (hasLegacyRootPath)
            {
                _ = await conn.ExecuteAsync(SqlQueries.RuntimeSettings.SeedRootPath, new { RootPath = legacyRootPath }, tx);
            }

            // Есть только в конфигурации Server.
            if (long.TryParse(configuration["TelegramBot:AdminUserId"], out var adminUserId) && adminUserId > 0)
            {
                _ = await conn.ExecuteAsync(
                    SqlQueries.RuntimeSettings.UpsertRootPathAdministratorUserId, new { UserId = adminUserId }, tx);
            }

            await tx.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Database schema initialization failed, rolling back");
            try { await tx.RollbackAsync(CancellationToken.None); }
            catch (Exception rollbackEx) { logger.LogDebug(rollbackEx, "Schema init rollback failed"); }
            throw;
        }
    }
}
