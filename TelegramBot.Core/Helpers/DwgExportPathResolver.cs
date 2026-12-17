using TelegramBot.Core.Constants;

namespace TelegramBot.Core.Helpers;

/// <summary>
/// Вычисляет папку экспорта DWG из пути RVT по тем же правилам, что DrawingExportModule
/// (<c>DirectoryLocator</c> + <c>ExportRequest</c> для ExportType.Dwg):
/// <c>{Base}/02_DWG/{relative?}/{RevitFileName}/</c>.
/// </summary>
public static class DwgExportPathResolver
{
    public const string DwgExportFolderName = "02_DWG";

    /// <summary>Канонический путь папки DWG-экспорта. Существование папки не проверяется.</summary>
    public static string ResolveExportDirectory(string revitFilePath) =>
        ExportPathResolver.ResolveExportDirectory(CommandCodes.Dwg, revitFilePath);

    /// <summary>Есть ли в папке хотя бы один <c>*.dwg</c> (рекурсивно).</summary>
    public static bool ContainsDwgFiles(string directoryPath) =>
        Directory.EnumerateFiles(directoryPath, "*.dwg", SearchOption.AllDirectories).Any();
}
