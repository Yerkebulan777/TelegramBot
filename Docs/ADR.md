# Architecture Decision Log

Краткие действующие решения. Детали реализации — код и [ExecutionAlgorithm.md](ExecutionAlgorithm.md).

## ADR-001: Revit handoff через environment variable

**Статус:** действует (2026-07-03)

CLI `/command "WORKER" "<task.xml>"` трактовался Revit как открытие файла → 100% `ACCESS_VIOLATION`.  
Решение: без контрактных CLI (`/language RUS` допустим); путь TaskFile — process-scoped `REVITBIMFUSION_TASK_FILE`. AddIn читает переменную в `OnStartup` и подписывает one-shot `Idling`.

## ADR-004: Soft-delete

**Статус:** действует

Команды/сессии — `Status='Deleted'`. Физический `DELETE` только для `TrackedMessages`. Retention — `SessionCleanupService`.

## ADR-005: Durable notifications (outbox)

**Статус:** действует

`NotificationOutbox` + атомарная запись с финализацией команды. `NotificationSenderService` drain с advisory lock (at-least-once). Дубль возможен, если процесс упал после accept Telegram и до commit `MarkSent`; ключ OutboxId в текст уведомления не добавляем.

## ADR-006: Partition scheduling

**Статус:** действует

`Partition = "file:" + md5(lower(FilePath))`. Одна команда на файл; разные файлы — параллельно.

## ADR-007: Per-user serialization

**Статус:** действует

`SessionManager` — per-user `SemaphoreSlim`. Разные пользователи — `Parallel.ForEachAsync` (max 10).

## ADR-008: Concrete classes over interfaces

**Статус:** действует

DI регистрирует concrete classes. Handlers — через `CallbackHandlerBase`.

## ADR-009: Тесты отключены

**Статус:** действует

Верификация: `dotnet build`, format, GitNexus impact, code review. Test projects не добавлять.

## ADR-010: Generic Host вместо ASP.NET

**Статус:** действует

Server — long-polling Telegram, не HTTP API → `Host.CreateDefaultBuilder`.

## ADR-011: AutoCAD MERGEDWG handoff через .scr + status JSON

**Статус:** действует (2026-09-11)

`MERGEDWG` не использует BIM ResultFile/XSD. Worker пишет AutoCAD script (`NETLOAD` + `MERGEDWG_BATCH` + папка DWG + путь status), запускает `acad.exe /nologo /b`, читает JSON статуса плагина AutoBIMFusion. Папка DWG вычисляется из выбранного RVT как в DrawingExportModule (`{Base}/02_DWG/{relative?}/{RevitFileName}/`).

Вместе с командой обобщён launch gate: `RevitLaunchGate` + однострочная `RevitLaunchState` заменены на `ProcessLaunchGate` и `ProcessLaunchState(Product, LastLaunchAt)` — по строке на продукт, upsert без seed, отдельный advisory lock на продукт. Legacy-таблица удаляется при инициализации схемы (хранила только cooldown).

## ADR-012: Server — задача планировщика, не Windows Service

**Статус:** действует (2026-09-11)

Windows Service логинится отдельным network logon к DC (без cached credentials). На доменном ПК с повреждённым secure channel интерактивный вход ещё работает, а SCM пишет 7038 и оставляет службу Stopped после reboot. То же при GPO, который затирает `SeServiceLogonRight`, и при смене пароля учётки после Setup.

Решение: Server регистрируется так же, как Worker — logon-trigger, `InteractiveToken`, рабочий каталог рядом с exe. Пароль в SCM не хранится. Нужна залогиненная учётка (автологон на выделенном ПК). Leftover-службу старых Setup удаляет.

## ADR-013: Индикатор состояния Server в трее

**Статус:** действует (2026-09-11)

Server работает в интерактивной сессии (ADR-012), без окна. Чтобы было видно, что процесс жив и доступны PostgreSQL и Telegram, `TelegramBot.Server` — `WinExe` с `NotifyIcon`. Цвет: серый / зелёный / жёлтый / красный. Проверки — `SELECT 1` и `getMe` каждые 15 с. Меню: статус, повторная проверка, папка логов, перезапуск задач `TelegramBotServer` / `TelegramBotWorker`. Без пункта «Выход» — задачу останавливает планировщик.

Перезапуск: `schtasks /end` → пауза → `schtasks /run` для нужной задачи. Server перезапускает себя через отдельный `cmd` (он не входит в задачу и переживает остановку её процесса); `/end` и `/run` связаны `&&`, чтобы после отказа `/end` не пытаться запустить второй экземпляр. Worker перезапускается синхронно, с подтверждением «активные задания будут прерваны»: успех проверяется по появлению нового PID (код возврата `schtasks` не доказывает перезапуск — `/run` для уже работающей задачи тоже возвращает 0). `/end` завершает процесс жёстко: Worker не успевает погасить Revit/AutoCAD и освободить lease (задание вернётся только после истечения аренды, ~3 часа), Server не успевает drain апдейтов — поэтому это ручное действие оператора, а не автоматика.

Повод: обновление .NET поверх работающих процессов удаляет каталог рантайма, и первый же ленивый `Assembly.Load` падает с `FileNotFoundException` (`System.Runtime.Numerics` → Npgsql не пишет `int[]`, каждый апдейт в логе `[ERR]`) — лечится только перезапуском, руками из трея.

## ADR-014: Worker — задача без повышенных прав

**Статус:** действует (2026-11-04)

Задача `TelegramBotWorker` регистрируется с `RunLevel = LeastPrivilege` (Server остаётся `HighestAvailable`). Revit наследует токен Worker; повышенный процесс живёт в другой UAC-сессии входа и не видит подключённые диски пользователя (`B:`, `R:`). Связи RVT сохранены с такими путями → `LinkNotFound (exists=False)`, RevitBIMFusion удаляет незагруженные связи, экспорт `done` без подложек. Контракт RevitBIMFusion (`BimPluginContract.md`) требует запуск Revit без повышенных прав. Уже установленная задача меняется только повторным Setup. Повышенный Worker (старая задача, ручной запуск от администратора) Revit не запускает: Revit-задания завершаются `failed` с причиной, а не `done` без подложек.
