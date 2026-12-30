namespace TelegramBot.Core.Constants;

/// <summary>
/// Константы префиксов для callback-кнопок.
/// </summary>
public static class CallbackPrefixes
{
    /// <summary>Навигация по файлам.</summary>
    public const string File = "FILE:";

    /// <summary>Выбор файла PDF.</summary>
    public const string Pdf = "PDF:";

    /// <summary>Выбор файла DWG.</summary>
    public const string Dwg = "DWG:";

    /// <summary>Выбор файла NWC.</summary>
    public const string Nwc = "NWC:";

    /// <summary>Экспорт данных модели.</summary>
    public const string Data = "DATA:";

    /// <summary>Выбор файла IFC.</summary>
    public const string Ifc = "IFC:";

    /// <summary>Выгрузка модели в FBX для VR-движков.</summary>
    public const string Vrpack = "VRPACK:";


    /// <summary>Пересохранение RVT с аудитом и отсоединением от центральной модели.</summary>
    public const string Resave = "RESAVE:";

    /// <summary>Сборка общего DWG через AutoCAD (MERGEDWG_BATCH) по папке экспорта выбранного RVT.</summary>
    public const string MergeDwg = "MERGEDWG:";

    /// <summary>Проверка коллизий в Navisworks по выбранным моделям.</summary>
    public const string Clash = "CLASH:";

    /// <summary>Очистка проекта: без аргумента — список проектов, с токеном проекта — предпросмотр.</summary>
    public const string Cleanup = "CLEANUP:";

    /// <summary>Подтверждение удаления при очистке проекта. Аргумент — «токен проекта:отпечаток списка».</summary>
    public const string CleanupConfirm = "CLEANUPGO:";

    /// <summary>Применение выбранных команд.</summary>
    public const string ApplyCommands = "APPLYCOMMANDS:";

    /// <summary>Отмена выбора команд.</summary>
    public const string CancelCommandSelection = "CANCELCOMMANDSSEL:";

    /// <summary>Детали сессии.</summary>
    public const string SessionDetails = "SESSIONDETAILS:";

    /// <summary>Удаление сессии.</summary>
    public const string DeleteSession = "DELETESESSION:";

    /// <summary>Подтверждение удаления сессии.</summary>
    public const string ConfirmDeleteSession = "CONFIRMDELETESESSION:";

    /// <summary>Фильтр статуса в /status.</summary>
    public const string StatusFilter = "STATUSFILTER:";

    /// <summary>Постраничная навигация по командам сессии. Аргумент: "sessionId:filter:page".</summary>
    public const string CommandsPage = "CMDPAGE:";

    /// <summary>Переключение выбора команды на экране сессии. Аргумент: "sessionId:commandId:filter:page".</summary>
    public const string CommandToggle = "CMDTOGGLE:";

    /// <summary>Выбрать все или снять выбор видимых команд на экране сессии. Аргумент: "sessionId:filter:page".</summary>
    public const string CommandSelectAll = "CMDSELALL:";

    /// <summary>Подтверждение удаления выбранных команд. Аргумент: "sessionId:filter:page".</summary>
    public const string DeleteSelectedCommands = "DELSEL:";

    /// <summary>Удаление выбранных команд. Аргумент: "sessionId:filter:page".</summary>
    public const string ConfirmDeleteSelectedCommands = "CONFIRMDELSEL:";

    /// <summary>Повторный запуск выбранных команд на экране сессии. Аргумент: "sessionId:filter".</summary>
    public const string RerunSelected = "RERUNSELECTED:";

    // ── Устаревшие префиксы /status (живые сообщения в Telegram: обновляют экран) ──

    /// <summary>Старые сообщения /status. Страниц больше нет, обработчик заново показывает список.</summary>
    public const string StatusPage = "STATUSPAGE:";

    /// <summary>Устаревшее удаление команды: обновляет экран сессии.</summary>
    public const string DeleteCommand = "DELETECOMMAND:";

