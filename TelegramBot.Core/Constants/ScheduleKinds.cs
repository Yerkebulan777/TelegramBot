namespace TelegramBot.Core.Constants;

/// <summary>Виды расписания (<c>Schedules.Kind</c>).</summary>
public static class ScheduleKinds
{
    /// <summary>По дням недели в локальное время Server (<c>DaysOfWeek</c>, <c>LocalDueTime</c>).</summary>
    public const string Weekly = "Weekly";

    /// <summary>Один раз через интервал; после срабатывания строка удаляется.</summary>
    public const string Once = "Once";
}
