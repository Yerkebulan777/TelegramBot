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
        var originals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var originalNames = originals.GetAlternateLookup<ReadOnlySpan<char>>();
        var kept = new HashSet<string>();

        foreach (var path in files
            .OrderBy(static path => Path.GetFileNameWithoutExtension(path.AsSpan()).Length)
            .ThenBy(static path => path, StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (HasOriginal(name.AsSpan(), originalNames))
            {
                continue;
            }

            originals.Add(name);
            kept.Add(path);
        }

        return [.. kept.OrderBy(static path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)];
    }

    private static bool HasOriginal(
        ReadOnlySpan<char> name, HashSet<string>.AlternateLookup<ReadOnlySpan<char>> originals)
    {
        if (originals.Contains(name))
        {
            return true;
        }

        // Якорь $ в CopyTailPattern допускает один завершающий перевод строки.
        if (name.Length > 0 && name[^1] == '\n')
        {
            name = name[..^1];
            if (originals.Contains(name))
            {
                return true;
            }
        }

        while (name.Length >= 3 && name[^1] == ')')
        {
            var openParen = name.LastIndexOf('(');
            if (openParen < 0 || !CopyTailPattern().IsMatch(name[openParen..]))
            {
                break;
            }

            name = name[..openParen];
            if (originals.Contains(name))
            {
                return true;
            }

            // Пробел перед номером может быть частью имени или суффикса копии.
            if (name.Length > 0 && name[^1] == ' ')
            {
                name = name[..^1];
                if (originals.Contains(name))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
