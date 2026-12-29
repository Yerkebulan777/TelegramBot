namespace TelegramBot.Core.Constants;

/// <summary>Общие для Server и Worker правила действия над питанием.</summary>
public static class PowerActionRules
{
    /// <summary>
    /// Сколько секунд Windows ждёт до перезагрузки или выключения (<c>shutdown /t</c>): это окно для отмены.
    /// </summary>
    public const int CountdownSeconds = 60;

    /// <summary>
    /// Сколько действие ждёт Worker. Старше не выполняется: перезагрузка, случившаяся через час после запроса,
    /// опаснее пропущенной. Тот же порог не даёт продублировать запрос.
    /// </summary>
    public static readonly TimeSpan Expiry = TimeSpan.FromMinutes(5);
}
