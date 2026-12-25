using TelegramBot.Core.Models;
using TelegramBot.Server.Models;
using TelegramBot.Server.Services.Infrastructure.Telegram;

namespace TelegramBot.Server.Services.Application.Handlers;

public sealed class CommandToggleHandler(
    KeyboardBuilder keyboardBuilder,
    TelegramOutputService outputService,
    ILogger<CommandToggleHandler> logger) : CallbackHandlerBase(logger)
{
    public override HashSet<string> SupportedPrefixes =>
        CommandCatalog.All.Select(c => c.Prefix).ToHashSet();

    public override async Task HandleAsync(CallbackContext context, CancellationToken cancellationToken = default)
    {
        if (!CommandCatalog.TryGetByPrefix(context.ParsedCallback.Prefix, out var command))
        {
            return;
        }

        var argument = context.ParsedCallback.Argument;
        if (argument.Length > 0 && argument is not (CommandCatalog.SelectArgument or CommandCatalog.DeselectArgument))
        {
            LogInvalidInput("target", argument, context.Username, context.UserId);
            return;
        }

        var selection = context.Session.Selection;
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

        var keyboard = keyboardBuilder.GetCommandKeyboard(command.Group, context.Session);
        await outputService.EditMessageReplyMarkupAsync(context.UserId, context.MessageId, keyboard, cancellationToken);
    }
}
