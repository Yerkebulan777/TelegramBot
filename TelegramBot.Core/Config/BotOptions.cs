namespace TelegramBot.Core.Config;

public sealed class BotOptions
{
    public const string SectionName = "TelegramBot";
    public string Token { get; set; } = string.Empty;

    /// <summary>Telegram ID администратора; записывает Setup. 0 — не задан.</summary>
    public long AdminUserId { get; set; }

    /// <summary>Telegram ID, которым доступен бот. Пустой список — доступен всем.</summary>
    public long[] AllowedUserIds { get; set; } = [];
}
