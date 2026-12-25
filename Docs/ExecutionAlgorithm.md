# Алгоритм выполнения команд

```text
Telegram → Session + Commands (1 tx) → Worker: claim → TaskFile/ResultFile → Done/retry/Failed
→ NotificationOutbox → Server отправляет итог
```

## 0. Старт Server

`DatabaseInitializerService` создаёт схему в фоне с retry и открывает `SchemaReadyGate`; polling Telegram, outbox, cleanup и очередь Worker ждут его, трей и health check — нет. `SoftDeleteLegacyCancelled` выполняется до `CHECK` на `Commands.Status`. `SetMyCommands` повторяется до успеха, чтобы недоступный Telegram не ронял хост. БД при установке готовит `PostgresConnectionCheck ensure`.

`TelegramBotHostedService` держит до 200 незавершённых обновлений (канал, очереди пользователей, обработка), дальше polling ждёт. Обновления одного пользователя — по порядку поступления, разных — до 10 параллельно.

## 1. Создание задания

**Выбор:** проект → разделы → файлы. Клик по разделу ставит/снимает отметку (снятие убирает выбранные в нём файлы), «Выбрать все» отмечает все. На экране файлов «Выбрать все» отмечает только `.rvt` открытой папки; файлы подпапок выбираются внутри них. «Подтвердить» открывает отмеченные разделы по одному по алфавиту (кнопка «Далее (n/m)»), последний отправляет задание. «Назад» с файлов сбрасывает очередь разделов. Модели берутся из `01_PROJECT/{раздел}/01_RVT`: `.rvt` от 50 MiB; подпапки с `#`, `*_backup`, `Revit_temp` пропускаются.

**Команды:** кнопка несёт целевое состояние (выбрать/снять), поэтому повторная доставка того же нажатия не переключает выбор обратно.

**Экран:** снимок текущего экрана (`UserSession.CurrentSelectionScreen`) переиспользуется для отметок, «Выбрать все» и кнопок групп без обращения к SMB; переход между папками и отправка читают диск заново. Кнопка группы отмечает или снимает файлы с общим началом имени: части имени делятся `_`, `-`, пробелом, берётся наименьшее число частей, при котором групп хотя бы две (иначе одна); группа из одного файла или из всех файлов экрана не показывается, а кнопки групп добавляются, только пока вся клавиатура не больше 100 кнопок. Таймаут SMB 15 с или ошибка доступа: клавиатура не затирается, изменение откатывается, пользователь получает предупреждение.

**Подтверждение:** бот показывает «Обрабатываю выбор…»; на ответ о нажатии — 3 с, отказ Telegram обработку не прерывает. Кнопка несёт токен папки, поэтому повторное нажатие с прошлого экрана не пропускает раздел. Не отрисовался переход — выбор возвращается к прежнему экрану. Предупреждение о пустом выборе сохраняет команды.

**Проверка файлов** (`FileExistence`, общая SMB-очередь Server): до 8 одновременных вызовов и 80 ожидающих, 3 с на файл вместе с очередью. При переполнении или таймауте файл пропускается; просроченные проверки не выполняются, начатый вызов держит слот до возврата.

**Актуальность** (`CommandSubmissionService`): экспорты (`PDF`, `DWG`, `NWC`, `DATA`, `IFC`, `VRPACK`) проверяются через ту же очередь — 3 с на проверку, 15 с на всю отправку, время `.rvt` читается один раз; непроверенное уходит в очередь. Не пропускаются на Server файлы с командами `pending`/`processing` (конфликт с идущим экспортом) и `DATA` без неудалённой `Done` с `ExportFolder` у этого пользователя (иначе `/ask` не заработает). Остальные актуальные пары не ставятся и перечисляются в ответе (обрезается под лимит Telegram). `RESAVE`, `MERGEDWG` и повтор из `/status` ставятся без предпроверки: экспорт ещё раз проверяет Worker.

**Постановка** — одна транзакция: `pg_advisory_xact_lock(UserQueue, hashtext(UserId))` → пересчёт дневного лимита → `Sessions` + пары команда×файл. `ON CONFLICT (CommandText, FilePath) WHERE Status IN ('pending','processing') DO NOTHING`: активная пара уникальна глобально. Все пропущены → rollback; часть → `FilesAmount` только по добавленным, по пропущенным показываются прежние команды (до 8).

Priority (меньше — раньше): PDF/DWG 1 → NWC 2 → IFC/RESAVE/CLASH 3 → DATA/VRPACK 4 → прочее 5. `Partition` — ADR-006.

