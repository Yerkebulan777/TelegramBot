using System.Text.RegularExpressions;

namespace TelegramBot.Server.Helpers;

/// <summary>Экранирование текста для Telegram MarkdownV2.</summary>
public static partial class MarkdownHelper
{
    [GeneratedRegex(@"[\\_*\[\]()~`>#+\-=|{}.!]")]
    private static partial Regex MarkdownV2Regex();

    public static string Escape(string text) => MarkdownV2Regex().Replace(text, "\\$&");
}
