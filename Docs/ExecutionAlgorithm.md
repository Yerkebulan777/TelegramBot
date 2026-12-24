# Алгоритм выполнения команд

Server → PostgreSQL → Worker → Telegram. SQL — `TelegramBot.Data/Sql/`.

```text
Telegram → Session + Commands (1 tx)
→ Worker poll → claim → TaskFile/ResultFile → Done/retry/Failed
→ NotificationOutbox → Server отправляет итог
```

## 0. Старт Server

`DatabaseInitializerService` создаёт схему в фоне с retry (не блокирует старт процесса) и выставляет `SchemaReadyGate`. Кластер/БД на установке — `PostgresConnectionCheck ensure` + Docker Desktop. Трей и health check стартуют сразу; polling Telegram, outbox, cleanup и очередь Worker ждут схему. `SoftDeleteLegacyCancelled` выполняется до `CHECK` на `Commands.Status`.

Иконка в трее (`ServerTrayHostedService`): процесс жив. Раз в 15 с `ServerHealthCheckService` проверяет PostgreSQL (`SELECT 1`) и Telegram (`getMe`). Серый — ещё проверка, зелёный — оба ок, жёлтый — одно недоступно, красный — оба. `SetMyCommands` при старте тоже retry, чтобы недоступный Telegram не ронял хост.

`TelegramBotHostedService` принимает до 200 незавершённых обновлений суммарно: в канале, в очередях пользователей и в обработке. Когда все места заняты, polling ждёт освобождения места. Обновления одного пользователя обрабатываются в порядке поступления. Для разных пользователей одновременно работают до 10 обработчиков.

## 1. Создание задания

Выбор разделов: клик по разделу ставит/снимает отметку (снятие убирает уже выбранные в нём файлы), «Выбрать все» отмечает все разделы. «Подтвердить» открывает отмеченные разделы по одному в алфавитном порядке; кнопка показывает «Далее (n/m)», пока впереди есть разделы, последний раздел отправляет задание. «Назад» с файлов сбрасывает очередь.

При подтверждении бот показывает «Обрабатываю выбор…». На ответ о нажатии отводится 3 с. Если Telegram отклонил ответ, обработка продолжается. Кнопка содержит токен текущей папки, поэтому повторное нажатие с предыдущего экрана не пропускает раздел. Если переход не удалось отобразить, бот возвращает выбор к предыдущему экрану и предлагает повторить подтверждение. Предупреждение о пустом выборе сохраняет команды.

`FileSystemBrowser`: при открытии уровня `01_RVT` папка сканируется за один проход; подпапки с `#`, `*_backup` и `Revit_temp` пропускаются. Снимок текущего экрана (`UserSession.CurrentSelectionScreen`) переиспользуется для переключения разделов/файлов и «Выбрать все» в пределах активного экрана без повторного обращения к SMB; при переходе между папками и при отправке задания выполняется свежее чтение с диска. При таймауте SMB (15 с) или ошибке доступа загрузчик возвращает `null`: бот не затирает текущую клавиатуру, откатывает изменение выбора/навигации и сообщает о сбое.

Перед постановкой задания `FileExistence` проверяет файлы через общую для Server очередь: до 8 активных вызовов `File.Exists` и до 80 ожидающих проверок. Тайм-аут 3 с на файл включает ожидание в очереди. При переполнении или тайм-ауте файл пропускается. Просроченные проверки из очереди пропускаются при извлечении, а начатый вызов занимает слот до возврата из `File.Exists`.

`CommandSubmissionService`: перед постановкой в очередь проверяет актуальность экспорта для команд экспорта (`PDF`, `DWG`, `NWC`, `DATA`, `IFC`, `VRPACK`) через общую SMB-очередь `FileExistence` (8 глобальных воркеров, 3 с на проверку, общий бюджет 15 с на отправку; время изменения `.rvt` читается один раз на файл). Файлы с активными командами (`pending`/`processing`) и `DATA` для моделей без не удалённой записи `Done` + `ExportFolder` у пользователя не пропускаются на Server (чтобы не конфликтовать с текущим экспортом и не блокировать `/ask`). Остальные актуальные пары в очередь не ставятся и сразу выводятся в ответе `SlashCommandService` (`BuildAllUpToDateMessage` или `BuildUpToDateMessage` перед запуском неактуальных; длинные ответы ограничиваются `ClampForTelegram` по лимиту Telegram). `RESAVE`, `MERGEDWG` и `SubmitRerunAsync` ставятся в очередь без предпроверки на Server (для экспортов Worker перед запуском Revit всё равно выполняет авторитетную проверку). В одной транзакции — user-level `pg_advisory_xact_lock(UserQueue, hashtext(UserId))`, пересчёт дневного лимита, затем `Sessions` + вставка оставшихся пар команд×файлов.

