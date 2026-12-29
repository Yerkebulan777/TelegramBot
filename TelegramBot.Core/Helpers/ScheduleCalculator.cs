namespace TelegramBot.Core.Helpers;

/// <summary>Время следующего срабатывания расписания.</summary>
public static class ScheduleCalculator
{
    /// <summary>
    /// Ближайшее срабатывание по дням недели строго после <paramref name="nowUtc"/>, в локальном времени
    /// <paramref name="zone"/>. Каждый раз считается от календаря, а не «+7 дней»: так переживается перевод часов.
    /// </summary>
    public static DateTime GetNextWeeklyUtc(int daysOfWeek, TimeOnly localTime, TimeZoneInfo zone, DateTime nowUtc)
    {
        if ((daysOfWeek & ScheduleInputParser.EveryDay) == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(daysOfWeek), daysOfWeek, "At least one day must be set.");
        }

        var today = TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone).Date;
        for (var offset = 0; offset <= 7; offset++)
        {
            var date = today.AddDays(offset);
            // Понедельник — младший бит.
            if ((daysOfWeek & (1 << ((int)date.DayOfWeek + 6) % 7)) == 0)
            {
                continue;
            }

            var local = DateTime.SpecifyKind(date.Add(localTime.ToTimeSpan()), DateTimeKind.Unspecified);
            // Весенний переход: такого локального времени не существует, берём на час позже.
            if (zone.IsInvalidTime(local))
            {
                local = local.AddHours(1);
            }

            var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
            if (utc > nowUtc)
            {
                return utc;
            }
        }

        throw new InvalidOperationException("No next occurrence found within a week.");
    }
}
