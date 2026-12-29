using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;

namespace TelegramBot.Core.Helpers;

/// <summary>Решение по наступившему расписанию: бездействие за компьютером — условие срабатывания.</summary>
public static class ScheduleIdleGate
{
    /// <summary>
    /// Срок наступил (<c>NextDueAt</c> не позже сейчас). <paramref name="idle"/> — последняя публикация Worker,
    /// <c>null</c>, если её не было; <paramref name="late"/> — срок пропущен больше чем на grace, т.е. бот в срок
    /// не работал; <paramref name="postpones"/> — сколько раз задание уже переносилось из-за работающих за компьютером.
    /// </summary>
    public static (ScheduleOutcome Outcome, ScheduleMissReason? Reason) Evaluate(
        WorkerIdleState? idle, TimeSpan idleThreshold, bool late, int postpones)
    {
        if (idle is not null && idle.IsIdle(idleThreshold))
        {
            return late ? (ScheduleOutcome.Missed, ScheduleMissReason.Late) : (ScheduleOutcome.Fire, null);
        }

        if (late)
        {
            return (ScheduleOutcome.Missed, ScheduleMissReason.Late);
        }

        // Бездействие не подтверждено: Worker молчит или не смог определить ввод — выключать машину нельзя.
        var reason = idle is not { IsFresh: true } ? ScheduleMissReason.NoWorker
            : idle.IdlePeriod is null ? ScheduleMissReason.NoInputData : ScheduleMissReason.Busy;

        return postpones < ScheduleRules.MaxPostpones ? (ScheduleOutcome.Postpone, null) : (ScheduleOutcome.Missed, reason);
    }
}
