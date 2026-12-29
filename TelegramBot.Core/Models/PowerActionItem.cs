namespace TelegramBot.Core.Models;

/// <summary>Строка <c>PowerActions</c>: запрос к Worker на перезагрузку, выключение или отмену.</summary>
public sealed class PowerActionItem
{
    public long ActionId { get; set; }
    public required string Kind { get; set; }
    public required string Status { get; set; }

    /// <summary>Расписание, из которого создано действие; null — разовый запрос.</summary>
    public long? ScheduleId { get; set; }

    /// <summary>Кому показать итог: администратор в момент запроса или срабатывания.</summary>
    public long UserId { get; set; }

    /// <summary>Итог или причина отказа текстом.</summary>
    public string? Message { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? FinishedAt { get; set; }
}