    /// <summary>Устаревшее подтверждение удаления команды: обновляет экран сессии.</summary>
    public const string ConfirmDeleteCommand = "CONFIRMDELETECOMMAND:";

    /// <summary>Устаревшее удаление сессии по типу: обновляет экран сессии.</summary>
    public const string DeleteSessionByType = "DELETESESSIONBYTYPE:";

    /// <summary>Устаревшее подтверждение удаления сессии по типу: обновляет экран сессии.</summary>
    public const string ConfirmDeleteSessionByType = "CONFIRMDELETESESSIONBYTYPE:";

    /// <summary>Устаревший повторный запуск команды: обновляет экран сессии.</summary>
    public const string RerunCommand = "RERUNCMD:";

    /// <summary>Устаревший режим выбора для повтора: обновляет экран сессии.</summary>
    public const string RerunSelection = "RERUNSEL:";

    /// <summary>Устаревшее переключение команды для повтора: обновляет экран сессии.</summary>
    public const string RerunToggle = "RERUNTOGGLE:";

    /// <summary>Устаревший повтор всех команд сессии: обновляет экран сессии.</summary>
    public const string RerunAll = "RERUNALL:";

    /// <summary>Выбрать все папки разделов.</summary>
    public const string SelectAll = "SELECTALLSECTIONS:"; // значение не менять: живые сообщения в Telegram

    /// <summary>Отметить или снять группу файлов по началу имени. Аргумент: «цель:токен группы».</summary>
    public const string FileGroup = "FILEGROUP:";

    /// <summary>Навигация внутрь раздела (список файлов) или назад, без сброса выбора.</summary>
    public const string OpenFolder = "OPENFOLDER:";

    /// <summary>Подтверждение выбранных RVT-файлов.</summary>
    public const string ConfirmFileSelection = "CONFIRMFILESEL:";

    /// <summary>Отмена выбора RVT-файлов.</summary>
    public const string CancelFileSelection = "CANCELFILESEL:";

    /// <summary>Изменение общего корневого UNC-пути.</summary>
    public const string RootPath = "ROOTPATH:";

    /// <summary>Подтверждение заявки, подготовленной локальной утилитой.</summary>
    public const string ApplyPendingRootPath = "APPLYROOTPATH:";

    /// <summary>Отмена заявки, подготовленной локальной утилитой.</summary>
    public const string CancelPendingRootPath = "CANCELROOTPATH:";

    /// <summary>Питание компьютера: меню. Аргумент — вид действия у убранных кнопок; старые сообщения ведут в меню.</summary>
    public const string Power = "POWER:";

    /// <summary>Старые сообщения: подтверждение разового действия убрано, нажатие заново показывает меню.</summary>
    public const string PowerConfirm = "POWERGO:";

    /// <summary>Отмена перезагрузки или выключения, пока идёт countdown.</summary>
    public const string PowerAbort = "POWERABORT:";

    /// <summary>Расписание: без аргумента — список.</summary>
    public const string Schedule = "SCHEDULE:";

    /// <summary>Новое расписание: выбор действия.</summary>
    public const string ScheduleAdd = "SCHEDADD:";

    /// <summary>Аргумент «действие» — выбор вида расписания; «действие:вид» — начать ввод параметров.</summary>
    public const string ScheduleKind = "SCHEDKIND:";

    /// <summary>Удаление расписания. Аргумент — идентификатор.</summary>
    public const string ScheduleDelete = "SCHEDDEL:";

    /// <summary>Создание расписания из черновика сессии после предпросмотра.</summary>
    public const string ScheduleCreate = "SCHEDCREATE:";

    /// <summary>Порог бездействия для расписаний: следующий из вариантов.</summary>
    public const string ScheduleIdle = "SCHEDIDLE:";

    /// <summary>Разовое расписание: выбор фиксированного интервала. Аргумент — «действие:минуты».</summary>
    public const string ScheduleInterval = "SCHEDINT:";
}
