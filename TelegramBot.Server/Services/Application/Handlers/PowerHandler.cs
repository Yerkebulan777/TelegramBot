using System.Text;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application.Handlers;

/// <summary>«Питание компьютера»: меню (процессы, вход в расписание) и отмена отсчёта. Только администратор.</summary>
public sealed class PowerHandler(
    TelegramOutputService outputService,
    RootPathProvider rootPathProvider,
    PowerActionDataService powerActionDataService,
    CommandDataService commandDataService,
    MessageTrackingService messageTrackingService,
    ILogger<PowerHandler> logger) : CallbackHandlerBase(logger)
{
    private const string AdminOnly = "⚠️ Питание компьютера — только администратор.";

    public override HashSet<string> SupportedPrefixes { get; } =
    [
        CallbackPrefixes.Power,
        CallbackPrefixes.PowerConfirm,
        CallbackPrefixes.PowerAbort
    ];

    public override async Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default)
    {
        if (!await rootPathProvider.IsAdministratorAsync(context.UserId, cancellationToken))
        {
            Logger.LogWarning("Power rejected: user={UserId}, reason=not_admin", context.UserId);
            await outputService.AnswerCallbackAsync(context, AdminOnly);
            return;
        }

        if (context.ParsedCallback.Prefix == CallbackPrefixes.PowerAbort)
        {
            await AbortAsync(context, cancellationToken);
            return;
        }

        // Кнопок действия больше нет; нажатие по ним на старых сообщениях заново показывает меню.
        await outputService.AnswerCallbackAsync(context, "");
        await ShowMenuAsync(context.UserId, context.Session, cancellationToken);
    }

    /// <summary>Меню питания: новым сообщением (команда /power, кнопка в /help, старая кнопка действия).</summary>
    public async Task ShowMenuAsync(long userId, UserSession session, CancellationToken cancellationToken = default)
    {
        if (!await rootPathProvider.IsAdministratorAsync(userId, cancellationToken))
        {
            Logger.LogWarning("Power menu rejected: user={UserId}, reason=not_admin", userId);
            await SendWarningAsync(userId, session, AdminOnly, cancellationToken);
            return;
        }

        var countdown = await powerActionDataService.GetAbortableAsync(cancellationToken);
        var running = await commandDataService.GetProcessingLeasesAsync();
        var text = new StringBuilder("⏻ Питание компьютера Worker\n\n");
        if (countdown is not null)
        {
            // Отсчёт идёт: сообщение с кнопкой отмены могла стереть предыдущая команда, поэтому отмена живёт здесь.
            text.AppendLine($"{ScheduleFormatter.ActionIcon(countdown.Kind)} Уже запрошено: {ScheduleFormatter.DescribeAction(countdown.Kind)}, отсчёт {PowerActionRules.CountdownSeconds} с.")
                .AppendLine("Запущенные процессы прерываются. Отменить — кнопкой ниже.");
        }
        else
        {
            text.AppendLine(running.Count > 0
                ? $"Запущено процессов: {running.Count}. При перезагрузке они будут прерваны и запущены заново."
                : "Запущенных процессов нет.");
        }

        text.Append("После выключения бот недоступен, пока компьютер не включат.");
        var keyboard = KeyboardBuilder.GetPowerKeyboard(countdown is not null, countdown?.Kind);

        await outputService.ClearChatHistoryAsync(userId, session, cancellationToken);
        _ = await messageTrackingService.TrackAsync(
            outputService.SendMessageWithKeyboardAsync(userId, text.ToString(), keyboard, cancellationToken),
            session);
    }

    private async Task AbortAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        var running = await powerActionDataService.GetAbortableAsync(cancellationToken);
        if (running is null)
        {
            await outputService.AnswerCallbackAsync(context, "Время на отмену вышло");
            await outputService.EditMessageTextWithKeyboardAsync(
                context.UserId, context.MessageId, "ℹ️ Время на отмену вышло: действие уже выполняется или завершено.",
                InlineKeyboardMarkup.Empty());
            return;
        }

        var actionId = await CreateAsync(context, PowerActionKinds.Abort, cancellationToken);
        if (actionId is null)
        {
            return;
        }

        Logger.LogInformation("Power abort requested: id={ActionId}, target={TargetId}", actionId, running.ActionId);
        await outputService.AnswerCallbackAsync(context, "");
        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId, "⏳ Отмена передана Worker.", InlineKeyboardMarkup.Empty());
    }

    /// <summary>null — действие не поставлено; администратору уже ответили.</summary>
    private async Task<long?> CreateAsync(CallbackContext context, string kind, CancellationToken cancellationToken)
    {
        try
        {
            var actionId = await powerActionDataService.CreateAsync(kind, context.UserId, cancellationToken: cancellationToken);
            if (actionId is null)
            {
                Logger.LogWarning("Power skipped: user={UserId}, reason=already_active, kind={Kind}", context.UserId, kind);
                await outputService.AnswerCallbackAsync(context, "⏳ Уже запрошено");
                await outputService.EditMessageTextWithKeyboardAsync(
                    context.UserId, context.MessageId,
                    $"⏳ За последние {PowerActionRules.Expiry.TotalMinutes:0} минут уже есть активное действие. Дождитесь его итога.",
                    InlineKeyboardMarkup.Empty());
            }

            return actionId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Power request failed: user={UserId}, kind={Kind}", context.UserId, kind);
            await outputService.AnswerCallbackAsync(context, "⚠️ Не удалось записать команду");
            return null;
        }
    }

    private async Task SendWarningAsync(long userId, UserSession session, string message, CancellationToken cancellationToken)
    {
        _ = await messageTrackingService.TrackAsync(
            outputService.SendMessageAsync(userId, message, cancellationToken), session, TrackedMessageKinds.Temporary);
    }
}
