using System.Text;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;

namespace TelegramBot.Server.Helpers;

/// <summary>Пара (команда, файл), чей экспорт уже актуален и не требует запуска Revit.</summary>
public sealed record UpToDateExport(string Command, string FilePath);

/// <summary>
/// Тексты сообщений о задании — чистый текст без разметки. Отправляет их
/// <c>TelegramOutputService.SendMessageAsync</c>, который экранирует текст ровно один раз.
/// Выделено из <c>SlashCommandService</c>: чистая сборка строк через StringBuilder.
/// </summary>
public static class JobMessageFormatter
{
    /// <summary>Жёсткий лимит длины после MarkdownV2-экранирования под потолок Telegram (4096).</summary>
    private const int MaxEscapedMessageLength = 4000;

    public static string BuildJobQueuedMessage(
        IReadOnlyList<string> commandNames,
        string projectName,
        IEnumerable<string> sectionNames,
        IReadOnlyList<string> queuedFilePaths,
        IReadOnlyList<CommandConflict>? skippedPairs = null)
    {
        var builder = BuildSelectionSummary(
            "✅ Задание успешно добавлено в очередь",
            commandNames,
            projectName,
            sectionNames,
            queuedFilePaths,
            includeStatusHint: true);

        if (skippedPairs is { Count: > 0 })
        {
            _ = builder.AppendLine().Append(BuildConflictsMessage(skippedPairs));
        }

        return builder.ToString();
    }

