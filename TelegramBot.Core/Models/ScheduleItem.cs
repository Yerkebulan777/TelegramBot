namespace TelegramBot.Core.Models;

/// <summary>Строка <c>Schedules</c>: когда и какое действие выполнить.</summary>
public sealed class ScheduleItem
{
    public long ScheduleId { get; set; }
    public required string Kind { get; set; }
    public required string ActionKind { get; set; }

    /// <summary>Битовая маска дней для <c>Weekly</c>: пн = 1 … вс = 64; для <c>Once</c> — 0.</summary>
    public int DaysOfWeek { get; set; }

    /// <summary>Локальное время машины Server для <c>Weekly</c>.</summary>
    public TimeOnly? LocalDueTime { get; set; }

    /// <summary>Следующее срабатывание (UTC).</summary>
    public DateTime NextDueAt { get; set; }

    public DateTime? LastFiredAt { get; set; }

    /// <summary>Сколько раз задание уже переносилось: в назначенное время за компьютером работали. Обнуляется при срабатывании.</summary>
    public int PostponeCount { get; set; }

    public long CreatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }
}
