using TelegramBot.Core.Models;
using TelegramBot.Server.Models;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application.Handlers;

public sealed class CommandToggleHandler(
    KeyboardBuilder keyboardBuilder,
    SlashCommandService slashCommandService,
    TelegramOutputService outputService,
    ILogger<CommandToggleHandler> logger) : CallbackHandlerBase(logger)
{
    private const string StaleScreenMessage = "Экран уже изменился. Используйте текущие кнопки.";

    public override HashSet<string> SupportedPrefixes =>
        CommandCatalog.All.Select(c => c.Prefix).ToHashSet();

    public override async Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default)
    {
        if (!CommandCatalog.TryGetByPrefix(context.ParsedCallback.Prefix, out var command))
        {
            return;
        }

        var session = context.Session;
        if (session.CommandSelectionMessageId != context.MessageId || session.CurrentSelectionScreen is not null)
        {
            await outputService.AnswerCallbackAsync(context, StaleScreenMessage);
            return;
        }

        var argument = context.ParsedCallback.Argument;
        if (argument.Length > 0 && argument is not (CommandCatalog.SelectArgument or CommandCatalog.DeselectArgument))
        {
            LogInvalidInput("target", argument, context.Username, context.UserId);
            return;
        }

        var selection = session.Selection;
        if (command.Group == CommandGroup.Automation)
        {
            selection.SelectSingleCommand(command.Code);
            Logger.LogInformation(
                "Выбор команды автоматизации: user={UserId} msg={MessageId} callback={CallbackQueryId} command={Command}",
                context.UserId, context.MessageId, context.CallbackQueryId, command.Code);

            await outputService.AnswerCallbackAsync(context, "");
            // Id не откатываем при сбое: правка могла дойти после тайм-аута, и кнопки файлов должны работать.
            session.FileSelectionMessageId = context.MessageId;
            await slashCommandService.RenderSelectionAsync(context.UserId, session, cancellationToken);
            return;
        }

        bool selected;
        if (argument.Length == 0)
        {
            // Кнопка в сообщении, отправленном до целевого состояния: там переключение.
            selected = selection.ToggleCommand(command.Code);
        }
        else
        {
            selected = argument == CommandCatalog.SelectArgument;
            selection.SetCommandSelected(command.Code, selected);
        }

        Logger.LogInformation(
            "Выбор команды: user={UserId} msg={MessageId} callback={CallbackQueryId} command={Command} selected={Selected}",
            context.UserId, context.MessageId, context.CallbackQueryId, command.Code, selected);

        var keyboard = keyboardBuilder.GetCommandKeyboard(command.Group, session);
        await outputService.EditMessageReplyMarkupAsync(context.UserId, context.MessageId, keyboard, cancellationToken);
    }
}
