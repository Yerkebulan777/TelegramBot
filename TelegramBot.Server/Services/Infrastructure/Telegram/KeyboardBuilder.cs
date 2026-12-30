using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Server.Helpers;
using TelegramBot.Server.Models;
using TelegramBot.Server.Services.Infrastructure.FileSystem;

namespace TelegramBot.Server.Services.Infrastructure.Telegram;

public sealed class KeyboardBuilder(FileSystemBrowser fileNavigationService)
{
    /// <summary>
    /// Размер страницы списка файлов внутри сессии.
    /// Подписи обрезаются под лимит Telegram reply_markup (~4096 байт).
    /// </summary>
    public const int SessionsPageSize = 15;
    private const int MaxListButtonTextLength = 64;

    private static string TruncateListButtonText(string text) =>
        TextTruncator.Truncate(text, MaxListButtonTextLength, "...");

    public Task<SelectionScreenSnapshot?> LoadSelectionScreenAsync(UserSession session, CancellationToken cancellationToken = default) =>
        fileNavigationService.LoadSelectionScreenAsync(session.RootPath, session.Selection.CurrentPath, cancellationToken);

    public static InlineKeyboardMarkup BuildSelectionKeyboard(UserSession session, SelectionScreenSnapshot snapshot) =>
        FileSystemBrowser.BuildSelectionKeyboard(session, snapshot);

    public InlineKeyboardMarkup GetCommandKeyboard(CommandGroup group, UserSession session)
    {
        return group == CommandGroup.Automation
            ? BuildAutomationCommandsKeyboard(CommandCatalog.GetByGroup(group), session.CanCleanup)
            : BuildSelectableCommandsKeyboard(session, CommandCatalog.GetByGroup(group));
    }

    /// <summary>Клавиатура администратора в /help: корневой путь, питание компьютера, расписание.</summary>
    public InlineKeyboardMarkup GetAdminKeyboard(Guid? pendingChangeId = null)
    {
        var buttons = new List<List<InlineKeyboardButton>>
        {
            new() { InlineKeyboardButton.WithCallbackData("Изменить корневой путь", CallbackPrefixes.RootPath) }
        };

        if (pendingChangeId.HasValue)
        {
            buttons.Add(
                new()
                {
                    InlineKeyboardButton.WithCallbackData("Применить", $"{CallbackPrefixes.ApplyPendingRootPath}{pendingChangeId}"),
                    InlineKeyboardButton.WithCallbackData("Отменить", $"{CallbackPrefixes.CancelPendingRootPath}{pendingChangeId}")
                });
        }

        buttons.Add([InlineKeyboardButton.WithCallbackData("⏻ Питание компьютера", CallbackPrefixes.Power)]);
        buttons.Add([InlineKeyboardButton.WithCallbackData("📅 Расписание", CallbackPrefixes.Schedule)]);

        return new InlineKeyboardMarkup(buttons);
    }

    /// <summary>
    /// Меню питания: перезагрузка и выключение — только по расписанию, кнопок разового действия нет.
    /// Пока идёт countdown, первой строкой — отмена: сообщение с итогом стирается следующей командой
    /// администратора, и эта кнопка остаётся путём отменить перезагрузку из Telegram.
    /// </summary>
    public static InlineKeyboardMarkup GetPowerKeyboard(bool countdownActive, string? countdownKind)
    {
        var buttons = new List<List<InlineKeyboardButton>>();
        if (countdownActive && countdownKind is not null)
        {
            buttons.Add([InlineKeyboardButton.WithCallbackData(GetPowerAbortLabel(countdownKind), CallbackPrefixes.PowerAbort)]);
        }

        buttons.Add([InlineKeyboardButton.WithCallbackData("📅 Расписание", CallbackPrefixes.Schedule)]);
        buttons.Add([InlineKeyboardButton.WithCallbackData(ButtonTexts.Cancel, CallbackPrefixes.CancelCommandSelection)]);
        return new(buttons);
    }

