# TelegramBot

[![CI](https://github.com/Yerkebulan777/TelegramBot/actions/workflows/ci.yml/badge.svg)](https://github.com/Yerkebulan777/TelegramBot/actions/workflows/ci.yml)

Windows .NET 10: Telegram-бот ставит задания в PostgreSQL, Worker запускает BIM-исполнители.

| Компонент | Развёртывание |
|---|---|
| **Server** | Task Scheduler (`onlogon`, интерактивная сессия) |
| **Worker** | Task Scheduler (`onlogon`, интерактивная сессия); нужна залогиненная учётка (Revit — видимый desktop) |

Оба стартуют после входа (на выделенном ПК — автологон). Почему не Windows Service — [ADR-012](Docs/ADR.md). Server после старта показывает иконку в трее: серая — ещё проверяет, зелёная — БД и Telegram доступны, жёлтая — одно из двух недоступно, красная — оба недоступны. Подсказка при наведении и меню по правой кнопке.

Пункты «Отключить бота» и «Перезапустить бота» в меню трея управляют Server, запущенным Планировщиком Windows, и локальной задачей Worker, если она установлена. При отключении сначала останавливается локальный Worker, затем штатно завершается Server. При перезапуске Планировщик запускает Server, затем Worker. В режиме «Только Server» оба пункта управляют Server. При ручном запуске пункт «Отключить бота» завершает текущий Server, а для перезапуска используется та же команда запуска.

После отключения установленные задачи запустятся при следующем входе в Windows. Чтобы запустить их сразу, выполните команды для установленных компонентов.

```powershell
schtasks /run /tn TelegramBotServer
schtasks /run /tn TelegramBotWorker
```

Детали pipeline: [Docs/ExecutionAlgorithm.md](Docs/ExecutionAlgorithm.md). Правила для агентов: [AGENTS.md](AGENTS.md).

## Быстрый старт

Нужны .NET 10 SDK, Docker Desktop, Windows.

```powershell
git clone https://github.com/Yerkebulan777/TelegramBot.git
cd TelegramBot
copy .env.example .env
docker compose up -d
dotnet build TelegramBot.slnx
```

Пароль в `.env` должен совпадать с `ConnectionStrings:Postgres`. `docker-compose.yml` слушает `127.0.0.1:5432` и требует `POSTGRES_PASSWORD`. Секреты — в `appsettings.Local.json` (gitignore) у Server и Worker; схема БД поднимается Server'ом в фоне.

**Server** — токен и Postgres:

```json
{
  "ConnectionStrings": {
    "Postgres": "Host=localhost;Database=telegram_bot;Username=postgres;Password=postgres;Timeout=30;Minimum Pool Size=2;Connection Idle Lifetime=300"
  },
  "TelegramBot": {
    "Token": "BOT_TOKEN",
    "AllowedUserIds": []
  }
}
```

`TelegramBot:AdminUserId` — Telegram ID администратора, необязателен. Пока администратор в БД не назначен и `AllowedUserIds` пуст (состояние сразу после установки), администратором автоматически и без подтверждения становится первый, кто напишет боту в личку. Ключ нужен, чтобы задать администратора вручную или заменить назначенного: Server переносит значение в БД при каждом старте, оно главнее записанного. При непустом `AllowedUserIds` автоматического назначения нет — только через ключ.

`TelegramBot:AllowedUserIds` — Telegram ID тех, кому доступен бот, например `[123456789, 987654321]`. Пустой список — доступен только администратор (пока он не назначен — первый написавший в личку). Чужому пользователю бот отвечает его ID. После изменения перезапустите Server. Держите ключ на отдельной строке от `Token`: Setup переписывает строку с токеном целиком.

**Worker** — та же строка Postgres. `FileSystem:TaskDirectory` необязателен (default — `%USERPROFILE%\Documents\TelegramBot\TaskDirectory`).

```powershell
dotnet run --project TelegramBot.Server/TelegramBot.Server.csproj
dotnet run --project TelegramBot.Worker/TelegramBot.Worker.csproj
```

## Деплой (подписанный Setup)

На ПК сборки: .NET 10 SDK, Inno Setup 7, `signtool.exe`. Одна команда от учётки сборки:

```powershell
dotnet build TelegramBot.slnx -c Release
# или: powershell -ExecutionPolicy Bypass -File .\scripts\build-signed-installer.ps1
```

Release Build Server сам вызывает `scripts\build-signed-installer.ps1` (отключить: `-p:BuildSignedInstaller=false`; на CI пропускается). Результат: `Installer\Output\TelegramBotSetup.exe`. CER: `%USERPROFILE%\Documents\TelegramBot-CodeSigning\TelegramBot-Internal-Code-Signing-<THUMBPRINT>.cer`.

На целевом ПК: Docker Desktop, Setup от администратора. Мастер ставит Server/Worker, пишет `appsettings.Local.json`. При переустановке удаляет из папок Server/Worker/RootPathSetup/Tools устаревшие файлы прошлых версий — всё, кроме `appsettings*.json`. При выборе Server, если `localhost:5432` ещё не отвечает рабочей строкой — копирует `docker-compose.yml` в `%ProgramData%\TelegramBot\PostgreSQL`, создаёт `.env` со случайным паролем (не перезаписывает) и поднимает PostgreSQL 18. Только Worker контейнер не поднимает. Нативный PostgreSQL Setup не ставит.

Setup администратора не назначает и ни о чём не спрашивает: после установки первым боту в личку должен написать тот, кто будет администратором, — он назначается автоматически и без подтверждения. Пока администратор не назначен, корневую папку через `/help` задать нельзя. Если администратором стал не тот, впишите `TelegramBot:AdminUserId` и перезапустите Server. Буква сетевого диска (`Z:\`) или UNC резолвится на машине Server; в Telegram UNC не показывается. Локальные диски не принимаются.

CI: неподписанный Setup — `dotnet build Installer\Installer.build.proj -t:Installer`.

### Автоматизация PR

Для auto-merge в настройках репозитория включите `Allow auto-merge` и защитите `master`: обязательная проверка GitHub Actions `build` и разрешение всех обсуждений. Workflow включает auto-merge только для PR владельца из этого репозитория; при отсутствии обязательной проверки `build` он завершится ошибкой.

При неуспешном CI для такого PR Codex может подготовить одно исправление и отправить его в исходную ветку. Добавьте в GitHub Actions secrets `OPENAI_API_KEY` и `AUTOFIX_GITHUB_TOKEN`: последний — отдельный fine-grained GitHub token с доступом только к этому репозиторию и правами Contents: read and write и Administration: read (для проверки защиты ветки). Перед push workflow отключает auto-merge: PR с автоматическим исправлением сливается вручную. Push через этот токен повторно запускает CI. PR из fork, draft и повторные неудачи после автоматического исправления не обрабатываются; замечания review автоматически не исправляются. Для Codex нужен доступ к OpenAI API с доступным балансом.

### Смена рабочей папки

Пуск → TelegramBot → Изменить рабочую папку → в течение 30 мин подтвердить в `/help` администратором. Переустановка не нужна; уже созданные задания сохраняют свой снимок пути.

### Доверие к CER

GPO: Trusted Root + Trusted Publishers. Или на тестовом ПК от администратора:

```powershell
$cer = "$env:USERPROFILE\Documents\TelegramBot-CodeSigning\TelegramBot-Internal-Code-Signing-THUMBPRINT.cer"
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher
```

Продление (~90 дней до истечения): `.\scripts\setup-internal-code-signing.ps1 -Renew` → раздать новый CER → снова собрать Setup. PFX не коммитить.

### Troubleshooting: Server не стартует после перезагрузки

Setup регистрирует `TelegramBotServer` как задачу планировщика при входе. После reboot она стартует, только если учётка из мастера уже в сессии.

```powershell
schtasks /query /tn TelegramBotServer /v /fo list
Get-Process TelegramBot.Server -ErrorAction SilentlyContinue
```

| Симптом | Причина | Что делать |
|---|---|---|
| Задачи нет | Setup не ставили / ставили только Worker | Повторить Setup, компонент Server |
| Setup: ошибка XML `(1,40)`, «не удалось переключить кодировку» | Старый Setup записывал XML задачи в UTF-8 | Пересобрать Setup из актуальных исходников и повторить установку: XML записывается в UTF-16LE с BOM |
| Задача есть, процесса нет, никто не залогинен | Logon-trigger ждёт интерактивный вход | Включить автологон под учёткой задачи |
| Старая служба `TelegramBotServer` в SCM, события **7038** | leftover Windows Service с прошлых Setup; вход службы не умеет cached credentials и падает, если повреждён secure channel (`Test-ComputerSecureChannel` = False) | Удалить службу (`sc.exe delete TelegramBotServer`) и поставить актуальный Setup — задача планировщика этот вход не использует |
| Процесс стартовал и сразу вышел | нет `appsettings.Local.json` / токена / Postgres | Логи `%USERPROFILE%\Documents\TelegramBot\Logs\Server`; Docker Desktop и контейнер `postgres_telegram` |
| Процесс стартовал и сразу вышел, в логе `FileNotFoundException: Serilog.Sinks.Seq` (или другой `Serilog.*`) | рядом с exe осталась сборка от прошлой версии: Serilog загружает каждую `Serilog*.dll` из папки, даже если её нет в `deps.json` | Поставить актуальный Setup (удаляет устаревшие файлы) или удалить лишнюю `Serilog*.dll` из `Server`/`Worker` и запустить задачу |
| Иконки в трее нет | процесс не запущен или сессия не интерактивная | `Get-Process TelegramBot.Server`; задача должна быть `InteractiveToken`. Жёлтая/красная иконка — БД или Telegram недоступны; меню → «Открыть логи» |
| Бот не отвечает, в логе `[ERR]` на каждый апдейт с `FileNotFoundException: System.Runtime.Numerics` | .NET обновился, пока задачи работали: каталог старого рантайма удалён, ленивая загрузка сборки падает | Меню трея → «Перезапустить бота» (ADR-013) |

## Поведение (кратко)

- Очередь: Worker polling 1 с (`Worker:FallbackPollingIntervalSeconds`; 0 = 1). Одна операция на файл (`Partition`); разные файлы — до `MaxConcurrentCommands`. Между глобальными запусками Revit — ≥ 15 с, между запусками AutoCAD (`MERGEDWG`) — ≥ 15 с (`ProcessLaunchGate`).
- `CLASH`: нужны Navisworks Manage 2026 и плагин ClashManager на машине Worker. Другой путь к `Roamer.exe` — `Worker:Commands:CLASH:ExecutablePath` в `appsettings.Local.json`. Для HTML-отчётов Navisworks должен запускаться с графической подсистемой. Если `ArgumentsTemplate` переопределён в локальных настройках, уберите параметр `-NoGui`.
- `/export` включает `VRPACK` — выгрузка 3D-модели в FBX (папка `10_VRPACK` рядом с проектом) для импорта в Twinmotion/Unity/Unreal.
- `/ask` — вопросы по модели: бот берёт последний успешный экспорт DATA (`.md`) и отвечает через LLM. Настройки — в `appsettings.Local.json`:
  ```json
  { "Llm": { "Endpoint": "https://api.example.com/v1/chat/completions", "ApiKey": "...", "Model": "..." } }
  ```
  Лимит по умолчанию 20 вопросов/день (`Llm:MaxQuestionsPerUserPerDay`, 0 — `/ask` отключён); без секции `Llm` остальной бот работает, `/ask` отвечает «не настроен».
  `Llm:TimeoutSeconds` (по умолчанию 60 с) ограничивает каждую HTTP-попытку целиком, включая чтение тела ответа. Максимальный размер тела ответа — 1 000 000 символов.
- `/automation` → «Очистка проекта» (только администратор корневого пути): считает среднюю дату `.rvt` из `01_RVT` по каждому разделу `01_PROJECT`, берёт самую позднюю из них минус 9 месяцев и во всех разделах удаляет старше этого порога: `.dwg` из `02_DWG` и `.pdf` из `03_PDF`. `.nwc` удаляются из всех папок, кроме защищённых, если старше средней даты своего раздела (без вычета 9 месяцев; в разделе без моделей и в корне — старше общей; если `01_RVT` раздела читается не полностью, его `.nwc` остаются). Другие форматы в этих папках остаются. Без проверки даты удаляются: из всех доступных папок `01_PROJECT` (включая `01_RVT`, корень и защищённые) — `*.bat`, `Thumbs.db`, `desktop.ini`, `.DS_Store` и файлы с системным атрибутом (кроме `.rvt`); `07_IFC` и `08_DATA` — полностью. Предпросмотр показывает общий порог и средние даты разделов. Защищённые папки — `#…`, `*_backup`, с «РАСЧЕТ», «ДУП» или «Корректировк» в имени, а также со словом «ответ» или «ответы», после которого не идёт буква: в них удаляются только `*.bat` и служебные файлы. Сначала предпросмотр и файл с полным списком удаляемого и дубликатами по содержимому (из-за совпадения ничего не удаляется; сверка занимает несколько минут); кнопка «Удалить» действует 5 минут и не удаляет, если файлы после предпросмотра изменились; удаление необратимо; после него `/ask` требует новый экспорт DATA.
- Дубликаты активных пар команда+файл пропускаются; `/status` rerun создаёт новое задание.
- Уведомления старта/итога — durable outbox (poll 3 с). Итог защищён от интерактивной очистки. Defaults очистки — `MessageCleanupOptions`.
- Обновление: остановить Server и Worker через «Отключить бота», затем запустить Server (миграция схемы) и Worker.

## BIM-контракт

Эталон TaskFile/ResultFile: [BimPluginContract.md](https://github.com/Yerkebulan777/RevitBIMFusion/blob/master/Docs/BimPluginContract.md) (v2026-09-09). Локально — `../RevitBIMFusion/Docs`. XSD — `Docs/BimContract/` (ресинк вручную). Копию контракта в этот репозиторий не класть.
