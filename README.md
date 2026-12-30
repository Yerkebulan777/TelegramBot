# TelegramBot

[![CI](https://github.com/Yerkebulan777/TelegramBot/actions/workflows/ci.yml/badge.svg)](https://github.com/Yerkebulan777/TelegramBot/actions/workflows/ci.yml)

Windows .NET 10: Telegram-бот ставит задания в PostgreSQL, Worker запускает BIM-исполнители (Revit, AutoCAD, Navisworks).

Как устроено — [Docs/ExecutionAlgorithm.md](Docs/ExecutionAlgorithm.md), почему так — [Docs/ADR.md](Docs/ADR.md), разработка — [AGENTS.md](AGENTS.md).

## Server и Worker

Обе части — задачи Планировщика (`onlogon`) в интерактивной сессии, а не Windows Service ([ADR-012](Docs/ADR.md)). Учётка должна быть залогинена (на выделенном ПК — автологон); Worker'у нужен видимый desktop для Revit.

Иконка Server в трее (серая — проверяет, зелёная — БД и Telegram доступны, жёлтая и красная — одно или оба недоступны), подсказка при наведении, меню по правой кнопке. «Отключить бота» и «Перезапустить бота» действуют на Server, запущенный Планировщиком, и на локальный Worker, если он установлен; Server, запущенный вручную, можно только отключить. Отключённые задачи стартуют при следующем входе в Windows или сразу:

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

Пароль в `.env` совпадает с `ConnectionStrings:Postgres`; compose слушает `127.0.0.1:5432`, схему БД в фоне поднимает Server. Затем:

```powershell
dotnet run --project TelegramBot.Server/TelegramBot.Server.csproj
dotnet run --project TelegramBot.Worker/TelegramBot.Worker.csproj
```

## Конфигурация

Секреты — в `appsettings.Local.json` (в gitignore) у Server и Worker; Worker — та же строка Postgres. Server:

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

| Ключ | Значение |
|---|---|
| `TelegramBot:AllowedUserIds` | Telegram ID, кому доступен бот (`[123456789]`); пусто — только администратор, чужому бот отвечает его ID. После изменения перезапустить Server. Держать на отдельной строке от `Token`: Setup переписывает строку с токеном целиком |
| `TelegramBot:AdminUserId` | необязателен: задаёт или заменяет администратора; Server переносит его в БД при каждом старте, он главнее записанного |
| `FileSystem:TaskDirectory` (Worker) | необязателен, default `%USERPROFILE%\Documents\TelegramBot\TaskDirectory` |
| `Worker:Commands:CLASH:ExecutablePath` | другой путь к `Roamer.exe` |
| `Llm` | настройки `/ask`, см. «Команды» |

**Администратор.** Если он не назначен и `AllowedUserIds` пуст, им без подтверждения становится первый, кто напишет боту в личку. При непустом списке — только через `AdminUserId`; без администратора корневую папку не задать.

## Деплой (подписанный Setup)

ПК сборки: .NET 10 SDK, Inno Setup 7, `signtool.exe`.

```powershell
dotnet build TelegramBot.slnx -c Release
```

Release-сборка Server сама вызывает `scripts\build-signed-installer.ps1` (отключить: `-p:BuildSignedInstaller=false`; на CI пропускается, скрипт можно запустить и отдельно). Результат: `Installer\Output\TelegramBotSetup.exe`; CER: `%USERPROFILE%\Documents\TelegramBot-CodeSigning\TelegramBot-Internal-Code-Signing-<THUMBPRINT>.cer`. Неподписанный Setup (так собирает CI): `dotnet build Installer\Installer.build.proj -t:Installer`.

Целевой ПК: Docker Desktop, Setup от администратора Windows. Setup ставит Server/Worker и их задачи, пишет `appsettings.Local.json`; при переустановке удаляет из папок Server/Worker/RootPathSetup/Tools файлы прошлых версий, кроме `appsettings*.json`; при выборе Server, если `localhost:5432` не отвечает рабочей строкой, копирует `docker-compose.yml` в `%ProgramData%\TelegramBot\PostgreSQL`, создаёт `.env` со случайным паролем (не перезаписывает) и поднимает PostgreSQL 18 (Worker без контейнера, нативный PostgreSQL не ставится). Администратора Setup не назначает: после установки первым в личку пишет тот, кто им будет; промах — вписать `AdminUserId` и перезапустить Server.

Обновление: «Отключить бота», затем запустить Server (миграция схемы) и Worker.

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
| Служба `TelegramBotServer` в SCM, события **7038** | остаток Windows Service прошлых Setup, secure channel повреждён (`Test-ComputerSecureChannel` = False) | `sc.exe delete TelegramBotServer`, поставить актуальный Setup |
| Процесс сразу вышел | нет `appsettings.Local.json`, токена или Postgres | Логи `%USERPROFILE%\Documents\TelegramBot\Logs\Server`; Docker Desktop и контейнер `postgres_telegram` |
| Процесс сразу вышел, в логе `FileNotFoundException: Serilog.*` | осталась `Serilog*.dll` прошлой версии: Serilog загружает каждую из папки, даже вне `deps.json` | Поставить актуальный Setup или удалить лишнюю DLL из `Server`/`Worker` |
| Иконки в трее нет | процесс не запущен или сессия не интерактивная | Проверить процесс; задача должна быть `InteractiveToken`. Жёлтая/красная иконка — меню → «Открыть логи» |
| Бот не отвечает, `[ERR]` на каждый апдейт, `FileNotFoundException: System.Runtime.Numerics` | .NET обновился при работающих задачах | Меню трея → «Перезапустить бота» (ADR-013) |
| `/power`: «Отказано в доступе: у учётки Worker нет права "Завершение работы системы"» | политика домена отобрала право завершения работы | Дать учётке задачи `TelegramBotWorker` право «Завершение работы системы» (secpol.msc → Локальные политики → Назначение прав пользователя или GPO); повышение прав Worker не нужно и запрещено (ADR-014) |
| Расписание «по дням недели» срабатывает не в то время | время расписания — по часам машины Server, а не Telegram | Сверить часовой пояс машины Server; расписание задаётся заново в `/schedule` |
| Расписание переносится или пропущено из-за работы за компьютером | Worker не запущен либо программа двигает мышь | `/schedule` показывает, что Worker видит сейчас; уменьшить порог кнопкой «Без действий» или запустить Worker |

## Команды

- `/export`: PDF, DWG, NWC, DATA, IFC, VRPACK (3D-модель в FBX, папка `10_VRPACK` рядом с проектом — для Twinmotion/Unity/Unreal).
- `/automation`: RESAVE, MERGEDWG, CLASH, «Очистка проекта».
- `/status`: история и повтор заданий.
- `/help`: справка, подтверждение новой рабочей папки.
- `/power`: меню питания компьютера Worker — процессы и отмена отсчёта — только администратор.
- `/schedule`: выключение или перезагрузка по дням недели либо через интервал — только администратор; срабатывает, только если за компьютером никто не работает.
- `/ask`: вопросы по модели, ниже.

Актуальные экспорты и дубликаты активных пар команда+файл не ставятся.

**Питание компьютера** (только администратор) — без повышения прав, от учётки задачи Worker. Перезагрузка и выключение ставятся только расписанием (`/schedule`); разовых кнопок в `/power` нет. После срабатывания 60 секунд на отмену: кнопкой в сообщении с итогом или в `/power`, пока идёт отсчёт. Задания прерываются и запускаются заново после включения. После выключения бот недоступен, пока компьютер не включат; после перезагрузки поднимется сам при автологоне.

**Расписание** срабатывает, только если за компьютером никто не работает: по умолчанию 10 минут без клавиатуры и мыши (порог — кнопка «Без действий» в `/schedule`). Если в назначенное время кто-то работает, задание переносится — до 5 раз каждые 10 минут; так и не сработав, пропускается, и администратору пишется «пропущено». Время — по часам машины Server, примеры ввода бот показывает сам. [Правила](Docs/ExecutionAlgorithm.md#10-питание-компьютера-и-расписание).

**CLASH** требует Navisworks Manage 2026 и плагин ClashManager; Navisworks — с графикой (HTML-отчёты): в переопределённом локально `ArgumentsTemplate` не должно быть `-NoGui`. Рабочий NWF заменяется целиком, с проверками, статусами и комментариями.

**Очистка проекта** (только администратор) безвозвратно удаляет старые DWG, PDF, NWC, `07_IFC`, `08_DATA` и служебный мусор. Сначала предпросмотр со всем списком; кнопка «Удалить» действует 5 минут. После очистки `/ask` требует новый экспорт DATA. [Точные правила](Docs/ExecutionAlgorithm.md#9-очистка-проекта).

**`/ask`** берёт последний успешный экспорт DATA (`.md`) и отвечает через LLM:

```json
{ "Llm": { "Endpoint": "https://api.example.com/v1/chat/completions", "ApiKey": "...", "Model": "..." } }
```

`Llm:MaxQuestionsPerUserPerDay` — по умолчанию 20, `0` отключает `/ask`. `Llm:TimeoutSeconds` (60) ограничивает каждую HTTP-попытку вместе с чтением ответа; ответ — до 1 000 000 символов. Без секции `Llm` бот работает, `/ask` отвечает «не настроен».

## Автоматизация PR

Auto-merge: в настройках репозитория включить `Allow auto-merge` и защитить `master` (обязательная проверка `build`, все обсуждения закрыты). Workflow включает auto-merge только для PR владельца из этого репозитория и падает, если защита неполная.

Codex autofix: при неуспешном CI такого PR делает одно исправление в исходную ветку и отключает auto-merge — такой PR сливается вручную. PR из fork, draft, повторные неудачи и замечания review не обрабатываются.

Secrets в GitHub Actions: `OPENAI_API_KEY` (нужен баланс API) и `AUTOFIX_GITHUB_TOKEN` — fine-grained, только этот репозиторий: Contents read and write, Administration read (нужен и auto-merge для проверки защиты).
