using Microsoft.Extensions.Options;
using TelegramBot.Core.Config;
using TelegramBot.Core.Helpers;
using TelegramBot.Data;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Фоновый сервис автоматической очистки завершённых сессий.
/// Каждый цикл оставляет 15 последних сессий на пользователя и помечает как Deleted
/// сессии старше CompletedSessionRetentionDays дней без pending/processing команд;
/// старше retention+60 дней удаляет Deleted-строки физически.
/// Если CompletedSessionRetentionDays &lt;= 0 — очистка по возрасту отключена, лимит истории остаётся.
/// </summary>
public sealed class SessionCleanupService(
    SessionDataService sessionDataService,
    SchemaReadyGate schemaReadyGate,
    IOptions<WorkerOptions> workerOptions,
    ILogger<SessionCleanupService> logger) : BackgroundService
{
    private readonly WorkerOptions _options = workerOptions.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSeconds = _options.CleanupIntervalSeconds;
        if (intervalSeconds <= 0)
        {
            logger.LogWarning("Cleanup disabled: interval={Interval}s", intervalSeconds);
            return;
        }

        logger.LogInformation(
            "Session cleanup: retention={RetentionDays}d, interval={Interval}s",
            _options.CompletedSessionRetentionDays, intervalSeconds);
        await schemaReadyGate.WaitAsync(stoppingToken);

        await PeriodicLoop.RunAsync(TimeSpan.FromSeconds(intervalSeconds), RunCleanupCycleAsync,
            ex => logger.LogError(ex, "Session cleanup cycle failed"), stoppingToken, runOnStart: false);
    }

    private async Task RunCleanupCycleAsync(CancellationToken ct)
    {
        _ = await sessionDataService.TrimAllStatusHistoryAsync(ct);

        var retentionDays = _options.CompletedSessionRetentionDays;
        if (retentionDays <= 0)
        {
            return;
        }

        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        var deleted = await sessionDataService.SoftDeleteInactiveSessionsOlderThanAsync(cutoff);

        if (deleted > 0)
        {
            logger.LogInformation(
                "Cleaned {Count} inactive sessions <{Cutoff:yyyy-MM-dd} ({RetentionDays}d)",
                deleted, cutoff, retentionDays);
        }

        var purgeCutoff = DateTime.UtcNow.AddDays(-(retentionDays + 60));
        _ = await sessionDataService.PurgeDeletedOlderThanAsync(purgeCutoff);
    }
}
