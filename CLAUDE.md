# TelegramBot — AI quick reference

Полные правила: [AGENTS.md](AGENTS.md). При конфликте — код.

## Проверка

```powershell
dotnet build TelegramBot.slnx
```

Тесты не добавлять.

## Invariants

- 5 проектов net10.0: Core ← Data; Server/Worker/RootPathSetup → Core+Data. Server и RootPathSetup — `net10.0-windows`.
- Windows-only; PostgreSQL 18; Dapper/Npgsql; soft-delete (`Deleted`), кроме `TrackedMessages`; `/status`/delete по `UserId`, `processing` не удалять
- DI — singleton; handlers через `CallbackHandlerBase` (6 шт., включая `RootPath` и `ProjectCleanup`)
- «Очистка проекта» удаляет навсегда: только админ, предпросмотр, белый список папок; `*.bat` и служебные — во всех доступных папках, старые `*.nwc` — везде, кроме защищённых (ADR-015)
- Outbox уведомлений — polling 3 с; cleanup по `DeleteAfter`/`NextDeleteAttemptAt`; completion защищён; ack+tracking атомарно (at-least-once, дубль при crash между Telegram и `MarkSent`)
- Worker: poll 1 с, partition scheduling, `ProcessLaunchGate` ≥ 15 с (Revit и AutoCAD независимо, lock ids в `AdvisoryLockIds`); `CommandPersistenceException` ≠ BIM-ошибка; очередь и cleanup ждут `SchemaReadyGate`
- Revit: `REVITBIMFUSION_TASK_FILE`; `RequiresRevit`: PDF, DWG, NWC, DATA, IFC, RESAVE
- `MERGEDWG`: AutoCAD + AutoBIMFusion; путь DWG как DrawingExportModule (`02_DWG/.../{RevitFileName}/`); status JSON — retry/FileShare как ResultFile
- `CLASH`: Navisworks + ClashManager; одна команда на выбор, `FilePath` — папка проекта, RVT — в `ModelPaths`; сначала обновляет `NWC` (ADR-017)
- Администратор — первый написавший боту в личку, пока он не назначен и `AllowedUserIds` пуст (без подтверждения, ADR-016); `TelegramBot:AdminUserId` в конфиге главнее; ошибка чтения admin → fail-closed
- `RootPathSetup` — заявка 30 мин; активный корень меняет только admin в Telegram
- `Async` suffix; без `async void` / sync-over-async / `ConfigureAwait(false)`
- BIM: эталон v2026-09-09; XSD в `Docs/BimContract/`
- БД в Docker: `docker exec postgres_telegram psql -U postgres -d telegram_bot -c "SELECT ..."` (без пароля, только чтение); детали — AGENTS.md → PostgreSQL

<!-- gitnexus:start -->
<!-- gitnexus:keep -->
## GitNexus

MCP-инструменты `gitnexus`; без MCP — `node .gitnexus/run.cjs <команда> --repo .`. Полная версия: AGENTS.md → GitNexus.

- Вопросы о коде и потоках: сначала `query` / `context`, текстовый поиск — если граф пуст или ответил `UNKNOWN`.
- До правки функции, класса или метода: `impact({target, direction: "upstream"})`; сообщить вызывающих, процессы и риск. HIGH/CRITICAL — предупредить до правки. `UNKNOWN` — риск не определён, проверить текстовым поиском.
- Переименование — через `rename`, не find-and-replace.
- До коммита: `detect_changes({scope: "all"})`; при `partial` или `truncated` повторить, это не чистый результат.
- Индекс устарел: `node .gitnexus/run.cjs analyze --index-only`.
<!-- gitnexus:end -->
