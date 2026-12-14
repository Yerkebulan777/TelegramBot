namespace TelegramBot.Core.Config;

public sealed class BotOptions
{
    public const string SectionName = "TelegramBot";
    public string Token { get; set; } = string.Empty;

    /// <summary>
    /// Telegram ID, которым доступен бот. Пустой список — только администратор корня;
    /// пока он не назначен — первый написавший в личку.
    /// </summary>
    public long[] AllowedUserIds { get; set; } = [];
}
