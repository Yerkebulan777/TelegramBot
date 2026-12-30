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
        var files = entries
            .Where(static entry => !entry.IsDirectory)
            .Select(static entry => (entry.Path, Parts: NameParts(entry.Path)))
            .ToArray();
        if (files.Length == 0)
        {
            return [];
        }

        // Уровней не больше, чем частей в имени: при большем числе частей ключ уже не меняется.
        var maxParts = files.Max(static file => file.Parts.Length);
        List<IGrouping<string, string>>? singleGroup = null;
        for (var parts = 1; parts <= maxParts; parts++)
        {
            var groups = GroupsAt(files, parts);
            if (groups.Count > 1)
            {
                return groups;
            }

            if (groups.Count == 1)
            {
                singleGroup ??= groups;
            }
        }

        return singleGroup ?? [];
    }

    private static List<IGrouping<string, string>> GroupsAt((string Path, string[] Parts)[] files, int parts) =>
        [.. files
            // Регистр не различается, как и в токене кнопки: иначе две группы получили бы один токен.
            .GroupBy(
                file => string.Join('_', file.Parts, 0, Math.Min(parts, file.Parts.Length)),
                file => file.Path,
                StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() is var count && count > 1 && count < files.Length)
            .OrderBy(static group => group.Key, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Части имени файла между <c>_</c>, <c>-</c> и пробелом.</summary>
    private static string[] NameParts(string path) =>
        Path.GetFileNameWithoutExtension(path).Split(_separators, StringSplitOptions.RemoveEmptyEntries);
}
