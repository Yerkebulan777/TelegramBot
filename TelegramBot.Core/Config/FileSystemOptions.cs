namespace TelegramBot.Core.Config;

/// <summary>
/// Конфигурация файловой системы и путей.
/// </summary>
public sealed class FileSystemOptions
{
    /// <summary>Имя секции конфигурации в appsettings.json.</summary>
    public const string SectionName = "FileSystem";

    /// <summary>Корневая директория для файлового браузера.</summary>
    public string RootPath { get; set; } = string.Empty;

    /// <summary>Относительный путь к RVT-файлам внутри раздела.</summary>
    public string RvtDirectoryName { get; set; } = "01_RVT";

    /// <summary>Относительный путь к директории проекта.</summary>
    public string ProjectDirectoryName { get; set; } = "01_PROJECT";

    /// <summary>Регулярное выражение для папок разделов.</summary>
    public string SectionFolderPattern { get; set; } = @"^(\d{2}|\d{3}|I{1,3})_";

    /// <summary>
    /// Путь к директории логов. Если не задан (null или пусто),
    /// используется дефолтный путь: %USERPROFILE%\Documents\TelegramBot\Logs.
    /// </summary>
    public string? LogDirectory { get; set; }

    /// <summary>
    /// Путь к директории для TaskFile/ResultFile XML-обмена между Worker и BIM-исполнителями.
    /// Если не задан (null или пусто), используется дефолтный путь:
    /// <c>%USERPROFILE%\Documents\TelegramBot\TaskDirectory</c> — на одном уровне с <c>Logs\</c>,
    /// чтобы админ мог открыть папку вручную и проверить активные task/result XML-файлы.
    /// </summary>
    public string? TaskDirectory { get; set; }

    /// <summary>
    /// Возвращает эффективный путь к TaskDirectory: значение из конфига или дефолт.
    /// Используется Worker'ом и любым другим кодом, который пишет/читает task/result XML.
    /// </summary>
    public string GetEffectiveTaskDirectory()
    {
        return Path.GetFullPath(!string.IsNullOrWhiteSpace(TaskDirectory)
            ? TaskDirectory
            : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Documents",
            "TelegramBot",
            "TaskDirectory"));
    }

    /// <summary>Проверяет, что путь находится внутри указанной корневой директории.</summary>
    public static bool IsPathWithinRoot(string rootPath, string path) =>
        CheckWithinRoot(rootPath, path, static (candidate, root) => !HasReparseAncestor(candidate, root));

    /// <summary>
    /// Вариант <see cref="IsPathWithinRoot"/> для многих листьев в одном каталоге (экспорт DWG лежит
    /// в каталоге имени модели): сам путь проверяется всегда, а вердикт по каталогу выше берёт
    /// <paramref name="parentIsWithinRoot"/> — например, из кеша.
    /// </summary>
    public static bool IsPathWithinRoot(string rootPath, string path, Func<string, bool> parentIsWithinRoot) =>
        CheckWithinRoot(rootPath, path, (candidate, root) =>
        {
            // Лист — тот же критерий, что первый шаг HasReparseAncestor.
            if (IsReparsePoint(candidate))
            {
                return false;
            }

            if (candidate.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var parent = Path.GetDirectoryName(candidate);
            return parent is not null && parentIsWithinRoot(parent);
        });

    // Лексический префикс и fail-closed общие; что проверять в ФС, решает fileSystemCheck.
    private static bool CheckWithinRoot(string rootPath, string path, Func<string, string, bool> fileSystemCheck)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var root = NormalizePath(rootPath);
            var candidate = NormalizePath(path);

            if (!candidate.Equals(root, StringComparison.OrdinalIgnoreCase)
                && !candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return fileSystemCheck(candidate, root);
        }
        catch
        {
            return false;
        }
    }

    // Junction/symlink, которым является сам файл или каталог пути.
    private static bool IsReparsePoint(string candidate) =>
        IsReparseFile(candidate) || IsReparseDirectory(new DirectoryInfo(candidate));

    private static bool IsReparseFile(string path) =>
        File.Exists(path) && new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);

    private static bool IsReparseDirectory(DirectoryInfo directory) =>
        directory.Exists && directory.Attributes.HasFlag(FileAttributes.ReparsePoint);

    // Junction/symlink в любом компоненте пути (включая сам корень) выводит наружу,
    // лексический префикс этого не видит.
    private static bool HasReparseAncestor(string candidate, string root)
    {
        if (IsReparseFile(candidate))
        {
            return true;
        }

        DirectoryInfo? current = new DirectoryInfo(candidate);
        while (current is not null)
        {
            if (IsReparseDirectory(current))
            {
                return true;
            }

            if (NormalizePath(current.FullName).Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            current = current.Parent;
        }

        return false;
    }

    public static string NormalizePath(string path)
    {
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
