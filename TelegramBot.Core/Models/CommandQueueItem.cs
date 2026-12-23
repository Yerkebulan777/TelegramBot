namespace TelegramBot.Core.Models;

/// <summary>
/// Пара (команда, файл) с приоритетом для постановки в очередь.
/// Для <c>CLASH</c> <paramref name="FilePath"/> — папка проекта, <paramref name="ModelPaths"/> — пути RVT по одному в строке.
/// </summary>
public sealed record CommandQueueItem(string CommandText, string FilePath, int Priority, string? ModelPaths = null);
