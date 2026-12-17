using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Helpers;

namespace TelegramBot.Worker.Services;

/// <summary>
/// Адаптация проверки актуальности экспорта из RevitBIMFusion (<c>OutputFreshness</c> и <c>ExportRequest.IsFreshOutputAvailable</c>).
/// Проверяет наличие непустых экспортированных файлов новее исходного <c>.rvt</c> и моложе <see cref="MaxAge"/>.
/// </summary>
public static class ExportOutputFreshness
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);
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

        // В отличие от ExportRequest.FromRevitPath (RevitBIMFusion), TrimUserNameSuffix намеренно не применяется:
        // Worker не знает Application.Username до запуска Revit; ложное «не свежо» безопасно уйдёт в Revit.
        if (!ExportPathResolver.TryResolveExportDirectory(
                commandText, revitFilePath, out var exportDirectory, out var revitFileName))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(rootPath)
            || !FileSystemOptions.IsPathWithinRoot(rootPath, exportDirectory))
        {
            return false;
        }

        if (!TryGetSourceWriteUtc(revitFilePath, out var sourceWriteUtc))
        {
            return false;
        }

        if (string.Equals(commandText, CommandCodes.Dwg, StringComparison.OrdinalIgnoreCase))
        {
            var markerPath = Path.Combine(exportDirectory, DwgCompleteMarkerFileName);
            if (!IsFreshWithManifest(sourceWriteUtc, markerPath, exportDirectory, DwgSearchPattern, MaxAge))
            {
                return false;
            }

            outputPath = exportDirectory;
            exportFolder = exportDirectory;
            return true;
        }

        var extensions = GetOutputExtensions(commandText);
        if (extensions.Length == 0)
        {
            return false;
        }

        foreach (var extension in extensions)
        {
            var filePath = Path.Combine(exportDirectory, $"{revitFileName}{extension}");
            if (!IsFreshOutput(sourceWriteUtc, filePath, MaxAge))
            {
                return false;
            }
        }

        outputPath = Path.Combine(exportDirectory, $"{revitFileName}{extensions[0]}");
        exportFolder = exportDirectory;
        return true;
    }

    /// <summary>Проверяет, что выходной файл существует, не пуст, не reparse point, новее источника и моложе <paramref name="maxAge"/>.</summary>
    public static bool IsFresh(string sourcePath, string outputPath, TimeSpan maxAge) =>
        TryGetSourceWriteUtc(sourcePath, out var sourceWriteUtc)
        && IsFreshOutput(sourceWriteUtc, outputPath, maxAge);

    /// <summary>Набор свежий, если маркер и все файлы новее источника и список файлов совпадает с записанным в маркере.</summary>
    public static bool IsFreshWithManifest(
        string sourcePath,
        string markerPath,
        string directory,
        string searchPattern,
        TimeSpan maxAge) =>
        TryGetSourceWriteUtc(sourcePath, out var sourceWriteUtc)
        && IsFreshWithManifest(sourceWriteUtc, markerPath, directory, searchPattern, maxAge);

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

    private static string[] GetOutputExtensions(string commandText) => commandText.ToUpperInvariant() switch
    {
        CommandCodes.Pdf => [".pdf"],
        CommandCodes.Nwc => [".nwc"],
        CommandCodes.Ifc => [".ifc"],
        CommandCodes.Data => [".md", DataFopExtension],
        CommandCodes.Vrpack => [".fbx"],
        _ => [],
    };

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
}
