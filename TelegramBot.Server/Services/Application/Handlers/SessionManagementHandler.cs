using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;
using TelegramBot.Data;
using TelegramBot.Server.Helpers;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application.Handlers;

public sealed class SessionManagementHandler(
    SessionDataService sessionDataService,
    CommandDataService commandDataService,
    KeyboardBuilder keyboardBuilder,
    TelegramOutputService outputService,
    SessionsListRenderer sessionsListRenderer,
    CommandSubmissionService commandSubmissionService,
    ILogger<SessionManagementHandler> logger) : CallbackHandlerBase(logger)
{
    public override HashSet<string> SupportedPrefixes { get; } =
    [
        CallbackPrefixes.SessionDetails,
        CallbackPrefixes.DeleteSession,
        CallbackPrefixes.DeleteCommand,
        CallbackPrefixes.ConfirmDeleteSession,
        CallbackPrefixes.ConfirmDeleteCommand,
        CallbackPrefixes.DeleteSessionByType,
        CallbackPrefixes.ConfirmDeleteSessionByType,
        CallbackPrefixes.StatusFilter,
        CallbackPrefixes.StatusPage,
        CallbackPrefixes.CommandsPage,
        CallbackPrefixes.RerunCommand,
        CallbackPrefixes.RerunSelection,
        CallbackPrefixes.RerunToggle,
        CallbackPrefixes.RerunSelected,
        CallbackPrefixes.RerunAll
    ];

    public override Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default)
    {
        return context.ParsedCallback.Prefix switch
        {
            CallbackPrefixes.SessionDetails => HandleSessionDetailsAsync(context),
            CallbackPrefixes.DeleteSession => HandleDeleteSessionConfirmationAsync(context),
            CallbackPrefixes.DeleteCommand => HandleDeleteCommandConfirmationAsync(context),
            CallbackPrefixes.ConfirmDeleteSession => HandleDeleteSessionAsync(context, cancellationToken),
            CallbackPrefixes.ConfirmDeleteCommand => HandleDeleteCommandAsync(context, cancellationToken),
            CallbackPrefixes.DeleteSessionByType => HandleDeleteByTypeConfirmationAsync(context),
            CallbackPrefixes.ConfirmDeleteSessionByType => HandleDeleteByTypeAsync(context, cancellationToken),
            CallbackPrefixes.StatusFilter => HandleStatusFilterAsync(context),
            CallbackPrefixes.StatusPage => ShowSessionsListAsync(context),
            CallbackPrefixes.CommandsPage => HandleCommandsPageAsync(context),
            CallbackPrefixes.RerunCommand => HandleRerunCommandAsync(context),
            CallbackPrefixes.RerunSelection => HandleRerunSelectionAsync(context),
            CallbackPrefixes.RerunToggle => HandleRerunToggleAsync(context),
            CallbackPrefixes.RerunSelected => HandleRerunSelectedAsync(context),
            CallbackPrefixes.RerunAll => HandleRerunAllAsync(context),
            _ => Task.CompletedTask
        };
    }

    // ────────────────────────── Filter ──────────────────────────

    private async Task HandleStatusFilterAsync(CallbackContext context)
    {
        var filter = string.IsNullOrEmpty(context.ParsedCallback.Argument)
            ? StatusFilters.All
            : context.ParsedCallback.Argument;

        context.Session.StatusFilter = filter;
        await ShowSessionsListAsync(context);
    }

    /// <summary>Страница списка файлов внутри сессии. Аргумент: "sessionId:filter:page".</summary>
    private async Task HandleCommandsPageAsync(CallbackContext context)
    {
        var parts = context.ParsedCallback.Argument.Split(':', 3);
        if (parts.Length < 3
            || !int.TryParse(parts[0], out var sessionId) || sessionId <= 0
            || !int.TryParse(parts[2], out var page) || page < 0)
        {
            LogInvalidInput("sessionId:filter:page", context.ParsedCallback.Argument, context.Username, context.UserId);
            return;
        }

        await RenderCommandsViewAsync(context, sessionId, parts[1], page);
    }

    /// <summary>Загружает команды сессии и редактирует сообщение клавиатурой/текстом списка файлов.</summary>
    private async Task RenderCommandsViewAsync(CallbackContext context, int sessionId, string filter, int page = 0)
    {
        filter = NormalizeViewFilter(filter);
        context.Session.SessionId = sessionId;

        var sessionStatus = await TryGetOwnedSessionAsync(context, sessionId);
        if (sessionStatus is null)
        {
            return;
        }

        var sessionCommands = await sessionDataService.GetSessionsCommandsAsync(sessionId, context.UserId);
        var selecting = context.Session.RerunSelection == (sessionId, filter);
        if (!selecting)
        {
            context.Session.RerunSelection = null;
            context.Session.RerunCommandIds.Clear();
        }
        var keyboard = keyboardBuilder.GetSessionCommandsKeyboard(sessionCommands, sessionId, filter, page,
            selecting ? context.Session.RerunCommandIds : null);
        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId, SessionsListRenderer.BuildStatusReply(sessionStatus, sessionCommands)
                + (selecting ? "\nВыберите завершённые команды для повтора." : ""), keyboard);
        context.Session.StatusMessageId = context.MessageId;
    }

    // ────────────────────────── Session Details ──────────────────────────

    private async Task HandleSessionDetailsAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var filter))
        {
            return;
        }

        filter = NormalizeViewFilter(filter);
        var session = context.Session;

        if (string.Equals(filter, "SUMMARY", StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogInformation("{Username} view session summary {SessionId}", context.Username, sessionId);
            session.SessionId = sessionId;

            var sessionStatus = await TryGetOwnedSessionAsync(context, sessionId);
            if (sessionStatus is null)
            {
                return;
            }
            var keyboard = keyboardBuilder.GetSessionStatusKeyboard(sessionId);
            await outputService.EditMessageTextWithKeyboardAsync(
                context.UserId, context.MessageId, SessionsListRenderer.BuildStatusReply(sessionStatus), keyboard);
            session.StatusMessageId = context.MessageId;
        }
        else
        {
            Logger.LogInformation("{Username} view cmds {SessionId} with filter {Filter}",
                context.Username, sessionId, filter);
            await RenderCommandsViewAsync(context, sessionId, filter);
        }

    }

    // ────────────────────── Delete Confirmation dialogs ──────────────────────

    private async Task HandleDeleteSessionConfirmationAsync(CallbackContext context)
    {
        if (!TryParseId(context, out var sessionId))
        {
            return;
        }

        Logger.LogInformation("{Username} requested delete confirmation for session {SessionId}",
            context.Username, sessionId);

        var keyboard = BuildConfirmationKeyboard(
            CallbackPrefixes.ConfirmDeleteSession, sessionId.ToString(),
            CallbackPrefixes.SessionDetails, sessionId.ToString());

        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId,
            $"Удалить сессию #{sessionId} и все её команды?", keyboard);

    }

    private async Task HandleDeleteCommandConfirmationAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var commandId, out var filter))
        {
            return;
        }

        filter = NormalizeViewFilter(filter);
        var sessionId = await ResolveSessionByCommandAsync(context, commandId);
        if (!sessionId.HasValue)
        {
            return;
        }

        var command = await sessionDataService.GetSessionCommandAsync(commandId, context.UserId, sessionId.Value);
        if (command is null)
        {
            return;
        }

        Logger.LogInformation("{Username} requested delete confirmation for command {CommandId}",
            context.Username, commandId);

        var keyboard = new InlineKeyboardMarkup([
        [
            InlineKeyboardButton.WithCallbackData("🔴 Удалить", $"{CallbackPrefixes.ConfirmDeleteCommand}{commandId}:{filter}"),
            InlineKeyboardButton.WithCallbackData("🔁 Повторить", $"{CallbackPrefixes.RerunCommand}{commandId}:{filter}")
        ],
        [
            InlineKeyboardButton.WithCallbackData("↩️ Назад", $"{CallbackPrefixes.SessionDetails}{sessionId.Value}:{filter}")
        ]]);

        var detail = $"{command.Command}: {Path.GetFileName(command.FileName)}";
        if (command.HasFailureDetail)
        {
            var reason = CompletionMessageFormatter.FormatReason(command);
            var label = CompletionMessageFormatter.StatusLabel(command.Status);
            detail += $"\n{label}: {reason}";
        }
        else if (command.Status == Statuses.Done && command.IsUpToDate)
        {
            detail += "\n✅ Файл уже актуален (экспорт не требовался)";
        }
        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId,
            detail, keyboard);

    }

    private async Task HandleDeleteByTypeConfirmationAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var commandType)
            || string.IsNullOrEmpty(commandType))
        {
            LogInvalidInput("ID:Type", context.ParsedCallback.Argument, context.Username, context.UserId);
            return;
        }

        Logger.LogInformation("{Username} requested delete confirmation for type {CommandType} in session {SessionId}",
            context.Username, commandType, sessionId);

        var keyboard = BuildConfirmationKeyboard(
            CallbackPrefixes.ConfirmDeleteSessionByType, $"{sessionId}:{commandType}",
            CallbackPrefixes.SessionDetails, $"{sessionId}:{commandType}");

        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId,
            $"Удалить все команды типа «{commandType}» из сессии #{sessionId}?", keyboard);

    }

    // ────────────────────── Delete Execution ──────────────────────

    private async Task HandleDeleteSessionAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        if (!TryParseId(context, out var sessionId))
        {
            return;
        }

        Logger.LogInformation("{Username} delete session {SessionId}", context.Username, sessionId);

        if (!await DeleteSessionAndMessagesAsync(sessionId, context.UserId, cancellationToken))
        {
            await outputService.AnswerCallbackAsync(
                context, "⚠️ Сессия выполняется или недоступна");
            return;
        }

        await ShowSessionsListAsync(context);

    }

    private async Task HandleDeleteCommandAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        if (!TryParseCompoundId(context, out var commandId, out var filter))
        {
            return;
        }

        filter = NormalizeViewFilter(filter);
        Logger.LogInformation("{Username} delete cmd {CommandId}", context.Username, commandId);

        var sessionId = await ResolveSessionByCommandAsync(context, commandId);
        if (!sessionId.HasValue || !await commandDataService.DeleteCommandAsync(commandId, context.UserId))
        {
            await outputService.AnswerCallbackAsync(
                context, "⚠️ Команда выполняется или недоступна");
            return;
        }

        context.Session.SessionId = sessionId.Value;
        await HandlePostDeletionAsync(context, sessionId.Value, filter, cancellationToken);

    }

    private async Task HandleDeleteByTypeAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var commandType)
            || string.IsNullOrEmpty(commandType))
        {
            LogInvalidInput("ID:Type", context.ParsedCallback.Argument, context.Username, context.UserId);
            return;
        }

        Logger.LogInformation("{Username} delete all commands of type {CommandType} in session {SessionId}",
            context.Username, commandType, sessionId);

        var deleted = await commandDataService.DeleteCommandsByTypeAsync(sessionId, commandType, context.UserId);
        if (deleted == 0)
        {
            Logger.LogWarning("{Username} no commands deleted for type {CommandType} session {SessionId}",
                context.Username, commandType, sessionId);
        }

        context.Session.SessionId = sessionId;
        await HandlePostDeletionAsync(context, sessionId, StatusFilters.All, cancellationToken);

    }

    // ────────────────────── Rerun ──────────────────────

    private async Task HandleRerunSelectionAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var filter))
        {
            return;
        }

        filter = NormalizeViewFilter(filter);
        if (filter == "SUMMARY" || await TryGetOwnedSessionAsync(context, sessionId) is null)
        {
            return;
        }

        var session = context.Session;
        session.RerunSelection = session.RerunSelection == (sessionId, filter) ? null : (sessionId, filter);
        session.RerunCommandIds.Clear();
        await RenderCommandsViewAsync(context, sessionId, filter);
    }

    private async Task HandleRerunToggleAsync(CallbackContext context)
    {
        var parts = context.ParsedCallback.Argument.Split(':', 3);
        if (parts.Length != 3 || !int.TryParse(parts[0], out var commandId) || commandId <= 0
            || !int.TryParse(parts[2], out var page) || page < 0
            || context.Session.RerunSelection is not { } selection || selection.Filter != NormalizeViewFilter(parts[1]))
        {
            return;
        }

        var command = await sessionDataService.GetSessionCommandAsync(commandId, context.UserId, selection.SessionId);
        var commandFilter = ToCommandFilter(selection.Filter);
        if (command is null
            || !command.CanRerun
            || (commandFilter is not null && !string.Equals(command.Command, commandFilter, StringComparison.OrdinalIgnoreCase)))
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Команда уже активна или недоступна");
            return;
        }

        if (!context.Session.RerunCommandIds.Add(commandId))
        {
            context.Session.RerunCommandIds.Remove(commandId);
        }
        await RenderCommandsViewAsync(context, selection.SessionId, selection.Filter, page);
    }

    private async Task HandleRerunAllAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var filter))
        {
            return;
        }

        filter = NormalizeViewFilter(filter);
        if (filter == "SUMMARY")
        {
            return;
        }

        var commandFilter = ToCommandFilter(filter);
        Logger.LogInformation("{Username} rerun all cmds in session {SessionId} filter={Filter}",
            context.Username, sessionId, commandFilter ?? StatusFilters.All);
        await TryRerunAsync(
            context,
            () => commandSubmissionService.SubmitRerunSessionAsync(context.UserId, context.Username, sessionId, commandFilter),
            sessionId, commandFilter, null);
    }

    private async Task HandleRerunSelectedAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var filter))
        {
            return;
        }

        filter = NormalizeViewFilter(filter);
        if (context.Session.RerunSelection != (sessionId, filter))
        {
            return;
        }

        var ids = context.Session.RerunCommandIds.ToArray();
        if (ids.Length == 0)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Выберите команды");
            return;
        }

        var commandFilter = ToCommandFilter(filter);
        await TryRerunAsync(
            context,
            () => commandSubmissionService.SubmitRerunCommandsAsync(context.UserId, context.Username, ids, sessionId, commandFilter),
            sessionId, commandFilter, ids);
    }

    /// <summary>Создаёт новое задание из снимка завершённой команды.</summary>
    private async Task HandleRerunCommandAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var commandId, out _))
        {
            return;
        }

        Logger.LogInformation("{Username} rerun source cmd {CommandId}", context.Username, commandId);
        await TryRerunAsync(
            context,
            () => commandSubmissionService.SubmitRerunCommandsAsync(context.UserId, context.Username, [commandId]),
            null, null, [commandId]);
    }

    private static string NormalizeViewFilter(string filter) =>
        string.IsNullOrWhiteSpace(filter) ? StatusFilters.All : filter.ToUpperInvariant();

    private static string? ToCommandFilter(string filter) =>
        filter == StatusFilters.All ? null : filter;

    private async Task TryRerunAsync(
        CallbackContext context, Func<Task<CommandSubmissionService.RerunResult>> submit,
        int? sessionId, string? commandFilter, int[]? commandIds)
    {
        try
        {
            var result = await submit();
            await ShowRerunResultAsync(context, result);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Rerun submission failed: session={SessionId}, filter={Filter}, commandIds={CommandIds}",
                sessionId, commandFilter, commandIds);
            await outputService.AnswerCallbackAsync(context, "⚠️ Не удалось создать задание");
        }
    }

    private async Task ShowRerunResultAsync(CallbackContext context, CommandSubmissionService.RerunResult result)
    {
        if (result is not CommandSubmissionService.RerunResult.Attempted attempt)
        {
            await outputService.AnswerCallbackAsync(context, result is CommandSubmissionService.RerunResult.MixedSettings
                ? "⚠️ Выбранные команды имеют разные настройки запуска"
                : "⚠️ Команда уже активна или недоступна");
            return;
        }

        var created = attempt.Session;
        if (created.Status == SessionCreateStatus.DailyLimitExceeded)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Дневной лимит файлов");
            return;
        }
        if (created.Status != SessionCreateStatus.Created || created.SessionId is null)
        {
            Logger.LogInformation("Rerun skipped: source={SourceCommandId}, count={SourceCount}, activeConflicts={ConflictCount}",
                attempt.SourceCommandId, attempt.SourceCount, created.SkippedPairs.Count);
            await outputService.AnswerCallbackAsync(context, "⏳ Уже поставлено или выполняется");
            return;
        }

        Logger.LogInformation("Rerun queued: source={SourceCommandId}, count={SourceCount}, session={SessionId}, corr={CorrelationId}",
            attempt.SourceCommandId, attempt.SourceCount, created.SessionId.Value, attempt.CorrelationId);
        context.Session.RerunSelection = null;
        context.Session.RerunCommandIds.Clear();
        await outputService.AnswerCallbackAsync(context, created.SkippedPairs.Count > 0
            ? $"🔁 Создано задание; пропущено активных: {created.SkippedPairs.Count}"
            : "🔁 Новое задание создано");
        await RenderCommandsViewAsync(context, created.SessionId.Value, StatusFilters.All);
    }

    // ────────────────────── Shared Helpers ──────────────────────

    private async Task<bool> DeleteSessionAndMessagesAsync(
        int sessionId, long userId, CancellationToken cancellationToken)
    {
        var deleted = await sessionDataService.DeleteSessionAsync(sessionId, userId);
        if (!deleted.Deleted)
        {
            return false;
        }

        if (deleted.Messages.Count == 0)
        {
            return true;
        }

        try
        {
            _ = await outputService.CleanupTrackedMessagesAsync(deleted.Messages, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Session message deletion deferred: session={SessionId}", sessionId);
        }

        return true;
    }

    /// <summary>Парсит аргумент вида "id:suffix", возвращает id и suffix.</summary>
    private bool TryParseCompoundId(CallbackContext context, out int id, out string suffix)
    {
        var arg = context.ParsedCallback.Argument;
        var parts = arg.Split(':', 2);
        if (!int.TryParse(parts[0], out id) || id <= 0)
        {
            LogInvalidInput("ID", arg, context.Username, context.UserId);
            suffix = "";
            return false;
        }

        suffix = parts.Length > 1 ? parts[1] : "";
        return true;
    }

    /// <summary>Строит inline-клавиатуру подтверждения: "🔴 Удалить" + "↩️ Назад".</summary>
    private static InlineKeyboardMarkup BuildConfirmationKeyboard(
        string confirmPrefix, string confirmArg, string backPrefix, string backArg)
    {
        return new InlineKeyboardMarkup([
        [
            InlineKeyboardButton.WithCallbackData("🔴 Удалить", $"{confirmPrefix}{confirmArg}"),
            InlineKeyboardButton.WithCallbackData("↩️ Назад", $"{backPrefix}{backArg}")
        ]]);
    }

    /// <summary>
    /// После удаления команды(д): если сессия пуста — удаляем её и tracked messages,
    /// иначе обновляем отображение команд.
    /// </summary>
    private async Task HandlePostDeletionAsync(
        CallbackContext context, int sessionId, string filter, CancellationToken cancellationToken)
    {
        if (!await sessionDataService.CheckCommandsStatusAsync(sessionId))
        {
            if (await DeleteSessionAndMessagesAsync(sessionId, context.UserId, cancellationToken))
            {
                await ShowSessionsListAsync(context);
            }
        }
        else
        {
            await RenderCommandsViewAsync(context, sessionId, filter);
        }
    }

    /// <summary>Резолвит SessionId по CommandId с проверкой прав.</summary>
    private async Task<int?> ResolveSessionByCommandAsync(CallbackContext context, int commandId)
    {
        var sessionId = await sessionDataService.GetSessionIdByCommandAsync(commandId, context.UserId);
        if (!sessionId.HasValue)
        {
            Logger.LogWarning("{Username} foreign or missing cmd {CommandId}", context.Username, commandId);
        }
        return sessionId;
    }

    private async Task<SessionStatus?> TryGetOwnedSessionAsync(CallbackContext context, int sessionId)
    {
        var sessionStatus = await sessionDataService.GetSessionsStatusAsync(sessionId, context.UserId);
        if (sessionStatus is null)
        {
            Logger.LogWarning("{Username} foreign or missing session {SessionId}", context.Username, sessionId);
        }

        return sessionStatus;
    }

    private async Task ShowSessionsListAsync(CallbackContext context)
    {
        var session = context.Session;
        var targetMessageId = session.StatusMessageId ?? context.MessageId;
        await sessionsListRenderer.EditExistingAsync(
            context.UserId, targetMessageId, session.StatusFilter, context.Username);
        session.StatusMessageId ??= context.MessageId;
    }

}
