namespace TelegramBot.Core.Models;

/// <summary>
/// Последняя публикация Worker о вводе в его сессии — строка <c>WorkerIdleState</c>. Время считается часами БД:
/// Worker и Server могут стоять на разных машинах. <see cref="IsFresh"/> = <c>false</c> — Worker не работает,
/// <see cref="IdlePeriod"/> = <c>null</c> — он не смог определить ввод (не интерактивная сессия); в обоих случаях
/// бездействие не подтверждено.
/// </summary>
public sealed record WorkerIdleState(bool IsFresh, TimeSpan? IdlePeriod)
{
    /// <summary>Бездействие подтверждено живым Worker и не меньше порога.</summary>
    public bool IsIdle(TimeSpan threshold) => IsFresh && IdlePeriod is { } idle && idle >= threshold;
}
