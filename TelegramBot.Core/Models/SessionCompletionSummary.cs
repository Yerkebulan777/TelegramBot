using TelegramBot.Core.Constants;

namespace TelegramBot.Core.Models;

/// <summary>Сводка завершённой сессии для Telegram-уведомления.</summary>
public sealed class SessionCompletionSummary
{
    public long UserId { get; set; }
    public string? Username { get; set; }
    public string? ProjectName { get; set; }
    public int DoneFiles { get; set; }
    public int FailedFiles { get; set; }
    public int TotalFiles { get; set; }
    public int? DurationSeconds { get; set; }
    public List<SessionCommandInfo> Commands { get; set; } = [];

    /// <summary>Материализованный список: каждое обращение — один проход, без отложенного Where-запроса.</summary>
    public List<SessionCommandInfo> Failed =>
        Commands.FindAll(static command => string.Equals(command.Status, Statuses.Failed, StringComparison.Ordinal));

    /// <summary>
    /// Done-строки с <see cref="SessionCommandInfo.ErrorMessage"/> — warning плагина, не сбой.
    /// </summary>
    public List<SessionCommandInfo> Warned =>
        Commands.FindAll(static command => string.Equals(command.Status, Statuses.Done, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(command.ErrorMessage));

    /// <summary>Done-строки, завершённые без запуска Revit: выходные файлы уже были актуальны.</summary>
    public List<SessionCommandInfo> UpToDate =>
        Commands.FindAll(static command => string.Equals(command.Status, Statuses.Done, StringComparison.Ordinal)
            && command.IsUpToDate);
}

/// <summary>Строка команды сессии: код, путь файла, статус и сообщение исполнителя.</summary>
public sealed class SessionCommandInfo
{
    public string FilePath { get; set; } = string.Empty;
    public string? RootPath { get; set; }
    public string CommandText { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }

    /// <summary>Абсолютная папка экспорта, вычисленная Worker из <c>outputFiles</c>; null — экспорта нет.</summary>
    public string? ExportFolder { get; set; }

    /// <summary>Только <c>CLASH</c>: пути выбранных RVT, по одному в строке.</summary>
    public string? ModelPaths { get; set; }

    /// <summary>Только <c>CLASH</c>: пути отчётов Excel, по одному в строке.</summary>
    public string? OutputFiles { get; set; }

    /// <summary>Итог проверки коллизий от плагина.</summary>
    public string? SummaryMessage { get; set; }

    /// <summary>Команда завершена без запуска Revit: актуальные файлы экспорта уже существовали.</summary>
    public bool IsUpToDate { get; set; }
}