    /// <summary>Сообщение, когда все найденные файлы уже имеют актуальный экспорт и запуск Revit не нужен.</summary>
    public static string BuildAllUpToDateMessage(
        IReadOnlyList<string> commandNames,
        string projectName,
        IEnumerable<string> sectionNames,
        IReadOnlyList<UpToDateExport> upToDateExports,
        bool hasMissingFiles = false)
    {
        var filePaths = upToDateExports
            .Select(export => export.FilePath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var header = (filePaths.Count == 1, hasMissingFiles) switch
        {
            (true, true) => "✅ Найденный файл уже актуален, экспорт не требуется",
            (false, true) => "✅ Все найденные файлы уже актуальны, экспорт не требуется",
            (true, false) => "✅ Выбранный файл уже актуален, экспорт не требуется",
            (false, false) => "✅ Все выбранные файлы уже актуальны, экспорт не требуется",
        };

        return BuildSelectionSummary(
            header,
            commandNames,
            projectName,
            sectionNames,
            filePaths,
            includeStatusHint: false).ToString();
    }

    /// <summary>Список пар (файл/команда), пропущенных при постановке в очередь из-за актуального экспорта.</summary>
    public static string BuildUpToDateMessage(IReadOnlyList<UpToDateExport> upToDateExports, bool showCommand)
    {
        const int maxDetails = 8;
        if (upToDateExports.Count == 0)
        {
            return string.Empty;
        }

        var header = upToDateExports.Count == 1
            ? "✅ Уже актуален (запуск не требуется):"
            : $"✅ Уже актуальны (запуск не требуется): {upToDateExports.Count}";

        var builder = new StringBuilder()
            .AppendLine()
            .AppendLine(header);
        var shown = 0;
        foreach (var export in upToDateExports.Take(maxDetails))
        {
            var line = showCommand
                ? $"• {Path.GetFileName(export.FilePath)} — {export.Command}"
                : $"• {Path.GetFileName(export.FilePath)}";
            if (builder.Length + line.Length > 800)
            {
                break;
            }
            _ = builder.AppendLine(line);
            shown++;
        }
        if (shown < upToDateExports.Count)
        {
            _ = builder.AppendLine($"Ещё: {upToDateExports.Count - shown}");
        }

        return builder.ToString();
    }

    private static StringBuilder BuildSelectionSummary(
        string header,
        IReadOnlyList<string> commandNames,
        string projectName,
        IEnumerable<string> sectionNames,
        IReadOnlyList<string> filePaths,
        bool includeStatusHint)
    {
        var builder = new StringBuilder()
            .AppendLine(header)
            .AppendLine()
            .AppendLine("🧰 Команды");

        foreach (var commandName in commandNames)
        {
            _ = builder.AppendLine($"• {commandName}");
        }

        _ = builder
            .AppendLine()
            .AppendLine("📌 Проект")
            .AppendLine(projectName)
            .AppendLine()
            .AppendLine("📂 Разделы");

        foreach (var sectionName in sectionNames)
        {
            if (builder.Length + sectionName.Length * 2 > 900)
            {
                _ = builder.AppendLine(includeStatusHint
                    ? "• Остальные разделы — в /status"
                    : "• И другие разделы");
                break;
            }
            _ = builder.AppendLine($"• {sectionName}");
        }

        _ = builder
            .AppendLine()
            .AppendLine("📄 Файлы");

        var shownFiles = 0;
        foreach (var filePath in filePaths)
        {
            var line = $"• {Path.GetFileName(filePath)}";
            if (builder.Length + line.Length > 1400)
            {
                break;
            }
            _ = builder.AppendLine(line);
            shownFiles++;
        }
        if (shownFiles < filePaths.Count)
        {
            var remaining = filePaths.Count - shownFiles;
            _ = builder.AppendLine(includeStatusHint
                ? $"Ещё файлов: {remaining}. Полный список: /status"
                : $"Ещё файлов: {remaining}");
        }

        return builder;
    }

    /// <summary>Предупреждение о выбранных файлах, не прошедших проверку наличия; пусто, если таких нет.</summary>
    public static string BuildMissingFilesMessage(IReadOnlyList<string> filePaths)
    {
        const int maxDetails = 8;
        if (filePaths.Count == 0)
        {
            return string.Empty;
        }

        var builder = new StringBuilder()
            .AppendLine()
            .AppendLine($"⚠️ Не добавлено файлов: {filePaths.Count} (не найдены или сеть не ответила)");
        foreach (var filePath in filePaths.Take(maxDetails))
        {
            _ = builder.AppendLine($"• {Path.GetFileName(filePath)}");
        }
        if (filePaths.Count > maxDetails)
        {
            _ = builder.AppendLine($"Ещё файлов: {filePaths.Count - maxDetails}");
        }
        return builder.ToString();
    }

    public static string BuildConflictsMessage(IReadOnlyList<CommandConflict> conflicts)
    {
        const int maxDetails = 8;
        var shown = 0;
        var builder = new StringBuilder()
            .AppendLine($"⚠️ Повторно не добавлено операций: {conflicts.Count}");
        foreach (var conflict in conflicts.Take(maxDetails))
        {
            var line = new StringBuilder($"• {Path.GetFileName(conflict.FilePath)} — {conflict.Command}");
            if (conflict.SessionId is { } sessionId && conflict.CreatedAt is { } createdAt)
            {
                var status = conflict.Status == Statuses.Processing ? "выполняется по данным очереди" : "ожидает запуска";
                _ = line.Append($": задание #{sessionId}, операция #{conflict.CommandId}, {status}; добавлено {createdAt:dd.MM.yyyy HH:mm} UTC");
            }
            else
            {
                _ = line.Append(": совпадение при добавлении; прежняя операция уже изменила статус");
            }
            if (builder.Length + line.Length > 1800)
            {
                break;
            }
            _ = builder.AppendLine(line.ToString());
            shown++;
        }
        if (conflicts.Count > shown)
        {
            _ = builder.AppendLine($"Ещё операций: {conflicts.Count - shown}. Состояние заданий: /status");
        }
        return builder.ToString();
    }

    /// <summary>
    /// Обрезает сообщение по границе строки так, чтобы итоговый текст после
    /// <see cref="MarkdownHelper.Escape"/> укладывался в лимит Telegram.
    /// </summary>
    public static string ClampForTelegram(string message)
    {
        if (string.IsNullOrEmpty(message) || MarkdownHelper.Escape(message).Length <= MaxEscapedMessageLength)
        {
            return message;
        }

        const string suffix = "\n…";
        var budget = MaxEscapedMessageLength - suffix.Length;
        var builder = new StringBuilder();
        var escapedLength = 0;

        foreach (var rawLine in message.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var separatorCost = builder.Length > 0 ? 1 : 0;
            var lineEscapedLength = MarkdownHelper.Escape(line).Length;

            if (escapedLength + separatorCost + lineEscapedLength > budget)
            {
                if (builder.Length == 0)
                {
                    // Длина экранированного префикса не убывает с ростом префикса, поэтому граница ищется
                    // двоичным поиском, а не шагом назад по символу с полным Escape на каждый шаг.
                    var low = 0;
                    var high = Math.Min(line.Length, budget);
                    while (low < high)
                    {
                        var middle = low + (high - low + 1) / 2;
                        if (MarkdownHelper.Escape(line[..middle]).Length <= budget)
                        {
                            low = middle;
                        }
                        else
                        {
                            high = middle - 1;
                        }
                    }

                    _ = builder.Append(line[..low]);
                }
                break;
            }

            if (separatorCost > 0)
            {
                _ = builder.Append('\n');
                escapedLength++;
            }

            _ = builder.Append(line);
            escapedLength += lineEscapedLength;
        }

        _ = builder.Append(suffix);
        return builder.ToString();
    }
}