`ON CONFLICT (CommandText, FilePath) WHERE Status IN ('pending','processing') DO NOTHING` — глобально по активным парам. Все пропущены → rollback. Частичный skip → `FilesAmount` только по добавленным. Для пропусков показывается снимок прежней команды (до 8 деталей).

Priority (меньше = раньше): PDF/DWG (1) → NWC (2) → IFC/RESAVE (3) → DATA/VRPACK (4) → остальное (5).  
`Partition = "file:" + md5(lower(FilePath))` — одна команда на partition.

`CLASH` (ADR-017): один `Partition = "command:CLASH"` на всю очередь. Вместе с ним в то же задание ставится `NWC` для файлов без свежего экспорта; `ClaimAndReturn` не выдаёт `CLASH`, пока у RVT этого проекта есть `NWC` в `pending`/`processing`. Если `NWC` этого задания завершился `Failed`, `CLASH` получает `Failed` без запуска Navisworks. Повтор из `/status` снова ставит `NWC` и `CLASH` с тем же `ModelPaths`.

Корень: `RuntimeSettings.root_path` (+ admin user id). Admin — строка `root_path_admin_user_id`: пока её нет и `AllowedUserIds` пуст, её занимает первый написавший боту в личку — автоматически, без подтверждения (`TryAdmitAsync` → `RootPathDataService.TryClaimAdministrationAsync`: `INSERT … ON CONFLICT DO NOTHING` + чтение записанного значения; ADR-016). `TelegramBot:AdminUserId` главнее: Server при каждом старте переносит значение в `RuntimeSettings`. Пока admin не назначен, смену корня запрещает всем fail-closed; отправивший путь админом не становится. Ошибка чтения admin → отказ смены корня (fail-closed). Буква диска/`UNC` → `UncPathResolver`; в Telegram UNC не показывается. Снимок пишется в `Commands.RootPath`. `RootPathSetup` кладёт заявку на 30 мин; активный путь меняет только подтверждение admin в `/help`.

## 2. Claim

Цикл: lease cleanup (по `CleanupIntervalSeconds`) → drain → пауза `FallbackPollingIntervalSeconds` (default 1; 0 = 1).

`availableSlots = MaxConcurrentCommands - running`. Claim: `pending` с наступившим `NextRetryAt`, без partition в `processing`, `FOR UPDATE SKIP LOCKED` + partition advisory lock. Сортировка: Priority, CreatedAt, CommandId.

Аварийная lease: `ProcessTimeoutMinutes + 5` (185 мин). PID записывается только для текущей lease и сбрасывается при claim, возврате в `pending` и истечении lease. Штатный shutdown Worker после kill дерева возвращает claimed `processing` в `pending` (`NextRetryAt` ≈ now+15 с, `RetryCount` не растёт). После жёсткого рестарта (`/end`/crash) cleanup проверяет PID при каждом тике, начиная со старта. Для мёртвого процесса PostgreSQL сверяет lease, PID и остаток retry в одном переходе (`RetryCount` +1, `NextRetryAt` ≈ now). Команды в `TrackedCommandIds` пропускаются. Живой процесс может завершить команду, а lease-таймаут закрывает зависшие команды и применяет poison-guard при исчерпании retry.

## 3. Подготовка и запуск

`CommandPreparer`: конфиг, валидация FilePath по снимку RootPath, проверка актуальности экспорта для Revit-команд (`PDF`, `DWG`, `NWC`, `DATA`, `IFC`, `VRPACK`), resolve Revit/AutoCAD.  
`ExportOutputFreshness` (адаптировано из `RevitBIMFusion`): непустые выходные файлы (для `DATA` — `.md` и `.txt`, для `DWG` — набор `*.dwg` по манифесту `.rbf-dwg-export-complete`) новее исходного `.rvt` и моложе 30 дней; если экспорт актуален на момент запуска Worker, Worker завершает команду со статусом `Done`, `ExportFolder` и `IsUpToDate = TRUE`, не создавая `TaskFile` и не запуская Revit (`RESAVE` и `MERGEDWG` выполняются всегда).  
`CommandHandoff` готовит запрос и читает ответ плагина. Revit получает путь к проверенному по XSD TaskFile через `REVITBIMFUSION_TASK_FILE` и запускается с `/language RUS`. `MERGEDWG` использует `.scr` и status JSON с FileShare и retry чтения. Старт Revit и AutoCAD — через `ProcessLaunchGate` (`CommandTraits.GetLaunchGate`; ≥ 15 с между глобальными `Process.Start()` одного продукта, состояние — `ProcessLaunchState`). Прочие команды — сразу. Статус уже `processing` во время ожидания gate.

