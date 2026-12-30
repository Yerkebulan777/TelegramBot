using System.Text;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;
using TelegramBot.Data;
using TelegramBot.Server.Helpers;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application;

/// <summary>
/// Рендерит список сессий /status: загрузка списка, шапка с фильтром, отправка или редактирование.
/// Используется из <see cref="SlashCommandService"/> (исходный /status) и <see cref="Handlers.SessionManagementHandler"/> (фильтры/возврат).
/// </summary>
public sealed class SessionsListRenderer(
    SessionDataService sessionDataService,
    KeyboardBuilder keyboardBuilder,
    TelegramOutputService outputService,
    ILogger<SessionsListRenderer> logger)
{
    /// <summary>Строит текст сообщения и клавиатуру для текущего фильтра.</summary>
    private async Task<(string Text, InlineKeyboardMarkup Keyboard)> BuildAsync(
        long userId, string filter, CancellationToken cancellationToken = default)
    {
        var sessions = await sessionDataService.GetSessionsListFilteredAsync(userId, filter, cancellationToken);
        var text = $"{StatusFilters.GetTitle(filter)} (всего {sessions.Count})";
        var keyboard = keyboardBuilder.GetSessionsListKeyboard(sessions, filter);
        return (text, keyboard);
    }

    /// <summary>Отправляет список как новое сообщение (первый запуск /status).</summary>
    public async Task<Message?> SendNewAsync(long userId, string filter, CancellationToken cancellationToken = default)
    {
        var (text, keyboard) = await BuildAsync(userId, filter, cancellationToken);
        return await outputService.SendMessageWithKeyboardAsync(userId, text, keyboard, cancellationToken);
    }

    /// <summary>Редактирует существующее сообщение /status (переключение фильтра, возврат после удаления).</summary>
    public async Task EditExistingAsync(
        long userId, int targetMessageId, string filter, string username, CancellationToken cancellationToken = default)
    {
        var (text, keyboard) = await BuildAsync(userId, filter, cancellationToken);
        logger.LogInformation("{Username} view sessions: filter={Filter}", username, filter);
        await outputService.EditMessageTextWithKeyboardAsync(userId, targetMessageId, text, keyboard);
    }

    /// <summary>
    /// Строит текст статуса одной сессии: шапка (проект/дата) + сводка по группам команд.
    /// Вынесено из SessionManagementHandler — presentation-логика централизована в рендерере.
    /// </summary>
    public static string BuildStatusReply(SessionStatus sessionStatus, List<SessionCommands>? sessionCommands = null)
    {
        var projectName = sessionStatus.ProjectName;

        if (sessionCommands == null || sessionCommands.Count == 0)
        {
            return $"{projectName}\n  📅 {sessionStatus.CreatedAt:dd.MM.yyyy · HH:mm}";
        }

        // Sessions.Status не хранит Done/Failed — итог виден только по командам.
        var statusIcon = sessionCommands.Any(c => c.Status is Statuses.Pending or Statuses.Processing) ? "🔄"
            : sessionCommands.Any(c => c.Status == Statuses.Failed) ? "❌"
            : sessionCommands.Any(c => !string.IsNullOrWhiteSpace(c.ErrorMessage)) ? "⚠️"
            : "✅";

        var header = $"{statusIcon} {projectName}\n  📅 {sessionStatus.CreatedAt:dd.MM.yyyy · HH:mm}";

        var commandLines = sessionCommands
            .GroupBy(static c => c.Command)
            .OrderBy(static g => g.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var totalInGroup = group.Count();
                var doneInGroup = group.Count(static c => c.Status == Statuses.Done);
                var failedInGroup = group.Count(static c => c.Status == Statuses.Failed);
                var warnedInGroup = group.Count(static c => c.Status == Statuses.Done && !string.IsNullOrWhiteSpace(c.ErrorMessage));
                var processingInGroup = group.Count(static c => c.Status == Statuses.Processing);
                var upToDateInGroup = group.Count(static c => c.Status == Statuses.Done && c.IsUpToDate);
                var filesLabel = totalInGroup == 1 ? "файл" : "файлов";

                var groupStatusIcon = "⏳";
                if (failedInGroup > 0)
                {
                    groupStatusIcon = "❌";
                }
                else if (warnedInGroup > 0)
                {
                    groupStatusIcon = "⚠️";
                }
                else if (doneInGroup == totalInGroup)
                {
                    groupStatusIcon = "✅";
                }
                else if (processingInGroup > 0)
                {
                    groupStatusIcon = "🔄";
                }

                var upToDateSuffix = upToDateInGroup switch
                {
                    0 => "",
                    _ when upToDateInGroup == totalInGroup => totalInGroup == 1 ? " · уже актуален" : " · уже актуальны",
                    _ => $" · уже актуальны: {upToDateInGroup}"
                };

                return $"📦 {group.Key} ({doneInGroup}/{totalInGroup}) {groupStatusIcon} · {totalInGroup} {filesLabel}{upToDateSuffix}";
            });

        var commandsText = string.Join("\n", commandLines);

        // StringBuilder вместо += : нет квадратичного пересоздания строки по каждому файлу.
        var text = new StringBuilder($"{header}\n━━━━━━━━━━━━━━━━━━━━\n{commandsText}");
        foreach (var command in sessionCommands.Where(static c => c.HasFailureDetail))
        {
            var file = TextTruncator.Truncate(Path.GetFileName(command.FileName), 80);
            var isClashWarning = command.Command == CommandCodes.Clash && command.Status == Statuses.Done;
            var reason = isClashWarning
                ? CompletionMessageFormatter.FormatReason(command)
                : TextTruncator.Truncate(CompletionMessageFormatter.FormatReason(command).ReplaceLineEndings(" "), 100);
            var label = CompletionMessageFormatter.StatusLabel(command.Status);
            var prefix = $"\n{label} · {command.Command} · {file}: ";
            var line = prefix + reason;
            if (text.Length + line.Length > 3500)
            {
                if (isClashWarning)
                {
                    var remaining = 3500 - text.Length - prefix.Length;
                    if (remaining > 50)
                    {
                        _ = text.Append(prefix).Append(TextTruncator.Truncate(reason, remaining));
                    }
                }
                _ = text.Append("\n…");
                return text.ToString();
            }
            _ = text.Append(line);
        }

        return text.ToString();
    }
}
