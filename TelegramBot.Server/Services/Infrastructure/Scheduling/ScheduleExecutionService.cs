using System.Collections.Concurrent;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;
using TelegramBot.Server.Services.Application;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Infrastructure.Scheduling;

/// <summary>
/// Срабатывание расписаний и отчёты о действиях над питанием. Server, а не Worker: только Server создаёт задания
/// и умеет писать в Telegram (ADR-018). Переживает рестарт: расписание — строка в БД, а не таймер в памяти.
/// </summary>
public sealed class ScheduleExecutionService(
    ScheduleDataService scheduleDataService,
    PowerActionDataService powerActionDataService,
    TelegramOutputService telegramOutput,
    MessageTrackingService messageTrackingService,
    SessionManager sessionManager,
    SchemaReadyGate schemaReadyGate,
    ILogger<ScheduleExecutionService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReportRetryDelay = TimeSpan.FromSeconds(30);
    private const int MaxReportAttempts = 5;

    private readonly ConcurrentDictionary<long, int> _reportFailures = new();
    private DateTime _nextReportAttemptAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Schedule executor start");
        await schemaReadyGate.WaitAsync(stoppingToken);
        await PeriodicLoop.RunAsync(PollInterval, TickAsync,
            ex => logger.LogError(ex, "Schedule cycle failed; retrying on next poll"), stoppingToken);
        logger.LogInformation("Schedule executor stop");
    }

    private async Task TickAsync(CancellationToken cancellationToken)
    {
        await using var lockHolder = await scheduleDataService.TryAcquireSchedulerLockAsync(cancellationToken);
        if (lockHolder == null)
        {
            return;
        }

        // Отчёты вперёд: итог действия должен дойти до администратора, пока идёт countdown.
        await ReportAsync(cancellationToken);
        await powerActionDataService.ExpireStaleAsync(cancellationToken);
        await FireAsync(cancellationToken);
    }

    private async Task FireAsync(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var fired = await scheduleDataService.FireDueAsync(ScheduleRules.MissedGrace, now, TimeZoneInfo.Local, cancellationToken);
        foreach (var result in fired.Where(static result =>
                     result.Broken || result.Outcome != ScheduleOutcome.Fire || result.ActionId is null))
        {
            var schedule = result.Schedule;
            if (result.Outcome == ScheduleOutcome.Postpone && schedule.PostponeCount > 0)
            {
                // О первом переносе уже сообщили: дальше — только итог, «сработало» или «пропущено».
                continue;
            }

            var action = ScheduleFormatter.DescribeAction(schedule.ActionKind);
            // Для разового расписания показываем момент, а не «через сколько»: его время уже прошло.
            var condition = schedule.Kind == ScheduleKinds.Once
                ? ScheduleFormatter.DescribeMoment(schedule.NextDueAt, TimeZoneInfo.Local)
                : ScheduleFormatter.DescribeCondition(schedule, now);
            var text = result.Broken
                ? $"⚠️ Расписание удалено как повреждённое: {action}. Задайте его заново в /schedule."
                : result.Outcome == ScheduleOutcome.Postpone
                    ? $"⏳ {condition} — {action}: за компьютером работают, перенос на " +
                      $"{ScheduleFormatter.FormatDuration(ScheduleRules.PostponeInterval)}. Так до " +
                      $"{ScheduleRules.MaxPostpones} раз, потом расписание пропустится."
                    : schedule.Kind == ScheduleKinds.Once
                        ? $"⚠️ Разовое расписание пропущено: {action} на {condition}, {DescribeMiss(result.MissReason)}."
                        : $"⚠️ Расписание пропущено: {condition} — {action}, {DescribeMiss(result.MissReason)}.";
            if (!await TrySendAsync(result.UserId, text, null, $"missed schedule {schedule.ScheduleId}", cancellationToken))
            {
                // Недоставленные уведомления о пропуске не копим: следующее срабатывание напомнит о себе само.
                logger.LogWarning("Schedule notice not delivered: schedule={ScheduleId}, outcome={Outcome}, user={UserId}",
                    schedule.ScheduleId, result.Outcome, result.UserId);
            }
        }
    }

    /// <summary>Причина пропуска для администратора; <c>null</c> — действие не встало из-за уже активного.</summary>
    private static string DescribeMiss(ScheduleMissReason? reason) =>
        reason switch
        {
            ScheduleMissReason.Late => "машина или бот не работали в это время",
            ScheduleMissReason.Busy => $"за компьютером работали все переносы ({ScheduleFormatter.FormatDuration(ScheduleRules.MaxPostpones * ScheduleRules.PostponeInterval)})",
            ScheduleMissReason.NoWorker => "Worker не работал — бездействие проверить не удалось",
            ScheduleMissReason.NoInputData => "Worker не смог определить ввод — бездействие проверить не удалось",
            _ => "перезагрузка уже была запрошена"
        };

    private async Task ReportAsync(CancellationToken cancellationToken)
    {
        if (DateTime.UtcNow < _nextReportAttemptAt)
        {
            return;
        }

        var unreported = await powerActionDataService.GetUnreportedAsync(cancellationToken);
        foreach (var item in unreported)
        {
            var (text, keyboard) = DescribeOutcome(item, DateTime.UtcNow);
            if (!await TrySendAsync(item.UserId, text, keyboard, $"power action {item.ActionId}", cancellationToken))
            {
                var failures = _reportFailures.AddOrUpdate(item.ActionId, 1, static (_, count) => count + 1);
                if (failures >= MaxReportAttempts)
                {
                    logger.LogError("Power report dropped after {Attempts} attempts: action={ActionId}, user={UserId}",
                        failures, item.ActionId, item.UserId);
                    await powerActionDataService.MarkReportedAsync(item.ActionId, cancellationToken);
                    continue;
                }

                // Telegram недоступен: не долбим каждую секунду, вернёмся через ReportRetryDelay.
                _nextReportAttemptAt = DateTime.UtcNow.Add(ReportRetryDelay);
                return;
            }

            // Доставлено. Окно между отправкой и этой записью при сбое БД даёт повтор после следующего тика —
            // та же цена at-least-once, что и у outbox (ADR-005).
            await powerActionDataService.MarkReportedAsync(item.ActionId, cancellationToken);
        }
    }

    /// <summary>Вывод shutdown.exe может содержать символы разметки, поэтому без клавиатуры текст экранируется как MarkdownV2.</summary>
    private static (string Text, InlineKeyboardMarkup? Keyboard) DescribeOutcome(PowerActionItem item, DateTime nowUtc)
    {
        var scheduled = item.ScheduleId is not null ? "⏰ Расписание сработало. " : string.Empty;
        switch (item)
        {
            case { Status: Statuses.Done, Kind: PowerActionKinds.Abort }:
                return ($"{scheduled}✅ Перезагрузка отменена, Worker продолжает работу.", null);

            case { Status: Statuses.Done, Kind: PowerActionKinds.Reboot or PowerActionKinds.Shutdown }:
                // Кнопка отмены — только пока отсчёт реально идёт: после простоя Server она была бы уже недействительна.
                var leftSeconds = item.FinishedAt is { } finished
                    ? (finished.AddSeconds(PowerActionRules.CountdownSeconds) - nowUtc).TotalSeconds
                    : 0;
                var cancelable = leftSeconds > 0;
                var what = item.Kind == PowerActionKinds.Reboot ? "перезагружается" : "выключается";
                var text = cancelable
                    ? $"{scheduled}{ScheduleFormatter.ActionIcon(item.Kind)} Компьютер {what} через {leftSeconds:0} с.\n" +
                      "Запущенные процессы прерываются. Отменить — кнопкой ниже или в /power."
                    : $"{scheduled}{ScheduleFormatter.ActionIcon(item.Kind)} Отсчёт «{ScheduleFormatter.DescribeAction(item.Kind)}» уже истёк, отменить нельзя.\n" +
                      "Запущенные процессы прерываются и запустятся заново.";
                return (text, cancelable ? KeyboardBuilder.GetPowerAbortKeyboard(item.Kind) : null);

            case { Status: Statuses.Failed, Kind: PowerActionKinds.Abort }:
                return ($"⚠️ {item.Message}", null);

            default:
                var failedWhat = item.Kind == PowerActionKinds.Reboot ? "Перезагрузка" : "Выключение";
                return ($"⚠️ {failedWhat} не выполнена: {item.Message}", null);
        }
    }

    private async Task<bool> TrySendAsync(long userId, string text, InlineKeyboardMarkup? keyboard, string what, CancellationToken cancellationToken)
    {
        try
        {
            var session = sessionManager.GetOrCreateSession(userId);
            var sent = keyboard is null
                ? await telegramOutput.SendMessageAsync(userId, text, cancellationToken)
                : await telegramOutput.SendMessageWithKeyboardAsync(userId, text, keyboard, cancellationToken);
            if (sent is null)
            {
                // TelegramOutputService уже исчерпал свои повторы и вернул null.
                return false;
            }

            // Сообщение доставлено: tracking — best effort. Его сбой не должен повторять уже отправленное.
            try
            {
                await messageTrackingService.TrackAsync(sent, session, TrackedMessageKinds.Temporary);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Report tracking failed: what={What}, message={MessageId}", what, sent.MessageId);
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Report failed: what={What}, user={UserId}", what, userId);
            return false;
        }
    }
}
