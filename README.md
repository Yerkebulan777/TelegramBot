# TelegramBot

[![CI](https://github.com/Yerkebulan777/TelegramBot/actions/workflows/ci.yml/badge.svg)](https://github.com/Yerkebulan777/TelegramBot/actions/workflows/ci.yml)

Windows .NET 10: Telegram-бот ставит задания в PostgreSQL, Worker запускает BIM-исполнители (Revit, AutoCAD, Navisworks).

Как устроено — [Docs/ExecutionAlgorithm.md](Docs/ExecutionAlgorithm.md), почему так — [Docs/ADR.md](Docs/ADR.md), разработка — [AGENTS.md](AGENTS.md).

## Server и Worker

Обе части — задачи Планировщика (`onlogon`) в интерактивной сессии, а не Windows Service ([ADR-012](Docs/ADR.md)). Учётка должна быть залогинена (на выделенном ПК — автологон); Worker'у нужен видимый desktop для Revit.

Иконка Server в трее: серая — проверяет, зелёная — БД и Telegram доступны, жёлтая — одно из двух недоступно, красная — оба. Подсказка при наведении, меню по правой кнопке.

«Отключить бота» и «Перезапустить бота» в меню трея действуют на Server, запущенный Планировщиком, и на локальный Worker, если он установлен. Server, запущенный вручную, можно только отключить; перезапускается он той же командой запуска. Отключённые задачи стартуют при следующем входе в Windows или сразу:

```powershell
schtasks /run /tn TelegramBotServer
schtasks /run /tn TelegramBotWorker
```

## Быстрый старт

Нужны .NET 10 SDK, Docker Desktop, Windows.

```powershell
git clone https://github.com/Yerkebulan777/TelegramBot.git
cd TelegramBot
copy .env.example .env
docker compose up -d
dotnet build TelegramBot.slnx
```

Пароль в `.env` должен совпадать с `ConnectionStrings:Postgres`; `docker-compose.yml` слушает `127.0.0.1:5432`. Схему БД в фоне поднимает Server. После настройки:

```powershell
dotnet run --project TelegramBot.Server/TelegramBot.Server.csproj
dotnet run --project TelegramBot.Worker/TelegramBot.Worker.csproj
```

## Конфигурация

Секреты — в `appsettings.Local.json` (в gitignore) у Server и Worker. Server:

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

Worker — та же строка Postgres.

| Ключ | Значение |
|---|---|
| `TelegramBot:AllowedUserIds` | Telegram ID тех, кому доступен бот: `[123456789, 987654321]`. Пусто — только администратор. Чужому пользователю бот отвечает его ID. После изменения перезапустить Server. Держать на отдельной строке от `Token`: Setup переписывает строку с токеном целиком |
| `TelegramBot:AdminUserId` | необязателен: задаёт или заменяет администратора; Server переносит значение в БД при каждом старте, оно главнее записанного |
| `FileSystem:TaskDirectory` (Worker) | необязателен, default `%USERPROFILE%\Documents\TelegramBot\TaskDirectory` |
| `Worker:Commands:CLASH:ExecutablePath` | другой путь к `Roamer.exe` |
| `Llm` | настройки `/ask`, см. «Команды» |

**Администратор.** Пока он не назначен и `AllowedUserIds` пуст (сразу после установки), им автоматически и без подтверждения становится первый, кто напишет боту в личку. При непустом списке администратор задаётся только через `AdminUserId`. Пока его нет, корневую папку задать нельзя.

## Деплой (подписанный Setup)

ПК сборки: .NET 10 SDK, Inno Setup 7, `signtool.exe`. Под учёткой сборки:

```powershell
dotnet build TelegramBot.slnx -c Release
```

Release-сборка Server сама вызывает `scripts\build-signed-installer.ps1` (отключить: `-p:BuildSignedInstaller=false`; на CI пропускается), скрипт можно запустить и отдельно. Результат: `Installer\Output\TelegramBotSetup.exe`; CER: `%USERPROFILE%\Documents\TelegramBot-CodeSigning\TelegramBot-Internal-Code-Signing-<THUMBPRINT>.cer`. Неподписанный Setup (так собирает CI): `dotnet build Installer\Installer.build.proj -t:Installer`.

Целевой ПК: Docker Desktop, Setup от администратора Windows. Setup:

- ставит Server/Worker и их задачи, пишет `appsettings.Local.json`;
- при переустановке удаляет из папок Server/Worker/RootPathSetup/Tools файлы прошлых версий, кроме `appsettings*.json`;
- при выборе Server, если `localhost:5432` не отвечает рабочей строкой, копирует `docker-compose.yml` в `%ProgramData%\TelegramBot\PostgreSQL`, создаёт `.env` со случайным паролем (не перезаписывает) и поднимает PostgreSQL 18. Установка только Worker контейнер не поднимает; нативный PostgreSQL не ставится;
- администратора бота не назначает: после установки первым в личку должен написать тот, кто им будет. Если им стал не тот — вписать `TelegramBot:AdminUserId` и перезапустить Server.

Обновление: остановить Server и Worker через «Отключить бота», затем запустить Server (миграция схемы) и Worker.

### Доверие к CER

GPO: Trusted Root + Trusted Publishers. На тестовом ПК — от администратора:

```powershell
$cer = "$env:USERPROFILE\Documents\TelegramBot-CodeSigning\TelegramBot-Internal-Code-Signing-THUMBPRINT.cer"
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\Root
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPublisher
```

Продление (~90 дней до истечения): `.\scripts\setup-internal-code-signing.ps1 -Renew` → раздать новый CER → пересобрать Setup. PFX не коммитить.

### Смена рабочей папки

Пуск → TelegramBot → Изменить рабочую папку → в течение 30 мин администратор подтверждает в `/help`. Переустановка не нужна, созданные задания сохраняют прежний путь. Сетевой диск (`Z:\`) или UNC резолвится на машине Server; локальные диски не принимаются, UNC в Telegram не показывается.

### Server не стартует после перезагрузки

Задача `TelegramBotServer` стартует, только когда учётка из мастера вошла в систему.

```powershell
schtasks /query /tn TelegramBotServer /v /fo list
Get-Process TelegramBot.Server -ErrorAction SilentlyContinue
```

| Симптом | Причина | Что делать |
|---|---|---|
| Задачи нет | Setup не ставили или ставили только Worker | Повторить Setup с компонентом Server |
| Setup: ошибка XML `(1,40)`, «не удалось переключить кодировку» | старый Setup писал XML задачи в UTF-8 | Пересобрать Setup из актуальных исходников (UTF-16LE с BOM) |
| Задача есть, процесса нет, никто не залогинен | logon-trigger ждёт интерактивный вход | Включить автологон под учёткой задачи |
| Служба `TelegramBotServer` в SCM, события **7038** | остаток Windows Service прошлых Setup; вход службы падает при повреждённом secure channel (`Test-ComputerSecureChannel` = False) | `sc.exe delete TelegramBotServer`, поставить актуальный Setup |
| Процесс сразу вышел | нет `appsettings.Local.json`, токена или Postgres | Логи `%USERPROFILE%\Documents\TelegramBot\Logs\Server`; Docker Desktop и контейнер `postgres_telegram` |
| Процесс сразу вышел, в логе `FileNotFoundException: Serilog.*` | осталась `Serilog*.dll` прошлой версии: Serilog загружает каждую из папки, даже вне `deps.json` | Поставить актуальный Setup или удалить лишнюю DLL из `Server`/`Worker` |
| Иконки в трее нет | процесс не запущен или сессия не интерактивная | Проверить процесс; задача должна быть `InteractiveToken`. Жёлтая/красная иконка — меню → «Открыть логи» |
| Бот не отвечает, `[ERR]` на каждый апдейт, `FileNotFoundException: System.Runtime.Numerics` | .NET обновился при работающих задачах | Меню трея → «Перезапустить бота» (ADR-013) |

## Команды

- `/export`: PDF, DWG, NWC, DATA, IFC, VRPACK (3D-модель в FBX, папка `10_VRPACK` рядом с проектом — для Twinmotion/Unity/Unreal).
- `/automation`: RESAVE, MERGEDWG, CLASH, «Очистка проекта».
- `/status`: история и повтор заданий.
- `/help`: справка, подтверждение новой рабочей папки.
- `/ask`: вопросы по модели, ниже.

Актуальные экспорты и дубликаты активных пар команда+файл не ставятся.

**CLASH** требует на машине Worker Navisworks Manage 2026 и плагин ClashManager. Navisworks должен запускаться с графикой (HTML-отчёты): в переопределённом локально `ArgumentsTemplate` не должно быть `-NoGui`. Рабочий NWF заменяется целиком вместе с проверками, статусами и комментариями.

**Очистка проекта** (только администратор) безвозвратно удаляет старые DWG, PDF и NWC, `07_IFC`, `08_DATA` и служебный мусор. Сначала предпросмотр с полным списком файлов; кнопка «Удалить» действует 5 минут. После очистки `/ask` требует новый экспорт DATA. [Точные правила](Docs/ExecutionAlgorithm.md#9-очистка-проекта).

**`/ask`** берёт последний успешный экспорт DATA (`.md`) и отвечает через LLM:

```json
{ "Llm": { "Endpoint": "https://api.example.com/v1/chat/completions", "ApiKey": "...", "Model": "..." } }
```

`Llm:MaxQuestionsPerUserPerDay` — по умолчанию 20, 0 отключает `/ask`. `Llm:TimeoutSeconds` (60) ограничивает каждую HTTP-попытку вместе с чтением ответа; ответ — до 1 000 000 символов. Без секции `Llm` бот работает, `/ask` отвечает «не настроен».

## Автоматизация PR

Auto-merge: в настройках репозитория включить `Allow auto-merge` и защитить `master` (обязательная проверка `build` и разрешение всех обсуждений). Workflow включает auto-merge только для PR владельца из этого репозитория и завершается ошибкой, если защита неполная.

Codex autofix: при неуспешном CI такого PR делает одно исправление в исходную ветку и отключает auto-merge — такой PR сливается вручную. PR из fork, draft, повторные неудачи и замечания review не обрабатываются.

Secrets в GitHub Actions: `OPENAI_API_KEY` (нужен баланс API) и `AUTOFIX_GITHUB_TOKEN` — fine-grained token только на этот репозиторий, Contents: read and write, Administration: read (его использует и auto-merge для проверки защиты).
