namespace TelegramBot.Core.Models;

/// <summary>
/// Черновик расписания между шагами /schedule. <see cref="LocalDueTime"/> и <see cref="Interval"/> заполняются
/// после ввода текста; до этого черновик ждёт ввод.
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