**CLASH** (ADR-017): `Partition = "command:CLASH"` на всю очередь. В то же задание ставится `NWC` для файлов без свежего экспорта; claim не выдаёт `CLASH`, пока у RVT этого проекта есть `NWC` в `pending`/`processing`. Если `NWC` этого задания `Failed`, `CLASH` получает `Failed` без запуска Navisworks. Повтор из `/status` снова ставит `NWC` и `CLASH` с тем же `ModelPaths`.

**Корень и администратор:** `RuntimeSettings.root_path` и `root_path_admin_user_id`. Пока администратора нет и `AllowedUserIds` пуст, `TryAdmitAsync` → `RootPathDataService.TryClaimAdministrationAsync` отдаёт место первому написавшему в личку (`INSERT … ON CONFLICT DO NOTHING` + чтение записанного; ADR-016). Не назначают: callback, сообщение старше 5 минут, пустой профиль, ошибка БД. `TelegramBot:AdminUserId` Server переносит в БД при каждом старте. Без администратора или при ошибке его чтения смена корня запрещена всем; отправивший путь админом не становится. Букву диска/UNC разбирает `UncPathResolver`, UNC в Telegram не показывается. Снимок корня — `Commands.RootPath`. `RootPathSetup` кладёт заявку на 30 мин, активный путь меняет только подтверждение admin в `/help`.

## 2. Claim

Цикл Worker: lease cleanup (раз в `CleanupIntervalSeconds`) → claim → пауза `FallbackPollingIntervalSeconds` (1 с; 0 = 1). Worker на БД один (advisory lock): PID машинно-локален.

Берётся не больше `MaxConcurrentCommands − running`: `pending` с наступившим `NextRetryAt`, без `processing` в своей partition; `FOR UPDATE SKIP LOCKED` + partition advisory lock; порядок Priority, CreatedAt, CommandId.

Lease = `ProcessTimeoutMinutes + 5` (185 мин). PID пишется только под текущей lease и сбрасывается при claim, возврате в `pending` и истечении.

Восстановление:

- **shutdown:** kill дерева процессов (30 с) → команды в `pending`, `NextRetryAt` +15 с, `RetryCount` не растёт; lease живого процесса не освобождается;
- **жёсткий рестарт** (`/end`, crash): каждый cleanup, начиная со старта, проверяет PID. Мёртвый процесс → `pending` сразу, `RetryCount` +1; один SQL-переход сверяет lease, PID и остаток retry. Свои команды (`TrackedCommandIds`) пропускаются;
- живой осиротевший процесс не трогаем: он может успеть записать ResultFile. Истёкшая lease закрывает зависшие команды, после исчерпания retry — `Failed` (poison guard).

## 3. Подготовка и запуск

1. Сохранённый ResultFile или status JSON прошлой попытки применяется без нового запуска.
2. `CommandPreparer`: конфиг, `FilePath` внутри снимка RootPath, для `CLASH` — список моделей и отсутствие `Failed` NWC, актуальность экспорта, путь к Revit/AutoCAD.
3. `ExportOutputFreshness` (из `RevitBIMFusion`): выходные файлы непустые, новее `.rvt` и моложе 30 дней (`DATA` — `.md` и `.txt`; `DWG` — все `*.dwg` по манифесту `.rbf-dwg-export-complete`). Актуально → `Done`, `ExportFolder`, `IsUpToDate = TRUE`, без TaskFile и Revit. `RESAVE`, `MERGEDWG`, `CLASH` выполняются всегда.
4. `CommandHandoff`: Revit получает проверенный по XSD TaskFile через `REVITBIMFUSION_TASK_FILE` и стартует с `/language RUS`; `CLASH` — `CLASHMANAGER_TASK_FILE`; `MERGEDWG` — `.scr` и status JSON.
5. Старт Revit и AutoCAD — через `ProcessLaunchGate` (≥ 15 с между `Process.Start()` одного продукта, состояние в `ProcessLaunchState`); во время ожидания команда уже `processing`. Таймаут `ProcessTimeoutMinutes` идёт от фактического старта.

## 4. Результат

`ProcessRunner` управляет процессом (stdout/stderr — до 64 KiB), `CommandOutcome` применяет исход к текущей lease.

| Условие | Итог |
|---|---|
| `status=done` | `Done`; `warningMessage` → `ErrorMessage` |
| plugin `failed` | `Failed` без retry; Revit `InternalException` в `OpenAndActivateDocument` при `RetryCount=0` → один retry через 10 с |
| `cancelled` | `Failed` без retry |
| invalid XML / schema | `Failed` без retry |
| ResultFile не читается (sharing/IO) после retry чтения | §5 |
| Revit или `CLASH` без ResultFile, даже при exit 0 | §5 |
| `MERGEDWG` `success=true` | `Done` |
| `MERGEDWG` `success=false` или битый JSON | `Failed` без retry |
| `MERGEDWG`: status нет или не читается | §5 |
| прочая команда без ResultFile | exit 0 → `Done`, иначе §5 |
| timeout | kill; плагин успел записать успех → `Done`, иначе `Failed` без retry; процесс не убит → остаётся `processing` |

