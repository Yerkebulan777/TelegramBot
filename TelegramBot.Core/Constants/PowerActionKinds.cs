namespace TelegramBot.Core.Constants;

/// <summary>Виды действия над питанием машины Worker (<c>PowerActions.Kind</c>).</summary>
public static class PowerActionKinds
{
    /// <summary>Перезагрузка.</summary>
    public const string Reboot = "Reboot";

    /// <summary>Выключение.</summary>
    public const string Shutdown = "Shutdown";

    /// <summary>Отмена начатой перезагрузки или выключения, пока идёт countdown.</summary>
    public const string Abort = "Abort";

    /// <summary>Перезагрузка или выключение — всё, что делает <c>shutdown.exe</c> с таймаутом.</summary>
    public static bool IsPowerAction(string kind) => kind is Reboot or Shutdown;
}
