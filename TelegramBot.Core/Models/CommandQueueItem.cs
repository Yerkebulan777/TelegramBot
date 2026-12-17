namespace TelegramBot.Core.Models;

/// <summary>Пара (команда, файл) с приоритетом для постановки в очередь.</summary>
public sealed record CommandQueueItem(string CommandText, string FilePath, int Priority);
