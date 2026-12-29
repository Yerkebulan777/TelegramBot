using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;

namespace TelegramBot.Core.Helpers;

/// <summary>Русские названия для расписаний и действий над питанием. Без символов Markdown: тексты уходят с клавиатурой.</summary>
public static class ScheduleFormatter
{
    private static readonly string[] DayNames = ["пн", "вт", "ср", "чт", "пт", "сб", "вс"];

    /// <summary>«пн-пт», «пн, ср, пт» или «каждый день».</summary>
    public static string DescribeDays(int daysOfWeek)
    {
        if (daysOfWeek == ScheduleInputParser.EveryDay)
        {
            return "каждый день";
        }

        var parts = new List<string>();
        for (var day = 0; day < 7; day++)
        {
            if ((daysOfWeek & (1 << day)) == 0)
            {
                continue;
            }

            var end = day;
            while (end + 1 < 7 && (daysOfWeek & (1 << (end + 1))) != 0)
            {
                end++;
            }

            parts.Add(end == day ? DayNames[day] : $"{DayNames[day]}-{DayNames[end]}");
            day = end;
        }

        return string.Join(", ", parts);
    }

    public static string DescribeAction(string actionKind) =>
        actionKind == PowerActionKinds.Reboot ? "перезагрузка" : "выключение";

    public static string ActionCommand(string actionKind) =>
        actionKind == PowerActionKinds.Reboot ? "Перезагрузить" : "Выключить";

    public static string ActionIcon(string actionKind) =>
        actionKind == PowerActionKinds.Reboot ? "🔄" : "⏻";

    /// <summary>Условие срабатывания для списка: «пн-пт в 22:00» или «через 1 ч 20 мин».</summary>
    public static string DescribeCondition(ScheduleItem schedule, DateTime nowUtc)
    {
        if (schedule.Kind == ScheduleKinds.Weekly && schedule.LocalDueTime is { } time)
        {
            return $"{DescribeDays(schedule.DaysOfWeek)} в {time.Hour:00}:{time.Minute:00}";
        }

        var left = schedule.NextDueAt - nowUtc;
        return left > TimeSpan.Zero ? $"через {FormatDuration(left)}" : "вот-вот";
    }

    /// <summary>Что Worker видит сейчас и сколько бездействия нужно расписанию — строка для списка /schedule.</summary>
    public static string DescribeIdle(WorkerIdleState? state, TimeSpan threshold)
    {
        if (state is not { IsFresh: true })
        {
            return "⏸ Worker не запущен — бездействие неизвестно.";
        }

        return state.IdlePeriod is { } idle
            ? $"⏸ Без действий: {FormatDuration(idle)} (для расписания нужно {FormatDuration(threshold)})"
            : "⏸ Worker не может определить ввод — расписание не сработает.";
    }

    /// <summary>«перенос 2 из 5» — строка для списка, когда в срок за компьютером работали.</summary>
    public static string DescribePostpones(int postpones) =>
        $"перенос {postpones} из {ScheduleRules.MaxPostpones}";

    /// <summary>«сегодня в 22:00», «завтра в 09:05», «пт 30.12 в 22:00» — по локальному времени Server.</summary>
    public static string DescribeMoment(DateTime utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, zone);
        var time = $"{local.Hour:00}:{local.Minute:00}";
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone).Date;
        if (local.Date == today)
        {
            return $"сегодня в {time}";
        }

        if (local.Date == today.AddDays(1))
        {
            return $"завтра в {time}";
        }

        return $"{DayNames[((int)local.DayOfWeek + 6) % 7]} {local.Day:00}.{local.Month:00} в {time}";
    }

    /// <summary>«2 ч 5 мин», «30 мин», «1 д 12 ч»; меньше минуты — текстом.</summary>
    public static string FormatDuration(TimeSpan value)
    {
        var totalMinutes = (long)Math.Round(value.TotalMinutes);
        if (totalMinutes < 1)
        {
            return "меньше минуты";
        }

        var parts = new List<string>(3);
        var days = totalMinutes / 1440;
        var hours = totalMinutes % 1440 / 60;
        var minutes = totalMinutes % 60;
        if (days > 0)
        {
            parts.Add($"{days} д");
        }

        if (hours > 0)
        {
            parts.Add($"{hours} ч");
        }

        if (minutes > 0)
        {
            parts.Add($"{minutes} мин");
        }

        return string.Join(" ", parts);
    }
}
