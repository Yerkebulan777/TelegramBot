using TelegramBot.Core.Models;

namespace TelegramBot.Server.Helpers;

/// <summary>Группы файлов по началу имени — для кнопок на экране выбора.</summary>
public static class FileNameGrouping
{
    private static readonly char[] _separators = ['_', '-', ' '];

    /// <summary>
    /// Группы файлов экрана по первым частям имени; части делятся <c>_</c>, <c>-</c> и пробелом, которые между
    /// собой не различаются. Группа — от двух файлов, но не все файлы экрана. Берётся наименьшее число частей,
    /// при котором групп хотя бы две, а если такого нет — при котором есть одна: так общий код проекта и
    /// одиночный посторонний файл не заслоняют разделы.
    /// </summary>
    public static IReadOnlyList<IGrouping<string, string>> Group(IReadOnlyList<SelectionEntry> entries)
    {
        var files = entries.Where(static entry => !entry.IsDirectory).Select(static entry => entry.Path).ToList();

        // Частей в имени не больше, чем символов.
        var longest = files.Select(static path => Path.GetFileName(path).Length).DefaultIfEmpty().Max();
        var levels = Enumerable.Range(1, longest).Select(parts => GroupsAt(files, parts));

        return levels.FirstOrDefault(static groups => groups.Count > 1)
            ?? levels.FirstOrDefault(static groups => groups.Count == 1)
            ?? [];
    }

    private static List<IGrouping<string, string>> GroupsAt(List<string> files, int parts) =>
        [.. files
            // Регистр не различается, как и в токене кнопки: иначе две группы получили бы один токен.
            .GroupBy(path => NameStart(path, parts), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1 && group.Count() < files.Count)
            .OrderBy(static group => group.Key, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Первые <paramref name="parts"/> частей имени файла, соединённые <c>_</c>.</summary>
    private static string NameStart(string path, int parts) =>
        string.Join('_', Path.GetFileNameWithoutExtension(path)
            .Split(_separators, StringSplitOptions.RemoveEmptyEntries)
            .Take(parts));
}
