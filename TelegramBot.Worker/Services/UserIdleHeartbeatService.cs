using TelegramBot.Core.Helpers;
using TelegramBot.Data;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Публикует бездействие за компьютером в БД — по нему Server решает, срабатывать ли расписанию (ADR-018).
/// Собственный цикл, а не цикл очереди: долгий claim или drain не должен превращать работающего за компьютером
/// человека в «бездействующего» просроченной записью.
/// </summary>
public sealed class UserIdleHeartbeatService(
    ScheduleDataService scheduleDataService,
    UserIdleReader idleReader,
    SchemaReadyGate schemaReadyGate,
    ILogger<UserIdleHeartbeatService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PublishInterval = TimeSpan.FromSeconds(15);

    // Ввод заметен по уменьшению простоя; такты приходят с зерном до 16 мс, поэтому порог — секунда.
    private static readonly TimeSpan InputSensitivity = TimeSpan.FromSeconds(1);

    private DateTime _lastPublishAt;
    private TimeSpan? _lastPublishedIdle;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await schemaReadyGate.WaitAsync(stoppingToken);
        logger.LogInformation("Idle heartbeat start");
        await PeriodicLoop.RunAsync(PollInterval, PublishCycleAsync,
            ex => logger.LogError(ex, "Idle heartbeat cycle failed"), stoppingToken);
        logger.LogInformation("Idle heartbeat stop");
    }

    private async Task PublishCycleAsync(CancellationToken cancellationToken)
    {
        var idlePeriod = idleReader.TryGetIdlePeriod(out var measured) ? (TimeSpan?)measured : null;
        var now = DateTime.UtcNow;

        // Ввод замечаем сразу: иначе до следующей публикации Server до 15 с считает, что никто не работает.
        var inputSeen = idlePeriod is { } current && _lastPublishedIdle is { } previous && current < previous - InputSensitivity;
        var stateChanged = idlePeriod.HasValue != _lastPublishedIdle.HasValue;
        if (_lastPublishAt != default && now - _lastPublishAt < PublishInterval && !inputSeen && !stateChanged)
        {
            return;
        }

        try
        {
            await scheduleDataService.PublishIdleAsync(idlePeriod, cancellationToken);
            _lastPublishedIdle = idlePeriod;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Запись устареет через ScheduleRules.HeartbeatMaxAge: пока БД недоступна, расписание не сработает.
            logger.LogWarning(ex, "Idle heartbeat failed");
        }

        // И после сбоя — следующая попытка через интервал, а не каждую секунду.
        _lastPublishAt = now;
    }
}