    /// <summary>Кнопка отмены; действует, пока идёт countdown.</summary>
    public static InlineKeyboardMarkup GetPowerAbortKeyboard(string actionKind) =>
        new([[InlineKeyboardButton.WithCallbackData(GetPowerAbortLabel(actionKind), CallbackPrefixes.PowerAbort)]]);

    private static string GetPowerAbortLabel(string actionKind) =>
        $"❌ Отменить {(actionKind == PowerActionKinds.Reboot ? "перезагрузку" : "выключение")}";

    /// <summary>Кнопка «Без действий» листает варианты порога; текущий — в подписи.</summary>
    public static InlineKeyboardMarkup GetScheduleListKeyboard(
        IReadOnlyList<ScheduleItem> schedules, DateTime nowUtc, TimeSpan idleThreshold)
    {
        var buttons = schedules
            .Select(schedule => new List<InlineKeyboardButton>
            {
                InlineKeyboardButton.WithCallbackData(
                    TruncateListButtonText(
                        $"❌ {ScheduleFormatter.DescribeCondition(schedule, nowUtc)} — {ScheduleFormatter.DescribeAction(schedule.ActionKind)}"),
                    $"{CallbackPrefixes.ScheduleDelete}{schedule.ScheduleId}")
            })
            .ToList();

        buttons.Add([InlineKeyboardButton.WithCallbackData("➕ Добавить", CallbackPrefixes.ScheduleAdd)]);
        buttons.Add([InlineKeyboardButton.WithCallbackData(
            $"⏸ Без действий: {ScheduleFormatter.FormatDuration(idleThreshold)}", CallbackPrefixes.ScheduleIdle)]);
        buttons.Add([InlineKeyboardButton.WithCallbackData(ButtonTexts.Cancel, CallbackPrefixes.CancelCommandSelection)]);

        return new InlineKeyboardMarkup(buttons);
    }

    public static InlineKeyboardMarkup GetScheduleAddKeyboard() =>
        new(
        [
            [InlineKeyboardButton.WithCallbackData($"{ScheduleFormatter.ActionIcon(PowerActionKinds.Shutdown)} Выключение", $"{CallbackPrefixes.ScheduleKind}{PowerActionKinds.Shutdown}")],
            [InlineKeyboardButton.WithCallbackData($"{ScheduleFormatter.ActionIcon(PowerActionKinds.Reboot)} Перезагрузка", $"{CallbackPrefixes.ScheduleKind}{PowerActionKinds.Reboot}")],
            [InlineKeyboardButton.WithCallbackData("◀️ Назад", CallbackPrefixes.Schedule)]
        ]);

    public static InlineKeyboardMarkup GetScheduleKindKeyboard(string actionKind) =>
        new(
        [
            [InlineKeyboardButton.WithCallbackData("📅 По дням недели", $"{CallbackPrefixes.ScheduleKind}{actionKind}:{ScheduleKinds.Weekly}")],
            [InlineKeyboardButton.WithCallbackData("⏱ Через интервал", $"{CallbackPrefixes.ScheduleKind}{actionKind}:{ScheduleKinds.Once}")],
            [InlineKeyboardButton.WithCallbackData("◀️ Назад", CallbackPrefixes.ScheduleAdd)]
        ]);

    /// <summary>Фиксированные интервалы разового расписания: выбор кнопкой вместо ввода текстом.</summary>
    public static InlineKeyboardMarkup GetScheduleIntervalKeyboard(string actionKind)
    {
        var rows = ScheduleRules.IntervalChoicesMinutes
            .Chunk(4)
            .Select(chunk => chunk
                .Select(minutes => InlineKeyboardButton.WithCallbackData(
                    ScheduleFormatter.FormatDuration(TimeSpan.FromMinutes(minutes)),
                    $"{CallbackPrefixes.ScheduleInterval}{actionKind}:{minutes}"))
                .ToList())
            .ToList();
        rows.Add([InlineKeyboardButton.WithCallbackData("◀️ Назад", $"{CallbackPrefixes.ScheduleKind}{actionKind}")]);
        return new(rows);
    }

