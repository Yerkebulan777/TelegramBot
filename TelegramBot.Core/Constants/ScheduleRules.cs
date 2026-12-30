namespace TelegramBot.Core.Constants;

/// <summary>
/// Правила расписаний — общие для Server (срабатывание) и Worker (публикация бездействия).
/// Расписание срабатывает, только если за компьютером никто не работает (ADR-018).
/// </summary>
public static class ScheduleRules
{
    /// <summary>
    /// Сколько никто не трогал клавиатуру и мышь, чтобы наступившее расписание сработало. Значение по умолчанию;
    /// администратор меняет его кнопкой в /schedule (RuntimeSettings, <c>schedule_idle_minutes</c>).
    /// </summary>
    public static readonly TimeSpan DefaultIdleThreshold = TimeSpan.FromMinutes(10);

    /// <summary>Варианты кнопки «Без действий» в /schedule, в минутах.</summary>
    public static readonly int[] IdleChoicesMinutes = [1, 5, 10, 15, 30, 60];

    /// <summary>Фиксированные интервалы разового расписания («через …») в /schedule, в минутах.</summary>
    public static readonly int[] IntervalChoicesMinutes = [5, 10, 15, 30, 60, 120, 180, 300];

    /// <summary>
    /// В назначенное время за компьютером работают — задание переносится на этот интервал,
    /// максимум <see cref="MaxPostpones"/> раз; срабатывает при первой проверке с подтверждённым бездействием.
    /// </summary>
    public static readonly TimeSpan PostponeInterval = TimeSpan.FromMinutes(10);

    /// <summary>Сколько раз задание переносится, пока за компьютером работают; исчерпаны — расписание пропускается.</summary>
    public const int MaxPostpones = 5;

    /// <summary>На сколько может опоздать срабатывание, если машина или бот не работали в срок: старше пропускается.</summary>
    public static readonly TimeSpan MissedGrace = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Worker публикует бездействие каждые несколько секунд. Запись старше — Worker не работает, и бездействие
    /// считается неподтверждённым: выключить машину, не зная, работает ли за ней человек, нельзя.
    /// </summary>
    public static readonly TimeSpan HeartbeatMaxAge = TimeSpan.FromMinutes(1);
}