После записи исхода Worker удаляет файлы запроса и ответа, а после Revit `RevitTemporaryDirectoryCleaner` убирает `%TEMP%\RBF-{GUID}`.

Финальный статус пишется до 4 раз (паузы 2/4/8 с) одной транзакцией под lock задания, вместе с outbox для последней команды. Неудача → `CommandPersistenceException` (не BIM-retry): файлы сохраняются, команда возвращается в `pending` с `RetryCount` +1 и паузой как при retry, следующий claim применяет сохранённый ответ. При подготовке свежего запроса оставшийся ответ переносится в `.previous`.

## 5. Retry

- **Без retry:** plugin failed/cancelled (кроме open-retry), invalid XML/schema, битый `MERGEDWG` JSON, отсутствующий или недопустимый файл/путь, неизвестная команда, timeout. Прочие ошибки делит `CommandOutcome.IsPermanentFailure` по типу исключения и тексту.
- **С retry:** остальное, в том числе ACL/UNC/access denied и подготовка при недоступной корневой папке (обрыв сети — это не missing file).

Пауза `RetryDelayBaseSeconds × 2^RetryCount + jitter`; после `MaxRetries` → `Failed`. Между попытками команда `pending` с будущим `NextRetryAt`, без `StartedAt` и процесса (в сообщении о дублях — «ожидает запуска»). Defaults 60 с и 5 попыток — около 31 мин пауз. `ScheduleRetry` и terminal `UpdateStatus` пишут только при `Status='processing'` и своей `Lease`, иначе no-op.

## 6. Завершение и доставка

Terminal-переход и lease-`Failed` идут под одним lock задания: статус → если активных команд нет и есть `Done`/`Failed` → `CompletionNotified` + одна запись `session_completed`. `session_started` пишется при первом запуске процесса и подавляется, если задание уже закончено или удалено.

`NotificationSenderService`: poll 3 с, sender advisory lock, до 20 событий за цикл, lease 5 мин. Раз в минуту создаёт пропущенные `session_completed` (до 100 сессий) и возвращает в очередь `failed` (не чаще раза в 15 мин, пока `Attempts` < 20, сессия не `Deleted`).

Telegram: таймаут 30 с; 429 → ждать `retry_after`, не отпуская lock; 400/403 → `failed`; прочее → `NextAttemptAt` (до 300 с). Ack и tracking — одна транзакция (at-least-once, ADR-005); ack повторяется до 5 раз, затем событие уйдёт повторно после lease.

`CompletionMessageFormatter` — Telegram HTML, динамический текст экранируется: команды, проект, папки экспорта успешных команд в `<code>` (копируются тапом), имена файлов; `выполнено без ошибок` / `есть ошибки` / `есть предупреждения` с длительностью и сводкой плагина, или `файл уже актуален` / `файлы уже актуальны`, если все команды закрыты по `IsUpToDate`; затем `Ошибка:`, `Предупреждение:` с причиной по файлу и `Уже актуален:` / `Уже актуальны:`. Типовые причины переводятся и пути в них сокращаются только при отображении. Отчёты Excel `CLASH` отправляются следом (ADR-017).

## 7. Cleanup

**Процессы.** Process monitor + `DialogDismisser` закрывают диалоги Revit; если не вышло, kill делает только `ProcessRunner`. Заголовок «Revit» не считается произвольным диалогом.

**Сессии** (Worker, раз в `CleanupIntervalSeconds`): soft-delete старше `CompletedSessionRetentionDays` (30), кроме сессий с `pending`/`processing` командами или `session_completed` в `pending`/`processing`. `Deleted` старше retention+60 дней удаляются физически (outbox → tracked → commands → sessions). Retention ≤ 0 отключает оба шага.

**История `/status`:** 15 последних команд на пользователя. Более старые `Done`/`Failed` помечаются `Deleted` в транзакции загрузки списка и тем же циклом cleanup; опустевшая сессия тоже `Deleted`, её сообщения получают `DeleteAfter=NOW`. Сессии с `pending`/`processing` или с `session_completed` не в `sent` не обрезаются, чтобы итог видел все файлы.

**Сообщения Telegram** (`TrackedMessageCleanupService`): раз в минуту, batch 500, пакеты до 100.

