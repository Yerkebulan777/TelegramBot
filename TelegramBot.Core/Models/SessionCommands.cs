using TelegramBot.Core.Constants;

namespace TelegramBot.Core.Models;

/// <summary>Команда внутри сессии.</summary>
public sealed class SessionCommands
{
    public string Command { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
    public string? RootPath { get; set; }
    public int CommandId { get; set; }
    public bool IsUpToDate { get; set; }

    /// <summary>Есть что объяснить пользователю: сбой или предупреждение.</summary>
    public bool HasFailureDetail => Status == Statuses.Failed || !string.IsNullOrWhiteSpace(ErrorMessage);

    /// <summary>Команда завершена и может быть поставлена повторно.</summary>
    public bool CanRerun => Status is Statuses.Done or Statuses.Failed;

    /// <summary>Команду можно выбрать на экране сессии (выполняющиеся команды недоступны).</summary>
    public bool CanSelect => Status != Statuses.Processing;

    /// <summary>Подходит ли команда под фильтр вкладки (null — все типы).</summary>
    public bool MatchesFilter(string? commandFilter) =>
        commandFilter is null || string.Equals(Command, commandFilter, StringComparison.OrdinalIgnoreCase);
}
