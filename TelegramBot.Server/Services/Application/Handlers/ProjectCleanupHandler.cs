using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Text;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramBot.Core.Config;
using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;
using TelegramBot.Server.Services.Infrastructure.FileSystem;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application.Handlers;

/// <summary>«Очистка проекта»: выбор проекта → предпросмотр → удаление. Только администратор.</summary>
public sealed class ProjectCleanupHandler(
    FileSystemBrowser fileBrowser,
    TelegramOutputService outputService,
    RootPathProvider rootPathProvider,
    MessageTrackingService messageTrackingService,
    IOptions<FileSystemOptions> fileSystemOptions,
    IHostApplicationLifetime lifetime,
    ILogger<ProjectCleanupHandler> logger) : CallbackHandlerBase(logger)
{
    private const string StaleScreenMessage = "Экран уже изменился. Используйте текущие кнопки.";

    private static readonly InlineKeyboardButton[] _cancelRow =
        [InlineKeyboardButton.WithCallbackData(ButtonTexts.Cancel, CallbackPrefixes.CancelCommandSelection)];

    /// <summary>Проекты, по которым обход или удаление уже идёт в фоне: второй запуск того же проекта не нужен.</summary>
    private readonly ConcurrentDictionary<string, byte> _projectsInProgress = new(StringComparer.OrdinalIgnoreCase);

    public override HashSet<string> SupportedPrefixes { get; } =
    [
        CallbackPrefixes.Cleanup,
        CallbackPrefixes.CleanupConfirm
    ];

    public override async Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default)
    {
        if (!await rootPathProvider.IsAdministratorAsync(context.UserId, cancellationToken))
        {
            Logger.LogWarning("Cleanup rejected: user={UserId}, reason=not_admin", context.UserId);
            await outputService.AnswerCallbackAsync(context, "⚠️ Очистку может запускать только администратор.");
            return;
        }

        var root = await rootPathProvider.GetRootPathAsync(cancellationToken);
        // У подтверждения аргумент — «токен проекта:отпечаток показанного списка».
        var parts = context.ParsedCallback.Argument.Split(':');
        var token = parts[0];

        if (string.IsNullOrEmpty(token))
        {
            if (context.Session.CommandSelectionMessageId != context.MessageId
                || context.Session.CurrentSelectionScreen is not null)
            {
                await outputService.AnswerCallbackAsync(context, StaleScreenMessage);
                return;
            }

            // Дальше сообщение принадлежит очистке проекта: отсекаем запоздавшие клики по другим кнопкам /automation.
            context.Session.CommandSelectionMessageId = null;

            var projects = await fileBrowser.BuildProjectKeyboardAsync(root, CallbackPrefixes.Cleanup, cancellationToken);
            if (projects is null)
            {
                await ShowAsync(context, "⚠️ Сетевая папка не ответила вовремя. Повторите позже.",
                    new InlineKeyboardMarkup([_cancelRow]));
                return;
            }

            await ShowAsync(context, "Выберите проект для очистки:",
                new InlineKeyboardMarkup(projects.InlineKeyboard.Append(_cancelRow)));
            return;
        }

        var (project, timedOut) = await fileBrowser.ResolveSelectionPathAsync(root, root, token, cancellationToken);
        if (timedOut)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Сетевая папка не ответила. Попробуйте ещё раз.");
            return;
        }

        // null отклоняет сама проверка; второе условие — для nullable-анализа.
        if (await RejectOutsideRootAsync(outputService, context, root, project, "cleanup") || project is null)
        {
            return;
        }

        var projectDirectory = Path.Combine(project, fileSystemOptions.Value.ProjectDirectoryName);
        var projectName = Path.GetFileName(project);

        if (!_projectsInProgress.TryAdd(projectDirectory, 0))
        {
            await outputService.AnswerCallbackAsync(context, $"⏳ {projectName}: очистка уже выполняется.");
            return;
        }

        try
        {
            // Ответить до долгого обхода и убрать кнопки, чтобы не нажали повторно.
            await outputService.AnswerCallbackAsync(context, "");
            await ShowAsync(context, $"⏳ {projectName}: обхожу папки…", InlineKeyboardMarkup.Empty());
        }
        catch
        {
            _ = _projectsInProgress.TryRemove(projectDirectory, out _);
            throw;
        }

        // Обход и удаление идут в фоне: пока они длятся, место обработки и блокировка пользователя свободны.
        // Токен update тут не годится (он живёт до конца обработки), поэтому останавливаем по выключению сервера.
        _ = RunInBackgroundAsync(context, projectDirectory, projectName, token, parts, lifetime.ApplicationStopping);
    }

    private async Task RunInBackgroundAsync(
        CallbackContext context, string projectDirectory, string projectName, string token, string[] parts,
        CancellationToken cancellationToken)
    {
        try
        {
            var plan = await Task.Run(
                () => ProjectCleanup.Plan(projectDirectory, fileSystemOptions.Value.RvtDirectoryName), cancellationToken);

            if (context.ParsedCallback.Prefix == CallbackPrefixes.Cleanup)
            {
                await ShowDuplicatesThenPreviewAsync(context, projectDirectory, projectName, plan, token, cancellationToken);
            }
            else if (parts.ElementAtOrDefault(1) == ProjectCleanup.Fingerprint(plan) && IsPreviewFresh(context))
            {
                await DeleteAsync(context, projectName, plan, cancellationToken);
            }
            else
            {
                Logger.LogWarning("Cleanup rejected: user={UserId}, reason=list_changed, project={Project}",
                    context.UserId, projectName);
                InlineKeyboardButton again = InlineKeyboardButton.WithCallbackData(
                    "🔄 Показать заново", $"{CallbackPrefixes.Cleanup}{token}");
                await ShowAsync(context,
                    $"⚠️ {projectName}: список изменился или истёк срок подтверждения (5 минут), это нажатие ничего не удалило.",
                    new InlineKeyboardMarkup([[again], _cancelRow]));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Logger.LogWarning("Cleanup cancelled by shutdown: user={UserId}, project={Project}", context.UserId, projectName);
        }
        catch (Exception ex)
        {
            // Фон никто не ждёт: ошибку нужно и записать, и показать админу.
            var inaccessible = ex is IOException or UnauthorizedAccessException;
            Logger.LogWarning(ex, "Cleanup fail: user={UserId}, project={Project}", context.UserId, projectDirectory);
            try
            {
                await ShowAsync(context,
                    inaccessible ? $"⚠️ {projectName}: папка проекта недоступна." : $"⚠️ {projectName}: очистка не удалась, подробности в логе Server.",
                    new InlineKeyboardMarkup([_cancelRow]));
            }
            catch (Exception showEx)
            {
                Logger.LogWarning(showEx, "Cleanup fail notice not delivered: user={UserId}", context.UserId);
            }
        }
        finally
        {
            _ = _projectsInProgress.TryRemove(projectDirectory, out _);
        }
    }

    /// <summary>Сначала отчёт (что удаляется и дубликаты); без доставленного отчёта кнопки «Удалить» нет.</summary>
    private async Task ShowDuplicatesThenPreviewAsync(
        CallbackContext context, string projectDirectory, string projectName,
        ProjectCleanup.CleanupPlan plan, string token, CancellationToken cancellationToken)
    {
        await ShowAsync(context, $"⏳ {projectName}: сверяю дубликаты, это несколько минут…", InlineKeyboardMarkup.Empty());

        var groups = await Task.Run(
            () => ProjectCleanup.FindDuplicates(projectDirectory, cancellationToken), cancellationToken);
        var summary = groups.Count == 0
            ? "Дубликатов не найдено."
            : $"Дубликаты: групп {groups.Count}, лишних копий {FormatSize(groups.Sum(ProjectCleanup.ExtraBytes))}.";

        if (groups.Count > 0 || plan.Files.Any())
        {
            // BOM — чтобы Блокнот и телефон прочитали кириллицу.
            byte[] report = [.. Encoding.UTF8.GetPreamble(),
                .. Encoding.UTF8.GetBytes(ProjectCleanup.DescribeReport(groups, projectDirectory, plan))];
            var sent = await messageTrackingService.TrackAsync(
                outputService.SendDocumentAsync(context.UserId, report, $"cleanup_{projectName}.txt", cancellationToken),
                context.Session);

            if (sent is null)
            {
                await ShowAsync(context, $"⚠️ {projectName}: не удалось отправить список файлов. Повторите позже.",
                    new InlineKeyboardMarkup([_cancelRow]));
                return;
            }

            summary += "\nПолный список удаляемого — в файле.";
        }

        // Сверка длинная: пять минут жизни сессии отсчитываем заново.
        context.Session.LastActivity = DateTime.UtcNow;
        await ShowPreviewAsync(context, projectName, plan, token, summary);
    }

    private static bool IsPreviewFresh(CallbackContext context) =>
        context.Session.CleanupPreviewIssuedAtUtc is { } issued
        && DateTime.UtcNow - issued <= TimeSpan.FromMinutes(5);

    private Task ShowPreviewAsync(
        CallbackContext context, string projectName, ProjectCleanup.CleanupPlan plan, string token, string duplicates)
    {
        context.Session.CleanupPreviewIssuedAtUtc = DateTime.UtcNow;
        var text = new StringBuilder($"🧹 {projectName}\n");
        var cutoff = plan.CutoffUtc;
        text.AppendLine(cutoff is null
            ? "Моделей .rvt не найдено, по датам не чистим."
            : $"Средняя дата проекта {plan.ProjectDateUtc?.ToLocalTime():dd.MM.yyyy}.DWG и PDF удаляются старше {cutoff.Value.ToLocalTime():dd.MM.yyyy}, NWC — старше средней даты своего раздела.");
        text.AppendLine();

        foreach (var section in plan.Sections)
        {
            var average = section.AverageUtc is { } date ? $" (средняя .rvt {date.ToLocalTime():dd.MM.yyyy})" : "";
            text.AppendLine($"{section.Name}: {section.Files.Count} файлов, {FormatSize(section.Files.Sum(f => f.Length))}{average}");
        }

        text.AppendLine().AppendLine(duplicates);

        var count = plan.Files.Count();
        var buttons = new List<InlineKeyboardButton[]>();
        if (count == 0)
        {
            text.Append("\nУдалять нечего.");
        }
        else
        {
            var size = FormatSize(plan.Files.Sum(f => f.Length));
            text.Append("\n⚠️ Файлы удаляются навсегда. Кнопка действует 5 минут.");
            buttons.Add([InlineKeyboardButton.WithCallbackData(
                $"🗑 Удалить {count} ({size})",
                $"{CallbackPrefixes.CleanupConfirm}{token}:{ProjectCleanup.Fingerprint(plan)}")]);
        }

        buttons.Add(_cancelRow);
        return ShowAsync(context, text.ToString(), new InlineKeyboardMarkup(buttons));
    }

    private async Task DeleteAsync(
        CallbackContext context, string projectName, ProjectCleanup.CleanupPlan plan, CancellationToken cancellationToken)
    {
        context.Session.CleanupPreviewIssuedAtUtc = null;
        Logger.LogInformation("Cleanup start: user={Username} ({UserId}), project={Project}, files={Count}",
            context.Username, context.UserId, projectName, plan.Files.Count());

        var (deleted, bytes, failed) = await Task.Run(() => ProjectCleanup.Delete(
            plan,
            (path, error) =>
            {
                if (error is null)
                {
                    Logger.LogInformation("Cleanup deleted: {Path}", path);
                }
                else
                {
                    Logger.LogWarning(error, "Cleanup delete fail: {Path}", path);
                }
            },
            cancellationToken), cancellationToken);

        Logger.LogInformation("Cleanup done: project={Project}, deleted={Deleted}, bytes={Bytes}, failed={Failed}",
            projectName, deleted, bytes, failed);

        var failedLine = failed > 0 ? $"\nНе удалось удалить: {failed} (подробности в логе Server)." : "";
        await ShowAsync(context, $"✅ {projectName}: удалено {deleted} файлов, {FormatSize(bytes)}.{failedLine}",
            InlineKeyboardMarkup.Empty());
    }

    private Task ShowAsync(CallbackContext context, string text, InlineKeyboardMarkup keyboard) =>
        outputService.EditMessageTextWithKeyboardAsync(context.UserId, context.MessageId, text, keyboard);

    private static string FormatSize(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} ГБ" : $"{bytes / (double)(1L << 20):0.0} МБ";
}
