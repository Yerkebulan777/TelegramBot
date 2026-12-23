using System.Collections.Frozen;
using TelegramBot.Core.Constants;

namespace TelegramBot.Core.Helpers;

/// <summary>
/// Вычисляет папку экспорта для Revit-команд из пути RVT по правилам DrawingExportModule
/// (<c>DirectoryLocator</c> + <c>ExportRequest</c>):
/// <c>{Base}/{ExportFolder}/{relative?}/</c>, а для <c>DWG</c> дополнительно <c>/{RevitFileName}/</c>.
/// </summary>
public static class ExportPathResolver
{
    private const string RvtContainerSuffix = "_RVT";

    private static readonly string[] SectionSearchKeys =
    [
        "_AR", "_AS", "_APT",
        "_KJ", "_KR", "_KG",
        "_EOM", "_EM", "_PS", "_SS",
        "_OV", "_VK", "_OVIK",
        "_BIM"
    ];

    private static readonly FrozenDictionary<string, string> ExportFolderNames =
        new Dictionary<string, string>
        {
            [CommandCodes.Pdf] = "03_PDF",
            [CommandCodes.Dwg] = DwgExportPathResolver.DwgExportFolderName,
            [CommandCodes.Nwc] = "05_NWC",
            [CommandCodes.Ifc] = "07_IFC",
            [CommandCodes.Data] = "08_DATA",
            [CommandCodes.Vrpack] = "10_VRPACK",
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetExportFolderName(string? commandText, out string folderName)
    {
        if (commandText is not null && ExportFolderNames.TryGetValue(commandText, out var value))
        {
            folderName = value;
            return true;
        }

        folderName = string.Empty;
        return false;
    }

    /// <summary>
    /// Вычисляет путь папки экспорта и имя Revit-модели без создания каталогов.
    /// Возвращает <c>false</c>, если команда не является поддерживаемым экспортом или путь некорректен.
    /// </summary>
    public static bool TryResolveExportDirectory(
        string commandText,
        string revitFilePath,
        out string exportDirectory,
        out string revitFileName)
    {
        exportDirectory = string.Empty;
        revitFileName = string.Empty;

        if (string.IsNullOrWhiteSpace(revitFilePath) || !TryGetExportFolderName(commandText, out var folderName))
        {
            return false;
        }

        try
        {
            var fileName = Path.GetFileNameWithoutExtension(revitFilePath);
            var directoryPath = Path.GetDirectoryName(revitFilePath);
            if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(directoryPath))
            {
                return false;
            }

            exportDirectory = BuildExportDirectory(commandText, folderName, directoryPath, fileName);
            revitFileName = fileName;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Канонический путь папки экспорта. Существование папки не проверяется.</summary>
    public static string ResolveExportDirectory(string commandText, string revitFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revitFilePath);

        if (!TryGetExportFolderName(commandText, out var folderName))
        {
            throw new ArgumentException($"Unsupported export command: {commandText}", nameof(commandText));
        }

        var revitFileName = Path.GetFileNameWithoutExtension(revitFilePath);
        if (string.IsNullOrWhiteSpace(revitFileName))
        {
            throw new ArgumentException("Revit file path has no file name.", nameof(revitFilePath));
        }

        var directoryPath = Path.GetDirectoryName(revitFilePath);
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentException("Revit file path has no directory.", nameof(revitFilePath));
        }

        return BuildExportDirectory(commandText, folderName, directoryPath, revitFileName);
    }

    private static string BuildExportDirectory(
        string commandText,
        string folderName,
        string directoryPath,
        string revitFileName)
    {
        var baseDirectory = FindBaseDirectory(directoryPath, out var subfolder);
        var exportPath = subfolder is null
            ? Path.Combine(baseDirectory, folderName)
            : Path.Combine(baseDirectory, folderName, subfolder);

        return string.Equals(commandText, CommandCodes.Dwg, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(exportPath, revitFileName)
            : exportPath;
    }

    /// <summary>
    /// Подъём вверх до папки раздела; <c>subfolder</c> — первая подпапка внутри контейнера <c>*_RVT</c>.
    /// </summary>
    private static string FindBaseDirectory(string directoryPath, out string? subfolder)
    {
        subfolder = null;

        var fileDirectory = new DirectoryInfo(directoryPath);
        DirectoryInfo? folderBelowSection = null;
        DirectoryInfo? folderBelowRvt = null;

        for (DirectoryInfo? directory = fileDirectory; directory is not null; directory = directory.Parent)
        {
            if (IsSectionDirectory(directory.Name))
            {
                if (folderBelowSection?.Name.EndsWith(RvtContainerSuffix, StringComparison.OrdinalIgnoreCase) == true)
                {
                    subfolder = folderBelowRvt?.Name;
                }

                return directory.FullName;
            }

            folderBelowRvt = folderBelowSection;
            folderBelowSection = directory;
        }

        return fileDirectory.FullName;
    }

    private static bool IsSectionDirectory(string directoryName) =>
        SectionSearchKeys.Any(key => directoryName.EndsWith(key, StringComparison.OrdinalIgnoreCase));
}