    public static InlineKeyboardMarkup GetSchedulePreviewKeyboard() =>
        new(
        [
            [InlineKeyboardButton.WithCallbackData("✅ Создать", CallbackPrefixes.ScheduleCreate)],
            [InlineKeyboardButton.WithCallbackData(ButtonTexts.Cancel, CallbackPrefixes.CancelCommandSelection)]
        ]);

    /// <summary>Строит клавиатуру списка сессий с фильтрами, без постраничной навигации.</summary>
    public InlineKeyboardMarkup GetSessionsListKeyboard(List<SessionsList> sessionsList, string currentFilter)
    {
        var buttons = new List<List<InlineKeyboardButton>>
        {
            StatusFilters.AllDescriptors
                .Select(f => InlineKeyboardButton.WithCallbackData(
                    FilterLabel(f.Title, currentFilter, f.Key),
                    $"{CallbackPrefixes.StatusFilter}{f.Key}"))
                .ToList()
        };

        foreach (var session in sessionsList)
        {
            var finished = session.DoneCommands + session.FailedCommands == session.TotalCommands;
            var progressIcon = finished ? "✅" : "🔄";
            var errorInfo = session.FailedCommands > 0 ? $" ⚠️{session.FailedCommands}" : "";
            var projectName = string.IsNullOrEmpty(session.ProjectName) ? "" : $" {session.ProjectName}";

            var label = $"{projectName} 👤{session.Username} 📅{session.Date:dd.MM.yy} ({session.DoneCommands}/{session.TotalCommands}){progressIcon}{errorInfo}";
            buttons.Add(
            [
                InlineKeyboardButton.WithCallbackData(
                    TruncateListButtonText(label),
                    $"{CallbackPrefixes.SessionDetails}{session.SessionId}")
            ]);
        }

        return new InlineKeyboardMarkup(buttons);
    }

    private static string FilterLabel(string title, string currentFilter, string filterKey)
    {
        return string.Equals(filterKey, currentFilter, StringComparison.OrdinalIgnoreCase)
            ? $"🔹 {title}"
            : title;
    }

    public InlineKeyboardMarkup GetSessionStatusKeyboard(int sessionId) =>
        new(new List<List<InlineKeyboardButton>>
        {
            new()
            {
                InlineKeyboardButton.WithCallbackData("📋 Команды", $"{CallbackPrefixes.SessionDetails}{sessionId}"),
                InlineKeyboardButton.WithCallbackData("🗑 Удалить", $"{CallbackPrefixes.DeleteSession}{sessionId}")
            }
        });

