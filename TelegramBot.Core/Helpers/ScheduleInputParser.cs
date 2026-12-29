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

    private const string IntervalExample = "Примеры: 30м, 2ч, 1д 12ч.";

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

    /// <summary>«30м», «2ч», «1д 12ч», «через 2 часа и 30 минут» — от 1 минуты до 30 дней.</summary>
    public static bool TryParseInterval(string? text, out TimeSpan interval, out string error)
    {
        interval = default;
        error = string.Empty;

        var normalized = (text ?? string.Empty).Trim().ToLowerInvariant();
        const string prefix = "через ";
        if (normalized.StartsWith(prefix, StringComparison.Ordinal))
        {
            normalized = normalized[prefix.Length..];
        }

        if (normalized.Length == 0)
        {
            error = $"Введите интервал. {IntervalExample}";
            return false;
        }

        var total = TimeSpan.Zero;
        var matches = IntervalToken().Matches(normalized);
        foreach (Match match in matches)
        {
            var value = long.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture);
            if (value > 1_000_000)
            {
                error = "Интервал — от 1 минуты до 30 дней.";
                return false;
            }

            total += match.Groups["u"].Value[0] switch
            {
                'м' or 'm' => TimeSpan.FromMinutes(value),
                'ч' or 'h' => TimeSpan.FromHours(value),
                _ => TimeSpan.FromDays(value)
            };
        }

        // Весь текст должен состоять из «число + единица» и союза «и»: иначе «два часа» прочиталось бы как дни.
        var rest = IntervalToken()
            .Replace(normalized.Replace(" и ", " ", StringComparison.Ordinal), string.Empty)
            .Trim();
        if (matches.Count == 0 || rest.Length > 0)
        {
            error = $"Не понял «{Shorten(text)}». {IntervalExample}";
            return false;
        }

        if (total < TimeSpan.FromMinutes(1) || total > TimeSpan.FromDays(30))
        {
            error = "Интервал — от 1 минуты до 30 дней.";
            return false;
        }

        interval = total;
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

    private static string Shorten(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : TextTruncator.Truncate(text.Trim(), 40, "…");

    [GeneratedRegex(@"^(?<h>\d{1,2})(?::(?<m>\d{2}))?$")]
    private static partial Regex TimeToken();

    [GeneratedRegex(@"(?<n>\d+)\s*(?<u>мин[а-я]*|час[а-я]*|hour[s]?|д(?:ень|н[а-я]*)?|day[s]?|м|ч|h|d)")]
    private static partial Regex IntervalToken();
}
