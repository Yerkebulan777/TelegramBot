using TelegramBot.Core.Config;

namespace TelegramBot.Core.Models;

/// <summary>
/// Represents a user session with DB-backed message tracking.
/// </summary>
public sealed class UserSession
{
    public long UserId { get; init; }
    public DateTime LastActivity { get; set; } = DateTime.UtcNow;

    /// <summary>Состояние и переходы потока выбора задания (команды, файлы, навигация).</summary>
    public SelectionFlow Selection { get; } = new();

    /// <summary>Снимок последнего успешно отрисованного экрана выбора для быстрого тоггла без повторного SMB-обхода.</summary>
    public SelectionScreenSnapshot? CurrentSelectionScreen { get; set; }

    public SelectionScreenSnapshot? TryGetMatchingSelectionScreen() =>
        CurrentSelectionScreen is { } snapshot
        && string.Equals(
            FileSystemOptions.NormalizePath(snapshot.Path),
            FileSystemOptions.NormalizePath(Selection.CurrentPath),
            StringComparison.OrdinalIgnoreCase)
            ? snapshot
            : null;

    /// <summary>Текущий фильтр в /status: ALL, ACTIVE, DONE, FAILED.</summary>
    public string StatusFilter { get; set; } = "ALL";
    public (int SessionId, string Filter)? RerunSelection { get; set; }
    public HashSet<int> RerunCommandIds { get; } = [];

    /// <summary>False until the first user interaction on this session (slash command, text message, or callback).
    /// Used to detect stale sessions (after restart, idle eviction, or first run) and redirect to /start once.</summary>
    public bool Initialized { get; set; }
    public int SessionId { get; set; }
    public int? CommandSelectionMessageId { get; set; }
    public int? FileSelectionMessageId { get; set; }
    public int? StatusMessageId { get; set; }
    public string RootPath { get; private set; } = string.Empty;
    public bool AwaitingRootPath { get; set; }

    /// <summary>Пользователь — администратор корня и может запускать «Очистку проекта».</summary>
    public bool CanCleanup { get; set; }

    /// <summary>Когда показан предпросмотр очистки: кнопка удаления живёт 5 минут от этого момента.</summary>
    public DateTime? CleanupPreviewIssuedAtUtc { get; set; }

    /// <summary>Когда показано подтверждение питания: кнопка действия живёт 5 минут от этого момента.</summary>
    public DateTime? PowerConfirmIssuedAtUtc { get; set; }

    /// <summary>Черновик расписания /schedule; null — ввод текста не ждём.</summary>
    public ScheduleDraft? ScheduleDraft { get; set; }

    /// <summary>Активный поток /ask (выбор модели с DATA-экспортом и ввод вопроса).</summary>
    public AskFlow Ask { get; } = new();

    /// <summary>Message ID of the last user-sent message (slash command or reply keyboard button).</summary>
    public int? LastUserMessageId { get; set; }

    /// <summary>
    /// Resets the session state for a new command flow. Сброс потока выбора делегируется
    /// в <see cref="SelectionFlow.Reset"/>.
    /// </summary>
    public void Reset(string rootPath)
    {
        RootPath = rootPath;
        Selection.Reset(rootPath);
        CurrentSelectionScreen = null;
        CommandSelectionMessageId = null;
        FileSelectionMessageId = null;
        StatusMessageId = null;
        SessionId = 0;
        // Cleanup owns LastUserMessageId; resetting the view must preserve failed deletions.
        StatusFilter = "ALL";
        RerunSelection = null;
        RerunCommandIds.Clear();
        AwaitingRootPath = false;
        CanCleanup = false;
        CleanupPreviewIssuedAtUtc = null;
        PowerConfirmIssuedAtUtc = null;
        ScheduleDraft = null;
        Ask.End();
    }
}