    public InlineKeyboardMarkup GetSessionCommandsKeyboard(
        List<SessionCommands> sessionCommands, int sessionId, string selectedFilter, int page = 0,
        IReadOnlySet<int>? selectedCommandIds = null)
    {
        var buttons = new List<List<InlineKeyboardButton>>();
        var (tabRow, commandTypeCount) = BuildCommandTabsRow(sessionCommands, sessionId, selectedFilter);
        buttons.Add(tabRow);

        var isFiltered = !string.IsNullOrEmpty(selectedFilter)
            && !string.Equals(selectedFilter, StatusFilters.All, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(selectedFilter, StatusFilters.Summary, StringComparison.OrdinalIgnoreCase);

        var visibleCommands = isFiltered
            ? sessionCommands.Where(c => c.MatchesFilter(selectedFilter)).ToList()
            : sessionCommands;

        var (clampedFilePage, totalFilePages) = Pagination.Calculate(visibleCommands.Count, page, SessionsPageSize);

        if (visibleCommands.Count > 0)
        {
            AddSelectionActionRows(buttons, visibleCommands, sessionId, selectedFilter, clampedFilePage, selectedCommandIds);
        }

        AddCommandItemRows(
            buttons,
            visibleCommands.Skip(clampedFilePage * SessionsPageSize).Take(SessionsPageSize),
            sessionId,
            selectedFilter,
            clampedFilePage,
            showCommandPrefix: !isFiltered && commandTypeCount > 1,
            selectedCommandIds);

        if (totalFilePages > 1)
        {
            var navRow = TryBuildPageNavRow(
                clampedFilePage,
                totalFilePages,
                $"{CallbackPrefixes.CommandsPage}{sessionId}:{selectedFilter}:{clampedFilePage - 1}",
                $"{CallbackPrefixes.CommandsPage}{sessionId}:{selectedFilter}:{clampedFilePage + 1}");
            if (navRow != null)
            {
                buttons.Add(navRow);
            }
        }

        return new InlineKeyboardMarkup(buttons);
    }

    private static (List<InlineKeyboardButton> Row, int CommandTypeCount) BuildCommandTabsRow(
        List<SessionCommands> sessionCommands, int sessionId, string selectedFilter)
    {
        var groups = sessionCommands
            .GroupBy(static c => c.Command, StringComparer.OrdinalIgnoreCase)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .ToList();

        var tabRow = new List<InlineKeyboardButton>(groups.Count);
        foreach (var group in groups)
        {
            var isSelected = string.Equals(selectedFilter, group.Key, StringComparison.OrdinalIgnoreCase);
            var label = isSelected ? $"🔹 {group.Key} ({group.Count()})" : $"{group.Key} ({group.Count()})";
            var nextFilter = isSelected ? StatusFilters.Summary : group.Key;

            tabRow.Add(InlineKeyboardButton.WithCallbackData(
                label,
                $"{CallbackPrefixes.SessionDetails}{sessionId}:{nextFilter}"));
        }

        return (tabRow, groups.Count);
    }

    private static void AddSelectionActionRows(
        List<List<InlineKeyboardButton>> buttons,
        List<SessionCommands> visibleCommands,
        int sessionId,
        string selectedFilter,
        int clampedFilePage,
        IReadOnlySet<int>? selectedCommandIds)
    {
        var selectableCount = 0;
        var selectedCount = 0;
        var rerunnableSelectedCount = 0;

        foreach (var command in visibleCommands)
        {
            if (!command.CanSelect)
            {
                continue;
            }

            selectableCount++;
            if (selectedCommandIds?.Contains(command.CommandId) != true)
            {
                continue;
            }

            selectedCount++;
            if (command.CanRerun)
            {
                rerunnableSelectedCount++;
            }
        }

        var allSelectableSelected = selectableCount > 0 && selectedCount == selectableCount;
        buttons.Add(
        [
            InlineKeyboardButton.WithCallbackData(
                allSelectableSelected ? "Снять выбор" : "Выбрать все",
                $"{CallbackPrefixes.CommandSelectAll}{sessionId}:{selectedFilter}:{clampedFilePage}")
        ]);

        var deleteLabel = selectedCount > 0 ? $"🗑 Удалить ({selectedCount})" : "🗑 Удалить";
        var rerunLabel = rerunnableSelectedCount > 0 ? $"🔁 Повторить ({rerunnableSelectedCount})" : "🔁 Повторить";

        buttons.Add(
        [
            InlineKeyboardButton.WithCallbackData(
                deleteLabel,
                $"{CallbackPrefixes.DeleteSelectedCommands}{sessionId}:{selectedFilter}:{clampedFilePage}"),
            InlineKeyboardButton.WithCallbackData(
                rerunLabel,
                $"{CallbackPrefixes.RerunSelected}{sessionId}:{selectedFilter}")
        ]);
    }

    private static void AddCommandItemRows(
        List<List<InlineKeyboardButton>> buttons,
        IEnumerable<SessionCommands> pageCommands,
        int sessionId,
        string selectedFilter,
        int clampedFilePage,
        bool showCommandPrefix,
        IReadOnlySet<int>? selectedCommandIds)
    {
        foreach (var sessionCommand in pageCommands)
        {
            var statusIcon = sessionCommand.Status == Statuses.Done && !string.IsNullOrWhiteSpace(sessionCommand.ErrorMessage)
                ? "⚠️" : GetCommandStatusIcon(sessionCommand.Status);
            var fileName = Path.GetFileName(sessionCommand.FileName);
            var commandPrefix = showCommandPrefix ? $"{sessionCommand.Command}: " : "";
            var checkPrefix = !sessionCommand.CanSelect
                ? ""
                : selectedCommandIds?.Contains(sessionCommand.CommandId) == true ? "☑️ " : "⬜ ";
            var label = $"{checkPrefix}{statusIcon} {commandPrefix}{fileName}";
            var callback = $"{CallbackPrefixes.CommandToggle}{sessionId}:{sessionCommand.CommandId}:{selectedFilter}:{clampedFilePage}";

            buttons.Add(
            [
                InlineKeyboardButton.WithCallbackData(
                    TruncateListButtonText(label),
                    callback)
            ]);
        }
    }

    private static string GetCommandStatusIcon(string status)
    {
        return status switch
        {
            Statuses.Pending => "⏳",
            Statuses.Processing => "🔄",
            Statuses.Done => "✅",
            Statuses.Failed => "❌",
            Statuses.Deleted => "🗑",
            _ => "❓"
        };
    }

    private static List<InlineKeyboardButton>? TryBuildPageNavRow(
        int clampedPage, int totalPages, string prevCallback, string nextCallback)
    {
        if (totalPages <= 1)
        {
            return null;
        }

        var navRow = new List<InlineKeyboardButton>();
        if (clampedPage > 0)
        {
            navRow.Add(InlineKeyboardButton.WithCallbackData("◀️ Назад", prevCallback));
        }
        if (clampedPage < totalPages - 1)
        {
            navRow.Add(InlineKeyboardButton.WithCallbackData("Вперёд ▶️", nextCallback));
        }

        return navRow.Count > 0 ? navRow : null;
    }

    private static InlineKeyboardMarkup BuildAutomationCommandsKeyboard(
        IEnumerable<CommandDefinition> commandOptions, bool offerCleanup)
    {
        var buttons = commandOptions
            .Select(option => new List<InlineKeyboardButton>
            {
                InlineKeyboardButton.WithCallbackData(option.Name, option.Prefix)
            })
            .ToList();

        if (offerCleanup)
        {
            buttons.Add([InlineKeyboardButton.WithCallbackData("🧹 Очистка проекта", CallbackPrefixes.Cleanup)]);
        }

        buttons.Add([InlineKeyboardButton.WithCallbackData(ButtonTexts.Cancel, CallbackPrefixes.CancelCommandSelection)]);

        return new InlineKeyboardMarkup(buttons);
    }

    private static InlineKeyboardMarkup BuildSelectableCommandsKeyboard(
        UserSession session, IEnumerable<CommandDefinition> commandOptions)
    {
        var buttons = commandOptions
            .Select(option =>
            {
                var isSelected = session.Selection.PendingCommands.Contains(option.Code);
                var text = isSelected ? $"✅ {option.Name}" : option.Name;
                var callbackData = $"{option.Prefix}{(isSelected ? CommandCatalog.DeselectArgument : CommandCatalog.SelectArgument)}";
                return new List<InlineKeyboardButton>
                {
                    InlineKeyboardButton.WithCallbackData(text, callbackData)
                };
            })
            .ToList();

        buttons.Add(
        [
            InlineKeyboardButton.WithCallbackData(ButtonTexts.Apply, CallbackPrefixes.ApplyCommands),
            InlineKeyboardButton.WithCallbackData(ButtonTexts.Cancel, CallbackPrefixes.CancelCommandSelection)
        ]);

        return new InlineKeyboardMarkup(buttons);
    }
}
