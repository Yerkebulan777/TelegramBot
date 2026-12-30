using System.Net;
using System.Text;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;
using TelegramBot.Core.Models;

namespace TelegramBot.Server.Helpers;

/// <summary>Renders a completion summary as Telegram HTML (parse mode Html) without database or Telegram I/O.</summary>
public static class CompletionMessageFormatter
{
    /// <summary>Максимум имён файлов или пунктов ошибки в одном сообщении; остальные схлопываются в «и ещё N».</summary>
    private const int MaxItemsInMessage = 15;

    /// <summary>Лимит длины причины сбоя на один файл — чтобы стек/портянка не раздула сообщение.</summary>
    private const int MaxReasonLength = 200;

    /// <summary>Лимит предупреждения CLASH: в нём список непроверенного, а не стек.</summary>
    private const int MaxClashWarningLength = 2500;

    /// <summary>Жёсткий лимит текста под потолок Telegram (4096) с запасом на маркер обрыва.</summary>
    private const int MaxMessageLength = 4000;

    public static string Format(SessionCompletionSummary session)
    {
        var failed = session.Failed;
        var warned = session.Warned;
        var upToDate = session.UpToDate;
        var summary = new StringBuilder();
        var (fileCount, hasMultipleCommands) = AppendJobLines(summary, session);

        var allUpToDate = upToDate.Count > 0
            && upToDate.Count == session.Commands.Count
            && warned.Count == 0;
        if (allUpToDate)
        {
            _ = summary.Append('\n').Append(fileCount == 1
                ? "✅ файл уже актуален"
                : "✅ файлы уже актуальны");
            return ClampToTelegramLimit(summary);
        }

        var duration = session.DurationSeconds is > 0 ? $" ({FormatDuration(session.DurationSeconds.Value)})" : "";
        _ = summary.Append('\n').Append(StatusLine(failed.Count > 0, warned.Count > 0)).Append(duration);
        foreach (var command in session.Commands.Where(command => !string.IsNullOrWhiteSpace(command.SummaryMessage)))
        {
            _ = summary.Append('\n').Append(Encode(command.SummaryMessage!));
        }
        AppendCommandSection(summary, "Ошибка:", failed, hasMultipleCommands, includeReason: true);
        AppendCommandSection(summary, "Предупреждение:", warned, hasMultipleCommands, includeReason: true);
        if (upToDate.Count > 0)
        {
            AppendCommandSection(
                summary,
                upToDate.Count == 1 ? "Уже актуален:" : "Уже актуальны:",
                upToDate,
                hasMultipleCommands,
                includeReason: false);
        }
        return ClampToTelegramLimit(summary);
    }

    private static string StatusLine(bool hasErrors, bool hasWarnings) =>
        hasErrors ? "❌ есть ошибки" : hasWarnings ? "⚠️ есть предупреждения" : "✅ выполнено без ошибок";

    public static string StatusLabel(string status) => status switch
    {
        Statuses.Failed => "❌ Ошибка",
        Statuses.Done => "⚠️ Предупреждение",
        _ => "⚠️ Последняя ошибка"
    };

    private static (int FileCount, bool HasMultipleCommands) AppendJobLines(StringBuilder summary, SessionCompletionSummary session)
    {
        var commands = new List<string>();
        var commandSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fileNames = new List<string>();
        var fileSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var command in session.Commands)
        {
            if (!string.IsNullOrWhiteSpace(command.CommandText) && commandSeen.Add(command.CommandText))
            {
                commands.Add(command.CommandText);
            }

            foreach (var path in command.ModelPaths?.Split('\n') ?? [command.FilePath])
            {
                var fileName = Path.GetFileName(path);
                if (!string.IsNullOrWhiteSpace(fileName) && fileSeen.Add(fileName))
                {
                    fileNames.Add(fileName);
                }
            }
        }

