namespace TelegramBot.Data.Models;

/// <summary>Модель пользователя с последним успешным экспортом DATA.</summary>
public sealed record ModelDataExport(string FilePath, string ExportFolder, DateTimeOffset LastExportAt);
