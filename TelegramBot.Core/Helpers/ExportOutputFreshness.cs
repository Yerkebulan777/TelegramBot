using System.Collections.Concurrent;
using System.Collections.Frozen;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;

namespace TelegramBot.Core.Helpers;

/// <summary>
/// Адаптация проверки актуальности экспорта из RevitBIMFusion (<c>OutputFreshness</c> и <c>ExportRequest.IsFreshOutputAvailable</c>).
/// Проверяет наличие непустых экспортированных файлов новее исходного <c>.rvt</c> и моложе <see cref="MaxAge"/>.
/// </summary>
public static class ExportOutputFreshness
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    // Проверка корня повторяется для каждой команды одного файла в одном сабмите, а обход предков
    // пути на SMB — несколько metadata-вызовов. Ключ включает rootPath: смена корня администратором
    // не переиспользует устаревший результат.
    private static readonly ConcurrentDictionary<(string RootPath, string ExportDirectory), bool> RootValidationCache = new();
    private const int MaxRootValidationCacheEntries = 512;
    private const string DwgSearchPattern = "*.dwg";
    private const string DwgCompleteMarkerFileName = ".rbf-dwg-export-complete";
    private const string DataFopExtension = ".txt";

    /// <summary>
    /// Возвращает <c>true</c>, если для команды экспорта уже есть актуальные выходные файлы,
    /// и заполняет <paramref name="outputPath"/> (первый файл или папка DWG) и <paramref name="exportFolder"/>.
    /// </summary>
    public static bool TryGetFreshOutput(
        string commandText,
        string revitFilePath,
        string? rootPath,
        out string outputPath,
        out string exportFolder)
    {
        outputPath = string.Empty;
        exportFolder = string.Empty;

        return TryGetSourceWriteUtc(revitFilePath, out var sourceWriteUtc)
            && TryGetFreshOutput(commandText, revitFilePath, sourceWriteUtc, rootPath, out outputPath, out exportFolder);
    }

    /// <summary>
    /// Вариант <see cref="TryGetFreshOutput"/> с заданной границей: выход должен быть новее <paramref name="newerThanUtc"/>.
    /// Обычно это время записи <c>.rvt</c> (без повторного <c>stat</c> на каждую команду), у <c>CLASH</c> — время постановки.
    /// </summary>
    public static bool TryGetFreshOutput(
        string commandText,
        string revitFilePath,
        DateTime newerThanUtc,
        string? rootPath,
        out string outputPath,
        out string exportFolder)
    {
        outputPath = string.Empty;
        exportFolder = string.Empty;

        // В отличие от ExportRequest.FromRevitPath (RevitBIMFusion), TrimUserNameSuffix намеренно не применяется:
        // без запуска Revit имя пользователя неизвестно; ложное «не свежо» безопасно уйдёт в Revit.
        if (!ExportPathResolver.TryResolveExportDirectory(
                commandText, revitFilePath, out var exportDirectory, out var revitFileName))
        {
            return false;
        }

        if (!IsWithinRootCached(rootPath, exportDirectory))
        {
            return false;
        }

        if (string.Equals(commandText, CommandCodes.Dwg, StringComparison.OrdinalIgnoreCase))
        {
            var markerPath = Path.Combine(exportDirectory, DwgCompleteMarkerFileName);
            if (!IsFreshWithManifest(newerThanUtc, markerPath, exportDirectory, DwgSearchPattern, MaxAge))
            {
                return false;
            }

            outputPath = exportDirectory;
            exportFolder = exportDirectory;
            return true;
        }

        if (!OutputExtensions.TryGetValue(commandText, out var extensions))
        {
            return false;
        }

        foreach (var extension in extensions)
        {
            var filePath = Path.Combine(exportDirectory, $"{revitFileName}{extension}");
            if (!IsFreshOutput(newerThanUtc, filePath, MaxAge))
            {
                return false;
            }
        }

        outputPath = Path.Combine(exportDirectory, $"{revitFileName}{extensions[0]}");
        exportFolder = exportDirectory;
        return true;
    }

    private static bool IsFreshWithManifest(
        DateTime sourceWriteUtc,
        string markerPath,
        string directory,
        string searchPattern,
        TimeSpan maxAge)
    {
        if (!IsFreshOutput(sourceWriteUtc, markerPath, maxAge))
        {
            return false;
        }

        FileInfo[] files;
        try
        {
            var dirInfo = new DirectoryInfo(directory);
            if (!dirInfo.Exists || dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false;
            }

            files = dirInfo.GetFiles(searchPattern);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return ManifestMatches(markerPath, files) && AllFresh(sourceWriteUtc, files, maxAge);
    }

    private static bool TryGetSourceWriteUtc(string sourcePath, out DateTime sourceWriteUtc)
    {
        sourceWriteUtc = default;
        try
        {
            var sourceInfo = new FileInfo(sourcePath);
            if (!sourceInfo.Exists)
            {
                return false;
            }

            sourceWriteUtc = sourceInfo.LastWriteTimeUtc;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsFreshOutput(DateTime sourceWriteUtc, string outputPath, TimeSpan maxAge)
    {
        try
        {
            var outputInfo = new FileInfo(outputPath);

            if (!outputInfo.Exists
                || outputInfo.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || outputInfo.Length == 0)
            {
                return false;
            }

            var outputWrite = outputInfo.LastWriteTimeUtc;
            return outputWrite > sourceWriteUtc
                && DateTime.UtcNow - outputWrite < maxAge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // FrozenDictionary вместо ToUpperInvariant-переключателя: без аллокации строки на каждый вызов.
    private static readonly FrozenDictionary<string, string[]> OutputExtensions =
        new Dictionary<string, string[]>
        {
            [CommandCodes.Pdf] = [".pdf"],
            [CommandCodes.Nwc] = [".nwc"],
            [CommandCodes.Ifc] = [".ifc"],
            [CommandCodes.Data] = [".md", DataFopExtension],
            [CommandCodes.Vrpack] = [".fbx"],
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static bool AllFresh(DateTime sourceWriteUtc, FileInfo[] files, TimeSpan maxAge)
    {
        if (files.Length == 0)
        {
            return false;
        }

        try
        {
            var now = DateTime.UtcNow;
            return files.All(file =>
                !file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                && file.Length > 0
                && file.LastWriteTimeUtc > sourceWriteUtc
                && now - file.LastWriteTimeUtc < maxAge);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool ManifestMatches(string markerPath, FileInfo[] files)
    {
        try
        {
            return File.ReadAllLines(markerPath).SequenceEqual(SortedNames(files), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static IEnumerable<string> SortedNames(IEnumerable<FileInfo> files) =>
        files.Select(file => file.Name).OrderBy(name => name, StringComparer.OrdinalIgnoreCase);

    private static bool IsWithinRootCached(string? rootPath, string exportDirectory)
    {
        // Пустой root канонизируется: IsPathWithinRoot на нём вернёт false и результат закешируется.
        var normalizedRoot = rootPath ?? string.Empty;
        var key = (normalizedRoot, exportDirectory);
        if (RootValidationCache.TryGetValue(key, out var withinRoot))
        {
            return withinRoot;
        }

        // Промах у DWG всегда: каталог экспорта содержит имя модели, т.е. свой у каждого файла
        // (ExportPathResolver). Поэтому лист проверяется сейчас, а каталог выше и его предки — по кешу.
        withinRoot = FileSystemOptions.IsPathWithinRoot(normalizedRoot, exportDirectory,
            parent => IsDirectoryWithinRootCached(normalizedRoot, parent));
        if (RootValidationCache.Count >= MaxRootValidationCacheEntries)
        {
            RootValidationCache.Clear();
        }

        RootValidationCache[key] = withinRoot;
        return withinRoot;
    }

    private static bool IsDirectoryWithinRootCached(string normalizedRoot, string directory)
    {
        var key = (normalizedRoot, directory);
        if (RootValidationCache.TryGetValue(key, out var withinRoot))
        {
            return withinRoot;
        }

        withinRoot = FileSystemOptions.IsPathWithinRoot(normalizedRoot, directory);
        if (RootValidationCache.Count >= MaxRootValidationCacheEntries)
        {
            RootValidationCache.Clear();
        }

        RootValidationCache[key] = withinRoot;
        return withinRoot;
    }
}