        var project = string.IsNullOrWhiteSpace(session.ProjectName) ? "—" : session.ProjectName.Trim();
        var commandText = commands.Count == 0 ? "—" : string.Join(", ", commands);
        _ = summary.Append(Encode(commandText)).Append('\n').Append(Encode(project));

        // Полный путь в <code>: в Telegram на телефоне тап копирует, на десктопе клик копирует для вставки в проводник.
        // Для CLASH показываем только X_BIM, без папок промежуточных выгрузок NWC.
        var hasClash = commandSeen.Contains(CommandCodes.Clash);
        var folders = session.Commands
            .Where(command => string.Equals(command.Status, Statuses.Done, StringComparison.Ordinal)
                && (!hasClash || command.CommandText == CommandCodes.Clash)
                && !string.IsNullOrWhiteSpace(command.ExportFolder))
            .Select(ExportFolderForDisplay)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(folder => $"📁 <code>{Encode(folder)}</code>")
            .ToList();
        if (folders.Count > 0)
        {
            AppendCappedLines(summary, folders);
        }

        AppendCappedLines(summary, fileNames.Count == 0 ? ["—"] : fileNames.ConvertAll(Encode));
        return (fileNames.Count, commands.Count > 1);
    }

    /// <summary>
    /// DWG экспортируется в подпапку с именем Revit-файла (<c>02_DWG\...\{RevitFileName}</c>); показываем её родителя,
    /// чтобы N файлов дали одну строку, а не N путей.
    /// </summary>
    private static string ExportFolderForDisplay(SessionCommandInfo command)
    {
        var folder = command.ExportFolder!.Trim().TrimEnd('\\', '/');
        var parent = Path.GetDirectoryName(folder);
        return !string.IsNullOrEmpty(parent)
            && string.Equals(Path.GetFileName(folder), Path.GetFileNameWithoutExtension(command.FilePath), StringComparison.OrdinalIgnoreCase)
            ? parent
            : folder;
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    private static void AppendCommandSection(
        StringBuilder summary,
        string title,
        List<SessionCommandInfo> commands,
        bool showCommand,
        bool includeReason)
    {
        if (commands.Count == 0)
        {
            return;
        }

        _ = summary.Append('\n').Append(title);
        var lines = commands.ConvertAll(command =>
        {
            var fileName = Path.GetFileName(command.FilePath);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = command.FilePath;
            }

            var line = new StringBuilder(Encode(fileName));
            if (showCommand && !string.IsNullOrWhiteSpace(command.CommandText))
            {
                _ = line.Append(" [").Append(Encode(command.CommandText)).Append(']');
            }

            if (includeReason)
            {
                _ = line.Append(": ").Append(Encode(FormatReason(command)));
            }

            return line.ToString();
        });
        AppendCappedLines(summary, lines);
    }

    private static void AppendCappedLines(StringBuilder summary, List<string> lines)
    {
        var shown = Math.Min(lines.Count, MaxItemsInMessage);
        for (var i = 0; i < shown; i++)
        {
            _ = summary.Append('\n').Append(lines[i]);
        }

        if (lines.Count > MaxItemsInMessage)
        {
            _ = summary.Append("\n…и ещё ").Append(lines.Count - MaxItemsInMessage);
        }
    }

    public static string FormatReason(SessionCommands command) =>
        FormatReason(command.ErrorMessage, command.FileName, command.RootPath, IsClashWarning(command.Command, command.Status));

    public static string FormatReason(SessionCommandInfo command) =>
        FormatReason(command.ErrorMessage, command.FilePath, command.RootPath, IsClashWarning(command.CommandText, command.Status));

    private static bool IsClashWarning(string commandText, string status) =>
        commandText == CommandCodes.Clash && status == Statuses.Done;

    /// <summary>
    /// Оставляет первую строку причины (без стека), добавляет первый пункт блока «Ошибки:»
    /// и обрезает до <see cref="MaxReasonLength"/>. Предупреждение CLASH остаётся всеми строками
    /// до <see cref="MaxClashWarningLength"/>.
    /// </summary>
    private static string FormatReason(string? errorMessage, string? filePath, string? rootPath, bool isClashWarning)
    {
        if (string.IsNullOrWhiteSpace(errorMessage))
        {
            return "Исполнитель не сообщил причину. Обратитесь к администратору с этим заданием.";
        }

        // Стек/детали обычно идут с переноса — отрезаем первую строку ДО Replace-цепочек,
        // чтобы длинный хвост стека не переписывался каждым проходом.
        var lines = errorMessage.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // ClashManager пишет в первой строке только заголовок, а причину — под «Ошибки:».
        var errors = Array.IndexOf(lines, "Ошибки:");
        errorMessage = isClashWarning
            ? string.Join('\n', lines)
            : errors >= 0 && errors + 1 < lines.Length ? $"{lines[0]} {lines[errors + 1]}" : lines[0];

        // Сокращаем пути, чтобы длинный UNC-путь не скрыл причину.
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var replacement = Path.GetFileName(filePath);
            if (string.IsNullOrWhiteSpace(replacement))
            {
                replacement = filePath;
            }

            errorMessage = errorMessage.Replace(filePath, replacement, StringComparison.OrdinalIgnoreCase)
                .Replace(filePath.Replace('\\', '/'), replacement, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            var root = rootPath.TrimEnd('\\', '/');
            errorMessage = errorMessage.Replace(root + "\\", "", StringComparison.OrdinalIgnoreCase)
                .Replace(root.Replace('\\', '/') + "/", "", StringComparison.OrdinalIgnoreCase);
        }

        errorMessage = errorMessage
            .Replace("File validation failed for path:", "Файл не прошёл проверку пути, доступности или формата:", StringComparison.OrdinalIgnoreCase)
            .Replace("Process timed out after", "Превышено время выполнения:", StringComparison.OrdinalIgnoreCase)
            .Replace("Process exited with code", "Программа завершилась с ошибкой. Код:", StringComparison.OrdinalIgnoreCase)
            .Replace("Revit exited without writing the required ResultFile", "Revit завершился без отчёта о результате. Успешное выполнение не подтверждено.", StringComparison.OrdinalIgnoreCase)
            .Replace("Invalid plugin result file", "Не удалось прочитать результат: плагин создал некорректный файл отчёта.", StringComparison.OrdinalIgnoreCase)
            .Replace("Plugin reported failure", "Плагин сообщил об ошибке выполнения.", StringComparison.OrdinalIgnoreCase)
            .Replace("Plugin reported cancellation", "Плагин сообщил об отмене выполнения.", StringComparison.OrdinalIgnoreCase)
            .Replace("Unknown command type:", "Неизвестная команда:", StringComparison.OrdinalIgnoreCase);

        return TextTruncator.Truncate(errorMessage, isClashWarning ? MaxClashWarningLength : MaxReasonLength);
    }

    /// <summary>Гарантирует, что сообщение не превысит лимит Telegram — иначе SendAsync выбросит исключение.</summary>
    private static string ClampToTelegramLimit(StringBuilder summary)
    {
        if (summary.Length <= MaxMessageLength)
        {
            return summary.ToString();
        }

        // Режем по границе строки, чтобы не разорвать <code>/&amp;-сущность.
        var cut = summary.ToString(0, MaxMessageLength - 1);
        var lastNewline = cut.LastIndexOf('\n');
        return (lastNewline > 0 ? cut[..lastNewline] : cut) + "\n…";
    }

    private static string FormatDuration(int totalSeconds)
    {
        var duration = TimeSpan.FromSeconds(totalSeconds);

        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours} ч {duration.Minutes:D2} мин"
            : duration.TotalMinutes >= 1 ? $"{duration.Minutes} мин {duration.Seconds:D2} с" : $"{duration.Seconds} с";
    }
}
