namespace TelegramBot.Core.Models;

/// <summary>Итог проверки наступившего расписания (<c>ScheduleIdleGate</c>).</summary>
public enum ScheduleOutcome
{
    /// <summary>Действие поставлено.</summary>
    Fire,

    /// <summary>За компьютером работают: задание перенесено на следующий интервал.</summary>
    Postpone,

    /// <summary>Срок пропущен; строка сдвинута или удалена.</summary>
    Missed
}

/// <summary>Почему расписание пропущено.</summary>
public enum ScheduleMissReason
{
    /// <summary>Машина или бот не работали в назначенное время.</summary>
    Late,

    /// <summary>Переносы исчерпаны, а за компьютером так и работали — бездействия не было.</summary>
    Busy,

    /// <summary>Переносы исчерпаны, а Worker не работал — некому было подтвердить ввод.</summary>
    NoWorker,

    /// <summary>Переносы исчерпаны, а Worker не смог определить ввод (не интерактивная сессия).</summary>
    NoInputData
}
