namespace TelegramBot.Core.Models;

/// <summary>
/// Черновик расписания между шагами /schedule. «По дням недели» ждёт ввод текста (<see cref="LocalDueTime"/>);
/// у разового <see cref="Interval"/> ставится сразу выбором кнопки, ввод текстом не ждётся.
/// </summary>
public sealed record ScheduleDraft(
    string ActionKind,
    string Kind,
    int DaysOfWeek = 0,
    TimeOnly? LocalDueTime = null,
    TimeSpan? Interval = null)
{
    public bool IsAwaitingInput => LocalDueTime is null && Interval is null;
}
