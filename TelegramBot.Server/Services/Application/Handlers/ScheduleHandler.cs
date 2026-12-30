using System.Text;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application.Handlers;

/// <summary>
/// «Расписание»: список → действие → вид → ввод текстом (дни недели) или кнопка интервала → предпросмотр
/// → создание. Только администратор. Текст дней недели принимает <c>SlashCommandService</c> и передаёт
/// сюда (<see cref="HandleInputAsync"/>).
/// </summary>
public sealed class ScheduleHandler(
    ScheduleDataService scheduleDataService,
    TelegramOutputService outputService,
    RootPathProvider rootPathProvider,
    MessageTrackingService messageTrackingService,
    ILogger<ScheduleHandler> logger) : CallbackHandlerBase(logger)
{
    private const string AdminOnly = "⚠️ Расписание — только администратор.";

    public override HashSet<string> SupportedPrefixes { get; } =
    [
        CallbackPrefixes.Schedule,
        CallbackPrefixes.ScheduleAdd,
        CallbackPrefixes.ScheduleKind,
        CallbackPrefixes.ScheduleInterval,
        CallbackPrefixes.ScheduleDelete,
        CallbackPrefixes.ScheduleCreate,
        CallbackPrefixes.ScheduleIdle
    ];

    public override async Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default)
    {
        if (!await rootPathProvider.IsAdministratorAsync(context.UserId, cancellationToken))
        {
            Logger.LogWarning("Schedule rejected: user={UserId}, reason=not_admin", context.UserId);
            await outputService.AnswerCallbackAsync(context, AdminOnly);
            return;
        }

        // Навигация по /schedule сбрасывает черновик: ждать ввода может только ветка «По дням недели», она ставит его заново.
        if (context.ParsedCallback.Prefix is CallbackPrefixes.ScheduleAdd or CallbackPrefixes.ScheduleKind or CallbackPrefixes.ScheduleInterval)
        {
            context.Session.ScheduleDraft = null;
        }

        switch (context.ParsedCallback.Prefix)
        {
            case CallbackPrefixes.Schedule:
                await outputService.AnswerCallbackAsync(context, "");
                await ShowListAsync(context.UserId, context.Session, cancellationToken, context.MessageId);
                break;

            case CallbackPrefixes.ScheduleAdd:
                await outputService.AnswerCallbackAsync(context, "");
                await outputService.EditMessageTextWithKeyboardAsync(
                    context.UserId, context.MessageId, "➕ Что делать по расписанию?", KeyboardBuilder.GetScheduleAddKeyboard());
                break;

            case CallbackPrefixes.ScheduleKind:
                await HandleKindAsync(context, cancellationToken);
                break;

            case CallbackPrefixes.ScheduleInterval:
                await ChooseIntervalAsync(context, cancellationToken);
                break;

            case CallbackPrefixes.ScheduleDelete:
                await DeleteAsync(context, cancellationToken);
                break;

            case CallbackPrefixes.ScheduleIdle:
                await ChangeIdleThresholdAsync(context, cancellationToken);
                break;

            default:
                await CreateFromDraftAsync(context, cancellationToken);
                break;
        }
    }

    /// <summary>Список расписаний: новым сообщением (команда /schedule) или правкой текущего.</summary>
    public async Task ShowListAsync(
        long userId, UserSession session, CancellationToken cancellationToken = default, int? editMessageId = null)
    {
        if (!await rootPathProvider.IsAdministratorAsync(userId, cancellationToken))
        {
            Logger.LogWarning("Schedule list rejected: user={UserId}, reason=not_admin", userId);
            await SendWarningAsync(userId, session, AdminOnly, cancellationToken);
            return;
        }

        // Любой приход в список — уход из ввода: иначе следующий свободный текст администратора станет параметрами расписания.
        session.ScheduleDraft = null;
        var now = DateTime.UtcNow;
        var schedules = await scheduleDataService.ListAsync(cancellationToken);
        var idleThreshold = await scheduleDataService.GetIdleThresholdAsync(cancellationToken);
        var idle = await scheduleDataService.GetIdleAsync(cancellationToken);
        var keyboard = KeyboardBuilder.GetScheduleListKeyboard(schedules, now, idleThreshold);

        if (editMessageId is { } messageId)
        {
            await outputService.EditMessageTextWithKeyboardAsync(
                userId, messageId, BuildListText(schedules, now, idle, idleThreshold), keyboard);
            return;
        }

        await outputService.ClearChatHistoryAsync(userId, session, cancellationToken);
        _ = await messageTrackingService.TrackAsync(
            outputService.SendMessageWithKeyboardAsync(
                userId, BuildListText(schedules, now, idle, idleThreshold), keyboard, cancellationToken),
            session);
    }

    /// <summary>Ответ администратора на запрос дней недели. Ошибка оставляет черновик ждущим новый ввод.</summary>
    public async Task HandleInputAsync(string text, long userId, UserSession session, CancellationToken cancellationToken = default)
    {
        var draft = session.ScheduleDraft;
        // Ждут ввода только черновики «по дням недели»: у разовых интервал уже выбран кнопкой.
        if (draft is not { IsAwaitingInput: true })
        {
            return;
        }

        if (!await rootPathProvider.IsAdministratorAsync(userId, cancellationToken))
        {
            session.ScheduleDraft = null;
            Logger.LogWarning("Schedule input rejected: user={UserId}, reason=not_admin", userId);
            await SendWarningAsync(userId, session, AdminOnly, cancellationToken);
            return;
        }

        if (!ScheduleInputParser.TryParseWeekly(text, out var days, out var time, out var error))
        {
            await SendWarningAsync(userId, session, $"⚠️ {error}", cancellationToken);
            return;
        }

        var parsed = draft with { DaysOfWeek = days, LocalDueTime = time };
        session.ScheduleDraft = parsed;
        Logger.LogInformation("Schedule preview: user={UserId}, kind={Kind}, action={ActionKind}",
            userId, parsed.Kind, parsed.ActionKind);
        _ = await messageTrackingService.TrackAsync(
            outputService.SendMessageWithKeyboardAsync(
                userId,
                BuildPreviewText(parsed, await scheduleDataService.GetIdleThresholdAsync(cancellationToken)),
                KeyboardBuilder.GetSchedulePreviewKeyboard(),
                cancellationToken),
            session);
    }

    private async Task HandleKindAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        // Аргумент «действие» — выбор вида, «действие:вид» — начать ввод.
        var parts = context.ParsedCallback.Argument.Split(':');
        var actionKind = parts[0];
        if (!PowerActionKinds.IsPowerAction(actionKind))
        {
            LogInvalidInput("schedule action", context.ParsedCallback.Argument, context.Username, context.UserId);
            await outputService.AnswerCallbackAsync(context, "⚠️ Неизвестное действие.");
            return;
        }

        if (parts.Length == 1)
        {
            await outputService.AnswerCallbackAsync(context, "");
            await outputService.EditMessageTextWithKeyboardAsync(
                context.UserId, context.MessageId,
                $"{ScheduleFormatter.ActionIcon(actionKind)} {ScheduleFormatter.DescribeAction(actionKind)}: когда?",
                KeyboardBuilder.GetScheduleKindKeyboard(actionKind));
            return;
        }

        if (parts.Length == 2 && parts[1] is ScheduleKinds.Weekly or ScheduleKinds.Once)
        {
            await BeginInputAsync(context, actionKind, parts[1], cancellationToken);
            return;
        }

        LogInvalidInput("schedule kind", context.ParsedCallback.Argument, context.Username, context.UserId);
        await outputService.AnswerCallbackAsync(context, "⚠️ Неизвестный вид расписания.");
    }

    private async Task BeginInputAsync(
        CallbackContext context, string actionKind, string kind, CancellationToken cancellationToken)
    {
        await outputService.AnswerCallbackAsync(context, "");
        if (kind == ScheduleKinds.Weekly)
        {
            context.Session.ScheduleDraft = new ScheduleDraft(actionKind, kind);
            await outputService.EditMessageTextWithKeyboardAsync(
                context.UserId, context.MessageId,
                $"📅 {ScheduleFormatter.DescribeAction(actionKind)}: по дням недели.",
                InlineKeyboardMarkup.Empty());
            _ = await messageTrackingService.TrackAsync(
                outputService.SendForceReplyAsync(
                    context.UserId,
                    "Отправьте дни недели и время одним сообщением.\n" +
                    "Например: пн вт ср чт пт 22:00, пн-пт 22:00 или каждый день 23:00.",
                    cancellationToken),
                context.Session);
            return;
        }

        // Интервал выбирается кнопкой ниже; черновик появится в ChooseIntervalAsync — ввод текстом не ждём.
        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId,
            $"📅 {ScheduleFormatter.DescribeAction(actionKind)}: через какой интервал?",
            KeyboardBuilder.GetScheduleIntervalKeyboard(actionKind));
    }

    /// <summary>Выбран фиксированный интервал: черновик заполняется сразу, дальше — предпросмотр.</summary>
    private async Task ChooseIntervalAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        var parts = context.ParsedCallback.Argument.Split(':');
        var actionKind = parts[0];
        if (!PowerActionKinds.IsPowerAction(actionKind)
            || parts.Length != 2
            || !int.TryParse(parts[1], out var minutes)
            || !ScheduleRules.IntervalChoicesMinutes.Contains(minutes))
        {
            LogInvalidInput("schedule interval", context.ParsedCallback.Argument, context.Username, context.UserId);
            await outputService.AnswerCallbackAsync(context, "⚠️ Неизвестный интервал.");
            return;
        }

        var draft = new ScheduleDraft(actionKind, ScheduleKinds.Once, Interval: TimeSpan.FromMinutes(minutes));
        context.Session.ScheduleDraft = draft;
        Logger.LogInformation("Schedule preview: user={UserId}, kind={Kind}, action={ActionKind}",
            context.UserId, draft.Kind, draft.ActionKind);
        await outputService.AnswerCallbackAsync(context, "");
        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId,
            BuildPreviewText(draft, await scheduleDataService.GetIdleThresholdAsync(cancellationToken)),
            KeyboardBuilder.GetSchedulePreviewKeyboard());
    }

    private async Task CreateFromDraftAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        var draft = context.Session.ScheduleDraft;
        if (draft is null || draft.IsAwaitingInput)
        {
            // Кнопка на старом сообщении (черновик потерян после рестарта): вместо мёртвой клавиатуры — актуальный список.
            Logger.LogWarning("Schedule create rejected: user={UserId}, reason=no_draft", context.UserId);
            await outputService.AnswerCallbackAsync(context, "⚠️ Черновик не найден. Начните заново: /schedule");
            await ShowListAsync(context.UserId, context.Session, cancellationToken, context.MessageId);
            return;
        }

        long scheduleId;
        try
        {
            scheduleId = await scheduleDataService.CreateAsync(
                draft, GetNextDueAt(draft, DateTime.UtcNow), context.UserId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Schedule create failed: user={UserId}", context.UserId);
            await outputService.AnswerCallbackAsync(context, "⚠️ Не удалось сохранить расписание");
            return;
        }

        context.Session.ScheduleDraft = null;
        Logger.LogInformation("Schedule created: id={ScheduleId}, kind={Kind}, action={ActionKind}, user={UserId}",
            scheduleId, draft.Kind, draft.ActionKind, context.UserId);
        await outputService.AnswerCallbackAsync(context, "✅ Создано");
        await ShowListAsync(context.UserId, context.Session, cancellationToken, context.MessageId);
    }

    private async Task DeleteAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        if (!long.TryParse(context.ParsedCallback.Argument, out var scheduleId) || scheduleId <= 0)
        {
            LogInvalidInput("schedule ID", context.ParsedCallback.Argument, context.Username, context.UserId);
            await outputService.AnswerCallbackAsync(context, "⚠️ Некорректный идентификатор расписания.");
            return;
        }

        try
        {
            var deleted = await scheduleDataService.DeleteAsync(scheduleId, cancellationToken);
            if (deleted)
            {
                Logger.LogInformation("Schedule deleted: id={ScheduleId}, user={UserId}", scheduleId, context.UserId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Schedule delete failed: id={ScheduleId}, user={UserId}", scheduleId, context.UserId);
            await outputService.AnswerCallbackAsync(context, "⚠️ Не удалось удалить расписание");
            return;
        }

        await outputService.AnswerCallbackAsync(context, "🗑 Удалено");
        await ShowListAsync(context.UserId, context.Session, cancellationToken, context.MessageId);
    }

    /// <summary>Кнопка «Без действий»: следующий вариант порога, список перерисовывается с новой подписью.</summary>
    private async Task ChangeIdleThresholdAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        var current = await scheduleDataService.GetIdleThresholdAsync(cancellationToken);
        // Значение вне вариантов (правка БД) не зацикливает: берётся ближайший больший.
        var next = ScheduleRules.IdleChoicesMinutes
            .SkipWhile(minutes => minutes <= current.TotalMinutes)
            .DefaultIfEmpty(ScheduleRules.IdleChoicesMinutes[0])
            .First();
        try
        {
            await scheduleDataService.SetIdleThresholdAsync(TimeSpan.FromMinutes(next), context.UserId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.LogWarning(ex, "Schedule idle threshold change failed: user={UserId}", context.UserId);
            await outputService.AnswerCallbackAsync(context, "⚠️ Не удалось сохранить настройку");
            return;
        }

        Logger.LogInformation("Schedule idle threshold changed: minutes={Minutes}, user={UserId}", next, context.UserId);
        await outputService.AnswerCallbackAsync(context, $"Без действий: {ScheduleFormatter.FormatDuration(TimeSpan.FromMinutes(next))}");
        await ShowListAsync(context.UserId, context.Session, cancellationToken, context.MessageId);
    }

    // Тексты уходят с inline-клавиатурой в legacy Markdown — без *_[]`.
    private static string BuildListText(
        IReadOnlyList<ScheduleItem> schedules, DateTime nowUtc, WorkerIdleState? idle, TimeSpan idleThreshold)
    {
        var text = new StringBuilder("📅 Расписание\n")
            .AppendLine("Срабатывает, только если за компьютером никто не работает. Время — по часам машины Server.")
            .AppendLine(ScheduleFormatter.DescribeIdle(idle, idleThreshold));
        if (schedules.Count == 0)
        {
            return text.Append("\nРасписаний нет.").ToString();
        }

        foreach (var schedule in schedules)
        {
            text.AppendLine().Append("• ");
            if (schedule.PostponeCount > 0)
            {
                // В срок за компьютером работали, задание переносится: «ближайшее» время уже сдвигается.
                _ = text.Append(ScheduleFormatter.DescribeAction(schedule.ActionKind))
                    .Append(" на ").Append(ScheduleFormatter.DescribeMoment(schedule.NextDueAt, TimeZoneInfo.Local))
                    .Append(" — ").Append(ScheduleFormatter.DescribePostpones(schedule.PostponeCount));
                continue;
            }

            _ = text.Append(ScheduleFormatter.DescribeCondition(schedule, nowUtc))
                .Append(" — ").Append(ScheduleFormatter.DescribeAction(schedule.ActionKind))
                .Append(" (ближайшее: ").Append(ScheduleFormatter.DescribeMoment(schedule.NextDueAt, TimeZoneInfo.Local))
                .Append(')');
        }

        return text.ToString();
    }

    private static string BuildPreviewText(ScheduleDraft draft, TimeSpan idleThreshold)
    {
        var text = new StringBuilder("📅 Расписание\n")
            .Append("Действие: ").AppendLine(ScheduleFormatter.DescribeAction(draft.ActionKind))
            .Append("Когда: ");
        if (draft.Kind == ScheduleKinds.Weekly && draft.LocalDueTime is { } time)
        {
            _ = text.Append(ScheduleFormatter.DescribeDays(draft.DaysOfWeek))
                .Append($" в {time.Hour:00}:{time.Minute:00}")
                .AppendLine(" (время машины Server)");
        }
        else
        {
            _ = text.Append("через ").AppendLine(ScheduleFormatter.FormatDuration(draft.Interval!.Value));
        }

        // В срок за компьютером работают — перенос, а не ожидание: администратор заранее видит, что время сдвинется.
        return text.Append("Ближайший запуск: ")
            .Append(ScheduleFormatter.DescribeMoment(GetNextDueAt(draft, DateTime.UtcNow), TimeZoneInfo.Local))
            .Append(", при бездействии ").Append(ScheduleFormatter.FormatDuration(idleThreshold))
            .Append(".\nЗа компьютером работают в этот момент — перенос через ")
            .Append(ScheduleFormatter.FormatDuration(ScheduleRules.PostponeInterval))
            .Append(", максимум ").Append(ScheduleRules.MaxPostpones).Append(" раз")
            .ToString();
    }

    private static DateTime GetNextDueAt(ScheduleDraft draft, DateTime nowUtc) =>
        draft.Kind == ScheduleKinds.Weekly && draft.LocalDueTime is { } time
            ? ScheduleCalculator.GetNextWeeklyUtc(draft.DaysOfWeek, time, TimeZoneInfo.Local, nowUtc)
            : nowUtc + draft.Interval!.Value;

    private async Task SendWarningAsync(long userId, UserSession session, string message, CancellationToken cancellationToken)
    {
        _ = await messageTrackingService.TrackAsync(
            outputService.SendMessageAsync(userId, message, cancellationToken), session, TrackedMessageKinds.Temporary);
    }
}
