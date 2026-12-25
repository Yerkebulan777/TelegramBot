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
    private const string StaleScreenMessage = "Экран уже изменился. Используйте текущие кнопки.";

    public override HashSet<string> SupportedPrefixes { get; } =
    [
        CallbackPrefixes.File,
        CallbackPrefixes.SelectAll,
        CallbackPrefixes.FileGroup,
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
            CallbackPrefixes.FileGroup => HandleFileGroupAsync(context, cancellationToken),
            CallbackPrefixes.OpenFolder => HandleOpenFolderAsync(context, cancellationToken),
            CallbackPrefixes.ConfirmFileSelection => HandleConfirmAsync(context, cancellationToken),
            CallbackPrefixes.CancelFileSelection => HandleCancelAsync(context, cancellationToken),
            _ => Task.CompletedTask
        };
    }

    private async Task<bool> IsStaleSelectionMessageAsync(CallbackContext context)
    {
        if (context.Session.FileSelectionMessageId == context.MessageId)
        {
            return false;
        }

        await outputService.AnswerCallbackAsync(context, StaleScreenMessage);
        return true;
    }

    private async Task<SelectionScreenSnapshot?> GetOrLoadScreenAsync(
        CallbackContext context, CancellationToken cancellationToken)
    {
        var session = context.Session;
        if (session.TryGetMatchingSelectionScreen() is { } cached)
        {
            return cached;
        }

        var loaded = await fileBrowser.LoadSelectionScreenAsync(
            session.RootPath, session.Selection.CurrentPath, cancellationToken);
        if (loaded is null)
        {
            await outputService.AnswerCallbackAsync(context, "⚠️ Сетевая папка не ответила. Попробуйте ещё раз.");
            return null;
        }

        session.CurrentSelectionScreen = loaded;
        return loaded;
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
            await outputService.AnswerCallbackAsync(context, StaleScreenMessage);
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
        if (await IsStaleSelectionMessageAsync(context))
        {
            return;
        }

        var session = context.Session;
        var flow = session.Selection;

        if (string.IsNullOrEmpty(context.ParsedCallback.Argument))
        {
            // Шаг назад: из 01_PROJECT — на корень, из раздела — в 01_PROJECT.
            var undo = flow.GoBack();
            if (!ValidatePathWithinRoot(session.RootPath, flow.CurrentPath, "folder navigation", context))
            {
                undo();
                await outputService.AnswerCallbackAsync(context, "⚠ Недопустимый путь.");
                return;
            }

            await outputService.AnswerCallbackAsync(context, "");
            await slashCommandService.RenderSelectionAsync(
                context.UserId, session, cancellationToken, undoNavigation: undo);
            return;
        }

        var screen = await GetOrLoadScreenAsync(context, cancellationToken);
        if (screen is null)
        {
            return;
        }

        var newPath = FileSystemBrowser.ResolveEntryPath(screen, context.ParsedCallback.Argument);
        if (newPath == null || !ValidatePathWithinRoot(session.RootPath, newPath, "folder navigation", context))
        {
            await outputService.AnswerCallbackAsync(context, "⚠ Недопустимый путь.");
            return;
        }

        // Уровень разделов — тоггл отметки по текущему снимку без повторного SMB-обхода.
        if (flow.CurrentLevel == SelectionFlow.Level.Sections)
        {
            var undo = flow.ToggleSection(newPath);
            await ReRenderSelectionAsync(context, cancellationToken, "", undo, screen);
            return;
        }

        // С уровня проектов или в подпапку 01_RVT — сбрасываем спиннер до чтения новой папки.
        await outputService.AnswerCallbackAsync(context, "");
        var openUndo = flow.OpenFolder(newPath);
        await slashCommandService.RenderSelectionAsync(
            context.UserId, session, cancellationToken, undoNavigation: openUndo);
    }

    private async Task HandleSelectAllAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        if (await IsStaleSelectionMessageAsync(context))
        {
            return;
        }

        var session = context.Session;
        var flow = session.Selection;
        var sectionsLevel = flow.CurrentLevel == SelectionFlow.Level.Sections;

        var screen = await GetOrLoadScreenAsync(context, cancellationToken);
        if (screen is null)
        {
            return;
        }

        if (!ValidatePathWithinRoot(session.RootPath, flow.CurrentPath, "select-all", context))
        {
            await outputService.AnswerCallbackAsync(context, "⚠ Недопустимый путь.");
            return;
        }

        var undo = sectionsLevel
            ? flow.AddSections(screen.Entries.Select(static entry => entry.Path))
            : flow.AddFiles(screen.Entries.Where(static entry => !entry.IsDirectory).Select(static entry => entry.Path));

        await ReRenderSelectionAsync(
            context, cancellationToken, sectionsLevel ? "Все разделы выбраны" : "Все файлы выбраны", undo, screen);
    }

    private async Task HandleFileGroupAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        if (await IsStaleSelectionMessageAsync(context))
        {
            return;
        }

        var session = context.Session;
        var flow = session.Selection;

        var screen = await GetOrLoadScreenAsync(context, cancellationToken);
        if (screen is null)
        {
            return;
        }

        if (FileSystemBrowser.ResolveFileGroup(screen, context.ParsedCallback.Argument) is not { } group)
        {
            await outputService.AnswerCallbackAsync(context, "⚠ Группа не найдена.");
            return;
        }

        // Файлы группы лежат в открытой папке: проверяется она, как в «Выбрать все», без обращения к SMB за каждым.
        if (!ValidatePathWithinRoot(session.RootPath, flow.CurrentPath, "group toggle", context))
        {
            await outputService.AnswerCallbackAsync(context, "⚠ Недопустимый путь.");
            return;
        }

        var undo = group.Select ? flow.AddFiles(group.Files) : flow.RemoveFiles(group.Files);
        await ReRenderSelectionAsync(context, cancellationToken, "", undo, screen);
    }

    private async Task HandleFileToggleAsync(CallbackContext context, CancellationToken cancellationToken)
    {
        if (await IsStaleSelectionMessageAsync(context))
        {
            return;
        }

        var session = context.Session;
        var flow = session.Selection;

        var screen = await GetOrLoadScreenAsync(context, cancellationToken);
        if (screen is null)
        {
            return;
        }

        var filePath = FileSystemBrowser.ResolveEntryPath(screen, context.ParsedCallback.Argument);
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
        var undo = flow.ToggleFile(filePath);
        await ReRenderSelectionAsync(context, cancellationToken, "", undo, screen);
    }

    /// <summary>
    /// Перестраивает selection-клавиатуру из текущего снимка экрана, обновляет сообщение
    /// и подтверждает callback. При пустом <paramref name="ackText"/> ответ идёт параллельно с edit.
    /// </summary>
    private async Task ReRenderSelectionAsync(
        CallbackContext context,
        CancellationToken cancellationToken,
        string ackText,
        Action? undoNavigation,
        SelectionScreenSnapshot snapshot)
    {
        if (string.IsNullOrEmpty(ackText))
        {
            var answerTask = outputService.AnswerCallbackAsync(context, "");
            _ = await slashCommandService.RenderSelectionAsync(
                context.UserId, context.Session, cancellationToken, undoNavigation, snapshot);
            await answerTask;
            return;
        }

        var updated = await slashCommandService.RenderSelectionAsync(
            context.UserId, context.Session, cancellationToken, undoNavigation, snapshot);
        await outputService.AnswerCallbackAsync(context, updated ? ackText : "");
    }
}