- Итог задания (успех и ошибка) — `temporary`: снимается следующим сообщением или callback, иначе через 24 ч.
- `job_status`: «поставлено в очередь» и «запущено» — до доставки итога, но не дольше 24 ч и 5 мин соответственно.
- Прочий `temporary` — 5 мин, остальной UI — 24 ч; устаревший UI interactive cleanup ставит на `DeleteAfter=NOW`.
- После `MaximumDeletionAgeHours` (47) удаляется только tracking-запись.
- Soft-delete сессии (вручную или retention) в той же транзакции ставит все её сообщения на `DeleteAfter=NOW` и сразу зовёт Telegram; строка снимается после подтверждения. Уже удалённые сессии и старые итоги с Kind `completion` догоняются при инициализации схемы.

## 8. /status и повтор

Список загружается одним запросом с фильтром после обрезки истории. Удаление (сессия, команда, тип) сначала пишет soft-delete, потом обновляет сообщение; `processing` не трогает. Список, счётчики, детали и действия — только по своему `UserId`.

В деталях — ошибки и предупреждения по файлам, включая последнюю ошибку при автоповторе; первая строка причины (до 200 символов) — по кнопке файла.

`RERUNCMD` → новые Session/Command/CorrelationId, `RetryCount=0` (автоповтор продолжает ту же строку). Во вкладке типа команды можно повторить несколько завершённых файлов одним заданием: лимит и проверка дублей как обычно, корень и приоритет должны совпадать.

## 9. Очистка проекта

Кнопка в `/automation`, только администратор корня (не назначен или не читается → отказ). Обход и удаление идут в фоне Server (ADR-015); второй запуск того же проекта отклоняется.

**Даты.** Для каждого раздела `01_PROJECT` — средняя дата изменения `*.rvt` из `01_RVT` (без копий `имя.0001.rvt`, папок `#` и `*_backup`, разделов, защищённых по имени). Дата проекта — самая поздняя из средних.

| Что удаляется | Откуда | Условие |
|---|---|---|
| `.dwg` | `02_DWG` раздела | старше даты проекта − 9 мес |
| `.pdf` | `03_PDF` раздела | то же |
| `.nwc` | все папки `01_PROJECT` и корень | старше средней даты своего раздела, без вычета 9 мес; раздел без моделей и корень — даты проекта |
| все файлы | `07_IFC`, `08_DATA` раздела | всегда |
| `*.bat`, `Thumbs.db`, `desktop.ini`, `.DS_Store`, файлы с системным атрибутом (кроме `.rvt`) | все папки `01_PROJECT` и корень, включая `01_RVT` и защищённые | всегда |

Прочие форматы остаются, reparse points не обходятся. Нет моделей нигде → по датам ничего не удаляется. Раздел, где `01_RVT` читается не полностью, в расчёт не входит, и его `.nwc` остаются: своя дата неизвестна.

**Защищённые папки** на любом уровне, в том числе внутри `07_IFC` и `08_DATA`: `#…`, `*_backup`, с «РАСЧЕТ»/«РАСЧЁТ», «ДУП» или «Корректировк» в имени, со словом «ответ»/«ответы», после которого нет буквы («Ответвления» не защищены). Из них удаляется только служебное (последняя строка таблицы).

**Подтверждение.** Сначала администратору уходит отчёт-файл: всё удаляемое и дубликаты (SHA-256 среди файлов одного размера в `02_DWG`, `03_PDF`, `05_NWC`, `07_IFC`, `08_DATA` незащищённых разделов; из-за совпадения ничего не удаляется; сверка идёт несколько минут). Без доставленного отчёта кнопки нет. Предпросмотр показывает дату проекта, порог и средние даты разделов. Кнопка действует 5 минут; план строится заново и выполняется, только если совпал с показанным по путям, размерам и датам (отпечаток в callback; `Thumbs.db`, `desktop.ini`, `.DS_Store` не в счёт). Файл, изменившийся перед самым удалением, пропускается; повторный запуск после сбоя доудаляет остаток. Опустевшие папки `07_IFC`/`08_DATA` убираются.

## Статусы и locks

`pending` → `processing` → `Done`/`Failed`. `Deleted` — скрытие и retention; `processing` не удаляется.

Advisory locks (`AdvisoryLockIds`): lease cleanup, outbox, запуск Revit и AutoCAD, единственный Worker, инициализация схемы; с двумя аргументами — claim partition, завершение задания, очередь пользователя, вопрос `/ask`. Очередь — polling, LISTEN/NOTIFY не используется.

## Добавление команды

1. `CommandCodes` + `CallbackPrefixes` + `CommandCatalog`
2. `CommandTraits` (priority / RequiresRevit)
3. `Worker:Commands` в конфиге
4. BIM contract/XSD/plugin при смене boundary
5. Документы по таблице в [AGENTS.md](../AGENTS.md)
