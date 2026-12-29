# AGENTS.md

Инструкции для coding agents. При конфликте документа и кода прав код.

## Где что описано

| Тема | Где |
|---|---|
| запуск, деплой, конфигурация, поведение для пользователя | [README.md](README.md) |
| pipeline, статусы, retry, уведомления, очистки, БД | [Docs/ExecutionAlgorithm.md](Docs/ExecutionAlgorithm.md) |
| принятые решения и их причины | [Docs/ADR.md](Docs/ADR.md) |
| TaskFile/ResultFile (v2026-09-09) | [BimPluginContract.md](https://github.com/Yerkebulan777/RevitBIMFusion/blob/master/Docs/BimPluginContract.md), локально `../RevitBIMFusion/Docs`; сюда не копировать. XSD — `Docs/BimContract/`, ресинк вручную |
| схема и SQL / defaults конфигурации | `TelegramBot.Data/Sql/` / `TelegramBot.Core/Config/` |

Факт пишется в одном месте, остальные ссылаются на него. Правила агентов — только здесь: `CLAUDE.md` импортирует этот файл.

## Сборка

```powershell
dotnet build TelegramBot.slnx
dotnet format TelegramBot.slnx
```

После изменений — полная сборка. Тесты не добавлять (ADR-009). CI проверяет `dotnet format --verify-no-changes`.

## Проекты

net10.0, только Windows. `Core` ← `Data`; `Server`, `Worker`, `RootPathSetup` → `Core` + `Data`. `Server` и `RootPathSetup` — `net10.0-windows`. BimLib встроен в Worker. `RootPathSetup` — WinForms-заявка на смену корня; `Installer/PostgresConnectionCheck` — `check` / `ensure` PostgreSQL 18 в Docker.

## Server

Telegram → Channel (200) → до 10 обработчиков, один пользователь строго по очереди (ADR-007) → `SessionManager` → SlashCommand / `CallbackDispatcher` → `CallbackHandlerBase`.

- Access check (`TryAdmitAsync`) действует на все сообщения и callback. Администратор проходит всегда; пока он не назначен и `AllowedUserIds` пуст, им становится первый написавший в личку (ADR-016). `TelegramBot:AdminUserId` главнее записанного. Ошибка чтения admin → отказ (fail-closed).
- Активный корень меняет только admin в Telegram; `RootPathSetup` лишь кладёт заявку на 30 мин.
- «Очистка проекта» удаляет навсегда и идёт в Server без очереди: только admin, предпросмотр, белый список папок (ADR-015, [правила](Docs/ExecutionAlgorithm.md#9-очистка-проекта)).
- `/power` и `/schedule` — только admin (`PowerHandler`, `ScheduleHandler`); расписания срабатывают в Server (`ScheduleExecutionService`) только при подтверждённом бездействии за компьютером (`ScheduleIdleGate` по `WorkerIdleState`), действие уходит Worker через `PowerActions` (ADR-018, [правила](Docs/ExecutionAlgorithm.md#10-питание-компьютера-и-расписание)).
- Polling, outbox, cleanup, планировщик и heartbeat бездействия ждут `SchemaReadyGate`.
- `/ask`: `SlashCommandService` (`AskFlow`), лимит — `AskDataService`, ответы — `LlmClient`.

## Worker

Poll 1 с → lease cleanup → действие над питанием → claim → prepare → start → result → `Done` / retry / `Failed` ([детали](Docs/ExecutionAlgorithm.md#2-claim)).

- Один Worker на БД; одна команда на Partition (ADR-006), всего до `MaxConcurrentCommands`.
- `PowerActions`: перезагрузка и выключение машины через `shutdown.exe` без повышения прав (ADR-018); на время countdown claim остановлен.
- `UserIdleHeartbeatService`: публикует бездействие в `WorkerIdleState` (`GetLastInputInfo` своей сессии, своим циклом) — по нему Server решает, срабатывать ли расписанию (ADR-018).
- `ProcessLaunchGate`: ≥ 15 с между `Process.Start()` Revit и отдельно AutoCAD (`CommandTraits.GetLaunchGate`).
- `RequiresRevit`: PDF, DWG, NWC, DATA, IFC, VRPACK, RESAVE. TaskFile передаётся через `REVITBIMFUSION_TASK_FILE`, без контрактных CLI (ADR-001). Worker и Revit — без повышенных прав (ADR-014).
- `MERGEDWG` (AutoCAD + AutoBIMFusion) идёт мимо BIM-контракта: `.scr` + status JSON (ADR-011).
- `CLASH` (Navisworks + ClashManager): одна команда на весь выбор, `FilePath` — папка проекта, RVT — в `ModelPaths`; сначала обновляет `NWC` (ADR-017).
- `CommandPersistenceException` — сбой записи в БД, а не BIM-ошибка: ResultFile сохраняется, следующий claim закрывает команду из него без запуска Revit.

## БД

- PostgreSQL 18; только параметризованные запросы Dapper/Npgsql.
- Удаление мягкое (`Status='Deleted'`); физический `DELETE` — только `TrackedMessages`, purge старых `Deleted` (ADR-004) и строки `Schedules` (ADR-018).
- `/status` и удаление — только по `UserId` владельца; `processing` не удаляется.
- Статусы, регистр важен: `pending`, `processing`, `Done`, `Failed`, `Deleted`.
- Claim — `FOR UPDATE SKIP LOCKED` + partition advisory lock. Session + Commands — одна транзакция под user-level lock с пересчётом дневного лимита. Ключи advisory locks — `AdvisoryLockIds`.

### Диагностика

БД — контейнер `postgres_telegram` (`docker-compose.yml`, `127.0.0.1:5432`). Пароль не нужен, `psql` на хосте нет:

```bash
docker exec postgres_telegram psql -U postgres -d telegram_bot -c "SELECT ..."
```

- Только `SELECT`; данные и пароль без запроса пользователя не менять.
- «pending, но не запускается»: `nextretryat`, `retrycount`, `errormessage` в `commands` ([retry](Docs/ExecutionAlgorithm.md#5-retry)).
- `status='Deleted'` с `retrycount`=5 и кодом выхода — все попытки упали.
- Логи: `%USERPROFILE%\Documents\TelegramBot\Logs\{Worker,Server}`.

## Код

- Логи: structured templates без интерполяции, `IsEnabled()` перед дорогими вычислениями; ID `CommandId`, `SessionId`, `CorrelationId`, `UserId`, `ProcessId`. Token, password и содержимое файлов не логировать.
- C# 12+, nullable; concrete class вместо интерфейса (ADR-008); DI — singleton; суффикс `Async`; без `async void`, sync-over-async, `ConfigureAwait(false)`.
- Пути: `Path.GetFullPath`, `IsPathWithinRoot`, allowed extensions, reparse-point guard.
- Минимальный diff.

<!-- gitnexus:start -->
<!-- gitnexus:keep -->
## GitNexus

Репозиторий проиндексирован как `TelegramBot`: MCP `gitnexus`, без MCP — `node .gitnexus/run.cjs <команда> --repo .`.

- Вопросы о коде и потоках: `query({search_query})`, `context({name})`, `impact`. Текстовый поиск — для литералов и когда граф пуст или ответил `UNKNOWN`.
- До правки функции, класса или метода: `impact({target, direction: "upstream"})` (CLI: `impact "X" --direction upstream`); сообщить вызывающих, процессы и риск. HIGH/CRITICAL — предупредить до правки, `riskSharedAxes` это не отменяет. `UNKNOWN` — риск не определён, а не низкий: проверить текстовым поиском.
- Переименование — только `rename`.
- До коммита: `detect_changes({scope: "all"})` (CLI: `detect-changes --scope all`). `partial` или `truncated` — не чистый результат, повторить. Регрессии: `detect_changes({scope: "compare", base_ref: "master"})`.
- Security review: `explain({target})`, нужен `analyze --pdg`.
- Обзор: ресурсы `gitnexus://repo/TelegramBot/context`, `/clusters`, `/processes`, `/process/{name}`.
- Индекс устарел: `node .gitnexus/run.cjs analyze --index-only`; нет `run.cjs` — `bunx gitnexus@latest analyze` (npx на npm 11 падает).
- Маркер `gitnexus:keep` не убирать: без него `analyze` перепишет этот раздел.
<!-- gitnexus:end -->
