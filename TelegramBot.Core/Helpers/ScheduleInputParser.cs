using System.Globalization;
using System.Text.RegularExpressions;

namespace TelegramBot.Core.Helpers;

/// <summary>
/// Разбирает текст администратора на шаге ввода /schedule. Сообщения об ошибке готовы для Telegram.
/// </summary>
public static partial class ScheduleInputParser
{
    /// <summary>Все семь дней. Биты идут с понедельника: пн = 1, …, вс = 64.</summary>
    public const int EveryDay = 0x7F;

    private static readonly string[][] DayAliases =
    [
        ["пн", "пон", "понед", "понедельник", "mo", "mon", "monday"],
        ["вт", "вто", "вторник", "tu", "tue", "tues", "tuesday"],
        ["ср", "сре", "среда", "среду", "we", "wed", "wednesday"],
        ["чт", "чет", "четверг", "th", "thu", "thur", "thurs", "thursday"],
        ["пт", "пят", "пятница", "пятницу", "fr", "fri", "friday"],
        ["сб", "суб", "суббота", "субботу", "sa", "sat", "saturday"],
        ["вс", "воск", "воскресенье", "su", "sun", "sunday"]
    ];

    private static readonly string[] EveryDayWords = ["каждый", "ежедневно", "ежедн", "daily", "everyday", "все", "all"];

    // «день» имеет смысл только после «каждый»; отдельно дней не задаёт.
    private static readonly string[] IgnoredWords = ["день", "дня", "дни"];

    /// <summary>
    /// «пн вт ср чт пт 22:00», «пн-пт 22:00», «каждый день 23:00». Число без минут — часы.
    /// </summary>
    public static bool TryParseWeekly(string? text, out int daysOfWeek, out TimeOnly localTime, out string error)
    {
        daysOfWeek = 0;
        localTime = default;
        error = string.Empty;

        var tokens = Tokenize(text);
        if (tokens.Length == 0)
        {
            error = "Введите дни недели и время, например: пн вт ср чт пт 22:00.";
            return false;
        }

        var days = 0;
        var everyDay = false;
        var hasTime = false;
        foreach (var token in tokens)
        {
            if (TryParseTime(token, out var time))
            {
                if (hasTime)
                {
                    error = "Укажите время один раз.";
                    return false;
                }

                hasTime = true;
                localTime = time;
                continue;
            }

            // Похоже на время, но часы или минуты вне диапазона: «25:00» не должно попадать в разбор дней.
            if (TimeToken().IsMatch(token))
            {
                error = $"Время «{token}» должно быть от 00:00 до 23:59.";
                return false;
            }

            if (EveryDayWords.Contains(token))
            {
                everyDay = true;
                continue;
            }

            if (IgnoredWords.Contains(token))
            {
                continue;
            }

            if (TryParseDayOrRange(token, out var mask))
            {
                days |= mask;
                continue;
            }

            error = $"Не понял «{token}». Дни — пн, вт, ср, чт, пт, сб, вс или диапазон пн-пт.";
            return false;
        }

        if (!hasTime)
        {
            error = "Не хватает времени, например: пн-пт 22:00.";
            return false;
        }

        if (everyDay)
        {
            days = EveryDay;
        }

        if (days == 0)
        {
            error = "Не хватает дней недели, например: пн-пт или каждый день.";
            return false;
        }

        daysOfWeek = days;
        return true;
    }

    private static string[] Tokenize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        return text.ToLowerInvariant()
            .Replace('–', '-').Replace('—', '-')
            .Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static token => token.Trim('.', '!', '?', ':'))
            .Where(static token => token.Length > 0)
            .ToArray();
    }

    private static bool TryParseTime(string token, out TimeOnly time)
    {
        time = default;
        var match = TimeToken().Match(token);
        if (!match.Success)
        {
            return false;
        }

        var hour = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minute = match.Groups["m"].Success ? int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        if (hour > 23 || minute > 59)
        {
            return false;
        }

        time = new TimeOnly(hour, minute);
        return true;
    }

    private static bool TryParseDayOrRange(string token, out int mask)
    {
        mask = 0;
        var parts = token.Split('-');
        if (parts.Length == 1)
        {
            if (!TryParseDay(parts[0], out var index))
            {
                return false;
            }

            mask = 1 << index;
            return true;
        }

        if (parts.Length != 2 || !TryParseDay(parts[0], out var first) || !TryParseDay(parts[1], out var last))
        {
            return false;
        }

        // Диапазон замкнут на неделю: сб-пт — это сб, вс, пн, вт, ср, чт, пт.
        for (var step = 0; step < 7; step++)
        {
            var day = (first + step) % 7;
            mask |= 1 << day;
            if (day == last)
            {
                break;
            }
        }

        return true;
    }

    private static bool TryParseDay(string token, out int index)
    {
        for (index = 0; index < DayAliases.Length; index++)
        {
            if (Array.Exists(DayAliases[index], alias => alias == token))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^(?<h>\d{1,2})(?::(?<m>\d{2}))?$")]
    private static partial Regex TimeToken();
}
