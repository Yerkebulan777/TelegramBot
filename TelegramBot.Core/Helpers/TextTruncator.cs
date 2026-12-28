namespace TelegramBot.Core.Helpers;

/// <summary>Общая обрезка длинных строк для сообщений, кнопок и колонок БД.</summary>
public static class TextTruncator
{
    /// <summary>
    /// Обрезает <paramref name="text"/> так, чтобы результат вместе с <paramref name="suffix"/>
    /// не превышал <paramref name="maxLength"/> (не меньше длины суффикса). Суррогатную пару не разрывает.
    /// </summary>
    public static string Truncate(string text, int maxLength, string suffix = "…")
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var cut = maxLength - suffix.Length;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return string.Concat(text.AsSpan(0, cut), suffix);
    }
}