## 4. Результат

`ProcessRunner` управляет внешним процессом. `CommandOutcome` применяет исход к текущей lease, выбирает retry или финальный статус и разрешает очистку файлов обмена после успешной записи.

| Условие | Итог |
|---|---|
| `status=done` | `Done` |
| `done` + `warningMessage` | `Done`; warning → `ErrorMessage` |
| plugin `failed` | permanent `Failed`; исключение: Revit `InternalException` + `OpenAndActivateDocument` при RetryCount=0 → один retry через 10 с |
| `cancelled` | `Failed`, без retry |
| invalid XML / schema | permanent `Failed` |
| ResultFile sharing/IO после retry чтения | retry policy |
| Revit без ResultFile | retry policy |
| `MERGEDWG` status JSON `success=true` | `Done` |
| `MERGEDWG` status JSON `success=false` / битый JSON | permanent `Failed` |
| `MERGEDWG` status отсутствует / sharing после retry | retry / permanent по exit |
| `CLASH` без ResultFile, в том числе при exit 0 | retry |
| wrapper без ResultFile, exit 0 / ≠0 | `Done` / retry / permanent |
| timeout | kill; если плагин уже записал успех — `Done`, иначе `Failed` без retry |

stdout/stderr: 64 KiB capture. После `WaitForExitAsync` sync `WaitForExit` ограничен 10 с (drain redirected pipes); таймаут → kill дерева. После записи исхода Worker удаляет файлы запроса и ответа используемого протокола. После Revit каталог `RBF-{GUID}` под `%TEMP%` убирает `RevitTemporaryDirectoryCleaner`. При ошибке записи БД файлы запроса и ответа сохраняются, Worker отпускает lease в `pending` (`NextRetryAt` ≈ now+15 с). Следующий claim сначала проверяет сохранённый ResultFile или status JSON. Валидный ответ обрабатывается без нового `Process.Start`. При подготовке свежего запроса оставшийся ответ переносится в `.previous`.

Финальный статус: до 4 попыток записи (паузы 2/4/8 с) в одной tx с session lock + outbox при последней команде. Исчерпание → `CommandPersistenceException` (не BIM-retry).

## 5. Retry

Permanent: plugin failed/cancelled (кроме open-retry выше), schema/invalid XML, битый MERGEDWG JSON, permanent exit codes, missing/invalid file or path, unsupported command, timeout. ACL/UNC/`UnauthorizedAccessException` / access denied — transient, как retry policy. Сбой подготовки при недоступной корневой папке (обрыв сети) — тоже transient, а не missing file.  
Transient: `RetryDelayBaseSeconds × 2^RetryCount + jitter`; после `MaxRetries` → `Failed`. Следующий poll подбирает по `NextRetryAt`.  
Между попытками команда в `pending` с будущим `NextRetryAt`, `StartedAt` очищен, процесса нет. При defaults (60 с, 5 попыток) пауз суммарно ≈ 31 мин; в сообщении о пропущенных дублях такая команда показана как «ожидает запуска».  
`ScheduleRetry` и terminal `UpdateStatus` — только `Status='processing'` и `Lease` claim'а; иначе no-op.

## 6. Завершение и доставка

Terminal transition и lease-Failed — один session advisory lock: статус → при отсутствии активных команд + Done/Failed → `CompletionNotified` + одна запись `session_completed`.

`NotificationSenderService`: poll 3 с, sender advisory lock, до 20 событий/цикл, lease 5 мин. Раз в минуту — recover до 100 сессий без outbox и requeue `session_completed` со статусом `failed` (не чаще чем раз в 15 мин, пока `Attempts` < 20). Telegram timeout 30 с; 429 → `retry_after` под общей блокировкой; transient → `NextAttemptAt` (до 300 с); 400/403 → failed. Ack + tracking — одна tx (at-least-once); ack повторяется до 5 раз, затем событие переотправляется после lease. Окно дубля: процесс упал после accept Telegram и до `MarkSent` — повтор той же записи outbox; идемпотентный ключ в текст не вставляем.

