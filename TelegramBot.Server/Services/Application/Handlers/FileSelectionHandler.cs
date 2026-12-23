using TelegramBot.Core.Constants;
using TelegramBot.Core.Models;
using TelegramBot.Server.Services.Infrastructure.FileSystem;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application.Handlers;

public sealed class FileSelectionHandler(
    TelegramOutputService outputService,
    SlashCommandService slashCommandService,
    FileSystemBrowser fileBrowser,
    ILogger<FileSelectionHandler> logger) : CallbackHandlerBase(logger)
{
    public override HashSet<string> SupportedPrefixes { get; } =
    [
        CallbackPrefixes.File,
        CallbackPrefixes.SelectAll,
        CallbackPrefixes.OpenFolder,
        CallbackPrefixes.ConfirmFileSelection,
        CallbackPrefixes.CancelFileSelection
    ];

    public override Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default)
    {
        return context.ParsedCallback.Prefix switch
        {
            CallbackPrefixes.File => HandleFileToggleAsync(context, cancellationToken),
            CallbackPrefixes.SelectAll => HandleSelectAllAsync(context, cancellationToken),
            CallbackPrefixes.OpenFolder => HandleOpenFolderAsync(context, cancellationToken),
            CallbackPrefixes.ConfirmFileSelection => HandleConfirmAsync(context, cancellationToken),
            CallbackPrefixes.CancelFileSelection => HandleCancelAsync(context, cancellationToken),
            _ => Task.CompletedTask
        };
    }

    private async Task HandleConfirmAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        var session = context.Session;
        var token = context.ParsedCallback.Argument;
        if (session.FileSelectionMessageId != context.MessageId ||
            (token.Length > 0 && token != FileSystemBrowser.CreateSelectionToken(session.Selection.CurrentPath)))
        {
            Logger.LogInformation("Повторное подтверждение пропущено: user={UserId} msg={MessageId}",
                context.UserId, context.MessageId);
            await outputService.AnswerCallbackAsync(context, "Экран уже изменился. Используйте текущие кнопки.");
            return;
        }

        await outputService.AnswerCallbackAsync(context, "Обрабатываю выбор…");
        await slashCommandService.ConfirmFileSelectionAsync(
            context.UserId, context.Username, context.Session, cancellationToken);
    }

    private async Task HandleCancelAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        await outputService.AnswerCallbackAsync(context, "");
        await slashCommandService.CancelSelectionAsync(context.UserId, context.Session, cancellationToken);
    }

    private async Task HandleOpenFolderAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        var session = context.Session;
        var flow = session.Selection;
        session.FileSelectionMessageId = context.MessageId;

        if (string.IsNullOrEmpty(context.ParsedCallback.Argument))
        {
            // Шаг назад: из 01_PROJECT — на корень, из раздела — в 01_PROJECT.
            flow.GoBack();
            if (!ValidatePathWithinRoot(session.RootPath, flow.CurrentPath, "folder navigation", context))
            {
                await outputService.AnswerCallbackAsync(context, "⚠ Недопустимый путь.");
                return;
            }
        }
        else
        {
            var newPath = (await fileBrowser.ResolveSelectionPathAsync(
                session.RootPath, flow.CurrentPath, context.ParsedCallback.Argument, cancellationToken)).Path;
            if (newPath == null || !ValidatePathWithinRoot(session.RootPath, newPath, "folder navigation", context))
            {
                await outputService.AnswerCallbackAsync(context, "⚠ Недопустимый путь.");
                return;
            }

            // Уровень разделов — тоггл отметки; с уровня проектов — одиночный выбор и углубление в 01_PROJECT.
            if (flow.CurrentLevel == SelectionFlow.Level.Sections)
            {
                flow.ToggleSection(newPath);
            }
            else
            {
                flow.OpenFolder(newPath);
            }
        }

        await ReRenderSelectionAsync(context, cancellationToken, "");

    }

    private async Task HandleSelectAllAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        var session = context.Session;
        var flow = session.Selection;
        session.FileSelectionMessageId = context.MessageId;

        var sectionsLevel = flow.CurrentLevel == SelectionFlow.Level.Sections;
        // Разделы — всегда от текущей папки, не от аргумента callback.
        var path = string.IsNullOrEmpty(context.ParsedCallback.Argument) || sectionsLevel
            ? flow.CurrentPath
            : context.ParsedCallback.Argument;

        if (ValidatePathWithinRoot(session.RootPath, path, "select-all", context))
        {
            if (sectionsLevel)
            {
                flow.AddSections(await FileSystemBrowser.GetSectionFoldersAsync(path, cancellationToken));
            }
            else
            {
                flow.AddFiles(await fileBrowser.GetSelectableFilesAsync(path, cancellationToken));
            }
        }

        await ReRenderSelectionAsync(context, cancellationToken, sectionsLevel ? "Все разделы выбраны" : "Все файлы выбраны");
    }

    private async Task HandleFileToggleAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        var session = context.Session;
        var flow = session.Selection;
        session.FileSelectionMessageId = context.MessageId;

        var (filePath, fileCandidates) = await fileBrowser.ResolveSelectionPathAsync(
            session.RootPath, flow.CurrentPath, context.ParsedCallback.Argument, cancellationToken);
        if (string.IsNullOrEmpty(filePath))
        {
            await outputService.AnswerCallbackAsync(context, "⚠ Файл не найден.");
            return;
        }

        if (!ValidatePathWithinRoot(session.RootPath, filePath, "file toggle", context))
        {
            await outputService.AnswerCallbackAsync(context, "⚠ Недопустимый путь.");
            return;
        }

        // Одиночный выбор на уровне проектов и тоггл на уровнях разделов/файлов — внутри перехода.
        _ = flow.ToggleFile(filePath);

        await ReRenderSelectionAsync(context, cancellationToken, "", fileCandidates);
    }

    /// <summary>
    /// Перестраивает selection-клавиатуру из текущего состояния сессии, обновляет
    /// сообщение и подтверждает callback. Общая механика toggle/select-all/open-folder.
    /// </summary>
    private async Task ReRenderSelectionAsync(
        CallbackContext context, CancellationToken cancellationToken, string ackText, IReadOnlyList<FileSystemBrowser.FileCandidate>? fileCandidates = null)
    {
        var updated = await slashCommandService.RenderSelectionAsync(
            context.UserId, context.Session, cancellationToken, candidates: fileCandidates);
        await outputService.AnswerCallbackAsync(context, updated ? ackText : "");
    }
}
