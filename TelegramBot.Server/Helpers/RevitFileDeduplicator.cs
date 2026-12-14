using System.Text.RegularExpressions;

namespace TelegramBot.Server.Helpers;

/// <summary>
/// Скрывает копии RVT-файлов: то же имя или имя оригинала с номером копии — «(1)», «(3)».
/// Другие окончания («_ГЭ», «_И», «_Р+3») — самостоятельные модели.
/// </summary>
public static partial class RevitFileDeduplicator
{
    [GeneratedRegex(@"^( ?\(\d+\))*$")]
    private static partial Regex CopyTailPattern();

    /// <summary>Результат отсортирован по имени файла; из копий остаётся самое короткое имя.</summary>
    public static List<string> Deduplicate(IReadOnlyCollection<string> files)
    {
        var originals = new List<string>();
        var kept = new HashSet<string>();

        foreach (var path in files
            .OrderBy(static path => Path.GetFileNameWithoutExtension(path).Length)
            .ThenBy(static path => path, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (originals.Any(original => IsCopy(name, original)))
            {
                continue;
            }

            originals.Add(name);
            kept.Add(path);
        }

        return [.. kept.OrderBy(static path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)];
    }

    private static bool IsCopy(string name, string original)
    {
        return name.StartsWith(original, StringComparison.OrdinalIgnoreCase)
            && CopyTailPattern().IsMatch(name.AsSpan(original.Length));
    }
}
