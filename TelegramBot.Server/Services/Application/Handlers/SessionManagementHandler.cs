using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;
using TelegramBot.Data;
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
    private sealed record LoadedCommandsView(
        int SessionId,
        string Filter,
        SessionStatus Status,
        List<SessionCommands> AllCommands,
        List<SessionCommands> VisibleCommands,
        List<int> SelectableIds);

    public override HashSet<string> SupportedPrefixes { get; } =
    [
        CallbackPrefixes.SessionDetails,
        CallbackPrefixes.DeleteSession,
        CallbackPrefixes.ConfirmDeleteSession,
        CallbackPrefixes.StatusFilter,
        CallbackPrefixes.CommandsPage,
        CallbackPrefixes.CommandToggle,
        CallbackPrefixes.CommandSelectAll,
        CallbackPrefixes.DeleteSelectedCommands,
        CallbackPrefixes.ConfirmDeleteSelectedCommands,
        CallbackPrefixes.RerunSelected,
        // Устаревшие префиксы (живые сообщения): обновляют экран без старых веток исполнения.
        CallbackPrefixes.StatusPage,
        CallbackPrefixes.DeleteCommand,
        CallbackPrefixes.ConfirmDeleteCommand,
        CallbackPrefixes.DeleteSessionByType,
        CallbackPrefixes.ConfirmDeleteSessionByType,
        CallbackPrefixes.RerunCommand,
        CallbackPrefixes.RerunSelection,
        CallbackPrefixes.RerunToggle,
        CallbackPrefixes.RerunAll
    ];

    public override Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default)
    {
        return context.ParsedCallback.Prefix switch
        {
            CallbackPrefixes.SessionDetails => HandleSessionDetailsAsync(context),
            CallbackPrefixes.DeleteSession => HandleDeleteSessionConfirmationAsync(context),
            CallbackPrefixes.ConfirmDeleteSession => HandleDeleteSessionAsync(context, cancellationToken),
            CallbackPrefixes.StatusFilter => HandleStatusFilterAsync(context),
            CallbackPrefixes.StatusPage => ShowSessionsListAsync(context),
            CallbackPrefixes.CommandsPage => HandleCommandsPageAsync(context),
            CallbackPrefixes.CommandToggle => HandleCommandToggleAsync(context),
            CallbackPrefixes.CommandSelectAll => HandleCommandSelectAllAsync(context),
            CallbackPrefixes.DeleteSelectedCommands => HandleDeleteSelectedConfirmationAsync(context),
            CallbackPrefixes.ConfirmDeleteSelectedCommands => HandleDeleteSelectedAsync(context, cancellationToken),
            CallbackPrefixes.RerunSelected => HandleRerunSelectedAsync(context),
            CallbackPrefixes.DeleteSessionByType
                or CallbackPrefixes.ConfirmDeleteSessionByType
                or CallbackPrefixes.RerunSelection
                or CallbackPrefixes.RerunAll => HandleLegacySessionRefreshAsync(context),
            CallbackPrefixes.DeleteCommand
                or CallbackPrefixes.ConfirmDeleteCommand
                or CallbackPrefixes.RerunCommand
                or CallbackPrefixes.RerunToggle => HandleLegacyCommandRefreshAsync(context),
            _ => Task.CompletedTask
        };
    }

    // ────────────────────────── Filter & View ──────────────────────────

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
        if (!TryParsePagedId(context, "sessionId:filter:page", allowMissingPage: false, out var sessionId, out var filter, out var page))
        {
            return;
        }

        await RenderCommandsViewAsync(context, sessionId, filter, page);
    }

    private async Task<LoadedCommandsView?> TryLoadCommandsViewAsync(
        CallbackContext context, int sessionId, string rawFilter)
    {
        context.Session.SessionId = sessionId;

        var sessionStatus = await TryGetOwnedSessionAsync(context, sessionId);
        if (sessionStatus is null)
        {
            return null;
        }

        var allCommands = await sessionDataService.GetSessionsCommandsAsync(sessionId, context.UserId);
        var filter = NormalizeCommandFilter(rawFilter);
        var commandFilter = ToCommandFilter(filter);
        if (commandFilter is not null && !allCommands.Any(c => c.MatchesFilter(commandFilter)))
        {
            filter = StatusFilters.All;
            commandFilter = null;
        }

        var visibleCommands = commandFilter is null
            ? allCommands
            : allCommands.Where(c => c.MatchesFilter(commandFilter)).ToList();
        var selectableIds = visibleCommands
            .Where(static c => c.CanSelect)
            .Select(static c => c.CommandId)
            .ToList();

        return new LoadedCommandsView(sessionId, filter, sessionStatus, allCommands, visibleCommands, selectableIds);
    }

    private async Task RenderLoadedCommandsViewAsync(
        CallbackContext context, LoadedCommandsView view, int page = 0)
    {
        context.Session.CommandSelection.SyncVisible(view.SessionId, view.Filter, view.SelectableIds);
        var keyboard = keyboardBuilder.GetSessionCommandsKeyboard(
            view.AllCommands, view.SessionId, view.Filter, page, context.Session.CommandSelection.CommandIds);
        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId, SessionsListRenderer.BuildStatusReply(view.Status, view.AllCommands), keyboard);
        context.Session.StatusMessageId = context.MessageId;
    }

    /// <summary>Загружает команды сессии и редактирует сообщение клавиатурой/текстом списка файлов.</summary>
    private async Task RenderCommandsViewAsync(CallbackContext context, int sessionId, string filter, int page = 0)
    {
        var view = await TryLoadCommandsViewAsync(context, sessionId, filter);
        if (view is not null)
        {
            await RenderLoadedCommandsViewAsync(context, view, page);
        }
    }

    // ────────────────────────── Session Details ──────────────────────────

    private async Task HandleSessionDetailsAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var rawFilter))
        {
            return;
        }

        var session = context.Session;
        if (string.Equals(rawFilter, StatusFilters.Summary, StringComparison.OrdinalIgnoreCase))
        {
            Logger.LogInformation("{Username} view session summary {SessionId}", context.Username, sessionId);
            session.SessionId = sessionId;
            session.CommandSelection.Clear();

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
            var filter = NormalizeCommandFilter(rawFilter);
            Logger.LogInformation("{Username} view cmds {SessionId} with filter {Filter}",
                context.Username, sessionId, filter);
            await RenderCommandsViewAsync(context, sessionId, filter);
        }
    }

    // ────────────────────── Delete Session ──────────────────────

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

    // ────────────────────── Delete Selected Commands ──────────────────────

    private async Task HandleDeleteSelectedConfirmationAsync(CallbackContext context)
    {
        if (!TryParsePagedId(context, "sessionId:filter:page", allowMissingPage: true, out var sessionId, out var filter, out var page))
        {
            return;
        }

        if (!context.Session.CommandSelection.HasSelectionFor(sessionId, filter))
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Сначала выберите файлы");
            return;
        }

        var view = await TryLoadCommandsViewAsync(context, sessionId, filter);
        if (view is null)
        {
            await ShowSessionsListAsync(context);
            return;
        }

        context.Session.CommandSelection.SyncVisible(view.SessionId, view.Filter, view.SelectableIds);
        var deletableCount = context.Session.CommandSelection.CommandIds.Count;
        if (deletableCount == 0)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Выбранные команды выполняются или недоступны");
            await RenderLoadedCommandsViewAsync(context, view, page);
            return;
        }

        var keyboard = BuildConfirmationKeyboard(
            CallbackPrefixes.ConfirmDeleteSelectedCommands, $"{view.SessionId}:{view.Filter}:{page}",
            CallbackPrefixes.CommandsPage, $"{view.SessionId}:{view.Filter}:{page}");

        await outputService.EditMessageTextWithKeyboardAsync(
            context.UserId, context.MessageId,
            $"Удалить выбранные команды ({deletableCount}) из сессии #{view.SessionId}?", keyboard);
    }

    private async Task HandleDeleteSelectedAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        if (!TryParsePagedId(context, "sessionId:filter:page", allowMissingPage: true, out var sessionId, out var filter, out var page))
        {
            return;
        }

        var ids = context.Session.CommandSelection.SnapshotIds(sessionId, filter);
        if (ids.Length == 0)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Сначала выберите файлы");
            await RenderCommandsViewAsync(context, sessionId, filter, page);
            return;
        }

        var deleted = await commandDataService.DeleteCommandsAsync(sessionId, ids, context.UserId, ToCommandFilter(filter));
        context.Session.CommandSelection.Clear();
        if (deleted == 0)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Выбранные команды выполняются или недоступны");
        }

        context.Session.SessionId = sessionId;
        await HandlePostDeletionAsync(context, sessionId, filter, page, cancellationToken);
    }

    // ────────────────────── Selection & Rerun ──────────────────────

    private async Task HandleCommandToggleAsync(CallbackContext context)
    {
        if (!TryParseToggleArgs(context, out var sessionId, out var commandId, out var filter, out var page))
        {
            return;
        }

        var view = await TryLoadCommandsViewAsync(context, sessionId, filter);
        if (view is null)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Сессия недоступна");
            await ShowSessionsListAsync(context);
            return;
        }

        var command = view.AllCommands.FirstOrDefault(c => c.CommandId == commandId);
        if (command is null)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Команда недоступна");
            await RenderLoadedCommandsViewAsync(context, view, page);
            return;
        }

        if (!command.CanSelect)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Команда сейчас выполняется");
            await RenderLoadedCommandsViewAsync(context, view, page);
            return;
        }

        if (!command.MatchesFilter(ToCommandFilter(view.Filter)))
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Команда не относится к выбранной вкладке");
            await RenderLoadedCommandsViewAsync(context, view, page);
            return;
        }

        context.Session.CommandSelection.Toggle(view.SessionId, view.Filter, commandId);
        await RenderLoadedCommandsViewAsync(context, view, page);
    }

    private async Task HandleCommandSelectAllAsync(CallbackContext context)
    {
        if (!TryParsePagedId(context, "sessionId:filter:page", allowMissingPage: false, out var sessionId, out var filter, out var page))
        {
            return;
        }

        var view = await TryLoadCommandsViewAsync(context, sessionId, filter);
        if (view is null)
        {
            return;
        }

        if (view.SelectableIds.Count == 0)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Нет доступных команд (выполняются)");
            await RenderLoadedCommandsViewAsync(context, view, page);
            return;
        }

        context.Session.CommandSelection.ToggleAll(view.SessionId, view.Filter, view.SelectableIds);
        await RenderLoadedCommandsViewAsync(context, view, page);
    }

    private async Task HandleRerunSelectedAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var rawFilter))
        {
            return;
        }

        var filter = NormalizeCommandFilter(rawFilter);
        if (!context.Session.CommandSelection.HasSelectionFor(sessionId, filter))
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Сначала выберите файлы");
            return;
        }

        var view = await TryLoadCommandsViewAsync(context, sessionId, filter);
        if (view is null)
        {
            return;
        }

        var selectedIds = context.Session.CommandSelection.CommandIds;
        var rerunnableIds = view.VisibleCommands
            .Where(c => c.CanRerun && selectedIds.Contains(c.CommandId))
            .Select(static c => c.CommandId)
            .ToArray();
        if (rerunnableIds.Length == 0)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Повторить можно только завершённые команды");
            return;
        }

        var commandFilter = ToCommandFilter(view.Filter);
        await TryRerunAsync(
            context,
            () => commandSubmissionService.SubmitRerunCommandsAsync(context.UserId, context.Username, rerunnableIds, view.SessionId, commandFilter),
            view.SessionId, commandFilter, rerunnableIds);
    }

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
        context.Session.CommandSelection.Clear();
        await outputService.AnswerCallbackAsync(context, created.SkippedPairs.Count > 0
            ? $"🔁 Создано задание; пропущено активных: {created.SkippedPairs.Count}"
            : "🔁 Новое задание создано");
        await RenderCommandsViewAsync(context, created.SessionId.Value, StatusFilters.All);
    }

    // ────────────────────── Legacy Compatibility ──────────────────────

    private async Task HandleLegacySessionRefreshAsync(CallbackContext context)
    {
        if (!TryParseCompoundId(context, out var sessionId, out var rawFilter))
        {
            return;
        }

        var view = await TryLoadCommandsViewAsync(context, sessionId, rawFilter);
        if (view is null)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Сообщение устарело");
            await ShowSessionsListAsync(context);
            return;
        }

        await RenderLoadedCommandsViewAsync(context, view);
    }

    private async Task HandleLegacyCommandRefreshAsync(CallbackContext context)
    {
        if (!TryParsePagedId(context, "commandId:filter[:page]", allowMissingPage: true, out var commandId, out var filter, out var page))
        {
            return;
        }

        var sessionId = await ResolveSessionByCommandAsync(context, commandId);
        if (!sessionId.HasValue)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Сообщение устарело");
            await ShowSessionsListAsync(context);
            return;
        }

        await RenderCommandsViewAsync(context, sessionId.Value, filter, page);
    }

    // ────────────────────── Shared Helpers ──────────────────────

    private static string NormalizeCommandFilter(string? filter) =>
        string.IsNullOrWhiteSpace(filter)
        || string.Equals(filter, StatusFilters.All, StringComparison.OrdinalIgnoreCase)
        || string.Equals(filter, StatusFilters.Summary, StringComparison.OrdinalIgnoreCase)
            ? StatusFilters.All
            : filter.ToUpperInvariant();

    private static string? ToCommandFilter(string filter) =>
        filter == StatusFilters.All ? null : filter;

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

    /// <summary>Парсит аргумент вида "id:filter:page" (при <paramref name="allowMissingPage"/> — также "id:filter").</summary>
    private bool TryParsePagedId(
        CallbackContext context, string formatName, bool allowMissingPage,
        out int id, out string filter, out int page)
    {
        id = 0;
        filter = StatusFilters.All;
        page = 0;

        var arg = context.ParsedCallback.Argument;
        var parts = arg.Split(':', 3);
        if (parts.Length < (allowMissingPage ? 2 : 3)
            || !int.TryParse(parts[0], out id) || id <= 0)
        {
            LogInvalidInput(formatName, arg, context.Username, context.UserId);
            return false;
        }

        if (parts.Length >= 3 && (!int.TryParse(parts[2], out page) || page < 0))
        {
            LogInvalidInput(formatName, arg, context.Username, context.UserId);
            return false;
        }

        filter = NormalizeCommandFilter(parts[1]);
        return true;
    }

    /// <summary>Парсит аргумент вида "sessionId:commandId:filter:page".</summary>
    private bool TryParseToggleArgs(
        CallbackContext context, out int sessionId, out int commandId, out string filter, out int page)
    {
        sessionId = 0;
        commandId = 0;
        filter = StatusFilters.All;
        page = 0;

        var arg = context.ParsedCallback.Argument;
        var parts = arg.Split(':', 4);
        if (parts.Length != 4
            || !int.TryParse(parts[0], out sessionId) || sessionId <= 0
            || !int.TryParse(parts[1], out commandId) || commandId <= 0
            || !int.TryParse(parts[3], out page) || page < 0)
        {
            LogInvalidInput("sessionId:commandId:filter:page", arg, context.Username, context.UserId);
            return false;
        }

        filter = NormalizeCommandFilter(parts[2]);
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
    /// После удаления команд: если сессия пуста — удаляем её и tracked messages (или возвращаем к списку,
    /// если она уже удалена), иначе обновляем отображение команд.
    /// </summary>
    private async Task HandlePostDeletionAsync(
        CallbackContext context, int sessionId, string filter, int page, CancellationToken cancellationToken)
    {
        if (!await sessionDataService.CheckCommandsStatusAsync(sessionId))
        {
            if (await DeleteSessionAndMessagesAsync(sessionId, context.UserId, cancellationToken)
                || await sessionDataService.GetSessionsStatusAsync(sessionId, context.UserId) is null)
            {
                await ShowSessionsListAsync(context);
            }
        }
        else
        {
            await RenderCommandsViewAsync(context, sessionId, filter, page);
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
        session.CommandSelection.Clear();
        var targetMessageId = session.StatusMessageId ?? context.MessageId;
        await sessionsListRenderer.EditExistingAsync(
            context.UserId, targetMessageId, session.StatusFilter, context.Username);
        session.StatusMessageId ??= context.MessageId;
    }
}