`CompletionMessageFormatter` — Telegram HTML (`ParseMode.Html`, динамический текст экранируется) для любого итога: код команды, проект, полный путь папки экспорта успешных команд в `<code>` (копируется тапом/кликом), имена файлов, затем `выполнено без ошибок` / `есть ошибки` / `есть предупреждения` (или `файл уже актуален` / `файлы уже актуальны`, если все команды сессии закрыты Worker по `IsUpToDate`). При сбое — `Ошибка:` и причина по файлу; warning плагина — `Предупреждение:`; частично пропущенные Worker по актуальности команды — `Уже актуален:` / `Уже актуальны:`. Перевод типовых причин только при отображении; UNC в причине сжимается до имени файла.

## 7. Cleanup и shutdown

- Lease recovery → pending или Failed + outbox  
- Process monitor + DialogDismisser (kill только через ProcessRunner; заголовок «Revit» не матчится как произвольный диалог)  
- Soft-delete сессий старше `CompletedSessionRetentionDays`, кроме тех, где `session_completed` ещё `pending`/`processing` (requeue failed outbox ждёт 15 мин и требует `s.Status != 'Deleted'`); строки Deleted старше retention+60 дней Worker физически удаляет в том же цикле (outbox → tracked → commands → sessions)
- История `/status`: 15 последних команд на пользователя. Более старые `Done`/`Failed` помечаются `Deleted` в той же транзакции, что и загрузка списка, и тем же циклом cleanup; пустая после этого сессия тоже `Deleted`, её tracked-сообщения получают `DeleteAfter=NOW`. Сессия, где есть `pending`/`processing`, и сессия с `session_completed` не в `sent` не обрезаются совсем — итоговый отчёт видит все файлы  
- Telegram cleanup: Kind (interface/temporary/completion/job_status); interactive ставит `DeleteAfter=NOW` для устаревшего UI, кроме `completion`; итог сессии (успех и ошибка) пишется как `temporary` и снимается следующим сообщением или колбэком, иначе 24 ч; прочий `temporary` — иначе 5 мин; остальной UI — 24 ч; цикл каждую минуту, batch 500, пакеты Telegram до 100; после `MaximumDeletionAgeHours` (47) — удаление только tracking-записи. Soft-delete сессии (вручную и retention) в той же транзакции ставит её tracked-сообщения, включая completion, на `DeleteAfter=NOW` и сразу зовёт Telegram; строка трекинга снимается только после подтверждения. Уже удалённые сессии и доставленные итоги со старым Kind=`completion` догоняются при инициализации схемы  
- Soft-delete команд и сессий не трогает `processing`; `/status` list/count/details/delete только с `UserId`  
- Worker shutdown: stop loops → process-tree kill (30 с) → release claimed leases в `pending` (`NextRetryAt` +15 с)  

## 8. Rerun из /status

Список `/status` загружается одним запросом с фильтром и `UserId` после обрезки истории до 15 команд. Постраничной навигации списка сессий нет. Кнопка удаления (сессия, команда, тип) пишет soft-delete в БД и только после этого обновляет сообщение.

`RERUNCMD` → новый Session/Command/CorrelationId, `RetryCount=0`. Авто-retry продолжает ту же строку. Список и действия `/status` — только сессии вызывающего `UserId`.

В деталях сессии показываются ошибки и предупреждения по файлам, включая последнюю ошибку при автоматическом повторе; первая строка причины (до 200 символов) — по кнопке файла. Во вкладке типа команды можно выбрать несколько завершённых файлов и повторить их одним заданием. Лимит и проверка активных дублей применяются как при обычной постановке в очередь; выбранные команды должны иметь одинаковые корень и приоритет.

## Статусы и locks

`pending` → `processing` → `Done`/`Failed`. `Deleted` — скрытие/retention. Soft-delete `processing` запрещён.  
Advisory locks (ключи в `AdvisoryLockIds`): 1-arg — lease cleanup `1234567`, outbox `1234569`, AutoCAD launch `1234570`, Revit launch `1234571`, WorkerProcess `1234575` (единственный Worker на БД); 2-arg — partition claim `(1234568, hashtext)`, completion `(1234570, SessionId)` (та же цифра, что AutoCAD, другая арность), user queue `(1234572, hashtext(UserId))`. Polling; LISTEN/NOTIFY не используется.

## Добавление команды

1. `CommandCodes` + `CallbackPrefixes` + `CommandCatalog`  
2. `CommandTraits` (priority / RequiresRevit)  
3. `Worker:Commands` config  
4. BIM contract/XSD/plugin при смене boundary  
5. README / AGENTS / этот документ  
